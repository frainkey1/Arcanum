using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Arcanum.Desktop;
using Arcanum.LocalServices;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

internal static class StudioChecks
{
    internal static async Task RunAsync(string scratch, string wave)
    {
        var directory = Directory.CreateDirectory(Path.Combine(scratch, "studio-" + Guid.NewGuid().ToString("N"))).FullName;
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var token = deadline.Token;
        Task<FileConversions> Plan(string path) => FileConversions.InspectAsync(path,
            () => throw new InvalidOperationException("These checks do not need FFmpeg."), token);

        var csv = Path.Combine(directory, "source.csv");
        await File.WriteAllTextAsync(csv, "id,name\n0042,\"Harbor, south\"\n", token);
        var csvPlan = await Plan(csv);
        var tsv = Path.Combine(directory, "table.tsv");
        await csvPlan.ConvertAsync(csvPlan.Options.Single(option => option.Extension == ".tsv"), tsv, token);
        var tsvPlan = await Plan(tsv);
        var json = Path.Combine(directory, "table.json");
        await tsvPlan.ConvertAsync(tsvPlan.Options.Single(option => option.Extension == ".json"), json, token);
        using (var read = JsonDocument.Parse(await File.ReadAllBytesAsync(json, token)))
            Require(read.RootElement[1][0].GetString() == "0042" && read.RootElement[1][1].GetString() == "Harbor, south",
                "Table conversion must preserve literal text and leading zeros.");

        var zip = Path.Combine(directory, "packed.zip");
        await csvPlan.ConvertAsync(csvPlan.Options.Single(option => option.Extension == ".zip"), zip, token);
        var zipPlan = await Plan(zip);
        var unpacked = Path.Combine(directory, "unpacked");
        await zipPlan.ConvertAsync(zipPlan.Options.Single(option => option.Folder), unpacked, token);
        Require(File.ReadAllText(csv) == File.ReadAllText(Path.Combine(unpacked, Path.GetFileName(csv))),
            "ZIP packing and extraction must preserve the original file.");

        var text = Path.Combine(directory, "book.txt");
        await File.WriteAllTextAsync(text, "The Lantern Room\n\nThe lamp lit the harbor one last time before dawn.\n", token);
        var textPlan = await Plan(text);
        var epub = Path.Combine(directory, "book.epub");
        await textPlan.ConvertAsync(textPlan.Options.Single(option => option.Extension == ".epub"), epub, token);
        using (var epubZip = ZipFile.OpenRead(epub))
            Require(epubZip.GetEntry("META-INF/container.xml") is not null, "Calibre should export a real EPUB.");
        var bookPlan = await Plan(epub);
        var pdf = Path.Combine(directory, "book.pdf");
        await bookPlan.ConvertAsync(bookPlan.Options.Single(option => option.Extension == ".pdf"), pdf, token);
        Require((await File.ReadAllBytesAsync(pdf, token)).AsSpan(0, 5).SequenceEqual("%PDF-"u8), "Calibre should export a real PDF.");
        var pdfPlan = await Plan(pdf);
        var pages = Path.Combine(directory, "pdf pages.zip");
        await pdfPlan.ConvertAsync(pdfPlan.Options.Single(option => option.Label.StartsWith("PDF pages", StringComparison.Ordinal)), pages, token);
        using (var pageZip = ZipFile.OpenRead(pages))
            Require(pageZip.Entries.Count > 0 && pageZip.Entries.All(entry => entry.Name.EndsWith(".png", StringComparison.Ordinal)),
                "PDF page export should make a PNG for each page.");

        var obj = Path.Combine(directory, "triangle.obj");
        await File.WriteAllTextAsync(obj, "v 0 0 0\nv 1 0 0\nv 0 1 0\nf 1 2 3\n", token);
        var objPlan = await Plan(obj);
        var stl = Path.Combine(directory, "triangle.stl");
        await objPlan.ConvertAsync(objPlan.Options.Single(option => option.Extension == ".stl"), stl, token);
        var stlPlan = await Plan(stl);
        var restored = Path.Combine(directory, "restored.obj");
        await stlPlan.ConvertAsync(stlPlan.Options.Single(option => option.Extension == ".obj"), restored, token);
        Require(File.ReadLines(restored).Contains("f 1 2 3"), "Static mesh geometry should round-trip from OBJ to STL.");

        var glb = Path.Combine(directory, "prop.glb");
        BlockoutAsset.Parse(BlockoutAsset.Example).ExportGlb(glb);
        using (var read = new BinaryReader(File.OpenRead(glb)))
        {
            Require(read.ReadUInt32() == 0x46546c67u && read.ReadUInt32() == 2 && read.ReadUInt32() == read.BaseStream.Length,
                "The GLB header and total length must be valid.");
            var jsonSize = read.ReadInt32();
            Require(read.ReadUInt32() == 0x4e4f534a, "The GLB must contain JSON metadata.");
            using var document = JsonDocument.Parse(read.ReadBytes(jsonSize));
            Require(document.RootElement.GetProperty("nodes")[0].GetProperty("name").GetString() == "Base" &&
                document.RootElement.GetProperty("accessors")[0].GetProperty("count").GetInt32() == 36,
                "The GLB must preserve the named box and its triangles.");
        }

        await CheckMusicAsync(directory, wave, token);
        Console.WriteLine($"Tables, ZIP, Calibre EPUB/PDF, PNG page export, OBJ/STL, GLB, and the loopback ACE-Step contract passed. {directory}");
    }

