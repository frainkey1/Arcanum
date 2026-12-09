using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Arcanum.Core;
using Arcanum.LocalServices;
using Microsoft.Win32;

namespace Arcanum.Desktop;

public partial class MainWindow
{
    private VoiceMediaView? voiceMedia;
    private VisionMediaView? visionMedia;
    private GenerateMediaView? generateMedia;
    private SubtitleMediaView? subtitleMedia;
    private ConvertMediaView? convertMedia;
    private GgufMediaView? ggufMedia;
    private OfficeMediaView? officeMedia;
    private AssetMediaView? assetMedia;
    private MusicMediaView? musicMedia;
    private TabControl? mediaInspector;
    private WorkspaceTab? mediaTab;
    private bool mediaRuntimeReserved;

    private bool LocalRuntimeBusy => mediaRuntimeReserved || BenchmarkRunning || runtimeUpdateApplying;

    private void InitializeMedia()
    {
        if (mediaInspector is not null)
            return;

        var speech = GetVoiceMedia();
        visionMedia = new VisionMediaView(DataDirectory, GetVisionRuntimeAsync, ReserveMediaRuntimeAsync,
            speech.TranscribeMediaAsync, () => CurrentModelDefaults);
        visionMedia.CaptureAllowed = projectPermissions.IsEnabled;
        visionMedia.AnalysisCompleted += AppendMediaDraft;
        visionMedia.PackSelectionChanged += RefreshWorkspaceModels;
        RefreshWorkspaceModels();
        var generationView = GetGenerationView();
        DeviceSettingsHost.Children.Add(speech.DeviceSettings);
        DeviceSettingsHost.Children.Add(visionMedia.CreateDeviceSettings());

        mediaInspector = new TabControl
        {
            Margin = new Thickness(6, 2, 6, 6),
            ItemContainerStyle = (Style)FindResource("MediaInspectorTab")
        };
        mediaInspector.SetResourceReference(BackgroundProperty, "Sidebar");
        mediaInspector.SetResourceReference(BorderBrushProperty, "Line");
        mediaInspector.Items.Add(new TabItem { Header = "Voice", Content = speech });
        mediaInspector.Items.Add(new TabItem { Header = "Vision", Content = visionMedia });
        mediaInspector.Items.Add(new TabItem { Header = "Generate", Content = generationView });
        if (researchStore is { } documents)
            mediaInspector.Items.Add(new TabItem
            {
                Header = "Writing",
                Content = new WritingView(Projects, documents, EffectiveProject, CreateWritingProject, WriteProjectDocumentAsync)
            });
        subtitleMedia = new SubtitleMediaView(CreateMediaFiles, TranscribeForSubtitlesAsync);
        convertMedia = new ConvertMediaView(CreateMediaFiles);
        mediaInspector.Items.Add(new TabItem { Header = "Subtitles", Content = subtitleMedia });
        mediaInspector.Items.Add(new TabItem { Header = "Convert", Content = convertMedia });
        ggufMedia = new GgufMediaView(Path.Combine(runtimeRoot, "cpu", "llama-quantize.exe"), ReserveMediaRuntimeAsync);
        mediaInspector.Items.Add(new TabItem { Header = "GGUF", Content = ggufMedia });
        officeMedia = new OfficeMediaView(GenerateOfficeDraftAsync);
        mediaInspector.Items.Add(new TabItem { Header = "Office", Content = officeMedia });
        assetMedia = new AssetMediaView(Generate2DAssetAsync, GenerateBlockoutAsync);
        musicMedia = new MusicMediaView(Path.Combine(DataDirectory, "music"));
        mediaInspector.Items.Add(new TabItem { Header = "Assets", Content = assetMedia });
        mediaInspector.Items.Add(new TabItem { Header = "Music", Content = musicMedia });
    }

    private GenerateMediaView GetGenerationView() => generateMedia ??= new GenerateMediaView(DataDirectory, ReserveMediaRuntimeAsync)
    {
        CaptureScope = () => selected is { } conversation
            ? new MediaGenerationScope(conversation.Id, store.ReadMessages(conversation.Id).LastOrDefault()?.Id)
            : default,
        ResultCompleted = (_, _) => RefreshGeneratedMediaLinks()
    };

    private void RefreshGeneratedMediaLinks()
    {
        if (transcript.Count == 0 || generateMedia is null && !Directory.Exists(Path.Combine(DataDirectory, "media-results")))
            return;
        var view = GetGenerationView();
        foreach (var item in transcript)
            item.HasGeneratedMedia = view.HasResultFor(item.Id);
    }

