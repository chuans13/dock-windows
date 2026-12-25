using System.Windows;
using System.Windows.Input;
using DockWindows.Models;
using DockWindows.Native;

namespace DockWindows.Views;

public partial class TextPromptDialog : Window
{
    public string ResultText => InputBox.Text;

    public TextPromptDialog(string title, string prompt, string initialValue)
    {
        InitializeComponent();
        DwmGlassHelper.ApplyWin11Glass(this, GlassBackdropStyle.Blur, 0.52, isToolWindow: true);
        TitleText.Text = title;
        PromptText.Text = prompt;
        InputBox.Text = initialValue;
        Loaded += (_, _) =>
        {
            InputBox.Focus();
            InputBox.SelectAll();
        };
    }

    private void OnOkClick(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            DialogResult = true;
            Close();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            DialogResult = false;
            Close();
            e.Handled = true;
        }
    }
}
