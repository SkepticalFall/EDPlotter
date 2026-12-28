namespace EDPlotter.Models;

public sealed class SurfaceMiningSavedLocation
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public string Name { get; set; } = string.Empty;

    public string SystemName { get; set; } = string.Empty;

    public string BodyName { get; set; } = string.Empty;

    public double Latitude { get; set; }

    public double Longitude { get; set; }

    public DateTime SavedUtc { get; set; }
}
