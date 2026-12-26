using System.IO;
using System.Text.Json;

namespace EDPlotter.Services;

public sealed class JournalUpdate
{
    public string EventName { get; init; } = string.Empty;

    public DateTime? TimestampUtc { get; init; }

    public string? StarSystem { get; init; }

    public string? Commander { get; init; }

    public bool IsInitialSnapshot { get; init; }

    public bool IsCarrierEvent { get; init; }

    public bool IsMiningEvent { get; init; }

    public Dictionary<string, string> Properties { get; init; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class VisitedSystemsLoadedEventArgs : EventArgs
{
    public VisitedSystemsLoadedEventArgs(HashSet<string> systems)
    {
        Systems = systems;
    }

    public HashSet<string> Systems { get; }
}

public sealed class CarrierEventsLoadedEventArgs : EventArgs
{
    public CarrierEventsLoadedEventArgs(IReadOnlyList<JournalUpdate> events)
    {
        Events = events;
    }

    public IReadOnlyList<JournalUpdate> Events { get; }
}

public sealed class JournalWatcher : IDisposable
{
    private readonly object _gate = new();
    private FileSystemWatcher? _watcher;
    private System.Threading.Timer? _pollTimer;
    private string _folder = string.Empty;
    private string? _currentFile;
    private string _pendingText = string.Empty;
    private long _position;
    private int _readQueued;
    private bool _disposed;

    public event EventHandler<JournalUpdate>? JournalEvent;

    public event EventHandler<VisitedSystemsLoadedEventArgs>? VisitedSystemsLoaded;

    public event EventHandler<CarrierEventsLoadedEventArgs>? CarrierEventsLoaded;

    public event EventHandler<string>? StatusChanged;

    public void Start(string folder)
    {
        Stop();
        _folder = folder;

        if (!Directory.Exists(folder))
        {
            StatusChanged?.Invoke(this, $"Journal folder not found: {folder}");
            return;
        }

        _watcher = new FileSystemWatcher(folder, "Journal*.log")
        {
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.CreationTime | NotifyFilters.Size,
            IncludeSubdirectories = false,
            EnableRaisingEvents = true
        };

        _watcher.Changed += (_, _) => QueueRead();
        _watcher.Created += (_, _) => QueueRead();
        _watcher.Renamed += (_, _) => QueueRead();
        _pollTimer = new System.Threading.Timer(_ => QueueRead(), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));

        Task.Run(() => LoadVisitedSystems(folder));
        SwitchToLatestFile(initialSnapshot: true);
        StatusChanged?.Invoke(this, "Journal watcher running.");
    }

    public void Stop()
    {
        _watcher?.Dispose();
        _watcher = null;
        _pollTimer?.Dispose();
        _pollTimer = null;
        _currentFile = null;
        _pendingText = string.Empty;
        _position = 0;
    }

    private void QueueRead()
    {
        if (Interlocked.Exchange(ref _readQueued, 1) == 1)
        {
            return;
        }

        Task.Run(async () =>
        {
            await Task.Delay(250).ConfigureAwait(false);
            Interlocked.Exchange(ref _readQueued, 0);
            ReadAppendedLines();
        });
    }

    private void SwitchToLatestFile(bool initialSnapshot)
    {
        var latest = GetLatestJournalFile();
        if (latest is null)
        {
            StatusChanged?.Invoke(this, "No Elite Dangerous journal files found.");
            return;
        }

        lock (_gate)
        {
            _currentFile = latest;
            _position = initialSnapshot ? ReadInitialSnapshot(latest) : 0;
        }
    }

    private string? GetLatestJournalFile()
    {
        return Directory.EnumerateFiles(_folder, "Journal*.log")
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();
    }

    private long ReadInitialSnapshot(string path)
    {
        string? lastSystem = null;
        string? commander = null;
        JournalUpdate? lastMiningUpdate = null;

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            string? line;

            while ((line = reader.ReadLine()) is not null)
            {
                var update = ParseLine(line, isInitialSnapshot: true);
                if (update?.Commander is { Length: > 0 } parsedCommander)
                {
                    commander = parsedCommander;
                }

                if (update?.StarSystem is { Length: > 0 } parsedSystem)
                {
                    lastSystem = parsedSystem;
                }

                if (update?.IsMiningEvent == true)
                {
                    lastMiningUpdate = update;
                }

            }

            if (lastMiningUpdate is not null)
            {
                JournalEvent?.Invoke(this, lastMiningUpdate);
            }

            if (commander is not null || lastSystem is not null)
            {
                JournalEvent?.Invoke(this, new JournalUpdate
                {
                    EventName = "InitialSnapshot",
                    Commander = commander,
                    StarSystem = lastSystem,
                    IsInitialSnapshot = true
                });
            }

            return stream.Length;
        }
        catch (Exception ex)
        {
            StatusChanged?.Invoke(this, $"Could not read journal snapshot: {ex.Message}");
            return 0;
        }
    }

