using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using EDPlotter.Models;

namespace EDPlotter.Services;

public sealed class SpanshRouteResult
{
    public string Job { get; init; } = string.Empty;

    public List<TargetItem> Targets { get; init; } = [];

    public int TotalEstimatedJumps => Targets.Sum(t => t.EstimatedJumps ?? 0);
}

public sealed class SpanshSystemMatch
{
    public long Id64 { get; init; }

    public string Name { get; init; } = string.Empty;
}

public sealed class SpanshCarrierRouteResult
{
    public string Job { get; init; } = string.Empty;

    public string Source { get; init; } = string.Empty;

    public string Destination { get; init; } = string.Empty;

    public List<TargetItem> Targets { get; init; } = [];

    public double TotalDistance => Targets.Sum(t => t.DistanceJumped ?? 0);

    public double TotalFuelUsed => Targets.Sum(t => t.FuelUsed ?? 0);

    public double RequiredStartingFuel { get; init; }
}

public sealed class SpanshClient
{
    private static readonly Uri BaseUri = new("https://spansh.co.uk");
    private readonly HttpClient _httpClient = new() { BaseAddress = BaseUri, Timeout = TimeSpan.FromSeconds(30) };

    public async Task<IReadOnlyList<string>> SearchSystemNamesAsync(string query, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        using var response = await _httpClient.GetAsync($"/api/systems?q={Uri.EscapeDataString(query.Trim())}", cancellationToken).ConfigureAwait(false);
        var payload = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(ParseError(payload) ?? $"Spansh system lookup returned HTTP {(int)response.StatusCode}.");
        }

        if (string.IsNullOrWhiteSpace(payload))
        {
            return [];
        }

