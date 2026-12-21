using System.Collections.Concurrent;
using System.Diagnostics;
using Hex1b.Input;
using Hex1b.Layout;
using Hex1b.Surfaces;
using Hex1b.Theming;
using Hex1b.Widgets;

namespace Hex1b;

public abstract class Hex1bNode
{
    // --- Type name cache for auto-generated metric names ---
    private static readonly ConcurrentDictionary<Type, string> s_typeNameSuffixCache = new();
    private static long s_subtreeRenderVersionCounter;

    /// <summary>
    /// The bounds assigned to this node after layout.
    /// </summary>
    public Rect Bounds { get; set; }
    
    // --- Diagnostic timing fields (zero-alloc, opt-in) ---
    // These store raw Stopwatch ticks to avoid allocations.
    // Only written when diagnostic timing is enabled via WithDiagnostics().
    
    /// <summary>
    /// Duration of the last reconciliation for this node, in Stopwatch ticks.
    /// </summary>
    internal long DiagReconcileTicks { get; set; }
    
    /// <summary>
    /// Duration of the last render for this node, in Stopwatch ticks.
    /// </summary>
    internal long DiagRenderTicks { get; set; }
    
    /// <summary>
    /// Absolute Stopwatch timestamp of when this node was last rendered.
    /// </summary>
    internal long DiagLastRenderedTimestamp { get; set; }

    // --- Per-node metrics fields ---

    /// <summary>
    /// The metrics instance for this node. Set during reconciliation when per-node metrics are enabled.
    /// </summary>
    internal Diagnostics.Hex1bMetrics? Metrics { get; set; }

    /// <summary>
    /// User-assigned or auto-generated metric name segment for this node.
    /// Combined with ancestor names to form the hierarchical metric path.
    /// </summary>
    public string? MetricName { get; internal set; }

    /// <summary>
    /// The child index of this node within its parent, used for auto-generated metric names.
    /// </summary>
    internal int MetricChildIndex { get; set; }

    private string? _cachedMetricPath;
    private TerminalCapabilities _terminalCapabilities = TerminalCapabilities.Minimal;

    /// <summary>
    /// Gets the terminal capabilities used for layout and input-tree decisions.
    /// </summary>
    protected TerminalCapabilities TerminalCapabilities => _terminalCapabilities;

    internal void SetTerminalCapabilities(TerminalCapabilities capabilities)
    {
        ArgumentNullException.ThrowIfNull(capabilities);

        if (_terminalCapabilities != capabilities)
        {
            _terminalCapabilities = capabilities;
            OnTerminalCapabilitiesChanged();
        }

        foreach (var child in GetChildren())
        {
            child.SetTerminalCapabilities(capabilities);
        }
    }

    /// <summary>
    /// Called when terminal capabilities change.
    /// </summary>
    protected virtual void OnTerminalCapabilitiesChanged()
    {
    }

    /// <summary>
    /// Gets the hierarchical metric path for this node, composed from ancestor MetricName values.
    /// Lazily computed and cached — invalidated when MetricName or parent changes.
    /// </summary>
    internal string GetMetricPath()
    {
        if (_cachedMetricPath != null) return _cachedMetricPath;
        _cachedMetricPath = BuildMetricPath();
        return _cachedMetricPath;
    }

    /// <summary>
    /// Invalidates the cached metric path. Called when MetricName or parent changes.
    /// </summary>
    internal void InvalidateMetricPath()
    {
        if (_cachedMetricPath == null) return;
        _cachedMetricPath = null;
        // Invalidate children too since they include our segment
        foreach (var child in GetChildren())
        {
            child.InvalidateMetricPath();
        }
    }

    private string BuildMetricPath()
    {
        // Collect segments walking up the parent chain
        var segments = new List<string>();
        var current = this;
        while (current != null)
        {
            segments.Add(current.GetMetricSegment());
            current = current.Parent;
        }
        segments.Reverse();
        return string.Join('.', segments);
    }

    private string GetMetricSegment()
    {
        if (MetricName != null) return MetricName;
        // Auto-generate: TypeSuffix[childIndex]
        var typeSuffix = GetTypeSuffix(GetType());
        return $"{typeSuffix}[{MetricChildIndex}]";
    }

    private static string GetTypeSuffix(Type type)
    {
        return s_typeNameSuffixCache.GetOrAdd(type, static t =>
        {
            var name = t.Name;
            // Strip "Node" suffix for cleaner metric paths
            if (name.EndsWith("Node", StringComparison.Ordinal))
                name = name[..^4];
            // Strip generic arity suffix (e.g., ColumnChartNode`1 → ColumnChart)
            var backtickIndex = name.IndexOf('`');
            if (backtickIndex >= 0)
                name = name[..backtickIndex];
            return name;
        });
    }
    
