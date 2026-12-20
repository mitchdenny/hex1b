using Hex1b.Input;
using Hex1b.Widgets;

namespace Hex1b.Tests;

/// <summary>
/// Comprehensive integration tests for TreeWidget keyboard navigation, mouse interaction,
/// rendering in borders, clipping, and visual output verification.
/// </summary>
[DoNotParallelize]
[TestClass]
public class TreeIntegrationTests
{
    #region Test Matrix Constants
    
    // Tree guide characters for verification
    private const string UnicodeBranch = "├─";
    private const string UnicodeLastBranch = "└─";
    private const string UnicodeVertical = "│";
    private const string AsciiBranch = "+-";
    private const string AsciiLastBranch = "\\-";
    private const string AsciiVertical = "|";
    
    // Indicators
    private const string ExpandedIndicator = "▼";
    private const string CollapsedIndicator = "▶";
    private const string CheckboxChecked = "▣";
    private const string CheckboxUnchecked = "▢";
    
    #endregion

    #region Helper Methods

    private static TreeWidget CreateSimpleTree()
    {
        return new TreeWidget([
            new TreeItemWidget("Root").Icon("📁").Expanded().Children(
                new TreeItemWidget("Child 1").Icon("📄"),
                new TreeItemWidget("Child 2").Icon("📄").Children(
                    new TreeItemWidget("Grandchild")
                ),
                new TreeItemWidget("Child 3").Icon("📄")
            )
        ]);
    }

    private static TreeWidget CreateMultiRootTree()
    {
        return new TreeWidget([
            new TreeItemWidget("Root A").Expanded().Children(
                new TreeItemWidget("A1"),
                new TreeItemWidget("A2")
            ),
            new TreeItemWidget("Root B").Children(
                new TreeItemWidget("B1")
            ),
            new TreeItemWidget("Root C")
        ]);
    }

    private static TreeWidget CreateDeepTree()
    {
        return new TreeWidget([
            new TreeItemWidget("Level 0").Expanded().Children(
                new TreeItemWidget("Level 1").Expanded().Children(
                    new TreeItemWidget("Level 2").Expanded().Children(
                        new TreeItemWidget("Level 3").Expanded().Children(
                            new TreeItemWidget("Level 4")
                        )
                    )
                )
            )
        ]);
    }

    private static bool IsFocused(IHex1bTerminalRegion snapshot, string itemText)
    {
        var positions = snapshot.FindText(itemText);
        if (positions.Count == 0) return false;
        
        var (line, column) = positions[0];
        var cell = snapshot.GetCell(column, line);
        
        // Check for white background (focused state from TreeTheme)
        return cell.Background is { R: 255, G: 255, B: 255 };
    }

    #endregion

    #region Basic Rendering Tests

    [TestMethod]
    public async Task Tree_RendersWithCorrectStructure()
    {
        await using var terminal = Hex1bTerminal.CreateBuilder()
            .WithHex1bApp(ctx => CreateSimpleTree())
            .WithHeadless()
            .WithDimensions(60, 20)
            .Build();

        var runTask = terminal.RunAsync(TestContext.Current.CancellationToken);
        var snapshot = await new Hex1bTerminalInputSequenceBuilder()
            .WaitUntil(s => s.ContainsText("Root"), TimeSpan.FromSeconds(5), "tree to render")
            .Capture("final")
            .Ctrl().Key(Hex1bKey.C)
            .Build()
            .ApplyWithCaptureAsync(terminal, TestContext.Current.CancellationToken);
        await runTask;

        // Verify tree structure
        Assert.IsTrue(snapshot.ContainsText("📁 Root"));
        Assert.IsTrue(snapshot.ContainsText("📄 Child 1"));
        Assert.IsTrue(snapshot.ContainsText("📄 Child 2"));
        Assert.IsTrue(snapshot.ContainsText("📄 Child 3"));
        
        // Verify expand indicator is shown for expanded root
        Assert.IsTrue(snapshot.ContainsText(ExpandedIndicator));
    }

    [TestMethod]
    public async Task Tree_RendersGuideLines_Unicode()
    {
        await using var terminal = Hex1bTerminal.CreateBuilder()
            .WithHex1bApp(ctx => CreateMultiRootTree())
            .WithHeadless()
            .WithDimensions(60, 20)
            .Build();

        var runTask = terminal.RunAsync(TestContext.Current.CancellationToken);
        var snapshot = await new Hex1bTerminalInputSequenceBuilder()
            .WaitUntil(s => s.ContainsText("Root A") && s.ContainsText("A1"), TimeSpan.FromSeconds(5), "tree to render")
            .Capture("final")
            .Ctrl().Key(Hex1bKey.C)
            .Build()
            .ApplyWithCaptureAsync(terminal, TestContext.Current.CancellationToken);
        await runTask;

        // Verify Unicode guide lines are present
        Assert.IsTrue(snapshot.ContainsText(UnicodeBranch) || snapshot.ContainsText(UnicodeLastBranch), "Should contain Unicode branch characters");
    }

    [TestMethod]
    public async Task Tree_RendersGuideLines_Ascii()
    {
        await using var terminal = Hex1bTerminal.CreateBuilder()
            .WithHex1bApp(ctx => ctx.ThemePanel(
                theme => theme
                    .Set(Theming.TreeTheme.Branch, "+- ")
                    .Set(Theming.TreeTheme.LastBranch, "\\- ")
                    .Set(Theming.TreeTheme.Vertical, "|  ")
                    .Set(Theming.TreeTheme.Space, "   "),
                CreateMultiRootTree()))
            .WithHeadless()
            .WithDimensions(60, 20)
            .Build();

        var runTask = terminal.RunAsync(TestContext.Current.CancellationToken);
        var snapshot = await new Hex1bTerminalInputSequenceBuilder()
            .WaitUntil(s => s.ContainsText("Root A") && s.ContainsText("A1"), TimeSpan.FromSeconds(5), "tree to render")
            .Capture("final")
            .Ctrl().Key(Hex1bKey.C)
            .Build()
            .ApplyWithCaptureAsync(terminal, TestContext.Current.CancellationToken);
        await runTask;

        // Verify ASCII guide lines are present
        Assert.IsTrue(snapshot.ContainsText(AsciiBranch) || snapshot.ContainsText(AsciiLastBranch), "Should contain ASCII branch characters");
    }

    [TestMethod]
    public async Task Tree_CollapsedItem_HidesChildren()
    {
        await using var terminal = Hex1bTerminal.CreateBuilder()
            .WithHex1bApp(ctx => new TreeWidget([
                new TreeItemWidget("Root").Children(  // Not expanded
                    new TreeItemWidget("Hidden Child")
                )
            ]))
            .WithHeadless()
            .WithDimensions(60, 20)
            .Build();

        var runTask = terminal.RunAsync(TestContext.Current.CancellationToken);
        var snapshot = await new Hex1bTerminalInputSequenceBuilder()
            .WaitUntil(s => s.ContainsText("Root"), TimeSpan.FromSeconds(5), "tree to render")
            .Capture("final")
            .Ctrl().Key(Hex1bKey.C)
            .Build()
            .ApplyWithCaptureAsync(terminal, TestContext.Current.CancellationToken);
        await runTask;

        Assert.IsTrue(snapshot.ContainsText("Root"));
        Assert.IsFalse(snapshot.ContainsText("Hidden Child"), "Collapsed items should hide children");
        Assert.IsTrue(snapshot.ContainsText(CollapsedIndicator), "Should show collapsed indicator");
    }

