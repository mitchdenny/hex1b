using System.Text;
using System.Text.Json;
using Hex1b.Automation;
using Hex1b.Input;
using Hex1b.Tokens;
using static Hex1b.Input.KittyKeyboardFlags;

namespace Hex1b.Tests;

[TestClass]
public class KittyKeyboardAutomationTests
{
    private const KittyKeyboardFlags Reserved32 = (KittyKeyboardFlags)32;
    private const KittyKeyboardFlags Reserved64 = (KittyKeyboardFlags)64;
    private const KittyKeyboardFlags ReportAllEvents = ReportAllKeysAsEscapeCodes | ReportEventTypes;

    // Independent wire expectations from the public Kitty specification. No encoder oracle.
    // Reference intents: Ghostty key_encode.zig (events, alternates, associated text),
    // Windows Terminal kittyKeyboardProtocol.cpp (repeat and US base identity),
    // crossterm parse.rs and Neovim tui_spec.lua (event types, modifiers, Escape, keypad).
    [TestMethod]
    [DataRow(None, Hex1bKeyEventType.Press, "x")]
    [DataRow(None, Hex1bKeyEventType.Repeat, "x")]
    [DataRow(None, Hex1bKeyEventType.Release, "")]
    [DataRow(DisambiguateEscapeCodes, Hex1bKeyEventType.Repeat, "x")]
    [DataRow(DisambiguateEscapeCodes, Hex1bKeyEventType.Release, "")]
    [DataRow(DisambiguateEscapeCodes | ReportEventTypes, Hex1bKeyEventType.Press, "x")]
    [DataRow(DisambiguateEscapeCodes | ReportEventTypes, Hex1bKeyEventType.Repeat, "x")]
    [DataRow(DisambiguateEscapeCodes | ReportEventTypes, Hex1bKeyEventType.Release, "\x1b[120;1:3u")]
    [DataRow(ReportAllKeysAsEscapeCodes, Hex1bKeyEventType.Repeat, "\x1b[120u")]
    [DataRow(ReportAllKeysAsEscapeCodes, Hex1bKeyEventType.Release, "")]
    [DataRow(DisambiguateEscapeCodes | ReportAllEvents, Hex1bKeyEventType.Press, "\x1b[120u")]
    [DataRow(DisambiguateEscapeCodes | ReportAllEvents, Hex1bKeyEventType.Repeat, "\x1b[120;1:2u")]
    [DataRow(DisambiguateEscapeCodes | ReportAllEvents, Hex1bKeyEventType.Release, "\x1b[120;1:3u")]
    public async Task KeyEvent_BothAutomationPaths_RespectEventFlags(
        KittyKeyboardFlags flags, Hex1bKeyEventType type, string expected)
    {
        var workload = new RecordingWorkload();
        await using var terminal = Hex1bTerminal.CreateBuilder().WithWorkload(workload).WithHeadless().Build();
        SetFlags(terminal, flags);
        var input = new Hex1bKeyEvent(Hex1bKey.X, "x", Hex1bModifiers.None) { EventType = type };
        var automator = new Hex1bTerminalAutomator(terminal, TimeSpan.FromSeconds(5));

        using (await new Hex1bTerminalInputSequenceBuilder().Key(input).Build()
            .ApplyAsync(terminal, TestContext.Current.CancellationToken))
            workload.AssertAndClear(expected);
        await automator.KeyAsync(input, TestContext.Current.CancellationToken);
        workload.AssertAndClear(expected);
    }

