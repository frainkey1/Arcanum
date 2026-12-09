using System.IO;
using System.Text;
using System.Windows;
using Arcanum.Core;
using Arcanum.LocalServices;

namespace Arcanum.Desktop;

public partial class MainWindow
{
    private void AssetsMedia_Click(object sender, RoutedEventArgs e) => ShowMediaInspector("Assets");
    private void MusicMedia_Click(object sender, RoutedEventArgs e) => ShowMediaInspector("Music");

    private async Task<string> Generate2DAssetAsync(GameAssetKind kind, string description,
        IProgress<GenerationProgress> progress, CancellationToken token)
    {
        var recipe = ChatImageRecipe(ChatImageAssets);
        if (!File.Exists(ChatImageWorker) || !ChatImageWeightsMatch(recipe))
            throw new InvalidOperationException($"Set up the Z-Image-Turbo pack in Model Library → {WorkspaceDisplayName(chatWorkspace)} → Image.");
        var guidance = kind switch
        {
            GameAssetKind.Sprite => "A single centered 2D game sprite, readable silhouette, isolated on a flat neutral background, no letters or UI.",
            GameAssetKind.Icon => "A single centered game inventory icon, clear at small size, isolated on a flat neutral background, no text or border.",
            GameAssetKind.Texture => "Surface texture for a game material, orthographic and evenly lit, edge-to-edge coverage, avoid perspective and distinct objects.",
            _ => "Game asset concept art, show a distinct readable silhouette and material detail, no text."
        };
        var generator = new LocalMediaGenerator(Path.Combine(DataDirectory, "game-assets"), _ =>
            Task.FromResult<IDisposable>(OwnedChatRuntime.Instance));
        var restoreModel = ModelReady ? modelPath : null;
        MediaGenerationResult? result = null;
        RequireAssetIdle();
        await ExecuteAsync(async current =>
        {
            await ReleaseWorkerAsync();
            if (modelPath is not null)
                ModelStatus.Text = "Model unloaded";
            RefreshControls();
            result = await generator.GenerateAsync(new(MediaGenerationMode.TextToImage, guidance + "\n" + description,
                new MediaGenerationPack(Worker: ChatImageWorker), ZImageTurbo: recipe), current, progress);
            if (restoreModel is not null && !closing && !current.IsCancellationRequested)
            {
                try { await EnsureWorkerAsync(restoreModel, current); }
                catch (OperationCanceledException) when (current.IsCancellationRequested) { ShowModelLoadCancelled(); }
                catch (Exception error) { ShowModelLoadError(error); }
            }
        }, cancellationToken: token);
        token.ThrowIfCancellationRequested();
        return result?.Path ?? throw new InvalidOperationException(replyError ?? "No image was produced.");
    }

    private async Task<BlockoutAsset> GenerateBlockoutAsync(string description, CancellationToken token)
    {
        RequireAssetIdle();
        if (modelPath is not { } path || !File.Exists(path))
            throw new InvalidOperationException("Choose a local chat model in the composer for 3D blockouts.");
        PromptMessage[] prompt =
        [
            new(ChatRole.System, "Design a simple game prop as 1–20 named colored parts. Use box, cylinder or cone; Y is up, values are in meters. " +
                "Position is the center of the part and size is the full width, height and depth. Use compact dimensions and make the parts form a recognizable object. " +
                "Return only JSON in this format: " + BlockoutAsset.Example),
            new(ChatRole.User, description)
        ];
        var json = new StringBuilder();
        await ExecuteAsync(async current =>
        {
            var engine = await EnsureWorkerAsync(path, current);
            var available = engine.ContextSize - await engine.CountContextTokensAsync(prompt, current) - 32;
            if (available < 256)
                throw new InvalidOperationException("Use a shorter description for this model.");
            try
            {
                await foreach (var chunk in engine.StreamStructuredAsync(prompt, Math.Min(available, 1850), BlockoutAsset.ResponseSchema(), current))
                    json.Append(chunk);
            }
            catch (ReplyLimitException)
            {
                throw new InvalidOperationException("The blockout reached the model’s output limit. Ask for fewer parts.");
            }
        }, cancellationToken: token);
        token.ThrowIfCancellationRequested();
        if (replyError is not null)
            throw new InvalidOperationException(replyError);
        return BlockoutAsset.Parse(json.ToString());
    }

    private void RequireAssetIdle()
    {
        if (closing || cancellation is not null || LocalRuntimeBusy || runtimeMaintenanceOpen)
            throw new InvalidOperationException("Wait for the current local job before generating an asset.");
    }
}

