using System.Collections.ObjectModel;

namespace EDPlotter.Models;

public sealed class WorkspaceState
{
    public SavedSurvey? CurrentSurvey { get; set; }

    public SavedNeutronRoute? CurrentNeutronRoute { get; set; }

    public SavedCarrierRoute? CurrentCarrierRoute { get; set; }

    public CarrierState Carrier { get; set; } = new();

    public ObservableCollection<CarrierFactItem> CarrierFacts { get; set; } = [];

    public ObservableCollection<CarrierJumpRecord> CarrierJumpHistory { get; set; } = [];

    public ObservableCollection<CarrierManifestItem> CarrierManifest { get; set; } = [];

    public int BoxelIndex { get; set; } = -1;

    public int NeutronIndex { get; set; } = -1;

    public int CarrierIndex { get; set; } = -1;

    public long? SelectedCarrierId { get; set; }

    public string SelectedCarrierType { get; set; } = "FleetCarrier";

    public string ActiveRouteKind { get; set; } = "None";
}
