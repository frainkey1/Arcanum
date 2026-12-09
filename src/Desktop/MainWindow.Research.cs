using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Arcanum.Core;
using Arcanum.LocalServices;

namespace Arcanum.Desktop;

public partial class MainWindow
{
    private ProjectResearchStore? researchStore;
    private Guid? transcriptProjectId;
    private IReadOnlySet<Guid> researchReplies = new HashSet<Guid>();
    private readonly HashSet<Task> detachedProjectJobs = [];

    private void InitializeProjectResearch()
    {
        if (store is SqliteConversationStore sqlite)
            researchStore = new ProjectResearchStore(sqlite, DataDirectory);
    }

    private void RefreshProjectResearchScope()
    {
        try
        {
            transcriptProjectId = researchStore is null ? null : EffectiveProject()?.Id;
            researchReplies = transcriptProjectId is { } project && selected is { } chat
                ? researchStore!.ReadResultReplies(project, chat.Id) : new HashSet<Guid>();
        }
        catch (Exception error) when (ProjectResearchView.IsProjectError(error))
        {
            transcriptProjectId = null;
            researchReplies = new HashSet<Guid>();
            ChatStatus.Text = error.Message;
        }
        ProjectWorkspaceButton.Visibility = transcriptProjectId is null ? Visibility.Collapsed : Visibility.Visible;
        foreach (var item in transcript)
            item.SetProjectActions(transcriptProjectId is not null, researchReplies.Contains(item.Id));
    }

    private void ProjectWorkspace_Click(object sender, RoutedEventArgs e)
    {
        if (researchStore is not { } documents || EffectiveProject() is not { } project || closing)
            return;
        PerformHistoryAction("Open project workspace", () =>
        {
            if (WorkspaceTabs.Items.OfType<ListBoxItem>().Select(item => item.Tag).OfType<WorkspaceTab>()
                .FirstOrDefault(tab => tab.Page is ProjectResearchView view && view.ProjectId == project.Id) is { } existing)
            {
                ((ProjectResearchView)existing.Page).Refresh();
                SelectWorkspaceTab(existing);
                return;
            }

            var view = new ProjectResearchView(documents, project,
                source => OpenProjectSource(project.Id, source.Id),
                evidence => OpenProjectSource(project.Id, evidence.SourceId, evidence),
                source => OpenProjectAnalysis(source),
                artifact => OpenProjectArtifact(artifact),
                AttachProjectRevision,
                (question, evidence) => RunProjectReportAsync(project.Id, question, evidence));
            OpenResearchTab(project.Name, view);
        });
    }

    private void OpenResearchTab(string title, FrameworkElement page)
    {
        var tab = AddWorkspaceTab(title, page);
        if (desktopPreferences.ExpandContent)
            workspaceFullView = true;
        SelectWorkspaceTab(tab);
    }

    private void OpenProjectSource(Guid projectId, Guid sourceId, ResearchEvidence? evidence = null)
    {
        if (researchStore is not { } documents || closing)
            return;
        var view = new ProjectSourceInspector(documents, projectId, sourceId, evidence, excerpt =>
            PerformHistoryAction("Save excerpt as a project note", () =>
            {
                var heading = ShortArtifactName("Excerpt from " + excerpt.SourceName);
                var body = $"# {heading}\n\nRevision {excerpt.Revision} · {excerpt.Locator}\n\n" +
                    string.Join("\n", excerpt.Text.Split('\n').Select(line => "> " + line));
                OpenProjectArtifact(documents.CreateArtifact(projectId, heading, "Note", body));
                RefreshProjectWorkspace(projectId);
            }));
        OpenResearchTab(evidence is null ? "Source revisions" : evidence.SourceName, view);
    }

    private void OpenProjectAnalysis(ProjectSource source)
    {
        if (researchStore is not { } documents || closing)
            return;
        var snapshotPath = documents.GetSnapshotPath(source.ProjectId, source.EditionId);
        TableAnalysisView? view = null;
        view = new TableAnalysisView(snapshotPath, source.Name, (path, name) =>
        {
            var artifact = documents.CreateArtifact(source.ProjectId,
                ShortArtifactName($"{Path.GetFileNameWithoutExtension(name)} · source revision {source.Revision}"),
                "Analysis", File.ReadAllText(path), analysisOrigin: new(source.Id, source.EditionId, view!.AppliedRecipe));
            OpenProjectArtifact(artifact);
            RefreshProjectWorkspace(source.ProjectId);
        });
        OpenResearchTab($"Analyze {source.Name} · r{source.Revision}", view);
    }

