using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using Arcanum.Core;
using Arcanum.LocalServices;

namespace Arcanum.Desktop;

public partial class MainWindow
{
    private RuntimePackManager runtimePacks = null!;
    private ModelLibraryView modelLibraryView = null!;
    internal System.Windows.Controls.TextBlock ModelStatus => modelLibraryView.ModelStatus;
    private DeveloperApiSettingsView developerApiView = null!;
    private RuntimeDiagnosticsView diagnosticsView = null!;
    private WorkerPerformanceProfile loadedPerformance;
    private WorkerLogLevel loadedLogLevel;
    private bool runtimeMaintenanceOpen;
    private bool BenchmarkRunning => diagnosticsView?.IsBenchmarkRunning == true;
    private readonly DispatcherTimer idleWorkerTimer = new() { Interval = TimeSpan.FromMinutes(1) };
    private DateTimeOffset lastWorkerUse = DateTimeOffset.UtcNow;

    private WorkerPerformanceProfile PreferredWorkerPerformance => desktopPreferences.Performance switch
    {
        1 => WorkerPerformanceProfile.ResourceSaver,
        2 => WorkerPerformanceProfile.Performance,
        _ => WorkerPerformanceProfile.Balanced
    };

    private WorkerLogLevel PreferredWorkerLog => desktopPreferences.EngineLog switch
    {
        1 => WorkerLogLevel.Warning,
        2 => WorkerLogLevel.Debug,
        _ => WorkerLogLevel.Info
    };

    private void UpdateRuntimePreferenceDescription()
    {
        var profile = PreferredWorkerPerformance switch
        {
            WorkerPerformanceProfile.ResourceSaver => "Up to 3 CPU threads, lower priority, and unload after 10 minutes idle.",
            WorkerPerformanceProfile.Performance => "Up to 16 CPU threads.",
            _ => "Half the available CPU threads, up to 8."
        };
        if (cpuThreads is { } count)
        {
            profile = PreferredWorkerPerformance == WorkerPerformanceProfile.ResourceSaver
                ? $"Using {count} CPU threads, lower priority, and unload after 10 minutes idle."
                : $"Using {count} CPU threads.";
        }
        WorkerDefaultsStatus.Text = worker is not null &&
            (loadedPerformance != PreferredWorkerPerformance || loadedLogLevel != PreferredWorkerLog)
            ? profile + " Unload and reload the model to apply the settings."
            : profile;
    }

    private void InitializePass3Controls()
    {
        runtimePacks = new RuntimePackManager(runtimeRoot, Path.Combine(DataDirectory, "runtime-packs"));
        modelLibraryView = new ModelLibraryView();
        modelLibraryView.WorkspaceModelPicked += SaveWorkspaceModel;
        modelLibraryView.IntroductionStylePicked += SaveIntroductionStyle;
        modelLibraryView.Configure(DataDirectory, () => modelPaths.ToArray(), RegisterLibraryModel,
            ReplaceLibraryModel, RemoveLibraryModel, SelectLibraryModelAsync, () => ModelReady ? worker?.ModelPath : null,
            readModelName: ModelNameOverride, saveModelName: SaveChatModelName,
            openLibrary: () => ShowPage(ModelLibraryPanel));
        modelLibraryView.ConfigureWorkspaceFiles(EnsureAgentConfigFile, () => Personalization.EnsureMemoryFile());
        ModelLibraryPanel.Content = modelLibraryView;
        developerApiView = new DeveloperApiSettingsView();
        developerApiView.Configure(DataDirectory, () => CompatibleTextModels().ToArray(), CompleteDeveloperRequestAsync);
        DeveloperPanel.Content = developerApiView;
        diagnosticsView = new RuntimeDiagnosticsView(runtimePacks, () => (modelPath, selectedBackend),
            () => new RuntimeDiagnosticsSnapshot(ModelReady, cancellation is not null && !ModelReady,
                modelError is not null, cancellation is not null || mediaRuntimeReserved || runtimeMaintenanceOpen, modelPaths.Count,
                developerApiView.IsRunning, developerApiView.RegisteredClients), RetrySelectedAsync,
            OpenModelLibraryAsync, RefreshControls, ReadBenchmarkHardwareAsync);
        DiagnosticsPanel.Content = diagnosticsView;
        FollowUpQueueList.ItemsSource = pendingFollowUps;
        composerContextTimer.Tick += async (_, _) => await UpdateContextUsageAsync();
        idleWorkerTimer.Tick += async (_, _) =>
        {
            if (!closing && !runtimeMaintenanceOpen && !LocalRuntimeBusy && cancellation is null && worker is not null &&
                loadedPerformance == WorkerPerformanceProfile.ResourceSaver &&
                DateTimeOffset.UtcNow - lastWorkerUse >= TimeSpan.FromMinutes(10))
                await UnloadModelAsync();
        };
        idleWorkerTimer.Start();
    }

