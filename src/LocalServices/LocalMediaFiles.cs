using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Arcanum.LocalServices;

public sealed record EmbeddedSubtitle(int Index, string Codec, string? Language, string? Title)
{
    public override string ToString() => string.Join(" · ", new[] { $"Track {Index}", Language, Title, Codec }
        .Where(value => !string.IsNullOrWhiteSpace(value)));
}

public sealed record LocalMediaInfo(bool Video, bool Audio, bool Image, double Duration, IReadOnlyList<EmbeddedSubtitle> Subtitles);

public sealed class LocalMediaFiles(string ffmpegPath)
{
    public const string FileFilter = "Media files|*.mp4;*.mov;*.m4v;*.mkv;*.webm;*.avi;*.mpeg;*.mpg;*.ts;*.m2ts;*.wmv;*.flv;*.wav;*.mp3;*.m4a;*.aac;*.flac;*.ogg;*.opus;*.wma;*.aiff;*.aif";
    public const string ImageFilter = "Image files|*.png;*.jpg;*.jpeg;*.webp;*.bmp;*.tif;*.tiff;*.tga;*.dds;*.gif";
    private static readonly string[] VideoTargets = [".mp4", ".mkv", ".mov", ".webm"];
    private static readonly string[] AudioTargets = [".wav", ".mp3", ".m4a", ".flac", ".ogg", ".opus"];
    private static readonly string[] ImageTargets = [".png", ".jpg", ".webp", ".bmp", ".tiff", ".tga"];
    private static readonly HashSet<string> BitmapSubtitles = new(StringComparer.Ordinal)
        { "hdmv_pgs_subtitle", "dvd_subtitle", "dvb_subtitle", "xsub" };
    private static readonly string[] Input = ["-protocol_whitelist", "file,pipe"];
    private static readonly string[] Start = ["-nostdin", "-v", "error"];

