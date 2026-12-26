using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace EDPlotter.Models;

public sealed class CarrierManifestItem : INotifyPropertyChanged
{
    private string _commodity = string.Empty;
    private int _aboard;
    private int _forSale;
    private int _buying;
    private long? _salePrice;
    private long? _buyPrice;

    public string Key { get; set; } = string.Empty;

    public string Commodity
    {
        get => _commodity;
        set => SetField(ref _commodity, value);
    }

    public int Aboard
    {
        get => _aboard;
        set => SetField(ref _aboard, Math.Max(0, value));
    }

    public int ForSale
    {
        get => _forSale;
        set => SetField(ref _forSale, Math.Max(0, value));
    }

    public long? SalePrice
    {
        get => _salePrice;
        set => SetField(ref _salePrice, value);
    }

    public int Buying
    {
        get => _buying;
        set => SetField(ref _buying, Math.Max(0, value));
    }

    public long? BuyPrice
    {
        get => _buyPrice;
        set => SetField(ref _buyPrice, value);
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
