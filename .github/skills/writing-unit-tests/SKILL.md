---
name: writing-unit-tests
description: Guidelines for writing unit tests in the Hex1b TUI library. Use when creating new tests for widgets, nodes, or terminal functionality.
---

# Writing Unit Tests Skill

This skill provides guidelines for AI agents writing unit tests for the Hex1b TUI library. It outlines the preferred testing approach, patterns, and anti-patterns to avoid. Tests use MSTest 4 with `MSTest.Sdk/4.2.3`, `OutputType=Exe`, and Microsoft.Testing.Platform (MTP). `global.json` configures `dotnet test` to use MTP; test projects can also run in executable mode with `dotnet run --project tests/SomeProject/`.

## Core Philosophy

1. **Prefer full terminal stack testing** - Use `Hex1bTerminal.CreateBuilder()` to create complete terminal environments
2. **Use `.WithHex1bApp()`** for TUI functionality tests - This wires up the full app lifecycle
3. **Keep tests simple and linear** - Avoid excessive abstractions; repeating patterns are beneficial for AI agents
4. **Assert on visual behavior** - Use `CellPatternSearcher` and color assertions for render verification
5. **Update this skill** when discovering new patterns - Build the body of knowledge as part of PRs

## When to Use Full Stack vs Isolation

| Test Type | Approach |
|-----------|----------|
| Widget behavior, layout, rendering | Full stack with `Hex1bTerminal.CreateBuilder()` |
| Input handling, focus navigation | Full stack with `WithHex1bApp()` |
| Low-level APIs (Surface, SurfaceCell) | Test in isolation (dependencies of Hex1bApp) |
| Color/theme verification | Full stack with snapshot color assertions |

---

## Standard Test Structure

### Full Stack Integration Test

Test files import `Microsoft.VisualStudio.TestTools.UnitTesting`. The `Hex1b.Testing` namespace is global-using'd via `Directory.Build.props` for helpers such as `TestSeq`. For test output, add `public TestContext TestContext { get; set; } = null!;` and call `TestContext.WriteLine(...)`. Suppressed MSTest analyzers are MSTEST0014, MSTEST0030, MSTEST0032, and MSTEST0057.

This is the **preferred pattern** for most tests:

```csharp
using Microsoft.VisualStudio.TestTools.UnitTesting;

[TestClass]
public class WidgetNameTests
{
    [TestMethod]
    public async Task WidgetName_Scenario_ExpectedBehavior()
    {
        // Arrange - Build the terminal with the app
        await using var terminal = Hex1bTerminal.CreateBuilder()
            .WithHex1bApp((app, options) => ctx => new VStackWidget([
                new TextBlockWidget("Hello"),
                new ButtonWidget("Click Me")
            ]))
            .WithHeadless()
            .WithDimensions(80, 24)
            .Build();

        // Act & Assert - Use input sequencer with WaitUntil
        var snapshot = await new Hex1bTerminalInputSequenceBuilder()
            .WaitUntil(s => s.ContainsText("Hello"), TimeSpan.FromSeconds(2), "initial render")
            .Down()  // Navigate to button
            .WaitUntil(s => s.ContainsText("> Click Me"), TimeSpan.FromSeconds(2), "button focused")
            .Capture("focused-button")
            .Ctrl().Key(Hex1bKey.C)
            .Build()
            .ApplyWithCaptureAsync(terminal, TestContext.Current.CancellationToken);

        // Assert (often redundant if WaitUntil already verified)
        Assert.IsTrue(snapshot.ContainsText("> Click Me"));
    }
}
```

### Key Elements

1. **`await using var terminal`** - Ensures proper disposal
2. **`.WithHeadless()`** - No actual terminal output (CI-safe)
3. **`.WithDimensions(80, 24)`** - Explicit terminal size
4. **`WaitUntil` before assertions** - Prevents timing issues
5. **`.Capture("name")`** - Saves SVG/HTML for debugging
6. **`Ctrl().Key(Hex1bKey.C)`** - Clean exit

---

## Input Sequencing Patterns

### Basic Navigation

```csharp
await new Hex1bTerminalInputSequenceBuilder()
    .WaitUntil(s => s.ContainsText("Item 1"), TimeSpan.FromSeconds(2), "list rendered")
    .Down()
    .WaitUntil(s => s.ContainsText("> Item 2"), TimeSpan.FromSeconds(2), "moved to item 2")
    .Down()
    .WaitUntil(s => s.ContainsText("> Item 3"), TimeSpan.FromSeconds(2), "moved to item 3")
    .Capture("navigation-result")
    .Ctrl().Key(Hex1bKey.C)
    .Build()
    .ApplyWithCaptureAsync(terminal, TestContext.Current.CancellationToken);
```

