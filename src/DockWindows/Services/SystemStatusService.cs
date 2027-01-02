using System.Globalization;
using System.IO;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using DockWindows.Models;
using DockWindows.Native;

namespace DockWindows.Services;

public enum NetworkStatusKind
{
    Disconnected,
    Ethernet,
    Wifi
}

public readonly record struct AudioStatus(bool Available, int VolumePercent, bool IsMuted);

public readonly record struct NetworkStatus(NetworkStatusKind Kind, string Summary);

public readonly record struct BatteryStatus(bool HasBattery, int Percent, bool IsCharging);

public readonly record struct SystemStatusSnapshot(
    AudioStatus Audio,
    NetworkStatus Network,
    BatteryStatus Battery);

/// <summary>
/// Provides clock formatting, Core Audio endpoint volume control, network &amp; battery
/// status queries, and zero-injection Windows shell shortcuts for Taskbar Replacement Mode.
/// </summary>
public sealed class SystemStatusService
{
    private static readonly CultureInfo ZhCnCulture = CultureInfo.GetCultureInfo("zh-CN");
    private static readonly Guid ClsidMMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IidIAudioEndpointVolume = new("5CDF2C82-841E-4546-9722-0CF74078229A");
    private static readonly Guid EmptyGuid = Guid.Empty;

    private const int eRender = 0;
    private const int eMultimedia = 1;
    private const int CLSCTX_ALL = 23;

    private DispatcherTimer? _startMenuRepositionTimer;
    private int _startMenuRepositionAttempts;

