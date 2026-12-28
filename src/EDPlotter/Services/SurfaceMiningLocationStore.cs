using System.IO;
using System.Text.Json;
using EDPlotter.Models;

namespace EDPlotter.Services;

public static class SurfaceMiningLocationStore
{
    private static readonly string LocationsPath =
        Path.Combine(StorageService.AppFolder, "surface-mining-locations.json");

    public static IReadOnlyList<SurfaceMiningSavedLocation> Load()
    {
        try
        {
            return StorageService.LoadJson<List<SurfaceMiningSavedLocation>>(LocationsPath) ?? [];
        }
        catch (IOException)
        {
            return [];
        }
        catch (JsonException)
        {
            return [];
        }
        catch (UnauthorizedAccessException)
        {
            return [];
        }
    }

    public static void Save(IEnumerable<SurfaceMiningSavedLocation> locations) =>
        StorageService.SaveJson(LocationsPath, locations.ToList());
}