    #endregion

    #region Keyboard Navigation Tests

    [TestMethod]
    public async Task Tree_DownArrow_MovesToNextItem()
    {
        await using var terminal = Hex1bTerminal.CreateBuilder()
            .WithHex1bApp(ctx => CreateMultiRootTree())
            .WithHeadless()
            .WithDimensions(60, 20)
            .Build();

        var runTask = terminal.RunAsync(TestContext.Current.CancellationToken);
        var snapshot = await new Hex1bTerminalInputSequenceBuilder()
            .WaitUntil(s => s.ContainsText("Root A"), TimeSpan.FromSeconds(5), "tree to render")
            .Down()  // Move from Root A to A1
            .Wait(50)
            .Capture("after_down")
            .Ctrl().Key(Hex1bKey.C)
            .Build()
            .ApplyWithCaptureAsync(terminal, TestContext.Current.CancellationToken);
        await runTask;

        // A1 should now be focused (visually highlighted)
        Assert.IsTrue(IsFocused(snapshot, "A1"), "A1 should be focused after Down arrow");
    }

    [TestMethod]
    public async Task Tree_UpArrow_MovesToPreviousItem()
    {
        await using var terminal = Hex1bTerminal.CreateBuilder()
            .WithHex1bApp(ctx => CreateMultiRootTree())
            .WithHeadless()
            .WithDimensions(60, 20)
            .Build();

        var runTask = terminal.RunAsync(TestContext.Current.CancellationToken);
        using var snapshot = await new Hex1bTerminalInputSequenceBuilder()
            .WaitUntil(s => s.ContainsText("Root A"), TimeSpan.FromSeconds(5), "tree to render")
            .Down()  // Move to A1
            .Down()  // Move to A2
            .Up()    // Move back to A1
            .WaitUntil(s => IsFocused(s, "A1"), TimeSpan.FromSeconds(5), "A1 focused")
            .Capture("after_up")
            .Build()
            .ApplyWithCaptureAsync(terminal, TestContext.Current.CancellationToken);
        
        using var _ = await new Hex1bTerminalInputSequenceBuilder()
            .Ctrl().Key(Hex1bKey.C)
            .Build()
            .ApplyAsync(terminal, TestContext.Current.CancellationToken);
        await runTask;

        Assert.IsTrue(IsFocused(snapshot, "A1"), "A1 should be focused after Up arrow");
    }

    [TestMethod]
    public async Task Tree_DownArrow_WrapsToFirst()
    {
        await using var terminal = Hex1bTerminal.CreateBuilder()
            .WithHex1bApp(ctx => new TreeWidget([
                new TreeItemWidget("Item 1"),
                new TreeItemWidget("Item 2"),
                new TreeItemWidget("Item 3")
            ]))
            .WithHeadless()
            .WithDimensions(60, 20)
            .Build();

        var runTask = terminal.RunAsync(TestContext.Current.CancellationToken);
        var snapshot = await new Hex1bTerminalInputSequenceBuilder()
            .WaitUntil(s => s.ContainsText("Item 1"), TimeSpan.FromSeconds(5), "tree to render")
            .Down()  // Item 2
            .Down()  // Item 3
            .Down()  // Wrap to Item 1
            .Wait(50)
            .Capture("after_wrap")
            .Ctrl().Key(Hex1bKey.C)
            .Build()
            .ApplyWithCaptureAsync(terminal, TestContext.Current.CancellationToken);
        await runTask;

        Assert.IsTrue(IsFocused(snapshot, "Item 1"), "Should wrap to first item");
    }

    [TestMethod]
    public async Task Tree_UpArrow_WrapsToLast()
    {
        await using var terminal = Hex1bTerminal.CreateBuilder()
            .WithHex1bApp(ctx => new TreeWidget([
                new TreeItemWidget("Item 1"),
                new TreeItemWidget("Item 2"),
                new TreeItemWidget("Item 3")
            ]))
            .WithHeadless()
            .WithDimensions(60, 20)
            .Build();

        var runTask = terminal.RunAsync(TestContext.Current.CancellationToken);
        var snapshot = await new Hex1bTerminalInputSequenceBuilder()
            .WaitUntil(s => s.ContainsText("Item 1"), TimeSpan.FromSeconds(5), "tree to render")
            .Up()  // Wrap to Item 3
            .Wait(50)
            .Capture("after_wrap")
            .Ctrl().Key(Hex1bKey.C)
            .Build()
            .ApplyWithCaptureAsync(terminal, TestContext.Current.CancellationToken);
        await runTask;

        Assert.IsTrue(IsFocused(snapshot, "Item 3"), "Should wrap to last item");
    }

    [TestMethod]
    public async Task Tree_RightArrow_ExpandsCollapsedItem()
    {
        using var workload = new Hex1bAppWorkloadAdapter();
        using var terminal = Hex1bTerminal.CreateBuilder()
            .WithWorkload(workload)
            .WithHeadless()
            .WithDimensions(60, 20)
            .Build();

        using var app = new Hex1bApp(
            ctx => Task.FromResult<Hex1bWidget>(new TreeWidget([
                new TreeItemWidget("Parent").Children(
                    new TreeItemWidget("Child")
                )
            ])),
            new Hex1bAppOptions { WorkloadAdapter = workload }
        );

        var runTask = app.RunAsync(TestContext.Current.CancellationToken);
        var snapshot = await new Hex1bTerminalInputSequenceBuilder()
            .WaitUntil(s => s.ContainsText("Parent"), TimeSpan.FromSeconds(5), "tree to render")
            .Right()  // Expand
            .WaitUntil(s => s.ContainsText("Child"), TimeSpan.FromSeconds(5), "child to appear")
            .Capture("after_expand")
            .Ctrl().Key(Hex1bKey.C)
            .Build()
            .ApplyWithCaptureAsync(terminal, TestContext.Current.CancellationToken);
        await runTask;

        Assert.IsTrue(snapshot.ContainsText("Child"), "Child should be visible after expand");
        Assert.IsTrue(snapshot.ContainsText(ExpandedIndicator), "Should show expanded indicator");
    }

    [TestMethod]
    public async Task Tree_LeftArrow_CollapsesExpandedItem()
    {
        using var workload = new Hex1bAppWorkloadAdapter();
        using var terminal = Hex1bTerminal.CreateBuilder()
            .WithWorkload(workload)
            .WithHeadless()
            .WithDimensions(60, 20)
            .Build();

        using var app = new Hex1bApp(
            ctx => Task.FromResult<Hex1bWidget>(new TreeWidget([
                new TreeItemWidget("Parent").Expanded().Children(
                    new TreeItemWidget("Child")
                )
            ])),
            new Hex1bAppOptions { WorkloadAdapter = workload }
        );

        var runTask = app.RunAsync(TestContext.Current.CancellationToken);
        var snapshot = await new Hex1bTerminalInputSequenceBuilder()
            .WaitUntil(s => s.ContainsText("Parent") && s.ContainsText("Child"), TimeSpan.FromSeconds(5), "tree to render expanded")
            .Left()  // Collapse
            .WaitUntil(s => !s.ContainsText("Child"), TimeSpan.FromSeconds(5), "child to disappear")
            .Capture("after_collapse")
            .Ctrl().Key(Hex1bKey.C)
            .Build()
            .ApplyWithCaptureAsync(terminal, TestContext.Current.CancellationToken);
        await runTask;

        Assert.IsFalse(snapshot.ContainsText("Child"), "Child should be hidden after collapse");
        Assert.IsTrue(snapshot.ContainsText(CollapsedIndicator), "Should show collapsed indicator");
    }

