using Hex1b.Nodes;

namespace Hex1b.Input;

/// <summary>
/// Context passed to input binding action handlers and widget event handlers.
/// Provides app-level services for focus navigation, cancellation, and other common operations.
/// </summary>
public sealed class InputBindingActionContext
{
    private readonly FocusRing _focusRing;
    private readonly Action? _requestStop;
    private readonly Action<string>? _copyToClipboard;
    private readonly Action? _invalidate;
    private readonly TerminalProgramStatusReporter? _programStatus;
    private readonly InputRouterState? _routerState;

    /// <summary>Gets the key event that triggered this binding, including repeat and layout metadata.</summary>
    /// <value>The triggering key event, or <see langword="null"/> for non-key contexts.</value>
    public Hex1bKeyEvent? KeyEvent { get; }

    /// <summary>Gets the application's program-status reporting service.</summary>
    /// <exception cref="InvalidOperationException">This context is not attached to an application.</exception>
    public TerminalProgramStatusReporter ProgramStatus => _programStatus
        ?? throw new InvalidOperationException("This context is not attached to a Hex1bApp.");

    /// <summary>
    /// Cancellation token from the application run loop.
    /// Use this for async operations that should be cancelled when the app stops.
    /// </summary>
    public CancellationToken CancellationToken { get; }

    /// <summary>
    /// The absolute X coordinate of the mouse event, if this context was created for a mouse binding.
    /// -1 if not applicable (e.g., for keyboard bindings).
    /// </summary>
    public int MouseX { get; }

    /// <summary>
    /// The absolute Y coordinate of the mouse event, if this context was created for a mouse binding.
    /// -1 if not applicable (e.g., for keyboard bindings).
    /// </summary>
    public int MouseY { get; }
    
    private readonly WindowManagerRegistry? _windowManagerRegistry;

    internal InputBindingActionContext(
        FocusRing focusRing, 
        Action? requestStop = null, 
        CancellationToken cancellationToken = default,
        int mouseX = -1,
        int mouseY = -1,
        Action<string>? copyToClipboard = null,
        Action? invalidate = null,
        WindowManagerRegistry? windowManagerRegistry = null,
        TerminalProgramStatusReporter? programStatus = null,
        InputRouterState? routerState = null,
        Hex1bKeyEvent? keyEvent = null)
    {
        _focusRing = focusRing;
        _requestStop = requestStop;
        _copyToClipboard = copyToClipboard;
        _invalidate = invalidate;
        _windowManagerRegistry = windowManagerRegistry;
        _programStatus = programStatus;
        _routerState = routerState;
        KeyEvent = keyEvent;
        CancellationToken = cancellationToken;
        MouseX = mouseX;
        MouseY = mouseY;
    }

    internal void StartKeyHold(Func<InputBindingActionContext, CancellationToken, Task> handler)
    {
        if (_routerState is null || KeyEvent is null)
            throw new InvalidOperationException("Held-key bindings must be executed by the application input router.");
        _routerState.StartKeyHold(KeyEvent, _focusRing, this, handler);
    }

    /// <summary>
    /// Requests the application to stop. The RunAsync call will exit gracefully
    /// after the current frame completes.
    /// </summary>
    public void RequestStop() => _requestStop?.Invoke();

    /// <summary>
    /// Copies the specified text to the system clipboard using the OSC 52 escape sequence.
    /// This works on terminals that support the OSC 52 clipboard protocol (most modern terminals).
    /// </summary>
    /// <param name="text">The text to copy to the clipboard.</param>
    /// <remarks>
    /// OSC 52 is the standard escape sequence for clipboard access:
    /// ESC ] 52 ; c ; &lt;base64-data&gt; ST
    /// 
    /// Not all terminals support OSC 52. Some (like older xterm configurations) may require
    /// explicit enablement. Common terminals with support: iTerm2, Windows Terminal, Alacritty,
    /// kitty, tmux (with set-clipboard on), and others.
    /// </remarks>
    public void CopyToClipboard(string text) => _copyToClipboard?.Invoke(text);