    public async Task<LocalMediaInfo> InspectAsync(string path, CancellationToken token)
    {
        var file = RequireInput(path);
        var probe = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(ffmpegPath))!, "ffprobe.exe");
        var response = await RunAsync(probe, ["-v", "error", .. Input, "-show_entries",
            "format=duration,format_name:stream=index,codec_type,codec_name:stream_disposition=attached_pic:stream_tags=language,title",
            "-of", "json", file], 262_144, token).ConfigureAwait(false);
        using var json = JsonDocument.Parse(response);
        var root = json.RootElement;
        var streams = root.GetProperty("streams").EnumerateArray().ToArray();
        var video = streams.Any(stream => Kind(stream) == "video" &&
            (!stream.TryGetProperty("disposition", out var disposition) ||
             !disposition.TryGetProperty("attached_pic", out var attached) || attached.GetInt32() == 0));
        var subtitles = streams.Where(stream => Kind(stream) == "subtitle").Select(stream =>
            new EmbeddedSubtitle(stream.GetProperty("index").GetInt32(),
                stream.TryGetProperty("codec_name", out var codec) ? codec.GetString() ?? "unknown" : "unknown",
                Tag(stream, "language"), Tag(stream, "title"))).ToArray();
        var seconds = root.TryGetProperty("format", out var format) && format.TryGetProperty("duration", out var duration) &&
            double.TryParse(duration.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) &&
            double.IsFinite(value) && value > 0 ? value : 0;
        var container = format.ValueKind == JsonValueKind.Object && format.TryGetProperty("format_name", out var name)
            ? name.GetString() : null;
        var image = video && (container is "image2" or "image2pipe" or "gif" or "apng" ||
            container?.EndsWith("_pipe", StringComparison.Ordinal) == true);
        return new(video && !image, streams.Any(stream => Kind(stream) == "audio"), image, seconds, subtitles);

        static string? Kind(JsonElement stream) =>
            stream.TryGetProperty("codec_type", out var codecType) ? codecType.GetString() : null;
        static string? Tag(JsonElement stream, string name) =>
            stream.TryGetProperty("tags", out var tags) && tags.TryGetProperty(name, out var value) ? value.GetString() : null;
    }

    public async Task<SubtitleTrack> ExtractAsync(string path, EmbeddedSubtitle stream, CancellationToken token)
    {
        if (BitmapSubtitles.Contains(stream.Codec))
            throw new InvalidDataException("This is an image-based subtitle track. Transcribe the audio to create editable captions.");
        var output = await RunAsync(ffmpegPath, [.. Start, .. Input, "-i", RequireInput(path), "-map",
            $"0:{stream.Index}", "-c:s", "srt", "-f", "srt", "pipe:1"], SubtitleTrack.MaxTextLength * 4, token)
            .ConfigureAwait(false);
        return SubtitleTrack.Parse(new UTF8Encoding(false, true).GetString(output));
    }

    public async Task CombineAsync(string source, SubtitleTrack track, string output, bool burnIn, CancellationToken token,
        IProgress<GenerationProgress>? progress = null, double duration = 0)
    {
        var file = RequireInput(source);
        if (track.Cues.Count == 0)
            throw new InvalidDataException("Add at least one caption before exporting.");
        var ext = Path.GetExtension(output).ToLowerInvariant();
        if (ext is not (".mp4" or ".mkv"))
            throw new InvalidDataException("Choose MP4 or MKV for subtitled video.");
        var staging = Directory.CreateTempSubdirectory("arcanum-subtitles-");
        try
        {
            var srt = Path.Combine(staging.FullName, "captions.srt");
            await File.WriteAllTextAsync(srt, track.ToSubRip(), new UTF8Encoding(false), token).ConfigureAwait(false);
            var streams = burnIn
                ? new[] { "-map", "0:V:0", "-map", "0:a?", "-vf", "subtitles=captions.srt",
                    "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac" }
                : ["-i", srt, "-map", "0:V:0", "-map", "0:a?", "-map", "1:0", "-c:v", "copy", "-c:a", "copy",
                    "-c:s", ext == ".mp4" ? "mov_text" : "srt", "-disposition:s:0", "default"];
            await WriteOutputAsync(file, output, [.. Start, .. Input, "-i", file, .. streams], token, staging.FullName,
                progress, duration, "Exporting video").ConfigureAwait(false);
        }
        finally
        {
            try { staging.Delete(recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public async Task<string> TranscribeAsync(string source, double duration, Func<string, CancellationToken, Task<string>> transcribe,
        CancellationToken token)
    {
        var maxSeconds = (WhisperSpeechWorker.MaxInputBytes - 4096) / 32000;
        if (duration > maxSeconds)
            throw new InvalidDataException($"Local transcription can process up to {maxSeconds / 60} minutes of decoded audio per file. Convert a shorter clip first.");
        var staging = Directory.CreateTempSubdirectory("arcanum-speech-");
        try
        {
            var wave = Path.Combine(staging.FullName, "audio.wav");
            await RunAsync(ffmpegPath, [.. Start, .. Input, "-i", RequireInput(source), "-map", "0:a:0",
                "-af", "aresample=async=1:first_pts=0", "-ac", "1", "-ar", "16000", "-c:a", "pcm_s16le",
                "-fs", WhisperSpeechWorker.MaxInputBytes.ToString(CultureInfo.InvariantCulture), wave], 1024, token).ConfigureAwait(false);
            if (new FileInfo(wave).Length >= maxSeconds * 32000)
                throw new InvalidDataException("The decoded audio reached the transcription size limit. Choose a shorter clip.");
            return await transcribe(wave, token).ConfigureAwait(false);
        }
        finally
        {
            try { staging.Delete(recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public static string[] ConversionTargets(string source, LocalMediaInfo info)
    {
        var targets = info.Image ? ImageTargets : info.Video && info.Audio ? [.. VideoTargets, .. AudioTargets]
            : info.Video ? VideoTargets : info.Audio ? AudioTargets : [];
        return targets.Where(target => !target.Equals(Path.GetExtension(source), StringComparison.OrdinalIgnoreCase)).ToArray();
    }

    public Task ConvertAsync(string source, string output, LocalMediaInfo info, CancellationToken token, IProgress<GenerationProgress>? progress = null)
    {
        var file = RequireInput(source);
        var ext = Path.GetExtension(output).ToLowerInvariant();
        if (!ConversionTargets(file, info).Contains(ext, StringComparer.Ordinal))
            throw new InvalidDataException("Choose a supported output format for this file.");
        var options = ImageTargets.Contains(ext) ? new[] { "-map", "0:v:0", "-frames:v", "1", "-update", "1" }
            : AudioTargets.Contains(ext) ? ["-map", "0:a:0", "-vn"]
            : ["-map", "0:V:0", "-map", "0:a?", "-sn", "-dn"];
        return WriteOutputAsync(file, output, [.. Start, .. Input, "-i", file, .. options], token,
            progress: progress, duration: info.Image ? 0 : info.Duration, stage: "Converting media");
    }

    private async Task WriteOutputAsync(string source, string output, string[] arguments, CancellationToken token, string? workingDirectory = null,
        IProgress<GenerationProgress>? progress = null, double duration = 0, string stage = "Processing media")
    {
        output = Path.GetFullPath(output);
        if (string.Equals(source, output, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Choose a different name to keep the original file.");
        var staging = Path.Combine(Path.GetDirectoryName(output)!, $".arcanum-{Guid.NewGuid():N}{Path.GetExtension(output)}");
        try
        {
            if (progress is not null && duration > 0 && double.IsFinite(duration))
            {
                var highest = 0d;
                await RunAsync(ffmpegPath, ["-progress", "pipe:1", "-nostats", .. arguments, staging], 1024,
                    token, workingDirectory, line =>
                    {
                        if (!line.StartsWith("out_time_us=", StringComparison.Ordinal) ||
                            !long.TryParse(line.AsSpan("out_time_us=".Length), CultureInfo.InvariantCulture, out var microseconds))
                            return;

                        var fraction = Math.Clamp(microseconds / (1_000_000d * duration), 0, 0.99);
                        if (fraction > highest)
                        {
                            highest = fraction;
                            progress.Report(new(stage, fraction));
                        }
                    }).ConfigureAwait(false);
            }
            else
            {
                await RunAsync(ffmpegPath, [.. arguments, staging], 1024, token, workingDirectory).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            if (new FileInfo(staging).Length == 0)
                throw new InvalidDataException("FFmpeg produced an empty output.");
            File.Move(staging, output, overwrite: true);
        }
        finally
        {
            try { File.Delete(staging); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static string RequireInput(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path))
            throw new FileNotFoundException("Choose an existing media file.");
        return Path.GetFullPath(path);
    }

    private static async Task<byte[]> RunAsync(string executable, string[] arguments, int outputLimit,
        CancellationToken token, string? workingDirectory = null, Action<string>? onOutputLine = null)
    {
        var result = await VisionMediaDecoder.RunAsync(executable, arguments, outputLimit, token,
            timeout: TimeSpan.FromMinutes(30), workingDirectory: workingDirectory, onOutputLine: onOutputLine).ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            var detail = result.Error.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault();
            throw new InvalidDataException(detail is null ? "FFmpeg could not process this file." : $"FFmpeg: {detail}");
        }
        return result.Output;
    }
}