### Text Input

```csharp
await new Hex1bTerminalInputSequenceBuilder()
    .WaitUntil(s => s.ContainsText("Name:"), TimeSpan.FromSeconds(2), "form rendered")
    .Type("John Doe")
    .WaitUntil(s => s.ContainsText("John Doe"), TimeSpan.FromSeconds(2), "text entered")
    .Capture("text-input")
    .Ctrl().Key(Hex1bKey.C)
    .Build()
    .ApplyWithCaptureAsync(terminal, TestContext.Current.CancellationToken);
```

### Keyboard Shortcuts

```csharp
await new Hex1bTerminalInputSequenceBuilder()
    .WaitUntil(s => s.ContainsText("Ready"), TimeSpan.FromSeconds(2), "app ready")
    .Ctrl().Key(Hex1bKey.S)  // Ctrl+S
    .WaitUntil(s => s.ContainsText("Saved"), TimeSpan.FromSeconds(2), "save completed")
    .Capture("after-save")
    .Ctrl().Key(Hex1bKey.C)
    .Build()
    .ApplyWithCaptureAsync(terminal, TestContext.Current.CancellationToken);
```

---

## Visual Assertion Patterns

### Using CellPatternSearcher

For precise cell-level assertions:

```csharp
// Find a specific character
var pattern = new CellPatternSearcher().Find('█');
var result = pattern.Search(snapshot);
Assert.IsTrue(result.HasMatches);
Assert.AreEqual(expectedX, result.First!.Start.X);

// Find with regex pattern
var pattern = new CellPatternSearcher().FindPattern(@"Count:\s*\d+");
var result = pattern.Search(snapshot);
Assert.IsTrue(result.HasMatches);

// Find with predicate
var pattern = new CellPatternSearcher()
    .Find(ctx => char.IsDigit(ctx.Cell.Character[0]));
var result = pattern.Search(snapshot);
Assert.AreEqual(3, result.Count);
```

### Color Assertions

For verifying themed/styled output:

```csharp
// Check if any cell has a specific background color
Assert.IsTrue(snapshot.HasBackgroundColor(Hex1bColor.FromRgb(0, 100, 200)),
    "Button should have blue background");

// Check if any cell has a specific foreground color
Assert.IsTrue(snapshot.HasForegroundColor(Hex1bColor.FromRgb(255, 255, 255)),
    "Text should be white");

// Get color at specific position
var bgColor = snapshot.GetBackgroundColor(10, 5);
Assert.AreEqual(Hex1bColor.FromRgb(255, 0, 0), bgColor);

// Check uniform row background
Assert.IsTrue(snapshot.HasUniformBackgroundColor(0, Hex1bColor.FromRgb(50, 50, 50)),
    "Header row should have dark background");
```

### Available Color Extension Methods

| Method | Purpose |
|--------|---------|
| `HasBackgroundColor()` | Any cell has a background color |
| `HasBackgroundColor(Hex1bColor)` | Any cell has specific background |
| `HasForegroundColor()` | Any cell has a foreground color |
| `HasForegroundColor(Hex1bColor)` | Any cell has specific foreground |
| `GetBackgroundColor(x, y)` | Get background at position |
| `GetForegroundColor(x, y)` | Get foreground at position |
| `HasUniformBackgroundColor(y, color)` | All cells in row have same background |
| `VisualizeBackgroundColors()` | Debug helper with visual representation |

---

## Anti-Patterns to Avoid

> **📘 See the `test-fixer` skill** for detailed diagnosis and fixes when tests become flaky.

### ❌ Insufficient WaitUntil Conditions (Partial Render)

```csharp
// BROKEN: Waits for partial content, but rest of screen may not be rendered
await new Hex1bTerminalInputSequenceBuilder()
    .WaitUntil(s => s.ContainsText("Header"), TimeSpan.FromSeconds(2))  // ❌ Only checks header
    .Capture("screen")
    .Build()
    .ApplyAsync(terminal, ct);

// Assertion on footer may fail - it wasn't part of the WaitUntil!
Assert.IsTrue(snapshot.ContainsText("Footer"));
```

**Problem**: Rendering is inherently async. Finding "Header" doesn't guarantee "Footer" has rendered yet. This is especially problematic when testing other terminal frameworks (like Spectre Console) which may drop input if they're not ready to receive it.

