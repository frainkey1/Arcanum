using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Threading;
using Arcanum.LocalServices;

namespace Arcanum.Desktop;

public partial class MainWindow
{
    private static readonly HttpClient RuntimeUpdateHttp = new();
    private readonly DispatcherTimer runtimeUpdateTimer = new() { Interval = TimeSpan.FromMinutes(2) };
    private CancellationTokenSource? runtimeUpdateCancellation;
    private Task runtimeUpdateJob = Task.CompletedTask;
    private RuntimePackUpdate? pendingRuntimeUpdate;
    private bool runtimeUpdateApplying;
    private bool runtimeUpdateAutomatic;
    private bool showingRuntimeUpdateSettings;
    private DateTimeOffset nextRuntimeUpdateAttempt;

    private void StartRuntimeUpdateSchedule()
    {
        runtimeUpdateTimer.Tick += (_, _) =>
        {
            CheckAutomaticRuntimeUpdate();
            CheckAutomaticAppUpdate();
        };
        runtimeUpdateTimer.Start();
        CheckAutomaticRuntimeUpdate();
        CheckAutomaticAppUpdate();
    }

    private Task StopRuntimeUpdatesAsync()
    {
        runtimeUpdateTimer.Stop();
        runtimeUpdateCancellation?.Cancel();
        appUpdateCancellation?.Cancel();
        appDownloadCancellation?.Cancel();
        return Task.WhenAll(runtimeUpdateJob, appUpdateJob, appDownloadJob);
    }

    private void ShowRuntimeUpdateSettings()
    {
        showingRuntimeUpdateSettings = true;
        RuntimeAutoUpdateOption.IsChecked = desktopPreferences.RuntimeAutoUpdate;
        RuntimeUpdateFrequencyOption.SelectedIndex = desktopPreferences.RuntimeUpdateMonthly ? 1 : 0;
        showingRuntimeUpdateSettings = false;
        RefreshRuntimeUpdateControls();
    }

    private void RuntimeUpdateSettings_Changed(object sender, RoutedEventArgs e)
    {
        if (!ready || closing || showingRuntimeUpdateSettings)
            return;
        var previous = desktopPreferences;
        desktopPreferences = previous with
        {
            RuntimeAutoUpdate = RuntimeAutoUpdateOption.IsChecked == true,
            RuntimeUpdateMonthly = RuntimeUpdateFrequencyOption.SelectedIndex == 1
        };
        if (!SavePreferences())
        {
            desktopPreferences = previous;
            ShowRuntimeUpdateSettings();
            RuntimeUpdateStatus.Text = "Runtime update settings could not be saved.";
            return;
        }
        if (!desktopPreferences.RuntimeAutoUpdate && runtimeUpdateAutomatic)
            runtimeUpdateCancellation?.Cancel();
        nextRuntimeUpdateAttempt = default;
        RefreshRuntimeUpdateControls();
    }

    private void RefreshRuntimeUpdateControls()
    {
        var idle = runtimeUpdateCancellation is null && !closing;
        CheckRuntimeUpdateButton.IsEnabled = idle && !runtimeMaintenanceOpen;
        DownloadRuntimeUpdateButton.Visibility = pendingRuntimeUpdate?.Backend == selectedBackend
            ? Visibility.Visible : Visibility.Collapsed;
        DownloadRuntimeUpdateButton.IsEnabled = idle && !runtimeMaintenanceOpen;
        CancelRuntimeUpdateButton.Visibility = runtimeUpdateCancellation is null ? Visibility.Collapsed : Visibility.Visible;
        RuntimeUpdateFrequencyOption.IsEnabled = desktopPreferences.RuntimeAutoUpdate && !closing;
    }

    private bool CanApplyRuntimeUpdate => !closing && cancellation is null && !LocalRuntimeBusy && !runtimeMaintenanceOpen;

    private void CheckAutomaticRuntimeUpdate()
    {
        var now = DateTimeOffset.UtcNow;
        var last = selectedBackend == ComputeBackend.Cpu
            ? desktopPreferences.CpuRuntimeUpdateCheck : desktopPreferences.VulkanRuntimeUpdateCheck;
        if (desktopPreferences.RuntimeAutoUpdate && now >= nextRuntimeUpdateAttempt && CanApplyRuntimeUpdate &&
            RuntimePackManager.IsUpdateDue(last, now, desktopPreferences.RuntimeUpdateMonthly))
        {
            nextRuntimeUpdateAttempt = now.AddHours(1);
            _ = StartRuntimeUpdateAsync(automatic: true, installPending: false);
        }
    }

    private async void CheckRuntimeUpdate_Click(object sender, RoutedEventArgs e) =>
        await StartRuntimeUpdateAsync(automatic: false, installPending: false);

    private async void DownloadRuntimeUpdate_Click(object sender, RoutedEventArgs e) =>
        await StartRuntimeUpdateAsync(automatic: false, installPending: true);

    private void CancelRuntimeUpdate_Click(object sender, RoutedEventArgs e) => runtimeUpdateCancellation?.Cancel();