    private void ReadAppendedLines()
    {
        if (_disposed || string.IsNullOrWhiteSpace(_folder))
        {
            return;
        }

        var latest = GetLatestJournalFile();
        if (latest is null)
        {
            return;
        }

        lock (_gate)
        {
            if (!string.Equals(latest, _currentFile, StringComparison.OrdinalIgnoreCase))
            {
                _currentFile = latest;
                _pendingText = string.Empty;
                _position = 0;
                StatusChanged?.Invoke(this, $"Following journal: {Path.GetFileName(latest)}");
            }

            try
            {
                using var stream = new FileStream(latest, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (stream.Length < _position)
                {
                    _pendingText = string.Empty;
                    _position = 0;
                }

                stream.Seek(_position, SeekOrigin.Begin);
                using var reader = new StreamReader(stream);
                var appended = reader.ReadToEnd();
                _position = stream.Position;

                foreach (var update in ParseAppendedText(appended))
                {
                    JournalEvent?.Invoke(this, update);
                }
            }
            catch (IOException)
            {
                QueueRead();
            }
            catch (Exception ex)
            {
                StatusChanged?.Invoke(this, $"Journal read failed: {ex.Message}");
            }
        }
    }

    private IEnumerable<JournalUpdate> ParseAppendedText(string appended)
    {
        var text = _pendingText + appended;
        _pendingText = string.Empty;

        if (string.IsNullOrEmpty(text))
        {
            yield break;
        }

        text = text.Replace("\r\n", "\n").Replace('\r', '\n');
        var lines = text.Split('\n');
        var endsWithNewLine = text.EndsWith('\n');
        var completeLineCount = lines.Length - 1;

        for (var i = 0; i < completeLineCount; i++)
        {
            if (TryParseLine(lines[i], isInitialSnapshot: false, out var update) && update is not null)
            {
                yield return update;
            }
        }

        if (endsWithNewLine)
        {
            yield break;
        }

        var tail = lines[^1];
        if (string.IsNullOrWhiteSpace(tail))
        {
            yield break;
        }

        if (TryParseLine(tail, isInitialSnapshot: false, out var tailUpdate))
        {
            if (tailUpdate is not null)
            {
                yield return tailUpdate;
            }

            yield break;
        }

        _pendingText = tail;
    }

    private void LoadVisitedSystems(string folder)
    {
        var systems = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var carrierEvents = new List<JournalUpdate>();

        try
        {
            foreach (var path in Directory.EnumerateFiles(folder, "Journal*.log").OrderBy(File.GetCreationTimeUtc))
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                string? line;

                while ((line = reader.ReadLine()) is not null)
                {
                    var update = ParseLine(line, isInitialSnapshot: true);
                    if (update?.StarSystem is { Length: > 0 } system)
                    {
                        systems.Add(system);
                    }

                    if (update?.IsCarrierEvent == true)
                    {
                        carrierEvents.Add(update);
                    }
                }
            }

            VisitedSystemsLoaded?.Invoke(this, new VisitedSystemsLoadedEventArgs(systems));
            CarrierEventsLoaded?.Invoke(this, new CarrierEventsLoadedEventArgs(carrierEvents));
            StatusChanged?.Invoke(this, $"Loaded {systems.Count:N0} visited systems from journals.");
        }
        catch (Exception ex)
        {
            StatusChanged?.Invoke(this, $"Visited-system scan failed: {ex.Message}");
        }
    }

