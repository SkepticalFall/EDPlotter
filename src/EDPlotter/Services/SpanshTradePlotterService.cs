using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using EDPlotter.Models;

namespace EDPlotter.Services;

public sealed class SpanshTradePlotterService : IDisposable
{
    private readonly HttpClient _http = new() { BaseAddress = new Uri("https://spansh.co.uk/api/") };

    public async Task<TradePlotPlan> CalculateAsync(TradePlotOptions options, CancellationToken cancellationToken, IProgress<string>? progress = null)
    {
        var fields = new Dictionary<string, string>
        {
            ["system"] = options.System,
            ["station"] = options.Station,
            ["starting_capital"] = Math.Max(0, options.StartingCapital).ToString(CultureInfo.InvariantCulture),
            ["max_hop_distance"] = options.MaxHopDistanceLy.ToString(CultureInfo.InvariantCulture),
            ["max_cargo"] = Math.Max(0, options.CargoCapacity).ToString(CultureInfo.InvariantCulture),
            ["max_hops"] = Math.Clamp(options.MaxHops, 1, 10).ToString(CultureInfo.InvariantCulture),
            ["max_system_distance"] = Math.Max(0, options.MaxArrivalDistanceLs).ToString(CultureInfo.InvariantCulture),
            // Spansh expects a maximum age in seconds (the website sends now - selected date),
            // not an absolute Unix timestamp.
            ["max_price_age"] = (Math.Clamp(options.MarketAgeHours, 1, 24 * 365) * 3600L).ToString(CultureInfo.InvariantCulture),
            ["requires_large_pad"] = Flag(options.RequiresLargePad),
            ["allow_planetary"] = Flag(options.AllowPlanetary),
            ["allow_player_owned"] = Flag(options.AllowPlayerOwned),
            ["allow_restricted_access"] = Flag(options.AllowRestrictedAccess),
            ["allow_prohibited"] = Flag(options.AllowProhibited),
            ["unique"] = Flag(options.AvoidLoops),
            ["permit"] = Flag(options.AllowPermitSystems)
        };

        using var response = await _http.PostAsync("trade/route", new FormUrlEncodedContent(fields), cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var submitted = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
        var jobId = submitted.RootElement.TryGetProperty("job", out var job) ? job.GetString() : null;
        if (string.IsNullOrWhiteSpace(jobId) && submitted.RootElement.TryGetProperty("job_id", out var jobIdElement)) jobId = jobIdElement.GetString();
        if (string.IsNullOrWhiteSpace(jobId)) throw new InvalidDataException("Spansh did not return a trade route job ID.");
        progress?.Report("Spansh accepted the request. Waiting for route results…");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        var polls = 0;
        while (true)
        {
            timeout.Token.ThrowIfCancellationRequested();
            await Task.Delay(TimeSpan.FromSeconds(1), timeout.Token).ConfigureAwait(false);
            using var poll = await _http.GetAsync($"results/{Uri.EscapeDataString(jobId)}", timeout.Token).ConfigureAwait(false);
            poll.EnsureSuccessStatusCode();
            var json = await poll.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            using var result = JsonDocument.Parse(json);
            var root = result.RootElement;
            var status = String(root, "status");
            if (status.Equals("queued", StringComparison.OrdinalIgnoreCase) || status.Equals("running", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(status))
            {
                if (++polls % 5 == 0) progress?.Report("Spansh is calculating the route…");
                continue;
            }
            if (status.Equals("error", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException(String(root, "message") is { Length: > 0 } message ? message : "Spansh could not calculate this trade route.");
            var payload = root.TryGetProperty("result", out var value) ? value : root;
            var hops = ParseHops(payload, options.System, options.Station);
            progress?.Report($"Spansh returned {hops.Count:N0} trade stops.");
            return new TradePlotPlan { JobId = jobId, Hops = hops, RawJson = json };
        }
    }

    private static IReadOnlyList<TradePlotHop> ParseHops(JsonElement payload, string originSystem, string originStation)
    {
        if (payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("result", out var nested)) payload = nested;
        if (payload.ValueKind != JsonValueKind.Array) throw new InvalidDataException("Spansh returned an unrecognized trade route response.");
        var result = new List<TradePlotHop>();
        long cumulative = 0;
        foreach (var item in payload.EnumerateArray())
        {
            var source = ParseMarket(item, "source");
            if (result.Count == 0 && !string.IsNullOrWhiteSpace(originSystem) && !string.IsNullOrWhiteSpace(originStation))
            {
                source = new TradePlotMarket
                {
                    System = originSystem,
                    Station = originStation,
                    MarketId = source.MarketId,
                    DistanceToArrivalLs = source.DistanceToArrivalLs,
                    UpdatedAtUnix = source.UpdatedAtUnix
                };
            }
            var destination = ParseMarket(item, "destination");
            var commodities = new List<TradePlotCommodity>();
            if (item.TryGetProperty("commodities", out var commodityArray) && commodityArray.ValueKind == JsonValueKind.Array)
            {
                foreach (var commodity in commodityArray.EnumerateArray())
                {
                    var sourceCommodity = Get(commodity, "source_commodity");
                    var destinationCommodity = Get(commodity, "destination_commodity");
                    var amount = Int(commodity, "amount");
                    var buy = Long(sourceCommodity, "buy_price");
                    var sell = Long(destinationCommodity, "sell_price");
                    var profit = Long(commodity, "profit");
                    if (profit == 0) profit = sell - buy;
                    var total = Long(commodity, "total_profit");
                    if (total == 0) total = profit * amount;
                    commodities.Add(new TradePlotCommodity { Name = String(commodity, "name"), Amount = amount, BuyPrice = buy, SellPrice = sell, ProfitPerTon = profit, TotalProfit = total });
                }
            }
            var legProfit = commodities.Sum(x => x.TotalProfit);
            cumulative += legProfit;
            result.Add(new TradePlotHop { Step = result.Count + 1, Source = source, Destination = destination, DistanceLy = Double(item, "distance"), Commodities = commodities, TotalProfit = legProfit, CumulativeProfit = cumulative });
        }
        return result;
    }

    private static TradePlotMarket ParseMarket(JsonElement hop, string key)
    {
        var value = Get(hop, key);
        return new TradePlotMarket { System = String(value, "system"), Station = String(value, "station"), MarketId = NullableLong(value, "market_id"), DistanceToArrivalLs = Double(value, "distance_to_arrival"), UpdatedAtUnix = NullableLong(value, "market_updated_at") };
    }

    private static JsonElement Get(JsonElement element, string key) => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value) ? value : default;
    private static string String(JsonElement element, string key) { var v = Get(element, key); return v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : v.ToString(); }
    private static long Long(JsonElement element, string key) { var v = Get(element, key); return v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : long.TryParse(v.ToString(), out n) ? n : 0; }
    private static long? NullableLong(JsonElement element, string key) { var v = Get(element, key); return v.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? null : Long(element, key); }
    private static int Int(JsonElement element, string key) => (int)Math.Clamp(Long(element, key), int.MinValue, int.MaxValue);
    private static double Double(JsonElement element, string key) { var v = Get(element, key); return v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var n) ? n : double.TryParse(v.ToString(), CultureInfo.InvariantCulture, out n) ? n : 0; }
    private static string Flag(bool value) => value ? "1" : "0";
    public void Dispose() => _http.Dispose();
}
