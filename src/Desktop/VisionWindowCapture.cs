using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Arcanum.ToolHost;

namespace Arcanum.Desktop;

internal static class VisionWindowCapture
{
    internal const string HelperOption = "--capture-selected-window";
    private const int PreviewLimit = 1120;
    private const int OutputLimit = 6_000_000;
    private const uint RenderFullContent = 2;
    private const uint ClientOnly = 1;

    internal sealed record Candidate(nint Handle, uint ProcessId, string Title)
    {
        public override string ToString() => Title;
    }

    public static IReadOnlyList<Candidate> ListWindows(nint excludedWindow)
    {
        var windows = new List<Candidate>();
        EnumWindows((handle, _) =>
        {
            if (handle == excludedWindow || !IsWindowVisible(handle) || IsIconic(handle) ||
                (DwmGetWindowAttribute(handle, 14, out var cloaked, sizeof(int)) == 0 && cloaked != 0))
                return true;
            var text = new StringBuilder(512);
            if (GetWindowText(handle, text, text.Capacity) != 0 &&
                GetWindowThreadProcessId(handle, out var pid) != 0 && pid != Environment.ProcessId)
                windows.Add(new Candidate(handle, pid, text.ToString()));
            return true;
        }, 0);
        return windows.OrderBy(window => window.Title, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    public static byte[] Capture(Candidate window) =>
        CaptureAsync(window, CancellationToken.None).GetAwaiter().GetResult();

    public static async Task<byte[]> CaptureAsync(Candidate window, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "Arcanum.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            StandardInputEncoding = new UTF8Encoding(false),
            RedirectStandardOutput = true
        };
        start.ArgumentList.Add(HelperOption);
        start.ArgumentList.Add(window.Handle.ToInt64().ToString(CultureInfo.InvariantCulture));
        start.ArgumentList.Add(window.ProcessId.ToString(CultureInfo.InvariantCulture));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        using var job = new WindowsJob();
        using var helper = Process.Start(start) ?? throw new InvalidOperationException("Windows could not start the capture helper.");
        try
        {
            job.Own(helper);
            // The helper waits for this signal, so it cannot enter PrintWindow before job assignment.
            helper.StandardInput.BaseStream.WriteByte(1);
            helper.StandardInput.Close();
            var output = ReadPngAsync(helper.StandardOutput.BaseStream, deadline.Token);
            await Task.WhenAll(output, helper.WaitForExitAsync(deadline.Token)).ConfigureAwait(false);
            return helper.ExitCode switch
            {
                0 when output.Result.Length > 8 => output.Result,
                3 => throw new InvalidOperationException("The selected window is unavailable. Restore it and try again."),
                4 => throw new InvalidOperationException("The selected window is too large to capture."),
                _ => throw new InvalidOperationException("This window did not provide a capture. Save a screenshot with Windows and open it as an image.")
            };
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("The selected window did not respond in time. Try again when it is responsive.");
        }
        finally
        {
            if (!helper.HasExited)
            {
                try { helper.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (helper.HasExited) { }
            }
        }
    }

    internal static int RunHelper(string handle, string processId)
    {
        if (!long.TryParse(handle, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) || value == 0 ||
            !uint.TryParse(processId, NumberStyles.None, CultureInfo.InvariantCulture, out var expectedPid))
            return 3;
        try
        {
            using var ready = Console.OpenStandardInput();
            if (ready.ReadByte() != 1)
                return 3;
            using var output = Console.OpenStandardOutput();
            return RenderWindow((nint)value, expectedPid, output);
        }
        catch (Exception error) when (error is IOException or ArgumentException or ExternalException or InvalidOperationException)
        {
            return 5;
        }
    }

    private static int RenderWindow(nint handle, uint expectedPid, Stream output)
    {
        if (GetWindowThreadProcessId(handle, out var currentPid) == 0 || currentPid != expectedPid ||
            !IsWindowVisible(handle) || IsIconic(handle))
            return 3;
        // PrintWindow paints at the target's DPI. GetWindowRect follows the caller's DPI context.
        var targetDpi = GetWindowDpiAwarenessContext(handle);
        var previousDpi = targetDpi == 0 ? 0 : SetThreadDpiAwarenessContext(targetDpi);
        try
        {
            return RenderAtWindowDpi(handle, output);
        }
        finally
        {
            if (previousDpi != 0)
                _ = SetThreadDpiAwarenessContext(previousDpi);
        }
    }

    private static int RenderAtWindowDpi(nint handle, Stream output)
    {
        if (!GetWindowRect(handle, out var rect))
            return 3;
        var width = rect.Right - rect.Left;
        var height = rect.Bottom - rect.Top;
        if (width <= 0 || height <= 0 || (long)width * height > 36_000_000)
            return 4;

        var wholeWindow = new Rectangle(0, 0, width, height);
        var content = GetContentBounds(handle, rect, wholeWindow);
        using (var bitmap = new Bitmap(width, height, PixelFormat.Format24bppRgb))
        {
            if (TryPrint(handle, bitmap, RenderFullContent, content) || TryPrint(handle, bitmap, 0, content))
            {
                WritePreview(bitmap, output);
                return 0;
            }
        }
        if (!GetClientRect(handle, out var client) || client.Right <= 0 || client.Bottom <= 0 ||
            (long)client.Right * client.Bottom > 36_000_000)
            return 5;
        using var clientBitmap = new Bitmap(client.Right, client.Bottom, PixelFormat.Format24bppRgb);
        if (!TryPrint(handle, clientBitmap, ClientOnly, new Rectangle(0, 0, client.Right, client.Bottom)))
            return 5;
        WritePreview(clientBitmap, output);
        return 0;
    }

    private static Rectangle GetContentBounds(nint handle, Rect window, Rectangle fallback)
    {
        var origin = new Point();
        if (!GetClientRect(handle, out var client) || !ClientToScreen(handle, ref origin))
            return fallback;
        var bounds = Rectangle.Intersect(fallback,
            new Rectangle(origin.X - window.Left, origin.Y - window.Top, client.Right, client.Bottom));
        return bounds.Width > 0 && bounds.Height > 0 ? bounds : fallback;
    }

    private static bool TryPrint(nint handle, Bitmap bitmap, uint flags, Rectangle content)
    {
        using var graphics = Graphics.FromImage(bitmap);
        graphics.Clear(Color.Black);
        var dc = graphics.GetHdc();
        bool captured;
        try { captured = PrintWindow(handle, dc, flags); }
        finally { graphics.ReleaseHdc(dc); }
        return captured && HasClientPixels(bitmap, content);
    }

    private static void WritePreview(Bitmap bitmap, Stream output)
    {
        var width = bitmap.Width;
        var height = bitmap.Height;
        if (Math.Max(width, height) <= PreviewLimit)
        {
            WritePng(bitmap, output);
            return;
        }

        var ratio = (double)PreviewLimit / Math.Max(width, height);
        using var fitted = new Bitmap(Math.Max(1, (int)(width * ratio)), Math.Max(1, (int)(height * ratio)),
            PixelFormat.Format24bppRgb);
        using (var target = Graphics.FromImage(fitted))
        {
            target.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            target.DrawImage(bitmap, 0, 0, fitted.Width, fitted.Height);
        }
        WritePng(fitted, output);
    }

    private static void WritePng(Bitmap bitmap, Stream output)
    {
        using var png = new MemoryStream();
        bitmap.Save(png, ImageFormat.Png);
        png.WriteTo(output);
    }

    private static async Task<byte[]> ReadPngAsync(Stream input, CancellationToken token)
    {
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        var tooLarge = false;
        int count;
        while ((count = await input.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
        {
            tooLarge |= output.Length + count > OutputLimit;
            if (!tooLarge)
                output.Write(buffer, 0, count);
        }
        if (tooLarge)
            throw new InvalidDataException("The selected window capture exceeded the preview size limit.");
        return output.ToArray();
    }

    private static bool HasClientPixels(Bitmap bitmap, Rectangle content)
    {
        for (var y = 1; y < 10; y++)
        for (var x = 1; x < 10; x++)
        {
            var pixel = bitmap.GetPixel(content.X + (content.Width - 1) * x / 10,
                content.Y + (content.Height - 1) * y / 10);
            if (pixel.ToArgb() != Color.Black.ToArgb())
                return true;
        }
        return false;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    private delegate bool EnumWindowsProc(nint handle, nint parameter);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc callback, nint parameter);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint handle);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(nint handle);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(nint handle, StringBuilder text, int capacity);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint handle, out uint processId);
    [DllImport("user32.dll")]
    private static extern nint GetWindowDpiAwarenessContext(nint handle);
    [DllImport("user32.dll")]
    private static extern nint SetThreadDpiAwarenessContext(nint context);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint handle, out Rect rect);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(nint handle, out Rect rect);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClientToScreen(nint handle, ref Point point);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PrintWindow(nint handle, nint canvas, uint flags);
    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint handle, uint attribute, out int value, int size);
}
