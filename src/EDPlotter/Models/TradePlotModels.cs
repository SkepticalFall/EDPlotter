using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace EDPlotter.Models;

public sealed class TradePlotOptions
{
    public string System { get; init; } = string.Empty;
    public string Station { get; init; } = string.Empty;
    public long StartingCapital { get; init; }
    public double MaxHopDistanceLy { get; init; }
    public int CargoCapacity { get; init; }
    public int MaxHops { get; init; }
    public int MaxArrivalDistanceLs { get; init; }
    public int MarketAgeHours { get; init; }
    public bool RequiresLargePad { get; init; }
    public bool AllowPlanetary { get; init; }
    public bool AllowPlayerOwned { get; init; }
    public bool AllowRestrictedAccess { get; init; }
    public bool AllowProhibited { get; init; }
    public bool AvoidLoops { get; init; }
    public bool AllowPermitSystems { get; init; }
}

public sealed class TradePlotMarket
{
    public string System { get; init; } = string.Empty;
    public string Station { get; init; } = string.Empty;
    public long? MarketId { get; init; }
    public double DistanceToArrivalLs { get; init; }
    public long? UpdatedAtUnix { get; init; }
}

public sealed class TradePlotCommodity : INotifyPropertyChanged
{
    private int _purchasedAmount;
    private int _soldAmount;

    public string Name { get; init; } = string.Empty;
    public int Amount { get; init; }
    public long BuyPrice { get; init; }
    public long SellPrice { get; init; }
    public long ProfitPerTon { get; init; }
    public long TotalProfit { get; init; }

    public int PurchasedAmount
    {
        get => _purchasedAmount;
        set
        {
            var normalized = Math.Clamp(value, 0, Math.Max(0, Amount));
            if (_purchasedAmount == normalized) return;
            _purchasedAmount = normalized;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ProgressText));
        }
    }

    public int SoldAmount
    {
        get => _soldAmount;
        set
        {
            var normalized = Math.Clamp(value, 0, Math.Max(0, Amount));
            if (_soldAmount == normalized) return;
            _soldAmount = normalized;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ProgressText));
        }
    }

    public string ProgressText => $"Bought {PurchasedAmount}/{Amount} · Sold {SoldAmount}/{Amount}";

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

public enum TradeLegProgress
{
    NeedsPurchase,
    Purchased,
    EnRoute,
    Arrived,
    Complete
}

public sealed class TradePlotHop : INotifyPropertyChanged
{
    private bool _systemCopied;
    private bool _isActive;
    private TradeLegProgress _progress;

    public int Step { get; init; }
    public TradePlotMarket Source { get; init; } = new();
    public TradePlotMarket Destination { get; init; } = new();
    public double DistanceLy { get; init; }
    public IReadOnlyList<TradePlotCommodity> Commodities { get; init; } = [];
    public long TotalProfit { get; init; }
    public long CumulativeProfit { get; init; }

    public bool SystemCopied
    {
        get => _systemCopied;
        set
        {
            if (_systemCopied == value) return;
            _systemCopied = value;
            OnPropertyChanged();
        }
    }

    public TradeLegProgress Progress
    {
        get => _progress;
        set
        {
            if (_progress == value) return;
            _progress = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ProgressLabel));
            OnPropertyChanged(nameof(IsCompleted));
        }
    }

    public bool IsCompleted => Progress == TradeLegProgress.Complete;

    public bool IsActive
    {
        get => _isActive;
        set
        {
            if (_isActive == value) return;
            _isActive = value;
            OnPropertyChanged();
        }
    }

    public string ProgressLabel => Progress switch
    {
        TradeLegProgress.Purchased => "PURCHASED · READY TO GO",
        TradeLegProgress.EnRoute => "EN ROUTE",
        TradeLegProgress.Arrived => "ARRIVED · SELL CARGO HERE",
        TradeLegProgress.Complete => "COMPLETE",
        _ => IsActive ? "ACTIVE · BUY HERE" : "UP NEXT · BUY HERE"
    };

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    public string UpdatedAtText => Destination.UpdatedAtUnix is { } stamp
        ? $"updated {DateTimeOffset.FromUnixTimeSeconds(stamp).ToLocalTime():g}"
        : "market age unknown";
}

public sealed class TradePlotPlan
{
    public string JobId { get; init; } = string.Empty;
    public IReadOnlyList<TradePlotHop> Hops { get; init; } = [];
    public string RawJson { get; init; } = string.Empty;
    public long TotalProfit => Hops.LastOrDefault()?.CumulativeProfit ?? 0;
}

public sealed class EliteTradeContext
{
    public string Commander { get; set; } = string.Empty;
    public string System { get; set; } = string.Empty;
    public string Station { get; set; } = string.Empty;
    public string StationType { get; set; } = string.Empty;
    public bool IsDocked { get; set; }
    public bool HasDockState { get; set; }
    public int CargoCapacity { get; set; }
    public long Credits { get; set; }
    public long? MarketId { get; set; }
}