    [TestMethod]
    public async Task Tree_RightArrow_OnExpandedItem_MovesToFirstChild()
    {
        await using var terminal = Hex1bTerminal.CreateBuilder()
            .WithHex1bApp(ctx => new TreeWidget([
                new TreeItemWidget("Parent").Expanded().Children(
                    new TreeItemWidget("First Child"),
                    new TreeItemWidget("Second Child")
                )
            ]))
            .WithHeadless()
            .WithDimensions(60, 20)
            .Build();

        var runTask = terminal.RunAsync(TestContext.Current.CancellationToken);
        var snapshot = await new Hex1bTerminalInputSequenceBuilder()
            .WaitUntil(s => s.ContainsText("Parent") && s.ContainsText("First Child"), TimeSpan.FromSeconds(5), "tree to render")
            .Right()  // Move to first child (already expanded)
            .Wait(50)
            .Capture("after_right")
            .Ctrl().Key(Hex1bKey.C)
            .Build()
            .ApplyWithCaptureAsync(terminal, TestContext.Current.CancellationToken);
        await runTask;

        Assert.IsTrue(IsFocused(snapshot, "First Child"), "First Child should be focused");
    }

    [TestMethod]
    public async Task Tree_LeftArrow_OnChild_MovesToParent()
    {
        await using var terminal = Hex1bTerminal.CreateBuilder()
            .WithHex1bApp(ctx => new TreeWidget([
                new TreeItemWidget("Parent").Expanded().Children(
                    new TreeItemWidget("Child")
                )
            ]))
            .WithHeadless()
            .WithDimensions(60, 20)
            .Build();

        var runTask = terminal.RunAsync(TestContext.Current.CancellationToken);
        var snapshot = await new Hex1bTerminalInputSequenceBuilder()
            .WaitUntil(s => s.ContainsText("Parent") && s.ContainsText("Child"), TimeSpan.FromSeconds(5), "tree to render")
            .Down()   // Move to Child
            .Left()   // Move to Parent
            .Wait(50)
            .Capture("after_left")
            .Ctrl().Key(Hex1bKey.C)
            .Build()
            .ApplyWithCaptureAsync(terminal, TestContext.Current.CancellationToken);
        await runTask;

        Assert.IsTrue(IsFocused(snapshot, "Parent"), "Parent should be focused");
    }

    [TestMethod]
    public async Task Tree_Enter_ActivatesItem()
    {
        var activatedLabel = "";
        
        await using var terminal = Hex1bTerminal.CreateBuilder()
            .WithHex1bApp(ctx => new TreeWidget([
                new TreeItemWidget("Item 1"),
                new TreeItemWidget("Item 2")
            ]).OnItemActivated(e => { activatedLabel = e.Item.Label; }))
            .WithHeadless()
            .WithDimensions(60, 20)
            .Build();

        var runTask = terminal.RunAsync(TestContext.Current.CancellationToken);
        await new Hex1bTerminalInputSequenceBuilder()
            .WaitUntil(s => s.ContainsText("Item 1"), TimeSpan.FromSeconds(5), "tree to render")
            .Down()   // Move to Item 2
            .Enter()  // Activate
            .Wait(50)
            .Ctrl().Key(Hex1bKey.C)
            .Build()
            .ApplyWithCaptureAsync(terminal, TestContext.Current.CancellationToken);
        await runTask;

        Assert.AreEqual("Item 2", activatedLabel);
    }

    #endregion

    #region Multi-Select Tests

    [TestMethod]
    public async Task Tree_MultiSelect_SpaceTogglesSelection()
    {
        var selectedCount = 0;
        using var workload = new Hex1bAppWorkloadAdapter();
        using var terminal = Hex1bTerminal.CreateBuilder()
            .WithWorkload(workload)
            .WithHeadless()
            .WithDimensions(60, 20)
            .Build();

        using var app = new Hex1bApp(
            ctx => Task.FromResult<Hex1bWidget>(new TreeWidget([
                new TreeItemWidget("Item 1"),
                new TreeItemWidget("Item 2"),
                new TreeItemWidget("Item 3")
            ]).MultiSelect().OnSelectionChanged(e => { selectedCount = e.SelectedItems.Count; })),
            new Hex1bAppOptions { WorkloadAdapter = workload }
        );

        var runTask = app.RunAsync(TestContext.Current.CancellationToken);
        var snapshot = await new Hex1bTerminalInputSequenceBuilder()
            .WaitUntil(s => s.ContainsText(CheckboxUnchecked), TimeSpan.FromSeconds(5), "tree to render with checkboxes")
            .Key(Hex1bKey.Spacebar)  // Select Item 1
            .Wait(50)
            .Down()
            .Key(Hex1bKey.Spacebar)  // Select Item 2
            .Wait(50)
            .Capture("after_selection")
            .Ctrl().Key(Hex1bKey.C)
            .Build()
            .ApplyWithCaptureAsync(terminal, TestContext.Current.CancellationToken);
        await runTask;

        Assert.AreEqual(2, selectedCount);
        // Should have checked boxes for selected items
        Assert.IsTrue(snapshot.ContainsText(CheckboxChecked), "Should show checked checkbox");
    }

    [TestMethod]
    public async Task Tree_MultiSelect_SpaceTogglesOff()
    {
        var selectedCount = 0;
        using var workload = new Hex1bAppWorkloadAdapter();
        using var terminal = Hex1bTerminal.CreateBuilder()
            .WithWorkload(workload)
            .WithHeadless()
            .WithDimensions(60, 20)
            .Build();

        using var app = new Hex1bApp(
            ctx => Task.FromResult<Hex1bWidget>(new TreeWidget([
                new TreeItemWidget("Item 1"),
                new TreeItemWidget("Item 2")
            ]).MultiSelect().OnSelectionChanged(e => { selectedCount = e.SelectedItems.Count; })),
            new Hex1bAppOptions { WorkloadAdapter = workload }
        );

        var runTask = app.RunAsync(TestContext.Current.CancellationToken);
        await new Hex1bTerminalInputSequenceBuilder()
            .WaitUntil(s => s.ContainsText("Item 1"), TimeSpan.FromSeconds(5), "tree to render")
            .Key(Hex1bKey.Spacebar)  // Select Item 1
            .Wait(50)
            .Key(Hex1bKey.Spacebar)  // Deselect Item 1
            .Wait(50)
            .Ctrl().Key(Hex1bKey.C)
            .Build()
            .ApplyWithCaptureAsync(terminal, TestContext.Current.CancellationToken);
        await runTask;

        Assert.AreEqual(0, selectedCount);
    }

    [TestMethod]
    public async Task Tree_MultiSelect_RendersCheckboxes()
    {
        await using var terminal = Hex1bTerminal.CreateBuilder()
            .WithHex1bApp(ctx => new TreeWidget([
                new TreeItemWidget("Unchecked Item"),
                new TreeItemWidget("Checked Item").Selected()
            ]).MultiSelect())
            .WithHeadless()
            .WithDimensions(60, 20)
            .Build();

        var runTask = terminal.RunAsync(TestContext.Current.CancellationToken);
        var snapshot = await new Hex1bTerminalInputSequenceBuilder()
            .WaitUntil(s => s.ContainsText("Unchecked Item"), TimeSpan.FromSeconds(5), "tree to render")
            .Capture("final")
            .Ctrl().Key(Hex1bKey.C)
            .Build()
            .ApplyWithCaptureAsync(terminal, TestContext.Current.CancellationToken);
        await runTask;

        Assert.IsTrue(snapshot.ContainsText(CheckboxUnchecked), "Should show unchecked checkbox");
        Assert.IsTrue(snapshot.ContainsText(CheckboxChecked), "Should show checked checkbox");
    }

