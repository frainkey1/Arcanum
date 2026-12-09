using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Arcanum.LocalServices;

namespace Arcanum.Desktop;

public partial class MainWindow
{
    private const string ArcanumRepository = "https://github.com/frainkey1/Arcanum";
    private const string DonationUrl = "https://www.paypal.com/donate/?hosted_button_id=RWT3F8XL7TTPE";
    private static readonly HttpClient AppUpdateHttp = new() { Timeout = TimeSpan.FromSeconds(15) };
    private static readonly string AppVersion = typeof(MainWindow).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+', 2)[0] ?? "0.0.0-dev";
    private CancellationTokenSource? appUpdateCancellation;
    private Task appUpdateJob = Task.CompletedTask;
    private DateTimeOffset nextAppUpdateAttempt;
    private bool showingAppUpdateSettings;
    private bool checkingAppUpdateAutomatically;
    private AppRelease? checkedAppRelease;
    private CancellationTokenSource? appDownloadCancellation;
    private Task appDownloadJob = Task.CompletedTask;
    private string? pendingAppInstall;

    private void SupportSettings_Click(object sender, RoutedEventArgs e)
    {
        ShowPage(SupportView);
        showingAppUpdateSettings = true;
        AppAutoUpdateOption.IsChecked = desktopPreferences.AppAutoUpdate;
        AppUpdateFrequencyOption.SelectedIndex = desktopPreferences.AppUpdateMonthly ? 1 : 0;
        showingAppUpdateSettings = false;
        AppVersionText.Text = $"Version {AppVersion}";
        if (AppUpdateStatus.Text.Length == 0 && desktopPreferences.AppUpdateCheck is not null)
            ShowAppReleaseStatus();
        RefreshAppUpdateControls();
    }

    private void AppUpdateSettings_Changed(object sender, RoutedEventArgs e)
    {
        if (!ready || closing || showingAppUpdateSettings)
            return;

        var previous = desktopPreferences;
        desktopPreferences = previous with
        {
            AppAutoUpdate = AppAutoUpdateOption.IsChecked == true,
            AppUpdateMonthly = AppUpdateFrequencyOption.SelectedIndex == 1
        };
        if (!SavePreferences())
        {
            desktopPreferences = previous;
            showingAppUpdateSettings = true;
            AppAutoUpdateOption.IsChecked = previous.AppAutoUpdate;
            AppUpdateFrequencyOption.SelectedIndex = previous.AppUpdateMonthly ? 1 : 0;
            showingAppUpdateSettings = false;
            AppUpdateStatus.Text = "App update settings could not be saved.";
        }
        else
        {
            if (!desktopPreferences.AppAutoUpdate && checkingAppUpdateAutomatically)
                appUpdateCancellation?.Cancel();
            nextAppUpdateAttempt = default;
            CheckAutomaticAppUpdate();
        }
        RefreshAppUpdateControls();
    }

