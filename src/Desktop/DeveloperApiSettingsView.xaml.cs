using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Arcanum.LocalServices;

namespace Arcanum.Desktop;

public partial class DeveloperApiSettingsView : UserControl
{
    private readonly DispatcherTimer requestTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly DispatcherTimer secretTimer = new() { Interval = TimeSpan.FromMinutes(1) };
    private DeveloperApiAccess? access;
    private Func<IReadOnlyList<string>>? listModelPaths;
    private Func<DeveloperApiRequest, CancellationToken, Task<DeveloperApiCompletion>>? completeAsync;
    private DeveloperApiHost? server;
    private Task? startOperation;
    private Task? stopOperation;
    private CancellationTokenSource? starting;
    private bool stopping;
    private bool probing;
    private Guid? displayedToken;
    private ModelChoice[] choices = [];
    private IReadOnlyList<DeveloperApiLogEntry> latestRequests = [];

    public DeveloperApiSettingsView()
    {
        InitializeComponent();
        requestTimer.Tick += (_, _) => RefreshLog();
        secretTimer.Tick += (_, _) => HideToken();
        IsVisibleChanged += (_, _) =>
        {
            requestTimer.IsEnabled = IsVisible && server is not null;
            if (IsVisible)
                RefreshLog();
            else
                HideToken();
        };
        Render();
    }

    internal Func<bool>? ListenerAllowed { get; set; }
    internal bool IsRunning => server is not null;
    internal int RegisteredClients => access?.Clients.Count ?? 0;

    public void Configure(string dataRoot, Func<IReadOnlyList<string>> listModelPaths,
        Func<DeveloperApiRequest, CancellationToken, Task<DeveloperApiCompletion>> completeAsync)
    {
        this.listModelPaths = listModelPaths;
        this.completeAsync = completeAsync;
        try
        {
            access = new DeveloperApiAccess(Path.Combine(dataRoot, "developer-api.json"));
            PortField.Text = access.Port.ToString(CultureInfo.InvariantCulture);
            RefreshModels();
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            ListenerMessage.Text = "Local API settings could not be loaded. Check access to the data folder and developer-api.json.";
        }
        Render();
    }

