using System.Runtime.CompilerServices;
using Hex1b.Input;

namespace Hex1b.Automation;

/// <summary>
/// Fluent builder for creating test sequences to simulate user interaction.
/// </summary>
/// <example>
/// <code>
/// var runTask = app.RunAsync();
/// 
/// await new Hex1bTerminalInputSequenceBuilder()
///     .WaitUntil(s => s.ContainsText("Enter name:"), TimeSpan.FromSeconds(2))
///     .Type("Hello")
///     .Enter()
///     .Ctrl().Key(Hex1bKey.C)
///     .Build()
///     .ApplyAsync(terminal);
///     
/// await runTask;
/// </code>
/// </example>
public sealed class Hex1bTerminalInputSequenceBuilder
{
    internal readonly List<TestStep> _steps = [];
    private Hex1bModifiers _pendingModifiers = Hex1bModifiers.None;
    private int _mouseX;
    private int _mouseY;
    private Hex1bTerminalInputSequenceOptions _options = Hex1bTerminalInputSequenceOptions.Default;

    /// <summary>
    /// Configures options for this sequence.
    /// </summary>
    public Hex1bTerminalInputSequenceBuilder WithOptions(Hex1bTerminalInputSequenceOptions options)
    {
        _options = options;
        return this;
    }

    /// <summary>
    /// Configures options for this sequence using a configuration action.
    /// </summary>
    public Hex1bTerminalInputSequenceBuilder WithOptions(Action<Hex1bTerminalInputSequenceOptions> configure)
    {
        var options = new Hex1bTerminalInputSequenceOptions();
        configure(options);
        _options = options;
        return this;
    }

    // ========================================
    // Wait conditions
    // ========================================

    /// <summary>
    /// Waits until a condition is met on the terminal.
    /// </summary>
    /// <param name="predicate">The condition to wait for. Receives a snapshot of the terminal state.</param>
    /// <param name="timeout">Maximum time to wait before throwing TimeoutException.</param>
    /// <param name="description">Optional description for error messages. If not provided, the predicate expression is used.</param>
    /// <param name="predicateExpression">Auto-captured predicate source text. Do not pass explicitly.</param>
    /// <param name="callerFilePath">Auto-captured caller file path. Do not pass explicitly.</param>
    /// <param name="callerLineNumber">Auto-captured caller line number. Do not pass explicitly.</param>
    public Hex1bTerminalInputSequenceBuilder WaitUntil(
        Func<Hex1bTerminalSnapshot, bool> predicate,
        TimeSpan timeout,
        string? description = null,
        [CallerArgumentExpression(nameof(predicate))] string? predicateExpression = null,
        [CallerFilePath] string? callerFilePath = null,
        [CallerLineNumber] int callerLineNumber = 0)
    {
        _steps.Add(new WaitUntilStep(predicate, timeout, description, predicateExpression, callerFilePath, callerLineNumber));
        return this;
    }

    // ========================================
    // Modifier prefixes
    // ========================================

    /// <summary>
    /// Adds Ctrl modifier to the next key or mouse action.
    /// </summary>
    public Hex1bTerminalInputSequenceBuilder Ctrl()
    {
        _pendingModifiers |= Hex1bModifiers.Control;
        return this;
    }

    /// <summary>
    /// Adds Shift modifier to the next key or mouse action.
    /// </summary>
    public Hex1bTerminalInputSequenceBuilder Shift()
    {
        _pendingModifiers |= Hex1bModifiers.Shift;
        return this;
    }

    /// <summary>
    /// Adds Alt modifier to the next key or mouse action.
    /// </summary>
    public Hex1bTerminalInputSequenceBuilder Alt()
    {
        _pendingModifiers |= Hex1bModifiers.Alt;
        return this;
    }

    /// <summary>Adds Super to the next key or mouse action.</summary>
    /// <returns>This builder.</returns>
    /// <remarks>Mouse reports to process workloads cannot encode Super, so it applies only to in-process mouse events.</remarks>
    public Hex1bTerminalInputSequenceBuilder Super()
    {
        _pendingModifiers |= Hex1bModifiers.Super;
        return this;
    }

    /// <summary>Adds Hyper to the next key or mouse action.</summary>
    /// <returns>This builder.</returns>
    /// <remarks>Mouse reports to process workloads cannot encode Hyper, so it applies only to in-process mouse events.</remarks>
    public Hex1bTerminalInputSequenceBuilder Hyper()
    {
        _pendingModifiers |= Hex1bModifiers.Hyper;
        return this;
    }