    private void OpenProjectArtifact(ProjectArtifact artifact, int? revision = null)
    {
        if (researchStore is not { } documents || closing)
            return;
        var editor = new ArtifactEditorView(documents, artifact, revision, Path.Combine(DataDirectory, "ArtifactPreview"));
        if (documents.GetAnalysisOrigin(artifact.ProjectId, artifact.Id) is not { } analysis)
        {
            OpenResearchTab(editor.Title, editor);
            return;
        }
        var source = new Button { Content = "Open analyzed source revision", HorizontalAlignment = HorizontalAlignment.Left };
        source.Click += (_, _) => PerformHistoryAction("Open analyzed source", () =>
        {
            var excerpt = documents.ReadPassages(artifact.ProjectId, analysis.EditionId, 1).FirstOrDefault();
            OpenProjectSource(artifact.ProjectId, analysis.SourceId, excerpt);
        });
        editor.ShowAnalysisOrigin(analysis.Recipe, source);
        OpenResearchTab(editor.Title, editor);
    }

    private void AttachProjectRevision(ProjectArtifact artifact, ArtifactRevision revision)
    {
        if (closing || cancellation is not null || EffectiveProject()?.Id != artifact.ProjectId)
            throw new InvalidOperationException("Open a chat in this project before attaching a note revision.");
        if (revision.Content.Length > 12_000)
            throw new InvalidOperationException("This note is too long for the draft. Open the revision and copy the relevant excerpt.");
        RevealComposer();
        var divider = Composer.Text.Length == 0 ? "" : "\n\n";
        Composer.AppendText($"{divider}Project note: {artifact.Title} · revision {revision.Number}\n\n{revision.Content}\n\n");
        Composer.CaretIndex = Composer.Text.Length;
        Composer.Focus();
    }

