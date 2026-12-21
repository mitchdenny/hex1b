using System.Buffers;
using System.Text;
using System.Threading.Channels;
using System.Globalization;
using System.Diagnostics.CodeAnalysis;
using Hex1b.Input;
using Hex1b.Tokens;

namespace Hex1b;

/// <summary>
/// Workload adapter for Hex1bApp TUI applications.
/// Bridges the raw byte interface of <see cref="IHex1bTerminalWorkloadAdapter"/>
/// with the higher-level APIs that Hex1bApp needs.
/// </summary>
/// <remarks>
/// <para>
/// This adapter has two faces:
/// <list type="bullet">
///   <item>Terminal side: Implements <see cref="IHex1bTerminalWorkloadAdapter"/> for Hex1bTerminal</item>
///   <item>App side: Provides <see cref="Write(string)"/>, <see cref="InputEvents"/>, etc. for Hex1bApp</item>
/// </list>
/// </para>
/// <para>
/// Data flow:
/// <list type="bullet">
///   <item>App calls Write() → bytes queued → Terminal calls ReadOutputAsync()</item>
///   <item>Terminal calls WriteInputEventAsync() → App reads InputEvents</item>
/// </list>
/// </para>
/// <para>
/// When the host declares <see cref="TerminalCapabilities.SupportsKittyKeyboard"/>,
/// raw ingress buffers fragmented UTF-8 and escape sequences. A lone Escape or
/// Alt+[ is resolved after 50 ms. Malformed or oversized control sequences are
/// discarded rather than replayed as shortcuts, and bracketed paste contents
/// are treated as text. Without that declaration, raw input is decoded one
/// Unicode scalar at a time as before.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// await using var terminal = Hex1bTerminal.CreateBuilder()
///     .WithHex1bApp(ctx =&gt; ctx.Text("Hello")).Build();
/// await terminal.RunAsync();
/// </code>
/// </example>
public sealed class Hex1bAppWorkloadAdapter : IHex1bAppTerminalWorkloadAdapter, IHex1bTerminalTokenWorkloadAdapter, IRepaintableWorkloadAdapter, IDisposable
{
    private readonly Channel<WorkloadOutputItem> _outputChannel;
    private readonly Channel<Hex1bEvent> _inputChannel;
    private readonly ChannelReader<Hex1bEvent> _inputReader;
    private readonly SemaphoreSlim _rawInputWriteLock = new(1, 1);
    private byte[] _pendingLegacyRawInput = [];
    private readonly Decoder _rawInputDecoder = Encoding.UTF8.GetDecoder();
    private readonly InputSequenceParser _rawInputParser = new();
    private PasteContext? _rawPaste;
    private ITimer? _rawInputTimer;
    private int _rawInputGeneration;
    internal TimeProvider RawInputTimeProvider { get; set; } = TimeProvider.System;
    private readonly IHex1bTerminalPresentationAdapter? _presentationAdapter;
    private readonly TerminalCapabilities? _staticCapabilities;
    private int _width;
    private int _height;
    private volatile bool _disposed;
    internal bool IsDisposed => _disposed;
    private bool _inTuiMode;
    private volatile bool _kittyKeyboardPushed;
    private const KittyKeyboardFlags UnconfirmedKeyboardFlags = (KittyKeyboardFlags)(-1);
    private volatile KittyKeyboardFlags _reportedKeyboardFlags = UnconfirmedKeyboardFlags;
    private const KittyKeyboardFlags ReleaseReportingFlags =
        KittyKeyboardFlags.ReportEventTypes | KittyKeyboardFlags.ReportAllKeysAsEscapeCodes;
    private static readonly string KittyKeyboardPush = FormattableString.Invariant($"\x1b[>{(int)KittyKeyboardFlags.All}u");
    private readonly object _sourceReportingLock = new();
    private bool? _inputSourceReportsKeyReleases;
    private Action<bool?>? _sourceReportingHandler;
    private bool _dimensionsInitialized;
    private int _outputQueueDepth; // Manual tracking since unbounded channels don't support Count
    private readonly int _maxQueuedOutputItems;
    // Counts ReadOutputItemAsync dequeues, claimed before TryRead so a drain observer
    // never sees an item that has left the channel but not yet reached its reader.
    private int _asyncOutputReadClaims;

    internal int AsyncOutputReadClaims => Volatile.Read(ref _asyncOutputReadClaims);

    internal bool HasQueuedOutput => _outputChannel.Reader.CanCount
        ? _outputChannel.Reader.Count > 0
        : Volatile.Read(ref _outputQueueDepth) > 0;

    internal void SetInputSourceReportingHandler(Action<bool?>? handler)
    {
        lock (_sourceReportingLock)
        {
            _sourceReportingHandler = handler;
            handler?.Invoke(_inputSourceReportsKeyReleases);
        }
    }

    internal void ClearKeyboardReporting(bool? reportsReleases)
    {
        lock (_sourceReportingLock)
        {
            _reportedKeyboardFlags = UnconfirmedKeyboardFlags;
            _kittyKeyboardPushed = false;
            Interlocked.Increment(ref _keyboardQueryEpoch);
            _inputChannel.Writer.TryWrite(new SourceReportingChange(reportsReleases));
        }
    }

