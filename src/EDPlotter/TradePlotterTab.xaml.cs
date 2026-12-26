using System.Globalization;
using System.IO;
using System.Media;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using EDPlotter.Models;
using EDPlotter.Services;
using Microsoft.Win32;

namespace EDPlotter;

public partial class TradePlotterTab : System.Windows.Controls.UserControl
{
    private readonly SpanshTradePlotterService _service = new();
    private readonly EliteTradeContext _context = new();
    private CancellationTokenSource? _calculationCancellation;
    private string _journalFolder = string.Empty;
    private string _lastMarketScanSignature = string.Empty;
    private TradePlotPlan? _plan;
    private long _profitMade;

    private sealed record MarketSnapshotInfo(bool MatchesCurrentStation, string Signature, string Status);

    public event Action<long>? RealizedProfitChanged;

    public TradePlotterTab()
    {
        InitializeComponent();
        AutoSyncBox.Checked += AutoSyncChanged;
        AutoSyncBox.Unchecked += AutoSyncChanged;
        Unloaded += (_, _) => CancelActiveCalculation();
    }

    public void SetJournalFolder(string folder)
    {
        _journalFolder = folder;
        _ = LoadLatestContextAsync();
    }

    public void SetRealizedProfit(long profit)
    {
        _profitMade = profit;
        ProfitMadeText.Text = $"{_profitMade:N0} Cr";
    }

    private void ResetRealizedProfit()
    {
        _profitMade = 0;
        ProfitMadeText.Text = "0 Cr";
        RealizedProfitChanged?.Invoke(_profitMade);
    }

    public async Task OnTabSelectedAsync()
    {
        if (AutoSyncBox.IsChecked == true) await LoadLatestContextAsync();
    }

    public void HandleJournalUpdate(JournalUpdate update)
    {
        if (update is null || (update.IsInitialSnapshot && !update.EventName.Equals("Loadout", StringComparison.OrdinalIgnoreCase))) return;
        ApplyJournalEvent(update.EventName, update.StarSystem, update.Properties);
    }

    private void AutoSyncChanged(object sender, RoutedEventArgs e)
    {
        if (AutoSyncBox.IsChecked == true) ApplyContext(_context);
    }