    #endregion

    #region Mouse Interaction Tests

    [TestMethod]
    public async Task Tree_MouseClick_SelectsItem()
    {
        await using var terminal = Hex1bTerminal.CreateBuilder()
            .WithHex1bApp(
                options => options.EnableMouse = true,
                ctx => new TreeWidget([
                    new TreeItemWidget("Item 1"),
                    new TreeItemWidget("Item 2"),
                    new TreeItemWidget("Item 3")
                ]))
            .WithHeadless()
            .WithDimensions(60, 20)
            .Build();

        var runTask = terminal.RunAsync(TestContext.Current.CancellationToken);
        var snapshot = await new Hex1bTerminalInputSequenceBuilder()
            .WaitUntil(s => s.ContainsText("Item 1") && s.ContainsText("Item 2") && s.ContainsText("Item 3"), 
                TimeSpan.FromSeconds(5), "tree to render")
            // Click on Item 2 (row 1, after the indicator)
            .ClickAt(5, 1, MouseButton.Left)
            .Wait(50)
            .Capture("after_click")
            .Ctrl().Key(Hex1bKey.C)
            .Build()
            .ApplyWithCaptureAsync(terminal, TestContext.Current.CancellationToken);
        await runTask;

        Assert.IsTrue(IsFocused(snapshot, "Item 2"), "Item 2 should be focused after click");
    }

    [TestMethod]
    public async Task Tree_AutomationDoubleClick_WithoutRecentClick_ActivatesItem()
    {
        string? activated = null;

        await using var terminal = Hex1bTerminal.CreateBuilder()
            .WithHex1bApp(
                options => options.EnableMouse = true,
                ctx => new TreeWidget([
                    new TreeItemWidget("Item 1"),
                    new TreeItemWidget("Item 2").OnActivated(_ => Volatile.Write(ref activated, "Item 2")),
                    new TreeItemWidget("Item 3")
                ]))
            .WithHeadless()
            .WithDimensions(60, 20)
            .Build();

        var runTask = terminal.RunAsync(TestContext.Current.CancellationToken);
        await new Hex1bTerminalInputSequenceBuilder()
            .WaitUntil(s => s.ContainsText("Item 2"), TimeSpan.FromSeconds(5), "tree to render")
            // A synthesized double-click carries its own click count, so it must activate
            // without depending on a preceding click inside the 500 ms multi-click window.
            .DoubleClickAt(5, 1, MouseButton.Left)
            .WaitUntil(_ => Volatile.Read(ref activated) is not null, TimeSpan.FromSeconds(5), "item to activate")
            .Ctrl().Key(Hex1bKey.C)
            .Build()
            .ApplyAsync(terminal, TestContext.Current.CancellationToken);
        await runTask;

        Assert.AreEqual("Item 2", activated);
    }

    #endregion

    #region Border Containment Tests

    [TestMethod]
    public async Task Tree_InBorder_RendersCorrectly()
    {
        await using var terminal = Hex1bTerminal.CreateBuilder()
            .WithHex1bApp(ctx => ctx.Border(b => [
                b.Tree(
                    new TreeItemWidget("Root").Expanded().Children(
                        new TreeItemWidget("Child 1"),
                        new TreeItemWidget("Child 2")
                    )
                )
            ]).Title("My Tree"))
            .WithHeadless()
            .WithDimensions(40, 15)
            .Build();

        var runTask = terminal.RunAsync(TestContext.Current.CancellationToken);
        var snapshot = await new Hex1bTerminalInputSequenceBuilder()
            .WaitUntil(s => s.ContainsText("My Tree") && s.ContainsText("Root"), TimeSpan.FromSeconds(5), "bordered tree to render")
            .Capture("final")
            .Ctrl().Key(Hex1bKey.C)
            .Build()
            .ApplyWithCaptureAsync(terminal, TestContext.Current.CancellationToken);
        await runTask;

        // Verify border is present
        Assert.IsTrue(snapshot.ContainsText("My Tree"), "Border title should be visible");
        Assert.IsTrue(snapshot.ContainsText("┌") || snapshot.ContainsText("╭"), "Border top-left corner should be visible");
        Assert.IsTrue(snapshot.ContainsText("┐") || snapshot.ContainsText("╮"), "Border top-right corner should be visible");
        
        // Verify tree content is inside
        Assert.IsTrue(snapshot.ContainsText("Root"));
        Assert.IsTrue(snapshot.ContainsText("Child 1"));
        Assert.IsTrue(snapshot.ContainsText("Child 2"));
    }

    [TestMethod]
    public async Task Tree_InBorder_BorderCornersAtCorrectPositions()
    {
        await using var terminal = Hex1bTerminal.CreateBuilder()
            .WithHex1bApp(ctx => ctx.Border(b => [
                b.Tree(
                    new TreeItemWidget("Item 1"),
                    new TreeItemWidget("Item 2")
                )
            ]))
            .WithHeadless()
            .WithDimensions(30, 10)
            .Build();

        var runTask = terminal.RunAsync(TestContext.Current.CancellationToken);
        var snapshot = await new Hex1bTerminalInputSequenceBuilder()
            .WaitUntil(s => s.ContainsText("Item 1"), TimeSpan.FromSeconds(5), "tree to render")
            .Capture("final")
            .Ctrl().Key(Hex1bKey.C)
            .Build()
            .ApplyWithCaptureAsync(terminal, TestContext.Current.CancellationToken);
        await runTask;

        // Check top-left corner at (0,0)
        var topLeft = snapshot.GetCell(0, 0);
        Assert.IsTrue(topLeft.Character == "┌" || topLeft.Character == "╭", $"Top-left should be border corner, got '{topLeft.Character}'");
        
        // Check top-right corner (find the right edge)
        var positions = snapshot.FindText("┐");
        if (positions.Count == 0)
        {
            positions = snapshot.FindText("╮");
        }
        Assert.IsNotEmpty(positions);
    }

    [TestMethod]
    public async Task Tree_InNestedBorders_RendersCorrectly()
    {
        await using var terminal = Hex1bTerminal.CreateBuilder()
            .WithHex1bApp(ctx => ctx.Border(b => [
                b.Border(inner => [
                    inner.Tree(
                        new TreeItemWidget("Deep Item")
                    )
                ]).Title("Inner")
            ]).Title("Outer"))
            .WithHeadless()
            .WithDimensions(50, 15)
            .Build();

        var runTask = terminal.RunAsync(TestContext.Current.CancellationToken);
        var snapshot = await new Hex1bTerminalInputSequenceBuilder()
            .WaitUntil(s => s.ContainsText("Outer") && s.ContainsText("Inner") && s.ContainsText("Deep Item"), 
                TimeSpan.FromSeconds(5), "nested borders to render")
            .Capture("final")
            .Ctrl().Key(Hex1bKey.C)
            .Build()
            .ApplyWithCaptureAsync(terminal, TestContext.Current.CancellationToken);
        await runTask;

        Assert.IsTrue(snapshot.ContainsText("Outer"));
        Assert.IsTrue(snapshot.ContainsText("Inner"));
        Assert.IsTrue(snapshot.ContainsText("Deep Item"));
    }

