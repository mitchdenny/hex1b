using System.Runtime.ExceptionServices;
using System.Runtime.CompilerServices;
#pragma warning disable HEX1B_SIXEL // Sixel API is experimental - internal usage is allowed

using System.Globalization;
using System.Diagnostics;
using System.Text;
using System.Threading.Channels;
using Hex1b.Automation;
using Hex1b.Input;
using Hex1b.Reflow;
using Hex1b.Sixel;
using Hex1b.Theming;
using Hex1b.Tokens;

namespace Hex1b;

/// <summary>
/// A virtual terminal that bridges workload and presentation layers, with optional
/// screen buffer capture for testing and debugging.
/// </summary>
/// <remarks>
/// <para>
/// Hex1bTerminal serves as a mediator between:
/// <list type="bullet">
///   <item><see cref="IHex1bTerminalPresentationAdapter"/> - the raw I/O layer (console, WebSocket, etc.)</item>
///   <item><see cref="IHex1bTerminalWorkloadAdapter"/> - the workload (app, process, etc.)</item>
/// </list>
/// </para>
/// <para>
/// The workload adapter is provided by the caller. For Hex1bApp, use <see cref="Hex1bAppWorkloadAdapter"/>.
/// This design keeps the terminal decoupled from specific workload types.
/// </para>
/// <para>
/// When no presentation adapter is provided (null), the terminal operates in "headless" mode,
/// capturing all output to the screen buffer. This is ideal for testing.
/// </para>
/// </remarks>
/// <example>
/// <para>Production usage:</para>
/// <code>
/// await using var terminal = Hex1bTerminal.CreateBuilder()
///     .WithHex1bApp(ctx =&gt; ctx.Text("Hello")).Build();
/// await terminal.RunAsync();
/// </code>
/// <para>Testing usage:</para>
/// <code>
/// await using var terminal = Hex1bTerminal.CreateSlimBuilder()
///     .WithHeadless().WithDimensions(80, 24)
///     .WithHex1bApp(ctx =&gt; ctx.Text("Hello")).Build();
/// var run = terminal.RunAsync();
/// await new Hex1b.Automation.Hex1bTerminalInputSequenceBuilder()
///     .WaitUntil(s =&gt; s.ContainsText("Hello"), TimeSpan.FromSeconds(5))
///     .Ctrl().Key(Hex1b.Input.Hex1bKey.C)
///     .Build().ApplyAsync(terminal);
/// await run;
/// </code>
/// </example>
public sealed partial class Hex1bTerminal : IDisposable, IAsyncDisposable
{
    private readonly IHex1bTerminalPresentationAdapter _presentation;
    private readonly IHex1bTerminalWorkloadAdapter _workload;
    private readonly Hex1bTerminalInputMode _workloadInputMode;
    private readonly Func<CancellationToken, Task<int>>? _runCallback;
    private readonly bool _drainOutputToEof;
    private readonly IReadOnlyList<IHex1bTerminalWorkloadFilter> _workloadFilters;
    private readonly IReadOnlyList<IHex1bTerminalPresentationFilter> _presentationFilters;
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly DateTimeOffset _sessionStart;
    private readonly TrackedObjectStore _trackedObjects = new();

    // Terminal-scoped Sixel color registers. Palette definitions persist between
    // Sixel sequences and across alternate-screen transitions; only RIS restores
    // the default palette.
    private readonly Sixel.SixelColorRegisters _sixelColorRegisters;

    // DECSDM (private mode 80). Sixel scrolling is the default; see
    // docs/sixel-terminal-behavior.md for the polarity decision.
    private bool _sixelScrollingMode;

    // xterm private mode 8452. Reset (the default) returns the cursor to the
    // column the sequence started in; set leaves it right of the graphic.
    private bool _sixelCursorToRightMode;

    // Protocol cell metrics used to size Sixel placements. Real negotiation with an
    // upstream presentation is owned by #455; until then this is derived from
    // capabilities and can be overridden by adapters and tests.
    private Sixel.SixelCellMetrics? _sixelCellMetricsOverride;
    private readonly TimeProvider _timeProvider;
    private readonly KgpTerminalGraphicsState _kgpGraphicsState;
    private readonly SixelGraphicsState _sixelGraphicsState;
    private long _sixelPlacementSequence;
    private ITimer? _kgpAnimationTimer;
    private int _selectedHistoryCount;
    
    // Lock to protect screen buffer state from concurrent access.
    // The resize event comes from the input thread while the output pump
    // runs on a separate thread, both accessing _screenBuffer, _width, _height.
    private readonly object _bufferLock = new();
    private readonly SemaphoreSlim _workloadInputWriteLock = new(1, 1);
    
    private TerminalScreenBuffer _screenBuffer;
    private int _cursorX;
    private int _cursorY;
    private Hex1bColor? _currentForeground;
    private Hex1bColor? _currentBackground;
    private Hex1bColor? _currentUnderlineColor;
    private UnderlineStyle _currentUnderlineStyle;
    private CellAttributes _currentAttributes;
    private TrackedObject<HyperlinkData>? _currentHyperlink; // Active hyperlink from OSC 8
    private volatile bool _disposed;
    private bool _inAlternateScreen;
    private readonly KittyKeyboardMode _mainKeyboardMode = new();
    private readonly KittyKeyboardMode _alternateKeyboardMode = new();
    private TerminalScreenBuffer? _savedMainScreenBuffer; // Saved main screen when entering alternate screen
    private bool _alternateScreenSavedPendingWrap;
    private int _alternateScreenSavedCursorX; // Saved cursor X for alternate screen (mode 1049)
    private int _alternateScreenSavedCursorY; // Saved cursor Y for alternate screen (mode 1049)
    private Task? _inputProcessingTask;
    private Task? _outputProcessingTask;
    private readonly object _outputReadLock = new();
    // The output pump's in-flight read, set only while it waits for data the workload has not produced yet.
    private Task? _pendingOutputRead;
    private TaskCompletionSource? _outputReadPendingSignal;
    private readonly TaskCompletionSource<(string PumpName, Exception Error)> _pumpFaultTcs =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _writeSequence; // Monotonically increasing write order counter
    private long _outputBytesRead;
    private Hmp1TerminalState? _hmp1State;
    private SemaphoreSlim? _hmp1OutputStateLock;
    private int _savedCursorX; // Saved cursor X position for DECSC/DECRC
    private int _savedCursorY; // Saved cursor Y position for DECSC/DECRC
    private bool _cursorSaved; // Whether cursor has been saved (for restore without prior save)
    private bool _savedPendingWrap; // Saved pending wrap state for DECSC/DECRC
    private bool _savedCursorProtected; // Saved protection state for DECSC/DECRC
    private readonly Decoder _utf8Decoder = Encoding.UTF8.GetDecoder(); // Handles incomplete UTF-8 sequences across workload output reads
    private readonly byte[] _pendingUtf8Output = new byte[3];
    private int _pendingUtf8OutputLength;
    private readonly Decoder _inputUtf8Decoder = Encoding.UTF8.GetDecoder(); // Handles incomplete UTF-8 sequences across presentation input reads
    private readonly DcsByteStreamParser _dcsByteStreamParser;
    private List<TerminalGraphicsImpact>? _currentGraphicsImpacts;

    // On browser-wasm (specifically with the Mono interpreter that
    // `dotnet run` uses, and possibly with [JSImport]-returned byte
    // buffers more generally) the streaming Decoder + Span<char> +
    // `new string(char[], 0, count)` path silently produces an empty
    // string for valid ASCII input — even though GetCharCount and
    // GetChars both report the correct count. Switching that one call
    // site to `Encoding.UTF8.GetString(span)` round-trips correctly,
    // and the streaming path is fine on every desktop runtime we test
    // on. We don't yet know whether the cause is a Mono interpreter
    // bug, a marshalling quirk in our [JSImport] input path, or
    // something about how we construct the buffer.
    //
    // We previously tried to scope this to "interpreter only" via a
    // startup probe that decoded a managed `"test"u8` literal through
    // a fresh Decoder. The probe does NOT reproduce the failure — most
    // likely because the symptom only manifests on byte buffers that
    // came across the [JSImport] boundary, not on managed UTF8 spans —
    // so it under-reports broken=true and the input path silently
    // swallows real keystrokes. Until we have a probe that actually
    // triggers the bug (which also requires understanding the root
    // cause), gate on the platform: any browser build, interpreter
    // or AOT, takes the safe one-shot decode path.
    //
    // Tracking issue (covers minimising the repro and filing upstream
    // once we can show it's a runtime bug rather than a usage error):
    // https://github.com/mitchdenny/hex1b/issues/353
    private static readonly bool s_inputDecoderIsBroken = OperatingSystem.IsBrowser();
    private string _incompleteSequenceBuffer = ""; // Buffers incomplete ANSI escape sequences across workload output reads
    private readonly InputSequenceParser _presentationInputParser = new();
    private string _legacyPendingPresentationInput = "";
    
    // Escape-sequence timeout: channel-based architecture for zero-alloc disambiguation.
    // A background reader writes data events, and a reusable timer writes timeout
    // sentinels into the same channel.  The processing loop reads from one place.
    private readonly TimeSpan _escapeTimeout;
    private readonly Channel<PresentationInputEvent> _presentationInputChannel =
        Channel.CreateUnbounded<PresentationInputEvent>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    private ITimer? _escapeFlushTimer;
    private int _escapeFlushGeneration;
    
    // Scrollback buffer (opt-in via WithScrollback)
    private readonly ScrollbackBuffer? _scrollbackBuffer;
    private readonly Action<ScrollbackRowEventArgs>? _scrollbackCallback;
    
    // Metrics instrumentation
    private readonly Diagnostics.Hex1bMetrics _metrics;
    
    // Bracketed paste state
    private bool _inBracketedPaste;
    private PasteContext? _activePasteContext;
    
    // Scroll region (DECSTBM) - 0-based indices
    private int _scrollTop; // Top margin (0 = first row)
    private int _scrollBottom; // Bottom margin (height-1 = last row), initialized in constructor
    
    // Left/Right margins (DECSLRM) - 0-based indices
    private int _marginLeft; // Left margin (0 = first column)
    private int _marginRight; // Right margin (width-1 = last column), initialized in constructor
    private bool _declrmm; // DECLRMM mode (mode 69): when true, CSI s sets left/right margins instead of saving cursor
    
    // Tab stops: a boolean array where true means a tab stop is set at that column.
    // Initialized with default tab stops every 8 columns.
    private bool[] _tabStops = Array.Empty<bool>();
    
    // Deferred wrap (standard terminal behavior): when writing to the last column,
    // wrap is deferred until the next printable character. CR/LF clear the pending wrap.
    private bool _pendingWrap;
    
    // Line Feed/New Line Mode (LNM, DEC mode 20): when true, LF also performs CR.
    // Real terminal emulators (xterm, etc.) have this OFF by default.
    // The ONLCR translation (LF→CRLF) happens in the PTY/TTY kernel driver, not the terminal.
    // Full-screen apps like vim/mapscii disable ONLCR and send explicit \r\n.
    private bool _newlineMode = false;
    
    // Origin Mode (DECOM, DEC mode 6): when true, cursor positions are relative to scroll region.
    // When false (default), cursor positions are absolute (relative to full screen).
    private bool _originMode = false;
    
    // Insert/Replace Mode (IRM, ECMA-48 mode 4): when true, printing inserts characters
    // (shifting existing content right) instead of overwriting.
    private bool _insertMode = false;
    
    // Auto-wrap mode (DECAWM, DEC private mode 7): when true, cursor wraps to next line
    // when writing past the right margin. Default is true (on).
    private bool _wraparoundMode = true;
    
    // Reverse wrap mode (DEC private mode 45): when true, cursor can wrap backwards
    // to the end of the previous line when moving left past column 0, but only if
    // the previous line was soft-wrapped. Default is false (off).
    private bool _reverseWrapMode = false;
    
    // Extended reverse wrap mode (xterm private mode 1045): like reverse wrap but
    // also wraps across hard line boundaries, and wraps from top to bottom.
    // Takes priority over mode 45 when both are set. Default is false (off).
    private bool _reverseWrapExtendedMode = false;
    
    // Grapheme clustering mode (mode 2027): when true, multi-codepoint grapheme
    // clusters (like ZWJ emoji sequences, Devanagari ligatures) are combined into
    // single cells. When false, each codepoint is treated individually.
    // Default is true — Hex1b always clusters graphemes like modern terminals.
    // Applications can disable with CSI ? 2027 l for per-codepoint handling.
    private bool _graphemeClusterMode = true;

    // Replayable terminal modes that affect input/rendering.
    //
    // These are tracked here (in addition to the widget-level handle that some
    // higher-level Hex1b APIs use) so that presentation adapters consuming the
    // terminal directly — most notably <see cref="Hmp1PresentationAdapter"/> —
    // can reproduce the modes for a viewer that connects after the workload
    // has already configured them. Without this tracking, a TUI app that sets
    // mouse tracking, hides the cursor, switches to the alt screen, etc.
    // would lose those settings on every reconnect because the cell-content
    // replay (ToAnsi) only carries visible state.
    private bool _cursorVisible = true;            // DECTCEM (mode 25), default on
    private bool _bracketedPasteMode = false;      // mode 2004
    private bool _appCursorKeysMode = false;       // DECCKM (mode 1)
    private bool _appKeypadMode = false;           // DECKPAM (ESC =) / DECKPNM (ESC >)
    private bool _focusEventReporting = false;     // mode 1004
    private bool _mouseProtocolX10 = false;        // mode 9
    private bool _mouseProtocolNormal = false;     // mode 1000
    private bool _mouseProtocolHighlight = false;  // mode 1001
    private bool _mouseProtocolButton = false;     // mode 1002 (button-event tracking)
    private bool _mouseProtocolAny = false;        // mode 1003 (any-event / motion tracking)
    private bool _mouseEncodingUtf8 = false;       // mode 1005
    private bool _mouseEncodingSgr = false;        // mode 1006
    private bool _mouseEncodingUrxvt = false;      // mode 1015
    private int _cursorShape = 0;                  // 0=default; 1..6 per DECSCUSR
    
    // Last printed character for CSI b (REP - repeat) command
    private TerminalCell _lastPrintedCell = TerminalCell.Empty;
    private bool _hasLastPrintedCell = false;
    
    // Position and width of last printed character for retroactive VS15/VS16 handling
    private int _lastPrintedCellX = 0;
    private int _lastPrintedCellY = 0;
    private int _lastPrintedCellWidth = 0;
    
    // When true, the last printed cell ends with a ZWJ (U+200D) or combining mark,
    // meaning the next emoji/character should combine with it rather than printing
    // in a new cell. Used for building ZWJ sequences across separate Feed() calls.
    private bool _pendingGraphemeCombine = false;
    
    // DECSCA character protection mode. Tracks whether newly printed characters
    
    // Character set designation (VT100/VT220):
    // G0-G3 are the four character set slots. Each can be designated as ASCII ('B'),
    // DEC special graphics ('0'), or other charsets.
    // GL (Graphics Left) is the active character set for normal printing.
    // SO (0x0E) invokes G1 into GL, SI (0x0F) invokes G0 into GL.
    private char _charsetG0 = 'B'; // G0 = ASCII by default
    private char _charsetG1 = 'B'; // G1 = ASCII by default
    private char _charsetG2 = 'B'; // G2 = ASCII by default
    private char _charsetG3 = 'B'; // G3 = ASCII by default
    private int _activeCharsetSlot = 0; // Which Gn is active in GL (0=G0, 1=G1, etc.)
    // are marked as protected (immune to selective erase DECSED/DECSEL).
    // _protectedMode tracks the MOST RECENT protection mode set (iso or dec) and
    // is never reset to Off — this is intentional: erase operations need to know
    // the most recent mode to decide whether ISO protection applies.
    // _cursorProtected tracks whether the cursor is currently in protected mode.
    private ProtectedMode _protectedMode = ProtectedMode.Off;
    private bool _cursorProtected = false;
    
    /// <summary>Gets whether the cursor is currently in protected mode (for testing).</summary>
    internal bool CursorProtected => _cursorProtected;
    
    // Terminal title (OSC 0/2) and icon name (OSC 0/1)
    // OSC 0 sets both, OSC 1 sets icon only, OSC 2 sets title only
    private string _windowTitle = "";
    private string _iconName = "";
    
    // Title stack for OSC 22/23 (push/pop)
    // When OSC 22 is received, current (title, iconName) is pushed onto stack
    // When OSC 23 is received, (title, iconName) is popped and restored
    // OSC 0/1/2 do NOT affect the stack - they only change current values
    private readonly Stack<(string Title, string IconName)> _titleStack = new();

    // === Static Factory ===

    /// <summary>
    /// Creates a new terminal builder for fluent configuration.
    /// </summary>
    /// <returns>A new <see cref="Hex1bTerminalBuilder"/> instance.</returns>
    /// <example>
    /// <code>
    /// await Hex1bTerminal.CreateBuilder()
    ///     .WithHex1bApp(ctx => ctx.Text("Hello"))
    ///     .RunAsync();
    /// </code>
    /// </example>
    public static Hex1bTerminalBuilder CreateBuilder() => new();

    /// <summary>
    /// Creates a terminal builder without a default presentation or workload.
    /// </summary>
    /// <returns>A new builder requiring explicit presentation and workload configuration.</returns>
    /// <remarks>
    /// Configure presentation with <see cref="Hex1bTerminalBuilder.WithHeadless()"/> or
    /// <see cref="Hex1bTerminalBuilder.WithPresentation"/>, and configure a workload before building.
    /// Unlike <see cref="CreateBuilder"/>, this entry point does not register console presentation.
    /// Terminal dimensions and other option defaults are unchanged.
    /// </remarks>
    /// <example>
    /// <code>
    /// await using var terminal = Hex1bTerminal.CreateSlimBuilder()
    ///     .WithHeadless()
    ///     .WithDimensions(80, 24)
    ///     .WithHex1bApp(ctx => ctx.Text("Hello"))
    ///     .Build();
    ///
    /// await terminal.RunAsync();
    /// </code>
    /// </example>
    public static Hex1bTerminalBuilder CreateSlimBuilder() => Hex1bTerminalBuilder.CreateSlim();

    // === Constructor ===

    /// <summary>
    /// Creates a new terminal with the specified options.
    /// </summary>
    /// <param name="options">Terminal configuration options.</param>
    public Hex1bTerminal(Hex1bTerminalOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var workload = options.WorkloadAdapter ??
            throw new ArgumentNullException(nameof(options), "WorkloadAdapter is required");
        options.Validate();

        var inputMode = workload.InputMode;
        if (inputMode is not Hex1bTerminalInputMode.RawBytes and not Hex1bTerminalInputMode.ParsedEvents)
            throw new ArgumentOutOfRangeException(nameof(options), inputMode, "WorkloadAdapter.InputMode must be RawBytes or ParsedEvents.");
        
        var presentation = options.PresentationAdapter ?? new HeadlessPresentationAdapter(options.Width, options.Height);
        
        _presentation = presentation;
        _workload = workload;
        _workloadInputMode = inputMode;
        _runCallback = options.RunCallback;
        _drainOutputToEof = options.DrainOutputToEof;
        _workloadFilters = options.WorkloadFilters?.ToList() ?? [];
        _presentationFilters = options.PresentationFilters?.ToList() ?? [];
        _timeProvider = options.TimeProvider ?? TimeProvider.System;
        _sessionStart = _timeProvider.GetUtcNow();
        _metrics = options.Metrics ?? Diagnostics.Hex1bMetrics.Default;
        var sixelPolicy = options.CreateSixelPolicy();
        var graphicsBudgets = new TerminalGraphicsRetainedBudgetSet(
            options.Graphics.MaximumRetainedBytesPerScreen,
            options.Graphics.MaximumRetainedInputBytesPerImage,
            options.Graphics.MaximumRasterPixelsPerImage);
        _kgpGraphicsState = new KgpTerminalGraphicsState(graphicsBudgets);
        _sixelColorRegisters = new Sixel.SixelColorRegisters(sixelPolicy);
        _sixelGraphicsState = new SixelGraphicsState(
            sixelPolicy,
            RecordSixelStateEvent,
            graphicsBudgets,
            _bufferLock);
        
        // Notify lifecycle-aware presentation adapters that the terminal is created
        if (presentation is ITerminalLifecycleAwarePresentationAdapter lifecycleAdapter)
        {
            lifecycleAdapter.TerminalCreated(this);
        }

        // Notify terminal-aware presentation filters
        foreach (var filter in _presentationFilters)
        {
            if (filter is ITerminalAwarePresentationFilter terminalAwareFilter)
            {
                terminalAwareFilter.SetTerminal(this);
            }
        }
        
        // Get dimensions from presentation adapter (it's the source of truth)
        _width = _presentation.Width > 0 ? _presentation.Width : options.Width;
        _height = _presentation.Height > 0 ? _presentation.Height : options.Height;
        
        // Notify workload of initial dimensions (ResizeAsync handles not firing event on init)
        if (_workload is not Hmp1WorkloadAdapter)
            _ = _workload.ResizeAsync(_width, _height);
        
        _screenBuffer = new TerminalScreenBuffer(_width, _height);
        _scrollBottom = _height - 1; // Default scroll region is full screen
        _marginRight = _width - 1; // Default left/right margins are full screen
        InitializeTabStops();
        
        ClearBuffer();

        // Initialize scrollback buffer if configured
        if (options.ScrollbackCapacity is int scrollbackCapacity)
        {
            _scrollbackBuffer = new ScrollbackBuffer(
                scrollbackCapacity,
                OnScrollbackRowPruned);
            _scrollbackCallback = options.ScrollbackCallback;
        }
        _commandMarkHistoryCapacity = Math.Max(0, options.CommandMarkHistoryCapacity);
        _customMarkerLimit = options.CustomMarkerLimit;
        
        _dcsByteStreamParser = new DcsByteStreamParser(sixelPolicy);
        _escapeTimeout = options.EscapeSequenceTimeout ?? TimeSpan.FromMilliseconds(50);
        ResetSixelModes();

        // Subscribe to presentation events
        _presentation.Resized += OnPresentationResized;

        // Notify filters of session start
        // Note: We fire-and-forget here since the constructor can't be async
        // Filters should handle this gracefully
        _ = NotifyWorkloadFiltersSessionStartAsync();
        _ = NotifyPresentationFiltersSessionStartAsync();

        // Auto-start I/O pumps when no runCallback is set.
        // When a runCallback is provided (builder pattern), the workload may not be ready
        // (e.g., PTY process not started yet), so we defer starting pumps to RunAsync().
        if (_runCallback == null && !options.DeferStart)
        {
            Start();
        }
    }

    private int _width;
    private int _height;

    private void OnPresentationResized(int width, int height)
    {
        ResizeWithWorkload(width, height);
    }

    /// <summary>
    /// Resizes the terminal buffer and propagates the resize to the workload (PTY child process).
    /// Used by diagnostics to ensure child processes receive SIGWINCH.
    /// </summary>
    internal void ResizeWithWorkload(int width, int height)
    {
        if (_workload is Hmp1WorkloadAdapter remote)
        {
            // HMP1 owns geometry. Even a primary must wait for the producer's
            // ordered confirmation before resizing its local mirror.
            _ = remote.ResizeAsync(width, height);
            return;
        }

        // IMPORTANT: Call Resize() first before updating _width/_height
        // because Resize() needs the OLD dimensions to know how much to copy
        Resize(width, height);
        
        // Notify filters of resize
        _ = NotifyPresentationFiltersResizeAsync(width, height);
        _ = NotifyWorkloadFiltersResizeAsync(width, height);
        
        // Notify workload of resize
        _ = _workload.ResizeAsync(width, height);
    }

    // === Configuration ===

    /// <summary>
    /// Terminal width.
    /// </summary>
    internal int Width => _width;

    /// <summary>
    /// Terminal height.
    /// </summary>
    internal int Height => _height;

    /// <summary>
    /// The workload adapter for this terminal.
    /// </summary>
    internal IHex1bTerminalWorkloadAdapter Workload => _workload;

    internal SemaphoreSlim Hmp1OutputStateLock =>
        LazyInitializer.EnsureInitialized(ref _hmp1OutputStateLock, static () => new(1, 1));
    
    /// <summary>
    /// Terminal capabilities from the presentation adapter, workload adapter, or defaults.
    /// Priority: presentation adapter > workload adapter (if IHex1bAppTerminalWorkloadAdapter) > defaults.
    /// </summary>
    internal TerminalCapabilities Capabilities => 
        _presentation?.Capabilities 
        ?? (_workload as IHex1bAppTerminalWorkloadAdapter)?.Capabilities 
        ?? TerminalCapabilities.Modern;

    // === Title Properties ===

    /// <summary>
    /// Gets the current window title set by OSC 0 or OSC 2 sequences.
    /// </summary>
    /// <remarks>
    /// <para>The window title can be set by the workload (e.g., a shell or TUI application) using:</para>
    /// <list type="bullet">
    ///   <item>OSC 0 - Sets both window title and icon name</item>
    ///   <item>OSC 2 - Sets window title only</item>
    /// </list>
    /// <para>Empty means no title. Titles retain at most 4096 UTF-16 code units, without
    /// splitting a Unicode scalar. Control characters are removed and malformed surrogates
    /// are replaced. Titles remain untrusted text, not markup or escape sequences.</para>
    /// <para>RIS, soft reset, screen clearing, and buffer switches preserve the title.
    /// An empty OSC 0 or OSC 2 clears it. Existing OSC 22/23 save and restore titles.</para>
    /// </remarks>
    public string WindowTitle => _windowTitle;

    /// <summary>
    /// Gets the current icon name set by OSC 0 or OSC 1 sequences.
    /// </summary>
    /// <remarks>
    /// <para>The icon name is a historical X11 concept. In modern terminals it may be used for:</para>
    /// <list type="bullet">
    ///   <item>Tab titles (when different from window title)</item>
    ///   <item>Taskbar/dock tooltips</item>
    /// </list>
    /// <para>The icon name can be set by the workload using:</para>
    /// <list type="bullet">
    ///   <item>OSC 0 - Sets both window title and icon name</item>
    ///   <item>OSC 1 - Sets icon name only</item>
    /// </list>
    /// <para>Uses the same text normalization and length bound as <see cref="WindowTitle"/>.</para>
    /// </remarks>
    public string IconName => _iconName;

    /// <summary>
    /// Event raised when the normalized window title changes, including saved-title restoration.
    /// </summary>
    /// <remarks>
    /// The event provides the new <see cref="WindowTitle"/> as untrusted text.
    /// Identical normalized values do not raise the event. Read <see cref="WindowTitle"/>
    /// to obtain the current value when subscribing; this event does not replay it.
    /// </remarks>
    public event Action<string>? WindowTitleChanged;

    /// <summary>
    /// Event raised when the icon name changes (OSC 0 or OSC 1).
    /// </summary>
    /// <remarks>
    /// The event provides the new icon name as a string.
    /// </remarks>
    public event Action<string>? IconNameChanged;

    // === Terminal Control ===

    /// <summary>
    /// Starts the terminal's I/O pump loops.
    /// Called automatically when a presentation adapter is provided.
    /// </summary>
    internal void Start()
    {
        // Enter raw mode on presentation if present (enables proper input capture)
        if (_presentation != null)
        {
            _rawModeEntryTask ??= _presentation.EnterRawModeAsync(_disposeCts.Token).AsTask();
        }

        // Start pumping presentation input → workload (if presentation exists)
        if (_presentation != null && _inputProcessingTask == null)
        {
            _inputProcessingTask = Task.Run(() => PumpPresentationInputAsync(_disposeCts.Token));
        }

        // Start pumping workload output → presentation
        if (_outputProcessingTask == null)
        {
            _outputProcessingTask = Task.Run(() => PumpWorkloadOutputAsync(_disposeCts.Token));
        }
    }

    /// <summary>
    /// Runs the terminal until the workload exits.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This method starts the terminal's I/O pumps, executes the workload's run callback
    /// (if configured), and waits for completion. For terminals created via the builder
    /// pattern with <see cref="Hex1bTerminalBuilder"/>, the run callback handles the 
    /// workload lifecycle.
    /// </para>
    /// <para>
    /// For builder-owned app and flow workloads, processes and HMP1 workloads, normal completion
    /// also waits for remaining output to be applied to the terminal and sent to
    /// the presentation adapter. Cancellation can interrupt this drain.
    /// </para>
    /// <para>
    /// For terminals created with a raw workload adapter and no run callback, this method
    /// waits for the workload to disconnect.
    /// </para>
    /// </remarks>
    /// <param name="ct">Cancellation token to stop the terminal.</param>
    /// <returns>The exit code from the workload (0 = success).</returns>
    public async Task<int> RunAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        Exception? runFailure = null;
        var exitCode = 0;
        try
        {
            exitCode = await RunWorkloadAsync(ct);
        }
        catch (Exception ex)
        {
            runFailure = ex;
        }

        // Release the console reader before restoring raw mode.
        await StopPresentationInputAsync();

        Exception? keyboardFailure = null;
        if (_presentation != null)
        {
            try
            {
                await CompleteAppKeyboardPresentationAsync();
            }
            catch (Exception ex)
            {
                keyboardFailure = ex;
            }
            // App and HMP1 ownership are exclusive by workload type, so at most one pop fails.
            if (await TryCompleteHmp1KeyboardPresentationAsync() is { } hmp1KeyboardFailure)
                keyboardFailure ??= hmp1KeyboardFailure;

            // Raw mode must be restored even when the keyboard pop could not be written.
            try
            {
                await _presentation.ExitRawModeAsync(default);
            }
            catch
            {
                // Ignore errors during cleanup
            }
        }

        ThrowCleanupFailures(runFailure, keyboardFailure);
        return exitCode;
    }

    // Preserves a single failure's original stack; reports both when cleanup also failed.
    private static void ThrowCleanupFailures(Exception? primary, Exception? cleanup)
    {
        if (primary is not null && cleanup is not null)
            throw new AggregateException(primary, cleanup);
        if ((primary ?? cleanup) is { } failure)
            ExceptionDispatchInfo.Throw(failure);
    }

    private static void ThrowCleanupFailures(List<Exception> failures)
    {
        if (failures.Count == 1)
            ExceptionDispatchInfo.Throw(failures[0]);
        if (failures.Count > 1)
            throw new AggregateException(failures);
    }

    // Owners that capture the final state can defer pump shutdown until disposal.
    internal async Task<int> RunWorkloadAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();
        using var workloadCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (_presentation != null)
        {
            _rawModeEntryTask ??= _presentation.EnterRawModeAsync(_disposeCts.Token).AsTask();
            await _rawModeEntryTask.WaitAsync(ct);
        }

        // Subscribe before starting pumps so an immediately disconnecting adapter is observed.
        var runTask = _runCallback is null
            ? WaitForWorkloadDisconnectWithExitCodeAsync(workloadCancellation.Token)
            : null;
        try
        {
            Start();
            if (_presentation is ITerminalLifecycleAwarePresentationAdapter startedAdapter)
                startedAdapter.TerminalStarted();
        }
        catch
        {
            if (runTask is not null)
            {
                await workloadCancellation.CancelAsync();
                try
                {
                    await runTask;
                }
                catch (OperationCanceledException) when (workloadCancellation.IsCancellationRequested) { }
            }
            throw;
        }
        runTask ??= _runCallback!(workloadCancellation.Token);
        runTask = DrainWorkloadOutputAsync(runTask, workloadCancellation.Token);

        await Task.WhenAny(runTask, _pumpFaultTcs.Task);
        if (_pumpFaultTcs.Task.IsCompleted)
        {
            var (pumpName, error) = await _pumpFaultTcs.Task;
            var failure = new InvalidOperationException($"The {pumpName} failed.", error);
            await workloadCancellation.CancelAsync();
            try
            {
                await runTask;
            }
            catch (OperationCanceledException) when (workloadCancellation.IsCancellationRequested) { }
            catch (Exception cleanupError)
            {
                throw new AggregateException(failure, cleanupError);
            }
            throw failure;
        }

        var exitCode = await runTask;
        _workloadCompleted = true;
        if (_presentation is ITerminalLifecycleAwarePresentationAdapter completedAdapter)
            completedAdapter.TerminalCompleted(exitCode);
        return exitCode;
    }

    private volatile bool _workloadCompleted;

    /// <summary>
    /// Whether this terminal can still deliver input to its workload. Embedded key ownership
    /// uses it to address the child that received a press even after its handle is reset.
    /// </summary>
    internal bool AcceptsWorkloadInput => !_disposed && !_workloadCompleted;

    private async Task<int> DrainWorkloadOutputAsync(Task<int> runTask, CancellationToken ct)
    {
        var exitCode = await runTask;

        // Completion queues final output; finish applying and presenting it
        // before shutdown cancels the output pump.
        // Apps acknowledge cancellation by returning normally; do not turn that
        // graceful exit into an exception by starting a drain with a canceled token.
        if (!ct.IsCancellationRequested && _outputProcessingTask is not null)
        {
            // Owned app and flow producers close their output before returning. Process and
            // HMP1 output may trail disconnect, but also reliably reach EOF.
            if (_drainOutputToEof ||
                _workload is StandardProcessWorkloadAdapter or Hex1bTerminalChildProcess or Hmp1WorkloadAdapter)
                await _outputProcessingTask.WaitAsync(ct);
            else
                await WaitForOutputDrainedAsync(_outputProcessingTask, ct);
            if (_presentation is not null)
                await _presentation.FlushAsync(ct);
        }

        if (_workload is StandardProcessWorkloadAdapter or Hex1bTerminalChildProcess)
            await ExpireLocalProgramStatusAsync(ct);

        return exitCode;
    }

    internal Task OutputPumpCompletion => _outputProcessingTask ?? Task.CompletedTask;

    private async Task StopPresentationInputAsync()
    {
        _disposeCts.Cancel();
        if (_inputProcessingTask is not null)
            await _inputProcessingTask.ConfigureAwait(false);
    }

    // Completes when the pump reaches EOF or has an incomplete output read.
    private async Task WaitForOutputDrainedAsync(Task outputProcessingTask, CancellationToken ct)
    {
        while (!outputProcessingTask.IsCompleted)
        {
            Task readPending;
            lock (_outputReadLock)
            {
                if (_pendingOutputRead is { IsCompleted: false } && !HasUnreceivedAppOutput())
                    return;
                _outputReadPendingSignal ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                readPending = _outputReadPendingSignal.Task;
            }

            await Task.WhenAny(readPending, outputProcessingTask).WaitAsync(ct);
        }

        await outputProcessingTask.WaitAsync(ct);
    }

    private int _appOutputReadsReceived;

    // A pending channel read may already hold an item whose continuation has not run;
    // the pump is only idle once it has received every item the adapter handed out.
    private bool HasUnreceivedAppOutput()
        => _workload is Hex1bAppWorkloadAdapter app &&
           (app.HasQueuedOutput || app.AsyncOutputReadClaims != Volatile.Read(ref _appOutputReadsReceived));

    private async ValueTask<T> AwaitOutputReadAsync<T>(ValueTask<T> read)
    {
        if (read.IsCompleted)
            return await read;

        var pending = read.AsTask();
        TaskCompletionSource? signal;
        lock (_outputReadLock)
        {
            _pendingOutputRead = pending;
            signal = _outputReadPendingSignal;
            _outputReadPendingSignal = null;
        }
        signal?.TrySetResult();

        try
        {
            return await pending;
        }
        finally
        {
            lock (_outputReadLock)
                _pendingOutputRead = null;
        }
    }

    /// <summary>
    /// Waits for the workload to disconnect.
    /// </summary>
    private async Task WaitForWorkloadDisconnectAsync(CancellationToken ct)
    {
        if (_workload is Hmp1WorkloadAdapter remote)
        {
            await remote.DisconnectedTask.WaitAsync(ct);
            return;
        }
        var tcs = new TaskCompletionSource();
        
        void OnDisconnect() => tcs.TrySetResult();
        
        _workload.Disconnected += OnDisconnect;
        try
        {
            using var reg = ct.Register(() => tcs.TrySetCanceled(ct));
            await tcs.Task;
        }
        finally
        {
            _workload.Disconnected -= OnDisconnect;
        }
    }

    private async Task<int> WaitForWorkloadDisconnectWithExitCodeAsync(CancellationToken ct)
    {
        await WaitForWorkloadDisconnectAsync(ct);
        return 0;
    }

    // === I/O Pump Tasks ===

    /// <summary>
    /// Lightweight value type written into <see cref="_presentationInputChannel"/>.
    /// Either carries raw input data or signals that the escape-sequence timeout fired.
    /// </summary>
    private readonly struct PresentationInputEvent
    {
        public readonly ReadOnlyMemory<byte> Data;
        public readonly bool IsTimeout;
        public readonly int Generation;
        public readonly int QueryEpoch;

        private PresentationInputEvent(ReadOnlyMemory<byte> data, bool isTimeout, int generation, int queryEpoch)
        {
            Data = data;
            IsTimeout = isTimeout;
            Generation = generation;
            QueryEpoch = queryEpoch;
        }

        public static PresentationInputEvent FromData(ReadOnlyMemory<byte> data, int queryEpoch) => new(data, false, 0, queryEpoch);
        public static PresentationInputEvent Timeout(int generation) => new(default, true, generation, 0);
    }

    private readonly object _presentationReadLock = new();
    private ValueTask<ReadOnlyMemory<byte>> _presentationRead;
    private bool _presentationReadPending;
    private int _presentationReadQueryEpoch;

    // Keep the original ValueTask unconsumed until the epoch is frozen under the lock.
    // Awaiting AsTask() instead could delay observing completion of an IValueTaskSource.
    private readonly struct PresentationInputReadAwaiter(Hex1bTerminal terminal) : ICriticalNotifyCompletion
    {
        public PresentationInputReadAwaiter GetAwaiter() => this;
        public bool IsCompleted => terminal._presentationRead.IsCompleted;
        public void OnCompleted(Action continuation)
            => terminal._presentationRead.ConfigureAwait(false).GetAwaiter().OnCompleted(continuation);
        public void UnsafeOnCompleted(Action continuation)
            => terminal._presentationRead.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(continuation);
        public PresentationInputEvent GetResult()
        {
            lock (terminal._presentationReadLock)
            {
                terminal._presentationReadPending = false;
                return PresentationInputEvent.FromData(
                    terminal._presentationRead.GetAwaiter().GetResult(), terminal._presentationReadQueryEpoch);
            }
        }
    }

    /// <summary>
    /// Tiny background loop that reads raw bytes from the presentation adapter and
    /// posts them into <see cref="_presentationInputChannel"/>.  Runs for the lifetime
    /// of the terminal.  This loop does NO tokenization, no state mutation — it only
    /// moves bytes from the blocking <see cref="IHex1bTerminalPresentationAdapter.ReadInputAsync"/>
    /// call into the channel so that the processing loop can race reads against the
    /// escape-sequence timeout without allocating.
    /// </summary>
    private async Task PumpPresentationReaderAsync(CancellationToken ct)
    {
        try
        {
            // Raw-mode entry may probe the same input stream; a concurrent read can take the
            // bytes a probe poll already reported and leave the other reader blocked for good.
            if (_rawModeEntryTask is { } rawModeEntry)
            {
                try
                {
                    await rawModeEntry.WaitAsync(ct);
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    // Raw-mode failures surface through RunAsync; reading may still proceed.
                }
            }

            while (!ct.IsCancellationRequested && _presentation != null)
            {
                PresentationInputReadAwaiter read;
                lock (_presentationReadLock)
                {
                    _presentationReadQueryEpoch = _presentedKeyboardQueryEpoch;
                    _presentationRead = _presentation.ReadInputAsync(ct);
                    _presentationReadPending = true;
                    read = new PresentationInputReadAwaiter(this);
                }
                var item = await read;
                if (item.Data.IsEmpty)
                {
                    break;
                }
                _presentationInputChannel.Writer.TryWrite(item);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
        catch (Exception ex)
        {
            ReportPumpFault("presentation input reader", ex);
            _presentationInputChannel.Writer.TryComplete(ex);
        }
        finally
        {
            _presentationInputChannel.Writer.TryComplete();
        }
    }

    /// <summary>
    /// Timer callback that fires when the escape-sequence timeout expires.
    /// Writes a generation-tagged timeout event into the channel so the processing
    /// loop can flush the incomplete buffer armed by that timer.
    /// </summary>
    private void OnEscapeFlushTimerFired(object? state)
    {
        _presentationInputChannel.Writer.TryWrite(PresentationInputEvent.Timeout(state is int generation ? generation : 0));
    }

    private async Task PumpPresentationInputAsync(CancellationToken ct)
    {
        var readerTask = Task.Run(() => PumpPresentationReaderAsync(ct));
        try
        {
            await foreach (var item in _presentationInputChannel.Reader.ReadAllAsync(ct))
            {
                if (item.IsTimeout)
                {
                    // A paste owns its pending prefix until more data arrives. Flushing
                    // here would emit a key or destroy a split paste-end/protocol marker.
                    if (_inBracketedPaste)
                        continue;

                    if (item.Generation == 0)
                    {
                        if (_legacyPendingPresentationInput.Length > 0)
                        {
                            var flushed = _legacyPendingPresentationInput;
                            _legacyPendingPresentationInput = "";
                            await DispatchPresentationTokensAsync(AnsiTokenizer.Tokenize(flushed), ct);
                        }
                        continue;
                    }

                    // A timer for an earlier prefix can be queued behind newer input.
                    if (item.Generation != _escapeFlushGeneration)
                        continue;

                    // Timer fired — flush the incomplete buffer as a bare Escape key
                    // (or whatever partial sequence was pending).  Guard against a
                    // spurious timeout that arrives after data already cleared the buffer.
                    if (_presentationInputParser.NeedsEscapeTimeout)
                        await DispatchCompleteInputTextAsync("", ct, flush: true, queryEpoch: _pendingInputQueryEpoch);
                    continue;
                }

                var data = item.Data;
                _metrics.TerminalInputBytes.Record(data.Length);
                var framed = _presentationInputParser.PendingLength > 0 || _presentationInputParser.InPaste ||
                    _presentationInputParser.IsDiscarding ||
                    (_legacyPendingPresentationInput.Length == 0 && !_inBracketedPaste &&
                        (_workload is Hex1bAppWorkloadAdapter app
                            ? app.Capabilities.SupportsKittyKeyboard
                            : IsEnhancedInputActive(_workload)));

                // Cancel any pending escape-sequence timeout — real data arrived.
                _escapeFlushTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                if (framed || _escapeFlushGeneration != 0)
                {
                    _escapeFlushGeneration++;
                    _escapeFlushTimer?.Dispose();
                    _escapeFlushTimer = null;
                }

                // Tokenize input the same way we tokenize output, preserving
                // incomplete escape sequences across read boundaries. Kitty KGP
                // responses (APC: ESC _ G ... ST) may be split across reads; if
                // we tokenize each chunk independently, the leading ESC becomes a
                // spurious Escape key event and can close focused windows.
                string decodedText;
                if (s_inputDecoderIsBroken)
                {
                    // Mono interpreter on browser-wasm: the streaming Decoder
                    // path silently produces an empty string for valid ASCII.
                    // Fall back to the one-shot Encoding.UTF8.GetString — safe
                    // here because xterm-style terminal input never splits a
                    // multi-byte UTF-8 codepoint across reads (escape sequences
                    // are pure ASCII). See DetectBrokenInputDecoder above.
                    decodedText = Encoding.UTF8.GetString(data.Span);
                }
                else
                {
                    var charCount = _inputUtf8Decoder.GetCharCount(data.Span, flush: false);
                    var chars = new char[charCount];
                    var charsWritten = _inputUtf8Decoder.GetChars(data.Span, chars, flush: false);
                    decodedText = new string(chars, 0, charsWritten);
                }

                if (framed)
                {
                    await DispatchCompleteInputTextAsync(decodedText, ct, queryEpoch: item.QueryEpoch);
                }
                else
                {
                    var (complete, pending) = ExtractIncompleteEscapeSequence(_legacyPendingPresentationInput + decodedText);
                    _legacyPendingPresentationInput = pending;
                    if (complete.Length > 0)
                        await DispatchPresentationTokensAsync(AnsiTokenizer.Tokenize(complete), ct);
                }

                // Token buffering belongs to event decoding and filter notifications,
                // not the raw transport. Forward each original read exactly once;
                // timeout dispatch must not replay bytes already sent to the workload.
                if (_workloadInputMode == Hex1bTerminalInputMode.RawBytes)
                {
                    await WriteWorkloadInputAsync(data, ct);
                }

                // If there is an incomplete escape sequence and the timeout is enabled,
                // start (or restart) the reusable timer.
                // Discarding never arms the timer: it lasts until a terminator or resync.
                if (!framed && _legacyPendingPresentationInput.Length > 0 && _escapeTimeout > TimeSpan.Zero)
                {
                    _escapeFlushTimer ??= _timeProvider.CreateTimer(
                        OnEscapeFlushTimerFired, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                    _escapeFlushTimer.Change(_escapeTimeout, Timeout.InfiniteTimeSpan);
                }
                else if (framed && _presentationInputParser.PendingLength > 0 && !_presentationInputParser.IsDiscarding &&
                    _escapeTimeout > TimeSpan.Zero)
                {
                    // Each arm owns a generation so a stale expiry cannot flush a newer prefix.
                    _escapeFlushTimer = _timeProvider.CreateTimer(
                        OnEscapeFlushTimerFired, ++_escapeFlushGeneration,
                        Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                    _escapeFlushTimer.Change(_escapeTimeout, Timeout.InfiniteTimeSpan);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
        catch (Exception ex)
        {
            ReportPumpFault("presentation input pump", ex);
        }
        finally
        {
            await readerTask;
        }
    }
    
    /// <summary>
    /// Tokenizes complete input text, notifies filters, and dispatches app events.
    /// </summary>
    private async Task DispatchCompleteInputTextAsync(string completeText, CancellationToken ct, bool flush = false, int queryEpoch = 0)
    {
        // Stop after each flags report: a confirmation changes how the rest of the read
        // decodes, so the remainder is parsed only after the report has been observed.
        var stopAtReport = _workloadInputMode == Hex1bTerminalInputMode.ParsedEvents &&
            _workload is Hex1bAppWorkloadAdapter;
        string? text = completeText;
        while (text is not null)
        {
            IReadOnlyList<AnsiToken> tokens;
            int carriedCount, carriedEpoch;
            await _appPresentationLock.WaitAsync(ct);
            try
            {
                // A sequence completed by this read may have started in an older read and keeps
                // that read's stamp, so a split pre-query report cannot borrow the newer epoch.
                // Sequences starting in this read take its stamp even beside an older prefix.
                carriedEpoch = _pendingInputQueryEpoch;
                var enhanced = IsEnhancedInputActive(_workload);
                tokens = _presentationInputParser.Parse(text, enhanced, flush, stopAtReport);
                carriedCount = _presentationInputParser.CarriedTokenCount;
                text = _presentationInputParser.Remainder;
                if (!_presentationInputParser.PendingIsCarried)
                    _pendingInputQueryEpoch = queryEpoch;
            }
            finally
            {
                _appPresentationLock.Release();
            }
            if (tokens.Count > 0)
                await DispatchPresentationTokensAsync(tokens, ct, framed: true, carriedCount, carriedEpoch, queryEpoch);
        }
    }

    private async Task DispatchPresentationTokensAsync(IReadOnlyList<AnsiToken> tokens, CancellationToken ct,
        bool framed = false, int carriedCount = 0, int carriedEpoch = 0, int queryEpoch = 0)
    {
        _metrics.TerminalInputTokens.Record(tokens.Count);
        await NotifyPresentationFiltersInputAsync(tokens);
        await NotifyWorkloadFiltersInputAsync(tokens);
        if (_workloadInputMode != Hex1bTerminalInputMode.ParsedEvents)
            return;
        if (carriedCount > 0)
            await DispatchTokensAsEventsAsync(tokens.Take(carriedCount).ToArray(), _workload, carriedEpoch, ct, framed);
        if (carriedCount < tokens.Count)
            await DispatchTokensAsEventsAsync(
                carriedCount == 0 ? tokens : tokens.Skip(carriedCount).ToArray(), _workload, queryEpoch, ct, framed);
    }
    
    /// <summary>
    /// Dispatches tokenized input as high-level events to a parsed-input workload.
    /// Handles bracketed paste accumulation: detects ESC[200~ (start) and ESC[201~ (end)
    /// markers, streaming paste data through a PasteContext instead of individual key events.
    /// </summary>
    private async Task DispatchTokensAsEventsAsync(IReadOnlyList<AnsiToken> tokens, IHex1bTerminalWorkloadAdapter workload,
        int queryEpoch, CancellationToken ct, bool framed)
    {
        foreach (var token in tokens)
        {
            ct.ThrowIfCancellationRequested();
            if (framed && workload is Hex1bAppWorkloadAdapter appAdapter && appAdapter.ObserveKeyboardReport(token, queryEpoch))
                continue;
            
            // Check for bracketed paste start/end markers
            if (token is SpecialKeyToken { KeyCode: 200 })
            {
                // Paste start marker — create PasteContext and emit event
                _inBracketedPaste = true;
                _activePasteContext = new PasteContext();
                var pasteEvent = new Hex1bPasteEvent(_activePasteContext);
                await workload.WriteInputEventAsync(pasteEvent, ct);
                _metrics.TerminalInputEvents.Add(1, new KeyValuePair<string, object?>("type", "paste"));
                continue;
            }
            
            if (token is SpecialKeyToken { KeyCode: 201 })
            {
                // Paste end marker — complete the PasteContext stream
                if (_inBracketedPaste && _activePasteContext != null)
                {
                    _activePasteContext.Complete();
                    _activePasteContext = null;
                    _inBracketedPaste = false;
                }
                continue;
            }
            
            // While in bracketed paste, route text data to PasteContext stream
            if (_inBracketedPaste && _activePasteContext != null)
            {
                var pasteText = ExtractPasteText(token);
                if (pasteText != null)
                {
                    if (!_activePasteContext.IsCancelled)
                    {
                        await _activePasteContext.WriteAsync(pasteText, ct);
                    }
                    // If cancelled, we still consume the token (drain) but don't write to context
                    continue;
                }
                // Non-text tokens during paste (mouse, special keys) fall through to normal dispatch
            }
            
            var evt = framed ? InputTokenToEvent(token, IsEnhancedInputActive(workload)) : TokenToEvent(token);
            if (evt != null)
            {
                await workload.WriteInputEventAsync(evt, ct);
                
                var eventType = evt switch
                {
                    Hex1bKeyEvent => "key",
                    Hex1bMouseEvent => "mouse",
                    Hex1bResizeEvent => "resize",
                    _ => "other"
                };
                _metrics.TerminalInputEvents.Add(1, new KeyValuePair<string, object?>("type", eventType));
            }
        }
    }
    
    /// <summary>
    /// Extracts text content from a token for paste accumulation.
    /// Returns null for non-text tokens (which should be dispatched normally during paste).
    /// </summary>
    private static string? ExtractPasteText(AnsiToken token)
    {
        return token switch
        {
            TextToken text => text.Text,
            ControlCharacterToken ctrl => ctrl.Character switch
            {
                '\r' => "\r",
                '\n' => "\n",
                '\t' => "\t",
                _ => ctrl.Character.ToString()
            },
            // ESC CR / ESC LF decode to Alt+Enter outside a paste; inside a paste they are content.
            UnrecognizedSequenceToken { Sequence: "\x1b\r" or "\x1b\n" } unrec => unrec.Sequence,
            _ => null
        };
    }
    
    /// <summary>
    /// Converts an ANSI token to a Hex1b input event.
    /// Returns null if the token doesn't represent a user input event.
    /// </summary>
    // An app's requested/pushed host mode is not the source's effective mode: keep
    // legacy decoding until the host reports flags. Other workloads drive this
    // terminal's mode directly, so their requested flags remain authoritative.
    private bool IsEnhancedInputActive(IHex1bTerminalWorkloadAdapter workload)
        => workload is Hex1bAppWorkloadAdapter app
            ? app.ConfirmedEnhancedInput == true
            : (InputModes.KittyKeyboardFlags & KittyKeyboardFlags.All) != KittyKeyboardFlags.None;

    internal static Hex1bEvent? InputTokenToEvent(AnsiToken token, bool enhanced)
    {
        if (token is ControlCharacterToken { Character: '\0' })
            return new Hex1bKeyEvent(Hex1bKey.Spacebar, '\0', Hex1bModifiers.Control);
        if (token is UnrecognizedSequenceToken { Sequence: "\x1b[" })
            return new Hex1bKeyEvent(Hex1bKey.None, '[', Hex1bModifiers.Alt);
        if (!enhanced && token is UnrecognizedSequenceToken unrecognized &&
            KittyKeyboardInput.IsCursorPositionReport(unrecognized.Sequence))
        {
            var legacy = AnsiTokenizer.Tokenize(unrecognized.Sequence);
            return legacy.Count == 1 ? TokenToEvent(legacy[0]) : null;
        }
        if (enhanced && token is UnrecognizedSequenceToken kitty && KittyKeyboardInput.TryDecode(kitty.Sequence, out var key))
            return key;
        return TokenToEvent(token);
    }

    internal static Hex1bEvent? TokenToEvent(AnsiToken token)
    {
        return token switch
        {
            // Mouse events
            SgrMouseToken mouse => new Hex1bMouseEvent(mouse.Button, mouse.Action, mouse.X, mouse.Y, mouse.Modifiers),
            
            // SS3 sequences (F1-F4, arrow keys in application mode)
            Ss3Token ss3 => Ss3TokenToKeyEvent(ss3),
            
            // Special key sequences (Insert, Delete, PgUp/Dn, F5-F12)
            SpecialKeyToken special => SpecialKeyTokenToKeyEvent(special),
            
            // Arrow keys with modifiers (Shift+Arrow, Ctrl+Arrow, etc.)
            ArrowKeyToken arrow => ArrowKeyTokenToKeyEvent(arrow),
            
            // Cursor movement (arrow keys in normal mode, interpreted as input)
            CursorMoveToken move => CursorMoveTokenToKeyEvent(move),
            
            // Cursor position with (1,1) = Home key when used as input
            // Cursor position with (1,N) where N >= 2 = Home with xterm modifier code N
            // (xterm sends CSI 1;{mod}H for modified Home, which tokenizes as CursorPosition(1,mod))
            CursorPositionToken { Row: 1, Column: 1 } => new Hex1bKeyEvent(Hex1bKey.Home, '\0', Hex1bModifiers.None),
            CursorPositionToken { Row: 1 } cp when cp.Column >= 2 => new Hex1bKeyEvent(Hex1bKey.Home, '\0', DecodeXtermModifiers(cp.Column)),
            
            // Backtab (Shift+Tab) - CSI Z
            BackTabToken => new Hex1bKeyEvent(Hex1bKey.Tab, '\t', Hex1bModifiers.Shift),
            
            // Text (printable characters, emoji, etc.)
            TextToken text => TextTokenToEvent(text),
            
            // Control characters (Enter, Tab, etc.)
            ControlCharacterToken ctrl => ControlCharToKeyEvent(ctrl),

            // Kitty graphics responses are terminal protocol traffic, not user input.
            KgpToken => null,
            
            // Unrecognized sequences may contain Alt+key combinations or bare Escape
            UnrecognizedSequenceToken unrec => UnrecognizedToKeyEvent(unrec),
            
            // Other tokens don't represent user input
            _ => null
        };
    }
    
    private static Hex1bKeyEvent? Ss3TokenToKeyEvent(Ss3Token token)
    {
        var key = token.Character switch
        {
            'A' => Hex1bKey.UpArrow,
            'B' => Hex1bKey.DownArrow,
            'C' => Hex1bKey.RightArrow,
            'D' => Hex1bKey.LeftArrow,
            'H' => Hex1bKey.Home,
            'F' => Hex1bKey.End,
            'P' => Hex1bKey.F1,
            'Q' => Hex1bKey.F2,
            'R' => Hex1bKey.F3,
            'S' => Hex1bKey.F4,
            _ => Hex1bKey.None
        };
        
        return key == Hex1bKey.None ? null : new Hex1bKeyEvent(key, '\0', Hex1bModifiers.None);
    }
    
    private static Hex1bKeyEvent? SpecialKeyTokenToKeyEvent(SpecialKeyToken token)
    {
        var key = token.KeyCode switch
        {
            1 => Hex1bKey.Home,
            2 => Hex1bKey.Insert,
            3 => Hex1bKey.Delete,
            4 => Hex1bKey.End,
            5 => Hex1bKey.PageUp,
            6 => Hex1bKey.PageDown,
            7 => Hex1bKey.Home,   // rxvt
            8 => Hex1bKey.End,    // rxvt
            11 => Hex1bKey.F1,    // vt
            12 => Hex1bKey.F2,    // vt
            13 => Hex1bKey.F3,    // vt
            14 => Hex1bKey.F4,    // vt
            15 => Hex1bKey.F5,
            17 => Hex1bKey.F6,
            18 => Hex1bKey.F7,
            19 => Hex1bKey.F8,
            20 => Hex1bKey.F9,
            21 => Hex1bKey.F10,
            23 => Hex1bKey.F11,
            24 => Hex1bKey.F12,
            _ => Hex1bKey.None
        };
        
        if (key == Hex1bKey.None)
            return null;
        
        return new Hex1bKeyEvent(key, '\0', DecodeXtermModifiers(token.Modifiers));
    }
    
    private static Hex1bKeyEvent? ArrowKeyTokenToKeyEvent(ArrowKeyToken token)
    {
        // Arrow keys with modifiers (Shift+Arrow, Ctrl+Arrow, etc.)
        var key = token.Direction switch
        {
            CursorMoveDirection.Up => Hex1bKey.UpArrow,
            CursorMoveDirection.Down => Hex1bKey.DownArrow,
            CursorMoveDirection.Forward => Hex1bKey.RightArrow,
            CursorMoveDirection.Back => Hex1bKey.LeftArrow,
            _ => Hex1bKey.None
        };
        
        if (key == Hex1bKey.None)
            return null;
        
        return new Hex1bKeyEvent(key, '\0', DecodeXtermModifiers(token.Modifiers));
    }
    
    private static Hex1bKeyEvent? CursorMoveTokenToKeyEvent(CursorMoveToken token)
    {
        // When received as input (not output), cursor move tokens represent arrow keys
        // Note: PreviousLine with count 1 = End key (ESC [ F)
        var key = token.Direction switch
        {
            CursorMoveDirection.Up => Hex1bKey.UpArrow,
            CursorMoveDirection.Down => Hex1bKey.DownArrow,
            CursorMoveDirection.Forward => Hex1bKey.RightArrow,
            CursorMoveDirection.Back => Hex1bKey.LeftArrow,
            CursorMoveDirection.PreviousLine when token.Count == 1 => Hex1bKey.End,
            _ => Hex1bKey.None
        };
        
        return key == Hex1bKey.None ? null : new Hex1bKeyEvent(key, '\0', Hex1bModifiers.None);
    }
    
    private static Hex1bEvent? TextTokenToEvent(TextToken token)
    {
        var text = token.Text;
        if (string.IsNullOrEmpty(text))
            return null;
        
        // Single character - try to parse as a key
        if (text.Length == 1)
        {
            return ParseKeyInput(text[0]);
        }
        
        // Multi-character (emoji, surrogate pairs, etc.) - emit as text event
        return Hex1bKeyEvent.FromText(text);
    }
    
    private static Hex1bKeyEvent? ControlCharToKeyEvent(ControlCharacterToken token)
    {
        return token.Character switch
        {
            '\r' or '\n' => new Hex1bKeyEvent(Hex1bKey.Enter, token.Character, Hex1bModifiers.None),
            '\t' => new Hex1bKeyEvent(Hex1bKey.Tab, token.Character, Hex1bModifiers.None),
            // \b (0x08) and DEL (0x7F) are both treated as Backspace. The \b case also falls
            // inside the Ctrl+A–Z range below, so it must come first.
            '\x7f' or '\b' => new Hex1bKeyEvent(Hex1bKey.Backspace, token.Character, Hex1bModifiers.None),
            // Ctrl+A (\x01) through Ctrl+Z (\x1A): map to Hex1bKey.A–Z with Control modifier so
            // that chord bindings like Ctrl+B can fire. The Enter/Tab/Backspace arms above have
            // already claimed \x0A, \x0D, \x09, and \x08, so those are never reached here.
            char c when c is >= '\x01' and <= '\x1a' =>
                new Hex1bKeyEvent((Hex1bKey)((int)Hex1bKey.A + (c - '\x01')), c, Hex1bModifiers.Control),
            _ => null
        };
    }
    
    private static Hex1bKeyEvent? UnrecognizedToKeyEvent(UnrecognizedSequenceToken token)
    {
        var seq = token.Sequence;
        
        // Bare Escape
        if (seq == "\x1b")
        {
            return new Hex1bKeyEvent(Hex1bKey.Escape, '\x1b', Hex1bModifiers.None);
        }
        
        // Alt+key combination: ESC followed by a character
        if (seq.Length == 2 && seq[0] == '\x1b')
        {
            var c = seq[1];
            
            // Alt+letter (lowercase)
            if (c >= 'a' && c <= 'z')
            {
                return new Hex1bKeyEvent(
                    KeyMapper.ToHex1bKey((ConsoleKey)((int)ConsoleKey.A + (c - 'a'))), c, Hex1bModifiers.Alt);
            }
            
            // Alt+letter (uppercase = Alt+Shift)
            if (c >= 'A' && c <= 'Z')
            {
                return new Hex1bKeyEvent(
                    KeyMapper.ToHex1bKey((ConsoleKey)((int)ConsoleKey.A + (c - 'A'))), c, Hex1bModifiers.Alt | Hex1bModifiers.Shift);
            }
            
            // Alt+number
            if (c >= '0' && c <= '9')
            {
                return new Hex1bKeyEvent(
                    KeyMapper.ToHex1bKey((ConsoleKey)((int)ConsoleKey.D0 + (c - '0'))), c, Hex1bModifiers.Alt);
            }

            // Alt+Enter: terminals send ESC CR (or ESC LF) for Alt/Option+Enter
            if (c is '\r' or '\n')
            {
                return new Hex1bKeyEvent(Hex1bKey.Enter, c, Hex1bModifiers.Alt);
            }
        }
        
        return null;
    }
    
    private byte[] EncodeInputEvent(Hex1bEvent evt, out IReadOnlyList<AnsiToken> tokens)
    {
        var modes = InputModes;
        var bytes = evt switch
        {
            Hex1bKeyEvent key => Encoding.UTF8.GetBytes(TerminalInputEncoder.EncodeKey(key, modes)),
            Hex1bMouseEvent mouse => TerminalInputEncoder.EncodeMouse(TerminalInputEncoder.MouseInput(mouse), modes),
            _ => []
        };
        if (bytes.Length == 0)
        {
            tokens = [];
            return bytes;
        }

        // Legacy mouse reports use byte-valued characters; only the original
        // bytes go on wire, never a UTF-8 re-encoding of the observer's tokens.
        var encoding = evt is Hex1bMouseEvent && modes.MouseEncoding == TerminalMouseEncoding.Legacy
            ? Encoding.Latin1 : Encoding.UTF8;
        var text = encoding.GetString(bytes);
        var textEvent = evt is Hex1bKeyEvent { Key: Hex1bKey.None, Modifiers: Hex1bModifiers.None } &&
            !modes.KittyKeyboardFlags.HasFlag(KittyKeyboardFlags.ReportAllKeysAsEscapeCodes);
        if ((modes.KittyKeyboardFlags & KittyKeyboardFlags.All) != KittyKeyboardFlags.None &&
            evt is Hex1bKeyEvent keyEvent &&
            text.StartsWith("\x1b[", StringComparison.Ordinal) && text.EndsWith('u') &&
            (!textEvent || text != keyEvent.Text))
        {
            // Output tokenization would interpret a Kitty key report as cursor restore.
            tokens = [new UnrecognizedSequenceToken(text)];
        }
        else if (textEvent)
        {
            tokens = [new TextToken(text)];
        }
        else if ((evt is Hex1bMouseEvent && modes.MouseEncoding != TerminalMouseEncoding.Sgr) ||
            evt is Hex1bKeyEvent { Alt: true } ||
            text.StartsWith("\x1b[1;", StringComparison.Ordinal) || text is "\x1b[Z" or "\x1b\x1b[Z")
        {
            // These input forms do not round-trip through the output serializer
            // (modified cursor/F1–F4 keys, backtab, and non-SGR mouse reports).
            tokens = [new UnrecognizedSequenceToken(text)];
        }
        else
        {
            tokens = AnsiTokenizer.Tokenize(text);
        }
        return bytes;
    }
    
    /// <summary>
    /// Decodes xterm modifier code to Hex1bModifiers.
    /// Modifier code format: bits + 1, where bit 0=Shift, bit 1=Alt, bit 2=Ctrl.
    /// </summary>
    private static Hex1bModifiers DecodeXtermModifiers(int modifierCode)
    {
        if (modifierCode < 2) return Hex1bModifiers.None;
        return (Hex1bModifiers)((modifierCode - 1) & (int)(Hex1bModifiers.Shift | Hex1bModifiers.Alt | Hex1bModifiers.Control));
    }
    
    private async Task PumpWorkloadOutputAsync(CancellationToken ct)
    {
        var localWorkloadEnded = false;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                ReadOnlyMemory<byte> data;
                IReadOnlyList<AnsiToken>? preTokenizedTokens = null;
                Hmp1TerminalState? remoteState = null;
                Hmp1KgpAnimationState? animationState = null;
                Hmp1ActivityState? activityState = null;
                TerminalProgramStatusSnapshot? programStatusState = null;
                Hmp1ScrollbackState? scrollbackState = null;
                Hmp1CommandMarkState? commandMarkState = null;
                Hmp1WorkloadAdapter? remoteSource = null;
                var hasLocalReset = false;
                var isStateSync = false;
                var keyboardQueryEpoch = 0;
                var popsAppKeyboard = false;
                byte[]? pooledItemBuffer = null;
                List<AnsiToken>? pooledItemTokens = null;
                Action<List<AnsiToken>>? pooledItemTokensReturn = null;

                if (_workload is IHmp1TerminalOutputSource remoteWorkload)
                {
                    var item = await AwaitOutputReadAsync(remoteWorkload.ReadTerminalOutputAsync(ct));
                    remoteState = item.State;
                    animationState = item.AnimationState;
                    activityState = item.ActivityState;
                    programStatusState = item.ProgramStatusState;
                    scrollbackState = item.ScrollbackState;
                    commandMarkState = item.CommandMarkState;
                    remoteSource = item.Source;
                    hasLocalReset = item.HasLocalReset;
                    isStateSync = item.IsStateSync;
                    data = item.Bytes;
                }
                else if (_workload is IHex1bTerminalTokenWorkloadAdapter tokenWorkload)
                {
                    var item = await AwaitOutputReadAsync(tokenWorkload.ReadOutputItemAsync(ct));
                    if (_workload is Hex1bAppWorkloadAdapter appOutput)
                        Volatile.Write(ref _appOutputReadsReceived, appOutput.AsyncOutputReadClaims);
                    data = item.Bytes;
                    preTokenizedTokens = item.Tokens;
                    pooledItemBuffer = item.PooledBuffer;
                    pooledItemTokens = item.PooledTokens;
                    pooledItemTokensReturn = item.PooledTokensReturn;
                    keyboardQueryEpoch = item.KeyboardQueryEpoch;
                    popsAppKeyboard = item.PopsAppKeyboard;
                }
                else
                {
                    data = await AwaitOutputReadAsync(_workload.ReadOutputAsync(ct));
                }
                
                if (data.IsEmpty && remoteState is null && animationState is null &&
                    activityState is null && programStatusState is null && scrollbackState is null && commandMarkState is null)
                {
                    if (pooledItemBuffer is not null)
                        System.Buffers.ArrayPool<byte>.Shared.Return(pooledItemBuffer);
                    if (pooledItemTokens is not null && pooledItemTokensReturn is not null)
                        pooledItemTokensReturn(pooledItemTokens);

                    // Channel empty - this is a frame boundary
                    await NotifyWorkloadFiltersFrameCompleteAsync();

                    // Some adapters report cancellation with an empty read; that is not end of output.
                    ct.ThrowIfCancellationRequested();

                    // An empty read is EOF: the workload ended and all buffered output was read.
                    if (_workload is Hex1bTerminalChildProcess { HasExited: false } child)
                        await child.WaitForExitAsync(ct);
                    localWorkloadEnded = _workload is StandardProcessWorkloadAdapter or Hex1bTerminalChildProcess;
                    break;
                }

                Interlocked.Add(ref _outputBytesRead, data.Length);

                var outputStateLock = _workload is IHmp1TerminalOutputSource ? Hmp1OutputStateLock : _hmp1OutputStateLock;
                var outputStateLockTaken = false;
                try
                {
                if (outputStateLock is not null)
                {
                    await outputStateLock.WaitAsync(ct);
                    outputStateLockTaken = true;
                }
                // Publish connection geometry and its replay as one output-state
                // transaction. A browser must not become ready on the empty replica.
                if (isStateSync)
                {
                    await ApplyHmp1ReplayAsync(data, remoteState, activityState, scrollbackState, commandMarkState,
                        programStatusState, remoteSource, hasLocalReset, ct);
                    remoteSource?.CompleteInitialReplay(null);
                    continue;
                }
                if (remoteState is not null)
                    await ApplyHmp1StateAsync(remoteState);
                if (animationState is not null)
                    ApplyHmp1KgpAnimationState(animationState);
                if (programStatusState is not null)
                    RestoreProgramStatus(programStatusState);
                if (data.IsEmpty)
                    continue;
                var rawPresentationPassthrough =
                    _presentationFilters.Count == 0 &&
                    _presentation is not ICellImpactAwarePresentationAdapter;
                var rawProcessingFastPath =
                    _workloadFilters.Count == 0 &&
                    rawPresentationPassthrough;
                if (rawPresentationPassthrough && !_disposed && _presentation is not null)
                {
                    // Native/raw presentations own the original workload bytes. Forward each
                    // read before framing, decoding, filters, raster work, or snapshots.
                    var passthroughStarted = Stopwatch.GetTimestamp();
                    await WriteAppPresentationAsync(data, keyboardQueryEpoch, popsAppKeyboard, remoteSource, hasLocalReset, ct);
                    _metrics.TerminalRawPassthroughDuration.Record(
                        Stopwatch.GetElapsedTime(passthroughStarted).TotalMilliseconds);
                    _metrics.TerminalOutputBytes.Record(data.Length);
                }

                IReadOnlyList<AnsiToken> tokens;
                IReadOnlyDictionary<DcsToken, DcsFrame>? framedDcs = null;

                if (preTokenizedTokens != null &&
                    !_discardingProgramStatus &&
                    !_dcsByteStreamParser.HasPendingInput &&
                    string.IsNullOrEmpty(_incompleteSequenceBuffer))
                {
                    tokens = NormalizePreTokenizedTokens(preTokenizedTokens);
                }
                else
                {
                    var tokenization = TokenizeRawWorkloadOutput(data.Span);
                    tokens = tokenization.Tokens;
                    framedDcs = tokenization.FramedDcs;
                }
                
                _metrics.TerminalOutputTokens.Record(tokens.Count);
                
                // FAST PATH: If no filters are active AND presentation doesn't need cell impacts,
                // apply tokens to buffer and forward bytes directly.
                // This is crucial for programs like tmux that are sensitive to output timing
                if (rawProcessingFastPath)
                {
                    // Still apply tokens to internal buffer so CreateSnapshot() works
                    Hmp1ApplyingWorkloadOutput = true;
                    ApplyTokens(tokens, framedDcs);
                    Hmp1ApplyingWorkloadOutput = false;
                    continue;
                }
                
                // Notify workload filters with tokens
                await NotifyWorkloadFiltersOutputAsync(tokens);
                
                // HWT reads authoritative snapshots but still needs its per-batch callback.
                Hmp1ApplyingWorkloadOutput = true;
                var appliedTokens = ApplyTokensWithImpacts(tokens, framedDcs,
                    collectImpacts: PresentationRequiresAppliedTokens);
                Hmp1ApplyingWorkloadOutput = false;
                if (_disposed)
                    continue;
                
                // Forward to presentation if present
                if (_presentation != null)
                {
                    // Check if presentation adapter wants cell impacts directly
                    if (_presentation is ICellImpactAwarePresentationAdapter impactAware)
                    {
                        // Run through presentation filters first if any
                        if (_presentationFilters.Count > 0)
                        {
                            await NotifyPresentationFiltersOutputAsync(appliedTokens);
                            if (_disposed)
                                continue;
                        }
                        // Send applied tokens with impacts directly to the adapter
                        await impactAware.WriteOutputWithImpactsAsync(appliedTokens, ct);
                    }
                    else if (!rawPresentationPassthrough)
                    {
                        // Pass through presentation filters, serialize and send
                        var filteredTokens = await NotifyPresentationFiltersOutputAsync(appliedTokens);
                        if (_disposed)
                            continue;
                        var filteredBytes = Tokens.AnsiTokenUtf8Serializer.Serialize(filteredTokens);
                        await WriteAppPresentationAsync(filteredBytes, keyboardQueryEpoch, popsAppKeyboard, remoteSource, hasLocalReset, ct);
                        _metrics.TerminalOutputBytes.Record(filteredBytes.Length);
                    }
                }
                }
                catch (Exception error)
                {
                    remoteSource?.CompleteInitialReplay(error);
                    throw;
                }
                finally
                {
                    Hmp1ApplyingWorkloadOutput = false;
                    Hmp1ReplayActivityState = null;
                    Hmp1ReplayProgramStatusState = null;
                    Hmp1ReplayScrollbackState = null;
                    Hmp1ReplayCommandMarkState = null;
                    if (outputStateLockTaken)
                        outputStateLock!.Release();
                    if (pooledItemBuffer is not null)
                        System.Buffers.ArrayPool<byte>.Shared.Return(pooledItemBuffer);
                    if (pooledItemTokens is not null && pooledItemTokensReturn is not null)
                        pooledItemTokensReturn(pooledItemTokens);
                }
            }
        }
        catch (OperationCanceledException error)
        {
            // Normal shutdown
            (_workload as IHmp1TerminalOutputSource)?.Hmp1Workload?.CompleteInitialReplay(error);
        }
        catch (Exception ex)
        {
            (_workload as IHmp1TerminalOutputSource)?.Hmp1Workload?.CompleteInitialReplay(ex);
            ReportPumpFault("workload output pump", ex);
        }
        finally
        {
            foreach (var boundary in _dcsByteStreamParser.Complete().Frames)
                RecordDcsFrame(boundary.Frame);
            if (localWorkloadEnded)
                await ExpireLocalProgramStatusAsync(ct);
        }
    }

    /// <summary>Captures the unfinished text-tokenizer escape prefix for raw output continuation.</summary>
    internal ReadOnlyMemory<byte> CapturePendingAnsiOutput()
    {
        // Filtered presentations receive serialized complete tokens, not raw
        // continuations, so there is no partial wire sequence to restore.
        if (_presentationFilters.Count > 0 || _presentation is ICellImpactAwarePresentationAdapter)
            return ReadOnlyMemory<byte>.Empty;

        // Restore decoder bytes before the byte framer's held ESC, which may be
        // the first byte of ST. Neither is represented by the decoded OSC prefix.
        // The caller holds Hmp1OutputStateLock.
        // An oversized OSC has no retained body, but a new replica must still
        // discard its continuation. This bounded, inert seed re-enters exactly
        // that framing state without carrying any untrusted discarded content.
        var prefix = _discardingProgramStatus
            ? "\x1b]7501;" + new string('x', TerminalProgramStatusCodec.MaximumSequenceBytes - 7 + 1)
            : _incompleteSequenceBuffer;
        var pendingEscape = _dcsByteStreamParser.HasPendingGroundEscape ||
            _discardingProgramStatus && _discardedProgramStatusEscape;
        var prefixBytes = Encoding.UTF8.GetByteCount(prefix);
        var pending = new byte[prefixBytes + _pendingUtf8OutputLength +
            (pendingEscape ? 1 : 0)];
        Encoding.UTF8.GetBytes(prefix, pending);
        _pendingUtf8Output.AsSpan(0, _pendingUtf8OutputLength).CopyTo(pending.AsSpan(prefixBytes));
        if (pendingEscape)
            pending[^1] = 0x1b;
        return pending;
    }

    private RawOutputTokenization TokenizeRawWorkloadOutput(ReadOnlySpan<byte> data)
    {
        var batch = _dcsByteStreamParser.Process(data);
        var tokens = new List<AnsiToken>();
        Dictionary<DcsToken, DcsFrame>? framedDcs = null;
        var textOffset = 0;

        foreach (var boundary in batch.Frames)
        {
            AppendDecodedTokens(
                batch.TextBytes.Span[textOffset..boundary.TextByteOffset],
                tokens,
                flushAtBoundary: true);
            textOffset = boundary.TextByteOffset;

            var frame = boundary.Frame;
            RecordDcsFrame(frame);
            if (frame.Status is DcsSequenceStatus.Cancelled or DcsSequenceStatus.Unterminated)
            {
                continue;
            }

            var token = new DcsToken(Encoding.Latin1.GetString(frame.RetainedContent.Span));
            token.AttachRawPayload(frame.RetainedContent);
            tokens.Add(token);
            framedDcs ??= new Dictionary<DcsToken, DcsFrame>(ReferenceEqualityComparer.Instance);
            framedDcs.Add(token, frame);
        }

        AppendDecodedTokens(batch.TextBytes.Span[textOffset..], tokens);
        return new RawOutputTokenization(tokens, framedDcs);
    }

    private void AppendDecodedTokens(
        ReadOnlySpan<byte> data,
        List<AnsiToken> tokens,
        bool flushAtBoundary = false)
    {
        if (data.IsEmpty && !flushAtBoundary)
        {
            return;
        }

        var charCount = _utf8Decoder.GetCharCount(data, flushAtBoundary);
        var chars = new char[charCount];
        _utf8Decoder.GetChars(data, chars, flushAtBoundary);
        TrackPendingUtf8Output(data, flushAtBoundary);
        var decodedText = new string(chars);

        var text = _incompleteSequenceBuffer + decodedText;
        _incompleteSequenceBuffer = "";
        text = FilterProgramStatusFraming(text, flushAtBoundary);

        var extracted = ExtractIncompleteEscapeSequence(text, recognizeC1Dcs: false);
        if (flushAtBoundary)
        {
            _utf8Decoder.Reset();
            _discardingProgramStatus = false;
            _discardedProgramStatusEscape = false;
        }
        else
        {
            _incompleteSequenceBuffer = extracted.incompleteSequence;
        }

        if (!string.IsNullOrEmpty(extracted.completeText))
        {
            tokens.AddRange(AnsiTokenizer.TokenizeWithoutDcs(extracted.completeText));
        }
        if (flushAtBoundary && !string.IsNullOrEmpty(extracted.incompleteSequence))
        {
            tokens.Add(new UnrecognizedSequenceToken(extracted.incompleteSequence));
        }
    }

    private void TrackPendingUtf8Output(ReadOnlySpan<byte> data, bool flush)
    {
        if (flush)
        {
            _pendingUtf8OutputLength = 0;
            return;
        }

        // Only a valid, incomplete scalar at the end of the stream can remain in
        // the UTF-8 decoder. Keep its original bytes for late-attachment replay.
        Span<byte> tail = stackalloc byte[3];
        var dataLength = Math.Min(data.Length, tail.Length);
        var priorLength = Math.Min(_pendingUtf8OutputLength, tail.Length - dataLength);
        _pendingUtf8Output.AsSpan(_pendingUtf8OutputLength - priorLength, priorLength).CopyTo(tail);
        data[^dataLength..].CopyTo(tail[priorLength..]);
        tail = tail[..(priorLength + dataLength)];
        _pendingUtf8OutputLength = 0;
        for (var start = 0; start < tail.Length; start++)
        {
            var suffix = tail[start..];
            if (Rune.DecodeFromUtf8(suffix, out _, out _) != System.Buffers.OperationStatus.NeedMoreData)
                continue;
            suffix.CopyTo(_pendingUtf8Output);
            _pendingUtf8OutputLength = suffix.Length;
            break;
        }
    }

    private void RecordDcsFrame(DcsFrame frame)
    {
        _metrics.TerminalDcsBytes.Record(frame.ByteCount);

        var dispatchKind = frame.Status switch
        {
            DcsSequenceStatus.Cancelled => "cancelled",
            DcsSequenceStatus.Malformed => "malformed",
            DcsSequenceStatus.Unterminated => "unterminated",
            _ when frame.RetentionLimitExceeded => "retention_limit",
            _ when frame.Introducer.IsSixel => "sixel",
            _ => "unsupported",
        };
        _metrics.TerminalDcsDispatches.Add(
            1,
            new KeyValuePair<string, object?>("kind", dispatchKind));

        if (frame.Status == DcsSequenceStatus.Cancelled)
        {
            _metrics.TerminalDcsCancellations.Add(1);
        }
        if (frame.Status == DcsSequenceStatus.Malformed)
        {
            _metrics.TerminalDcsMalformedRecoveries.Add(1);
        }
        if (frame.RetentionLimitExceeded)
        {
            _metrics.TerminalDcsRetentionLimitEvents.Add(1);
        }

        if (frame.Introducer.IsSixel)
        {
            _metrics.TerminalSixelOutcomes.Add(
                1,
                new KeyValuePair<string, object?>(
                    "outcome",
                    frame.SixelResult.Outcome.ToString().ToLowerInvariant()));
        }
    }

    private void RecordSixelStateEvent(SixelStateEvent stateEvent)
    {
        var action = stateEvent.Kind switch
        {
            SixelStateEventKind.ImageAllocated => "image_allocated",
            SixelStateEventKind.ImageDeduplicated => "image_deduplicated",
            SixelStateEventKind.ImageRejected => "image_rejected",
            SixelStateEventKind.ImageReleased => "image_released",
            SixelStateEventKind.PlacementAdded => "placement_added",
            SixelStateEventKind.PlacementDamaged => "placement_damaged",
            SixelStateEventKind.PlacementEvicted => "placement_evicted",
            _ => "unknown",
        };
        _metrics.TerminalSixelResources.Add(
            stateEvent.Count,
            new KeyValuePair<string, object?>("action", action),
            new KeyValuePair<string, object?>("reason", stateEvent.Reason));

        if (stateEvent.Reason is "history_limit" or
            "placement_limit" or
            "image_limit" or
            "logical_pixel_limit" or
            "retained_byte_limit")
        {
            _metrics.TerminalSixelLimitEvents.Add(
                stateEvent.Count,
                new KeyValuePair<string, object?>("limit", stateEvent.Reason));
        }
    }

    private sealed record RawOutputTokenization(
        IReadOnlyList<AnsiToken> Tokens,
        IReadOnlyDictionary<DcsToken, DcsFrame>? FramedDcs);

    private void ReportPumpFault(string pumpName, Exception error)
    {
        if (error is OperationCanceledException && _disposeCts.IsCancellationRequested)
        {
            return;
        }

        TracePump($"{pumpName} faulted: {error}");
        _pumpFaultTcs.TrySetResult((pumpName, error));
    }

    private static void TracePump(string message)
    {
        var tracePath = Environment.GetEnvironmentVariable("HEX1B_TERMINAL_PUMP_TRACE_FILE");
        if (string.IsNullOrWhiteSpace(tracePath))
        {
            return;
        }

        try
        {
            File.AppendAllText(tracePath, $"{DateTime.UtcNow:O} {message}{Environment.NewLine}");
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static IReadOnlyList<AnsiToken> NormalizePreTokenizedTokens(IReadOnlyList<AnsiToken> tokens)
    {
        // When Hex1bApp provides pre-tokenized output, DCS sequences (Sixel) are currently
        // represented as raw UnrecognizedSequenceToken payloads (ESC P ... ST). The terminal
        // processing path expects them as DcsToken to track sixels and update internal state.
        List<AnsiToken>? normalized = null;

        for (int i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];

            if (token is UnrecognizedSequenceToken unrec)
            {
                AnsiToken? replacement = null;

                if (TryExtractDcsPayload(unrec.Sequence, out var dcsPayload))
                {
                    replacement = new DcsToken(dcsPayload);
                }
                else if (TryExtractKgpToken(unrec.Sequence, out var kgpControlData, out var kgpPayload))
                {
                    replacement = new KgpToken(kgpControlData, kgpPayload);
                }

                if (replacement != null)
                {
                    normalized ??= new List<AnsiToken>(tokens.Count);
                    if (normalized.Count == 0)
                    {
                        for (int j = 0; j < i; j++)
                        {
                            normalized.Add(tokens[j]);
                        }
                    }

                    normalized.Add(replacement);
                    continue;
                }
            }

            if (normalized != null)
            {
                normalized.Add(token);
            }
        }

        return normalized ?? tokens;
    }

    private static bool TryExtractDcsPayload(string sequence, out string payload)
    {
        payload = "";

        int dataStart;
        if (sequence.Length >= 2 && sequence[0] == '\x1b' && sequence[1] == 'P')
        {
            dataStart = 2;
        }
        else if (sequence.Length >= 1 && sequence[0] == '\x90')
        {
            dataStart = 1;
        }
        else
        {
            return false;
        }

        // Find ST: ESC \ or 0x9C
        int dataEnd = -1;
        for (int i = dataStart; i < sequence.Length; i++)
        {
            if (i + 1 < sequence.Length && sequence[i] == '\x1b' && sequence[i + 1] == '\\')
            {
                dataEnd = i;
                break;
            }

            if (sequence[i] == '\x9c')
            {
                dataEnd = i;
                break;
            }
        }

        if (dataEnd < 0)
            return false;

        payload = sequence.Substring(dataStart, dataEnd - dataStart);
        return true;
    }

    /// <summary>
    /// Extracts KGP control data and payload from an APC sequence string (ESC _ G ... ST).
    /// </summary>
    private static bool TryExtractKgpToken(string sequence, out string controlData, out string payload)
    {
        controlData = "";
        payload = "";

        // Check for APC start: ESC _ (0x1b 0x5f)
        int dataStart;
        if (sequence.Length >= 2 && sequence[0] == '\x1b' && sequence[1] == '_')
        {
            dataStart = 2;
        }
        else if (sequence.Length >= 1 && sequence[0] == '\x9f')
        {
            dataStart = 1;
        }
        else
        {
            return false;
        }

        // Must start with 'G' to be a KGP sequence
        if (dataStart >= sequence.Length || sequence[dataStart] != 'G')
            return false;

        dataStart++; // Skip 'G'

        // Find ST: ESC \ or 0x9C
        int dataEnd = -1;
        for (int i = dataStart; i < sequence.Length; i++)
        {
            if (i + 1 < sequence.Length && sequence[i] == '\x1b' && sequence[i + 1] == '\\')
            {
                dataEnd = i;
                break;
            }
            if (sequence[i] == '\x9c')
            {
                dataEnd = i;
                break;
            }
        }

        if (dataEnd < 0)
            return false;

        var content = sequence.Substring(dataStart, dataEnd - dataStart);

        // Split on ';' - control data is before, payload is after
        var semicolonIndex = content.IndexOf(';');
        if (semicolonIndex < 0)
        {
            controlData = content;
            payload = "";
        }
        else
        {
            controlData = content.Substring(0, semicolonIndex);
            payload = content.Substring(semicolonIndex + 1);
        }

        return true;
    }

    private async Task ParseAndDispatchInputAsync(ReadOnlyMemory<byte> data, IHex1bTerminalWorkloadAdapter workload, CancellationToken ct)
    {
        var message = Encoding.UTF8.GetString(data.Span);
        var i = 0;

        while (i < message.Length && !ct.IsCancellationRequested)
        {
            // Check for DA1 response
            if (TryParseDA1Response(message, i, out var da1Consumed))
            {
                i += da1Consumed;
                continue;
            }

            // Check for ANSI escape sequence
            if (message[i] == '\x1b' && i + 1 < message.Length)
            {
                if (message[i + 1] == '[')
                {
                    // CSI sequence
                    if (i + 2 < message.Length && message[i + 2] == '<')
                    {
                        var (mouseEvent, mouseConsumed) = ParseSgrMouseSequence(message, i);
                        if (mouseEvent != null)
                        {
                            await workload.WriteInputEventAsync(mouseEvent, ct);
                            i += mouseConsumed;
                            continue;
                        }
                    }

                    var (csiEvent, csiConsumed) = ParseCsiSequence(message, i);
                    if (csiEvent != null)
                    {
                        await workload.WriteInputEventAsync(csiEvent, ct);
                    }
                    i += csiConsumed;
                }
                else if (message[i + 1] == 'O')
                {
                    var (ss3Event, ss3Consumed) = ParseSS3Sequence(message, i);
                    if (ss3Event != null)
                    {
                        await workload.WriteInputEventAsync(ss3Event, ct);
                    }
                    i += ss3Consumed;
                }
                else
                {
                    // ESC followed by a printable character = Alt+key combination
                    // For example: ESC f = Alt+F, ESC 1 = Alt+1
                    var nextChar = message[i + 1];
                    var altKeyEvent = ParseAltKeyInput(nextChar);
                    if (altKeyEvent != null)
                    {
                        await workload.WriteInputEventAsync(altKeyEvent, ct);
                        i += 2; // Consume both ESC and the following character
                    }
                    else
                    {
                        // Unknown escape sequence, just emit Escape
                        await workload.WriteInputEventAsync(
                            new Hex1bKeyEvent(Hex1bKey.Escape, '\x1b', Hex1bModifiers.None), ct);
                        i++;
                    }
                }
            }
            else if (char.IsHighSurrogate(message[i]) && i + 1 < message.Length && char.IsLowSurrogate(message[i + 1]))
            {
                var text = message.Substring(i, 2);
                await workload.WriteInputEventAsync(Hex1bKeyEvent.FromText(text), ct);
                i += 2;
            }
            else
            {
                var keyEvent = ParseKeyInput(message[i]);
                if (keyEvent != null)
                {
                    await workload.WriteInputEventAsync(keyEvent, ct);
                }
                i++;
            }
        }
    }

    // === Screen Buffer APIs (Testing/Debugging) ===

    /// <summary>
    /// Gets the current cursor X position (0-based).
    /// Automatically flushes pending output before returning.
    /// </summary>
    internal int CursorX
    {
        get
        {
            return _cursorX;
        }
    }

    /// <summary>
    /// Gets the current cursor Y position (0-based).
    /// Automatically flushes pending output before returning.
    /// </summary>
    internal int CursorY
    {
        get
        {
            return _cursorY;
        }
    }

    /// <summary>
    /// Gets whether the terminal is currently in alternate screen mode.
    /// Automatically flushes pending output before returning.
    /// </summary>
    internal bool InAlternateScreen
    {
        get
        {
            return _inAlternateScreen;
        }
    }

    /// <summary>Gets whether the terminal has a pending wrap (for testing).</summary>
    internal bool PendingWrap => _pendingWrap;

    internal long OutputBytesRead => Interlocked.Read(ref _outputBytesRead);

    internal TerminalInputModes InputModes
    {
        get
        {
            lock (_bufferLock)
            {
                return new TerminalInputModes(
                    _appCursorKeysMode, _appKeypadMode, _bracketedPasteMode,
                    TerminalInputEncoder.MouseTracking(
                        _mouseProtocolX10, _mouseProtocolNormal, _mouseProtocolButton, _mouseProtocolAny),
                    _mouseEncodingSgr ? TerminalMouseEncoding.Sgr :
                        _mouseEncodingUrxvt ? TerminalMouseEncoding.Urxvt :
                        _mouseEncodingUtf8 ? TerminalMouseEncoding.Utf8 : TerminalMouseEncoding.Legacy,
                    _width, _height,
                    (_inAlternateScreen ? _alternateKeyboardMode : _mainKeyboardMode).Flags);
            }
        }
    }

    // Replayable terminal mode accessors. See the field declarations near the
    // top of the file for the rationale. These are exposed as internal so that
    // Hex1b.Automation.Hex1bTerminalSnapshot (same assembly) can capture them
    // for presentation-adapter replay.
    internal bool CursorVisible => _cursorVisible;
    internal bool BracketedPasteEnabled => _bracketedPasteMode;
    internal bool ApplicationCursorKeysEnabled => _appCursorKeysMode;
    internal bool ApplicationKeypadEnabled => _appKeypadMode;
    internal bool FocusEventsEnabled => _focusEventReporting;
    internal bool MouseProtocolX10Enabled => _mouseProtocolX10;
    internal bool MouseProtocolNormalEnabled => _mouseProtocolNormal;
    internal bool MouseProtocolHighlightEnabled => _mouseProtocolHighlight;
    internal bool MouseProtocolButtonEnabled => _mouseProtocolButton;
    internal bool MouseProtocolAnyEnabled => _mouseProtocolAny;
    internal bool MouseEncodingUtf8Enabled => _mouseEncodingUtf8;
    internal bool MouseEncodingSgrEnabled => _mouseEncodingSgr;
    internal bool MouseEncodingUrxvtEnabled => _mouseEncodingUrxvt;
    internal int CursorShape => _cursorShape;

    /// <summary>
    /// The scrollback buffer, if one was configured via <see cref="Hex1bTerminalOptions.ScrollbackCapacity"/>.
    /// </summary>
    internal ScrollbackBuffer? Scrollback => _scrollbackBuffer;

    /// <summary>
    /// Gets the number of rows currently stored in the scrollback buffer.
    /// Returns 0 if scrollback is not enabled.
    /// </summary>
    public int ScrollbackCount
    {
        get
        {
            lock (_bufferLock)
            {
                return _scrollbackBuffer?.Count ?? 0;
            }
        }
    }

    /// <summary>
    /// Gets a snapshot of up to <paramref name="count"/> most recent scrollback rows,
    /// ordered oldest to newest. Thread-safe.
    /// </summary>
    /// <param name="count">Maximum number of rows to return.</param>
    /// <returns>Array of scrollback rows, or empty array if scrollback is not enabled.</returns>
    public ScrollbackRow[] GetScrollbackRows(int count)
    {
        lock (_bufferLock)
        {
            return _scrollbackBuffer?.GetLines(count) ?? [];
        }
    }

    /// <summary>
    /// Gets an atomic snapshot of the current screen buffer with its dimensions and cursor position.
    /// Thread-safe — acquires the buffer lock.
    /// </summary>
    /// <returns>A tuple containing the buffer copy, width, height, cursor X, and cursor Y.</returns>
    internal (TerminalCell[,] Buffer, int Width, int Height, int CursorX, int CursorY) GetScreenBufferSnapshot()
    {
        lock (_bufferLock)
        {
            var copy = _screenBuffer.CopyCells();
            return (copy, _width, _height, _cursorX, _cursorY);
        }
    }

    internal Hex1bTerminalSnapshotState CaptureSnapshotState(
        int scrollbackLines,
        ScrollbackWidth scrollbackWidth,
        int? textViewportTop = null,
        bool includeAllKgpImages = false,
        bool includeSavedTitles = false)
    {
        lock (_bufferLock)
        {
            var screenBuffer = new TerminalCell[_height, _width];
            var lineRenditions = _screenBuffer.CopyRenditions();
            if (textViewportTop is int top)
            {
                var text = GetTextBuffer();
                for (var row = 0; row < _height; row++)
                {
                    lineRenditions[row] = text.LineRendition(top + row);
                    for (var column = 0; column < _width; column++)
                        screenBuffer[row, column] = text.Cell(top + row, column);
                }
            }
            else
                _screenBuffer.CopyCellsTo(screenBuffer);
            for (int y = 0; y < _height; y++)
            {
                for (int x = 0; x < _width; x++)
                {
                    screenBuffer[y, x].TrackedHyperlink?.AddRef();
                }
            }

            var allScrollbackEntries = textViewportTop is null && !_inAlternateScreen && _scrollbackBuffer is { } scrollback
                ? scrollback.GetEntries(scrollback.Count)
                : [];
            var selectedScrollbackEntries = !_inAlternateScreen && scrollbackLines > 0
                ? _scrollbackBuffer?.GetEntries(scrollbackLines) ?? []
                : [];
            var scrollbackRows = new ScrollbackRow[selectedScrollbackEntries.Length];
            for (var i = 0; i < selectedScrollbackEntries.Length; i++)
                scrollbackRows[i] = selectedScrollbackEntries[i].Row;
            var retainedScrollbackWidth = _width;
            if (scrollbackWidth == ScrollbackWidth.Original)
            {
                foreach (var row in scrollbackRows)
                    retainedScrollbackWidth = Math.Max(retainedScrollbackWidth, row.OriginalWidth);
            }

            foreach (var row in scrollbackRows)
            {
                var retainedCellCount = Math.Min(row.Cells.Length, retainedScrollbackWidth);
                for (int x = 0; x < retainedCellCount; x++)
                {
                    row.Cells[x].TrackedHyperlink?.AddRef();
                }
            }

            (IReadOnlyList<KgpPlacement> Placements, IReadOnlyDictionary<uint, KgpImageData> Images) kgp =
                textViewportTop is not null ? ([], new Dictionary<uint, KgpImageData>()) :
                _kgpGraphicsState.CaptureActiveSnapshot(
                allScrollbackEntries,
                selectedScrollbackEntries.Length,
                screenBuffer,
                retainedScrollbackWidth,
                _height,
                Capabilities.CellPixelWidth,
                Capabilities.CellPixelHeight,
                includeAllKgpImages, lineRenditions);
            (IReadOnlyList<SixelPlacement> Placements, IReadOnlyDictionary<byte[], SixelData> Images) sixel =
                textViewportTop is not null ? ([], new Dictionary<byte[], SixelData>()) :
                _sixelGraphicsState.CaptureActiveSnapshot(
                allScrollbackEntries,
                selectedScrollbackEntries.Length,
                _height,
                retainedScrollbackWidth);
            return new Hex1bTerminalSnapshotState(
                _width,
                _height,
                _cursorX,
                _cursorY,
                _inAlternateScreen,
                _cursorVisible && textViewportTop is null,
                _bracketedPasteMode,
                _appCursorKeysMode,
                _appKeypadMode,
                _focusEventReporting,
                _mouseProtocolX10,
                _mouseProtocolNormal,
                _mouseProtocolHighlight,
                _mouseProtocolButton,
                _mouseProtocolAny,
                _mouseEncodingUtf8,
                _mouseEncodingSgr,
                _mouseEncodingUrxvt,
                _cursorShape,
                DateTimeOffset.UtcNow,
                _timeProvider.GetUtcNow(),
                Capabilities.CellPixelWidth,
                Capabilities.CellPixelHeight,
                screenBuffer,
                scrollbackRows,
                kgp.Placements,
                kgp.Images,
                sixel.Placements,
                sixel.Images,
                _currentHyperlink?.Data,
                _windowTitle,
                _iconName,
                includeSavedTitles ? Array.AsReadOnly(_titleStack.ToArray()) : [],
                _activityState.Progress,
                _activityState.ShellIntegration,
                _activityState.WorkingDirectory,
                [.. _commandMarks])
            {
                LineRenditions = lineRenditions,
                ProgramStatus = _programStatus,
                KittyKeyboardFlags = (_inAlternateScreen ? _alternateKeyboardMode : _mainKeyboardMode).Flags,
                MainKittyKeyboardStack = _mainKeyboardMode.CaptureStack(),
                AlternateKittyKeyboardStack = _alternateKeyboardMode.CaptureStack()
            };
        }
    }

    /// <summary>
    /// Enters alternate screen mode (for testing purposes).
    /// In headless mode, this just sets the flag and clears the buffer.
    /// </summary>
    internal void EnterAlternateScreen()
    {
        ApplyTokens(AnsiTokenizer.Tokenize("\x1b[?1049h"));
    }

    /// <summary>
    /// Exits alternate screen mode (for testing purposes).
    /// In headless mode, this just clears the flag.
    /// </summary>
    internal void ExitAlternateScreen()
    {
        ApplyTokens(AnsiTokenizer.Tokenize("\x1b[?1049l"));
    }

    /// <summary>
    /// Gets a copy of the current screen buffer.
    /// Automatically flushes pending output before returning.
    /// </summary>
    /// <param name="addTrackedObjectRefs">
    /// If true, adds references to tracked objects in the copied cells.
    /// The caller is responsible for releasing these refs when done.
    /// </param>
    internal TerminalCell[,] GetScreenBuffer(bool addTrackedObjectRefs = false)
    {
        lock (_bufferLock)
        {
            var copy = _screenBuffer.CopyCells();

            return copy;
        }
    }

    /// <summary>
    /// Gets the text content of the screen buffer as a string, with lines separated by newlines.
    /// Automatically flushes pending output before returning.
    /// </summary>
    internal string GetScreenText()
    {
        return GetScreenTextInternal();
    }

    // Internal version that doesn't flush (for use after already flushing)
    private string GetScreenTextInternal()
    {
        var sb = new StringBuilder();
        for (int y = 0; y < _height; y++)
        {
            for (int x = 0; x < _width; x++)
            {
                var ch = _screenBuffer[y, x].Character;
                // Skip empty continuation cells (used for wide characters)
                if (ch.Length > 0)
                {
                    sb.Append(ch);
                }
            }
            if (y < _height - 1)
            {
                sb.AppendLine();
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// Gets the text content of a specific line (0-based).
    /// Automatically flushes pending output before returning.
    /// </summary>
    internal string GetLine(int lineIndex)
    {
        return GetLineInternal(lineIndex);
    }

    // Internal version that doesn't flush (for use after already flushing)
    private string GetLineInternal(int lineIndex)
    {
        if (lineIndex < 0 || lineIndex >= _height)
            throw new ArgumentOutOfRangeException(nameof(lineIndex));

        var sb = new StringBuilder(_width);
        for (int x = 0; x < _width; x++)
        {
            var ch = _screenBuffer[lineIndex, x].Character;
            // Skip empty continuation cells (used for wide characters)
            if (ch.Length > 0)
            {
                sb.Append(ch);
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// Gets the text content of a specific line, trimmed of trailing whitespace.
    /// Automatically flushes pending output before returning.
    /// </summary>
    internal string GetLineTrimmed(int lineIndex) => GetLine(lineIndex).TrimEnd();

    /// <summary>
    /// Gets all non-empty lines from the screen buffer.
    /// Automatically flushes pending output before returning.
    /// </summary>
    internal IEnumerable<string> GetNonEmptyLines()
    {
        for (int y = 0; y < _height; y++)
        {
            var line = GetLineInternal(y).TrimEnd();
            if (!string.IsNullOrWhiteSpace(line))
            {
                yield return line;
            }
        }
    }

    /// <summary>
    /// Checks if the screen contains the specified text anywhere.
    /// Automatically flushes pending output before checking.
    /// </summary>
    internal bool ContainsText(string text)
    {
        var screenText = GetScreenTextInternal();
        return screenText.Contains(text, StringComparison.Ordinal);
    }

    /// <summary>
    /// Finds all occurrences of the specified text on the screen.
    /// Returns a list of (line, column) positions.
    /// Automatically flushes pending output before searching.
    /// </summary>
    internal List<(int Line, int Column)> FindText(string text)
    {
        var results = new List<(int, int)>();
        for (int y = 0; y < _height; y++)
        {
            var line = GetLineInternal(y);
            var index = 0;
            while ((index = line.IndexOf(text, index, StringComparison.Ordinal)) >= 0)
            {
                results.Add((y, index));
                index++;
            }
        }
        return results;
    }

    // === Input Injection APIs (Testing) ===

    /// <summary>
    /// Sends any input event to the terminal (for testing).
    /// This is the unified API for injecting keyboard, mouse, and other events.
    /// Parsed-input workloads receive the original event; raw workloads receive encoded bytes.
    /// </summary>
    /// <param name="evt">The event to send.</param>
    internal void SendEvent(Hex1bEvent evt)
    {
        if (_workloadInputMode == Hex1bTerminalInputMode.ParsedEvents)
        {
            if (!_workload.TryWriteInputEvent(evt))
                throw new InvalidOperationException("The workload did not accept the input event. Use asynchronous input injection to wait for capacity.");
        }
        else
        {
            var bytes = EncodeInputEvent(evt, out _);
            if (bytes.Length > 0)
            {
                // Fire and forget - synchronous API can't wait for async write
                _ = WriteWorkloadInputAsync(bytes, CancellationToken.None);
            }
        }
    }
    
    /// <summary>
    /// Sends an input event to the workload asynchronously.
    /// Parsed-input workloads receive the original event; raw workloads receive encoded bytes.
    /// </summary>
    /// <param name="evt">The event to send.</param>
    /// <param name="ct">Cancellation token.</param>
    internal async Task SendEventAsync(Hex1bEvent evt, CancellationToken ct = default)
    {
        if (_workloadInputMode == Hex1bTerminalInputMode.ParsedEvents)
        {
            await _workload.WriteInputEventAsync(evt, ct);
        }
        else
        {
            var bytes = EncodeInputEvent(evt, out var tokens);
            if (bytes.Length > 0)
            {
                await WriteWorkloadInputAsync(bytes, ct);
                
                // Also notify filters of the input
                await NotifyWorkloadFiltersInputAsync(tokens);
            }
        }
    }

    /// <summary>
    /// Sends raw input bytes to the workload.
    /// </summary>
    /// <param name="bytes">The bytes to send.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task SendInputAsync(byte[] bytes, CancellationToken ct = default)
    {
        await WriteWorkloadInputAsync(bytes, ct);
    }

    private async ValueTask WriteWorkloadInputAsync(ReadOnlyMemory<byte> bytes, CancellationToken ct)
    {
        await _workloadInputWriteLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _workload.WriteInputAsync(bytes, ct).ConfigureAwait(false);
        }
        finally
        {
            _workloadInputWriteLock.Release();
        }
    }

    /// <summary>
    /// Creates an immutable snapshot of the current terminal state.
    /// Useful for assertions and wait conditions in tests.
    /// Automatically flushes pending output before creating the snapshot.
    /// </summary>
    public Hex1bTerminalSnapshot CreateSnapshot()
    {
        return new Hex1bTerminalSnapshot(this);
    }

    internal Hex1bTerminalSnapshot CreateSnapshot(bool includeAllKgpImages, bool includeSavedTitles = false)
        => new(this,
            CaptureSnapshotState(0, ScrollbackWidth.CurrentTerminal, includeAllKgpImages: includeAllKgpImages,
                includeSavedTitles: includeSavedTitles),
            ScrollbackWidth.CurrentTerminal, TerminalCell.Empty);

    internal Hex1bTerminalSnapshot CreateSnapshot(out Hmp1TerminalState? remoteState)
    {
        lock (_bufferLock)
        {
            remoteState = _hmp1State;
            return new Hex1bTerminalSnapshot(this);
        }
    }

    private async Task ApplyHmp1StateAsync(Hmp1TerminalState state)
    {
        if (!state.Connected && UsesHmp1KeyboardPresentation)
            await CompleteHmp1KeyboardPresentationOnDisconnectAsync();
        bool resized;
        lock (_bufferLock)
        {
            _hmp1State = state;
            resized = state.Width > 0 && state.Height > 0 &&
                (_width != state.Width || _height != state.Height);
            if (resized)
                Resize(state.Width, state.Height);
        }
        if (resized)
        {
            await NotifyPresentationFiltersResizeAsync(state.Width, state.Height);
            await NotifyWorkloadFiltersResizeAsync(state.Width, state.Height);
        }
        NotifyPresentationInvalidated();
    }

    internal void ApplyHmp1KgpAnimationState(Hmp1KgpAnimationState checkpoint)
    {
        if (_disposed || !Capabilities.SupportsKgp)
            return;
        if (checkpoint.Images is null)
            throw new InvalidDataException("Missing KGP animation checkpoint images.");
        lock (_bufferLock)
        {
            var now = _timeProvider.GetUtcNow();
            foreach (var image in checkpoint.Images)
                ActiveKgpImageStore.RestoreAnimationPlayback(image, now);
            RefreshKgpAnimationTimerUnsafe();
        }
        NotifyPresentationInvalidated();
    }

    /// <summary>
    /// Creates an immutable snapshot of the current terminal state, optionally including
    /// lines from the scrollback buffer.
    /// </summary>
    /// <param name="scrollbackLines">Number of scrollback lines to include above the visible area. Zero means no scrollback.</param>
    /// <param name="scrollbackWidth">Controls how scrollback line widths are adapted in the snapshot.</param>
    /// <param name="voidCell">The cell used to fill void regions where the snapshot is wider than a row's original content. Defaults to <see cref="TerminalCell.Empty"/> (a space with no attributes).</param>
    /// <returns>A snapshot with scrollback lines prepended above the visible content.</returns>
    public Hex1bTerminalSnapshot CreateSnapshot(int scrollbackLines, ScrollbackWidth scrollbackWidth = ScrollbackWidth.CurrentTerminal, TerminalCell? voidCell = null)
    {
        return new Hex1bTerminalSnapshot(this, scrollbackLines, scrollbackWidth, voidCell ?? TerminalCell.Empty);
    }

    /// <summary>
    /// Resizes the terminal, preserving content where possible.
    /// If the presentation adapter implements <see cref="ITerminalReflowProvider"/>,
    /// soft-wrapped lines are re-wrapped to the new width.
    /// </summary>
    public void Resize(int newWidth, int newHeight)
    {
        bool deferNotification;
        lock (_bufferLock)
        {
            // Check if the presentation adapter supports reflow and has it enabled
            if (_presentation is ITerminalReflowProvider { ReflowEnabled: true } reflowProvider)
            {
                ResizeWithReflow(newWidth, newHeight, reflowProvider);
            }
            else
            {
                var anchors = PrepareTextAnchorReflow();
                var historyCount = GetTextBuffer().HistoryCount;
                var croppedAnchors = anchors.Select(a => a.Position)
                    .Where(a => a.Row < historyCount ||
                        (a.Row - historyCount < newHeight &&
                         InternalTerminalReflow.RetainsTextColumn(_width, newWidth,
                             _screenBuffer.GetRendition(a.Row - historyCount), a.Column,
                             a.Column < _width ? _screenBuffer[a.Row - historyCount, a.Column].Character : null)))
                    .ToArray();
                _textAnchorReflowPending = true;
                if (_width != newWidth || _height != newHeight)
                    InvalidateTextCoordinates();
                ResizeWithCrop(newWidth, newHeight);
                ApplyTextAnchorReflow(anchors, croppedAnchors, 0);
                _pendingWrap = false;
            }
            EnsureTabStops(newWidth);
            
            // Reset margins on resize - this matches xterm behavior
            _marginRight = newWidth - 1;
            if (_marginLeft > _marginRight)
                _marginLeft = 0;
            
            // Reset scroll region on resize - this matches xterm behavior
            // The scroll region should cover the full new screen height
            _scrollTop = 0;
            _scrollBottom = newHeight - 1;
            
            CollectExpiredTextAnchors();
            PublishCaptureResizeUnsafe();
            deferNotification = _deferHmp1ReplayCallbacks;
        }
        if (!deferNotification)
            NotifyPresentationInvalidated();
    }

    private void ResizeWithReflow(int newWidth, int newHeight, ITerminalReflowProvider reflowProvider)
    {
        var textAnchors = PrepareTextAnchorReflow();
        // Build the ReflowContext from current state
        var screenRows = new TerminalCell[_height][];
        for (int y = 0; y < _height; y++)
        {
            var row = new TerminalCell[_width];
            for (int x = 0; x < _width; x++)
                row[x] = _screenBuffer[y, x];
            screenRows[y] = row;
        }

        // Get scrollback rows
        var scrollbackEntries = !_inAlternateScreen && _scrollbackBuffer is { } scrollback
            ? scrollback.GetEntries(scrollback.Count)
            : [];
        var scrollbackRows = new ReflowScrollbackRow[scrollbackEntries.Length];
        for (int i = 0; i < scrollbackEntries.Length; i++)
        {
            var row = scrollbackEntries[i].Row;
            scrollbackRows[i] = new ReflowScrollbackRow(row.Cells, row.OriginalWidth) { Rendition = row.Rendition };
        }

        var context = new ReflowContext(
            screenRows, scrollbackRows,
            _width, _height, newWidth, newHeight,
            _cursorX, _cursorY, _inAlternateScreen,
            _cursorSaved ? _savedCursorX : null,
            _cursorSaved ? _savedCursorY : null)
        {
            PendingWrap = _pendingWrap,
            SavedPendingWrap = _savedPendingWrap,
            LineRenditions = _screenBuffer.CopyRenditions()
        };

        var kgpReflow = _kgpGraphicsState.PrepareActiveReflow(scrollbackEntries);
        var sixelReflow = _sixelGraphicsState.PrepareActiveReflow(scrollbackEntries);
        var internalResult = default(InternalReflowResult);
        var hasKgpLineage = false;
        if (reflowProvider is IInternalTerminalReflowProvider internalReflow)
        {
            var mergedAnchors = new List<TerminalReflowAnchor>(
                kgpReflow.Anchors.Count + sixelReflow.Anchors.Count);
            mergedAnchors.AddRange(kgpReflow.Anchors);
            mergedAnchors.AddRange(sixelReflow.Anchors);
            mergedAnchors.AddRange(textAnchors.Select(a => a.Position));
            hasKgpLineage = internalReflow.TryReflowWithAnchors(
                context,
                mergedAnchors,
                out internalResult);
        }

        var result = hasKgpLineage ? internalResult.Reflow : reflowProvider.Reflow(context);
        result.ValidateLineRenditions(context);
        _textAnchorReflowPending = true;
        if (_width != newWidth || _height != newHeight)
            InvalidateTextCoordinates();

        // Apply the reflowed screen buffer
        var newBuffer = new TerminalScreenBuffer(newWidth, newHeight);
        for (int y = 0; y < newHeight; y++)
        {
            if (y < result.LineRenditions.Length)
                newBuffer.SetRendition(y, result.LineRenditions[y]);
            if (y < result.ScreenRows.Length)
            {
                for (int x = 0; x < newWidth && x < result.ScreenRows[y].Length; x++)
                {
                    newBuffer[y, x] = result.ScreenRows[y][x];
                    // AddRef tracked objects in the new buffer
                    newBuffer[y, x].TrackedHyperlink?.AddRef();
                }
                for (int x = result.ScreenRows[y].Length; x < newWidth; x++)
                    newBuffer[y, x] = TerminalCell.Empty;
            }
            else
            {
                for (int x = 0; x < newWidth; x++)
                    newBuffer[y, x] = TerminalCell.Empty;
            }
        }

        ScrollbackReplacementResult replacement;
        if (_inAlternateScreen)
        {
            replacement = new ScrollbackReplacementResult(
                Entries: [],
                DiscardedRowCount: result.ScrollbackRows.Length);
        }
        else if (_scrollbackBuffer is not null && hasKgpLineage)
        {
            replacement = _scrollbackBuffer.ReplaceRows(
                result.ScrollbackRows,
                _timeProvider.GetUtcNow());
        }
        else if (_scrollbackBuffer is not null)
        {
            _scrollbackBuffer.Clear();
            foreach (var sbRow in result.ScrollbackRows)
            {
                _scrollbackBuffer.PushWithIdentity(sbRow.Cells, sbRow.OriginalWidth, _timeProvider.GetUtcNow(), sbRow.Rendition);
            }

            replacement = new ScrollbackReplacementResult(
                _scrollbackBuffer.GetEntries(_scrollbackBuffer.Count),
                Math.Max(0, result.ScrollbackRows.Length - _scrollbackBuffer.Capacity));
        }
        else
        {
            replacement = new ScrollbackReplacementResult(
                Entries: [],
                DiscardedRowCount: result.ScrollbackRows.Length);
        }

        // Keep the old owners alive until both screen and history have acquired
        // their replacements, including cells moving between the two.
        _screenBuffer.ReleaseHyperlinks();
        _screenBuffer = newBuffer;
        _width = newWidth;
        _height = newHeight;
        _cursorX = Math.Clamp(result.CursorX, 0, newWidth - 1);
        _cursorY = Math.Clamp(result.CursorY, 0, newHeight - 1);
        for (var row = 0; row < newHeight; row++)
            CropLineRendition(row);
        _cursorX = Math.Min(_cursorX, LineWidth(_cursorY) - 1);
        _pendingWrap = result.PendingWrap;
        ApplyTextAnchorReflow(textAnchors, hasKgpLineage ? internalResult.Anchors : [],
            replacement.DiscardedRowCount);

        // Update saved cursor if the reflow strategy reflowed it
        if (result.NewSavedCursorX.HasValue && result.NewSavedCursorY.HasValue)
        {
            _savedCursorX = Math.Clamp(result.NewSavedCursorX.Value, 0, newWidth - 1);
            _savedCursorY = Math.Clamp(result.NewSavedCursorY.Value, 0, newHeight - 1);
            _savedPendingWrap = result.SavedPendingWrap;
        }

        if (hasKgpLineage)
        {
            _kgpGraphicsState.ApplyActiveReflow(
                kgpReflow,
                internalResult.Anchors,
                result.ScrollbackRows.Length,
                replacement,
                newWidth,
                newHeight,
                Capabilities.CellPixelWidth,
                Capabilities.CellPixelHeight);
            _sixelGraphicsState.ApplyActiveReflow(
                sixelReflow,
                internalResult.Anchors,
                result.ScrollbackRows.Length,
                replacement,
                newWidth,
                newHeight);
        }
        else
        {
            // Public third-party reflow providers do not expose row lineage.
            // Keep active placements at physical coordinates and clip them;
            // clearing the old main scrollback released unprovable history.
            _kgpGraphicsState.ClipActivePlacementsToViewport(
                newWidth,
                newHeight,
                Capabilities.CellPixelWidth,
                Capabilities.CellPixelHeight);
            _sixelGraphicsState.ClipActivePlacementsToViewport(newWidth, newHeight);
        }

        if (!_inAlternateScreen)
        {
            _kgpGraphicsState.ClipActiveScreenToViewport(
                replacement.Entries,
                newWidth,
                newHeight,
                Capabilities.CellPixelWidth,
                Capabilities.CellPixelHeight);
            _sixelGraphicsState.ClipActiveScreenToViewport(replacement.Entries, newWidth, newHeight);
        }
    }

    private void ResizeWithCrop(int newWidth, int newHeight)
    {
        var newBuffer = new TerminalScreenBuffer(newWidth, newHeight);

        // Copy existing content that fits in the new size
        var copyHeight = Math.Min(_height, newHeight);
        var copyWidth = Math.Min(_width, newWidth);
        for (int y = 0; y < copyHeight; y++)
        {
            newBuffer.SetRendition(y, _screenBuffer.GetRendition(y));
            for (int x = 0; x < copyWidth; x++)
            {
                newBuffer[y, x] = _screenBuffer[y, x];
            }
            var edge = newBuffer[y, newWidth - 1];
            if (!string.IsNullOrEmpty(edge.Character) && DisplayWidth.GetGraphemeWidth(edge.Character) > 1)
            {
                edge.TrackedHyperlink?.Release();
                newBuffer[y, newWidth - 1] = TerminalCell.Empty;
            }
        }
        
        // Release tracked objects from cells that are being removed
        // (cells outside the new bounds)
        for (int y = 0; y < _height; y++)
        {
            for (int x = 0; x < _width; x++)
            {
                // Skip cells that were copied to the new buffer
                if (y < copyHeight && x < copyWidth)
                    continue;
                    
                _screenBuffer[y, x].TrackedHyperlink?.Release();
            }
        }

        _screenBuffer = newBuffer;
        _width = newWidth;
        _height = newHeight;
        _cursorX = Math.Min(_cursorX, newWidth - 1);
        _cursorY = Math.Min(_cursorY, newHeight - 1);
        for (var row = 0; row < newHeight; row++)
            CropLineRendition(row);
        _cursorX = Math.Min(_cursorX, LineWidth(_cursorY) - 1);
        if (_inAlternateScreen)
        {
            _kgpGraphicsState.ClipActivePlacementsToViewport(
                newWidth,
                newHeight,
                Capabilities.CellPixelWidth,
                Capabilities.CellPixelHeight);
            _sixelGraphicsState.ClipActivePlacementsToViewport(newWidth, newHeight);
        }
        else
        {
            var historyRows = _scrollbackBuffer is { } scrollback
                ? scrollback.GetEntries(scrollback.Count)
                : [];
            _kgpGraphicsState.ClipActiveScreenToViewport(
                historyRows,
                newWidth,
                newHeight,
                Capabilities.CellPixelWidth,
                Capabilities.CellPixelHeight);
            _sixelGraphicsState.ClipActiveScreenToViewport(historyRows, newWidth, newHeight);
        }
    }

    // === Screen Buffer Parsing ===

    /// <summary>
    /// Sets a cell in the screen buffer, properly managing tracked object references.
    /// Releases the old cell's tracked object (if any) and adds a reference for the new one (if any).
    /// </summary>
    /// <param name="y">The row position (0-based).</param>
    /// <param name="x">The column position (0-based).</param>
    /// <param name="newCell">The new cell value.</param>
    /// <param name="impacts">Optional list to record the cell impact for delta tracking.</param>
    /// <param name="damageSixel">Whether this cell write destructively damages overlapping Sixel pixels.</param>
    private void SetCell(int y, int x, TerminalCell newCell, List<CellImpact>? impacts = null, bool damageSixel = true)
    {
        ref var oldCell = ref _screenBuffer[y, x];

        // Release old hyperlink data reference
        oldCell.TrackedHyperlink?.Release();
        
        // Note: new cell's tracked object already has a reference from GetOrCreateSixel/GetOrCreateHyperlink
        // or was explicitly AddRef'd by the caller before creating the cell
        // No need to AddRef here - the caller is responsible for getting the object
        // with the correct refcount
        
        oldCell = newCell;

        if (damageSixel && _sixelGraphicsState.ActivePlacements.Count != 0 && x < LineWidth(y))
        {
            var columnScale = _screenBuffer.GetRendition(y) == LineRendition.SingleWidth ? 1 : 2;
            for (var physicalColumn = x * columnScale; physicalColumn < Math.Min(_width, (x + 1) * columnScale); physicalColumn++)
                if (_sixelGraphicsState.DamageActiveCell(y, physicalColumn))
                    _currentGraphicsImpacts?.Add(new TerminalGraphicsImpact(
                        TerminalGraphicsImpactKind.SixelDamaged, physicalColumn, y, 1, 1));
        }
        
        // Record the impact if tracking is enabled
        impacts?.Add(new CellImpact(x, y, newCell));
    }

    /// <summary>
    /// Gets the number of distinct Sixel images currently reachable from the
    /// active screen's graphics state.
    /// </summary>
    /// <remarks>
    /// This deliberately counts distinct <em>images</em> (identity-deduplicated
    /// raster resources), matching the historical dedup semantics of the old
    /// <see cref="TrackedObjectStore"/>-backed counter it replaces. Use
    /// <see cref="SixelPlacementCount"/> for the number of placements, which
    /// may exceed the image count when placements share raster content,
    /// protocol metrics, and cell span.
    /// </remarks>
    internal int TrackedSixelCount => _sixelGraphicsState.ActiveImages.Count;

    /// <summary>
    /// Gets the number of tracked hyperlink objects in the store.
    /// Useful for testing to verify cleanup behavior.
    /// </summary>
    internal int TrackedHyperlinkCount => _trackedObjects.HyperlinkCount;

    /// <summary>
    /// Gets the number of live Sixel placements on the active screen.
    /// </summary>
    internal int SixelPlacementCount => _sixelGraphicsState.ActivePlacements.Count;

    internal int SixelHistoryPlacementCount => _sixelGraphicsState.MainHistoryPlacementCount;

    internal long SixelRetainedByteCount => _sixelGraphicsState.ActiveRetainedBytes;

    internal long GraphicsRetainedByteCount =>
        checked(ActiveKgpImageStore.TotalSize + SixelRetainedByteCount);

    internal long GraphicsReservedDecodedByteCount => ActiveKgpImageStore.ReservedDecodedBytes;

    internal long GraphicsChargedByteCount =>
        checked(ActiveKgpImageStore.ChargedSize + SixelRetainedByteCount);

    internal Diagnostics.Hex1bMetrics DiagnosticsMetrics => _metrics;

    /// <summary>
    /// Gets the live Sixel placements on the active screen, for test/inspection use.
    /// </summary>
    internal IReadOnlyList<SixelPlacement> SixelPlacements => _sixelGraphicsState.ActivePlacements;

    /// <summary>
    /// Gets the Sixel image painted at the specified cell position, if any.
    /// When multiple placements overlap a cell, returns the topmost one (the
    /// placement with the highest write sequence).
    /// </summary>
    internal SixelData? GetSixelDataAt(int x, int y)
    {
        if (x < 0 || x >= _width || y < 0 || y >= _height)
            return null;

        SixelPlacement? topmost = null;
        foreach (var placement in _sixelGraphicsState.ActivePlacements)
        {
            if (!placement.CoversCell(y, x))
                continue;
            if (topmost is null || placement.Sequence > topmost.Sequence)
                topmost = placement;
        }

        return topmost?.Image;
    }

    /// <summary>
    /// Checks whether the active screen has any Sixel placement that paints
    /// at least one cell (geometry-only placements do not count).
    /// </summary>
    internal bool ContainsSixelData()
    {
        foreach (var placement in _sixelGraphicsState.ActivePlacements)
        {
            if (placement.HasPaintedExtent)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Gets the hyperlink data at the specified cell position, if any.
    /// Returns null if the cell doesn't contain hyperlink data.
    /// </summary>
    internal HyperlinkData? GetHyperlinkDataAt(int x, int y)
    {
        if (x < 0 || x >= _width || y < 0 || y >= _height)
            return null;
        return _screenBuffer[y, x].HyperlinkData;
    }

    /// <summary>
    /// Gets the tracked hyperlink object at the specified cell position, if any.
    /// Returns null if the cell doesn't contain hyperlink data.
    /// Useful for testing reference count behavior.
    /// </summary>
    internal TrackedObject<HyperlinkData>? GetTrackedHyperlinkAt(int x, int y)
    {
        if (x < 0 || x >= _width || y < 0 || y >= _height)
            return null;
        return _screenBuffer[y, x].TrackedHyperlink;
    }

    /// <summary>
    /// Checks if any cell in the screen buffer contains hyperlink data.
    /// </summary>
    internal bool ContainsHyperlinkData()
    {
        for (int y = 0; y < _height; y++)
        {
            for (int x = 0; x < _width; x++)
            {
                if (_screenBuffer[y, x].TrackedHyperlink is not null)
                    return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Creates a blank cell for erase operations, preserving the current background color per ECMA-48.
    /// </summary>
    private TerminalCell CreateEraseCell()
    {
        if (_currentBackground is null)
            return TerminalCell.Empty;
        return new TerminalCell(" ", null, _currentBackground, CellAttributes.None, 0, default);
    }

    private void ClearBuffer(bool respectProtection = false, List<CellImpact>? impacts = null)
    {
        InvalidateTextAnchorsInRange(0, _height - 1, 0, _width, respectProtection);
        var eraseCell = CreateEraseCell();
        for (int y = 0; y < _height; y++)
        {
            ClearScreenRow(y, 0, _width - 1, eraseCell, impacts, respectProtection);
        }
        if (!respectProtection)
        {
            _currentForeground = null;
            _currentBackground = null;
            _currentUnderlineColor = null;
            _currentUnderlineStyle = UnderlineStyle.None;
        }
    }
    
    /// <summary>
    /// Clears the internal buffer without generating cell impacts.
    /// Used when the presentation adapter handles alternate screen natively.
    /// </summary>
    private void ClearBufferInternal()
    {
        InvalidateTextAnchorsInRange(0, _height - 1, 0, _width);
        for (int y = 0; y < _height; y++)
        {
            ClearScreenRow(y, 0, _width - 1, TerminalCell.Empty, null, damageSixel: false);
        }
        _currentForeground = null;
        _currentBackground = null;
        _currentUnderlineColor = null;
        _currentUnderlineStyle = UnderlineStyle.None;
    }

    /// <summary>
    /// Applies a list of ANSI tokens to the screen buffer.
    /// </summary>
    /// <remarks>
    /// This method works with pre-tokenized input, which is useful when tokens
    /// have been processed through workload filters.
    /// </remarks>
    /// <param name="tokens">The tokens to apply.</param>
    /// <param name="framedDcs">Structured DCS frames already parsed from raw bytes.</param>
    internal void ApplyTokens(
        IReadOnlyList<AnsiToken> tokens,
        IReadOnlyDictionary<DcsToken, DcsFrame>? framedDcs = null)
    {
        lock (_bufferLock)
        {
            if (_disposed)
                return;

            using var application = new CaptureApplication(this);
            foreach (var token in tokens)
            {
                if (_disposed)
                    break;

                int cursorXBefore = _cursorX;
                int cursorYBefore = _cursorY;
                if (!ApplyToken(token, null, framedDcs))
                {
                    if (_captures is not null)
                        FailCapturesUnsafe(new InvalidOperationException("Output application was interrupted during capture."));
                    RestoreValidCursorAfterAbortedScroll(cursorXBefore, cursorYBefore);
                    break;
                }
            }

            CollectExpiredTextAnchors();
            RefreshKgpAnimationTimerUnsafe();
            PublishCaptureOutputUnsafe(tokens, framedDcs);
        }
        PresentationInvalidated?.Invoke();
    }

    private bool PresentationRequiresAppliedTokens =>
        _presentation is not Hwt1PresentationAdapter || _presentationFilters.Count != 0;

    /// <summary>
    /// Applies a list of ANSI tokens to the screen buffer, optionally capturing each token's impact.
    /// </summary>
    /// <remarks>
    /// This method tracks which cells were modified by each token and captures cursor movement.
    /// The returned <see cref="AppliedToken"/> list contains metadata useful for delta encoding
    /// and other presentation filters.
    /// </remarks>
    /// <param name="tokens">The tokens to apply.</param>
    /// <param name="framedDcs">Structured DCS frames already parsed from raw bytes.</param>
    /// <param name="collectImpacts">Whether to collect impacts. Active captures always enable collection.</param>
    /// <returns>Applied tokens with impacts and cursor changes, or an empty list when collection is disabled.</returns>
    internal IReadOnlyList<AppliedToken> ApplyTokensWithImpacts(
        IReadOnlyList<AnsiToken> tokens,
        IReadOnlyDictionary<DcsToken, DcsFrame>? framedDcs = null,
        bool collectImpacts = true)
    {
        lock (_bufferLock)
        {
            if (_disposed)
                return [];

            using var application = new CaptureApplication(this);
            // Capture publication uses the successfully applied prefix, not the input batch.
            collectImpacts |= _captures is not null;
            var result = new List<AppliedToken>(collectImpacts ? tokens.Count : 0);
            
            foreach (var token in tokens)
            {
                if (_disposed)
                    break;

                int cursorXBefore = _cursorX;
                int cursorYBefore = _cursorY;
                
                var impacts = collectImpacts ? new List<CellImpact>() : null;
                var graphicsImpacts = collectImpacts ? new List<TerminalGraphicsImpact>() : null;
                _currentGraphicsImpacts = graphicsImpacts;
                bool applied;
                try
                {
                    applied = ApplyToken(token, impacts, framedDcs);
                }
                finally
                {
                    _currentGraphicsImpacts = null;
                }

                if (!applied)
                {
                    if (_captures is not null)
                        FailCapturesUnsafe(new InvalidOperationException("Output application was interrupted during capture."));
                    RestoreValidCursorAfterAbortedScroll(cursorXBefore, cursorYBefore);
                    break;
                }
                
                if (impacts is not null && graphicsImpacts is not null)
                {
                    result.Add(new AppliedToken(
                        token,
                        impacts,
                        cursorXBefore, cursorYBefore,
                        _cursorX, _cursorY)
                    {
                        GraphicsImpacts = graphicsImpacts
                    });
                }
            }

            CollectExpiredTextAnchors();
            RefreshKgpAnimationTimerUnsafe();
            if (_captures is not null)
                PublishCaptureOutputUnsafe(result.Select(item => item.Token).ToArray(), framedDcs);
            PresentationInvalidated?.Invoke();
            return result;
        }
    }

    /// <summary>
    /// Applies a single ANSI token to the screen buffer.
    /// </summary>
    /// <param name="token">The token to apply.</param>
    /// <param name="impacts">Optional list to record cell impacts for delta tracking.</param>
    /// <param name="framedDcs">Structured DCS frames already parsed from raw bytes.</param>
    private bool ApplyToken(
        AnsiToken token,
        List<CellImpact>? impacts,
        IReadOnlyDictionary<DcsToken, DcsFrame>? framedDcs)
    {
        switch (token)
        {
            case LineRenditionToken line:
                SetLineRendition(line.Rendition, impacts);
                break;
            case TextToken textToken:
                return ApplyTextToken(textToken, impacts);
                
            case ControlCharacterToken controlToken:
                return ApplyControlCharacter(controlToken, impacts);
                
            case SgrToken sgrToken:
                ProcessSgr(sgrToken.Parameters);
                break;
                
            case CursorPositionToken cursorToken:
                _pendingWrap = false; // Explicit cursor movement clears pending wrap
                
                // Clear SoftWrap on the current row's last cell if the adapter says to.
                // This breaks the reflow chain — absolute positioning indicates the app
                // is managing screen layout directly.
                if (_presentation is ITerminalReflowProvider { ShouldClearSoftWrapOnAbsolutePosition: true }
                    && _cursorY >= 0 && _cursorY < _height)
                {
                    ref var lastCell = ref _screenBuffer[_cursorY, _width - 1];
                    if ((lastCell.Attributes & CellAttributes.SoftWrap) != 0)
                        lastCell = lastCell with { Attributes = lastCell.Attributes & ~CellAttributes.SoftWrap };
                }
                
                if (_originMode)
                {
                    // Origin mode: positions are relative to scroll region
                    _cursorY = Math.Clamp(_scrollTop + cursorToken.Row - 1, _scrollTop, _scrollBottom);
                    // When DECLRMM is enabled, column is relative to left margin
                    if (_declrmm)
                        _cursorX = Math.Clamp(_marginLeft + cursorToken.Column - 1, _marginLeft, _marginRight);
                    else
                        _cursorX = Math.Clamp(cursorToken.Column - 1, 0, LineWidth(_cursorY) - 1);
                }
                else
                {
                    // Normal mode: positions are absolute
                    var requestedRow = cursorToken.Row - 1;
                    var clampedRow = Math.Clamp(requestedRow, 0, _height - 1);
                    _cursorY = clampedRow;
                    _cursorX = Math.Clamp(cursorToken.Column - 1, 0, LineWidth(_cursorY) - 1);
                }
                break;
                
            case ClearScreenToken clearToken:
                ApplyClearScreen(clearToken.Mode, clearToken.Selective, impacts);
                break;
                
            case ClearLineToken clearLineToken:
                ApplyClearLine(clearLineToken.Mode, clearLineToken.Selective, impacts);
                break;
                
            case PrivateModeToken privateModeToken:
                if (privateModeToken.Mode == 1049 || privateModeToken.Mode == 47 || privateModeToken.Mode == 1047)
                {
                    if (privateModeToken.Enable)
                        DoEnterAlternateScreen(impacts);
                    else
                        DoExitAlternateScreen(impacts);
                }
                else if (privateModeToken.Mode == 6)
                {
                    // DECOM - Origin Mode
                    _originMode = privateModeToken.Enable;
                    // Setting origin mode also moves cursor to home position (within scroll region if enabled)
                    _pendingWrap = false;
                    _cursorX = _marginLeft;
                    _cursorY = _originMode ? _scrollTop : 0;
                }
                else if (privateModeToken.Mode == 69)
                {
                    // DECLRMM - Left Right Margin Mode
                    _declrmm = privateModeToken.Enable;
                    if (_declrmm)
                        _screenBuffer.ResetRenditions();
                    if (!_declrmm)
                    {
                        // When disabled, reset margins to full screen
                        _marginLeft = 0;
                        _marginRight = _width - 1;
                    }
                }
                else if (privateModeToken.Mode == 7)
                {
                    // DECAWM - Auto-wrap Mode
                    _wraparoundMode = privateModeToken.Enable;
                }
                else if (privateModeToken.Mode == 45)
                {
                    // Reverse Wraparound Mode — cursor can wrap backwards past column 0
                    // to the end of the previous line (only if soft-wrapped)
                    _reverseWrapMode = privateModeToken.Enable;
                }
                else if (privateModeToken.Mode == 1045)
                {
                    // Extended Reverse Wraparound Mode (xterm XTREVWRAP2) — like mode 45
                    // but wraps across hard line boundaries and wraps from top to bottom
                    _reverseWrapExtendedMode = privateModeToken.Enable;
                }
                else if (privateModeToken.Mode == 80)
                {
                    // DECSDM - Sixel Display Mode. Hex1b follows the DEC polarity
                    // (set enables Sixel scrolling); the xterm inversion lives in
                    // the compatibility policy rather than in a terminal-name check.
                    _sixelScrollingMode = _sixelColorRegisters.Policy.ResolveSixelScrolling(privateModeToken.Enable);
                }
                else if (privateModeToken.Mode == 8452)
                {
                    // xterm private mode 8452 - place the cursor to the right of a
                    // Sixel graphic instead of returning it to the original column.
                    _sixelCursorToRightMode = privateModeToken.Enable;
                }
                else if (privateModeToken.Mode == 2026)
                {
                    SetSynchronizedOutputMode(privateModeToken.Enable);
                }
                else if (privateModeToken.Mode == 2027)
                {
                    // Grapheme cluster mode — when enabled, multi-codepoint graphemes
                    // (ZWJ sequences, Devanagari ligatures) are combined into single cells.
                    // When disabled, each codepoint is treated individually.
                    _graphemeClusterMode = privateModeToken.Enable;
                }
                else if (privateModeToken.Mode == 1)
                {
                    // DECCKM - Application Cursor Keys Mode
                    _appCursorKeysMode = privateModeToken.Enable;
                }
                else if (privateModeToken.Mode == 9)
                {
                    // X10 mouse compatibility tracking
                    _mouseProtocolX10 = privateModeToken.Enable;
                }
                else if (privateModeToken.Mode == 25)
                {
                    // DECTCEM - Cursor visibility
                    _cursorVisible = privateModeToken.Enable;
                }
                else if (privateModeToken.Mode == 1000)
                {
                    // X11 normal mouse tracking (button press/release)
                    _mouseProtocolNormal = privateModeToken.Enable;
                }
                else if (privateModeToken.Mode == 1001)
                {
                    // X11 hilite mouse tracking
                    _mouseProtocolHighlight = privateModeToken.Enable;
                }
                else if (privateModeToken.Mode == 1002)
                {
                    // Button-event mouse tracking (press/release/drag)
                    _mouseProtocolButton = privateModeToken.Enable;
                }
                else if (privateModeToken.Mode == 1003)
                {
                    // Any-event mouse tracking (also reports motion without buttons)
                    _mouseProtocolAny = privateModeToken.Enable;
                }
                else if (privateModeToken.Mode == 1004)
                {
                    // Focus-in/focus-out reporting
                    _focusEventReporting = privateModeToken.Enable;
                }
                else if (privateModeToken.Mode == 1005)
                {
                    // UTF-8 mouse encoding
                    _mouseEncodingUtf8 = privateModeToken.Enable;
                }
                else if (privateModeToken.Mode == 1006)
                {
                    // SGR mouse encoding
                    _mouseEncodingSgr = privateModeToken.Enable;
                }
                else if (privateModeToken.Mode == 1015)
                {
                    // urxvt mouse encoding
                    _mouseEncodingUrxvt = privateModeToken.Enable;
                }
                else if (privateModeToken.Mode == 2004)
                {
                    // Bracketed paste mode
                    _bracketedPasteMode = privateModeToken.Enable;
                }
                break;
            
            case StandardModeToken stdModeToken:
                if (stdModeToken.Mode == 4)
                {
                    // IRM - Insert/Replace Mode
                    _insertMode = stdModeToken.Enable;
                }
                else if (stdModeToken.Mode == 20)
                {
                    // LNM - Linefeed/New Line Mode
                    _newlineMode = stdModeToken.Enable;
                }
                break;
            
            case LeftRightMarginToken lrmToken:
                // DECSLRM - Set Left Right Margins
                // Only effective when DECLRMM (mode 69) is enabled
                if (_declrmm)
                {
                    // 0 means "use default" — left=1, right=cols
                    var left = lrmToken.Left <= 0 ? 1 : lrmToken.Left;
                    var right = lrmToken.Right <= 0 ? _width : lrmToken.Right;
                    
                    var newLeft = Math.Clamp(left - 1, 0, _width - 1);
                    var newRight = Math.Clamp(right - 1, newLeft, _width - 1);
                    
                    // If left >= right (after clamping), reset to full width
                    if (newLeft >= newRight)
                    {
                        _marginLeft = 0;
                        _marginRight = _width - 1;
                    }
                    else
                    {
                        _marginLeft = newLeft;
                        _marginRight = newRight;
                    }
                    
                    // DECSLRM also moves cursor to home position
                    _pendingWrap = false;
                    _cursorX = _marginLeft;
                    _cursorY = _originMode ? _scrollTop : 0;
                }
                break;
                
            case OscToken oscToken:
                ProcessOscSequence(oscToken.Command, oscToken.Parameters, oscToken.Payload,
                    oscToken.OriginalSequenceByteCount ?? Encoding.UTF8.GetByteCount(
                        oscToken.Command + ";" + (oscToken.Parameters.Length == 0 ? oscToken.Payload :
                            oscToken.Parameters + ";" + oscToken.Payload)) + 2 + (oscToken.UseEscBackslash ? 2 : 1));
                break;
                
            case DcsToken dcsToken:
                ProcessDcsToken(dcsToken, impacts, framedDcs);
                break;
                
            case ScrollRegionToken scrollRegionToken:
                // Store scroll region for future scroll operations (DECSTBM)
                // Top and Bottom are 1-based; we store as 0-based
                // When bottom is 0 or omitted, default to last row
                var sTop = scrollRegionToken.Top <= 0 ? 1 : scrollRegionToken.Top;
                var sBottom = scrollRegionToken.Bottom <= 0 ? _height : scrollRegionToken.Bottom;
                
                if (sTop >= sBottom)
                {
                    // Equal or inverted margins = reset to full screen
                    _scrollTop = 0;
                    _scrollBottom = _height - 1;
                }
                else
                {
                    _scrollTop = Math.Clamp(sTop - 1, 0, _height - 1);
                    _scrollBottom = Math.Clamp(sBottom - 1, _scrollTop, _height - 1);
                }
                // DECSTBM also moves cursor to home position (1,1)
                _pendingWrap = false; // Cursor movement clears pending wrap
                _cursorX = 0;
                _cursorY = 0;
                break;
                
            case SaveCursorToken:
                _savedCursorX = _cursorX;
                _savedCursorY = _cursorY;
                _savedPendingWrap = _pendingWrap;
                _savedCursorProtected = _cursorProtected;
                _cursorSaved = true;
                break;
                
            case RestoreCursorToken:
                // Only restore if cursor was previously saved (matches GNOME Terminal behavior)
                if (_cursorSaved)
                {
                    _cursorY = Math.Clamp(_savedCursorY, 0, _height - 1);
                    _cursorX = Math.Clamp(_savedCursorX, 0, LineWidth(_cursorY) - 1);
                    _pendingWrap = _savedPendingWrap && _cursorX == LineWidth(_cursorY) - 1;
                    _cursorProtected = _savedCursorProtected;
                }
                break;
                
            case CursorShapeToken cursorShapeToken:
                // DECSCUSR — purely presentational, but tracked so a viewer
                // attaching after the workload set a non-default shape sees
                // the same cursor.
                _cursorShape = cursorShapeToken.Shape;
                break;
                
            case CursorMoveToken moveToken:
                ApplyCursorMove(moveToken);
                break;
                
            case CursorColumnToken columnToken:
                _pendingWrap = false; // Explicit column movement clears pending wrap
                _cursorX = Math.Clamp(columnToken.Column - 1, 0, LineWidth(_cursorY) - 1);
                break;
            
            case CursorRowToken rowToken:
                _pendingWrap = false; // Explicit row movement clears pending wrap
                // VPA respects origin mode like CUP
                if (_originMode)
                {
                    _cursorY = Math.Clamp(_scrollTop + rowToken.Row - 1, _scrollTop, _scrollBottom);
                }
                else
                {
                    _cursorY = Math.Clamp(rowToken.Row - 1, 0, _height - 1);
                }
                ClampCursorToLine();
                break;
                
            case ScrollUpToken scrollUpToken:
                for (int i = 0; i < scrollUpToken.Count; i++)
                {
                    if (!ScrollUp(impacts))
                        return false;
                }
                break;
                
            case ScrollDownToken scrollDownToken:
                for (int i = 0; i < scrollDownToken.Count; i++)
                {
                    if (!ScrollDown(impacts))
                        return false;
                }
                break;
                
            case InsertLinesToken insertLinesToken:
                InsertLines(insertLinesToken.Count, impacts);
                break;
                
            case DeleteLinesToken deleteLinesToken:
                DeleteLines(deleteLinesToken.Count, impacts);
                break;
                
            case InsertColumnsToken insertColumnsToken:
                InsertColumns(insertColumnsToken.Count, impacts);
                break;

            case DeleteColumnsToken deleteColumnsToken:
                DeleteColumns(deleteColumnsToken.Count, impacts);
                break;

            case SoftResetToken:
                SetSynchronizedOutputMode(false);
                // DECSTR (CSI ! p): mode-only reset. The screen, the scrollback, the
                // Sixel color registers, placements, and the cursor position all survive.
                _scrollTop = 0;
                _scrollBottom = _height - 1;
                _marginLeft = 0;
                _marginRight = _width - 1;
                _declrmm = false;
                _originMode = false;
                _insertMode = false;
                _newlineMode = false;
                _pendingWrap = false;
                _wraparoundMode = true;
                _reverseWrapMode = false;
                _reverseWrapExtendedMode = false;
                _cursorVisible = true;
                _protectedMode = ProtectedMode.Off;
                _cursorProtected = false;
                _currentForeground = null;
                _currentBackground = null;
                _currentAttributes = CellAttributes.None;
                _currentUnderlineColor = null;
                _currentUnderlineStyle = UnderlineStyle.None;
                _savedCursorX = 0;
                _savedCursorY = 0;
                _savedPendingWrap = false;
                _savedCursorProtected = false;
                _cursorSaved = false;
                _charsetG0 = 'B';
                _charsetG1 = 'B';
                _charsetG2 = 'B';
                _charsetG3 = 'B';
                _activeCharsetSlot = 0;
                ResetSixelModes();
                break;

            case RisToken:
                _mainKeyboardMode.Reset();
                _alternateKeyboardMode.Reset();
                foreach (var anchor in _textAnchors)
                    anchor.RowId = null;
                InvalidateTextAnchorRetention();
                _savedMainTextRowIds = null;
                _savedMainTextHistoryRowIds = null;
                SetActivityState(TerminalActivityState.Default);
                SetProgramStatus(new([]));
                SetSynchronizedOutputMode(false);
                InvalidateTextCoordinates();
                // RIS (ESC c): Full terminal reset — clear screen, reset all state
                ReleaseSavedMainScreenBuffer();
                _inAlternateScreen = false;
                _alternateScreenSavedCursorX = 0;
                _alternateScreenSavedCursorY = 0;
                _scrollTop = 0;
                _scrollBottom = _height - 1;
                _marginLeft = 0;
                _marginRight = _width - 1;
                _declrmm = false;
                _cursorX = 0;
                _cursorY = 0;
                _pendingWrap = false;
                _originMode = false;
                _insertMode = false;
                _newlineMode = false;
                _savedCursorX = 0;
                _savedCursorY = 0;
                _savedPendingWrap = false;
                _savedCursorProtected = false;
                _cursorSaved = false;
                _cursorProtected = false;
                _protectedMode = ProtectedMode.Off;
                _currentForeground = null;
                _currentBackground = null;
                _currentAttributes = CellAttributes.None;
                _currentUnderlineColor = null;
                _currentUnderlineStyle = UnderlineStyle.None;
                _lastPrintedCell = TerminalCell.Empty;
                _hasLastPrintedCell = false;
                _lastPrintedCellX = 0;
                _lastPrintedCellY = 0;
                _lastPrintedCellWidth = 0;
                _pendingGraphemeCombine = false;
                _wraparoundMode = true;
                _reverseWrapMode = false;
                _reverseWrapExtendedMode = false;
                _graphemeClusterMode = true;
                _currentHyperlink?.Release();
                _currentHyperlink = null;
                _charsetG0 = 'B';
                _charsetG1 = 'B';
                _charsetG2 = 'B';
                _charsetG3 = 'B';
                _activeCharsetSlot = 0;
                _sixelColorRegisters.Reset();
                ResetSixelModes();
                InitializeTabStops();
                // Clear screen
                for (int row = 0; row < _height; row++)
                {
                    ClearScreenRow(row, 0, _width - 1, TerminalCell.Empty, impacts);
                }
                _scrollbackBuffer?.Clear();
                _kgpGraphicsState.Reset();
                _sixelGraphicsState.Reset();
                break;
                
            case DecalnToken:
                // DECALN: Fill entire screen with 'E', reset margins and cursor
                InvalidateTextAnchorsInRange(0, _height - 1, 0, _width);
                _scrollTop = 0;
                _scrollBottom = _height - 1;
                _marginLeft = 0;
                _marginRight = _width - 1;
                _cursorX = 0;
                _cursorY = 0;
                _pendingWrap = false;
                for (int row = 0; row < _height; row++)
                {
                    ClearScreenRow(row, 0, _width - 1,
                        TerminalCell.Empty with { Character = "E" }, impacts);
                }
                break;
                
            case DeleteCharacterToken deleteCharToken:
                DeleteCharacters(deleteCharToken.Count, impacts);
                break;
                
            case InsertCharacterToken insertCharToken:
                InsertCharacters(insertCharToken.Count, impacts);
                break;
                
            case EraseCharacterToken eraseCharToken:
                EraseCharacters(eraseCharToken.Count, impacts);
                break;
                
            case RectangularEraseToken rectEraseToken:
                EraseRectangularArea(rectEraseToken, impacts);
                break;

            case DecscaToken decscaToken:
                ApplyDecsca(decscaToken.Mode);
                break;
                
            case RepeatCharacterToken repeatToken:
                return RepeatLastCharacter(repeatToken.Count, impacts);
                
            case BackTabToken:
                // CBT (CSI Z): Back tab — move cursor to previous tab stop.
                // When DECLRMM is enabled and cursor is at or right of the left margin,
                // CBT clamps to the left margin instead of column 0.
                _pendingWrap = false;
                if (_cursorX > 0)
                {
                    int cbtLeftEdge = (_declrmm && _cursorX >= _marginLeft) ? _marginLeft : 0;
                    _cursorX = PrevTabStop(_cursorX, cbtLeftEdge);
                }
                break;
                
            case IndexToken:
                // Move cursor down one line, scroll if at bottom of scroll region
                if (_cursorY == _scrollBottom)
                {
                    // At bottom of scroll region — scroll if within L/R margins (or no L/R margins)
                    if (!_declrmm || (_cursorX >= _marginLeft && _cursorX <= _marginRight))
                    {
                        if (!ScrollUp(impacts))
                            return false;
                    }
                    // else: cursor stays put (stuck at scroll bottom, outside L/R margin)
                }
                else if (_cursorY < _height - 1)
                {
                    _cursorY++;
                }
                ClampCursorToLine();
                break;
                
            case ReverseIndexToken:
                // Move cursor up one line, scroll if at top of scroll region
                if (_cursorY == _scrollTop)
                {
                    // At top of scroll region — scroll down if within L/R margins (or no L/R margins)
                    if (!_declrmm || (_cursorX >= _marginLeft && _cursorX <= _marginRight))
                    {
                        if (!ScrollDown(impacts))
                            return false;
                    }
                    // else: cursor stays put (stuck at scroll top, outside L/R margin)
                }
                else if (_cursorY > 0)
                {
                    _cursorY--;
                }
                ClampCursorToLine();
                break;
            
            case CharacterSetToken csToken:
                // Designate a character set to one of the G0-G3 slots.
                // ESC ( X → G0, ESC ) X → G1, ESC * X → G2, ESC + X → G3
                // X = 'B' for ASCII/UTF-8, '0' for DEC special graphics
                switch (csToken.Target)
                {
                    case 0: _charsetG0 = csToken.Charset; break;
                    case 1: _charsetG1 = csToken.Charset; break;
                    case 2: _charsetG2 = csToken.Charset; break;
                    case 3: _charsetG3 = csToken.Charset; break;
                }
                break;
            
            case KeypadModeToken kpToken:
                // ESC = / ESC > — DECKPAM/DECKPNM. Tracked so that a viewer
                // attaching after the workload entered application-keypad
                // mode sees the same numeric/application-keypad behaviour.
                _appKeypadMode = kpToken.Application;
                break;
                
            case UnrecognizedSequenceToken unrecognized:
                var keyboardMode = _inAlternateScreen ? _alternateKeyboardMode : _mainKeyboardMode;
                if (keyboardMode.Apply(unrecognized.Sequence, out var keyboardQuery) && keyboardQuery &&
                    !_presentation.AnswersProtocolQueriesDirectly &&
                    _workload is not Hex1bAppWorkloadAdapter { Capabilities.SupportsKittyKeyboard: true })
                {
                    _ = SendProtocolResponseAsync(Encoding.ASCII.GetBytes($"\x1b[?{(int)keyboardMode.Flags}u"));
                }
                break;
                
            case KgpToken kgpToken:
                ProcessKgpCommand(kgpToken);
                break;
                
            case TabSetToken:
                _tabStops[_cursorX] = true;
                break;

            case TabClearToken tabClear:
                // TBC (CSI Ps g): Tab Clear
                if (tabClear.Mode == 0)
                {
                    // Clear tab stop at current cursor position
                    if (_cursorX < _tabStops.Length)
                        _tabStops[_cursorX] = false;
                }
                else if (tabClear.Mode == 3)
                {
                    // Clear all tab stops
                    Array.Clear(_tabStops);
                }
                break;
                
            case DeviceStatusReportToken dsr:
                HandleDeviceStatusReport(dsr);
                break;

            case DeviceAttributesQueryToken:
                HandleDeviceAttributesQuery();
                break;

            case WindowOperationToken windowOp:
                HandleWindowOperationQuery(windowOp);
                break;
        }

        return !_disposed;
    }

    /// <summary>
    /// Answers a primary Device Attributes (DA1) query on behalf of the workload,
    /// unless the active presentation is a real upstream terminal that will already
    /// answer it itself.
    /// </summary>
    /// <remarks>
    /// See <see href="https://github.com/mitchdenny/hex1b/issues/455">#455</see> for
    /// the query-ownership model: <see cref="ConsolePresentationAdapter"/> is the
    /// only presentation whose
    /// <see cref="IHex1bTerminalPresentationAdapter.AnswersProtocolQueriesDirectly"/>
    /// is <see langword="true"/>, so it is the only presentation this method stays
    /// silent for at the presentation layer. For other presentations (including
    /// headless and WebSocket adapters), a reply is synthesized unless the workload
    /// already has an upstream owner, as checked by SendProtocolResponseAsync.
    /// </remarks>
    private void HandleDeviceAttributesQuery()
    {
        if (_workload == null) return;
        if (_presentation.AnswersProtocolQueriesDirectly) return;

        // Advertise Sixel only for an affirmative, effective support level. Both
        // SixelPresentationSupport.Unknown (not yet established) and .None
        // (confirmed unsupported) must not be advertised — see
        // SixelPresentationSupport's remarks for why those are distinct states that
        // nonetheless agree here on the workload-facing answer.
        var sixelSupported = Capabilities.SixelSupport is
            SixelPresentationSupport.Native or
            SixelPresentationSupport.Headless
            || Capabilities.SupportsSixel;
        var response = sixelSupported ? "\x1b[?62;4c" : "\x1b[?62c";
        _ = SendProtocolResponseAsync(Encoding.UTF8.GetBytes(response));
    }

    /// <summary>
    /// Answers an XTWINOPS window-operation query (<c>CSI 14/16/18 t</c>) on behalf
    /// of the workload, using the terminal's own authoritative size and cell-metric
    /// model, unless the active presentation is a real upstream terminal that will
    /// already answer it itself. Workloads with an upstream query owner are also
    /// kept silent by SendProtocolResponseAsync.
    /// </summary>
    /// <remarks>
    /// Only the report-style operations recognized by
    /// <see cref="AnsiTokenizer"/> reach here (see <see cref="WindowOperationToken"/>);
    /// any other window-op remains an <see cref="UnrecognizedSequenceToken"/> and
    /// is never routed to this method.
    /// </remarks>
    private void HandleWindowOperationQuery(WindowOperationToken windowOp)
    {
        if (_workload == null) return;
        if (_presentation.AnswersProtocolQueriesDirectly) return;

        string? response = windowOp.Operation switch
        {
            18 => $"\x1b[8;{_height};{_width}t",
            14 => BuildTextAreaPixelSizeResponse(),
            16 => BuildCellPixelSizeResponse(),
            _ => null,
        };

        if (!string.IsNullOrEmpty(response))
        {
            _ = SendProtocolResponseAsync(Encoding.UTF8.GetBytes(response));
        }
    }

    private string BuildTextAreaPixelSizeResponse()
    {
        var metrics = SixelCellMetrics;
        var widthPixels = (int)Math.Round(_width * metrics.SafeWidth, MidpointRounding.AwayFromZero);
        var heightPixels = (int)Math.Round(_height * metrics.SafeHeight, MidpointRounding.AwayFromZero);
        return $"\x1b[4;{heightPixels};{widthPixels}t";
    }

    private string BuildCellPixelSizeResponse()
    {
        var metrics = SixelCellMetrics;
        var width = (int)Math.Round(metrics.SafeWidth, MidpointRounding.AwayFromZero);
        var height = (int)Math.Round(metrics.SafeHeight, MidpointRounding.AwayFromZero);
        return $"\x1b[6;{height};{width}t";
    }

    private void HandleDeviceStatusReport(DeviceStatusReportToken dsr)
    {
        if (_workload == null) return;
        
        string response = dsr.Type switch
        {
            DeviceStatusReportToken.StatusReport => "\x1b[0n", // Terminal is ready
            DeviceStatusReportToken.CursorPositionReport => $"\x1b[{_cursorY + 1};{_cursorX + 1}R",
            _ => "" // Unknown DSR type
        };
        
        if (!string.IsNullOrEmpty(response))
        {
            var bytes = Encoding.UTF8.GetBytes(response);
            // Keep protocol responses ordered with user keystrokes. PowerShell/PSReadLine
            // is sensitive to delayed CPR replies; fire-and-forget thread-pool writes can
            // leak literal `1;1R` fragments into the prompt when the response arrives late.
            _ = SendProtocolResponseAsync(bytes);
        }
    }

    private async Task SendProtocolResponseAsync(byte[] bytes)
    {
        var placeholder = _workload as PlaceholderWorkloadAdapter;
        var target = placeholder?.CaptureProtocolResponseTarget();
        var responseWorkload = target?.Workload ?? _workload;
        if (responseWorkload is null || responseWorkload.HandlesProtocolQueries) return;

        try
        {
            await _workloadInputWriteLock.WaitAsync(_disposeCts.Token).ConfigureAwait(false);
            try
            {
                if (placeholder is not null && target is { } outputOwner)
                    await placeholder.WriteProtocolResponseAsync(outputOwner, bytes, _disposeCts.Token).ConfigureAwait(false);
                else
                    await responseWorkload.WriteInputAsync(bytes, _disposeCts.Token).ConfigureAwait(false);
            }
            finally
            {
                _workloadInputWriteLock.Release();
            }
        }
        catch (OperationCanceledException) when (_disposeCts.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private bool ApplyTextToken(TextToken token, List<CellImpact>? impacts)
    {
        var text = token.Text;
        int i = 0;
        
        while (i < text.Length)
        {
            if (_disposed)
                return false;

            string grapheme;
            if (_graphemeClusterMode)
            {
                grapheme = GetGraphemeAt(text, i);
            }
            else
            {
                // Mode 2027 disabled: process one rune at a time instead of
                // clustering graphemes. Each codepoint is treated individually.
                var rune = Rune.GetRuneAt(text, i);
                grapheme = rune.ToString();
            }
            
            // Apply character set mapping (DEC special graphics, etc.)
            // Only applies to single ASCII characters; multi-byte/emoji pass through.
            var activeCharset = GetActiveCharset();
            if (activeCharset == '0' && grapheme.Length == 1 && grapheme[0] >= 0x60 && grapheme[0] <= 0x7E)
            {
                grapheme = MapDecSpecialGraphics(grapheme[0]).ToString();
            }
            
            var graphemeWidth = DisplayWidth.GetGraphemeWidth(grapheme);
            
            // Apply mode 2027 multi-codepoint width adjustment
            graphemeWidth = AdjustGraphemeWidth(grapheme, graphemeWidth);
            
            // Retroactive variation selector handling:
            // When VS15 (U+FE0E) or VS16 (U+FE0F) arrives as a standalone character
            // (not part of the same grapheme cluster as the base), modern terminals
            // retroactively modify the width of the previously printed character.
            // VS15 forces text presentation (narrow/1-cell), VS16 forces emoji
            // presentation (wide/2-cell). This matches Ghostty, Kitty, WezTerm, iTerm2.
            // Legacy terminals (xterm, Alacritty) only change the glyph, not the width.
            if (graphemeWidth == 0 && grapheme.Length <= 2 && _hasLastPrintedCell
                && Capabilities.SupportsRetroactiveVariationSelectors)
            {
                var cp = grapheme.EnumerateRunes().First().Value;
                if (cp == 0xFE0E || cp == 0xFE0F)
                {
                    if (!ApplyRetroactiveVariationSelector(cp, impacts))
                        return false;
                    i += grapheme.Length;
                    continue;
                }
            }
            
            // Zero-width characters (combining marks, ZWJ) that aren't VS:
            // Retroactively combine with the previously printed cell by appending
            // to its grapheme content. This handles ZWJ sequences sent as separate
            // Feed() calls and combining marks arriving after the base character.
            if (graphemeWidth == 0 && _hasLastPrintedCell && grapheme.Length >= 1)
            {
                var cp = grapheme.EnumerateRunes().First().Value;
                // Don't re-handle VS (already handled above)
                if (cp != 0xFE0E && cp != 0xFE0F)
                {
                    int cellX = _lastPrintedCellX;
                    int cellY = _lastPrintedCellY;
                    if (cellY >= 0 && cellY < _height && cellX >= 0 && cellX < LineWidth(cellY))
                    {
                        ref var cell = ref _screenBuffer[cellY, cellX];
                        if (!string.IsNullOrEmpty(cell.Character))
                        {
                            var newContent = cell.Character + grapheme;
                            int newWidth = AdjustGraphemeWidth(newContent, DisplayWidth.GetGraphemeWidth(newContent));
                            if (!UpdateLastGrapheme(newContent, newWidth, impacts))
                                return false;
                            
                            // If a ZWJ was appended, the next printable character should
                            // also combine with this cell (building a ZWJ sequence).
                            _pendingGraphemeCombine = _hasLastPrintedCell && cp == 0x200D;
                        }
                    }
                    i += grapheme.Length;
                    continue;
                }
            }
            
            // If the previous cell ended with a ZWJ and mode 2027 is enabled,
            // combine the next printable character with it instead of printing new.
            // This builds ZWJ sequences like 👩‍👦 across separate Feed() calls.
            if (_pendingGraphemeCombine && _graphemeClusterMode && _hasLastPrintedCell)
            {
                _pendingGraphemeCombine = false;
                int cellX = _lastPrintedCellX;
                int cellY = _lastPrintedCellY;
                if (cellY >= 0 && cellY < _height && cellX >= 0 && cellX < LineWidth(cellY))
                {
                    ref var cell = ref _screenBuffer[cellY, cellX];
                    if (!string.IsNullOrEmpty(cell.Character))
                    {
                        var newContent = cell.Character + grapheme;
                        int newWidth = DisplayWidth.GetGraphemeWidth(newContent);
                        
                        // Apply mode 2027 multi-codepoint width adjustment
                        newWidth = AdjustGraphemeWidth(newContent, newWidth);
                        
                        if (!UpdateLastGrapheme(newContent, newWidth, impacts))
                            return false;
                        
                        // Check if the combined content still ends with ZWJ
                        var lastCombinedRune = newContent.EnumerateRunes().Last();
                        _pendingGraphemeCombine = _hasLastPrintedCell && lastCombinedRune.Value == 0x200D;
                        
                        i += grapheme.Length;
                        continue;
                    }
                }
            }
            _pendingGraphemeCombine = false;
            if (!WriteGrapheme(grapheme, graphemeWidth, impacts))
                return false;
            i += grapheme.Length;
        }

        return true;
    }

    private void RestoreValidCursorAfterAbortedScroll(int fallbackX, int fallbackY)
    {
        if (_cursorY >= 0 && _cursorY < _height &&
            _cursorX >= 0 && _cursorX < LineWidth(_cursorY))
        {
            return;
        }

        _cursorY = Math.Clamp(fallbackY, 0, _height - 1);
        _cursorX = Math.Clamp(fallbackX, 0, LineWidth(_cursorY) - 1);
    }

    /// <summary>
    /// Adjusts grapheme width for mode 2027 multi-codepoint clusters.
    /// When grapheme clustering is enabled and a grapheme has multiple visible
    /// codepoints with a total width > 1 (e.g., Devanagari ligatures like क्‍ष),
    /// the grapheme is treated as wide (2 cells). This matches Ghostty behavior
    /// for Indic scripts and other complex scripts.
    /// </summary>
    private int AdjustGraphemeWidth(string grapheme, int baseWidth)
    {
        if (!_graphemeClusterMode || baseWidth != 1)
            return baseWidth;
        
        int runeCount = 0;
        int totalVisibleWidth = 0;
        foreach (var rune in grapheme.EnumerateRunes())
        {
            runeCount++;
            int runeWidth = DisplayWidth.GetRuneWidth(rune);
            if (runeWidth > 0)
                totalVisibleWidth += runeWidth;
        }
        
        if (runeCount > 1 && totalVisibleWidth > 1)
            return 2;
        
        return baseWidth;
    }
    
    /// <summary>
    /// Retroactively applies VS15 (U+FE0E) or VS16 (U+FE0F) to the last printed cell.
    /// VS15 forces text presentation (1 cell wide), VS16 forces emoji presentation (2 cells wide).
    /// When the width changes, the cursor position and screen buffer are adjusted.
    /// </summary>
    private bool ApplyRetroactiveVariationSelector(int selectorCodepoint, List<CellImpact>? impacts)
    {
        int cellX = _lastPrintedCellX;
        int cellY = _lastPrintedCellY;
        int oldWidth = _lastPrintedCellWidth;
        
        // Validate the cell is still on screen
        if (cellY < 0 || cellY >= _height || cellX < 0 || cellX >= LineWidth(cellY))
            return true;
        
        ref var cell = ref _screenBuffer[cellY, cellX];
        if (string.IsNullOrEmpty(cell.Character))
            return true;
        
        // Check if the base character is a valid target for this variation selector.
        // VS16 (emoji presentation) should only be applied to characters with the
        // Unicode Emoji property. VS15 (text presentation) should only be applied to
        // characters that have a text/emoji presentation variant.
        // Non-emoji characters like 'x', 'n', etc. should completely ignore VS16.
        // This matches Ghostty, kitty, and WezTerm behavior.
        var baseRune = cell.Character.EnumerateRunes().FirstOrDefault();
        if (selectorCodepoint == 0xFE0F) // VS16
        {
            if (!DisplayWidth.HasEmojiProperty(baseRune.Value) && !DisplayWidth.IsSmpEmoji(baseRune.Value))
                return true; // Not an emoji base — ignore VS16
        }
        
        // Compute the new grapheme by appending the variation selector
        var vs = char.ConvertFromUtf32(selectorCodepoint);
        var newGrapheme = cell.Character + vs;
        int newWidth = DisplayWidth.GetGraphemeWidth(newGrapheme);
        
        if (newWidth == oldWidth)
        {
            // Width unchanged — the variation selector has no visible effect.
            // Don't modify the cell content. For example, VS15 on always-wide
            // SMP emoji (like 🧠) or VS16 on already-wide emoji should be
            // silently discarded. This matches Ghostty behavior.
            return true;
        }
        
        return UpdateLastGrapheme(newGrapheme, newWidth, impacts, preserveOnNoWrap: true);
    }

    /// <summary>
    /// Applies DECSCA (Select Character Protection Attribute).
    /// Mode 1 = protected, mode 0/2 = unprotected.
    /// </summary>
    private void ApplyDecsca(int mode)
    {
        switch (mode)
        {
            case 0:
            case 2:
                // Turn off protection. Note: _protectedMode is intentionally NOT
                // reset to Off — erase operations need to know the most recent mode.
                _cursorProtected = false;
                break;
            case 1:
                _cursorProtected = true;
                // DECSCA 1 sets DEC protection mode
                _protectedMode = ProtectedMode.Dec;
                break;
        }
    }
    
    /// <summary>
    /// Sets the protected mode directly (used by conformance tests via escape sequences).
    /// ISO mode is set via SPA (ESC V), DEC mode via DECSCA.
    /// </summary>
    internal void SetProtectedMode(ProtectedMode mode)
    {
        switch (mode)
        {
            case ProtectedMode.Off:
                _cursorProtected = false;
                // _protectedMode is never reset — this matches Ghostty behavior
                break;
            case ProtectedMode.Iso:
                _cursorProtected = true;
                _protectedMode = ProtectedMode.Iso;
                break;
            case ProtectedMode.Dec:
                _cursorProtected = true;
                _protectedMode = ProtectedMode.Dec;
                break;
        }
    }
    
    /// <summary>
    /// Checks if a cell at the given position has the Protected attribute.
    /// </summary>
    private bool IsProtectedCell(int row, int col)
    {
        return (_screenBuffer[row, col].Attributes & CellAttributes.Protected) != 0;
    }

    /// <summary>
    /// Initializes tab stops at default positions (every 8 columns).
    /// </summary>
    private void InitializeTabStops()
    {
        _tabStops = Array.Empty<bool>();
        EnsureTabStops(_width);
    }

    private void EnsureTabStops(int width)
    {
        var oldWidth = _tabStops.Length;
        if (width <= oldWidth)
            return;

        // Retain cleared stops across shrink/grow cycles, including offscreen
        // columns. Only newly allocated columns receive default stops.
        Array.Resize(ref _tabStops, width);
        for (int i = oldWidth; i < width; i++)
        {
            _tabStops[i] = (i % 8 == 0) && i > 0;
        }
    }

    /// <summary>
    /// Finds the next tab stop column after the current position.
    /// Returns rightEdge if no tab stop is found.
    /// </summary>
    private int NextTabStop(int fromCol, int rightEdge)
    {
        for (int i = fromCol + 1; i <= rightEdge; i++)
        {
            if (i < _tabStops.Length && _tabStops[i])
                return i;
        }
        return rightEdge;
    }

    /// <summary>
    /// Finds the previous tab stop column before the current position.
    /// Returns leftEdge if no tab stop is found.
    /// </summary>
    private int PrevTabStop(int fromCol, int leftEdge)
    {
        for (int i = fromCol - 1; i >= leftEdge; i--)
        {
            if (i < _tabStops.Length && _tabStops[i])
                return i;
        }
        return leftEdge;
    }

    private bool ApplyControlCharacter(ControlCharacterToken token, List<CellImpact>? impacts)
    {
        switch (token.Character)
        {
            case '\n':
                // LF clears pending wrap - the wrap is "consumed" by the line feed
                _pendingWrap = false;
                
                // LNM (DEC mode 20): when enabled, LF also performs CR.
                // This is typically OFF in terminal emulators - the ONLCR translation
                // happens in the PTY/TTY kernel driver for cooked mode apps.
                if (_newlineMode)
                {
                    // When DECLRMM is enabled, CR goes to left margin
                    _cursorX = _declrmm ? _marginLeft : 0;
                }
                
                // LF moves cursor down. If at bottom of scroll region, scroll up.
                if (_cursorY == _scrollBottom)
                {
                    if (!ScrollUp(impacts))
                        return false;
                    // Cursor stays at _scrollBottom
                }
                else if (_cursorY < _height - 1)
                {
                    _cursorY++;
                }
                ClampCursorToLine();
                break;
                
            case '\r':
                // CR clears pending wrap - moving to left margin cancels any pending wrap
                _pendingWrap = false;
                // When DECLRMM is enabled and cursor is at or right of left margin,
                // CR moves to left margin. If cursor is left of left margin, CR moves to col 0.
                if (_declrmm && _cursorX >= _marginLeft)
                    _cursorX = _marginLeft;
                else
                    _cursorX = 0;
                break;
                
            case '\t':
                // HT: Move to next tab stop
                // When DECLRMM is enabled and cursor is within margins, clamp to right margin
                int tabRight = (_declrmm && _cursorX <= _marginRight) ? _marginRight : LineWidth(_cursorY) - 1;
                _cursorX = NextTabStop(_cursorX, tabRight);
                break;
                
            case '\b':
                // Backspace - move cursor left (non-destructive)
                // Applies reverse wrap logic (same as CUB 1)
                ApplyCursorLeftWithReverseWrap(1);
                break;
                
            case '\x0E': // SO (Shift Out) — invoke G1 into GL
                _activeCharsetSlot = 1;
                break;
                
            case '\x0F': // SI (Shift In) — invoke G0 into GL
                _activeCharsetSlot = 0;
                break;
        }

        return !_disposed;
    }

    private void ApplyCursorMove(CursorMoveToken token)
    {
        // CUB (Back) has its own pending wrap handling for reverse wrap
        if (token.Direction == CursorMoveDirection.Back)
        {
            ApplyCursorLeftWithReverseWrap(token.Count);
            return;
        }
        
        // Any other explicit cursor movement clears pending wrap
        _pendingWrap = false;
        
        switch (token.Direction)
        {
            case CursorMoveDirection.Up:
                // If cursor is within or at the top scroll margin, clamp to top margin
                // If cursor is above the scroll region, clamp to row 0
                if (_cursorY >= _scrollTop)
                    _cursorY = Math.Max(_scrollTop, _cursorY - token.Count);
                else
                    _cursorY = Math.Max(0, _cursorY - token.Count);
                ClampCursorToLine();
                break;
                
            case CursorMoveDirection.Down:
                // If cursor is within or at the bottom scroll margin, clamp to bottom margin
                // If cursor is below the scroll region, clamp to last row
                if (_cursorY <= _scrollBottom)
                    _cursorY = Math.Min(_scrollBottom, _cursorY + token.Count);
                else
                    _cursorY = Math.Min(_height - 1, _cursorY + token.Count);
                ClampCursorToLine();
                break;
                
            case CursorMoveDirection.Forward:
                // If DECLRMM is enabled and cursor is within margin bounds, clamp to right margin
                if (_declrmm && _cursorX <= _marginRight)
                    _cursorX = Math.Min(_marginRight, _cursorX + token.Count);
                else
                    _cursorX = Math.Min(LineWidth(_cursorY) - 1, _cursorX + token.Count);
                break;
                
            case CursorMoveDirection.NextLine:
                _cursorY = Math.Min(_height - 1, _cursorY + token.Count);
                _cursorX = 0;
                break;
                
            case CursorMoveDirection.PreviousLine:
                _cursorY = Math.Max(0, _cursorY - token.Count);
                _cursorX = 0;
                break;
        }
    }
    
    /// <summary>
    /// Moves cursor left with reverse wraparound support (modes 45 and 1045).
    /// When reverse wrap is enabled and the cursor is at the left margin, the cursor
    /// wraps to the right margin of the previous line. Mode 45 only wraps across
    /// soft-wrapped lines; mode 1045 (extended) also wraps across hard breaks and
    /// from the top row to the bottom row.
    /// </summary>
    private void ApplyCursorLeftWithReverseWrap(int count)
    {
        // Determine wrap mode — both require DECAWM to be enabled
        bool isExtended = _wraparoundMode && _reverseWrapExtendedMode;
        bool isReverse = _wraparoundMode && _reverseWrapMode;
        
        if (!isExtended && !isReverse)
        {
            // No reverse wrap — simple left movement, clear pending wrap
            _pendingWrap = false;
            _cursorX = Math.Max(0, _cursorX - count);
            return;
        }
        
        // When pending wrap is set, decrement count by one to match xterm behavior.
        // CUB 1 with pending wrap just clears the wrap flag without moving.
        if (_pendingWrap)
        {
            count--;
            _pendingWrap = false;
        }
        
        if (count <= 0)
            return;
        
        int leftMargin = (_cursorX < (_declrmm ? _marginLeft : 0)) ? 0 : (_declrmm ? _marginLeft : 0);
        int rightMargin = _declrmm ? _marginRight : _width - 1;
        int top = _scrollTop;
        int bottom = _scrollBottom;
        
        // Pre-loop edge case: cursor is already at left margin
        if (_cursorX == leftMargin)
        {
            if (!isExtended && _cursorY <= top)
            {
                // Mode 45: at/above scroll top → move to (leftMargin, top) and stop
                _cursorX = leftMargin;
                _cursorY = top;
                return;
            }
        }
        
        while (count > 0)
        {
            int maxLeft = _cursorX - leftMargin;
            int move = Math.Min(maxLeft, count);
            _cursorX -= move;
            count -= move;
            
            if (count == 0)
                break;
            
            // At left margin with more to move — need to wrap up
            if (_cursorY == top)
            {
                if (!isExtended)
                {
                    // Mode 45: stop at top of scroll region
                    _cursorX = leftMargin;
                    break;
                }
                
                // Extended: wrap from top to bottom
                _cursorY = bottom;
                _cursorX = _declrmm ? rightMargin : LineWidth(_cursorY) - 1;
                count--;
                continue;
            }
            
            // Stop at absolute row 0 regardless of mode
            if (_cursorY == 0)
                break;
            
            if (!isExtended)
            {
                // Mode 45: only wrap across soft-wrapped lines
                ref var lastCellPrevRow = ref _screenBuffer[_cursorY - 1, rightMargin];
                if ((lastCellPrevRow.Attributes & CellAttributes.SoftWrap) == 0)
                    break;
            }
            
            _cursorY--;
            _cursorX = _declrmm ? rightMargin : LineWidth(_cursorY) - 1;
            count--;
        }
    }

    private void ApplyClearScreen(ClearMode mode, bool selective, List<CellImpact>? impacts)
    {
        // ED resets pending wrap per ECMA-48
        _pendingWrap = false;
        
        // Determine if we should respect protection:
        // - If selective (DECSED / CSI ? J): always respect protection
        // - If not selective (normal ED / CSI J): respect only if ISO mode was last set
        bool respectProtection = selective || _protectedMode == ProtectedMode.Iso;
        
        switch (mode)
        {
            case ClearMode.ToEnd:
                ClearFromCursor(respectProtection, impacts);
                break;
            case ClearMode.ToStart:
                ClearToCursor(respectProtection, impacts);
                break;
            case ClearMode.All:
            case ClearMode.AllAndScrollback:
                var visibleRelativeKgpGraphIds = mode == ClearMode.All
                    ? CaptureActiveKgpPlacementsForMutation()
                        .Where(placement => placement.RenderGeometry is null)
                        .Select(placement => placement.GraphId)
                        .Distinct()
                        .ToArray()
                    : [];
                ClearBuffer(respectProtection, impacts);
                if (mode == ClearMode.All)
                {
                    _kgpGraphicsState.RemoveActiveRelativePlacementsByGraphId(
                        visibleRelativeKgpGraphIds);
                    var historyRows = _inAlternateScreen || _scrollbackBuffer is null
                        ? []
                        : _scrollbackBuffer.GetEntries(_scrollbackBuffer.Count);
                    _kgpGraphicsState.ClearActiveViewport(
                        historyRows,
                        Capabilities.CellPixelHeight);
                    // Sixel has no relative-placement graph concept, so ED
                    // (without scrollback) simply clears the active screen's
                    // live viewport placements and leaves history untouched.
                    if (!respectProtection)
                        _sixelGraphicsState.ClearActiveScreen(clearHistory: false);
                }
                else if (_inAlternateScreen)
                {
                    _kgpGraphicsState.ClearActiveScreen(clearHistory: true);
                    if (!respectProtection)
                        _sixelGraphicsState.ClearActiveScreen(clearHistory: true);
                }
                else
                {
                    _kgpGraphicsState.ClearActiveScreen(clearHistory: false);
                    if (!respectProtection)
                        _sixelGraphicsState.ClearActiveScreen(clearHistory: false);
                    _scrollbackBuffer?.Clear();
                }
                break;
        }
    }

    private void ApplyClearLine(ClearMode mode, bool selective, List<CellImpact>? impacts)
    {
        // EL resets pending wrap per ECMA-48
        _pendingWrap = false;
        
        // Determine if we should respect protection:
        // - If selective (DECSEL / CSI ? K): always respect protection
        // - If not selective (normal EL / CSI K): respect only if ISO mode was last set
        bool respectProtection = selective || _protectedMode == ProtectedMode.Iso;
        
        // When DECLRMM is enabled, clear operations respect left/right margins
        int effectiveLeft = _declrmm ? _marginLeft : 0;
        int effectiveRight = _declrmm ? _marginRight : LineWidth(_cursorY) - 1;
        InvalidateTextAnchorsInRange(_cursorY, _cursorY,
            mode == ClearMode.ToEnd ? Math.Max(effectiveLeft, _cursorX -
                (_cursorX > 0 && _screenBuffer[_cursorY, _cursorX].Character == "" ? 1 : 0)) : effectiveLeft,
            mode == ClearMode.ToStart ? _cursorX :
                effectiveRight == _width - 1 ? _width : effectiveRight, respectProtection);
        
        var eraseCell = CreateEraseCell();
        int clearedCount = 0;
        switch (mode)
        {
            case ClearMode.ToEnd:
                // If cursor is on a wide char continuation cell, also clear the leading cell
                if (_cursorX > effectiveLeft && _screenBuffer[_cursorY, _cursorX].Character == "")
                {
                    if (!respectProtection || !IsProtectedCell(_cursorY, _cursorX - 1))
                    {
                        SetCell(_cursorY, _cursorX - 1, eraseCell, impacts);
                        clearedCount++;
                    }
                }
                for (int x = _cursorX; x <= effectiveRight && x < _width; x++)
                {
                    if (respectProtection && IsProtectedCell(_cursorY, x))
                        continue;
                    SetCell(_cursorY, x, eraseCell, impacts);
                    clearedCount++;
                }
                break;
            case ClearMode.ToStart:
                for (int x = effectiveLeft; x <= _cursorX && x < _width; x++)
                {
                    if (respectProtection && IsProtectedCell(_cursorY, x))
                        continue;
                    SetCell(_cursorY, x, eraseCell, impacts);
                    clearedCount++;
                }
                // If cursor stopped on the leading half of a wide char, also clear continuation
                if (_cursorX + 1 <= effectiveRight && _cursorX + 1 < _width &&
                    _screenBuffer[_cursorY, _cursorX + 1].Character == "")
                {
                    if (!respectProtection || !IsProtectedCell(_cursorY, _cursorX + 1))
                    {
                        SetCell(_cursorY, _cursorX + 1, eraseCell, impacts);
                        clearedCount++;
                    }
                }
                break;
            case ClearMode.All:
                for (int x = effectiveLeft; x <= effectiveRight && x < _width; x++)
                {
                    if (respectProtection && IsProtectedCell(_cursorY, x))
                        continue;
                    SetCell(_cursorY, x, eraseCell, impacts);
                    clearedCount++;
                }
                break;
        }
    }

    /// <summary>
    /// Gets the active character set designation character for the currently invoked GL charset.
    /// </summary>
    private char GetActiveCharset()
    {
        return _activeCharsetSlot switch
        {
            0 => _charsetG0,
            1 => _charsetG1,
            2 => _charsetG2,
            3 => _charsetG3,
            _ => 'B'
        };
    }
    
    /// <summary>
    /// Maps a character through the DEC special graphics charset (charset '0').
    /// Only maps characters in the ASCII range 0x60-0x7E. Characters outside
    /// this range are passed through unchanged.
    /// </summary>
    private static char MapDecSpecialGraphics(char c)
    {
        return c switch
        {
            '`' => '\u25C6', // ◆ Diamond
            'a' => '\u2592', // ▒ Checkerboard
            'b' => '\u2409', // ␉ HT
            'c' => '\u240C', // ␌ FF
            'd' => '\u240D', // ␍ CR
            'e' => '\u240A', // ␊ LF
            'f' => '\u00B0', // ° Degree
            'g' => '\u00B1', // ± Plus/Minus
            'h' => '\u2424', // ␤ NL
            'i' => '\u240B', // ␋ VT
            'j' => '\u2518', // ┘ Lower Right
            'k' => '\u2510', // ┐ Upper Right
            'l' => '\u250C', // ┌ Upper Left
            'm' => '\u2514', // └ Lower Left
            'n' => '\u253C', // ┼ Crossing
            'o' => '\u23BA', // ⎺ Horizontal 1
            'p' => '\u23BB', // ⎻ Horizontal 2
            'q' => '\u2500', // ─ Horizontal 3
            'r' => '\u23BC', // ⎼ Horizontal 4
            's' => '\u23BD', // ⎽ Horizontal 5
            't' => '\u251C', // ├ Left T
            'u' => '\u2524', // ┤ Right T
            'v' => '\u2534', // ┴ Bottom T
            'w' => '\u252C', // ┬ Top T
            'x' => '\u2502', // │ Vertical
            'y' => '\u2264', // ≤ Less/Equal
            'z' => '\u2265', // ≥ Greater/Equal
            '{' => '\u03C0', // π Pi
            '|' => '\u2260', // ≠ Not Equal
            '}' => '\u00A3', // £ Pound
            '~' => '\u00B7', // · Middle Dot
            _ => c
        };
    }
    
    /// <summary>
    /// Gets the grapheme cluster starting at the given position in the text.
    /// </summary>
    private static string GetGraphemeAt(string text, int index)
    {
        if (index >= text.Length)
            return "";
            
        var enumerator = StringInfo.GetTextElementEnumerator(text, index);
        if (enumerator.MoveNext())
        {
            var grapheme = (string)enumerator.Current;
            
            // Terminal-specific grapheme splitting: .NET's Unicode grapheme clustering
            // gives Fitzpatrick skin tone modifiers (U+1F3FB–1F3FF) the property
            // Grapheme_Cluster_Break=Extend, which causes them to combine with ANY
            // preceding character. However, terminal emulators must only combine them
            // when the base character is a valid Emoji_Modifier_Base. When the base is
            // not a modifier base (e.g., a quote mark, letter, or non-person emoji),
            // the skin tone modifier should be treated as a standalone character.
            // This matches Ghostty, kitty, and other conformant terminals.
            if (grapheme.EnumerateRunes().Count() > 1)
            {
                var runes = grapheme.EnumerateRunes().ToArray();
                var baseRune = runes[0];
                
                // Check if any subsequent rune is a Fitzpatrick modifier
                // following a non-Emoji_Modifier_Base
                for (int r = 1; r < runes.Length; r++)
                {
                    if (DisplayWidth.IsFitzpatrickModifier(runes[r].Value) &&
                        !DisplayWidth.IsEmojiModifierBase(baseRune.Value))
                    {
                        // Split: return only the base character(s) before the modifier.
                        // The modifier will be picked up as its own grapheme on the
                        // next iteration.
                        int splitLen = 0;
                        for (int s = 0; s < r; s++)
                            splitLen += runes[s].Utf16SequenceLength;
                        return grapheme[..splitLen];
                    }
                }
                
                // Terminal-specific variation selector splitting: .NET clusters
                // VS15 (U+FE0E) and VS16 (U+FE0F) with any preceding character,
                // but terminal emulators process variation selectors retroactively —
                // first print the base character, then modify it when the VS arrives.
                //
                // Splitting rules for VS at position 1 (right after base):
                // - VS16 on non-emoji base (e.g., 'x'+VS16, 'n'+VS16+combining):
                //   Split so handler discards invalid VS16. Any subsequent runes
                //   (like combining marks) will combine with the base naturally.
                // - VS16 on emoji base (e.g., '#'+VS16+keycap, '☔'+VS16):
                //   Keep intact — VS16 is part of a valid emoji sequence.
                // - VS15 after any base: Split so handler can narrow emoji.
                //   Non-emoji bases won't be affected (handler is a no-op).
                if (runes.Length >= 2 && (runes[1].Value == 0xFE0E || runes[1].Value == 0xFE0F))
                {
                    bool isVS16 = runes[1].Value == 0xFE0F;
                    
                    if (isVS16)
                    {
                        // Only split VS16 from non-emoji bases
                        if (!DisplayWidth.HasEmojiProperty(baseRune.Value) &&
                            !DisplayWidth.IsSmpEmoji(baseRune.Value))
                        {
                            return grapheme[..baseRune.Utf16SequenceLength];
                        }
                    }
                    else
                    {
                        // Always split VS15 for retroactive handling
                        return grapheme[..baseRune.Utf16SequenceLength];
                    }
                }
            }
            
            return grapheme;
        }
        return text[index].ToString();
    }

    private int ProcessAnsiSequence(string text, int start)
    {
        int end = start + 2;
        while (end < text.Length && !char.IsLetter(text[end]))
        {
            end++;
        }

        if (end >= text.Length)
            return end;

        var command = text[end];
        var parameters = text[(start + 2)..end];

        switch (command)
        {
            case 'm':
                ProcessSgr(parameters);
                break;
            case 'H':
                ProcessCursorPosition(parameters);
                break;
            case 'J':
                ProcessClearScreen(parameters);
                break;
            case 'h':
            case 'l':
                if (parameters.Contains("?1049"))
                {
                    if (command == 'h')
                        DoEnterAlternateScreen();
                    else
                        DoExitAlternateScreen();
                }
                break;
        }

        return end + 1;
    }

    private void DoEnterAlternateScreen(List<CellImpact>? impacts = null)
    {
        if (_inAlternateScreen)
        {
            _kgpGraphicsState.EnterAlternateScreen();
            _sixelGraphicsState.EnterAlternateScreen();
            if (Capabilities.HandlesAlternateScreenNatively)
                ClearBufferInternal();
            else
                ClearBuffer(respectProtection: false, impacts);
            return;
        }

        // Save cursor position before switching to alternate screen
        // This uses separate fields from DECSC/DECRC to avoid conflicts
        _alternateScreenSavedCursorX = _cursorX;
        _alternateScreenSavedCursorY = _cursorY;
        _alternateScreenSavedPendingWrap = _pendingWrap;
        
        // Always save the main screen buffer for internal state (needed for snapshots)
        // and for presentation adapters that don't handle alternate screen natively
        _savedMainScreenBuffer = _screenBuffer.Clone();
        
        _kgpGraphicsState.EnterAlternateScreen();
        _sixelGraphicsState.EnterAlternateScreen();
        SaveMainTextCoordinates();
        InvalidateTextCoordinates();
        _inAlternateScreen = true;
        
        // If the presentation handles alternate screen natively, the real terminal
        // will clear on entry. We just need to update our internal buffer.
        // If not, we need to generate impacts so the presentation layer sees the clear.
        if (Capabilities.HandlesAlternateScreenNatively)
        {
            // Just clear internal buffer without generating impacts
            ClearBufferInternal();
        }
        else
        {
            // Clear with impacts for presentation adapters that need them
            ClearBuffer(respectProtection: false, impacts);
        }
        
        // Mode 1049 saves cursor position and copies it to the alt screen
        // (cursor position is preserved, not reset to 0,0)
    }

    private void DoExitAlternateScreen(List<CellImpact>? impacts = null)
    {
        if (!_inAlternateScreen)
            return;
        RestoreMainTextCoordinates();
        if (_inAlternateScreen && _savedMainScreenBuffer is { } main &&
            (main.Width != _width || main.Height != _height) &&
            _presentation is ITerminalReflowProvider { ReflowEnabled: true } provider)
        {
            var width = _width;
            var height = _height;
            _screenBuffer.ReleaseHyperlinks();
            _screenBuffer = main;
            _savedMainScreenBuffer = null;
            _width = main.Width;
            _height = main.Height;
            _cursorX = _alternateScreenSavedCursorX;
            _cursorY = _alternateScreenSavedCursorY;
            _pendingWrap = _alternateScreenSavedPendingWrap;
            _kgpGraphicsState.ExitAlternateScreen();
            _sixelGraphicsState.ExitAlternateScreen();
            _inAlternateScreen = false;
            ResizeWithReflow(width, height, provider);
            if (!Capabilities.HandlesAlternateScreenNatively && impacts is not null)
            {
                for (var y = 0; y < height; y++)
                    for (var x = 0; x < width; x++)
                        impacts.Add(new CellImpact(x, y, _screenBuffer[y, x]));
            }
        }
        else if (!RestoreMainScreenBuffer(impacts))
            return;

        _kgpGraphicsState.ExitAlternateScreen();
        _sixelGraphicsState.ExitAlternateScreen();
        var historyRows = _scrollbackBuffer is { } scrollback
            ? scrollback.GetEntries(scrollback.Count)
            : [];
        _kgpGraphicsState.ClipActiveScreenToViewport(
            historyRows,
            _width,
            _height,
            Capabilities.CellPixelWidth,
            Capabilities.CellPixelHeight);
        _sixelGraphicsState.ClipActiveScreenToViewport(historyRows, _width, _height);
        _inAlternateScreen = false;
        _textGeneration = checked(_textGeneration + 1);
        if (_textScreenRowIds.Length != _height)
        {
            var restored = _textScreenRowIds;
            _textScreenRowIds = new long[_height];
            Array.Copy(restored, _textScreenRowIds, Math.Min(restored.Length, _height));
            for (var row = restored.Length; row < _height; row++)
                _textScreenRowIds[row] = checked(++_nextTextRowId);
        }
    }

    private bool RestoreMainScreenBuffer(List<CellImpact>? impacts = null)
    {
        if (!_inAlternateScreen || _savedMainScreenBuffer is not { } savedBuffer)
            return false;

        var restoreImpacts = Capabilities.HandlesAlternateScreenNatively ? null : impacts;
        int savedHeight = savedBuffer.Height;
        int savedWidth = savedBuffer.Width;
        int restoreHeight = Math.Min(_height, savedHeight);
        int restoreWidth = Math.Min(_width, savedWidth);
        foreach (var anchor in _textAnchors)
        {
            if (anchor.Alternate || anchor.RowId is not long id)
                continue;
            var row = Array.IndexOf(_textScreenRowIds, id);
            if (row >= 0 && (row >= restoreHeight || anchor.Column > restoreWidth ||
                (anchor.Column < savedWidth &&
                 DisplayWidth.GetGraphemeWidth(savedBuffer[row, anchor.Column].Character ?? "") >
                 restoreWidth - anchor.Column)))
                anchor.RowId = null;
        }
        InvalidateTextAnchorRetention();
        for (int y = 0; y < restoreHeight; y++)
        {
            _screenBuffer.SetRendition(y, savedBuffer.GetRendition(y));
            for (int x = 0; x < restoreWidth; x++)
                SetCell(y, x, savedBuffer[y, x], restoreImpacts);
            var edge = _screenBuffer[y, _width - 1];
            if (restoreWidth == _width && !string.IsNullOrEmpty(edge.Character) &&
                DisplayWidth.GetGraphemeWidth(edge.Character) > 1)
                SetCell(y, _width - 1, TerminalCell.Empty, restoreImpacts);
        }

        for (int y = 0; y < _height; y++)
        {
            if (y >= restoreHeight)
                _screenBuffer.SetRendition(y, LineRendition.SingleWidth);
            for (int x = (y < restoreHeight ? restoreWidth : 0); x < _width; x++)
                SetCell(y, x, TerminalCell.Empty, restoreImpacts);
        }

        for (int y = 0; y < savedHeight; y++)
        {
            for (int x = 0; x < savedWidth; x++)
            {
                if (y < restoreHeight && x < restoreWidth)
                    continue;

                savedBuffer[y, x].TrackedHyperlink?.Release();
            }
        }

        _savedMainScreenBuffer = null;
        _cursorX = Math.Clamp(_alternateScreenSavedCursorX, 0, _width - 1);
        _cursorY = Math.Clamp(_alternateScreenSavedCursorY, 0, _height - 1);
        if (savedWidth != _width)
        {
            for (var row = 0; row < _height; row++)
                CropLineRendition(row, restoreImpacts);
        }
        _cursorX = Math.Min(_cursorX, LineWidth(_cursorY) - 1);
        _pendingWrap = _alternateScreenSavedPendingWrap && _cursorX == LineWidth(_cursorY) - 1;
        return true;
    }

    private void ReleaseSavedMainScreenBuffer()
    {
        if (_savedMainScreenBuffer is not { } savedBuffer)
            return;

        savedBuffer.ReleaseHyperlinks();

        _savedMainScreenBuffer = null;
    }

    private void ProcessSgr(string parameters)
    {
        if (string.IsNullOrEmpty(parameters) || parameters == "0")
        {
            _currentForeground = null;
            _currentBackground = null;
            _currentUnderlineColor = null;
            _currentUnderlineStyle = UnderlineStyle.None;
            _currentAttributes = CellAttributes.None;
            return;
        }

        var parts = parameters.Split(';');
        for (int i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            
            // Check for colon-separated sub-parameters (e.g., "4:3", "38:2:0:1:2:3")
            if (part.Contains(':'))
            {
                ProcessSgrWithSubParams(part);
                continue;
            }
            
            if (!int.TryParse(part, out var code))
                continue;

            switch (code)
            {
                case 0:
                    _currentForeground = null;
                    _currentBackground = null;
                    _currentUnderlineColor = null;
                    _currentUnderlineStyle = UnderlineStyle.None;
                    _currentAttributes = CellAttributes.None;
                    break;

                // Text attributes - set
                case 1:
                    _currentAttributes |= CellAttributes.Bold;
                    break;
                case 2:
                    _currentAttributes |= CellAttributes.Dim;
                    break;
                case 3:
                    _currentAttributes |= CellAttributes.Italic;
                    break;
                case 4:
                    _currentAttributes |= CellAttributes.Underline;
                    _currentUnderlineStyle = UnderlineStyle.Single;
                    break;
                case 5:
                case 6: // Rapid blink treated same as slow blink
                    _currentAttributes |= CellAttributes.Blink;
                    break;
                case 7:
                    _currentAttributes |= CellAttributes.Reverse;
                    break;
                case 8:
                    _currentAttributes |= CellAttributes.Hidden;
                    break;
                case 9:
                    _currentAttributes |= CellAttributes.Strikethrough;
                    break;
                case 53:
                    _currentAttributes |= CellAttributes.Overline;
                    break;

                // Text attributes - reset
                case 21: // Double underline (ECMA-48)
                    _currentAttributes |= CellAttributes.Underline;
                    _currentUnderlineStyle = UnderlineStyle.Double;
                    break;
                case 22: // Normal intensity (not bold, not dim)
                    _currentAttributes &= ~(CellAttributes.Bold | CellAttributes.Dim);
                    break;
                case 23:
                    _currentAttributes &= ~CellAttributes.Italic;
                    break;
                case 24:
                    _currentAttributes &= ~CellAttributes.Underline;
                    _currentUnderlineStyle = UnderlineStyle.None;
                    break;
                case 25:
                    _currentAttributes &= ~CellAttributes.Blink;
                    break;
                case 27:
                    _currentAttributes &= ~CellAttributes.Reverse;
                    break;
                case 28:
                    _currentAttributes &= ~CellAttributes.Hidden;
                    break;
                case 29:
                    _currentAttributes &= ~CellAttributes.Strikethrough;
                    break;
                case 55:
                    _currentAttributes &= ~CellAttributes.Overline;
                    break;

                // Foreground colors
                case >= 30 and <= 37:
                    _currentForeground = StandardColorFromCode(code - 30);
                    break;
                case 39: // Default foreground color
                    _currentForeground = null;
                    break;
                case >= 40 and <= 47:
                    _currentBackground = StandardColorFromCode(code - 40);
                    break;
                case 49: // Default background color
                    _currentBackground = null;
                    break;
                case >= 90 and <= 97:
                    _currentForeground = BrightColorFromCode(code - 90);
                    break;
                case >= 100 and <= 107:
                    _currentBackground = BrightColorFromCode(code - 100);
                    break;
                case 38:
                    if (i + 2 < parts.Length && parts[i + 1] == "5")
                    {
                        if (int.TryParse(parts[i + 2], out var colorIndex))
                        {
                            _currentForeground = Color256FromIndex(colorIndex);
                        }
                        i += 2;
                    }
                    else if (i + 4 < parts.Length && parts[i + 1] == "2")
                    {
                        if (int.TryParse(parts[i + 2], out var r) &&
                            int.TryParse(parts[i + 3], out var g) &&
                            int.TryParse(parts[i + 4], out var b))
                        {
                            _currentForeground = Hex1bColor.FromRgb((byte)r, (byte)g, (byte)b);
                        }
                        i += 4;
                    }
                    break;
                case 48:
                    if (i + 2 < parts.Length && parts[i + 1] == "5")
                    {
                        if (int.TryParse(parts[i + 2], out var colorIndex))
                        {
                            _currentBackground = Color256FromIndex(colorIndex);
                        }
                        i += 2;
                    }
                    else if (i + 4 < parts.Length && parts[i + 1] == "2")
                    {
                        if (int.TryParse(parts[i + 2], out var r) &&
                            int.TryParse(parts[i + 3], out var g) &&
                            int.TryParse(parts[i + 4], out var b))
                        {
                            _currentBackground = Hex1bColor.FromRgb((byte)r, (byte)g, (byte)b);
                        }
                        i += 4;
                    }
                    break;
                case 58:
                    // Underline color (semicolon syntax)
                    if (i + 2 < parts.Length && parts[i + 1] == "5")
                    {
                        if (int.TryParse(parts[i + 2], out var colorIndex))
                        {
                            _currentUnderlineColor = Color256FromIndex(colorIndex);
                        }
                        i += 2; // 58;5;N
                    }
                    else if (i + 4 < parts.Length && parts[i + 1] == "2")
                    {
                        if (int.TryParse(parts[i + 2], out var r) &&
                            int.TryParse(parts[i + 3], out var g) &&
                            int.TryParse(parts[i + 4], out var b))
                        {
                            _currentUnderlineColor = Hex1bColor.FromRgb((byte)r, (byte)g, (byte)b);
                        }
                        i += 4; // 58;2;R;G;B
                    }
                    break;
                case 59: // Default underline color
                    _currentUnderlineColor = null;
                    break;
            }
        }
    }
    
    /// <summary>
    /// Processes an SGR parameter that contains colon-separated sub-parameters.
    /// Examples: "4:3" (curly underline), "38:2:0:1:2:3" (RGB fg with colorspace),
    /// "48:2::1:2:3" (RGB bg, empty colorspace), "58:2:1:2:3" (underline color).
    /// </summary>
    private void ProcessSgrWithSubParams(string part)
    {
        var subs = part.Split(':');
        if (subs.Length < 1 || !int.TryParse(subs[0], out var code))
            return;
        
        switch (code)
        {
            case 4: // Underline with style sub-parameter
                if (subs.Length >= 2 && int.TryParse(subs[1], out var underlineStyle))
                {
                    if (underlineStyle == 0)
                    {
                        _currentAttributes &= ~CellAttributes.Underline;
                        _currentUnderlineStyle = UnderlineStyle.None;
                    }
                    else
                    {
                        _currentAttributes |= CellAttributes.Underline;
                        _currentUnderlineStyle = underlineStyle switch
                        {
                            1 => UnderlineStyle.Single,
                            2 => UnderlineStyle.Double,
                            3 => UnderlineStyle.Curly,
                            4 => UnderlineStyle.Dotted,
                            5 => UnderlineStyle.Dashed,
                            _ => UnderlineStyle.Single, // Unknown style defaults to single
                        };
                    }
                }
                break;
                
            case 38: // Foreground extended color (colon syntax)
            case 48: // Background extended color (colon syntax)
            case 58: // Underline color (colon syntax)
                ProcessExtendedColorColon(code, subs);
                break;
        }
    }
    
    /// <summary>
    /// Processes extended color with colon sub-parameters.
    /// Formats: code:2:colorspace:R:G:B or code:2::R:G:B or code:2:R:G:B or code:5:N
    /// </summary>
    private void ProcessExtendedColorColon(int code, string[] subs)
    {
        if (subs.Length < 2)
            return;
            
        if (!int.TryParse(subs[1], out var colorType))
            return;
            
        if (colorType == 5 && subs.Length >= 3)
        {
            // 256-color: code:5:N
            if (int.TryParse(subs[2], out var idx))
            {
                var color = Color256FromIndex(idx);
                ApplyExtendedColor(code, color);
            }
        }
        else if (colorType == 2)
        {
            // RGB: code:2:R:G:B or code:2:colorspace:R:G:B or code:2::R:G:B
            // Try to find R,G,B — they're the last 3 numeric values
            int r, g, b;
            if (subs.Length >= 6 && 
                int.TryParse(subs[3], out r) && 
                int.TryParse(subs[4], out g) && 
                int.TryParse(subs[5], out b))
            {
                // code:2:colorspace:R:G:B (6 sub-params)
                ApplyExtendedColor(code, Hex1bColor.FromRgb((byte)r, (byte)g, (byte)b));
            }
            else if (subs.Length >= 5 && 
                     int.TryParse(subs[2], out r) && 
                     int.TryParse(subs[3], out g) && 
                     int.TryParse(subs[4], out b))
            {
                // code:2:R:G:B (5 sub-params, no colorspace)
                ApplyExtendedColor(code, Hex1bColor.FromRgb((byte)r, (byte)g, (byte)b));
            }
        }
    }
    
    private void ApplyExtendedColor(int code, Hex1bColor color)
    {
        switch (code)
        {
            case 38:
                _currentForeground = color;
                break;
            case 48:
                _currentBackground = color;
                break;
            case 58:
                _currentUnderlineColor = color;
                break;
        }
    }

    private void ProcessCursorPosition(string parameters)
    {
        if (string.IsNullOrEmpty(parameters))
        {
            _cursorX = 0;
            _cursorY = 0;
            return;
        }

        var parts = parameters.Split(';');
        if (parts.Length >= 2)
        {
            if (int.TryParse(parts[0], out var row) && int.TryParse(parts[1], out var col))
            {
                _cursorY = Math.Clamp(row - 1, 0, _height - 1);
                _cursorX = Math.Clamp(col - 1, 0, LineWidth(_cursorY) - 1);
            }
        }
        else if (parts.Length == 1)
        {
            if (int.TryParse(parts[0], out var row))
            {
                _cursorY = Math.Clamp(row - 1, 0, _height - 1);
                ClampCursorToLine();
            }
        }
    }

    private void ProcessClearScreen(string parameters)
    {
        var mode = string.IsNullOrEmpty(parameters) ? 0 : int.TryParse(parameters, out var m) ? m : 0;

        switch (mode)
        {
            case 0:
                ClearFromCursor();
                break;
            case 1:
                ClearToCursor();
                break;
            case 2:
            case 3:
                ClearBuffer();
                break;
        }
    }

    private void ClearFromCursor(bool respectProtection = false, List<CellImpact>? impacts = null)
    {
        InvalidateTextAnchorsInRange(_cursorY, _cursorY,
            _cursorX > 0 && _screenBuffer[_cursorY, _cursorX].Character == "" ? _cursorX - 1 : _cursorX,
            _width, respectProtection);
        InvalidateTextAnchorsInRange(_cursorY + 1, _height - 1, 0, _width, respectProtection);
        var eraseCell = CreateEraseCell();
        // If cursor is on a wide char continuation cell, also clear the leading cell
        if (_cursorX > 0 && _screenBuffer[_cursorY, _cursorX].Character == "")
        {
            if (!respectProtection || !IsProtectedCell(_cursorY, _cursorX - 1))
                SetCell(_cursorY, _cursorX - 1, eraseCell, impacts);
        }
        ClearScreenRow(_cursorY, _cursorX, _width - 1, eraseCell, impacts, respectProtection);
        for (int y = _cursorY + 1; y < _height; y++)
        {
            ClearScreenRow(y, 0, _width - 1, eraseCell, impacts, respectProtection);
        }
    }

    private void ClearToCursor(bool respectProtection = false, List<CellImpact>? impacts = null)
    {
        InvalidateTextAnchorsInRange(0, _cursorY - 1, 0, _width, respectProtection);
        InvalidateTextAnchorsInRange(_cursorY, _cursorY, 0, _cursorX, respectProtection);
        var eraseCell = CreateEraseCell();
        for (int y = 0; y < _cursorY; y++)
        {
            ClearScreenRow(y, 0, _width - 1, eraseCell, impacts, respectProtection);
        }
        ClearScreenRow(_cursorY, 0, Math.Min(_cursorX, _width - 1), eraseCell, impacts, respectProtection);
        // If the cell just past cursor is a continuation cell, its leading cell was erased —
        // clear the orphaned continuation too.
        if (_cursorX + 1 < _width && _screenBuffer[_cursorY, _cursorX + 1].Character == "")
        {
            if (!respectProtection || !IsProtectedCell(_cursorY, _cursorX + 1))
                SetCell(_cursorY, _cursorX + 1, eraseCell, impacts);
        }
    }

    private bool ScrollUp(List<CellImpact>? impacts = null)
    {
        if (_disposed)
            return false;

        // Scroll up within the scroll region
        // When DECLRMM is enabled, only scroll within left/right margins
        int leftCol = _declrmm ? _marginLeft : 0;
        int rightCol = _declrmm ? _marginRight : _width - 1;
        var scrollingRectangle = new KgpScrollRectangle(
            _scrollTop,
            _scrollBottom,
            leftCol,
            rightCol);
        var sixelScrollingRegion = new SixelScrollRegion(_scrollTop, _scrollBottom, leftCol, rightCol);
        var createsKgpHistory = !_inAlternateScreen &&
            _scrollbackBuffer is not null &&
            _scrollTop == 0 &&
            _scrollBottom == _height - 1 &&
            leftCol == 0 &&
            rightCol == _width - 1;

        // Unlike KGP's history transfer (which is intentionally restricted to
        // a full-height scroll region), Sixel history must also fire under a
        // partial vertical margin: DECSTBM's bottom smaller than the physical
        // screen still genuinely scrolls row 0 off the visible screen and
        // into the same scrollback row captured below, so a placement wholly
        // inside that margin must not silently lose its departing row's
        // pixels just because the region doesn't span every physical row.
        // KGP behavior is preserved exactly as-is via the separate, unchanged
        // createsKgpHistory condition above.
        var createsSixelHistory = !_inAlternateScreen &&
            _scrollbackBuffer is not null &&
            _scrollTop == 0 &&
            leftCol == 0 &&
            rightCol == _width - 1;
        long? capturedHistoryRowId = null;
        
        // Capture the top row into the scrollback buffer before it's overwritten.
        // Only capture when: scrollback is enabled, not in alternate screen, scroll region
        // starts at row 0, and we're scrolling full-width rows (not partial DECLRMM margins).
        if (_scrollbackBuffer is not null
            && !_inAlternateScreen
            && _scrollTop == 0
            && leftCol == 0 && rightCol == _width - 1)
        {
            capturedHistoryRowId = CaptureRowToScrollback(_scrollTop);
            if (_disposed)
                return false;
        }
        AdvanceTextRowsForScroll(leftCol, rightCol);
        
        // Shift rows up within the scroll region
        // All affected cells need to be recorded as impacts. Sixel damage is
        // suppressed here: this is a coordinated region shift, not an
        // overwrite of unrelated content, and MoveMainPlacementsIntoHistory /
        // AdjustActivePlacementsForScroll (below) already recompute each
        // placement's post-scroll geometry — including any cropping a
        // partial scroll region requires. Letting per-cell damage tracking
        // run here as well would see a still-in-place placement's rows
        // overwritten one by one and destroy it before the real geometry
        // update ever runs.
        ShiftScreenRows(_scrollTop, _scrollBottom, leftCol, rightCol, down: false,
            impacts, damageSixel: false);

        if (createsKgpHistory)
        {
            _kgpGraphicsState.MoveMainPlacementsIntoHistory(
                capturedHistoryRowId
                    ?? throw new InvalidOperationException(
                        "A history-producing KGP scroll must capture a scrollback row."));
        }
        else
        {
            _kgpGraphicsState.AdjustActivePlacementsForScroll(
                rowDelta: -1,
                scrollingRectangle,
                Capabilities.CellPixelWidth,
                Capabilities.CellPixelHeight);
        }

        if (createsSixelHistory)
        {
            _sixelGraphicsState.MoveMainPlacementsIntoHistory(
                capturedHistoryRowId
                    ?? throw new InvalidOperationException(
                        "A history-producing Sixel scroll must capture a scrollback row."),
                sixelScrollingRegion);
        }
        else
        {
            _sixelGraphicsState.AdjustActivePlacementsForScroll(rowDelta: -1, sixelScrollingRegion);
        }

        ClampCursorToLine();
        return true;
    }
    
    private bool ScrollDown(List<CellImpact>? impacts = null)
    {
        if (_disposed)
            return false;
        InvalidateTextRows(_scrollTop, _scrollBottom);

        // Scroll down within the scroll region
        // When DECLRMM is enabled, only scroll within left/right margins
        int leftCol = _declrmm ? _marginLeft : 0;
        int rightCol = _declrmm ? _marginRight : _width - 1;
        var scrollingRectangle = new KgpScrollRectangle(
            _scrollTop,
            _scrollBottom,
            leftCol,
            rightCol);
        var sixelScrollingRegion = new SixelScrollRegion(_scrollTop, _scrollBottom, leftCol, rightCol);
        
        // Shift rows down within the scroll region
        // All affected cells need to be recorded as impacts. Sixel damage is
        // suppressed here for the same reason as ScrollUp: AdjustActivePlacementsForScroll
        // (below) recomputes each placement's post-scroll geometry directly.
        ShiftScreenRows(_scrollTop, _scrollBottom, leftCol, rightCol, down: true,
            impacts, damageSixel: false);

        // Reverse scrolling does not pull rows from history. Placements whose
        // anchors are already in scrollback stay pinned to those unchanged rows.
        _kgpGraphicsState.AdjustActivePlacementsForScroll(
            rowDelta: 1,
            scrollingRectangle,
            Capabilities.CellPixelWidth,
            Capabilities.CellPixelHeight);
        _sixelGraphicsState.AdjustActivePlacementsForScroll(rowDelta: 1, sixelScrollingRegion);

        ClampCursorToLine();
        return true;
    }
    
    private long CaptureRowToScrollback(int row)
    {
        var cells = new TerminalCell[_width];
        for (int x = 0; x < _width; x++)
        {
            cells[x] = _screenBuffer[row, x];
        }

        var timestamp = _timeProvider.GetUtcNow();
        EnsureTextRows();
        var textRowId = _textScreenRowIds[row];
        var push = _scrollbackBuffer!.PushWithIdentity(cells, _width, timestamp, _screenBuffer.GetRendition(row));
        _textHistoryRowIds[push.RowId] = textRowId;
        RetainTextAnchorsInHistory(textRowId);
        _scrollbackCallback?.Invoke(new ScrollbackRowEventArgs(this, cells, _width, timestamp));
        return push.RowId;
    }

    private void OnScrollbackRowPruned(ScrollbackPrunedRow pruned)
    {
        if (_textHistoryRowIds.TryGetValue(pruned.RowId, out var rowId) ||
            (_savedMainTextHistoryRowIds?.TryGetValue(pruned.RowId, out rowId) ?? false))
            foreach (var anchor in _textAnchors)
                if (!anchor.Alternate && anchor.RowId == rowId)
                    anchor.RowId = null;
        _savedMainTextHistoryRowIds?.Remove(pruned.RowId);
        _textHistoryRowIds.Remove(pruned.RowId);
        InvalidateTextAnchorRetention();
        CollectExpiredTextAnchors();
        if (pruned.Reason == ScrollbackPruneReason.Clear)
        {
            // Clearing history invalidates selection coordinates, but does not
            // erase independently retained screen positions.
            _textGeneration = checked(_textGeneration + 1);
        }
        _kgpGraphicsState.PruneMainHistoryRow(
            pruned,
            Capabilities.CellPixelHeight);
        _sixelGraphicsState.PruneMainHistoryRow(pruned);
    }
    
    private void InsertLines(int count, List<CellImpact>? impacts = null)
    {
        // Insert blank lines at cursor position within scroll region
        // Lines pushed off the bottom of the scroll region are lost
        // When DECLRMM is enabled, only affect columns within left/right margins
        // Ordinary KGP placements intentionally stay fixed for IL/DL. KGP does
        // not define these commands, and both pinned Kitty and Ghostty do this.
        
        // IL resets pending wrap and moves cursor to left margin
        _pendingWrap = false;
        _cursorX = _declrmm ? _marginLeft : 0;
        
        // No-op if cursor is outside the scroll region
        if (_cursorY < _scrollTop || _cursorY > _scrollBottom)
            return;
        InvalidateTextRows(_cursorY, _scrollBottom);
        
        var bottom = _scrollBottom;
        count = Math.Min(count, bottom - _cursorY + 1);
        int leftCol = _declrmm ? _marginLeft : 0;
        int rightCol = _declrmm ? _marginRight : _width - 1;
        
        for (int i = 0; i < count; i++)
        {
            // Release Sixel placements anchored at the bottom row of scroll
            // region (being pushed off). Ordinary Sixel placements otherwise
            // stay fixed for IL/DL, matching KGP's policy above; this only
            // reproduces the prior per-cell model's behavior of releasing a
            // placement whose anchor row is discarded outright.
            _sixelGraphicsState.ReleasePlacementsAnchoredAtRow(bottom);
            
            // Shift lines down from cursor position to bottom of scroll region
            ShiftScreenRows(_cursorY, bottom, leftCol, rightCol, down: true, impacts);
        }
    }
    
    private void DeleteLines(int count, List<CellImpact>? impacts = null)
    {
        // Delete lines at cursor position within scroll region
        // Blank lines are inserted at the bottom of the scroll region
        // When DECLRMM is enabled, only affect columns within left/right margins
        // See InsertLines for the Kitty/Ghostty ordinary-placement policy.
        
        // DL resets pending wrap and moves cursor to left margin
        _pendingWrap = false;
        _cursorX = _declrmm ? _marginLeft : 0;
        
        // No-op if cursor is outside the scroll region
        if (_cursorY < _scrollTop || _cursorY > _scrollBottom)
            return;
        InvalidateTextRows(_cursorY, _scrollBottom);
        
        var bottom = _scrollBottom;
        count = Math.Min(count, bottom - _cursorY + 1);
        int leftCol = _declrmm ? _marginLeft : 0;
        int rightCol = _declrmm ? _marginRight : _width - 1;
        
        for (int i = 0; i < count; i++)
        {
            // Release Sixel placements anchored at the line being deleted
            // (see InsertLines for why this differs from KGP's fixed policy).
            _sixelGraphicsState.ReleasePlacementsAnchoredAtRow(_cursorY);
            
            // Shift lines up from cursor position to bottom of scroll region
            ShiftScreenRows(_cursorY, bottom, leftCol, rightCol, down: false, impacts);
        }
        
        // Clean up wide char orphans at margin boundaries after line operations.
        // When DECLRMM is enabled, lines are shifted within [leftCol..rightCol] only.
        // Wide chars straddling these boundaries get split and must be replaced with blanks.
        if (_declrmm)
        {
            var eraseCleanup = CreateEraseCell();
            for (int y = _cursorY; y <= bottom; y++)
            {
                // Left boundary: if leftCol has a continuation cell (orphaned from
                // a leading cell outside the margin), blank it.
                if (leftCol > 0 && _screenBuffer[y, leftCol].Character == "")
                {
                    SetCell(y, leftCol, eraseCleanup, impacts);
                }
                
                // Right boundary: if rightCol has a wide char whose continuation
                // at rightCol+1 is NOT a continuation (was not shifted), the wide
                // char is broken → blank the leading cell.
                if (rightCol < _width - 1)
                {
                    var ch = _screenBuffer[y, rightCol].Character;
                    if (ch.Length > 0 && ch != " " && ch != ""
                        && DisplayWidth.GetGraphemeWidth(ch) > 1)
                    {
                        // Check if continuation cell is intact
                        if (_screenBuffer[y, rightCol + 1].Character != "")
                        {
                            // Continuation was NOT preserved → broken wide char, blank it
                            SetCell(y, rightCol, eraseCleanup, impacts);
                        }
                    }
                    // Also clean orphaned continuation just past right margin
                    if (_screenBuffer[y, rightCol + 1].Character == "")
                    {
                        SetCell(y, rightCol + 1, eraseCleanup, impacts);
                    }
                }
                
                // If cell just before leftCol is a wide char whose continuation
                // (at leftCol) was overwritten by the shift, blank the orphaned leading cell.
                if (leftCol > 0)
                {
                    var prevCh = _screenBuffer[y, leftCol - 1].Character;
                    if (prevCh.Length > 0 && prevCh != " " && prevCh != ""
                        && DisplayWidth.GetGraphemeWidth(prevCh) > 1
                        && _screenBuffer[y, leftCol].Character != "")
                    {
                        // Leading cell's continuation was overwritten → blank it
                        SetCell(y, leftCol - 1, eraseCleanup, impacts);
                    }
                }
            }
        }
    }

    private void InsertColumns(int count, List<CellImpact>? impacts = null)
    {
        // DECIC resets pending wrap and affects each row in the scrolling region.
        _pendingWrap = false;
        if (count == 0)
            return;

        int leftCol = _declrmm ? Math.Max(_cursorX, _marginLeft) : _cursorX;
        for (var y = _scrollTop; y <= _scrollBottom; y++)
            InsertCharactersInRow(y, leftCol, count, impacts);
    }

    private void DeleteColumns(int count, List<CellImpact>? impacts = null)
    {
        // DECDC resets pending wrap and affects each row in the scrolling region.
        _pendingWrap = false;
        if (count == 0)
            return;

        int leftCol = _declrmm ? Math.Max(_cursorX, _marginLeft) : _cursorX;
        for (var y = _scrollTop; y <= _scrollBottom; y++)
            DeleteCharactersInRow(y, leftCol, count, impacts);
    }

    private void EraseRectangularArea(RectangularEraseToken token, List<CellImpact>? impacts = null)
    {
        // DECERA/DECSERA coordinates are 1-based, inclusive, and clipped to the viewport.
        _pendingWrap = false;
        var top = Math.Clamp(Math.Min(token.Top, token.Bottom) - 1, 0, _height - 1);
        var bottom = Math.Clamp(Math.Max(token.Top, token.Bottom) - 1, 0, _height - 1);
        var left = Math.Clamp(Math.Min(token.Left, token.Right) - 1, 0, _width - 1);
        var right = Math.Clamp(Math.Max(token.Left, token.Right) - 1, 0, _width - 1);
        InvalidateTextAnchorsInRange(top, bottom, left, right, token.Selective);
        var eraseCell = CreateEraseCell();

        for (var y = top; y <= bottom; y++)
        {
            for (var x = left; x <= right; x++)
            {
                if (token.Selective && IsProtectedCell(y, x))
                    continue;

                SetCell(y, x, eraseCell, impacts);
            }
        }
    }
    
    private void DeleteCharacters(int count, List<CellImpact>? impacts = null)
        => DeleteCharactersInRow(_cursorY, _cursorX, count, impacts);

    private void DeleteCharactersInRow(int row, int column, int count, List<CellImpact>? impacts)
    {
        // DCH resets pending wrap per ECMA-48
        _pendingWrap = false;
        
        // Per ECMA-48, DCH parameter defaults to 1 when 0 or omitted
        if (count <= 0)
            count = 1;
        
        // Delete n characters at cursor, shifting remaining characters left
        // Blank characters are inserted at the right margin
        // When DECLRMM is enabled, operations are bounded by left/right margins
        int rightEdge = _declrmm ? _marginRight + 1 : LineWidth(row);
        count = Math.Min(count, rightEdge - column);
        if (count <= 0)
            return;
        
        // Handle wide char splitting at cursor position:
        // If cursor is on a continuation cell, clear the leading cell
        if (column > 0 && _screenBuffer[row, column].Character == "")
        {
            InvalidateTextAnchorsInRange(row, row, column - 1, column);
            var erase = CreateEraseCell();
            SetCell(row, column - 1, erase, impacts);
            SetCell(row, column, erase, impacts);
        }
        
        // Handle wide char splitting at the boundary after deletion:
        // If the first shifted cell is a continuation cell, clear its leading cell.
        int shiftStart = column + count;
        if (shiftStart < rightEdge && _screenBuffer[row, shiftStart].Character == ""
            && shiftStart > 0)
        {
            InvalidateTextAnchorsInRange(row, row, shiftStart - 1, shiftStart);
            var erase = CreateEraseCell();
            SetCell(row, shiftStart - 1, erase, impacts);
            SetCell(row, shiftStart, erase, impacts);
        }
        
        ShiftTextAnchorsInRow(row, column, rightEdge, count, insert: false);
        for (int x = column; x < rightEdge - count; x++)
        {
            var cellFromRight = _screenBuffer[row, x + count];
            cellFromRight.TrackedHyperlink?.AddRef();
            SetCell(row, x, cellFromRight, impacts);
        }
        
        // Fill the right edge with blanks
        var eraseCell = CreateEraseCell();
        for (int x = rightEdge - count; x < rightEdge; x++)
        {
            SetCell(row, x, eraseCell, impacts);
        }
        
        // Clean up wide char orphans after shift and erasure:
        // 1. If a wide char's leading cell was shifted into the last position before
        //    the erased zone, its continuation was erased → blank the leading cell too.
        int lastShifted = rightEdge - count - 1;
        if (lastShifted >= column && lastShifted < _width)
        {
            var ch = _screenBuffer[row, lastShifted].Character;
            if (ch.Length > 0 && ch != " " && ch != "" && DisplayWidth.GetGraphemeWidth(ch) > 1)
            {
                InvalidateTextAnchorsInRange(row, row, lastShifted, lastShifted);
                SetCell(row, lastShifted, eraseCell, impacts);
            }
        }
        
        // 2. If a wide char's continuation cell is just past the right edge boundary
        //    (outside margin), it was orphaned by the leading cell being erased → clear it.
        if (_declrmm && rightEdge < _width)
        {
            if (_screenBuffer[row, rightEdge].Character == "")
            {
                InvalidateTextAnchorsInRange(row, row, rightEdge, rightEdge);
                SetCell(row, rightEdge, eraseCell, impacts);
            }
        }
    }
    
    private void InsertCharacters(int count, List<CellImpact>? impacts = null, bool printing = false)
        => InsertCharactersInRow(_cursorY, _cursorX, count, impacts, printing);

    private void InsertCharactersInRow(int row, int column, int count, List<CellImpact>? impacts, bool printing = false)
    {
        // ICH resets pending wrap per ECMA-48
        _pendingWrap = false;
        
        if (count == 0)
            return;
        
        // Insert n blank characters at cursor, shifting existing characters right
        // Characters pushed off the right margin are lost
        // When DECLRMM is enabled, operations are bounded by left/right margins
        int rightEdge = _declrmm ? _marginRight + 1 : LineWidth(row);
        count = Math.Min(count, rightEdge - column);
        
        if (count <= 0)
            return;
        
        // Handle wide char splitting at cursor position:
        // If cursor is on a continuation cell, clear both the leading cell and the continuation
        if (column > 0 && _screenBuffer[row, column].Character == "")
        {
            InvalidateTextAnchorsInRange(row, row, column - 1, column);
            var eraseCell = CreateEraseCell();
            SetCell(row, column - 1, eraseCell, impacts);
            SetCell(row, column, eraseCell, impacts);
        }
        
        // Handle wide char splitting at the right edge:
        // If the cell being pushed off is the leading half of a wide char,
        // its continuation cell (now orphaned) should be cleared
        int shiftBoundary = rightEdge - count;
        if (shiftBoundary >= 0 && shiftBoundary < rightEdge)
        {
            var cellAtBoundary = _screenBuffer[row, shiftBoundary];
            if (cellAtBoundary.Character.Length > 0 && cellAtBoundary.Character != " " 
                && DisplayWidth.GetGraphemeWidth(cellAtBoundary.Character) > 1
                && shiftBoundary + 1 < rightEdge)
            {
                // Wide char at boundary — continuation will be orphaned, clear the wide char
                InvalidateTextAnchorsInRange(row, row, shiftBoundary, shiftBoundary + 1);
                var eraseCell = CreateEraseCell();
                SetCell(row, shiftBoundary, eraseCell, impacts);
                SetCell(row, shiftBoundary + 1, eraseCell, impacts);
            }
            // Check if boundary is on a continuation cell — its leading half stays, clear continuation
            if (shiftBoundary > 0 && _screenBuffer[row, shiftBoundary].Character == ""
                && _screenBuffer[row, shiftBoundary - 1].Character.Length > 0
                && _screenBuffer[row, shiftBoundary - 1].Character != " ")
            {
                InvalidateTextAnchorsInRange(row, row, shiftBoundary - 1, shiftBoundary);
                var eraseCell = CreateEraseCell();
                SetCell(row, shiftBoundary - 1, eraseCell, impacts);
                SetCell(row, shiftBoundary, eraseCell, impacts);
            }
        }
        
        // Shift characters right
        ShiftTextAnchorsInRow(row, column, rightEdge, count, insert: true, printing: printing);
        for (int x = rightEdge - 1; x >= column + count; x--)
        {
            var cellFromLeft = _screenBuffer[row, x - count];
            cellFromLeft.TrackedHyperlink?.AddRef();
            SetCell(row, x, cellFromLeft, impacts);
        }
        
        // Insert blanks at cursor position
        var eraseCell2 = CreateEraseCell();
        for (int x = column; x < column + count && x < rightEdge; x++)
        {
            SetCell(row, x, eraseCell2, impacts);
        }
    }
    
    private void EraseCharacters(int count, List<CellImpact>? impacts = null)
    {
        // ECH resets pending wrap per ECMA-48 / Ghostty conformance
        _pendingWrap = false;
        
        // ECH respects ISO protection mode (same as ED/EL)
        bool respectProtection = _protectedMode == ProtectedMode.Iso;
        
        // Erase n characters from cursor without moving cursor or shifting
        // When DECLRMM is enabled, operations are bounded by right margin
        int rightEdge = _declrmm ? _marginRight + 1 : LineWidth(_cursorY);
        count = Math.Min(count, rightEdge - _cursorX);
        InvalidateTextAnchorsInRange(_cursorY, _cursorY,
            _cursorX > 0 && _screenBuffer[_cursorY, _cursorX].Character == "" ? _cursorX - 1 : _cursorX,
            _cursorX + count - 1, respectProtection);
        
        // Handle wide char splitting: if cursor is on a continuation cell, clear leading too
        if (_cursorX > 0 && _screenBuffer[_cursorY, _cursorX].Character == "")
        {
            if (!respectProtection || !IsProtectedCell(_cursorY, _cursorX - 1))
            {
                var erase = CreateEraseCell();
                SetCell(_cursorY, _cursorX - 1, erase, impacts);
            }
        }
        
        // Handle wide char splitting at the end of erase range:
        // If the cell just past the erase range is a continuation cell, its leading cell
        // was erased, so clear the orphaned continuation cell too.
        int eraseEnd = _cursorX + count;
        if (eraseEnd < rightEdge && _screenBuffer[_cursorY, eraseEnd].Character == ""
            && eraseEnd > 0)
        {
            if (!respectProtection || !IsProtectedCell(_cursorY, eraseEnd))
            {
                var orphanErase = CreateEraseCell();
                SetCell(_cursorY, eraseEnd, orphanErase, impacts);
            }
        }
        
        var eraseCell = CreateEraseCell();
        for (int x = _cursorX; x < _cursorX + count; x++)
        {
            if (respectProtection && IsProtectedCell(_cursorY, x))
                continue;
            SetCell(_cursorY, x, eraseCell, impacts);
        }
    }
    
    private bool RepeatLastCharacter(int count, List<CellImpact>? impacts)
    {
        // Repeat the last printed graphic character n times
        if (!_hasLastPrintedCell || string.IsNullOrEmpty(_lastPrintedCell.Character))
            return true;
            
        var graphemeWidth = DisplayWidth.GetGraphemeWidth(_lastPrintedCell.Character);
        
        for (int i = 0; i < count; i++)
        {
            if (_disposed)
                return false;
            if (!WriteGrapheme(_lastPrintedCell.Character, graphemeWidth, impacts,
                source: _lastPrintedCell with { TrackedHyperlink = null }))
                return false;
        }

        return true;
    }

    // === Sixel Parsing ===

    /// <summary>
    /// Tries to parse a Sixel DCS sequence starting at the given position.
    /// Sixel format: ESC P q [sixel data] ESC \ (or ESC P q [sixel data] 0x9C)
    /// </summary>
    private static bool TryParseSixelSequence(string text, int start, out int consumed, out string payload)
    {
        consumed = 0;
        payload = "";

        // Check for DCS start: ESC P (0x1b 0x50) or 0x90
        bool isDcsStart = false;
        int dataStart = start;

        if (start + 1 < text.Length && text[start] == '\x1b' && text[start + 1] == 'P')
        {
            isDcsStart = true;
            dataStart = start + 2;
        }
        else if (text[start] == '\x90')
        {
            isDcsStart = true;
            dataStart = start + 1;
        }

        if (!isDcsStart)
            return false;

        // Check if this is a Sixel sequence (starts with 'q' after optional params)
        // Skip optional parameters and look for 'q'
        int i = dataStart;
        while (i < text.Length && (char.IsDigit(text[i]) || text[i] == ';'))
        {
            i++;
        }

        if (i >= text.Length || text[i] != 'q')
            return false;

        i++; // Skip 'q'

        // Find the ST (String Terminator): ESC \ (0x1b 0x5c) or 0x9C
        int dataEnd = -1;
        for (int j = i; j < text.Length; j++)
        {
            if (j + 1 < text.Length && text[j] == '\x1b' && text[j + 1] == '\\')
            {
                dataEnd = j;
                consumed = j + 2 - start; // Include ESC \
                break;
            }
            else if (text[j] == '\x9c')
            {
                dataEnd = j;
                consumed = j + 1 - start; // Include 0x9C
                break;
            }
        }

        if (dataEnd < 0)
            return false; // No terminator found

        // Extract the full Sixel sequence (including DCS header and ST)
        payload = text.Substring(start, consumed);
        return true;
    }

    private void ProcessDcsToken(
        DcsToken token,
        List<CellImpact>? impacts,
        IReadOnlyDictionary<DcsToken, DcsFrame>? framedDcs)
    {
        if (framedDcs is not null && framedDcs.TryGetValue(token, out var framed))
        {
            if (framed.SixelResult.Outcome is
                    SixelParseOutcome.Complete or
                    SixelParseOutcome.LimitDowngraded)
            {
                var retainedPayload = framed.RetentionLimitExceeded
                    ? Encoding.Latin1.GetString(framed.RetainedContent.Span)
                    : token.Payload;
                ProcessSixelData(
                    retainedPayload,
                    framed.ContentHash,
                    framed.SixelResult,
                    payloadComplete: !framed.RetentionLimitExceeded,
                    impacts);
            }

            return;
        }

        // Pre-tokenized output owns its token stream and deliberately bypasses raw-byte
        // framing. Parse only its bounded introducer here for equivalent dispatch semantics.
        var payloadBytes = token.TryGetMatchingRawPayload(out var rawPayload)
            ? rawPayload.ToArray()
            : SixelParser.EncodePayload(token.Payload);
        var frame = DcsByteStreamParser.ParseCompleteContent(
            payloadBytes,
            _sixelColorRegisters.Policy);
        RecordDcsFrame(frame);

        if (frame.SixelResult.Outcome is
                SixelParseOutcome.Complete or
                SixelParseOutcome.LimitDowngraded)
        {
            var retainedPayload = frame.RetentionLimitExceeded
                ? Encoding.Latin1.GetString(frame.RetainedContent.Span)
                : token.Payload;
            ProcessSixelData(
                retainedPayload,
                frame.ContentHash,
                frame.SixelResult,
                payloadComplete: !frame.RetentionLimitExceeded,
                impacts);
        }
    }

    /// <summary>
    /// Captures the background color used to fill unpainted pixels of an opaque
    /// (<c>P2</c> 0 or 2) Sixel graphic.
    /// </summary>
    /// <remarks>
    /// The background is captured at graphic creation time. When no background is
    /// selected, the deterministic policy default is used.
    /// </remarks>
    /// <summary>
    /// Gets the protocol cell metrics Sixel placements are measured against.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Sixel cell metrics are protocol metrics rather than physical font metrics, so
    /// they are modelled separately from <see cref="TerminalCapabilities"/>. Priority
    /// order: an explicit test/adapter override (<see cref="SetSixelCellMetrics"/>),
    /// then metrics discovered by the active presentation adapter
    /// (<see cref="TerminalCapabilities.SixelCellMetrics"/>, populated per
    /// <see href="https://github.com/mitchdenny/hex1b/issues/455">#455</see>'s
    /// discovery precedence), then a capability-derived estimate as a last resort.
    /// </para>
    /// <para>
    /// Read fresh on every access (never cached here), so a presentation's discovered
    /// metrics updating later only ever affects placements created afterward —
    /// existing placements already captured their own immutable snapshot.
    /// </para>
    /// </remarks>
    internal Sixel.SixelCellMetrics SixelCellMetrics =>
        _sixelCellMetricsOverride
            ?? Capabilities.SixelCellMetrics
            ?? Sixel.SixelCellMetrics.FromCapabilities(Capabilities);

    /// <summary>
    /// Gets the explicit protocol-metric override, preserving whether metrics
    /// currently come from capabilities rather than an override.
    /// </summary>
    internal Sixel.SixelCellMetrics? SixelCellMetricsOverride => _sixelCellMetricsOverride;

    /// <summary>
    /// Overrides the protocol cell metrics used for new Sixel placements.
    /// </summary>
    /// <param name="metrics">The metrics to use, or <see langword="null"/> to derive them from capabilities.</param>
    /// <remarks>
    /// Metrics are captured when a placement is created, so this never changes the
    /// occupancy already recorded for existing placements.
    /// </remarks>
    internal void SetSixelCellMetrics(Sixel.SixelCellMetrics? metrics) =>
        _sixelCellMetricsOverride = metrics;

    /// <summary>
    /// Gets a value indicating whether Sixel scrolling (DECSDM) is enabled.
    /// </summary>
    internal bool SixelScrollingModeEnabled => _sixelScrollingMode;

    /// <summary>
    /// Gets a value indicating whether xterm private mode 8452 is enabled.
    /// </summary>
    internal bool SixelCursorToRightModeEnabled => _sixelCursorToRightMode;

    /// <summary>
    /// Restores the Sixel presentation modes to their documented defaults.
    /// </summary>
    /// <remarks>
    /// This resets mode state only. Palette and placement lifetime on reset is
    /// owned by <see href="https://github.com/mitchdenny/hex1b/issues/453">#453</see>.
    /// </remarks>
    private void ResetSixelModes()
    {
        var policy = _sixelColorRegisters.Policy;
        _sixelScrollingMode = policy.DefaultSixelScrolling;
        _sixelCursorToRightMode = policy.DefaultSixelCursorToRight;
    }

    private Surfaces.Rgba32 CaptureSixelBackground()    {
        var policy = _sixelColorRegisters.Policy;
        if (policy.BackgroundSource != SixelBackgroundSource.CapturedTerminalBackground)
        {
            return policy.DefaultBackground;
        }

        return _currentBackground is { IsDefault: false } background
            ? new Surfaces.Rgba32(background.R, background.G, background.B, 255)
            : policy.DefaultBackground;
    }

    /// <summary>
    /// Processes Sixel data by creating a tracked object, marking the cells it
    /// occupies, and applying DECSDM cursor, scrolling, and margin semantics.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is the terminal-model direction of the data flow: Hex1b is interpreting
    /// an incoming Sixel sequence produced by a hosted program. It is deliberately
    /// separate from the emitter direction, where Hex1b writes Sixel output to an
    /// upstream terminal and always repositions the cursor explicitly afterwards
    /// instead of relying on the upstream terminal's own post-Sixel quirks.
    /// </para>
    /// <para>
    /// Three cursor concepts stay distinct here. The Sixel graphics cursor lives in
    /// <see cref="SixelParseResult"/> and never escapes the raster. The anchor is
    /// the text cursor position the placement is pinned to. The final text cursor
    /// is what this method leaves behind for the next token.
    /// </para>
    /// </remarks>
    private void ProcessSixelData(
        string sixelPayload,
        byte[] sourceContentHash,
        SixelParseResult parseResult,
        bool payloadComplete,
        List<CellImpact>? impacts)
    {
        var processingStarted = Stopwatch.GetTimestamp();
        try
        {
        var sixelPolicy = _sixelColorRegisters.Policy;
        if (sixelPolicy.RejectZeroExtentGraphics &&
            (parseResult.LogicalCanvasExtent.Width <= 0 ||
             parseResult.LogicalCanvasExtent.Height <= 0))
        {
            return;
        }

        // Capture immutable raster inputs while applying only palette metadata to
        // the terminal-scoped state. Pixel painting remains lazy, so the terminal
        // buffer lock never covers raster work.
        var rasterPreparation = SixelRasterizer.Prepare(
            parseResult,
            new SixelRasterEnvironment(
                CaptureSixelBackground(),
                _sixelColorRegisters,
                sixelPolicy));

        // The parser's canvas extent is already aspect-scaled, so it is the rendered
        // pixel extent the placement occupies on screen.
        var renderedPixelWidth = Math.Max(1, parseResult.LogicalCanvasExtent.Width);
        var renderedPixelHeight = Math.Max(1, parseResult.LogicalCanvasExtent.Height);

        // Metrics are captured once, at placement creation time, so later metric
        // changes cannot retroactively alter this placement's recorded occupancy.
        var cellMetrics = SixelCellMetrics;

        // A graphic that declares an extent but paints nothing still occupies the
        // cell it was anchored to, so occupancy never collapses to zero.
        var widthInCells = Math.Max(1, cellMetrics.ColumnsFor(renderedPixelWidth));
        var heightInCells = Math.Max(1, cellMetrics.RowsFor(renderedPixelHeight));

        // Create or reuse an anonymous raster resource, and add a placement
        // anchored at the resolved position that references it. Occupancy
        // recorded on the placement is the unclipped source geometry;
        // clipping only affects which cells are painted, never the raster
        // itself.
        var placement = ResolveSixelPlacement(widthInCells, heightInCells, impacts);

        // Mark cells covered by this Sixel image. Painted cells stay blank
        // glyph cells for text-grid compatibility; the placement (not the
        // cell) now owns the raster reference.
        var sequence = ++_writeSequence;
        var writtenAt = _timeProvider.GetUtcNow();

        // Only the visible intersection is walked. A placement may declare an
        // enormous extent (a geometry-only frame can declare hundreds of millions of
        // cells), so iterating the declared extent and skipping out-of-range cells
        // would stall the terminal. Clipping is a bound on the loop, not a filter
        // inside it; the placement still records its unclipped source geometry.
        var firstRow = Math.Max(placement.OriginRow, Math.Max(placement.ClipTop, 0));
        var lastRow = Math.Min(
            placement.OriginRow + (long)heightInCells - 1,
            Math.Min(placement.ClipBottom, _height - 1));
        var firstColumn = Math.Max(placement.OriginColumn, Math.Max(placement.ClipLeft, 0));
        var lastColumn = Math.Min(
            placement.OriginColumn + (long)widthInCells - 1,
            Math.Min(placement.ClipRight, _width - 1));

        var creation = _sixelGraphicsState.CreatePlacement(
            sixelPayload,
            sourceContentHash,
            parseResult,
            rasterPreparation,
            cellMetrics,
            row: placement.OriginRow,
            column: placement.OriginColumn,
            widthInCells: widthInCells,
            heightInCells: heightInCells,
            paintedRowOffset: (int)(firstRow - placement.OriginRow),
            paintedRowCount: (int)Math.Max(0, lastRow - firstRow + 1),
            paintedColumnOffset: (int)(firstColumn - placement.OriginColumn),
            paintedColumnCount: (int)Math.Max(0, lastColumn - firstColumn + 1),
            sequence: ++_sixelPlacementSequence,
            createdAt: writtenAt,
            payloadComplete: payloadComplete);

        if (creation.Retained && lastRow >= firstRow && lastColumn >= firstColumn)
        {
            _currentGraphicsImpacts?.Add(new TerminalGraphicsImpact(
                TerminalGraphicsImpactKind.SixelAdded,
                (int)firstColumn,
                (int)firstRow,
                (int)(lastColumn - firstColumn + 1),
                (int)(lastRow - firstRow + 1)));
        }

        for (var y = firstRow; y <= lastRow; y++)
        {
            var columnScale = _screenBuffer.GetRendition(y) == LineRendition.SingleWidth ? 1 : 2;
            var logicalFirst = firstColumn / columnScale;
            var logicalLast = (int)Math.Min(lastColumn / columnScale, LineWidth(y) - 1);
            if (logicalLast < logicalFirst)
                continue;
            if (logicalFirst > 0 && _screenBuffer[y, logicalFirst].Character == "" &&
                DisplayWidth.GetGraphemeWidth(_screenBuffer[y, logicalFirst - 1].Character) > 1)
                SetCell(y, logicalFirst - 1, TerminalCell.Empty, impacts, damageSixel: false);
            if (logicalLast >= logicalFirst && logicalLast + 1 < LineWidth(y) &&
                DisplayWidth.GetGraphemeWidth(_screenBuffer[y, logicalLast].Character) > 1 &&
                _screenBuffer[y, logicalLast + 1].Character == "")
                SetCell(y, logicalLast + 1, TerminalCell.Empty, impacts, damageSixel: false);
            for (var x = logicalFirst; x <= logicalLast; x++)
            {
                var isOrigin = x == placement.OriginColumn / columnScale && y == placement.OriginRow;
                var effectiveAttributes = _cursorProtected
                    ? _currentAttributes | CellAttributes.Protected
                    : _currentAttributes;
                SetCell(y, x, new TerminalCell(
                    columnScale > 1 || isOrigin ? " " : "",
                    _currentForeground, _currentBackground,
                    effectiveAttributes,
                    sequence, writtenAt), impacts, damageSixel: false);
            }
        }

        ApplyPostSixelCursor(placement, widthInCells, heightInCells);
        }
        finally
        {
            _metrics.TerminalSixelProcessingDuration.Record(
                Stopwatch.GetElapsedTime(processingStarted).TotalMilliseconds);
        }
    }

    /// <summary>
    /// Describes where a Sixel placement is anchored and which cells it may paint.
    /// </summary>
    private readonly record struct SixelPlacementGeometry(
        int OriginColumn,
        int OriginRow,
        int ClipLeft,
        int ClipRight,
        int ClipTop,
        int ClipBottom,
        bool Scrolling);

    /// <summary>
    /// Chooses the placement anchor and clipping rectangle, scrolling the active
    /// region first when the graphic would overflow it in Sixel scrolling mode.
    /// </summary>
    private SixelPlacementGeometry ResolveSixelPlacement(
        int widthInCells,
        int heightInCells,
        List<CellImpact>? impacts)
    {
        if (!_sixelScrollingMode)
        {
            // Non-scrolling mode uses the graphics page origin and the full page
            // instead of the text margins, matching DEC display mode. Nothing
            // scrolls and the text cursor is left untouched.
            return new SixelPlacementGeometry(
                OriginColumn: 0,
                OriginRow: 0,
                ClipLeft: 0,
                ClipRight: _width - 1,
                ClipTop: 0,
                ClipBottom: _height - 1,
                Scrolling: false);
        }

        // Scrolling mode starts at the active text position. Margins clip the
        // graphic; they never rewrite the raster.
        var clipLeft = _declrmm ? _marginLeft : 0;
        var clipRight = _declrmm ? _marginRight : _width - 1;

        // A cursor parked outside the scrolling region (only reachable with origin
        // mode off) uses the full page, mirroring how LF treats the same case.
        var insideRegion = _cursorY >= _scrollTop && _cursorY <= _scrollBottom;
        var clipTop = insideRegion ? _scrollTop : 0;
        var clipBottom = insideRegion ? _scrollBottom : _height - 1;

        var originColumn = _cursorX * (_screenBuffer.GetRendition(_cursorY) == LineRendition.SingleWidth ? 1 : 2);
        var originRow = _cursorY;

        // The cursor lands one row below the graphic, so the rows the graphic needs
        // and the row the cursor needs are scrolled in a single step. The arithmetic
        // is widened because a geometry-only frame can declare an extent that
        // saturates the cell count.
        var regionHeight = clipBottom - clipTop + 1;
        var overflow = originRow + (long)heightInCells - clipBottom;
        if (overflow > 0)
        {
            var scrollCount = (int)Math.Min(overflow, regionHeight);
            for (int i = 0; i < scrollCount; i++)
            {
                if (!ScrollUp(impacts))
                {
                    break;
                }
            }

            // A graphic taller than the region keeps its bottom edge on the last
            // region row; the top is clipped rather than corrupted.
            originRow = Math.Max(clipTop, originRow - scrollCount);
        }

        return new SixelPlacementGeometry(
            originColumn,
            originRow,
            clipLeft,
            clipRight,
            clipTop,
            clipBottom,
            Scrolling: true);
    }

    /// <summary>
    /// Applies the final text cursor position after a Sixel sequence completes.
    /// </summary>
    private void ApplyPostSixelCursor(
        SixelPlacementGeometry placement,
        int widthInCells,
        int heightInCells)
    {
        if (!placement.Scrolling)
        {
            // DECSDM display mode leaves the text cursor exactly where it was.
            return;
        }

        // Any pending wrap is consumed by the graphic, exactly like a line feed.
        _pendingWrap = false;

        // Mode 8452 reset (the default) returns the cursor to the column the
        // sequence started in; set leaves it to the right of the graphic. The widened
        // arithmetic keeps a saturating declared extent from wrapping to a negative
        // column or row.
        _cursorX = _sixelCursorToRightMode
            ? (int)Math.Min(placement.OriginColumn + (long)widthInCells, placement.ClipRight)
            : placement.OriginColumn;

        // The cursor lands on the row below the last row the graphic occupies and
        // never escapes the region the graphic was clipped to.
        _cursorY = (int)Math.Clamp(
            placement.OriginRow + (long)heightInCells,
            placement.ClipTop,
            placement.ClipBottom);
        _cursorX /= _screenBuffer.GetRendition(_cursorY) == LineRendition.SingleWidth ? 1 : 2;
        ClampCursorToLine();
    }

    /// <summary>
    /// Tries to parse an OSC (Operating System Command) sequence.
    /// Format: ESC ] command ; params ; payload ST
    /// where ST is either ESC \ or BEL (\x07)
    /// </summary>
    private static bool TryParseOscSequence(string text, int start, out int consumed, out string command, out string parameters, out string payload)
    {
        consumed = 0;
        command = "";
        parameters = "";
        payload = "";

        // Check for OSC start: ESC ] (0x1b 0x5d) or 0x9D
        bool isOscStart = false;
        int dataStart = start;

        if (start + 1 < text.Length && text[start] == '\x1b' && text[start + 1] == ']')
        {
            isOscStart = true;
            dataStart = start + 2;
        }
        else if (text[start] == '\x9d')
        {
            isOscStart = true;
            dataStart = start + 1;
        }

        if (!isOscStart)
            return false;

        // Find the ST (String Terminator): ESC \ (0x1b 0x5c), BEL (\x07), or 0x9C
        int dataEnd = -1;
        int stLength = 0;
        for (int j = dataStart; j < text.Length; j++)
        {
            if (j + 1 < text.Length && text[j] == '\x1b' && text[j + 1] == '\\')
            {
                dataEnd = j;
                stLength = 2; // ESC \
                break;
            }
            else if (text[j] == '\x07')
            {
                dataEnd = j;
                stLength = 1; // BEL
                break;
            }
            else if (text[j] == '\x9c')
            {
                dataEnd = j;
                stLength = 1; // 0x9C
                break;
            }
        }

        if (dataEnd < 0)
            return false; // No terminator found

        consumed = dataEnd + stLength - start;

        // Extract the OSC data (between ESC ] and ST)
        var oscData = text.Substring(dataStart, dataEnd - dataStart);

        // Parse OSC data: command ; params ; payload
        // For OSC 8: 8 ; params ; URI
        var firstSemicolon = oscData.IndexOf(';');
        if (firstSemicolon < 0)
        {
            // No semicolons - entire thing is command
            command = oscData;
            return true;
        }

        command = oscData.Substring(0, firstSemicolon);
        
        var secondSemicolon = oscData.IndexOf(';', firstSemicolon + 1);
        if (secondSemicolon < 0)
        {
            // Only one semicolon - rest is payload
            payload = oscData.Substring(firstSemicolon + 1);
            return true;
        }

        parameters = oscData.Substring(firstSemicolon + 1, secondSemicolon - firstSemicolon - 1);
        payload = oscData.Substring(secondSemicolon + 1);

        return true;
    }

    /// <summary>
    /// Processes an OSC sequence, handling title sequences (0/1/2/22/23), hyperlinks (8),
    /// and shell integration (7/9/133).
    /// </summary>
    /// <remarks>
    /// <para>Supported OSC sequences:</para>
    /// <list type="bullet">
    ///   <item>OSC 0 - Set icon name AND window title</item>
    ///   <item>OSC 1 - Set icon name only</item>
    ///   <item>OSC 2 - Set window title only</item>
    ///   <item>OSC 7 - Report working directory</item>
    ///   <item>OSC 8 - Hyperlinks</item>
    ///   <item>OSC 9;4 - Progress</item>
    ///   <item>OSC 22 - Push current title/icon onto stack, optionally set new values</item>
    ///   <item>OSC 23 - Pop title/icon from stack and restore</item>
    ///   <item>OSC 133 - Shell integration markers and command marks</item>
    /// </list>
    /// <para>
    /// OSC 0/1/2 do NOT affect the title stack - they only modify current values.
    /// The stack is independent: push saves current state, pop restores regardless of
    /// what changes were made with 0/1/2 in between.
    /// </para>
    /// </remarks>
    private void ProcessOscSequence(string command, string parameters, string payload, int sequenceBytes = 0)
    {
        switch (command)
        {
            case "0":
                // OSC 0: Set both icon name and window title
                SetIconName(payload);
                SetWindowTitle(payload);
                break;
                
            case "1":
                // OSC 1: Set icon name only
                SetIconName(payload);
                break;
                
            case "2":
                // OSC 2: Set window title only
                SetWindowTitle(payload);
                break;
                
            case "8":
                // OSC 8: Hyperlinks
                ProcessOsc8Hyperlink(parameters, payload);
                break;

            case "7":
            case "9":
            case "133":
                if (command == "133" && TerminalActivityState.TryParseMarker(parameters, payload,
                        out var phase, out _, out _) && phase == TerminalShellIntegrationPhase.Prompt)
                    ExpireProgramStatus();
                SetActivityState(_activityState.ApplyOsc(command, parameters, payload));
                RecordCommandMarkIfPresent(command, parameters, payload);
                break;

            case "7501":
                ProcessProgramStatus(parameters.Length == 0 ? payload : parameters + ";" + payload, sequenceBytes);
                break;
                
            case "22":
                // OSC 22: Push title onto stack
                // Format: OSC 22 ; Pt ST or OSC 22 ; 0 ST or OSC 22 ; 1 ST or OSC 22 ; 2 ST
                // If Pt is "0", "1", or "2", it indicates which to push (icon, title, or both)
                // For simplicity, we push both (XTerm behavior)
                PushTitleStack(payload);
                break;
                
            case "23":
                // OSC 23: Pop title from stack
                // Format: OSC 23 ; Pt ST
                // Similar to 22, Pt can specify which to pop
                PopTitleStack(payload);
                break;
        }
    }
    
    /// <summary>
    /// Processes OSC 8 hyperlink sequences.
    /// </summary>
    private void ProcessOsc8Hyperlink(string parameters, string payload)
    {
        // Empty payload means end of hyperlink
        if (string.IsNullOrEmpty(payload))
        {
            // Release current hyperlink if any
            if (_currentHyperlink is not null)
            {
                _currentHyperlink.Release();
                _currentHyperlink = null;
            }
        }
        else
        {
            // Start a new hyperlink
            // Release any previous hyperlink first
            if (_currentHyperlink is not null)
            {
                _currentHyperlink.Release();
            }
            
            // Create or get existing hyperlink
            _currentHyperlink = _trackedObjects.GetOrCreateHyperlink(payload, parameters);
        }
    }
    
    /// <summary>
    /// Sets the window title and fires the WindowTitleChanged event if changed.
    /// </summary>
    private void SetWindowTitle(string title)
    {
        title = TerminalTitle.Normalize(title);
        if (_windowTitle != title)
        {
            _windowTitle = title;
            if (!_deferHmp1ReplayCallbacks)
                WindowTitleChanged?.Invoke(title);
        }
    }
    
    /// <summary>
    /// Sets the icon name and fires the IconNameChanged event if changed.
    /// </summary>
    private void SetIconName(string name)
    {
        name = TerminalTitle.Normalize(name);
        if (_iconName != name)
        {
            _iconName = name;
            if (!_deferHmp1ReplayCallbacks)
                IconNameChanged?.Invoke(name);
        }
    }
    
    /// <summary>
    /// Pushes the current title and icon name onto the stack (OSC 22).
    /// </summary>
    /// <param name="payload">The payload from the OSC sequence. Can specify what to push:
    /// "0" = icon name, "1" = window title, "2" or empty = both.
    /// Can also contain a new title to set after pushing.</param>
    private void PushTitleStack(string payload)
    {
        // XTerm behavior: push current state, then optionally set new values
        // The payload can be:
        // - Empty: push both
        // - "0": push icon name only (but we still push both for simplicity)
        // - "1": push title only (but we still push both for simplicity)  
        // - "2": push both (explicit)
        // - A string: push both, then set title to this string
        
        // Always push current state
        _titleStack.Push((_windowTitle, _iconName));
        
        // If payload is not empty and not just a mode specifier, treat it as a new title
        if (!string.IsNullOrEmpty(payload) && payload != "0" && payload != "1" && payload != "2")
        {
            // Set new title (some terminals support OSC 22 ; text ST to push and set)
            SetWindowTitle(payload);
            SetIconName(payload);
        }
    }
    
    /// <summary>
    /// Pops the title and icon name from the stack (OSC 23).
    /// </summary>
    /// <param name="payload">The payload from the OSC sequence. Can specify what to pop:
    /// "0" = icon name, "1" = window title, "2" or empty = both.</param>
    private void PopTitleStack(string payload)
    {
        if (_titleStack.Count == 0)
        {
            // Nothing to pop - some terminals reset to default, we just ignore
            return;
        }
        
        var (savedTitle, savedIconName) = _titleStack.Pop();
        
        // Restore based on payload (for simplicity, we always restore both)
        // payload "0" = restore icon only, "1" = restore title only, "2" or empty = both
        SetWindowTitle(savedTitle);
        SetIconName(savedIconName);
    }

    // === Static Input Parsing Helpers ===

    private static bool TryParseDA1Response(string message, int start, out int consumed)
    {
        consumed = 0;
        
        if (start + 3 < message.Length && 
            message[start] == '\x1b' && 
            message[start + 1] == '[' && 
            message[start + 2] == '?')
        {
            for (var j = start + 3; j < message.Length; j++)
            {
                if (message[j] == 'c')
                {
                    // DA1 response format: ESC [ ? {params} c
                    // We consume it but capabilities are now provided via TerminalCapabilities
                    // rather than runtime detection
                    consumed = j - start + 1;
                    return true;
                }
            }
        }
        
        return false;
    }

    private static Hex1bKeyEvent? ParseKeyInput(char c)
    {
        return c switch
        {
            '\0' => new Hex1bKeyEvent(Hex1bKey.Spacebar, c, Hex1bModifiers.Control), // Ctrl+Space sends NUL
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
            >= '\x01' and <= '\x1a' => new Hex1bKeyEvent(
                KeyMapper.ToHex1bKey((ConsoleKey)((int)ConsoleKey.A + (c - '\x01'))), c, Hex1bModifiers.Control),
            '+' or '=' => new Hex1bKeyEvent(Hex1bKey.OemPlus, c, Hex1bModifiers.None),
            '-' => new Hex1bKeyEvent(Hex1bKey.OemMinus, c, Hex1bModifiers.None),
            ',' => new Hex1bKeyEvent(Hex1bKey.OemComma, c, Hex1bModifiers.None),
            '.' => new Hex1bKeyEvent(Hex1bKey.OemPeriod, c, Hex1bModifiers.None),
            '/' or '?' => new Hex1bKeyEvent(Hex1bKey.OemQuestion, c, Hex1bModifiers.None),
            _ when !char.IsControl(c) => new Hex1bKeyEvent(Hex1bKey.None, c, Hex1bModifiers.None),
            _ => null
        };
    }

    /// <summary>
    /// Parses an Alt+key combination (ESC followed by a character).
    /// Returns null if the character cannot be an Alt+key combination.
    /// </summary>
    private static Hex1bKeyEvent? ParseAltKeyInput(char c)
    {
        // Alt+letter (lowercase: Alt+F sends ESC f)
        if (c >= 'a' && c <= 'z')
        {
            return new Hex1bKeyEvent(
                KeyMapper.ToHex1bKey((ConsoleKey)((int)ConsoleKey.A + (c - 'a'))), c, Hex1bModifiers.Alt);
        }
        
        // Alt+letter (uppercase: Alt+Shift+F sends ESC F)
        if (c >= 'A' && c <= 'Z')
        {
            return new Hex1bKeyEvent(
                KeyMapper.ToHex1bKey((ConsoleKey)((int)ConsoleKey.A + (c - 'A'))), c, Hex1bModifiers.Alt | Hex1bModifiers.Shift);
        }
        
        // Alt+number (Alt+1 sends ESC 1)
        if (c >= '0' && c <= '9')
        {
            return new Hex1bKeyEvent(
                KeyMapper.ToHex1bKey((ConsoleKey)((int)ConsoleKey.D0 + (c - '0'))), c, Hex1bModifiers.Alt);
        }
        
        // Unknown - don't treat as Alt+key
        return null;
    }

    private static (Hex1bKeyEvent? Event, int Consumed) ParseCsiSequence(string message, int start)
    {
        if (start + 2 >= message.Length)
            return (null, 1);

        var i = start + 2;
        var param1 = 0;
        var param2 = 0;
        var hasParam2 = false;

        while (i < message.Length && char.IsDigit(message[i]))
        {
            param1 = param1 * 10 + (message[i] - '0');
            i++;
        }

        if (i < message.Length && message[i] == ';')
        {
            i++;
            while (i < message.Length && char.IsDigit(message[i]))
            {
                param2 = param2 * 10 + (message[i] - '0');
                hasParam2 = true;
                i++;
            }
        }

        if (i >= message.Length)
            return (null, i - start);

        var finalChar = message[i];
        i++;

        var modifiers = Hex1bModifiers.None;
        if (hasParam2 && param2 >= 2)
        {
            var modifierBits = param2 - 1;
            if ((modifierBits & 1) != 0) modifiers |= Hex1bModifiers.Shift;
            if ((modifierBits & 2) != 0) modifiers |= Hex1bModifiers.Alt;
            if ((modifierBits & 4) != 0) modifiers |= Hex1bModifiers.Control;
        }

        var key = finalChar switch
        {
            'A' => Hex1bKey.UpArrow,
            'B' => Hex1bKey.DownArrow,
            'C' => Hex1bKey.RightArrow,
            'D' => Hex1bKey.LeftArrow,
            'H' => Hex1bKey.Home,
            'F' => Hex1bKey.End,
            'Z' => Hex1bKey.Tab,
            '~' => ParseTildeSequence(param1),
            'u' => ParseFixtermKeycode(param1), // CSI u (fixterm/Kitty protocol)
            _ => Hex1bKey.None
        };

        if (key == Hex1bKey.None)
            return (null, i - start);

        if (finalChar == 'Z')
            modifiers |= Hex1bModifiers.Shift;

        return (new Hex1bKeyEvent(key, '\0', modifiers), i - start);
    }

    private static Hex1bKey ParseTildeSequence(int param)
    {
        return param switch
        {
            1 => Hex1bKey.Home,
            2 => Hex1bKey.Insert,
            3 => Hex1bKey.Delete,
            4 => Hex1bKey.End,
            5 => Hex1bKey.PageUp,
            6 => Hex1bKey.PageDown,
            _ => Hex1bKey.None
        };
    }

    /// <summary>
    /// Maps a CSI u (fixterm/Kitty protocol) Unicode codepoint to a Hex1bKey.
    /// Format: ESC [ codepoint ; modifiers u
    /// </summary>
    private static Hex1bKey ParseFixtermKeycode(int codepoint)
    {
        return codepoint switch
        {
            9 => Hex1bKey.Tab,
            13 => Hex1bKey.Enter,
            27 => Hex1bKey.Escape,
            32 => Hex1bKey.Spacebar,
            127 => Hex1bKey.Backspace,
            >= 'a' and <= 'z' => KeyMapper.ToHex1bKey((ConsoleKey)((int)ConsoleKey.A + (codepoint - 'a'))),
            >= 'A' and <= 'Z' => KeyMapper.ToHex1bKey((ConsoleKey)((int)ConsoleKey.A + (codepoint - 'A'))),
            >= '0' and <= '9' => KeyMapper.ToHex1bKey((ConsoleKey)((int)ConsoleKey.D0 + (codepoint - '0'))),
            _ => Hex1bKey.None
        };
    }

    private static (Hex1bKeyEvent? Event, int Consumed) ParseSS3Sequence(string message, int start)
    {
        if (start + 2 >= message.Length)
            return (null, 1);

        var finalChar = message[start + 2];

        var key = finalChar switch
        {
            'A' => Hex1bKey.UpArrow,
            'B' => Hex1bKey.DownArrow,
            'C' => Hex1bKey.RightArrow,
            'D' => Hex1bKey.LeftArrow,
            'H' => Hex1bKey.Home,
            'F' => Hex1bKey.End,
            'P' => Hex1bKey.F1,
            'Q' => Hex1bKey.F2,
            'R' => Hex1bKey.F3,
            'S' => Hex1bKey.F4,
            _ => Hex1bKey.None
        };

        if (key == Hex1bKey.None)
            return (null, 3);

        return (new Hex1bKeyEvent(key, '\0', Hex1bModifiers.None), 3);
    }

    private static (Hex1bMouseEvent? Event, int Consumed) ParseSgrMouseSequence(string message, int start)
    {
        if (start + 8 >= message.Length)
            return (null, 3);

        var i = start + 3;

        var terminatorIdx = -1;
        for (var j = i; j < message.Length; j++)
        {
            if (message[j] == 'M' || message[j] == 'm')
            {
                terminatorIdx = j;
                break;
            }
            if (!char.IsDigit(message[j]) && message[j] != ';')
            {
                return (null, 3);
            }
        }

        if (terminatorIdx < 0)
            return (null, 3);

        var sgrPart = message.Substring(i, terminatorIdx - i + 1);
        if (MouseParser.TryParseSgr(sgrPart, out var mouseEvent))
        {
            return (mouseEvent, terminatorIdx - start + 1);
        }

        return (null, 3);
    }

    private static ConsoleKey CharToConsoleKey(char c)
    {
        return char.ToUpperInvariant(c) switch
        {
            >= 'A' and <= 'Z' => (ConsoleKey)(c - 'a' + (int)ConsoleKey.A),
            >= '0' and <= '9' => (ConsoleKey)(c - '0' + (int)ConsoleKey.D0),
            ' ' => ConsoleKey.Spacebar,
            '\t' => ConsoleKey.Tab,
            '\n' or '\r' => ConsoleKey.Enter,
            _ => ConsoleKey.NoName
        };
    }

    private static Hex1bColor StandardColorFromCode(int code) => code switch
    {
        0 => Hex1bColor.FromStandard(0, 0, 0, 0),
        1 => Hex1bColor.FromStandard(1, 128, 0, 0),
        2 => Hex1bColor.FromStandard(2, 0, 128, 0),
        3 => Hex1bColor.FromStandard(3, 128, 128, 0),
        4 => Hex1bColor.FromStandard(4, 0, 0, 128),
        5 => Hex1bColor.FromStandard(5, 128, 0, 128),
        6 => Hex1bColor.FromStandard(6, 0, 128, 128),
        7 => Hex1bColor.FromStandard(7, 192, 192, 192),
        _ => Hex1bColor.FromRgb(128, 128, 128)
    };

    private static Hex1bColor BrightColorFromCode(int code) => code switch
    {
        0 => Hex1bColor.FromBright(0, 128, 128, 128),
        1 => Hex1bColor.FromBright(1, 255, 0, 0),
        2 => Hex1bColor.FromBright(2, 0, 255, 0),
        3 => Hex1bColor.FromBright(3, 255, 255, 0),
        4 => Hex1bColor.FromBright(4, 0, 0, 255),
        5 => Hex1bColor.FromBright(5, 255, 0, 255),
        6 => Hex1bColor.FromBright(6, 0, 255, 255),
        7 => Hex1bColor.FromBright(7, 255, 255, 255),
        _ => Hex1bColor.FromRgb(192, 192, 192)
    };

    private static Hex1bColor Color256FromIndex(int index)
    {
        if (index < 16)
        {
            return index < 8 ? StandardColorFromCode(index) : BrightColorFromCode(index - 8);
        }
        else if (index < 232)
        {
            var i = index - 16;
            var r = i / 36;
            var g = (i / 6) % 6;
            var b = i % 6;
            r = r == 0 ? 0 : 55 + r * 40;
            g = g == 0 ? 0 : 55 + g * 40;
            b = b == 0 ? 0 : 55 + b * 40;
            return Hex1bColor.FromIndexed((byte)index, (byte)r, (byte)g, (byte)b);
        }
        else
        {
            var gray = (index - 232) * 10 + 8;
            return Hex1bColor.FromIndexed((byte)index, (byte)gray, (byte)gray, (byte)gray);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (!TryBeginDisposalAndResetScreenOwnedState(out var exitAlternateScreen))
            return;

        StopPresentationInputAsync().GetAwaiter().GetResult();

        // Complete any active paste context
        if (_activePasteContext != null)
        {
            _activePasteContext.Complete();
            _activePasteContext = null;
            _inBracketedPaste = false;
        }

        // Notify filters of session end (fire-and-forget from sync Dispose)
        var elapsed = _timeProvider.GetUtcNow() - _sessionStart;
        _ = NotifyWorkloadFiltersSessionEndAsync(elapsed);
        _ = NotifyPresentationFiltersSessionEndAsync(elapsed);

        // Each step runs even when an earlier one failed (for example, a broken pipe makes
        // every write throw), so raw mode and resources are still released.
        var failures = new List<Exception>();
        void Step(Action action)
        {
            try { action(); }
            catch (Exception ex) { failures.Add(ex); }
        }

        if (_presentation is { } presentation)
        {
            Step(() => CompleteAppKeyboardPresentationAsync().AsTask().GetAwaiter().GetResult());
            Step(() => CompleteHmp1KeyboardPresentationAsync().AsTask().GetAwaiter().GetResult());
            // Write mouse disable sequences and screen restore DIRECTLY to presentation
            // This ensures they're written before raw mode is exited, avoiding race conditions
            var exitSequences = Input.MouseParser.DisableMouseTracking +
                "\x1b[?2004l" + // Disable bracketed paste mode
                "\x1b[?25h" +   // Show cursor
                (exitAlternateScreen || _appHostEnteredAlternateScreen ? "\x1b[?1049l" : "");
            Step(() => presentation.WriteOutputAsync(System.Text.Encoding.UTF8.GetBytes(exitSequences), default).AsTask().GetAwaiter().GetResult());
            Step(() => presentation.FlushAsync().AsTask().GetAwaiter().GetResult());
            Step(() => presentation.ExitRawModeAsync().AsTask().GetAwaiter().GetResult());
            presentation.Resized -= OnPresentationResized;
            Step(() => presentation.DisposeAsync().AsTask().GetAwaiter().GetResult());
        }

        Step(() => _workload.DisposeAsync().AsTask().GetAwaiter().GetResult());
        Step(() => _escapeFlushTimer?.Dispose());
        Step(() => _kgpAnimationTimer?.Dispose());
        Step(_disposeCts.Dispose);
        ThrowCleanupFailures(failures);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (!TryBeginDisposalAndResetScreenOwnedState(out var exitAlternateScreen))
            return;

        await StopPresentationInputAsync();

        // Complete any active paste context
        if (_activePasteContext != null)
        {
            _activePasteContext.Complete();
            _activePasteContext = null;
            _inBracketedPaste = false;
        }

        // Notify filters of session end
        var elapsed = _timeProvider.GetUtcNow() - _sessionStart;
        await NotifyWorkloadFiltersSessionEndAsync(elapsed);
        await NotifyPresentationFiltersSessionEndAsync(elapsed);

        // Each step runs even when an earlier one failed (for example, a broken pipe makes
        // every write throw), so raw mode and resources are still released.
        var failures = new List<Exception>();
        async ValueTask StepAsync(Func<ValueTask> action)
        {
            try { await action(); }
            catch (Exception ex) { failures.Add(ex); }
        }

        if (_presentation is { } presentation)
        {
            await StepAsync(CompleteAppKeyboardPresentationAsync);
            await StepAsync(CompleteHmp1KeyboardPresentationAsync);
            // Write mouse disable sequences and screen restore DIRECTLY to presentation
            // This ensures they're written before raw mode is exited, avoiding race conditions
            // where mouse events could leak to the shell after app exit
            var exitSequences = Input.MouseParser.DisableMouseTracking +
                "\x1b[?2004l" + // Disable bracketed paste mode
                "\x1b[0m" +     // Reset text attributes (prevents inverted text from leaking)
                "\x1b[?25h" +   // Show cursor
                (exitAlternateScreen || _appHostEnteredAlternateScreen ? "\x1b[?1049l" : "");
            await StepAsync(() => presentation.WriteOutputAsync(System.Text.Encoding.UTF8.GetBytes(exitSequences), default));
            await StepAsync(() => presentation.FlushAsync());
            // Exit raw mode before disposing
            await StepAsync(() => presentation.ExitRawModeAsync());
            presentation.Resized -= OnPresentationResized;
            await StepAsync(presentation.DisposeAsync);
        }

        await StepAsync(_workload.DisposeAsync);
        await StepAsync(() => { _escapeFlushTimer?.Dispose(); return ValueTask.CompletedTask; });
        await StepAsync(() => { _kgpAnimationTimer?.Dispose(); return ValueTask.CompletedTask; });
        await StepAsync(() => { _disposeCts.Dispose(); return ValueTask.CompletedTask; });
        ThrowCleanupFailures(failures);
    }

    private bool TryBeginDisposalAndResetScreenOwnedState(out bool exitAlternateScreen)
    {
        lock (_bufferLock)
        {
            // DECRST 1049 restores the host cursor even when already in the
            // normal buffer; only emit it for an outstanding alternate screen.
            exitAlternateScreen = _inAlternateScreen;
            if (_disposed)
                return false;

            _disposed = true;
            EndCapturesUnsafe();
            SetSynchronizedOutputMode(false);
            _synchronizedOutputTimer?.Dispose();
            if (!RestoreMainScreenBuffer())
                ReleaseSavedMainScreenBuffer();
            // History must release its owners before the per-screen image stores reset.
            _scrollbackBuffer?.Clear();
            _kgpGraphicsState.Reset();
            _sixelGraphicsState.Reset();
            _inAlternateScreen = false;
            return true;
        }
    }

    // === Filter Notification Helpers ===

    private TimeSpan GetElapsed() => _timeProvider.GetUtcNow() - _sessionStart;

    private async ValueTask NotifyWorkloadFiltersSessionStartAsync(CancellationToken ct = default)
    {
        foreach (var filter in _workloadFilters)
        {
            ct.ThrowIfCancellationRequested();
            await filter.OnSessionStartAsync(_width, _height, _sessionStart, ct);
        }
    }

    private async ValueTask NotifyWorkloadFiltersSessionEndAsync(TimeSpan elapsed, CancellationToken ct = default)
    {
        foreach (var filter in _workloadFilters)
        {
            ct.ThrowIfCancellationRequested();
            await filter.OnSessionEndAsync(elapsed, ct);
        }
    }

    private async ValueTask NotifyWorkloadFiltersOutputAsync(IReadOnlyList<AnsiToken> tokens, CancellationToken ct = default)
    {
        if (_workloadFilters.Count == 0) return;
        var elapsed = GetElapsed();
        foreach (var filter in _workloadFilters)
        {
            ct.ThrowIfCancellationRequested();
            await filter.OnOutputAsync(tokens, elapsed, ct);
        }
    }

    private async ValueTask NotifyWorkloadFiltersFrameCompleteAsync(CancellationToken ct = default)
    {
        if (_workloadFilters.Count == 0) return;
        var elapsed = GetElapsed();
        foreach (var filter in _workloadFilters)
        {
            ct.ThrowIfCancellationRequested();
            await filter.OnFrameCompleteAsync(elapsed, ct);
        }
    }

    private async ValueTask NotifyWorkloadFiltersInputAsync(IReadOnlyList<AnsiToken> tokens, CancellationToken ct = default)
    {
        if (_workloadFilters.Count == 0) return;
        var elapsed = GetElapsed();
        foreach (var filter in _workloadFilters)
        {
            ct.ThrowIfCancellationRequested();
            await filter.OnInputAsync(tokens, elapsed, ct);
        }
    }

    private async ValueTask NotifyWorkloadFiltersResizeAsync(int width, int height, CancellationToken ct = default)
    {
        if (_workloadFilters.Count == 0) return;
        var elapsed = GetElapsed();
        foreach (var filter in _workloadFilters)
        {
            ct.ThrowIfCancellationRequested();
            await filter.OnResizeAsync(width, height, elapsed, ct);
        }
    }

    private async ValueTask NotifyPresentationFiltersSessionStartAsync(CancellationToken ct = default)
    {
        foreach (var filter in _presentationFilters)
        {
            ct.ThrowIfCancellationRequested();
            await filter.OnSessionStartAsync(_width, _height, _sessionStart, ct);
        }
    }

    private async ValueTask NotifyPresentationFiltersSessionEndAsync(TimeSpan elapsed, CancellationToken ct = default)
    {
        foreach (var filter in _presentationFilters)
        {
            ct.ThrowIfCancellationRequested();
            await filter.OnSessionEndAsync(elapsed, ct);
        }
    }

    private async ValueTask<IReadOnlyList<AnsiToken>> NotifyPresentationFiltersOutputAsync(IReadOnlyList<AppliedToken> appliedTokens, CancellationToken ct = default)
    {
        if (_presentationFilters.Count == 0)
        {
            return appliedTokens.Select(at => at.Token).ToList();
        }
        var elapsed = GetElapsed();
        var currentAppliedTokens = appliedTokens;
        IReadOnlyList<AnsiToken> resultTokens = appliedTokens.Select(at => at.Token).ToList();
        foreach (var filter in _presentationFilters)
        {
            ct.ThrowIfCancellationRequested();
            resultTokens = await filter.OnOutputAsync(currentAppliedTokens, elapsed, ct);
            // For subsequent filters, wrap the result tokens as AppliedTokens with no cell impacts
            // (since they may have been transformed by the previous filter)
            currentAppliedTokens = resultTokens.Select(t => AppliedToken.WithNoCellImpacts(t, 0, 0, 0, 0)).ToList();
        }
        return resultTokens;
    }

    private async ValueTask NotifyPresentationFiltersInputAsync(IReadOnlyList<AnsiToken> tokens, CancellationToken ct = default)
    {
        if (_presentationFilters.Count == 0) return;
        var elapsed = GetElapsed();
        foreach (var filter in _presentationFilters)
        {
            ct.ThrowIfCancellationRequested();
            await filter.OnInputAsync(tokens, elapsed, ct);
        }
    }

    private async ValueTask NotifyPresentationFiltersResizeAsync(int width, int height, CancellationToken ct = default)
    {
        if (_presentationFilters.Count == 0) return;
        var elapsed = GetElapsed();
        foreach (var filter in _presentationFilters)
        {
            ct.ThrowIfCancellationRequested();
            await filter.OnResizeAsync(width, height, elapsed, ct);
        }
    }
    
    /// <summary>
    /// Extracts any incomplete escape sequence from the end of the text.
    /// Returns (completeText, incompleteSequence) where incompleteSequence
    /// should be prepended to the next chunk of data.
    /// </summary>
    private static (string completeText, string incompleteSequence) ExtractIncompleteEscapeSequence(
        string text,
        bool recognizeC1Dcs = true)
    {
        if (string.IsNullOrEmpty(text))
            return (text, "");

        var incompleteStart = FindTrailingIncompleteEscapeSequenceStart(text, recognizeC1Dcs);
        return incompleteStart < 0
            ? (text, "")
            : (text[..incompleteStart], text[incompleteStart..]);
    }

    private static int FindTrailingIncompleteEscapeSequenceStart(
        string text,
        bool recognizeC1Dcs)
    {
        for (int i = 0; i < text.Length; i++)
        {
            if (!IsEscapeSequenceIntroducer(text[i], recognizeC1Dcs))
            {
                continue;
            }

            if (TryFindEscapeSequenceEnd(text, i, out var endExclusive))
            {
                i = endExclusive - 1;
                continue;
            }

            return i;
        }

        return -1;
    }

    private static bool IsEscapeSequenceIntroducer(char c, bool recognizeC1Dcs)
        => c is '\x1b' or '\x9d' or '\x9f' || recognizeC1Dcs && c == '\x90';

    internal static bool TryFindEscapeSequenceEnd(string text, int start, out int endExclusive)
    {
        endExclusive = start + 1;

        return text[start] switch
        {
            '\x90' => TryFindStringTerminator(text, start + 1, allowBellTerminator: false, out endExclusive),
            '\x9d' => TryFindStringTerminator(text, start + 1, allowBellTerminator: true, out endExclusive),
            '\x9f' => TryFindStringTerminator(text, start + 1, allowBellTerminator: false, out endExclusive),
            '\x1b' => TryFindEscapeSequenceEndAfterEsc(text, start, out endExclusive),
            _ => true
        };
    }

    private static bool TryFindEscapeSequenceEndAfterEsc(string text, int start, out int endExclusive)
    {
        endExclusive = start + 1;

        if (start + 1 >= text.Length)
            return false;

        var second = text[start + 1];
        switch (second)
        {
            case '[':
                return TryFindCsiTerminator(text, start + 2, out endExclusive);

            case ']':
                return TryFindStringTerminator(text, start + 2, allowBellTerminator: true, out endExclusive);

            case 'P':
            case '_':
                return TryFindStringTerminator(text, start + 2, allowBellTerminator: false, out endExclusive);

            case 'O':
            case 'N':
            case '(':
            case ')':
            case '*':
            case '+':
            case '#':
                if (start + 2 >= text.Length)
                    return false;

                endExclusive = start + 3;
                return true;

            default:
                endExclusive = start + 2;
                return true;
        }
    }

    private static bool TryFindCsiTerminator(string text, int start, out int endExclusive)
    {
        for (int i = start; i < text.Length; i++)
        {
            var c = text[i];
            if (c >= '@' && c <= '~')
            {
                endExclusive = i + 1;
                return true;
            }
        }

        endExclusive = text.Length;
        return false;
    }

    private static bool TryFindStringTerminator(string text, int start, bool allowBellTerminator, out int endExclusive)
    {
        for (int i = start; i < text.Length; i++)
        {
            if (allowBellTerminator && text[i] == '\x07')
            {
                endExclusive = i + 1;
                return true;
            }

            if (text[i] == '\x9c')
            {
                endExclusive = i + 1;
                return true;
            }

            if (text[i] == '\x1b')
            {
                if (i + 1 >= text.Length)
                {
                    endExclusive = i;
                    return false;
                }

                if (text[i + 1] == '\\')
                {
                    endExclusive = i + 2;
                    return true;
                }
            }
        }

        endExclusive = text.Length;
        return false;
    }

    // ---- KGP (Kitty Graphics Protocol) ----

    private KgpImageStore ActiveKgpImageStore => _kgpGraphicsState.ActiveImageStore;

    /// <summary>
    /// Gets the KGP image store for testing and inspection.
    /// </summary>
    internal KgpImageStore KgpImageStore => _kgpGraphicsState.ActiveImageStore;

    /// <summary>
    /// Gets the active KGP placements for testing and inspection.
    /// </summary>
    internal IReadOnlyList<KgpPlacement> KgpPlacements
    {
        get
        {
            lock (_bufferLock)
            {
                _kgpGraphicsState.ReconcileActiveImageReferences();
                if (_kgpGraphicsState.ActiveVirtualPlacementCount == 0 &&
                    _kgpGraphicsState.ActivePlacements.All(
                        placement => !placement.IsRelative) &&
                    (_inAlternateScreen ||
                     _scrollbackBuffer is null ||
                     _kgpGraphicsState.MainHistoryPlacementCount == 0))
                {
                    return _kgpGraphicsState.ActivePlacements.ToList();
                }

                var historyRows = _inAlternateScreen || _scrollbackBuffer is null
                    ? []
                    : _scrollbackBuffer.GetEntries(_scrollbackBuffer.Count);
                return _kgpGraphicsState.CaptureActiveSnapshot(
                    historyRows,
                    selectedHistoryCount: 0,
                    _screenBuffer.Cells,
                    _width,
                    _height,
                    Capabilities.CellPixelWidth,
                    Capabilities.CellPixelHeight, lineRenditions: _screenBuffer.Renditions).Placements;
            }
        }
    }

    internal int KgpHistoryPlacementCount
    {
        get
        {
            lock (_bufferLock)
                return _kgpGraphicsState.MainHistoryPlacementCount;
        }
    }

    internal int GetKgpHistoryReferenceCount(uint imageId)
    {
        lock (_bufferLock)
            return _kgpGraphicsState.ActiveHistoryReferenceCount(imageId);
    }

    internal int KgpVirtualPlacementCount
    {
        get
        {
            lock (_bufferLock)
                return _kgpGraphicsState.ActiveVirtualPlacementCount;
        }
    }

    internal int GetKgpVirtualReferenceCount(uint imageId)
    {
        lock (_bufferLock)
            return _kgpGraphicsState.ActiveVirtualReferenceCount(imageId);
    }

    internal void ValidateKgpDeletionInvariants()
    {
        lock (_bufferLock)
            _kgpGraphicsState.ValidateActiveDeletionInvariants();
    }

    private const int KgpMaximumEncodedChunkLength = 4096;

    private static readonly KgpControlKeySet KgpImageContinuationControls =
        KgpControlKeySet.From('m').Add('q');

    private static readonly KgpControlKeySet KgpFrameContinuationControls =
        KgpImageContinuationControls.Add('a');

    /// <summary>
    /// Processes a KGP (Kitty Graphics Protocol) command.
    /// </summary>
    private void ProcessKgpCommand(KgpToken token)
    {
        if (_disposed || !Capabilities.SupportsKgp)
            return;

        if (!KgpCommandParser.TryParse(token.ControlData, out var command, out var failure))
        {
            var pending = ActiveKgpImageStore.GetPendingTransmission();
            if (pending is null)
            {
                ProcessKgpParseFailure(failure, token.ControlData);
                return;
            }

            if (failure.Action == KgpAction.Delete)
            {
                _kgpGraphicsState.AbortActivePendingUpload();
                ProcessKgpParseFailure(failure, token.ControlData);
                return;
            }

            ActiveKgpImageStore.AbortChunkedTransfer();
            var failureQuiet = failure.Quiet == KgpParsedCommand.QuietMode.Normal
                ? pending.Value.Quiet
                : failure.Quiet;
            SendKgpUploadResponse(
                pending.Value.Command,
                pending.Value.Transmission,
                storedImage: null,
                $"EINVAL:{failure.FormatReason(token.ControlData.AsSpan())}",
                failureQuiet);
            return;
        }

        if (ActiveKgpImageStore.GetPendingTransmission() is { } pendingTransmission)
        {
            if (command is KgpParsedCommand.Delete delete)
            {
                ProcessKgpDelete(delete);
                return;
            }

            ProcessKgpContinuation(command, token.Payload, pendingTransmission);
            return;
        }

        if (IsOrphanKgpContinuation(command) &&
            command.TryGetTransmission(out var orphanTransmission))
        {
            SendKgpUploadResponse(
                command,
                orphanTransmission,
                storedImage: null,
                "EILSEQ:No active chunked upload",
                command.Quiet);
            return;
        }

        switch (command)
        {
            case KgpParsedCommand.Transmit:
            case KgpParsedCommand.TransmitAndDisplay:
                ProcessKgpTransmission(command, token.Payload);
                break;
            case KgpParsedCommand.Query query:
                ProcessKgpQuery(query.Transmission, query.Quiet, token.Payload);
                break;
            case KgpParsedCommand.Put put:
                ProcessKgpPut(put.Display, put.Quiet);
                break;
            case KgpParsedCommand.Delete delete:
                ProcessKgpDelete(delete);
                break;
            case KgpParsedCommand.AnimationFrame animationFrame:
                ProcessKgpAnimationFrame(animationFrame, token.Payload);
                break;
            case KgpParsedCommand.AnimationControl animationControl:
                ProcessKgpAnimationControl(animationControl);
                break;
            case KgpParsedCommand.Compose:
                break;
        }
    }

    private static bool IsOrphanKgpContinuation(
        KgpParsedCommand command)
    {
        if (!command.ControlKeys.Contains('m'))
            return false;

        return command switch
        {
            KgpParsedCommand.Transmit transmit
                => transmit.ControlKeys.IsSubsetOf(KgpImageContinuationControls),
            KgpParsedCommand.AnimationFrame animationFrame
                => animationFrame.ControlKeys.Contains('a') &&
                   animationFrame.ControlKeys.IsSubsetOf(KgpFrameContinuationControls),
            _ => false,
        };
    }

    private void ProcessKgpParseFailure(
        KgpCommandParser.Failure failure,
        string controlData)
    {
        if (failure.Action == KgpAction.Delete &&
            failure.Code != KgpCommandParser.ErrorCode.ConflictingImageIdentity)
        {
            return;
        }

        var reason = failure.FormatReason(controlData.AsSpan());
        SendKgpResponse(
            failure.ImageId,
            failure.ImageNumber,
            $"EINVAL:{reason}",
            (int)failure.Quiet);
    }

    private void ProcessKgpContinuation(
        KgpParsedCommand command,
        string base64Payload,
        KgpImageStore.PendingTransmission pending)
    {
        var effectiveQuiet = GetKgpContinuationQuiet(command, pending.Quiet);
        if (!IsValidKgpContinuation(command, pending.Command) ||
            !command.TryGetTransmission(out var transmission))
        {
            FailPendingKgpUpload(
                pending,
                "EINVAL:Invalid chunk continuation controls",
                effectiveQuiet);
            return;
        }

        var maximumEncodedLength = pending.Transmission.Compression == KgpParsedCommand.CompressionMode.Zlib
            ? Math.Min(KgpMaximumEncodedChunkLength,
                GetMaximumKgpEncodedPayloadLength(ActiveKgpImageStore.RemainingPendingUploadBytes))
            : KgpMaximumEncodedChunkLength;
        if (!TryDecodeKgpPayload(
                base64Payload,
                transmission.MoreData,
                maximumEncodedLength,
                out var decodedData,
                out var payloadError))
        {
            FailPendingKgpUpload(
                pending,
                FormatKgpPayloadError(payloadError, maximumEncodedLength),
                effectiveQuiet);
            return;
        }

        var result = ActiveKgpImageStore.ProcessChunk(
            command,
            decodedData,
            ActiveKgpImageStore.MaximumPendingUploadBytes);
        switch (result.Status)
        {
            case KgpImageStore.ChunkStatus.Incomplete:
                return;
            case KgpImageStore.ChunkStatus.TooLarge:
                var dataKind =
                    (result.InitialCommand ?? pending.Command) is
                        KgpParsedCommand.AnimationFrame
                            ? "frame"
                            : "image";
                SendKgpUploadResponse(
                    result.InitialCommand ?? pending.Command,
                    result.Transmission,
                    storedImage: null,
                    $"EFBIG:Too much {dataKind} data: {result.AttemptedLength} > {result.MaximumLength}",
                    result.Quiet);
                return;
            case KgpImageStore.ChunkStatus.Complete:
                if (result.InitialCommand is null)
                {
                    throw new InvalidOperationException(
                        "A terminal KGP upload completed without its initial command.");
                }

                CompleteKgpUpload(
                    result.InitialCommand,
                    result.Quiet,
                    result.Data!);
                return;
            default:
                throw new InvalidOperationException(
                    $"Unsupported KGP chunk status: {result.Status}.");
        }
    }

    private static bool IsValidKgpContinuation(
        KgpParsedCommand command,
        KgpParsedCommand initialCommand)
    {
        if (!command.ControlKeys.Contains('m'))
            return false;

        // Kitty tolerates repeated metadata: the pending upload owns all metadata
        // except m/q. An omitted action also continues a pending animation frame.
        return initialCommand switch
        {
            KgpParsedCommand.Transmit or KgpParsedCommand.TransmitAndDisplay
                => command is KgpParsedCommand.Transmit or KgpParsedCommand.TransmitAndDisplay,
            KgpParsedCommand.AnimationFrame
                => command is KgpParsedCommand.AnimationFrame ||
                   command is KgpParsedCommand.Transmit && !command.ControlKeys.Contains('a'),
            _ => false,
        };
    }

    private static KgpParsedCommand.QuietMode GetKgpContinuationQuiet(
        KgpParsedCommand command,
        KgpParsedCommand.QuietMode inheritedQuiet)
        => command.ControlKeys.Contains('q') &&
           command.Quiet != KgpParsedCommand.QuietMode.Normal
            ? command.Quiet
            : inheritedQuiet;

    private void FailPendingKgpUpload(
        KgpImageStore.PendingTransmission pending,
        string message,
        KgpParsedCommand.QuietMode quiet)
    {
        ActiveKgpImageStore.AbortChunkedTransfer();
        SendKgpUploadResponse(
            pending.Command,
            pending.Transmission,
            storedImage: null,
            message,
            quiet);
    }

    private void ProcessKgpAnimationFrame(
        KgpParsedCommand.AnimationFrame command,
        string base64Payload)
    {
        var info = ActiveKgpImageStore.GetAnimationFrameInfo(command);
        if (info.Status != KgpImageStore.AnimationFrameStatus.Success)
        {
            SendKgpFrameResponse(
                command,
                info,
                storedImage: null,
                FormatKgpAnimationFrameError(info, actualDataLength: null),
                command.Quiet);
            return;
        }

        var maximumEncodedLength = command.Transmission.MoreData
            ? KgpMaximumEncodedChunkLength
            : GetMaximumKgpEncodedPayloadLength();
        if (command.Transmission.Compression == KgpParsedCommand.CompressionMode.Zlib)
            maximumEncodedLength = Math.Min(maximumEncodedLength,
                GetMaximumKgpEncodedPayloadLength(ActiveKgpImageStore.MaximumCompressedUploadBytes));
        if (!TryDecodeKgpPayload(
                base64Payload,
                command.Transmission.MoreData,
                maximumEncodedLength,
                out var decodedData,
                out var payloadError))
        {
            SendKgpFrameResponse(
                command,
                info,
                storedImage: null,
                FormatKgpPayloadError(payloadError, maximumEncodedLength),
                command.Quiet);
            return;
        }

        if (command.Transmission.MoreData)
        {
            var result = ActiveKgpImageStore.ProcessChunk(
                command,
                decodedData,
                command.Transmission.Compression == KgpParsedCommand.CompressionMode.Zlib
                    ? ActiveKgpImageStore.MaximumCompressedUploadBytes
                    : info.ExpectedDataLength);
            switch (result.Status)
            {
                case KgpImageStore.ChunkStatus.Incomplete:
                    return;
                case KgpImageStore.ChunkStatus.TooLarge:
                    SendKgpFrameResponse(
                        command,
                        info,
                        storedImage: null,
                        $"EFBIG:Too much frame data: {result.AttemptedLength} > {result.MaximumLength}",
                        result.Quiet);
                    return;
                default:
                    throw new InvalidOperationException(
                        $"Unexpected initial KGP frame chunk status: {result.Status}.");
            }
        }

        CompleteKgpAnimationFrame(command, command.Quiet, decodedData);
    }

    private void ProcessKgpTransmission(
        KgpParsedCommand command,
        string base64Payload)
    {
        if (!command.TryGetTransmission(out var transmission))
        {
            throw new ArgumentException(
                "The command does not carry transmission data.",
                nameof(command));
        }

        if (!TryGetKgpUploadLimit(transmission, out _, out var preflightError))
        {
            SendKgpTransmissionResponse(
                transmission,
                storedImage: null,
                preflightError,
                command.Quiet);
            return;
        }

        var maximumEncodedLength = transmission.MoreData
            ? KgpMaximumEncodedChunkLength
            : GetMaximumKgpEncodedPayloadLength();
        if (transmission.Compression == KgpParsedCommand.CompressionMode.Zlib)
            maximumEncodedLength = Math.Min(maximumEncodedLength,
                GetMaximumKgpEncodedPayloadLength(ActiveKgpImageStore.MaximumCompressedUploadBytes));
        byte[]? decodedData = null;
        if (!transmission.MoreData)
        {
            if (!TryDecodeKgpPayload(
                    base64Payload,
                    moreData: false,
                    maximumEncodedLength,
                    out decodedData,
                    out var preflightPayloadError))
            {
                SendKgpTransmissionResponse(
                    transmission,
                    storedImage: null,
                    FormatKgpPayloadError(preflightPayloadError, maximumEncodedLength),
                    command.Quiet);
                return;
            }

            if (decodedData.LongLength > ActiveKgpImageStore.MaximumPendingUploadBytes)
            {
                SendKgpTransmissionResponse(
                    transmission,
                    storedImage: null,
                    "ENOSPC:Image storage full",
                    command.Quiet);
                return;
            }
        }

        if (transmission.IdentityKind == KgpParsedCommand.ImageIdentityKind.ExplicitId)
        {
            var start = ActiveKgpImageStore.BeginExplicitTransmission(transmission.ImageId);
            if (start.Relocation is { } relocation)
                ApplyKgpImageRelocation(relocation);
            if (start.RemovedAddressableImage)
                _kgpGraphicsState.RemoveActiveImageReferences(transmission.ImageId);
        }

        if (decodedData is null &&
            !TryDecodeKgpPayload(
                base64Payload,
                transmission.MoreData,
                maximumEncodedLength,
                out decodedData,
                out var payloadError))
        {
            SendKgpTransmissionResponse(
                transmission,
                storedImage: null,
                FormatKgpPayloadError(payloadError, maximumEncodedLength),
                command.Quiet);
            return;
        }

        if (transmission.MoreData)
        {
            if (!TryGetKgpUploadLimit(
                    transmission,
                    out var maximumBytes,
                    out var limitError))
            {
                SendKgpTransmissionResponse(
                    transmission,
                    storedImage: null,
                    limitError,
                    command.Quiet);
                return;
            }

            var result = ActiveKgpImageStore.ProcessChunk(
                command,
                decodedData,
                maximumBytes);
            switch (result.Status)
            {
                case KgpImageStore.ChunkStatus.Incomplete:
                    return;
                case KgpImageStore.ChunkStatus.TooLarge:
                    SendKgpTransmissionResponse(
                        result.Transmission,
                        storedImage: null,
                        $"EFBIG:Too much image data: {result.AttemptedLength} > {result.MaximumLength}",
                        result.Quiet);
                    return;
                default:
                    throw new InvalidOperationException(
                        $"Unexpected initial KGP chunk status: {result.Status}.");
            }
        }

        CompleteKgpTransmission(command, command.Quiet, decodedData);
    }

    private void CompleteKgpUpload(
        KgpParsedCommand command,
        KgpParsedCommand.QuietMode quiet,
        byte[] decodedData)
    {
        if (command is KgpParsedCommand.AnimationFrame animationFrame)
        {
            CompleteKgpAnimationFrame(animationFrame, quiet, decodedData);
            return;
        }

        CompleteKgpTransmission(command, quiet, decodedData);
    }

    private void CompleteKgpAnimationFrame(
        KgpParsedCommand.AnimationFrame command,
        KgpParsedCommand.QuietMode quiet,
        byte[] decodedData)
    {
        var result = ActiveKgpImageStore.StoreAnimationFrame(
            command,
            decodedData);
        var message = result.Info.Status ==
            KgpImageStore.AnimationFrameStatus.Success
                ? "OK"
                : result.Error ?? FormatKgpAnimationFrameError(
                    result.Info,
                    decodedData.LongLength);
        SendKgpFrameResponse(
            command,
            result.Info,
            result.Image,
            message,
            quiet);
    }

    private bool TryGetKgpUploadLimit(
        KgpParsedCommand.TransmissionData transmission,
        out long maximumBytes,
        out string error)
    {
        maximumBytes = ActiveKgpImageStore.MaximumPendingUploadBytes;
        if (transmission.Compression == KgpParsedCommand.CompressionMode.Zlib)
            return ActiveKgpImageStore.TryGetCompressedUploadLimit(transmission, out maximumBytes, out error);
        if (!TryGetExpectedKgpDataSize(transmission, out var expectedSize) ||
            expectedSize == 0)
        {
            error = "";
            return true;
        }

        if (expectedSize > maximumBytes)
        {
            error =
                $"EFBIG:Image data size {expectedSize} exceeds upload limit {maximumBytes}";
            return false;
        }

        maximumBytes = expectedSize;
        error = "";
        return true;
    }

    private void CompleteKgpTransmission(
        KgpParsedCommand command,
        KgpParsedCommand.QuietMode quiet,
        byte[] decodedData)
    {
        if (!command.TryGetTransmission(out var transmission))
        {
            throw new ArgumentException(
                "The command does not carry transmission data.",
                nameof(command));
        }

        KgpImageData? validatedImage = null;
        var valid = transmission.Compression == KgpParsedCommand.CompressionMode.Zlib
            ? ActiveKgpImageStore.TryCreateCompressedImage(transmission, decodedData,
                out validatedImage, out var validationError)
            : TryValidateKgpData(transmission, decodedData, out validationError);
        if (!valid)
        {
            SendKgpTransmissionResponse(
                transmission,
                storedImage: null,
                validationError,
                quiet);
            return;
        }

        var stored = ActiveKgpImageStore.StoreImage(transmission, decodedData, validatedImage);
        if (stored.Relocation is { } relocation)
            ApplyKgpImageRelocation(relocation);
        if (!stored.Stored)
        {
            _kgpGraphicsState.ReconcileActiveImageReferences();
            SendKgpTransmissionResponse(
                transmission,
                storedImage: null,
                "ENOSPC:Image storage full",
                quiet);
            return;
        }

        if (stored.Replaced)
            _kgpGraphicsState.RemoveActiveImageReferences(stored.Image.ImageId);
        _kgpGraphicsState.ReconcileActiveImageReferences();

        var response = command is KgpParsedCommand.TransmitAndDisplay transmitAndDisplay
            ? DisplayTransmittedKgpImage(stored.Image, transmitAndDisplay)
            : "OK";

        SendKgpTransmissionResponse(
            transmission,
            stored.Image,
            response,
            quiet);
    }

    private string DisplayTransmittedKgpImage(
        KgpImageData image,
        KgpParsedCommand.TransmitAndDisplay command)
    {
        if (command.Display.UnicodePlaceholder)
        {
            if (command.Display.ParentImageId > 0)
                return "EINVAL:Virtual placement cannot refer to a parent";

            if (command.Transmission.IdentityKind !=
                KgpParsedCommand.ImageIdentityKind.Anonymous)
            {
                _kgpGraphicsState.ReplaceActiveVirtualPlacement(
                    image.ImageId,
                    command.Display.PlacementId,
                    command.Display.Columns,
                    command.Display.Rows);
            }
            return "OK";
        }

        var placementId = command.Transmission.IdentityKind ==
            KgpParsedCommand.ImageIdentityKind.Anonymous
                ? 0
                : command.Display.PlacementId;

        var placementError = CreateKgpPlacement(
            image.ImageId,
            placementId,
            command.Display,
            out var cols,
            out var rows,
            imageIsAddressable: command.Transmission.IdentityKind !=
                KgpParsedCommand.ImageIdentityKind.Anonymous);
        if (placementError != KgpTerminalGraphicsState.PlacementError.None)
            return FormatKgpPlacementError(placementError);

        if (command.Display.ParentImageId == 0 &&
            !command.Display.SuppressCursorMovement)
            MoveCursorAfterKgpPlacement(cols, rows);
        return "OK";
    }

    private static bool TryValidateKgpData(
        KgpParsedCommand.TransmissionData transmission,
        byte[] data,
        out string error)
    {
        if (!TryGetExpectedKgpDataSize(transmission, out var expectedSize) ||
            expectedSize == 0)
        {
            error = "";
            return true;
        }

        if (data.LongLength < expectedSize)
        {
            error =
                $"ENODATA:Insufficient image data: {data.LongLength} < {expectedSize}";
            return false;
        }

        if (data.LongLength > expectedSize)
        {
            error =
                $"EFBIG:Too much image data: {data.LongLength} > {expectedSize}";
            return false;
        }

        error = "";
        return true;
    }

    private void ApplyKgpImageRelocation(KgpImageStore.ImageRelocation relocation)
    {
        // Replace rather than mutate so existing snapshots keep
        // their original placement-to-image identity.
        _kgpGraphicsState.RelocateActiveImage(relocation);
    }

    private void SendKgpTransmissionResponse(
        KgpParsedCommand.TransmissionData transmission,
        KgpImageData? storedImage,
        string message,
        KgpParsedCommand.QuietMode quiet)
    {
        switch (transmission.IdentityKind)
        {
            case KgpParsedCommand.ImageIdentityKind.Anonymous:
                return;
            case KgpParsedCommand.ImageIdentityKind.ExplicitId:
                SendKgpResponse(
                    transmission.ImageId,
                    0,
                    message,
                    (int)quiet);
                break;
            case KgpParsedCommand.ImageIdentityKind.Number:
                SendKgpResponse(
                    storedImage?.ImageId ?? 0,
                    transmission.ImageNumber,
                    message,
                    (int)quiet);
                break;
        }
    }

    private void SendKgpUploadResponse(
        KgpParsedCommand command,
        KgpParsedCommand.TransmissionData transmission,
        KgpImageData? storedImage,
        string message,
        KgpParsedCommand.QuietMode quiet)
    {
        if (command is KgpParsedCommand.AnimationFrame animationFrame)
        {
            var info = ActiveKgpImageStore.GetAnimationFrameInfo(animationFrame);
            SendKgpFrameResponse(
                animationFrame,
                info,
                storedImage,
                message,
                quiet);
            return;
        }

        SendKgpTransmissionResponse(
            transmission,
            storedImage,
            message,
            quiet);
    }

    private void SendKgpFrameResponse(
        KgpParsedCommand.AnimationFrame command,
        KgpImageStore.AnimationFrameInfo info,
        KgpImageData? storedImage,
        string message,
        KgpParsedCommand.QuietMode quiet)
    {
        uint imageId;
        uint imageNumber;
        switch (command.Transmission.IdentityKind)
        {
            case KgpParsedCommand.ImageIdentityKind.ExplicitId:
                imageId = info.ImageId > 0
                    ? info.ImageId
                    : command.Transmission.ImageId;
                imageNumber = 0;
                break;
            case KgpParsedCommand.ImageIdentityKind.Number:
                imageId = storedImage?.ImageId ?? info.ImageId;
                imageNumber = command.Transmission.ImageNumber;
                break;
            default:
                return;
        }

        SendKgpResponse(
            imageId,
            imageNumber,
            message,
            (int)quiet,
            info.FrameNumber);
    }

    private static string FormatKgpAnimationFrameError(
        KgpImageStore.AnimationFrameInfo info,
        long? actualDataLength)
        => info.Status switch
        {
            KgpImageStore.AnimationFrameStatus.InvalidIdentity
                => "EINVAL:Image ID or number required",
            KgpImageStore.AnimationFrameStatus.ImageNotFound
                => "ENOENT:Image not found",
            KgpImageStore.AnimationFrameStatus.UnsupportedMedium
                => "EINVAL:Animation frame transmission requires direct data",
            KgpImageStore.AnimationFrameStatus.InvalidCompressedData
                => "EINVAL:Invalid or incomplete zlib frame data",
            KgpImageStore.AnimationFrameStatus.UnsupportedFormat
                => "EINVAL:Animation frames require RGB or RGBA data",
            KgpImageStore.AnimationFrameStatus.UnsupportedBaseFormat
                => "EINVAL:Animation requires a decoded RGB or RGBA base image",
            KgpImageStore.AnimationFrameStatus.InvalidBaseData
                => "EINVAL:Base image data does not match its dimensions",
            KgpImageStore.AnimationFrameStatus.InvalidDimensions
                => "EINVAL:Frame dimensions exceed image dimensions",
            KgpImageStore.AnimationFrameStatus.BaseFrameNotFound
                => "EINVAL:Base frame not found",
            KgpImageStore.AnimationFrameStatus.InsufficientData
                => $"ENODATA:Insufficient frame data: {actualDataLength ?? 0} < {info.ExpectedDataLength}",
            KgpImageStore.AnimationFrameStatus.TooMuchData
                => $"EFBIG:Too much frame data: {actualDataLength ?? 0} > {info.ExpectedDataLength}",
            KgpImageStore.AnimationFrameStatus.FrameLimitReached
                => $"ENOSPC:Animation frame limit of {KgpAnimationState.MaximumFrameCount} reached",
            KgpImageStore.AnimationFrameStatus.NoSpace
                => "ENOSPC:Animation frame storage full",
            KgpImageStore.AnimationFrameStatus.OutOfMemory
                => "ENOMEM:Out of memory",
            _ => throw new ArgumentOutOfRangeException(
                nameof(info),
                info.Status,
                "Expected a KGP animation frame error."),
        };

    private void ProcessKgpQuery(
        KgpParsedCommand.TransmissionData command,
        KgpParsedCommand.QuietMode quiet,
        string base64Payload)
    {
        if (command.Compression == KgpParsedCommand.CompressionMode.Zlib)
        {
            var maximumLength = GetMaximumKgpEncodedPayloadLength(ActiveKgpImageStore.MaximumCompressedUploadBytes);
            if (!ActiveKgpImageStore.TryGetCompressedUploadLimit(command, out _, out var error))
            {
                SendKgpResponse(command.ImageId, command.ImageNumber, error, (int)quiet);
                return;
            }
            if (!TryDecodeKgpPayload(base64Payload, command.MoreData, maximumLength,
                    out var compressed, out var payloadError))
            {
                SendKgpResponse(command.ImageId, command.ImageNumber,
                    FormatKgpPayloadError(payloadError, maximumLength), (int)quiet);
                return;
            }
            var valid = ActiveKgpImageStore.TryCreateCompressedImage(command, compressed, out _, out error);
            SendKgpResponse(command.ImageId, command.ImageNumber, valid ? "OK" : error, (int)quiet);
            return;
        }

        var decodedData = DecodeKgpPayload(base64Payload);

        if (TryGetExpectedKgpDataSize(command, out var expectedSize) &&
            expectedSize > 0 &&
            decodedData.Length < expectedSize)
        {
            SendKgpResponse(command.ImageId, command.ImageNumber,
                $"ENODATA:Insufficient image data: {decodedData.Length} < {expectedSize}",
                (int)quiet);
            return;
        }

        // Query succeeds but does NOT store the image
        SendKgpResponse(command.ImageId, command.ImageNumber, "OK", (int)quiet);
    }

    private void ProcessKgpPut(
        KgpParsedCommand.DisplayData command,
        KgpParsedCommand.QuietMode quiet)
    {
        var imageId = command.ImageId;
        if (command.UnicodePlaceholder && command.ParentImageId > 0)
        {
            SendKgpResponse(
                imageId,
                command.ImageNumber,
                "EINVAL:Virtual placement cannot refer to a parent",
                (int)quiet);
            return;
        }

        KgpImageData? image = null;

        if (imageId > 0)
            image = ActiveKgpImageStore.GetImageByClientId(imageId);
        else if (command.ImageNumber > 0)
            image = ActiveKgpImageStore.GetImageByNumber(command.ImageNumber);

        if (image is null)
        {
            SendKgpResponse(imageId, command.ImageNumber, "ENOENT:Image not found", (int)quiet);
            return;
        }

        if (command.UnicodePlaceholder)
        {
            _kgpGraphicsState.ReplaceActiveVirtualPlacement(
                image.ImageId,
                command.PlacementId,
                command.Columns,
                command.Rows);
            SendKgpResponse(image.ImageId, image.ImageNumber, "OK", (int)quiet);
            return;
        }

        // Create placement and move cursor
        var placementError = CreateKgpPlacement(image.ImageId, command.PlacementId,
            command, out var cols, out var rows, imageIsAddressable: true);
        if (placementError != KgpTerminalGraphicsState.PlacementError.None)
        {
            SendKgpResponse(
                image.ImageId,
                image.ImageNumber,
                FormatKgpPlacementError(placementError),
                (int)quiet);
            return;
        }

        if (command.ParentImageId == 0 && !command.SuppressCursorMovement)
            MoveCursorAfterKgpPlacement(cols, rows);

        SendKgpResponse(image.ImageId, image.ImageNumber, "OK", (int)quiet);
    }

    private void ProcessKgpDelete(KgpParsedCommand.Delete command)
    {
        _kgpGraphicsState.DeleteActive(
            command,
            new KgpTerminalGraphicsState.DeletionContext(
                _cursorY,
                _cursorX * (_screenBuffer.GetRendition(_cursorY) == LineRendition.SingleWidth ? 1 : 2),
                GetKgpDeletionHistoryRows,
                _screenBuffer.Cells,
                _width,
                _height,
                Capabilities.CellPixelWidth,
                Capabilities.CellPixelHeight,
                _screenBuffer.Renditions));
    }

    private void ProcessKgpAnimationControl(
        KgpParsedCommand.AnimationControl command)
    {
        var result = ActiveKgpImageStore.ControlAnimation(command.Control);
        switch (result.Status)
        {
            case KgpImageStore.AnimationControlStatus.Success:
                return;
            case KgpImageStore.AnimationControlStatus.InvalidIdentity:
                SendKgpResponse(
                    command.Control.ImageId,
                    command.Control.ImageNumber,
                    "EINVAL:Image ID or number required",
                    (int)command.Quiet);
                return;
            case KgpImageStore.AnimationControlStatus.ImageNotFound:
                SendKgpResponse(
                    command.Control.ImageId,
                    command.Control.ImageNumber,
                    "ENOENT:Image not found",
                    (int)command.Quiet);
                return;
            case KgpImageStore.AnimationControlStatus.OutOfMemory:
                SendKgpResponse(
                    result.ImageId,
                    result.ImageNumber,
                    "ENOMEM:Out of memory",
                    (int)command.Quiet);
                return;
            default:
                throw new ArgumentOutOfRangeException(
                    nameof(result),
                    result.Status,
                    "Unknown KGP animation control result.");
        }
    }

    private void RefreshKgpAnimationTimerUnsafe()
    {
        if (!ActiveKgpImageStore.HasAnimationsNeedingPlayback)
        {
            ScheduleKgpAnimationTimerUnsafe(delay: null);
            return;
        }

        var visibleImageIds =
            CaptureVisibleKgpImageIdsUnsafe(_selectedHistoryCount);
        var result = ActiveKgpImageStore.AdvanceAnimations(
            visibleImageIds,
            _timeProvider.GetUtcNow());
        ScheduleKgpAnimationTimerUnsafe(result.NextDelay);
    }

    private void ScheduleKgpAnimationTimerUnsafe(TimeSpan? delay)
    {
        if (delay is null || _disposed)
        {
            _kgpAnimationTimer?.Change(
                Timeout.InfiniteTimeSpan,
                Timeout.InfiniteTimeSpan);
            return;
        }

        var dueTime = delay <= TimeSpan.Zero
            ? TimeSpan.FromMilliseconds(1)
            : delay.Value;
        _kgpAnimationTimer ??= _timeProvider.CreateTimer(
            OnKgpAnimationTimerFired,
            state: null,
            Timeout.InfiniteTimeSpan,
            Timeout.InfiniteTimeSpan);
        _kgpAnimationTimer.Change(dueTime, Timeout.InfiniteTimeSpan);
    }

    private void OnKgpAnimationTimerFired(object? state)
    {
        var currentFrameChanged = false;
        lock (_bufferLock)
        {
            if (_disposed)
                return;

            var visibleImageIds =
                CaptureVisibleKgpImageIdsUnsafe(_selectedHistoryCount);
            var result = ActiveKgpImageStore.AdvanceAnimations(
                visibleImageIds,
                _timeProvider.GetUtcNow());
            currentFrameChanged = result.CurrentFrameChanged;
            ScheduleKgpAnimationTimerUnsafe(result.NextDelay);
        }

        if (currentFrameChanged)
            NotifyPresentationInvalidated();
    }

    internal void RefreshKgpAnimationPlayback(int selectedHistoryCount)
    {
        lock (_bufferLock)
        {
            if (_disposed)
                return;

            _selectedHistoryCount = Math.Max(0, selectedHistoryCount);
            RefreshKgpAnimationTimerUnsafe();
        }
    }

    private IReadOnlyList<ScrollbackEntry> GetKgpDeletionHistoryRows()
        => _inAlternateScreen || _scrollbackBuffer is null
            ? []
            : _scrollbackBuffer.GetEntries(_scrollbackBuffer.Count);

    private HashSet<uint> CaptureVisibleKgpImageIdsUnsafe(
        int selectedHistoryCount)
    {
        var historyRows = _inAlternateScreen || _scrollbackBuffer is null
            ? []
            : _scrollbackBuffer.GetEntries(_scrollbackBuffer.Count);
        var snapshot = _kgpGraphicsState.CaptureActiveSnapshot(
            historyRows,
            selectedHistoryCount,
            _screenBuffer.Cells,
            _width,
            _height,
            Capabilities.CellPixelWidth,
            Capabilities.CellPixelHeight, lineRenditions: _screenBuffer.Renditions);
        var imageIds = new HashSet<uint>();
        foreach (var placement in snapshot.Placements)
        {
            if (snapshot.Images.TryGetValue(placement.ImageId, out var image) &&
                placement.ClipToCellRectangle(
                    image,
                    top: 0,
                    bottomExclusive: _height,
                    left: 0,
                    rightExclusive: _width,
                    Capabilities.CellPixelWidth,
                    Capabilities.CellPixelHeight) is not null)
            {
                imageIds.Add(placement.ImageId);
            }
        }

        return imageIds;
    }

    private IReadOnlyList<KgpPlacement> CaptureActiveKgpPlacementsForMutation()
    {
        var historyRows = _inAlternateScreen || _scrollbackBuffer is null
            ? []
            : _scrollbackBuffer.GetEntries(_scrollbackBuffer.Count);
        return _kgpGraphicsState.CaptureActiveSnapshot(
            historyRows,
            selectedHistoryCount: 0,
            _screenBuffer.Cells,
            _width,
            _height,
            Capabilities.CellPixelWidth,
            Capabilities.CellPixelHeight, lineRenditions: _screenBuffer.Renditions).Placements;
    }

    private KgpTerminalGraphicsState.PlacementError CreateKgpPlacement(
        uint imageId,
        uint placementId,
        KgpParsedCommand.DisplayData command,
        out int cursorColumns,
        out int cursorRows,
        bool imageIsAddressable)
    {
        var isRelative = command.ParentImageId > 0;
        var placement = new KgpPlacement(
            imageId, placementId,
            isRelative ? 0 : _cursorY,
            isRelative ? 0 : _cursorX * (_screenBuffer.GetRendition(_cursorY) == LineRendition.SingleWidth ? 1 : 2),
            command.Columns > 0 ? command.Columns : 1,
            command.Rows > 0 ? command.Rows : 1,
            command.SourceX,
            command.SourceY,
            command.SourceWidth,
            command.SourceHeight,
            command.ZIndex,
            command.CellOffsetX,
            command.CellOffsetY)
            .WithImageAddressability(imageIsAddressable);

        var image = ActiveKgpImageStore.GetImageById(imageId)
            ?? throw new InvalidOperationException(
                $"Cannot create a KGP placement for missing image {imageId}.");
        if (command.Columns == 0 && command.Rows == 0)
        {
            placement = placement.WithNativeSize(
                image, Capabilities.CellPixelWidth, Capabilities.CellPixelHeight);
        }
        cursorColumns = (int)Math.Min(placement.DisplayColumns, (uint)_width);
        cursorRows = (int)Math.Min(placement.DisplayRows, (uint)_height);
        var stored = isRelative
            ? placement
            : placement.ClipToCellRectangle(
                image,
                0,
                _height,
                0,
                _width,
                Capabilities.CellPixelWidth,
                Capabilities.CellPixelHeight);
        return _kgpGraphicsState.TryReplaceActivePlacement(
            imageId,
            placementId,
            stored,
            command.ParentImageId,
            command.ParentPlacementId,
            command.ParentOffsetHorizontal,
            command.ParentOffsetVertical);
    }

    private void MoveCursorAfterKgpPlacement(int columns, int rows)
    {
        var physicalColumn = _cursorX * (_screenBuffer.GetRendition(_cursorY) == LineRendition.SingleWidth ? 1 : 2);
        for (var row = 1; row < rows; row++)
        {
            if (_cursorY < _height - 1)
                _cursorY++;
        }
        _cursorX = Math.Min(physicalColumn + columns, _width - 1) /
            (_screenBuffer.GetRendition(_cursorY) == LineRendition.SingleWidth ? 1 : 2);
        ClampCursorToLine();
    }

    private static string FormatKgpPlacementError(
        KgpTerminalGraphicsState.PlacementError error)
        => error switch
        {
            KgpTerminalGraphicsState.PlacementError.ParentImageNotFound
                => "ENOPARENT:Parent image not found",
            KgpTerminalGraphicsState.PlacementError.ParentPlacementNotFound
                => "ENOPARENT:Parent placement not found",
            KgpTerminalGraphicsState.PlacementError.SelfParent
                => "EINVAL:Placement cannot be its own parent",
            KgpTerminalGraphicsState.PlacementError.Cycle
                => "ECYCLE:Parent chain creates a cycle",
            KgpTerminalGraphicsState.PlacementError.TooDeep
                => "ETOODEEP:Parent chain too deep",
            _ => throw new ArgumentOutOfRangeException(
                nameof(error),
                error,
                "Expected a KGP placement error."),
        };

    private void SendKgpResponse(
        uint imageId,
        uint imageNumber,
        string message,
        int quiet,
        uint frameNumber = 0)
    {
        // q=1 suppresses OK, q=2 suppresses all responses
        if (quiet >= 2) return;
        if (quiet >= 1 && message == "OK") return;

        // App-style workloads consume high-level input events, not raw terminal
        // protocol replies. Feeding APC responses back through WriteInputAsync()
        // causes them to be misparsed as key presses.
        if (_workload is IHex1bAppTerminalWorkloadAdapter)
            return;

        var response = new StringBuilder();
        response.Append("\x1b_G");

        if (imageId > 0)
            response.Append($"i={imageId}");
        if (imageNumber > 0)
        {
            if (imageId > 0)
                response.Append(',');
            response.Append($"I={imageNumber}");
        }
        if (frameNumber > 0)
        {
            if (imageId > 0 || imageNumber > 0)
                response.Append(',');
            response.Append($"r={frameNumber}");
        }

        response.Append(';');
        response.Append(message);
        response.Append("\x1b\\");

        var responseStr = response.ToString();
        var bytes = Encoding.UTF8.GetBytes(responseStr);
        _ = SendProtocolResponseAsync(bytes);
    }

    private static byte[] DecodeKgpPayload(string base64Payload)
    {
        if (string.IsNullOrEmpty(base64Payload))
            return Array.Empty<byte>();

        try
        {
            return Convert.FromBase64String(base64Payload);
        }
        catch (FormatException)
        {
            return Array.Empty<byte>();
        }
    }

    private enum KgpPayloadError
    {
        None,
        TooLong,
        InvalidNonFinalLength,
        NonFinalPadding,
        InvalidEncoding,
    }

    private static bool TryDecodeKgpPayload(
        string base64Payload,
        bool moreData,
        int maximumEncodedLength,
        out byte[] data,
        out KgpPayloadError error)
    {
        data = [];
        if (base64Payload.Length > maximumEncodedLength)
        {
            error = KgpPayloadError.TooLong;
            return false;
        }

        if (moreData && base64Payload.Length % 4 != 0)
        {
            error = KgpPayloadError.InvalidNonFinalLength;
            return false;
        }

        var paddingIndex = base64Payload.IndexOf('=');
        if (moreData && paddingIndex >= 0)
        {
            error = KgpPayloadError.NonFinalPadding;
            return false;
        }

        foreach (var character in base64Payload)
        {
            if (IsKgpBase64Character(character) ||
                (!moreData && character == '='))
            {
                continue;
            }

            error = KgpPayloadError.InvalidEncoding;
            return false;
        }

        if (base64Payload.Length == 0)
        {
            error = KgpPayloadError.None;
            return true;
        }

        var remainder = base64Payload.Length % 4;
        if (remainder == 1 || (paddingIndex >= 0 && remainder != 0))
        {
            error = KgpPayloadError.InvalidEncoding;
            return false;
        }

        var addedPadding = paddingIndex >= 0 || remainder == 0
            ? 0
            : 4 - remainder;
        ReadOnlySpan<char> normalized;
        char[]? normalizedBuffer = null;
        if (addedPadding == 0)
        {
            normalized = base64Payload.AsSpan();
        }
        else
        {
            var normalizedLength = checked(base64Payload.Length + addedPadding);
            if (normalizedLength > maximumEncodedLength)
            {
                error = KgpPayloadError.TooLong;
                return false;
            }

            normalizedBuffer = new char[normalizedLength];
            base64Payload.AsSpan().CopyTo(normalizedBuffer);
            normalizedBuffer.AsSpan(base64Payload.Length).Fill('=');
            normalized = normalizedBuffer;
        }

        var maximumDecodedLength = checked((int)((long)normalized.Length / 4 * 3));
        var decoded = new byte[maximumDecodedLength];
        if (!Convert.TryFromBase64Chars(normalized, decoded, out var bytesWritten))
        {
            error = KgpPayloadError.InvalidEncoding;
            return false;
        }

        if (bytesWritten != decoded.Length)
            Array.Resize(ref decoded, bytesWritten);

        data = decoded;
        error = KgpPayloadError.None;
        return true;
    }

    private int GetMaximumKgpEncodedPayloadLength()
        => GetMaximumKgpEncodedPayloadLength(ActiveKgpImageStore.MaximumPendingUploadBytes);

    private static int GetMaximumKgpEncodedPayloadLength(long maximumDecodedLength)
    {
        var maximumEncodedLength = (maximumDecodedLength + 2) / 3 * 4;
        return checked((int)Math.Min(maximumEncodedLength, int.MaxValue));
    }

    private static string FormatKgpPayloadError(
        KgpPayloadError error,
        int maximumEncodedLength)
        => error switch
        {
            KgpPayloadError.TooLong
                => $"EFBIG:Encoded payload exceeds {maximumEncodedLength} bytes",
            KgpPayloadError.InvalidNonFinalLength
                => "EINVAL:Non-final Base64 chunk length must be a multiple of 4",
            KgpPayloadError.NonFinalPadding
                => "EINVAL:Non-final Base64 chunk must not contain padding",
            KgpPayloadError.InvalidEncoding
                => "EINVAL:Invalid Base64 payload",
            _ => throw new ArgumentOutOfRangeException(nameof(error)),
        };

    private static bool IsKgpBase64Character(char character)
        => character is >= 'A' and <= 'Z' or
            >= 'a' and <= 'z' or
            >= '0' and <= '9' or
            '+' or '/';

    private static bool TryGetExpectedKgpDataSize(
        KgpParsedCommand.TransmissionData command,
        out long expectedSize)
    {
        if (command.Format == KgpFormat.Png ||
            command.Width == 0 ||
            command.Height == 0)
        {
            expectedSize = 0;
            return false;
        }

        var bytesPerPixel = command.Format == KgpFormat.Rgb24 ? 3 : 4;
        var pixels = (ulong)command.Width * command.Height;
        expectedSize = pixels > (ulong)long.MaxValue / (uint)bytesPerPixel
            ? long.MaxValue
            : (long)(pixels * (uint)bytesPerPixel);
        return true;
    }
}