**Fix**: Over-specify the `WaitUntil` condition to ensure everything you need is present:

```csharp
// ✅ Wait for ALL content you'll assert on
await new Hex1bTerminalInputSequenceBuilder()
    .WaitUntil(s => s.ContainsText("Header") && s.ContainsText("Footer"), 
               TimeSpan.FromSeconds(2), "full screen rendered")
    .Capture("screen")
    .Build()
    .ApplyAsync(terminal, ct);
```

**Guideline**: If you're going to assert on specific screen content, include it in the `WaitUntil` condition. Don't assume the rest of the screen is ready just because one part appeared.

### ❌ Snapshot After Exit

```csharp
// BROKEN: Snapshot taken AFTER Ctrl+C clears the buffer
var snapshot = await new Hex1bTerminalInputSequenceBuilder()
    .WaitUntil(s => s.ContainsText("Hello"), TimeSpan.FromSeconds(2))
    .Capture("final")
    .Ctrl().Key(Hex1bKey.C)  // Buffer may be cleared before snapshot!
    .Build()
    .ApplyWithCaptureAsync(terminal, ct);

Assert.IsTrue(snapshot.ContainsText("Hello"));  // ❌ May fail on Linux CI
```

**Fix**: The `WaitUntil` already verified the content. If you need to assert, the `WaitUntil` serves as the assertion.

### ❌ Missing WaitUntil After Action

```csharp
// BROKEN: No wait for render after Down()
await new Hex1bTerminalInputSequenceBuilder()
    .WaitUntil(s => s.ContainsText("Item 1"), TimeSpan.FromSeconds(2))
    .Down()
    .Capture("after-down")  // ❌ Render may not be complete!
    .Ctrl().Key(Hex1bKey.C)
    .Build()
    .ApplyAsync(terminal, ct);
```

**Fix**: Always add `WaitUntil` after any action that changes state:

```csharp
.Down()
.WaitUntil(s => s.ContainsText("> Item 2"), TimeSpan.FromSeconds(2), "moved down")
.Capture("after-down")
```

### ❌ Task.Delay for Async Events

```csharp
// BROKEN: Fixed delay may not be long enough on slow CI
await terminal.SendKeyAsync(Hex1bKey.Enter);
await Task.Delay(100);  // ❌ Arbitrary delay
Assert.IsTrue(eventFired);
```

**Fix**: Use `TaskCompletionSource` to signal completion:

```csharp
var eventSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

// In event handler:
eventSignal.TrySetResult();

// In test:
await eventSignal.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);
```

### ❌ Over-Abstracted Test Helpers

```csharp
// AVOID: Too many layers of abstraction
var result = await TestHelpers.CreateTerminalAndRunScenario(
    widgets: WidgetFactory.CreateStandardList(),
    actions: ActionBuilder.NavigateAndSelect(3),
    assertions: AssertionBuilder.SelectedItem("Item 3")
);
```

**Prefer**: Simple, linear, self-contained tests. Repetition is acceptable and helps AI agents understand patterns.

---

## Presentation Escape Timeout Tests

Use queued in-memory presentation reads with `Hex1bAppWorkloadAdapter`. Observe
the escape timer's finite `ITimer.Change` before firing its callback; observing
`CreateTimer` alone is insufficient because it is initially disabled. Keep other
timers (such as synchronized output) independent in the controlled provider.
For example, `Hex1bTerminalTests.PresentationInput_PasteEscapeAcrossTimeout_PreservesLiteralContent`
queues `"\x1b[200~a\x1b"`, waits for arming, fires expiry, then queues
`"\rb\x1b[201~z"`. Read through the post-paste `z` sentinel before asserting
exact completed paste text and no surplus events. This avoids sleeps and makes
read-boundary/timeout bugs reproducible. At app level, bind on the focused widget
and prove the same Escape binding fires for an ordinary Escape after the paste.

## Network Test Fixtures

Let the server reserve its listening port atomically. Random port selection and
probing a free port before closing the probe both allow collisions under parallel
execution. For Kestrel fixtures, configure
`options.Listen(IPAddress.Loopback, 0)`, await `app.StartAsync()`, then derive client
URIs from `TestSeq.Single(app.Urls)`. For example:

```csharp
var wsUri = new UriBuilder(TestSeq.Single(app.Urls))
{
    Scheme = "ws",
    Path = "/ws/attach"
}.Uri;
```