    #endregion

    #region Clipping Tests

    [TestMethod]
    public async Task Tree_Clipping_LongLabelsTruncated()
    {
        var longLabel = "This is a very long label that should be clipped when rendered in a narrow container";
        
        await using var terminal = Hex1bTerminal.CreateBuilder()
            .WithHex1bApp(ctx => ctx.Border(b => [
                b.Tree(
                    new TreeItemWidget(longLabel)
                )
            ]).FixedWidth(30))
            .WithHeadless()
            .WithDimensions(80, 10)
            .Build();

        var runTask = terminal.RunAsync(TestContext.Current.CancellationToken);
        var snapshot = await new Hex1bTerminalInputSequenceBuilder()
            .WaitUntil(s => s.ContainsText("This is"), TimeSpan.FromSeconds(5), "tree to render")
            .Capture("final")
            .Ctrl().Key(Hex1bKey.C)
            .Build()
            .ApplyWithCaptureAsync(terminal, TestContext.Current.CancellationToken);
        await runTask;

        // The full label should NOT appear (it should be clipped)
        Assert.IsFalse(snapshot.ContainsText("narrow container"), "Long text should be clipped");
        // But the beginning should be visible
        Assert.IsTrue(snapshot.ContainsText("This is"), "Beginning of text should be visible");
    }

    [TestMethod]
    public async Task Tree_Clipping_ContentStaysWithinBorder()
    {
        await using var terminal = Hex1bTerminal.CreateBuilder()
            .WithHex1bApp(ctx => ctx.HStack(h => [
                h.Border(b => [
                    b.Tree(
                        new TreeItemWidget("Left Tree Item")
                    )
                ]).FixedWidth(20),
                h.Border(b => [
                    b.Text("Right Side")
                ]).FixedWidth(20)
            ]))
            .WithHeadless()
            .WithDimensions(50, 10)
            .Build();

        var runTask = terminal.RunAsync(TestContext.Current.CancellationToken);
        using var snapshot = await new Hex1bTerminalInputSequenceBuilder()
            .WaitUntil(s => s.ContainsText("Left Tree") && s.ContainsText("Right Side"), 
                TimeSpan.FromSeconds(5), "side-by-side content to render")
            .Capture("final")
            .Build()
            .ApplyWithCaptureAsync(terminal, TestContext.Current.CancellationToken);
        
        using var __ = await new Hex1bTerminalInputSequenceBuilder()
            .Ctrl().Key(Hex1bKey.C)
            .Build()
            .ApplyAsync(terminal, TestContext.Current.CancellationToken);
        await runTask;

        // Find the position of "Right Side" - it should be in the right panel
        var rightPositions = snapshot.FindText("Right");
        Assert.IsNotEmpty(rightPositions);
        var (rightLine, rightColumn) = rightPositions[0];
        
        // The right content should be past column 20 (the left panel's width)
        Assert.IsTrue(rightColumn >= 18, $"Right content should be in right panel, but was at column {rightColumn}");
    }

    #endregion

    #region Tab Navigation Between Trees

    [TestMethod]
    public async Task Tree_TabNavigatesBetweenMultipleTrees()
    {
        await using var terminal = Hex1bTerminal.CreateBuilder()
            .WithHex1bApp(ctx => ctx.HStack(h => [
                h.Border(b => [
                    b.Tree(
                        new TreeItemWidget("Left Item 1"),
                        new TreeItemWidget("Left Item 2")
                    )
                ]).Title("Left"),
                h.Border(b => [
                    b.Tree(
                        new TreeItemWidget("Right Item 1"),
                        new TreeItemWidget("Right Item 2")
                    )
                ]).Title("Right")
            ]))
            .WithHeadless()
            .WithDimensions(60, 15)
            .Build();

        var runTask = terminal.RunAsync(TestContext.Current.CancellationToken);
        
        // First capture: Left tree has focus
        var captureLeft = await new Hex1bTerminalInputSequenceBuilder()
            .WaitUntil(s => s.ContainsText("Left Item 1") && s.ContainsText("Right Item 1"), 
                TimeSpan.FromSeconds(5), "trees to render")
            .Capture("left_focused")
            .Build()
            .ApplyWithCaptureAsync(terminal, TestContext.Current.CancellationToken);
        
        // Tab to right tree and capture
        var captureRight = await new Hex1bTerminalInputSequenceBuilder()
            .Tab()
            .Wait(50)
            .Capture("right_focused")
            .Ctrl().Key(Hex1bKey.C)
            .Build()
            .ApplyWithCaptureAsync(terminal, TestContext.Current.CancellationToken);
        
        await runTask;

        // Left tree should have focus initially
        Assert.IsTrue(IsFocused(captureLeft, "Left Item 1"), "Left Item 1 should be initially focused");
        
        // After Tab, right tree should have focus
        Assert.IsTrue(IsFocused(captureRight, "Right Item 1"), "Right Item 1 should be focused after Tab");
    }

    #endregion

    #region Deep Tree Navigation

    [TestMethod]
    public async Task Tree_DeepNavigation_TraversesAllLevels()
    {
        await using var terminal = Hex1bTerminal.CreateBuilder()
            .WithHex1bApp(ctx => CreateDeepTree())
            .WithHeadless()
            .WithDimensions(60, 20)
            .Build();

        var runTask = terminal.RunAsync(TestContext.Current.CancellationToken);
        var snapshot = await new Hex1bTerminalInputSequenceBuilder()
            .WaitUntil(s => s.ContainsText("Level 0") && s.ContainsText("Level 4"), 
                TimeSpan.FromSeconds(5), "deep tree to render")
            // Navigate all the way down
            .Down()  // Level 1
            .Down()  // Level 2
            .Down()  // Level 3
            .Down()  // Level 4
            .Wait(50)
            .Capture("at_level_4")
            .Ctrl().Key(Hex1bKey.C)
            .Build()
            .ApplyWithCaptureAsync(terminal, TestContext.Current.CancellationToken);
        await runTask;

        Assert.IsTrue(IsFocused(snapshot, "Level 4"), "Level 4 should be focused after navigating down");
    }

    [TestMethod]
    public async Task Tree_DeepNavigation_LeftArrowNavigatesToParent()
    {
        using var workload = new Hex1bAppWorkloadAdapter();
        using var terminal = Hex1bTerminal.CreateBuilder()
            .WithWorkload(workload)
            .WithHeadless()
            .WithDimensions(60, 20)
            .Build();

        using var app = new Hex1bApp(
            ctx => Task.FromResult<Hex1bWidget>(CreateDeepTree()),
            new Hex1bAppOptions { WorkloadAdapter = workload }
        );

        var runTask = app.RunAsync(TestContext.Current.CancellationToken);
        var snapshot = await new Hex1bTerminalInputSequenceBuilder()
            .WaitUntil(s => s.ContainsText("Level 0") && s.ContainsText("Level 4"), 
                TimeSpan.FromSeconds(5), "deep tree to render")
            // Navigate to Level 4
            .Down().Down().Down().Down()
            // Left on Level 4 (leaf, no children) moves to parent Level 3
            .Left()
            .Wait(50)
            .Capture("at_level_3")
            .Ctrl().Key(Hex1bKey.C)
            .Build()
            .ApplyWithCaptureAsync(terminal, TestContext.Current.CancellationToken);
        await runTask;

        // Level 4 has no children, so Left moves to parent Level 3
        Assert.IsTrue(IsFocused(snapshot, "Level 3"), "Level 3 should be focused after Left from Level 4 (move to parent)");
    }