    /// <summary>
    /// The bounds of this node's actual content for hit testing purposes.
    /// Defaults to <see cref="Bounds"/>. Override for nodes that position content
    /// within a larger layout area (e.g., AnchoredNode).
    /// </summary>
    public virtual Rect ContentBounds => Bounds;

    /// <summary>
    /// The bounds from the previous frame, used for dirty region tracking.
    /// Before the first arrange, this will be an empty rect at (0,0).
    /// </summary>
    public Rect PreviousBounds { get; private set; }

    /// <summary>
    /// Bounds of child nodes that were removed during reconciliation.
    /// These regions need to be cleared to avoid visual artifacts.
    /// Cleared after each render frame by the framework.
    /// </summary>
    internal List<Rect>? OrphanedChildBounds { get; private set; }

    /// <summary>
    /// Adds the bounds of a removed child node to the orphaned bounds list.
    /// Call this during reconciliation when a child is removed from the tree.
    /// </summary>
    /// <param name="bounds">The bounds of the removed child.</param>
    internal void AddOrphanedChildBounds(Rect bounds)
    {
        if (bounds.Width <= 0 || bounds.Height <= 0) return;
        OrphanedChildBounds ??= new List<Rect>();
        OrphanedChildBounds.Add(bounds);
        MarkDirty(); // Container needs re-render to clear orphaned regions
    }

    /// <summary>
    /// Clears the list of orphaned child bounds after they've been processed.
    /// Called by the framework after clearing dirty regions.
    /// </summary>
    internal void ClearOrphanedChildBounds()
    {
        OrphanedChildBounds?.Clear();
    }

    /// <summary>
    /// Whether this node needs to be re-rendered.
    /// New nodes start dirty. The framework clears this after each render frame.
    /// </summary>
    /// <remarks>
    /// This flag is automatically managed by the framework:
    /// <list type="bullet">
    ///   <item>New nodes are created with IsDirty = true</item>
    ///   <item>Nodes are marked dirty when their bounds change during Arrange()</item>
    ///   <item>The framework calls ClearDirty() on all nodes after rendering</item>
    /// </list>
    /// Widget authors can call MarkDirty() for internal state changes that don't
    /// flow through reconciliation (e.g., animation timers, cursor blink).
    /// </remarks>
    public bool IsDirty { get; private set; } = true;
    
    /// <summary>
    /// Cached rendered surface for this node. When not null and the node is not dirty,
    /// the framework can composite this surface instead of re-rendering.
    /// </summary>
    /// <remarks>
    /// This cache is automatically managed by SurfaceRenderContext.RenderChild():
    /// <list type="bullet">
    ///   <item>After rendering, the result is stored here</item>
    ///   <item>When the node is not dirty, this cached surface is used</item>
    ///   <item>MarkDirty() invalidates the cache</item>
    ///   <item>Bounds changes invalidate the cache</item>
    /// </list>
    /// </remarks>
    internal Surface? CachedSurface { get; set; }

    /// <summary>
    /// Optional cache-eligibility predicate copied from the widget declaration.
    /// Returning <c>false</c> forces a cache miss for this subtree.
    /// </summary>
    internal Func<RenderCacheContext, bool>? CachePredicate { get; set; }

    /// <summary>
    /// A retained child surface that survives <see cref="InvalidateCache"/> so the
    /// next render miss can reuse the same backing array instead of allocating a
    /// fresh (often LOH-sized, 64-bytes-per-cell) surface every frame. Cleared
    /// when the node's bounds change or the buffer dimensions otherwise no longer
    /// match what the renderer needs.
    /// </summary>
    internal Surface? RenderBuffer { get; set; }
     
    /// <summary>
    /// When set to a non-default color, RenderChild will fill all transparent backgrounds
    /// and empty cells on this node's surface with the specified color after rendering.
    /// This prevents background bleed-through from layers below in composited rendering.
    /// </summary>
    internal Hex1bColor FillBackground { get; set; } = Hex1bColor.Default;
    
    /// <summary>
    /// The bounds that were used when the cached surface was created.
    /// If bounds change, the cache is invalid even if IsDirty is false.
    /// </summary>
    internal Rect CachedBounds { get; set; }

    /// <summary>
    /// Most recent dirty version for this node/subtree.
    /// Updated whenever this node or any descendant is marked dirty.
    /// </summary>
    internal long SubtreeRenderVersion { get; private set; }