Keep the application owned by the fixture before awaiting startup so cleanup can
dispose it even if startup fails. Cover independently reachable concurrent servers
and listener release; see `RemoteTerminalWorkloadAdapterTests`. Do not mask port
collisions with sleeps, retries, or disabled parallelism.

## Scheduler Progress Under Load

For starvation regressions, keep the producer active while asserting input, timer,
or shutdown progress. A finite output burst followed by `app.Invalidate()` can
hide a lost wakeup. Use `TestWidget.OnRender` to place events at a known frame:

```csharp
var observer = new TestWidget().OnRender(args =>
{
    app.Invalidate(); // Renew on every frame, including while input is pending.
    if (args.RenderCount == 3)
        workload.SendKey(Hex1bKey.A);
});
```

This fragment assumes captured `app` and `workload` references. Pair it with
changing visible content so frames actually render, a bounded completion signal,
and cancellation in `finally`. See `Hex1bAppSchedulingTests` for full examples.
Check input ordering with coalescing both enabled and disabled. For exact cadence,
use the app's internal `FrameTimeProvider` with a fake clock, wait for timer
registration before advancing it, and assert both the requested delay and elapsed
virtual time. A fixed wall-clock tolerance around `Task.Delay` is not portable
across CI runners. Keep real-time full-stack tests alongside deterministic pacing
coverage rather than widening timing tolerances.
For nested output races, gate later child redraws: their extra notifications can
mask a lost first-frame notification. These controlled cases supplement, rather
than prove, responsiveness under arbitrary real-world load.

Include simulated rendering time in cadence tests: a 16 ms interval with 10 ms
of frame work must request only the remaining 6 ms. Startup also consumes a
frame budget. For animation integration, observe finite `ITimer.Change` calls
before advancing fake time; the reusable wake timer is initially disabled.
Verify both visual animation values and bounded per-node redraw registrations,
including removal when an animation completes. See
`Hex1bAppSchedulingTests.RunAsync_AnimationAndInvalidation_ShareClockAndFrameBudget`.

## Process Output Completion

For app shutdown, gate the first presentation write and request stop from the
widget builder. Wait for the workload's `Disconnected` signal to prove app
disposal has completed, then assert terminal `RunAsync` still waits for output.
Release the gate and verify final content and mouse-disable sequences arrive
before raw-mode exit. Cover sync and async widget builders plus cancellation;
see `AppOutputCompletionTests`. Adapter disposal must close production without
discarding queued output, including the app's terminal-reset sequences.

Process exit and terminal output consumption are separate events. For a controlled
regression, start a `StandardProcessWorkloadAdapter` and await its exit before
constructing a terminal with an already-completed run callback. Gate the first
presentation write with a `TaskCompletionSource`: `RunAsync` and lifecycle
completion must remain pending until the gate is released and both stdout and
stderr reach the snapshot. See `StandardProcessOutputTests` for raw and filtered
output, cancellation, and pump-failure cases. Keep ordinary `WithProcess` tests
alongside this ordering test; do not keep a one-shot child alive or wait for visible
output before awaiting `RunAsync` in a drain regression, since that hides the race.
For echo/transport tests, use an already-available executable (`cmd /d /c echo` on
Windows, `/bin/echo` on Unix). Runtime-compiling a temporary C# program with
`dotnet run` puts SDK startup and compilation inside the output deadline.

## Unix PTY Read Reliability

Use `/bin/sh` with `stty -echo`, a newline-free readiness marker, and input-gated
output to test the real PTY without interactive shell startup or echo ambiguity.
Accumulate reads until the exact expected marker or EOF: one child write need not
equal one parent read. Drain large output concurrently with the child writing;
also exercise `WaitForExitAsync` concurrently with draining to cover reaping.
See `UnixPtyReadTests` for exact 64 KB payloads and repeated idle handshakes.
Include teardown without reading any child output, not only disposal after a
readiness handshake. On macOS, a child can remain in exit while its PTY output
is undrained; disposal must release the master before blocking on reaping.

Cancellation is not a native-hang watchdog. Bound reads and teardown independently
with `WaitAsync`; run potentially synchronous native writes/disposal on a worker:

```csharp
await Task.Run(async () => await process.DisposeAsync())
    .WaitAsync(TimeSpan.FromSeconds(10));
```

Cancel outstanding reads and dispose the child in `finally`. For disposal tests,
leave the pending read uncanceled so disposal itself must unblock it. An explicit
idle interval spanning poll timeouts may assert that a read remains pending; do
not use a sleep to guess when output arrived. High-descriptor tests must measure
the actual PTY descriptor and release every dummy handle even on failure. Only
the native descriptor-limit error is grounds for an explicit inconclusive result;
other open/start/read failures must fail the test.