    [TestMethod]
    [DataRow(Hex1bKey.Enter, "\r", "\x1b[13;1:3u")]
    [DataRow(Hex1bKey.Tab, "\t", "\x1b[9;1:3u")]
    [DataRow(Hex1bKey.Backspace, "\x7f", "\x1b[127;1:3u")]
    public async Task KeyEvent_RecoveryKeys_SuppressReleaseUnlessAllKeys(
        Hex1bKey key, string legacy, string release)
    {
        var workload = new RecordingWorkload();
        await using var terminal = Hex1bTerminal.CreateBuilder().WithWorkload(workload).WithHeadless().Build();
        var automator = new Hex1bTerminalAutomator(terminal, TimeSpan.FromSeconds(5));
        var input = new Hex1bKeyEvent(key, "", Hex1bModifiers.None) { EventType = Hex1bKeyEventType.Release };
        var sequence = new Hex1bTerminalInputSequenceBuilder().Key(key).Key(input).Build();

        SetFlags(terminal, DisambiguateEscapeCodes | ReportEventTypes);
        using (await sequence.ApplyAsync(terminal, TestContext.Current.CancellationToken))
            workload.AssertAndClear(legacy);
        await automator.KeyAsync(input, TestContext.Current.CancellationToken);
        workload.AssertAndClear("");

        SetFlags(terminal, DisambiguateEscapeCodes | ReportAllEvents);
        using (await new Hex1bTerminalInputSequenceBuilder().Key(input).Build()
            .ApplyAsync(terminal, TestContext.Current.CancellationToken))
            workload.AssertAndClear(release);
        await automator.KeyAsync(input, TestContext.Current.CancellationToken);
        workload.AssertAndClear(release);
    }

    [TestMethod]
    [DataRow(Hex1bKeyEventType.Press, "\x1b[955:923:108;256;923:769u")]
    [DataRow(Hex1bKeyEventType.Repeat, "\x1b[955:923:108;256:2;923:769u")]
    [DataRow(Hex1bKeyEventType.Release, "\x1b[955:923:108;256:3u")]
    public async Task KeyEvent_ExtendedModifiersAndLayoutMetadata_ArePreservedAndConsumedOnce(
        Hex1bKeyEventType type, string expected)
    {
        var workload = new RecordingWorkload();
        await using var terminal = Hex1bTerminal.CreateBuilder().WithWorkload(workload).WithHeadless().Build();
        SetFlags(terminal, All);
        var input = new Hex1bKeyEvent(Hex1bKey.None, "\u039b\u0301",
            Hex1bModifiers.Shift | Hex1bModifiers.Control | Hex1bModifiers.Alt |
            Hex1bModifiers.CapsLock | Hex1bModifiers.NumLock)
        {
            EventType = type,
            UnicodeKeyCode = 955,
            ShiftedKeyCode = 923,
            BaseLayoutKeyCode = 108
        };
        var sequence = new Hex1bTerminalInputSequenceBuilder().Meta().Hyper().Super().Super()
            .Key(input).Key(Hex1bKey.B).Build();
        using (await sequence.ApplyAsync(terminal, TestContext.Current.CancellationToken))
            workload.AssertAndClear(expected + "\x1b[98;;98u");

        var automator = new Hex1bTerminalAutomator(terminal, TimeSpan.FromSeconds(5));
        await automator.Super().Meta().Hyper().Super().KeyAsync(input, TestContext.Current.CancellationToken);
        workload.AssertAndClear(expected);
        Assert.AreEqual($"Key({type}, Ctrl+Alt+Shift+Super+Hyper+Meta+CapsLock+NumLock+None)",
            TestSeq.Single(automator.CompletedSteps).Description);
        await automator.KeyAsync(Hex1bKey.B, TestContext.Current.CancellationToken);
        workload.AssertAndClear("\x1b[98;;98u");
        Assert.AreEqual(Hex1bModifiers.Shift | Hex1bModifiers.Control | Hex1bModifiers.Alt |
            Hex1bModifiers.CapsLock | Hex1bModifiers.NumLock, input.Modifiers);
    }

