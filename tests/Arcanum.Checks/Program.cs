using System.IO;
using System.Runtime.CompilerServices;
using Arcanum.Core;
using Arcanum.Desktop;
using Arcanum.LocalServices;

static void CheckArchive(string directory)
{
    var database = Path.Combine(directory, "archive.sqlite3");
    var store = new SqliteConversationStore(database);
    var archived = store.CreateConversation();
    var reply = store.BeginTurn(archived.Id, "Archive this synthetic prompt", "fixture");
    store.SaveReply(reply with { Status = ReplyStatus.Completed, Text = "The branch stays readable." });
    var draft = store.CreateConversation();
    store.SaveDraft(draft.Id, "Leave this in the sidebar.");
    var candidates = store.ListArchiveCandidates(DateTimeOffset.UtcNow.AddDays(1), null);
    Equal(archived.Id, candidates.Single().Id, "Archive eligibility skips a draft.");
    store.SetArchived(archived.Id, true);
    store = new SqliteConversationStore(database);
    Equal(archived.Id, store.ListArchived().Single().Id, "The archived state survives restart.");
    var project = store.CreateProject(new ProjectDetails("History performance fixture"));
    var projectChat = store.CreateConversation(project.Id);
    var projectCode = store.CreateConversation(project.Id, ChatWorkspace.Code);
    Equal(projectChat.Id, store.ListActiveConversations(ChatWorkspace.Chat, project.Id).Single().Id,
        "The active project history filters by workspace.");
    Equal(projectCode.Id, store.ListActiveConversations(ChatWorkspace.Code).Single().Id,
        "All chats includes project chats and filters other workspaces.");
    Equal(true, store.ListActiveConversations(ChatWorkspace.Chat).Select(chat => chat.Id)
        .SequenceEqual(new[] { projectChat.Id, draft.Id }),
        "Active history should keep recent order and exclude archived chats.");
    Equal("The branch stays readable.", store.ReadMessages(archived.Id)[^1].Text, "Archiving preserves the branch.");
    Equal(archived.Id, store.SearchConversations("synthetic").First().ConversationId, "Archive preserves the search index.");
    store.SetArchived(archived.Id, false);
    Equal(0, store.ListArchived().Count, "Restoring returns the chat to history.");
    Equal(archived.Id, store.ListActiveConversations(ChatWorkspace.Chat).First().Id,
        "A restored chat should lead active history.");
    Console.WriteLine("Archive eligibility, persistence, search and restore passed.");
}

if (args is ["--project-name-layout"])
{
    await ProjectResearchDesktopChecks.CheckProjectNameLayoutAsync();
    return;
}

if (args is ["--transcript-streaming-desktop", var transcriptRuntime, var transcriptScratch])
{
    await TranscriptStreamingChecks.RunAsync(transcriptRuntime, transcriptScratch);
    return;
}

if (args is ["--skills", var skillsScratch])
{
    SkillLibraryChecks.Run(skillsScratch);
    return;
}

if (args is ["--team-desktop", var teamRuntime, var teamModel, var teamDesktopScratch])
{
    await TeamWorkspaceDesktopChecks.RunAsync(teamRuntime, teamModel, teamDesktopScratch);
    return;
}

if (args is ["--project-schedules", var scheduleScratch])
{
    await ProjectScheduleChecks.RunAsync(scheduleScratch);
    return;
}

if (args is ["--mcp-plugins-isolated", var mcpIsolationScratch])
{
    await McpPluginChecks.RunIsolatedAsync(mcpIsolationScratch);
    return;
}

if (args is [var catalogMode, var catalogScratch] && catalogMode is "--qualify-plugin-catalog" or "--qualify-plugin-catalog-packages")
{
    await McpPluginChecks.QualifyCatalogAsync(catalogScratch, packageSmoke: args[0].EndsWith("-packages", StringComparison.Ordinal));
    return;
}

if (args is [var batchMode, var manifest, var approved, var batchScratch] &&
    batchMode is "--qualify-plugin-batch" or "--probe-plugin-batch")
{
    await PluginBatchChecks.RunAsync(manifest, approved, batchScratch, batchMode == "--probe-plugin-batch");
    return;
}

if (args is ["--mcp-plugins", var mcpScratch])
{
    await McpPluginChecks.RunStoreAsync(mcpScratch);
    return;
}