## HMP1 Shutdown Compatibility

Test each endpoint against a scripted peer with pinned numeric frame types,
little-endian headers, and literal JSON from the pre-change protocol. Do not use
the production codec on the simulated legacy side: otherwise both endpoints can
change together and conceal a wire regression. Preserve the existing mandatory
ActivityState handshake baseline; these fixtures model the build immediately
before the shutdown change, not every historical HMP1 implementation.

See `Hmp1ShutdownCompatibilityTests`: the server fixture sends a literal
ClientHello and Input, gates a large Output write, then independently decodes
Output, Output, Exit and EOF without sending acknowledgements. The client fixture
feeds Hello, StateSync, ActivityState, split-UTF-8 Output and Exit or EOF, gates
presentation, and checks exact final bytes and the snapshot at lifecycle
completion. Include premature Exit and truncated final frames to establish that
missing content cannot be recovered. Confirm the relevant tests fail when server
ordering or client draining is temporarily removed, then restore both safeguards.

## Widget Test Dimensions

When writing tests for widgets, consider all the **dimensions** that affect behavior. Each widget should have tests covering these scenarios:

### 1. Terminal Size Variations

Widgets must work across different terminal sizes. Use MSTest `DataRow` for parameterized cases:

```csharp
[TestMethod]
[DataRow(40, 10)]   // Minimum realistic size
[DataRow(80, 24)]   // Standard terminal
[DataRow(120, 40)]  // Large terminal
[DataRow(200, 60)]  // Very large terminal
public async Task ListWidget_VariousTerminalSizes_RendersCorrectly(int width, int height)
{
    await using var terminal = Hex1bTerminal.CreateBuilder()
        .WithHex1bApp((app, options) => ctx => new ListWidget(["Item 1", "Item 2", "Item 3"]))
        .WithHeadless()
        .WithDimensions(width, height)
        .Build();

    await new Hex1bTerminalInputSequenceBuilder()
        .WaitUntil(s => s.ContainsText("Item 1"), TimeSpan.FromSeconds(2), "list rendered")
        .Capture($"list-{width}x{height}")
        .Ctrl().Key(Hex1bKey.C)
        .Build()
        .ApplyAsync(terminal, TestContext.Current.CancellationToken);
}
```

**Key questions to answer:**
- What is the realistic minimum terminal size for this widget?
- Does the widget truncate, scroll, or wrap when space is limited?
- Does the widget expand appropriately in large terminals?
- Are there edge cases at specific sizes?

### 2. Container Widget Context

Widgets behave differently depending on their parent container. Test inside various layouts:

```csharp
[TestMethod]
public async Task ProgressWidget_InsideBorder_RendersWithCorrectWidth()
{
    await using var terminal = Hex1bTerminal.CreateBuilder()
        .WithHex1bApp((app, options) => ctx => new BorderWidget(
            new ProgressWidget { Value = 50, Maximum = 100 },
            title: "Loading"
        ))
        .WithHeadless()
        .WithDimensions(60, 10)
        .Build();

    await new Hex1bTerminalInputSequenceBuilder()
        .WaitUntil(s => s.ContainsText("Loading"), TimeSpan.FromSeconds(2), "border rendered")
        .Capture("progress-in-border")
        .Ctrl().Key(Hex1bKey.C)
        .Build()
        .ApplyAsync(terminal, TestContext.Current.CancellationToken);
}

[TestMethod]
public async Task Button_InsideHStack_SharesSpaceCorrectly()
{
    await using var terminal = Hex1bTerminal.CreateBuilder()
        .WithHex1bApp((app, options) => ctx => new HStackWidget([
            new ButtonWidget("Cancel"),
            new ButtonWidget("OK")
        ]))
        .WithHeadless()
        .WithDimensions(40, 5)
        .Build();

    await new Hex1bTerminalInputSequenceBuilder()
        .WaitUntil(s => s.ContainsText("Cancel") && s.ContainsText("OK"), TimeSpan.FromSeconds(2))
        .Capture("buttons-in-hstack")
        .Ctrl().Key(Hex1bKey.C)
        .Build()
        .ApplyAsync(terminal, TestContext.Current.CancellationToken);
}
```