    internal bool? ConfirmedEnhancedInput => _reportedKeyboardFlags is var flags && flags != UnconfirmedKeyboardFlags
        ? (flags & KittyKeyboardFlags.All) != KittyKeyboardFlags.None : null;

    // Each push/query gets a new epoch carried on its output item. An effective-flags
    // report only confirms that epoch when its input arrived after the query left this
    // adapter (raw ingress) or began reaching the presentation (terminal ingress).
    // Kitty reports carry no request ID, so a stale reply that arrives only after the
    // actual query is indistinguishable from the genuine one.
    private int _keyboardQueryEpoch;
    private int _dequeuedKeyboardQueryEpoch;
    private int _pendingRawInputQueryEpoch;

    internal int DequeuedKeyboardQueryEpoch => Volatile.Read(ref _dequeuedKeyboardQueryEpoch);

    private void OnOutputDequeued(in WorkloadOutputItem item)
    {
        if (item.KeyboardQueryEpoch != 0)
            Volatile.Write(ref _dequeuedKeyboardQueryEpoch, item.KeyboardQueryEpoch);
    }

    internal bool ObserveKeyboardReport(AnsiToken token, int inputQueryEpoch)
    {
        if (token is not UnrecognizedSequenceToken { Sequence: var sequence } ||
            !sequence.StartsWith("\x1b[?", StringComparison.Ordinal) || !sequence.EndsWith('u'))
            return false;
        if (inputQueryEpoch != 0 && sequence.Length > 4 &&
            int.TryParse(sequence.AsSpan(3, sequence.Length - 4), NumberStyles.None,
                CultureInfo.InvariantCulture, out var value) && value is >= 0 and <= 127)
        {
            lock (_sourceReportingLock)
            {
                if (!_disposed && _kittyKeyboardPushed && inputQueryEpoch == Volatile.Read(ref _keyboardQueryEpoch))
                {
                    var flags = (KittyKeyboardFlags)value;
                    _reportedKeyboardFlags = flags;
                    _inputChannel.Writer.TryWrite(new SourceReportingChange(
                        (flags & ReleaseReportingFlags) == ReleaseReportingFlags));
                }
            }
        }
        return true;
    }

    private sealed record SourceReportingChange(bool? ReportsReleases) : Hex1bEvent;

    // Apply capability epochs on the consumer side, in order with the keys they
    // describe. A queued legacy press must not inherit a later negotiation.
    private sealed class SourceReportingReader(Hex1bAppWorkloadAdapter owner) : ChannelReader<Hex1bEvent>
    {
        public override Task Completion => owner._inputChannel.Reader.Completion;
        public override bool CanPeek => owner._inputChannel.Reader.CanPeek;
        public override ValueTask<bool> WaitToReadAsync(CancellationToken cancellationToken = default)
            => owner._inputChannel.Reader.WaitToReadAsync(cancellationToken);

        public override bool TryPeek([MaybeNullWhen(false)] out Hex1bEvent item)
        {
            while (owner._inputChannel.Reader.TryPeek(out item))
            {
                if (item is not SourceReportingChange change)
                    return true;
                if (owner._inputChannel.Reader.TryRead(out _))
                    Apply(change);
            }
            return false;
        }

        public override bool TryRead([MaybeNullWhen(false)] out Hex1bEvent item)
        {
            while (owner._inputChannel.Reader.TryRead(out item))
            {
                if (item is not SourceReportingChange change)
                    return true;
                Apply(change);
            }
            item = null;
            return false;
        }

        private void Apply(SourceReportingChange change)
        {
            lock (owner._sourceReportingLock)
            {
                owner._inputSourceReportsKeyReleases = change.ReportsReleases;
                owner._sourceReportingHandler?.Invoke(change.ReportsReleases);
            }
        }
    }

    /// <summary>
    /// Optional diagnostic tree provider for MCP diagnostics.
    /// Set by Hex1bApp when it starts running.
    /// </summary>
    internal Diagnostics.IDiagnosticTreeProvider? DiagnosticTreeProvider { get; set; }

    // Callback installed by Hex1bApp.RunAsync so an outer multiplexer
    // (e.g. PlaceholderWorkloadAdapter) can ask the app to drop diff
    // state and emit a full screen on the next frame. Null until the
    // owning Hex1bApp has started running.
    private Action? _repaintRequestHandler;

    /// <summary>
    /// Installs the callback invoked by <see cref="RequestFullRepaint"/>.
    /// Owned by <see cref="Hex1bApp"/>; set once when the app starts and
    /// cleared on dispose. Internal because the wiring is between the
    /// adapter and its owning Hex1bApp — external callers should go
    /// through <see cref="IRepaintableWorkloadAdapter.RequestFullRepaint"/>.
    /// </summary>
    internal void SetRepaintRequestHandler(Action? handler) => _repaintRequestHandler = handler;

    /// <inheritdoc />
    public void RequestFullRepaint() => _repaintRequestHandler?.Invoke();
    
    /// <summary>
    /// When true, Hex1bApp collects per-node timing metrics during reconcile and render.
    /// Set by the terminal builder when WithDiagnostics() is applied.
    /// </summary>
    internal bool DiagnosticTimingEnabled { get; set; }

