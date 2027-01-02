namespace DockWindows.Models;

public sealed record RunningWindowInfo(
    nint Hwnd,
    uint ProcessId,
    string ExePath,
    string ExeName,
    string Title,
    bool IsUwpHost,
    bool IsMinimized,
    bool IsForeground,
    string GroupKey);

public sealed record RunningAppGroup(
    string GroupKey,
    string DisplayName,
    string ExePath,
    bool IsUwpHost,
    bool IsForeground,
    IReadOnlyList<RunningWindowInfo> Windows);
