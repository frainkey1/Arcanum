using Arcanum.LocalServices;

internal static class ModelLoadDefaultsChecks
{
    public static async Task RunAsync(string runtime, string modelPath)
    {
        const long gib = 1024L * 1024 * 1024;
        var model = new LocalModelFile("fixture.gguf", "Fixture", LocalModelState.Available,
            SizeBytes: gib, ContextLength: 8192, CacheBytesPerToken: 128 * 1024);
        var balanced = new ModelLoadDefaults(2048);
        if (balanced.ChooseContext(model, 0, 8 * gib, null, false) != 4096 ||
            balanced.ChooseContext(model, 0, 8 * gib, null, true) != 8192 ||
            (balanced with { Guardrail = ModelLoadGuardrail.Off }).ChooseContext(model, 0, 1, null, false) != 4096)
            throw new InvalidOperationException("AutoFit should preserve useful baseline sizes and allow disabling the memory guard.");
        var crowded = 3 * gib;
        if ((balanced with { Guardrail = ModelLoadGuardrail.Relaxed }).ChooseContext(model, 0, crowded, null, false) < 2048)
            throw new InvalidOperationException("Relaxed guardrails should allow a model that fits.");
        ExpectRejected(() => (balanced with { Guardrail = ModelLoadGuardrail.Strict }).ChooseContext(model, 0, crowded, null, false));
        ExpectRejected(() => (balanced with { MinimumContext = 12288 }).ChooseContext(model, 0, 8 * gib, null, false));
        ExpectRejected(() => new ModelLoadDefaults(4096, ModelLoadGuardrail.Custom, 1)
            .ChooseContext(model, gib / 4, 8 * gib, null, true));
        Console.WriteLine("Model context floors, memory reserves, and the custom model-plus-projector size cap passed.");

        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        if (await VulkanAdapter.DetectAsync(runtime, deadline.Token) is { Length: > 0 })
        {
            await using var worker = await LlamaWorker.StartAsync(runtime, modelPath, ComputeBackend.Vulkan,
                deadline.Token, modelDefaults: new ModelLoadDefaults(6144));
            if (worker.ContextSize < 6144)
                throw new InvalidOperationException("Vulkan AutoFit did not meet the requested context floor.");
            Console.WriteLine($"The Vulkan worker reported {worker.ContextSize:N0} context tokens.");
        }
    }

    private static void ExpectRejected(Action plan)
    {
        try { plan(); }
        catch (InvalidOperationException) { return; }
        throw new InvalidOperationException("AutoFit accepted a model outside the configured limits.");
    }
}
