using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using LanguageDetection;

namespace Arcanum.LocalServices;

public sealed record SongRequest(string Description, string Lyrics, bool Instrumental, int Seconds, string VocalLanguage = "en");

public sealed class AceStepMusic
{
    private static readonly HttpClient Client = new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
    {
        Timeout = Timeout.InfiniteTimeSpan,
        MaxResponseContentBufferSize = 1024 * 1024
    };
    private static readonly Regex LyricDirections = new(@"\[[^\]\r\n]*\]", RegexOptions.CultureInvariant);
    private static readonly Lazy<LanguageDetector> LyricsDetector = new(() =>
    {
        var detector = new LanguageDetector();
        detector.AddAllLanguages();
        return detector;
    });
    private readonly Uri endpoint;
    private readonly string key;

    public AceStepMusic(Uri endpoint, string key = "")
    {
        if (!endpoint.IsAbsoluteUri || endpoint.Scheme != "http" || endpoint.AbsolutePath != "/" ||
            endpoint.UserInfo.Length != 0 || endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0)
            throw new ArgumentException("Enter a local HTTP address such as http://127.0.0.1:8001/.");
        if (endpoint.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            endpoint = new UriBuilder(endpoint) { Host = IPAddress.Loopback.ToString() }.Uri;
        if (!IPAddress.TryParse(endpoint.DnsSafeHost, out var address) || !IPAddress.IsLoopback(address))
            throw new ArgumentException("Music connects only to an ACE-Step server on this PC.");
        this.endpoint = endpoint;
        this.key = key.Trim();
    }

    public async Task<string> DraftLyricsAsync(string description, string language, CancellationToken token)
    {
        description = description.Trim();
        if (description.Length is 0 or > 2000)
            throw new ArgumentException("Enter a song description of up to 2,000 characters.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(5));
        try
        {
            var selected = VocalCulture(language);
            var query = selected is null ? description :
                $"Write every sung or rapped line in {selected.EnglishName} only. Keep the genre, era, and subject in this brief: {description}";
            var attempts = selected is null ? 1 : 3;
            for (var attempt = 0; attempt < attempts; attempt++)
            {
                var draft = await PostAsync("v1/create_sample", new
                {
                    query, vocal_language = language, temperature = 0.55 + 0.1 * attempt
                }, deadline.Token).ConfigureAwait(false);
                var lyrics = draft.GetProperty("lyrics").GetString()?.Trim() ?? "";
                if (lyrics.Length == 0 || lyrics.Equals("[Instrumental]", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("ACE-Step returned no lyrics. Add lyrics or select Instrumental.");
                if (!HasLanguageMismatch(lyrics, selected))
                    return lyrics;
            }

            throw new InvalidDataException($"ACE-Step kept drafting outside {selected!.EnglishName}. Retry lyrics or enter {selected.EnglishName} lyrics.");
        }
        catch (HttpRequestException error) when (error.StatusCode is null)
        {
            throw new InvalidOperationException("Could not connect to ACE-Step. Start its local API server and check the address.", error);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("ACE-Step did not draft lyrics within five minutes.");
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException)
        {
            throw new InvalidDataException("The selected server returned an unexpected ACE-Step response.", error);
        }
    }

    public async Task<string> GenerateAsync(SongRequest song, string library, IProgress<GenerationProgress>? progress,
        CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(song.Description) || song.Description.Length > 2000 ||
            song.Lyrics.Length > 8000 || song.Seconds is < 10 or > 180)
            throw new ArgumentException("Use a song description, optional lyrics, and a length of 10–180 seconds.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(20));
        try
        {
            var description = song.Description.Trim();
            var language = song.Instrumental ? "unknown" : song.VocalLanguage;
            var lyrics = song.Instrumental ? "[Instrumental]" : song.Lyrics.Trim();
            if (lyrics.Length == 0)
            {
                progress?.Report(new("Drafting lyrics on the local server…"));
                lyrics = await DraftLyricsAsync(description, language, token).ConfigureAwait(false);
            }

            var selected = VocalCulture(language);
            if (!song.Instrumental && HasLanguageMismatch(lyrics, selected))
                throw new InvalidDataException($"The lyrics appear to be in a different language from {selected!.EnglishName}. Edit the lyrics or change Vocal language.");

            var submitted = await PostAsync("release_task", new
            {
                prompt = description,
                lyrics,
                vocal_language = language,
                use_cot_caption = false,
                use_cot_language = !song.Instrumental && language == "unknown",
                audio_duration = song.Seconds, audio_format = "wav",
                task_type = "text2music", batch_size = 1
            }, deadline.Token).ConfigureAwait(false);
            var id = submitted.GetProperty("task_id").GetString();
            if (string.IsNullOrWhiteSpace(id) || id.Length > 128)
                throw new InvalidDataException("ACE-Step did not return a valid task ID.");
            progress?.Report(new("Waiting for ACE-Step…"));
            var highest = 0d;

            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), deadline.Token).ConfigureAwait(false);
                var tasks = await PostAsync("query_result", new { task_id_list = new[] { id } }, deadline.Token).ConfigureAwait(false);
                var entry = tasks.EnumerateArray().FirstOrDefault(task => task.GetProperty("task_id").GetString() == id);
                if (entry.ValueKind == JsonValueKind.Undefined)
                    throw new InvalidDataException("The ACE-Step task is no longer available.");
                var status = entry.GetProperty("status").GetInt32();
                if (status == 0)
                {
                    if (progress is not null && ReadActiveProgress(entry) is { } fraction && fraction > highest)
                    {
                        highest = fraction;
                        progress.Report(new("Generating music", highest));
                    }
                    continue;
                }
                if (status != 1)
                    throw new InvalidOperationException("ACE-Step reported a generation failure. Check the local server log.");

                using var results = JsonDocument.Parse(entry.GetProperty("result").GetString() ?? "[]");
                var file = results.RootElement.EnumerateArray().Select(item => item.GetProperty("file").GetString())
                    .FirstOrDefault(path => !string.IsNullOrWhiteSpace(path));
                if (!Uri.TryCreate(endpoint, file, out var audio) || audio.Scheme != endpoint.Scheme ||
                    audio.Host != endpoint.Host || audio.Port != endpoint.Port || audio.AbsolutePath != "/v1/audio" ||
                    !audio.Query.StartsWith("?path=", StringComparison.Ordinal) || audio.UserInfo.Length != 0 || audio.Fragment.Length != 0)
                    throw new InvalidDataException("ACE-Step returned an invalid local audio address.");
                progress?.Report(new("Saving the WAV track…"));
                return await DownloadAsync(audio, library, deadline.Token).ConfigureAwait(false);
            }
        }
        catch (HttpRequestException error) when (error.StatusCode is null)
        {
            throw new InvalidOperationException("Could not connect to ACE-Step. Start its local API server and check the address.", error);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("The ACE-Step job did not finish within 20 minutes.");
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException)
        {
            throw new InvalidDataException("The selected server returned an unexpected ACE-Step response.", error);
        }
    }

    private static CultureInfo? VocalCulture(string language) =>
        language is "en" or "es" or "fr" or "de" or "it" or "pt" or "zh" or "ja" or "ko"
            ? CultureInfo.GetCultureInfo(language) : null;

    private static bool HasLanguageMismatch(string lyrics, CultureInfo? selected)
    {
        if (selected is null)
            return false;
        // Ignore English section names and production notes when assessing the actual vocals.
        var sungText = LyricDirections.Replace(lyrics, " ");
        if (sungText.Count(char.IsLetter) < 24)
            return false;

        var detected = LyricsDetector.Value.DetectAll(sungText).FirstOrDefault();
        return detected is { Probability: >= 0.85 } && !detected.Language.Equals(
            selected.ThreeLetterISOLanguageName, StringComparison.OrdinalIgnoreCase);
    }

    private static double? ReadActiveProgress(JsonElement entry)
    {
        if (!entry.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.String ||
            result.GetString() is not { Length: > 0 } text)
            return null;
        try
        {
            using var active = JsonDocument.Parse(text);
            if (active.RootElement.ValueKind != JsonValueKind.Array)
                return null;
            var state = active.RootElement.EnumerateArray().FirstOrDefault();
            return state.ValueKind == JsonValueKind.Object && state.TryGetProperty("progress", out var value) &&
                value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var fraction) && double.IsFinite(fraction)
                ? Math.Clamp(fraction, 0, 0.99)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task<JsonElement> PostAsync(string route, object payload, CancellationToken token)
    {
        using var request = Request(HttpMethod.Post, new Uri(endpoint, route));
        request.Content = JsonContent.Create(payload);
        using var response = await Client.SendAsync(request, token).ConfigureAwait(false);
        Check(response);
        using var body = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false));
        var root = body.RootElement;
        if (root.GetProperty("code").GetInt32() != 200)
            throw new InvalidOperationException("The ACE-Step server rejected the request. Check its model configuration.");
        return root.GetProperty("data").Clone();
    }

