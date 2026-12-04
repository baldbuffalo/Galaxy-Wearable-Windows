using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;

namespace GalaxyWearable.Windows.Services;

public sealed class HealthConnectBridgeClient
{
    private static readonly HttpClient Client = new()
    {
        Timeout = TimeSpan.FromSeconds(15)
    };

    public sealed record HealthBridgeStatus(bool Ok, bool HealthConnectAvailable, bool StepsWriteGranted, string? BridgeVersion);
    public sealed record ImportResult(bool Ok, int AcceptedRecords, string? Destination, string? Error);

    public async Task<HealthBridgeStatus> GetStatusAsync(string endpoint, CancellationToken cancellationToken = default)
    {
        var uri = BuildUri(endpoint, "/status");
        using var response = await Client.GetAsync(uri, cancellationToken);
        var payload = await response.Content.ReadAsStringAsync(cancellationToken);
        response.EnsureSuccessStatusCode();
        return JsonSerializer.Deserialize<HealthBridgeStatus>(payload, JsonOptions)
            ?? throw new InvalidDataException("The Android Health Bridge returned an empty status response.");
    }

    public async Task<ImportResult> ImportStepsAsync(
        string endpoint,
        string sourceAddress,
        IReadOnlyList<Fit3HealthProtocol.StepInterval> intervals,
        CancellationToken cancellationToken = default)
    {
        if (intervals.Count == 0)
            return new ImportResult(true, 0, "Android Health Connect", null);

        var records = intervals.Select(interval => new
        {
            startTime = DateTimeOffset.FromUnixTimeMilliseconds(interval.StartUnixTimeMilliseconds).UtcDateTime.ToString("O"),
            endTime = DateTimeOffset.FromUnixTimeMilliseconds(interval.EndUnixTimeMilliseconds).UtcDateTime.ToString("O"),
            count = interval.Count
        }).ToArray();

        var payload = new
        {
            source = $"Galaxy Fit3 {sourceAddress}",
            records
        };

        using var response = await Client.PostAsJsonAsync(
            BuildUri(endpoint, "/v1/steps"), payload, JsonOptions, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            string? error = null;
            try { error = JsonDocument.Parse(body).RootElement.TryGetProperty("error", out var node) ? node.GetString() : null; }
            catch (JsonException) { }
            return new ImportResult(false, 0, null,
                error ?? $"Health Bridge returned HTTP {(int)response.StatusCode}.");
        }

        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        return new ImportResult(
            root.TryGetProperty("ok", out var ok) && ok.GetBoolean(),
            root.TryGetProperty("acceptedRecords", out var accepted) ? accepted.GetInt32() : 0,
            root.TryGetProperty("destination", out var destination) ? destination.GetString() : null,
            root.TryGetProperty("error", out var errorNode) ? errorNode.GetString() : null);
    }

    private static Uri BuildUri(string endpoint, string path)
    {
        if (!Uri.TryCreate(endpoint.Trim(), UriKind.Absolute, out var baseUri)
            || baseUri.Scheme is not ("http" or "https")
            || string.IsNullOrWhiteSpace(baseUri.Host))
            throw new ArgumentException("Enter a valid Android bridge URL, such as http://127.0.0.1:18765.");

        var builder = new UriBuilder(baseUri)
        {
            Path = path,
            Query = string.Empty,
            Fragment = string.Empty
        };
        return builder.Uri;
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
}