    private void RefreshAppUpdateControls()
    {
        var idle = appUpdateCancellation is null && appDownloadCancellation is null && !closing;
        CheckAppUpdateButton.IsEnabled = idle;
        InstallAppUpdateButton.Visibility = checkedAppRelease is { Package: not null } release &&
            CompareAppRelease(release.Tag, AppVersion) is > 0 ? Visibility.Visible : Visibility.Collapsed;
        InstallAppUpdateButton.IsEnabled = idle;
        CancelAppDownloadButton.Visibility = appDownloadCancellation is null ? Visibility.Collapsed : Visibility.Visible;
        AppUpdateFrequencyOption.IsEnabled = desktopPreferences.AppAutoUpdate && !closing;
        ViewAppReleaseButton.Visibility = desktopPreferences.LatestAppRelease is { } tag &&
            CompareAppRelease(tag, AppVersion) is not <= 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void CheckAutomaticAppUpdate()
    {
        var now = DateTimeOffset.UtcNow;
        if (desktopPreferences.AppAutoUpdate && now >= nextAppUpdateAttempt &&
            (RuntimePackManager.IsUpdateDue(desktopPreferences.AppUpdateCheck, now, desktopPreferences.AppUpdateMonthly) ||
                (checkedAppRelease is null && desktopPreferences.LatestAppRelease is { } cached &&
                    CompareAppRelease(cached, AppVersion) is > 0)))
            _ = StartAppUpdateCheckAsync(automatic: true);
    }

    private async void CheckAppUpdate_Click(object sender, RoutedEventArgs e) =>
        await StartAppUpdateCheckAsync(automatic: false);

    private Task StartAppUpdateCheckAsync(bool automatic)
    {
        if (closing || appUpdateCancellation is not null || appDownloadCancellation is not null)
            return Task.CompletedTask;

        var source = new CancellationTokenSource();
        appUpdateCancellation = source;
        checkingAppUpdateAutomatically = automatic;
        nextAppUpdateAttempt = DateTimeOffset.UtcNow.AddHours(1);
        appUpdateJob = RunAppUpdateCheckAsync(source);
        return appUpdateJob;
    }

    private async Task RunAppUpdateCheckAsync(CancellationTokenSource source)
    {
        AppUpdateStatus.Text = "Checking GitHub for Arcanum releases…";
        RefreshAppUpdateControls();
        try
        {
            var release = await ReadLatestAppReleaseAsync(AppUpdateHttp, source.Token);
            if (closing || source.IsCancellationRequested)
                return;
            checkedAppRelease = release;
            desktopPreferences = desktopPreferences with { AppUpdateCheck = DateTimeOffset.UtcNow, LatestAppRelease = release?.Tag };
            ShowAppReleaseStatus();
            if (!SavePreferences())
                AppUpdateStatus.Text += " Windows could not save the result.";
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested)
        {
            if (!closing)
                AppUpdateStatus.Text = "Update check canceled.";
        }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException or OperationCanceledException)
        {
            AppUpdateStatus.Text = "Could not check GitHub for updates. Try again or open GitHub Releases.";
        }
        finally
        {
            appUpdateCancellation = null;
            checkingAppUpdateAutomatically = false;
            source.Dispose();
            RefreshAppUpdateControls();
        }
    }

    internal sealed record AppRelease(string Tag, AppUpdatePackage? Package);