    private static async Task CheckMusicAsync(string directory, string wave, CancellationToken token)
    {
        const string key = "fixture-api-key";
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        await using var server = builder.Build();
        server.Urls.Add("http://127.0.0.1:0");
        var polls = 0;
        var submissions = 0;
        var drafts = 0;
        const string englishLyrics = "[Verse]\nI wiped the tears off my face as I drove home in the rain.\nMy friends asked if I was okay, but I could barely say a word.";
        const string frenchLyrics = "[Intro - Synth Glockenspiel Melody]\n[Verse 1]\nSous le sapin, elle brille la nuit. Des étoiles dansent comme un feu d'artifice. Les enfants chantent sous les étoiles.";
        server.MapPost("/v1/create_sample", async (HttpRequest request, JsonElement body) =>
        {
            Require(request.Headers.Authorization == "Bearer " + key, "Lyric drafting should use local authentication.");
            var query = body.GetProperty("query").GetString() ?? "";
            Require(query.Contains("Early 2000s rap about tears", StringComparison.Ordinal) &&
                body.GetProperty("vocal_language").GetString() == "en", "The lyric draft should use the song brief and vocal language.");
            await Task.Delay(850, request.HttpContext.RequestAborted);
            var wrongLanguage = Interlocked.Increment(ref drafts) == 1 || query.Contains("force mismatch", StringComparison.Ordinal);
            return Results.Json(new { code = 200, data = new
            {
                caption = "A conflicting caption", lyrics = wrongLanguage ? frenchLyrics : englishLyrics, vocal_language = "en"
            } });
        });
        server.MapPost("/release_task", (HttpRequest request, JsonElement body) =>
        {
            Require(request.Headers.Authorization == "Bearer " + key, "The music request should use configured local authentication.");
            var submission = Interlocked.Increment(ref submissions);
            Require(body.GetProperty("audio_format").GetString() == "wav" && body.GetProperty("audio_duration").GetInt32() == 12,
                "The submission must preserve the requested format and duration.");
            Require(!body.TryGetProperty("sample_query", out _) && !body.GetProperty("use_cot_caption").GetBoolean() &&
                !body.GetProperty("use_cot_language").GetBoolean(), "The server should use the supplied caption and language.");
            if (submission == 1)
                Require(body.GetProperty("lyrics").GetString() == "[Instrumental]", "Instrumental mode must remain available.");
            else
                Require(body.GetProperty("prompt").GetString() == "Early 2000s rap about tears" &&
                    body.GetProperty("lyrics").GetString() == englishLyrics &&
                    body.GetProperty("vocal_language").GetString() == "en", "Auto lyrics must preserve the original description and selected language.");
            return Results.Json(new { code = 200, data = new { task_id = "test-task" } });
        });
        server.MapPost("/query_result", (JsonElement query) =>
        {
            Require(query.GetProperty("task_id_list")[0].GetString() == "test-task", "The status query should track the submitted task.");
            var code = Interlocked.Increment(ref polls) == 1 ? 0 : 1;
            var result = code == 0 ? "[{\"stage\":\"running\",\"progress\":0.58}]" :
                "[{\"file\":\"/v1/audio?path=fixture.wav\"}]";
            return Results.Json(new { code = 200, data = new[]
            {
                new { task_id = "test-task", status = code, result }
            } });
        });
        server.MapGet("/v1/audio", () => Results.File(Path.GetFullPath(wave), "audio/wav"));
        await server.StartAsync(token);
        try
        {
            var music = new AceStepMusic(new Uri(server.Urls.Single()), key);
            var reported = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var progress = new Progress<GenerationProgress>(update =>
            {
                if (update.Percentage == 58)
                    reported.TrySetResult(true);
            });
            var output = await music.GenerateAsync(new("Test arrangement", "", true, 12), Path.Combine(directory, "songs"), progress, token);
            Require(await reported.Task.WaitAsync(TimeSpan.FromSeconds(2), token),
                "ACE-Step's queued progress should be shown as a percentage.");
            Require(polls == 2 && File.ReadAllBytes(wave).SequenceEqual(File.ReadAllBytes(output)),
                "Arcanum must wait for completion and save the returned WAV exactly.");
            var vocalOutput = await music.GenerateAsync(new("Early 2000s rap about tears", "", false, 12),
                Path.Combine(directory, "songs"), null, token);
            Require(submissions == 2 && File.ReadAllBytes(wave).SequenceEqual(File.ReadAllBytes(vocalOutput)),
                "Auto lyrics should produce a second downloadable track.");
            Require(drafts == 2, "The French draft labelled English must be discarded and retried.");
            try
            {
                await music.DraftLyricsAsync("Early 2000s rap about tears, force mismatch", "en", token);
                throw new InvalidOperationException("A persistent language mismatch must not populate the lyrics box.");
            }
            catch (InvalidDataException error) when (error.Message.Contains("English", StringComparison.Ordinal)) { }
            try
            {
                await music.GenerateAsync(new("Early 2000s rap about tears", frenchLyrics, false, 12),
                    Path.Combine(directory, "songs"), null, token);
                throw new InvalidOperationException("French lyrics must not be sent as an English song.");
            }
            catch (InvalidDataException error) when (error.Message.Contains("English", StringComparison.Ordinal)) { }
            await CheckMusicControlsAsync(new Uri(server.Urls.Single()), key, directory, wave, token);
            Require(submissions == 4, "Generate and Retry song should each submit one song.");
        }
        finally { await server.StopAsync(token); }
    }