    public void RefreshModels()
    {
        if (access is null || listModelPaths is null)
            return;
        var remembered = access.ModelIds.ToHashSet(StringComparer.Ordinal);
        foreach (var choice in choices)
        {
            if (choice.Allowed)
                remembered.Add(choice.Model.Id);
            else
                remembered.Remove(choice.Model.Id);
        }
        choices = listModelPaths().Where(path => File.Exists(path))
            .Select(DeveloperApiModel.FromLocalPath)
            .DistinctBy(model => model.Id)
            .OrderBy(model => model.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(model => new ModelChoice(model, remembered.Contains(model.Id)))
            .ToArray();
        ModelChoices.ItemsSource = choices;
        server?.UpdateCatalog(Catalog());
        RefreshClientChoices();
        Render();
    }

    private void Apply_Click(object sender, RoutedEventArgs e) => ApplySettings();

    private bool ApplySettings()
    {
        if (access is null || server is not null)
            return false;
        if (!int.TryParse(PortField.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var port) ||
            port is < 1024 or > 65535)
        {
            ListenerMessage.Text = "Enter a port from 1024 to 65535.";
            PortField.Focus();
            return false;
        }
        try
        {
            access.SaveSettings(port, choices.Where(choice => choice.Allowed).Select(choice => choice.Model.Id).ToArray());
            ListenerMessage.Text = "Listener settings saved.";
            RefreshClientChoices();
            Render();
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ListenerMessage.Text = "Listener settings could not be saved. Check access to the data folder.";
        }
        catch (ArgumentException error)
        {
            ListenerMessage.Text = error.Message;
        }
        return false;
    }

    private async void Listener_Click(object sender, RoutedEventArgs e)
    {
        if (server is not null)
            await StopAsync();
        else if (access is not null && !stopping && starting is null && ApplySettings())
            await (startOperation = StartAsync());
    }

    private async Task StartAsync()
    {
        var settings = access!;
        if (ListenerAllowed?.Invoke() == false)
        {
            ListenerMessage.Text = "Local API access is paused in Settings → Permissions.";
            return;
        }
        if (settings.ModelIds.Count == 0)
        {
            ListenerMessage.Text = "Choose at least one exposed model before starting the API.";
            return;
        }
        using var cancellation = new CancellationTokenSource();
        starting = cancellation;
        ListenerMessage.Text = "";
        Render();
        try
        {
            server = await DeveloperApiHost.StartAsync(settings.Port, Catalog(), settings, completeAsync!, cancellation.Token);
            latestRequests = [];
            requestTimer.IsEnabled = IsVisible;
            RefreshLog();
            if (settings.Clients.Count == 0)
                ListenerMessage.Text = "Create a client token to connect.";
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            ListenerMessage.Text = "The local API is off.";
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or NotSupportedException)
        {
            ListenerMessage.Text = $"Could not listen on port {settings.Port}. Check whether it is already in use or choose another port.";
        }
        finally
        {
            starting = null;
            Render();
        }
    }

    public async Task StopAsync()
    {
        if (starting is { } cancellation)
        {
            cancellation.Cancel();
            if (startOperation is { } pending)
                await pending;
        }
        if (stopping)
        {
            if (stopOperation is { } pending)
                await pending;
            return;
        }
        if (server is not { } running)
            return;
        stopping = true;
        server = null;
        requestTimer.Stop();
        Render();
        try
        {
            await (stopOperation = FinishStoppingAsync(running));
        }
        finally
        {
            latestRequests = running.RecentRequests;
            RefreshLog();
            stopping = false;
            stopOperation = null;
            Render();
        }
    }

    private async Task FinishStoppingAsync(DeveloperApiHost running)
    {
        try
        {
            await running.DisposeAsync();
            ListenerMessage.Text = "The local API is off.";
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or InvalidOperationException)
        {
            ListenerMessage.Text = "The local API closed with a shutdown error.";
        }
    }

    private async void Probe_Click(object sender, RoutedEventArgs e)
    {
        if (server is not { } running)
            return;
        probing = true;
        ListenerMessage.Text = "Testing the authenticated model list on this PC…";
        Render();
        try
        {
            await running.ProbeAsync();
            if (server == running)
                ListenerMessage.Text = "Connection verified. The authenticated model-list endpoint responded.";
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException)
        {
            if (server == running)
                ListenerMessage.Text = "The local model list did not respond. Restart the API or check its port.";
        }
        finally
        {
            probing = false;
            RefreshLog();
            Render();
        }
    }

    private void Create_Click(object sender, RoutedEventArgs e)
    {
        if (access is null || ScopeField.SelectedValue is not string scope)
            return;
        HideToken();
        try
        {
            var created = access.CreateClient(ClientName.Text, [scope]);
            displayedToken = created.Id;
            TokenField.Text = created.Secret;
            OneTimeToken.Visibility = Visibility.Visible;
            secretTimer.Start();
            ClientName.Clear();
            RefreshClientChoices(created.Id);
            ClientMessage.Text = "Client token created.";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ClientMessage.Text = "The client token could not be saved. Check access to the data folder.";
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException)
        {
            ClientMessage.Text = error.Message;
        }
        Render();
    }

    private void Revoke_Click(object sender, RoutedEventArgs e)
    {
        if (access is null || ClientsField.SelectedItem is not ClientRow client)
            return;
        try
        {
            access.RevokeClient(client.Id);
            if (client.Id == displayedToken)
                HideToken();
            RefreshClientChoices();
            ClientMessage.Text = $"Token revoked for {client.Name}.";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ClientMessage.Text = "Token revocation could not be saved. Check access to the data folder.";
        }
    }

    private void Clients_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (RevokeButton is not null)
            RevokeButton.IsEnabled = access is not null && ClientsField.SelectedItem is ClientRow;
    }

    private void CopyToken_Click(object sender, RoutedEventArgs e)
    {
        if (TokenField.Text.Length > 0)
            Copy(TokenField.Text, ClientMessage, "Token copied.");
    }

    private void HideToken_Click(object sender, RoutedEventArgs e) => HideToken();

    private void HideToken()
    {
        secretTimer.Stop();
        displayedToken = null;
        TokenField.Clear();
        OneTimeToken.Visibility = Visibility.Collapsed;
    }