    private bool RegisterLibraryModel(string path)
    {
        if (modelPaths.Contains(path, StringComparer.OrdinalIgnoreCase))
            return true;
        RememberModel(path);
        if (!SavePreferences())
        {
            modelPaths.Remove(path);
            return false;
        }
        developerApiView.RefreshModels();
        return true;
    }

    private bool ReplaceLibraryModel(string original, string replacement)
    {
        var index = modelPaths.FindIndex(path => string.Equals(path, original, StringComparison.OrdinalIgnoreCase));
        if (index < 0)
            return false;
        var before = modelPaths.ToArray();
        var changingSelection = string.Equals(modelPath, original, StringComparison.OrdinalIgnoreCase);
        var changingAction = string.Equals(actionModelPath, original, StringComparison.OrdinalIgnoreCase);
        var priorCode = codePreferences;
        var updatedCode = UpdateLinkedWorkspaceModels(priorCode, original, replacement);
        var priorWork = workPreferences;
        var updatedWork = UpdateLinkedWorkspaceModels(priorWork, original, replacement);
        var activeChanged = string.Equals(PrimaryWorkspaceModel, original, StringComparison.OrdinalIgnoreCase);
        if ((changingSelection || changingAction || updatedCode != priorCode || updatedWork != priorWork) && (cancellation is not null || LocalRuntimeBusy))
            return false;
        modelPaths.RemoveAt(index);
        if (!modelPaths.Contains(replacement, StringComparer.OrdinalIgnoreCase))
            modelPaths.Insert(index, replacement);
        if (changingSelection)
            modelPath = replacement;
        if (changingAction)
            actionModelPath = replacement;
        codePreferences = updatedCode;
        workPreferences = updatedWork;
        if (!SavePreferences())
        {
            modelPaths.Clear();
            modelPaths.AddRange(before);
            if (changingSelection)
                modelPath = original;
            if (changingAction)
                actionModelPath = original;
            codePreferences = priorCode;
            workPreferences = priorWork;
            return false;
        }
        RefreshWorkspaceModels();
        if (activeChanged)
            _ = SelectModelAsync(replacement);
        developerApiView.RefreshModels();
        return true;
    }

    private bool RemoveLibraryModel(string path)
    {
        var index = modelPaths.FindIndex(item => string.Equals(item, path, StringComparison.OrdinalIgnoreCase));
        if (index < 0)
            return true;
        var selectedModel = string.Equals(modelPath, path, StringComparison.OrdinalIgnoreCase);
        var selectedAction = string.Equals(actionModelPath, path, StringComparison.OrdinalIgnoreCase);
        var priorCode = codePreferences;
        var updatedCode = UpdateLinkedWorkspaceModels(priorCode, path, null);
        var priorWork = workPreferences;
        var updatedWork = UpdateLinkedWorkspaceModels(priorWork, path, null);
        var activeChanged = string.Equals(PrimaryWorkspaceModel, path, StringComparison.OrdinalIgnoreCase);
        if ((selectedModel || selectedAction || updatedCode != priorCode || updatedWork != priorWork) && (cancellation is not null || LocalRuntimeBusy))
            return false;
        modelPaths.RemoveAt(index);
        if (selectedModel)
            modelPath = null;
        if (selectedAction)
            actionModelPath = null;
        codePreferences = updatedCode;
        workPreferences = updatedWork;
        if (!SavePreferences())
        {
            modelPaths.Insert(index, path);
            if (selectedModel)
                modelPath = path;
            if (selectedAction)
                actionModelPath = path;
            codePreferences = priorCode;
            workPreferences = priorWork;
            return false;
        }
        RefreshWorkspaceModels();
        if (activeChanged)
        {
            RefreshChatModelLabel();
            _ = UnloadModelAsync();
        }
        developerApiView.RefreshModels();
        return true;
    }

    private async Task SelectLibraryModelAsync(string path)
    {
        if (cancellation is not null || LocalRuntimeBusy || closing || !RegisterLibraryModel(path))
            return;
        ShowPage(ChatView);
        await SelectModelAsync(path);
    }

    private async void ModelLibrary_Click(object sender, RoutedEventArgs e) => await OpenModelLibraryAsync();

    private async Task OpenModelLibraryAsync()
    {
        RefreshWorkspaceModels();
        foreach (var workspace in Enum.GetValues<ChatWorkspace>())
            RefreshChatImageSettings(workspace);
        ShowPage(ModelLibraryPanel);
        await modelLibraryView.RefreshAsync();
    }

    private void DeveloperSettings_Click(object sender, RoutedEventArgs e)
    {
        ShowPage(DeveloperPanel);
        developerApiView.RefreshModels();
    }

