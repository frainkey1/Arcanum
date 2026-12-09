using System.Globalization;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json.Serialization;

namespace Arcanum.Desktop;

internal sealed class SidebarWeatherClient(HttpClient http)
{
    public async Task<SidebarWeatherLocation[]> FindLocationsAsync(string query, CancellationToken token)
    {
        var response = await http.GetFromJsonAsync<LocationResults>(
            $"https://geocoding-api.open-meteo.com/v1/search?name={Uri.EscapeDataString(query)}&count=8",
            token);
        return response?.Results?.Where(place => place.IsValid).ToArray() ?? [];
    }

    public async Task<string?> GetConditionsAsync(SidebarWeatherLocation location, bool fahrenheit, CancellationToken token)
    {
        var unit = fahrenheit ? "fahrenheit" : "celsius";
        var url = FormattableString.Invariant(
            $"https://api.open-meteo.com/v1/forecast?latitude={location.Latitude}&longitude={location.Longitude}&current=temperature_2m,weather_code&temperature_unit={unit}");
        var response = await http.GetFromJsonAsync<Forecast>(url, token);
        if (response?.Current is not { Temperature: { } temperature, Code: { } code } || !double.IsFinite(temperature))
            return null;

        var degrees = Math.Round(temperature).ToString(CultureInfo.CurrentCulture);
        return $"{degrees}°{(fahrenheit ? "F" : "C")} · {Description(code)}";
    }

    private static string Description(int code) => code switch
    {
        0 => "Clear",
        1 => "Mostly clear",
        2 => "Partly cloudy",
        3 => "Overcast",
        45 or 48 => "Fog",
        51 or 53 or 55 => "Drizzle",
        56 or 57 => "Freezing drizzle",
        61 or 63 or 65 => "Rain",
        66 or 67 => "Freezing rain",
        71 or 73 or 75 or 77 => "Snow",
        80 or 81 or 82 => "Rain showers",
        85 or 86 => "Snow showers",
        95 or 96 or 99 => "Thunderstorms",
        _ => "Conditions unknown"
    };

    private sealed record LocationResults([property: JsonPropertyName("results")] SidebarWeatherLocation[]? Results);
    private sealed record Forecast([property: JsonPropertyName("current")] Conditions? Current);
    private sealed record Conditions(
        [property: JsonPropertyName("temperature_2m")] double? Temperature,
        [property: JsonPropertyName("weather_code")] int? Code);
}

internal sealed record SidebarWeatherLocation(
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("admin1")] string? Region,
    [property: JsonPropertyName("country")] string? Country,
    [property: JsonPropertyName("latitude")] double? Latitude,
    [property: JsonPropertyName("longitude")] double? Longitude)
{
    [JsonIgnore]
    public bool IsValid => !string.IsNullOrWhiteSpace(Name) && Latitude is >= -90 and <= 90 && Longitude is >= -180 and <= 180;

    [JsonIgnore]
    public string Label => string.Join(", ", new[] { Name, Region, Country }
        .Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.OrdinalIgnoreCase));
}
