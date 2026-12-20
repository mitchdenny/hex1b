namespace Hex1b.Input;

/// <summary>
/// Represents the progressive enhancements enabled for the Kitty keyboard protocol.
/// </summary>
/// <remarks>A negotiated value can also contain unnamed, reserved bits.</remarks>
[Flags]
public enum KittyKeyboardFlags
{
    /// <summary>Enables no enhancements, using legacy keyboard encoding.</summary>
    None = 0,

    /// <summary>Distinguishes keys and modifiers that share legacy escape sequences.</summary>
    DisambiguateEscapeCodes = 1,

    /// <summary>Reports key press, repeat, and release event types.</summary>
    ReportEventTypes = 2,

    /// <summary>Reports shifted and base-layout key identities when available.</summary>
    ReportAlternateKeys = 4,

    /// <summary>Reports all keys as escape sequences, including plain text-producing keys.</summary>
    ReportAllKeysAsEscapeCodes = 8,

    /// <summary>Includes associated text in key reports when available.</summary>
    ReportAssociatedText = 16,

    /// <summary>Combines the five defined enhancements, excluding reserved bits.</summary>
    All = DisambiguateEscapeCodes | ReportEventTypes | ReportAlternateKeys |
        ReportAllKeysAsEscapeCodes | ReportAssociatedText,
}
