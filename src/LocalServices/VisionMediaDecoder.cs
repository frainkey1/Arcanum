using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Arcanum.ToolHost;

namespace Arcanum.LocalServices;

public sealed record VideoSample(TimeSpan Position, byte[] Jpeg);
public sealed record VideoEvidence(IReadOnlyList<VideoSample> Frames, bool HasAudio, string Path,
    long SourceLength, DateTime SourceWriteTime);
public sealed record VisionCamera(string Name, string Id)
{
    public override string ToString() => Name;
}

public sealed class VisionMediaDecoder(string ffmpegPath)
{
    public const string VideoFilter = "Videos (*.mp4;*.mov;*.m4v;*.webm;*.mkv;*.avi)|*.mp4;*.mov;*.m4v;*.webm;*.mkv;*.avi";
    private const string VideoFormats = "mov,matroska,webm,avi";
    private const string FrameScale = "scale=w='min(iw,448)':h='min(ih,448)':force_original_aspect_ratio=decrease:force_divisible_by=2";
    private const string CameraScale = "scale=w='min(iw,768)':h='min(ih,768)':force_original_aspect_ratio=decrease:force_divisible_by=2";
    private static readonly TimeSpan MaximumDuration = TimeSpan.FromMinutes(5);
    private static readonly string[] FrameOutput = ["-an", "-sn", "-dn", "-frames:v", "1", "-c:v", "mjpeg", "-q:v", "3",
        "-f", "image2pipe", "pipe:1"];

