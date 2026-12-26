using System.IO;
using System.Windows.Media.Imaging;

namespace EDPlotter.Services;

public sealed class ScreenshotConverter : IDisposable
{
    private FileSystemWatcher? _watcher;
    private readonly HashSet<string> _queued = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();
    private bool _disposed;

    public event EventHandler<string>? StatusChanged;

    public bool IsRunning => _watcher is not null;

    public void Start(string inputFolder, string outputFolder, string nameFormat, Func<string> currentSystemProvider)
    {
        Stop();

        if (!Directory.Exists(inputFolder))
        {
            StatusChanged?.Invoke(this, $"Screenshot input folder not found: {inputFolder}");
            return;
        }

        Directory.CreateDirectory(outputFolder);

        _watcher = new FileSystemWatcher(inputFolder, "*.bmp")
        {
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime,
            IncludeSubdirectories = false,
            EnableRaisingEvents = true
        };

        _watcher.Created += (_, e) => QueueConvert(e.FullPath, outputFolder, nameFormat, currentSystemProvider);
        _watcher.Changed += (_, e) => QueueConvert(e.FullPath, outputFolder, nameFormat, currentSystemProvider);
        _watcher.Renamed += (_, e) => QueueConvert(e.FullPath, outputFolder, nameFormat, currentSystemProvider);

        StatusChanged?.Invoke(this, "Screenshot converter running.");
    }

    public void Stop()
    {
        _watcher?.Dispose();
        _watcher = null;
    }

    public Task ConvertExistingAsync(string inputFolder, string outputFolder, string nameFormat, Func<string> currentSystemProvider)
    {
        if (!Directory.Exists(inputFolder))
        {
            StatusChanged?.Invoke(this, $"Screenshot input folder not found: {inputFolder}");
            return Task.CompletedTask;
        }

        Directory.CreateDirectory(outputFolder);
        return Task.Run(async () =>
        {
            foreach (var file in Directory.EnumerateFiles(inputFolder, "*.bmp"))
            {
                await ConvertAsync(file, outputFolder, nameFormat, currentSystemProvider).ConfigureAwait(false);
            }
        });
    }

    private void QueueConvert(string file, string outputFolder, string nameFormat, Func<string> currentSystemProvider)
    {
        lock (_gate)
        {
            if (!_queued.Add(file))
            {
                return;
            }
        }

        Task.Run(async () =>
        {
            try
            {
                await ConvertAsync(file, outputFolder, nameFormat, currentSystemProvider).ConfigureAwait(false);
            }
            finally
            {
                lock (_gate)
                {
                    _queued.Remove(file);
                }
            }
        });
    }

    private async Task ConvertAsync(string inputFile, string outputFolder, string nameFormat, Func<string> currentSystemProvider)
    {
        if (_disposed || !File.Exists(inputFile))
        {
            return;
        }

        if (!await WaitUntilReadyAsync(inputFile).ConfigureAwait(false))
        {
            StatusChanged?.Invoke(this, $"Skipped busy screenshot: {Path.GetFileName(inputFile)}");
            return;
        }

        try
        {
            var timestamp = File.GetCreationTime(inputFile);
            var system = currentSystemProvider();
            var outputName = BuildOutputName(nameFormat, timestamp, system);
            var outputPath = GetUniquePath(Path.Combine(outputFolder, outputName));

            var bitmap = BitmapFrame.Create(new Uri(inputFile), BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(bitmap);

            await using (var outputStream = new FileStream(outputPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                encoder.Save(outputStream);
            }

            File.Delete(inputFile);
            StatusChanged?.Invoke(this, $"Converted {Path.GetFileName(inputFile)} -> {Path.GetFileName(outputPath)}");
        }
        catch (Exception ex)
        {
            StatusChanged?.Invoke(this, $"Screenshot convert failed: {ex.Message}");
        }
    }

    private static async Task<bool> WaitUntilReadyAsync(string path)
    {
        for (var attempt = 0; attempt < 40; attempt++)
        {
            try
            {
                await using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                return stream.Length > 0;
            }
            catch (IOException)
            {
                await Task.Delay(250).ConfigureAwait(false);
            }
            catch (UnauthorizedAccessException)
            {
                await Task.Delay(250).ConfigureAwait(false);
            }
        }

        return false;
    }

    private static string BuildOutputName(string format, DateTime timestamp, string system)
    {
        var value = string.IsNullOrWhiteSpace(format) ? "%s %Y-%m-%d %H-%M-%S" : format;
        value = value
            .Replace("%s", string.IsNullOrWhiteSpace(system) ? "Unknown System" : system)
            .Replace("%Y", timestamp.ToString("yyyy"))
            .Replace("%y", timestamp.ToString("yy"))
            .Replace("%m", timestamp.ToString("MM"))
            .Replace("%d", timestamp.ToString("dd"))
            .Replace("%H", timestamp.ToString("HH"))
            .Replace("%M", timestamp.ToString("mm"))
            .Replace("%S", timestamp.ToString("ss"));

        foreach (var invalid in Path.GetInvalidFileNameChars())
        {
            value = value.Replace(invalid, '_');
        }

        return value.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? value : $"{value}.png";
    }

    private static string GetUniquePath(string path)
    {
        if (!File.Exists(path))
        {
            return path;
        }

        var directory = Path.GetDirectoryName(path) ?? string.Empty;
        var name = Path.GetFileNameWithoutExtension(path);
        var extension = Path.GetExtension(path);

        for (var i = 2; i < 10000; i++)
        {
            var candidate = Path.Combine(directory, $"{name} ({i}){extension}");
            if (!File.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new IOException("Could not find an unused screenshot filename.");
    }

    public void Dispose()
    {
        _disposed = true;
        Stop();
    }
}
