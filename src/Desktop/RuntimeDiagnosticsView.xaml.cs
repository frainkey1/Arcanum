using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Controls;
using Arcanum.LocalServices;
using Microsoft.Win32;

namespace Arcanum.Desktop;

internal partial class RuntimeDiagnosticsView : UserControl
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter<ComputeBackend>(allowIntegerValues: false) }
    };
    private readonly RuntimePackManager manager;
    private readonly Func<(string? ModelPath, ComputeBackend Backend)> readSelection;
    private readonly Func<RuntimeDiagnosticsSnapshot> readDiagnostics;
    private readonly Func<CancellationToken, Task> retryModel;
    private readonly Func<Task> openModelLibrary;
    private readonly Action benchmarkActivityChanged;
    private readonly Func<ComputeBackend, CancellationToken, Task<(string? Device, int? Threads)>> readBenchmarkHardware;
    private readonly ObservableCollection<BenchmarkRow> results = [];
    private string? benchmarkModel;
    private ReplyTiming? replyAfterLoad;
    private ReplyTiming? replyWithLoadedModel;
    private CancellationTokenSource? operation;
    private Task activeTask = Task.CompletedTask;
    internal bool IsBenchmarkRunning { get; private set; }

    internal RuntimeDiagnosticsView(RuntimePackManager manager, Func<(string? ModelPath, ComputeBackend Backend)> readSelection,
        Func<RuntimeDiagnosticsSnapshot> readDiagnostics, Func<CancellationToken, Task> retryModel,
        Func<Task> openModelLibrary, Action benchmarkActivityChanged,
        Func<ComputeBackend, CancellationToken, Task<(string? Device, int? Threads)>> readBenchmarkHardware)
    {
        this.manager = manager;
        this.readSelection = readSelection;
        this.readDiagnostics = readDiagnostics;
        this.retryModel = retryModel;
        this.openModelLibrary = openModelLibrary;
        this.benchmarkActivityChanged = benchmarkActivityChanged;
        this.readBenchmarkHardware = readBenchmarkHardware;
        InitializeComponent();
        BenchmarkList.ItemsSource = results;
        UpdateLiveReplyTimings();
        RefreshControls();
    }

    internal void RecordReplyTiming(string workspace, string modelName, ComputeBackend backend, TimeSpan firstReply, TimeSpan modelLoad)
    {
        var measurement = new ReplyTiming(workspace, modelName, backend, firstReply.TotalSeconds, modelLoad.TotalSeconds);
        if (modelLoad > TimeSpan.Zero)
            replyAfterLoad = measurement;
        else
            replyWithLoadedModel = measurement;
        UpdateLiveReplyTimings();
    }

    private void UpdateLiveReplyTimings()
    {
        ReplyAfterLoadText.Text = replyAfterLoad is { } cold
            ? $"Model loaded for reply · {Describe(cold)} · {cold.ModelLoadSeconds:F3}s loading the model"
            : "Model loaded for reply · No sample this session";
        ReplyWithLoadedModelText.Text = replyWithLoadedModel is { } warm
            ? $"Model already loaded · {Describe(warm)}"
            : "Model already loaded · No sample this session";

        static string Describe(ReplyTiming timing) =>
            $"{timing.FirstReplySeconds:F3}s to first text · {timing.Workspace} · {timing.ModelName} · {RuntimePacksWindow.BackendName(timing.Backend)}";
    }

    internal Task StopAsync()
    {
        operation?.Cancel();
        return activeTask;
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshReportAsync();

    internal Task RefreshReportAsync() => RunAsync("Checking the model, worker and runtime storage…", async token =>
    {
        await CaptureReportAsync(token);
        return "Checks finished. Review the report before saving a copy.";
    });

    private async Task CaptureReportAsync(CancellationToken token)
    {
        var state = readDiagnostics();
        var (selectedModelPath, selectedBackend) = readSelection();
        var modelCheck = await CheckModelAsync(selectedModelPath, token);
        var cpu = await CheckRuntimeAsync(ComputeBackend.Cpu, token);
        var vulkan = await CheckRuntimeAsync(ComputeBackend.Vulkan, token);
        var last = results.FirstOrDefault()?.Result;
        Report.Text = JsonSerializer.Serialize(new
        {
            reportVersion = 1,
            capturedAtUtc = DateTimeOffset.UtcNow,
            platform = RuntimeInformation.OSArchitecture.ToString(),
            chat = new { active = state.ChatBusy, knownModels = state.KnownModels },
            model = modelCheck,
            worker = new
            {
                backend = RuntimePacksWindow.BackendName(selectedBackend),
                state = state.WorkerLoading ? "loading" : state.WorkerFaulted ? "failed"
                    : state.WorkerRunning ? "running" : "stopped",
                transport = "authenticated loopback",
                lifetime = "Windows Job object"
            },
            runtime = new { cpu, vulkan, freeBytes = manager.AvailableBytes() },
            localApi = new { enabled = state.LocalApiEnabled, configuredClients = state.LocalApiClients },
            liveChatLatency = new { modelLoadedForReply = RedactTiming(replyAfterLoad), modelAlreadyLoaded = RedactTiming(replyWithLoadedModel) },
            latestBenchmark = last is null ? null : new { backend = last.Backend.ToString(), last.PromptTokensPerSecond,
                last.GenerationTokensPerSecond, last.StartupSeconds, last.FirstTokenSeconds }
        }, Json);
    }

    private static object? RedactTiming(ReplyTiming? timing) => timing is null ? null : new
    {
        timing.Workspace, timing.Backend, timing.FirstReplySeconds, timing.ModelLoadSeconds
    };

    private async Task<RuntimeCheck> CheckRuntimeAsync(ComputeBackend backend, CancellationToken token)
    {
        var pack = manager.GetActivePack(backend);
        var integrity = pack.Installed ? "bundled" : "missing";
        if (pack.Installed && !pack.Bundled)
        {
            try
            {
                await manager.ResolveRuntimeRootAsync(backend, token);
                integrity = "verified";
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
            {
                integrity = "repair required";
            }
        }
        return new(pack.Bundled ? "bundled" : "imported", pack.Bundled ? pack.Version : null, pack.Installed,
            pack.Tested, integrity);
    }

    private static async Task<string> CheckModelAsync(string? file, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(file))
            return "no model selected";
        try
        {
            await using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 4096,
                FileOptions.Asynchronous);
            var header = new byte[4];
            return await input.ReadAtLeastAsync(header, 4, false, token) == 4 && header.AsSpan().SequenceEqual("GGUF"u8)
                ? "GGUF header readable" : "invalid GGUF header";
        }
        catch (FileNotFoundException) { return "model file missing"; }
        catch (DirectoryNotFoundException) { return "model folder missing"; }
        catch (UnauthorizedAccessException) { return "model access denied"; }
        catch (IOException) { return "model file unreadable"; }
    }

    private void ChooseModel_Click(object sender, RoutedEventArgs e)
    {
        var open = new OpenFileDialog { Title = "Choose a model for the benchmark", Filter = "GGUF model (*.gguf)|*.gguf" };
        var owner = Window.GetWindow(this);
        if (open.ShowDialog(owner) != true)
            return;
        if (ModelLibrary.AssignmentError(open.FileName, ModelAssignment.Text) is { } error)
        {
            MessagePrompt.Show(owner, error, "Benchmark model", image: MessageBoxImage.Warning);
            return;
        }
        benchmarkModel = open.FileName;
        RefreshControls();
    }

    private async void RunCpu_Click(object sender, RoutedEventArgs e) => await BenchmarkAsync(ComputeBackend.Cpu);
    private async void RunVulkan_Click(object sender, RoutedEventArgs e) => await BenchmarkAsync(ComputeBackend.Vulkan);

    private Task BenchmarkAsync(ComputeBackend backend)
    {
        if (readDiagnostics().ChatBusy || (benchmarkModel ?? readSelection().ModelPath) is not { } model || !ModelLibrary.CanAssignTextModel(model))
            return Task.CompletedTask;
        return RunAsync($"Running a fixed workload on {RuntimePacksWindow.BackendName(backend)}…", async token =>
        {
            var pack = manager.GetActivePack(backend);
            var root = await manager.ResolveRuntimeRootAsync(backend, token);
            var (device, threads) = await readBenchmarkHardware(backend, token);
            var measurement = await RuntimeBenchmark.MeasureAsync(root, model, backend, pack.Version, device, token, threads);
            var row = new BenchmarkRow(measurement, $"{RuntimePacksWindow.BackendName(backend)} · "
                + $"{measurement.PromptTokensPerSecond:F1} prompt tok/s · {measurement.GenerationTokensPerSecond:F1} generation tok/s");
            results.Insert(0, row);
            BenchmarkList.SelectedItem = row;
            await CaptureReportAsync(token);
            return "Benchmark completed.";
        }, benchmark: true);
    }

    private async void Retry_Click(object sender, RoutedEventArgs e)
    {
        if (readDiagnostics().ChatBusy)
            return;
        await RunAsync("Retrying the selected model…", async token =>
        {
            await retryModel(token);
            token.ThrowIfCancellationRequested();
            await CaptureReportAsync(token);
            return readDiagnostics().WorkerRunning ? "The worker is running." : "The worker did not start. Review the checks.";
        });
    }

    private async void Library_Click(object sender, RoutedEventArgs e) => await openModelLibrary();

    private void SaveReport_Click(object sender, RoutedEventArgs e) =>
        Save("arcanum-diagnostics.json", "JSON report (*.json)|*.json", _ => Report.Text);

    private void SaveBenchmark_Click(object sender, RoutedEventArgs e)
    {
        if (BenchmarkList.SelectedItem is BenchmarkRow row)
            Save("arcanum-benchmark", "JSON measurement (*.json)|*.json|CSV measurement (*.csv)|*.csv",
                index => index == 2 ? row.Result.ToCsv() : JsonSerializer.Serialize(row.Result, Json));
    }

    private void Save(string name, string filter, Func<int, string> content)
    {
        var dialog = new SaveFileDialog { FileName = name, Filter = filter, AddExtension = true };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true)
            return;
        try
        {
            File.WriteAllText(dialog.FileName, content(dialog.FilterIndex));
            Status.Text = "Saved to the selected file.";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Status.Text = "Windows could not write to that location. Choose another destination.";
        }
    }

    private Task RunAsync(string starting, Func<CancellationToken, Task<string>> work, bool benchmark = false)
    {
        if (operation is not null)
            return activeTask;
        var cancellation = new CancellationTokenSource();
        operation = cancellation;
        IsBenchmarkRunning = benchmark;
        Status.Text = starting;
        RefreshControls();
        if (benchmark)
            benchmarkActivityChanged();
        activeTask = RunOperationAsync(cancellation, work);
        return activeTask;
    }

    private async Task RunOperationAsync(CancellationTokenSource cancellation, Func<CancellationToken, Task<string>> work)
    {
        await Task.Yield();
        try
        {
            cancellation.Token.ThrowIfCancellationRequested();
            Status.Text = await work(cancellation.Token);
        }
        catch (OperationCanceledException) { Status.Text = "Diagnostic operation cancelled."; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
            or InvalidOperationException or HttpRequestException or TimeoutException or Win32Exception or JsonException)
        {
            Status.Text = error.Message;
        }
        finally
        {
            operation = null;
            cancellation.Dispose();
            var wasBenchmark = IsBenchmarkRunning;
            IsBenchmarkRunning = false;
            RefreshControls();
            if (wasBenchmark)
                benchmarkActivityChanged();
        }
    }

    private void BenchmarkList_SelectionChanged(object sender, SelectionChangedEventArgs e) => RefreshControls();

    internal void RefreshControls()
    {
        var idle = operation is null;
        var selectedModelPath = readSelection().ModelPath;
        var benchmarkPath = benchmarkModel ?? selectedModelPath;
        var modelReady = ModelLibrary.CanAssignTextModel(benchmarkPath);
        var workerIdle = !readDiagnostics().ChatBusy;
        RefreshButton.IsEnabled = idle;
        RetryButton.IsEnabled = idle && workerIdle && File.Exists(selectedModelPath);
        LibraryButton.IsEnabled = idle;
        ChooseModelButton.IsEnabled = idle;
        CpuButton.IsEnabled = VulkanButton.IsEnabled = idle && workerIdle && modelReady;
        SaveBenchmarkButton.IsEnabled = idle && BenchmarkList.SelectedItem is BenchmarkRow;
        SaveReportButton.IsEnabled = idle && !string.IsNullOrWhiteSpace(Report.Text);
        CancelButton.Visibility = idle ? Visibility.Collapsed : Visibility.Visible;
        BenchmarkList.Visibility = results.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        BenchmarkModelLabel.Text = modelReady ? $"{Path.GetFileName(benchmarkPath)} · fixed prompt, 64 generated tokens"
            : "Choose a local GGUF to compare CPU and Vulkan.";
        SelectedResult.Text = BenchmarkList.SelectedItem is BenchmarkRow row
            ? $"{row.Result.Device} · {row.Result.Quantization} · {row.Result.RuntimeVersion}\n"
                + $"{row.Result.PromptTokens} input tokens · {row.Result.GeneratedTokens} output tokens · "
                + $"{row.Result.StartupSeconds:F2}s model load · {row.Result.FirstTokenSeconds:F3}s to first token" : "";
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => operation?.Cancel();

    private sealed record RuntimeCheck(string Source, string? Version, bool Installed, bool Tested, string Integrity);
    private sealed record BenchmarkRow(RuntimeBenchmarkResult Result, string Label);
    private sealed record ReplyTiming(string Workspace, string ModelName, ComputeBackend Backend,
        double FirstReplySeconds, double ModelLoadSeconds);
}
