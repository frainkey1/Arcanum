using System.Diagnostics;
using System.IO;
using System.Net.Http;
using Arcanum.Core;
using Arcanum.LocalServices;

internal static class HardwareChecks
{
    public static async Task RunAsync(string runtime, string model)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        foreach (var backend in new[] { ComputeBackend.Cpu, ComputeBackend.Vulkan })
        {
            var timer = Stopwatch.StartNew();
            await using var worker = await LlamaWorker.StartAsync(runtime, model, backend, deadline.Token);
            var pid = worker.ProcessId;
            var load = timer.Elapsed;
            var config = worker.ReadStartupLog();
            var gpu = config.FirstOrDefault(line => line.Contains("using device Vulkan0 (AMD Radeon RX 9070 XT)", StringComparison.Ordinal));
            var offload = config.FirstOrDefault(line => line.Contains("offloaded", StringComparison.OrdinalIgnoreCase)
                && line.Contains("layers", StringComparison.OrdinalIgnoreCase)
                && !line.Contains("offloaded 0/", StringComparison.OrdinalIgnoreCase));
            if (backend == ComputeBackend.Vulkan && (gpu is null || offload is null))
                throw new InvalidOperationException($"Vulkan did not report active GPU layers.\n{string.Join('\n', config.TakeLast(35))}");
            if (backend == ComputeBackend.Cpu && offload is not null)
                throw new InvalidOperationException("The CPU-only check unexpectedly reported GPU offload.");

            var contextTokens = await worker.CountContextTokensAsync([new(ChatRole.User, "Count this short input.")], deadline.Token);
            if (contextTokens <= 0 || contextTokens >= worker.ContextSize)
                throw new InvalidOperationException($"{backend}: the composer did not receive a valid token count.");
            timer.Restart();
            var first = TimeSpan.Zero;
            var reply = new System.Text.StringBuilder();
            var fragments = 0;
            await foreach (var delta in worker.StreamAsync([new(ChatRole.User, "Say hello in one short sentence.")], deadline.Token))
            {
                if (fragments++ == 0)
                    first = timer.Elapsed;
                reply.Append(delta);
            }
            if (fragments == 0 || string.IsNullOrWhiteSpace(reply.ToString()))
                throw new InvalidOperationException($"{backend}: no real response arrived.");
            if (worker.LastStatistics is not { OutputTokens: > 0, OutputTokensPerSecond: > 0 } stats)
                throw new InvalidOperationException($"{backend}: the engine did not report generation timings.");
            using var runningProcess = Process.GetProcessById(pid);
            Console.WriteLine($"{backend}: load {load.TotalSeconds:F2}s; first visible text {first.TotalSeconds:F2}s; " +
                $"{stats.OutputTokens} tokens at {stats.OutputTokensPerSecond:F1} tokens/s; " +
                $"worker working set {runningProcess.WorkingSet64 / 1048576.0:F1} MiB.");
            if (offload is not null)
                Console.WriteLine(offload.Trim());
            if (gpu is not null)
                Console.WriteLine(gpu.Trim());
            foreach (var buffer in config.Where(line => line.Contains("Vulkan0 ", StringComparison.Ordinal) &&
                         line.Contains("buffer size", StringComparison.Ordinal)))
                Console.WriteLine(buffer.Trim());

            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            var received = false;
            var cancelled = false;
            try
            {
                await foreach (var delta in worker.StreamAsync(
                    [new(ChatRole.User, "Write a long story about a railway. Use several paragraphs.")], cancel.Token))
                {
                    received = delta.Length > 0;
                    if (received)
                        cancel.Cancel();
                }
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested && !deadline.IsCancellationRequested)
            {
                cancelled = true;
            }
            if (!received || !cancelled)
                throw new InvalidOperationException($"{backend}: stopping a live reply was not observed.");
            using var retry = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            retry.CancelAfter(TimeSpan.FromSeconds(30));
            var followup = 0;
            await foreach (var delta in worker.StreamAsync([new(ChatRole.User, "Say hi and stop.")], retry.Token))
                followup += delta.Length;
            if (followup == 0)
                throw new InvalidOperationException($"{backend}: the worker could not serve the next reply after Stop.");

            if (backend == ComputeBackend.Cpu)
                await VerifyWorkerCrashAsync(worker, runningProcess, deadline.Token);

            await worker.DisposeAsync();
            try
            {
                using var process = Process.GetProcessById(pid);
                if (!process.HasExited)
                    throw new InvalidOperationException($"{backend}: worker {pid} remained alive after disposal.");
            }
            catch (ArgumentException) { }
            Console.WriteLine($"{backend}: Stop, next reply, and worker cleanup passed.");
        }
    }

    private static async Task VerifyWorkerCrashAsync(LlamaWorker worker, Process process, CancellationToken token)
    {
        var killed = false;
        try
        {
            await foreach (var fragment in worker.StreamAsync(
                [new(ChatRole.User, "Write twenty paragraphs about a railway.")], token))
            {
                if (killed)
                    continue;
                process.Kill();
                await process.WaitForExitAsync(token);
                killed = true;
            }
        }
        catch (Exception error) when (killed && error is IOException or HttpRequestException)
        {
            Console.WriteLine("An unexpected worker exit interrupted the active stream.");
            return;
        }
        throw new InvalidOperationException("The active stream did not detect the forced worker crash.");
    }
}