    #endregion

    #region Guide Style Verification

    [TestMethod]
    [DataRow("├─ ", "└─ ", "│  ", "├─", "└─")]  // Unicode (default)
    [DataRow("+- ", "\\- ", "|  ", "+-", "\\-")]  // ASCII
    [DataRow("┣━ ", "┗━ ", "┃  ", "┣━", "┗━")]  // Bold
    [DataRow("╠═ ", "╚═ ", "║  ", "╠═", "╚═")]  // Double
    public async Task Tree_GuideTheme_RendersCorrectCharacters(
        string branch, string lastBranch, string vertical, 
        string expectedBranch, string expectedLastBranch)
    {
        await using var terminal = Hex1bTerminal.CreateBuilder()
            .WithHex1bApp(ctx => ctx.ThemePanel(
                theme => theme
                    .Set(Theming.TreeTheme.Branch, branch)
                    .Set(Theming.TreeTheme.LastBranch, lastBranch)
                    .Set(Theming.TreeTheme.Vertical, vertical),
                new TreeWidget([
                    new TreeItemWidget("Root").Expanded().Children(
                        new TreeItemWidget("Child 1"),
                        new TreeItemWidget("Child 2")
                    )
                ])))
            .WithHeadless()
            .WithDimensions(40, 10)
            .Build();

        var runTask = terminal.RunAsync(TestContext.Current.CancellationToken);
        var snapshot = await new Hex1bTerminalInputSequenceBuilder()
            .WaitUntil(s => s.ContainsText("Root") && s.ContainsText("Child 1") && s.ContainsText("Child 2"), 
                TimeSpan.FromSeconds(5), "tree to render")
            .Capture("final")
            .Ctrl().Key(Hex1bKey.C)
            .Build()
            .ApplyWithCaptureAsync(terminal, TestContext.Current.CancellationToken);
        await runTask;

        // At least one of branch or lastBranch should be present
        Assert.IsTrue(snapshot.ContainsText(expectedBranch) || snapshot.ContainsText(expectedLastBranch), $"Should contain guide characters ('{expectedBranch}' or '{expectedLastBranch}')");
    }

    #endregion

    #region Expand/Collapse Event Tests

    [TestMethod]
    public async Task Tree_OnExpanded_FiresEvent()
    {
        var expandedLabel = "";
        using var workload = new Hex1bAppWorkloadAdapter();
        using var terminal = Hex1bTerminal.CreateBuilder()
            .WithWorkload(workload)
            .WithHeadless()
            .WithDimensions(40, 10)
            .Build();

        using var app = new Hex1bApp(
            ctx => Task.FromResult<Hex1bWidget>(new TreeWidget([
                new TreeItemWidget("Parent")
                    .OnExpanded(e => { expandedLabel = e.Item.Label; })
                    .Children(
                        new TreeItemWidget("Child")
                    )
            ])),
            new Hex1bAppOptions { WorkloadAdapter = workload }
        );

        var runTask = app.RunAsync(TestContext.Current.CancellationToken);
        await new Hex1bTerminalInputSequenceBuilder()
            .WaitUntil(s => s.ContainsText("Parent"), TimeSpan.FromSeconds(5), "tree to render")
            .Right()  // Expand
            .WaitUntil(s => s.ContainsText("Child"), TimeSpan.FromSeconds(5), "child to appear")
            .Ctrl().Key(Hex1bKey.C)
            .Build()
            .ApplyWithCaptureAsync(terminal, TestContext.Current.CancellationToken);
        await runTask;

        Assert.AreEqual("Parent", expandedLabel);
    }

    [TestMethod]
    public async Task Tree_OnCollapsed_FiresEvent()
    {
        var collapsedLabel = "";
        using var workload = new Hex1bAppWorkloadAdapter();
        using var terminal = Hex1bTerminal.CreateBuilder()
            .WithWorkload(workload)
            .WithHeadless()
            .WithDimensions(40, 10)
            .Build();

        using var app = new Hex1bApp(
            ctx => Task.FromResult<Hex1bWidget>(new TreeWidget([
                new TreeItemWidget("Parent").Expanded()
                    .OnCollapsed(e => { collapsedLabel = e.Item.Label; })
                    .Children(
                        new TreeItemWidget("Child")
                    )
            ])),
            new Hex1bAppOptions { WorkloadAdapter = workload }
        );

        var runTask = app.RunAsync(TestContext.Current.CancellationToken);
        await new Hex1bTerminalInputSequenceBuilder()
            .WaitUntil(s => s.ContainsText("Parent") && s.ContainsText("Child"), TimeSpan.FromSeconds(5), "tree to render expanded")
            .Left()  // Collapse
            .WaitUntil(s => !s.ContainsText("Child"), TimeSpan.FromSeconds(5), "child to disappear")
            .Ctrl().Key(Hex1bKey.C)
            .Build()
            .ApplyWithCaptureAsync(terminal, TestContext.Current.CancellationToken);
        await runTask;

        Assert.AreEqual("Parent", collapsedLabel);
    }

    [TestMethod]
    public async Task Tree_OnExpanding_AsyncLazyLoadsChildren()
    {
        var loadCalled = new TaskCompletionSource<bool>();
        
        // Direct unit test - reconcile and expand manually
        var widget = new TreeItemWidget("Parent")
            .OnExpanding(async e => {
                loadCalled.TrySetResult(true);
                await Task.Delay(10);
                return [new TreeItemWidget("LazyChild")];
            });
        
        var treeWidget = new TreeWidget([widget]);
        var context = ReconcileContext.CreateRoot();
        var treeNode = await treeWidget.ReconcileAsync(null, context) as TreeNode;
        
        // Verify initial state
        Assert.IsTrue(treeNode!.Items[0].HasChildren, "HasChildren should be true");
        Assert.IsNotNull(treeNode.Items[0].SourceWidget?.ExpandingAsyncHandler);
        Assert.IsEmpty(treeNode.Items[0].Children);
        TestSeq.Single(treeNode.FlattenedItems); // Only Parent
        
        // Expand - this starts async work in background
        var focusRing = new FocusRing();
        var ctx = new InputBindingActionContext(focusRing, null, default);
        await treeNode.ToggleExpandAsync(treeNode.Items[0], ctx);
        
        // Wait for the async handler to be called (with timeout)
        var wasLoaded = await loadCalled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(wasLoaded, "OnExpanding handler should have been called");
        
        // Wait a bit more for the children to be loaded
        await Task.Delay(100);
        
        // Verify expanded state
        Assert.IsTrue(treeNode.Items[0].IsExpanded, "Should be expanded");
        TestSeq.Single(treeNode.Items[0].Children);
        Assert.AreEqual("LazyChild", treeNode.Items[0].Children[0].Label);
        Assert.AreEqual(2, treeNode.FlattenedItems.Count); // Parent + LazyChild
    }

    #endregion

    #region Initial State Tests

