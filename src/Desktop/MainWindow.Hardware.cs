using System.ComponentModel;
using System.IO;
using System.Windows.Controls;
using Arcanum.LocalServices;

namespace Arcanum.Desktop;

public partial class MainWindow
{
    private readonly CancellationTokenSource hardwareLifetime = new();
    private Task<VulkanAdapter[]?>? hardwareScan;
    private string? scannedRuntimeRoot;
    private VulkanAdapter[]? adapters;
    private VulkanAdapter? preferredAdapter;
    private int? cpuThreads;
    private bool updatingHardwareControls;

    private VulkanAdapter? RecommendedAdapter => adapters?.FirstOrDefault();
    private VulkanAdapter? SelectedAdapter => adapters?.FirstOrDefault(adapter => adapter == preferredAdapter)
        ?? adapters?.FirstOrDefault(adapter => adapter.Name == preferredAdapter?.Name);
    private string ActiveVulkanDevice => (SelectedAdapter ?? RecommendedAdapter)?.Id ?? "Vulkan0";

    private void InitializeHardwareControls()
    {
        CpuThreadsChoice.ItemsSource = new[] { "Automatic (performance profile)" }
            .Concat(Enumerable.Range(1, Environment.ProcessorCount).Select(count => count.ToString()));
        CpuThreadsChoice.SelectedIndex = cpuThreads ?? 0;
    }

    private Task<VulkanAdapter[]?> RefreshHardwareAsync()
    {
        if (closing)
            return Task.FromResult(adapters);

        var root = runtimePacks.ResolveRuntimeRoot(ComputeBackend.Vulkan);
        if (hardwareScan is not null && string.Equals(root, scannedRuntimeRoot, StringComparison.OrdinalIgnoreCase))
            return hardwareScan;

        scannedRuntimeRoot = root;
        adapters = null;
        HardwareRecommendation.Text = "Detecting graphics hardware…";
        VulkanDeviceChoice.IsEnabled = false;
        return hardwareScan = ScanHardwareAsync(root);
    }

    private async Task<VulkanAdapter[]?> ScanHardwareAsync(string root)
    {
        var token = hardwareLifetime.Token;
        VulkanAdapter[]? detected = null;
        try
        {
            var trustedRoot = await runtimePacks.ResolveRuntimeRootAsync(ComputeBackend.Vulkan, token);
            detected = await VulkanAdapter.DetectAsync(trustedRoot, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception
            or InvalidOperationException or System.Text.Json.JsonException)
        {
            System.Diagnostics.Trace.TraceWarning("Vulkan hardware detection failed ({0}).", error.GetType().Name);
        }

        if (closing || root != scannedRuntimeRoot)
            return detected;

        adapters = detected;
        updatingHardwareControls = true;
        try
        {
            var choices = new[] { new AdapterChoice("Automatic (recommended adapter)", null) }
                .Concat((detected ?? []).Select(adapter => new AdapterChoice($"{adapter.Name} ({adapter.Id})", adapter)))
                .ToArray();
            VulkanDeviceChoice.ItemsSource = choices;
            VulkanDeviceChoice.SelectedItem = choices.First(choice => choice.Adapter == SelectedAdapter);
        }
        finally
        {
            updatingHardwareControls = false;
        }
        HardwareRecommendation.Text = RecommendedAdapter is { } recommended
            ? $"Recommended by hardware detection: {recommended.Name} · Vulkan"
            : detected is not null ? "Recommended by hardware detection: CPU · No Vulkan GPU detected."
            : "Vulkan hardware detection is unavailable.";
        if (preferredAdapter is not null && SelectedAdapter is null && RecommendedAdapter is not null)
            HardwareRecommendation.Text += $" Saved GPU ({preferredAdapter.Name}) is unavailable. Using the recommended adapter.";
        RefreshControls();
        return detected;
    }

    private async void VulkanDevice_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || updatingHardwareControls || closing || LocalRuntimeBusy || cancellation is not null ||
            VulkanDeviceChoice.SelectedItem is not AdapterChoice choice)
            return;

        preferredAdapter = choice.Adapter;
        if (autoBackend)
            selectedBackend = ComputeBackend.Vulkan;
        backendFallback = null;
        RuntimeStatus.Text = SavePreferences()
            ? $"Vulkan will use {(SelectedAdapter ?? RecommendedAdapter)?.Name ?? "the default adapter"}."
            : "Windows could not save the GPU preference.";
        await ReloadForHardwareChoiceAsync();
    }

    private async void CpuThreads_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || closing || LocalRuntimeBusy || cancellation is not null || CpuThreadsChoice.SelectedIndex < 0)
            return;

        cpuThreads = CpuThreadsChoice.SelectedIndex == 0 ? null : CpuThreadsChoice.SelectedIndex;
        if (!SavePreferences())
            RuntimeStatus.Text = "Windows could not save the CPU thread preference.";
        UpdateRuntimePreferenceDescription();
        await ReloadForHardwareChoiceAsync();
    }

    private Task ReloadForHardwareChoiceAsync() =>
        worker is not null && PrimaryWorkspaceModel is { } path ? SelectModelAsync(path) : Task.CompletedTask;

    private sealed record AdapterChoice(string Label, VulkanAdapter? Adapter);
}
