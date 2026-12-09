using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Xml.Linq;

namespace Arcanum.LocalServices;

public static class WindowsProjectScheduleRegistration
{
    public const string RunnerOption = "--run-project-schedules";

    public static void EnsureRegistered(string processPath, string dataDirectory)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var sid = identity.User?.Value ?? throw new InvalidOperationException("Windows could not identify the current user.");
        var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataDirectory));
        var executable = Path.GetFullPath(processPath);
        RequireLocalPath(new DirectoryInfo(directory));
        RequireLocalPath(new FileInfo(executable));
        if (!File.Exists(executable))
            throw new FileNotFoundException("Windows could not locate the Arcanum executable.");

        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(sid + "\n" + directory.ToUpperInvariant()));
        var taskName = "Arcanum project schedules " + Convert.ToHexString(digest.AsSpan(0, 12));
        var serviceType = Type.GetTypeFromProgID("Schedule.Service", throwOnError: true)!;
        object? service = null;
        object? folder = null;
        object? registered = null;
        const int createOrUpdate = 6;
        const int interactiveToken = 3;
        try
        {
            service = Activator.CreateInstance(serviceType)!;
            ((dynamic)service).Connect(null, null, null, null);
            folder = ((dynamic)service).GetFolder(@"\");
            var xml = BuildTaskDefinition(executable, directory, sid, DateTimeOffset.UtcNow.AddMinutes(1));
            registered = ((dynamic)folder).RegisterTask(taskName, xml.ToString(SaveOptions.DisableFormatting), createOrUpdate,
                sid, null, interactiveToken, null);
        }
        catch (COMException error)
        {
            throw new InvalidOperationException("Windows Task Scheduler could not register the local runner.", error);
        }
        finally
        {
            Release(registered);
            Release(folder);
            Release(service);
        }
    }

    public static XElement BuildTaskDefinition(string executable, string dataDirectory, string userSid, DateTimeOffset starts)
    {
        XNamespace xml = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataDirectory));
        var trailingSeparators = directory.Length - directory.TrimEnd('\\').Length;
        var arguments = $"{RunnerOption} --data-dir \"{directory}{new string('\\', trailingSeparators)}\"";
        return Element("Task",
            new XAttribute("version", "1.2"),
            Element("RegistrationInfo", Element("Description", "Runs approved local Arcanum project reminders and source reports.")),
            Element("Triggers",
                Element("TimeTrigger", Element("Repetition", Element("Interval", "PT1M")),
                    Element("StartBoundary", starts.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss'Z'", CultureInfo.InvariantCulture)),
                    Element("Enabled", "true")),
                Element("LogonTrigger", Element("UserId", userSid))),
            Element("Principals", Element("Principal", new XAttribute("id", "ArcanumUser"), Element("UserId", userSid),
                Element("LogonType", "InteractiveToken"), Element("RunLevel", "LeastPrivilege"))),
            Element("Settings", Element("MultipleInstancesPolicy", "IgnoreNew"), Element("DisallowStartIfOnBatteries", "false"),
                Element("StopIfGoingOnBatteries", "false"), Element("StartWhenAvailable", "true"),
                Element("ExecutionTimeLimit", "PT2M")),
            Element("Actions", new XAttribute("Context", "ArcanumUser"), Element("Exec", Element("Command", Path.GetFullPath(executable)),
                Element("Arguments", arguments), Element("WorkingDirectory", Path.GetDirectoryName(Path.GetFullPath(executable))!))));

        XElement Element(string name, params object[] body) => new(xml + name, body);
    }

    private static void Release(object? value)
    {
        if (value is not null && Marshal.IsComObject(value))
            Marshal.FinalReleaseComObject(value);
    }

    private static void RequireLocalPath(FileSystemInfo entry)
    {
        for (FileSystemInfo? current = entry; current is not null;
             current = current is FileInfo file ? file.Directory : ((DirectoryInfo)current).Parent)
        {
            var path = current.FullName;
            if (IsRemote(path) || current.Exists && current.Attributes.HasFlag(FileAttributes.ReparsePoint) &&
                current.ResolveLinkTarget(returnFinalTarget: true) is { } target && IsRemote(target.FullName))
                throw new InvalidOperationException("Choose a local data folder and Arcanum executable for Windows schedules.");
        }

        static bool IsRemote(string path) => path.StartsWith(@"\\", StringComparison.Ordinal) ||
            Path.GetPathRoot(path) is { Length: > 0 } root && new DriveInfo(root).DriveType == DriveType.Network;
    }
}
