using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Arcanum.Core;

public sealed record TransferMessage(
    Guid Id, Guid? ParentId, ChatRole Role, string Text, ReplyStatus Status, string? Model);
public sealed record TransferConversation(
    string Title, DateTimeOffset UpdatedAt, IReadOnlyList<TransferMessage> Messages, Guid? ActiveHead, ChatWorkspace Workspace = ChatWorkspace.Chat);
public sealed record TransferPreview(IReadOnlyList<TransferConversation> Conversations, IReadOnlyList<string> Notices);

public static class ConversationTransfer
{
    private const string BundleFormat = "localchat-conversations";
    private const int BundleVersion = 1;
    private const int MaximumBytes = 128 * 1024 * 1024;

    private static readonly JsonSerializerOptions BundleOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        Converters =
        {
            new JsonStringEnumConverter<ChatRole>(allowIntegerValues: false),
            new JsonStringEnumConverter<ReplyStatus>(allowIntegerValues: false),
            new JsonStringEnumConverter<ChatWorkspace>(allowIntegerValues: false)
        }
    };

    public static TransferPreview Read(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var length = file.Length;
        if (length > MaximumBytes)
            throw new InvalidDataException("The import file exceeds the 128 MB limit.");

        var bytes = new byte[(int)length];
        try
        {
            file.ReadExactly(bytes);
        }
        catch (EndOfStreamException error)
        {
            throw new InvalidDataException("The import file changed while it was being read.", error);
        }

        if (file.ReadByte() != -1)
            throw new InvalidDataException("The import file changed while it was being read.");

        try
        {
            var offset = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? Encoding.UTF8.Preamble.Length : 0;
            using var json = JsonDocument.Parse(bytes.AsMemory(offset), new JsonDocumentOptions
            {
                AllowDuplicateProperties = false
            });
            var root = json.RootElement;
            return Value(root, "format").ValueKind != JsonValueKind.Undefined ? ReadBundle(root) : ReadExternal(root);
        }
        // JsonDocument can defer Unicode validation until a string is accessed.
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            throw new InvalidDataException("The selected file contains invalid conversation JSON.", error);
        }
    }

    /// <summary>Writes the bundle to a destination selected and confirmed by the caller.</summary>
    public static void WriteBundle(string path, TransferConversation conversation)
    {
        ValidateConversation(conversation);
        WriteAtomically(path, file =>
        {
            JsonSerializer.Serialize(file, new Bundle(BundleFormat, BundleVersion, [conversation]), BundleOptions);
            if (file.Length > MaximumBytes)
                throw new InvalidDataException("The conversation exceeds the 128 MB bundle limit.");
        });
    }

    /// <summary>Writes the provided transcript to a destination selected and confirmed by the caller.</summary>
    public static void WriteMarkdown(string path, string title, IReadOnlyList<ChatMessage> messages)
    {
        WriteAtomically(path, file =>
        {
            using var writer = new StreamWriter(file, new UTF8Encoding(false), leaveOpen: true);
            writer.WriteLine("# " + MarkdownHeading(title));
            foreach (var message in messages)
            {
                writer.WriteLine();
                writer.WriteLine("## " + message.Role);
                writer.WriteLine();
                writer.WriteLine(message.Text);
            }
        });
    }

    private static TransferPreview ReadBundle(JsonElement root)
    {
        if (String(root, "format") != BundleFormat)
            throw new InvalidDataException("The selected file uses an unsupported conversation bundle format.");
        var version = Value(root, "version");
        if (version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var number) ||
            number != BundleVersion)
            throw new InvalidDataException("This version of the conversation bundle is not supported.");

        var bundle = root.Deserialize<Bundle>(BundleOptions);
        if (bundle?.Conversations is not { Length: > 0 } conversations)
            throw new InvalidDataException("The bundle does not contain any conversations.");

        var interrupted = 0;
        for (var index = 0; index < conversations.Length; index++)
        {
            var conversation = conversations[index];
            ValidateConversation(conversation);
            if (!conversation.Messages.Any(message => message.Status == ReplyStatus.Pending))
                continue;

            var messages = conversation.Messages.Select(message =>
            {
                if (message.Status != ReplyStatus.Pending)
                    return message;
                interrupted++;
                return message with { Status = ReplyStatus.Interrupted };
            }).ToArray();
            conversations[index] = conversation with { Messages = messages };
        }

        return new(conversations,
            interrupted == 0 ? [] : [$"In-progress replies restored as interrupted ({interrupted})."]);
    }

    private static void ValidateConversation(TransferConversation? conversation)
    {
        if (conversation is null || conversation.Title is null || conversation.Messages is null)
            throw new InvalidDataException("A bundled conversation is missing required data.");

        var seen = new HashSet<Guid>();
        foreach (var message in conversation.Messages)
        {
            if (message is null || message.Id == Guid.Empty || message.Text is null ||
                !Enum.IsDefined(message.Role) || !Enum.IsDefined(message.Status) ||
                (message.Role != ChatRole.Assistant && message.Status != ReplyStatus.Completed))
                throw new InvalidDataException("A bundled message contains invalid data.");
            if ((message.ParentId is Guid parent && !seen.Contains(parent)) || !seen.Add(message.Id))
                throw new InvalidDataException("A bundled message has an invalid parent or duplicate ID.");
        }

        if (conversation.ActiveHead is Guid head ? !seen.Contains(head) : seen.Count != 0)
            throw new InvalidDataException("A bundled conversation has an invalid active branch.");
    }

    private static TransferPreview ReadExternal(JsonElement root)
    {
        var wrapped = Value(root, "conversations");
        var entries = root.ValueKind == JsonValueKind.Array ? Items(root) :
            wrapped.ValueKind == JsonValueKind.Array ? Items(wrapped) : new[] { root };
        var conversations = new List<TransferConversation>();
        var omissions = new Omissions();
        foreach (var entry in entries)
        {
            var conversation = Value(entry, "mapping").ValueKind == JsonValueKind.Object ? ReadChatGpt(entry, omissions) :
                Value(entry, "chat_messages").ValueKind == JsonValueKind.Array ? ReadClaude(entry, omissions) : null;

            if (conversation is null || conversation.Messages.Count == 0)
                omissions.Conversations++;
            else
                conversations.Add(conversation);
        }

        if (conversations.Count == 0)
            throw new InvalidDataException("The file contains no supported conversations with readable text.");

        var notices = new List<string>();
        if (omissions.Conversations > 0)
            notices.Add($"Unrecognized, invalid, or textless conversations skipped ({omissions.Conversations}).");
        if (omissions.Content > 0)
            notices.Add($"Unsupported message content skipped ({omissions.Content}), including hidden messages and non-text blocks.");
        if (omissions.Attachments > 0)
            notices.Add($"Attachment references skipped ({omissions.Attachments}).");
        if (omissions.ActiveBranches > 0)
            notices.Add($"A readable branch was selected where the source branch was unavailable ({omissions.ActiveBranches}).");
        return new(conversations, notices);
    }

    private static TransferConversation? ReadChatGpt(JsonElement conversation, Omissions omissions)
    {
        var mapping = Value(conversation, "mapping");
        var nodes = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var descendants = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var ready = new Queue<string>();
        foreach (var item in mapping.EnumerateObject())
        {
            if (item.Value.ValueKind != JsonValueKind.Object || !nodes.TryAdd(item.Name, item.Value))
                return null;
            var parent = Value(item.Value, "parent");
            if (parent.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            {
                ready.Enqueue(item.Name);
            }
            else if (parent.ValueKind == JsonValueKind.String)
            {
                var id = parent.GetString()!;
                if (!descendants.TryGetValue(id, out var siblings))
                    descendants.Add(id, siblings = []);
                siblings.Add(item.Name);
            }
            else
            {
                return null;
            }
        }

        // Resolve each source node to its closest retained text ancestor, including omitted nodes.
        var closest = new Dictionary<string, Guid?>(StringComparer.Ordinal);
        var messages = new List<TransferMessage>();
        while (ready.TryDequeue(out var id))
        {
            var node = nodes[id];
            var parent = String(node, "parent");
            var retained = parent is null ? null : closest[parent];
            if (ReadChatGptMessage(Value(node, "message"), retained, omissions) is { } message)
            {
                messages.Add(message);
                retained = message.Id;
            }
            closest.Add(id, retained);

            if (descendants.TryGetValue(id, out var children))
                foreach (var child in children)
                    ready.Enqueue(child);
        }

        if (closest.Count != nodes.Count)
            return null;

        var head = String(conversation, "current_node");
        var selected = head is not null && closest.TryGetValue(head, out var retainedHead) ? retainedHead : null;
        if (selected is null && messages.Count > 0)
        {
            if (head is not null)
                omissions.ActiveBranches++;
            selected = messages[^1].Id;
        }

        return new(Title(conversation, "title"), UnixDate(conversation, "update_time") ??
            UnixDate(conversation, "create_time") ?? DateTimeOffset.UnixEpoch, messages, selected);
    }

    private static TransferMessage? ReadChatGptMessage(JsonElement message, Guid? parent, Omissions omissions)
    {
        if (message.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return null;

        var metadata = Value(message, "metadata");
        omissions.Attachments += CountItems(Value(metadata, "attachments"));
        var content = Value(message, "content");
        var contentType = String(content, "content_type");
        var hidden = Value(metadata, "is_visually_hidden_from_conversation").ValueKind == JsonValueKind.True;
        var recipient = String(message, "recipient");
        var role = Role(String(Value(message, "author"), "role"));
        if (hidden || role is null || recipient is not (null or "all") ||
            contentType is not (null or "text" or "multimodal_text"))
        {
            omissions.Content++;
            return null;
        }

        var text = new List<string>();
        foreach (var part in Items(Value(content, "parts")))
        {
            if (part.ValueKind == JsonValueKind.String)
                text.Add(part.GetString()!);
            else if (part.ValueKind == JsonValueKind.Object &&
                String(part, "content_type") == "text" && String(part, "text") is { } partText)
                text.Add(partText);
            else
                omissions.Content++;
        }

        var body = string.Join("\n\n", text);
        if (string.IsNullOrWhiteSpace(body))
            body = String(content, "text") ?? "";
        if (string.IsNullOrWhiteSpace(body))
            return null;

        var status = role == ChatRole.Assistant ? String(message, "status") switch
        {
            "in_progress" or "finished_partial" => ReplyStatus.Interrupted,
            "failed" => ReplyStatus.Failed,
            _ => ReplyStatus.Completed
        } : ReplyStatus.Completed;
        return new(Guid.NewGuid(), parent, role.Value, body, status,
            String(metadata, "model_slug") ?? String(metadata, "default_model_slug") ?? String(message, "model"));
    }

    private static TransferConversation ReadClaude(JsonElement conversation, Omissions omissions)
    {
        var messages = new List<TransferMessage>();
        Guid? parent = null;
        foreach (var item in Items(Value(conversation, "chat_messages")))
        {
            omissions.Attachments += CountItems(Value(item, "attachments")) + CountItems(Value(item, "files"));
            var role = Role(String(item, "sender"));
            if (role is null)
            {
                omissions.Content++;
                continue;
            }

            var text = new List<string>();
            foreach (var block in Items(Value(item, "content")))
            {
                if (String(block, "type") == "text" && String(block, "text") is { } blockText)
                    text.Add(blockText);
                else
                    omissions.Content++;
            }

            var body = string.Join("\n\n", text);
            if (string.IsNullOrWhiteSpace(body))
                body = String(item, "text") ?? "";
            if (string.IsNullOrWhiteSpace(body))
                continue;

            var model = String(item, "model") ??
                (role == ChatRole.Assistant ? String(conversation, "model") : null);
            var message = new TransferMessage(Guid.NewGuid(), parent, role.Value, body, ReplyStatus.Completed, model);
            messages.Add(message);
            parent = message.Id;
        }

        return new(Title(conversation, "name"), IsoDate(conversation, "updated_at") ??
            IsoDate(conversation, "created_at") ?? DateTimeOffset.UnixEpoch, messages, parent);
    }

    private static ChatRole? Role(string? value) => value switch
    {
        "human" or "user" => ChatRole.User,
        "assistant" => ChatRole.Assistant,
        "system" => ChatRole.System,
        _ => null
    };

    private static string Title(JsonElement item, string name) =>
        String(item, name) is { } title && !string.IsNullOrWhiteSpace(title) ? title : "Imported chat";

    private static DateTimeOffset? UnixDate(JsonElement item, string name)
    {
        var value = Value(item, name);
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var seconds) ||
            !double.IsFinite(seconds) || seconds is < -62_135_596_800 or >= 253_402_300_800)
            return null;
        return DateTimeOffset.FromUnixTimeMilliseconds((long)Math.Floor(seconds * 1000));
    }

    private static DateTimeOffset? IsoDate(JsonElement item, string name) =>
        DateTimeOffset.TryParse(String(item, name), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal,
            out var timestamp) ? timestamp : null;

    private static JsonElement Value(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) ? value : default;

    private static string? String(JsonElement item, string name) =>
        Value(item, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static IEnumerable<JsonElement> Items(JsonElement item) =>
        item.ValueKind == JsonValueKind.Array ? item.EnumerateArray() : Enumerable.Empty<JsonElement>();

    private static int CountItems(JsonElement item) =>
        item.ValueKind == JsonValueKind.Array ? item.GetArrayLength() : 0;

    private static string MarkdownHeading(string title)
    {
        var heading = new StringBuilder();
        foreach (var character in title.ReplaceLineEndings(" ").Trim())
        {
            if (character is >= '!' and <= '/' or >= ':' and <= '@' or >= '[' and <= '`' or >= '{' and <= '~')
                heading.Append('\\');
            heading.Append(character);
        }
        return heading.ToString();
    }

    private static void WriteAtomically(string path, Action<FileStream> write)
    {
        var destination = Path.GetFullPath(path);
        var folder = Path.GetDirectoryName(destination) ?? throw new IOException("Choose a file for the export.");
        var temporary = Path.Combine(folder, $".arcanum-{Guid.NewGuid():N}.tmp");
        var created = false;
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                write(file);
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, destination, overwrite: true);
            created = false;
        }
        finally
        {
            if (created)
                File.Delete(temporary);
        }
    }

    private sealed record Bundle(string Format, int Version, TransferConversation[] Conversations);

    private sealed class Omissions
    {
        public int Content { get; set; }
        public int Attachments { get; set; }
        public int Conversations { get; set; }
        public int ActiveBranches { get; set; }
    }
}
