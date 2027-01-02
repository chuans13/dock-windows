using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DockWindows.Native;

namespace DockWindows.Services;

public enum TrayMouseAction
{
    LeftClick,
    DoubleClick,
    MiddleClick,
    RightClick
}

public sealed class NativeTrayIconEntry
{
    public required string Key { get; init; }
    public required nint OwnerHwnd { get; init; }
    public required uint Uid { get; init; }
    public uint CallbackMessage { get; set; }
    public uint Version { get; set; }
    public string Tip { get; set; } = string.Empty;
    public bool IsHidden { get; set; }
    public Guid GuidItem { get; set; }
    public ImageSource? Icon { get; set; }
    public Rect LastTileRectPx { get; set; }
}

internal readonly record struct ParsedShellTrayPacket(
    uint Message,
    nint OwnerHwnd,
    uint Uid,
    uint Flags,
    uint CallbackMessage,
    nint IconHandle,
    string Tip,
    uint State,
    uint StateMask,
    uint Version,
    Guid GuidItem);

/// <summary>
/// Zero-injection native tray icon host modelled after MacDock's on-demand Shell_TrayWnd
/// pattern: registers a temporary top-level Shell_TrayWnd host only while the tray popup is
/// open, broadcasts TaskbarCreated so running apps re-register real HICONs/tooltips/callbacks
/// via WM_COPYDATA (forwarding copies to Explorer), and tears down shortly after closing.
/// </summary>
public sealed class ShellTrayHostService : IDisposable
{
    private const uint ShellTraySignature = 0x34753423;
    private const uint NimAdd = 0x00000000;
    private const uint NimModify = 0x00000001;
    private const uint NimDelete = 0x00000002;
    private const uint NimSetVersion = 0x00000004;

    private const uint NifMessage = 0x00000001;
    private const uint NifIcon = 0x00000002;
    private const uint NifTip = 0x00000004;
    private const uint NifState = 0x00000008;
    private const uint NifGuid = 0x00000020;
    private const uint NisHidden = 0x00000001;

    private readonly uint _ownPid = (uint)Environment.ProcessId;
    private readonly uint _wmTaskbarCreated = NativeMethods.RegisterWindowMessage("TaskbarCreated");
    private readonly NativeMethods.WndProcDelegate _wndProcDelegate;
    private readonly Dictionary<string, NativeTrayIconEntry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _order = [];
    private readonly DispatcherTimer _notifyTimer;
    private readonly DispatcherTimer _stopTimer;
    private readonly DispatcherTimer _broadcastResetTimer;

    private nint _hostHwnd;
    private nint _notifyChildHwnd;
    private nint _realExplorerTrayHwnd;
    private bool _classRegistered;
    private bool _isForwarding;

    public bool IsBroadcastingTaskbarCreated { get; private set; }

    public event Action<IReadOnlyList<NativeTrayIconEntry>>? IconsChanged;

    public ShellTrayHostService()
    {
        _wndProcDelegate = HostWndProc;

        _notifyTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(35) };
        _notifyTimer.Tick += (_, _) =>
        {
            _notifyTimer.Stop();
            EmitIconsSnapshot();
        };

        _stopTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        _stopTimer.Tick += (_, _) =>
        {
            _stopTimer.Stop();
            DestroyHostWindow();
        };

