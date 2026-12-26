namespace EDPlotter.Models;

public sealed class CarrierState
{
    public long? CarrierId { get; set; }

    public string Callsign { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string CurrentSystem { get; set; } = string.Empty;

    public string DockingAccess { get; set; } = string.Empty;

    public bool? AllowNotorious { get; set; }

    public int? FuelLevel { get; set; }

    public int FuelCapacity { get; set; } = 1000;

    public double? JumpRangeCurrent { get; set; }

    public double? JumpRangeMaximum { get; set; }

    public long? CarrierBalance { get; set; }

    public long? ReserveBalance { get; set; }

    public long? AvailableBalance { get; set; }

    public int? TaxRate { get; set; }

    public int? TotalCapacity { get; set; }

    public int? FreeSpace { get; set; }

    public string NextDestination { get; set; } = string.Empty;

    public DateTime? NextDepartureUtc { get; set; }

    public DateTime? CooldownEndsUtc { get; set; }

    public string LastCarrierEvent { get; set; } = string.Empty;

    public DateTime? LastUpdatedUtc { get; set; }
}
