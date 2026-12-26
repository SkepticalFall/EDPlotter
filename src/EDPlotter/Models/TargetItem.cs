using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace EDPlotter.Models;

public sealed class TargetItem : INotifyPropertyChanged
{
    private string _system = string.Empty;
    private string _note = string.Empty;
    private bool _completed;
    private bool _isNext;
    private bool _isCurrent;

    public int Number { get; set; }

    public string System
    {
        get => _system;
        set => SetField(ref _system, value);
    }

    public string Note
    {
        get => _note;
        set => SetField(ref _note, value);
    }

    public double? DistanceJumped { get; set; }

    public double? DistanceLeft { get; set; }

    public int? EstimatedJumps { get; set; }

    public double? FuelRemaining { get; set; }

    public double? FuelUsed { get; set; }

    public double? TritiumInMarket { get; set; }

    public double? RestockAmount { get; set; }

    public bool MustRestock { get; set; }

    public bool HasIcyRing { get; set; }

    public bool IsDesiredDestination { get; set; }

    public bool IsNeutron { get; set; }

    public bool Completed
    {
        get => _completed;
        set => SetField(ref _completed, value);
    }

    public bool IsNext
    {
        get => _isNext;
        set => SetField(ref _isNext, value);
    }

    public bool IsCurrent
    {
        get => _isCurrent;
        set => SetField(ref _isCurrent, value);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return;
        }

        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
