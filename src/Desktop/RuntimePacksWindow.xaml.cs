using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Arcanum.LocalServices;
using Microsoft.Win32;

namespace Arcanum.Desktop;

internal partial class RuntimePacksWindow : Window
{
    private readonly RuntimePackManager manager;
    private readonly ComputeBackend selectedBackend;
    private readonly Func<ComputeBackend, CancellationToken, Task<bool>> reloadRuntime;
    private readonly string? vulkanDevice;
    private string? testModel;
    private CancellationTokenSource? operation;
    private PackRow? SelectedPack => PackList.SelectedItem as PackRow;

    internal RuntimePacksWindow(RuntimePackManager manager, string? selectedModelPath, ComputeBackend selectedBackend,
        Func<ComputeBackend, CancellationToken, Task<bool>> reloadRuntime, string? vulkanDevice = null)
    {
        this.manager = manager;
        this.selectedBackend = selectedBackend;
        this.reloadRuntime = reloadRuntime;
        this.vulkanDevice = vulkanDevice;
        testModel = ModelLibrary.CanAssignTextModel(selectedModelPath) ? selectedModelPath : null;
        InitializeComponent();
        RefreshPacks();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        WindowAppearance.MatchCaptionToContent(this);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (operation is not null)
        {
            operation.Cancel();
            e.Cancel = true;
        }
        base.OnClosing(e);
    }

    private async void ImportManifest_Click(object sender, RoutedEventArgs e)
    {
        var open = new OpenFileDialog
        {
            Title = "Choose a runtime pack manifest",
            Filter = "Runtime pack manifest (*.json)|*.json",
            CheckFileExists = true
        };
        if (open.ShowDialog(this) == true)
            await ImportAsync(open.FileName);
    }

    private async void ImportFolder_Click(object sender, RoutedEventArgs e)
    {
        var open = new OpenFolderDialog { Title = "Choose a folder containing runtime-pack.json" };
        if (open.ShowDialog(this) == true)
            await ImportAsync(Path.Combine(open.FolderName, RuntimePackManager.ManifestName));
    }

    private Task ImportAsync(string manifest) => RunAsync("Reading package information…", async token =>
    {
        var info = await manager.InspectAsync(manifest, token);
        var decision = MessagePrompt.Show(this,
            $"{BackendName(info.Backend)} {info.Version}\nSource declared by the package: {info.Origin}\nSize: {DisplayBytes(info.Bytes)}\n\n"
            + "Only test packages from a publisher you trust. A test runs the native worker with this Windows account.",
            "Import runtime pack", MessageBoxButton.OKCancel, MessageBoxImage.Information);
        if (decision != MessageBoxResult.OK)
            return "Import cancelled.";

        PackStatus.Text = "Copying and checking SHA-256 hashes…";
        PackProgress.Value = 0;
        PackProgress.Visibility = Visibility.Visible;
        PackPercentage.Text = "0%";
        PackPercentage.Visibility = Visibility.Visible;
        var progress = new Progress<double>(value =>
        {
            PackProgress.Value = value;
            PackPercentage.Text = $"{Math.Floor(Math.Clamp(value, 0, 1) * 100):0}%";
        });
        var imported = await manager.ImportAsync(manifest, token, progress);
        RefreshPacks(imported.Id, imported.Backend);
        return "Pack staged. Run a smoke test to make it eligible for activation.";
    });

    private void ChooseTestModel_Click(object sender, RoutedEventArgs e) => ChooseTestModel();

    private bool ChooseTestModel()
    {
        var open = new OpenFileDialog { Title = "Choose a local model for the smoke test", Filter = "GGUF model (*.gguf)|*.gguf" };
        if (open.ShowDialog(this) != true)
            return false;
        if (ModelLibrary.AssignmentError(open.FileName, ModelAssignment.Text) is { } error)
        {
            MessagePrompt.Show(this, error, "Smoke test model", image: MessageBoxImage.Warning);
            return false;
        }
        testModel = open.FileName;
        RefreshControls();
        return true;
    }