    private static async Task CheckMusicControlsAsync(Uri endpoint, string key, string directory, string wave, CancellationToken token)
    {
        var saved = Directory.CreateDirectory(Path.Combine(directory, "music-controls")).FullName;
        File.Copy(wave, Path.Combine(saved, "Song-existing.wav"));
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var app = new App(startDesktop: false) { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            app.InitializeComponent();
            Exception? failure = null;
            app.Dispatcher.BeginInvoke(new Action(async () =>
            {
                var view = new MusicMediaView(saved);
                var window = new Window { Content = view, Width = 430, Height = 720, ShowInTaskbar = false,
                    ShowActivated = false, Opacity = 0 };
                T Find<T>(string name) where T : class => (T)view.FindName(name);
                void Click(string name)
                {
                    var button = Find<Button>(name);
                    Require(button.IsEnabled, $"{name} should be clickable.");
                    button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));
                }

                async Task WaitForAsync(Func<bool> ready, string message)
                {
                    var timeout = DateTime.UtcNow.AddSeconds(12);
                    while (!ready() && DateTime.UtcNow < timeout)
                        await Task.Delay(25, token);
                    Require(ready(), message);
                }

                try
                {
                    window.Show();
                    var stop = Find<Button>("StopMusic");
                    var prompt = Find<TextBox>("MusicPrompt");
                    var lyrics = Find<TextBox>("MusicLyrics");
                    var status = Find<TextBlock>("MusicStatus");
                    Require(stop.Visibility == Visibility.Collapsed, "Stop waiting should start hidden.");
                    Require(Find<WrapPanel>("MusicResult").Visibility == Visibility.Visible &&
                        Find<Button>("OpenMusicFolder").IsEnabled && Find<Button>("DeleteMusic").IsEnabled,
                        "Existing WAVs should expose the folder and delete controls after reopening Music.");
                    var existingSong = Path.Combine(saved, "Song-existing.wav");
                    var inspectedDeleteDialog = false;
                    _ = view.Dispatcher.BeginInvoke(new Action(() =>
                    {
                        var confirmation = app.Windows.OfType<DeleteConfirmationDialog>().Single();
                        var cancel = (Button)confirmation.FindName("CancelButton");
                        var delete = (Button)confirmation.FindName("DeleteButton");
                        var message = (EmojiLabel)confirmation.FindName("ConfirmationMessage");
                        inspectedDeleteDialog = confirmation.Owner == window &&
                            confirmation.Title == "Delete song" && Equals(delete.Content, "Delete song") &&
                            cancel.IsDefault && cancel.IsCancel && !delete.IsDefault &&
                            message.ContentText.Contains("Recycle Bin", StringComparison.Ordinal) &&
                            message.ContentText.Contains("Song-existing.wav", StringComparison.Ordinal);
                        cancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, cancel));
                    }), DispatcherPriority.Background);
                    Click("DeleteMusic");
                    Require(inspectedDeleteDialog && File.Exists(existingSong),
                        "Delete song should use the themed confirmation and preserve the WAV on Cancel.");
                    Find<TextBox>("MusicEndpoint").Text = endpoint.AbsoluteUri;
                    Find<PasswordBox>("MusicKey").Password = key;
                    Find<TextBox>("MusicLength").Text = "12";
                    prompt.Text = "old description";
                    lyrics.Text = "old lyrics";
                    Click("ClearMusicPrompt");
                    Require(prompt.Text.Length == 0 && lyrics.Text == "old lyrics", "Clear description should only clear its field.");
                    Click("ClearMusicLyrics");
                    Require(lyrics.Text.Length == 0, "Clear lyrics should empty the lyrics field.");
                    prompt.Text = "Early 2000s rap about tears";

                    Click("GenerateMusic");
                    Require(stop.Visibility == Visibility.Visible && stop.IsEnabled, "An active draft should show Stop waiting.");
                    await WaitForAsync(() => Find<ProgressBar>("MusicJobProgress").Value > 0 ||
                        stop.Visibility == Visibility.Collapsed, "Drafting should show running progress.");
                    Require(status.Text.Contains('~'), "Draft progress should be identified as an estimate.");
                    await WaitForAsync(() => stop.Visibility == Visibility.Collapsed, "Drafting did not finish.");
                    Require(lyrics.Text.Contains("I wiped the tears", StringComparison.Ordinal), status.Text);
                    Click("RetryLyrics");
                    await WaitForAsync(() => stop.Visibility == Visibility.Collapsed, "Retry lyrics did not finish.");
                    Require(lyrics.Text.Contains("I wiped the tears", StringComparison.Ordinal), status.Text);

                    Click("GenerateMusic");
                    await WaitForAsync(() => stop.Visibility == Visibility.Collapsed, "Song generation did not finish.");
                    Require(status.Text.StartsWith("Song saved", StringComparison.Ordinal), status.Text);
                    Click("ClearMusicLyrics");
                    Click("RetrySong");
                    await WaitForAsync(() => stop.Visibility == Visibility.Collapsed, "Retry song did not finish.");
                    Require(status.Text.StartsWith("Song saved", StringComparison.Ordinal) &&
                        Directory.GetFiles(saved, "Song-*.wav").Length == 3, status.Text);
                }
                catch (Exception error) { failure = error; }
                finally
                {
                    await view.StopAsync();
                    window.Close();
                    app.Dispatcher.BeginInvokeShutdown(DispatcherPriority.ApplicationIdle);
                }
            }));
            try { Dispatcher.Run(); }
            catch (Exception error) { failure ??= error; }
            if (failure is null)
                completed.TrySetResult();
            else
                completed.TrySetException(failure);
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(40), token);
        Console.WriteLine("Music controls passed field clearing, draft progress, retries, and saved WAV visibility.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}

