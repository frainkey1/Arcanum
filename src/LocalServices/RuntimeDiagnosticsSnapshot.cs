namespace Arcanum.LocalServices;

public sealed record RuntimeDiagnosticsSnapshot(bool WorkerRunning, bool WorkerLoading, bool WorkerFaulted, bool ChatBusy,
    int KnownModels, bool LocalApiEnabled = false, int LocalApiClients = 0);