    [TestMethod]
    public async Task KeyEvent_AppWorkload_PreservesMetadataWithoutEncoding()
    {
        using var workload = new Hex1bAppWorkloadAdapter();
        await using var terminal = Hex1bTerminal.CreateBuilder().WithWorkload(workload).WithHeadless().Build();
        var input = new Hex1bKeyEvent(Hex1bKey.None, "\u03a9", Hex1bModifiers.Shift)
        {
            EventType = Hex1bKeyEventType.Release,
            UnicodeKeyCode = 969,
            ShiftedKeyCode = 937,
            BaseLayoutKeyCode = 119
        };
        var sequence = new Hex1bTerminalInputSequenceBuilder().Meta().Key(input).Key(Hex1bKey.B).Build();
        var step = TestSeq.IsType<KeyInputStep>(sequence.Steps[0]);
        Assert.AreEqual(input.EventType, step.EventType);
        Assert.AreEqual(input.UnicodeKeyCode, step.UnicodeKeyCode);
        Assert.AreEqual(input.ShiftedKeyCode, step.ShiftedKeyCode);
        Assert.AreEqual(input.BaseLayoutKeyCode, step.BaseLayoutKeyCode);
        using (await sequence.ApplyAsync(terminal, TestContext.Current.CancellationToken))
        {
            Assert.IsTrue(workload.InputEvents.TryRead(out var received));
            Assert.AreEqual(input with { Modifiers = Hex1bModifiers.Shift | Hex1bModifiers.Meta }, received);
            Assert.IsTrue(workload.InputEvents.TryRead(out var next));
            Assert.AreEqual(new Hex1bKeyEvent(Hex1bKey.B, "b", Hex1bModifiers.None), next);
        }
        var automator = new Hex1bTerminalAutomator(terminal, TimeSpan.FromSeconds(5));
        await automator.Meta().KeyAsync(input, TestContext.Current.CancellationToken);
        Assert.IsTrue(workload.InputEvents.TryRead(out var automated));
        Assert.AreEqual(input with { Modifiers = Hex1bModifiers.Shift | Hex1bModifiers.Meta }, automated);
        Assert.IsFalse(workload.InputEvents.TryRead(out _));
    }

    [TestMethod]
    public async Task SyntheticInput_AppWorkload_OnlyInfersShiftedIdentityWithAlternateReporting()
    {
        using var workload = new Hex1bAppWorkloadAdapter();
        await using var terminal = Hex1bTerminal.CreateBuilder().WithWorkload(workload).WithHeadless().Build();
        var ct = TestContext.Current.CancellationToken;
        const Hex1bModifiers shortcut = Hex1bModifiers.Control | Hex1bModifiers.Alt | Hex1bModifiers.Shift;
        var key = new Hex1bKeyEvent(Hex1bKey.A, "", shortcut);
        var typed = new Hex1bKeyEvent(Hex1bKey.D1, "!", Hex1bModifiers.Shift);
        var sequence = new Hex1bTerminalInputSequenceBuilder().Ctrl().Alt().Shift().Key(Hex1bKey.A)
            .Type("!").Key(key).Build();
        var automator = new Hex1bTerminalAutomator(terminal, TimeSpan.FromSeconds(5));

        foreach (var flags in new[] { None, ReportAlternateKeys, ReportAllKeysAsEscapeCodes, Reserved32, None })
        {
            SetFlags(terminal, flags);
            using var snapshot = await sequence.ApplyAsync(terminal, ct);
            var enhanced = flags == ReportAlternateKeys;
            Assert.IsTrue(workload.InputEvents.TryRead(out var receivedKey));
            Assert.AreEqual(enhanced ? key with { ShiftedKeyCode = 'A' } : key, receivedKey);
            Assert.IsTrue(workload.InputEvents.TryRead(out var receivedText));
            Assert.AreEqual(enhanced ? typed with { ShiftedKeyCode = '!' } : typed, receivedText);
            Assert.IsTrue(workload.InputEvents.TryRead(out var explicitKey));
            Assert.AreEqual(key, explicitKey);
            Assert.IsFalse(workload.InputEvents.TryRead(out _));
        }

        await automator.Ctrl().Alt().Shift().KeyAsync(Hex1bKey.A, ct);
        await automator.TypeAsync("!", ct);
        Assert.IsTrue(workload.InputEvents.TryRead(out var automatedKey));
        Assert.AreEqual(key, automatedKey);
        Assert.IsTrue(workload.InputEvents.TryRead(out var automatedText));
        Assert.AreEqual(typed, automatedText);
        Assert.IsFalse(workload.InputEvents.TryRead(out _));
        TestSeq.AreEqual(new[] { "Key(Ctrl+Alt+Shift+A)", "Type(\"!\")" },
            automator.CompletedSteps.Select(step => step.Description));
    }

