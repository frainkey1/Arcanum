using System.Text.Json;

namespace Arcanum.LocalServices;

public enum ProjectCapability { FileRead, FileWrite, Command, Plugin, Schedule, Microphone, Camera, ScreenCapture, LoopbackApi }

public sealed record ProjectGrant(Guid Id, Guid ProjectId, ProjectCapability Capability, string Resource);
public sealed record PermissionEvent(DateTimeOffset Time, Guid? ProjectId, ProjectCapability Capability, string Message);

public sealed class ProjectPermissionStore(string dataDirectory)
{
    private readonly object gate = new();
    private readonly string path = Path.Combine(dataDirectory, "project-permissions.json");
    private readonly Dictionary<CancellationTokenSource, (Guid Project, ProjectCapability Capability, string Resource, bool FullAccess)> active = [];

    public event EventHandler? Changed;

    public bool IsFullAccessEnabled
    {
        get { lock (gate) return Read().FullAccess; }
    }

    public bool CanUseFullAccess(ProjectCapability capability)
    {
        lock (gate)
        {
            var state = Read();
            return state.FullAccess && SupportsFullAccess(capability) && !state.Disabled.Contains(capability);
        }
    }

    public void SetFullAccess(bool enabled)
    {
        CancellationTokenSource[] cancel;
        lock (gate)
        {
            var state = Read();
            if (state.FullAccess == enabled)
                return;
            state.FullAccess = enabled;
            Record(state, null, ProjectCapability.Command, enabled ? "Full access enabled." : "Full access disabled.");
            Write(state);
            cancel = enabled ? [] : active.Where(item => item.Value.FullAccess).Select(item => item.Key).ToArray();
        }
        Cancel(cancel);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private static bool SupportsFullAccess(ProjectCapability capability) =>
        capability is ProjectCapability.FileRead or ProjectCapability.FileWrite or ProjectCapability.Command;

    public bool IsEnabled(ProjectCapability capability)
    {
        lock (gate)
            return !Read().Disabled.Contains(capability);
    }

    public bool Allows(Guid projectId, ProjectCapability capability, string resource)
    {
        lock (gate)
        {
            var state = Read();
            return !state.Disabled.Contains(capability) && Match(state, projectId, capability, resource) is not null;
        }
    }

    public IReadOnlyList<ProjectGrant> Grants()
    {
        lock (gate)
            return Read().Grants.ToArray();
    }

    public IReadOnlyList<PermissionEvent> Activity()
    {
        lock (gate)
            return Read().Activity.AsEnumerable().Reverse().ToArray();
    }

    public ProjectGrant Grant(Guid projectId, ProjectCapability capability, string resource)
    {
        ProjectGrant grant;
        lock (gate)
        {
            var state = Read();
            VerifyEnabled(state, capability);
            if (Match(state, projectId, capability, resource) is { } existing)
                return existing;
            grant = new ProjectGrant(Guid.NewGuid(), projectId, capability, resource);
            state.Grants.Add(grant);
            Record(state, projectId, capability, "Project access granted.");
            Write(state);
        }
        Changed?.Invoke(this, EventArgs.Empty);
        return grant;
    }

    public void SetEnabled(ProjectCapability capability, bool enabled)
    {
        CancellationTokenSource[] cancel;
        lock (gate)
        {
            var state = Read();
            if (!(enabled ? state.Disabled.Remove(capability) : state.Disabled.Add(capability)))
                return;
            Record(state, null, capability, enabled ? "Allowed by app policy." : "Paused by app policy.");
            Write(state);
            cancel = enabled ? [] : active.Where(item => item.Value.Capability == capability).Select(item => item.Key).ToArray();
        }
        Cancel(cancel);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Revoke(Guid grantId)
    {
        CancellationTokenSource[] cancel;
        lock (gate)
        {
            var state = Read();
            var grant = state.Grants.Find(item => item.Id == grantId);
            if (grant is null)
                return;
            state.Grants.Remove(grant);
            Record(state, grant.ProjectId, grant.Capability, "Project access revoked.");
            Write(state);
            cancel = active.Where(item => item.Value == (grant.ProjectId, grant.Capability, grant.Resource, false))
                .Select(item => item.Key).ToArray();
        }
        Cancel(cancel);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void RevokeProject(Guid projectId)
    {
        foreach (var grant in Grants().Where(grant => grant.ProjectId == projectId))
            Revoke(grant.Id);
    }

    public OperationLease Authorize(Guid projectId, ProjectCapability capability, string resource, bool allowOnce, CancellationToken token) =>
        Authorize(projectId, capability, resource, allowOnce, fullAccess: false, token);

    public OperationLease AuthorizeFullAccess(Guid projectId, ProjectCapability capability, string resource, CancellationToken token) =>
        Authorize(projectId, capability, resource, allowOnce: false, fullAccess: true, token);

    private OperationLease Authorize(Guid projectId, ProjectCapability capability, string resource, bool allowOnce,
        bool fullAccess, CancellationToken token)
    {
        lock (gate)
        {
            token.ThrowIfCancellationRequested();
            var state = Read();
            VerifyEnabled(state, capability);
            if (fullAccess && (!state.FullAccess || !SupportsFullAccess(capability)))
                throw new UnauthorizedAccessException("Full access is unavailable for this action. Submit a new proposal.");
            if (!fullAccess && !allowOnce && Match(state, projectId, capability, resource) is null)
                throw new UnauthorizedAccessException("This project has no grant for the requested action.");
            Record(state, projectId, capability, fullAccess ? "Used Full access." : allowOnce ? "Allowed once." : "Used a project grant.");
            Write(state);
            var source = CancellationTokenSource.CreateLinkedTokenSource(token);
            active.Add(source, (projectId, capability, resource, fullAccess));
            return new OperationLease(this, source);
        }
    }

    public void RecordDenial(Guid projectId, ProjectCapability capability)
    {
        lock (gate)
        {
            var state = Read();
            Record(state, projectId, capability, "Request denied.");
            Write(state);
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void Release(CancellationTokenSource source)
    {
        lock (gate)
        {
            if (active.Remove(source))
                source.Dispose();
        }
    }

    private PermissionState Read()
    {
        if (!File.Exists(path))
            return new PermissionState();
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var state = JsonSerializer.Deserialize<PermissionState>(file);
        return state is { Version: 1 } ? state : throw new InvalidDataException("Unsupported Arcanum permissions data.");
    }

    private void Write(PermissionState state) => ProjectToolPersistence.Write(path, state);

    private static void VerifyEnabled(PermissionState state, ProjectCapability capability)
    {
        if (state.Disabled.Contains(capability))
            throw new UnauthorizedAccessException($"App policy has paused {DisplayName(capability)}.");
    }

    public static string DisplayName(ProjectCapability capability) => capability switch
    {
        ProjectCapability.FileRead => "Project file reads",
        ProjectCapability.FileWrite => "Project file edits",
        ProjectCapability.Command => "Local commands",
        ProjectCapability.Plugin => "Local plugins",
        ProjectCapability.Schedule => "Project schedules",
        ProjectCapability.Microphone => "Microphone",
        ProjectCapability.Camera => "Camera",
        ProjectCapability.ScreenCapture => "Screen capture",
        ProjectCapability.LoopbackApi => "Local developer API",
        _ => capability.ToString()
    };

    private static ProjectGrant? Match(PermissionState state, Guid projectId, ProjectCapability capability, string resource) =>
        state.Grants.Find(grant => grant.ProjectId == projectId && grant.Capability == capability && grant.Resource == resource);

    private static void Record(PermissionState state, Guid? projectId, ProjectCapability capability, string message)
    {
        state.Activity.Add(new PermissionEvent(DateTimeOffset.Now, projectId, capability, message));
        if (state.Activity.Count > 500)
            state.Activity.RemoveAt(0);
    }

    private static void Cancel(CancellationTokenSource[] sources)
    {
        foreach (var source in sources)
        {
            try { source.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    public sealed class OperationLease : IDisposable
    {
        private readonly ProjectPermissionStore owner;
        private readonly CancellationTokenSource source;
        public CancellationToken Token { get; }

        internal OperationLease(ProjectPermissionStore owner, CancellationTokenSource source)
        {
            this.owner = owner;
            this.source = source;
            Token = source.Token;
        }

        public void Dispose() => owner.Release(source);
    }

    private sealed class PermissionState
    {
        public PermissionState() { }
        public int Version { get; init; } = 1;
        public bool FullAccess { get; set; }
        public HashSet<ProjectCapability> Disabled { get; init; } = [ProjectCapability.Plugin];
        public List<ProjectGrant> Grants { get; init; } = [];
        public List<PermissionEvent> Activity { get; init; } = [];
    }
}

internal static class ProjectToolPersistence
{
    public static void Write<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var staging = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(staging, JsonSerializer.Serialize(value));
            File.Move(staging, path, overwrite: true);
        }
        finally
        {
            File.Delete(staging);
        }
    }
}