    private void CopyExample_Click(object sender, RoutedEventArgs e) =>
        Copy(ExampleField.Text, ListenerMessage, "PowerShell example copied.");

    private static void Copy(string value, TextBlock feedback, string success)
    {
        try
        {
            Clipboard.SetText(value);
            feedback.Text = success;
        }
        catch (ExternalException)
        {
            feedback.Text = "Windows clipboard is busy. Try again.";
        }
    }

    private DeveloperApiModel[] Catalog() => choices.Select(choice => choice.Model).ToArray();

    private void RefreshClientChoices(Guid? selectClient = null)
    {
        if (access is null)
            return;
        var previousScope = ScopeField.SelectedValue as string;
        var previousClient = selectClient ?? (ClientsField.SelectedItem as ClientRow)?.Id;
        var available = Catalog().Where(model => access.ModelIds.Contains(model.Id, StringComparer.Ordinal)).ToArray();
        ScopeField.ItemsSource = available;
        ScopeField.SelectedValue = previousScope;
        if (ScopeField.SelectedIndex < 0 && available.Length > 0)
            ScopeField.SelectedIndex = 0;

        var names = available.ToDictionary(model => model.Id, model => model.Name, StringComparer.Ordinal);
        var rows = access.Clients.Select(client => new ClientRow(client.Id, client.Name,
            string.Join(", ", client.ModelIds.Select(id => names.GetValueOrDefault(id, "Model unavailable or no longer exposed")))))
            .ToArray();
        ClientsField.ItemsSource = rows;
        ClientsField.SelectedItem = rows.FirstOrDefault(row => row.Id == previousClient);
        NoClients.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ClientsField.Visibility = rows.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void RefreshLog()
    {
        if (server is { } running)
            latestRequests = running.RecentRequests;
        var text = latestRequests.Count == 0 ? "No requests yet." : string.Join(Environment.NewLine,
            latestRequests.Select(entry => $"{entry.Time:HH:mm:ss}  {entry.Route}  {entry.StatusCode}  {entry.Milliseconds} ms"));
        if (RequestLog.Text != text)
            RequestLog.Text = text;
    }

    private void Render()
    {
        var ready = access is not null;
        var busy = starting is not null || stopping;
        var enabled = server is not null;
        PortField.IsEnabled = ApplyButton.IsEnabled = ModelChoices.IsEnabled = ready && !enabled && !busy;
        ListenerButton.IsEnabled = ready && !busy;
        ProbeButton.IsEnabled = enabled && !probing && !busy;
        ClientName.IsEnabled = ScopeField.IsEnabled = CreateButton.IsEnabled = ready && ScopeField.Items.Count > 0;
        RevokeButton.IsEnabled = ready && ClientsField.SelectedItem is ClientRow;
        ListenerButton.Content = enabled ? "_Stop API" : "_Start API";
        ListenerStatus.Text = starting is not null ? "Starting…" : stopping ? "Stopping…" :
            enabled ? $"Running at {server!.BaseAddress}" : "Off";
        ModelHint.Text = choices.Length == 0 ? "Import or select a GGUF in the Model Library to expose it here." :
            enabled ? "Stop the API to change the models it exposes." : "Choose models from the local library, then apply settings.";
        var port = access?.Port ?? DeveloperApiAccess.DefaultPort;
        ExampleField.Text = $$"""
            $headers = @{ Authorization = "Bearer <YOUR_CLIENT_TOKEN>" }
            Invoke-RestMethod -Uri "http://127.0.0.1:{{port}}/v1/models" -Headers $headers

            $request = @{
                model = "<MODEL_ID_FROM_THE_LIST>"
                max_tokens = 64
                messages = @(@{ role = "user"; content = "Say hello." })
            } | ConvertTo-Json -Depth 5
            Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:{{port}}/v1/chat/completions" `
                -Headers $headers -ContentType "application/json" -Body $request
            """;
    }

    private sealed class ModelChoice(DeveloperApiModel model, bool allowed)
    {
        public DeveloperApiModel Model { get; } = model;
        public bool Allowed { get; set; } = allowed;
    }

    private sealed record ClientRow(Guid Id, string Name, string Scope);
}