    private void ResultsScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not ScrollViewer scrollViewer) return;
        scrollViewer.ScrollToVerticalOffset(scrollViewer.VerticalOffset - (e.Delta * 0.75));
        e.Handled = true;
    }

    private async Task LoadLatestContextAsync()
    {
        var folder = _journalFolder;
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return;
        try
        {
            var context = await Task.Run(() => ReadLatestContext(folder));
            CopyContext(context, _context);
            ApplyContext(_context);
            await RefreshMarketSnapshotAsync(reportStatus: false);
        }
        catch (Exception ex) { StatusText.Text = $"Journal context read failed: {ex.Message}"; }
    }

    private static EliteTradeContext ReadLatestContext(string folder)
    {
        var state = new EliteTradeContext();
        var latest = Directory.EnumerateFiles(folder, "Journal*.log").OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
        if (latest is null) return state;
        using var stream = new FileStream(latest, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                var eventName = GetString(root, "event");
                var system = GetString(root, "StarSystem");
                var data = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var property in root.EnumerateObject()) data[property.Name] = property.Value.ToString();
                if ((eventName is "Location" or "FSDJump" or "Docked" or "Undocked") && !string.IsNullOrWhiteSpace(system)) state.System = system;
                ApplyStateEvent(state, eventName, data);
            }
            catch (JsonException) { }
        }
        if (!state.HasDockState)
        {
            try
            {
                using var statusDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "Status.json")));
                var flags = statusDoc.RootElement.TryGetProperty("Flags", out var f) && f.TryGetInt64(out var value) ? value : 0;
                state.IsDocked = (flags & 1) != 0;
                state.HasDockState = true;
            }
            catch { }
        }
        return state;
    }

    private void ApplyJournalEvent(string eventName, string? system, IReadOnlyDictionary<string, string> fields)
    {
        if (!string.IsNullOrWhiteSpace(system)) _context.System = system;
        ApplyStateEvent(_context, eventName, fields);
        ApplyContext(_context);
        if (eventName.Equals("MarketBuy", StringComparison.OrdinalIgnoreCase)) ApplyMarketBuyProgress(fields);
        if (eventName.Equals("MarketSell", StringComparison.OrdinalIgnoreCase))
        {
            ApplyMarketSellProgress(fields);
            AddRealizedTradeProfit(fields);
        }
        if (eventName is "FSDJump" or "Undocked") MarkActiveLegEnRoute();
        if (eventName.Equals("Docked", StringComparison.OrdinalIgnoreCase)) MarkLegArrived();
        if (eventName.Equals("Docked", StringComparison.OrdinalIgnoreCase))
        {
            var arrived = _plan?.Hops.FirstOrDefault(hop => hop.Progress == TradeLegProgress.Arrived);
            if (arrived is not null) StatusText.Text = $"Arrived at {arrived.Destination.Station}. Sell the listed cargo to complete Stop {arrived.Step}.";
        }
        if (eventName.Equals("Docked", StringComparison.OrdinalIgnoreCase)) _ = RefreshMarketSnapshotAsync(reportStatus: true);
        if (eventName.Equals("Market", StringComparison.OrdinalIgnoreCase)) _ = RefreshRouteForNewMarketAsync(force: false);
    }

    private void AddRealizedTradeProfit(IReadOnlyDictionary<string, string> fields)
    {
        var count = ParseLong(Read(fields, "Count", "0"));
        var totalSale = ParseLong(Read(fields, "TotalSale", "0"));
        var averagePaid = ParseLong(Read(fields, "AvgPricePaid", "0"));
        var profit = totalSale - count * averagePaid;
        _profitMade += profit;
        ProfitMadeText.Text = $"{_profitMade:N0} Cr";
        RealizedProfitChanged?.Invoke(_profitMade);
    }

    private static void ApplyStateEvent(EliteTradeContext state, string eventName, IReadOnlyDictionary<string, string> fields)
    {
        switch (eventName)
        {
            case "Location":
                state.System = Read(fields, "StarSystem", state.System);
                state.Station = string.Equals(Read(fields, "Docked", "False"), "True", StringComparison.OrdinalIgnoreCase)
                    ? Read(fields, "StationName", string.Empty) : string.Empty;
                state.StationType = Read(fields, "StationType", string.Empty);
                state.MarketId = ParseNullableLong(Read(fields, "MarketID", ""));
                state.IsDocked = !string.IsNullOrWhiteSpace(state.Station);
                state.HasDockState = true;
                break;
            case "FSDJump":
                state.Station = string.Empty;
                state.StationType = string.Empty;
                state.MarketId = null;
                state.IsDocked = false;
                state.HasDockState = true;
                break;
            case "Docked":
                state.System = Read(fields, "StarSystem", state.System);
                state.Station = Read(fields, "StationName", string.Empty);
                state.StationType = Read(fields, "StationType", string.Empty);
                state.MarketId = ParseNullableLong(Read(fields, "MarketID", ""));
                state.IsDocked = !string.IsNullOrWhiteSpace(state.Station);
                state.HasDockState = true;
                break;
            case "Undocked":
                state.Station = string.Empty;
                state.StationType = string.Empty;
                state.IsDocked = false;
                state.HasDockState = true;
                break;
            case "Loadout":
                state.CargoCapacity = (int)Math.Clamp(ParseLong(Read(fields, "CargoCapacity", "0")), 0, int.MaxValue);
                break;
            case "LoadGame":
                state.Commander = Read(fields, "Name", state.Commander);
                state.Credits = ParseLong(Read(fields, "Credits", state.Credits.ToString(CultureInfo.InvariantCulture)));
                break;
            case "BankAccount":
                state.Credits = ParseLong(Read(fields, "Balance", state.Credits.ToString(CultureInfo.InvariantCulture)));
                break;
        }
    }

    private void ApplyContext(EliteTradeContext state)
    {
        if (AutoSyncBox.IsChecked == true)
        {
            if (!string.IsNullOrWhiteSpace(state.System)) SystemBox.Text = state.System;
            StationBox.Text = state.IsDocked ? state.Station : string.Empty;
        }
        CargoBox.Text = state.CargoCapacity.ToString(CultureInfo.InvariantCulture);
        if (state.Credits > 0 && CapitalBox.Text == "1000") CapitalBox.Text = state.Credits.ToString(CultureInfo.InvariantCulture);
        UpdateMarketButton.IsEnabled = state.HasDockState && state.IsDocked && !string.IsNullOrWhiteSpace(state.Station);
        StatusText.Text = state.IsDocked
            ? $"Docked at {state.Station} in {state.System}. Cargo capacity: {state.CargoCapacity:N0} t. Open Commodity Market here to refresh the buy list."
            : $"{(string.IsNullOrWhiteSpace(state.System) ? "Waiting for location" : $"In {state.System}")} — dock at a station to update/read market data.";
    }

    private static void CopyContext(EliteTradeContext source, EliteTradeContext target)
    {
        target.Commander = source.Commander;
        target.System = source.System;
        target.Station = source.Station;
        target.StationType = source.StationType;
        target.IsDocked = source.IsDocked;
        target.HasDockState = source.HasDockState;
        target.CargoCapacity = source.CargoCapacity;
        target.Credits = source.Credits;
        target.MarketId = source.MarketId;
    }

    private async void Calculate_Click(object sender, RoutedEventArgs e) =>
        await CalculateRouteAsync(resetProfitTally: true, "Submitting route to Spansh…");

    private async Task<bool> CalculateRouteAsync(bool resetProfitTally, string startStatus, bool preserveProgress = false)
    {
        CancelActiveCalculation();
        var request = new CancellationTokenSource();
        _calculationCancellation = request;
        ScanButton.Content = "Re-Scan";
        ScanProgress.Visibility = Visibility.Visible;
        StatusText.Text = startStatus;
        var completed = false;
        try
        {
            // Re-scan from the current journal before constructing the request. This closes
            // the startup race where Calculate is clicked before the background initial scan ends.
            await LoadLatestContextAsync();
            StatusText.Text = startStatus;
            var options = new TradePlotOptions
            {
                System = SystemBox.Text.Trim(), Station = StationBox.Text.Trim(),
                StartingCapital = ParseLong(CapitalBox.Text), MaxHopDistanceLy = ParseDouble(HopDistanceBox.Text),
                CargoCapacity = _context.CargoCapacity, MaxHops = Math.Clamp((int)ParseLong(MaxHopsBox.Text), 1, 10),
                MaxArrivalDistanceLs = (int)Math.Clamp(ParseLong(ArrivalBox.Text), 0, int.MaxValue),
                MarketAgeHours = (int)Math.Clamp(ParseLong(MarketAgeBox.Text), 1, 24 * 365),
                RequiresLargePad = PadCombo.SelectedIndex == 1, AllowPlanetary = PlanetaryBox.IsChecked == true,
                AllowPlayerOwned = PlayerOwnedBox.IsChecked == true, AllowRestrictedAccess = RestrictedBox.IsChecked == true,
                AllowProhibited = ProhibitedBox.IsChecked == true, AvoidLoops = AvoidLoopsBox.IsChecked == true,
                AllowPermitSystems = PermitsBox.IsChecked == true
            };
            if (string.IsNullOrWhiteSpace(options.System)) throw new InvalidOperationException("Enter an origin system or wait for Elite journal location detection.");
            if (options.CargoCapacity <= 0) throw new InvalidOperationException("Cargo capacity is not available yet. Load into your ship so Elite writes a Loadout journal event.");
            if (options.MaxHopDistanceLy <= 0) throw new InvalidOperationException("Maximum hop distance must be greater than zero.");
            var progress = new Progress<string>(message => StatusText.Text = message);
            var plan = await _service.CalculateAsync(options, request.Token, progress);
            if (resetProfitTally) ResetRealizedProfit();
            var displayedPlan = preserveProgress && _plan is not null
                ? MergeRefreshedRoute(_plan, plan)
                : plan;
            _plan = displayedPlan;
            RefreshActiveLeg();
            HopsList.ItemsSource = displayedPlan.Hops;
            ProfitText.Text = $"{plan.TotalProfit:N0} Cr";
            var tons = plan.Hops.SelectMany(h => h.Commodities).Sum(c => c.Amount);
            AverageText.Text = $"{(tons == 0 ? 0 : plan.Hops.Sum(h => h.TotalProfit) / Math.Max(1, tons)):N0} Cr/t";
            JumpsText.Text = displayedPlan.Hops.Count.ToString(CultureInfo.InvariantCulture);
            var completedStops = displayedPlan.Hops.Count(hop => hop.IsCompleted);
            StatusText.Text = plan.Hops.Count == 0
                ? "Spansh returned no route. Adjust the filters and try again."
                : $"Route ready — {displayedPlan.Hops.Count} stops, {completedStops} completed. Buy at each source and sell at the destination.";
            completed = true;
        }
        catch (OperationCanceledException) { if (ReferenceEquals(_calculationCancellation, request)) StatusText.Text = "Route request cancelled."; }
        catch (Exception ex) { if (ReferenceEquals(_calculationCancellation, request)) StatusText.Text = $"Route calculation failed: {ex.Message}"; }
        finally
        {
            if (ReferenceEquals(_calculationCancellation, request))
            {
                _calculationCancellation = null;
                ScanProgress.Visibility = Visibility.Collapsed;
                ScanButton.Content = "Calculate Route";
            }
            request.Dispose();
        }
        return completed;
    }

    private async void UpdateMarket_Click(object sender, RoutedEventArgs e)
    {
        if (!_context.HasDockState || !_context.IsDocked || string.IsNullOrWhiteSpace(_context.Station))
        {
            StatusText.Text = "Market update blocked: Elite journal does not confirm that you are docked at a station.";
            UpdateMarketButton.IsEnabled = false;
            return;
        }
        await RefreshRouteForNewMarketAsync(force: true);
    }

    private async Task RefreshRouteForNewMarketAsync(bool force)
    {
        if (!_context.HasDockState || !_context.IsDocked || string.IsNullOrWhiteSpace(_context.Station)) return;
        var folder = _journalFolder;
        if (string.IsNullOrWhiteSpace(folder)) return;

        // Market.json is written when the in-game Commodity Market is opened. Give Elite a
        // moment to finish writing it after the journal Market event arrives.
        MarketSnapshotInfo? snapshot = null;
        for (var attempt = 0; attempt < (force ? 1 : 6); attempt++)
        {
            if (attempt > 0 || !force) await Task.Delay(300);
            snapshot = await Task.Run(() => ReadMarketSnapshot(folder, _context.System, _context.Station));
            if (snapshot?.MatchesCurrentStation == true) break;
        }

        if (snapshot is null || !snapshot.MatchesCurrentStation)
        {
            StatusText.Text = snapshot?.Status ?? "No Market.json found. Open Commodity Market in Elite while docked; recommendations refresh when its market snapshot is written.";
            return;
        }

        if (!force && snapshot.Signature == _lastMarketScanSignature) return;
        var priorRecommendations = RecommendationSignature(_plan);
        var refreshed = await CalculateRouteAsync(resetProfitTally: false, $"{snapshot.Status} Recalculating recommendations…", preserveProgress: true);
        if (!refreshed) return;
        _lastMarketScanSignature = snapshot.Signature;

        var changed = priorRecommendations is not null &&
                      !string.Equals(priorRecommendations, RecommendationSignature(_plan), StringComparison.OrdinalIgnoreCase);
        if (changed)
        {
            SystemSounds.Asterisk.Play();
            StatusText.Text = $"Buy list changed at {_context.Station}. Updated recommendations are shown below.";
        }
        else
        {
            StatusText.Text = $"Market rescanned at {_context.Station}. The buy list is unchanged.";
        }
    }

    private static string? RecommendationSignature(TradePlotPlan? plan)
    {
        var first = plan?.Hops.FirstOrDefault();
        if (first is null) return null;
        var commodities = string.Join("|", first.Commodities
            .OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .Select(item => $"{item.Name}:{item.Amount}:{item.BuyPrice}:{item.SellPrice}"));
        return commodities;
    }

    private void MarkLegArrived()
    {
        var arrived = _plan?.Hops.FirstOrDefault(hop =>
            !hop.IsCompleted &&
            hop.Destination.System.Equals(_context.System, StringComparison.OrdinalIgnoreCase) &&
            hop.Destination.Station.Equals(_context.Station, StringComparison.OrdinalIgnoreCase));
        if (arrived is not null) arrived.Progress = TradeLegProgress.Arrived;
        RefreshActiveLeg();
    }

    private void MarkActiveLegEnRoute()
    {
        var active = _plan?.Hops.FirstOrDefault(hop => !hop.IsCompleted);
        if (active?.Progress == TradeLegProgress.Purchased)
        {
            active.Progress = TradeLegProgress.EnRoute;
            StatusText.Text = $"En route to {active.Destination.Station} in {active.Destination.System}.";
        }
        RefreshActiveLeg();
    }

    private void ApplyMarketBuyProgress(IReadOnlyDictionary<string, string> fields)
    {
        if (_plan is null) return;
        var type = NormalizeCommodity(Read(fields, "Type", string.Empty));
        var count = (int)Math.Clamp(ParseLong(Read(fields, "Count", "0")), 0, int.MaxValue);
        var active = _plan.Hops.FirstOrDefault(hop => !hop.IsCompleted &&
            (hop.Progress is TradeLegProgress.NeedsPurchase or TradeLegProgress.Purchased) &&
            hop.Source.System.Equals(_context.System, StringComparison.OrdinalIgnoreCase) &&
            hop.Source.Station.Equals(_context.Station, StringComparison.OrdinalIgnoreCase));
        var commodity = active?.Commodities.FirstOrDefault(item => NormalizeCommodity(item.Name) == type);
        if (commodity is not null && count > 0)
        {
            commodity.PurchasedAmount += count;
            if (active!.Commodities.All(item => item.PurchasedAmount >= item.Amount))
            {
                active.Progress = TradeLegProgress.Purchased;
                StatusText.Text = $"Cargo for Stop {active.Step} purchased. Head to {active.Destination.Station} in {active.Destination.System}.";
            }
            else
            {
                StatusText.Text = $"Buying cargo for Stop {active.Step}: {commodity.ProgressText}.";
            }
        }
        RefreshActiveLeg();
    }

    private void ApplyMarketSellProgress(IReadOnlyDictionary<string, string> fields)
    {
        if (_plan is null) return;
        var type = NormalizeCommodity(Read(fields, "Type", string.Empty));
        var count = (int)Math.Clamp(ParseLong(Read(fields, "Count", "0")), 0, int.MaxValue);
        var arrived = _plan.Hops.FirstOrDefault(hop =>
            hop.Progress == TradeLegProgress.Arrived &&
            hop.Destination.System.Equals(_context.System, StringComparison.OrdinalIgnoreCase) &&
            hop.Destination.Station.Equals(_context.Station, StringComparison.OrdinalIgnoreCase));
        var commodity = arrived?.Commodities.FirstOrDefault(item => NormalizeCommodity(item.Name) == type);
        if (commodity is not null && count > 0)
        {
            commodity.SoldAmount += count;
            if (arrived!.Commodities.All(item => item.SoldAmount >= item.Amount))
            {
                arrived.Progress = TradeLegProgress.Complete;
                StatusText.Text = $"Stop {arrived.Step} complete. Continue to the next active buy stop.";
            }
            else
            {
                StatusText.Text = $"Selling cargo for Stop {arrived.Step}: {commodity.ProgressText}.";
            }
        }
        RefreshActiveLeg();
    }

    private void RefreshActiveLeg()
    {
        if (_plan is null) return;
        var active = _plan.Hops.FirstOrDefault(hop => !hop.IsCompleted);
        foreach (var hop in _plan.Hops) hop.IsActive = ReferenceEquals(hop, active);
    }

    private static string NormalizeCommodity(string value) =>
        new(value.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    private static TradePlotPlan MergeRefreshedRoute(TradePlotPlan current, TradePlotPlan refreshed)
    {
        var retainedCount = current.Hops.TakeWhile(hop => hop.Progress == TradeLegProgress.Complete).Count();
        if (retainedCount < current.Hops.Count && current.Hops[retainedCount].Progress == TradeLegProgress.Arrived) retainedCount++;
        var retained = current.Hops.Take(retainedCount).ToArray();
        var profitOffset = retained.LastOrDefault()?.CumulativeProfit ?? 0;
        var continuation = new List<TradePlotHop>(refreshed.Hops.Count);
        for (var i = 0; i < refreshed.Hops.Count; i++)
        {
            var hop = refreshed.Hops[i];
            var previous = current.Hops.FirstOrDefault(existing => SameLeg(existing, hop));
            var updated = new TradePlotHop
            {
                Step = retained.Length + i + 1,
                Source = hop.Source,
                Destination = hop.Destination,
                DistanceLy = hop.DistanceLy,
                Commodities = hop.Commodities,
                TotalProfit = hop.TotalProfit,
                CumulativeProfit = profitOffset + hop.CumulativeProfit,
                SystemCopied = previous?.SystemCopied ?? false,
                Progress = previous?.Progress ?? TradeLegProgress.NeedsPurchase
            };
            if (previous is not null)
            {
                foreach (var commodity in updated.Commodities)
                {
                    var oldCommodity = previous.Commodities.FirstOrDefault(item => NormalizeCommodity(item.Name) == NormalizeCommodity(commodity.Name));
                    if (oldCommodity is null) continue;
                    commodity.PurchasedAmount = oldCommodity.PurchasedAmount;
                    commodity.SoldAmount = oldCommodity.SoldAmount;
                }
            }
            continuation.Add(updated);
        }

        return new TradePlotPlan
        {
            JobId = refreshed.JobId,
            Hops = retained.Concat(continuation).ToArray(),
            RawJson = refreshed.RawJson
        };
    }

    private static bool SameLeg(TradePlotHop left, TradePlotHop right) =>
        left.Source.System.Equals(right.Source.System, StringComparison.OrdinalIgnoreCase) &&
        left.Source.Station.Equals(right.Source.Station, StringComparison.OrdinalIgnoreCase) &&
        left.Destination.System.Equals(right.Destination.System, StringComparison.OrdinalIgnoreCase) &&
        left.Destination.Station.Equals(right.Destination.Station, StringComparison.OrdinalIgnoreCase);

    private async Task RefreshMarketSnapshotAsync(bool reportStatus)
    {
        if (!_context.IsDocked || string.IsNullOrWhiteSpace(_context.Station)) return;
        var folder = _journalFolder;
        var sys = _context.System;
        var station = _context.Station;
        try
        {
            var snapshot = await Task.Run(() => ReadMarketSnapshot(folder, sys, station));
            if (reportStatus || snapshot is not null) StatusText.Text = snapshot?.Status ?? "No Market.json found. Open Commodity Market in Elite while docked; Elite writes the market snapshot locally.";
        }
        catch (Exception ex) { if (reportStatus) StatusText.Text = $"Could not read market snapshot: {ex.Message}"; }
    }

    private static MarketSnapshotInfo? ReadMarketSnapshot(string folder, string system, string station)
    {
        var path = Path.Combine(folder, "Market.json");
        if (!File.Exists(path)) return null;
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var root = doc.RootElement;
        var marketSystem = GetString(root, "StarSystem");
        var marketStation = GetString(root, "StationName");
        var marketId = GetString(root, "MarketID");
        var timestamp = GetString(root, "timestamp");
        if (!marketSystem.Equals(system, StringComparison.OrdinalIgnoreCase) || !marketStation.Equals(station, StringComparison.OrdinalIgnoreCase))
            return new MarketSnapshotInfo(false, string.Empty, $"Docked at {station}, but Market.json is for {marketStation} in {marketSystem}. Open Commodity Market in Elite to write a fresh local snapshot.");
        var count = root.TryGetProperty("Items", out var items) && items.ValueKind == JsonValueKind.Array ? items.GetArrayLength() : 0;
        var writeStamp = File.GetLastWriteTimeUtc(path).Ticks;
        var signature = $"{marketSystem}|{marketStation}|{marketId}|{timestamp}|{writeStamp}";
        var status = $"Market snapshot found for {station} ({count:N0} items){(string.IsNullOrWhiteSpace(timestamp) ? "" : $", journal timestamp {timestamp}")}.";
        return new MarketSnapshotInfo(true, signature, status);
    }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        CancelActiveCalculation(); _plan = null; HopsList.ItemsSource = null;
        ProfitText.Text = "0 Cr"; AverageText.Text = "0 Cr/t"; JumpsText.Text = "0"; StatusText.Text = "Route cleared.";
    }

    private async void DownloadJson_Click(object sender, RoutedEventArgs e)
    {
        if (_plan is null) { StatusText.Text = "Calculate a route before downloading JSON."; return; }
        var dialog = new Microsoft.Win32.SaveFileDialog { Filter = "JSON files (*.json)|*.json", FileName = "trade-route.json", Title = "Save Spansh trade route" };
        if (dialog.ShowDialog() != true) return;
        await File.WriteAllTextAsync(dialog.FileName, _plan.RawJson);
        StatusText.Text = $"Saved route data to {dialog.FileName}";
    }

    private void ExportXlsx_Click(object sender, RoutedEventArgs e)
    {
        if (_plan is null) { StatusText.Text = "Calculate a route before exporting XLSX."; return; }
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "Excel workbook (*.xlsx)|*.xlsx",
            DefaultExt = ".xlsx",
            AddExtension = true,
            FileName = "trade-route.xlsx",
            Title = "Export Trade Route"
        };
        if (dialog.ShowDialog() != true) return;

        try
        {
            var headers = new[]
            {
                "Hop", "Progress", "From System", "From Station", "To System", "To Station", "Distance LY",
                "Commodity", "Amount", "Buy Price", "Sell Price", "Profit per Ton", "Leg Profit", "Cumulative Profit", "Bought", "Sold"
            };
            var rows = new List<IReadOnlyList<object?>>();
            foreach (var hop in _plan.Hops)
            {
                if (hop.Commodities.Count == 0)
                {
                    rows.Add(new object?[]
                    {
                        hop.Step, hop.Progress.ToString(), hop.Source.System, hop.Source.Station,
                        hop.Destination.System, hop.Destination.Station, hop.DistanceLy,
                        string.Empty, null, null, null, null, hop.TotalProfit, hop.CumulativeProfit, null, null
                    });
                    continue;
                }

                foreach (var commodity in hop.Commodities)
                {
                    rows.Add(new object?[]
                    {
                        hop.Step, hop.Progress.ToString(), hop.Source.System, hop.Source.Station,
                        hop.Destination.System, hop.Destination.Station, hop.DistanceLy,
                        commodity.Name, commodity.Amount, commodity.BuyPrice, commodity.SellPrice,
                        commodity.ProfitPerTon, commodity.TotalProfit, hop.CumulativeProfit,
                        commodity.PurchasedAmount, commodity.SoldAmount
                    });
                }
            }

            XlsxExportService.Save(dialog.FileName, "Trade Route", headers, rows);
            StatusText.Text = $"Exported {rows.Count:N0} rows to {dialog.FileName}";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"XLSX export failed: {ex.Message}";
        }
    }

    private void CopyDestination_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { DataContext: TradePlotHop hop, Tag: string field }) return;
        var value = field switch
        {
            "SourceStation" => hop.Source.Station,
            "SourceSystem" => hop.Source.System,
            "Station" => hop.Destination.Station,
            _ => hop.Destination.System
        };
        if (string.IsNullOrWhiteSpace(value)) return;
        System.Windows.Clipboard.SetText(value);
        if (field == "SourceSystem") hop.SystemCopied = true;
        StatusText.Text = $"Copied {value} to clipboard.";
    }

    private void CopySystemNameContextMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem menuItem || menuItem.Parent is not ContextMenu { PlacementTarget: TextBlock textBlock } ||
            menuItem.Tag is not string side || textBlock.DataContext is not TradePlotHop hop)
        {
            return;
        }

        var system = side == "Source" ? hop.Source.System : hop.Destination.System;
        if (string.IsNullOrWhiteSpace(system)) return;
        System.Windows.Clipboard.SetText(system);
        StatusText.Text = $"Copied {system} to clipboard.";
    }

    private void CancelActiveCalculation()
    {
        try { _calculationCancellation?.Cancel(); }
        catch (ObjectDisposedException)
        {
            // A finished request can race with a UI cancel action; its own finally block
            // is responsible for disposing it, and a disposed source is already cancelled.
        }
    }

    private static string Read(IReadOnlyDictionary<string, string> data, string key, string fallback) => data.TryGetValue(key, out var value) ? value : fallback;
    private static long ParseLong(string? value) => long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : 0;
    private static double ParseDouble(string? value) => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? number : 0;
    private static long? ParseNullableLong(string? value) => long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : null;
    private static string GetString(JsonElement element, string key) => element.TryGetProperty(key, out var value) ? value.ToString() : string.Empty;
}
