using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using Arcanum.LocalServices;

namespace Arcanum.Desktop;

public partial class MainWindow
{
    private const int MaxAgentConfigBytes = 16 * 1024;
    private static readonly Regex AgentInstructions = new(
        @"^[ \t]*instructions[ \t]*=[ \t]*'''(?<value>[\s\S]*?)'''[ \t]*(?:#[^\r\n]*)?\r?$",
        RegexOptions.Multiline | RegexOptions.CultureInvariant);
    private const string NewAgentConfig = """
        # Arcanum instructions for this chat model.
        # Add instructions between the triple single quotes, then save the file.
        instructions = '''
        '''
        """;

    internal string AgentConfigPath(string model) =>
        Path.Combine(DataDirectory, "ModelAgentConfigs", LlamaWorker.KeyForModelPath(model), "config.toml");

    private string EnsureAgentConfigFile(string model)
    {
        var path = AgentConfigPath(model);
        if (!File.Exists(path))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            try
            {
                using var stream = File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                using var writer = new StreamWriter(stream);
                writer.WriteLine(NewAgentConfig);
            }
            catch (IOException) when (File.Exists(path)) { }
        }
        return path;
    }

    private string? WithModelChatSettings(string? prompt, string path)
    {
        prompt = WithModelNickname(prompt, path);
        try
        {
            var file = new FileInfo(AgentConfigPath(path));
            if (!file.Exists || file.Length > MaxAgentConfigBytes || file.Attributes.HasFlag(FileAttributes.ReparsePoint))
                return prompt;
            var match = AgentInstructions.Match(File.ReadAllText(file.FullName));
            if (!match.Success || match.Groups["value"].Value.Trim() is not { Length: > 0 and <= 1600 } instructions)
                return prompt;
            var section = $"Agent instructions for this model:\n{instructions}";
            return string.IsNullOrWhiteSpace(prompt) ? section : $"{prompt}\n\n{section}";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return prompt;
        }
    }
}