    private async Task<string> RunProjectReportAsync(Guid projectId, string question, IReadOnlyList<ResearchEvidence> evidence)
    {
        if (closing || cancellation is not null || EffectiveProject()?.Id != projectId || researchStore is not { } documents)
            return "Open an idle chat in this project to research these sources.";
        if (modelPath is not { } path || !File.Exists(path))
            return "Choose a local chat model to write a report.";
        if (!FlushDraft())
            return "Save the chat draft before writing the report.";
        var fromNewChat = selected is null;
        ProjectArtifact? artifact = null;
        await ExecuteAsync(async token =>
        {
            LlamaWorker engine;
            try { engine = await EnsureWorkerAsync(path, token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception error)
            {
                ShowModelLoadError(error);
                throw;
            }
            if (selected is null)
            {
                selected = store.CreateConversation(projectId, chatWorkspace);
                store.SaveDraft(selected.Id, Composer.Text, projectId);
            }
            var id = selected.Id;
            var excluded = store.ReadMessages(id).Select(message => message.Id).ToHashSet();
            var turn = new ResearchTurn(ProjectResearchStore.BuildEvidenceContext(evidence),
                reply => documents.RecordEvidence(projectId, reply.Id, evidence),
                answer => ProjectResearchStore.ResolveCitations(answer, evidence.Count),
                answer => ProjectResearchStore.FinalizeResearchReply(answer, evidence));
            var reply = await chat.SendAsync(id, question, engine, RenderReply, token, EffectiveSystemPrompt(engine.ModelPath),
                excluded, clearNewDraft: fromNewChat, draftProjectId: projectId, research: turn, preserveDraft: true);
            artifact = SaveResearchReport(documents, projectId, question, reply);
            await LearnFromChatAsync(engine, reply, question, token, fromTools: true);
        });
        RefreshProjectResearchScope();
        if (artifact is null)
            return replyError ?? "The report did not finish. Inspect any saved reply and its evidence in chat.";
        if (!closing)
            OpenProjectArtifact(artifact, revision: 1);
        return "Report saved with its source revisions.";
    }

    private async Task GenerateWithOriginalEvidenceAsync(Guid conversationId, Guid? previousReplyId,
        Func<ResearchTurn?, IReadOnlySet<Guid>, Task<ChatMessage>> generate)
    {
        if (researchStore is not { } documents || transcriptProjectId is not { } project || previousReplyId is not { } previous ||
            documents.ListCitations(project, previous) is not { Count: > 0 } citations)
        {
            if (previousReplyId is { } historical && researchStore?.HasHistoricalEvidence(historical) == true)
                throw new InvalidOperationException("Return this chat to its original project to rerun the cited reply.");
            await generate(null, OmittedContext());
            return;
        }
        var branch = store.ReadMessages(conversationId, previous);
        var question = branch.Last(message => message.Role == ChatRole.User).Text;
        var evidence = citations.Select(citation => citation.Evidence).ToArray();
        var turn = new ResearchTurn(ProjectResearchStore.BuildEvidenceContext(evidence), reply =>
        {
            // Retrying an empty model reply reuses its row, so its citation mapping is already in place.
            if (reply.Id != previous)
                documents.RecordEvidence(project, reply.Id, evidence, previous);
        }, answer => ProjectResearchStore.ResolveCitations(answer, evidence.Length),
            answer => ProjectResearchStore.FinalizeResearchReply(answer, evidence));
        var retried = await generate(turn, branch.Select(message => message.Id).ToHashSet());
        var artifact = SaveResearchReport(documents, project, question, retried);
        RefreshProjectResearchScope();
        if (!closing && artifact is not null)
        {
            RefreshProjectWorkspace(project);
            OpenProjectArtifact(artifact, revision: 1);
        }
    }

    private static ProjectArtifact? SaveResearchReport(ProjectResearchStore documents, Guid project, string question, ChatMessage reply)
    {
        if (reply.Status is not (ReplyStatus.Completed or ReplyStatus.Limited) || string.IsNullOrWhiteSpace(reply.Text))
            return null;
        var answer = reply.Status == ReplyStatus.Limited ? reply.Text + "\n\n*Generation reached its limit.*" : reply.Text;
        var title = ShortArtifactName("Report · " + question);
        return documents.CreateArtifact(project, title, "Report",
            ProjectResearchStore.BuildReport(question, answer, documents.ListCitations(project, reply.Id)), reply.Id);
    }

    private void ShowResearchResult_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: TranscriptItem item } || transcriptProjectId is not { } project ||
            researchStore is not { } documents || closing)
            return;
        PerformHistoryAction("Open project result", () =>
        {
            var citations = documents.ListCitations(project, item.Id);
            var artifacts = documents.ListArtifacts(project, item.Id);
            var panel = new StackPanel { Margin = new Thickness(10) };
            panel.Children.Add(new TextBlock { Text = "Project result", FontSize = 17, FontWeight = FontWeights.SemiBold });
            foreach (var artifact in artifacts)
                AddResultButton(artifact.Kind == "Report" ? $"{artifact.Title} · original revision" : artifact.Title,
                    () => OpenProjectArtifact(artifact, artifact.Kind == "Report" ? 1 : null));
            if (citations.Count != 0)
                panel.Children.Add(new TextBlock { Text = "Source excerpts", Margin = new Thickness(0, 12, 0, 4), FontWeight = FontWeights.SemiBold });
            foreach (var citation in citations)
            {
                var evidence = citation.Evidence;
                var heading = $"[S{citation.Number}] {evidence.SourceName} · {evidence.Locator} · revision {evidence.Revision}";
                if (evidence.Superseded)
                    heading += " · historical";
                if (!citation.Cited)
                    heading += " · reference excerpt";
                AddResultButton(heading, () => OpenProjectSource(project, evidence.SourceId, evidence));
            }
            var view = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            AutomationProperties.SetName(view, "Cited sources and saved artifacts");
            OpenResearchTab("Project result", view);

            void AddResultButton(string label, Action run)
            {
                var button = new Button
                {
                    Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap },
                    HorizontalContentAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 6, 0, 0)
                };
                button.Click += (_, _) => PerformHistoryAction("Open project result item", run);
                panel.Children.Add(button);
            }
        });
    }

    private void SaveReplyAsProjectNote_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: TranscriptItem { CanSaveProjectNote: true } item } ||
            transcriptProjectId is not { } project || researchStore is not { } documents || closing)
            return;
        PerformHistoryAction("Save reply as note", () =>
        {
            var title = ShortArtifactName(selected?.Title ?? "Saved reply");
            var note = documents.CreateArtifact(project, title, "Note", item.Text, item.Id);
            RefreshProjectResearchScope();
            RefreshProjectWorkspace(project);
            OpenProjectArtifact(note);
        });
    }

    private void RefreshProjectWorkspace(Guid projectId)
    {
        foreach (var view in WorkspacePages.Children.OfType<ProjectResearchView>().Where(view => view.ProjectId == projectId))
            view.Refresh();
    }

    private async Task FinishDetachedProjectJobAsync(Task job)
    {
        if (job.IsCompleted)
            return;
        detachedProjectJobs.Add(job);
        try { await job; }
        catch (Exception error) when (ProjectResearchView.IsProjectError(error))
        {
            System.Diagnostics.Trace.TraceWarning("A detached project job failed ({0}).", error.GetType().Name);
        }
        finally { detachedProjectJobs.Remove(job); }
    }

    private static string ShortArtifactName(string title)
    {
        var singleLine = string.Join(" ", title.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (singleLine.Length <= 100)
            return singleLine.Length == 0 ? "Project note" : singleLine;
        var length = char.IsHighSurrogate(singleLine[98]) ? 98 : 99;
        return singleLine[..length] + "…";
    }
}