if (args is ["--mcp-echo-fixture", var fixtureRevision])
{
    await McpPluginChecks.RunFixtureAsync(fixtureRevision);
    return;
}

if (args is ["--pass6-desktop", var pass6Runtime, var pass6Model, var pass6Scratch])
{
    await SidebarWeatherChecks.RunAsync();
    await Pass6DesktopChecks.RunAsync(pass6Runtime, pass6Model, pass6Scratch);
    return;
}

if (args is ["--pass6-permissions", var permissionScratch])
{
    Pass6PermissionChecks.Run(permissionScratch);
    return;
}

if (args is ["--project-deletion", var deleteProjectScratch])
{
    await ProjectDeletionChecks.RunAsync(deleteProjectScratch);
    return;
}

if (args is ["--team-workspace", var teamScratch])
{
    Directory.CreateDirectory(teamScratch);
    await TeamFolderChecks.RunAsync(teamScratch);
    await TeamWorkspaceChecks.RunAsync(teamScratch);
    return;
}

if (args is ["--hardware", var runtime, var model])
{
    await HardwareChecks.RunAsync(runtime, model);
    return;
}

if (args is ["--isolation", var scratch])
{
    await IsolationChecks.RunAsync(scratch);
    return;
}

if (args is ["--runtime-packs", var packsRuntime, var packsModel, var packsScratch])
{
    await RuntimePackChecks.RunHardwareAsync(packsRuntime, packsModel, packsScratch);
    return;
}

if (args is ["--chat-personalization", var personalizationScratch])
{
    ChatPersonalizationChecks.Run(personalizationScratch);
    return;
}

if (args is ["--data-backup", var backupScratch])
{
    DataBackupChecks.Run(backupScratch);
    return;
}

if (args is ["--model-load-defaults", var defaultsRuntime, var defaultsModel])
{
    await ModelLoadDefaultsChecks.RunAsync(defaultsRuntime, defaultsModel);
    return;
}

if (args is ["--local-voices", var voiceRuntime])
{
    await LocalVoiceSynthesisChecks.RunAsync(voiceRuntime);
    return;
}

if (args is ["--chat-image-desktop", var imageRuntime, var imageTextModel, var imageScratch])
{
    await ChatImageChecks.RunDesktopAsync(imageRuntime, imageTextModel, imageScratch);
    return;
}

if (args is ["--address-and-sidebar", var interfaceScratch])
{
    await DesktopChecks.RunAsync(Path.Combine(interfaceScratch, "runtime"), "", interfaceScratch, addressAndSidebarOnly: true);
    return;
}

if (args is ["--browser-workspace-desktop", var browserRuntime, var browserModel, var browserScratch])
{
    await DesktopChecks.RunAsync(browserRuntime, browserModel, browserScratch, browserOnly: true);
    return;
}

if (args is ["--desktop", var desktopRuntime, var desktopModel, var desktopScratch])
{
    await DesktopChecks.RunAsync(desktopRuntime, desktopModel, desktopScratch);
    return;
}

if (args is ["--gguf-tools", var ggufQuantizer, var ggufModel, var ggufScratch])
{
    await GgufToolChecks.RunAsync(ggufQuantizer, ggufModel, ggufScratch);
    return;
}

if (args is ["--studio", var studioScratch, var studioWave])
{
    await StudioChecks.RunAsync(studioScratch, studioWave);
    return;
}

if (args is ["--subtitle-media", var subtitleFfmpeg, var subtitleSpeech, var subtitleVideo, var subtitleImage, var subtitleScratch])
{
    await SubtitleMediaChecks.RunAsync(subtitleFfmpeg, subtitleSpeech, subtitleVideo, subtitleImage, subtitleScratch);
    return;
}

if (args is ["--speech-pack", var speechPack, var speechFixture])
{
    await VoiceChecks.RunPackAsync(speechPack, speechFixture);
    return;
}

if (args is ["--window-capture-smoke"])
{
    await Pass5DesktopChecks.CheckWindowCaptureAsync();
    Console.WriteLine("The window picker captured the external fixture's blue client area.");
    return;
}

if (args is ["--media-capture-fixture", var captureTitle])
{
    Pass5DesktopChecks.RunCaptureFixture(captureTitle);
    return;
}

