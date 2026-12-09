using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Arcanum.LocalServices;
using Microsoft.Win32;

namespace Arcanum.Desktop;

public partial class PluginManagerView : UserControl
{
    private readonly Dictionary<(string Id, string Revision), Probe> health = [];
    private McpPluginManager? manager;
    private bool busy;
    private bool textToolsInstalled;
    internal event Action? OpenPermissionsRequested;
    private McpPlugin? manualUpdate;

    public PluginManagerView()
    {
        InitializeComponent();
        IsVisibleChanged += (_, _) => Render();
        Render();
    }

    public PluginManagerView(McpPluginManager manager) : this() => Configure(manager);

    public void Configure(McpPluginManager manager)
    {
        this.manager = manager;
        Refresh();
    }

    private McpPlugin? Selected => (Installed.SelectedItem as Row)?.Plugin;

    private void Refresh(string? selected = null)
    {
        try
        {
            var id = selected ?? Selected?.Id;
            var rows = manager?.List().Select(plugin => new Row(plugin)).ToArray() ?? [];
            textToolsInstalled = rows.Any(row => row.Plugin.IsBuiltIn);
            Installed.ItemsSource = rows;
            Installed.SelectedItem = rows.FirstOrDefault(row => row.Plugin.Id == id) ?? rows.FirstOrDefault();
            Installed.Visibility = rows.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            EmptyList.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (CatalogOneClick.IsChecked == true)
                RenderOneClick();
            Render();
        }
        catch (Exception error) when (IsPluginError(error))
        {
            Message.Text = "The installed plugin list could not be loaded. " + error.Message;
        }
    }

    private void Installed_SelectionChanged(object sender, SelectionChangedEventArgs e) => Render();

    private void Render()
    {
        var plugin = Selected;
        InstallTextToolsButton.IsEnabled = manager is not null && !busy && !textToolsInstalled;
        InstallTextToolsButton.Content = textToolsInstalled ? "Text Tools installed" : "_Install Text Tools";
        PermissionHint.Visibility = manager?.IsExecutionAllowed == false ? Visibility.Visible : Visibility.Collapsed;
        ImportButton.IsEnabled = manager is not null && !busy;
        ManualButton.IsEnabled = manager is not null && !busy;
        ConnectButton.IsEnabled = manager is not null && !busy;
        ConnectForm.IsEnabled = !busy;
        ManualForm.IsEnabled = !busy;
        OneClickResults.IsEnabled = manager is not null && !busy;
        Installed.IsEnabled = !busy;
        Details.Visibility = plugin is null ? Visibility.Collapsed : Visibility.Visible;
        if (plugin is null)
            return;
        SelectedName.Text = plugin.Name;
        SelectedExecutable.Text = plugin.LoopbackEndpoint is { } endpoint ? "Local MCP server · " + endpoint :
            plugin.IsBuiltIn ? "Included with Arcanum" : plugin.IsCatalogManaged ? "Installed from the catalog" :
            (plugin.IsBundle ? "MCP bundle · " : "Manual server · ") + plugin.Executable;
        SelectedRevision.Text = $"Revision {plugin.Revision[..12]}";
        health.TryGetValue((plugin.Id, plugin.Revision), out var probe);
        var executionAllowed = manager?.IsExecutionAllowed == true;
        SelectedHealth.Text = !executionAllowed
            ? "Enable Local plugins in Settings → Permissions to use its tools."
            : probe?.Status ?? "Health has not been checked.";
        Tools.ItemsSource = probe?.Tools ?? [];
        ToolHint.Text = probe is null || probe.Failed ? (plugin.IsBuiltIn ? "Show tools to see what this plugin can do." : "Check the server to discover its tools.")
            : probe.Tools.Count == 0 ? "The server reported no tools." : "";
        EnableButton.Content = plugin.Enabled ? "_Disable" : "_Enable";
        EnableButton.IsEnabled = !busy;
        ProbeButton.Content = plugin.IsBuiltIn ? "_Show tools" : "_Check server";
        ProbeButton.IsEnabled = !busy && executionAllowed;
        UpdateButton.Visibility = RollbackButton.Visibility =
            plugin.IsBuiltIn || plugin.IsCatalogManaged || plugin.LoopbackEndpoint is not null ? Visibility.Collapsed : Visibility.Visible;
        UpdateButton.IsEnabled = !busy;
        RollbackButton.IsEnabled = !busy && plugin.CanRollback;
        RemoveButton.IsEnabled = !busy;
    }

