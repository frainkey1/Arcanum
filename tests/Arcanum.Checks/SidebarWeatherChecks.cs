using System.Net;
using System.Net.Http;
using Arcanum.Desktop;

internal static class SidebarWeatherChecks
{
    public static async Task RunAsync()
    {
        using var http = new HttpClient(new Fixture());
        var client = new SidebarWeatherClient(http);
        var places = await client.FindLocationsAsync("Springfield, IL", CancellationToken.None);
        if (places is not [{ Label: "Springfield, Illinois, United States" } place])
            throw new InvalidOperationException("Location search should show enough detail to distinguish cities and skip missing coordinates.");

        var weather = await client.GetConditionsAsync(place, fahrenheit: true, CancellationToken.None);
        if (weather != "63°F · Partly cloudy")
            throw new InvalidOperationException("Current weather should display temperature in the chosen units and decode conditions.");
    }

    private sealed class Fixture : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var address = request.RequestUri!;
            var json = address.Host switch
            {
                "geocoding-api.open-meteo.com" when address.Query.Contains("Springfield%2C%20IL", StringComparison.Ordinal) =>
                    """
                    {"results":[{"name":"Springfield","admin1":"Illinois","country":"United States","latitude":39.8,"longitude":-89.64},{"name":"Incomplete"}]}
                    """,
                "api.open-meteo.com" when address.Query.Contains("latitude=39.8&longitude=-89.64&current=temperature_2m,weather_code&temperature_unit=fahrenheit", StringComparison.Ordinal) =>
                    """{"current":{"temperature_2m":63.2,"weather_code":2}}""",
                _ => throw new InvalidOperationException($"Unexpected weather request {address}")
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
        }
    }
}