    private static JournalUpdate? ParseLine(string line, bool isInitialSnapshot)
    {
        return TryParseLine(line, isInitialSnapshot, out var update) ? update : null;
    }

    private static bool TryParseLine(string line, bool isInitialSnapshot, out JournalUpdate? update)
    {
        update = null;

        if (string.IsNullOrWhiteSpace(line))
        {
            return true;
        }

        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (!root.TryGetProperty("event", out var eventProperty))
            {
                return true;
            }

            var eventName = eventProperty.GetString() ?? string.Empty;
            var timestampUtc = TryGetTimestampUtc(root);
            string? commander = null;
            string? starSystem = null;
            var isCarrierEvent = eventName.StartsWith("Carrier", StringComparison.OrdinalIgnoreCase) ||
                                 eventName.Equals("CargoTransfer", StringComparison.OrdinalIgnoreCase);
            var isMiningEvent = eventName.Equals("Loadout", StringComparison.OrdinalIgnoreCase);
            var isTradeContextEvent = eventName is "Location" or "FSDJump" or "Docked" or "Undocked" or "Loadout" or "LoadGame" or "BankAccount" or "Market" or "MarketBuy" or "MarketSell";
            var properties = isCarrierEvent || isMiningEvent || isTradeContextEvent
                ? FlattenProperties(root)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            if ((eventName == "Commander" || eventName == "LoadGame") && root.TryGetProperty("Name", out var nameProperty))
            {
                commander = nameProperty.GetString();
            }

            if (eventName is "Location" or "FSDJump" or "CarrierJump" or "Docked" or "Undocked" &&
                root.TryGetProperty("StarSystem", out var systemProperty))
            {
                starSystem = systemProperty.GetString();
            }

            if (commander is null && starSystem is null && !isCarrierEvent && !isMiningEvent && !isTradeContextEvent)
            {
                return true;
            }

            update = new JournalUpdate
            {
                EventName = eventName,
                TimestampUtc = timestampUtc,
                Commander = commander,
                StarSystem = starSystem,
                IsInitialSnapshot = isInitialSnapshot,
                IsCarrierEvent = isCarrierEvent,
                IsMiningEvent = isMiningEvent,
                Properties = properties
            };

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static DateTime? TryGetTimestampUtc(JsonElement root)
    {
        if (!root.TryGetProperty("timestamp", out var timestampProperty))
        {
            return null;
        }

        var timestamp = timestampProperty.GetString();
        return DateTimeOffset.TryParse(timestamp, out var parsed)
            ? parsed.UtcDateTime
            : null;
    }

    private static Dictionary<string, string> FlattenProperties(JsonElement root)
    {
        var facts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var property in root.EnumerateObject())
        {
            FlattenProperty(facts, property.Name, property.Value);
        }

        return facts;
    }

    private static void FlattenProperty(Dictionary<string, string> facts, string key, JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in value.EnumerateObject())
                {
                    FlattenProperty(facts, $"{key}.{property.Name}", property.Value);
                }

                break;
            case JsonValueKind.Array:
                var index = 1;
                foreach (var item in value.EnumerateArray())
                {
                    FlattenProperty(facts, $"{key}[{index++}]", item);
                }

                break;
            default:
                facts[key] = FormatJsonValue(value);
                break;
        }
    }

    private static string FormatJsonValue(JsonElement value)
    {
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? string.Empty,
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.True => "True",
            JsonValueKind.False => "False",
            JsonValueKind.Null => string.Empty,
            _ => value.GetRawText()
        };
    }

    public void Dispose()
    {
        _disposed = true;
        Stop();
    }
}
