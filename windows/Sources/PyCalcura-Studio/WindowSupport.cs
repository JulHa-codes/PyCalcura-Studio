using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.Graphics;

namespace PyCalcuraStudio;

/// Size, position, icon and minimum size of the secondary windows (help, licenses, plots, variables, import).
public static partial class WindowSupport
{
    /// Sizes are in device-independent pixels; the window is centered on the display of the cursor.
    public static void Prepare(Window window, string title, double width, double height, double minWidth, double minHeight,
                               int cascade = 0)
    {
        window.Title = title;
        window.AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));
        var scale = Scale(window);
        if (window.AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = (int)(minWidth * scale);
            presenter.PreferredMinimumHeight = (int)(minHeight * scale);
        }
        var area = DisplayArea.GetFromPoint(CursorPosition(), DisplayAreaFallback.Primary).WorkArea;
        var pixelWidth = Math.Min((int)(width * scale), area.Width);
        var pixelHeight = Math.Min((int)(height * scale), area.Height);
        var offset = (int)(cascade % 8 * 24 * scale);
        window.AppWindow.MoveAndResize(new RectInt32(
            area.X + Math.Max(0, (area.Width - pixelWidth) / 2 + offset),
            area.Y + Math.Max(0, (area.Height - pixelHeight) / 2 + offset), pixelWidth, pixelHeight));
    }

    private static readonly SemaphoreSlim dialogGate = new(1, 1);

    /// Shows a dialog in the window of `root`. Only one ContentDialog may be open at a time, across all windows.
    public static async Task<Microsoft.UI.Xaml.Controls.ContentDialogResult> ShowDialog(Microsoft.UI.Xaml.Controls.ContentDialog dialog,
                                                                                        FrameworkElement root)
    {
        await dialogGate.WaitAsync();
        try
        {
            dialog.XamlRoot = root.XamlRoot;
            dialog.RequestedTheme = root.ActualTheme;
            return await dialog.ShowAsync();
        }
        finally
        {
            dialogGate.Release();
        }
    }

    /// The system alert sound (NSSound.beep on macOS).
    public static void Beep() => MessageBeep(0xFFFFFFFF);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool MessageBeep(uint type);

    public static double Scale(Window window) => GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(window)) / 96.0;

    private static PointInt32 CursorPosition() => GetCursorPos(out var point) ? new PointInt32(point.X, point.Y) : default;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [LibraryImport("user32.dll")]
    private static partial uint GetDpiForWindow(nint window);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetCursorPos(out NativePoint point);
}