    /// <summary>Adds Meta to the next key or mouse action.</summary>
    /// <returns>This builder.</returns>
    /// <remarks>Mouse reports to process workloads cannot encode Meta, so it applies only to in-process mouse events.</remarks>
    public Hex1bTerminalInputSequenceBuilder Meta()
    {
        _pendingModifiers |= Hex1bModifiers.Meta;
        return this;
    }

    // ========================================
    // Key input
    // ========================================

    /// <summary>
    /// Sends a key press event.
    /// </summary>
    /// <remarks>
    /// Printable key defaults use a US-style mapping, independent of the host keyboard layout.
    /// Numeric keypad keys retain their digit or operator identity regardless of Shift.
    /// Known shifted US symbols report their shifted key identity in Kitty alternate-key mode,
    /// even for textless shortcuts.
    /// Process workloads encode keys using the terminal's current keyboard, cursor and keypad modes;
    /// in-process applications receive the original key event.
    /// </remarks>
    /// <param name="key">The logical key to send.</param>
    /// <returns>This builder.</returns>
    public Hex1bTerminalInputSequenceBuilder Key(Hex1bKey key)
    {
        var text = GetDefaultTextForKey(key, _pendingModifiers);
        _steps.Add(new KeyInputStep(key, text, _pendingModifiers));
        _pendingModifiers = Hex1bModifiers.None;
        return this;
    }

    /// <summary>
    /// Sends a key press event with the specified modifiers.
    /// </summary>
    /// <remarks>
    /// Uses the same key mapping and mode-aware encoding as <see cref="Key(Hex1bKey)"/>.
    /// Explicit modifiers are combined with pending fluent modifiers and consumed by this key.
    /// </remarks>
    /// <param name="key">The logical key to send.</param>
    /// <param name="modifiers">The modifiers to combine with pending fluent modifiers.</param>
    /// <returns>This builder.</returns>
    public Hex1bTerminalInputSequenceBuilder Key(Hex1bKey key, Hex1bModifiers modifiers)
    {
        // Combine with any pending modifiers
        var combinedModifiers = _pendingModifiers | modifiers;
        var text = GetDefaultTextForKey(key, combinedModifiers);
        _steps.Add(new KeyInputStep(key, text, combinedModifiers));
        _pendingModifiers = Hex1bModifiers.None;
        return this;
    }

    /// <summary>Sends a key event with its event type and available keyboard metadata.</summary>
    /// <param name="keyEvent">The event to send. Pending modifiers are combined with its modifiers.</param>
    /// <returns>This builder.</returns>
    /// <remarks>
    /// The event is sent as supplied, apart from pending modifiers. Unlike <see cref="Key(Hex1bKey)"/>,
    /// no shifted key code is inferred in Kitty alternate-key mode.
    /// Wire encoding uses the workload's keyboard mode when the sequence runs.
    /// </remarks>
    /// <exception cref="ArgumentNullException">The event is null.</exception>
    public Hex1bTerminalInputSequenceBuilder Key(Hex1bKeyEvent keyEvent)
    {
        ArgumentNullException.ThrowIfNull(keyEvent);
        var modifiers = keyEvent.Modifiers | _pendingModifiers;
        _steps.Add(new KeyInputStep(keyEvent.Key, keyEvent.Text, modifiers)
        {
            EventType = keyEvent.EventType,
            UnicodeKeyCode = keyEvent.UnicodeKeyCode,
            ShiftedKeyCode = keyEvent.ShiftedKeyCode,
            BaseLayoutKeyCode = keyEvent.BaseLayoutKeyCode,
            SuppressShiftedKeyInference = keyEvent.ShiftedKeyCode is null &&
                GetShiftedKeyCode(keyEvent.Key, modifiers) is not null
        });
        _pendingModifiers = Hex1bModifiers.None;
        return this;
    }

    /// <summary>
    /// Types text quickly (no delay between keystrokes).
    /// </summary>
    /// <remarks>
    /// Uses the synthetic US key mapping where known, including shifted identities in Kitty alternate-key mode.
    /// Other Unicode scalars are text-only events with no inferred key or layout identity.
    /// Encoding uses the terminal's keyboard mode at execution time.
    /// </remarks>
    public Hex1bTerminalInputSequenceBuilder Type(string text) => FastType(text);

    /// <summary>
    /// Types text quickly (no delay between keystrokes).
    /// </summary>
    public Hex1bTerminalInputSequenceBuilder FastType(string text)
    {
        _steps.Add(new TextInputStep(text, TimeSpan.Zero));
        return this;
    }