    private Task StartRuntimeUpdateAsync(bool automatic, bool installPending)
    {
        if (closing || runtimeMaintenanceOpen || runtimeUpdateCancellation is not null)
            return Task.CompletedTask;
        var source = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        runtimeUpdateCancellation = source;
        runtimeUpdateAutomatic = automatic;
        RefreshControls();
        runtimeUpdateJob = RunRuntimeUpdateAsync(automatic, installPending, selectedBackend, source);
        appUpdateCancellation?.Cancel();
        appDownloadCancellation?.Cancel();
        return Task.WhenAll(runtimeUpdateJob, appUpdateJob, appDownloadJob);
    }

    private async Task RunRuntimeUpdateAsync(bool automatic, bool installPending, ComputeBackend backend, CancellationTokenSource source)
    {
        await Task.Yield();
        var token = source.Token;
        try
        {
            if (!installPending)
            {
                RuntimeUpdateStatus.Text = "Checking the official llama.cpp release…";
                pendingRuntimeUpdate = await runtimePacks.CheckForUpdateAsync(RuntimeUpdateHttp, backend, token);
                if (pendingRuntimeUpdate is null)
                {
                    var active = runtimePacks.GetActivePack(backend);
                    RuntimeUpdateStatus.Text = $"{backend} {active.Version} is up to date.";
                    RecordRuntimeUpdateCheck(backend);
                    return;
                }
                RuntimeUpdateStatus.Text = $"{backend} {pendingRuntimeUpdate.Build} is available "
                    + $"({pendingRuntimeUpdate.Bytes / 1048576d:0.#} MB).";
            }

            if ((!automatic && !installPending) || pendingRuntimeUpdate is not { } update || update.Backend != backend)
                return;

            RuntimeUpdateStatus.Text = $"Downloading {backend} {update.Build}…";
            var progress = new Progress<double>(value =>
            {
                if (runtimeUpdateCancellation == source && !runtimeUpdateApplying && !token.IsCancellationRequested)
                    RuntimeUpdateStatus.Text = $"Downloading {backend} {update.Build}… {value:P0}";
            });
            var pack = await runtimePacks.DownloadUpdateAsync(RuntimeUpdateHttp, update, token, progress);
            token.ThrowIfCancellationRequested();
            var loadedPath = worker?.ModelPath;
            var testModel = new[] { loadedPath, EffectiveChatModelPath }.FirstOrDefault(ModelLibrary.CanAssignTextModel)
                ?? CompatibleTextModels().FirstOrDefault();
            if (!CanApplyRuntimeUpdate || selectedBackend != backend || !File.Exists(testModel))
            {
                RuntimeUpdateStatus.Text = !File.Exists(testModel)
                    ? $"Downloaded {update.Build}. Select a local model to finish installing it."
                    : $"Downloaded {update.Build}. Installation can finish when {backend} is selected and Arcanum is idle.";
                nextRuntimeUpdateAttempt = DateTimeOffset.UtcNow.AddMinutes(2);
                return;
            }

            runtimeUpdateApplying = true;
            RefreshControls();
            RuntimeUpdateStatus.Text = $"Testing {backend} {update.Build} with a local model…";
            try
            {
                await ReleaseWorkerAsync();
                await runtimePacks.TestAsync(pack.Id, testModel!, backend == ComputeBackend.Vulkan ? ActiveVulkanDevice : null, token);
                await runtimePacks.ActivateAsync(pack.Id, (_, current) =>
                    Dispatcher.InvokeAsync(() => ReloadAfterRuntimeUpdateAsync(loadedPath, current)).Task.Unwrap(), token);
            }
            finally
            {
                if (worker is null && loadedPath is not null && !closing)
                    await EnsureWorkerAsync(loadedPath, CancellationToken.None, allowBackendFallback: false);
            }
            pendingRuntimeUpdate = null;
            RecordRuntimeUpdateCheck(backend);
            RuntimeUpdateStatus.Text = $"Installed and activated {backend} {update.Build}.";
        }
        catch (OperationCanceledException)
        {
            RuntimeUpdateStatus.Text = token.IsCancellationRequested ? "Runtime update stopped or timed out." : "The update connection timed out.";
        }
        catch (Exception error)
        {
            RuntimeUpdateStatus.Text = $"Runtime update could not finish. {error.Message}";
        }
        finally
        {
            runtimeUpdateApplying = runtimeUpdateAutomatic = false;
            runtimeUpdateCancellation = null;
            source.Dispose();
            if (!closing)
                RefreshControls();
        }
    }

    private async Task<bool> ReloadAfterRuntimeUpdateAsync(string? loadedPath, CancellationToken token)
    {
        if (loadedPath is null)
            return true;
        if (closing)
            return false;
        await ReleaseWorkerAsync();
        await EnsureWorkerAsync(loadedPath, token, allowBackendFallback: false);
        return WorkerMatches(loadedPath);
    }

    private void RecordRuntimeUpdateCheck(ComputeBackend backend)
    {
        var now = DateTimeOffset.UtcNow;
        desktopPreferences = backend == ComputeBackend.Cpu
            ? desktopPreferences with { CpuRuntimeUpdateCheck = now }
            : desktopPreferences with { VulkanRuntimeUpdateCheck = now };
        SavePreferences();
    }
}
