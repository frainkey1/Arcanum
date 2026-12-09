using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace Arcanum.Desktop;

public partial class MainWindow
{
    private static readonly SidebarWeatherClient WeatherClient = new(new HttpClient(new HttpClientHandler
    {
        UseCookies = false,
        AllowAutoRedirect = false
    }) { Timeout = TimeSpan.FromSeconds(10) });

    private readonly CancellationTokenSource sidebarInfoLifetime = new();
    private readonly DispatcherTimer sidebarInfoTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private DateTimeOffset nextWeatherRefresh;
    private int weatherVersion;
    private string? currentWeather;
    private bool refreshingSidebarWeather;

    private void InitializeSidebarInfo()
    {
        sidebarInfoTimer.Tick += async (_, _) => await RefreshSidebarWeatherAsync();
        ChatSidebarInfo.IsVisibleChanged += async (_, _) => await RefreshSidebarWeatherAsync();
        RenderSidebarInfo();
        sidebarInfoTimer.Start();
    }

    private void DisposeSidebarInfo()
    {
        sidebarInfoTimer.Stop();
        sidebarInfoLifetime.Cancel();
        sidebarInfoLifetime.Dispose();
    }

    private bool SidebarFahrenheit => desktopPreferences.SidebarFahrenheit ?? !RegionInfo.CurrentRegion.IsMetric;

    private void ShowSidebarInfoSettings()
    {
        SidebarInfoOption.IsChecked = desktopPreferences.ShowSidebarInfo;
        SidebarTimeOption.IsChecked = desktopPreferences.ShowSidebarTime;
        SidebarDateOption.IsChecked = desktopPreferences.ShowSidebarDate;
        SidebarWeatherOption.IsChecked = desktopPreferences.ShowSidebarWeather;
        WeatherSetup.Visibility = desktopPreferences.ShowSidebarWeather ? Visibility.Visible : Visibility.Collapsed;
        SidebarFahrenheitOption.IsChecked = SidebarFahrenheit;
        WeatherSelectedLocation.Text = desktopPreferences.SidebarWeatherPlace?.Label ?? "";
    }

    private async void SidebarInfoOption_Click(object sender, RoutedEventArgs e)
    {
        var previous = desktopPreferences;
        var next = previous with
        {
            ShowSidebarInfo = SidebarInfoOption.IsChecked == true,
            ShowSidebarTime = SidebarTimeOption.IsChecked == true,
            ShowSidebarDate = SidebarDateOption.IsChecked == true,
            ShowSidebarWeather = SidebarWeatherOption.IsChecked == true,
            SidebarFahrenheit = ReferenceEquals(sender, SidebarFahrenheitOption) ? SidebarFahrenheitOption.IsChecked == true : previous.SidebarFahrenheit
        };
        await SaveSidebarInfoAsync(next);
    }

    private async Task SaveSidebarInfoAsync(DesktopPreferences next)
    {
        var previous = desktopPreferences;
        desktopPreferences = next;
        if (!SavePreferences())
        {
            desktopPreferences = previous;
            ShowSidebarInfoSettings();
            SidebarInfoStatus.Text = "The sidebar settings couldn't be saved.";
            return;
        }

        if (previous.ShowSidebarWeather != next.ShowSidebarWeather || previous.ShowSidebarInfo != next.ShowSidebarInfo ||
            previous.SidebarWeatherPlace != next.SidebarWeatherPlace || previous.SidebarFahrenheit != next.SidebarFahrenheit)
        {
            weatherVersion++;
            currentWeather = null;
            nextWeatherRefresh = default;
        }

        SidebarInfoStatus.Text = "";
        ShowSidebarInfoSettings();
        await RefreshSidebarWeatherAsync();
    }