**Common container scenarios to test:**
- Inside `VStackWidget` (vertical stacking)
- Inside `HStackWidget` (horizontal stacking)
- Inside `BorderWidget` (reduced available space)
- Inside `ScrollPanelWidget` (scrollable content)
- Inside `SplitterWidget` (resizable panes)
- Nested containers (e.g., Border inside VStack inside Splitter)

### 3. Theming Behavior

Verify that widgets respect theme colors and can be customized:

```csharp
[TestMethod]
public async Task Button_WithCustomTheme_UsesThemeColors()
{
    var customTheme = new Hex1bTheme("TestTheme")
        .Set(ButtonTheme.BackgroundColor, Hex1bColor.FromRgb(255, 0, 0))
        .Set(ButtonTheme.ForegroundColor, Hex1bColor.FromRgb(255, 255, 255));

    await using var terminal = Hex1bTerminal.CreateBuilder()
        .WithHex1bApp((app, options) =>
        {
            options.Theme = customTheme;
            return ctx => new ButtonWidget("Test Button");
        })
        .WithHeadless()
        .WithDimensions(40, 5)
        .Build();

    var snapshot = await new Hex1bTerminalInputSequenceBuilder()
        .WaitUntil(s => s.ContainsText("Test Button"), TimeSpan.FromSeconds(2))
        .Capture("themed-button")
        .Ctrl().Key(Hex1bKey.C)
        .Build()
        .ApplyWithCaptureAsync(terminal, TestContext.Current.CancellationToken);

    Assert.IsTrue(snapshot.HasBackgroundColor(Hex1bColor.FromRgb(255, 0, 0)),
        "Button should have red background from theme");
    Assert.IsTrue(snapshot.HasForegroundColor(Hex1bColor.FromRgb(255, 255, 255)),
        "Button should have white text from theme");
}

[TestMethod]
public async Task Button_FocusedState_UsesFocusedThemeColors()
{
    await using var terminal = Hex1bTerminal.CreateBuilder()
        .WithHex1bApp((app, options) => ctx => new VStackWidget([
            new TextBlockWidget("Header"),
            new ButtonWidget("Focusable Button")
        ]))
        .WithHeadless()
        .WithDimensions(40, 5)
        .Build();

    var snapshot = await new Hex1bTerminalInputSequenceBuilder()
        .WaitUntil(s => s.ContainsText("Focusable Button"), TimeSpan.FromSeconds(2))
        .Tab()  // Focus the button
        .WaitUntil(s => s.ContainsText(">"), TimeSpan.FromSeconds(2), "button focused")
        .Capture("focused-button-theme")
        .Ctrl().Key(Hex1bKey.C)
        .Build()
        .ApplyWithCaptureAsync(terminal, TestContext.Current.CancellationToken);

    // Verify focused state uses different colors than unfocused
    Assert.IsTrue(snapshot.HasBackgroundColor(), "Focused button should have background color");
}
```

**Theming scenarios to test:**
- Default theme renders correctly
- Custom theme colors are applied
- Focused vs unfocused states use appropriate theme values
- Disabled state styling (if applicable)
- Theme inheritance from parent widgets

### 4. Widget Test Matrix

For comprehensive widget coverage, consider this matrix:

| Dimension | Variations to Test |
|-----------|-------------------|
| **Terminal Size** | Minimum (40×10), Standard (80×24), Large (120×40), Very Large (200×60) |
| **Container** | Root, VStack, HStack, Border, Scroll, Splitter, Nested |
| **Theme** | Default, Custom colors, Focused state, Disabled state |
| **Content** | Empty, Minimal, Typical, Maximum/overflow |
| **State** | Initial, After interaction, Edge cases |

Not every widget needs every combination, but consider which dimensions are relevant for the widget's behavior.

---

## Low-Level API Testing (Isolation)

### Native AOT Consumer Scenarios

Native AOT retention/behavior tests live in `tests/Hex1b.Tests/NativeAot`.
Each scenario embeds its native source in the test; the helper writes an
independent temporary project and preserves it alongside compiler evidence.
CI enables native scenarios with `HEX1B_RUN_NATIVE_AOT_TESTS=1`; local runs
skip the costly scenarios unless the same switch is set. Enabled prerequisite
failures are test failures, not skips.
For a fast parser-only check:

```powershell
dotnet test --project tests\Hex1b.Tests\Hex1b.Tests.csproj -c Release -- --no-progress --filter "FullyQualifiedName~NativeMapTests"
```