    /// <summary>
    /// Types text slowly with the default delay between keystrokes.
    /// </summary>
    public Hex1bTerminalInputSequenceBuilder SlowType(string text)
    {
        _steps.Add(new TextInputStep(text, _options.SlowTypeDelay));
        return this;
    }

    /// <summary>
    /// Types text slowly with a custom delay between keystrokes.
    /// </summary>
    public Hex1bTerminalInputSequenceBuilder SlowType(string text, TimeSpan delay)
    {
        _steps.Add(new TextInputStep(text, delay));
        return this;
    }

    // ========================================
    // Common key shortcuts
    // ========================================

    /// <summary>Sends Enter key.</summary>
    public Hex1bTerminalInputSequenceBuilder Enter() => Key(Hex1bKey.Enter);

    /// <summary>Sends Tab key.</summary>
    public Hex1bTerminalInputSequenceBuilder Tab() => Key(Hex1bKey.Tab);

    /// <summary>Sends Escape key.</summary>
    public Hex1bTerminalInputSequenceBuilder Escape() => Key(Hex1bKey.Escape);

    /// <summary>Sends Backspace key.</summary>
    public Hex1bTerminalInputSequenceBuilder Backspace() => Key(Hex1bKey.Backspace);

    /// <summary>Sends Delete key.</summary>
    public Hex1bTerminalInputSequenceBuilder Delete() => Key(Hex1bKey.Delete);

    /// <summary>Sends Space key.</summary>
    public Hex1bTerminalInputSequenceBuilder Space() => Key(Hex1bKey.Spacebar);

    /// <summary>Sends Up arrow key.</summary>
    public Hex1bTerminalInputSequenceBuilder Up() => Key(Hex1bKey.UpArrow);

    /// <summary>Sends Down arrow key.</summary>
    public Hex1bTerminalInputSequenceBuilder Down() => Key(Hex1bKey.DownArrow);

    /// <summary>Sends Left arrow key.</summary>
    public Hex1bTerminalInputSequenceBuilder Left() => Key(Hex1bKey.LeftArrow);

    /// <summary>Sends Right arrow key.</summary>
    public Hex1bTerminalInputSequenceBuilder Right() => Key(Hex1bKey.RightArrow);

    /// <summary>Sends Home key.</summary>
    public Hex1bTerminalInputSequenceBuilder Home() => Key(Hex1bKey.Home);

    /// <summary>Sends End key.</summary>
    public Hex1bTerminalInputSequenceBuilder End() => Key(Hex1bKey.End);

    /// <summary>Sends Page Up key.</summary>
    public Hex1bTerminalInputSequenceBuilder PageUp() => Key(Hex1bKey.PageUp);

    /// <summary>Sends Page Down key.</summary>
    public Hex1bTerminalInputSequenceBuilder PageDown() => Key(Hex1bKey.PageDown);

    // ========================================
    // Mouse input
    // ========================================

    /// <summary>
    /// Moves the mouse to an absolute position.
    /// </summary>
    public Hex1bTerminalInputSequenceBuilder MouseMoveTo(int x, int y)
    {
        _mouseX = x;
        _mouseY = y;
        _steps.Add(new MouseInputStep(MouseButton.None, MouseAction.Move, _mouseX, _mouseY, _pendingModifiers));
        _pendingModifiers = Hex1bModifiers.None;
        return this;
    }

    /// <summary>
    /// Moves the mouse by a relative delta.
    /// </summary>
    public Hex1bTerminalInputSequenceBuilder MouseMove(int deltaX, int deltaY)
    {
        _mouseX += deltaX;
        _mouseY += deltaY;
        _steps.Add(new MouseInputStep(MouseButton.None, MouseAction.Move, _mouseX, _mouseY, _pendingModifiers));
        _pendingModifiers = Hex1bModifiers.None;
        return this;
    }

    /// <summary>
    /// Presses a mouse button down at the current position.
    /// </summary>
    public Hex1bTerminalInputSequenceBuilder MouseDown(MouseButton button = MouseButton.Left)
    {
        _steps.Add(new MouseInputStep(button, MouseAction.Down, _mouseX, _mouseY, _pendingModifiers));
        _pendingModifiers = Hex1bModifiers.None;
        return this;
    }

