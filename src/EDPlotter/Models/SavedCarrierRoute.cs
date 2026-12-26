using System.Collections.ObjectModel;

namespace EDPlotter.Models;

public sealed class SavedCarrierRoute
{
    public string Name { get; set; } = "Fleet Carrier Course";

    public string Source { get; set; } = string.Empty;

    public string Destination { get; set; } = string.Empty;

    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;

    public ObservableCollection<TargetItem> Targets { get; set; } = [];
}