    private async void InstallTextTools_Click(object sender, RoutedEventArgs e) =>
        await UseManager("Installing Text Tools…", async service =>
        {
            var plugin = await service.InstallTextToolsAsync();
            Refresh(plugin.Id);
            return "Text Tools installed. Choose Enable to make it available for projects.";
        });

    private void Permissions_Click(object sender, RoutedEventArgs e) => OpenPermissionsRequested?.Invoke();

    private async void Import_Click(object sender, RoutedEventArgs e)
    {
        if (ChooseFile(bundle: true) is { } path)
            await UseManager("Validating bundle…", async service =>
            {
                var plugin = await service.ImportAsync(path);
                Refresh(plugin.Id);
                return $"Installed {plugin.Name}. Enable it when ready.";
            });
    }

    private void Connect_Click(object sender, RoutedEventArgs e)
    {
        ManualForm.Visibility = Visibility.Collapsed;
        ConnectForm.Visibility = Visibility.Visible;
        ConnectName.Focus();
    }

    private void ConnectCancel_Click(object sender, RoutedEventArgs e) => ConnectForm.Visibility = Visibility.Collapsed;

    private async void ConnectSave_Click(object sender, RoutedEventArgs e)
    {
        var name = ConnectName.Text;
        var address = ConnectAddress.Text;
        await UseManager("Saving local MCP connection…", async service =>
        {
            var plugin = await service.AddLoopbackAsync(name, address);
            ConnectForm.Visibility = Visibility.Collapsed;
            Refresh(plugin.Id);
            return $"Saved {plugin.Name}. Choose Check server to verify the connection.";
        });
    }

    private void Manual_Click(object sender, RoutedEventArgs e) => ShowManualForm(null);
    private void ManualCancel_Click(object sender, RoutedEventArgs e) => ManualForm.Visibility = Visibility.Collapsed;

    private void ShowManualForm(McpPlugin? plugin)
    {
        ConnectForm.Visibility = Visibility.Collapsed;
        manualUpdate = plugin;
        ManualHeading.Text = plugin is null ? "Manual server" : $"Update {plugin.Name}";
        ManualSaveButton.Content = plugin is null ? "_Install server" : "_Install revision";
        NameField.Text = plugin?.Name ?? "";
        NameField.IsReadOnly = plugin is not null;
        VersionField.Text = plugin?.Version ?? "1.0.0";
        ExecutableField.Clear();
        ArgumentsField.Text = JsonSerializer.Serialize(plugin?.LaunchArguments ?? []);
        ManualForm.Visibility = Visibility.Visible;
        if (plugin is null)
            NameField.Focus();
        else
            VersionField.Focus();
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        if (ChooseFile(bundle: false) is { } path)
            ExecutableField.Text = path;
    }

