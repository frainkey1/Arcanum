using System.Diagnostics;
using System.Text.RegularExpressions;
using Arcanum.ToolHost;

namespace Arcanum.LocalServices;

public sealed partial record VulkanAdapter(string Id, string Name, int? FreeMiB = null)
{
    // The worker lists adapters in its preferred order, with its default device first.
    public static async Task<VulkanAdapter[]?> DetectAsync(string runtimeRoot, CancellationToken token)
    {
        var directory = Path.Combine(runtimeRoot, "vulkan");
        var start = LlamaWorker.CreateStartInfo(directory);
        start.ArgumentList.Add("--list-devices");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        using var job = new WindowsJob();
        using var process = new Process { StartInfo = start };
        if (!process.Start())
            return null;

        try
        {
            if (!process.HasExited)
            {
                try { job.Own(process); }
                catch (System.ComponentModel.Win32Exception) when (process.HasExited) { }
            }
            var output = process.StandardOutput.ReadToEndAsync(deadline.Token);
            var errors = process.StandardError.ReadToEndAsync(deadline.Token);
            await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            var lines = (await output.ConfigureAwait(false) + "\n" + await errors.ConfigureAwait(false)).Split('\n');
            if (process.ExitCode != 0 || !lines.Any(line => line.Trim() == "Available devices:"))
                return null;

            var devices = lines.Select(line => DeviceLine().Match(line.Trim()))
                .Where(match => match.Success)
                .Select(match => new VulkanAdapter(match.Groups[1].Value, match.Groups[2].Value,
                    int.TryParse(match.Groups[3].Value, out var free) ? free : null))
                .DistinctBy(device => device.Id).ToArray();
            return devices.Length > 0 || lines.Any(line => line.Trim() == "(none)") ? devices : null;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(); }
                catch (InvalidOperationException) when (process.HasExited) { }
            }
        }
    }

    [GeneratedRegex(@"^(Vulkan[0-9]+): (.+) \([0-9]+ MiB, ([0-9]+) MiB free\)$")]
    private static partial Regex DeviceLine();
}