Match declaring `MethodCode` families in compiler XML, not metadata or types
mentioned in generic signatures. Keep publish/intermediate properties scoped to
consumers so analyzer and native-helper references retain normal build settings.
See `tests/Hex1b.Tests/NativeAot/README.md` for prerequisites, full execution and evidence.

`HeadlessConsoleTests` compares normal and slim construction against identical
library inputs and consumer source, with a consumer-local compilation symbol.
It requires console code in the normal-builder control and forbids it in the
slim consumer, while verifying matching text/chart snapshots. Historical
source-substitution experiments remain documented in the Native AOT README,
not executed in routine CI. Keep pooling, analyzers, native helpers and publish
assets unchanged; never enforce a machine-specific executable byte budget.

For console + PTY native consumers, inherit a snapshot of the parent environment
into the child-specific PTY environment; do not mutate or log the host environment.
An empty environment can let a console-only consumer run but break its nested
Windows proxy PTY with Winsock error 10106. Exercise a real
child readiness/input/output/exit exchange, not just construction. See
`ConsolePtyTests` for matched normal/slim builders and optional rendered-app
positive controls. Keep compilation symbols consumer-local and compare library
hashes; omitting an explicitly opted-in app measures that feature's cost, not
automatic retention by the normal builder.

### Output-Pump Allocation Regressions

Measure `GC.GetAllocatedBytesForCurrentThread()` around a synchronous application
region, not across awaits or for the whole process. A workload filter returning
`ValueTask.CompletedTask` can start the measurement after parsing; the terminal's
`PresentationInvalidated` callback can finish it. Assert both callbacks used the
same thread. Use a large batch of allocation-free tokens (such as SGR resets)
and a byte budget that excludes per-token bookkeeping but allows fixed overhead.
Keep parsing and HWT frame generation outside the measured region, then separately
verify frame delivery and batch accounting. See `Hwt1ImpactCollectionTests` for
raw, pre-tokenized, and HMP StateSync coverage. Confirm the guard fails when the
optimization is disabled; behavior-only assertions do not prove allocation removal.

### Keyboard Wire Conformance

Use literal expected bytes independent of the production key/text mapper. For
example, Alt+Shift+E is `1B45`, while Ctrl+Alt+E is `1B05` in Hex1b's legacy
automation profile. Exercise the public automator and sequence builder against a
recording workload, asserting immediately after awaited sends rather than sleeping.
See `TerminalKeyboardMatrixTests` for the key/modifier/cursor-mode/keypad-mode
matrix and completeness checks that fail when an enum grows. Include modifier
reset, overlap, ordering, and replay after mode changes; constructing a sequence
must not freeze its wire encoding. Keep physical layout, AltGr/IME, and negotiated
keyboard protocols distinct from this logical-key encoding contract.

### Held Keys and Embedded Input

Inject literal `Hex1bKeyEvent` press/repeat/release events through
`Hex1bAppWorkloadAdapter.TryWriteInputEvent` when testing app routing, independently
of presentation parsing and negotiation. Test raw parsing separately. For
embedded terminals, negotiate the child's flags independently of the host and
assert literal workload bytes. Gate the first child write to exercise backpressure;
enqueue repeat, release and a following app binding as an ordering sentinel.
See `KittyEmbeddedInputTests`.

For adapter negotiation, distinguish declared host support, successful output, and
an effective-flags reply from the physical input source. An emulated terminal's
own keyboard stack is not that source. Require both report-events (2) and
report-all (8) before treating every identity-bearing press as release-capable.
Gate input before dispatch to exercise bytes already in flight across the query,
then verify source epochs in order with queued keys. Include text, Enter, Tab,
and Backspace as the first held key, before observing any release. See
`KittyAppNegotiationTests` for these cases and raw/presentation ingress tests in
`KittyAppIngressTests.cs` for fragmented CSI, UTF-8, and opaque bracketed paste.

For read/query races, distinguish completion of a presentation read from execution
of its await continuation. A controlled `IValueTaskSource` can complete the read
while withholding that continuation until a blocked query write finishes; the
already-completed input must not acquire the new query epoch. Cover a read that
is still pending across delivery too, so genuine first replies remain accepted.
See `PresentationInput_ReadCompletesBeforeQueryButResumesAfter_CannotConfirm`
and `PresentationInput_ReadPendingAcrossQuery_AcceptsFirstReply`.

For held-key cancellation, register a callback that signals entry and waits on a
test-controlled gate. Route release on a worker with `WaitAsync`, prove subsequent
input progresses while the registration is blocked, then release the gate in
`finally`. Shutdown must drain both the handler and cancellation registration
before disposing the token source. Do not rely on sleeps or on cancellation
callbacks always returning promptly. See
`InputRouterTests.RouteInput_BlockingCancellationRegistration_DoesNotBlockReleaseOrNextInput`.