    /// <summary>
    /// Signals that the UI needs to be re-rendered.
    /// </summary>
    /// <remarks>
    /// Call this method after async operations complete that modify widget state.
    /// Without calling Invalidate(), the render loop won't wake up until the next
    /// input event, and your changes won't be visible.
    /// 
    /// This is automatically called by most widget event handlers, but if you're
    /// doing async work in a callback, you should call this when your changes are ready.
    /// </remarks>
    public void Invalidate() => _invalidate?.Invoke();

    /// <summary>
    /// Captures all subsequent input to the specified node.
    /// </summary>
    /// <param name="node">The node that should receive all input until <see cref="ReleaseCapture"/> is called.</param>
    /// <remarks>
    /// While input is captured, normal focused-node binding lookup is bypassed:
    /// the captured node receives input directly via <see cref="Hex1bNode.HandleInput(Hex1bEvent)"/>,
    /// and only bindings marked with <see cref="InputBinding.OverridesCapture"/>
    /// (or registered via <see cref="KeyStepBuilder.OverridesCapture"/>) on any
    /// node in the tree continue to fire. Global bindings still fire as
    /// normal.
    /// 
    /// Call this from a binding handler (typically the one that enters a
    /// modal interaction such as copy mode or a drag operation) and pair
    /// with <see cref="ReleaseCapture"/> when the interaction ends.
    /// </remarks>
    public void CaptureInput(Hex1bNode node) => _focusRing.CaptureInput(node);

    /// <summary>
    /// Releases input capture set via <see cref="CaptureInput(Hex1bNode)"/>,
    /// returning input routing to the normal focused-node behaviour.
    /// </summary>
    public void ReleaseCapture() => _focusRing.ReleaseCapture();

    /// <summary>
    /// Moves focus to the next focusable widget in the ring.
    /// This is the standard way to implement Tab navigation.
    /// </summary>
    /// <returns>True if focus was moved, false if there are no focusables.</returns>
    public bool FocusNext() => _focusRing.FocusNext();

    /// <summary>
    /// Moves focus to the previous focusable widget in the ring.
    /// This is the standard way to implement Shift+Tab navigation.
    /// </summary>
    /// <returns>True if focus was moved, false if there are no focusables.</returns>
    public bool FocusPrevious() => _focusRing.FocusPrevious();

    /// <summary>
    /// Gets the currently focused node, or null if none.
    /// </summary>
    public Hex1bNode? FocusedNode => _focusRing.FocusedNode;

    /// <summary>
    /// Gets all focusable nodes in render order.
    /// </summary>
    public IReadOnlyList<Hex1bNode> Focusables => _focusRing.Focusables;

    /// <summary>
    /// Focuses a specific node if it's in the ring.
    /// </summary>
    /// <returns>True if the node was found and focused.</returns>
    public bool Focus(Hex1bNode node) => _focusRing.Focus(node);
    
    /// <summary>
    /// Focuses the first node in the ring that matches the predicate.
    /// </summary>
    /// <param name="predicate">A function that returns true for the node to focus.</param>
    /// <returns>True if a matching node was found and focused, false otherwise.</returns>
    public bool FocusWhere(Func<Hex1bNode, bool> predicate) => _focusRing.FocusWhere(predicate);
    
    /// <summary>
    /// Gets the popup stack for the nearest popup host (typically a ZStack) in the focused node's ancestry.
    /// Use this to push popups, menus, and dialogs from event handlers.
    /// The root ZStack automatically provides a PopupStack, so this is never null within a Hex1bApp.
    /// </summary>
    /// <example>
    /// <code>
    /// ctx.Button("File")
    ///    .OnClick(ctx => ctx.Popups.Push(() => BuildFileMenu()));
    /// </code>
    /// </example>
    public PopupStack Popups => FindNearestPopupHost()?.Popups 
        ?? throw new InvalidOperationException("No popup host found. Ensure code runs within a Hex1bApp context.");
    