    /// <summary>
    /// Releases a mouse button at the current position.
    /// </summary>
    public Hex1bTerminalInputSequenceBuilder MouseUp(MouseButton button = MouseButton.Left)
    {
        _steps.Add(new MouseInputStep(button, MouseAction.Up, _mouseX, _mouseY, _pendingModifiers));
        _pendingModifiers = Hex1bModifiers.None;
        return this;
    }

    /// <summary>
    /// Performs a click (down + up) at the current position.
    /// </summary>
    public Hex1bTerminalInputSequenceBuilder Click(MouseButton button = MouseButton.Left)
    {
        _steps.Add(new MouseInputStep(button, MouseAction.Down, _mouseX, _mouseY, _pendingModifiers, ClickCount: 1));
        _steps.Add(new MouseInputStep(button, MouseAction.Up, _mouseX, _mouseY, _pendingModifiers, ClickCount: 1));
        _pendingModifiers = Hex1bModifiers.None;
        return this;
    }

    /// <summary>
    /// Performs a click at the specified position.
    /// </summary>
    public Hex1bTerminalInputSequenceBuilder ClickAt(int x, int y, MouseButton button = MouseButton.Left)
    {
        _mouseX = x;
        _mouseY = y;
        return Click(button);
    }

    /// <summary>
    /// Performs a double-click at the specified position.
    /// </summary>
    public Hex1bTerminalInputSequenceBuilder DoubleClickAt(int x, int y, MouseButton button = MouseButton.Left)
    {
        _mouseX = x;
        _mouseY = y;
        return DoubleClick(button);
    }

    /// <summary>
    /// Performs a triple-click at the specified position.
    /// </summary>
    public Hex1bTerminalInputSequenceBuilder TripleClickAt(int x, int y, MouseButton button = MouseButton.Left)
    {
        _mouseX = x;
        _mouseY = y;
        return TripleClick(button);
    }

    /// <summary>
    /// Performs a double-click at the current position.
    /// </summary>
    public Hex1bTerminalInputSequenceBuilder DoubleClick(MouseButton button = MouseButton.Left)
    {
        _steps.Add(new MouseInputStep(button, MouseAction.Down, _mouseX, _mouseY, _pendingModifiers, ClickCount: 2));
        _steps.Add(new MouseInputStep(button, MouseAction.Up, _mouseX, _mouseY, _pendingModifiers, ClickCount: 2));
        _pendingModifiers = Hex1bModifiers.None;
        return this;
    }

    /// <summary>
    /// Performs a triple-click at the current position.
    /// </summary>
    public Hex1bTerminalInputSequenceBuilder TripleClick(MouseButton button = MouseButton.Left)
    {
        _steps.Add(new MouseInputStep(button, MouseAction.Down, _mouseX, _mouseY, _pendingModifiers, ClickCount: 3));
        _steps.Add(new MouseInputStep(button, MouseAction.Up, _mouseX, _mouseY, _pendingModifiers, ClickCount: 3));
        _pendingModifiers = Hex1bModifiers.None;
        return this;
    }

    /// <summary>
    /// Performs a drag from one position to another.
    /// </summary>
    public Hex1bTerminalInputSequenceBuilder Drag(int fromX, int fromY, int toX, int toY, MouseButton button = MouseButton.Left)
    {
        _mouseX = fromX;
        _mouseY = fromY;
        _steps.Add(new MouseInputStep(button, MouseAction.Down, _mouseX, _mouseY, _pendingModifiers));
        
        // Small wait to allow the app to process the Down event and set up drag handler
        _steps.Add(new WaitStep(TimeSpan.FromMilliseconds(10)));
        
        _mouseX = toX;
        _mouseY = toY;
        _steps.Add(new MouseInputStep(button, MouseAction.Drag, _mouseX, _mouseY, _pendingModifiers));
        _steps.Add(new MouseInputStep(button, MouseAction.Up, _mouseX, _mouseY, _pendingModifiers));
        
        _pendingModifiers = Hex1bModifiers.None;
        return this;
    }

    /// <summary>
    /// Scrolls up at the current position.
    /// </summary>
    public Hex1bTerminalInputSequenceBuilder ScrollUp(int ticks = 1)
    {
        for (int i = 0; i < ticks; i++)
        {
            _steps.Add(new MouseInputStep(MouseButton.ScrollUp, MouseAction.Down, _mouseX, _mouseY, _pendingModifiers));
        }
        _pendingModifiers = Hex1bModifiers.None;
        return this;
    }

