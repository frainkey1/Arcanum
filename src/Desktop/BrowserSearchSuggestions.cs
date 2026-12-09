using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace Arcanum.Desktop;

internal sealed class BrowserSearchSuggestions
{
    internal static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled", typeof(bool), typeof(BrowserSearchSuggestions),
        new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.Inherits, OnEnabledChanged));

    private static readonly DependencyProperty OwnerProperty = DependencyProperty.RegisterAttached(
        "Owner", typeof(BrowserSearchSuggestions), typeof(BrowserSearchSuggestions));

    private static readonly HttpClient Client = new(new HttpClientHandler
    {
        UseCookies = false, AllowAutoRedirect = false
    }) { Timeout = TimeSpan.FromSeconds(4), MaxResponseContentBufferSize = 65536 };

    private readonly TextBox input;
    private readonly Func<string, bool> isSearch;
    private readonly Action<string> submit;
    private readonly Func<string, CancellationToken, Task<string[]>> fetch;
    private readonly Popup popup;
    private readonly ListBox list;
    private CancellationTokenSource? pending;

    public BrowserSearchSuggestions(TextBox input, Func<string, bool> isSearch, Action<string> submit,
        Func<string, CancellationToken, Task<string[]>>? fetch = null)
    {
        this.input = input;
        this.isSearch = isSearch;
        this.submit = submit;
        this.fetch = fetch ?? FetchAsync;
        list = new ListBox { Focusable = false, MaxHeight = 240, BorderThickness = new Thickness(0) };
        AutomationProperties.SetName(list, "DuckDuckGo search suggestions");
        list.SetResourceReference(Control.BackgroundProperty, "Panel");
        list.SetResourceReference(Control.ForegroundProperty, "Text");
        list.SetResourceReference(ItemsControl.ItemContainerStyleProperty, "RoundedListBoxItem");
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        var surface = new Border
        {
            Child = list, CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1),
            Padding = new Thickness(4)
        };
        surface.SetBinding(FrameworkElement.WidthProperty,
            new System.Windows.Data.Binding(nameof(FrameworkElement.ActualWidth)) { Source = input });
        surface.SetResourceReference(Border.BackgroundProperty, "Panel");
        surface.SetResourceReference(Border.BorderBrushProperty, "Line");
        popup = new Popup { PlacementTarget = input, Placement = PlacementMode.Bottom, AllowsTransparency = true, Child = surface };

        input.SetValue(OwnerProperty, this);
        input.TextChanged += TextChanged;
        input.LostKeyboardFocus += (_, _) => Dismiss();
        input.ContextMenuOpening += (_, _) => Dismiss();
        input.Unloaded += (_, _) => Dismiss();
        list.PreviewMouseLeftButtonDown += (_, args) =>
        {
            if (args.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(list, source) is ListBoxItem)
                args.Handled = true;
        };
        list.PreviewMouseLeftButtonUp += (_, args) =>
        {
            if (args.OriginalSource is DependencyObject source &&
                ItemsControl.ContainerFromElement(list, source) is ListBoxItem { Content: string value })
            {
                args.Handled = true;
                Submit(value);
            }
        };
    }

    internal static void SetIsEnabled(DependencyObject owner, bool value) => owner.SetValue(IsEnabledProperty, value);

    private static void OnEnabledChanged(DependencyObject element, DependencyPropertyChangedEventArgs args)
    {
        if (!(bool)args.NewValue && element.GetValue(OwnerProperty) is BrowserSearchSuggestions suggestions)
            suggestions.Dismiss();
    }

    public bool HandleKey(Key key)
    {
        if (key == Key.Escape && (pending is not null || popup.IsOpen))
        {
            Dismiss();
            return true;
        }
        if (popup.IsOpen && key is Key.Down or Key.Up)
        {
            var index = list.SelectedIndex;
            list.SelectedIndex = index < 0
                ? key == Key.Down ? 0 : list.Items.Count - 1
                : Math.Clamp(index + (key == Key.Down ? 1 : -1), 0, list.Items.Count - 1);
            list.ScrollIntoView(list.SelectedItem);
            return true;
        }
        if (key != Key.Enter)
            return false;
        if (popup.IsOpen && list.SelectedItem is string value)
        {
            Submit(value);
            return true;
        }
        Dismiss();
        return false;
    }

    private void Submit(string value)
    {
        Dismiss();
        submit(value);
    }

    private async void TextChanged(object sender, TextChangedEventArgs args)
    {
        Dismiss();
        var query = input.Text.Trim();
        if (!CanSuggest(query))
            return;

        using var request = new CancellationTokenSource();
        pending = request;
        try
        {
            await Task.Delay(275, request.Token);
            if (!CanSuggest(query))
                return;
            var results = await fetch(query, request.Token);
            if (request.IsCancellationRequested || !CanSuggest(query) || results.Length == 0)
                return;
            list.ItemsSource = results;
            list.SelectedIndex = -1;
            popup.IsOpen = true;
        }
        catch (Exception error) when (error is OperationCanceledException or HttpRequestException or JsonException)
        {
            // Search and local spelling remain available when predictions cannot be fetched.
        }
        finally
        {
            if (ReferenceEquals(pending, request))
                pending = null;
        }
    }

    private bool CanSuggest(string query) =>
        (bool)input.GetValue(IsEnabledProperty) && input.IsKeyboardFocusWithin &&
        input.ContextMenu?.IsOpen != true && query.Length is >= 3 and <= 160 &&
        input.Text.Trim() == query && isSearch(query);

    public void Dismiss()
    {
        var request = pending;
        pending = null;
        request?.Cancel();
        popup.IsOpen = false;
        list.ItemsSource = null;
    }

    internal static async Task<string[]> FetchAsync(string query, CancellationToken token)
    {
        var url = "https://duckduckgo.com/ac/?type=list&q=" + Uri.EscapeDataString(query);
        var reply = await Client.GetStringAsync(url, token);
        using var json = JsonDocument.Parse(reply);
        if (json.RootElement.ValueKind != JsonValueKind.Array || json.RootElement.GetArrayLength() < 2 ||
            json.RootElement[1].ValueKind != JsonValueKind.Array)
            return [];

        return json.RootElement[1].EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => item.GetString()!)
            .Where(value => value.Length is > 0 and <= 160 && !value.Any(char.IsControl) &&
                !string.Equals(value, query, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(6).ToArray();
    }
}
