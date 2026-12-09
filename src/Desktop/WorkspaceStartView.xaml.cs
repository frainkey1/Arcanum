using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;

namespace Arcanum.Desktop;

internal partial class WorkspaceStartView : UserControl
{
    private const int SearchLimit = 5000;
    private readonly Action<Uri> openAddress;
    private readonly Action<string> openFile;
    private readonly Action<Button> openTeam;
    private readonly Action openTerminal;
    private readonly BrowserAddressHistory addressHistory;
    private readonly BrowserBookmarks bookmarks;
    private readonly BrowserSearchSuggestions searchSuggestions;
    private FileMatch[] files = [];
    private bool indexed;
    private bool composerHidden;

    public bool ComposerHidden
    {
        get => composerHidden;
        set
        {
            composerHidden = value;
            StartComposerVisibilityItem.Header = value ? "Show composer" : "Hide composer";
        }
    }

    public event Action? ComposerVisibilityChanged;
    public event Action? ExtensionsRequested;

    public WorkspaceStartView(Action<Uri> openAddress, Action<string> openFile, Action<Button> openTeam,
        Action openTerminal, BrowserAddressHistory addressHistory, BrowserBookmarks bookmarks)
    {
        this.openAddress = openAddress;
        this.openFile = openFile;
        this.openTeam = openTeam;
        this.openTerminal = openTerminal;
        this.addressHistory = addressHistory;
        this.bookmarks = bookmarks;
        InitializeComponent();
        StartBrowserOptionsMenu.CustomPopupPlacementCallback = BrowserTabView.PlaceBrowserMenu;
        searchSuggestions = new BrowserSearchSuggestions(WorkspaceInput,
            query => CanSuggestWeb(query) && BrowserTabView.IsPredictionQuery(query),
            query => openAddress(BrowserTabView.CreateSearchAddress(query)),
            localAddresses: addressHistory.Suggest,
            openAddress: openAddress, canSuggestSites: CanSuggestWeb);
    }

    private bool CanSuggestWeb(string query) => !indexed && !CanPreview(query);

    public void FocusInput() => WorkspaceInput.Focus();

    internal void ClearSearchInput()
    {
        searchSuggestions.Dismiss();
        WorkspaceInput.Clear();
    }

    private void Terminal_Click(object sender, RoutedEventArgs e) => openTerminal();

    private void BrowserOptions_Click(object sender, RoutedEventArgs e)
    {
        searchSuggestions.Dismiss();
        StartBrowserOptionsMenu.PlacementTarget = StartBrowserOptionsButton;
        StartBrowserOptionsMenu.IsOpen = !StartBrowserOptionsMenu.IsOpen;
    }

    private void BrowserHistory_Click(object sender, RoutedEventArgs e) =>
        OpenLibrary("History", addressHistory.GetRecent);

    private void BrowserBookmarks_Click(object sender, RoutedEventArgs e) =>
        OpenLibrary("Bookmarks", bookmarks.GetRecent, bookmarks.Remove);

    private void BrowserExtensions_Click(object sender, RoutedEventArgs e) => ExtensionsRequested?.Invoke();

    private void OpenLibrary(string title, Func<IReadOnlyList<BrowserLibraryEntry>> getPages, Func<Uri, bool>? remove = null)
    {
        if (Window.GetWindow(this) is not { } owner)
            return;
        StartBrowserOptionsMenu.IsOpen = false;
        var dialog = new BrowserLibraryDialog(owner, title, getPages, remove);
        if (dialog.ShowDialog() == true && dialog.SelectedAddress is { } address)
            openAddress(address);
    }

    private void ComposerVisibility_Click(object sender, RoutedEventArgs e)
    {
        ComposerHidden = !ComposerHidden;
        ComposerVisibilityChanged?.Invoke();
    }

