using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using Arcanum.Core;
using Arcanum.LocalServices;
using Microsoft.Win32;

namespace Arcanum.Desktop;

public partial class MainWindow
{
    internal const string ChatImageModelName = ChatMessage.GeneratedImageModel;
    private Dictionary<ChatWorkspace, string> chatImagePackFolders = new();
    private bool chatImageRunning;
    private Dictionary<Guid, string>? inlineResults;
    private string ChatImageSettingsPath => Path.Combine(DataDirectory, "chat-image-settings.json");
    private string ChatImageAssets => ChatImageAssetsFor(chatWorkspace);
    private string ChatImageAssetsFor(ChatWorkspace workspace) =>
        chatImagePackFolders.GetValueOrDefault(workspace) ?? Path.Combine(runtimeRoot, "chat-image");
    private string ChatImageWorker => Path.Combine(runtimeRoot, "diffusion", "sd-cli.exe");

    private LocalMediaGenerator ChatImageGenerator() =>
        new(Path.Combine(DataDirectory, "chat-images"), _ => Task.FromResult<IDisposable>(OwnedChatRuntime.Instance));

    private static ZImageTurboRecipe ChatImageRecipe(string folder) => new(
        Path.Combine(folder, "z_image_turbo-Q4_K.gguf"),
        Path.Combine(folder, "Qwen3-4B-Instruct-2507-Q4_K_M.gguf"),
        Path.Combine(folder, "ae.safetensors"));

    private static bool ChatImageWeightsMatch(ZImageTurboRecipe recipe) =>
        ModelLibrary.AssignmentError(recipe.Transformer, ModelAssignment.ZImageTransformer) is null &&
        ModelLibrary.AssignmentError(recipe.TextEncoder, ModelAssignment.ZImageEncoder) is null &&
        ModelLibrary.AssignmentError(recipe.Vae, ModelAssignment.ZImageVae) is null;

    private static bool IsLocalImagePack(string folder) =>
        Path.IsPathFullyQualified(folder) && Path.GetPathRoot(folder) is { Length: 3 };

