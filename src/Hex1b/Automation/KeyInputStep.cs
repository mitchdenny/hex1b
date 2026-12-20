using System.Text;
using System.Text.Json.Serialization;
using Hex1b.Input;

namespace Hex1b.Automation;

/// <summary>
/// A step that sends a single key event.
/// </summary>
public sealed record KeyInputStep(Hex1bKey Key, string Text, Hex1bModifiers Modifiers) : TestStep
{
    /// <summary>Gets the type of key event to send.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public Hex1bKeyEventType EventType { get; init; }

    /// <summary>Gets the unshifted Unicode or functional key code, when known.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? UnicodeKeyCode { get; init; }

    /// <summary>Gets the shifted key code, when known.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? ShiftedKeyCode { get; init; }

    /// <summary>Gets the base-layout key code, when known.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? BaseLayoutKeyCode { get; init; }

    internal bool SuppressShiftedKeyInference { get; init; }

    protected override bool PrintMembers(StringBuilder builder)
    {
        if (base.PrintMembers(builder))
            builder.Append(", ");

        builder.Append("Key = ").Append(Key)
            .Append(", Text = ").Append(Text)
            .Append(", Modifiers = ").Append(Modifiers);
        if (EventType != Hex1bKeyEventType.Press)
            builder.Append(", EventType = ").Append(EventType);
        if (UnicodeKeyCode is int unicode)
            builder.Append(", UnicodeKeyCode = ").Append(unicode);
        if (ShiftedKeyCode is int shifted)
            builder.Append(", ShiftedKeyCode = ").Append(shifted);
        if (BaseLayoutKeyCode is int layout)
            builder.Append(", BaseLayoutKeyCode = ").Append(layout);
        return true;
    }

    internal override Task ExecuteAsync(
        Hex1bTerminal terminal,
        Hex1bTerminalInputSequenceOptions options,
        CancellationToken ct)
    {
        var shifted = ShiftedKeyCode;
        if (shifted is null && !SuppressShiftedKeyInference && Modifiers.HasFlag(Hex1bModifiers.Shift) &&
            terminal.InputModes.KittyKeyboardFlags.HasFlag(KittyKeyboardFlags.ReportAlternateKeys))
        {
            shifted = Hex1bTerminalInputSequenceBuilder.GetShiftedKeyCode(Key, Modifiers);
        }

        return terminal.SendEventAsync(new Hex1bKeyEvent(Key, Text, Modifiers)
        {
            EventType = EventType,
            UnicodeKeyCode = UnicodeKeyCode,
            ShiftedKeyCode = shifted,
            BaseLayoutKeyCode = BaseLayoutKeyCode
        }, ct);
    }
}
