using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace Arcanum.Desktop;

public partial class MainWindow
{
    private WorkspaceTab? contextTab;
    private bool workspaceShown;
    private bool workspaceFullView;
    private int chatSelectionVersion;
    private BrowserAddressHistory? browserAddressHistory;
    private BrowserBookmarks? browserBookmarks;
    private BrowserAddressHistory AddressHistory => browserAddressHistory ??= new(DataDirectory);
    private BrowserBookmarks Bookmarks => browserBookmarks ??= new(DataDirectory);

    private WorkspaceTab? ActiveWorkspaceTab => (WorkspaceTabs.SelectedItem as ListBoxItem)?.Tag as WorkspaceTab;

    private bool HandleWorkspaceShortcut(Key key, ModifierKeys modifiers)
    {
        if (IsTemporaryChat)
            return false;
        if (key == Key.T && modifiers == ModifierKeys.Control)
            NewWorkspaceTab_Click(this, new RoutedEventArgs());
        else if (key == Key.B && modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
            WorkspaceToggle_Click(this, new RoutedEventArgs());
        else if (key == Key.F && modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && workspaceShown)
            WorkspaceFullView_Click(this, new RoutedEventArgs());
        else
            return false;
        return true;
    }

    private void WorkspaceToggle_Click(object sender, RoutedEventArgs e)
    {
        if (WorkspaceTabs.Items.Count == 0)
        {
            NewWorkspaceTab_Click(sender, e);
            return;
        }
        workspaceShown = !workspaceShown;
        if (!workspaceShown)
            workspaceFullView = false;
        RefreshWorkspace();
        if (workspaceShown)
            WorkspaceTabs.Focus();
        else
            Composer.Focus();
    }

    private void NewWorkspaceTab_Click(object sender, RoutedEventArgs e)
    {
        WorkspaceTab? tab = null;
        var start = new WorkspaceStartView(
            uri => OpenBrowserTab(uri, tab),
            path => OpenFileTab(path, tab),
            anchor => ChooseTeamWorkspace(anchor, tab),
            () => OpenWorkspaceTerminal(tab), AddressHistory, Bookmarks);
        start.StartBrowserOptionsMenu.Style = (Style)FindResource("ChatContextMenu");
        start.ComposerVisibilityChanged += RefreshWorkspace;
        start.ExtensionsRequested += OpenBrowserExtensionsSettings;
        ConfigureBrowserExtensionToolbar(start.ExtensionToolbar);
        tab = AddWorkspaceTab("New tab", start);
        SelectWorkspaceTab(tab);
        start.FocusInput();
    }

    private void OpenChatTerminal_Click(object sender, RoutedEventArgs e)
    {
        ShowPage(ChatView);
        OpenWorkspaceTerminal();
    }

    private void OpenWorkspaceTerminal(WorkspaceTab? launcher = null)
    {
        var terminal = new WorkspaceTerminalView(GetChatFolder(), desktopPreferences.UseCommandPrompt);
        var tab = OpenWorkspacePage("Terminal", terminal, launcher);
        SelectWorkspaceTab(tab);
        terminal.Start();
    }

    private WorkspaceTab AddWorkspaceTab(string title, FrameworkElement page)
    {
        var tab = new WorkspaceTab(page);
        tab.Item.Content = tab.Title;
        tab.Item.Tag = tab;
        SetWorkspaceTitle(tab, title);
        page.Visibility = Visibility.Collapsed;
        if (!WorkspacePages.Children.Contains(page))
            WorkspacePages.Children.Add(page);
        WorkspaceTabs.Items.Add(tab.Item);
        return tab;
    }

    private WorkspaceTab OpenWorkspacePage(string title, FrameworkElement page, WorkspaceTab? launcher)
    {
        if (launcher is null)
            return AddWorkspaceTab(title, page);
        WorkspacePages.Children.Remove(launcher.Page);
        launcher.Page = page;
        SetWorkspaceTitle(launcher, title);
        WorkspacePages.Children.Add(page);
        return launcher;
    }

    private static void SetWorkspaceTitle(WorkspaceTab tab, string title)
    {
        tab.Title.Text = title;
        tab.Item.ToolTip = title;
        AutomationProperties.SetName(tab.Item, title);
    }

    private void SelectWorkspaceTab(WorkspaceTab tab)
    {
        workspaceShown = true;
        WorkspaceTabs.SelectedItem = tab.Item;
        WorkspaceTabs.ScrollIntoView(tab.Item);
        RefreshWorkspace();
    }

    private void WorkspaceTabs_SelectionChanged(object sender, SelectionChangedEventArgs e) => RefreshWorkspace();

    private void WorkspaceFullView_Click(object sender, RoutedEventArgs e)
    {
        workspaceFullView = !workspaceFullView;
        RefreshWorkspace();
    }

    private void RefreshWorkspace()
    {
        var active = ActiveWorkspaceTab;
        var show = workspaceShown && active is not null;
        var full = show && workspaceFullView;
        var onStartPage = active?.Page is WorkspaceStartView;
        WorkspacePane.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        WorkspacePane.SetResourceReference(Border.BackgroundProperty, onStartPage ? "WorkspaceStartTint" : "Sidebar");
        WorkspacePane.CornerRadius = new CornerRadius(16);
        WorkspacePane.Margin = new Thickness(5);
        WorkspacePane.BorderThickness = new Thickness(1);
        WorkspaceColumn.MaxWidth = active == contextTab ? 292 : 440;
        WorkspaceColumn.Width = show && !full ? new GridLength(2, GridUnitType.Star) : new GridLength(0);
        Grid.SetColumn(WorkspacePane, full ? 0 : 1);
        Grid.SetColumnSpan(WorkspacePane, full ? 2 : 1);
        var teamFull = full && active?.Page is TeamWorkspaceView;
        Grid.SetRowSpan(WorkspacePane, teamFull || !full ? 2 : 1);
        TranscriptSurface.Visibility = full ? Visibility.Hidden : Visibility.Visible;
        Grid.SetColumnSpan(ComposerSurface, full ? 2 : 1);
        var composerHidden = active?.Page is BrowserTabView { ComposerHidden: true } or WorkspaceStartView { ComposerHidden: true };
        ComposerSurface.Visibility = teamFull || show && composerHidden
            ? Visibility.Collapsed : Visibility.Visible;
        foreach (FrameworkElement page in WorkspacePages.Children)
            page.Visibility = page == active?.Page ? Visibility.Visible : Visibility.Collapsed;
        SetWorkspaceControlLabel(WorkspaceToggleButton, show ? "Hide tabs" : "Show tabs", "Ctrl+Shift+B");
        SetWorkspaceControlLabel(WorkspaceFullViewButton, full ? "Exit full view" : "Full view", "Ctrl+Shift+F");
    }

    private static void SetWorkspaceControlLabel(Button button, string label, string shortcut)
    {
        button.ToolTip = $"{label} ({shortcut})";
        AutomationProperties.SetName(button, label);
    }

    private void WorkspaceCloseTab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { TemplatedParent: ListBoxItem { Tag: WorkspaceTab tab } item })
            return;
        var restoreFocus = tab == ActiveWorkspaceTab || item.IsKeyboardFocusWithin;
        if (tab == contextTab)
            CloseContext();
        else
            RemoveWorkspaceTab(tab);
        if (restoreFocus)
            (ActiveWorkspaceTab?.Item as FrameworkElement ?? Composer).Focus();
    }

    private void RemoveWorkspaceTab(WorkspaceTab tab, bool deletingProject = false)
    {
        if (!deletingProject && tab.Page is ArtifactEditorView editor && !editor.ConfirmClose())
            return;
        var index = WorkspaceTabs.Items.IndexOf(tab.Item);
        if (tab == ActiveWorkspaceTab && WorkspaceTabs.Items.Count > 1)
            WorkspaceTabs.SelectedIndex = index == 0 ? 1 : index - 1;
        WorkspaceTabs.Items.Remove(tab.Item);
        tab.Page.Visibility = Visibility.Collapsed;
        if (tab.Page != ContextInspector)
            WorkspacePages.Children.Remove(tab.Page);
        if (tab.Page is ProjectResearchView research)
            _ = FinishDetachedProjectJobAsync(research.JobCompletion);
        if (tab.Page is TeamWorkspaceView team)
            _ = FinishDetachedProjectJobAsync(team.StopAsync());
        if (tab.Page is ProjectToolsView tools)
            tools.Cancel();
        (tab.Page as IDisposable)?.Dispose();
        if (WorkspaceTabs.Items.Count == 0)
            workspaceShown = workspaceFullView = false;
        RefreshWorkspace();
    }

    private void DisposeWorkspace()
    {
        foreach (var start in WorkspacePages.Children.OfType<WorkspaceStartView>())
            start.ClearSearchInput();
        foreach (var page in WorkspacePages.Children.OfType<IDisposable>())
            page.Dispose();
    }

    private void OpenBrowserTab(Uri uri, WorkspaceTab? launcher)
    {
        if (closing)
            return;
        var browser = new BrowserTabView(GetBrowserEnvironmentAsync, AddressHistory, Bookmarks)
        {
            ComposerHidden = launcher?.Page is WorkspaceStartView { ComposerHidden: true }
        };
        browser.SetAccess(desktopPreferences.AllowModelBrowser, desktopPreferences.BrowserDevTools);
        browser.BrowserOptionsMenu.Style = (Style)FindResource("ChatContextMenu");
        var tab = OpenWorkspacePage(uri.Host, browser, launcher);
        if (desktopPreferences.ExpandContent)
            workspaceFullView = true;
        browser.TitleChanged += title => SetWorkspaceTitle(tab, title);
        browser.OpenInNewTab += address => OpenBrowserTab(address, null);
        browser.ExtensionsRequested += OpenBrowserExtensionsSettings;
        ConfigureBrowserExtensionToolbar(browser.ExtensionToolbar);
        browser.TranslateSelectionRequested += text => ShowBrowserTranslation(browser, text);
        browser.ChromeStoreInstallRequested += async (id, version) => await InstallChromeStoreExtensionAsync(browser, id, version);
        browser.ComposerVisibilityChanged += RefreshWorkspace;
        browser.AskArcanum += async wholePage =>
        {
            var version = chatSelectionVersion;
            var conversation = selected?.Id;
            var excerpt = wholePage ? await browser.ReadPageAsync() : await browser.ReadSelectionAsync();
            if (excerpt is null || closing)
                return;
            if (version != chatSelectionVersion || conversation != selected?.Id || !ChatView.IsVisible ||
                !workspaceShown || ActiveWorkspaceTab != tab)
            {
                browser.ShowStatus("The active chat changed. Select the excerpt again.");
                return;
            }
            var quote = QuoteBrowserPage(excerpt);
            var separator = Composer.Text.Length == 0 ? "" : "\n\n";
            browser.ComposerHidden = false;
            RefreshWorkspace();
            Composer.AppendText($"{separator}{quote}\n\n");
            Composer.CaretIndex = Composer.Text.Length;
            Composer.Focus();
            browser.ShowStatus("Excerpt added to your draft.");
        };
        SelectWorkspaceTab(tab);
        browser.Open(uri);
    }

    private static string QuoteBrowserPage(BrowserExcerpt excerpt) =>
        $"Source: {excerpt.Title}\n{excerpt.Url}\n" +
        string.Join("\n", excerpt.Text.Split('\n').Select(line => $"> {line}"));

    private async Task<string> IncludeActiveBrowserPageAsync(string prompt, CancellationToken token)
    {
        if (!desktopPreferences.AllowModelBrowser || !desktopPreferences.UseBrowserSiteTools ||
            !workspaceShown || ActiveWorkspaceTab?.Page is not BrowserTabView browser ||
            prompt.StartsWith("Source: ", StringComparison.Ordinal) || prompt.Contains("\nSource: ", StringComparison.Ordinal))
            return prompt;
        var excerpt = await browser.ReadPageAsync().WaitAsync(token);
        return excerpt is not null && desktopPreferences.AllowModelBrowser && desktopPreferences.UseBrowserSiteTools &&
            ActiveWorkspaceTab?.Page == browser && workspaceShown
            ? $"{prompt}\n\n{QuoteBrowserPage(excerpt)}" : prompt;
    }

    private void OpenFileTab(string path, WorkspaceTab? launcher, bool forChat = false)
    {
        if (!forChat && desktopPreferences.OpenFilesInWindows &&
            Path.GetExtension(path).ToLowerInvariant() is ".txt" or ".md" or ".csv" or ".json" or ".png" or ".jpg" or ".jpeg" or ".bmp" &&
            TryOpenFromDesktop(path))
            return;
        var panel = new DockPanel { Margin = new Thickness(8, 3, 8, 8) };
        var toolbar = new DockPanel { Margin = new Thickness(0, 0, 0, 7) };
        var save = new Button
        {
            Content = "Save as…", Padding = new Thickness(6, 3, 6, 3), Margin = new Thickness(6, 0, 0, 0)
        };
        DockPanel.SetDock(save, Dock.Right);
        toolbar.Children.Add(save);
        if (Path.GetExtension(path).ToLowerInvariant() is ".txt" or ".md" or ".csv" or ".json" or ".png" or ".jpg" or ".jpeg" or ".bmp")
        {
            var open = new Button { Content = "Open with Windows", Margin = new Thickness(0, 0, 6, 0) };
            open.Click += (_, _) => TryOpenFromDesktop(path);
            DockPanel.SetDock(open, Dock.Right);
            toolbar.Children.Add(open);
        }
        toolbar.Children.Add(new TextBlock
        {
            Text = Path.GetFileName(path), ToolTip = path, TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        });
        DockPanel.SetDock(toolbar, Dock.Top);
        panel.Children.Add(toolbar);
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 4, 0, 0) };
        DockPanel.SetDock(status, Dock.Bottom);
        panel.Children.Add(status);
        var preview = CreateFilePreview(path);
        if (forChat && preview is TextBox textPreview)
        {
            var insert = new Button { Content = "Add to chat draft", Margin = new Thickness(0, 0, 6, 0) };
            DockPanel.SetDock(insert, Dock.Right);
            toolbar.Children.Insert(1, insert);
            insert.Click += (_, _) =>
            {
                const int draftLimit = 8_000;
                var text = textPreview.SelectionLength > 0 ? textPreview.SelectedText : textPreview.Text;
                if (text.Length > draftLimit)
                {
                    status.Text = "Select an excerpt of up to 8,000 characters to add to the draft.";
                    status.Visibility = Visibility.Visible;
                    return;
                }
                AppendMediaDraft($"File: {Path.GetFileName(path)}\n{text}");
            };
        }
        panel.Children.Add(preview);
        save.Click += (_, _) =>
        {
            var dialog = new SaveFileDialog { FileName = Path.GetFileName(path), OverwritePrompt = true };
            if (dialog.ShowDialog(this) != true || string.Equals(path, dialog.FileName, StringComparison.OrdinalIgnoreCase))
                return;
            try
            {
                File.Copy(path, dialog.FileName, overwrite: true);
                status.Text = "Copy saved.";
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                status.Text = error.Message;
            }
            status.Visibility = Visibility.Visible;
        };
        if (desktopPreferences.ExpandContent)
            workspaceFullView = true;
        SelectWorkspaceTab(OpenWorkspacePage(Path.GetFileName(path), panel, launcher));
    }

    private static FrameworkElement CreateFilePreview(string path)
    {
        using var stream = File.OpenRead(path);
        if (WorkspaceStartView.IsImage(path))
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.StreamSource = stream;
            image.DecodePixelWidth = 1800;
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.EndInit();
            image.Freeze();
            return new ScrollViewer { Content = new Image { Source = image, Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly } };
        }

        const int previewLimit = 131072;
        using var reader = new StreamReader(stream);
        var buffer = new char[previewLimit + 1];
        var count = reader.ReadBlock(buffer, 0, buffer.Length);
        var preview = new string(buffer, 0, Math.Min(count, previewLimit));
        if (count > previewLimit)
            preview += "\n\n[Preview truncated]";
        return new TextBox
        {
            Name = "WorkspaceFileText", Text = preview, IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
            FontFamily = new FontFamily("Consolas"), Background = Brushes.Transparent,
            BorderThickness = new Thickness(0), Foreground = (Brush)Application.Current.FindResource("Text"),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
    }

    private sealed class WorkspaceTab(FrameworkElement page)
    {
        public ListBoxItem Item { get; } = new();
        public FrameworkElement Page { get; set; } = page;
        public TextBlock Title { get; } = new() { MaxWidth = 136, TextTrimming = TextTrimming.CharacterEllipsis };
    }
}
