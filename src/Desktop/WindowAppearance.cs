using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace Arcanum.Desktop;

internal static class WindowAppearance
{
    private const int CaptionColor = 35;
    private const int TextColor = 36;
    private const int WindowCornerPreference = 33;
    private const int UseImmersiveDarkMode = 20;
    private const int SystemBackdropType = 38;
    private const uint DesktopAcrylic = 3;
    private const uint RoundedCorners = 2;
    private const uint NearestMonitor = 2;
    private const uint KeepZOrderAndActivation = 0x0014;
    private const uint CloseCommand = 0xF060;
    private const uint MenuItemGrayed = 0x0001;

    public static void FitStartupWindow(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        var monitor = MonitorFromWindow(handle, NearestMonitor);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (monitor == 0 || !GetMonitorInfo(monitor, ref info) || !GetWindowRect(handle, out var bounds))
            return;

        var workWidth = info.Work.Right - info.Work.Left;
        var workHeight = info.Work.Bottom - info.Work.Top;
        var dpi = Math.Max(96u, GetDpiForWindow(handle));
        var inset = Math.Min((int)(24 * dpi / 96), Math.Min(workWidth, workHeight) / 8);
        var width = Math.Min(bounds.Right - bounds.Left, workWidth - 2 * inset);
        var height = Math.Min(bounds.Bottom - bounds.Top, workHeight - 2 * inset);
        if (width <= 0 || height <= 0)
            return;

        window.MinWidth = Math.Min(window.MinWidth, width * 96.0 / dpi);
        window.MinHeight = Math.Min(window.MinHeight, height * 96.0 / dpi);
        var x = info.Work.Left + (workWidth - width) / 2;
        var y = info.Work.Top + (workHeight - height) / 2;
        _ = SetWindowPos(handle, 0, x, y, width, height, KeepZOrderAndActivation);
    }

    public static void MatchCaptionToContent(Window window)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
            return;

        var handle = new WindowInteropHelper(window).Handle;
        var corners = RoundedCorners;
        _ = DwmSetWindowAttribute(handle, WindowCornerPreference, in corners, sizeof(uint));
        if (SystemParameters.HighContrast || window.Background is not SolidColorBrush background ||
            window.Foreground is not SolidColorBrush foreground)
            return;

        if (background.Color.A == 0 && window.TryFindResource("Page") is SolidColorBrush page)
            background = page;
        var darkMode = background.Color.R < 128 ? 1u : 0u;
        _ = DwmSetWindowAttribute(handle, UseImmersiveDarkMode, in darkMode, sizeof(uint));
        var caption = ToColorRef(background.Color);
        var text = ToColorRef(foreground.Color);
        _ = DwmSetWindowAttribute(handle, CaptionColor, in caption, sizeof(uint));
        _ = DwmSetWindowAttribute(handle, TextColor, in text, sizeof(uint));
    }

    public static void DisableCloseCommand(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        var menu = GetSystemMenu(handle, revert: false);
        if (menu != 0)
            _ = EnableMenuItem(menu, CloseCommand, MenuItemGrayed);
    }

    public static bool TryEnableAcrylic(Window window)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621) || SystemParameters.HighContrast ||
            window.AllowsTransparency || window.Opacity < 1 ||
            PresentationSource.FromVisual(window) is not HwndSource { CompositionTarget: { } target } source)
            return false;

        var fullFrame = new Margins(-1, -1, -1, -1);
        if (DwmExtendFrameIntoClientArea(source.Handle, in fullFrame) < 0)
            return false;

        var backdrop = DesktopAcrylic;
        if (DwmSetWindowAttribute(source.Handle, SystemBackdropType, in backdrop, sizeof(uint)) < 0)
        {
            var noExtension = default(Margins);
            _ = DwmExtendFrameIntoClientArea(source.Handle, in noExtension);
            return false;
        }

        target.BackgroundColor = Colors.Transparent;
        window.Background = Brushes.Transparent;
        return true;
    }

    private static uint ToColorRef(Color color) => (uint)(color.R | (color.G << 8) | (color.B << 16));

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, in uint value, int size);

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmExtendFrameIntoClientArea(nint hwnd, in Margins margins);

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct Margins(int left, int right, int top, int bottom)
    {
        public readonly int Left = left, Right = right, Top = top, Bottom = bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public Rect Monitor, Work;
        public uint Flags;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint MonitorFromWindow(nint window, uint flags);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint GetSystemMenu(nint window, [MarshalAs(UnmanagedType.Bool)] bool revert);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint EnableMenuItem(nint menu, uint command, uint flags);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint window, out Rect rect);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetDpiForWindow(nint window);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint window, nint insertAfter, int x, int y, int width, int height, uint flags);
}
