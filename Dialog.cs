using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;

namespace HotkeyScan;

/// A question or a message in HotkeyScan's own look, in place of Windows' message box. Enter is the answer in
/// blue; Esc and closing it mean no.
internal static class Dialog
{
    public static bool Show(Window owner, string title, string text, string yes, bool cancel = true)
    {
        var window = Build(title, text, yes, cancel);
        window.Owner = owner;
        return window.ShowDialog() == true;
    }

    internal static Window Build(string title, string text, string yes, bool cancel)
    {
        var window = new Window
        {
            Title = title, Width = 460, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = (Brush)Application.Current.FindResource("Page"),
        };
        PaintCaption(window);
        var ok = new Button { Content = yes, IsDefault = true, IsCancel = !cancel, Style = (Style)Application.Current.FindResource("Primary") };
        ok.Click += (_, _) => window.DialogResult = true;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        buttons.Children.Add(ok);
        if (cancel) buttons.Children.Add(new Button { Content = "Cancel", IsCancel = true, Margin = new Thickness(8, 0, 0, 0) });
        var body = new StackPanel { Margin = new Thickness(20, 18, 20, 16) };
        body.Children.Add(new TextBlock { Text = title, FontSize = 16, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8) });
        body.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, LineHeight = 19 });
        body.Children.Add(buttons);
        window.Content = body;
        window.Loaded += (_, _) => ok.Focus();
        return window;
    }

    /// The title bar in the page's own colours (Windows 11; older Windows keeps its light bar).
    public static void PaintCaption(Window window) => window.SourceInitialized += (_, _) =>
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        int page = 0x00F8F6F5, ink = 0x00211D1B;   // Page and Ink as 0x00BBGGRR
        DwmSetWindowAttribute(hwnd, 35, ref page, sizeof(int));
        DwmSetWindowAttribute(hwnd, 36, ref ink, sizeof(int));
    };

    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
