using System.Text;

namespace Arcanum.Core;

public sealed record ResearchTurn(string EvidenceContext, Action<ChatMessage> RecordEvidence,
    Func<string, string> NormalizeCitations, Func<string, string>? FinalizeReport = null);

public sealed class ChatService(IConversationStore store)
{
    public Task<ChatMessage> SendAsync(Guid conversationId, string prompt, IChatEngine engine,
        Action<ChatMessage>? update, CancellationToken cancellationToken, string? systemPrompt = null,
        IReadOnlySet<Guid>? excludedMessages = null, bool clearNewDraft = false, Guid? draftProjectId = null,
        ResearchTurn? research = null, bool preserveDraft = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        cancellationToken.ThrowIfCancellationRequested();
        return GenerateAsync(store.BeginTurn(conversationId, prompt.Trim(), engine.Model, clearNewDraft, draftProjectId, preserveDraft),
            engine, update, cancellationToken, systemPrompt, excludedMessages, research);
    }

    public Task<ChatMessage> RetryAsync(Guid conversationId, IChatEngine engine,
        Action<ChatMessage>? update, CancellationToken cancellationToken, string? systemPrompt = null, Guid? emptyReplyId = null,
        IReadOnlySet<Guid>? excludedMessages = null, ResearchTurn? research = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return GenerateAsync(store.BeginRetry(conversationId, engine.Model, emptyReplyId),
            engine, update, cancellationToken, systemPrompt, excludedMessages, research);
    }

    public Task<ChatMessage> BranchAsync(Guid conversationId, Guid messageId, string? editedPrompt,
        IChatEngine engine, Action<ChatMessage>? update, CancellationToken cancellationToken, string? systemPrompt = null,
        IReadOnlySet<Guid>? excludedMessages = null, ResearchTurn? research = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return GenerateAsync(store.BeginBranch(conversationId, messageId, editedPrompt?.Trim(), engine.Model),
            engine, update, cancellationToken, systemPrompt, excludedMessages, research);
    }

    private static bool IsImageReply(ChatMessage message) =>
        message.Role == ChatRole.Assistant && message.Model == ChatMessage.GeneratedImageModel;

    private async Task<ChatMessage> GenerateAsync(ChatMessage reply, IChatEngine engine,
        Action<ChatMessage>? update, CancellationToken cancellationToken, string? systemPrompt, IReadOnlySet<Guid>? excludedMessages,
        ResearchTurn? research = null)
    {
        reply = reply with { ModelKey = engine.ModelKey };
        var text = new StringBuilder();
        var status = ReplyStatus.Interrupted;
        var nextUpdate = 0L;
        var nextCheckpoint = 0L;

        try
        {
            research?.RecordEvidence(reply);
            var prior = store.ReadMessages(reply.ConversationId, reply.Id)
                .TakeWhile(message => message.Id != reply.Id)
                .ToArray();
            var required = prior.LastOrDefault(message => message.Role == ChatRole.User)?.Id;
            var visible = prior
                .Where(message => message.Id == required || excludedMessages?.Contains(message.Id) != true)
                .Where(message => message.Role == ChatRole.User ||
                    message.Role == ChatRole.Assistant && message.Status == ReplyStatus.Completed && !string.IsNullOrWhiteSpace(message.Text))
                .ToArray();
            var prompt = visible.Select(message => new PromptMessage(message.Role,
                IsImageReply(message) ? "The requested image was already generated and shown in the chat." : message.Text)).ToList();
            if (visible.Any(IsImageReply))
            {
                const string imageContext = "Previously generated images marked as shown have already been delivered. " +
                    "Respond to the latest user message. If the user thanks you for an image, acknowledge their thanks. " +
                    "Only say an image was generated when the conversation records that it was shown.";
                systemPrompt = string.IsNullOrWhiteSpace(systemPrompt) ? imageContext : systemPrompt + "\n\n" + imageContext;
            }
            if (research is not null && prompt.Count > 0 && prompt[^1].Role == ChatRole.User)
                prompt[^1] = prompt[^1] with { Text = prompt[^1].Text + "\n\n" + research.EvidenceContext };
            if (!string.IsNullOrWhiteSpace(systemPrompt))
                prompt.Insert(0, new PromptMessage(ChatRole.System, systemPrompt));
            update?.Invoke(reply);
            await foreach (var chunk in engine.StreamAsync(prompt, cancellationToken).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                text.Append(chunk);
                var now = Environment.TickCount64;
                if (now < nextUpdate && now < nextCheckpoint)
                    continue;

                reply = reply with { Text = DisplayText() };
                if (now >= nextCheckpoint)
                {
                    store.SaveReply(reply);
                    nextCheckpoint = now + 250;
                }

                if (now >= nextUpdate)
                {
                    update?.Invoke(reply);
                    nextUpdate = now + 33;
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            status = ReplyStatus.Completed;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            status = ReplyStatus.Stopped;
        }
        catch (ReplyLimitException)
        {
            status = ReplyStatus.Limited;
        }
        catch (EndOfStreamException)
        {
            throw;
        }
        catch
        {
            status = ReplyStatus.Failed;
            throw;
        }
        finally
        {
            var finalText = DisplayText();
            if (research?.FinalizeReport is { } finalize && finalText.Length > 0 &&
                status is ReplyStatus.Completed or ReplyStatus.Limited)
                finalText = finalize(finalText);
            if (status == ReplyStatus.Completed && string.IsNullOrWhiteSpace(finalText))
                status = ReplyStatus.Empty;
            reply = reply with { Text = finalText, Status = status };
            store.SaveReply(reply);
            update?.Invoke(reply);
        }

        return reply;

        string DisplayText()
        {
            var result = text.ToString();
            return research is null ? result : research.NormalizeCitations(result);
        }
    }
}