    /// <summary>
    /// Scrolls down at the current position.
    /// </summary>
    public Hex1bTerminalInputSequenceBuilder ScrollDown(int ticks = 1)
    {
        for (int i = 0; i < ticks; i++)
        {
            _steps.Add(new MouseInputStep(MouseButton.ScrollDown, MouseAction.Down, _mouseX, _mouseY, _pendingModifiers));
        }
        _pendingModifiers = Hex1bModifiers.None;
        return this;
    }

    // ========================================
    // Timing
    // ========================================

    /// <summary>
    /// Pauses for the specified duration.
    /// </summary>
    public Hex1bTerminalInputSequenceBuilder Wait(TimeSpan duration)
    {
        _steps.Add(new WaitStep(duration));
        return this;
    }

    /// <summary>
    /// Pauses for the specified number of milliseconds.
    /// </summary>
    public Hex1bTerminalInputSequenceBuilder Wait(int milliseconds)
        => Wait(TimeSpan.FromMilliseconds(milliseconds));

    // ========================================
    // Build
    // ========================================

    /// <summary>
    /// Builds the test sequence.
    /// </summary>
    public Hex1bTerminalInputSequence Build()
    {
        return new Hex1bTerminalInputSequence(_steps.ToList(), _options);
    }

    // ========================================
    // Helpers
    // ========================================

    internal static int? GetShiftedKeyCode(Hex1bKey key, Hex1bModifiers modifiers)
    {
        if ((modifiers & Hex1bModifiers.Shift) == 0)
            return null;

        var shifted = GetDefaultTextForKey(key, Hex1bModifiers.Shift);
        var plain = GetDefaultTextForKey(key, Hex1bModifiers.None);
        return shifted.Length == 1 && shifted != plain && !char.IsControl(shifted[0])
            ? shifted[0] : null;
    }

    internal static string GetDefaultTextForKey(Hex1bKey key, Hex1bModifiers modifiers)
    {
        var isShift = (modifiers & Hex1bModifiers.Shift) != 0;
        var isControl = (modifiers & Hex1bModifiers.Control) != 0;
        var isAlt = (modifiers & Hex1bModifiers.Alt) != 0;
        
        // Control/Alt combos with letters don't produce printable text
        // (they're keyboard shortcuts, not character input)
        if ((isControl || isAlt) && key >= Hex1bKey.A && key <= Hex1bKey.Z)
        {
            return "";
        }
        
        return key switch
        {
            >= Hex1bKey.A and <= Hex1bKey.Z => isShift 
                ? ((char)('A' + (key - Hex1bKey.A))).ToString()
                : ((char)('a' + (key - Hex1bKey.A))).ToString(),
            >= Hex1bKey.D0 and <= Hex1bKey.D9 when !isShift => ((char)('0' + (key - Hex1bKey.D0))).ToString(),
            Hex1bKey.D1 when isShift => "!",
            Hex1bKey.D2 when isShift => "@",
            Hex1bKey.D3 when isShift => "#",
            Hex1bKey.D4 when isShift => "$",
            Hex1bKey.D5 when isShift => "%",
            Hex1bKey.D6 when isShift => "^",
            Hex1bKey.D7 when isShift => "&",
            Hex1bKey.D8 when isShift => "*",
            Hex1bKey.D9 when isShift => "(",
            Hex1bKey.D0 when isShift => ")",
            Hex1bKey.Spacebar => " ",
            Hex1bKey.Tab => "\t",
            Hex1bKey.Enter => "\r",
            Hex1bKey.OemPeriod => isShift ? ">" : ".",
            Hex1bKey.OemComma => isShift ? "<" : ",",
            Hex1bKey.OemMinus => isShift ? "_" : "-",
            Hex1bKey.OemPlus => isShift ? "+" : "=",
            Hex1bKey.Oem1 => isShift ? ":" : ";",
            Hex1bKey.Oem7 => isShift ? "\"" : "'",
            Hex1bKey.Oem4 => isShift ? "{" : "[",
            Hex1bKey.Oem6 => isShift ? "}" : "]",
            Hex1bKey.Oem5 => isShift ? "|" : "\\",
            Hex1bKey.OemQuestion => isShift ? "?" : "/",
            Hex1bKey.OemTilde => isShift ? "~" : "`",
            >= Hex1bKey.NumPad0 and <= Hex1bKey.NumPad9 => ((char)('0' + (key - Hex1bKey.NumPad0))).ToString(),
            Hex1bKey.Multiply => "*",
            Hex1bKey.Add => "+",
            Hex1bKey.Subtract => "-",
            Hex1bKey.Decimal => ".",
            Hex1bKey.Divide => "/",
            _ => "",
        };
    }
}
