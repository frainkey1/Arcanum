using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;

namespace Arcanum.Desktop;

internal partial class BrowserLibraryDialog : Window
{
    private readonly Func<IReadOnlyList<BrowserLibraryEntry>> getPages;
    private readonly Func<Uri, bool>? removeBookmark;

    internal BrowserLibraryDialog(Window owner, string title, Func<IReadOnlyList<BrowserLibraryEntry>> getPages,
        Func<Uri, bool>? removeBookmark = null)
    {
        this.getPages = getPages;
        this.removeBookmark = removeBookmark;
        InitializeComponent();
        Owner = owner;
        Title = title;
        AutomationProperties.SetName(Pages, title);
        FilterLabel.Content = $"Search {title.ToLowerInvariant()}";
        AutomationProperties.SetName(FilterBox, (string)FilterLabel.Content);
        RemoveButton.Visibility = removeBookmark is null ? Visibility.Collapsed : Visibility.Visible;
        RefreshPages();
    }

    internal Uri? SelectedAddress { get; private set; }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        WindowAppearance.MatchCaptionToContent(this);
    }

    private void Filter_Changed(object sender, TextChangedEventArgs e) => RefreshPages();

    private void RefreshPages()
    {
        var previous = Pages.SelectedItem as BrowserLibraryEntry;
        var query = FilterBox.Text.Trim();
        var entries = getPages().Where(page => page.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            page.Address.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        Pages.ItemsSource = entries;
        Pages.SelectedItem = entries.FirstOrDefault(entry => entry.Address == previous?.Address) ?? entries.FirstOrDefault();
        EmptyState.Text = query.Length > 0 ? "No matching pages." :
            removeBookmark is null ? "No browsing history yet." : "No bookmarks yet.";
        EmptyState.Visibility = entries.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateButtons();
    }

    private void Pages_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateButtons();

    private void UpdateButtons()
    {
        if (OpenButton is not null)
            OpenButton.IsEnabled = RemoveButton.IsEnabled = Pages.SelectedItem is BrowserLibraryEntry;
    }

    private void Pages_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source &&
            ItemsControl.ContainerFromElement(Pages, source) is ListBoxItem { Content: BrowserLibraryEntry page })
            Open(page);
    }

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        if (Pages.SelectedItem is BrowserLibraryEntry page)
            Open(page);
    }

    private void Open(BrowserLibraryEntry page)
    {
        SelectedAddress = new Uri(page.Address);
        DialogResult = true;
    }

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (Pages.SelectedItem is not BrowserLibraryEntry page || removeBookmark is null)
            return;
        try
        {
            removeBookmark(new Uri(page.Address));
            Status.Text = "";
            RefreshPages();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Status.Text = "The bookmark couldn’t be removed.";
        }
    }
}
