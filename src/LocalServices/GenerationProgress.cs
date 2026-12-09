using System.Globalization;

namespace Arcanum.LocalServices;

public readonly record struct GenerationProgress(string Stage, double? Fraction = null)
{
    public double? Percentage => Fraction is { } value && double.IsFinite(value)
        ? Math.Floor(Math.Round(Math.Clamp(value, 0, 1) * 100, 10))
        : null;

    public override string ToString() => Percentage is { } percentage
        ? $"{Stage} · {percentage.ToString("0", CultureInfo.CurrentCulture)}%"
        : Stage;
}