if (args is ["--temporary-chat-desktop", var temporaryRuntime, var temporaryModel, var temporaryScratch])
{
    await TemporaryChatChecks.RunAsync(temporaryRuntime, temporaryModel, temporaryScratch);
    return;
}

if (args is ["--work-workspace-desktop", var workRuntime, var workModel, var workScratch])
{
    await CodeWorkspaceChecks.RunAsync(workRuntime, workModel, workScratch, ChatWorkspace.Work);
    return;
}

if (args is ["--code-workspace-desktop", var codeRuntime, var codeModel, var codeScratch])
{
    await CodeWorkspaceChecks.RunAsync(codeRuntime, codeModel, codeScratch);
    return;
}

if (args is ["--work-action-desktop", var workActionRuntime, var workActionModel, var workActionScratch])
{
    await Pass6DesktopChecks.RunAsync(workActionRuntime, workActionModel, workActionScratch, actionModel: true, workspace: ChatWorkspace.Work);
    return;
}

if (args is ["--code-action-desktop", var codeActionRuntime, var codeActionModel, var codeActionScratch])
{
    await Pass6DesktopChecks.RunAsync(codeActionRuntime, codeActionModel, codeActionScratch, actionModel: true, workspace: ChatWorkspace.Code);
    return;
}

if (args is ["--action-model-desktop", var actionRuntime, var actionModel, var actionScratch])
{
    await Pass6DesktopChecks.RunAsync(actionRuntime, actionModel, actionScratch, actionModel: true);
    return;
}

if (args is ["--composer-video-desktop", var videoRuntime, var videoFixture, var videoScratch])
{
    await Pass5DesktopChecks.RunAsync(videoRuntime, "", videoFixture, videoScratch, composerVideo: true);
    return;
}

if (args is ["--media-desktop", var mediaRuntime, var mediaModel, var visionFixture, var mediaScratch])
{
    await Pass5DesktopChecks.RunAsync(mediaRuntime, mediaModel, visionFixture, mediaScratch);
    return;
}

if (args is ["--artifact-desktop", var artifactScratch])
{
    await ArtifactExportChecks.RunDesktopAsync(artifactScratch);
    return;
}

if (args is ["--assets-desktop", var assetsRuntime, var assetsModel, var assetsScratch])
{
    await ProjectResearchDesktopChecks.RunAsync(assetsRuntime, assetsModel, assetsScratch, assets: true);
    return;
}

if (args is ["--office-desktop", var officeRuntime, var officeModel, var officeScratch])
{
    await ProjectResearchDesktopChecks.RunAsync(officeRuntime, officeModel, officeScratch, office: true);
    return;
}

if (args is ["--writing-desktop", var writingRuntime, var writingModel, var writingScratch])
{
    await ProjectResearchDesktopChecks.RunAsync(writingRuntime, writingModel, writingScratch, writing: true);
    return;
}

if (args is ["--research-desktop", var researchRuntime, var researchModel, var researchScratch])
{
    await ProjectResearchDesktopChecks.RunAsync(researchRuntime, researchModel, researchScratch);
    return;
}

