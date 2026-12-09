using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Arcanum.Core;

namespace Arcanum.LocalServices;

public sealed record DeveloperApiModel(string Id, string Name, string Path)
{
    public static DeveloperApiModel FromLocalPath(string path)
    {
        var fullPath = System.IO.Path.GetFullPath(path);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(fullPath.ToUpperInvariant()));
        return new DeveloperApiModel($"gguf-{Convert.ToHexStringLower(hash.AsSpan(0, 16))}",
            System.IO.Path.GetFileName(fullPath), fullPath);
    }
}

public sealed record DeveloperApiRequest(string ClientName, DeveloperApiModel Model,
    IReadOnlyList<PromptMessage> Messages, int MaxTokens);
public sealed record DeveloperApiCompletion(string Text, string FinishReason = "stop");
public sealed record DeveloperApiClient(Guid Id, string Name, IReadOnlyList<string> ModelIds);
public sealed record DeveloperApiCredential(Guid Id, string Secret);
public sealed class DeveloperApiBusyException : Exception;
public sealed class DeveloperApiModelUnavailableException : Exception;

public sealed class DeveloperApiAccess
{
    public const int DefaultPort = 11435;
    public const int RequestsPerMinute = 12;
    private const int MaxClients = 32;
    private const int MaxModels = 64;
    private const int MaxStoreBytes = 192 * 1024;
    private readonly object gate = new();
    private readonly string path;
    private readonly List<ClientAccess> clients = [];
    private int port = DefaultPort;
    private string[] modelIds = [];

    public DeveloperApiAccess(string path)
    {
        this.path = Path.GetFullPath(path);
        if (!File.Exists(this.path))
            return;

        using var file = File.OpenRead(this.path);
        if (file.Length > MaxStoreBytes)
            throw InvalidStore();
        var settings = JsonSerializer.Deserialize<Settings>(file) ?? throw InvalidStore();
        if (!ValidPort(settings.Port) || !ValidModelIds(settings.ModelIds) || settings.Clients is null ||
            settings.Clients.Length > MaxClients)
            throw InvalidStore();
        port = settings.Port;
        modelIds = settings.ModelIds;
        foreach (var client in settings.Clients)
        {
            if (client is null || client.Id == Guid.Empty || clients.Any(item => item.Id == client.Id) ||
                !ValidName(client.Name) || !ValidModelIds(client.ModelIds) || client.ModelIds.Length == 0 ||
                client.Hash is not { Length: 32 })
                throw InvalidStore();
            clients.Add(new ClientAccess(client));
        }
    }

    public int Port { get { lock (gate) return port; } }
    public IReadOnlyList<string> ModelIds { get { lock (gate) return Array.AsReadOnly(modelIds); } }

    public IReadOnlyList<DeveloperApiClient> Clients
    {
        get { lock (gate) return clients.Select(item => item.Description).ToArray(); }
    }

    public void SaveSettings(int newPort, IReadOnlyList<string> allowedModels)
    {
        var ids = allowedModels.Distinct(StringComparer.Ordinal).ToArray();
        if (!ValidPort(newPort))
            throw new ArgumentException("Enter a port from 1024 to 65535.");
        if (!ValidModelIds(ids))
            throw new ArgumentException($"Choose up to {MaxModels} models.");
        lock (gate)
        {
            Save(newPort, ids, clients.Select(item => item.Stored));
            port = newPort;
            modelIds = ids;
        }
    }

    public DeveloperApiCredential CreateClient(string name, IReadOnlyList<string> allowedModels)
    {
        name = name.Trim();
        var ids = allowedModels.Distinct(StringComparer.Ordinal).ToArray();
        if (!ValidName(name))
            throw new ArgumentException("Enter a client name from 1 to 48 characters.");
        if (!ValidModelIds(ids) || ids.Length == 0)
            throw new ArgumentException("Choose at least one model for this client.");
        lock (gate)
        {
            if (clients.Count >= MaxClients)
                throw new InvalidOperationException($"Revoke a client before creating more than {MaxClients}.");
            if (ids.Any(id => !modelIds.Contains(id, StringComparer.Ordinal)))
                throw new ArgumentException("Choose only models exposed by the API.");
            if (clients.Any(client => string.Equals(client.Description.Name, name, StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("Give this client a different name.");
            var secret = CreateSecret();
            var client = new StoredClient(Guid.NewGuid(), name, ids, HashSecret(secret));
            Save(port, modelIds, clients.Select(item => item.Stored).Append(client));
            clients.Add(new ClientAccess(client));
            return new DeveloperApiCredential(client.Id, secret);
        }
    }

    public void RevokeClient(Guid id)
    {
        ClientAccess? client;
        lock (gate)
        {
            client = clients.Find(item => item.Id == id);
            if (client is null)
                return;
            Save(port, modelIds, clients.Where(item => item != client).Select(item => item.Stored));
            clients.Remove(client);
        }
        _ = client.Revocation.CancelAsync();
    }

    internal ClientAccess? Authenticate(string secret)
    {
        if (secret.Length != 64)
            return null;
        var hash = HashSecret(secret);
        lock (gate)
        {
            ClientAccess? match = null;
            foreach (var client in clients)
            {
                if (CryptographicOperations.FixedTimeEquals(hash, client.Stored.Hash))
                    match = client;
            }
            return match;
        }
    }

    internal static bool ValidPort(int port) => port is >= 1024 and <= 65535;
    internal static string CreateSecret() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
    internal static byte[] HashSecret(string value) => SHA256.HashData(Encoding.UTF8.GetBytes(value));

    private static bool ValidName(string? value) => value is { Length: > 0 and <= 48 } &&
        !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl);

    private static bool ValidModelIds(string[]? ids) => ids is { Length: <= MaxModels } &&
        ids.All(id => id is { Length: > 0 and <= 80 } && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'));

    private static InvalidDataException InvalidStore() => new("The local API settings file could not be validated.");

    private void Save(int newPort, string[] ids, IEnumerable<StoredClient> entries)
    {
        var staging = $"{path}.{Guid.NewGuid():N}.tmp";
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            using (var stream = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, new Settings(newPort, ids, entries.ToArray()));
                stream.Flush(flushToDisk: true);
            }
            File.Move(staging, path, overwrite: true);
        }
        finally
        {
            File.Delete(staging);
        }
    }

    internal sealed record StoredClient(Guid Id, string Name, string[] ModelIds, byte[] Hash);
    private sealed record Settings(int Port, string[] ModelIds, StoredClient[] Clients);

    internal sealed class ClientAccess(StoredClient persisted)
    {
        private readonly Queue<long> requestTimes = [];
        public StoredClient Stored { get; } = persisted;
        public Guid Id => Stored.Id;
        public DeveloperApiClient Description { get; } =
            new(persisted.Id, persisted.Name, Array.AsReadOnly(persisted.ModelIds));
        public CancellationTokenSource Revocation { get; } = new();

        public bool TryTakeRequest()
        {
            lock (requestTimes)
            {
                var now = Stopwatch.GetTimestamp();
                while (requestTimes.TryPeek(out var previous) && Stopwatch.GetElapsedTime(previous, now) >= TimeSpan.FromMinutes(1))
                    requestTimes.Dequeue();
                if (requestTimes.Count >= RequestsPerMinute)
                    return false;
                requestTimes.Enqueue(now);
                return true;
            }
        }
    }
}
