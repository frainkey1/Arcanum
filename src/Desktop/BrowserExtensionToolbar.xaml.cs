using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;

namespace Arcanum.Desktop;

internal sealed record BrowserExtensionShortcut(string Id, string Name, bool Enabled, Uri? Options);

internal partial class BrowserExtensionToolbar : UserControl
{
    private BrowserExtensionShortcut[] extensions = [];
    private string[] pinnedIds = [];
    private readonly Dictionary<string, Button> pinButtons = new(StringComparer.Ordinal);
    private FrameworkElement? addressRow;
    private Func<Task<bool>>? refresh;
    private Func<string, bool>? togglePin;
    private Action<BrowserExtensionShortcut>? openExtension;
    private Action? manageExtensions;
    private bool loading;
    private int visiblePins = -1;

    public BrowserExtensionToolbar()
    {
        InitializeComponent();
        ExtensionsPopup.CustomPopupPlacementCallback = BrowserTabView.PlaceBrowserMenu;
    }

    internal void Configure(Func<Task<bool>> refresh, Func<string, bool> togglePin,
        Action<BrowserExtensionShortcut> openExtension, Action manageExtensions)
    {
        this.refresh = refresh;
        this.togglePin = togglePin;
        this.openExtension = openExtension;
        this.manageExtensions = manageExtensions;
    }

    internal void SetExtensions(BrowserExtensionShortcut[] entries, string[] pins)
    {
        if (extensions.SequenceEqual(entries) && pinnedIds.SequenceEqual(pins))
            return;
        extensions = entries;
        pinnedIds = pins;
        visiblePins = -1;
        RenderPins();
        if (ExtensionsPopup.IsOpen)
            RenderMenu();
    }

    private async void Toolbar_Loaded(object sender, RoutedEventArgs e)
    {
        addressRow = Parent as FrameworkElement;
        if (addressRow is not null)
            addressRow.SizeChanged += AddressRow_SizeChanged;
        RenderPins();
        if (pinnedIds.Length > 0 && extensions.Length == 0 && refresh is not null)
            await refresh();
    }

    private void Toolbar_Unloaded(object sender, RoutedEventArgs e)
    {
        if (addressRow is not null)
            addressRow.SizeChanged -= AddressRow_SizeChanged;
        addressRow = null;
        ExtensionsPopup.IsOpen = false;
    }

    private void Toolbar_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is false && ExtensionsPopup is not null)
            ExtensionsPopup.IsOpen = false;
    }

    private void AddressRow_SizeChanged(object sender, SizeChangedEventArgs e) => RenderPins();

    private void RenderPins()
    {
        // Leave space for navigation, the address field, and the three main toolbar buttons.
        var capacity = Math.Clamp((int)(((addressRow?.ActualWidth ?? 0) - 230) / 34), 0, 4);
        if (capacity == visiblePins)
            return;
        visiblePins = capacity;
        PinnedExtensions.Children.Clear();
        var installed = extensions.ToDictionary(extension => extension.Id, StringComparer.Ordinal);
        foreach (var id in pinnedIds.Where(installed.ContainsKey).Take(capacity))
        {
            var entry = installed[id];
            var button = new Button
            {
                Content = StringInfo.GetNextTextElement(entry.Name).ToUpperInvariant(),
                Width = 29, Padding = new Thickness(0), Margin = new Thickness(5, 0, 0, 0)
            };
            button.ToolTip = CommandLabel(entry);
            if (!entry.Enabled)
                button.Opacity = 0.65;
            AutomationProperties.SetName(button, CommandLabel(entry));
            button.Click += (_, _) => Open(entry);
            PinnedExtensions.Children.Add(button);
        }
    }

    private async void OpenExtensions_Click(object sender, RoutedEventArgs e)
    {
        if (ExtensionsPopup.IsOpen)
        {
            ExtensionsPopup.IsOpen = false;
            return;
        }
        ExtensionsPopup.IsOpen = true;
        ManageExtensionsButton.Focus();
        if (loading)
            return;
        loading = true;
        RenderMenu();
        try
        {
            var available = refresh is not null && await refresh();
            loading = false;
            if (ExtensionsPopup.IsOpen)
            {
                RenderMenu();
                if (!available)
                    SetStatus("Couldn’t refresh installed extensions.");
            }
        }
        finally { loading = false; }
    }

    private void RenderMenu()
    {
        pinButtons.Clear();
        ExtensionRows.Children.Clear();
        SetStatus(extensions.Length != 0 ? "" : loading ? "Loading extensions…" : "No browser extensions installed.");
        foreach (var entry in extensions)
        {
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 5) };
            var pinned = pinnedIds.Contains(entry.Id, StringComparer.Ordinal);
            var pin = new Button
            {
                Content = pinned ? "Unpin" : "Pin", MinWidth = 49, Margin = new Thickness(5, 0, 0, 0),
                Padding = new Thickness(7, 3, 7, 3)
            };
            AutomationProperties.SetName(pin, $"{pin.Content} {entry.Name}");
            pin.Click += (_, _) =>
            {
                if (togglePin?.Invoke(entry.Id) != true)
                    SetStatus("Couldn’t save the toolbar pin.");
                else if (pinButtons.TryGetValue(entry.Id, out var next))
                    next.Focus();
            };
            pinButtons[entry.Id] = pin;
            DockPanel.SetDock(pin, Dock.Right);
            row.Children.Add(pin);
            var open = new Button
            {
                Content = new TextBlock { Text = entry.Enabled ? entry.Name : $"{entry.Name} · Disabled", TextWrapping = TextWrapping.Wrap },
                ToolTip = CommandLabel(entry), HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(9, 4, 9, 4)
            };
            AutomationProperties.SetName(open, CommandLabel(entry));
            open.Click += (_, _) => Open(entry);
            row.Children.Add(open);
            ExtensionRows.Children.Add(row);
        }
    }

    private void SetStatus(string text)
    {
        ExtensionsStatus.Text = text;
        ExtensionsStatus.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private static string CommandLabel(BrowserExtensionShortcut entry) =>
        entry.Options is null ? $"Manage {entry.Name}" : $"Options for {entry.Name}";

    private void Open(BrowserExtensionShortcut entry)
    {
        ExtensionsPopup.IsOpen = false;
        openExtension?.Invoke(entry);
    }

    private void ManageExtensions_Click(object sender, RoutedEventArgs e)
    {
        ExtensionsPopup.IsOpen = false;
        manageExtensions?.Invoke();
    }

    private void ExtensionsPopup_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
            return;
        e.Handled = true;
        ExtensionsPopup.IsOpen = false;
        OpenExtensionsButton.Focus();
    }
}
