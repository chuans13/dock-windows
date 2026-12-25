using System.Windows;
using System.Windows.Interop;
using DockWindows.Models;
using DockWindows.Native;

namespace DockWindows.Views;

public partial class DockTooltipWindow : Window
{
    public DockTooltipWindow()
    {
        InitializeComponent();
        DwmGlassHelper.ApplyWin11Glass(this, GlassBackdropStyle.Blur, 0.42, isToolWindow: true, noActivate: true);
    }

    public nint Handle => new WindowInteropHelper(this).Handle;

    public void ShowAt(string text, Rect anchorRectDip, DockEdge edge)
    {
        LabelText.Text = text;
        UpdateLayout();

        double w = ActualWidth > 0 ? ActualWidth : 80;
        double h = ActualHeight > 0 ? ActualHeight : 28;
        const double gap = 10;

        switch (edge)
        {
            case DockEdge.Top:
                Left = anchorRectDip.Left + (anchorRectDip.Width - w) / 2.0;
                Top = anchorRectDip.Bottom + gap;
                break;
            case DockEdge.Left:
                Left = anchorRectDip.Right + gap;
                Top = anchorRectDip.Top + (anchorRectDip.Height - h) / 2.0;
                break;
            case DockEdge.Right:
                Left = anchorRectDip.Left - w - gap;
                Top = anchorRectDip.Top + (anchorRectDip.Height - h) / 2.0;
                break;
            case DockEdge.Bottom:
            default:
                Left = anchorRectDip.Left + (anchorRectDip.Width - w) / 2.0;
                Top = anchorRectDip.Top - h - gap;
                break;
        }

        if (!IsVisible)
        {
            Show();
        }
    }

    public void HideTooltip()
    {
        if (IsVisible)
        {
            Hide();
        }
    }
}