    private void RuntimePacks_Click(object sender, RoutedEventArgs e)
    {
        if (cancellation is not null || LocalRuntimeBusy || closing || runtimeUpdateCancellation is not null)
            return;
        var dialog = new RuntimePacksWindow(runtimePacks, PrimaryWorkspaceModel, selectedBackend, ReloadRuntimeAsync, ActiveVulkanDevice) { Owner = this };
        runtimeMaintenanceOpen = true;
        try { dialog.ShowDialog(); }
        finally { runtimeMaintenanceOpen = false; }
        _ = RefreshHardwareAsync();
    }

    private async Task<(string? Device, int? Threads)> ReadBenchmarkHardwareAsync(ComputeBackend backend, CancellationToken token)
    {
        if (backend == ComputeBackend.Cpu)
            return (null, cpuThreads);

        var detected = await RefreshHardwareAsync().WaitAsync(token);
        if (detected is { Length: 0 })
            throw new InvalidOperationException("No Vulkan GPU was detected.");
        return (ActiveVulkanDevice, cpuThreads);
    }

    private async Task<bool> ReloadRuntimeAsync(ComputeBackend backend, CancellationToken token)
    {
        if (backend != selectedBackend || PrimaryWorkspaceModel is not { } path)
            return true;
        if (cancellation is not null || token.IsCancellationRequested || closing)
            return false;
        await ExecuteAsync(async current =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, current);
            await ReleaseWorkerAsync();
            await EnsureWorkerAsync(path, linked.Token, allowBackendFallback: false);
        }, loading: true);
        return ModelReady;
    }

    private async void Diagnostics_Click(object sender, RoutedEventArgs e)
    {
        if (closing)
            return;
        ShowPage(DiagnosticsPanel);
        await diagnosticsView.RefreshReportAsync();
    }

    private Task RetrySelectedAsync(CancellationToken token) => PrimaryWorkspaceModel is { } path
        ? SelectModelAsync(path, token) : Task.CompletedTask;

    private async void UnloadLocalModel_Click(object sender, RoutedEventArgs e) => await UnloadModelAsync();

    private async Task UnloadModelAsync()
    {
        if (cancellation is not null || closing)
            return;
        await ExecuteAsync(async _ =>
        {
            await ReleaseWorkerAsync();
            ModelStatus.Text = PrimaryWorkspaceModel is null ? "Choose a model" : "Model unloaded";
            RuntimeStatus.Text = "The local model is unloaded.";
            UpdateRuntimePreferenceDescription();
        }, loading: true);
    }

    private async Task ReleaseWorkerAsync()
    {
        var previous = worker;
        worker = null;
        if (previous is not null)
            await previous.DisposeAsync();
    }

    private Task<DeveloperApiCompletion> CompleteDeveloperRequestAsync(DeveloperApiRequest request, CancellationToken token) =>
        Dispatcher.InvokeAsync(() => RunDeveloperRequestAsync(request, token)).Task.Unwrap();

    private async Task<DeveloperApiCompletion> RunDeveloperRequestAsync(DeveloperApiRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (cancellation is not null || closing || runtimeMaintenanceOpen || LocalRuntimeBusy)
            throw new DeveloperApiBusyException();
        if (modelPath is not { } path || !ModelLibrary.CanAssignTextModel(path) ||
            !string.Equals(path, request.Model.Path, StringComparison.OrdinalIgnoreCase))
            throw new DeveloperApiModelUnavailableException();

        using var source = CancellationTokenSource.CreateLinkedTokenSource(token);
        cancellation = source;
        RefreshControls();
        ChatStatus.Text = "Local API request in progress…";
        var job = GenerateAsync();
        operation = job;
        try { return await job; }
        finally
        {
            cancellation = null;
            operation = null;
            lastWorkerUse = DateTimeOffset.UtcNow;
            ChatStatus.Text = "";
            RefreshControls();
        }

        async Task<DeveloperApiCompletion> GenerateAsync()
        {
            var answer = new StringBuilder();
            var finish = "stop";
            var engine = await LoadApiModelAsync();
            try
            {
                await foreach (var fragment in engine.StreamAsync(request.Messages, request.MaxTokens, source.Token))
                    answer.Append(fragment);
            }
            catch (ReplyLimitException)
            {
                finish = "length";
            }
            return new DeveloperApiCompletion(answer.ToString(), finish);
        }

        async Task<LlamaWorker> LoadApiModelAsync()
        {
            try { return await EnsureWorkerAsync(path, source.Token); }
            catch (OperationCanceledException) when (source.Token.IsCancellationRequested)
            {
                ShowModelLoadCancelled();
                throw;
            }
            catch (Exception error)
            {
                ShowModelLoadError(error);
                throw;
            }
        }
    }
}