    /// <summary>
    /// Dirty version captured when this node's cached surface was produced.
    /// </summary>
    internal long CachedSubtreeRenderVersion { get; set; } = -1;

    /// <summary>
    /// Marks this node as needing re-rendering.
    /// Call this when internal state changes that don't flow through widget reconciliation.
    /// </summary>
    /// <example>
    /// <code>
    /// // In a custom node with a blinking cursor:
    /// private void OnBlinkTimer()
    /// {
    ///     _cursorVisible = !_cursorVisible;
    ///     MarkDirty();
    /// }
    /// </code>
    /// </example>
    public void MarkDirty()
    {
        IsDirty = true;
        InvalidateCache();

        var version = System.Threading.Interlocked.Increment(ref s_subtreeRenderVersionCounter);
        for (Hex1bNode? current = this; current is not null; current = current.Parent)
        {
            current.SubtreeRenderVersion = version;
        }
    }
    
    /// <summary>
    /// Invalidates the cached surface for this node.
    /// Called automatically by MarkDirty() and when bounds change.
    /// </summary>
    internal void InvalidateCache()
    {
        // Retain the previously cached surface as a reusable render buffer so the
        // next cache miss can render into it without allocating a fresh surface
        // (which for any reasonably sized node lives on the LOH).
        if (CachedSurface is not null)
            RenderBuffer = CachedSurface;
        CachedSurface = null;
        CachedSubtreeRenderVersion = -1;
    }

    /// <summary>
    /// Clears the dirty flag after rendering. Called by the framework.
    /// </summary>
    /// <remarks>
    /// Nodes with asynchronous content (like TerminalNode) can override this
    /// to prevent clearing the dirty flag if new content arrived during render.
    /// </remarks>
    internal virtual void ClearDirty()
    {
        IsDirty = false;
    }

    /// <summary>
    /// Inherits bounds from a replaced node for proper dirty region clearing.
    /// When a node is replaced by a different type, we need to know the old bounds
    /// to clear the region previously occupied by the old node.
    /// </summary>
    /// <param name="replacedNode">The node being replaced.</param>
    internal void InheritBoundsFromReplacedNode(Hex1bNode replacedNode)
    {
        // Set Bounds to the replaced node's Bounds so that when Arrange() is called,
        // it will copy this to PreviousBounds before setting the new Bounds.
        // This ensures ClearDirtyRegions knows to clear the old region.
        Bounds = replacedNode.Bounds;
    }

    /// <summary>
    /// The parent node in the tree (set during reconciliation).
    /// </summary>
    public Hex1bNode? Parent { get; set; }

    /// <summary>
    /// Optional callback to configure bindings for this node.
    /// Set from the widget's InputBindings() call.
    /// </summary>
    internal Action<InputBindingsBuilder>? BindingsConfigurator { get; set; }

    /// <summary>
    /// Callback that wakes the render loop for async/background updates.
    /// Set by Hex1bApp during reconciliation. Call after MarkDirty() when
    /// the change originates outside the input→render cycle (e.g., LSP notifications).
    /// </summary>
    internal Action? AppInvalidate { get; set; }

    /// <summary>
    /// Configures the default input bindings for this node type.
    /// Override in derived classes to add default key bindings.
    /// These bindings can be inspected and modified by the user's callback.
    /// </summary>
    /// <param name="bindings">The builder to add bindings to.</param>
    public virtual void ConfigureDefaultBindings(InputBindingsBuilder bindings)
    {
        // Base implementation does nothing - leaf nodes have no default bindings
    }

    /// <summary>
    /// Builds the complete set of bindings for this node.
    /// Called during input routing to get the trie for this node's layer.
    /// </summary>
    internal InputBindingsBuilder BuildBindings(bool includeHeldBindings = true)
    {
        var builder = new InputBindingsBuilder { IncludeHeldBindings = includeHeldBindings };
        ConfigureDefaultBindings(builder);
        BindingsConfigurator?.Invoke(builder);
        return builder;
    }

    /// <summary>
    /// Hint for how this node should be sized horizontally within its parent.
    /// Used by HStack to distribute width among children.
    /// </summary>
    public SizeHint? WidthHint { get; set; }

    /// <summary>
    /// Hint for how this node should be sized vertically within its parent.
    /// Used by VStack to distribute height among children.
    /// </summary>
    public SizeHint? HeightHint { get; set; }

    /// <summary>
    /// The widget that was last reconciled to produce this node.
    /// Used by float anchor resolution to find nodes for nested anchor widgets.
    /// </summary>
    internal Hex1bWidget? ReconcileSourceWidget { get; set; }

