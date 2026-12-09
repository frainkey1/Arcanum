using System.Net.Http;
using System.Windows;
using Arcanum.LocalServices;

namespace Arcanum.Desktop;

internal partial class ModelLibraryView
{
    private readonly SemaphoreSlim catalogLookupSlots = new(4);
    private readonly Dictionary<string, Task<bool>> pendingCatalogLookups = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ModelCatalogEntry[]> refreshedHubFiles = new(StringComparer.OrdinalIgnoreCase);

    private void QueueCatalogLookups(IEnumerable<string> repositories)
    {
        if (lifetime.IsCancellationRequested)
            return;
        foreach (var repository in repositories)
            if (!Equal(repository, ModelLibrary.ErgoRepository) && !refreshedHubFiles.ContainsKey(repository))
                _ = RefreshCatalogRepositoryAsync(repository);
    }

    private Task<bool> RefreshCatalogRepositoryAsync(string repository)
    {
        if (pendingCatalogLookups.TryGetValue(repository, out var pending))
            return pending;
        var lookup = UpdateCatalogRepositoryAsync(repository);
        pendingCatalogLookups.Add(repository, lookup);
        UpdateCatalogLookupStatus();
        return lookup;
    }

    private async Task<bool> UpdateCatalogRepositoryAsync(string repository)
    {
        // Publish the in-flight task before a cached or immediately completed request can return.
        await Task.Yield();
        var acquiredSlot = false;
        try
        {
            if (library is not { } service)
                return false;
            var token = lifetime.Token;
            await catalogLookupSlots.WaitAsync(token);
            acquiredSlot = true;
            var files = await hub.ReadRepositoryAsync(repository, token);
            var updated = await Task.Run(() => service.ReplaceHubRepository(repository, files), token);
            token.ThrowIfCancellationRequested();
            refreshedHubFiles[repository] = updated;
            if (Equal(hubQuery, CatalogSearch.Text.Trim()) && hubQuery is { } query &&
                Equal(HuggingFaceCatalog.RepositoryLookup(query), repository))
                hubMatches = updated;
            RefreshCatalogFilters();
            return true;
        }
        catch (Exception error) when (Expected(error) || error is HttpRequestException or OperationCanceledException)
        {
            return false;
        }
        finally
        {
            if (acquiredSlot)
                catalogLookupSlots.Release();
            pendingCatalogLookups.Remove(repository);
            if (!lifetime.IsCancellationRequested)
                UpdateCatalogLookupStatus();
        }
    }

    private async Task RefreshSelectedGgufAsync(string repository)
    {
        var success = await RefreshCatalogRepositoryAsync(repository);
        if (lifetime.IsCancellationRequested)
            return;
        ShowStatus(!success ? "Could not refresh GGUF details. Check the connection and try again." :
            refreshedHubFiles[repository].Length == 0 ? "This repository has no public standalone chat GGUFs." : "GGUF details refreshed.");
    }

    private void UpdateCatalogLookupStatus()
    {
        CatalogRefreshStatus.Visibility = pendingCatalogLookups.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        CatalogRefreshStatus.Text = $"Checking GGUF details for {pendingCatalogLookups.Count} {(pendingCatalogLookups.Count == 1 ? "model" : "models")}…";
        UpdateCatalogActions();
    }

}