### Workload Binary Compatibility

Compile a separate fixture against a pinned published Hex1b package, not the
current project, and load that unchanged adapter assembly against the current
library. Assert that its implemented interface resolves to the current assembly
and that newly added default members preserve raw input delivery. Recompiling a
test adapter against the new interface proves source compatibility, not binary
compatibility. `tests/Fixtures/LegacyWorkloadAdapter` also provides a build-time
stdin probe: it reports exact bytes read by a child process, without runtime
compilation or depending on the child's text encoding.

### Native Windows Console Probes

Run native console tests in a child process under `WindowsProxyPtyHandle`, not
against the test runner's own console. `WindowsConsoleProbeTests` launches the
already-built test executable with an exact `--filter` and a child-only
environment marker; its guarded child test constructs the real console driver.
The parent acts as the terminal, waits for an explicit probe-start marker before
replying, and checks a result written through the driver. This exercises ConPTY and
`ReadConsoleInputW` without runtime compilation or shared-console mutation.
Do not synchronize on the outgoing KGP query: some ConPTY hosts consume APC
queries instead of forwarding them, even though input can still be tested.
Keep the existing test-host packaging unchanged rather than changing the host
for unrelated PTY tests to satisfy this fixture. Use bounded
cancellation and dispose the PTY to terminate children on assertion failures.

For APIs that are dependencies of `Hex1bApp` (like `Surface`), test in isolation:

```csharp
[TestMethod]
public void Surface_WriteText_SetsCorrectCells()
{
    // Arrange
    var surface = new Surface(80, 24);
    
    // Act
    surface.WriteText(0, 0, "Hello");
    
    // Assert
    Assert.AreEqual('H', surface[0, 0].Character[0]);
    Assert.AreEqual('e', surface[1, 0].Character[0]);
    Assert.AreEqual('l', surface[2, 0].Character[0]);
    Assert.AreEqual('l', surface[3, 0].Character[0]);
    Assert.AreEqual('o', surface[4, 0].Character[0]);
}

[TestMethod]
public void SurfaceCell_WithColor_PreservesColor()
{
    // Arrange
    var cell = new SurfaceCell('X', Hex1bColor.Red, Hex1bColor.Blue);
    
    // Assert
    Assert.AreEqual('X', cell.Character[0]);
    Assert.AreEqual(Hex1bColor.Red, cell.Foreground);
    Assert.AreEqual(Hex1bColor.Blue, cell.Background);
}
```

---

## Test Naming Convention

Follow `MethodName_Scenario_ExpectedBehavior`:

```csharp
[TestMethod]
public async Task ListWidget_DownArrow_SelectsNextItem() { }

[TestMethod]
public async Task TextBox_TypeText_DisplaysInput() { }

[TestMethod]
public async Task Button_EnterKey_TriggersClickHandler() { }

[TestMethod]
public void Surface_Fill_SetsAllCellsInRegion() { }
```

---

## Updating This Skill

When you discover a new testing pattern while writing tests:

1. **Add the pattern to this skill** as part of the same PR
2. **Include a concrete example** with comments
3. **Explain when to use it** (what problem does it solve?)
4. **If it's an anti-pattern**, add it to the anti-patterns section with the fix

This builds the body of knowledge available to AI agents working on the codebase.

### Examples of Patterns to Document

- New assertion helpers or extension methods
- Patterns for testing specific widget types
- Workarounds for platform-specific behavior
- Performance testing patterns
- Patterns for testing async behavior

---

## Checklist for New Tests

- [ ] Uses `Hex1bTerminal.CreateBuilder()` with `.WithHeadless()`
- [ ] Uses `.WithHex1bApp()` for TUI functionality (unless testing low-level APIs)
- [ ] Has `WaitUntil` after every action that changes state
- [ ] Has `WaitUntil` immediately before `.Capture()`
- [ ] Uses descriptive wait messages (third parameter to `WaitUntil`)
- [ ] Exits cleanly with `Ctrl().Key(Hex1bKey.C)`
- [ ] Follows `MethodName_Scenario_ExpectedBehavior` naming
- [ ] Is simple and linear (no unnecessary abstractions)
- [ ] Asserts on colors when testing themed/styled widgets
- [ ] Uses `CellPatternSearcher` for precise cell assertions when needed