    private void TeamWorkspace_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button anchor)
            openTeam(anchor);
    }

    private void Input_KeyDown(object sender, KeyEventArgs e)
    {
        if (searchSuggestions.HandleKey(e.Key))
        {
            e.Handled = true;
            return;
        }
        if (e.Key != Key.Enter)
            return;
        e.Handled = true;
        OpenInput();
    }

    private void Match_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source &&
            ItemsControl.ContainerFromElement(FileMatches, source) is ListBoxItem { Content: FileMatch file })
            OpenFile(file.Path);
    }

    private void Match_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || FileMatches.SelectedItem is not FileMatch file)
            return;
        e.Handled = true;
        OpenFile(file.Path);
    }

    private void OpenInput()
    {
        var value = WorkspaceInput.Text.Trim();
        var explicitWebAddress = value.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            value.StartsWith("http://", StringComparison.OrdinalIgnoreCase);
        if (explicitWebAddress && BrowserTabView.TryGetAddress(value, out var address))
            openAddress(address);
        else if (Path.IsPathFullyQualified(value) && !value.StartsWith(@"\\", StringComparison.Ordinal))
            OpenFile(value);
        else if ((FileMatches.SelectedItem ?? (FileMatches.Items.Count == 1 ? FileMatches.Items[0] : null)) is FileMatch file)
            OpenFile(file.Path);
        else if (FileMatches.Items.Count == 0 && !CanPreview(value) && BrowserTabView.ResolveNavigationInput(value) is { } url)
            openAddress(url);
        else
            StartStatus.Text = "Enter a web search or address, or choose a file.";
    }

    private void ChooseFile_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Filter = "Previewable files|*.txt;*.md;*.csv;*.json;*.log;*.xml;*.png;*.jpg;*.jpeg;*.bmp;*.gif",
            CheckFileExists = true
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true)
            OpenFile(dialog.FileName);
    }

    private async void ChooseFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Choose a folder to search" };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true)
            return;
        var folder = dialog.FolderName;
        ChooseFolderButton.IsEnabled = false;
        StartStatus.Text = "Reading filenames…";
        try
        {
            var matches = await Task.Run(() => Directory.EnumerateFiles(folder, "*", new EnumerationOptions
                {
                    RecurseSubdirectories = true, IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System
                })
                .Where(CanPreview)
                .Take(SearchLimit + 1)
                .Select(path => new FileMatch(path, Path.GetRelativePath(folder, path)))
                .ToArray());
            files = matches.Take(SearchLimit).ToArray();
            indexed = true;
            SearchFolderLabel.Text = folder;
            SearchFolderLabel.ToolTip = folder;
            FilterFiles();
            if (matches.Length > SearchLimit)
                SearchFolderLabel.ToolTip = $"{folder}\nSearch covers the first {SearchLimit:N0} previewable files.";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            StartStatus.Text = error.Message;
        }
        finally
        {
            ChooseFolderButton.IsEnabled = true;
        }
    }

    private void Input_Changed(object sender, TextChangedEventArgs e)
    {
        if (IsInitialized)
            FilterFiles();
    }

    private void FilterFiles()
    {
        var filter = WorkspaceInput.Text.Trim();
        var matches = files.Where(file => file.Label.Contains(filter, StringComparison.OrdinalIgnoreCase)).Take(40).ToArray();
        FileMatches.ItemsSource = matches;
        StartStatus.Text = indexed && matches.Length == 0 ? "No matching files in this folder." : "";
    }

    private void OpenFile(string path)
    {
        if (!CanPreview(path))
        {
            StartStatus.Text = "This preview supports text, Markdown, CSV, JSON, XML, and common images.";
            return;
        }
        try { openFile(Path.GetFullPath(path)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException or FormatException)
        {
            StartStatus.Text = error.Message;
        }
    }

    internal static bool IsImage(string path) => Path.GetExtension(path).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif";

    private static bool CanPreview(string path) => IsImage(path) ||
        Path.GetExtension(path).ToLowerInvariant() is ".txt" or ".md" or ".csv" or ".json" or ".log" or ".xml";

    private sealed record FileMatch(string Path, string Label);
}
