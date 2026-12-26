using System.IO;
using System.Text.Json;
using EDPlotter.Models;

namespace EDPlotter.Services;

public enum HoldFillLevel
{
    Unknown,
    Green,
    Yellow,
    Red
}

public sealed record MiningCargoSnapshot(
    int CargoCount,
    int LimpetCount,
    IReadOnlyList<MiningCargoItem> Inventory,
    DateTime LastWriteUtc);

public static class MiningTelemetry
{
    public static MiningCargoSnapshot? ReadCargoSnapshot(string journalFolder)
    {
        var path = Path.Combine(journalFolder, "Cargo.json");
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var document = JsonDocument.Parse(stream);
            var root = document.RootElement;
            var cargoCount = TryGetInt(root, "Count") ?? 0;
            var limpetCount = 0;
            var manifest = new List<MiningCargoItem>();

            if (TryGetProperty(root, "Inventory", out var inventory) &&
                inventory.ValueKind == JsonValueKind.Array)
            {
                var countedInventory = 0;
                foreach (var item in inventory.EnumerateArray())
                {
                    var count = Math.Max(0, TryGetInt(item, "Count") ?? 0);
                    countedInventory += count;

                    var name = TryGetString(item, "Name");
                    var localizedName = TryGetString(item, "Name_Localised") ??
                                        TryGetString(item, "Name_Localized");
                    var isLimpet = IsLimpet(name) || IsLimpet(localizedName);
                    if (isLimpet)
                    {
                        limpetCount += count;
                    }

                    if (count > 0)
                    {
                        manifest.Add(new MiningCargoItem(
                            localizedName ?? name ?? "Unknown cargo",
                            count,
                            isLimpet,
                            (TryGetInt(item, "Stolen") ?? 0) > 0));
                    }
                }

                if (cargoCount == 0 && countedInventory > 0)
                {
                    cargoCount = countedInventory;
                }
            }

            return new MiningCargoSnapshot(
                Math.Max(0, cargoCount),
                Math.Max(0, limpetCount),
                manifest
                    .GroupBy(item => new { item.Commodity, item.IsLimpet, item.IsStolen })
                    .Select(group => new MiningCargoItem(
                        group.Key.Commodity,
                        group.Sum(item => item.Count),
                        group.Key.IsLimpet,
                        group.Key.IsStolen))
                    .OrderBy(item => item.IsLimpet)
                    .ThenByDescending(item => item.Count)
                    .ThenBy(item => item.Commodity, StringComparer.CurrentCultureIgnoreCase)
                    .ToArray(),
                File.GetLastWriteTimeUtc(path));
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static HoldFillLevel ClassifyHold(int cargoCount, int cargoCapacity)
    {
        if (cargoCapacity <= 0)
        {
            return HoldFillLevel.Unknown;
        }

        var fraction = Math.Clamp(cargoCount / (double)cargoCapacity, 0, 1);
        if (fraction < 0.5)
        {
            return HoldFillLevel.Green;
        }

        return fraction < 0.8
            ? HoldFillLevel.Yellow
            : HoldFillLevel.Red;
    }

    private static bool IsLimpet(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        return value.Equals("drones", StringComparison.OrdinalIgnoreCase) ||
               value.Contains("limpet", StringComparison.OrdinalIgnoreCase);
    }

    private static int? TryGetInt(JsonElement element, string propertyName)
    {
        if (!TryGetProperty(element, propertyName, out var property))
        {
            return null;
        }

        if (property.ValueKind == JsonValueKind.Number && property.TryGetInt32(out var number))
        {
            return number;
        }

        return property.ValueKind == JsonValueKind.String && int.TryParse(property.GetString(), out number)
            ? number
            : null;
    }

    private static string? TryGetString(JsonElement element, string propertyName) =>
        TryGetProperty(element, propertyName, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;

    private static bool TryGetProperty(JsonElement element, string propertyName, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (property.Name.Equals(propertyName, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }
}