if (args is ["--worker-lifetime", var workerRuntime, var workerModel, var pidFile])
{
    await using var worker = await LlamaWorker.StartAsync(workerRuntime, workerModel, ComputeBackend.Cpu, CancellationToken.None);
    var workerStore = new SqliteConversationStore(Path.ChangeExtension(pidFile, ".sqlite3"));
    var workerChat = workerStore.CreateConversation();
    await new ChatService(workerStore).SendAsync(workerChat.Id, "Write twenty paragraphs about a railway.", worker, reply =>
    {
        if (reply.Status != ReplyStatus.Pending || reply.Text.Length == 0)
            return;
        var stagingFile = pidFile + ".partial";
        File.WriteAllText(stagingFile, worker.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        File.Move(stagingFile, pidFile);
        Thread.Sleep(Timeout.Infinite);
    }, CancellationToken.None);
    throw new InvalidOperationException("No partial reply was available for the force-close check.");
}

if (args is ["--recover-worker-lifetime", var previousPidFile])
{
    var restarted = new SqliteConversationStore(Path.ChangeExtension(previousPidFile, ".sqlite3"));
    var chatId = restarted.ListConversations().Single().Id;
    var previousReply = restarted.ReadMessages(chatId)[^1];
    Equal(ReplyStatus.Pending, previousReply.Status, "The force-closed process must leave an active reply.");
    Equal(true, previousReply.Text.Length > 0, "The active reply must have a durable checkpoint.");
    Equal(1, restarted.RecoverInterruptedReplies(), "Reopening must find the force-closed reply.");
    var recoveredReply = restarted.ReadMessages(chatId)[^1];
    Equal(ReplyStatus.Interrupted, recoveredReply.Status, "Reopening must mark the reply interrupted.");
    Equal(previousReply.Text, recoveredReply.Text, "Reopening must preserve the checkpointed text.");
    Console.WriteLine("Force-close recovery preserved the interrupted reply's durable text.");
    return;
}

CheckInterruptionRequests();
ChatImageChecks.CheckRouting();
var directory = Path.Combine(Path.GetTempPath(), "Arcanum.Checks", Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(directory);
try
{
    ChatImageChecks.CheckPackFolder(directory);
    await ModelLibraryChecks.RunAsync(directory);
    BrowserAddressChecks.Run(directory);
    ChromeStorePackageChecks.Run();
    await MediaGenerationChecks.RunAsync(directory);
    VoiceChecks.Run();
    await RuntimePackChecks.RunAsync(directory);
    await AppUpdateChecks.RunAsync(directory);
    await DeveloperApiChecks.RunAsync();
    await DocumentExtractionChecks.RunAsync(directory);
    await ProjectResearchChecks.RunAsync(directory);
    ArtifactExportChecks.Run(directory);
    TableAnalysisChecks.Run(directory);
    Equal(true, ReplyNotification.ShouldPlay(enabled: true, volume: 50, ReplyStatus.Completed, () => false),
        "A completed background reply plays the notification tone.");
    Equal(false, ReplyNotification.ShouldPlay(enabled: true, volume: 50, ReplyStatus.Completed, () => true),
        "A completed foreground reply is silent.");
    Equal(false, ReplyNotification.ShouldPlay(enabled: false, volume: 50, ReplyStatus.Completed, () => false),
        "The off toggle suppresses background notifications.");
    Equal(false, ReplyNotification.ShouldPlay(enabled: true, volume: 0, ReplyStatus.Completed, () => false),
        "Zero notification volume is silent.");
    foreach (var status in Enum.GetValues<ReplyStatus>().Where(status => status != ReplyStatus.Completed))
        Equal(false, ReplyNotification.ShouldPlay(enabled: true, volume: 50, status, () => false),
            $"A {status} reply is silent.");
    CheckArchive(directory);
    var database = Path.Combine(directory, "chat.sqlite3");
    var store = new SqliteConversationStore(database);
    var service = new ChatService(store);
    var chat = store.CreateConversation();
    Equal(0, store.ReadMessages(chat.Id).Count, "A new conversation starts empty.");

    var engine = new ScriptedEngine("Hello", " world.");
    var updates = new List<ChatMessage>();
    var answer = await service.SendAsync(chat.Id, "Hi!", engine, updates.Add, CancellationToken.None);
    Equal(ReplyStatus.Completed, answer.Status, "A complete stream settles the reply.");
    Equal("Hello world.", answer.Text, "The final reply is the concatenation of the stream.");
    Equal("Hello", updates[1].Text, "The first fragment reaches the consumer before the final reply.");
    Equal("Hi!", new SqliteConversationStore(database).ListConversations()[0].Title, "The first message titles the saved chat.");

    using var stop = new CancellationTokenSource();
    var stopped = await service.SendAsync(chat.Id, "Say more.", new ScriptedEngine("Some", " more."),
        message => { if (message.Text == "Some") stop.Cancel(); }, stop.Token);
    Equal(ReplyStatus.Stopped, stopped.Status, "Cancellation persists a stopped status.");
    Equal("Some", stopped.Text, "Cancellation preserves received text.");

    var retryEngine = new ScriptedEngine("A new attempt.");
    var retry = await service.RetryAsync(chat.Id, retryEngine, null, CancellationToken.None);
    Equal(ReplyStatus.Completed, retry.Status, "Retry writes a new successful attempt.");
    Equal(2, store.ReadMessages(chat.Id).Count(m => m.Role == ChatRole.User), "Retry must not insert the user prompt twice.");
    Equal("Hi!,Hello world.,Say more.", string.Join(",", retryEngine.Prompt.Select(p => p.Text)),
        "Retry includes completed history and the latest user prompt once.");

    var pending = store.BeginTurn(chat.Id, "Pending on restart.", engine.Model);
    store.SaveReply(pending with { Text = "A durable fragment" });
    var restarted = new SqliteConversationStore(database);
    Equal(1, restarted.RecoverInterruptedReplies(), "Startup recovers pending replies.");
    var recovered = restarted.ReadMessages(chat.Id)[^1];
    Equal(ReplyStatus.Interrupted, recovered.Status, "A pending stream is shown as interrupted after restart.");
    Equal("A durable fragment", recovered.Text, "Restart keeps the checkpointed fragment.");
    Equal(0, restarted.RecoverInterruptedReplies(), "Recovery can be safely repeated.");

    var emojiChat = store.CreateConversation();
    var emojiEngine = new ScriptedEngine("Well done! ", "🥳");
    const string replyStyle = "Use a celebratory emoji when it fits.";
    await service.SendAsync(emojiChat.Id, "We shipped it.", emojiEngine, null, CancellationToken.None, replyStyle);
    Equal(new PromptMessage(ChatRole.System, replyStyle), emojiEngine.Prompt[0], "Reply style is sent as system guidance.");
    Equal(2, emojiEngine.Prompt.Count, "The style adds one instruction alongside the user prompt.");
    var messages = restarted.ReadMessages(emojiChat.Id);
    Equal(2, messages.Count, "Reply style should stay out of the saved transcript.");
    Equal("We shipped it.", messages[0].Text, "Reply style should leave the saved user prompt intact.");
    Equal("Well done! 🥳", messages[1].Text, "An emoji survives streaming and persistence as Unicode.");

    var limitedChat = store.CreateConversation();
    var limited = await service.SendAsync(limitedChat.Id, "Write a long reply.",
        new ScriptedEngine("An unfinished sentence") { ReachLimit = true }, null, CancellationToken.None);
    Equal(ReplyStatus.Limited, limited.Status, "A model reaching its generation limit is distinct from completion.");
    Equal("An unfinished sentence", restarted.ReadMessages(limitedChat.Id)[^1].Text, "The partial reply remains saved.");
    var completed = await service.RetryAsync(limitedChat.Id, new ScriptedEngine("A finished answer."), null, CancellationToken.None);
    Equal(ReplyStatus.Completed, completed.Status, "A generation-limited reply can be retried.");

    var emojiRetryEngine = new ScriptedEngine("Nicely done. 😊");
    var pendingEmoji = store.BeginTurn(emojiChat.Id, "Try again.", emojiEngine.Model);
    store.SaveReply(pendingEmoji with { Status = ReplyStatus.Interrupted });
    await service.RetryAsync(emojiChat.Id, emojiRetryEngine, null, CancellationToken.None, replyStyle);
    Equal(new PromptMessage(ChatRole.System, replyStyle), emojiRetryEngine.Prompt[0], "Retry applies the chosen style.");

    var emptyChat = store.CreateConversation();
    var empty = await service.SendAsync(emptyChat.Id, "hey", new ScriptedEngine(), null, CancellationToken.None);
    Equal(ReplyStatus.Empty, empty.Status, "A finished stream without content is an empty reply.");
    var whitespace = await service.RetryAsync(emptyChat.Id, new ScriptedEngine(" \n", "\t"), null, CancellationToken.None);
    Equal(ReplyStatus.Empty, whitespace.Status, "A whitespace-only stream is also empty.");
    var recoveredEmpty = await service.RetryAsync(emptyChat.Id, retryEngine, null, CancellationToken.None);
    Equal(ReplyStatus.Completed, recoveredEmpty.Status, "An empty reply can be retried.");
    Equal(empty.Id, recoveredEmpty.Id, "Retry replaces the empty reply in its original position.");
    Equal(new PromptMessage(ChatRole.User, "hey"), retryEngine.Prompt.Single(), "Empty attempts do not enter model history.");
    Equal(2, restarted.ReadMessages(emptyChat.Id).Count, "Repeated empty attempts use one reply row.");

    var legacyChat = store.CreateConversation();
    var legacyEmpty = store.BeginTurn(legacyChat.Id, "hello", engine.Model);
    store.SaveReply(legacyEmpty with { Status = ReplyStatus.Completed });
    Equal(ReplyStatus.Empty, restarted.ReadMessages(legacyChat.Id)[^1].Status, "Older blank completions are recognized on read.");
    var followUp = await service.SendAsync(legacyChat.Id, "A later prompt", engine, null, CancellationToken.None);
    var legacyRetry = await service.RetryAsync(legacyChat.Id, retryEngine, null, CancellationToken.None, emptyReplyId: legacyEmpty.Id);
    Equal(ReplyStatus.Completed, legacyRetry.Status, "Older blank completions can be retried.");
    Equal(legacyEmpty.Id, legacyRetry.Id, "Retry preserves the older reply's position.");
    Equal(new PromptMessage(ChatRole.User, "hello"), retryEngine.Prompt.Single(), "Retry uses the original prompt and its earlier context.");
    Equal(followUp, restarted.ReadMessages(legacyChat.Id)[^1], "Retry preserves later replies.");
    await Pass2Checks.RunAsync(directory);
    Console.WriteLine("Conversation persistence, streaming, Stop, retry, and recovery checks passed.");
}
finally
{
    Directory.Delete(directory, recursive: true);
}

static void Equal<T>(T expected, T actual, string claim)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new InvalidOperationException($"{claim} Expected {expected}, got {actual}.");
}

static void CheckInterruptionRequests()
{
    string[] phrases =
    [
        "Hold", "Hold on", "Pause", "Wait", "Stand by", "One sec", "That's all", "Never mind", "Forget it",
        "Skip", "Drop it", "Done", "Finished", "All set", "Good for now", "Thanks, that's enough",
        "Reset", "Start over", "New topic", "Clear", "Hang on a second", "Give me a minute", "Let me finish",
        "No need to continue", "Let’s leave it there", "That’ll do", "Let's move on", "Switch topics",
        "Actually, never mind…", "Please, stop.", "Could you please hold on for a moment?",
        "OK,\tplease   wait a second!", "Stop, thank you.", "Thanks, that’s enough for now.",
        "Please don’t answer yet", "Can you wait until I’m ready?", "I want you to stop generating",
        "Hang on a sec, pls", "Let’s call it a day.", "I think that's enough for now",
        "Would you mind pausing?", "Let's start over."
    ];
    foreach (var phrase in phrases)
        Equal(InterruptionKind.Phrase, InterruptionRequest.Classify(phrase), $"Interruption phrase '{phrase}'.");

    foreach (var command in new[] { "/stop", "/pause", "/hold", "/wait", "/cancel", "/interrupt", "/abort" })
        Equal(InterruptionKind.Command, InterruptionRequest.Classify(command), $"Explicit command '{command}'.");

    string[] prompts =
    [
        "", "Thanks", "Don't stop", "Don't pause", "Wait for the file before reading it",
        "Hold the line while I transfer the call", "Clear the cache", "Reset my password",
        "Start over with a different algorithm", "Write a story called \"New Topic\"",
        "She said, ‘hold on’", "Explain the word wait", "\"Stop\"", "`/stop`", "/stop now",
        "Can you stop logging timestamps but keep monitoring the job?",
        "Never mind the first example and review the second", "One sec is short for one second"
    ];
    foreach (var prompt in prompts)
        Equal(InterruptionKind.None, InterruptionRequest.Classify(prompt), $"Ordinary input '{prompt}'.");
    Console.WriteLine("Everyday interruption phrases, explicit commands, and ordinary prompts passed.");
}

sealed class ScriptedEngine(params string[] chunks) : IChatEngine
{
    public string Model => "Scripted";
    public bool ReachLimit { get; init; }
    public IReadOnlyList<PromptMessage> Prompt { get; private set; } = [];

    public async IAsyncEnumerable<string> StreamAsync(IReadOnlyList<PromptMessage> messages,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        Prompt = messages;
        foreach (var chunk in chunks)
        {
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            yield return chunk;
        }
        if (ReachLimit)
            throw new ReplyLimitException();
    }
}