        using var document = JsonDocument.Parse(payload);
        var root = document.RootElement;
        return ReadSystemNameArray(root);
    }

    public async Task<SpanshSystemMatch?> ResolveSystemAsync(string query, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return null;
        }

        using var response = await _httpClient.GetAsync($"/api/search/systems?q={Uri.EscapeDataString(query.Trim())}", cancellationToken).ConfigureAwait(false);
        var payload = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(ParseError(payload) ?? $"Spansh system search returned HTTP {(int)response.StatusCode}.");
        }

        using var document = JsonDocument.Parse(payload);
        if (!document.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        SpanshSystemMatch? first = null;
        foreach (var item in results.EnumerateArray())
        {
            var name = TryGetString(item, "name");
            var id64 = TryGetLong(item, "id64");
            if (string.IsNullOrWhiteSpace(name) || id64 is null)
            {
                continue;
            }

            var match = new SpanshSystemMatch { Id64 = id64.Value, Name = name };
            first ??= match;

            if (string.Equals(NormalizeSystemName(name), NormalizeSystemName(query), StringComparison.OrdinalIgnoreCase))
            {
                return match;
            }
        }

        return first;
    }

    public async Task<SpanshRouteResult> PlotNeutronRouteAsync(
        string source,
        string destination,
        double jumpRange,
        double efficiency,
        NeutronMode mode,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        var multiplier = mode == NeutronMode.CaspianOvercharge ? 6 : 4;
        var fields = new Dictionary<string, string>
        {
            ["from"] = source,
            ["to"] = destination,
            ["range"] = jumpRange.ToString(CultureInfo.InvariantCulture),
            ["efficiency"] = efficiency.ToString(CultureInfo.InvariantCulture),
            ["supercharge_multiplier"] = multiplier.ToString(CultureInfo.InvariantCulture)
        };

        progress?.Report($"Submitting route to Spansh ({(mode == NeutronMode.CaspianOvercharge ? "Caspian x6" : "standard x4")}).");
        using var content = new FormUrlEncodedContent(fields);
        using var response = await _httpClient.PostAsync("/api/route", content, cancellationToken).ConfigureAwait(false);
        var payload = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(ParseError(payload) ?? $"Spansh returned HTTP {(int)response.StatusCode}.");
        }

        using var submitted = JsonDocument.Parse(payload);
        var root = submitted.RootElement;
        var status = root.TryGetProperty("status", out var statusProperty) ? statusProperty.GetString() : null;

        if (status == "error")
        {
            throw new InvalidOperationException(root.TryGetProperty("error", out var error) ? error.GetString() : "Spansh could not generate the route.");
        }

        var job = root.TryGetProperty("job", out var jobProperty) ? jobProperty.GetString() : null;
        if (string.IsNullOrWhiteSpace(job))
        {
            throw new InvalidOperationException("Spansh did not return a route job id.");
        }

        progress?.Report($"Spansh job {job} queued.");

        for (var attempt = 0; attempt < 180; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Delay(1000, cancellationToken).ConfigureAwait(false);

            using var resultResponse = await _httpClient.GetAsync($"/api/results/{job}", cancellationToken).ConfigureAwait(false);
            var resultPayload = await resultResponse.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            if (!resultResponse.IsSuccessStatusCode)
            {
                throw new InvalidOperationException(ParseError(resultPayload) ?? $"Spansh result poll returned HTTP {(int)resultResponse.StatusCode}.");
            }

            using var resultDocument = JsonDocument.Parse(resultPayload);
            var resultRoot = resultDocument.RootElement;
            var resultStatus = resultRoot.TryGetProperty("status", out var resultStatusProperty)
                ? resultStatusProperty.GetString()
                : null;

            if (resultStatus == "queued")
            {
                if (attempt % 5 == 0)
                {
                    progress?.Report($"Waiting for Spansh job {job}...");
                }

                continue;
            }

            if (resultStatus == "error")
            {
                throw new InvalidOperationException(resultRoot.TryGetProperty("error", out var error)
                    ? error.GetString()
                    : "Spansh route generation failed.");
            }

            if (resultStatus == "ok")
            {
                var targets = ParseTargets(resultRoot);
                progress?.Report($"Spansh returned {targets.Count:N0} route targets.");
                return new SpanshRouteResult { Job = job, Targets = targets };
            }
        }

        throw new TimeoutException("Spansh route generation did not finish within three minutes.");
    }

    public async Task<SpanshCarrierRouteResult> PlotFleetCarrierRouteAsync(
        SpanshSystemMatch source,
        SpanshSystemMatch destination,
        int capacityUsed,
        int tritiumFuel,
        int tritiumMarket,
        bool calculateStartingFuel,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        var fields = new List<KeyValuePair<string, string>>
        {
            new("source", source.Id64.ToString(CultureInfo.InvariantCulture)),
            new("destinations", destination.Id64.ToString(CultureInfo.InvariantCulture)),
            new("capacity", "25000"),
            new("mass", "25000"),
            new("capacity_used", Math.Max(0, capacityUsed).ToString(CultureInfo.InvariantCulture)),
            new("calculate_starting_fuel", calculateStartingFuel ? "1" : "0")
        };

        if (!calculateStartingFuel)
        {
            fields.Add(new KeyValuePair<string, string>("fuel_loaded", Math.Clamp(tritiumFuel, 0, 1000).ToString(CultureInfo.InvariantCulture)));
            fields.Add(new KeyValuePair<string, string>("tritium_stored", Math.Max(0, tritiumMarket).ToString(CultureInfo.InvariantCulture)));
        }

        progress?.Report("Submitting fleet carrier route to Spansh.");
        using var content = new FormUrlEncodedContent(fields);
        using var response = await _httpClient.PostAsync("/api/fleetcarrier/route", content, cancellationToken).ConfigureAwait(false);
        var payload = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(ParseError(payload) ?? $"Spansh returned HTTP {(int)response.StatusCode}.");
        }

        using var submitted = JsonDocument.Parse(payload);
        var root = submitted.RootElement;
        var status = root.TryGetProperty("status", out var statusProperty) ? statusProperty.GetString() : null;

        if (status is "error" or "failed")
        {
            throw new InvalidOperationException(root.TryGetProperty("error", out var error) ? error.GetString() : "Spansh could not generate the carrier route.");
        }

        var job = root.TryGetProperty("job", out var jobProperty) ? jobProperty.GetString() : null;
        if (string.IsNullOrWhiteSpace(job))
        {
            throw new InvalidOperationException("Spansh did not return a fleet carrier route job id.");
        }

        progress?.Report($"Spansh carrier job {job} queued.");

        for (var attempt = 0; attempt < 180; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Delay(1000, cancellationToken).ConfigureAwait(false);

            using var resultResponse = await _httpClient.GetAsync($"/api/results/{job}", cancellationToken).ConfigureAwait(false);
            var resultPayload = await resultResponse.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            if (!resultResponse.IsSuccessStatusCode)
            {
                throw new InvalidOperationException(ParseError(resultPayload) ?? $"Spansh result poll returned HTTP {(int)resultResponse.StatusCode}.");
            }

            using var resultDocument = JsonDocument.Parse(resultPayload);
            var resultRoot = resultDocument.RootElement;
            var resultStatus = resultRoot.TryGetProperty("status", out var resultStatusProperty)
                ? resultStatusProperty.GetString()
                : null;

            if (resultStatus == "queued")
            {
                if (attempt % 5 == 0)
                {
                    progress?.Report($"Waiting for Spansh carrier job {job}...");
                }

                continue;
            }

            if (resultStatus is "error" or "failed")
            {
                throw new InvalidOperationException(resultRoot.TryGetProperty("error", out var error)
                    ? error.GetString()
                    : "Spansh carrier route generation failed.");
            }

            if (resultStatus == "ok")
            {
                var targets = ParseCarrierTargets(resultRoot);
                var startingFuel = ReadRequiredStartingFuel(resultRoot);
                progress?.Report($"Spansh returned {targets.Count:N0} carrier jump targets.");
                return new SpanshCarrierRouteResult
                {
                    Job = job,
                    Source = source.Name,
                    Destination = destination.Name,
                    Targets = targets,
                    RequiredStartingFuel = startingFuel
                };
            }
        }

        throw new TimeoutException("Spansh carrier route generation did not finish within three minutes.");
    }

    private static List<TargetItem> ParseTargets(JsonElement root)
    {
        if (!root.TryGetProperty("result", out var result) ||
            !result.TryGetProperty("system_jumps", out var jumps) ||
            jumps.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException("Spansh returned a result without system_jumps.");
        }

        var targets = new List<TargetItem>();
        var number = 1;

        foreach (var item in jumps.EnumerateArray())
        {
            if (!item.TryGetProperty("system", out var systemProperty))
            {
                continue;
            }

            var system = systemProperty.GetString();
            if (string.IsNullOrWhiteSpace(system))
            {
                continue;
            }

            targets.Add(new TargetItem
            {
                Number = number++,
                System = system,
                DistanceJumped = TryGetDouble(item, "distance_jumped"),
                DistanceLeft = TryGetDouble(item, "distance_left"),
                EstimatedJumps = TryGetInt(item, "jumps"),
                IsNeutron = TryGetBool(item, "neutron_star"),
                Note = TryGetBool(item, "neutron_star") ? "Neutron" : string.Empty
            });
        }

        return targets;
    }

    private static List<TargetItem> ParseCarrierTargets(JsonElement root)
    {
        if (!root.TryGetProperty("result", out var result) ||
            !result.TryGetProperty("jumps", out var jumps) ||
            jumps.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException("Spansh returned a carrier result without jumps.");
        }

        var targets = new List<TargetItem>();
        var number = 1;
        var index = 0;

        foreach (var item in jumps.EnumerateArray())
        {
            var system = TryGetString(item, "name");
            if (string.IsNullOrWhiteSpace(system))
            {
                index++;
                continue;
            }

            if (index++ == 0)
            {
                continue;
            }

            var mustRestock = TryGetBool(item, "must_restock");
            var hasIcyRing = TryGetBool(item, "has_icy_ring");
            var restockAmount = TryGetDouble(item, "restock_amount");

            targets.Add(new TargetItem
            {
                Number = number++,
                System = system,
                DistanceJumped = TryGetDouble(item, "distance"),
                DistanceLeft = TryGetDouble(item, "distance_to_destination"),
                FuelRemaining = TryGetDouble(item, "fuel_in_tank"),
                FuelUsed = TryGetDouble(item, "fuel_used"),
                TritiumInMarket = TryGetDouble(item, "tritium_in_market"),
                RestockAmount = restockAmount,
                MustRestock = mustRestock,
                HasIcyRing = hasIcyRing,
                IsDesiredDestination = TryGetBool(item, "is_desired_destination"),
                Note = BuildCarrierTargetNote(mustRestock, hasIcyRing, restockAmount)
            });
        }

        return targets;
    }

    private static string BuildCarrierTargetNote(bool mustRestock, bool hasIcyRing, double? restockAmount)
    {
        var notes = new List<string>();
        if (mustRestock)
        {
            notes.Add(restockAmount is { } amount and > 0
                ? $"Restock {amount:N0} t"
                : "Restock tritium");
        }

        if (hasIcyRing)
        {
            notes.Add("Icy ring");
        }

        return notes.Count == 0 ? "Carrier jump" : string.Join(", ", notes);
    }

    private static double ReadRequiredStartingFuel(JsonElement root)
    {
        if (!root.TryGetProperty("result", out var result) ||
            !result.TryGetProperty("jumps", out var jumps) ||
            jumps.ValueKind != JsonValueKind.Array)
        {
            return 0;
        }

        var first = jumps.EnumerateArray().FirstOrDefault();
        return TryGetDouble(first, "restock_amount") ?? TryGetDouble(first, "fuel_in_tank") ?? 0;
    }

    private static double? TryGetDouble(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out var property) && property.TryGetDouble(out var value)
            ? value
            : null;
    }

    private static int? TryGetInt(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out var property) && property.TryGetInt32(out var value)
            ? value
            : null;
    }

    private static bool TryGetBool(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var property))
        {
            return false;
        }

        return property.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.Number => property.TryGetInt32(out var value) && value != 0,
            JsonValueKind.String => bool.TryParse(property.GetString(), out var value) && value,
            _ => false
        };
    }

    private static long? TryGetLong(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out var property) && property.TryGetInt64(out var value)
            ? value
            : null;
    }

    private static string? TryGetString(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;
    }

    private static string NormalizeSystemName(string value)
    {
        return string.Join(' ', value.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    private static List<string> ReadSystemNameArray(JsonElement root)
    {
        var values = root.ValueKind switch
        {
            JsonValueKind.Array => root,
            JsonValueKind.Object when root.TryGetProperty("value", out var valueProperty) &&
                                      valueProperty.ValueKind == JsonValueKind.Array => valueProperty,
            _ => default
        };

        if (root.ValueKind == JsonValueKind.String)
        {
            var name = root.GetString();
            return string.IsNullOrWhiteSpace(name) ? [] : [name];
        }

        if (values.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var results = new List<string>();
        foreach (var value in values.EnumerateArray())
        {
            var name = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            if (!string.IsNullOrWhiteSpace(name))
            {
                results.Add(name);
            }
        }

        return results;
    }

    private static string? ParseError(string payload)
    {
        try
        {
            using var document = JsonDocument.Parse(payload);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                   document.RootElement.TryGetProperty("error", out var error)
                ? error.GetString()
                : null;
        }
        catch
        {
            return null;
        }
    }
}
