using DockWindows.Native;

namespace DockWindows.Services;

/// <summary>
/// Safely toggles ONLY the desktop icon list view (SysListView32 under SHELLDLL_DefView),
/// leaving Progman and WorkerW wallpaper layers completely untouched so Wallpaper Engine continues working.
/// </summary>
public sealed class DesktopIconService
{
    private bool _capturedInitialState;
    private bool _initialVisible = true;

    public bool AreIconsVisible()
    {
        nint listView = FindDesktopListView();
        return listView == 0 || NativeMethods.IsWindowVisible(listView);
    }

    public void SetIconsVisible(bool visible)
    {
        nint listView = FindDesktopListView();
        if (listView == 0)
        {
            return;
        }

        if (!_capturedInitialState)
        {
            _initialVisible = NativeMethods.IsWindowVisible(listView);
            _capturedInitialState = true;
        }

        NativeMethods.ShowWindow(listView, visible ? NativeMethods.SW_SHOW : NativeMethods.SW_HIDE);
    }

    public void RestoreIfChanged()
    {
        if (!_capturedInitialState)
        {
            return;
        }

        nint listView = FindDesktopListView();
        if (listView != 0)
        {
            NativeMethods.ShowWindow(listView, _initialVisible ? NativeMethods.SW_SHOW : NativeMethods.SW_HIDE);
        }
        _capturedInitialState = false;
    }

    private static nint FindDesktopListView()
    {
        // Primary path: Progman -> SHELLDLL_DefView -> SysListView32
        nint progman = NativeMethods.FindWindow("Progman", null);
        if (progman != 0)
        {
            nint defView = NativeMethods.FindWindowEx(progman, 0, "SHELLDLL_DefView", null);
            if (defView != 0)
            {
                nint listView = NativeMethods.FindWindowEx(defView, 0, "SysListView32", null);
                if (listView != 0)
                {
                    return listView;
                }
            }
        }

        // Secondary path (Win11 / Wallpaper Engine): WorkerW -> SHELLDLL_DefView -> SysListView32
        nint foundListView = 0;
        NativeMethods.EnumWindows((hWnd, _) =>
        {
            nint defView = NativeMethods.FindWindowEx(hWnd, 0, "SHELLDLL_DefView", null);
            if (defView != 0)
            {
                nint listView = NativeMethods.FindWindowEx(defView, 0, "SysListView32", null);
                if (listView != 0)
                {
                    foundListView = listView;
                    return false;
                }
            }
            return true;
        }, 0);

        return foundListView;
    }
}