    /// <summary>
    /// Measures the desired size of this node given the constraints.
    /// When per-node metrics are enabled, records the duration.
    /// Subclasses override <see cref="MeasureCore"/> to implement measuring logic.
    /// </summary>
    public Size Measure(Constraints constraints)
    {
        var metrics = Metrics;
        if (metrics?.NodeMeasureDuration != null)
        {
            var start = Stopwatch.GetTimestamp();
            var result = MeasureCore(constraints);
            var elapsed = Stopwatch.GetElapsedTime(start);
            metrics.NodeMeasureDuration.Record(elapsed.TotalMilliseconds, new KeyValuePair<string, object?>("node", GetMetricPath()));
            return result;
        }
        return MeasureCore(constraints);
    }

    /// <summary>
    /// Override this method to implement measuring logic for this node.
    /// </summary>
    protected abstract Size MeasureCore(Constraints constraints);

    /// <summary>
    /// Assigns final bounds to this node and arranges children.
    /// When per-node metrics are enabled, records the duration.
    /// Subclasses override <see cref="ArrangeCore"/> to implement arranging logic.
    /// Call <c>base.ArrangeCore(bounds)</c> to save bounds and mark dirty on change.
    /// </summary>
    public void Arrange(Rect bounds)
    {
        var metrics = Metrics;
        if (metrics?.NodeArrangeDuration != null)
        {
            var start = Stopwatch.GetTimestamp();
            ArrangeCore(bounds);
            var elapsed = Stopwatch.GetElapsedTime(start);
            metrics.NodeArrangeDuration.Record(elapsed.TotalMilliseconds, new KeyValuePair<string, object?>("node", GetMetricPath()));
            return;
        }
        ArrangeCore(bounds);
    }

    /// <summary>
    /// Override this method to implement arranging logic for this node.
    /// The base implementation saves previous bounds, marks dirty on change, and sets bounds.
    /// </summary>
    protected virtual void ArrangeCore(Rect bounds)
    {
        PreviousBounds = Bounds;
        
        // Mark dirty if position or size changed
        if (Bounds != bounds)
        {
            MarkDirty();
        }
        
        Bounds = bounds;
    }

    /// <summary>
    /// Renders the node to the given context.
    /// </summary>
    public abstract void Render(Hex1bRenderContext context);

    /// <summary>
    /// Handles an input event (after bindings have been checked).
    /// Override this in nodes to handle input that wasn't matched by any binding.
    /// </summary>
    /// <param name="inputEvent">The input event to handle (keyboard or mouse).</param>
    /// <returns>Handled if the input was consumed, NotHandled otherwise.</returns>
    /// <remarks>
    /// <para>
    /// This method receives both keyboard events (<see cref="Hex1bKeyEvent"/>) and mouse events
    /// (<see cref="Hex1bMouseEvent"/>). For mouse events, the coordinates are local to this node's
    /// bounds (0,0 is top-left of node).
    /// </para>
    /// <para>
    /// For keyboard events, this is called after input bindings have been checked and no binding matched.
    /// For mouse events, this is called for all mouse actions (move, drag, scroll, etc.) when the mouse
    /// is within this node's bounds and the node is focused.
    /// </para>
    /// </remarks>
    public virtual InputResult HandleInput(Hex1bEvent inputEvent) => InputResult.NotHandled;

    /// <summary>
    /// Handles a mouse click event (after mouse bindings have been checked).
    /// Override this in nodes to handle clicks that weren't matched by any mouse binding.
    /// The coordinates in the event are local to this node's bounds (0,0 is top-left of node).
    /// </summary>
    /// <param name="localX">The X coordinate relative to this node's bounds.</param>
    /// <param name="localY">The Y coordinate relative to this node's bounds.</param>
    /// <param name="mouseEvent">The original mouse event (with absolute coordinates).</param>
    /// <returns>Handled if the click was consumed, NotHandled otherwise.</returns>
    /// <remarks>
    /// This method is specifically for click events that trigger focus changes.
    /// For general mouse handling (move, drag, scroll), override <see cref="HandleInput(Hex1bEvent)"/>.
    /// </remarks>
    public virtual InputResult HandleMouseClick(int localX, int localY, Hex1bMouseEvent mouseEvent) => InputResult.NotHandled;