    private async void ManualSave_Click(object sender, RoutedEventArgs e)
    {
        var existing = manualUpdate;
        var name = NameField.Text;
        var version = VersionField.Text;
        var path = ExecutableField.Text;
        var rawArguments = ArgumentsField.Text;
        await UseManager("Validating server…", async service =>
        {
            if (string.IsNullOrWhiteSpace(path))
                throw new InvalidDataException("Choose the server executable file.");
            using var document = JsonDocument.Parse(rawArguments);
            var value = document.RootElement;
            if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > 32 ||
                value.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.String))
                throw new InvalidDataException("Enter launch arguments as a JSON array of up to 32 strings.");
            var arguments = value.EnumerateArray().Select(item => item.GetString()!).ToArray();
            var plugin = existing is null
                ? await service.AddManualAsync(name, version, path, arguments)
                : await service.UpdateAsync(existing.Id, path, version, arguments);
            ManualForm.Visibility = Visibility.Collapsed;
            Refresh(plugin.Id);
            return existing?.Revision == plugin.Revision ? "This revision is already installed."
                : $"Installed {plugin.Name}. Enable it when ready.";
        });
    }

    private async void Enable_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is { } plugin)
            await UseManager("Saving plugin status…", async service =>
            {
                var updated = await service.SetEnabledAsync(plugin.Id, !plugin.Enabled);
                Refresh(updated.Id);
                return updated.Enabled ? $"Enabled {updated.Name}." : $"Disabled {updated.Name}.";
            });
    }

    private async void Probe_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is { } plugin)
            await UseManager(plugin.IsBuiltIn ? "Loading tools…" : "Checking the server in isolation…", async service =>
            {
                try
                {
                    var tools = await service.ProbeAsync(plugin.Id);
                    health[(plugin.Id, plugin.Revision)] = new($"Responded at {DateTime.Now:t}.", tools, false);
                    return "";
                }
                catch (Exception error) when (IsPluginError(error))
                {
                    health[(plugin.Id, plugin.Revision)] = new("The server check did not complete.", [], true);
                    throw;
                }
            });
    }

    private async void Update_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } plugin)
            return;
        if (!plugin.IsBundle)
        {
            ShowManualForm(plugin);
            return;
        }
        if (ChooseFile(bundle: true) is { } path)
            await UseManager("Validating update…", async service =>
            {
                var updated = await service.UpdateAsync(plugin.Id, path);
                Refresh(updated.Id);
                return updated.Revision == plugin.Revision ? "This revision is already installed."
                    : $"Installed {updated.Name} {updated.Version}. Enable it when ready.";
            });
    }

    private async void Rollback_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is { } plugin)
            await UseManager("Restoring the previous revision…", async service =>
            {
                var restored = await service.RollbackAsync(plugin.Id);
                Refresh(restored.Id);
                return $"Restored {restored.Name} {restored.Version}. Enable it when ready.";
            });
    }

    private async void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } plugin || MessagePrompt.Show(Window.GetWindow(this),
                $"Remove {plugin.Name} and its installed revisions?", "Remove plugin",
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        await UseManager("Removing plugin…", async service =>
        {
            await service.RemoveAsync(plugin.Id);
            foreach (var key in health.Keys.Where(key => key.Id == plugin.Id).ToArray())
                health.Remove(key);
            ManualForm.Visibility = Visibility.Collapsed;
            Refresh();
            return $"Removed {plugin.Name}.";
        });
    }

    private string? ChooseFile(bool bundle)
    {
        var dialog = new OpenFileDialog
        {
            Filter = bundle ? "MCP bundles (*.mcpb)|*.mcpb" : "Windows executables (*.exe)|*.exe",
            CheckFileExists = true,
            Multiselect = false,
            Title = bundle ? "Choose a local MCP bundle" : "Choose the server executable"
        };
        return dialog.ShowDialog(Window.GetWindow(this)) == true ? dialog.FileName : null;
    }

    private async Task UseManager(string pending, Func<McpPluginManager, Task<string>> action)
    {
        if (manager is null || busy)
            return;
        busy = true;
        Message.Text = pending;
        Render();
        try { Message.Text = await action(manager); }
        catch (OperationCanceledException) { Message.Text = "The plugin operation was cancelled."; }
        catch (JsonException) { Message.Text = "The MCP server, manifest, or launch arguments returned invalid JSON."; }
        catch (Exception error) when (IsPluginError(error)) { Message.Text = error.Message; }
        finally
        {
            busy = false;
            Render();
        }
    }

    private static bool IsPluginError(Exception error) =>
        error is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException or
            JsonException or ArgumentException or TimeoutException or Win32Exception or BadImageFormatException or
            System.Net.Http.HttpRequestException;

    private sealed record Row(McpPlugin Plugin)
    {
        public string Summary => $"{Plugin.Version} · {(Plugin.Enabled ? "Enabled" : "Disabled")}";
    }

    private sealed record Probe(string Status, IReadOnlyList<McpTool> Tools, bool Failed);
}
