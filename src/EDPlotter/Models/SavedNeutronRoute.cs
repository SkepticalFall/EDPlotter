using System.Collections.ObjectModel;

namespace EDPlotter.Models;

public enum NeutronMode
{
    Standard,
    CaspianOvercharge
}

public sealed class SavedNeutronRoute
{
    public string Name { get; set; } = "Neutron Route";

    public string Source { get; set; } = string.Empty;

    public string Destination { get; set; } = string.Empty;

    public double Range { get; set; }

    public double Efficiency { get; set; }

    public NeutronMode Mode { get; set; }

    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;

    public ObservableCollection<TargetItem> Targets { get; set; } = [];
}
