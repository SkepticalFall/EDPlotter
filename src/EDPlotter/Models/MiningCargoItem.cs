namespace EDPlotter.Models;

/// <summary>
/// One cargo type reported by Elite Dangerous' Cargo.json manifest.
/// </summary>
public sealed record MiningCargoItem(
    string Commodity,
    int Count,
    bool IsLimpet,
    bool IsStolen)
{
    public string Category => IsLimpet ? "Limpet" : "Cargo";

    public string Legality => IsStolen ? "Stolen" : "Clean";
}
