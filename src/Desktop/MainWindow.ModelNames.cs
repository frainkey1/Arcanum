using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using Arcanum.LocalServices;

namespace Arcanum.Desktop;

public partial class MainWindow
{
    private static readonly JavaScriptEncoder NicknameEncoder = JavaScriptEncoder.Create(UnicodeRanges.All);
    private readonly Dictionary<string, string> chatModelNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> chatNamesByModelKey = new(StringComparer.Ordinal);

    private void IndexChatModelNames()
    {
        chatNamesByModelKey.Clear();
        foreach (var (path, name) in chatModelNames)
            chatNamesByModelKey[LlamaWorker.KeyForModelPath(path)] = name;
    }

    private string? ModelNameOverride(string path) => chatModelNames.GetValueOrDefault(path);

    private string ChatModelDisplayName(string path) =>
        ModelNameOverride(path) ?? Path.GetFileNameWithoutExtension(path);

    private string? WithModelNickname(string? systemPrompt, string path)
    {
        if (ModelNameOverride(path) is not { } nickname)
            return systemPrompt;

        var quotedNickname = JsonEncodedText.Encode(nickname, NicknameEncoder);
        var guidance = $"The user gave you the nickname \"{quotedNickname}\" in Arcanum. Respond to that nickname. If asked what the user calls you, acknowledge it as your nickname.";
        return string.IsNullOrWhiteSpace(systemPrompt) ? guidance : $"{systemPrompt}\n\n{guidance}";
    }

    private string? SaveChatModelName(LocalModelFile model, string name)
    {
        var reset = name.Length == 0 || string.Equals(model.Name, name, StringComparison.Ordinal);
        if (!reset && ModelNickname.ValidationError(name) is { } error)
            return error;

        var path = Path.GetFullPath(model.Path);
        var previous = ModelNameOverride(path);
        if (reset)
            chatModelNames.Remove(path);
        else
            chatModelNames[path] = name;

        if (!SavePreferences())
        {
            if (previous is null)
                chatModelNames.Remove(path);
            else
                chatModelNames[path] = previous;
            return "Windows could not save the model name.";
        }

        IndexChatModelNames();
        RefreshChatModelLabel();
        RefreshWorkspaceModels();
        if (WorkerMatches(path))
            ModelStatus.Text = $"{ChatModelDisplayName(path)} · Ready";
        foreach (var item in transcript)
            UpdateReplyDisplayName(item);
        ScheduleContextUpdate();
        return null;
    }

    private void UpdateReplyDisplayName(TranscriptItem item)
    {
        if (item.IsUser || item.IsChatImage || chatModelNames.Count == 0 || item.OriginalModelName is not { } model)
        {
            item.ModelDisplayName = null;
            return;
        }
        if (item.ModelKey is { } key)
        {
            item.ModelDisplayName = chatNamesByModelKey.GetValueOrDefault(key);
            return;
        }

        // Older replies recorded the file name. Use an alias when that name identifies one known file.
        var candidates = modelPaths.Concat(chatModelNames.Keys)
            .Where(path => string.Equals(Path.GetFileName(path), model, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
        item.ModelDisplayName = candidates.Length == 1 ? ModelNameOverride(candidates[0]) : null;
    }
}
