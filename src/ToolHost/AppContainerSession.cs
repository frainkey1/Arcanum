using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Arcanum.ToolHost;

public sealed class AppContainerSession : IDisposable
{
    private const int UseStandardHandles = 0x00000100;
    private const uint ExtendedStartupInfo = 0x00080000;
    private const uint NoWindow = 0x08000000;
    private const uint UnicodeEnvironment = 0x00000400;
    private readonly string profileName = $"Arcanum-Probe-{Guid.NewGuid():N}";
    private readonly string stagedDirectory;
    private nint sid;

    public AppContainerSession(string stagedDirectory)
    {
        this.stagedDirectory = Path.GetFullPath(stagedDirectory);
        if (!Directory.Exists(this.stagedDirectory))
            throw new DirectoryNotFoundException(this.stagedDirectory);
        if ((File.GetAttributes(this.stagedDirectory) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("The isolated staging directory cannot be a filesystem link.");
        var result = CreateAppContainerProfile(profileName, "Arcanum isolated tool",
            "Temporary capability-free AppContainer for Arcanum", 0, 0, out sid);
        if (result < 0)
            throw new InvalidOperationException($"Windows rejected AppContainer profile creation (0x{result:X8}).",
                Marshal.GetExceptionForHR(result));
        try
        {
            var directory = new DirectoryInfo(this.stagedDirectory);
            var security = directory.GetAccessControl();
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid), FileSystemRights.ReadAndExecute,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            directory.SetAccessControl(security);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    // Turn 1 exposes only the verification function through the test harness.
    public async Task<IsolatedResult> RunAsync(string executable, IReadOnlyList<string> arguments,
        TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(sid == 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        var command = new StringBuilder(string.Join(" ", arguments.Prepend(executable).Select(Quote)));
        var environment = IsolatedEnvironment();
        using var output = new InheritedPipe();
        using var input = new InheritedPipe();
        using var job = new WindowsJob();

        using var process = Start(executable, command, environment, input.Read, output.Write, job);
        input.Write.Dispose();
        input.Read.Dispose();
        output.Write.Dispose();

        var result = Task.Run(() => ReadOutput(output.Read), CancellationToken.None);
        try
        {
            await result.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
            var exit = await Task.Run(() => WaitForSingleObject(process, 5000), CancellationToken.None)
                .WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
            if (exit != 0)
                throw new TimeoutException("The isolated process did not exit.");
            if (!GetExitCodeProcess(process, out var code))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            return new(unchecked((int)code), await result.ConfigureAwait(false));
        }
        catch
        {
            job.Dispose();
            try { await result.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
            catch (Exception error) when (error is TimeoutException or IOException or ObjectDisposedException) { }
            throw;
        }
    }

    public async Task<T> ExchangeAsync<T>(string executable, IReadOnlyList<string> arguments,
        Func<Stream, Stream, T> exchange, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(sid == 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        var command = new StringBuilder(string.Join(" ", arguments.Prepend(executable).Select(Quote)));
        using var input = new InheritedPipe();
        using var output = new InheritedPipe();
        using var error = new InheritedPipe();
        using var job = new WindowsJob(maxProcesses: 8, memoryLimit: 512 * 1024 * 1024);
        using var process = Start(executable, command, IsolatedEnvironment(), input.Read, output.Write, job, error.Write);
        input.Read.Dispose();
        output.Write.Dispose();
        error.Write.Dispose();

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        var conversation = Task.Run(() =>
        {
            using var writer = new FileStream(input.Write, FileAccess.Write);
            using var reader = new FileStream(output.Read, FileAccess.Read);
            return exchange(writer, reader);
        });
        var diagnostics = Task.Run(() => DrainDiagnostics(error.Read));
        try
        {
            var completed = await Task.WhenAny(conversation, diagnostics).WaitAsync(deadline.Token).ConfigureAwait(false);
            if (completed == diagnostics)
                await diagnostics.ConfigureAwait(false);
            return await conversation.WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("The isolated MCP server did not respond in time.");
        }
        finally
        {
            job.Dispose();
            // The job closes the child's pipe handles, releasing any blocked pipe I/O.
            try { await Task.WhenAll(conversation, diagnostics).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
            catch (Exception) { /* The exchange reports the originating failure. */ }
        }
    }

    private string IsolatedEnvironment()
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var system = Environment.SystemDirectory;
        Marshal.ThrowExceptionForHR(GetAppContainerFolderPath(new SecurityIdentifier(sid).Value, out var path));
        try
        {
            var localAppData = Marshal.PtrToStringUni(path)
                ?? throw new InvalidOperationException("Windows did not return the AppContainer data folder.");
            var temp = Path.Combine(localAppData, "Temp");
            Directory.CreateDirectory(temp);
            return $"LOCALAPPDATA={localAppData}\0PATH={system}\0SystemRoot={windows}\0TEMP={temp}\0TMP={temp}\0WINDIR={windows}\0\0";
        }
        finally
        {
            Marshal.FreeCoTaskMem(path);
        }
    }

    private static void DrainDiagnostics(SafeFileHandle handle)
    {
        using var stream = new FileStream(handle, FileAccess.Read);
        var buffer = new byte[4096];
        var remaining = 256 * 1024;
        int count;
        while ((count = stream.Read(buffer)) != 0)
        {
            remaining -= count;
            if (remaining < 0)
                throw new IOException("The isolated MCP server exceeded its diagnostics limit.");
        }
    }

    private unsafe SafeProcessHandle Start(string executable, StringBuilder command, string environment,
        SafeFileHandle input, SafeFileHandle output, WindowsJob job, SafeFileHandle? error = null)
    {
        nuint size = 0;
        InitializeProcThreadAttributeList(0, 3, 0, ref size);
        var attributes = Marshal.AllocHGlobal((nint)size);
        var initialized = false;
        var environmentBlock = Marshal.StringToHGlobalUni(environment);

        try
        {
            initialized = InitializeProcThreadAttributeList(attributes, 3, 0, ref size);
            if (!initialized)
                throw new Win32Exception(Marshal.GetLastWin32Error());
            var permissions = new SecurityCapabilities { Sid = sid, Capabilities = 0, Count = 0 };
            nint* whitelist = stackalloc nint[] { input.DangerousGetHandle(), output.DangerousGetHandle(), error?.DangerousGetHandle() ?? output.DangerousGetHandle() };
            var cleanupJob = job.Handle.DangerousGetHandle();
            AddAttribute(attributes, 0x00020009, (nint)(&permissions), (nuint)sizeof(SecurityCapabilities));
            AddAttribute(attributes, 0x00020002, (nint)whitelist, (nuint)((error is null ? 2 : 3) * sizeof(nint)));
            AddAttribute(attributes, 0x0002000D, (nint)(&cleanupJob), (nuint)sizeof(nint));

            var startup = new StartupInfoEx
            {
                Startup = new StartupInfo
                {
                    Size = (uint)sizeof(StartupInfoEx),
                    Flags = UseStandardHandles,
                    Input = whitelist[0],
                    Output = whitelist[1],
                    Error = whitelist[2]
                },
                Attributes = attributes
            };
            if (!CreateProcess(executable, command, 0, 0, true,
                    ExtendedStartupInfo | NoWindow | UnicodeEnvironment, environmentBlock, stagedDirectory,
                    ref startup, out var started))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Windows could not start the isolated process.");
            using var thread = new SafeFileHandle(started.Thread, ownsHandle: true);
            return new SafeProcessHandle(started.Process, ownsHandle: true);
        }
        finally
        {
            if (initialized)
                DeleteProcThreadAttributeList(attributes);
            Marshal.FreeHGlobal(attributes);
            Marshal.FreeHGlobal(environmentBlock);
        }
    }

    private static string ReadOutput(SafeFileHandle handle)
    {
        using var stream = new FileStream(handle, FileAccess.Read);
        using var reader = new StreamReader(stream);
        var message = new StringBuilder();
        var buffer = new char[2048];
        int count;
        while ((count = reader.Read(buffer, 0, buffer.Length)) > 0)
        {
            if (message.Length + count > 64 * 1024)
                throw new IOException("The isolated probe exceeded its output limit.");
            message.Append(buffer, 0, count);
        }
        return message.ToString();
    }

    private static void AddAttribute(nint list, nuint attribute, nint value, nuint size)
    {
        if (!UpdateProcThreadAttribute(list, 0, attribute, value, size, 0, 0))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Windows rejected an isolation attribute.");
    }

    private static string Quote(string argument)
    {
        var encoded = new StringBuilder().Append('"');
        var slashes = 0;
        foreach (var character in argument)
        {
            if (character == '\\')
            {
                slashes++;
                continue;
            }
            encoded.Append('\\', character == '"' ? slashes * 2 + 1 : slashes).Append(character);
            slashes = 0;
        }
        return encoded.Append('\\', slashes * 2).Append('"').ToString();
    }

    public void Dispose()
    {
        if (sid == 0)
            return;
        FreeSid(sid);
        sid = 0;
        Marshal.ThrowExceptionForHR(DeleteAppContainerProfile(profileName));
    }

    public sealed record IsolatedResult(int ExitCode, string Output);

    private sealed class InheritedPipe : IDisposable
    {
        public SafeFileHandle Read { get; }
        public SafeFileHandle Write { get; }

        public InheritedPipe()
        {
            var security = new SecurityAttributes
            {
                Length = (uint)Marshal.SizeOf<SecurityAttributes>(),
                Inherit = 1
            };
            if (!CreatePipe(out var read, out var write, ref security, 0))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            Read = read;
            Write = write;
        }

        public void Dispose()
        {
            Read.Dispose();
            Write.Dispose();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes { public uint Length; public nint Descriptor; public int Inherit; }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityCapabilities { public nint Sid, Capabilities; public uint Count, Reserved; }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public uint Size;
        public nint Reserved, Desktop, Title;
        public uint X, Y, Width, Height, CharacterWidth, CharacterHeight, Fill, Flags;
        public ushort Show, ReservedBytes;
        public nint ReservedData, Input, Output, Error;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx { public StartupInfo Startup; public nint Attributes; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation { public nint Process, Thread; public uint ProcessId, ThreadId; }

    [DllImport("userenv.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int CreateAppContainerProfile(string name, string displayName, string description,
        nint capabilities, uint count, out nint sid);

    [DllImport("userenv.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int DeleteAppContainerProfile(string name);

    [DllImport("userenv.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetAppContainerFolderPath(string appContainerSid, out nint path);

    [DllImport("advapi32.dll")]
    private static extern nint FreeSid(nint sid);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InitializeProcThreadAttributeList(nint list, int count, uint flags, ref nuint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateProcThreadAttribute(nint list, uint flags, nuint attribute,
        nint value, nuint size, nint previousValue, nint returnSize);

    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(nint list);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreatePipe(out SafeFileHandle read, out SafeFileHandle write,
        ref SecurityAttributes security, uint size);

    [DllImport("kernel32.dll", EntryPoint = "CreateProcessW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcess(string app, StringBuilder command, nint process, nint thread,
        [MarshalAs(UnmanagedType.Bool)] bool inherit, uint flags, nint environment, string directory,
        ref StartupInfoEx startup, out ProcessInformation result);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(SafeProcessHandle process, out uint exitCode);
}
