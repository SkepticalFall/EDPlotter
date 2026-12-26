using System.IO;
using System.Text.Json;
using EDPlotter.Models;

namespace EDPlotter.Services;

public static class StorageService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public static string AppFolder { get; } = ResolveAppFolder();

    public static string SettingsPath => Path.Combine(AppFolder, "settings.json");

    public static string WorkspacePath => Path.Combine(AppFolder, "workspace.json");

    public static string DataFolder => Path.Combine(AppFolder, "Data");

    private static string ResolveAppFolder()
    {
        var portableMarker = Path.Combine(AppContext.BaseDirectory, "portable.mode");
        return File.Exists(portableMarker)
            ? Path.Combine(AppContext.BaseDirectory, "UserData")
            : GetAppFolder();
    }

    private static string GetAppFolder()
    {
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var newFolder = Path.Combine(roaming, "EDPlotter");
        var previousFolder = Path.Combine(roaming, "EDTP");
        if (!Directory.Exists(newFolder) && Directory.Exists(previousFolder))
        {
            Directory.Move(previousFolder, newFolder);
        }

        return newFolder;
    }

    public static AppSettings LoadSettings()
    {
        Directory.CreateDirectory(AppFolder);
        Directory.CreateDirectory(DataFolder);

        if (!File.Exists(SettingsPath))
        {
            return new AppSettings();
        }

        try
        {
            var settings = LoadJson<AppSettings>(SettingsPath) ?? new AppSettings();
            settings.ConvertScreenshots = true;
            return settings;
        }
        catch
        {
            return new AppSettings();
        }
    }

    public static void SaveSettings(AppSettings settings)
    {
        Directory.CreateDirectory(AppFolder);
        settings.ConvertScreenshots = true;
        SaveJson(SettingsPath, settings);
    }

    public static WorkspaceState LoadWorkspace()
    {
        Directory.CreateDirectory(AppFolder);
        Directory.CreateDirectory(DataFolder);

        if (!File.Exists(WorkspacePath))
        {
            return new WorkspaceState();
        }

        try
        {
            return LoadJson<WorkspaceState>(WorkspacePath) ?? new WorkspaceState();
        }
        catch
        {
            return new WorkspaceState();
        }
    }

    public static void SaveWorkspace(WorkspaceState state)
    {
        Directory.CreateDirectory(AppFolder);
        SaveJson(WorkspacePath, state);
    }

    public static T? LoadJson<T>(string path)
    {
        using var stream = File.OpenRead(path);
        return JsonSerializer.Deserialize<T>(stream, JsonOptions);
    }

    public static void SaveJson<T>(string path, T value)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        using var stream = File.Create(path);
        JsonSerializer.Serialize(stream, value, JsonOptions);
    }
}