    /// <summary>
    /// When true, <see cref="EnterTuiMode"/> emits the DECSET sequences to enable mouse
    /// tracking (1003) and SGR coordinates (1006), and <see cref="ExitTuiMode"/> emits
    /// the matching DECRST sequences. When false (default) the mouse-enable bytes are
    /// suppressed even if <see cref="TerminalCapabilities.SupportsMouse"/> is true.
    /// <para>
    /// This is important when the adapter is composed inside a host terminal
    /// (for example, as the placeholder inside a <c>TerminalWidget</c>) — unconditional
    /// mouse-enable would flip the host's mouse-tracking flag, which would then forward
    /// host mouse events into the embedded workload even after a later swap that has
    /// no opportunity to emit a DECRST.
    /// </para>
    /// Set by <see cref="Hex1bApp"/> from its <see cref="Hex1bAppOptions.EnableMouse"/>.
    /// </summary>
    public bool EnableMouse { get; set; }

    /// <summary>
    /// Creates a new app workload adapter.
    /// </summary>
    /// <param name="capabilities">Terminal capabilities. If null, defaults with full support.</param>
    /// <param name="maxQueuedOutputItems">
    /// Maximum number of pending output items (frame buffers, control sequences, etc.) the
    /// adapter will buffer before applying backpressure. <c>0</c> (default) means unbounded —
    /// producers never block, at the cost of unbounded memory growth if a slow consumer falls
    /// behind. A small positive value (e.g. <c>8</c>) caps memory and makes the render loop's
    /// effective frame rate track the consumer's drain rate. Drop semantics are deliberately
    /// not offered: each output item carries an incremental diff, so dropping a queued item
    /// would desynchronise the host terminal's surface state.
    /// </param>
    /// <remarks>
    /// Dimensions are set by the terminal via <see cref="ResizeAsync"/>.
    /// Initial dimensions default to 0x0 until the terminal notifies.
    /// </remarks>
    public Hex1bAppWorkloadAdapter(TerminalCapabilities? capabilities = null, int maxQueuedOutputItems = 0)
    {
        if (maxQueuedOutputItems < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxQueuedOutputItems), "Must be >= 0.");
        }
        ThrowIfBoundedChannelOnBrowser(maxQueuedOutputItems);

        _width = 0;
        _height = 0;
        _maxQueuedOutputItems = maxQueuedOutputItems;
        _staticCapabilities = capabilities ?? new TerminalCapabilities
        {
            SupportsMouse = true,
            Supports256Colors = true,
            SupportsTrueColor = true,
            SupportsStyledUnderlines = true,
            SupportsUnderlineColor = true,
        };

        _outputChannel = CreateOutputChannel(maxQueuedOutputItems);

        _inputChannel = Channel.CreateUnbounded<Hex1bEvent>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });
        _inputReader = new SourceReportingReader(this);
    }

    /// <summary>
    /// Creates a new app workload adapter connected to a presentation adapter.
    /// </summary>
    /// <param name="presentationAdapter">The presentation adapter to delegate capabilities to.</param>
    /// <param name="maxQueuedOutputItems">
    /// See <see cref="Hex1bAppWorkloadAdapter(TerminalCapabilities?, int)"/>.
    /// </param>
    /// <remarks>
    /// When a presentation adapter is provided, capabilities are read live from it,
    /// allowing updates to cell dimensions (e.g., after resize) to be reflected.
    /// </remarks>
    public Hex1bAppWorkloadAdapter(IHex1bTerminalPresentationAdapter presentationAdapter, int maxQueuedOutputItems = 0)
    {
        if (maxQueuedOutputItems < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxQueuedOutputItems), "Must be >= 0.");
        }
        ThrowIfBoundedChannelOnBrowser(maxQueuedOutputItems);

        _width = 0;
        _height = 0;
        _maxQueuedOutputItems = maxQueuedOutputItems;
        _presentationAdapter = presentationAdapter;
        _staticCapabilities = null;

        _outputChannel = CreateOutputChannel(maxQueuedOutputItems);

        _inputChannel = Channel.CreateUnbounded<Hex1bEvent>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });
        _inputReader = new SourceReportingReader(this);
    }

    private static Channel<WorkloadOutputItem> CreateOutputChannel(int maxQueuedOutputItems)
    {
        if (maxQueuedOutputItems > 0)
        {
            return Channel.CreateBounded<WorkloadOutputItem>(new BoundedChannelOptions(maxQueuedOutputItems)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
                // SingleWriter intentionally false: clipboard/paste/exit paths may
                // write from threads other than the render loop.
                SingleWriter = false,
            });
        }

        return Channel.CreateUnbounded<WorkloadOutputItem>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
        });
    }

    /// <summary>
    /// Single-threaded WebAssembly cannot recover from the bounded-channel
    /// backpressure path in <see cref="EnqueueOutput"/>: that path blocks the
    /// producer with <c>writeTask.AsTask().GetAwaiter().GetResult()</c>, and the
    /// only thread that could drain the channel is the same one that's being
    /// blocked, so it deadlocks. Surface this as a clear construction-time error
    /// on browser hosts instead of an opaque hang at runtime.
    /// </summary>
    private static void ThrowIfBoundedChannelOnBrowser(int maxQueuedOutputItems)
    {
        if (maxQueuedOutputItems > 0 && OperatingSystem.IsBrowser())
        {
            throw new PlatformNotSupportedException(
                "Hex1bAppWorkloadAdapter does not support a bounded output channel " +
                "(maxQueuedOutputItems > 0) on browser/WebAssembly hosts. The bounded " +
                "backpressure path performs a sync-over-async wait that deadlocks " +
                "single-threaded WASM. Use the default (0, unbounded) on browser.");
        }
    }

    // ========================================
    // App-side APIs (used by Hex1bApp)
    // ========================================

    /// <summary>
    /// Write ANSI-encoded output to the terminal.
    /// </summary>
    public void Write(string text)
    {
        if (_disposed) return;
        var bytes = Encoding.UTF8.GetBytes(text);
        EnqueueOutput(new WorkloadOutputItem(bytes, Tokens: null));
    }

    /// <summary>
    /// Write raw bytes to the terminal.
    /// </summary>
    public void Write(ReadOnlySpan<byte> data)
    {
        if (_disposed) return;
        EnqueueOutput(new WorkloadOutputItem(data.ToArray(), Tokens: null));
    }

    /// <summary>
    /// Write raw bytes to the terminal without forcing a copy.
    /// </summary>
    public void Write(ReadOnlyMemory<byte> data)
    {
        if (_disposed) return;
        EnqueueOutput(new WorkloadOutputItem(data, Tokens: null));
    }

    internal async ValueTask WriteRawAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        await _outputChannel.Writer.WriteAsync(
            new WorkloadOutputItem(data, Tokens: null), cancellationToken).ConfigureAwait(false);
        Interlocked.Increment(ref _outputQueueDepth);
    }

    /// <summary>
    /// Writes output with an already-tokenized representation to avoid terminal-side UTF-8 decode + tokenization.
    /// </summary>
    /// <param name="tokens">The tokens to ship to the consumer.</param>
    /// <param name="bytes">The serialised bytes of <paramref name="tokens"/>.</param>
    /// <param name="pooledBuffer">
    /// Optional array rented from <see cref="System.Buffers.ArrayPool{T}.Shared"/> that backs
    /// <paramref name="bytes"/>. When provided, the consumer side returns it to the pool after
    /// processing the item. If the write fails (channel closed), the buffer is returned here so
    /// callers don't have to worry about double-free.
    /// </param>
    /// <param name="pooledTokens">
    /// Optional list backing <paramref name="tokens"/> that should be returned to a pool after
    /// the consumer has finished with it. <paramref name="pooledTokensReturn"/> is the callback
    /// the consumer invokes to return it. Both must be supplied together or both null.
    /// </param>
    /// <param name="pooledTokensReturn">See <paramref name="pooledTokens"/>.</param>
    /// <param name="cancellationToken">Cancellation token for awaiting backpressure.</param>
    /// <returns>
    /// A completed <see cref="ValueTask"/> when the item was enqueued without contention;
    /// otherwise a task that completes once backpressure has cleared. The hot path
    /// (unbounded channel or bounded channel with capacity) allocates no async state machine.
    /// </returns>
    internal ValueTask WriteTokensWithBytesAsync(
        IReadOnlyList<AnsiToken> tokens,
        ReadOnlyMemory<byte> bytes,
        byte[]? pooledBuffer = null,
        List<AnsiToken>? pooledTokens = null,
        Action<List<AnsiToken>>? pooledTokensReturn = null,
        CancellationToken cancellationToken = default)
    {
        var item = new WorkloadOutputItem(bytes, tokens)
        {
            PooledBuffer = pooledBuffer,
            PooledTokens = pooledTokens,
            PooledTokensReturn = pooledTokensReturn,
        };
        if (_disposed)
        {
            ReturnPooledResources(item);
            return ValueTask.CompletedTask;
        }
        return EnqueueOutputAsync(item, cancellationToken);
    }

    /// <summary>
    /// Centralised enqueue for output items. Handles the bounded-channel
    /// backpressure case (block the producer until a slot frees) and ensures
    /// pooled resources carried by the item are returned to their pools on
    /// any failure path so callers can't leak them.
    /// </summary>
    private void EnqueueOutput(WorkloadOutputItem item)
    {
        // Fast path: unbounded channel always accepts; bounded channel
        // accepts when capacity is available.
        if (_outputChannel.Writer.TryWrite(item))
        {
            Interlocked.Increment(ref _outputQueueDepth);
            return;
        }

        // Slow path: bounded channel is full. Block the producer until a
        // slot frees. This is the deliberate backpressure: if the consumer
        // can't keep up, the producer's effective frame rate falls to match
        // the consumer's drain rate, which is exactly what we want.
        //
        // sync-over-async is acceptable here: the producer is the render
        // loop (or a control-sequence writer), already inside a Task-based
        // async chain, and slowing it down is the goal.
        try
        {
            var writeTask = _outputChannel.Writer.WriteAsync(item);
            if (!writeTask.IsCompletedSuccessfully)
                writeTask.AsTask().GetAwaiter().GetResult();
            Interlocked.Increment(ref _outputQueueDepth);
        }
        catch (ChannelClosedException)
        {
            // Channel completed while we were waiting; return pooled
            // resources so they aren't leaked.
            ReturnPooledResources(item);
        }
        catch (InvalidOperationException)
        {
            // Same: channel may surface a writer-completed state as IOE.
            ReturnPooledResources(item);
        }
    }

    private static void ReturnPooledResources(WorkloadOutputItem item)
    {
        if (item.PooledBuffer is not null)
            System.Buffers.ArrayPool<byte>.Shared.Return(item.PooledBuffer);
        if (item.PooledTokens is not null && item.PooledTokensReturn is not null)
            item.PooledTokensReturn(item.PooledTokens);
    }

    /// <summary>
    /// Async counterpart of <see cref="EnqueueOutput"/>. Awaits a slot instead of
    /// blocking the producer thread when the bounded channel is full — required by
    /// callers hosted under single-threaded sync contexts where sync-over-async would
    /// deadlock.
    /// </summary>
    private async ValueTask EnqueueOutputAsync(WorkloadOutputItem item, CancellationToken cancellationToken)
    {
        if (_outputChannel.Writer.TryWrite(item))
        {
            Interlocked.Increment(ref _outputQueueDepth);
            return;
        }

        try
        {
            await _outputChannel.Writer.WriteAsync(item, cancellationToken).ConfigureAwait(false);
            Interlocked.Increment(ref _outputQueueDepth);
        }
        catch (ChannelClosedException)
        {
            ReturnPooledResources(item);
        }
        catch (InvalidOperationException)
        {
            ReturnPooledResources(item);
        }
        catch (OperationCanceledException)
        {
            ReturnPooledResources(item);
            throw;
        }
    }

    /// <summary>
    /// Flush any buffered output.
    /// </summary>
    public void Flush()
    {
        // Channel-based, no buffering needed
    }

    internal void CompleteOutput()
    {
        _outputChannel.Writer.TryComplete();
    }

    /// <summary>
    /// Channel of parsed input events from the terminal.
    /// </summary>
    public ChannelReader<Hex1bEvent> InputEvents => _inputReader;

    /// <summary>
    /// Current terminal width.
    /// </summary>
    public int Width => _width;

    /// <summary>
    /// Current terminal height.
    /// </summary>
    public int Height => _height;

    /// <summary>
    /// Terminal capabilities. Returns live capabilities from presentation adapter if available,
    /// otherwise returns the static capabilities provided at construction.
    /// </summary>
    public TerminalCapabilities Capabilities => 
        _presentationAdapter?.Capabilities ?? _staticCapabilities ?? TerminalCapabilities.Modern;
    
    /// <summary>
    /// Gets the number of output items waiting to be consumed by the terminal.
    /// Can be used to detect back pressure and adjust input processing accordingly.
    /// </summary>
    public int OutputQueueDepth => _outputQueueDepth;

    /// <summary>
    /// Enter TUI mode. Writes standard ANSI sequences for alternate screen, hide cursor, enable mouse.
    /// </summary>
    public void EnterTuiMode()
    {
        if (_disposed || _inTuiMode) return;

        // Standard TUI mode sequences
        var sb = new StringBuilder();
        sb.Append("\x1b[?1049h");  // Enter alternate screen
        sb.Append("\x1b[?25l");    // Hide cursor
        if (EnableMouse && Capabilities.SupportsMouse)
        {
            sb.Append("\x1b[?1003h");  // Enable mouse tracking
            sb.Append("\x1b[?1006h");  // SGR mouse mode
        }
        if (Capabilities.SupportsBracketedPaste)
        {
            sb.Append("\x1b[?2004h");  // Enable bracketed paste mode
        }
        var pushKeyboard = Capabilities.SupportsKittyKeyboard;
        if (pushKeyboard)
            sb.Append(KittyKeyboardPush).Append("\x1b[?u");
        var queryEpoch = Interlocked.Increment(ref _keyboardQueryEpoch);
        _kittyKeyboardPushed = pushKeyboard;
        _reportedKeyboardFlags = UnconfirmedKeyboardFlags;
        try
        {
            if (!_disposed)
                EnqueueOutput(new WorkloadOutputItem(Encoding.UTF8.GetBytes(sb.ToString()), Tokens: null)
                {
                    KeyboardQueryEpoch = pushKeyboard ? queryEpoch : 0
                });
        }
        catch
        {
            _kittyKeyboardPushed = false;
            throw;
        }
        _inTuiMode = true;
    }

    /// <summary>
    /// Exit TUI mode. Restores terminal state.
    /// </summary>
    public void ExitTuiMode()
    {
        if (!_inTuiMode) return;
        var sb = new StringBuilder();
        var popKeyboard = _kittyKeyboardPushed;
        if (popKeyboard)
            sb.Append("\x1b[<u");
        if (Capabilities.SupportsBracketedPaste)
        {
            sb.Append("\x1b[?2004l");  // Disable bracketed paste mode
        }
        if (EnableMouse && Capabilities.SupportsMouse)
        {
            sb.Append("\x1b[?1006l");  // Disable SGR mouse mode
            sb.Append("\x1b[?1003l");  // Disable mouse tracking
        }
        sb.Append("\x1b[0m");      // Reset text attributes (prevents inverted text from leaking)
        sb.Append("\x1b[?25h");    // Show cursor
        sb.Append("\x1b[?1049l");  // Exit alternate screen
        if (popKeyboard)
        {
            ClearKeyboardReporting(false);
            if (!_disposed)
                EnqueueOutput(new WorkloadOutputItem(Encoding.UTF8.GetBytes(sb.ToString()), Tokens: null)
                {
                    PopsAppKeyboard = true
                });
        }
        else
        {
            Write(sb.ToString());
        }
        _inTuiMode = false;
    }

    /// <summary>
    /// Clear the screen.
    /// </summary>
    public void Clear()
    {
        Write("\x1b[2J\x1b[H");
    }

    /// <summary>
    /// Set the cursor position.
    /// </summary>
    public void SetCursorPosition(int left, int top)
    {
        Write($"\x1b[{top + 1};{left + 1}H");
    }

    // ========================================
    // Terminal-side APIs (IHex1bTerminalWorkloadAdapter)
    // ========================================

    /// <summary>
    /// Tries to read output without blocking. Returns true if data was available.
    /// </summary>
    /// <param name="data">The output data if available, or empty if not.</param>
    /// <returns>True if data was available, false otherwise.</returns>
    public bool TryReadOutput(out ReadOnlyMemory<byte> data)
    {
        data = ReadOnlyMemory<byte>.Empty;
        
        if (_outputChannel.Reader.TryRead(out var item))
        {
            Interlocked.Decrement(ref _outputQueueDepth);
            OnOutputDequeued(item);
            data = item.Bytes;
            return true;
        }
        return false;
    }
    
    internal bool TryReadOutputItem(out WorkloadOutputItem item)
    {
        item = default;

        if (_outputChannel.Reader.TryRead(out item))
        {
            Interlocked.Decrement(ref _outputQueueDepth);
            OnOutputDequeued(item);
            return true;
        }
        
        return false;
    }

    /// <inheritdoc />
    public async ValueTask<ReadOnlyMemory<byte>> ReadOutputAsync(CancellationToken ct = default)
    {
        var item = await ReadOutputItemAsync(ct);
        return item.Bytes;
    }

    /// <inheritdoc />
    public async ValueTask<WorkloadOutputItem> ReadOutputItemAsync(CancellationToken ct = default)
    {
        try
        {
            if (await _outputChannel.Reader.WaitToReadAsync(ct))
            {
                Interlocked.Increment(ref _asyncOutputReadClaims);
                if (_outputChannel.Reader.TryRead(out var item))
                {
                    Interlocked.Decrement(ref _outputQueueDepth);
                    OnOutputDequeued(item);
                    return item;
                }
                Interlocked.Decrement(ref _asyncOutputReadClaims);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
        catch (ChannelClosedException)
        {
            // Channel completed
        }

        return default;
    }

    /// <inheritdoc />
    public async ValueTask WriteInputAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
    {
        if (_disposed) return;

        // Wrappers can deliver raw input even though this adapter requests events.
        // Serialize decoding and delivery so split UTF-8 survives concurrent writes.
        // Bytes handed over before the current query left the output queue cannot
        // be its reply, however long they wait for the lock.
        var queryEpoch = DequeuedKeyboardQueryEpoch;
        await _rawInputWriteLock.WaitAsync(ct);
        try
        {
            if (_disposed) return;
            if (!Capabilities.SupportsKittyKeyboard || _pendingLegacyRawInput.Length > 0)
            {
                foreach (var evt in DecodeLegacyRawInput(data))
                    await _inputChannel.Writer.WriteAsync(evt, ct);
                return;
            }
            _rawInputGeneration++;
            _rawInputTimer?.Dispose();
            _rawInputTimer = null;
            var chars = new char[_rawInputDecoder.GetCharCount(data.Span, flush: false)];
            var count = _rawInputDecoder.GetChars(data.Span, chars, flush: false);
            // A sequence completed here may have started before the query was dequeued,
            // so it keeps its first fragment's stamp; sequences that start in this write
            // take this write's stamp even when an older prefix completes alongside them.
            var carriedEpoch = _pendingRawInputQueryEpoch;
            var text = new string(chars, 0, count);
            while (true)
            {
                // Stop after each flags report so input following a confirmation in the
                // same read is decoded in the mode that report established.
                var tokens = _rawInputParser.Parse(text, ConfirmedEnhancedInput == true, stopAfterKeyboardReport: true);
                if (!_rawInputParser.PendingIsCarried)
                    _pendingRawInputQueryEpoch = queryEpoch;
                var remainder = _rawInputParser.Remainder;
                await DispatchRawTokensAsync(tokens, _rawInputParser.CarriedTokenCount, carriedEpoch, queryEpoch, ct);
                if (remainder is null)
                    break;
                text = remainder;
            }
            if (_rawInputParser.NeedsEscapeTimeout)
            {
                var generation = _rawInputGeneration;
                _rawInputTimer = RawInputTimeProvider.CreateTimer(
                    FlushRawInput, generation, TimeSpan.FromMilliseconds(50), Timeout.InfiniteTimeSpan);
            }
        }
        finally
        {
            _rawInputWriteLock.Release();
        }
    }

    private List<Hex1bKeyEvent> DecodeLegacyRawInput(ReadOnlyMemory<byte> data)
    {
        var input = data;
        if (_pendingLegacyRawInput.Length > 0)
        {
            var combined = new byte[_pendingLegacyRawInput.Length + data.Length];
            _pendingLegacyRawInput.CopyTo(combined, 0);
            data.CopyTo(combined.AsMemory(_pendingLegacyRawInput.Length));
            input = combined;
        }

        var events = new List<Hex1bKeyEvent>();
        var offset = 0;
        while (offset < input.Length)
        {
            var status = Rune.DecodeFromUtf8(input.Span[offset..], out var rune, out var consumed);
            if (status == OperationStatus.NeedMoreData)
                break;
            if (status == OperationStatus.InvalidData)
                rune = Rune.ReplacementChar;
            offset += consumed;
            var evt = rune.IsBmp ? ParseKeyInput((char)rune.Value) : Hex1bKeyEvent.FromText(rune.ToString());
            if (evt is not null)
                events.Add(evt);
        }
        _pendingLegacyRawInput = input.Span[offset..].ToArray();
        return events;
    }

    private void FlushRawInput(object? state)
    {
        _rawInputWriteLock.Wait();
        try
        {
            if (_disposed || state is not int generation || generation != _rawInputGeneration)
                return;
            foreach (var token in _rawInputParser.Parse("", ConfirmedEnhancedInput == true, flush: true))
                if (Hex1bTerminal.InputTokenToEvent(token, ConfirmedEnhancedInput == true) is { } evt)
                    _inputChannel.Writer.TryWrite(evt);
        }
        finally
        {
            _rawInputWriteLock.Release();
        }
    }

    private async ValueTask DispatchRawTokensAsync(
        IReadOnlyList<AnsiToken> tokens, int carriedCount, int carriedEpoch, int queryEpoch, CancellationToken ct)
    {
        try
        {
            for (var i = 0; i < tokens.Count; i++)
            {
                var token = tokens[i];
                ct.ThrowIfCancellationRequested();
                if (ObserveKeyboardReport(token, i < carriedCount ? carriedEpoch : queryEpoch))
                    continue;
                if (token is SpecialKeyToken { KeyCode: 200 })
                {
                    _rawPaste = new PasteContext();
                    await _inputChannel.Writer.WriteAsync(new Hex1bPasteEvent(_rawPaste), ct);
                }
                else if (token is SpecialKeyToken { KeyCode: 201 })
                {
                    _rawPaste?.Complete();
                    _rawPaste = null;
                }
                else if (_rawPaste is not null && token is TextToken pasteText)
                {
                    await _rawPaste.WriteAsync(pasteText.Text, ct);
                    ct.ThrowIfCancellationRequested();
                }
                else if (token is TextToken text)
                {
                    foreach (var rune in text.Text.EnumerateRunes())
                        if (Hex1bTerminal.TokenToEvent(new TextToken(rune.ToString())) is { } evt)
                            await _inputChannel.Writer.WriteAsync(evt, ct);
                }
                else if (Hex1bTerminal.InputTokenToEvent(token, ConfirmedEnhancedInput == true) is { } evt)
                    await _inputChannel.Writer.WriteAsync(evt, ct);
            }
        }
        catch
        {
            _rawPaste?.Cancel();
            if (!_rawInputParser.InPaste)
                _rawPaste = null;
            throw;
        }
    }

    /// <inheritdoc />
    public Hex1bTerminalInputMode InputMode => Hex1bTerminalInputMode.ParsedEvents;

    /// <summary>
    /// Write a parsed input event directly (used by Hex1bTerminal after parsing).
    /// </summary>
    public ValueTask WriteInputEventAsync(Hex1bEvent evt, CancellationToken ct = default)
    {
        if (_disposed) return ValueTask.CompletedTask;
        return _inputChannel.Writer.WriteAsync(evt, ct);
    }

    /// <summary>
    /// Write a parsed input event directly (synchronous).
    /// </summary>
    public bool TryWriteInputEvent(Hex1bEvent evt)
    {
        if (_disposed) return false;
        return _inputChannel.Writer.TryWrite(evt);
    }

    /// <inheritdoc />
    public ValueTask ResizeAsync(int width, int height, CancellationToken ct = default)
    {
        var wasInitialized = _dimensionsInitialized;
        _dimensionsInitialized = true;
        
        var changed = _width != width || _height != height;
        _width = width;
        _height = height;
        
        // Only fire resize event if dimensions changed AND we were already initialized
        // (skip the initial dimension setup from terminal constructor)
        if (changed && wasInitialized)
        {
            _inputChannel.Writer.TryWrite(new Hex1bResizeEvent(width, height));
        }
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public event Action? Disconnected;

    // ========================================
    // Testing APIs
    // ========================================

    /// <summary>
    /// Injects a key input event (for testing).
    /// </summary>
    public void SendKey(ConsoleKey key, char keyChar = '\0', bool shift = false, bool alt = false, bool control = false)
    {
        var evt = KeyMapper.ToHex1bKeyEvent(key, keyChar, shift, alt, control);
        _inputChannel.Writer.TryWrite(evt);
    }

    /// <summary>
    /// Injects a key input event using Hex1bKey (for testing).
    /// </summary>
    public void SendKey(Hex1bKey key, char keyChar = '\0', Hex1bModifiers modifiers = Hex1bModifiers.None)
    {
        var evt = new Hex1bKeyEvent(key, keyChar, modifiers);
        _inputChannel.Writer.TryWrite(evt);
    }

    /// <summary>
    /// Injects a mouse input event (for testing).
    /// </summary>
    public void SendMouse(MouseButton button, MouseAction action, int x, int y, Hex1bModifiers modifiers = Hex1bModifiers.None, int clickCount = 1)
    {
        var evt = new Hex1bMouseEvent(button, action, x, y, modifiers, clickCount);
        _inputChannel.Writer.TryWrite(evt);
    }

    /// <summary>
    /// Types a string of characters (for testing).
    /// </summary>
    public void TypeText(string text)
    {
        foreach (var c in text)
        {
            var key = CharToConsoleKey(c);
            var shift = char.IsUpper(c);
            SendKey(key, c, shift: shift);
        }
    }

    // ========================================
    // Private helpers
    // ========================================

    private static ConsoleKey CharToConsoleKey(char c)
    {
        return c switch
        {
            >= 'a' and <= 'z' => (ConsoleKey)((int)ConsoleKey.A + (c - 'a')),
            >= 'A' and <= 'Z' => (ConsoleKey)((int)ConsoleKey.A + (c - 'A')),
            >= '0' and <= '9' => (ConsoleKey)((int)ConsoleKey.D0 + (c - '0')),
            ' ' => ConsoleKey.Spacebar,
            '\r' or '\n' => ConsoleKey.Enter,
            '\t' => ConsoleKey.Tab,
            '\b' => ConsoleKey.Backspace,
            _ => ConsoleKey.NoName
        };
    }

    /// <summary>
    /// Stops accepting input and output while leaving queued output readable until EOF.
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_sourceReportingLock)
        {
            _kittyKeyboardPushed = false;
            _reportedKeyboardFlags = UnconfirmedKeyboardFlags;
            _inputSourceReportsKeyReleases = false;
            _sourceReportingHandler?.Invoke(false);
            _sourceReportingHandler = null;
        }
        _rawInputTimer?.Dispose();
        _rawPaste?.Cancel();

        // Note: ExitTuiMode is NOT called here because Hex1bTerminal handles
        // writing mouse-disable and screen-restore sequences directly to the
        // presentation layer during its disposal to avoid race conditions.

        // Disposal ends production, not consumption: terminal reset sequences
        // already queued by the app must remain readable through EOF.
        CompleteOutput();
        _inputChannel.Writer.TryComplete();
        Disconnected?.Invoke();
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    private static Hex1bKeyEvent? ParseKeyInput(char c)
    {
        return c switch
        {
            '\0' => new Hex1bKeyEvent(Hex1bKey.Spacebar, c, Hex1bModifiers.Control),
            '\r' or '\n' => new Hex1bKeyEvent(Hex1bKey.Enter, c, Hex1bModifiers.None),
            '\t' => new Hex1bKeyEvent(Hex1bKey.Tab, c, Hex1bModifiers.None),
            '\x1b' => new Hex1bKeyEvent(Hex1bKey.Escape, c, Hex1bModifiers.None),
            '\x7f' or '\b' => new Hex1bKeyEvent(Hex1bKey.Backspace, c, Hex1bModifiers.None),
            ' ' => new Hex1bKeyEvent(Hex1bKey.Spacebar, c, Hex1bModifiers.None),
            >= 'a' and <= 'z' => new Hex1bKeyEvent(
                KeyMapper.ToHex1bKey((ConsoleKey)((int)ConsoleKey.A + (c - 'a'))), c, Hex1bModifiers.None),
            >= 'A' and <= 'Z' => new Hex1bKeyEvent(
                KeyMapper.ToHex1bKey((ConsoleKey)((int)ConsoleKey.A + (c - 'A'))), c, Hex1bModifiers.Shift),
            >= '0' and <= '9' => new Hex1bKeyEvent(
                KeyMapper.ToHex1bKey((ConsoleKey)((int)ConsoleKey.D0 + (c - '0'))), c, Hex1bModifiers.None),
            '+' or '=' => new Hex1bKeyEvent(Hex1bKey.OemPlus, c, Hex1bModifiers.None),
            '-' => new Hex1bKeyEvent(Hex1bKey.OemMinus, c, Hex1bModifiers.None),
            ',' => new Hex1bKeyEvent(Hex1bKey.OemComma, c, Hex1bModifiers.None),
            '.' => new Hex1bKeyEvent(Hex1bKey.OemPeriod, c, Hex1bModifiers.None),
            '/' or '?' => new Hex1bKeyEvent(Hex1bKey.OemQuestion, c, Hex1bModifiers.None),
            _ when !char.IsControl(c) => new Hex1bKeyEvent(Hex1bKey.None, c, Hex1bModifiers.None),
            _ => null
        };
    }
}