    private void LoadChatImageSettings()
    {
        modelLibraryView.ConfigureChatImagePacks(SaveChatImageFolder);
        try
        {
            if (File.Exists(ChatImageSettingsPath))
            {
                using var settings = JsonDocument.Parse(File.ReadAllText(ChatImageSettingsPath));
                var root = settings.RootElement;
                if (root.ValueKind == JsonValueKind.String && root.GetString() is { } legacy && IsLocalImagePack(legacy))
                {
                    foreach (var workspace in Enum.GetValues<ChatWorkspace>())
                        chatImagePackFolders[workspace] = legacy;
                }
                else if (root.ValueKind == JsonValueKind.Object)
                {
                    foreach (var workspace in Enum.GetValues<ChatWorkspace>())
                    {
                        if (root.TryGetProperty(workspace.ToString(), out var value) &&
                            value.ValueKind == JsonValueKind.String && value.GetString() is { } folder && IsLocalImagePack(folder))
                            chatImagePackFolders[workspace] = folder;
                    }
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            System.Diagnostics.Trace.TraceWarning("Arcanum could not read chat image settings ({0}).", error.GetType().Name);
        }

        foreach (var workspace in Enum.GetValues<ChatWorkspace>())
            RefreshChatImageSettings(workspace);
    }

    private void OpenChatImageSettings()
    {
        RefreshChatImageSettings(chatWorkspace);
        ShowPage(ModelLibraryPanel);
        if (ModelLibraryPanel.IsVisible)
            modelLibraryView.ShowImagePack(chatWorkspace);
    }

    private void SaveChatImageFolder(ChatWorkspace workspace, string? folder)
    {
        var view = modelLibraryView.ImagePackView(workspace);
        if (folder is not null && (!IsLocalImagePack(folder) || !ChatImageWeightsMatch(ChatImageRecipe(folder))))
        {
            view.SetStatus("Choose a folder containing the Z-Image-Turbo transformer, Qwen encoder and VAE files.");
            return;
        }

        var updated = new Dictionary<ChatWorkspace, string>(chatImagePackFolders);
        if (folder is null)
            updated.Remove(workspace);
        else
            updated[workspace] = folder;

        var pending = ChatImageSettingsPath + ".tmp";
        try
        {
            File.WriteAllText(pending, JsonSerializer.Serialize(updated));
            File.Move(pending, ChatImageSettingsPath, overwrite: true);
            chatImagePackFolders = updated;
            RefreshChatImageSettings(workspace);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            view.SetStatus("Windows could not save the image pack selection.");
        }
    }

    private void RefreshChatImageSettings(ChatWorkspace workspace)
    {
        var folder = ChatImageAssetsFor(workspace);
        var status = !File.Exists(ChatImageWorker)
            ? "The Vulkan image worker is missing from this Arcanum build."
            : ChatImageWeightsMatch(ChatImageRecipe(folder))
                ? null
                : "The folder needs z_image_turbo-Q4_K.gguf, Qwen3-4B-Instruct-2507-Q4_K_M.gguf and ae.safetensors.";
        modelLibraryView.ImagePackView(workspace).SetPack(folder, chatImagePackFolders.ContainsKey(workspace), status);
    }

    private string? ReadChatImageRequest(string prompt, IEnumerable<ChatMessage>? earlier = null)
    {
        var direct = ChatImagePrompt.Read(prompt);
        var named = ChatImagePrompt.ReadNamedColorVariation(prompt);
        if (direct is not null && named is null)
            return direct;
        var changes = named?.Changes ?? ChatImagePrompt.ReadVariation(prompt);
        if (changes is null)
            return null;
        earlier ??= selected is { } chat ? store.ReadMessages(chat.Id) : [];

        string? original = null;
        string? latest = null;
        string? request = null;
        foreach (var message in earlier)
        {
            if (message.Role == ChatRole.User)
                request = message.Text;
            else if (message.Model == ChatImageModelName && message.Status == ReplyStatus.Completed && request is not null)
            {
                if (ChatImagePrompt.Read(request) is { Length: > 0 } description)
                {
                    if (named is null || ChatImagePrompt.DescribesSubject(description, named.Value.Subject))
                        original = latest = description;
                }
                else if (original is not null)
                {
                    var previousNamed = ChatImagePrompt.ReadNamedColorVariation(request);
                    var previousChanges = previousNamed is { } reference
                        ? ChatImagePrompt.DescribesSubject(original, reference.Subject) ? reference.Changes : null
                        : ChatImagePrompt.ReadVariation(request);
                    if (previousChanges is { Length: > 0 })
                        latest = ChatImagePrompt.ApplyVariation(original, previousChanges);
                }
            }
        }

        if (original is null)
            return direct;
        return changes.Length == 0 ? latest : ChatImagePrompt.ApplyVariation(original, changes);
    }

    private async Task<bool> SendChatImageAsync(string prompt, string description, Action? queued = null)
    {
        if (!ResolveChatImageRequest(description, out var recipe) || !FlushDraft())
            return false;

        var fromNewChat = selected is null;
        await ExecuteAsync(async token =>
        {
            token.ThrowIfCancellationRequested();
            if (selected is null)
            {
                selected = store.CreateConversation(projectFilter?.Id, chatWorkspace);
                RememberNewChatFolder(selected.Id);
            }

            var reply = store.BeginTurn(selected.Id, prompt, ChatImageModelName, clearNewDraft: fromNewChat,
                draftProjectId: projectFilter?.Id, preserveDraft: queued is not null);
            if (queued is not null)
                queued();
            else if (string.Equals(Composer.Text, prompt, StringComparison.Ordinal))
                LoadDraft("");
            else
            {
                draftDirty = true;
                FlushDraft();
            }
            await GenerateChatImageReplyAsync(reply, recipe, description, token);
        }, allowFollowUps: true);
        return true;
    }

    private bool ResolveChatImageRequest(string description, out ZImageTurboRecipe recipe)
    {
        recipe = ChatImageRecipe(ChatImageAssets);
        if (description.Length is 0 or > 2000)
        {
            ChatStatus.Text = description.Length == 0 ? "Describe the image after /image." : "Use up to 2,000 characters for the image description.";
            return false;
        }

        if (File.Exists(ChatImageWorker) && ChatImageWeightsMatch(recipe))
            return true;

        OpenChatImageSettings();
        return false;
    }

    private async Task GenerateChatImageReplyAsync(ChatMessage reply, ZImageTurboRecipe recipe, string description,
        CancellationToken token)
    {
        var restoreModel = ModelReady ? modelPath : null;
        RenderTranscript(store.ReadMessages(reply.ConversationId));
        ChatStatus.Text = "Generating image…";
        chatImageRunning = true;
        try
        {
            // ExecuteAsync holds the shared runtime for this entire turn.
            await ReleaseWorkerAsync();
            if (modelPath is not null)
                ModelStatus.Text = "Model unloaded";
            RefreshControls();

            var request = new MediaGenerationRequest(MediaGenerationMode.TextToImage, description,
                new MediaGenerationPack(Worker: ChatImageWorker),
                Scope: new MediaGenerationScope(reply.ConversationId, reply.Id), ZImageTurbo: recipe);
            var progress = new Progress<GenerationProgress>(update =>
            {
                if (!chatImageRunning || token.IsCancellationRequested)
                    return;
                ChatStatus.Text = update.ToString();
                ComposerJobProgress.IsIndeterminate = update.Percentage is null;
                ComposerJobProgress.Value = update.Percentage ?? 0;
            });
            var result = await ChatImageGenerator().GenerateAsync(request, token, progress);
            ChatImageResults()[reply.Id] = result.Path;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            store.SaveReply(reply with { Status = ReplyStatus.Stopped, Text = "Image generation stopped." });
            throw;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
            or ArgumentException or TimeoutException or System.ComponentModel.Win32Exception)
        {
            store.SaveReply(reply with { Status = ReplyStatus.Failed, Text = "Image generation failed." });
            throw;
        }
        finally
        {
            chatImageRunning = false;
        }

        store.SaveReply(reply with { Status = ReplyStatus.Completed, Text = "Generated image." });
        NotifyModelReply();
        RenderTranscript(store.ReadMessages(reply.ConversationId));

        if (restoreModel is null || closing || token.IsCancellationRequested)
            return;
        ChatStatus.Text = "Image generated · 100%. Restoring chat model…";
        ComposerJobProgress.IsIndeterminate = true;
        try { await EnsureWorkerAsync(restoreModel, token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            ShowModelLoadCancelled();
            throw;
        }
        catch (Exception error)
        {
            ShowModelLoadError(error);
        }
    }

    private Dictionary<Guid, string> ChatImageResults()
    {
        if (inlineResults is not null)
            return inlineResults;
        try
        {
            return inlineResults = ChatImageGenerator().ReadHistory()
                .Where(result => result.Scope.MessageId is not null)
                .DistinctBy(result => result.Scope.MessageId)
                .ToDictionary(result => result.Scope.MessageId!.Value, result => result.Path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning("Arcanum could not read chat image history ({0}).", error.GetType().Name);
            return inlineResults = [];
        }
    }

    private void DeleteChatImages(Guid conversationId)
    {
        try
        {
            foreach (var result in ChatImageGenerator().ReadHistory().Where(result => result.Scope.ConversationId == conversationId))
            {
                var job = Path.GetDirectoryName(result.Path)!;
                File.Delete(result.Path);
                File.Delete(Path.Combine(job, "result.json"));
                if (!Directory.EnumerateFileSystemEntries(job).Any())
                    Directory.Delete(job);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning("Arcanum could not remove a chat image ({0}).", error.GetType().Name);
        }
        inlineResults = null;
    }

    private void RefreshInlineImage(TranscriptItem item)
    {
        if (!item.IsChatImage || item.Status != ReplyStatus.Completed || item.InlineImage is not null ||
            !ChatImageResults().TryGetValue(item.Id, out var path))
            return;
        try
        {
            using var stream = File.OpenRead(path);
            var image = new BitmapImage();
            image.BeginInit();
            image.StreamSource = stream;
            image.DecodePixelWidth = 540;
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.EndInit();
            image.Freeze();
            item.InlineImage = image;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException or FormatException)
        {
            System.Diagnostics.Trace.TraceWarning("Arcanum could not open a saved image ({0}).", error.GetType().Name);
        }
    }

    private void SaveInlineImage_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: TranscriptItem { IsChatImage: true } item } ||
            !ChatImageResults().TryGetValue(item.Id, out var path))
            return;
        var picker = new SaveFileDialog { FileName = "Arcanum-image.png", Filter = "PNG image|*.png", OverwritePrompt = true };
        if (picker.ShowDialog(this) != true)
            return;
        try { File.Copy(path, picker.FileName, overwrite: true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ChatStatus.Text = "Could not save the image.";
        }
    }

    private Task RetryChatImageAsync(Guid chatId, Guid replyId)
    {
        var messages = store.ReadMessages(chatId, replyId);
        if (messages.LastOrDefault(message => message.Role == ChatRole.User) is not { } prompt)
            return Task.CompletedTask;
        var description = ReadChatImageRequest(prompt.Text, messages.TakeWhile(message => message.Id != prompt.Id));
        if (description is null || !ResolveChatImageRequest(description, out var recipe))
            return Task.CompletedTask;
        return ExecuteAsync(token => GenerateChatImageReplyAsync(store.BeginRetry(chatId, ChatImageModelName),
            recipe, description, token));
    }

    private Task? TryGenerateImageBranch(Guid chatId, Guid messageId, string edit)
    {
        var messages = store.ReadMessages(chatId, messageId);
        var prompt = messages.LastOrDefault(message => message.Role == ChatRole.User);
        if (prompt is null)
            return null;
        var description = ReadChatImageRequest(edit, messages.TakeWhile(message => message.Id != prompt.Id));
        if (description is null)
            return null;
        if (!ResolveChatImageRequest(description, out var recipe))
            return Task.CompletedTask;
        return ExecuteAsync(token => GenerateChatImageReplyAsync(store.BeginBranch(chatId, messageId, edit, ChatImageModelName),
            recipe, description, token));
    }

    private sealed class OwnedChatRuntime : IDisposable
    {
        public static OwnedChatRuntime Instance { get; } = new();
        public void Dispose() { }
    }
}