    [TestMethod]
    public async Task Tree_FirstItemFocusedOnRender()
    {
        await using var terminal = Hex1bTerminal.CreateBuilder()
            .WithHex1bApp(ctx => new TreeWidget([
                new TreeItemWidget("First"),
                new TreeItemWidget("Second"),
                new TreeItemWidget("Third")
            ]))
            .WithHeadless()
            .WithDimensions(40, 10)
            .Build();

        var runTask = terminal.RunAsync(TestContext.Current.CancellationToken);
        var snapshot = await new Hex1bTerminalInputSequenceBuilder()
            .WaitUntil(s => s.ContainsText("First") && s.ContainsText("Second") && s.ContainsText("Third"), 
                TimeSpan.FromSeconds(5), "tree to render")
            .Capture("initial")
            .Ctrl().Key(Hex1bKey.C)
            .Build()
            .ApplyWithCaptureAsync(terminal, TestContext.Current.CancellationToken);
        await runTask;

        Assert.IsTrue(IsFocused(snapshot, "First"), "First item should be initially focused");
    }

    [TestMethod]
    public async Task Tree_PreExpandedItems_ShowChildren()
    {
        await using var terminal = Hex1bTerminal.CreateBuilder()
            .WithHex1bApp(ctx => new TreeWidget([
                new TreeItemWidget("Root").Expanded().Children(
                    new TreeItemWidget("Visible Child")
                )
            ]))
            .WithHeadless()
            .WithDimensions(40, 10)
            .Build();

        var runTask = terminal.RunAsync(TestContext.Current.CancellationToken);
        var snapshot = await new Hex1bTerminalInputSequenceBuilder()
            .WaitUntil(s => s.ContainsText("Root") && s.ContainsText("Visible Child"), 
                TimeSpan.FromSeconds(5), "tree to render with expanded item")
            .Capture("initial")
            .Ctrl().Key(Hex1bKey.C)
            .Build()
            .ApplyWithCaptureAsync(terminal, TestContext.Current.CancellationToken);
        await runTask;

        Assert.IsTrue(snapshot.ContainsText("Visible Child"), "Pre-expanded item should show children");
    }

    #endregion

    #region Border Rendering Investigation

    [TestMethod]
    public async Task Tree_BorderRendering_Investigation()
    {
        using var workload = new Hex1bAppWorkloadAdapter();
        using var terminal = Hex1bTerminal.CreateBuilder()
            .WithWorkload(workload)
            .WithHeadless()
            .WithDimensions(100, 30)
            .Build();

        using var app = new Hex1bApp(
            ctx => Task.FromResult<Hex1bWidget>(ctx.VStack(v => [
                v.Text("🌳 Tree Widget Demo"),
                v.Separator(),
                
                v.HStack(h => [
                    h.Border(b => [
                        b.Tree(
                            new TreeItemWidget("Root").Icon("📁").Expanded().Children(
                                new TreeItemWidget("Documents").Icon("📁").Expanded().Children(
                                    new TreeItemWidget("report.docx").Icon("📄"),
                                    new TreeItemWidget("notes.txt").Icon("📄")
                                ),
                                new TreeItemWidget("Pictures").Icon("📸").Expanded().Children(
                                    new TreeItemWidget("photo.jpg").Icon("📷")
                                )
                            )
                        ).FillHeight()
                    ]).Title("📂 Files").FillWidth().FillHeight(),
                    
                    h.Border(b => [
                        b.Tree(
                            new TreeItemWidget("Options").Expanded().Children(
                                new TreeItemWidget("Option A"),
                                new TreeItemWidget("Option B")
                            )
                        ).MultiSelect().FillHeight()
                    ]).Title("✅ Select").FillWidth().FillHeight()
                ]).FillHeight()
            ])),
            new Hex1bAppOptions { WorkloadAdapter = workload }
        );

        var runTask = app.RunAsync(TestContext.Current.CancellationToken);
        var snapshot = await new Hex1bTerminalInputSequenceBuilder()
            .WaitUntil(s => s.ContainsText("Tree Widget Demo"), TimeSpan.FromSeconds(5), "demo to render")
            .Capture("border_investigation")
            .Ctrl().Key(Hex1bKey.C)
            .Build()
            .ApplyWithCaptureAsync(terminal, TestContext.Current.CancellationToken);
        await runTask;

        // Verify borders are present and correctly rendered
        Assert.IsTrue(snapshot.ContainsText("📂 Files"), "Left border title should be visible");
        Assert.IsTrue(snapshot.ContainsText("✅ Select"), "Right border title should be visible");
        
        // Verify that borders are correctly aligned at cell level
        // The two borders should be at columns 49 and 50 on line 7 (Pictures line)
        var leftBorderCell = snapshot.GetCell(49, 7);
        var rightBorderCell = snapshot.GetCell(50, 7);
        Assert.AreEqual("│", leftBorderCell.Character);
        Assert.AreEqual("│", rightBorderCell.Character);
    }

    #endregion

    #region Async Expansion Tests

    [TestMethod]
    public async Task Tree_AsyncExpansion_ShowsChildrenAfterLoad()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var releaseLoad = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        
        using var workload = new Hex1bAppWorkloadAdapter();
        using var terminal = Hex1bTerminal.CreateBuilder()
            .WithWorkload(workload)
            .WithHeadless()
            .WithDimensions(60, 20)
            .Build();

        using var app = new Hex1bApp(
            ctx => Task.FromResult<Hex1bWidget>(ctx.VStack(v => [
                v.Tree(
                    new TreeItemWidget("Parent").Icon("📁")
                        .OnExpanding(async e => {
                            loadStarted.TrySetResult();
                            await releaseLoad.Task.WaitAsync(e.Context.CancellationToken);
                            return [
                                new TreeItemWidget("Child1").Icon("📄"),
                                new TreeItemWidget("Child2").Icon("📄")
                            ];
                        })
                ).FillHeight()
            ])),
            new Hex1bAppOptions { WorkloadAdapter = workload }
        );

        var runTask = app.RunAsync(cancellation.Token);
        try
        {
            await new Hex1bTerminalInputSequenceBuilder()
                .WaitUntil(s => s.ContainsText(CollapsedIndicator) && IsFocused(s, "Parent"),
                    TimeSpan.FromSeconds(5), "collapsed parent to receive focus")
                .Right()
                .Build()
                .ApplyAsync(terminal, TestContext.Current.CancellationToken);

            await loadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            using var loadingSnapshot = await new Hex1bTerminalInputSequenceBuilder()
                .WaitUntil(s => s.ContainsText("Parent") && SpinnerStyle.Dots.Frames.Any(s.ContainsText),
                    TimeSpan.FromSeconds(5), "loading spinner before children are released")
                .Build()
                .ApplyAsync(terminal, TestContext.Current.CancellationToken);
            Assert.IsFalse(loadingSnapshot.ContainsText("Child1"));
            Assert.IsFalse(loadingSnapshot.ContainsText("Child2"));

            releaseLoad.TrySetResult();
            using var finalSnapshot = await new Hex1bTerminalInputSequenceBuilder()
                .WaitUntil(s => s.ContainsText(ExpandedIndicator)
                    && s.ContainsText("Child1") && s.ContainsText("Child2"),
                    TimeSpan.FromSeconds(5), "expanded parent and both loaded children")
                .Capture("async_expansion_loaded")
                .Build()
                .ApplyWithCaptureAsync(terminal, TestContext.Current.CancellationToken);

            var finalText = finalSnapshot.GetScreenText();
            Assert.IsTrue(finalSnapshot.ContainsText(ExpandedIndicator), $"Parent should show expanded indicator. Screen:\n{finalText}");
            Assert.IsTrue(finalSnapshot.ContainsText("Child1"), $"Child1 should be visible after expansion. Screen:\n{finalText}");
            Assert.IsTrue(finalSnapshot.ContainsText("Child2"), $"Child2 should be visible after expansion. Screen:\n{finalText}");
        }
        finally
        {
            cancellation.Cancel();
            await runTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
    }

