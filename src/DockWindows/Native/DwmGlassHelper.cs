using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using DockWindows.Models;

namespace DockWindows.Native;

public static class DwmGlassHelper
{
    private sealed class BackdropStateBox
    {
        public GlassBackdropStyle Style { get; set; }
        public bool AccentDisabled { get; set; }
        public int CornerPreference { get; set; } = -1;
    }

    private static readonly ConditionalWeakTable<Window, BackdropStateBox> AppliedStyles = new();

    internal static bool UsesNativeDwmBackdrop(DockShapeStyle shape)
        => shape == DockShapeStyle.RoundedRect;

    internal static bool IsWindows11OrGreater => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000);
    internal static bool SupportsImmersiveDarkMode => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041);
    internal static bool SupportsAcrylicComposition => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763);

    internal static GlassBackdropStyle ResolveEffectiveBackdropStyle(GlassBackdropStyle requested, bool supportsAcrylic)
        => requested == GlassBackdropStyle.Acrylic && !supportsAcrylic
            ? GlassBackdropStyle.Blur
            : requested;

    internal static void ApplyOsRootBorderAdaptation(Window window, bool isWindows11OrGreater)
    {
        if (!isWindows11OrGreater && window.Content is Border rootBorder)
        {
            rootBorder.CornerRadius = new CornerRadius(0);
        }
    }

    public static void ApplyWin11Glass(
        Window window,
        GlassBackdropStyle style = GlassBackdropStyle.Clear,
        double opacity = 0.12,
        bool isToolWindow = true,
        bool noActivate = false,
        int borderColorBgr = NativeMethods.DWMWA_COLOR_NONE,
        bool roundCorners = true,
        bool applyInitialAccent = true)
    {
        window.WindowStyle = WindowStyle.None;
        window.AllowsTransparency = false;
        window.Background = Brushes.Transparent;
        window.ResizeMode = ResizeMode.NoResize;

        WindowChrome.SetWindowChrome(window, new WindowChrome
        {
            CaptionHeight = 0,
            CornerRadius = new CornerRadius(0),
            GlassFrameThickness = new Thickness(-1),
            ResizeBorderThickness = new Thickness(0),
            UseAeroCaptionButtons = false
        });

        ApplyOsRootBorderAdaptation(window, IsWindows11OrGreater);

        void ApplyHandleStyles()
        {
            ApplyOsRootBorderAdaptation(window, IsWindows11OrGreater);

            nint hWnd = new WindowInteropHelper(window).Handle;
            if (hWnd == 0)
            {
                return;
            }

            if (HwndSource.FromHwnd(hWnd)?.CompositionTarget is { } target)
            {
                target.BackgroundColor = Colors.Transparent;
            }

            // Extended styles: hide from Alt+Tab and optionally prevent activation
            nint exStyle = NativeMethods.GetWindowLongPtr(hWnd, NativeMethods.GWL_EXSTYLE);
            if (isToolWindow)
            {
                exStyle |= NativeMethods.WS_EX_TOOLWINDOW;
                exStyle &= ~NativeMethods.WS_EX_APPWINDOW;
            }
            if (noActivate)
            {
                exStyle |= NativeMethods.WS_EX_NOACTIVATE;
            }
            NativeMethods.SetWindowLongPtr(hWnd, NativeMethods.GWL_EXSTYLE, exStyle);

            // Extend glass frame across entire client area
            var margins = new NativeMethods.MARGINS
            {
                cxLeftWidth = -1,
                cxRightWidth = -1,
                cyTopHeight = -1,
                cyBottomHeight = -1
            };
            NativeMethods.DwmExtendFrameIntoClientArea(hWnd, ref margins);

            // Dark immersive chrome (Win10 2004 / Build 19041+)
            if (SupportsImmersiveDarkMode)
            {
                int dark = 1;
                NativeMethods.DwmSetWindowAttribute(hWnd, NativeMethods.DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
            }

            // Win11-only DWM attributes (Build 22000+)
            if (IsWindows11OrGreater)
            {
                // Corner preference
                int corner = roundCorners ? NativeMethods.DWMWCP_ROUND : 1; // DWMWCP_DONOTROUND = 1
                NativeMethods.DwmSetWindowAttribute(hWnd, NativeMethods.DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));

                // System border color
                int border = borderColorBgr;
                NativeMethods.DwmSetWindowAttribute(hWnd, NativeMethods.DWMWA_BORDER_COLOR, ref border, sizeof(int));

                // Explicitly disable Win11 system backdrop so inactive windows do NOT fall back to opaque grey
                int backdrop = NativeMethods.DWMSBT_NONE;
                NativeMethods.DwmSetWindowAttribute(hWnd, NativeMethods.DWMWA_SYSTEMBACKDROP_TYPE, ref backdrop, sizeof(int));
            }

            int appliedCornerPref = roundCorners ? NativeMethods.DWMWCP_ROUND : 1;
            if (applyInitialAccent)
            {
                UpdateGlassBackdrop(window, style, opacity);
                if (AppliedStyles.TryGetValue(window, out var box))
                {
                    box.CornerPreference = appliedCornerPref;
                }
            }
            else
            {
                GlassBackdropStyle effectiveStyle = ResolveEffectiveBackdropStyle(style, SupportsAcrylicComposition);
                if (AppliedStyles.TryGetValue(window, out var box))
                {
                    box.Style = effectiveStyle;
                    box.AccentDisabled = true;
                    box.CornerPreference = appliedCornerPref;
                }
                else
                {
                    AppliedStyles.Add(window, new BackdropStateBox
                    {
                        Style = effectiveStyle,
                        AccentDisabled = true,
                        CornerPreference = appliedCornerPref
                    });
                }
            }
        }

        if (new WindowInteropHelper(window).Handle != 0)
        {
            ApplyHandleStyles();
        }
        else
        {
            window.SourceInitialized += (_, _) => ApplyHandleStyles();
        }
    }

    public static void UpdateDockWindowBackdrop(
        Window window,
        GlassBackdropStyle style,
        DockShapeStyle shape,
        double opacity)
    {
        nint hWnd = new WindowInteropHelper(window).Handle;
        if (hWnd == 0)
        {
            return;
        }

        if (!AppliedStyles.TryGetValue(window, out var stateBox))
        {
            stateBox = new BackdropStateBox { Style = ResolveEffectiveBackdropStyle(style, SupportsAcrylicComposition) };
            AppliedStyles.Add(window, stateBox);
        }

        if (UsesNativeDwmBackdrop(shape))
        {
            if (IsWindows11OrGreater && stateBox.CornerPreference != NativeMethods.DWMWCP_ROUND)
            {
                int corner = NativeMethods.DWMWCP_ROUND;
                NativeMethods.DwmSetWindowAttribute(hWnd, NativeMethods.DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));
                stateBox.CornerPreference = NativeMethods.DWMWCP_ROUND;
            }
            UpdateGlassBackdrop(window, style, opacity);
        }
        else
        {
            if (IsWindows11OrGreater && stateBox.CornerPreference != 1)
            {
                int corner = 1; // DWMWCP_DONOTROUND
                NativeMethods.DwmSetWindowAttribute(hWnd, NativeMethods.DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));
                stateBox.CornerPreference = 1;
            }
            if (!stateBox.AccentDisabled)
            {
                ApplyAccentPolicy(hWnd, new NativeMethods.AccentPolicy
                {
                    AccentState = NativeMethods.ACCENT_DISABLED
                });
                // Win11 DWM drops the glass sheet when transitioning from WCA accents
                // (especially ACCENT_ENABLE_TRANSPARENTGRADIENT) to ACCENT_DISABLED and
                // renders alpha=0 pixels solid black; cycling MARGINS forces a clean rebuild.
                ReextendGlassFrame(hWnd);
                stateBox.AccentDisabled = true;
            }
        }
    }

    public static void UpdateGlassBackdrop(
        Window window,
        GlassBackdropStyle style,
        double opacity,
        byte r = 28,
        byte g = 30,
        byte b = 38)
    {
        nint hWnd = new WindowInteropHelper(window).Handle;
        if (hWnd == 0)
        {
            return;
        }

        GlassBackdropStyle effectiveStyle = ResolveEffectiveBackdropStyle(style, SupportsAcrylicComposition);

        bool hasPrevious = AppliedStyles.TryGetValue(window, out var stateBox);
        if (hasPrevious && !stateBox!.AccentDisabled && stateBox.Style == effectiveStyle)
        {
            // Tint opacity is driven cleanly by the WPF overlay brush in all three modes,
            // so skip redundant DWM composition calls while dragging the slider.
            return;
        }

        if (hasPrevious)
        {
            // Reset compositor state when switching backdrop style so Win11 flushes any cached policy.
            ApplyAccentPolicy(hWnd, new NativeMethods.AccentPolicy
            {
                AccentState = NativeMethods.ACCENT_DISABLED
            });
            stateBox!.Style = effectiveStyle;
            stateBox.AccentDisabled = false;
        }
        else
        {
            AppliedStyles.Add(window, new BackdropStateBox { Style = effectiveStyle });
        }

        var accent = new NativeMethods.AccentPolicy();
        if (effectiveStyle == GlassBackdropStyle.Clear)
        {
            // Zero-blur clear glass: keep alpha at 0x01 to avoid alpha=0 edge-case quirks while staying 99.6% clear.
            accent.AccentState = NativeMethods.ACCENT_ENABLE_TRANSPARENTGRADIENT;
            accent.AccentFlags = 2;
            accent.GradientColor = 0x01000000;
        }
        else if (effectiveStyle == GlassBackdropStyle.Acrylic)
        {
            // Use a fixed ultra-light base tint here (alpha=0x01, NEVER 0x00) so the WPF overlay brush
            // drives 0%-90% opacity smoothly without Win11's stale Acrylic GradientColor caching bug.
            accent.AccentState = NativeMethods.ACCENT_ENABLE_ACRYLICBLURBEHIND;
            accent.AccentFlags = 2;
            accent.GradientColor = ((uint)0x01 << 24) | ((uint)b << 16) | ((uint)g << 8) | r;
        }
        else
        {
            accent.AccentState = NativeMethods.ACCENT_ENABLE_BLURBEHIND;
            accent.AccentFlags = 2;
            accent.GradientColor = 0;
        }

        ApplyAccentPolicy(hWnd, accent);
    }

    private static void ReextendGlassFrame(nint hWnd)
    {
        var reset = new NativeMethods.MARGINS();
        NativeMethods.DwmExtendFrameIntoClientArea(hWnd, ref reset);
        var full = new NativeMethods.MARGINS
        {
            cxLeftWidth = -1,
            cxRightWidth = -1,
            cyTopHeight = -1,
            cyBottomHeight = -1
        };
        NativeMethods.DwmExtendFrameIntoClientArea(hWnd, ref full);
    }

    private static void ApplyAccentPolicy(nint hWnd, NativeMethods.AccentPolicy accent)
    {
        int size = Marshal.SizeOf<NativeMethods.AccentPolicy>();
        nint ptr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(accent, ptr, false);
            var data = new NativeMethods.WindowCompositionAttributeData
            {
                Attribute = NativeMethods.WCA_ACCENT_POLICY,
                SizeOfData = size,
                Data = ptr
            };
            NativeMethods.SetWindowCompositionAttribute(hWnd, ref data);
        }
        catch
        {
            // Ignore composition errors on unsupported environments.
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    public static Brush CreateDockOverlayBrush(
        GlassBackdropStyle style,
        DockShapeStyle shape,
        double opacity,
        byte r = 28,
        byte g = 30,
        byte b = 38)
    {
        if (shape == DockShapeStyle.BottomLine)
        {
            return Brushes.Transparent;
        }
        if (shape == DockShapeStyle.Capsule)
        {
            double clamped = Math.Clamp(opacity, 0.0, 0.90);
            if (clamped <= 0.005)
            {
                return Brushes.Transparent;
            }
            double capsuleOpacity = style == GlassBackdropStyle.Clear ? clamped : Math.Max(clamped, 0.14);
            return CreateOverlayBrush(style, Math.Clamp(capsuleOpacity, 0.0, 0.90), r, g, b);
        }
        return CreateOverlayBrush(style, opacity, r, g, b);
    }

    public static Brush CreateOverlayBrush(
        GlassBackdropStyle style,
        double opacity,
        byte r = 28,
        byte g = 30,
        byte b = 38)
    {
        double clamped = Math.Clamp(opacity, 0.0, 0.90);
        if (clamped <= 0.005)
        {
            return Brushes.Transparent;
        }

        double maxAlpha = style switch
        {
            GlassBackdropStyle.Clear => 205.0,
            GlassBackdropStyle.Blur => 215.0,
            GlassBackdropStyle.Acrylic => 225.0,
            _ => 205.0
        };

        byte baseAlpha = (byte)Math.Round(clamped * maxAlpha);
        byte topAlpha = (byte)Math.Round(Math.Clamp(clamped * (maxAlpha * 0.82), 8, 210));
        byte sheenAlpha = (byte)Math.Round(Math.Clamp(clamped * 90 + 10, 12, 48));

        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1)
        };
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(Math.Max(topAlpha, sheenAlpha), r, g, b), 0.0));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(baseAlpha, r, g, b), 0.35));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(baseAlpha, r, g, b), 1.0));
        brush.Freeze();
        return brush;
    }

    public static Color ToWin32BorderColor(byte r, byte g, byte b) => Color.FromRgb(r, g, b);

    public static int ToBgrColorRef(byte r, byte g, byte b) => r | (g << 8) | (b << 16);
}