    private void RenderSidebarInfo()
    {
        var preferences = desktopPreferences;
        var now = DateTime.Now;
        SidebarTime.Visibility = preferences.ShowSidebarTime ? Visibility.Visible : Visibility.Collapsed;
        SidebarTime.Text = now.ToString("t", CultureInfo.CurrentCulture);
        SidebarDate.Visibility = preferences.ShowSidebarDate ? Visibility.Visible : Visibility.Collapsed;
        SidebarDate.Text = now.ToString("ddd, MMM d", CultureInfo.CurrentCulture);
        SidebarDate.ToolTip = now.ToString("D", CultureInfo.CurrentCulture);
        SidebarWeather.Visibility = preferences.ShowSidebarWeather ? Visibility.Visible : Visibility.Collapsed;
        var location = preferences.SidebarWeatherPlace;
        SidebarWeather.Text = location is { IsValid: true } ? currentWeather ?? "Weather unavailable" : "Set a weather location";
        SidebarWeather.ToolTip = location is { IsValid: true }
            ? $"{location.Label}\n{SidebarWeather.Text}\nWeather data by Open-Meteo"
            : "Choose a city or postal code in Settings → Chat.";
        SidebarWeatherCity.Visibility = preferences.ShowSidebarWeather && location is { IsValid: true }
            ? Visibility.Visible : Visibility.Collapsed;
        SidebarWeatherCity.Text = location?.Label;
        ChatSidebarInfo.Visibility = preferences.ShowSidebarInfo &&
            (preferences.ShowSidebarTime || preferences.ShowSidebarDate || preferences.ShowSidebarWeather)
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task RefreshSidebarWeatherAsync()
    {
        if (closing)
            return;
        RenderSidebarInfo();
        if (refreshingSidebarWeather || !ChatSidebarInfo.IsVisible || !desktopPreferences.ShowSidebarWeather ||
            desktopPreferences.SidebarWeatherPlace is not { IsValid: true } place ||
            DateTimeOffset.UtcNow < nextWeatherRefresh)
            return;

        var version = weatherVersion;
        var token = sidebarInfoLifetime.Token;
        refreshingSidebarWeather = true;
        nextWeatherRefresh = DateTimeOffset.UtcNow.AddMinutes(15);
        try
        {
            if (currentWeather is null)
            {
                currentWeather = "Loading weather…";
                RenderSidebarInfo();
            }
            var weather = await WeatherClient.GetConditionsAsync(place, SidebarFahrenheit, token);
            if (version == weatherVersion)
                currentWeather = weather;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }
        catch (Exception error) when (IsWeatherRequestError(error))
        {
            if (version == weatherVersion)
                currentWeather = null;
        }
        finally
        {
            refreshingSidebarWeather = false;
            if (!closing)
                RenderSidebarInfo();
        }
    }

    private async void WeatherSearch_Click(object sender, RoutedEventArgs e)
    {
        var query = WeatherSearchInput.Text.Trim();
        if (query.Length < 2)
        {
            WeatherSearchStatus.Text = "Enter a city or postal code.";
            return;
        }

        WeatherSearchButton.IsEnabled = false;
        WeatherLocationResults.ItemsSource = null;
        WeatherLocationPicker.Visibility = Visibility.Collapsed;
        WeatherSearchStatus.Text = "Searching…";
        var token = sidebarInfoLifetime.Token;
        try
        {
            var places = await WeatherClient.FindLocationsAsync(query, token);
            if (closing)
                return;
            WeatherSearchStatus.Text = places.Length == 0 ? "No matching locations." : "";
            if (places.Length > 0)
            {
                WeatherLocationResults.ItemsSource = places;
                WeatherLocationPicker.Visibility = Visibility.Visible;
                WeatherLocationResults.IsDropDownOpen = WeatherLocationResults.IsVisible;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception error) when (IsWeatherRequestError(error))
        {
            WeatherSearchStatus.Text = "Couldn't look up locations. Check your connection and try again.";
        }
        finally
        {
            WeatherSearchButton.IsEnabled = true;
        }
    }

    private async void WeatherLocation_Click(object sender, RoutedEventArgs e)
    {
        if (WeatherLocationResults.SelectedItem is not SidebarWeatherLocation place)
        {
            WeatherSearchStatus.Text = "Choose a matching location.";
            return;

        }

        WeatherSearchStatus.Text = "";
        WeatherSearchInput.Clear();
        WeatherLocationResults.ItemsSource = null;
        WeatherLocationPicker.Visibility = Visibility.Collapsed;
        await SaveSidebarInfoAsync(desktopPreferences with { SidebarWeatherPlace = place });
    }

    private static bool IsWeatherRequestError(Exception error) =>
        error is HttpRequestException or JsonException or OperationCanceledException;
}
