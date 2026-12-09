using System.Runtime.InteropServices;

namespace Arcanum.LocalServices;

public enum ModelLoadGuardrail { Off, Relaxed, Balanced, Strict, Custom }

public sealed record ModelLoadDefaults(int MinimumContext = 4096,
    ModelLoadGuardrail Guardrail = ModelLoadGuardrail.Balanced, double CustomLimitGiB = 8)
{
    public const int LowestContext = 512;
    public const int HighestContext = 32768;
    private const long MiB = 1024L * 1024;

    public ModelLoadDefaults Normalize() => new(
        Math.Clamp(MinimumContext, LowestContext, HighestContext),
        Enum.IsDefined(Guardrail) ? Guardrail : ModelLoadGuardrail.Balanced,
        double.IsFinite(CustomLimitGiB) && CustomLimitGiB is >= 0.25 and <= 1024 ? CustomLimitGiB : 8);

    internal int GpuMarginMiB => Guardrail switch
    {
        ModelLoadGuardrail.Relaxed => 512,
        ModelLoadGuardrail.Strict => 2048,
        _ => 1024
    };

    internal int ChooseContext(LocalModelFile model, long projectorBytes, long? ramBytes, long? gpuBytes, bool vision)
    {
        var preferred = Math.Max(MinimumContext, vision ? 8192 : 4096);
        if (model.ContextLength > 0 && model.ContextLength < MinimumContext)
            throw new InvalidOperationException(
                $"This model declares {model.ContextLength:N0} context tokens. Lower the {MinimumContext:N0}-token minimum in Model Defaults or choose another model.");
        if (model.ContextLength > 0)
            preferred = (int)Math.Min(preferred, model.ContextLength);
        if (Guardrail == ModelLoadGuardrail.Off)
            return preferred;

        var weights = (decimal)model.SizeBytes + projectorBytes;
        if (Guardrail == ModelLoadGuardrail.Custom && weights > (decimal)CustomLimitGiB * 1024 * MiB)
            throw new InvalidOperationException($"Model files exceed your {CustomLimitGiB:N2} GiB size limit in Model Defaults.");

        var reservePercent = Guardrail switch
        {
            ModelLoadGuardrail.Relaxed => 10,
            ModelLoadGuardrail.Strict => 30,
            _ => 20
        };
        var ramBudget = ramBytes is { } ram ? ram - Math.Max(ram / 100 * reservePercent, GpuMarginMiB * MiB) : 0;
        var gpuBudget = gpuBytes is { } gpu ? gpu - GpuMarginMiB * MiB : 0;
        // Use one memory pool for the estimate to avoid counting shared graphics memory twice.
        var budget = Math.Max(ramBudget, gpuBudget);
        if (ramBytes is null && gpuBytes is null)
            return preferred;

        var cachePerToken = model.CacheBytesPerToken > 0 ? model.CacheBytesPerToken : 256 * 1024;
        var maxTokens = (budget - weights - (vision ? 768 : 512) * MiB) / cachePerToken;
        if (maxTokens < MinimumContext)
            throw new InvalidOperationException(
                $"Estimated available memory is too low for this model at {MinimumContext:N0} tokens. Free memory, choose a smaller model, or adjust Model Defaults.");
        return (int)Math.Min(preferred, maxTokens);
    }

    internal static long? AvailableRam()
    {
        var memory = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        return GlobalMemoryStatusEx(ref memory) ? (long)memory.AvailablePhysical : null;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length, Load;
        public ulong TotalPhysical, AvailablePhysical, TotalPageFile, AvailablePageFile, TotalVirtual, AvailableVirtual, AvailableExtendedVirtual;
    }
}