    internal static async Task<AppRelease?> ReadLatestAppReleaseAsync(HttpClient client, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get,
            "https://api.github.com/repos/frainkey1/Arcanum/releases/latest");
        request.Headers.UserAgent.ParseAdd("Arcanum");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await client.SendAsync(request, token);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        response.EnsureSuccessStatusCode();
        await using var content = await response.Content.ReadAsStreamAsync(token);
        using var document = await JsonDocument.ParseAsync(content, cancellationToken: token);
        if (document.RootElement.ValueKind != JsonValueKind.Object ||
            !document.RootElement.TryGetProperty("tag_name", out var property) ||
            property.ValueKind != JsonValueKind.String || property.GetString() is not { Length: > 0 and <= 128 } tag ||
            string.IsNullOrWhiteSpace(tag))
            throw new JsonException("The GitHub release is missing a valid tag.");
        return new(tag, ReadUpdatePackage(document.RootElement, tag));
    }

    private static AppUpdatePackage? ReadUpdatePackage(JsonElement release, string tag)
    {
        if (!release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
            return null;

        foreach (var asset in assets.EnumerateArray())
        {
            if (asset.ValueKind != JsonValueKind.Object ||
                !asset.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String ||
                name.GetString() != AppUpdateInstaller.AssetName ||
                !asset.TryGetProperty("size", out var size) || size.ValueKind != JsonValueKind.Number ||
                !size.TryGetInt64(out var bytes) || bytes is <= 0 or > AppUpdateInstaller.MaximumDownloadBytes ||
                !asset.TryGetProperty("digest", out var digest) || digest.ValueKind != JsonValueKind.String ||
                digest.GetString() is not { Length: 71 } checksum ||
                !checksum.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) || !checksum[7..].All(Uri.IsHexDigit))
                continue;

            var url = $"{ArcanumRepository}/releases/download/{Uri.EscapeDataString(tag)}/{AppUpdateInstaller.AssetName}";
            return new(url, bytes, checksum[7..]);
        }
        return null;
    }

    private void ShowAppReleaseStatus()
    {
        var tag = desktopPreferences.LatestAppRelease;
        AppUpdateStatus.Text = tag is null ? "No official Arcanum releases have been published yet."
            : CompareAppRelease(tag, AppVersion) switch
            {
                > 0 => $"Arcanum {tag} is available.",
                <= 0 => "Arcanum is up to date.",
                _ => $"Latest GitHub release: {tag}."
            };
    }

    internal static int? CompareAppRelease(string releaseTag, string installedVersion)
    {
        var suffix = installedVersion.IndexOf('-');
        var installedCore = suffix < 0 ? installedVersion : installedVersion[..suffix];
        var publishedCore = releaseTag.Length > 0 && releaseTag[0] is 'v' or 'V' ? releaseTag[1..] : releaseTag;
        if (!Version.TryParse(publishedCore, out var released) || !Version.TryParse(installedCore, out var installed))
            return null;

        var comparison = Normalize(released).CompareTo(Normalize(installed));
        return comparison == 0 && suffix >= 0 ? 1 : comparison;

        static Version Normalize(Version version) =>
            new(version.Major, version.Minor, Math.Max(0, version.Build), Math.Max(0, version.Revision));
    }

    private void CancelAppDownload_Click(object sender, RoutedEventArgs e) => appDownloadCancellation?.Cancel();

    private async void InstallAppUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (closing || appUpdateCancellation is not null || appDownloadCancellation is not null ||
            checkedAppRelease is not { Package: { } package } release || CompareAppRelease(release.Tag, AppVersion) is not > 0)
            return;

        var executable = Path.Combine(AppContext.BaseDirectory, "Arcanum.exe");
        if (!string.Equals(Environment.ProcessPath, executable, StringComparison.OrdinalIgnoreCase))
        {
            AppUpdateStatus.Text = "Open the published Arcanum executable to install updates.";
            return;
        }
        if (MessagePrompt.Show(this, $"Install Arcanum {release.Tag}? Arcanum will restart when the download is ready.",
            "Arcanum update", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        using var source = new CancellationTokenSource(TimeSpan.FromMinutes(30));
        appDownloadCancellation = source;
        AppUpdateStatus.Text = $"Downloading Arcanum {release.Tag}…";
        RefreshAppUpdateControls();
        var progress = new Progress<double>(percent =>
        {
            if (appDownloadCancellation == source && !closing)
                AppUpdateStatus.Text = percent < 100 ? $"Downloading Arcanum {release.Tag}… {percent:0}%"
                    : "Verifying and extracting the update…";
        });
        var stageJob = AppUpdateInstaller.StageAsync(AppUpdateHttp, package, release.Tag, DataDirectory, progress, source.Token);
        appDownloadJob = stageJob;
        string? stage = null;
        try
        {
            stage = await stageJob;
        }
        catch (OperationCanceledException)
        {
            if (!closing)
                AppUpdateStatus.Text = "Update download stopped or timed out.";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or HttpRequestException or InvalidDataException or ArgumentException)
        {
            AppUpdateStatus.Text = $"Could not prepare the update. {error.Message}";
        }
        finally
        {
            appDownloadCancellation = null;
            appDownloadJob = Task.CompletedTask;
            RefreshAppUpdateControls();
        }

        if (stage is null)
            return;
        if (!closing)
        {
            pendingAppInstall = stage;
            AppUpdateStatus.Text = "Restarting Arcanum to install the update…";
            Close();
            pendingAppInstall = null;
        }
        if (!closing)
        {
            if (AppUpdateStatus.Text == "Restarting Arcanum to install the update…")
                AppUpdateStatus.Text = "Installation canceled. You can try again from Support.";
            await AppUpdateInstaller.CleanupAsync(DataDirectory, stage);
        }
    }

    private bool StartStagedAppUpdate(string stage)
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            AppUpdateInstaller.Start(stage, new(process.Id, process.StartTime.ToUniversalTime().Ticks,
                Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory), DataDirectory, runtimeRoot));
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
        {
            AppUpdateStatus.Text = $"Could not start the installer. {error.Message}";
            return false;
        }
    }

    private void SupportLink_Click(object sender, RoutedEventArgs e)
    {
        var url = ((sender as Button)?.Tag as string) switch
        {
            "Releases" => ArcanumRepository + "/releases",
            "Latest" => ArcanumRepository + "/releases/latest",
            "Documentation" => ArcanumRepository + "/blob/main/README.md",
            "Repository" => ArcanumRepository,
            "Donate" => DonationUrl,
            _ => null
        };
        if (url is null)
            return;

        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException)
        {
            MessagePrompt.Show(this, "Windows could not open this link in your default browser.", "Support",
                image: MessageBoxImage.Warning);
        }
    }
}
