using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Arcanum.Core;
using Arcanum.LocalServices;
using Microsoft.Win32;

namespace Arcanum.Desktop;

internal enum WorkspaceModelRole { Chat, Action, Vision, Projector }
internal enum IntroductionStyle { Workspace, General }

internal partial class ModelLibraryView : UserControl
{
    private const long Gib = 1024L * 1024 * 1024;
    private const int EstimateContext = 4096;
    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim scans = new(1);
    private readonly long memoryBudget = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
    private ModelLibrary? library;
    private Func<IReadOnlyList<string>> registeredPaths = () => [];
    private Func<string, bool> registerPath = _ => false;
    private Func<string, string, bool> replacePath = (_, _) => false;
    private Func<string, bool> removePath = _ => false;
    private Func<string, Task> selectModel = _ => Task.CompletedTask;
    private Action? openLibrary;
    private Func<string?> loadedPath = () => null;
    private Func<string, string?> readModelName = _ => null;
    private Func<LocalModelFile, string, string?>? saveModelName;
    private Func<string, string>? ensureAgentConfig;
    private Func<string>? ensureMemoryFile;

    internal Action<string> RevealWorkspaceFile { get; set; } = path =>
        Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = false })?.Dispose();
    private string? arcChatAgentModel;
    internal event Action<ChatWorkspace, WorkspaceModelRole, string?>? WorkspaceModelPicked;
    internal event Action<ChatWorkspace, IntroductionStyle>? IntroductionStylePicked;
    private readonly Dictionary<ChatWorkspace, (string? Chat, string? Action, string? Vision, string? Projector)> workspacePaths = new();
    private LocalModelFile[] models = [];
    private CancellationTokenSource? transferCancellation;
    private Guid? activeTransfer;
    private bool cancelTransferRequested;
    private Task transferTask = Task.CompletedTask;
    private Task scanTask = Task.CompletedTask;
    private Task catalogTask = Task.CompletedTask;
    private ModelCatalogEntry[] hubMatches = [];
    private string[] hubRepositories = [];
    private string? hubQuery;
    private Uri? hubNextPage;
    private string[] browseRepositories = ModelLibrary.PopularRepositories.ToArray();
    private Uri? browseNextPage;
    private bool browsedOnline;
    private bool checkedStarterListings;
    private bool offlineCatalog;
    private bool practicalFirst;
    private bool renderingCatalog;
    private bool resolvingCatalog;
    private HuggingFaceCatalog hub = new();

    public ModelLibraryView() => InitializeComponent();

    internal void InitializeWorkspaceSkills(ChatWorkspace workspace, SkillLibrary library, string displayName)
    {
        var view = workspace switch
        {
            ChatWorkspace.Code => CodeSkillsView,
            ChatWorkspace.Work => WorkSkillsView,
            _ => ChatSkillsView
        };
        var manager = new SkillsView();
        manager.Initialize(library, displayName);
        view.Content = manager;
    }

    internal void ConfigureChatImagePacks(Action<ChatWorkspace, string?> update)
    {
        ChatImagePack.PackChanged += folder => update(ChatWorkspace.Chat, folder);
        CodeImagePack.PackChanged += folder => update(ChatWorkspace.Code, folder);
        WorkImagePack.PackChanged += folder => update(ChatWorkspace.Work, folder);
    }

    internal ChatImagePackView ImagePackView(ChatWorkspace workspace) => workspace switch
    {
        ChatWorkspace.Code => CodeImagePack,
        ChatWorkspace.Work => WorkImagePack,
        _ => ChatImagePack
    };

    internal void ShowImagePack(ChatWorkspace workspace)
    {
        ModelTabs.SelectedItem = workspace switch
        {
            ChatWorkspace.Code => CodeModelsTab,
            ChatWorkspace.Work => WorkModelsTab,
            _ => ChatModelsTab
        };
        UpdateLayout();
        var picker = ImagePackView(workspace).ImagePackPicker;
        picker.BringIntoView();
        picker.Focus();
    }

    internal void ConfigureWorkspaceFiles(Func<string, string> agentConfig, Func<string> memoryFile)
    {
        ensureAgentConfig = agentConfig;
        ensureMemoryFile = memoryFile;
    }

    private Button WorkspaceAgentConfigButton(ChatWorkspace workspace) => workspace switch
    {
        ChatWorkspace.Code => CodeAgentConfig,
        ChatWorkspace.Work => WorkAgentConfig,
        _ => ChatAgentConfig
    };

    private void SetAgentConfigShortcut(ChatWorkspace workspace, string? path)
    {
        var button = WorkspaceAgentConfigButton(workspace);
        button.IsEnabled = path is not null;
        button.ToolTip = path is null ? "Choose a chat model to open its Agent config."
            : $"Show {Path.GetFileNameWithoutExtension(path)}'s config.toml in File Explorer";
    }

    private void AgentConfig_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || ensureAgentConfig is not { } ensure)
            return;

        var workspace = WorkspaceForControl(button);
        var path = workspace == ChatWorkspace.Chat ? arcChatAgentModel : workspacePaths.GetValueOrDefault(workspace).Chat;
        if (path is not null)
            Run(() => RevealWorkspaceFile(ensure(path)));
    }

    private void MemoryFile_Click(object sender, RoutedEventArgs e)
    {
        if (ensureMemoryFile is { } ensure)
            Run(() => RevealWorkspaceFile(ensure()));
    }

    internal void SetArcChatModels(string? chat, string? action, string? vision, string? projector, string? agentModel)
    {
        arcChatAgentModel = agentModel;
        SetWorkspaceModels(ChatWorkspace.Chat, chat, action, vision, projector);
    }

    internal void SetWorkspaceModels(ChatWorkspace workspace, string? chat, string? action, string? vision, string? projector)
    {
        var previous = workspacePaths.GetValueOrDefault(workspace);
        workspacePaths[workspace] = (chat, action, vision, projector);
        SetAgentConfigShortcut(workspace, workspace == ChatWorkspace.Chat ? arcChatAgentModel : chat);
        var (chatPicker, actionPicker, visionPicker, projectorPicker) = WorkspaceModelButtons(workspace);
        var (input, save, status) = WorkspaceNameFields(workspace);
        var name = chat is null ? null : readModelName(chat) ?? WorkspaceChatModel(chat).Name;
        var label = name ?? "Choose model…";
        if (!Equal(previous.Chat, chat) || !Equals(chatPicker.Content, label))
        {
            input.Text = name ?? "";
            status.Visibility = Visibility.Collapsed;
        }
        input.IsEnabled = save.IsEnabled = chat is not null && saveModelName is not null;
        chatPicker.Content = label;
        actionPicker.Content = action switch
        {
            null => "Off", "" => "Use chat model", _ => readModelName(action) ?? Path.GetFileNameWithoutExtension(action)
        };
        visionPicker.Content = vision is null ? "Bundled vision" : Path.GetFileName(vision);
        projectorPicker.Content = projector is null ? "Bundled projector" : Path.GetFileName(projector);
    }

    private (Button Chat, Button Action, Button Vision, Button Projector) WorkspaceModelButtons(ChatWorkspace workspace) =>
        workspace switch
        {
            ChatWorkspace.Code => (CodeChatPicker, CodeActionPicker, CodeVisionPicker, CodeProjectorPicker),
            ChatWorkspace.Work => (WorkChatPicker, WorkActionPicker, WorkVisionPicker, WorkProjectorPicker),
            _ => (ChatChatPicker, ChatActionPicker, ChatVisionPicker, ChatProjectorPicker)
        };

    private (TextBox Input, Button Save, TextBlock Status) WorkspaceNameFields(ChatWorkspace workspace) => workspace switch
    {
        ChatWorkspace.Code => (CodeModelNameInput, CodeSaveModelName, CodeModelNameStatus),
        ChatWorkspace.Work => (WorkModelNameInput, WorkSaveModelName, WorkModelNameStatus),
        _ => (ChatModelNameInput, ChatSaveModelName, ChatModelNameStatus)
    };

    private LocalModelFile WorkspaceChatModel(string path) =>
        models.FirstOrDefault(model => SamePath(model.Path, path)) ??
        new LocalModelFile(path, Path.GetFileNameWithoutExtension(path), LocalModelState.Available);

    private static ChatWorkspace WorkspaceForControl(FrameworkElement control) =>
        control.Name.StartsWith("Code", StringComparison.Ordinal) ? ChatWorkspace.Code :
        control.Name.StartsWith("Work", StringComparison.Ordinal) ? ChatWorkspace.Work : ChatWorkspace.Chat;

    private void WorkspaceModelName_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || sender is not TextBox input)
            return;
        e.Handled = true;
        SaveWorkspaceModelName(WorkspaceForControl(input));
    }

    private void SaveWorkspaceModelName_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button button)
            SaveWorkspaceModelName(WorkspaceForControl(button));
    }

    private void SaveWorkspaceModelName(ChatWorkspace workspace)
    {
        var path = workspacePaths.GetValueOrDefault(workspace).Chat;
        if (path is null || saveModelName is null)
            return;

        var (input, _, status) = WorkspaceNameFields(workspace);
        if (!File.Exists(path))
        {
            status.Text = "The selected model file is unavailable.";
            status.Visibility = Visibility.Visible;
            return;
        }

        var model = WorkspaceChatModel(path);
        var error = saveModelName(model, input.Text.Trim());
        if (error is null)
            input.Text = readModelName(path) ?? model.Name;
        status.Text = error ?? "Saved.";
        status.Visibility = Visibility.Visible;
    }

    internal void SetWorkspaceModelEditingEnabled(bool enabled) =>
        ChatModelsPanel.IsEnabled = CodeModelsPanel.IsEnabled = WorkModelsPanel.IsEnabled = enabled;

    internal void SetIntroductionStyle(ChatWorkspace workspace, IntroductionStyle style)
    {
        var picker = workspace switch
        {
            ChatWorkspace.Code => CodeIntroductionPicker,
            ChatWorkspace.Work => WorkIntroductionPicker,
            _ => ChatIntroductionPicker
        };
        picker.Content = style.ToString();
    }

    private void IntroductionPicker_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button anchor)
            return;
        var workspace = WorkspaceForControl(anchor);
        var menu = new ContextMenu { PlacementTarget = anchor, Placement = PlacementMode.Bottom };
        foreach (var choice in Enum.GetValues<IntroductionStyle>())
        {
            var label = choice.ToString();
            var item = new MenuItem { Header = label, IsCheckable = true, IsChecked = Equals(anchor.Content, label) };
            item.Click += (_, _) => IntroductionStylePicked?.Invoke(workspace, choice);
            menu.Items.Add(item);
        }
        anchor.ContextMenu = menu;
        menu.IsOpen = true;
    }

    private void WorkspaceModelPicker_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button anchor)
            return;
        var workspace = WorkspaceForControl(anchor);
        var (chat, action, vision, projector) = workspacePaths.GetValueOrDefault(workspace);
        var (chatPicker, actionPicker, visionPicker, _) = WorkspaceModelButtons(workspace);
        var (bundledVision, bundledProjector) = VisionMediaView.BundledPackPaths();
        if (anchor == chatPicker)
            OpenModelRoleMenu(anchor, chat, path => Pick(WorkspaceModelRole.Chat, path), [("Clear selection", null)], chat);
        else if (anchor == actionPicker)
            OpenModelRoleMenu(anchor, action, path => Pick(WorkspaceModelRole.Action, path),
                [("Off", null), ("Use chat model", "")], action == "" ? chat : action);
        else if (anchor == visionPicker)
            OpenRoleFileMenu(anchor, vision, "Use bundled vision", ModelAssignment.Vision, projector,
                path => Pick(WorkspaceModelRole.Vision, path), vision ?? bundledVision);
        else
            OpenRoleFileMenu(anchor, projector, "Use bundled projector", ModelAssignment.Projector, vision,
                path => Pick(WorkspaceModelRole.Projector, path), projector ?? bundledProjector);

        void Pick(WorkspaceModelRole role, string? path) => WorkspaceModelPicked?.Invoke(workspace, role, path);
    }

    private void OpenRoleFileMenu(Button anchor, string? selected, string bundledLabel, ModelAssignment assignment,
        string? companion, Action<string?> pick, string? revealPath = null)
    {
        var menu = new ContextMenu { PlacementTarget = anchor, Placement = PlacementMode.Bottom };
        var bundled = new MenuItem { Header = bundledLabel, IsCheckable = true, IsChecked = selected is null };
        bundled.Click += (_, _) => pick(null);
        var browse = new MenuItem { Header = "Choose GGUF…" };
        browse.Click += (_, _) =>
        {
            var dialog = new OpenFileDialog { Filter = "GGUF files (*.gguf)|*.gguf", CheckFileExists = true };
            var owner = Window.GetWindow(this);
            if (dialog.ShowDialog(owner) != true)
                return;
            PickWeight(dialog.FileName);
        };
        menu.Items.Add(bundled);
        foreach (var model in models.Where(model => ModelLibrary.AssignmentError(model.Path, assignment, companion) is null)
            .OrderBy(model => readModelName(model.Path) ?? model.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            var item = new MenuItem { Header = readModelName(model.Path) ?? model.Name, ToolTip = model.Path,
                IsCheckable = true, IsChecked = string.Equals(selected, model.Path, StringComparison.OrdinalIgnoreCase) };
            item.Click += (_, _) => PickWeight(model.Path);
            menu.Items.Add(item);
        }
        menu.Items.Add(browse);
        AddOpenModelFolder(menu, revealPath);
        anchor.ContextMenu = menu;
        menu.IsOpen = true;

        void PickWeight(string path)
        {
            if (ModelLibrary.AssignmentError(path, assignment, companion) is { } error)
                MessagePrompt.Show(Window.GetWindow(this), error, "Model compatibility", image: MessageBoxImage.Warning);
            else
                pick(path);
        }
    }

    private void OpenModelRoleMenu(Button anchor, string? selected, Action<string?> pick,
        IReadOnlyList<(string Label, string? Path)> additional, string? revealPath)
    {
        var menu = new ContextMenu { PlacementTarget = anchor, Placement = PlacementMode.Bottom };
        foreach (var choice in additional)
            AddChoice(choice.Label, choice.Path);
        var choices = models.Where(model => ModelLibrary.CanAssignTextModel(model.Path))
            .OrderBy(model => readModelName(model.Path) ?? model.Name, StringComparer.CurrentCultureIgnoreCase);
        foreach (var model in choices)
            AddChoice(readModelName(model.Path) ?? model.Name, model.Path);
        AddOpenModelFolder(menu, revealPath);
        anchor.ContextMenu = menu;
        menu.IsOpen = true;

        void AddChoice(string label, string? path)
        {
            var item = new MenuItem { Header = label, IsCheckable = true,
                IsChecked = string.Equals(path, selected, StringComparison.OrdinalIgnoreCase) };
            item.Click += (_, _) => pick(path);
            menu.Items.Add(item);
        }
    }

    internal static string? ResolveAssignedModelFolder(string? modelPath, string? managedFolder,
        IEnumerable<LocalModelFile> models)
    {
        if (modelPath is null || !Path.IsPathFullyQualified(modelPath))
            return managedFolder;
        var folder = Path.GetDirectoryName(modelPath);
        if (Directory.Exists(folder))
            return folder;

        var fileName = Path.GetFileName(modelPath);
        var matches = models.Where(model => model.State == LocalModelState.Available &&
                Equal(Path.GetFileName(model.Path), fileName) && File.Exists(model.Path))
            .Select(model => Path.GetDirectoryName(model.Path))
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    private void AddOpenModelFolder(ContextMenu menu, string? modelPath)
    {
        var reveal = new MenuItem { Header = "Open model folder",
            ToolTip = ResolveAssignedModelFolder(modelPath, library?.ManagedFolder, models) };
        reveal.Click += (_, _) => OpenAssignedModelFolder(modelPath);
        menu.Items.Add(reveal);
    }

    internal void OpenAssignedModelFolder(string? modelPath)
    {
        try
        {
            var hasAssignedPath = Path.IsPathFullyQualified(modelPath ?? "");
            var folder = ResolveAssignedModelFolder(modelPath, library?.ManagedFolder, models)
                ?? throw new DirectoryNotFoundException(hasAssignedPath
                    ? "The saved model folder is unavailable. Reconnect its drive or use Model Library → Library → Relink… to locate the GGUF."
                    : "The model library folder is unavailable.");
            if (!hasAssignedPath)
                Directory.CreateDirectory(folder);
            OpenFolder(folder);
        }
        catch (Exception error) when (Expected(error))
        {
            MessagePrompt.Show(Window.GetWindow(this), error.Message, "Open model folder", image: MessageBoxImage.Warning);
        }
    }

    internal void Configure(string dataDirectory, Func<IReadOnlyList<string>> registeredPaths,
        Func<string, bool> registerPath, Func<string, string, bool> replacePath, Func<string, bool> removePath,
        Func<string, Task> selectModel, Func<string?> loadedPath, HuggingFaceCatalog? catalogSource = null,
        Func<string, string?>? readModelName = null, Func<LocalModelFile, string, string?>? saveModelName = null,
        Action? openLibrary = null, HttpClient? downloadClient = null)
    {
        this.registeredPaths = registeredPaths;
        this.registerPath = registerPath;
        this.replacePath = replacePath;
        this.removePath = removePath;
        this.selectModel = selectModel;
        this.openLibrary = openLibrary;
        this.loadedPath = loadedPath;
        hub = catalogSource ?? hub;
        if (readModelName is not null)
            this.readModelName = readModelName;
        this.saveModelName = saveModelName;
        try
        {
            library = new ModelLibrary(dataDirectory, downloadClient);
            Populate(StateFilter, ["All states", "Loaded", .. Enum.GetNames<LocalModelState>()]);
            Populate(SizeFilter, ["Any size", "Under 2 GiB", "2–8 GiB", "8 GiB or more"]);
            Populate(ModelSort, ["Name", "Newest", "Smallest", "Largest"]);
            Populate(CatalogSize, ["Any size", "Under 2 GiB", "2–8 GiB", "8 GiB or more"]);
            Populate(CatalogCompatibility, ["Standalone chat models", "All GGUF files", "Companion files", "Other models", "Unverified", "Abliterated"]);
            Populate(CatalogSort, ["Recommended", "Name", "Newest", "Smallest", "Estimated fit"]);
            RenderFolders();
            RenderModels();
            RefreshCatalogFilters();
            RenderTransfers();
        }
        catch (Exception error) when (Expected(error))
        {
            ShowStatus($"The model library index could not be opened. {error.Message}");
            ModelTabs.IsEnabled = false;
        }
    }

    internal Task RefreshAsync()
    {
        if (library is null || lifetime.IsCancellationRequested)
            return Task.CompletedTask;
        scanTask = ScanAsync(library);
        return scanTask;
    }

    internal async Task StopAsync()
    {
        await lifetime.CancelAsync();
        await Task.WhenAll(pendingCatalogLookups.Values.Append(scanTask).Append(transferTask).Append(catalogTask));
    }

    private async Task ScanAsync(ModelLibrary service)
    {
        var entered = false;
        try
        {
            await scans.WaitAsync(lifetime.Token);
            entered = true;
            ShowStatus("Scanning model folders…");
            var paths = registeredPaths().ToArray();
            var scan = await Task.Run(() => service.Scan(paths, lifetime.Token), lifetime.Token);
            if (lifetime.IsCancellationRequested)
                return;
            var knownPaths = paths.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var registered = true;
            foreach (var model in scan.Models.Where(item => item.State == LocalModelState.Available && !knownPaths.Contains(item.Path)))
                registered &= registerPath(model.Path);
            models = scan.Models.ToArray();
            foreach (var (workspace, (chat, action, vision, projector)) in workspacePaths.ToArray())
                SetWorkspaceModels(workspace, chat, action, vision, projector);
            Populate(RoleFilter, ["All roles", .. Names(models.Select(model => model.Role))]);
            Populate(QuantizationFilter, ["All quantizations", .. Names(models.Select(model => model.Quantization))]);
            RenderFolders();
            RenderModels();
            UpdateCatalogActions();
            if (scan.UnavailableRoots.Count > 0)
                ShowStatus($"Some model folders are unavailable. {string.Join(" · ", scan.UnavailableRoots)}");
            else
                ShowStatus(registered ? "" : "Some model links could not be saved to the chat picker.");
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception error) when (Expected(error))
        {
            ShowStatus($"The model scan could not finish. {error.Message}");
        }
        finally
        {
            if (entered)
                scans.Release();
        }
    }

    private void RenderFolders()
    {
        if (library is null)
            return;
        var selected = Folders.SelectedValue as string;
        var managed = library.ManagedFolder;
        Folders.ItemsSource = library.Roots.Select(path => new ModelFolder(path, SamePath(path, managed)
            ? "Managed folder" : path)).ToArray();
        Folders.SelectedValue = selected ?? managed;
        if (Folders.SelectedIndex < 0)
            Folders.SelectedIndex = 0;
    }

    private void LibraryFilter_Changed(object sender, RoutedEventArgs e) => RenderModels();

    private void RenderModels()
    {
        if (library is null || ModelFiles is null)
            return;
        var prior = (ModelFiles.SelectedItem as ModelRow)?.Model.Path;
        var workerPath = loadedPath();
        var query = LibrarySearch.Text.Trim();
        var rows = models.Select(model => new ModelRow(model, SamePath(workerPath, model.Path)))
            .Where(row => Contains(row.Model.Name, query) || Contains(row.Model.Path, query) ||
                Contains(row.Model.Architecture, query) || Contains(row.Model.Quantization, query))
            .Where(row => StateFilter.SelectedIndex <= 0 || Equal(StateFilter.SelectedItem as string, row.State) ||
                Equal(StateFilter.SelectedItem as string, row.Model.State.ToString()))
            .Where(row => RoleFilter.SelectedIndex <= 0 || Equal(RoleFilter.SelectedItem as string, row.Model.Role))
            .Where(row => QuantizationFilter.SelectedIndex <= 0 || Equal(QuantizationFilter.SelectedItem as string, row.Model.Quantization))
            .Where(row => SizeMatches(row.Model.SizeBytes, SizeFilter.SelectedIndex));
        var named = rows.OrderBy(row => row.Model.Name, StringComparer.CurrentCultureIgnoreCase);
        var matches = (ModelSort.SelectedIndex switch
        {
            1 => rows.OrderByDescending(row => row.Model.ModifiedUtc).ThenBy(row => row.Model.Name, StringComparer.CurrentCultureIgnoreCase),
            2 => rows.OrderBy(row => row.Model.SizeBytes).ThenBy(row => row.Model.Name, StringComparer.CurrentCultureIgnoreCase),
            3 => rows.OrderByDescending(row => row.Model.SizeBytes).ThenBy(row => row.Model.Name, StringComparer.CurrentCultureIgnoreCase),
            _ => named
        }).ToArray();
        ModelFiles.ItemsSource = matches;
        ModelFiles.SelectedItem = matches.FirstOrDefault(row => SamePath(row.Model.Path, prior)) ?? matches.FirstOrDefault();
        ModelsEmpty.Text = models.Length == 0
            ? "Link a GGUF, add an existing model folder, or copy a GGUF into managed storage."
            : "No local models match these filters.";
        ModelsEmpty.Visibility = matches.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateModelActions();
    }

    private void Model_Changed(object sender, SelectionChangedEventArgs e) => UpdateModelActions();

    private void UpdateModelActions()
    {
        if (UseModel is null)
            return;
        var row = ModelFiles.SelectedItem as ModelRow;
        var model = row?.Model;
        UseModel.IsEnabled = ModelLibrary.CanAssignTextModel(model);
        RelinkModel.IsEnabled = model is { State: not LocalModelState.Available };
        OpenModel.IsEnabled = model is not null;
        ForgetModel.IsEnabled = row is { Loaded: false };
        var properties = model is null ? "" : Join(model.ContextLength > 0 ? $"Declared context {model.ContextLength:N0} tokens" : "", model.License);
        ModelDetail.Text = model is null ? "" : model.State == LocalModelState.Available ? properties : model.StatusDetail;
        ModelDetail.ToolTip = model is null ? null : Join(model.StatusDetail, properties) + Environment.NewLine + model.Path;
    }

    private async void Link_Click(object sender, RoutedEventArgs e)
    {
        if (ChooseGguf("Link a GGUF model") is { } path)
            await RunAsync(() => LinkAsync(path, null));
    }

    private async void Relink_Click(object sender, RoutedEventArgs e)
    {
        if (ModelFiles.SelectedItem is ModelRow row && ChooseGguf("Find the replacement GGUF") is { } path)
            await RunAsync(() => LinkAsync(path, row.Model.Path));
    }

    private async Task LinkAsync(string path, string? oldPath)
    {
        if (library is not { } service)
            return;
        var model = await Task.Run(() => ModelLibrary.Inspect(path, lifetime.Token), lifetime.Token);
        if (model.State != LocalModelState.Available)
            throw new InvalidDataException(model.StatusDetail);
        service.SetDiscoverable(model.Path, true);
        var replaces = oldPath is not null && !SamePath(oldPath, model.Path) && registeredPaths().Contains(oldPath, StringComparer.OrdinalIgnoreCase);
        if (!(replaces ? replacePath(oldPath!, model.Path) : registerPath(model.Path)))
            throw new IOException("The model reference could not be saved.");
        if (oldPath is not null && !SamePath(oldPath, model.Path))
            service.SetDiscoverable(oldPath, false);
        LibrarySearch.Clear();
        await RefreshAsync();
        ModelFiles.SelectedItem = ModelFiles.Items.OfType<ModelRow>().FirstOrDefault(row => SamePath(row.Model.Path, model.Path))
            ?? ModelFiles.SelectedItem;
        ShowStatus($"{model.Name} is available in the chat model picker.");
    }

    private async void AddFolder_Click(object sender, RoutedEventArgs e)
    {
        if (library is not { } service || ChooseFolder("Link an existing model folder") is not { } folder)
            return;
        await RunAsync(async () =>
        {
            service.AddRoot(folder);
            await RefreshAsync();
            Folders.SelectedValue = folder;
        });
    }

    private async void ChangeFolder_Click(object sender, RoutedEventArgs e)
    {
        if (library is not { } service || ChooseFolder("Choose a managed models folder") is not { } folder)
            return;
        await RunAsync(async () =>
        {
            service.ChangeManagedFolder(folder);
            await RefreshAsync();
            Folders.SelectedValue = service.ManagedFolder;
            ShowStatus("Future copies will use the new managed folder.");
        });
    }

    private async void Rescan_Click(object sender, RoutedEventArgs e) => await RefreshAsync();

    private void OpenRoot_Click(object sender, RoutedEventArgs e) => Run(() =>
    {
        if (Folders.SelectedItem is not ModelFolder folder)
            return;
        if (library is { } service && SamePath(folder.Path, service.ManagedFolder))
            Directory.CreateDirectory(folder.Path);
        OpenFolder(folder.Path);
    });

    private void OpenModel_Click(object sender, RoutedEventArgs e) => Run(() =>
    {
        if (ModelFiles.SelectedItem is ModelRow row && Path.GetDirectoryName(row.Model.Path) is { } folder)
            OpenFolder(folder);
    });

    private async void Forget_Click(object sender, RoutedEventArgs e)
    {
        if (library is not { } service || ModelFiles.SelectedItem is not ModelRow { Loaded: false } row)
            return;
        await RunAsync(async () =>
        {
            service.SetDiscoverable(row.Model.Path, false);
            if (!removePath(row.Model.Path))
            {
                service.SetDiscoverable(row.Model.Path, true);
                throw new IOException("The model reference could not be removed.");
            }
            await RefreshAsync();
        });
    }

    private async void Use_Click(object sender, RoutedEventArgs e) => await UseSelectedAsync();

    private async void Model_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject origin && ItemsControl.ContainerFromElement(ModelFiles, origin) is ListBoxItem)
            await UseSelectedAsync();
    }

    private async void Models_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;
        e.Handled = true;
        await UseSelectedAsync();
    }

    private Task UseSelectedAsync() => ModelFiles.SelectedItem is ModelRow row && ModelLibrary.CanAssignTextModel(row.Model)
        ? RunAsync(() => selectModel(row.Model.Path)) : Task.CompletedTask;

    private void CatalogFilter_Changed(object sender, RoutedEventArgs e)
    {
        RenderCatalog();
        if (ReferenceEquals(sender, CatalogCompatibility) && CatalogCompatibility.SelectedIndex == 5 &&
            !offlineCatalog && string.IsNullOrWhiteSpace(CatalogSearch.Text))
            QueueCatalogLookups(ModelLibrary.AbliteratedRepositories);
    }

    private void ModelTabs_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (e.Source != ModelTabs || ModelTabs.SelectedIndex != 1 || checkedStarterListings || library is null)
            return;
        checkedStarterListings = true;
        QueueCatalogLookups(browseRepositories);
    }

    private void RenderCatalog()
    {
        if (library is not { } service || CatalogFiles is null)
            return;
        var prior = (CatalogFiles.SelectedItem as CatalogModel)?.Key;
        var priorFile = (CatalogVariant.SelectedItem as CatalogRow)?.Entry;
        var query = CatalogSearch.Text.Trim();
        var showingHub = !offlineCatalog && Equal(hubQuery, query);
        var showingSearch = showingHub && !HuggingFaceCatalog.IsDirectLookup(query);
        var browsing = !offlineCatalog && query.Length == 0;
        CatalogOrder.Visibility = browsing || showingSearch ? Visibility.Visible : Visibility.Collapsed;
        var catalog = service.Catalog;
        var entries = (showingHub && !showingSearch ? hubMatches : catalog)
            .GroupBy(CatalogKey, StringComparer.OrdinalIgnoreCase).ToDictionary(group => group.Key,
                group => group.ToArray(), StringComparer.OrdinalIgnoreCase);
        var practical = ModelLibrary.PracticalRepositories;
        IEnumerable<string> keys = browsing ? browseRepositories.Concat(practical) : showingSearch
            ? hubRepositories : entries.Keys;
        if (browsing && CatalogCompatibility.SelectedIndex == 5)
            keys = keys.Concat(ModelLibrary.AbliteratedRepositories);
        var modelsByName = keys.Distinct(StringComparer.OrdinalIgnoreCase).Select(key =>
        {
            var files = !offlineCatalog && (browsing || showingSearch) && refreshedHubFiles.TryGetValue(key, out var refreshed)
                ? refreshed : entries.GetValueOrDefault(key) ?? [];
            var variants = files.Select(entry => new CatalogRow(entry, memoryBudget)).Where(VariantMatches).ToArray();
            var repository = files.FirstOrDefault() is { } entry ? entry.StarterRepository ?? entry.Remote?.Repository : key;
            var section = browsing ? practical.Contains(key, StringComparer.OrdinalIgnoreCase) ? "Practical pick" : "Popular" : null;
            return new CatalogModel(key, repository, files.FirstOrDefault()?.Name ?? key[(key.IndexOf('/') + 1)..],
                files.FirstOrDefault()?.Publisher ?? key[..key.IndexOf('/')], variants, files.Length, section);
        }).Where(model => (browsing || showingHub || Contains(model.Key, query) || Contains(model.Name, query) ||
            model.Variants.Any(row => Contains(row.Entry.FileName, query) || Contains(row.Entry.Quantization, query))) &&
            (model.Variants.Length > 0 || model.KnownFiles == 0 && !refreshedHubFiles.ContainsKey(model.Key) &&
                CatalogQuantization.SelectedIndex <= 0 && CatalogSize.SelectedIndex <= 0 && CatalogRole.SelectedIndex <= 0 &&
                CatalogCompatibility.SelectedIndex is 1 or 4));
        var sorted = CatalogSort.SelectedIndex switch
        {
            1 => modelsByName.OrderBy(model => model.Name, StringComparer.CurrentCultureIgnoreCase),
            2 => modelsByName.OrderByDescending(model => model.Variants.FirstOrDefault()?.Entry.ReleaseDate),
            3 => modelsByName.OrderBy(model => model.Variants.FirstOrDefault()?.Entry.SizeBytes ?? long.MaxValue),
            4 => modelsByName.OrderBy(model => model.Variants.FirstOrDefault()?.Estimate ?? long.MaxValue),
            _ => modelsByName
        };
        if (browsing && !practicalFirst)
            sorted = sorted.OrderBy(model => practical.Contains(model.Key, StringComparer.OrdinalIgnoreCase));
        var matches = ((browsing || showingSearch) && practicalFirst ? sorted.OrderBy(model =>
            model.Variants.FirstOrDefault(row => row.ChatRole)?.Estimate ?? long.MaxValue) : sorted).ToList();
        if (browsing && !practicalFirst && CatalogSort.SelectedIndex <= 0 &&
            matches.FindIndex(model => Equal(model.Key, ModelLibrary.ErgoRepository)) is var featuredIndex && featuredIndex >= 0)
        {
            var featured = matches[featuredIndex];
            matches.RemoveAt(featuredIndex);
            matches.Insert(Math.Min(ModelLibrary.ErgoPopularPosition - 1, matches.Count(model => model.Section == "Popular")), featured);
        }
        renderingCatalog = true;
        try
        {
            CatalogFiles.ItemsSource = matches;
            var first = matches.FirstOrDefault();
            CatalogFiles.SelectedItem = matches.FirstOrDefault(model => Equal(model.Key, prior)) ??
                (showingSearch || browsing && first is { KnownFiles: 0 } ? null : first);
            RenderCatalogVariants(priorFile);
        }
        finally { renderingCatalog = false; }
        CatalogEmpty.Text = CatalogCompatibility.SelectedIndex == 0
            ? "No standalone chat GGUFs match. Use the GGUF file type filter to see other files."
            : "No files match these filters.";
        CatalogEmpty.Visibility = matches.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateCatalogActions();
    }

    private bool VariantMatches(CatalogRow row) =>
        (CatalogRole.SelectedIndex <= 0 || Equal(CatalogRole.SelectedItem as string, row.Entry.Role)) &&
        (CatalogQuantization.SelectedIndex <= 0 || Equal(CatalogQuantization.SelectedItem as string, row.Entry.Quantization)) &&
        SizeMatches(row.Entry.SizeBytes, CatalogSize.SelectedIndex) &&
        (CatalogCompatibility.SelectedIndex switch
        {
            1 => row.Entry.FeaturedExternalRepository is null,
            2 => row.Kind is GgufKind.Projector or GgufKind.Adapter or GgufKind.Calibration or GgufKind.Shard or GgufKind.Auxiliary,
            3 => row.Kind == GgufKind.OtherModel && row.Entry.FeaturedExternalRepository is null,
            4 => row.Kind == GgufKind.Unverified,
            5 => row.Entry.IsAbliterated,
            _ => row.Entry.FeaturedExternalRepository is not null || row.ChatRole && !row.Entry.IsAbliterated
        });

    private static string CatalogKey(ModelCatalogEntry entry) => entry.FeaturedExternalRepository ?? entry.StarterRepository ?? entry.Remote?.Repository ??
        $"{entry.Publisher}/{entry.Name}";

    private void RenderCatalogVariants(ModelCatalogEntry? priorFile = null)
    {
        var variants = (CatalogFiles.SelectedItem as CatalogModel)?.Variants ?? [];
        CatalogVariant.ItemsSource = variants;
        CatalogVariant.SelectedItem = variants.FirstOrDefault(row => priorFile is not null && Equal(CatalogKey(row.Entry), CatalogKey(priorFile)) &&
            string.Equals(row.Entry.Remote?.Path ?? row.Entry.FileName, priorFile.Remote?.Path ?? priorFile.FileName, StringComparison.Ordinal))
            ?? variants.FirstOrDefault();
    }

    private void RefreshCatalogFilters()
    {
        if (library is not { } service)
            return;
        var entries = service.Catalog.Concat(refreshedHubFiles.Values.SelectMany(files => files)).ToArray();
        Populate(CatalogRole, ["All roles", .. Names(entries.Select(entry => entry.Role))]);
        Populate(CatalogQuantization, ["All quantizations", .. Names(entries.Select(entry => entry.Quantization))]);
        RenderCatalog();
    }

    private void Catalog_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (renderingCatalog)
            return;
        RenderCatalogVariants();
        UpdateCatalogActions();
        if (CatalogFiles.SelectedItem is CatalogModel { KnownFiles: 0, Repository: { } repository })
            QueueCatalogLookups([repository]);
    }

    private void CatalogVariant_Changed(object sender, SelectionChangedEventArgs e) => UpdateCatalogActions();

    private void UpdateCatalogActions()
    {
        if (ImportMatchingModel is null)
            return;
        var model = CatalogFiles.SelectedItem as CatalogModel;
        var row = CatalogVariant.SelectedItem as CatalogRow;
        var query = CatalogSearch.Text.Trim();
        var checking = model?.Repository is { } repository && pendingCatalogLookups.ContainsKey(repository);
        LoadMoreCatalog.IsEnabled = !resolvingCatalog && !offlineCatalog && (query.Length == 0
            ? !browsedOnline || browseNextPage is not null : Equal(hubQuery, query) && hubNextPage is not null);
        RefreshGguf.Visibility = model?.Repository is not null && !(Equal(hubQuery, query) &&
            HuggingFaceCatalog.IsDirectLookup(query) && HuggingFaceCatalog.RepositoryLookup(query) is null)
            ? Visibility.Visible : Visibility.Collapsed;
        RefreshGguf.IsEnabled = model?.Repository is not null && !resolvingCatalog && !checking;
        CatalogVariant.Visibility = row is null ? Visibility.Collapsed : Visibility.Visible;
        DownloadModel.IsEnabled = !resolvingCatalog && row is { ChatRole: true } &&
            (row.Entry.Remote is not null || row.Entry.StarterRepository is not null);
        DownloadModel.Content = row is not null && FindInstalled(row.Entry) is not null ? "Load" : "Download";
        ImportMatchingModel.IsEnabled = row is { ChatRole: true };
        PublisherPage.IsEnabled = model?.Repository is not null || row is not null && ModelLibrary.TryGetPublisherUrl(row.Entry, out _);
        if (row is null)
        {
            CatalogDetail.Text = model?.Repository is { } repo ? checking ? "Checking available GGUF files…" :
                refreshedHubFiles.ContainsKey(repo) ? "This repository has no files matching the selected GGUF type." :
                "Select Refresh GGUF to check available quantizations and sizes." : "";
            CatalogDetail.ToolTip = null;
            return;
        }
        var entry = row.Entry;
        var estimateBasis = entry.CacheBytesPerToken > 0
            ? "RAM estimate includes weights, context cache and 256 MiB overhead."
            : "RAM estimate uses file size and 256 MiB overhead. Context memory varies by model and context length.";
        CatalogDetail.Text = (entry.FeaturedExternalRepository is not null ? Join(entry.Publisher, row.Summary, entry.License) :
            Join($"{entry.Publisher} {entry.Version}", entry.ReleaseDate?.ToString("MMM yyyy"), entry.License, entry.FileName)) + Environment.NewLine +
            (entry.Capabilities ?? "Capabilities are declared by the catalog publisher.");
        if (row.ChatRole)
            CatalogDetail.Text += Environment.NewLine + Join(entry.Dependencies, row.Fit, $"System RAM budget {Size(memoryBudget)}") +
                Environment.NewLine + estimateBasis;
        CatalogDetail.ToolTip = $"{CatalogDetail.Text}{Environment.NewLine}{entry.PublisherUrl}";
    }

    private void SearchHub_Click(object sender, RoutedEventArgs e) => StartCatalogAction(() => SearchHubAsync(more: false));

    private void CatalogOrder_Click(object sender, RoutedEventArgs e)
    {
        practicalFirst = !practicalFirst;
        CatalogOrder.Content = practicalFirst ? "Practical first" : "Popular first";
        CatalogOrder.ToolTip = practicalFirst ? "Switch to Popular first" : "Switch to Practical first";
        RenderCatalog();
    }

    private void LoadMoreCatalog_Click(object sender, RoutedEventArgs e) => StartCatalogAction(() => SearchHubAsync(more: true));

    private void OfflineCatalog_Click(object sender, RoutedEventArgs e)
    {
        offlineCatalog = !offlineCatalog;
        OfflineCatalog.Content = offlineCatalog ? "Explore online" : "Offline catalog";
        RenderCatalog();
    }

    private void RefreshGguf_Click(object sender, RoutedEventArgs e)
    {
        if (CatalogFiles.SelectedItem is CatalogModel { Repository: { } repository })
            StartCatalogAction(() => RefreshSelectedGgufAsync(repository));
    }

    private void HubSearch_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;
        e.Handled = true;
        StartCatalogAction(() => SearchHubAsync(more: false));
    }

    private void DownloadModel_Click(object sender, RoutedEventArgs e)
    {
        if (CatalogVariant.SelectedItem is CatalogRow { ChatRole: true } row)
            StartCatalogAction(() => DownloadModelAsync(row.Entry));
    }

    private void StartCatalogAction(Func<Task> run)
    {
        if (!resolvingCatalog && !lifetime.IsCancellationRequested)
            catalogTask = RunCatalogActionAsync(run);
    }

    private async Task RunCatalogActionAsync(Func<Task> run)
    {
        resolvingCatalog = true;
        SearchHub.IsEnabled = false;
        UpdateCatalogActions();
        try { await run(); }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception error) when (Expected(error) || error is HttpRequestException or OperationCanceledException)
        {
            ShowStatus(error is HttpRequestException or OperationCanceledException
                ? "Could not reach Hugging Face or access this model. Check the connection and try again."
                : error.Message);
        }
        finally
        {
            resolvingCatalog = false;
            SearchHub.IsEnabled = true;
            UpdateCatalogActions();
        }
    }

    private async Task SearchHubAsync(bool more)
    {
        if (library is null)
            return;
        var query = CatalogSearch.Text.Trim();
        IEnumerable<string> lookups = [];
        ShowStatus("Searching Hugging Face…");
        if (query.Length == 0)
        {
            var page = await hub.ListAsync(query, more ? browseNextPage : null, lifetime.Token);
            var practical = ModelLibrary.PracticalRepositories;
            var excluded = practical.Concat(ModelLibrary.AbliteratedRepositories).Append(ModelLibrary.ErgoRepository);
            var candidates = page.Repositories.Except(excluded, StringComparer.OrdinalIgnoreCase).ToArray();
            if (more && !browsedOnline && page.NextPage is { } next &&
                !candidates.Except(browseRepositories, StringComparer.OrdinalIgnoreCase).Any())
            {
                page = await hub.ListAsync(query, next, lifetime.Token);
                candidates = page.Repositories.Except(excluded, StringComparer.OrdinalIgnoreCase).ToArray();
            }
            browseRepositories = (more ? browseRepositories.Concat(candidates).Distinct(StringComparer.OrdinalIgnoreCase) :
                candidates.Concat(ModelLibrary.PopularRepositories.Where(repository => !Equal(repository, ModelLibrary.ErgoRepository)))
                    .Distinct(StringComparer.OrdinalIgnoreCase).Take(ModelLibrary.PopularRepositories.Count - 1)
                    .Append(ModelLibrary.ErgoRepository)).ToArray();
            browseNextPage = page.NextPage;
            lookups = browsedOnline && more ? candidates : candidates.Concat(browseRepositories);
            if (CatalogCompatibility.SelectedIndex == 5)
                lookups = lookups.Concat(ModelLibrary.AbliteratedRepositories);
            browsedOnline = true;
        }
        else if (HuggingFaceCatalog.IsDirectLookup(query))
        {
            if (HuggingFaceCatalog.RepositoryLookup(query) is { } repository)
            {
                if (Equal(repository, ModelLibrary.ErgoRepository))
                    hubMatches = library.Catalog.Where(entry => Equal(entry.FeaturedExternalRepository, repository)).ToArray();
                else if (await RefreshCatalogRepositoryAsync(repository))
                    hubMatches = refreshedHubFiles[repository];
                else
                {
                    lifetime.Token.ThrowIfCancellationRequested();
                    throw new HttpRequestException("Could not refresh the model repository.");
                }
            }
            else
                hubMatches = await hub.SearchAsync(query, lifetime.Token);
            hubNextPage = null;
            hubQuery = query;
        }
        else
        {
            var page = await hub.ListAsync(query, more ? hubNextPage : null, lifetime.Token);
            hubRepositories = (more ? hubRepositories.Concat(page.Repositories) : page.Repositories)
                .Concat(Contains(ModelLibrary.ErgoRepository, query) ? [ModelLibrary.ErgoRepository] : Array.Empty<string>())
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            hubNextPage = page.NextPage;
            hubQuery = query;
            lookups = page.Repositories;
        }
        lifetime.Token.ThrowIfCancellationRequested();
        offlineCatalog = false;
        OfflineCatalog.Content = "Offline catalog";
        RefreshCatalogFilters();
        ShowStatus(CatalogFiles.Items.Count == 0 ? "No models match this search." : "");
        QueueCatalogLookups(lookups);
    }

    private (string Path, string Hash)? FindInstalled(ModelCatalogEntry entry)
    {
        var hash = entry.Remote?.Sha256 ?? entry.Sha256;
        var completed = library?.Transfers.FirstOrDefault(copy => copy.State == ModelCopyState.Completed &&
            copy.Remote is not null && copy.Sha256 is not null && File.Exists(copy.DestinationPath) &&
            (entry.Remote == copy.Remote || hash is not null && Equal(hash, copy.Sha256)));
        if (completed is not null)
            return (completed.DestinationPath, completed.Sha256!);
        var model = models.FirstOrDefault(model => model.State == LocalModelState.Available &&
            Equal(Path.GetFileName(model.Path), entry.FileName) && model.SizeBytes == entry.SizeBytes);
        return model is not null && hash is not null ? (model.Path, hash) : null;
    }

    private async Task DownloadModelAsync(ModelCatalogEntry entry)
    {
        if (library is not { } service)
            return;
        if (FindInstalled(entry) is { } installed &&
            await ModelLibrary.VerifyInstalledAsync(installed.Path, installed.Hash, lifetime.Token))
        {
            await selectModel(installed.Path);
            return;
        }
        var remote = entry.Remote;
        if (remote is null && entry.StarterRepository is { } repository)
        {
            ShowStatus("Checking the model file on Hugging Face…");
            var matching = await hub.ReadRepositoryAsync(repository, lifetime.Token, exactFile: entry.FileName);
            remote = matching.SingleOrDefault(entry => entry.IsStandalone)?.Remote;
            if (remote is null || remote.Size != entry.SizeBytes ||
                remote.Sha256 is not null && !Equal(remote.Sha256, entry.Sha256))
                throw new InvalidDataException("The featured file has changed. Search Hugging Face for its current revision.");
            remote = remote with { Sha256 = entry.Sha256 };
        }
        if (remote is null)
            return;
        lifetime.Token.ThrowIfCancellationRequested();
        var transfer = service.QueueDownload(remote);
        ModelTabs.SelectedIndex = 2;
        RenderTransfers(transfer.Id);
        if (activeTransfer is null)
            await StartTransferAsync(transfer.Id);
        else
            ShowStatus("Download queued. Select it and choose Start after the active transfer finishes.");
    }

    private void ImportCatalog_Click(object sender, RoutedEventArgs e)
    {
        if (library is not { } service)
            return;
        var dialog = new OpenFileDialog { Title = "Import an offline model catalog", Filter = "Catalog JSON (*.json)|*.json", CheckFileExists = true };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true)
            return;
        Run(() =>
        {
            var count = service.ImportCatalog(dialog.FileName);
            RefreshCatalogFilters();
            ShowStatus($"Imported {count:N0} catalog {(count == 1 ? "entry" : "entries")}.");
        });
    }

    private void Publisher_Click(object sender, RoutedEventArgs e) => Run(() =>
    {
        if (CatalogFiles.SelectedItem is CatalogModel { Repository: { } repository })
            Process.Start(new ProcessStartInfo($"https://huggingface.co/{repository}") { UseShellExecute = true })?.Dispose();
        else if (CatalogVariant.SelectedItem is CatalogRow row && ModelLibrary.TryGetPublisherUrl(row.Entry, out var url))
            Process.Start(new ProcessStartInfo(url!.AbsoluteUri) { UseShellExecute = true })?.Dispose();
    });

    private async void ImportMatching_Click(object sender, RoutedEventArgs e)
    {
        if (CatalogVariant.SelectedItem is not CatalogRow { ChatRole: true } row ||
            ChooseGguf($"Choose {row.Entry.FileName}") is not { } path)
            return;
        await RunAsync(async () =>
        {
            if (row.Entry.Sha256 is null && (!Equal(Path.GetFileName(path), row.Entry.FileName) ||
                new FileInfo(path).Length != row.Entry.SizeBytes))
                throw new InvalidDataException("Choose the catalog entry's matching filename and file size.");
            await QueueCopyAsync(path, row.Entry.Sha256);
        });
    }

    private async void Copy_Click(object sender, RoutedEventArgs e)
    {
        if (ChooseGguf("Copy a GGUF into managed storage") is { } path)
            await RunAsync(() => QueueCopyAsync(path, null));
    }

    private async Task QueueCopyAsync(string path, string? expectedSha256)
    {
        if (library is not { } service)
            return;
        var copy = await Task.Run(() => service.QueueCopy(path, expectedSha256), lifetime.Token);
        ModelTabs.SelectedIndex = 2;
        RenderTransfers(copy.Id);
        if (activeTransfer is null)
            await StartTransferAsync(copy.Id);
        else
            ShowStatus("Copy queued. Select it and choose Start after the active copy finishes.");
    }

    private Task StartTransferAsync(Guid id)
    {
        if (library is not { } service || activeTransfer is not null || lifetime.IsCancellationRequested)
            return Task.CompletedTask;
        transferTask = TransferAsync(service, id);
        return transferTask;
    }

    private async Task TransferAsync(ModelLibrary service, Guid id)
    {
        using var token = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        transferCancellation = token;
        activeTransfer = id;
        cancelTransferRequested = false;
        CopyProgress.IsIndeterminate = true;
        CopyPercentage.Visibility = Visibility.Collapsed;
        ShowStatus("Checking the source GGUF…");
        RenderTransfers(id);
        var downloading = service.Transfers.Any(copy => copy.Id == id && copy.Remote is not null);
        try
        {
            var updates = new Progress<ModelCopyProgress>(progress =>
            {
                if (activeTransfer != id)
                    return;
                var knownSize = progress.TotalBytes > 0;
                CopyProgress.IsIndeterminate = !knownSize || progress.State is ModelCopyState.CheckingSource or ModelCopyState.Verifying;
                CopyProgress.Value = knownSize ? Math.Clamp(100d * progress.BytesCopied / progress.TotalBytes, 0, 100) : 0;
                CopyPercentage.Visibility = knownSize ? Visibility.Visible : Visibility.Collapsed;
                CopyPercentage.Text = $"{Math.Floor(CopyProgress.Value):0}%";
                ShowStatus(progress.State switch
                {
                    ModelCopyState.CheckingSource => "Checking the source GGUF…",
                    ModelCopyState.Verifying => "Verifying the GGUF file…",
                    _ => $"{(downloading ? "Downloaded" : "Copied")} {Size(progress.BytesCopied)} of {Size(progress.TotalBytes)}"
                });
            });
            var copy = await Task.Run(() => service.RunCopyAsync(id, updates, token.Token));
            if (lifetime.IsCancellationRequested)
                return;
            if (cancelTransferRequested && copy.State is not ModelCopyState.Completed)
            {
                service.CancelCopy(id);
                ShowStatus("Copy cancelled.");
            }
            else if (copy.State == ModelCopyState.Completed)
            {
                var registered = registerPath(copy.DestinationPath);
                await RefreshAsync();
                ShowStatus(registered ? "Model verified and added to the library." :
                    "Model verified. Rescan the library to retry saving its chat picker link.");
                if (downloading && !lifetime.IsCancellationRequested)
                {
                    ModelTabs.SelectedIndex = 0;
                    if (ModelFiles.Items.OfType<ModelRow>().FirstOrDefault(row => SamePath(row.Model.Path, copy.DestinationPath)) is { } row)
                    {
                        ModelFiles.SelectedItem = row;
                        ModelFiles.ScrollIntoView(row);
                    }
                    openLibrary?.Invoke();
                }
            }
            else
                ShowStatus(copy.State == ModelCopyState.Paused ? "Transfer paused. Resume it from Transfers." : copy.Error ?? "The transfer failed.");
        }
        catch (Exception error) when (Expected(error))
        {
            ShowStatus(error.Message);
        }
        finally
        {
            transferCancellation = null;
            activeTransfer = null;
            CopyProgress.IsIndeterminate = false;
            CopyProgress.Value = 0;
            CopyPercentage.Visibility = Visibility.Collapsed;
            if (!lifetime.IsCancellationRequested)
                RenderTransfers();
        }
    }

    private void RenderTransfers(Guid? select = null)
    {
        if (library is not { } service)
            return;
        var prior = select ?? (TransferFiles.SelectedItem as TransferRow)?.Copy.Id;
        var rows = service.Transfers.Select(copy => new TransferRow(copy, copy.Id == activeTransfer)).ToArray();
        TransferFiles.ItemsSource = rows;
        TransferFiles.SelectedItem = rows.FirstOrDefault(row => row.Copy.Id == prior) ?? rows.FirstOrDefault();
        TransfersEmpty.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ClearTransfers.IsEnabled = rows.Any(row => row.Copy.State is ModelCopyState.Completed or ModelCopyState.Cancelled);
        UpdateTransferActions();
    }

    private void Transfer_Changed(object sender, SelectionChangedEventArgs e) => UpdateTransferActions();

    private void UpdateTransferActions()
    {
        if (ResumeTransfer is null)
            return;
        var row = TransferFiles.SelectedItem as TransferRow;
        PauseTransfer.IsEnabled = row is { Active: true } && transferCancellation?.IsCancellationRequested == false;
        ResumeTransfer.IsEnabled = activeTransfer is null && row?.Copy.State is ModelCopyState.Paused or ModelCopyState.Failed or ModelCopyState.Queued;
        ResumeTransfer.Content = row?.Copy.State switch { ModelCopyState.Failed => "Retry", ModelCopyState.Queued => "Start", _ => "Resume" };
        CancelTransfer.IsEnabled = row is { Copy.State: not (ModelCopyState.Completed or ModelCopyState.Cancelled) };
        OpenTransfer.IsEnabled = row is not null;
        TransferDetail.Text = row is null ? "" :
            $"{row.Copy.DestinationPath}{Environment.NewLine}{Join(row.Copy.Error, row.Summary)}";
        TransferDetail.ToolTip = TransferDetail.Text;
    }

    private async void Resume_Click(object sender, RoutedEventArgs e)
    {
        if (TransferFiles.SelectedItem is TransferRow row)
            await StartTransferAsync(row.Copy.Id);
    }

    private void Pause_Click(object sender, RoutedEventArgs e)
    {
        transferCancellation?.Cancel();
        UpdateTransferActions();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => Run(() =>
    {
        if (TransferFiles.SelectedItem is not TransferRow row || library is not { } service)
            return;
        if (row.Active)
        {
            cancelTransferRequested = true;
            transferCancellation?.Cancel();
            UpdateTransferActions();
            return;
        }
        service.CancelCopy(row.Copy.Id);
        RenderTransfers(row.Copy.Id);
        ShowStatus("Copy cancelled.");
    });

    private void ClearTransfers_Click(object sender, RoutedEventArgs e) => Run(() =>
    {
        library?.ClearFinished();
        RenderTransfers();
        ShowStatus("");
    });

    private void OpenTransfer_Click(object sender, RoutedEventArgs e) => Run(() =>
    {
        if (TransferFiles.SelectedItem is TransferRow row && Path.GetDirectoryName(row.Copy.DestinationPath) is { } folder)
            OpenFolder(folder);
    });

    private string? ChooseGguf(string title)
    {
        var dialog = new OpenFileDialog { Title = title, Filter = "GGUF models (*.gguf)|*.gguf", CheckFileExists = true };
        return dialog.ShowDialog(Window.GetWindow(this)) == true ? dialog.FileName : null;
    }

    private string? ChooseFolder(string title)
    {
        var dialog = new OpenFolderDialog { Title = title };
        return dialog.ShowDialog(Window.GetWindow(this)) == true ? dialog.FolderName : null;
    }

    internal static void OpenFolder(string path)
    {
        if (!Directory.Exists(path))
            throw new DirectoryNotFoundException("Reconnect the drive or choose an available model folder.");
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();
    }

    private void ShowStatus(string message)
    {
        LibraryStatus.Text = message;
        LibraryStatus.Visibility = string.IsNullOrWhiteSpace(message) ? Visibility.Collapsed : Visibility.Visible;
        LibraryStatus.ToolTip = message;
    }

    private void Run(Action action)
    {
        try { action(); }
        catch (Exception error) when (Expected(error)) { ShowStatus(error.Message); }
    }

    private async Task RunAsync(Func<Task> action)
    {
        try { await action(); }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception error) when (Expected(error)) { ShowStatus(error.Message); }
    }

    private static bool Expected(Exception error) => error is IOException or UnauthorizedAccessException or
        InvalidDataException or InvalidOperationException or JsonException or ArgumentException or Win32Exception;

    private static void Populate(ComboBox combo, string[] items)
    {
        var prior = combo.SelectedItem as string;
        combo.ItemsSource = items;
        combo.SelectedItem = items.FirstOrDefault(item => Equal(item, prior)) ?? items[0];
    }

    private static IEnumerable<string> Names(IEnumerable<string> values) => values
        .Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.OrdinalIgnoreCase)
        .OrderBy(value => value, StringComparer.CurrentCultureIgnoreCase);

    private static bool SamePath(string? left, string? right) => left is not null && Equal(left, right);

    private static bool Equal(string? left, string? right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static bool Contains(string value, string query) => value.Contains(query, StringComparison.OrdinalIgnoreCase);

    private static bool SizeMatches(long bytes, int selection) => selection switch
    {
        1 => bytes > 0 && bytes < 2 * Gib,
        2 => bytes >= 2 * Gib && bytes < 8 * Gib,
        3 => bytes >= 8 * Gib,
        _ => true
    };

    private static string Size(long bytes) => bytes >= Gib ? $"{bytes / (double)Gib:0.##} GiB" : $"{bytes / (1024d * 1024):0.##} MiB";

    private static string Join(params string?[] values) => string.Join(" · ", values.Where(value => !string.IsNullOrWhiteSpace(value)));

    private sealed record ModelFolder(string Path, string Label);

    private sealed record ModelRow(LocalModelFile Model, bool Loaded)
    {
        public string Summary => Join(Model.Role, Model.Architecture, Model.Quantization, Model.SizeBytes > 0 ? Size(Model.SizeBytes) : "");
        public string State => Loaded ? "Loaded" : Model.State.ToString();
    }

    private sealed record CatalogModel(string Key, string? Repository, string Name, string Publisher, CatalogRow[] Variants,
        int KnownFiles, string? Section)
    {
        public string Summary => Join(Section == "Popular" && Equal(Key, ModelLibrary.ErgoRepository)
            ? $"Popular #{ModelLibrary.ErgoPopularPosition}" : Section, Publisher, Variants.FirstOrDefault()?.Summary);
    }

    private sealed record CatalogRow(ModelCatalogEntry Entry, long Budget)
    {
        public bool ChatRole => Entry.IsStandalone;
        public GgufKind Kind => Entry.Kind ?? (ChatRole ? GgufKind.Standalone : Entry.Remote is null ? GgufKind.OtherModel : GgufKind.Unverified);
        public long Estimate => ChatRole ? Entry.EstimateMemoryBytes(EstimateContext) : long.MaxValue;
        public string Summary => Entry.FeaturedExternalRepository is not null ? $"{Entry.Quantization} Safetensors · {Entry.SizeBytes / 1_000_000_000L} GB" :
            Join(Kind == GgufKind.Unverified ? "Unverified" : Entry.Role, Entry.IsAbliterated ? "Abliterated" : null,
            Entry.Quantization, Size(Entry.SizeBytes),
            ChatRole ? Fit : null);
        public string VariantLabel => Entry.FeaturedExternalRepository is not null ? Summary :
            Join(Kind == GgufKind.Unverified ? "Unverified" : Entry.Role, Entry.Quantization, Size(Entry.SizeBytes), Entry.FileName);
        public string Fit => Entry.CacheBytesPerToken > 0
            ? $"~{Size(Estimate)} RAM at {EstimateContext:N0} tokens ({(Estimate <= Budget ? "within" : "above")} budget)"
            : $"~{Size(Estimate)} RAM before context{(Estimate > Budget ? " (above budget)" : "")}";
    }

    private sealed record TransferRow(ModelCopy Copy, bool Active)
    {
        public string Name => Path.GetFileName(Copy.Remote?.Path ?? Copy.SourcePath);
        public string Summary => Join(Active ? "Active" : Copy.State.ToString(), Size(Copy.SizeBytes),
            Copy is { State: ModelCopyState.Paused or ModelCopyState.Failed, BytesCopied: > 0 } ? $"{Size(Copy.BytesCopied)} staged" : "",
            Copy.State == ModelCopyState.Completed ? Copy.Remote is { Sha256: null } ? "GGUF validated" : "SHA-256 verified" : "");
    }
}
