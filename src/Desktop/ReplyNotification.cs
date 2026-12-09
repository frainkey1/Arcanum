using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using Arcanum.Core;

namespace Arcanum.Desktop;

internal sealed class ReplyNotification
{
    private MediaPlayer? player;

    internal static bool ShouldPlay(bool enabled, int volume, ReplyStatus status, Func<bool> isForeground) =>
        enabled && volume > 0 && status == ReplyStatus.Completed && !isForeground();

    internal void PlayIfNeeded(bool enabled, int volume, ReplyStatus status)
    {
        if (!ShouldPlay(enabled, volume, status, IsArcanumForeground))
            return;

        try
        {
            if (player is null)
            {
                player = new MediaPlayer();
                player.Open(new Uri(Path.Combine(AppContext.BaseDirectory, "Assets", "ReplyNotification.wav")));
            }
            else
            {
                player.Stop();
            }
            player.Volume = Math.Clamp(volume, 0, 100) / 100d;
            player.Play();
        }
        catch (Exception error) when (error is IOException or InvalidOperationException)
        {
            Close();
        }
    }

    internal void Close()
    {
        player?.Close();
        player = null;
    }

    private static bool IsArcanumForeground()
    {
        var window = GetForegroundWindow();
        return window != 0 && GetWindowThreadProcessId(window, out var processId) != 0 &&
            processId == Environment.ProcessId;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetWindowThreadProcessId(nint window, out uint processId);
}
