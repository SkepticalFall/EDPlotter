using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace EDPlotter.Models;

public sealed class CarrierJumpRecord : INotifyPropertyChanged
{
    private int _number;
    private string _fromSystem = string.Empty;
    private string _destinationSystem = string.Empty;
    private DateTime? _requestedUtc;
    private DateTime? _departureUtc;
    private DateTime? _arrivedUtc;
    private string _status = string.Empty;
    private int? _fuelLevel;
    private int? _fuelUsed;
    private string _note = string.Empty;

    public int Number
    {
        get => _number;
        set => SetField(ref _number, value);
    }

    public string FromSystem
    {
        get => _fromSystem;
        set => SetField(ref _fromSystem, value);
    }

    public string DestinationSystem
    {
        get => _destinationSystem;
        set => SetField(ref _destinationSystem, value);
    }

    public DateTime? RequestedUtc
    {
        get => _requestedUtc;
        set
        {
            if (SetField(ref _requestedUtc, value))
            {
                NotifyComputed();
            }
        }
    }

    public DateTime? DepartureUtc
    {
        get => _departureUtc;
        set
        {
            if (SetField(ref _departureUtc, value))
            {
                NotifyComputed();
            }
        }
    }

    public DateTime? ArrivedUtc
    {
        get => _arrivedUtc;
        set
        {
            if (SetField(ref _arrivedUtc, value))
            {
                NotifyComputed();
            }
        }
    }

    public string Status
    {
        get => _status;
        set => SetField(ref _status, value);
    }

    public int? FuelLevel
    {
        get => _fuelLevel;
        set => SetField(ref _fuelLevel, value);
    }

    public int? FuelUsed
    {
        get => _fuelUsed;
        set => SetField(ref _fuelUsed, value);
    }

    public string Note
    {
        get => _note;
        set => SetField(ref _note, value);
    }

    public string RequestedLocal => FormatLocal(RequestedUtc);

    public string DepartureLocal => FormatLocal(DepartureUtc);

    public string ArrivedLocal => FormatLocal(ArrivedUtc);

    public string Duration => BuildDuration();

    public event PropertyChangedEventHandler? PropertyChanged;

    private string BuildDuration()
    {
        if (ArrivedUtc is null)
        {
            return string.Empty;
        }

        var start = DepartureUtc ?? RequestedUtc;
        if (start is null)
        {
            return string.Empty;
        }

        var duration = ArrivedUtc.Value - start.Value;
        return duration.TotalSeconds < 0 ? string.Empty : FormatDuration(duration);
    }

    private static string FormatLocal(DateTime? utc)
    {
        return utc is null ? string.Empty : utc.Value.ToLocalTime().ToString("MM-dd HH:mm");
    }

    private static string FormatDuration(TimeSpan duration)
    {
        return duration.TotalHours >= 1
            ? $"{(int)duration.TotalHours}h {duration.Minutes:D2}m"
            : $"{duration.Minutes}m {duration.Seconds:D2}s";
    }

    private void NotifyComputed()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RequestedLocal)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DepartureLocal)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ArrivedLocal)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Duration)));
    }

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        return true;
    }
}
