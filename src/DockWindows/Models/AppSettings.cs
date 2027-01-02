using System.Text.Json.Serialization;

namespace DockWindows.Models;

public enum DockEdge
{
    Bottom,
    Top,
    Left,
    Right
}

public enum GlassBackdropStyle
{
    Clear,
    Blur,
    Acrylic
}

public enum DockShapeStyle
{
    RoundedRect,
    Capsule,
    BottomLine
}

public enum DockDensity
{
    Compact,
    Standard,
    Comfortable
}

public enum StartupMode
{
    Disabled,
    Standard,
    HighPriority
}

public readonly record struct DockLayoutMetrics(
    double IconSpacing,
    double EndPadding,
    double DividerMargin);

public sealed class AppSettings
{
    public int SettingsVersion { get; set; } = 6;
    public DockEdge DockEdge { get; set; } = DockEdge.Bottom;
    public GlassBackdropStyle BackdropStyle { get; set; } = GlassBackdropStyle.Clear;
    public DockShapeStyle DockShape { get; set; } = DockShapeStyle.RoundedRect;
    public string MonitorDeviceName { get; set; } = string.Empty;
    public double DockBarSize { get; set; } = 64;
    public double DockIconScalePercent { get; set; } = 68;
    public DockDensity DockDensity { get; set; } = DockDensity.Standard;

    public static DockLayoutMetrics GetLayoutMetrics(DockDensity density) => density switch
    {
        DockDensity.Compact => new DockLayoutMetrics(IconSpacing: 6, EndPadding: 10, DividerMargin: 5),
        DockDensity.Comfortable => new DockLayoutMetrics(IconSpacing: 20, EndPadding: 22, DividerMargin: 12),
        _ => new DockLayoutMetrics(IconSpacing: 12, EndPadding: 14, DividerMargin: 8)
    };

    [JsonIgnore]
    public DockLayoutMetrics LayoutMetrics => GetLayoutMetrics(DockDensity);

    [JsonIgnore]
    public double ComputedDockThickness => Math.Round(DockBarSize);

    [JsonIgnore]
    public double ComputedDockIconSize => Math.Clamp(Math.Round(DockBarSize * DockIconScalePercent / 100.0), 18, Math.Max(18, Math.Round(DockBarSize) - 10));
    public double LaunchpadIconSize { get; set; } = 48;
    public double DockOpacity { get; set; } = 0.12;
    public double LaunchpadOpacity { get; set; } = 0.18;
    public bool ShowHoverTooltip { get; set; } = true;
    public bool SmartAutoHide { get; set; } = true;
    public bool AlwaysAutoHide { get; set; }
    public bool HideInFullscreen { get; set; } = true;
    public int EdgeHoverDelayMs { get; set; } = 350;
    public int EdgeMarginPx { get; set; } = 10;
    public string LaunchpadHotkey { get; set; } = "Alt+Space";
    public string DockHotkey { get; set; } = "Alt+D";
    public bool HideDesktopIcons { get; set; }
    public bool RestoreDesktopIconsOnExit { get; set; } = true;
    public bool TaskbarReplacementMode { get; set; }
    public bool RestoreTaskbarOnExit { get; set; } = true;
    public bool ShowUnpinnedRunningApps { get; set; }
    public bool ShowWindowThumbnails { get; set; }
    public string RestoreTaskbarHotkey { get; set; } = "Ctrl+Alt+Shift+T";
    public StartupMode StartupMode { get; set; } = StartupMode.Disabled;
    public bool AutoCheckUpdates { get; set; } = true;

    [JsonIgnore]
    public bool EffectiveShowUnpinnedRunningApps => TaskbarReplacementMode || ShowUnpinnedRunningApps;

    [JsonIgnore]
    public bool EffectiveShowWindowThumbnails => TaskbarReplacementMode || ShowWindowThumbnails;

    [JsonIgnore]
    public bool LaunchAtStartup => StartupMode != StartupMode.Disabled;

    public AppSettings Clone() => (AppSettings)MemberwiseClone();

    public void Normalize()
    {
        DockBarSize = Math.Clamp(DockBarSize, 44, 108);
        DockIconScalePercent = Math.Clamp(DockIconScalePercent, 45, 84);
        if (!Enum.IsDefined(DockShape))
        {
            DockShape = DockShapeStyle.RoundedRect;
        }
        if (!Enum.IsDefined(DockDensity))
        {
            DockDensity = DockDensity.Standard;
        }
        if (!Enum.IsDefined(StartupMode))
        {
            StartupMode = StartupMode.Disabled;
        }
        LaunchpadIconSize = Math.Clamp(LaunchpadIconSize, 32, 84);
        DockOpacity = Math.Clamp(DockOpacity, 0.0, 0.90);
        LaunchpadOpacity = Math.Clamp(LaunchpadOpacity, 0.0, 0.90);
        EdgeHoverDelayMs = Math.Clamp(EdgeHoverDelayMs, 0, 1500);
        EdgeMarginPx = Math.Clamp(EdgeMarginPx, 2, 40);
        if (string.IsNullOrWhiteSpace(LaunchpadHotkey))
        {
            LaunchpadHotkey = "Alt+Space";
        }
        if (string.IsNullOrWhiteSpace(DockHotkey))
        {
            DockHotkey = "Alt+D";
        }
        if (string.IsNullOrWhiteSpace(RestoreTaskbarHotkey))
        {
            RestoreTaskbarHotkey = "Ctrl+Alt+Shift+T";
        }
    }
}
