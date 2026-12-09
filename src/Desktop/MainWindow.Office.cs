using System.IO;
using System.Text;
using System.Windows;
using Arcanum.Core;
using Arcanum.LocalServices;

namespace Arcanum.Desktop;

public partial class MainWindow
{
    private void OfficeMedia_Click(object sender, RoutedEventArgs e) => ShowMediaInspector("Office");

    private async Task<OfficeDraft> GenerateOfficeDraftAsync(OfficeDraftKind kind, string title, string brief, CancellationToken cancellationToken)
    {
        if (closing || cancellation is not null || LocalRuntimeBusy || runtimeMaintenanceOpen)
            throw new InvalidOperationException("Wait for the current local job.");
        if (modelPath is not { } path || !File.Exists(path))
            throw new InvalidOperationException("Choose a local chat model in the composer.");

        var guidance = kind == OfficeDraftKind.Presentation
            ? "Produce one to eight content slides. Arcanum adds a title slide. Give each slide a short title, up to five short bullets, and brief speaker notes. Do not invent facts or figures. Use at most 80 characters for headings and 120 for each bullet."
            : "Build one table with headers and up to twenty rows. Each row must have exactly as many cells as the header. Use real JSON numbers for numeric cells. Use blanks for unknown figures. Treat leading-zero IDs as strings. Arcanum creates totals and the chart.";
        var example = kind == OfficeDraftKind.Presentation ? OfficeDraft.PresentationExample : OfficeDraft.WorkbookExample;
        PromptMessage[] prompt =
        [
            new(ChatRole.System, $"Create a structured Office draft. {guidance} Reply with only JSON in this structure: {example}"),
            new(ChatRole.User, $"Title: {title}\n\nInstructions: {brief}")
        ];
        var result = new StringBuilder();
        await ExecuteAsync(async token =>
        {
            var engine = await EnsureWorkerAsync(path, token);
            var available = engine.ContextSize - await engine.CountContextTokensAsync(prompt, token) - 32;
            if (available < 256)
                throw new InvalidOperationException("The brief is too long for the selected model. Use a shorter brief.");
            try
            {
                await foreach (var chunk in engine.StreamStructuredAsync(prompt, Math.Min(available, 2048), OfficeDraft.ResponseSchema(kind), token))
                    result.Append(chunk);
            }
            catch (ReplyLimitException)
            {
                throw new InvalidOperationException("The draft reached the model’s output limit. Ask for fewer slides or rows.");
            }
        }, cancellationToken: cancellationToken);

        cancellationToken.ThrowIfCancellationRequested();
        if (closing)
            throw new InvalidOperationException("Arcanum is closing.");
        if (replyError is not null)
            throw new InvalidOperationException(replyError);
        return OfficeDraft.Parse(kind, title, result.ToString());
    }
}

