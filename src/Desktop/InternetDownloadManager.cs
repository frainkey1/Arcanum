using System.Diagnostics;
using System.IO;
using System.Security;
using Microsoft.Win32;

namespace Arcanum.Desktop;

internal static class InternetDownloadManager
{
    private const string ExecutableName = "IDMan.exe";

    internal static string? FindExecutable()
    {
        var appPaths = $@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\{ExecutableName}";
        foreach (var candidate in new[]
        {
            ReadRegistryPath(Registry.CurrentUser, @"Software\DownloadManager", "ExePath"),
            ReadRegistryPath(Registry.LocalMachine, appPaths, null),
            FindInProgramFiles(Environment.SpecialFolder.ProgramFilesX86),
            FindInProgramFiles(Environment.SpecialFolder.ProgramFiles)
        })
        {
            var path = candidate?.Trim().Trim('"');
            if (path is { Length: >= 3 } && path[1] == ':' && Path.IsPathFullyQualified(path) &&
                Path.GetFileName(path).Equals(ExecutableName, StringComparison.OrdinalIgnoreCase) && File.Exists(path))
                return path;
        }
        return null;
    }

    internal static Uri? GetDownloadLink(string? value) =>
        !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl) &&
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && BrowserTabView.IsWebAddress(uri) ? uri : null;

    internal static ProcessStartInfo CreateStartInfo(string executable, Uri uri) =>
        new(executable) { UseShellExecute = false, ArgumentList = { "/d", uri.AbsoluteUri } };

    private static string? FindInProgramFiles(Environment.SpecialFolder folder)
    {
        var root = Environment.GetFolderPath(folder);
        return root.Length == 0 ? null : Path.Combine(root, "Internet Download Manager", ExecutableName);
    }

    private static string? ReadRegistryPath(RegistryKey root, string subkey, string? name)
    {
        try
        {
            using var key = root.OpenSubKey(subkey);
            return key?.GetValue(name) as string;
        }
        catch (Exception error) when (error is SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }
}
