using System.IO;
using System.Text.Json;

namespace EDShared;

/// <summary>
/// Small, file-backed hand-off between EDSCAN and EDPlotter. The applications can
/// run independently, so a selected DSS mining body is deliberately represented as
/// portable data rather than an in-memory dependency.
/// </summary>
public sealed class SurfaceMiningTarget
{
    public long? SystemAddress { get; set; }

    public int? BodyId { get; set; }

    public string SystemName { get; set; } = string.Empty;

    public string BodyName { get; set; } = string.Empty;

    public string PlanetClass { get; set; } = string.Empty;

    public double? DistanceFromArrivalLs { get; set; }

    public int LocationCount { get; set; }

    public bool IsDssMapped { get; set; }

    public DateTime SelectedUtc { get; set; }

    public string Identity => $"{SystemAddress?.ToString() ?? SystemName}:{BodyId?.ToString() ?? BodyName}";
}

public sealed class SurfaceMiningSiteNote
{
    public string TargetIdentity { get; set; } = string.Empty;

    public string SiteLabel { get; set; } = string.Empty;

    public string Commodity { get; set; } = string.Empty;

    public string Coordinates { get; set; } = string.Empty;

    public string Detail { get; set; } = string.Empty;

    public DateTime RecordedUtc { get; set; }
}

public static class SurfaceMiningWorkspace
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private static readonly string Folder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "EDExploration");

    private static readonly string TargetPath = Path.Combine(Folder, "surface-mining-target.json");

    private static readonly string NotesPath = Path.Combine(Folder, "surface-mining-notes.json");

    public static void SaveTarget(SurfaceMiningTarget target) => Save(TargetPath, target);

    public static SurfaceMiningTarget? LoadTarget() => Load<SurfaceMiningTarget>(TargetPath);

    public static IReadOnlyList<SurfaceMiningSiteNote> LoadNotes(string targetIdentity)
    {
        var notes = Load<List<SurfaceMiningSiteNote>>(NotesPath) ?? [];
        return notes
            .Where(note => string.Equals(note.TargetIdentity, targetIdentity, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(note => note.RecordedUtc)
            .ToArray();
    }

    public static void SaveNote(SurfaceMiningSiteNote note)
    {
        var notes = Load<List<SurfaceMiningSiteNote>>(NotesPath) ?? [];
        notes.Add(note);
        Save(NotesPath, notes);
    }

    private static T? Load<T>(string path)
    {
        if (!File.Exists(path))
        {
            return default;
        }

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return JsonSerializer.Deserialize<T>(stream, JsonOptions);
        }
        catch (IOException)
        {
            return default;
        }
        catch (JsonException)
        {
            return default;
        }
    }

    private static void Save<T>(string path, T value)
    {
        Directory.CreateDirectory(Folder);
        var temporaryPath = path + ".tmp";
        File.WriteAllText(temporaryPath, JsonSerializer.Serialize(value, JsonOptions));
        File.Move(temporaryPath, path, overwrite: true);
    }
}