    public async Task<VideoEvidence> SampleVideoAsync(string path, CancellationToken token)
    {
        var file = new FileInfo(Path.GetFullPath(path));
        if (!file.Exists || file.Length is 0 or > 500_000_000)
            throw new InvalidDataException("Choose a local video file of up to 500 MB.");
        var sourceLength = file.Length;
        var sourceWriteTime = file.LastWriteTimeUtc;

        var ffprobe = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(ffmpegPath))!, "ffprobe.exe");
        var result = await RunAsync(ffprobe, ["-v", "error", "-protocol_whitelist", "file",
            "-format_whitelist", VideoFormats, "-show_entries", "format=duration:stream=codec_type:stream_disposition=attached_pic",
            "-of", "json", file.FullName], 128_000, token).ConfigureAwait(false);
        if (result.ExitCode != 0)
            throw new InvalidDataException("FFprobe could not open the selected local video.");
        using var document = JsonDocument.Parse(result.Output);
        var format = document.RootElement.GetProperty("format");
        if (!format.TryGetProperty("duration", out var durationValue) ||
            !double.TryParse(durationValue.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) ||
            !double.IsFinite(seconds) || seconds <= 0 || seconds > MaximumDuration.TotalSeconds)
            throw new InvalidDataException("Choose a video with a known duration of up to five minutes.");
        var streams = document.RootElement.GetProperty("streams").EnumerateArray().ToArray();
        if (!streams.Any(stream => IsStream(stream, "video") &&
            (!stream.TryGetProperty("disposition", out var disposition) ||
             !disposition.TryGetProperty("attached_pic", out var artwork) || artwork.GetInt32() == 0)))
            throw new InvalidDataException("The selected video has no moving-image stream.");

        var frames = new List<VideoSample>();
        foreach (var position in GetSampleTimes(TimeSpan.FromSeconds(seconds)))
        {
            var seek = position.TotalSeconds.ToString("0.000", CultureInfo.InvariantCulture);
            result = await RunAsync(ffmpegPath,
                ["-nostdin", "-v", "error", "-protocol_whitelist", "file,pipe", "-format_whitelist", VideoFormats,
                "-ss", seek, "-i", file.FullName, "-map", "0:V:0", "-vf", FrameScale, .. FrameOutput],
                2_000_000, token).ConfigureAwait(false);
            frames.Add(new VideoSample(position, ReadFrame(result, "FFmpeg could not decode a sampled video frame.")));
        }
        file.Refresh();
        if (!file.Exists || file.Length != sourceLength || file.LastWriteTimeUtc != sourceWriteTime)
            throw new InvalidDataException("The video changed while it was being reviewed. Open it again to refresh the frames.");
        return new VideoEvidence(frames, streams.Any(stream => IsStream(stream, "audio")), file.FullName,
            sourceLength, sourceWriteTime);

        static bool IsStream(JsonElement stream, string kind) =>
            stream.TryGetProperty("codec_type", out var codec) && codec.GetString() == kind;
    }

    public async Task<byte[]> ExtractAudioAsync(string path, CancellationToken token)
    {
        var result = await RunAsync(ffmpegPath,
            ["-nostdin", "-v", "error", "-protocol_whitelist", "file,pipe", "-format_whitelist", VideoFormats,
            "-i", Path.GetFullPath(path), "-map", "0:a:0", "-vn", "-sn", "-dn", "-t", "300",
            "-af", "aresample=async=1:first_pts=0",
            "-c:a", "pcm_s16le", "-ar", "16000", "-ac", "1", "-f", "s16le", "pipe:1"],
            10_000_000, token).ConfigureAwait(false);
        if (result.ExitCode != 0 || result.Output.Length == 0)
            throw new InvalidDataException("FFmpeg could not decode the selected video's audio.");

        using var wave = new MemoryStream(result.Output.Length + 44);
        using var header = new BinaryWriter(wave, Encoding.ASCII, leaveOpen: true);
        header.Write("RIFF"u8);
        header.Write(result.Output.Length + 36);
        header.Write("WAVEfmt "u8);
        header.Write(16);
        header.Write((short)1);
        header.Write((short)1);
        header.Write(16000);
        header.Write(32000);
        header.Write((short)2);
        header.Write((short)16);
        header.Write("data"u8);
        header.Write(result.Output.Length);
        header.Write(result.Output);
        return wave.ToArray();
    }

    public async Task<IReadOnlyList<VisionCamera>> ListCamerasAsync(CancellationToken token)
    {
        var result = await RunAsync(ffmpegPath, ["-nostdin", "-hide_banner", "-list_devices", "true", "-f", "dshow",
            "-i", "dummy"], 1_024, token).ConfigureAwait(false);
        var cameras = new List<VisionCamera>();
        string? name = null;
        foreach (var line in result.Error.Split('\n'))
        {
            if (name is not null)
            {
                var alternate = Regex.Match(line, """Alternative name "([^"]+)"\s*$""");
                cameras.Add(new VisionCamera(name, alternate.Success ? alternate.Groups[1].Value : name));
                name = null;
            }
            if (Regex.Match(line, @"""([^""]+)""\s+\(video\)\s*$") is { Success: true } camera)
                name = camera.Groups[1].Value;
        }
        if (name is not null)
            cameras.Add(new VisionCamera(name, name));
        return cameras;
    }

    public async Task<byte[]> CaptureCameraAsync(VisionCamera camera, CancellationToken token)
    {
        var result = await RunAsync(ffmpegPath, ["-nostdin", "-v", "error", "-f", "dshow", "-i", $"video={camera.Id}",
            "-vf", CameraScale, .. FrameOutput], 2_000_000, token).ConfigureAwait(false);
        return ReadFrame(result, "Could not capture a camera frame. Check Windows camera access and close other apps using the camera.");
    }

    public static IReadOnlyList<TimeSpan> GetSampleTimes(TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero || duration > MaximumDuration)
            throw new ArgumentOutOfRangeException(nameof(duration));
        var count = Math.Clamp((int)Math.Floor(duration.TotalSeconds), 1, 3);
        return Enumerable.Range(0, count)
            .Select(index => TimeSpan.FromTicks(duration.Ticks * (2 * index + 1) / (2 * count)))
            .ToArray();
    }

    private static byte[] ReadFrame(MediaProcessResult result, string failure)
    {
        if (result.ExitCode != 0 || result.Output.Length < 4 || result.Output[0] != 0xff || result.Output[1] != 0xd8)
            throw new InvalidDataException(failure);
        return result.Output;
    }

    internal static async Task<MediaProcessResult> RunAsync(string path, IReadOnlyList<string> arguments, int outputLimit,
        CancellationToken token, TimeSpan? timeout = null, string? workingDirectory = null,
        Action<string>? onOutputLine = null, Action<string>? onErrorLine = null)
    {
        token.ThrowIfCancellationRequested();
        var executable = Path.GetFullPath(path);
        if (!File.Exists(executable))
            throw new FileNotFoundException($"Choose a local FFmpeg build containing {Path.GetFileName(executable)} in Settings → Devices.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout ?? TimeSpan.FromSeconds(45));
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = workingDirectory ?? Path.GetDirectoryName(executable)!,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        start.Environment.Remove("FFREPORT");
        using var process = new Process { StartInfo = start };
        using var job = new WindowsJob();
        if (!process.Start())
            throw new InvalidOperationException("Windows could not start the local media worker.");
        try
        {
            job.Own(process);
            var output = onOutputLine is null
                ? ReadBoundedAsync(process.StandardOutput.BaseStream, outputLimit, deadline.Token)
                : ReadProgressLinesAsync(process.StandardOutput, onOutputLine, deadline.Token);
            var errors = onErrorLine is null
                ? ReadBoundedAsync(process.StandardError.BaseStream, 64_000, deadline.Token)
                : ReadProgressLinesAsync(process.StandardError, onErrorLine, deadline.Token);
            await Task.WhenAll(output, errors, process.WaitForExitAsync(deadline.Token)).ConfigureAwait(false);
            return new MediaProcessResult(process.ExitCode, await output.ConfigureAwait(false),
                Encoding.UTF8.GetString(await errors.ConfigureAwait(false)));
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("The local media worker timed out.");
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    private static async Task<byte[]> ReadProgressLinesAsync(StreamReader reader, Action<string> onLine, CancellationToken token)
    {
        while (await reader.ReadLineAsync(token).ConfigureAwait(false) is { } line)
            onLine(line);
        return [];
    }

    private static async Task<byte[]> ReadBoundedAsync(Stream input, int limit, CancellationToken token)
    {
        using var output = new MemoryStream();
        var buffer = new byte[4096];
        var tooLarge = false;
        int count;
        while ((count = await input.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
        {
            tooLarge |= output.Length + count > limit;
            if (!tooLarge)
                output.Write(buffer, 0, count);
        }
        if (tooLarge)
            throw new InvalidDataException("The local media worker exceeded its output limit.");
        return output.ToArray();
    }

    internal sealed record MediaProcessResult(int ExitCode, byte[] Output, string Error);
}
