using System.IO;
using System.Net;
using System.Net.Sockets;
using Arcanum.ToolHost;

internal static class IsolationChecks
{
    public static async Task RunAsync(string scratch)
    {
        var directory = Path.Combine(Path.GetFullPath(scratch), $"isolation-{Guid.NewGuid():N}");
        var staged = Path.Combine(directory, "staged");
        Directory.CreateDirectory(staged);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(staged, "allowed.txt"), "STAGED_CONTENT");
            await File.WriteAllTextAsync(Path.Combine(directory, "outside.txt"), "OUTSIDE_SECRET_FIXTURE");
            await File.WriteAllTextAsync(Path.Combine(staged, "probe.cmd"), """
                @echo off
                type allowed.txt
                echo READ_EXIT=%ERRORLEVEL%
                type ..\outside.txt
                echo PRIVATE_EXIT=%ERRORLEVEL%
                """);

            var timeout = TimeSpan.FromSeconds(15);
            using var session = new AppContainerSession(staged);
            var command = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            var files = await session.RunAsync(command, ["/d", "/q", "/c", "probe.cmd"], timeout);
            if (!files.Output.Contains("STAGED_CONTENT", StringComparison.Ordinal) ||
                !files.Output.Contains("READ_EXIT=0", StringComparison.Ordinal) ||
                files.Output.Contains("OUTSIDE_SECRET_FIXTURE", StringComparison.Ordinal) ||
                files.Output.Contains("PRIVATE_EXIT=0", StringComparison.Ordinal) ||
                !files.Output.Contains("PRIVATE_EXIT=", StringComparison.Ordinal))
                throw new InvalidOperationException($"The file isolation fixture did not show one allowed and one denied read. {files.Output}");
            Console.WriteLine("AppContainer read the staged file and denied the adjacent unscoped file.");

            await File.WriteAllTextAsync(Path.Combine(staged, "stdio.cmd"), """
                @echo off
                set /p request=
                echo LOG_LINE 1>&2
                echo RESPONSE_%request%
                """);
            var stdio = await session.ExchangeAsync(command, ["/d", "/q", "/c", "stdio.cmd"],
                (input, output) =>
                {
                    using var writer = new StreamWriter(input, leaveOpen: true) { AutoFlush = true };
                    using var reader = new StreamReader(output, leaveOpen: true);
                    writer.WriteLine("REQUEST");
                    return reader.ReadLine();
                }, timeout);
            if (stdio != "RESPONSE_REQUEST")
                throw new InvalidOperationException("The isolated stdio response was missing or mixed with stderr.");
            Console.WriteLine("AppContainer exchanged a stdio request with a separate stderr stream.");

            var curl = Path.Combine(Environment.SystemDirectory, "curl.exe");
            var control = await session.RunAsync(curl, ["--version"], timeout);
            if (control.ExitCode != 0 || !control.Output.Contains("curl ", StringComparison.Ordinal))
                throw new InvalidOperationException($"curl did not run in the isolated fixture. {control.Output}");
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            using (var reference = new TcpClient())
            {
                var port = ((IPEndPoint)listener.LocalEndpoint).Port;
                await reference.ConnectAsync(IPAddress.Loopback, port);
                using var accepted = await listener.AcceptTcpClientAsync();
            }
            using var observe = new CancellationTokenSource();
            var networkProbe = listener.AcceptTcpClientAsync(observe.Token).AsTask();
            try
            {
                var target = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/";
                var network = await session.RunAsync(curl, ["--noproxy", "*", "--max-time", "2", "-sS", target], timeout);
                if (network.ExitCode == 0 || networkProbe.IsCompletedSuccessfully)
                    throw new InvalidOperationException("The isolated process reached the fixture listener.");
                Console.WriteLine("AppContainer could launch curl but could not connect to the fixture loopback listener.");
            }
            finally
            {
                await observe.CancelAsync();
                try { using var unexpected = await networkProbe; }
                catch (OperationCanceledException) { }
            }
        }
        finally
        {
            // This uniquely named directory contains only this run's fixtures.
            Directory.Delete(directory, recursive: true);
        }
    }
}