    [ComImport]
    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig]
        int EnumAudioEndpoints(int dataFlow, int dwStateMask, out nint ppDevices);

        [PreserveSig]
        int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppDevice);
    }

    [ComImport]
    [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig]
        int Activate(
            ref Guid iid,
            int dwClsCtx,
            nint pActivationParams,
            [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
    }

    [ComImport]
    [Guid("5CDF2C82-841E-4546-9722-0CF74078229A")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        // vtable slot order must match Windows SDK endpointvolume.h exactly
        [PreserveSig]
        int RegisterControlChangeNotify(nint pNotify);
        [PreserveSig]
        int UnregisterControlChangeNotify(nint pNotify);
        [PreserveSig]
        int GetChannelCount(out uint pnChannelCount);
        [PreserveSig]
        int SetMasterVolumeLevel(float fLevelDB, ref Guid pguidEventContext);
        [PreserveSig]
        int SetMasterVolumeLevelScalar(float fLevel, ref Guid pguidEventContext);
        [PreserveSig]
        int GetMasterVolumeLevel(out float pfLevelDB);
        [PreserveSig]
        int GetMasterVolumeLevelScalar(out float pfLevel);
        [PreserveSig]
        int SetChannelVolumeLevel(uint nChannel, float fLevelDB, ref Guid pguidEventContext);
        [PreserveSig]
        int SetChannelVolumeLevelScalar(uint nChannel, float fLevel, ref Guid pguidEventContext);
        [PreserveSig]
        int GetChannelVolumeLevel(uint nChannel, out float pfLevelDB);
        [PreserveSig]
        int GetChannelVolumeLevelScalar(uint nChannel, out float pfLevel);
        [PreserveSig]
        int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, ref Guid pguidEventContext);
        [PreserveSig]
        int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
    }

    internal static string FormatClockTime(DateTime dt) => dt.ToString("HH:mm", CultureInfo.InvariantCulture);

    internal static string FormatClockDateShort(DateTime dt) => dt.ToString("M/d", CultureInfo.InvariantCulture);

    internal static string FormatClockTooltip(DateTime dt) => dt.ToString("yyyy年M月d日 dddd HH:mm", ZhCnCulture);

    internal static int ClampVolumeStep(int currentPercent, int deltaPercent)
        => Math.Clamp(currentPercent + deltaPercent, 0, 100);

    internal static string DescribeAudioState(bool available, int percent, bool isMuted)
    {
        if (!available)
        {
            return "音频不可用";
        }
        return isMuted ? "已静音" : $"音量 {Math.Clamp(percent, 0, 100)}%";
    }

    internal static bool IsStartMenuForeground(string? className, string? processName, string? title)
    {
        if (string.Equals(processName, "StartMenuExperienceHost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (string.Equals(className, "Windows.UI.Core.CoreWindow", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrEmpty(title)
            && (title.Contains("Start", StringComparison.OrdinalIgnoreCase)
                || title.Contains("开始", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }
        return false;
    }

    internal static bool IsQuickSettingsForeground(string? className, string? processName, string? title)
    {
        bool validClass = string.Equals(className, "Windows.UI.Core.CoreWindow", StringComparison.OrdinalIgnoreCase)
                          || string.Equals(className, "XamlExplorerHostIslandWindow", StringComparison.OrdinalIgnoreCase);
        bool validProc = string.Equals(processName, "ShellExperienceHost", StringComparison.OrdinalIgnoreCase)
                         || string.Equals(processName, "ShellHost", StringComparison.OrdinalIgnoreCase);
        if (!validClass || !validProc || string.IsNullOrEmpty(title))
        {
            return false;
        }
        return title.Contains("Quick settings", StringComparison.OrdinalIgnoreCase)
               || title.Contains("快速设置", StringComparison.OrdinalIgnoreCase)
               || title.Contains("Control Center", StringComparison.OrdinalIgnoreCase)
               || title.Contains("控制中心", StringComparison.OrdinalIgnoreCase)
               || title.Contains("Action Center", StringComparison.OrdinalIgnoreCase)
               || title.Contains("操作中心", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsNotificationCenterForeground(string? className, string? processName, string? title)
    {
        bool validClass = string.Equals(className, "Windows.UI.Core.CoreWindow", StringComparison.OrdinalIgnoreCase)
                          || string.Equals(className, "XamlExplorerHostIslandWindow", StringComparison.OrdinalIgnoreCase);
        bool validProc = string.Equals(processName, "ShellExperienceHost", StringComparison.OrdinalIgnoreCase)
                         || string.Equals(processName, "ShellHost", StringComparison.OrdinalIgnoreCase);
        if (!validClass || !validProc || string.IsNullOrEmpty(title))
        {
            return false;
        }
        return title.Contains("Notification", StringComparison.OrdinalIgnoreCase)
               || title.Contains("通知", StringComparison.OrdinalIgnoreCase)
               || title.Contains("Calendar", StringComparison.OrdinalIgnoreCase)
               || title.Contains("日历", StringComparison.OrdinalIgnoreCase);
    }

    internal static (int NewX, int NewY)? ComputeStartMenuLiftedPositionPx(
        Rect startMenuRectPx,
        Rect dockRectPx,
        Rect monitorBoundsPx,
        int gapPx = 8)
    {
        if (startMenuRectPx.IsEmpty || dockRectPx.IsEmpty || monitorBoundsPx.IsEmpty
            || startMenuRectPx.Width <= 0 || startMenuRectPx.Height <= 0
            || dockRectPx.Width <= 0 || dockRectPx.Height <= 0)
        {
            return null;
        }

        // Do not try to shift fullscreen XAML backing host layers.
        if (startMenuRectPx.Width >= monitorBoundsPx.Width - 20
            && startMenuRectPx.Height >= monitorBoundsPx.Height - 20)
        {
            return null;
        }

        bool horizontalOverlap = startMenuRectPx.Left < dockRectPx.Right
                                 && startMenuRectPx.Right > dockRectPx.Left;
        if (!horizontalOverlap || startMenuRectPx.Bottom <= dockRectPx.Top - gapPx)
        {
            return null;
        }

        double desiredY = Math.Max(monitorBoundsPx.Top + 8, dockRectPx.Top - gapPx - startMenuRectPx.Height);
        int newY = (int)Math.Round(desiredY);
        if (newY >= (int)Math.Round(startMenuRectPx.Top))
        {
            return null;
        }

        return ((int)Math.Round(startMenuRectPx.Left), newY);
    }

    public static (string ClassName, string ProcessName, string Title) DescribeForegroundWindow()
    {
        nint fg = NativeMethods.GetForegroundWindow();
        if (fg == 0)
        {
            return (string.Empty, string.Empty, string.Empty);
        }
        string cls = NativeMethods.GetWindowClassName(fg);
        string title = NativeMethods.GetWindowTitle(fg);
        NativeMethods.GetWindowThreadProcessId(fg, out uint pid);
        string procName = string.Empty;
        if (pid != 0)
        {
            string? exe = NativeMethods.GetProcessImagePath(pid);
            if (!string.IsNullOrWhiteSpace(exe))
            {
                procName = Path.GetFileNameWithoutExtension(exe);
            }
        }
        return (cls, procName, title);
    }

    public AudioStatus GetAudioStatus()
    {
        return WithEndpointVolume(volume =>
        {
            if (volume.GetMasterVolumeLevelScalar(out float scalar) != 0)
            {
                return new AudioStatus(false, 0, false);
            }
            bool muted = false;
            volume.GetMute(out muted);
            int pct = Math.Clamp((int)Math.Round(scalar * 100f), 0, 100);
            return new AudioStatus(true, pct, muted);
        });
    }

    public AudioStatus AdjustVolumeByDelta(int deltaPercent)
    {
        return WithEndpointVolume(volume =>
        {
            if (volume.GetMasterVolumeLevelScalar(out float scalar) != 0)
            {
                return new AudioStatus(false, 0, false);
            }
            bool muted = false;
            volume.GetMute(out muted);
            int current = Math.Clamp((int)Math.Round(scalar * 100f), 0, 100);
            int next = ClampVolumeStep(current, deltaPercent);
            var ctx = EmptyGuid;
            volume.SetMasterVolumeLevelScalar(next / 100f, ref ctx);
            if (deltaPercent > 0 && muted)
            {
                volume.SetMute(false, ref ctx);
                muted = false;
            }
            return new AudioStatus(true, next, muted);
        });
    }

    public AudioStatus ToggleMute()
    {
        return WithEndpointVolume(volume =>
        {
            if (volume.GetMasterVolumeLevelScalar(out float scalar) != 0)
            {
                return new AudioStatus(false, 0, false);
            }
            bool muted = false;
            volume.GetMute(out muted);
            var ctx = EmptyGuid;
            bool nextMute = !muted;
            volume.SetMute(nextMute, ref ctx);
            int pct = Math.Clamp((int)Math.Round(scalar * 100f), 0, 100);
            return new AudioStatus(true, pct, nextMute);
        });
    }

    public NetworkStatus GetNetworkStatus()
    {
        try
        {
            if (!NetworkInterface.GetIsNetworkAvailable())
            {
                return new NetworkStatus(NetworkStatusKind.Disconnected, "网络未连接");
            }

            bool hasWifi = false;
            bool hasEthernet = false;
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up)
                {
                    continue;
                }
                if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                {
                    continue;
                }
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211)
                {
                    hasWifi = true;
                }
                else if (ni.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetT)
                {
                    hasEthernet = true;
                }
            }

            if (hasEthernet)
            {
                return new NetworkStatus(NetworkStatusKind.Ethernet, "以太网已连接");
            }
            if (hasWifi)
            {
                return new NetworkStatus(NetworkStatusKind.Wifi, "Wi-Fi 已连接");
            }
            return new NetworkStatus(NetworkStatusKind.Ethernet, "网络已连接");
        }
        catch
        {
            return new NetworkStatus(NetworkStatusKind.Disconnected, "网络状态未知");
        }
    }

    public BatteryStatus GetBatteryStatus()
    {
        try
        {
            if (!NativeMethods.GetSystemPowerStatus(out var sps))
            {
                return new BatteryStatus(false, 0, false);
            }
            bool noBattery = (sps.BatteryFlag & 128) != 0 || sps.BatteryLifePercent == 255;
            if (noBattery)
            {
                return new BatteryStatus(false, 0, false);
            }
            bool isCharging = sps.ACLineStatus == 1 || (sps.BatteryFlag & 8) != 0;
            int pct = Math.Clamp((int)sps.BatteryLifePercent, 0, 100);
            return new BatteryStatus(true, pct, isCharging);
        }
        catch
        {
            return new BatteryStatus(false, 0, false);
        }
    }

    public SystemStatusSnapshot CaptureSnapshot()
        => new(GetAudioStatus(), GetNetworkStatus(), GetBatteryStatus());

    public void OpenStartMenu() => NativeMethods.SendKeyTap(NativeMethods.VK_LWIN);

    public void StopRepositionTimer()
    {
        _startMenuRepositionTimer?.Stop();
        _startMenuRepositionTimer = null;
        _startMenuRepositionAttempts = 0;
    }

    public void TryRepositionStartMenuAboveDock(Rect dockRectPx, Rect monitorBoundsPx, DockEdge dockEdge)
    {
        StopRepositionTimer();
        if (dockEdge != DockEdge.Bottom || dockRectPx.IsEmpty || monitorBoundsPx.IsEmpty)
        {
            return;
        }

        _startMenuRepositionAttempts = 0;
        _startMenuRepositionTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(45) };
        _startMenuRepositionTimer.Tick += (_, _) =>
        {
            _startMenuRepositionAttempts++;
            nint hwnd = FindVisibleStartMenuWindow();
            if (hwnd != 0 && NativeMethods.GetWindowRect(hwnd, out var r))
            {
                var startRect = new Rect(r.Left, r.Top, r.Width, r.Height);
                var lifted = ComputeStartMenuLiftedPositionPx(startRect, dockRectPx, monitorBoundsPx, gapPx: 8);
                if (lifted is { } pos)
                {
                    NativeMethods.SetWindowPos(
                        hwnd,
                        0,
                        pos.NewX,
                        pos.NewY,
                        0,
                        0,
                        NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
                }
                StopRepositionTimer();
                return;
            }

            if (_startMenuRepositionAttempts >= 6)
            {
                StopRepositionTimer();
            }
        };
        _startMenuRepositionTimer.Start();
    }

    private static nint FindVisibleStartMenuWindow()
    {
        nint fg = NativeMethods.GetForegroundWindow();
        if (fg != 0 && IsVisibleStartMenuCandidate(fg))
        {
            return fg;
        }

        nint found = 0;
        NativeMethods.EnumWindows((hWnd, _) =>
        {
            if (IsVisibleStartMenuCandidate(hWnd))
            {
                found = hWnd;
                return false;
            }
            return true;
        }, 0);
        return found;
    }

    private static bool IsVisibleStartMenuCandidate(nint hWnd)
    {
        if (!NativeMethods.IsWindowVisible(hWnd) || NativeMethods.IsWindowCloaked(hWnd))
        {
            return false;
        }
        NativeMethods.GetWindowThreadProcessId(hWnd, out uint pid);
        if (pid == 0)
        {
            return false;
        }
        string? exe = NativeMethods.GetProcessImagePath(pid);
        string procName = !string.IsNullOrWhiteSpace(exe) ? Path.GetFileNameWithoutExtension(exe) : string.Empty;
        string cls = NativeMethods.GetWindowClassName(hWnd);
        string title = NativeMethods.GetWindowTitle(hWnd);
        return IsStartMenuForeground(cls, procName, title);
    }

    public void OpenQuickSettings() => NativeMethods.SendWinChord(NativeMethods.VK_A);

    public void OpenNotificationCenter() => NativeMethods.SendWinChord(NativeMethods.VK_N);

    public void ToggleShowDesktop()
    {
        try
        {
            var shellType = Type.GetTypeFromProgID("Shell.Application");
            if (shellType is not null)
            {
                object? shell = Activator.CreateInstance(shellType);
                if (shell is not null)
                {
                    try
                    {
                        shellType.InvokeMember(
                            "ToggleDesktop",
                            System.Reflection.BindingFlags.InvokeMethod,
                            null,
                            shell,
                            null);
                        return;
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(shell);
                    }
                }
            }
        }
        catch
        {
            // Fallback to Win+D below.
        }
        NativeMethods.SendWinChord(NativeMethods.VK_D);
    }

    private static AudioStatus WithEndpointVolume(Func<IAudioEndpointVolume, AudioStatus> action)
    {
        object? enumeratorObj = null;
        IMMDevice? device = null;
        object? volumeObj = null;
        try
        {
            var type = Type.GetTypeFromCLSID(ClsidMMDeviceEnumerator);
            if (type is null)
            {
                return new AudioStatus(false, 0, false);
            }
            enumeratorObj = Activator.CreateInstance(type);
            if (enumeratorObj is not IMMDeviceEnumerator enumerator)
            {
                return new AudioStatus(false, 0, false);
            }
            if (enumerator.GetDefaultAudioEndpoint(eRender, eMultimedia, out device) != 0 || device is null)
            {
                return new AudioStatus(false, 0, false);
            }
            Guid iid = IidIAudioEndpointVolume;
            if (device.Activate(ref iid, CLSCTX_ALL, 0, out volumeObj) != 0 || volumeObj is not IAudioEndpointVolume volume)
            {
                return new AudioStatus(false, 0, false);
            }
            return action(volume);
        }
        catch
        {
            return new AudioStatus(false, 0, false);
        }
        finally
        {
            if (volumeObj is not null)
            {
                try { Marshal.ReleaseComObject(volumeObj); } catch { }
            }
            if (device is not null)
            {
                try { Marshal.ReleaseComObject(device); } catch { }
            }
            if (enumeratorObj is not null)
            {
                try { Marshal.ReleaseComObject(enumeratorObj); } catch { }
            }
        }
    }
}