        _broadcastResetTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _broadcastResetTimer.Tick += (_, _) =>
        {
            _broadcastResetTimer.Stop();
            IsBroadcastingTaskbarCreated = false;
        };
    }

    internal static bool TryParseShellTrayCopyData(ReadOnlySpan<byte> data, out ParsedShellTrayPacket packet)
    {
        packet = default;
        if (data.Length < 32)
        {
            return false;
        }

        uint signature = BitConverter.ToUInt32(data.Slice(0, 4));
        if (signature != ShellTraySignature)
        {
            return false;
        }

        uint dwMessage = BitConverter.ToUInt32(data.Slice(4, 4));
        uint cbSize = BitConverter.ToUInt32(data.Slice(8, 4));

        // Detect 64-bit native aligned NOTIFYICONDATA64W vs standard 32-bit wire NOTIFYICONDATA32W.
        bool is64BitLayout = cbSize is 168 or 960 or 968 or 976
                             && data.Length >= 48;

        nint ownerHwnd;
        uint uid;
        uint flags;
        uint callbackMsg;
        nint hIcon;
        int tipOffset;
        int tipMaxChars;
        int stateOffset;
        int versionOffset;
        int guidOffset;

        if (is64BitLayout)
        {
            if (data.Length < 48)
            {
                return false;
            }
            ownerHwnd = (nint)BitConverter.ToInt64(data.Slice(16, 8));
            uid = BitConverter.ToUInt32(data.Slice(24, 4));
            flags = BitConverter.ToUInt32(data.Slice(28, 4));
            callbackMsg = BitConverter.ToUInt32(data.Slice(32, 4));
            hIcon = (nint)BitConverter.ToInt64(data.Slice(40, 8));
            tipOffset = 48;
            tipMaxChars = cbSize >= 304 ? 128 : 64;
            stateOffset = 304;
            versionOffset = 824;
            guidOffset = 960;
        }
        else
        {
            ownerHwnd = (nint)(int)BitConverter.ToUInt32(data.Slice(12, 4));
            uid = BitConverter.ToUInt32(data.Slice(16, 4));
            flags = BitConverter.ToUInt32(data.Slice(20, 4));
            callbackMsg = BitConverter.ToUInt32(data.Slice(24, 4));
            hIcon = (nint)(int)BitConverter.ToUInt32(data.Slice(28, 4));
            tipOffset = 32;
            tipMaxChars = cbSize >= 288 ? 128 : 64;
            stateOffset = 288;
            versionOffset = 808;
            guidOffset = 944;
        }

        string tip = string.Empty;
        if (tipOffset < data.Length)
        {
            int availableChars = Math.Min(tipMaxChars, (data.Length - tipOffset) / 2);
            if (availableChars > 0)
            {
                ReadOnlySpan<char> chars = MemoryMarshal.Cast<byte, char>(data.Slice(tipOffset, availableChars * 2));
                int nul = chars.IndexOf('\0');
                tip = (nul >= 0 ? chars.Slice(0, nul) : chars).ToString().Trim();
            }
        }

        uint state = 0;
        uint stateMask = 0;
        if (data.Length >= stateOffset + 8)
        {
            state = BitConverter.ToUInt32(data.Slice(stateOffset, 4));
            stateMask = BitConverter.ToUInt32(data.Slice(stateOffset + 4, 4));
        }

        uint version = 0;
        if (data.Length >= versionOffset + 4)
        {
            version = BitConverter.ToUInt32(data.Slice(versionOffset, 4));
        }

        Guid guidItem = Guid.Empty;
        if (data.Length >= guidOffset + 16)
        {
            guidItem = new Guid(data.Slice(guidOffset, 16));
        }

        packet = new ParsedShellTrayPacket(
            dwMessage,
            ownerHwnd,
            uid,
            flags,
            callbackMsg,
            hIcon,
            tip,
            state,
            stateMask,
            version,
            guidItem);
        return true;
    }

    internal static (nint WParam, nint LParam) BuildTrayCallbackArgs(
        uint version,
        uint uid,
        int screenX,
        int screenY,
        uint mouseMsg)
    {
        if (version >= 4)
        {
            nint wParam = ((nint)(screenY & 0xFFFF) << 16) | (nint)(screenX & 0xFFFF);
            nint lParam = ((nint)(uid & 0xFFFF) << 16) | (nint)(mouseMsg & 0xFFFF);
            return (wParam, lParam);
        }
        return ((nint)uid, (nint)mouseMsg);
    }

    public void StartSession()
    {
        _stopTimer.Stop();
        EnsureHostWindow();
        PruneDeadEntries();

        // Emit cached live entries immediately so popup opens without delay.
        EmitIconsSnapshot();

        if (_hostHwnd != 0 && _wmTaskbarCreated != 0)
        {
            IsBroadcastingTaskbarCreated = true;
            _broadcastResetTimer.Stop();
            _broadcastResetTimer.Start();
            NativeMethods.SendNotifyMessageW(NativeMethods.HWND_BROADCAST, _wmTaskbarCreated, 0, 0);
        }
    }

    public void ScheduleStopSession(int delayMs = 1500)
    {
        _stopTimer.Stop();
        _stopTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(200, delayMs));
        _stopTimer.Start();
    }

    public void DispatchMouseAction(NativeTrayIconEntry entry, TrayMouseAction action, int screenX, int screenY)
    {
        if (entry.OwnerHwnd == 0 || !NativeMethods.IsWindow(entry.OwnerHwnd) || entry.CallbackMessage == 0)
        {
            return;
        }

        NativeMethods.SetForegroundWindow(entry.OwnerHwnd);

        switch (action)
        {
            case TrayMouseAction.LeftClick:
                PostCallback(entry, screenX, screenY, NativeMethods.WM_LBUTTONDOWN);
                PostCallback(entry, screenX, screenY, NativeMethods.WM_LBUTTONUP);
                if (entry.Version >= 4)
                {
                    PostCallback(entry, screenX, screenY, NativeMethods.NIN_SELECT);
                }
                break;

            case TrayMouseAction.DoubleClick:
                PostCallback(entry, screenX, screenY, NativeMethods.WM_LBUTTONDBLCLK);
                PostCallback(entry, screenX, screenY, NativeMethods.WM_LBUTTONUP);
                break;

            case TrayMouseAction.MiddleClick:
                PostCallback(entry, screenX, screenY, NativeMethods.WM_MBUTTONUP);
                break;

            case TrayMouseAction.RightClick:
                PostCallback(entry, screenX, screenY, NativeMethods.WM_RBUTTONDOWN);
                PostCallback(entry, screenX, screenY, NativeMethods.WM_RBUTTONUP);
                if (entry.Version >= 4)
                {
                    PostCallback(entry, screenX, screenY, NativeMethods.WM_CONTEXTMENU);
                }
                break;
        }
    }

    private static void PostCallback(NativeTrayIconEntry entry, int screenX, int screenY, uint mouseMsg)
    {
        var (wParam, lParam) = BuildTrayCallbackArgs(entry.Version, entry.Uid, screenX, screenY, mouseMsg);
        NativeMethods.PostMessage(entry.OwnerHwnd, entry.CallbackMessage, wParam, lParam);
    }

    private void EnsureHostWindow()
    {
        _realExplorerTrayHwnd = NativeMethods.FindExternalWindowByClass("Shell_TrayWnd", _ownPid);
        if (_hostHwnd != 0 && NativeMethods.IsWindow(_hostHwnd))
        {
            NativeMethods.EnsureTopmostNoActivate(_hostHwnd);
            return;
        }

        nint hInstance = NativeMethods.GetModuleHandleW(null);
        if (!_classRegistered)
        {
            var wc = new NativeMethods.WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf<NativeMethods.WNDCLASSEXW>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProcDelegate),
                hInstance = hInstance,
                lpszClassName = "Shell_TrayWnd"
            };
            // RegisterClassExW may return 0 if already registered by us in this process; that is safe.
            ushort atom = NativeMethods.RegisterClassExW(ref wc);
            _classRegistered = atom != 0 || Marshal.GetLastWin32Error() == 1410; // ERROR_CLASS_ALREADY_EXISTS
        }

        int exStyle = NativeMethods.WS_EX_TOPMOST
                      | (int)NativeMethods.WS_EX_TOOLWINDOW
                      | (int)NativeMethods.WS_EX_NOACTIVATE;

        _hostHwnd = NativeMethods.CreateWindowExW(
            exStyle,
            "Shell_TrayWnd",
            "DockWindowsTrayHost",
            NativeMethods.WS_POPUP,
            0, 0, 1, 1,
            0, 0, hInstance, 0);

        if (_hostHwnd == 0)
        {
            return;
        }

        NativeMethods.ChangeWindowMessageFilterEx(_hostHwnd, NativeMethods.WM_COPYDATA, NativeMethods.MSGFLT_ALLOW, 0);
        NativeMethods.ChangeWindowMessageFilterEx(_hostHwnd, NativeMethods.WM_COPYGLOBALDATA, NativeMethods.MSGFLT_ALLOW, 0);
        if (_wmTaskbarCreated != 0)
        {
            NativeMethods.ChangeWindowMessageFilterEx(_hostHwnd, _wmTaskbarCreated, NativeMethods.MSGFLT_ALLOW, 0);
        }

        _notifyChildHwnd = NativeMethods.CreateWindowExW(
            0,
            "STATIC",
            null,
            NativeMethods.WS_CHILD,
            0, 0, 1, 1,
            _hostHwnd, 0, hInstance, 0);

        NativeMethods.EnsureTopmostNoActivate(_hostHwnd);
    }

    private void DestroyHostWindow()
    {
        if (_notifyChildHwnd != 0)
        {
            NativeMethods.DestroyWindow(_notifyChildHwnd);
            _notifyChildHwnd = 0;
        }
        if (_hostHwnd != 0)
        {
            NativeMethods.DestroyWindow(_hostHwnd);
            _hostHwnd = 0;
        }
        if (_classRegistered)
        {
            nint hInstance = NativeMethods.GetModuleHandleW(null);
            NativeMethods.UnregisterClassW("Shell_TrayWnd", hInstance);
            _classRegistered = false;
        }
    }

    private nint HostWndProc(nint hWnd, uint msg, nint wParam, nint lParam)
    {
        if (msg == NativeMethods.WM_COPYDATA && lParam != 0)
        {
            return HandleCopyData(wParam, lParam);
        }
        return NativeMethods.DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private nint HandleCopyData(nint wParam, nint lParam)
    {
        try
        {
            var cds = Marshal.PtrToStructure<NativeMethods.COPYDATASTRUCT>(lParam);
            long kind = cds.dwData;

            if (kind == 1 && cds.lpData != 0 && cds.cbData >= 32)
            {
                byte[] buffer = new byte[Math.Min(cds.cbData, 4096)];
                Marshal.Copy(cds.lpData, buffer, 0, buffer.Length);

                if (TryParseShellTrayCopyData(buffer, out var packet))
                {
                    ApplyTrayPacket(packet);
                }
            }
            else if (kind == 3 && cds.lpData != 0 && cds.cbData >= 16)
            {
                nint rectResult = TryHandleGetIconRect(cds);
                if (rectResult != 0)
                {
                    return rectResult;
                }
            }

            // Forward copy to real Explorer taskbar so native tray stays synchronized.
            if (!_isForwarding
                && _realExplorerTrayHwnd != 0
                && _realExplorerTrayHwnd != _hostHwnd
                && NativeMethods.IsWindow(_realExplorerTrayHwnd))
            {
                _isForwarding = true;
                try
                {
                    NativeMethods.SendMessageTimeout(
                        _realExplorerTrayHwnd,
                        NativeMethods.WM_COPYDATA,
                        wParam,
                        lParam,
                        NativeMethods.SMTO_ABORTIFHUNG,
                        100,
                        out _);
                }
                finally
                {
                    _isForwarding = false;
                }
            }

            return 1;
        }
        catch
        {
            return 0;
        }
    }

    private nint TryHandleGetIconRect(NativeMethods.COPYDATASTRUCT cds)
    {
        // NOTIFYICONIDENTIFIER layout: cbSize(4) + pad(4) + hWnd(8) + uID(4) + guidItem(16)
        if (cds.cbData < 20)
        {
            return 0;
        }
        byte[] buf = new byte[Math.Min(cds.cbData, 64)];
        Marshal.Copy(cds.lpData, buf, 0, buf.Length);
        uint cbSize = BitConverter.ToUInt32(buf, 0);
        nint owner = cbSize >= 36 && buf.Length >= 20
            ? (nint)BitConverter.ToInt64(buf, 8)
            : (nint)(int)BitConverter.ToUInt32(buf, 4);
        uint uid = cbSize >= 36 && buf.Length >= 20
            ? BitConverter.ToUInt32(buf, 16)
            : BitConverter.ToUInt32(buf, 8);

        string key = BuildEntryKey(owner, uid);
        if (_entries.TryGetValue(key, out var entry) && !entry.LastTileRectPx.IsEmpty)
        {
            int left = (int)Math.Round(entry.LastTileRectPx.Left);
            int top = (int)Math.Round(entry.LastTileRectPx.Top);
            return ((nint)(top & 0xFFFF) << 16) | (nint)(left & 0xFFFF);
        }
        return 0;
    }

    private void ApplyTrayPacket(ParsedShellTrayPacket packet)
    {
        if (packet.OwnerHwnd == 0)
        {
            return;
        }

        NativeMethods.GetWindowThreadProcessId(packet.OwnerHwnd, out uint pid);
        if (pid == 0 || pid == _ownPid)
        {
            return;
        }

        string key = BuildEntryKey(packet.OwnerHwnd, packet.Uid);

        if (packet.Message == NimDelete)
        {
            if (_entries.Remove(key))
            {
                _order.RemoveAll(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase));
                ScheduleEmit();
            }
            return;
        }

        if (packet.Message == NimSetVersion)
        {
            if (_entries.TryGetValue(key, out var existingVer))
            {
                existingVer.Version = packet.Version;
            }
            return;
        }

        if (packet.Message is not (NimAdd or NimModify))
        {
            return;
        }

        if (!_entries.TryGetValue(key, out var entry))
        {
            entry = new NativeTrayIconEntry
            {
                Key = key,
                OwnerHwnd = packet.OwnerHwnd,
                Uid = packet.Uid
            };
            _entries[key] = entry;
            _order.Add(key);
        }

        if ((packet.Flags & NifMessage) != 0 && packet.CallbackMessage != 0)
        {
            entry.CallbackMessage = packet.CallbackMessage;
        }
        if ((packet.Flags & NifTip) != 0 && !string.IsNullOrEmpty(packet.Tip))
        {
            entry.Tip = packet.Tip;
        }
        if ((packet.Flags & NifState) != 0 && (packet.StateMask & NisHidden) != 0)
        {
            entry.IsHidden = (packet.State & NisHidden) != 0;
        }
        if ((packet.Flags & NifGuid) != 0 && packet.GuidItem != Guid.Empty)
        {
            entry.GuidItem = packet.GuidItem;
        }
        if ((packet.Flags & NifIcon) != 0 && packet.IconHandle != 0)
        {
            // Rasterize immediately WITHOUT calling DestroyIcon (sender owns the HICON).
            var bmp = CaptureIconSnapshot(packet.IconHandle);
            if (bmp is not null)
            {
                entry.Icon = bmp;
            }
        }
        if (packet.Version != 0)
        {
            entry.Version = packet.Version;
        }

        ScheduleEmit();
    }

    private static ImageSource? CaptureIconSnapshot(nint hIcon)
    {
        try
        {
            var src = Imaging.CreateBitmapSourceFromHIcon(
                hIcon,
                Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());
            src.Freeze();
            return src;
        }
        catch
        {
            return null;
        }
    }

    private void PruneDeadEntries()
    {
        for (int i = _order.Count - 1; i >= 0; i--)
        {
            string key = _order[i];
            if (!_entries.TryGetValue(key, out var entry) || !NativeMethods.IsWindow(entry.OwnerHwnd))
            {
                _entries.Remove(key);
                _order.RemoveAt(i);
            }
        }
    }

    private void ScheduleEmit()
    {
        if (!_notifyTimer.IsEnabled)
        {
            _notifyTimer.Start();
        }
    }

    private void EmitIconsSnapshot()
    {
        var list = new List<NativeTrayIconEntry>(_order.Count);
        foreach (string key in _order)
        {
            if (_entries.TryGetValue(key, out var entry) && entry.Icon is not null && !entry.IsHidden)
            {
                list.Add(entry);
            }
        }
        IconsChanged?.Invoke(list);
    }

    private static string BuildEntryKey(nint ownerHwnd, uint uid) => $"{ownerHwnd:X}:{uid}";

    public void Dispose()
    {
        _notifyTimer.Stop();
        _stopTimer.Stop();
        _broadcastResetTimer.Stop();
        IsBroadcastingTaskbarCreated = false;
        DestroyHostWindow();
    }
}