    /// <summary>
    /// Handles a bracketed paste event asynchronously.
    /// Override this in nodes that can consume pasted content (e.g., text editors, file drop zones).
    /// </summary>
    /// <param name="pasteEvent">The paste event containing a streaming <see cref="PasteContext"/>.</param>
    /// <returns>
    /// <see cref="InputResult.Handled"/> if the paste was consumed, 
    /// <see cref="InputResult.NotHandled"/> to bubble the paste to ancestor nodes.
    /// </returns>
    /// <remarks>
    /// <para>
    /// When a node returns <see cref="InputResult.Handled"/>, the paste handler should consume 
    /// the <see cref="PasteContext"/> by reading from it (e.g., via <see cref="PasteContext.ReadToEndAsync"/>).
    /// The handler runs as a concurrent task — the render loop continues during paste processing.
    /// </para>
    /// <para>
    /// If no node in the focus path handles the paste, the <see cref="PasteContext"/> is disposed.
    /// </para>
    /// </remarks>
    public virtual Task<InputResult> HandlePasteAsync(Hex1bPasteEvent pasteEvent) => Task.FromResult(InputResult.NotHandled);

    internal virtual Task<InputResult> HandlePasteAsync(
        Hex1bPasteEvent pasteEvent, InputBindingActionContext actionContext)
        => HandlePasteAsync(pasteEvent);

    /// <summary>
    /// Returns true if this node can receive focus.
    /// </summary>
    public virtual bool IsFocusable => false;

    /// <summary>
    /// Gets the preferred cursor shape when the mouse is over this node.
    /// Override this to customize cursor appearance (e.g., text input uses a bar cursor).
    /// </summary>
    public virtual CursorShape PreferredCursorShape => CursorShape.SteadyBlock;

    /// <summary>
    /// Gets or sets whether this node is currently focused.
    /// Only meaningful for focusable nodes (where IsFocusable is true).
    /// </summary>
    public virtual bool IsFocused { get => false; set { } }

    /// <summary>
    /// Gets or sets whether the mouse is currently hovering over this node.
    /// Set by Hex1bApp based on mouse position during each frame.
    /// Only set on focusable nodes (tracked via FocusRing hit testing).
    /// </summary>
    public virtual bool IsHovered { get => false; set { } }

    /// <summary>
    /// Called whenever the mouse moves while this node is the hovered (hit-tested) node,
    /// even if <see cref="IsHovered"/> doesn't change. Nodes that style themselves
    /// based on the mouse's position within their bounds (e.g. a list highlighting
    /// the row under the cursor) override this and mark themselves dirty when the
    /// derived state changes. Coordinates are absolute (screen-space), not local.
    /// </summary>
    /// <param name="mouseX">Absolute X coordinate of the cursor.</param>
    /// <param name="mouseY">Absolute Y coordinate of the cursor.</param>
    public virtual void OnHoverMove(int mouseX, int mouseY) { }

    /// <summary>
    /// Syncs internal focus tracking to match the current IsFocused state of child nodes.
    /// Called after externally setting focus on a child node.
    /// Container nodes should override this to update their internal focus index.
    /// </summary>
    public virtual void SyncFocusIndex() { }

    /// <summary>
    /// Returns true if this node manages focus for its children.
    /// When a parent manages focus, child containers should NOT set initial focus themselves.
    /// Container nodes like SplitterNode should override this to return true.
    /// </summary>
    public virtual bool ManagesChildFocus => false;

    /// <summary>
    /// Gets all focusable nodes in this subtree (including this node if focusable).
    /// </summary>
    public virtual IEnumerable<Hex1bNode> GetFocusableNodes()
    {
        if (IsFocusable)
        {
            yield return this;
        }
    }

    /// <summary>
    /// Gets the direct children of this node for structural tree traversal.
    /// Container nodes should override this to return their children.
    /// </summary>
    public virtual IEnumerable<Hex1bNode> GetChildren() => [];

    /// <summary>
    /// Gets the direct children that currently participate in input routing.
    /// Defaults to all structural children.
    /// </summary>
    internal virtual IEnumerable<Hex1bNode> GetInputChildren() => GetChildren();

    /// <summary>
    /// Gets the bounds used for mouse hit testing.
    /// By default, returns the full Bounds. Override in nodes where only a portion
    /// of the bounds should respond to clicks (e.g., SplitterNode's divider).
    /// </summary>
    public virtual Rect HitTestBounds => Bounds;
    
    /// <summary>
    /// Checks if this node or any of its descendants need rendering.
    /// Used to determine if a subtree can be skipped entirely.
    /// </summary>
    public bool NeedsRender()
    {
        if (IsDirty) return true;
        
        foreach (var child in GetChildren())
        {
            if (child.NeedsRender()) return true;
        }
        
        return false;
    }
}
