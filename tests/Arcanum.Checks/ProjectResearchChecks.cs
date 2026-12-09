using System.IO;
using System.Runtime.CompilerServices;
using Arcanum.Core;
using Arcanum.LocalServices;

internal static class ProjectResearchChecks
{
    internal static async Task RunAsync(string scratch)
    {
        var directory = Directory.CreateDirectory(Path.Combine(scratch, "research-layout")).FullName;
        var database = Path.Combine(directory, "chat.sqlite3");
        var store = new SqliteConversationStore(database);
        var library = new ProjectResearchStore(store, directory);
        var alpha = store.CreateProject(new("Research Alpha"));
        var beta = store.CreateProject(new("Research Beta"));
        var minutes = Path.Combine(directory, "minutes.md");
        var estimate = Path.Combine(directory, "estimate.txt");
        var unrelated = Path.Combine(directory, "restricted.txt");
        File.WriteAllText(minutes, "# Harbor delivery\n\nThe harbor opening is targeted for April. Records use the term pierstone.");
        File.WriteAllText(estimate, "Harbor engineering estimate places opening in June, pending inspection.");
        File.WriteAllText(unrelated, "Harbor planning is restricted to the Beta committee. Beta-only saltwind.");
        var alphaSource = await library.ImportSourceAsync(alpha.Id, minutes, CancellationToken.None);
        var estimateSource = await library.ImportSourceAsync(alpha.Id, estimate, CancellationToken.None);
        var betaSource = await library.ImportSourceAsync(beta.Id, unrelated, CancellationToken.None);
        Require(library.ListSources(alpha.Id).Count == 2, "The project must show exactly its two imported sources.");
        Require(library.SearchSources(alpha.Id, "saltwind").Count == 0, "A search must stay inside its project.");
        Require(library.SearchSources(alpha.Id, "harbor", [betaSource.Id]).Count == 0, "Explicit source scope must stay inside the project.");
        Require(library.SearchSources(alpha.Id, "harbor", [estimateSource.Id]).All(hit => hit.SourceId == estimateSource.Id), "Source narrowing failed.");
        var scopedOrder = library.SearchSources(alpha.Id, "harbor inspection").Select(hit => hit.PassageId).ToArray();
        File.WriteAllText(unrelated, ("Inspection in the Beta project.\n\n" + new string(' ', 1100)).PadRight(1700) + "Inspection continues here.");
        await library.ImportSourceAsync(beta.Id, unrelated, CancellationToken.None, betaSource);
        Require(library.SearchSources(alpha.Id, "harbor inspection").Select(hit => hit.PassageId).SequenceEqual(scopedOrder),
            "Other projects must not influence project search rankings.");
        Require(library.SearchSources(alpha.Id, "Harbor\" OR *)(:").Count >= 2, "Punctuation must never become FTS syntax.");
        var selectedEvidence = ProjectResearchStore.SelectReportEvidence(library.SearchSources(alpha.Id, "What are the harbor dates?"));
        Require(selectedEvidence.Select(hit => hit.SourceId).Distinct().Count() == 2, "Evidence must represent both sources.");
        var grounded = ProjectResearchStore.FinalizeResearchReply(
            "Unsupported generalization.\n\nIt opens on April 16, 2023 [S1].\n\nThe two sources disagree [S1] [S2].",
            selectedEvidence);
        Require(!grounded.Contains("2023", StringComparison.Ordinal) && !grounded.Contains("Unsupported generalization", StringComparison.Ordinal) &&
            grounded.Contains("The two sources disagree", StringComparison.Ordinal) &&
            grounded.Contains("April", StringComparison.Ordinal) && grounded.Contains("June", StringComparison.Ordinal),
            "Reports must omit unsupported marked numbers and uncited paragraphs while retaining the exact evidence.");
        var question = "Compare the harbor opening dates.";
        var chat = store.CreateConversation(alpha.Id);
        store.SaveDraft(chat.Id, "Draft remains available.");
        var engine = new EvidenceEngine();
        var turn = new ResearchTurn(ProjectResearchStore.BuildEvidenceContext(selectedEvidence),
            reply => library.RecordEvidence(alpha.Id, reply.Id, selectedEvidence),
            answer => ProjectResearchStore.ResolveCitations(answer, selectedEvidence.Count));
        var answer = await new ChatService(store).SendAsync(chat.Id, question, engine, null, CancellationToken.None,
            research: turn, preserveDraft: true);
        Require(answer.Status == ReplyStatus.Completed && answer.Text.Contains("[S1]", StringComparison.Ordinal) &&
            answer.Text.Contains("(unverified citation)", StringComparison.Ordinal) && !answer.Text.Contains("[S99999]", StringComparison.Ordinal),
            "Report finalization must resolve only known labels.");
        Require(engine.LastPrompt.Contains("April", StringComparison.Ordinal) && engine.LastPrompt.Contains("June", StringComparison.Ordinal) &&
            !engine.LastPrompt.Contains("saltwind", StringComparison.Ordinal), "Only the chosen project's evidence may reach the model.");
        Require(store.ReadMessages(chat.Id)[0].Text == question && store.ReadDraft(chat.Id) == "Draft remains available.",
            "Research prompt data must stay separate from the written question and draft.");
        var citations = library.ListCitations(alpha.Id, answer.Id);
        Require(citations.Count == selectedEvidence.Count && citations[0].Cited && library.ListCitations(beta.Id, answer.Id).Count == 0,
            "Citation labels and project boundaries must persist.");
        var limited = await new ChatService(store).SendAsync(chat.Id, question, new EvidenceEngine(limited: true),
            null, CancellationToken.None, research: turn, preserveDraft: true);
        Require(limited.Status == ReplyStatus.Limited && library.ListCitations(alpha.Id, limited.Id)[0].Cited &&
            limited.Text.Contains("(unverified citation)", StringComparison.Ordinal),
            "A partial report reaching its generation limit must preserve resolved citations.");
        var artifact = library.CreateArtifact(alpha.Id, "Harbor report", "Report",
            ProjectResearchStore.BuildReport(question, answer.Text, citations), answer.Id);
        var firstRevision = library.ListRevisions(alpha.Id, artifact.Id).Single();
        var tableArtifact = library.CreateArtifact(alpha.Id, "Harbor table", "Analysis", "Month,Count\nApril,1",
            analysisOrigin: new(alphaSource.Id, alphaSource.EditionId, "Filter: Month equals April"));
        var nextRevision = library.SaveArtifactRevision(alpha.Id, artifact.Id, firstRevision.Content + "\nReviewed.", firstRevision.Number);
        Require(nextRevision.Number == 2 && library.ListRevisions(beta.Id, artifact.Id).Count == 0, "Artifacts must track revisions inside their project.");
        Reject<InvalidOperationException>(() => library.SaveArtifactRevision(alpha.Id, artifact.Id, "stale edit", 1));

        File.WriteAllText(minutes, "# Harbor delivery\n\nThe updated opening is targeted for August. Records now say tidalgate.");
        var replacement = await library.ImportSourceAsync(alpha.Id, minutes, CancellationToken.None, alphaSource);
        Require(replacement.Id == alphaSource.Id && replacement.Revision == 2, "An update must append a source revision.");
        Require(library.SearchSources(alpha.Id, "pierstone").Count == 0 && library.SearchSources(alpha.Id, "tidalgate").Count > 0,
            "Only the current source revision should be indexed.");
        var unchanged = await library.ImportSourceAsync(alpha.Id, minutes, CancellationToken.None, replacement);
        Require(unchanged.EditionId == replacement.EditionId, "Reimporting identical content must avoid a duplicate revision.");
        Reject<InvalidOperationException>(() => library.RemoveSource(alpha.Id, alphaSource));
        library.RemoveSource(alpha.Id, estimateSource);
        Require(library.SearchSources(alpha.Id, "inspection").Count == 0, "Removing a source must remove it from search.");
        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            try
            {
                await library.ImportSourceAsync(alpha.Id, minutes, cancelled.Token);
                throw new InvalidOperationException("A cancelled import unexpectedly committed.");
            }
            catch (OperationCanceledException) { }
        }
        var reopenedStore = new SqliteConversationStore(database);
        var reopened = new ProjectResearchStore(reopenedStore, directory);
        var frozen = reopened.ListCitations(alpha.Id, answer.Id);
        Require(frozen.Any(hit => hit.Evidence.Text.Contains("April", StringComparison.Ordinal) && hit.Evidence.Superseded) &&
            frozen.Any(hit => hit.Evidence.Text.Contains("June", StringComparison.Ordinal) && hit.Evidence.Superseded),
            "Changed and removed sources must keep exact cited content after reopening.");
        var previousEvidence = frozen.Select(citation => citation.Evidence).ToArray();
        var replay = await new ChatService(reopenedStore).BranchAsync(chat.Id, answer.Id, null, new EvidenceEngine(), null,
            CancellationToken.None, research: new(ProjectResearchStore.BuildEvidenceContext(previousEvidence),
                reply => reopened.RecordEvidence(alpha.Id, reply.Id, previousEvidence, answer.Id),
                text => ProjectResearchStore.ResolveCitations(text, previousEvidence.Length)));
        Require(reopened.ListCitations(alpha.Id, replay.Id).Select(citation => citation.Evidence.EditionId)
            .SequenceEqual(frozen.Select(citation => citation.Evidence.EditionId)),
            "Regenerating a report must use the originally cited revisions.");
        Require(File.ReadAllText(reopened.GetSnapshotPath(alpha.Id, alphaSource.EditionId)).Contains("pierstone", StringComparison.Ordinal),
            "The original source bytes must remain available.");
        Require(reopened.ListArtifacts(alpha.Id, answer.Id).Single().Id == artifact.Id &&
            reopened.ListRevisions(alpha.Id, artifact.Id)[^1].Content == firstRevision.Content, "The original report revision must reopen.");
        Require(reopened.GetAnalysisOrigin(alpha.Id, tableArtifact.Id) == new AnalysisOrigin(alphaSource.Id, alphaSource.EditionId,
            "Filter: Month equals April") && reopened.GetAnalysisOrigin(beta.Id, tableArtifact.Id) is null,
            "Saved analysis must retain its original source revision and calculation recipe inside its project.");
        reopenedStore.SetConversationProject(chat.Id, beta.Id);
        Require(reopened.ListCitations(beta.Id, answer.Id).Count == 0 && reopened.ListCitations(alpha.Id, answer.Id).Count == 0,
            "Moving a chat must never transfer source access from another project.");
        Console.WriteLine("Pass 4 project sources, versioned citations, scoped reports, draft preservation and artifact revisions passed.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private static void Reject<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private sealed class EvidenceEngine(bool limited = false) : IChatEngine
    {
        public string Model => "Evidence fixture";
        public string LastPrompt { get; private set; } = "";

        public async IAsyncEnumerable<string> StreamAsync(IReadOnlyList<PromptMessage> messages,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            LastPrompt = string.Join("\n", messages.Select(message => message.Text));
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            yield return "The record shows a disagreement (S1). Unknown [S99999].";
            if (limited)
                throw new ReplyLimitException();
        }
    }
}