    private async void Verify_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedPack?.Info is not { } pack)
            return;
        await RunAsync("Checking installed files…", async token =>
        {
            await manager.VerifyAsync(pack.Id, token);
            return "The installed files match the manifest.";
        });
    }

    private async void Test_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedPack?.Info is not { } pack || !File.Exists(testModel) && !ChooseTestModel())
            return;
        var model = testModel!;
        await RunAsync("Loading the test model and running a short local workload…", async token =>
        {
            var result = await manager.TestAsync(pack.Id, model, vulkanDevice, token);
            return $"Smoke test passed on {result.Device}. {result.GeneratedTokens} tokens at "
                + $"{result.GenerationTokensPerSecond:F1} tokens/s.";
        });
    }

    private async void Activate_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedPack?.Info is not { } pack)
            return;
        await RunAsync("Activating the tested runtime pack…", async token =>
        {
            await manager.ActivateAsync(pack.Id, ReloadOnUiAsync, token);
            return $"{BackendName(pack.Backend)} {pack.Version} is active.";
        });
    }

    private async void RollBack_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedPack?.Info is not { } pack)
            return;
        await RunAsync("Restoring the previous runtime pack…", async token =>
        {
            await manager.RollBackAsync(pack.Backend, ReloadOnUiAsync, token);
            var active = manager.GetActivePack(pack.Backend);
            RefreshPacks(active.Id, active.Backend);
            return $"{BackendName(pack.Backend)} restored to {active.Version}.";
        });
    }

    private async void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedPack?.Info is not { } pack ||
            MessagePrompt.Show(this, $"Remove the app's copy of {BackendName(pack.Backend)} {pack.Version}?",
                "Remove runtime pack", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
            return;
        await RunAsync("Removing the staged pack…", _ =>
        {
            manager.Remove(pack.Id);
            return Task.FromResult("Pack removed.");
        });
    }

    private Task<bool> ReloadOnUiAsync(ComputeBackend backend, CancellationToken token) =>
        Dispatcher.InvokeAsync(() => reloadRuntime(backend, token)).Task.Unwrap();

    private async Task RunAsync(string starting, Func<CancellationToken, Task<string>> work)
    {
        if (operation is not null)
            return;
        using var cancellation = new CancellationTokenSource();
        operation = cancellation;
        PackStatus.Text = starting;
        RefreshControls();
        try { PackStatus.Text = await work(cancellation.Token); }
        catch (OperationCanceledException) { PackStatus.Text = "Runtime operation cancelled."; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException
            or InvalidOperationException or HttpRequestException or TimeoutException or Win32Exception)
        {
            PackStatus.Text = error.Message;
        }
        finally
        {
            operation = null;
            PackProgress.Visibility = Visibility.Collapsed;
            PackPercentage.Visibility = Visibility.Collapsed;
            RefreshPacks();
        }
    }

    private void RefreshPacks(string? id = null, ComputeBackend? backend = null)
    {
        id ??= SelectedPack?.Info.Id;
        backend ??= SelectedPack?.Info.Backend ?? selectedBackend;
        IReadOnlyList<RuntimePackInfo> packs;
        try { packs = manager.List(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            packs = [];
            PackStatus.Text = "Runtime packs could not be read. Check access to the app data folder.";
        }
        var rows = packs.Select(info => new PackRow(info, $"{BackendName(info.Backend)} · {info.Version}" +
            (info.Active ? " · Active" : info.Rollback ? " · Rollback" : ""))).ToArray();
        PackList.ItemsSource = rows;
        PackList.SelectedItem = rows.FirstOrDefault(row => row.Info.Id == id && row.Info.Backend == backend)
            ?? rows.FirstOrDefault(row => row.Info.Backend == backend && row.Info.Active) ?? rows.FirstOrDefault();
        Storage.Text = manager.AvailableBytes() is { } bytes ? $"{DisplayBytes(bytes)} free in runtime storage."
            : "Free space is unavailable.";
        RefreshControls();
    }

    private void PackList_SelectionChanged(object sender, SelectionChangedEventArgs e) => RefreshControls();

    private void RefreshControls()
    {
        var pack = SelectedPack?.Info;
        var idle = operation is null;
        ImportButtons(idle);
        PackList.IsEnabled = idle;
        var managed = pack is { Bundled: false };
        VerifyButton.IsEnabled = idle && managed && pack!.Installed;
        TestButton.IsEnabled = idle && managed && pack!.Installed;
        ActivateButton.IsEnabled = idle && managed && pack is { Installed: true, Verified: true, Tested: true, Active: false };
        RollbackButton.IsEnabled = idle && pack is not null && PackList.Items.OfType<PackRow>()
            .Any(row => row.Info.Backend == pack.Backend && row.Info.Rollback);
        RemoveButton.IsEnabled = idle && managed && pack is { Active: false, Rollback: false };
        CancelOperation.Visibility = idle ? Visibility.Collapsed : Visibility.Visible;
        CloseButton.IsEnabled = idle;
        TestModelLabel.Text = File.Exists(testModel) ? $"Test model: {Path.GetFileName(testModel)}"
            : "Choose a local GGUF to run a smoke test.";
        PackTitle.Text = SelectedPack?.Title ?? "Select a runtime pack";
        PackDetails.Text = pack is null ? "" :
            $"Publisher/source: {pack.Origin}\nPackage size: {DisplayBytes(pack.Bytes)}\n" +
            $"Compatibility: Windows x64 · {BackendName(pack.Backend)}\n" +
            (pack.Installed ? pack.Bundled ? "Bundled with Arcanum." : pack.Tested
                ? $"Verified and tested on {pack.TestedDevice}." : pack.Verified
                    ? "Verified. A smoke test is required." : "Verification is required." : "Runtime files are unavailable.") +
            (pack.Active ? "\nUsed by local chat for this backend." : "");
        PackNotes.Text = pack?.ReleaseNotes ?? "";
    }

    private void ImportButtons(bool enabled) => ManifestButton.IsEnabled = FolderButton.IsEnabled = TestModelButton.IsEnabled = enabled;
    private void CancelOperation_Click(object sender, RoutedEventArgs e) => operation?.Cancel();
    private void Close_Click(object sender, RoutedEventArgs e) => Close();
    internal static string BackendName(ComputeBackend backend) => backend == ComputeBackend.Cpu ? "CPU" : "Vulkan";
    internal static string DisplayBytes(long bytes) => bytes >= 1073741824 ? $"{bytes / 1073741824.0:F2} GiB"
        : bytes >= 1048576 ? $"{bytes / 1048576.0:F1} MiB" : $"{bytes:N0} bytes";
    private sealed record PackRow(RuntimePackInfo Info, string Title);
}
