using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;

namespace Hex1b;

/// <summary>
/// A workload adapter that connects to a remote muxer server over the Hex1b Muxer Protocol (HMP).
/// </summary>
/// <remarks>
/// <para>
/// This adapter reads terminal output from a remote server and forwards local keyboard
/// input and resize events to it. On connection, the client sends a
/// <see cref="Hmp1FrameType.ClientHello"/> frame; the server responds with a
/// <see cref="Hmp1FrameType.Hello"/> (with the assigned peer ID, current primary, and
/// roster), a <see cref="Hmp1FrameType.StateSync"/>, and its mandatory
/// <see cref="Hmp1FrameType.ActivityState"/> checkpoint.
/// </para>
/// <para>
/// The adapter is transport-agnostic: provide any bidirectional <see cref="Stream"/>
/// (Unix domain socket, TCP, named pipe, etc.).
/// </para>
/// <para>
/// Multi-head: a connected client is a "secondary" by default. To take control of the
/// underlying PTY's dimensions, call <see cref="RequestPrimaryAsync"/>. Until the role
/// transition is acknowledged, <see cref="ResizeAsync"/> calls are silently dropped at
/// the producer (the local <see cref="ResizeAsync"/> is also a no-op while
/// <see cref="IsPrimary"/> is false). Set <see cref="IHmp1ConnectionHandle.OnRoleChanged"/>,
/// <see cref="IHmp1ConnectionHandle.OnPeerJoined"/>, and
/// <see cref="IHmp1ConnectionHandle.OnPeerLeft"/> to drive UX state.
/// </para>
/// </remarks>
public sealed class Hmp1WorkloadAdapter : IHex1bTerminalWorkloadAdapter, IHmp1ConnectionHandle, IConnectableWorkloadAdapter,
    IHmp1TerminalOutputSource
{
    private readonly Hmp1ClientOptions _options;
    private readonly string _localDisplayName;
    private Stream? _stream;
    private readonly Channel<Hmp1WorkloadOutput> _outputChannel;
    private CancellationTokenSource? _readCts;
    private Task? _readTask;
    private bool _disposed;
    private readonly object _stateLock = new();
    private readonly List<PeerInfo> _peers = [];
    private string _peerId = string.Empty;
    private string? _primaryPeerId;
    private int _currentWidth;
    private int _currentHeight;
    private bool _terminalDisconnectDelivered;
    // Completed early in the read-pump finally — *before* invoking the
    // user's OnDisconnected — so internal "wait for transport disconnect"
    // consumers (e.g. WithHmp1Client's runCallback) don't get coupled to
    // user-handler duration. See WaitForDisconnectAsync.
    private readonly TaskCompletionSource _disconnectedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Completed once the handshake (ClientHello → Hello → StateSync → ActivityState) has
    // succeeded. Surfaced via IConnectableWorkloadAdapter so multiplexing
    // wrappers (PlaceholderWorkloadAdapter) can react without HMP1-specific
    // coupling. Never faults — connect failures during ConnectAsync are
    // surfaced through the usual exception channel and leave this task
    // pending; callers then rely on DisconnectedTask for the disconnect path.
    private readonly TaskCompletionSource _connectedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<Exception?> _initialHandshake =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<Exception?> _initialReplay =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _connectionStarted;
    private int _scrollbackHistoryRows;
    private bool _commandMarkHistory;
    private bool _programStatus;
    private bool _kittyKeyboard;
    private readonly Hmp1KeyboardControlStripper _legacyKeyboardStripper = new();
    private readonly Hmp1KeyboardControlStripper _rawKeyboardStripper = new();

    internal bool ConnectionStarted => Volatile.Read(ref _connectionStarted) != 0;
    /// <summary>
    /// Gets whether the remote producer owns protocol query responses.
    /// Always <see langword="true"/>, regardless of connection or primary role.
    /// </summary>
    public bool HandlesProtocolQueries => true;

    internal Task<Exception?> InitialHandshake => _initialHandshake.Task;
    internal Task<Exception?> InitialReplay => _initialReplay.Task;
    internal void CompleteInitialReplay(Exception? error) => _initialReplay.TrySetResult(error);
    Hmp1WorkloadAdapter IHmp1TerminalOutputSource.Hmp1Workload => this;
    ValueTask<Hmp1WorkloadOutput> IHmp1TerminalOutputSource.ReadTerminalOutputAsync(CancellationToken cancellationToken)
        => ReadTerminalOutputAsync(cancellationToken);

    /// <summary>
    /// Creates a muxer workload adapter from the supplied options bag.
    /// </summary>
    /// <param name="options">
    /// Transport (<see cref="Hmp1ClientOptions.StreamFactory"/>),
    /// optional <see cref="Hmp1ClientOptions.StreamTransform"/>,
    /// handshake hints, and event hooks.
    /// </param>
    /// <remarks>
    /// Most consumers should use the
    /// <see cref="Hmp1BuilderExtensions"/> family instead — the
    /// extensions construct and wire this adapter for you, and deliver
    /// an <see cref="IHmp1ConnectionHandle"/> via
    /// <see cref="Hmp1ClientOptions.OnConnected"/>. Construct this
    /// adapter directly only when you need to drive
    /// <see cref="ConnectAsync"/> before assembling the surrounding
    /// terminal builder (typically because the builder needs to read
    /// producer dimensions before <c>Build()</c>).
    /// </remarks>
    public Hmp1WorkloadAdapter(Hmp1ClientOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _localDisplayName = options.DisplayName ?? Hmp1Base36.GenerateDisplayName();
        // Wait (not DropOldest) so producer back-pressures over the wire when the
        // consumer is slow, instead of silently losing terminal output. Restored
        // from Hex1b PR #308 (Phase 9c) after the Phase 10 rewrite.
        _outputChannel = Channel.CreateBounded<Hmp1WorkloadOutput>(
            new BoundedChannelOptions(1000)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = false,
                SingleWriter = true
            });

        // Pre-populate adapter callback properties from the options bag.
        // Single assignment per property. Consumers who construct this
        // adapter directly may later compose additional handlers via
        // `+=` on the IHmp1ConnectionHandle properties — Hmp1AsyncCallback
        // iterates the invocation list so multicast composition behaves
        // exactly as a developer migrating from C# events would expect.
        OnConnected = options.OnConnected;
        OnRoleChanged = options.OnRoleChanged;
        OnPeerJoined = options.OnPeerJoined;
        OnPeerLeft = options.OnPeerLeft;
        OnRemoteResized = options.OnRemoteResized;
        OnDisconnected = options.OnDisconnected;
    }

    /// <summary>
    /// The display name this adapter sent in its
    /// <see cref="Hmp1FrameType.ClientHello"/> frame. If the caller
    /// did not supply one, this returns the auto-generated value.
    /// </summary>
    public string LocalDisplayName => _localDisplayName;

    /// <summary>
    /// The role hint this adapter sent in its ClientHello, or
    /// <see langword="null"/> if no hint was supplied.
    /// </summary>
    public Hmp1Role? DefaultRole => _options.DefaultRole;

    /// <summary>
    /// Gets the peer ID assigned by the server in the Hello frame.
    /// </summary>
    public string PeerId
    {
        get { lock (_stateLock) { return _peerId; } }
    }

    /// <summary>
    /// Gets the peer ID of the current primary peer, or <see langword="null"/>
    /// when no peer is primary.
    /// </summary>
    public string? PrimaryPeerId
    {
        get { lock (_stateLock) { return _primaryPeerId; } }
    }

    /// <summary>
    /// Gets whether this adapter is currently the primary peer.
    /// </summary>
    public bool IsPrimary
    {
        get { lock (_stateLock) { return _primaryPeerId != null && _primaryPeerId == _peerId; } }
    }

    /// <summary>
    /// Gets a snapshot of currently-connected peer roster (excluding self).
    /// </summary>
    public IReadOnlyList<PeerInfo> Peers
    {
        get { lock (_stateLock) { return [.. _peers]; } }
    }

    /// <summary>
    /// Gets the current PTY width as known to this adapter (updated on
    /// <see cref="Hmp1FrameType.RoleChange"/> and observed
    /// <see cref="Hmp1FrameType.Hello"/>).
    /// </summary>
    public int CurrentWidth
    {
        get { lock (_stateLock) { return _currentWidth; } }
    }

    /// <summary>
    /// Gets the current PTY height as known to this adapter.
    /// </summary>
    public int CurrentHeight
    {
        get { lock (_stateLock) { return _currentHeight; } }
    }

    /// <summary>
    /// Gets the remote terminal width reported in the Hello frame (preserved for
    /// source compatibility with single-head HMP1 callers).
    /// </summary>
    public int RemoteWidth => CurrentWidth;

    /// <summary>
    /// Gets the remote terminal height reported in the Hello frame (preserved for
    /// source compatibility with single-head HMP1 callers).
    /// </summary>
    public int RemoteHeight => CurrentHeight;

    /// <inheritdoc />
    public Func<CancellationToken, Task>? OnDisconnected { get; set; }

    /// <inheritdoc />
    public Func<Hmp1ConnectedEventArgs, CancellationToken, Task>? OnConnected { get; set; }

    /// <inheritdoc />
    public Func<RoleChangedEventArgs, CancellationToken, Task>? OnRoleChanged { get; set; }

    /// <inheritdoc />
    public Func<PeerJoinEventArgs, CancellationToken, Task>? OnPeerJoined { get; set; }

    /// <inheritdoc />
    public Func<PeerLeaveEventArgs, CancellationToken, Task>? OnPeerLeft { get; set; }

    /// <inheritdoc />
    public Func<RemoteResizedEventArgs, CancellationToken, Task>? OnRemoteResized { get; set; }

    /// <summary>
    /// Raised when the underlying transport closes. Required by the
    /// <see cref="IHex1bTerminalWorkloadAdapter"/> contract so the
    /// hosting <c>Hex1bTerminal</c> can observe workload exit. HMP1
    /// consumers that want async-callback semantics should set
    /// <see cref="OnDisconnected"/> instead — the event remains for
    /// the workload-adapter contract only.
    /// </summary>
    public event Action? Disconnected;

    /// <summary>
    /// Completes when the read pump has observed disconnection (clean
    /// transport close, stream error, or local disposal). Completed
    /// <em>before</em> the <see cref="OnDisconnected"/> callback is
    /// awaited so framework consumers that just want to know "the
    /// transport went away" do not get coupled to user-handler duration.
    /// </summary>
    /// <remarks>
    /// Used by <c>Hmp1BuilderExtensions.WithHmp1Client</c>'s internal
    /// <c>runCallback</c> as the "wait for disconnect" signal — replaces
    /// the previous pattern of subscribing to a multicast event, which
    /// is no longer available now that callbacks are async-callback
    /// properties.
    /// </remarks>
    public Task DisconnectedTask => _disconnectedTcs.Task;

    /// <summary>
    /// Completes when the HMP1 handshake (ClientHello → Hello → StateSync → ActivityState)
    /// has succeeded and the read pump has been started. Implements
    /// <see cref="IConnectableWorkloadAdapter.ConnectedTask"/>.
    /// </summary>
    public Task ConnectedTask => _connectedTcs.Task;

    /// <summary>
    /// True after the handshake completes and before the transport disconnects.
    /// Implements <see cref="IConnectableWorkloadAdapter.IsConnected"/>.
    /// </summary>
    public bool IsConnected => _connectedTcs.Task.IsCompletedSuccessfully && !_disconnectedTcs.Task.IsCompleted;

    /// <summary>
    /// Connects to the server, sends ClientHello, reads Hello, StateSync, and ActivityState,
    /// and starts the background read pump.
    /// </summary>
    /// <remarks>
    /// The supplied <paramref name="ct"/> is used only for the handshake. Once
    /// the handshake completes, the read pump's lifetime is tied exclusively
    /// to <see cref="DisposeAsync"/>. This avoids the historical foot-gun
    /// where a caller's <c>handshakeCts.CancelAfter(...)</c> would also tear
    /// down the read pump after the handshake had already succeeded.
    /// <para>
    /// This method has no presentation to consult, so it negotiates legacy keyboard
    /// input. Use the <c>WithHmp1Client</c> builder overloads to offer Kitty keyboard
    /// presentation for a host console or web terminal view.
    /// </para>
    /// </remarks>
    public Task ConnectAsync(CancellationToken ct) => ConnectForPresentationAsync(ct, requestKittyKeyboard: false);

    internal static bool IsBytePresentation(IHex1bTerminalPresentationAdapter? presentation) =>
        presentation is not null and not Hmp1PresentationAdapter and not ICellImpactAwarePresentationAdapter;

    /// <summary>
    /// Whether a viewer terminal presenting through <paramref name="presentation"/> can carry the
    /// producer's Kitty keyboard stacks to its user. A byte presentation must declare support
    /// (after raw-mode entry and console detection). An HWT1 view always can: the viewer terminal
    /// models the remote stacks, sends their flags in frame metadata and encodes browser keys from them.
    /// </summary>
    internal static bool CanPresentKittyKeyboard(IHex1bTerminalPresentationAdapter? presentation) =>
        presentation is Hwt1PresentationAdapter ||
        (presentation?.Capabilities.SupportsKittyKeyboard == true && IsBytePresentation(presentation));

    internal async Task ConnectForPresentationAsync(CancellationToken ct, bool requestKittyKeyboard)
    {
        Interlocked.Exchange(ref _connectionStarted, 1);
        try
        {
            await ConnectCoreAsync(ct, requestKittyKeyboard).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            _initialHandshake.TrySetResult(error);
            _outputChannel.Writer.TryComplete();
            while (_outputChannel.Reader.TryRead(out _)) { }
            _disconnectedTcs.TrySetResult();
            throw;
        }
    }

    private async Task ConnectCoreAsync(CancellationToken ct, bool requestKittyKeyboard)
    {
        var rawStream = await _options.StreamFactory(ct).ConfigureAwait(false);

        // Apply optional stream wrap (TLS, compression, framing) between
        // the raw transport and the HMP1 handshake. This is what makes
        // the EncryptedMuxerDemo "easy path" possible without forcing
        // the caller to write a custom StreamFactory.
        _stream = _options.StreamTransform is { } transform
            ? await transform(rawStream).ConfigureAwait(false)
            : rawStream;

        // Send ClientHello first. The producer reads this before sending its
        // Hello, so a slow server cannot deadlock here.
        var requestedHistoryRows = _options.ScrollbackHistoryRows;
        var requestedCommandMarks = _options.EnableCommandMarkHistory;
        await Hmp1Protocol.WriteClientHelloAsync(
            _stream,
            _localDisplayName,
            _options.DefaultRole?.ToWireString(),
            ct, requestedHistoryRows, requestedCommandMarks, programStatus: true, kittyKeyboard: requestKittyKeyboard).ConfigureAwait(false);

        // Read Hello frame
        var helloFrame = await Hmp1Protocol.ReadFrameAsync(_stream, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Server closed connection before Hello frame.");

        if (helloFrame.Type != Hmp1FrameType.Hello)
            throw new InvalidOperationException($"Expected Hello frame, got {helloFrame.Type}.");

        var hello = Hmp1Protocol.ParseHello(helloFrame.Payload);
        if (hello.ProgramStatusVersion != 0 && hello.ProgramStatusVersion != Hmp1ProgramStatusState.Version)
            throw new InvalidDataException("Server selected an unsupported program status capability.");
        _programStatus = hello.ProgramStatusVersion == Hmp1ProgramStatusState.Version;
        if (hello.KittyKeyboardVersion != 0 && hello.KittyKeyboardVersion != Hmp1Protocol.KittyKeyboardVersion)
            throw new InvalidDataException("Server selected an unsupported Kitty keyboard capability.");
        if (hello.KittyKeyboardVersion != 0 && !requestKittyKeyboard)
            throw new InvalidDataException("Server selected an unrequested Kitty keyboard capability.");
        _kittyKeyboard = hello.KittyKeyboardVersion == Hmp1Protocol.KittyKeyboardVersion;
        if (hello.CommandMarkHistoryVersion != 0)
        {
            if (!requestedCommandMarks || hello.CommandMarkHistoryVersion != Hmp1CommandMarkState.Version)
                throw new InvalidDataException("Server selected an unrequested command mark capability.");
            _commandMarkHistory = true;
        }
        if (hello.ScrollbackHistoryVersion != 0)
        {
            if (hello.ScrollbackHistoryVersion != Hmp1ScrollbackState.Version ||
                hello.ScrollbackHistoryRows <= 0 || hello.ScrollbackHistoryRows > requestedHistoryRows)
                throw new InvalidDataException("Server selected an unrequested scrollback history capability.");
            _scrollbackHistoryRows = hello.ScrollbackHistoryRows;
        }
        lock (_stateLock)
        {
            _peerId = hello.PeerId ?? string.Empty;
            _primaryPeerId = hello.PrimaryPeerId;
            _currentWidth = hello.Width;
            _currentHeight = hello.Height;
            if (hello.Peers is { } initialPeers)
            {
                foreach (var p in initialPeers)
                {
                    _peers.Add(new PeerInfo(p.PeerId, p.DisplayName));
                }
            }
        }

        // Read StateSync frame
        var syncFrame = await Hmp1Protocol.ReadFrameAsync(_stream, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Server closed connection before StateSync frame.");

        if (syncFrame.Type != Hmp1FrameType.StateSync)
            throw new InvalidOperationException($"Expected StateSync frame, got {syncFrame.Type}.");

        // Hello geometry must be applied before StateSync, even when the adapter
        // was connected before its consuming terminal was constructed.
        var activityState = await Hmp1Protocol.ReadActivityStateAsync(_stream, ct).ConfigureAwait(false);
        var programStatusState = _programStatus
            ? await Hmp1ProgramStatusState.ReadAsync(_stream, ct).ConfigureAwait(false)
            : null;
        var scrollbackState = _scrollbackHistoryRows > 0
            ? await Hmp1ScrollbackState.ReadAsync(_stream, _scrollbackHistoryRows, ct).ConfigureAwait(false)
            : null;
        var terminalState = CaptureTerminalState(connected: true);
        var commandMarkState = _commandMarkHistory
            ? await Hmp1CommandMarkState.ReadAsync(_stream, terminalState, scrollbackState, ct).ConfigureAwait(false)
            : null;
        _outputChannel.Writer.TryWrite(new(FilterProducerOutput(syncFrame.Payload, stateSync: true), terminalState,
            IsStateSync: true, ActivityState: activityState, ScrollbackState: scrollbackState,
            CommandMarkState: commandMarkState, ProgramStatusState: programStatusState));

        // Start the background read pump. Important: do NOT capture the caller-supplied
        // CancellationToken here. A "handshake timeout" CT must NOT keep cancelling
        // the read pump after the handshake has succeeded. The pump's lifetime is
        // owned by DisposeAsync (and DisposeAsync alone) via _readCts.
        _readCts = new CancellationTokenSource();
        _readTask = Task.Run(() => ReadPumpAsync(_readCts.Token));

        // Surface "handshake complete" to IConnectableWorkloadAdapter consumers
        // (e.g. PlaceholderWorkloadAdapter) before invoking the user's
        // OnConnected callback. This ordering matches DisconnectedTask, which
        // also fires before the user's OnDisconnected callback so framework
        // wrappers don't get coupled to user-handler duration.
        _connectedTcs.TrySetResult();
        _initialHandshake.TrySetResult(null);

        // Snapshot connected-state under the lock, raise the event without
        // holding it. Handlers run on the connecting thread and are
        // awaited inline so ConnectAsync only returns after they
        // complete (matches the previous synchronous-event semantic).
        if (OnConnected is not null)
        {
            string peerId;
            string? primaryPeerId;
            int width;
            int height;
            PeerInfo[] peers;
            lock (_stateLock)
            {
                peerId = _peerId;
                primaryPeerId = _primaryPeerId;
                width = _currentWidth;
                height = _currentHeight;
                peers = [.. _peers];
            }
            var args = new Hmp1ConnectedEventArgs(this, peerId, primaryPeerId, peers, width, height);
            await Hmp1AsyncCallback.InvokeAsync(OnConnected, args, ct).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public ValueTask<ReadOnlyMemory<byte>> ReadOutputAsync(CancellationToken ct = default)
    {
        if (_disposed)
            return new ValueTask<ReadOnlyMemory<byte>>(ReadOnlyMemory<byte>.Empty);

        return ReadOutputCoreAsync(ct);
    }

    private async ValueTask<ReadOnlyMemory<byte>> ReadOutputCoreAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var item = await ReadOutputItemCoreAsync(ct).ConfigureAwait(false);
            // Raw consumers cannot own a host keyboard entry, so they never receive
            // Kitty keyboard stack controls that could leak into their host.
            if (item.IsStateSync)
                _rawKeyboardStripper.Reset();
            var bytes = _rawKeyboardStripper.Process(item.Bytes);
            if (!bytes.IsEmpty)
                return bytes;
            if (_outputChannel.Reader.Completion.IsCompleted)
                return _rawKeyboardStripper.Finish();
        }
        return ReadOnlyMemory<byte>.Empty;
    }

    /// <summary>
    /// Whether the producer acknowledged Kitty keyboard presentation. When false,
    /// keyboard stack controls are removed from all producer output.
    /// </summary>
    internal bool KittyKeyboardNegotiated => _kittyKeyboard;

    private ReadOnlyMemory<byte> FilterProducerOutput(ReadOnlyMemory<byte> payload, bool stateSync)
    {
        if (_kittyKeyboard)
            return payload;
        if (stateSync)
            _legacyKeyboardStripper.Reset();
        return _legacyKeyboardStripper.Process(payload);
    }

    internal async ValueTask<Hmp1WorkloadOutput> ReadTerminalOutputAsync(CancellationToken ct)
    {
        var item = await ReadOutputItemCoreAsync(ct).ConfigureAwait(false);
        if (item.State is null && item.AnimationState is null && item.ProgramStatusState is null && item.Bytes.IsEmpty &&
            _outputChannel.Reader.Completion.IsCompleted && !_terminalDisconnectDelivered)
        {
            _terminalDisconnectDelivered = true;
            return new(default, CaptureTerminalState(connected: false), Source: this);
        }
        return item with { Source = this };
    }

    private Hmp1TerminalState CaptureTerminalState(bool connected)
    {
        lock (_stateLock)
        {
            return new(_peerId.Length == 0 ? null : _peerId,
                connected ? _primaryPeerId : null, _currentWidth, _currentHeight, connected);
        }
    }

    private async ValueTask<Hmp1WorkloadOutput> ReadOutputItemCoreAsync(CancellationToken ct)
    {
        try
        {
            if (!await _outputChannel.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
                return default;

            if (!_outputChannel.Reader.TryRead(out var first))
                return default;

            // Never coalesce across a terminal-state or animation checkpoint. Public callbacks
            // still run at receipt time; terminal state follows this ordered queue.
            if (first.State is not null || first.AnimationState is not null || first.ProgramStatusState is not null || first.IsStateSync ||
                !_outputChannel.Reader.TryPeek(out var next) || next.State is not null || next.AnimationState is not null ||
                next.ProgramStatusState is not null || next.IsStateSync)
                return first;

            var pending = new List<ReadOnlyMemory<byte>> { first.Bytes };
            var total = first.Bytes.Length;
            while (_outputChannel.Reader.TryPeek(out next) && next.State is null && next.AnimationState is null &&
                next.ProgramStatusState is null && !next.IsStateSync &&
                _outputChannel.Reader.TryRead(out var more))
            {
                pending.Add(more.Bytes);
                total += more.Bytes.Length;
            }

            var combined = new byte[total];
            var pos = 0;
            foreach (var chunk in pending)
            {
                chunk.Span.CopyTo(combined.AsSpan(pos));
                pos += chunk.Length;
            }
            return new(combined);
        }
        catch (OperationCanceledException) { }
        catch (ChannelClosedException) { }

        return default;
    }

    private readonly SemaphoreSlim _writeLock = new(1, 1);

    /// <inheritdoc />
    public async ValueTask WriteInputAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
    {
        if (_disposed || _stream is null) return;

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_disposed || _stream is null) return;
            await Hmp1Protocol.WriteFrameAsync(_stream, Hmp1FrameType.Input, data, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // Stream closed
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Sends a Resize frame to the producer when this adapter is the current
    /// primary; silently no-ops (with a debug-tracing line) otherwise.
    /// </summary>
    public async ValueTask ResizeAsync(int width, int height, CancellationToken ct = default)
    {
        if (_disposed || _stream is null) return;

        if (!IsPrimary)
        {
            Debug.WriteLine($"[Hmp1WorkloadAdapter] Suppressing Resize {width}x{height}: peer {PeerId} is not primary (primary={PrimaryPeerId ?? "<none>"}).");
            return;
        }

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_disposed || _stream is null) return;
            await Hmp1Protocol.WriteResizeAsync(_stream, width, height, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // Stream closed
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Asks the server to make this peer the primary at the supplied dimensions.
    /// The server always grants in this iteration; observe
    /// <see cref="IHmp1ConnectionHandle.OnRoleChanged"/>
    /// (or call <see cref="WaitForRoleAsync"/>) for the acknowledged transition.
    /// </summary>
    public async Task RequestPrimaryAsync(int cols, int rows, CancellationToken ct = default)
    {
        if (_disposed || _stream is null)
            throw new InvalidOperationException("Adapter is not connected.");

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_disposed || _stream is null)
                throw new InvalidOperationException("Adapter is not connected.");
            await Hmp1Protocol.WriteRequestPrimaryAsync(_stream, cols, rows, ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Waits up to <paramref name="timeout"/> for this adapter's
    /// <see cref="IsPrimary"/> to match <paramref name="primary"/>. Returns
    /// <see langword="true"/> on success, <see langword="false"/> on timeout.
    /// </summary>
    /// <remarks>
    /// Useful in tests to write
    /// <code>await adapter.RequestPrimaryAsync(...);
    /// var ok = await adapter.WaitForRoleAsync(primary: true, TimeSpan.FromSeconds(1), ct);</code>
    /// without busy-polling <see cref="IsPrimary"/>.
    /// </remarks>
    public async Task<bool> WaitForRoleAsync(bool primary, TimeSpan timeout, CancellationToken ct = default)
    {
        if (IsPrimary == primary) return true;

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<RoleChangedEventArgs, CancellationToken, Task> handler = (_, _) =>
        {
            if (IsPrimary == primary) tcs.TrySetResult(true);
            return Task.CompletedTask;
        };
        OnRoleChanged += handler;
        try
        {
            // Re-check after subscribing to close the race window.
            if (IsPrimary == primary) return true;

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);
            using var registration = timeoutCts.Token.Register(() => tcs.TrySetResult(false));

            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            OnRoleChanged -= handler;
        }
    }

    /// <summary>
    /// Background pump that reads frames from the server.
    /// </summary>
    private async Task ReadPumpAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && _stream is not null)
            {
                var maybeFrame = await Hmp1Protocol.ReadFrameAsync(_stream, ct).ConfigureAwait(false);
                if (maybeFrame is not { } frame)
                    break; // Server disconnected

                switch (frame.Type)
                {
                    case Hmp1FrameType.StateSync:
                        var activityState = await Hmp1Protocol.ReadActivityStateAsync(_stream, ct).ConfigureAwait(false);
                        var programStatusState = _programStatus
                            ? await Hmp1ProgramStatusState.ReadAsync(_stream, ct).ConfigureAwait(false)
                            : null;
                        var scrollbackState = _scrollbackHistoryRows > 0
                            ? await Hmp1ScrollbackState.ReadAsync(_stream, _scrollbackHistoryRows, ct).ConfigureAwait(false)
                            : null;
                        var terminalState = CaptureTerminalState(connected: true);
                        var commandMarkState = _commandMarkHistory
                            ? await Hmp1CommandMarkState.ReadAsync(_stream, terminalState, scrollbackState, ct).ConfigureAwait(false)
                            : null;
                        await _outputChannel.Writer.WriteAsync(
                            new(FilterProducerOutput(frame.Payload, stateSync: true), terminalState,
                                IsStateSync: true, ActivityState: activityState, ScrollbackState: scrollbackState,
                                CommandMarkState: commandMarkState, ProgramStatusState: programStatusState), ct).ConfigureAwait(false);
                        break;

                    case Hmp1FrameType.ProgramStatusState:
                        if (!_programStatus)
                            throw new InvalidDataException("Unnegotiated program status checkpoint.");
                        await _outputChannel.Writer.WriteAsync(
                            new(default, ProgramStatusState: Hmp1ProgramStatusState.Parse(frame.Payload)), ct).ConfigureAwait(false);
                        break;

                    case Hmp1FrameType.ScrollbackState:
                    case Hmp1FrameType.ScrollbackRows:
                    case Hmp1FrameType.CommandMarkState:
                        throw new InvalidDataException("Unexpected or unnegotiated scrollback checkpoint.");

                    case Hmp1FrameType.ActivityState:
                        throw new InvalidDataException("ActivityState checkpoint without StateSync.");

                    case Hmp1FrameType.Output:
                        // WriteAsync (not TryWrite) so the bounded channel back-pressures
                        // the network when the consumer is slow, instead of silently
                        // losing frames. Restored from Hex1b PR #308 (Phase 9c).
                        var output = FilterProducerOutput(frame.Payload, stateSync: false);
                        if (!output.IsEmpty)
                            await _outputChannel.Writer.WriteAsync(new(output), ct).ConfigureAwait(false);
                        break;

                    case Hmp1FrameType.KgpAnimationState:
                        var animationState = JsonSerializer.Deserialize(
                            frame.Payload.Span, Hmp1JsonContext.Default.Hmp1KgpAnimationState)
                            ?? throw new InvalidDataException("Missing KGP animation checkpoint.");
                        await _outputChannel.Writer.WriteAsync(
                            new(default, AnimationState: animationState), ct).ConfigureAwait(false);
                        break;

                    case Hmp1FrameType.Resize:
                        var (width, height) = Hmp1Protocol.ParseResize(frame.Payload);
                        bool resizeChanged;
                        bool resizeIsPrimary;
                        lock (_stateLock)
                        {
                            resizeChanged = _currentWidth != width || _currentHeight != height;
                            _currentWidth = width;
                            _currentHeight = height;
                            resizeIsPrimary = _primaryPeerId != null && _primaryPeerId == _peerId;
                        }
                        if (resizeChanged)
                        {
                            await _outputChannel.Writer.WriteAsync(
                                new(default, CaptureTerminalState(connected: true)), ct).ConfigureAwait(false);
                            await Hmp1AsyncCallback.InvokeAsync(
                                OnRemoteResized,
                                new RemoteResizedEventArgs(width, height, resizeIsPrimary),
                                ct).ConfigureAwait(false);
                        }
                        break;

                    case Hmp1FrameType.RoleChange:
                        await HandleRoleChangeAsync(frame.Payload, ct).ConfigureAwait(false);
                        break;

                    case Hmp1FrameType.PeerJoin:
                        await HandlePeerJoinAsync(frame.Payload, ct).ConfigureAwait(false);
                        break;

                    case Hmp1FrameType.PeerLeave:
                        await HandlePeerLeaveAsync(frame.Payload, ct).ConfigureAwait(false);
                        break;

                    case Hmp1FrameType.Exit:
                        // Server terminal has exited
                        await FinishLegacyOutputAsync(ct).ConfigureAwait(false);
                        return;
                }
            }
            await FinishLegacyOutputAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException or InvalidDataException)
        {
            Debug.WriteLine($"[Hmp1WorkloadAdapter] Read pump disconnected: {ex}");
        }
        finally
        {
            _outputChannel.Writer.TryComplete();
            // Complete the disconnect task BEFORE invoking the user
            // callback so framework consumers awaiting DisconnectedTask
            // don't get blocked behind a slow user OnDisconnected
            // handler. The TCS is one-shot — only the first disconnect
            // observation completes it.
            _disconnectedTcs.TrySetResult();
            // Fire the IHex1bTerminalWorkloadAdapter contract event so
            // the hosting Hex1bTerminal can react to workload exit.
            // Wrap in try/catch so a misbehaving subscriber can't
            // suppress the OnDisconnected callback below.
            try { Disconnected?.Invoke(); } catch { }
            // Pass CancellationToken.None: by this point _readCts has
            // (likely) been cancelled, and a naive handler that throws
            // on a cancelled token would skip the cleanup work the
            // disconnect callback exists to perform.
            await Hmp1AsyncCallback.InvokeAsync(OnDisconnected, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private async ValueTask FinishLegacyOutputAsync(CancellationToken ct)
    {
        if (!_kittyKeyboard && _legacyKeyboardStripper.HasPending)
            await _outputChannel.Writer.WriteAsync(new(_legacyKeyboardStripper.Finish()), ct).ConfigureAwait(false);
    }

    private async ValueTask HandleRoleChangeAsync(ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        var p = Hmp1Protocol.ParseRoleChange(payload);
        bool nowPrimary;
        bool previouslyPrimary;
        bool dimsChanged;
        lock (_stateLock)
        {
            previouslyPrimary = _primaryPeerId != null && _primaryPeerId == _peerId;
            _primaryPeerId = p.PrimaryPeerId;
            dimsChanged = _currentWidth != p.Width || _currentHeight != p.Height;
            _currentWidth = p.Width;
            _currentHeight = p.Height;
            nowPrimary = _primaryPeerId != null && _primaryPeerId == _peerId;
        }
        await _outputChannel.Writer.WriteAsync(
            new(default, CaptureTerminalState(connected: true)), ct).ConfigureAwait(false);
        await Hmp1AsyncCallback.InvokeAsync(
            OnRoleChanged,
            new RoleChangedEventArgs(p.PrimaryPeerId, p.Width, p.Height, p.Reason, previouslyPrimary, nowPrimary),
            ct).ConfigureAwait(false);
        if (dimsChanged)
        {
            await Hmp1AsyncCallback.InvokeAsync(
                OnRemoteResized,
                new RemoteResizedEventArgs(p.Width, p.Height, nowPrimary),
                ct).ConfigureAwait(false);
        }
    }

    private async ValueTask HandlePeerJoinAsync(ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        var p = Hmp1Protocol.ParsePeerJoin(payload);
        lock (_stateLock)
        {
            _peers.Add(new PeerInfo(p.PeerId, p.DisplayName));
        }
        await Hmp1AsyncCallback.InvokeAsync(
            OnPeerJoined,
            new PeerJoinEventArgs(p.PeerId, p.DisplayName),
            ct).ConfigureAwait(false);
    }

    private async ValueTask HandlePeerLeaveAsync(ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        var p = Hmp1Protocol.ParsePeerLeave(payload);
        lock (_stateLock)
        {
            for (var i = _peers.Count - 1; i >= 0; i--)
            {
                if (_peers[i].PeerId == p.PeerId)
                {
                    _peers.RemoveAt(i);
                }
            }
        }
        await Hmp1AsyncCallback.InvokeAsync(
            OnPeerLeft,
            new PeerLeaveEventArgs(p.PeerId),
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _initialHandshake.TrySetResult(new ObjectDisposedException(nameof(Hmp1WorkloadAdapter)));
        _initialReplay.TrySetResult(new ObjectDisposedException(nameof(Hmp1WorkloadAdapter)));

        // Detect dispose-from-callback: a user handler running on the
        // read pump that calls back into us (e.g.
        // OnRoleChanged = async (e, ct) => await connection.DisposeAsync())
        // would otherwise deadlock waiting on _readTask, which is the
        // task currently executing the callback. Cancel the pump but
        // don't wait for it — the pump will unwind naturally after the
        // callback returns and the next ReadFrameAsync observes
        // cancellation.
        var fromCallback = Hmp1CallbackContext.InCallback;

        if (_readCts is not null)
        {
            await _readCts.CancelAsync().ConfigureAwait(false);
            if (!fromCallback)
            {
                try
                {
                    if (_readTask is not null)
                        await _readTask.ConfigureAwait(false);
                }
                catch (OperationCanceledException) { }
            }
            // Defer Dispose until the pump has actually finished if
            // we're being called from outside it; otherwise the pump's
            // CT.IsCancellationRequested check already saw the cancel
            // signal and the CTS can be disposed by whoever finally
            // does a non-callback Dispose.
            if (!fromCallback)
            {
                _readCts.Dispose();
            }
        }

        if (_stream is not null && !fromCallback)
        {
            await _stream.DisposeAsync().ConfigureAwait(false);
        }

        _outputChannel.Writer.TryComplete();
        // Ordinary EOF leaves the final output available to the terminal. Explicit
        // disposal ends that contract and must release unread replay/pixel payloads.
        while (_outputChannel.Reader.TryRead(out _)) { }
    }
}