    /// <summary>
    /// Gets the notification stack for the nearest notification host (typically a NotificationPanel) in the focused node's ancestry.
    /// Use this to post notifications from event handlers.
    /// </summary>
    /// <example>
    /// <code>
    /// ctx.Button("Save")
    ///    .OnClick(e => {
    ///        SaveFile();
    ///        e.Notifications.Post(new Notification("Saved", "File saved successfully"));
    ///    });
    /// </code>
    /// </example>
    /// <exception cref="InvalidOperationException">Thrown if no notification host is found in the tree.</exception>
    public NotificationStack Notifications => FindNearestNotificationHost()?.Notifications
        ?? throw new InvalidOperationException("No notification host found. Add a NotificationPanel to your widget tree.");
    
    /// <summary>
    /// Tries to get the notification stack, returning null if no notification host is found.
    /// Use this when notifications are optional and you don't want an exception.
    /// </summary>
    public NotificationStack? TryGetNotifications() => FindNearestNotificationHost()?.Notifications;
    
    private IPopupHost? FindNearestPopupHost()
    {
        // Walk from the focused node up the parent chain to find the nearest popup host
        Hex1bNode? current = FocusedNode;
        while (current != null)
        {
            if (current is IPopupHost host)
            {
                return host;
            }
            current = current.Parent;
        }
        return null;
    }
    
    private INotificationHost? FindNearestNotificationHost()
    {
        // Walk from the focused node up the parent chain to find the nearest notification host
        Hex1bNode? current = FocusedNode;
        while (current != null)
        {
            if (current is INotificationHost host)
            {
                return host;
            }
            current = current.Parent;
        }
        return null;
    }

    /// <summary>
    /// Gets the window manager for managing floating windows.
    /// </summary>
    /// <remarks>
    /// <para>
    /// When a single WindowPanel exists (named or unnamed), this returns its manager.
    /// When multiple WindowPanels exist, use the indexer <see cref="this[string]"/> to specify which panel.
    /// </para>
    /// </remarks>
    /// <example>
    /// <code>
    /// ctx.Button("Settings")
    ///    .OnClick(e => e.Windows.Open(
    ///        "settings",
    ///        "Settings",
    ///        () => BuildSettingsContent()
    ///    ));
    /// </code>
    /// </example>
    /// <exception cref="InvalidOperationException">
    /// Thrown if no WindowPanel is registered, or multiple panels exist without specifying a name.
    /// </exception>
    public WindowManager Windows => _windowManagerRegistry?.Default
        ?? FindNearestWindowHost()?.Windows
        ?? throw new InvalidOperationException("No WindowPanel found. Add a WindowPanel to your widget tree.");

    /// <summary>
    /// Gets the window manager for a named WindowPanel.
    /// </summary>
    /// <param name="name">The name of the WindowPanel.</param>
    /// <exception cref="InvalidOperationException">Thrown if no panel with the given name exists.</exception>
    /// <example>
    /// <code>
    /// // With named panels:
    /// ctx.WindowPanel("editor");
    /// ctx.WindowPanel("preview");
    /// 
    /// // Access specific panel:
    /// e.Windows["editor"].Open(...);
    /// </code>
    /// </example>
    public WindowManager this[string name] => _windowManagerRegistry?[name]
        ?? throw new InvalidOperationException($"No WindowPanel named '{name}' found.");

    /// <summary>
    /// Tries to get the default window manager, returning null if not available.
    /// </summary>
    public WindowManager? TryGetWindows() => _windowManagerRegistry?.TryGetDefault() 
        ?? FindNearestWindowHost()?.Windows;

    /// <summary>
    /// Tries to get a named window manager, returning null if not found.
    /// </summary>
    public WindowManager? TryGetWindows(string name) => _windowManagerRegistry?.TryGet(name);

    private IWindowHost? FindNearestWindowHost()
    {
        // Walk from the focused node up the parent chain to find the nearest window host
        Hex1bNode? current = FocusedNode;
        while (current != null)
        {
            if (current is IWindowHost host)
            {
                return host;
            }
            current = current.Parent;
        }
        return null;
    }
}