    private void OpenGeneratedMedia_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: TranscriptItem item })
        {
            ShowMediaInspector(2);
            generateMedia!.ShowResultFor(item.Id);
        }
    }

    private void DevicesSettings_Click(object sender, RoutedEventArgs e)
    {
        InitializeMedia();
        ShowPage(DevicesSettingsView);
    }

    private void OpenComposerMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { ContextMenu: { } menu } button)
            return;
        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.Top;
        menu.IsOpen = true;
    }

    private void VoiceMedia_Click(object sender, RoutedEventArgs e) => ShowMediaInspector(0);
    private void VisionMedia_Click(object sender, RoutedEventArgs e) => ShowMediaInspector(1);
    private void GenerateMedia_Click(object sender, RoutedEventArgs e) => ShowMediaInspector(2);

    private void SubtitleMedia_Click(object sender, RoutedEventArgs e) => ShowMediaInspector("Subtitles");

    private void ConvertMedia_Click(object sender, RoutedEventArgs e) => ShowMediaInspector("Convert");
    private void GgufMedia_Click(object sender, RoutedEventArgs e) => ShowMediaInspector("GGUF");

    private LocalMediaFiles CreateMediaFiles() => new(visionMedia?.DecoderPath() ??
        throw new InvalidOperationException("Choose a local FFmpeg build with FFprobe in Settings → Devices."));

    private async Task<string> TranscribeForSubtitlesAsync(string path, CancellationToken token, IProgress<GenerationProgress> progress)
    {
        using var reservation = await ReserveMediaRuntimeAsync(token, keepChatModel: true);
        return await voiceMedia!.TranscribeSubRipAsync(path, token, progress);
    }

    private void ShowMediaInspector(string name)
    {
        InitializeMedia();
        var tab = mediaInspector!.Items.OfType<TabItem>().Single(item => Equals(item.Header, name));
        ShowMediaInspector(mediaInspector.Items.IndexOf(tab));
    }

    private void ShowMediaInspector(int tabIndex)
    {
        InitializeMedia();
        if (voiceMedia!.ComposerMode is not null)
            voiceMedia.StopCurrentActivity();
        if (mediaTab is null || !WorkspaceTabs.Items.Contains(mediaTab.Item))
            mediaTab = AddWorkspaceTab("Media", mediaInspector!);
        mediaInspector!.SelectedIndex = tabIndex;
        SelectWorkspaceTab(mediaTab);
    }

    private void SpeakReply_Click(object sender, RoutedEventArgs e)
    {
        if (!IsTemporaryChat && sender is Button { DataContext: TranscriptItem item } && item.HasText)
        {
            ShowMediaInspector(0);
            voiceMedia!.PlayReply(item.Text, chatWorkspace);
        }
    }

    private async void BrowseChatFiles_Click(object sender, RoutedEventArgs e) => await BrowseChatFilesAsync();

    private async void BrowseMediaFiles_Click(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog
        {
            Title = "Select a media file",
            Filter = "Media files|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.wav;*.mp3;*.flac;*.ogg;*.mp4;*.mov;*.m4v;*.webm;*.mkv;*.avi"
        };
        if (picker.ShowDialog(this) == true)
        {
            if (GetChatFileKind(picker.FileName) is ChatFileKind.Audio or ChatFileKind.Image or ChatFileKind.Video)
                await ReviewChatFileAsync(picker.FileName);
            else
                ChatStatus.Text = "Choose a supported image, audio, or video file.";
        }
    }

    private async void BrowseChatFolder_Click(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFolderDialog { Title = "Select a folder" };
        if (picker.ShowDialog(this) == true)
            await BrowseChatFilesAsync(picker.FolderName);
    }

    private async Task BrowseChatFilesAsync(string? folder = null)
    {
        var picker = new OpenFileDialog
        {
            Title = "Select a file",
            Filter = "All files (*.*)|*.*",
            InitialDirectory = folder ?? string.Empty
        };
        if (picker.ShowDialog(this) == true)
            await ReviewChatFileAsync(picker.FileName);
    }

    private void ComposerFile_DragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop))
            return;
        e.Effects = DroppedMediaPath(e) is null ? DragDropEffects.None : DragDropEffects.Copy;
        e.Handled = true;
    }

    private async void ComposerFile_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop))
            return;
        e.Handled = true;
        if (DroppedMediaPath(e) is not { } path)
        {
            ChatStatus.Text = "Drop one supported local file to review it.";
            return;
        }

        await ReviewChatFileAsync(path);
    }

    private enum ChatFileKind { Text, Audio, Image, Video, Unsupported }

    private static ChatFileKind GetChatFileKind(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".txt" or ".md" or ".csv" or ".json" or ".log" or ".xml" => ChatFileKind.Text,
        ".wav" or ".mp3" or ".flac" or ".ogg" => ChatFileKind.Audio,
        ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif" => ChatFileKind.Image,
        ".mp4" or ".mov" or ".m4v" or ".webm" or ".mkv" or ".avi" => ChatFileKind.Video,
        _ => ChatFileKind.Unsupported
    };

    internal async Task ReviewChatFileAsync(string path)
    {
        if (temporaryChat is { } session)
        {
            if (cancellation is not null || LocalRuntimeBusy)
                return;
            if (GetChatFileKind(path) is not (ChatFileKind.Text or ChatFileKind.Image or ChatFileKind.Video))
            {
                ChatStatus.Text = "Choose a text file, image, or video for this temporary chat.";
                return;
            }
            session.Attachment = path;
            RefreshControls();
            Composer.Focus();
            return;
        }
        switch (GetChatFileKind(path))
        {
            case ChatFileKind.Text:
                PreviewDraftFile(path);
                break;
            case ChatFileKind.Audio:
                ShowMediaInspector(0);
                await voiceMedia!.OpenAudioAsync(path);
                break;
            case ChatFileKind.Image when chatWorkspace != ChatWorkspace.Chat:
                AttachComposerVideo(path);
                break;
            case ChatFileKind.Image:
                ShowMediaInspector(1);
                await visionMedia!.PreviewImageAsync(path);
                break;
            case ChatFileKind.Video:
                AttachComposerVideo(path);
                break;
            default:
                ChatStatus.Text = "Choose a supported text, image, audio, or video file.";
                break;
        }
    }

    private static string? DroppedMediaPath(DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] { Length: 1 } paths ||
            !Path.IsPathFullyQualified(paths[0]) || Path.GetPathRoot(paths[0]) is not { Length: 3 })
            return null;

        return GetChatFileKind(paths[0]) == ChatFileKind.Unsupported ? null : paths[0];
    }

    private void PreviewDraftFile(string path)
    {
        try { OpenFileTab(path, null, forChat: true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or FormatException or NotSupportedException)
        {
            ChatStatus.Text = $"File preview failed. {error.Message}";
        }
    }

    private void AppendMediaDraft(string text)
    {
        if (closing || string.IsNullOrWhiteSpace(text))
            return;
        var insertion = string.IsNullOrWhiteSpace(Composer.Text) ? text.Trim() : "\n\n" + text.Trim();
        Composer.AppendText(insertion);
        Composer.CaretIndex = Composer.Text.Length;
        Composer.Focus();
    }

    private async Task<string?> SendVoiceTurnAsync(string prompt, CancellationToken token)
    {
        if (closing || cancellation is not null || LocalRuntimeBusy || runtimeMaintenanceOpen)
            throw new InvalidOperationException("Wait for the current local job before sending a voice turn.");
        if (EffectiveChatModelPath is not { } path || !File.Exists(path))
            throw new InvalidOperationException("Choose a local chat model in the composer before sending a voice turn.");
        if (!FlushDraft())
            throw new InvalidOperationException("The current draft could not be saved.");

        var fromNewChat = selected is null;
        ChatMessage? reply = null;
        await ExecuteAsync(async current =>
        {
            var engine = await EnsureWorkerAsync(path, current);
            if (selected is null)
            {
                selected = store.CreateConversation(projectFilter?.Id, chatWorkspace);
                RememberNewChatFolder(selected.Id);
                draftDirty = Composer.Text.Length != 0;
                if (!FlushDraft())
                    throw new InvalidOperationException("The draft could not be moved to the new chat.");
            }

            var id = selected.Id;
            var pending = chat.SendAsync(id, prompt, engine, RenderReply, current, EffectiveSystemPrompt(engine.ModelPath),
                OmittedContext(), clearNewDraft: fromNewChat, draftProjectId: projectFilter?.Id, preserveDraft: true);
            RenderTranscript(store.ReadMessages(id));
            reply = await pending;
            await LearnFromChatAsync(engine, reply, prompt, current);
        }, cancellationToken: token);
        token.ThrowIfCancellationRequested();
        if (reply?.Status is ReplyStatus.Completed or ReplyStatus.Limited)
            return reply.Text;
        if (reply?.Status == ReplyStatus.Stopped)
            return null;
        throw new InvalidOperationException(replyError ?? "The voice turn did not produce a reply.");
    }

    private async Task<(string RuntimeRoot, ComputeBackend Backend, string? VulkanDevice)> GetVisionRuntimeAsync(
        CancellationToken token)
    {
        var backend = selectedBackend;
        if (backend == ComputeBackend.Vulkan && autoBackend &&
            await RefreshHardwareAsync().WaitAsync(token) is { Length: 0 })
            backend = ComputeBackend.Cpu;
        var root = await runtimePacks.ResolveRuntimeRootAsync(backend, token);
        return (root, backend, backend == ComputeBackend.Vulkan ? ActiveVulkanDevice : null);
    }

    private Task<IDisposable> ReserveMediaRuntimeAsync(CancellationToken token) => ReserveMediaRuntimeAsync(token, keepChatModel: false);

    private async Task<IDisposable> ReserveMediaRuntimeAsync(CancellationToken token, bool keepChatModel)
    {
        if (!Dispatcher.CheckAccess())
        {
            var dispatch = Dispatcher.InvokeAsync(() => ReserveMediaRuntimeAsync(token, keepChatModel),
                System.Windows.Threading.DispatcherPriority.Normal, token);
            return await dispatch.Task.Unwrap().ConfigureAwait(false);
        }

        token.ThrowIfCancellationRequested();
        if (closing || cancellation is not null || LocalRuntimeBusy || runtimeMaintenanceOpen)
            throw new InvalidOperationException("Wait for the current local job before starting another.");

        var reservation = new MediaRuntimeReservation(this);
        mediaRuntimeReserved = true;
        try
        {
            ChatStatus.Text = "Local media job running…";
            RefreshControls();
            if (!keepChatModel)
            {
                await ReleaseWorkerAsync();
                if (modelPath is not null)
                    ModelStatus.Text = "Model unloaded";
                modelLibraryView.ModelReadyDot.Visibility = Visibility.Collapsed;
            }
            token.ThrowIfCancellationRequested();
            return reservation;
        }
        catch
        {
            reservation.Dispose();
            throw;
        }
    }

    private void ReleaseMediaRuntime()
    {
        mediaRuntimeReserved = false;
        ChatStatus.Text = "";
        if (!closing)
        {
            RefreshControls();
            if (selected is { } conversation && pendingFollowUps.Any(item => item.ConversationId == conversation.Id))
                _ = Dispatcher.BeginInvoke(new Action(() => _ = RunQueuedFollowUpsAsync(conversation.Id)));
        }
    }

    private bool CancelMediaActivity()
    {
        var voiceStopped = voiceMedia?.StopCurrentActivity() == true;
        var visionStopped = visionMedia?.CancelCurrentAnalysis() == true;
        var generationStopped = generateMedia?.CancelCurrentGeneration() == true;
        var subtitleStopped = subtitleMedia?.CancelJob() == true;
        var conversionStopped = convertMedia?.CancelJob() == true;
        var ggufStopped = ggufMedia?.CancelJob() == true;
        return voiceStopped || visionStopped || generationStopped || subtitleStopped || conversionStopped || ggufStopped;
    }

    private Task StopMediaAsync() => Task.WhenAll(
        voiceMedia?.StopAsync() ?? Task.CompletedTask,
        visionMedia?.StopAsync() ?? Task.CompletedTask,
        generateMedia?.StopAsync() ?? Task.CompletedTask,
        subtitleMedia?.StopAsync() ?? Task.CompletedTask,
        convertMedia?.StopAsync() ?? Task.CompletedTask,
        ggufMedia?.StopAsync() ?? Task.CompletedTask,
        officeMedia?.StopAsync() ?? Task.CompletedTask,
        assetMedia?.StopAsync() ?? Task.CompletedTask,
        musicMedia?.StopAsync() ?? Task.CompletedTask);

    private sealed class MediaRuntimeReservation(MainWindow owner) : IDisposable
    {
        private int released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref released, 1) != 0)
                return;
            if (owner.Dispatcher.CheckAccess())
                owner.ReleaseMediaRuntime();
            else
                owner.Dispatcher.Invoke(owner.ReleaseMediaRuntime);
        }
    }
}
