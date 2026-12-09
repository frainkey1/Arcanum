using Arcanum.Core;

namespace Arcanum.LocalServices;

public enum ReasoningEffort { Fast, Light, Balanced, Deep, Extended, Maximum }

public sealed partial class LlamaWorker
{
    public const ReasoningEffort DefaultReasoningEffort = ReasoningEffort.Balanced;

    public IChatEngine ForChat(ReasoningEffort effort, bool temporary = false)
    {
        if (!SupportsReasoningEffort || !Enum.IsDefined(effort))
            effort = DefaultReasoningEffort;
        return !temporary && effort == DefaultReasoningEffort ? this : new ChatEngine(this, effort, temporary);
    }

    internal static bool UsesBonsaiReasoningBudgets(LocalModelFile model) =>
        model is { State: LocalModelState.Available, SupportsReasoningEffort: true, Architecture: "qwen35", Quantization: "Q1_0" } &&
        string.Equals(model.Name, "Bonsai-27B", StringComparison.OrdinalIgnoreCase);

    internal static void ApplyReasoningEffort(Dictionary<string, object> request, ReasoningEffort effort,
        bool useBonsaiReasoningBudgets)
    {
        if (effort == ReasoningEffort.Fast && !useBonsaiReasoningBudgets)
        {
            request["chat_template_kwargs"] = new { enable_thinking = false };
            return;
        }

        var budget = effort switch
        {
            ReasoningEffort.Fast => 96,
            ReasoningEffort.Light => useBonsaiReasoningBudgets ? 256 : 128,
            ReasoningEffort.Deep => 768,
            ReasoningEffort.Extended => 1024,
            ReasoningEffort.Maximum => 1280,
            _ => 0
        };
        if (budget > 0)
            request["reasoning_budget_tokens"] = budget;
    }

    private sealed class ChatEngine(LlamaWorker worker, ReasoningEffort effort, bool temporary) : IChatEngine
    {
        public string Model => worker.Model;
        public string ModelKey => worker.ModelKey;
        public IAsyncEnumerable<string> StreamAsync(IReadOnlyList<PromptMessage> messages, CancellationToken token) =>
            worker.StreamCompletionAsync(WireMessages(messages).ToArray(), 2048, token,
                cachePrompt: !temporary, effort: effort);
    }
}