    [TestMethod]
    public async Task Tree_AsyncExpansion_CompletesAfterReconcile_RendersExpandedIndicator()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var releaseLoad = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var expansionCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        TreeNode? treeNode = null;
        var completionPlaced = false;

        var tree = new TreeWidget([
            new TreeItemWidget("Parent").OnExpanding(async e =>
            {
                await releaseLoad.Task.WaitAsync(e.Context.CancellationToken);
                return [new TreeItemWidget("Child1"), new TreeItemWidget("Child2")];
            })
        ]).FillHeight().InputBindings(bindings =>
        {
            bindings.Key(Hex1bKey.RightArrow).Action(async context =>
            {
                treeNode = TestSeq.IsType<TreeNode>(context.FocusedNode);
                var item = TestSeq.Single(treeNode.Items);
                var trackedContext = new InputBindingActionContext(
                    new FocusRing(),
                    cancellationToken: context.CancellationToken,
                    invalidate: () =>
                    {
                        context.Invalidate();
                        // Observe the real completion wakeup, after the flattened view is rebuilt.
                        if (!item.IsLoading && item.IsExpanded)
                            expansionCompleted.TrySetResult();
                    });
                await treeNode.ToggleExpandAsync(item, trackedContext);
            });
        });
        var observer = new TestWidget().OnReconcile(_ =>
        {
            if (completionPlaced || treeNode?.Items[0].LoadingSpinnerNode == null)
                return;

            // Finish loading after the spinner is reconciled but before this frame renders.
            // Do not request another render: only expansion's own wakeup may drive recovery.
            completionPlaced = true;
            releaseLoad.TrySetResult();
            expansionCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellation.Token)
                .GetAwaiter().GetResult();
            Assert.IsFalse(treeNode.Items[0].IsLoading);
            Assert.AreEqual(3, treeNode.FlattenedItems.Count);
            Assert.IsNotNull(treeNode.Items[0].LoadingSpinnerNode);
        });

        await using var terminal = Hex1bTerminal.CreateBuilder()
            .WithHex1bApp(
                options => options.EnableRescue = false,
                _ => _ => new VStackWidget([tree, observer]))
            .WithHeadless()
            .WithDimensions(60, 20)
            .Build();

        var runTask = Task.Run(() => terminal.RunAsync(cancellation.Token), cancellation.Token);
        try
        {
            using var snapshot = await new Hex1bTerminalInputSequenceBuilder()
                .WaitUntil(s => s.ContainsText(CollapsedIndicator) && IsFocused(s, "Parent"),
                    TimeSpan.FromSeconds(5), "collapsed parent to receive focus")
                .Right()
                .WaitUntil(s => s.ContainsText(ExpandedIndicator)
                    && s.ContainsText("Child1") && s.ContainsText("Child2"),
                    TimeSpan.FromSeconds(5), "expanded parent and both children after completion during reconciliation")
                .Build()
                .ApplyAsync(terminal, TestContext.Current.CancellationToken);

            Assert.IsTrue(completionPlaced, "Loading must complete between reconciliation and rendering.");
        }
        finally
        {
            cancellation.Cancel();
            await runTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
    }

    [TestMethod]
    public async Task Tree_AsyncExpansion_ShowsSpinnerDuringLoad()
    {
        var loadStarted = new TaskCompletionSource<bool>();
        var spinnerFramesSeen = new List<string>();
        
        using var workload = new Hex1bAppWorkloadAdapter();
        using var terminal = Hex1bTerminal.CreateBuilder()
            .WithWorkload(workload)
            .WithHeadless()
            .WithDimensions(60, 20)
            .Build();

        using var app = new Hex1bApp(
            ctx => Task.FromResult<Hex1bWidget>(ctx.VStack(v => [
                v.Tree(
                    new TreeItemWidget("Parent").Icon("📁")
                        .OnExpanding(async e => {
                            loadStarted.TrySetResult(true);
                            await Task.Delay(500); // Delay long enough to capture spinner frames
                            return [new TreeItemWidget("Child").Icon("📄")];
                        })
                ).FillHeight()
            ])),
            new Hex1bAppOptions { WorkloadAdapter = workload }
        );

        var runTask = app.RunAsync(TestContext.Current.CancellationToken);

        // Wait for initial render - same as passing test
        await new Hex1bTerminalInputSequenceBuilder()
            .WaitUntil(s => s.ContainsText("Parent"), TimeSpan.FromSeconds(5), "tree to render")
            .Build()
            .ApplyAsync(terminal, TestContext.Current.CancellationToken);

        // Capture initial state for debugging
        var initialSnapshot = terminal.CreateSnapshot();
        var initialText = initialSnapshot.GetScreenText();

        // Press Tab to ensure tree has focus, then Right arrow to expand - exact same as passing test
        await new Hex1bTerminalInputSequenceBuilder()
            .Key(Hex1bKey.Tab) // Ensure focus
            .Wait(TimeSpan.FromMilliseconds(100))
            .Key(Hex1bKey.RightArrow)
            .Wait(TimeSpan.FromMilliseconds(100))
            .Build()
            .ApplyAsync(terminal, TestContext.Current.CancellationToken);

        // Check if load was even triggered - same as passing test
        var loadTriggered = await Task.WhenAny(
            loadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5)),
            Task.Delay(TimeSpan.FromSeconds(5))
        ) == loadStarted.Task;
        
        if (!loadTriggered)
        {
            var debugSnapshot = terminal.CreateSnapshot();
            var debugText = debugSnapshot.GetScreenText();
            Assert.Fail($"OnExpanding handler was not called after Tab+RightArrow.\n\nInitial:\n{initialText}\n\nAfter:\n{debugText}");
        }
        
        // Capture immediately after loadStarted fires - should show loading state
        var loadingSnapshot = terminal.CreateSnapshot();
        var loadingText = loadingSnapshot.GetScreenText();
        spinnerFramesSeen.Add($"Immediately after loadStarted:\n{loadingText}");
        
        // Wait a bit for spinner to render, then capture several frames
        for (int i = 0; i < 5; i++)
        {
            await Task.Delay(80); // Match spinner interval
            var snapshot = terminal.CreateSnapshot();
            var text = snapshot.GetScreenText();
            spinnerFramesSeen.Add($"Frame {i} (+{(i+1)*80}ms):\n{text}");
        }
        
        // Wait for expansion to complete (500ms delay in handler)
        await Task.Delay(300);
        
        // Exit app
        await new Hex1bTerminalInputSequenceBuilder()
            .Ctrl().Key(Hex1bKey.C)
            .Build()
            .ApplyAsync(terminal, TestContext.Current.CancellationToken);

        await runTask;

        // Verify we saw spinner animation - dots spinner uses ⠋⠙⠹⠸⠼⠴⠦⠧⠇⠏
        var spinnerChars = new[] { "⠋", "⠙", "⠹", "⠸", "⠼", "⠴", "⠦", "⠧", "⠇", "⠏" };
        var spinnerSeen = spinnerFramesSeen.Any(frame => spinnerChars.Any(c => frame.Contains(c)));
        
        Assert.IsTrue(spinnerSeen, $"Should have seen spinner animation during load. Frames captured:\n{string.Join("\n---\n", spinnerFramesSeen)}");
    }

    #endregion
}