    private async Task<string> DownloadAsync(Uri url, string library, CancellationToken token)
    {
        const long limit = 128L * 1024 * 1024;
        using var request = Request(HttpMethod.Get, url);
        using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        Check(response);
        if (response.Content.Headers.ContentLength > limit)
            throw new InvalidDataException("The generated WAV exceeds 128 MiB.");
        await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var header = new byte[12];
        await input.ReadExactlyAsync(header, token).ConfigureAwait(false);
        if (!header.AsSpan(0, 4).SequenceEqual("RIFF"u8) || !header.AsSpan(8, 4).SequenceEqual("WAVE"u8))
            throw new InvalidDataException("ACE-Step did not return a WAV file.");
        Directory.CreateDirectory(library);
        var file = Path.Combine(library, $"Song-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.wav");
        var temporary = file + ".tmp";
        try
        {
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                65_536, useAsync: true))
            {
                await output.WriteAsync(header, token).ConfigureAwait(false);
                var buffer = new byte[65_536];
                var total = 12L;
                int read;
                while ((read = await input.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
                {
                    total += read;
                    if (total > limit)
                        throw new InvalidDataException("The generated WAV exceeds 128 MiB.");
                    await output.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                }
                if (total < 44)
                    throw new InvalidDataException("The server returned a truncated WAV.");
            }
            token.ThrowIfCancellationRequested();
            File.Move(temporary, file);
            return file;
        }
        finally { File.Delete(temporary); }
    }

    private HttpRequestMessage Request(HttpMethod method, Uri address)
    {
        var request = new HttpRequestMessage(method, address);
        if (key.Length > 0)
            request.Headers.Authorization = new("Bearer", key);
        return request;
    }

    private static void Check(HttpResponseMessage response)
    {
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new InvalidOperationException("ACE-Step requires a valid local API key.");
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"The ACE-Step server returned HTTP {(int)response.StatusCode}.");
    }
}