    [TestMethod]
    public void KeyInputStep_LegacyOutputStaysStableAndExplicitMetadataRoundTrips()
    {
        var step = TestSeq.IsType<KeyInputStep>(TestSeq.Single(new Hex1bTerminalInputSequenceBuilder()
            .Shift().Key(Hex1bKey.A).Build().Steps));
        Assert.AreEqual(new KeyInputStep(Hex1bKey.A, "A", Hex1bModifiers.Shift), step);
        Assert.AreEqual("KeyInputStep { Key = A, Text = A, Modifiers = Shift }", step.ToString());
        using var legacyJson = JsonDocument.Parse(JsonSerializer.Serialize(step));
        TestSeq.AreEqual(new[] { "Key", "Text", "Modifiers" },
            legacyJson.RootElement.EnumerateObject().Select(property => property.Name));

        var explicitStep = step with
        {
            EventType = Hex1bKeyEventType.Repeat, UnicodeKeyCode = 97, ShiftedKeyCode = 65, BaseLayoutKeyCode = 113
        };
        Assert.AreNotEqual(step, explicitStep);
        StringAssert.Contains(explicitStep.ToString(), "ShiftedKeyCode = 65");
        Assert.AreEqual(explicitStep, JsonSerializer.Deserialize<KeyInputStep>(JsonSerializer.Serialize(explicitStep)));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Key_ExtendedModifierPrefixes_CombineWithExplicitModifiersAndReset(bool explicitModifiers)
    {
        var workload = new RecordingWorkload();
        await using var terminal = Hex1bTerminal.CreateBuilder().WithWorkload(workload).WithHeadless().Build();
        SetFlags(terminal, DisambiguateEscapeCodes);
        var builder = new Hex1bTerminalInputSequenceBuilder().Hyper().Super().Meta().Hyper().Ctrl();
        if (explicitModifiers)
            builder.Key(Hex1bKey.D1, Hex1bModifiers.Control);
        else
            builder.Key(Hex1bKey.D1);
        using (await builder.Key(Hex1bKey.D1).Build().ApplyAsync(terminal, TestContext.Current.CancellationToken))
            workload.AssertAndClear("\x1b[49;61u1");

        var automator = new Hex1bTerminalAutomator(terminal, TimeSpan.FromSeconds(5));
        automator.Meta().Super().Hyper().Meta().Ctrl();
        if (explicitModifiers)
            await automator.KeyAsync(Hex1bKey.D1, Hex1bModifiers.Control, TestContext.Current.CancellationToken);
        else
            await automator.KeyAsync(Hex1bKey.D1, TestContext.Current.CancellationToken);
        workload.AssertAndClear("\x1b[49;61u");
        await automator.KeyAsync(Hex1bKey.D1, TestContext.Current.CancellationToken);
        workload.AssertAndClear("1");
    }

    [TestMethod]
    public async Task KeyEvent_SuppressedRelease_StillConsumesPendingModifiers()
    {
        var workload = new RecordingWorkload();
        await using var terminal = Hex1bTerminal.CreateBuilder().WithWorkload(workload).WithHeadless().Build();
        SetFlags(terminal, DisambiguateEscapeCodes);
        var release = new Hex1bKeyEvent(Hex1bKey.X, "x", Hex1bModifiers.None)
        {
            EventType = Hex1bKeyEventType.Release
        };
        using (await new Hex1bTerminalInputSequenceBuilder().Super().Hyper().Meta().Key(release)
            .Key(Hex1bKey.D1).Build().ApplyAsync(terminal, TestContext.Current.CancellationToken))
            workload.AssertAndClear("1");
        var automator = new Hex1bTerminalAutomator(terminal, TimeSpan.FromSeconds(5));
        await automator.Super().Hyper().Meta().KeyAsync(release, TestContext.Current.CancellationToken);
        workload.AssertAndClear("");
        await automator.KeyAsync(Hex1bKey.D1, TestContext.Current.CancellationToken);
        workload.AssertAndClear("1");
    }

    [TestMethod]
    [DataRow(None, "aA!:\u00e9\U0001f642")]
    [DataRow(DisambiguateEscapeCodes, "aA!:\u00e9\U0001f642")]
    [DataRow(ReportEventTypes, "aA!:\u00e9\U0001f642")]
    [DataRow(ReportAlternateKeys, "aA!:\u00e9\U0001f642")]
    [DataRow(DisambiguateEscapeCodes | ReportAlternateKeys, "aA!:\u00e9\U0001f642")]
    [DataRow(ReportAllKeysAsEscapeCodes, "\x1b[97u\x1b[97;2u\x1b[49;2u\x1b[59;2u\x1b[0u\x1b[0u")]
    [DataRow(ReportAllKeysAsEscapeCodes | ReportAlternateKeys, "\x1b[97u\x1b[97:65;2u\x1b[49:33;2u\x1b[59:58;2u\x1b[0u\x1b[0u")]
    [DataRow(ReportAssociatedText, "aA!:\u00e9\U0001f642")]
    [DataRow(ReportAllKeysAsEscapeCodes | ReportAssociatedText, "\x1b[97;;97u\x1b[97;2;65u\x1b[49;2;33u\x1b[59;2;58u\x1b[0;;233u\x1b[0;;128578u")]
    [DataRow(All, "\x1b[97;;97u\x1b[97:65;2;65u\x1b[49:33;2;33u\x1b[59:58;2;58u\x1b[0;;233u\x1b[0;;128578u")]
    public async Task Type_BothAutomationPaths_UseKnownUSIdentitiesButNotInventedUnicodeKeys(
        KittyKeyboardFlags flags, string expected)
    {
        var workload = new RecordingWorkload();
        await using var terminal = Hex1bTerminal.CreateBuilder().WithWorkload(workload).WithHeadless().Build();
        SetFlags(terminal, flags);
        const string text = "aA!:\u00e9\U0001f642";
        using (await new Hex1bTerminalInputSequenceBuilder().Type(text).Build()
            .ApplyAsync(terminal, TestContext.Current.CancellationToken))
            workload.AssertAndClear(expected);
        var automator = new Hex1bTerminalAutomator(terminal, TimeSpan.FromSeconds(5));
        await automator.TypeAsync(text, TestContext.Current.CancellationToken);
        workload.AssertAndClear(expected);
    }

    [TestMethod]
    [DataRow(Hex1bKey.A, "\x1b[97:65;6u")]
    [DataRow(Hex1bKey.D2, "\x1b[50:64;6u")]
    [DataRow(Hex1bKey.OemPlus, "\x1b[61:43;6u")]
    [DataRow(Hex1bKey.Oem1, "\x1b[59:58;6u")]
    public async Task Key_ShiftedSyntheticShortcuts_PreserveKnownShiftedScalar(Hex1bKey key, string expected)
    {
        var workload = new RecordingWorkload();
        await using var terminal = Hex1bTerminal.CreateBuilder().WithWorkload(workload).WithHeadless().Build();
        SetFlags(terminal, DisambiguateEscapeCodes | ReportAlternateKeys);
        using (await new Hex1bTerminalInputSequenceBuilder().Shift().Ctrl().Key(key).Build()
            .ApplyAsync(terminal, TestContext.Current.CancellationToken))
            workload.AssertAndClear(expected);
        using (await new Hex1bTerminalInputSequenceBuilder().Shift().Key(key, Hex1bModifiers.Control).Build()
            .ApplyAsync(terminal, TestContext.Current.CancellationToken))
            workload.AssertAndClear(expected);
        var automator = new Hex1bTerminalAutomator(terminal, TimeSpan.FromSeconds(5));
        await automator.Shift().KeyAsync(key, Hex1bModifiers.Control, TestContext.Current.CancellationToken);
        workload.AssertAndClear(expected);
        await automator.Shift().Ctrl().KeyAsync(key, TestContext.Current.CancellationToken);
        workload.AssertAndClear(expected);
    }

    [TestMethod]
    public async Task KeyEvent_BaseLayoutOnlyAndUnknownText_DoNotInferShiftedIdentity()
    {
        var workload = new RecordingWorkload();
        await using var terminal = Hex1bTerminal.CreateBuilder().WithWorkload(workload).WithHeadless().Build();
        SetFlags(terminal, All);
        var input = new Hex1bKeyEvent(Hex1bKey.None, "\u03a9", Hex1bModifiers.Shift)
        {
            UnicodeKeyCode = 969,
            BaseLayoutKeyCode = 119
        };
        using (await new Hex1bTerminalInputSequenceBuilder().Key(input).Build()
            .ApplyAsync(terminal, TestContext.Current.CancellationToken))
            workload.AssertAndClear("\x1b[969::119;2;937u");
        var automator = new Hex1bTerminalAutomator(terminal, TimeSpan.FromSeconds(5));
        await automator.KeyAsync(input, TestContext.Current.CancellationToken);
        workload.AssertAndClear("\x1b[969::119;2;937u");
        Assert.IsNull(TextInputStep.CharToKeyEvent('\u00c9').ShiftedKeyCode);
        Assert.IsNull(TextInputStep.CharToKeyEvent('\u00c9').UnicodeKeyCode);
        Assert.IsNull(TextInputStep.CharToKeyEvent('\u00c9').BaseLayoutKeyCode);
    }

    [TestMethod]
    public async Task Automation_ReplayedSequenceAndCachedKeys_UseLiveModes()
    {
        var workload = new RecordingWorkload();
        await using var terminal = Hex1bTerminal.CreateBuilder().WithWorkload(workload).WithHeadless().Build();
        var automator = new Hex1bTerminalAutomator(terminal, TimeSpan.FromSeconds(5));
        var sequence = new Hex1bTerminalInputSequenceBuilder()
            .Ctrl().Key(Hex1bKey.C)
            .Key(new Hex1bKeyEvent(Hex1bKey.Escape, "", Hex1bModifiers.None)
            {
                EventType = Hex1bKeyEventType.Release
            })
            .Key(Hex1bKey.NumPad1).Type("!").Build();

        foreach (var (flags, enhanced) in new[]
        {
            (None, false), (All, true), (Reserved32, false), (All | Reserved32, true),
            (Reserved64, false), (All | Reserved64, true), (None, false)
        })
        {
            SetFlags(terminal, flags);
            using (await sequence.ApplyAsync(terminal, TestContext.Current.CancellationToken))
                workload.AssertAndClear(enhanced
                    ? "\x1b[99;5u\x1b[27;1:3u\x1b[57400;;49u\x1b[49:33;2;33u"
                    : "\x03" + "1!");
            await automator.EnterAsync(TestContext.Current.CancellationToken);
            workload.AssertAndClear(enhanced ? "\x1b[13u" : "\r");
        }
    }

    // Kitty spec: left/right modifier keys are distinct functional keys (Ctrl 57442/57448) that are
    // reported only with report-all-keys (8); repeat/release types additionally need flag 2.
    // The caller supplies post-event modifier state, so Ctrl stays set until the last Ctrl releases.
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ModifierKeyEvents_LeftAndRightCtrl_ReplayAcrossLiveModesOnBothPaths(bool releaseLeftFirst)
    {
        var workload = new RecordingWorkload();
        await using var terminal = Hex1bTerminal.CreateBuilder().WithWorkload(workload).WithHeadless().Build();
        var automator = new Hex1bTerminalAutomator(terminal, TimeSpan.FromSeconds(5));
        static Hex1bKeyEvent Ctrl(int code, Hex1bKeyEventType type, Hex1bModifiers modifiers)
            => new(Hex1bKey.None, "", modifiers) { UnicodeKeyCode = code, EventType = type };
        var (first, second) = releaseLeftFirst ? (57442, 57448) : (57448, 57442);
        Hex1bKeyEvent[] events =
        [
            Ctrl(57442, Hex1bKeyEventType.Press, Hex1bModifiers.Control),
            Ctrl(57448, Hex1bKeyEventType.Press, Hex1bModifiers.Control),
            Ctrl(57442, Hex1bKeyEventType.Repeat, Hex1bModifiers.Control),
            Ctrl(57448, Hex1bKeyEventType.Repeat, Hex1bModifiers.Control),
            Ctrl(first, Hex1bKeyEventType.Release, Hex1bModifiers.Control),
            Ctrl(second, Hex1bKeyEventType.Release, Hex1bModifiers.None)
        ];
        var builder = new Hex1bTerminalInputSequenceBuilder();
        foreach (var input in events)
            builder.Key(input);
        var sequence = builder.Build();

        const string presses = "\x1b[57442;5u\x1b[57448;5u";
        var reportAll = presses + "\x1b[57442;5u\x1b[57448;5u";
        var allEvents = presses + "\x1b[57442;5:2u\x1b[57448;5:2u" +
            $"\x1b[{first};5:3u\x1b[{second};1:3u";
        foreach (var (flags, expected) in new[]
        {
            (None, ""), (DisambiguateEscapeCodes, ""), (ReportEventTypes, ""),
            (DisambiguateEscapeCodes | ReportEventTypes, ""),
            (ReportAllKeysAsEscapeCodes, reportAll), (ReportAllEvents, allEvents),
            (DisambiguateEscapeCodes | ReportAllEvents, allEvents), (All, allEvents), (Reserved32, ""),
            (Reserved32 | ReportAllKeysAsEscapeCodes, reportAll), (All | Reserved32, allEvents),
            (DisambiguateEscapeCodes | ReportAllKeysAsEscapeCodes, reportAll), (None, "")
        })
        {
            SetFlags(terminal, flags);
            using (await sequence.ApplyAsync(terminal, TestContext.Current.CancellationToken))
                workload.AssertAndClear(expected);
            foreach (var input in events)
                await automator.KeyAsync(input, TestContext.Current.CancellationToken);
            workload.AssertAndClear(expected);
        }
    }

    [TestMethod]
    [DataRow(57441, 57447, Hex1bModifiers.Shift, 2)]
    [DataRow(57442, 57448, Hex1bModifiers.Control, 5)]
    [DataRow(57443, 57449, Hex1bModifiers.Alt, 3)]
    [DataRow(57444, 57450, Hex1bModifiers.Super, 9)]
    [DataRow(57445, 57451, Hex1bModifiers.Hyper, 17)]
    [DataRow(57446, 57452, Hex1bModifiers.Meta, 33)]
    public async Task ModifierKeyEvents_LeftAndRightIdentities_AreDistinctOnBothPaths(
        int left, int right, Hex1bModifiers modifier, int encoded)
    {
        var workload = new RecordingWorkload();
        await using var terminal = Hex1bTerminal.CreateBuilder().WithWorkload(workload).WithHeadless().Build();
        SetFlags(terminal, ReportAllEvents);
        var automator = new Hex1bTerminalAutomator(terminal, TimeSpan.FromSeconds(5));
        foreach (var code in new[] { left, right })
        {
            var expected = $"\x1b[{code};{encoded}u\x1b[{code};{encoded}:2u\x1b[{code};1:3u";
            Hex1bKeyEvent[] events =
            [
                new(Hex1bKey.None, "", modifier) { UnicodeKeyCode = code },
                new(Hex1bKey.None, "", modifier) { UnicodeKeyCode = code, EventType = Hex1bKeyEventType.Repeat },
                new(Hex1bKey.None, "", Hex1bModifiers.None)
                {
                    UnicodeKeyCode = code, EventType = Hex1bKeyEventType.Release
                }
            ];
            var builder = new Hex1bTerminalInputSequenceBuilder();
            foreach (var input in events)
                builder.Key(input);
            using (await builder.Build().ApplyAsync(terminal, TestContext.Current.CancellationToken))
                workload.AssertAndClear(expected);
            foreach (var input in events)
                await automator.KeyAsync(input, TestContext.Current.CancellationToken);
            workload.AssertAndClear(expected);
        }
    }

    private static void SetFlags(Hex1bTerminal terminal, KittyKeyboardFlags flags)
        => terminal.ApplyTokens(AnsiTokenizer.Tokenize($"\x1b[={(int)flags}u"));

    private sealed class RecordingWorkload : IHex1bTerminalWorkloadAdapter
    {
        private readonly List<byte> _input = [];

        internal void AssertAndClear(string expected)
        {
            Assert.AreEqual(Convert.ToHexString(Encoding.UTF8.GetBytes(expected)),
                Convert.ToHexString(_input.ToArray()));
            _input.Clear();
        }

        public ValueTask<ReadOnlyMemory<byte>> ReadOutputAsync(CancellationToken ct = default)
            => ValueTask.FromResult(ReadOnlyMemory<byte>.Empty);
        public ValueTask WriteInputAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
        {
            _input.AddRange(data.Span);
            return ValueTask.CompletedTask;
        }
        public ValueTask ResizeAsync(int width, int height, CancellationToken ct = default) => ValueTask.CompletedTask;
        public event Action? Disconnected { add { } remove { } }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
