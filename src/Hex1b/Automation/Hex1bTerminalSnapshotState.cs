using Hex1b.Input;

namespace Hex1b.Automation;

internal sealed record Hex1bTerminalSnapshotState(
    int TerminalWidth,
    int TerminalHeight,
    int CursorX,
    int CursorY,
    bool InAlternateScreen,
    bool CursorVisible,
    bool BracketedPasteEnabled,
    bool ApplicationCursorKeysEnabled,
    bool ApplicationKeypadEnabled,
    bool FocusEventsEnabled,
    bool MouseProtocolX10Enabled,
    bool MouseProtocolNormalEnabled,
    bool MouseProtocolHighlightEnabled,
    bool MouseProtocolButtonEnabled,
    bool MouseProtocolAnyEnabled,
    bool MouseEncodingUtf8Enabled,
    bool MouseEncodingSgrEnabled,
    bool MouseEncodingUrxvtEnabled,
    int CursorShape,
    DateTimeOffset Timestamp,
    DateTimeOffset KgpAnimationTimestamp,
    int CellPixelWidth,
    int CellPixelHeight,
    TerminalCell[,] ScreenBuffer,
    ScrollbackRow[] ScrollbackRows,
    IReadOnlyList<KgpPlacement> KgpPlacements,
    IReadOnlyDictionary<uint, KgpImageData> KgpImages,
    IReadOnlyList<SixelPlacement> SixelPlacements,
    IReadOnlyDictionary<byte[], SixelData> SixelImages,
    HyperlinkData? ActiveHyperlink,
    string WindowTitle,
    string IconName,
    IReadOnlyList<(string Title, string IconName)> SavedTitles,
    TerminalProgress Progress,
    TerminalShellIntegration ShellIntegration,
    TerminalWorkingDirectory WorkingDirectory,
    IReadOnlyList<TerminalCommandMark> CommandMarks)
{
    internal LineRendition[] LineRenditions { get; init; } = [];
    internal TerminalProgramStatusSnapshot ProgramStatus { get; init; } = new([]);
    internal KittyKeyboardFlags KittyKeyboardFlags { get; init; }
    internal KittyKeyboardFlags[] MainKittyKeyboardStack { get; init; } = [];
    internal KittyKeyboardFlags[] AlternateKittyKeyboardStack { get; init; } = [];
}
