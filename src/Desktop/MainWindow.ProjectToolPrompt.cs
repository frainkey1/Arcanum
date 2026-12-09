using System.Text;
using System.Text.Json;
using Arcanum.Core;
using Arcanum.LocalServices;

namespace Arcanum.Desktop;

public partial class MainWindow
{
    private static readonly JsonElement ToolProposalSchema = JsonSerializer.Deserialize<JsonElement>("""
        {"type":"object","additionalProperties":false,"required":["action","target","original","replacement"],
         "properties":{"action":{"type":"string","enum":["List","Read","Search","Edit","GitStatus","GitDiff"]},
          "target":{"type":"string"},"original":{"type":"string"},"replacement":{"type":"string"}}}
        """);

    private static string? ReadToolRequest(string value)
    {
        var input = value.Trim();
        if (input.Equals("/tool", StringComparison.OrdinalIgnoreCase))
            return "";
        return input.StartsWith("/tool ", StringComparison.OrdinalIgnoreCase) ? input[6..].Trim() : null;
    }

    private async Task SuggestProjectToolAsync(string original, string request)
    {
        if (EffectiveProject() is not { } project)
        {
            ChatStatus.Text = "Select or create a project to propose a tool.";
            return;
        }
        var view = OpenProjectTools(project);
        if (request.Length == 0)
            return;
        if (EffectiveChatModelPath is not { } path)
        {
            ChatStatus.Text = "Choose a local model to suggest a tool, or create a proposal manually.";
            return;
        }
        var draft = new StringBuilder();
        await ExecuteAsync(async token =>
        {
            var engine = await EnsureWorkerAsync(path, token);
            var pathScope = projectPermissions.IsFullAccessEnabled ? "project-relative or absolute local" : "project-relative";
            PromptMessage[] prompt =
            [
                new(ChatRole.System, $"Propose one project tool action. List directories with List, read one {pathScope} file with Read, search filenames with Search, and use Edit only when the user gives exact existing text to replace. Leave unused fields empty. Return the supplied JSON object."),
                new(ChatRole.User, request)
            ];
            var available = engine.ContextSize - await engine.CountContextTokensAsync(prompt, token) - 32;
            if (available < 256)
                throw new InvalidOperationException("Shorten the tool request for this model.");
            await foreach (var chunk in engine.StreamStructuredAsync(prompt, Math.Min(1024, available), ToolProposalSchema, token))
                draft.Append(chunk);
        });
        if (replyError is { } error)
        {
            ChatStatus.Text = error;
            return;
        }

        if (draft.Length == 0)
            return;
        try
        {
            using var document = JsonDocument.Parse(draft.ToString());
            var response = document.RootElement;
            if (!Enum.TryParse<ProjectToolKind>(response.GetProperty("action").GetString(), out var kind) ||
                kind is ProjectToolKind.Command or ProjectToolKind.Plugin)
                throw new InvalidOperationException("The model did not propose a supported project action.");
            var proposal = await ProposeProjectToolAsync(project, kind, response.GetProperty("target").GetString() ?? "",
                response.GetProperty("original").GetString() ?? "", response.GetProperty("replacement").GetString() ?? "");
            if (Composer.Text == original)
                LoadDraft("");
            await TryRunWithoutPromptAsync(proposal, default);
            view.Refresh(proposal.Id);
        }
        catch (Exception failure)
        {
            ChatStatus.Text = failure.Message;
        }
    }
}
