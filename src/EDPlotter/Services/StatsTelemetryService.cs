using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using EDPlotter.Services;

namespace EDSTATS;

public sealed record RouteVisualStep(
    string StarSystem,
    string StarClass,
    double? DistanceFromPreviousLy,
    bool Scoopable,
    bool IsCurrent);

public sealed record StatsSnapshot(
    string Commander,
    string GameMode,
    string GameGroup,
    string Ship,
    string FlightState,
    string CurrentBody,
    double? CurrentSurfaceTemperatureKelvin,
    string CurrentStation,
    string CurrentSystem,
    string NextSystem,
    string RouteDestination,
    int RouteRemaining,
    string NextStarClass,
    double? NextDistanceLy,
    double? EstimatedFuelTonnes,
    string NextScoopableSystem,
    int? JumpsToScoopable,
    bool NextStarScoopable,
    IReadOnlyList<RouteVisualStep> RouteSteps,
    bool? FuelSufficient,
    bool LowFuel,
    double? FuelMain,
    double? FuelCapacity,
    double? HullHealth,
    bool HullHealthIsEstimate,
    bool ShieldsUp,
    bool HardpointsDeployed,
    bool LandingGearDown,
    int CargoCount,
    int CargoCapacity,
    double? MaxJumpRange,
    long? Rebuy,
    double? Latitude,
    double? Longitude,
    double? Gravity,
    DateTime? SessionStartedUtc,
    int SessionJumps,
    double SessionDistanceLy,
    int SessionSystems,
    int SessionBodiesScanned,
    int SessionBodiesMapped,
    int SessionOrganicSamples,
    long? SessionNetCredits,
    string OperationalAlert,
    string AlertSeverity,
    long? Credits,
    long? CarrierBalance,
    string CarrierName,
    string CarrierCallsign,
    string CarrierLocation,
    string CarrierNextDestination,
    DateTime? CarrierNextDepartureUtc,
    int? CarrierFuelLevel,
    double? CarrierJumpRange,
    string CarrierCourseTarget,
    int CarrierCourseRemaining,
    DateTime? CarrierMovementUtc,
    string SquadronCarrierName,
    string SquadronCarrierCallsign,
    string SquadronCarrierLocation,
    string SquadronCarrierNextDestination,
    DateTime? SquadronCarrierNextDepartureUtc,
    int? SquadronCarrierFuelLevel,
    double? SquadronCarrierJumpRange,
    DateTime? SquadronCarrierUpdatedUtc,
    string SquadronCarrierLastEvent,
    long CartographicRewards,
    long ExobiologyRewards,
    int CartographicDiscoveries,
    int ExobiologyDiscoveries,
    int ExobiologyCodexEntries,
    int ExobiologyCodexTotal,
    double ExobiologyCodexPercent,
    string ServerStatus,
    bool ServerOnline,
    DateTime? LastJournalUtc,
    DateTime? CarrierUpdatedUtc,
    string StatusMessage);

public sealed class StatsTelemetryService : IDisposable
{
    private const int MaximumHistoryFiles = 250;
    private const long MinimumBiologyCodexEntryId = 1400102;
    private const double LowFuelFractionThreshold = 0.125;
    private const double ExplorationValueQ = 0.56591828;
    private const double DetailedScanMultiplier = 3.3333333333;
    private const double FirstMappedMultiplier = 8.0956;
    private const double FirstDiscoveredFirstMappedMultiplier = 3.699622554;
    private const double EfficiencyMultiplier = 1.25;
    private const double FirstDiscoveryMultiplier = 2.6;
    private const double OdysseyMappingMultiplier = 1.3;

    private readonly object _gate = new();
    private readonly HttpClient _httpClient = new() { Timeout = TimeSpan.FromSeconds(8) };
    private readonly Dictionary<string, BodyReward> _bodyRewards = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, OrganicReward> _organicRewards = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> _organicValues = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _organicCodexSpecies = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, double> _surfaceTemperatures = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<long> _srvSurveyCodexEntries = [];
    private readonly string? _srvSurveyDataFolderOverride;
    private readonly Dictionary<string, bool> _bodyWasFootfalled = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<long, string> _carrierLocations = new();
    private readonly HashSet<string> _sessionSystems = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _sessionScannedBodies = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _sessionMappedBodies = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _sessionOrganicSamples = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(double Distance, double FuelUsed)> _recentFuelSamples = [];
    private FileSystemWatcher? _watcher;
    private System.Threading.Timer? _serverTimer;
    private string _folder = string.Empty;
    private string? _currentFile;
    private long _position;
    private int _readQueued;
    private bool _disposed;
    private bool _eventInCurrentSession;
    private bool _eventInExobiologyEarningsPeriod = true;
    private DateTime? _exobiologyEarningsResetUtc;

    private string _commander = "Unknown commander";
    private string _gameMode = "Unknown";
    private string _gameGroup = string.Empty;
    private string _ship = "Unknown vessel";
    private string _flightState = "Unknown";
    private string _currentBody = string.Empty;
    private double? _currentSurfaceTemperatureKelvin;
    private long? _currentSystemAddress;
    private string _currentStation = string.Empty;
    private string _currentSystem = "Unknown system";
    private string _nextSystem = "Route not plotted";
    private string _routeDestination = "None";
    private int _routeRemaining;
    private string _nextStarClass = "-";
    private double? _nextDistanceLy;
    private double? _estimatedFuelTonnes;
    private string _nextScoopableSystem = "None on route";
    private int? _jumpsToScoopable;
    private bool _nextStarScoopable;
    private IReadOnlyList<RouteVisualStep> _routeSteps = [];
    private (double X, double Y, double Z)? _currentPosition;
    private double? _fuelPerLy;
    private double? _fuelMain;
    private double? _fuelCapacity;
    private double? _hullHealth;
    private DateTime? _hullUpdatedUtc;
    private bool _hullHealthIsEstimate;
    private long? _shipId;
    private bool _shieldsUp;
    private bool _hardpointsDeployed;
    private bool _landingGearDown;
    private bool _lowFuel;
    private bool _inMainShip = true;
    private int _cargoCount;
    private int _cargoCapacity;
    private double? _maxJumpRange;
    private long? _rebuy;
    private double? _latitude;
    private double? _longitude;
    private double? _gravity;
    private DateTime? _sessionStartedUtc;
    private int _sessionJumps;
    private double _sessionDistanceLy;
    private long? _sessionStartCredits;
    private long? _credits;
    private long? _carrierBalance;
    private long? _ownCarrierId;
    private string _carrierName = "Carrier not identified";
    private string _carrierCallsign = string.Empty;
    private string _carrierLocation = "Unknown";
    private string _carrierNextDestination = string.Empty;
    private DateTime? _carrierNextDepartureUtc;
    private int? _carrierFuelLevel;
    private double? _carrierJumpRange;
    private string _carrierCourseTarget = "None";
    private int _carrierCourseRemaining;
    private DateTime? _carrierMovementUtc;
    private DateTime? _carrierScheduleUpdatedUtc;
    private long? _squadronCarrierId;
    private string _squadronCarrierName = "Squadron carrier not identified";
    private string _squadronCarrierCallsign = string.Empty;
    private string _squadronCarrierLocation = "Unknown";
    private string _squadronCarrierNextDestination = string.Empty;
    private DateTime? _squadronCarrierNextDepartureUtc;
    private int? _squadronCarrierFuelLevel;
    private double? _squadronCarrierJumpRange;
    private DateTime? _squadronCarrierUpdatedUtc;
    private DateTime? _squadronCarrierMovementUtc;
    private DateTime? _squadronCarrierScheduleUpdatedUtc;
    private string _squadronCarrierLastEvent = "Awaiting squadron carrier telemetry";
    private string _serverStatus = "Checking";
    private bool _serverOnline;
    private DateTime? _lastJournalUtc;
    private DateTime? _carrierUpdatedUtc;
    private int _srvSurveyCodexTotal;
    private bool _hasSrvSurveyCodexBaseline;
    private string _statusMessage = "Initializing telemetry…";

    private static readonly HashSet<long> GreenGasGiantCodexEntryIds =
    [
        1200102,
        1200302,
        1200402,
        1200502,
        1200602,
        1200702,
        1200802,
        1200902
    ];

    public event EventHandler<StatsSnapshot>? StateUpdated;

    public StatsTelemetryService(string? srvSurveyDataFolder = null)
    {
        _srvSurveyDataFolderOverride = srvSurveyDataFolder;
    }

    public void Start(string folder)
    {
        Stop();
        _folder = folder;
        lock (_gate)
        {
            _sessionStartedUtc = DateTime.UtcNow;
            _sessionJumps = 0;
            _sessionDistanceLy = 0;
            _sessionStartCredits = null;
            _sessionSystems.Clear();
            _sessionScannedBodies.Clear();
            _sessionMappedBodies.Clear();
            _sessionOrganicSamples.Clear();
        }
        LoadOrganicCatalog();
        LoadSrvSurveyCodexBaseline();

        if (!Directory.Exists(folder))
        {
            _statusMessage = $"Journal folder not found: {folder}";
            Publish();
            return;
        }

        _watcher = new FileSystemWatcher(folder)
        {
            Filter = "*.*",
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.CreationTime | NotifyFilters.Size,
            IncludeSubdirectories = false,
            EnableRaisingEvents = true
        };
        _watcher.Changed += WatcherChanged;
        _watcher.Created += WatcherChanged;
        _watcher.Renamed += WatcherChanged;

        _serverTimer = new System.Threading.Timer(
            async _ => await RefreshServerStatusAsync().ConfigureAwait(false),
            null,
            TimeSpan.Zero,
            TimeSpan.FromMinutes(1));

        _ = Task.Run(RefreshFromDisk);
    }

    public async Task RefreshAsync()
    {
        await Task.Run(RefreshFromDisk).ConfigureAwait(false);
        await RefreshServerStatusAsync().ConfigureAwait(false);
    }

    public void ResetSession()
    {
        lock (_gate)
        {
            _sessionStartedUtc = DateTime.UtcNow;
            _sessionJumps = 0;
            _sessionDistanceLy = 0;
            _sessionStartCredits = _credits;
            _sessionSystems.Clear();
            _sessionScannedBodies.Clear();
            _sessionMappedBodies.Clear();
            _sessionOrganicSamples.Clear();
            _eventInCurrentSession = false;
            _statusMessage = "Session statistics reset";
        }

        Publish();
    }

    public void SetExobiologyEarningsResetUtc(DateTime? resetUtc)
    {
        lock (_gate)
        {
            _exobiologyEarningsResetUtc = resetUtc;
        }
    }

    public void ResetExobiologyEarnings(DateTime resetUtc)
    {
        lock (_gate)
        {
            _exobiologyEarningsResetUtc = resetUtc;
            _organicRewards.Clear();
        }

        Publish();
    }

    public void Stop()
    {
        _watcher?.Dispose();
        _watcher = null;
        _serverTimer?.Dispose();
        _serverTimer = null;
        _currentFile = null;
        _position = 0;
    }

    private void WatcherChanged(object sender, FileSystemEventArgs e)
    {
        var name = Path.GetFileName(e.FullPath);
        if (name.StartsWith("Journal", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("NavRoute.json", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("Status.json", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("Cargo.json", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("EDOPS-Hull.json", StringComparison.OrdinalIgnoreCase))
        {
            QueueRead();
        }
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
            lock (_gate)
            {
                ReadAppendedJournal();
                ReadStatus();
                ReadCargo();
                ReadExternalHull();
                ReadRoute();
                ReadCarrierCourse();
            }
            Publish();
        });
    }

    private void RefreshFromDisk()
    {
        if (_disposed || !Directory.Exists(_folder))
        {
            return;
        }

        lock (_gate)
        {
            var sessionStartedUtc = _sessionStartedUtc ?? DateTime.UtcNow;
            var sessionStartCredits = _sessionStartCredits;
            ResetTrackedState();
            LoadSrvSurveyCodexBaseline();
            _sessionStartedUtc = sessionStartedUtc;
            _sessionStartCredits = sessionStartCredits;
            var files = SelectHistoryFiles();
            foreach (var path in files.OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
            {
                ReadWholeJournal(path);
            }

            ReadCarrierIdentityHistory();

            var latest = files.OrderByDescending(Path.GetFileName, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
            if (latest is not null)
            {
                _currentFile = latest;
                _position = new FileInfo(latest).Length;
            }

            ReadStatus();
            ReadCargo();
            ReadExternalHull();
            ReadRoute();
            ReadCarrierCourse();
            _sessionStartCredits ??= _credits;
            _statusMessage = files.Count == 0
                ? "No Elite Dangerous journal files found."
                : $"Live journal link established · {files.Count:N0} recent file(s) indexed";
        }

        Publish();
    }

    private void ReadCarrierIdentityHistory()
    {
        var needFleet = _ownCarrierId is null ||
                        string.IsNullOrWhiteSpace(_carrierName) ||
                        _carrierName.Contains("not identified", StringComparison.OrdinalIgnoreCase);
        var needSquadron = _squadronCarrierId is null ||
                           string.IsNullOrWhiteSpace(_squadronCarrierName) ||
                           _squadronCarrierName.Contains("not identified", StringComparison.OrdinalIgnoreCase);
        if (!needFleet && !needSquadron)
        {
            return;
        }

        foreach (var path in Directory.EnumerateFiles(_folder, "Journal*.log")
                     .OrderByDescending(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                foreach (var line in File.ReadLines(path))
                {
                    if (!line.Contains("CarrierStats", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    using var document = JsonDocument.Parse(line);
                    var root = document.RootElement;
                    var squadron = IsSquadronCarrier(root);
                    if (squadron && needSquadron)
                    {
                        _squadronCarrierId = GetLong(root, "CarrierID") ?? _squadronCarrierId;
                        _squadronCarrierName = GetString(root, "Name") ?? _squadronCarrierName;
                        _squadronCarrierCallsign = GetString(root, "Callsign") ?? _squadronCarrierCallsign;
                        _squadronCarrierFuelLevel = GetInt(root, "FuelLevel") ?? _squadronCarrierFuelLevel;
                        _squadronCarrierJumpRange = GetDouble(root, "JumpRangeCurr") ?? _squadronCarrierJumpRange;
                        needSquadron = false;
                    }
                    else if (!squadron && needFleet)
                    {
                        _ownCarrierId = GetLong(root, "CarrierID") ?? _ownCarrierId;
                        _carrierName = GetString(root, "Name") ?? _carrierName;
                        _carrierCallsign = GetString(root, "Callsign") ?? _carrierCallsign;
                        _carrierFuelLevel = GetInt(root, "FuelLevel") ?? _carrierFuelLevel;
                        _carrierJumpRange = GetDouble(root, "JumpRangeCurr") ?? _carrierJumpRange;
                        needFleet = false;
                    }
                }
            }
            catch (IOException)
            {
            }
            catch (JsonException)
            {
            }

            if (!needFleet && !needSquadron)
            {
                break;
            }
        }
    }

    private List<string> SelectHistoryFiles()
    {
        var selected = new List<string>();
        var foundCartographicSale = false;
        var foundOrganicSale = false;
        var foundCarrierStats = false;

        foreach (var path in Directory.EnumerateFiles(_folder, "Journal*.log")
                     .OrderByDescending(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                     .Take(MaximumHistoryFiles))
        {
            selected.Add(path);
            try
            {
                foreach (var line in File.ReadLines(path))
                {
                    foundCartographicSale |= line.Contains("SellExplorationData", StringComparison.Ordinal);
                    foundOrganicSale |= line.Contains("SellOrganicData", StringComparison.Ordinal);
                    foundCarrierStats |= line.Contains("CarrierStats", StringComparison.Ordinal) ||
                                         line.Contains("CarrierBankTransfer", StringComparison.Ordinal);
                }
            }
            catch (IOException)
            {
            }

            if (foundCartographicSale && foundOrganicSale && foundCarrierStats)
            {
                break;
            }
        }

        return selected;
    }

    private void ReadWholeJournal(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
            {
                ParseJournalLine(line);
            }
        }
        catch (IOException)
        {
        }
    }

    private void ReadAppendedJournal()
    {
        if (_disposed || string.IsNullOrWhiteSpace(_folder))
        {
            return;
        }

        var latest = Directory.EnumerateFiles(_folder, "Journal*.log")
            .OrderByDescending(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
        if (latest is null)
        {
            return;
        }

        lock (_gate)
        {
            if (!string.Equals(latest, _currentFile, StringComparison.OrdinalIgnoreCase))
            {
                _currentFile = latest;
                _position = 0;
            }

            try
            {
                using var stream = new FileStream(latest, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (stream.Length < _position)
                {
                    _position = 0;
                }

                stream.Seek(_position, SeekOrigin.Begin);
                using var reader = new StreamReader(stream);
                while (reader.ReadLine() is { } line)
                {
                    ParseJournalLine(line);
                }

                _position = stream.Position;
                _statusMessage = "Live journal update received";
            }
            catch (IOException)
            {
                QueueRead();
            }
        }
    }

    private void ParseJournalLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            var eventName = GetString(root, "event") ?? string.Empty;
            var eventTimestamp = GetTimestamp(root);
            _lastJournalUtc = eventTimestamp ?? _lastJournalUtc;
            _eventInExobiologyEarningsPeriod = _exobiologyEarningsResetUtc is null ||
                eventTimestamp is { } exobiologyTimestamp && exobiologyTimestamp >= _exobiologyEarningsResetUtc.Value;
            _eventInCurrentSession = eventTimestamp is { } timestamp &&
                                     _sessionStartedUtc is { } sessionStarted &&
                                     timestamp >= sessionStarted;
            if (_eventInCurrentSession && _sessionStartCredits is null)
            {
                _sessionStartCredits = _credits;
            }

            switch (eventName)
            {
                case "Commander":
                    _commander = GetString(root, "Name") ?? _commander;
                    break;
                case "LoadGame":
                    _commander = GetString(root, "Commander") ?? _commander;
                    _gameMode = GetString(root, "GameMode") ?? _gameMode;
                    _gameGroup = GetString(root, "Group") ?? string.Empty;
                    _ship = GetShipName(root) ?? _ship;
                    _inMainShip = !IsSurfaceVehicle(root);
                    _credits = GetLong(root, "Credits") ?? _credits;
                    if (GetDouble(root, "FuelLevel") is > 0 and var loadFuel)
                    {
                        _fuelMain = loadFuel;
                    }
                    if (GetDouble(root, "FuelCapacity") is > 0 and var loadCapacity)
                    {
                        _fuelCapacity = loadCapacity;
                    }
                    break;
                case "Loadout":
                    _ship = GetShipName(root) ?? _ship;
                    _inMainShip = true;
                    _shipId = GetLong(root, "ShipID") ?? _shipId;
                    _recentFuelSamples.Clear();
                    if (GetDouble(root, "HullHealth") is { } loadoutHull)
                    {
                        _hullHealth = loadoutHull;
                        _hullUpdatedUtc = GetTimestamp(root) ?? _hullUpdatedUtc;
                        _hullHealthIsEstimate = false;
                    }
                    _cargoCapacity = GetInt(root, "CargoCapacity") ?? _cargoCapacity;
                    _maxJumpRange = GetDouble(root, "MaxJumpRange") ?? _maxJumpRange;
                    _rebuy = GetLong(root, "Rebuy") ?? _rebuy;
                    if (root.TryGetProperty("FuelCapacity", out var fuelCapacity) &&
                        fuelCapacity.ValueKind == JsonValueKind.Object)
                    {
                        _fuelCapacity = GetDouble(fuelCapacity, "Main") ?? _fuelCapacity;
                    }
                    break;
                case "Location":
                case "FSDJump":
                    var eventSystem = GetString(root, "StarSystem") ?? _currentSystem;
                    if (!string.Equals(_currentSystem, eventSystem, StringComparison.OrdinalIgnoreCase))
                    {
                        _currentSurfaceTemperatureKelvin = null;
                        _currentBody = string.Empty;
                    }
                    _currentSystem = eventSystem;
                    _currentSystemAddress = GetLong(root, "SystemAddress") ?? _currentSystemAddress;
                    UpdateCurrentBody(root);
                    _currentStation = GetString(root, "StationName") ?? string.Empty;
                    if (_eventInCurrentSession && !string.IsNullOrWhiteSpace(_currentSystem))
                    {
                        _sessionSystems.Add(_currentSystem);
                    }
                    if (eventName == "FSDJump")
                    {
                        if (_eventInCurrentSession)
                        {
                            _sessionJumps++;
                            _sessionDistanceLy += GetDouble(root, "JumpDist") ?? 0;
                        }
                        _fuelMain = GetDouble(root, "FuelLevel") ?? _fuelMain;
                        _flightState = "Normal flight";
                    }
                    else
                    {
                        _flightState = GetBool(root, "Docked") == true ? "Docked" : _flightState;
                    }
                    UpdateRouteContext(root, eventName);
                    break;
                case "Docked":
                    _currentStation = GetString(root, "StationName") ?? _currentStation;
                    _currentSystem = GetString(root, "StarSystem") ?? _currentSystem;
                    _flightState = "Docked";
                    break;
                case "Undocked":
                    _currentStation = string.Empty;
                    _flightState = "Normal flight";
                    break;
                case "SupercruiseEntry":
                    _flightState = "Supercruise";
                    break;
                case "SupercruiseExit":
                    _flightState = "Normal flight";
                    UpdateCurrentBody(root);
                    break;
                case "ApproachBody":
                    UpdateCurrentBody(root);
                    break;
                case "Touchdown":
                    _flightState = "Landed";
                    UpdateCurrentBody(root);
                    _latitude = GetDouble(root, "Latitude") ?? _latitude;
                    _longitude = GetDouble(root, "Longitude") ?? _longitude;
                    break;
                case "Liftoff":
                    _flightState = "Normal flight";
                    break;
                case "Disembark":
                    _flightState = "On foot";
                    _inMainShip = false;
                    break;
                case "Embark":
                    _flightState = "Aboard ship";
                    break;
                case "LaunchSRV":
                    _inMainShip = false;
                    break;
                case "DockSRV":
                    _inMainShip = true;
                    break;
                case "FuelScoop":
                    _fuelMain = GetDouble(root, "Total") ?? _fuelMain;
                    break;
                case "HullDamage":
                    // HullDamage is only written when the main ship crosses a
                    // 20-point integrity band. The reported value is therefore
                    // an upper bound until the next event, not a live reading.
                    // Ignore fighter events so an SLF cannot replace ship hull.
                    if (GetBool(root, "Fighter") != true &&
                        GetBool(root, "PlayerPilot") != false &&
                        GetDouble(root, "Health") is { } damagedHull)
                    {
                        _hullHealth = damagedHull;
                        _hullUpdatedUtc = GetTimestamp(root) ?? _hullUpdatedUtc;
                        _hullHealthIsEstimate = true;
                    }
                    break;
                case "RepairAll":
                    _hullHealth = 1.0;
                    _hullUpdatedUtc = GetTimestamp(root) ?? _hullUpdatedUtc;
                    _hullHealthIsEstimate = false;
                    break;
                case "Repair":
                    if (string.Equals(GetString(root, "Item"), "Hull", StringComparison.OrdinalIgnoreCase))
                    {
                        _hullHealth = 1.0;
                        _hullUpdatedUtc = GetTimestamp(root) ?? _hullUpdatedUtc;
                        _hullHealthIsEstimate = false;
                    }
                    break;
                case "ShieldState":
                    _shieldsUp = GetBool(root, "ShieldsUp") ?? _shieldsUp;
                    break;
                case "Cargo":
                    if (string.Equals(GetString(root, "Vessel"), "Ship", StringComparison.OrdinalIgnoreCase))
                    {
                        _cargoCount = GetInt(root, "Count") ?? _cargoCount;
                    }
                    break;
                case "CarrierJump":
                    HandleCarrierJump(root);
                    break;
                case "CarrierLocation":
                    HandleCarrierLocation(root);
                    break;
                case "CarrierStats":
                    HandleCarrierStats(root);
                    break;
                case "CarrierBankTransfer":
                    HandleCarrierBankTransfer(root);
                    break;
                case "CarrierJumpRequest":
                    HandleCarrierJumpRequest(root);
                    break;
                case "CarrierJumpCancelled":
                    HandleCarrierJumpCancelled(root);
                    break;
                case "Scan":
                    HandleScan(root);
                    break;
                case "SAAScanComplete":
                    HandleMapped(root);
                    break;
                case "ScanOrganic":
                    HandleOrganicScan(root);
                    break;
                case "CodexEntry":
                    MarkCodexEntry(root);
                    break;
                case "SellExplorationData":
                case "MultiSellExplorationData":
                    ApplyCreditDelta(GetLong(root, "TotalEarnings") ?? 0);
                    _bodyRewards.Clear();
                    break;
                case "SellOrganicData":
                    ApplyCreditDelta(SumOrganicSale(root));
                    _organicRewards.Clear();
                    break;
                default:
                    ApplyKnownCreditChange(root, eventName);
                    break;
            }
        }
        catch (JsonException)
        {
        }
    }

    private void HandleCarrierStats(JsonElement root)
    {
        if (IsSquadronCarrier(root))
        {
            _squadronCarrierId = GetLong(root, "CarrierID") ?? _squadronCarrierId;
            _squadronCarrierName = GetString(root, "Name") ?? _squadronCarrierName;
            _squadronCarrierCallsign = GetString(root, "Callsign") ?? _squadronCarrierCallsign;
            _squadronCarrierFuelLevel = GetInt(root, "FuelLevel") ?? _squadronCarrierFuelLevel;
            _squadronCarrierJumpRange = GetDouble(root, "JumpRangeCurr") ?? _squadronCarrierJumpRange;
            _squadronCarrierUpdatedUtc = GetTimestamp(root) ?? _squadronCarrierUpdatedUtc;
            _squadronCarrierLastEvent = "Management telemetry received";
            return;
        }

        if (!IsFleetCarrier(root))
        {
            return;
        }

        _ownCarrierId = GetLong(root, "CarrierID") ?? _ownCarrierId;
        _carrierName = GetString(root, "Name") ?? _carrierName;
        _carrierCallsign = GetString(root, "Callsign") ?? _carrierCallsign;
        _carrierFuelLevel = GetInt(root, "FuelLevel") ?? _carrierFuelLevel;
        _carrierJumpRange = GetDouble(root, "JumpRangeCurr") ?? _carrierJumpRange;
        if (root.TryGetProperty("Finance", out var finance))
        {
            _carrierBalance = GetLong(finance, "CarrierBalance") ?? _carrierBalance;
        }

        ApplyKnownCarrierLocation();
        _carrierUpdatedUtc = GetTimestamp(root) ?? _carrierUpdatedUtc;
    }

    private void HandleCarrierBankTransfer(JsonElement root)
    {
        if (IsSquadronCarrier(root))
        {
            _squadronCarrierId = GetLong(root, "CarrierID") ?? _squadronCarrierId;
            _squadronCarrierUpdatedUtc = GetTimestamp(root) ?? _squadronCarrierUpdatedUtc;
            _squadronCarrierLastEvent = "Carrier bank updated";
            return;
        }

        if (!IsFleetCarrier(root))
        {
            return;
        }

        _ownCarrierId = GetLong(root, "CarrierID") ?? _ownCarrierId;
        _carrierBalance = GetLong(root, "CarrierBalance") ?? _carrierBalance;
        _credits = GetLong(root, "PlayerBalance") ?? _credits;
        ApplyKnownCarrierLocation();
        _carrierUpdatedUtc = GetTimestamp(root) ?? _carrierUpdatedUtc;
    }

    private void HandleCarrierLocation(JsonElement root)
    {
        var id = GetLong(root, "CarrierID");
        var system = GetString(root, "StarSystem");
        var timestamp = GetTimestamp(root);

        if (IsSquadronCarrier(root))
        {
            _squadronCarrierId = id ?? _squadronCarrierId;
            if (timestamp is { } squadronLocationUtc &&
                _squadronCarrierMovementUtc is { } knownSquadronLocationUtc &&
                squadronLocationUtc < knownSquadronLocationUtc)
            {
                return;
            }

            if (!string.IsNullOrWhiteSpace(system))
            {
                _squadronCarrierLocation = system;
            }

            if (ScheduledJumpResolved(
                    _squadronCarrierNextDestination,
                    _squadronCarrierNextDepartureUtc,
                    _squadronCarrierLocation,
                    timestamp))
            {
                _squadronCarrierNextDestination = string.Empty;
                _squadronCarrierNextDepartureUtc = null;
                _squadronCarrierScheduleUpdatedUtc = timestamp ?? _squadronCarrierScheduleUpdatedUtc;
            }

            _squadronCarrierMovementUtc = timestamp ?? _squadronCarrierMovementUtc;
            _squadronCarrierUpdatedUtc = timestamp ?? _squadronCarrierUpdatedUtc;
            _squadronCarrierLastEvent = "Location confirmed";
            return;
        }

        if (!IsFleetCarrier(root))
        {
            return;
        }

        if (timestamp is { } fleetLocationUtc &&
            _carrierMovementUtc is { } knownFleetLocationUtc &&
            fleetLocationUtc < knownFleetLocationUtc)
        {
            return;
        }

        if (id is not null && !string.IsNullOrWhiteSpace(system))
        {
            _carrierLocations[id.Value] = system;
        }

        ApplyKnownCarrierLocation();
        if (ScheduledJumpResolved(_carrierNextDestination, _carrierNextDepartureUtc, _carrierLocation, timestamp))
        {
            _carrierNextDestination = string.Empty;
            _carrierNextDepartureUtc = null;
            _carrierScheduleUpdatedUtc = timestamp ?? _carrierScheduleUpdatedUtc;
        }
        _carrierMovementUtc = timestamp ?? _carrierMovementUtc;
    }

    private void HandleCarrierJump(JsonElement root)
    {
        var system = GetString(root, "StarSystem");
        if (string.IsNullOrWhiteSpace(system))
        {
            return;
        }

        var id = GetLong(root, "CarrierID") ?? GetLong(root, "MarketID");
        var timestamp = GetTimestamp(root);
        var stationType = GetString(root, "StationType");
        var isSquadron = IsSquadronCarrier(root) ||
                         string.Equals(stationType, "SquadronCarrier", StringComparison.OrdinalIgnoreCase) ||
                         (id is not null && id == _squadronCarrierId);
        if (isSquadron)
        {
            if (timestamp is { } squadronJumpUtc &&
                _squadronCarrierMovementUtc is { } knownSquadronJumpUtc &&
                squadronJumpUtc < knownSquadronJumpUtc)
            {
                return;
            }

            _squadronCarrierId = id ?? _squadronCarrierId;
            _squadronCarrierLocation = system;
            _squadronCarrierNextDestination = string.Empty;
            _squadronCarrierNextDepartureUtc = null;
            _squadronCarrierScheduleUpdatedUtc = timestamp ?? _squadronCarrierScheduleUpdatedUtc;
            _squadronCarrierMovementUtc = timestamp ?? _squadronCarrierMovementUtc;
            _squadronCarrierUpdatedUtc = timestamp ?? _squadronCarrierUpdatedUtc;
            _squadronCarrierLastEvent = "Jump completed";
        }
        else
        {
            if (timestamp is { } fleetJumpUtc &&
                _carrierMovementUtc is { } knownFleetJumpUtc &&
                fleetJumpUtc < knownFleetJumpUtc)
            {
                return;
            }

            _ownCarrierId = id ?? _ownCarrierId;
            _carrierLocation = system;
            _carrierNextDestination = string.Empty;
            _carrierNextDepartureUtc = null;
            _carrierScheduleUpdatedUtc = timestamp ?? _carrierScheduleUpdatedUtc;
            _carrierMovementUtc = timestamp ?? _carrierMovementUtc;
            _carrierUpdatedUtc = timestamp ?? _carrierUpdatedUtc;
        }

        if (id is not null)
        {
            _carrierLocations[id.Value] = system;
        }

        if (GetBool(root, "Docked") == true || GetBool(root, "OnFoot") == true)
        {
            _currentSystem = system;
        }
    }

    private void HandleCarrierJumpRequest(JsonElement root)
    {
        var destination = GetString(root, "SystemName") ?? GetString(root, "StarSystem") ?? string.Empty;
        var departureUtc = GetDateTimeUtc(root, "DepartureTime");
        var timestamp = GetTimestamp(root);
        if (IsSquadronCarrier(root))
        {
            _squadronCarrierId = GetLong(root, "CarrierID") ?? _squadronCarrierId;
            if (timestamp is { } squadronRequestUtc &&
                _squadronCarrierScheduleUpdatedUtc is { } knownSquadronRequestUtc &&
                squadronRequestUtc < knownSquadronRequestUtc)
            {
                return;
            }

            _squadronCarrierNextDestination = destination;
            _squadronCarrierNextDepartureUtc = departureUtc;
            _squadronCarrierScheduleUpdatedUtc = timestamp ?? _squadronCarrierScheduleUpdatedUtc;
            _squadronCarrierUpdatedUtc = timestamp ?? _squadronCarrierUpdatedUtc;
            _squadronCarrierLastEvent = "Jump scheduled";
            return;
        }

        if (!IsFleetCarrier(root))
        {
            return;
        }

        _ownCarrierId = GetLong(root, "CarrierID") ?? _ownCarrierId;
        if (timestamp is { } fleetRequestUtc &&
            _carrierScheduleUpdatedUtc is { } knownFleetRequestUtc &&
            fleetRequestUtc < knownFleetRequestUtc)
        {
            return;
        }

        _carrierNextDestination = destination;
        _carrierNextDepartureUtc = departureUtc;
        _carrierScheduleUpdatedUtc = timestamp ?? _carrierScheduleUpdatedUtc;
        _carrierMovementUtc = timestamp ?? _carrierMovementUtc;
    }

    private void HandleCarrierJumpCancelled(JsonElement root)
    {
        var timestamp = GetTimestamp(root);
        if (IsSquadronCarrier(root))
        {
            if (timestamp is { } squadronCancelUtc &&
                _squadronCarrierScheduleUpdatedUtc is { } knownSquadronCancelUtc &&
                squadronCancelUtc < knownSquadronCancelUtc)
            {
                return;
            }

            _squadronCarrierNextDestination = string.Empty;
            _squadronCarrierNextDepartureUtc = null;
            _squadronCarrierScheduleUpdatedUtc = timestamp ?? _squadronCarrierScheduleUpdatedUtc;
            _squadronCarrierUpdatedUtc = timestamp ?? _squadronCarrierUpdatedUtc;
            _squadronCarrierLastEvent = "Jump cancelled";
            return;
        }

        if (!IsFleetCarrier(root))
        {
            return;
        }

        if (timestamp is { } fleetCancelUtc &&
            _carrierScheduleUpdatedUtc is { } knownFleetCancelUtc &&
            fleetCancelUtc < knownFleetCancelUtc)
        {
            return;
        }

        _carrierNextDestination = string.Empty;
        _carrierNextDepartureUtc = null;
        _carrierScheduleUpdatedUtc = timestamp ?? _carrierScheduleUpdatedUtc;
        _carrierMovementUtc = timestamp ?? _carrierMovementUtc;
    }

    private static bool ScheduledJumpResolved(
        string destination,
        DateTime? departureUtc,
        string confirmedLocation,
        DateTime? confirmedUtc)
    {
        if (string.IsNullOrWhiteSpace(destination))
        {
            return false;
        }

        if (string.Equals(destination.Trim(), confirmedLocation.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return departureUtc is { } departure &&
               confirmedUtc is { } confirmed &&
               confirmed >= departure.AddMinutes(5);
    }

    private void ApplyKnownCarrierLocation()
    {
        if (_ownCarrierId is { } id && _carrierLocations.TryGetValue(id, out var location))
        {
            _carrierLocation = location;
        }
    }

    private void HandleScan(JsonElement root)
    {
        var scannedBodyName = GetString(root, "BodyName") ?? GetString(root, "Body");
        var scannedSystemAddress = GetLong(root, "SystemAddress");
        if (GetDouble(root, "SurfaceTemperature") is { } surfaceTemperature &&
            !string.IsNullOrWhiteSpace(scannedBodyName))
        {
            var address = scannedSystemAddress ?? _currentSystemAddress;
            if (address is not null)
            {
                _surfaceTemperatures[SurfaceTemperatureKey(address.Value, scannedBodyName)] = surfaceTemperature;
            }

            if (string.Equals(scannedBodyName, _currentBody, StringComparison.OrdinalIgnoreCase) &&
                (_currentSystemAddress is null || scannedSystemAddress == _currentSystemAddress))
            {
                _currentSurfaceTemperatureKelvin = surfaceTemperature;
            }
        }

        var systemAddress = GetLong(root, "SystemAddress");
        var bodyId = GetLong(root, "BodyID");
        if (systemAddress is null || bodyId is null)
        {
            return;
        }

        var packedBodyId = $"{systemAddress}:{bodyId}";
        if (_eventInCurrentSession)
        {
            _sessionScannedBodies.Add(packedBodyId);
        }
        if (GetBool(root, "WasFootfalled") is { } wasFootfalled)
        {
            _bodyWasFootfalled[packedBodyId] = wasFootfalled;
        }

        var planetClass = GetString(root, "PlanetClass");
        if (string.IsNullOrWhiteSpace(planetClass))
        {
            return;
        }

        var key = $"{systemAddress}:{bodyId}";
        var reward = new BodyReward
        {
            PlanetClass = planetClass,
            IsTerraformable = (GetString(root, "TerraformState") ?? string.Empty)
                .Contains("terraform", StringComparison.OrdinalIgnoreCase),
            MassEarths = GetDouble(root, "MassEM"),
            WasDiscovered = GetBool(root, "WasDiscovered") ?? true,
            WasPreviouslyMapped = GetBool(root, "WasMapped") ?? false
        };
        reward.Value = EstimateExplorationReward(reward);
        _bodyRewards[key] = reward;
    }

    private void UpdateCurrentBody(JsonElement root)
    {
        var body = GetString(root, "Body") ?? GetString(root, "BodyName");
        if (string.IsNullOrWhiteSpace(body))
        {
            return;
        }

        if (!string.Equals(_currentBody, body, StringComparison.OrdinalIgnoreCase))
        {
            _currentSurfaceTemperatureKelvin = null;
        }

        _currentBody = body;
        var systemAddress = GetLong(root, "SystemAddress") ?? _currentSystemAddress;
        var temperature = GetDouble(root, "SurfaceTemperature");
        if (temperature is null && systemAddress is { } address &&
            _surfaceTemperatures.TryGetValue(SurfaceTemperatureKey(address, body), out var cachedTemperature))
        {
            temperature = cachedTemperature;
        }

        _currentSurfaceTemperatureKelvin = temperature ?? _currentSurfaceTemperatureKelvin;
    }

    private static string SurfaceTemperatureKey(long systemAddress, string bodyName) =>
        $"{systemAddress}:{bodyName}";

    private void HandleMapped(JsonElement root)
    {
        var systemAddress = GetLong(root, "SystemAddress");
        var bodyId = GetLong(root, "BodyID") ?? GetLong(root, "Body");
        if (systemAddress is null || bodyId is null)
        {
            return;
        }

        var key = $"{systemAddress}:{bodyId}";
        if (_eventInCurrentSession)
        {
            _sessionMappedBodies.Add(key);
        }
        if (!_bodyRewards.TryGetValue(key, out var reward))
        {
            return;
        }

        var probes = GetLong(root, "ProbesUsed");
        var target = GetLong(root, "EfficiencyTarget");
        reward.MappedWithEfficiency = probes is not null && target is not null ? probes <= target : null;
        reward.WasMappedByCommander = true;
        reward.Value = EstimateExplorationReward(reward);
    }

    private void HandleOrganicScan(JsonElement root)
    {
        if (!_eventInExobiologyEarningsPeriod ||
            !string.Equals(GetString(root, "ScanType"), "Analyse", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var systemAddress = GetLong(root, "SystemAddress");
        var bodyId = GetLong(root, "Body");
        var species = GetString(root, "Species");
        if (systemAddress is null || bodyId is null || string.IsNullOrWhiteSpace(species))
        {
            return;
        }

        var baseValue = _organicValues.TryGetValue(species, out var knownValue) ? knownValue : 0;
        if (!_hasSrvSurveyCodexBaseline)
        {
            MarkOrganicCodexEntry(species);
        }
        var packedBodyId = $"{systemAddress}:{bodyId}";
        if (_eventInCurrentSession)
        {
            _sessionOrganicSamples.Add($"{packedBodyId}:{species}");
        }
        var firstFootfallLikely = !_bodyWasFootfalled.TryGetValue(packedBodyId, out var wasFootfalled) || !wasFootfalled;
        var value = baseValue * (firstFootfallLikely ? 5 : 1);
        _organicRewards[$"{systemAddress}:{bodyId}:{species}"] = new OrganicReward(value, firstFootfallLikely);
    }

    private void ReadStatus()
    {
        var path = Path.Combine(_folder, "Status.json");
        if (!File.Exists(path))
        {
            return;
        }

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var document = JsonDocument.Parse(stream);
            var root = document.RootElement;
            var flags = GetLong(root, "Flags") ?? 0;
            var flags2 = GetLong(root, "Flags2") ?? 0;

            _shieldsUp = HasFlag(flags, 3);
            _landingGearDown = HasFlag(flags, 2);
            _hardpointsDeployed = HasFlag(flags, 6);
            var gameLowFuel = HasFlag(flags, 19);
            var statusInMainShip = HasFlag(flags, 24);
            var statusInFighter = HasFlag(flags, 25);
            var statusInSrv = HasFlag(flags, 26);
            var statusOnFoot = HasFlag(flags2, 0);
            if (statusInMainShip || statusInFighter || statusInSrv || statusOnFoot)
            {
                _inMainShip = statusInMainShip;
            }

            _flightState = HasFlag(flags2, 0) ? "On foot" :
                HasFlag(flags, 0) ? "Docked" :
                HasFlag(flags, 1) ? "Landed" :
                HasFlag(flags, 30) ? "Hyperspace" :
                HasFlag(flags, 17) ? "FSD charging" :
                HasFlag(flags, 11) ? "Fuel scooping" :
                HasFlag(flags, 4) ? "Supercruise" :
                "Normal flight";

            if (root.TryGetProperty("Fuel", out var fuel) && fuel.ValueKind == JsonValueKind.Object)
            {
                _fuelMain = GetDouble(fuel, "FuelMain") ?? _fuelMain;
            }

            // Elite raises its Low Fuel status earlier than this panel needs. Use
            // an explicit 12.5% threshold (half the previous game warning level)
            // whenever tank capacity is known, with the journal flag as fallback.
            _lowFuel = _inMainShip && (_fuelMain is { } fuelMain && _fuelCapacity is > 0
                ? fuelMain / _fuelCapacity.Value <= LowFuelFractionThreshold
                : gameLowFuel);

            _cargoCount = (int)Math.Round(GetDouble(root, "Cargo") ?? _cargoCount);
            _credits = GetLong(root, "Balance") ?? _credits;
            UpdateCurrentBody(root);
            if (HasFlag(flags, 21))
            {
                _latitude = GetDouble(root, "Latitude");
                _longitude = GetDouble(root, "Longitude");
                _gravity = GetDouble(root, "Gravity");
            }
            else
            {
                _latitude = null;
                _longitude = null;
                _gravity = null;
            }
        }
        catch (IOException)
        {
        }
        catch (JsonException)
        {
        }
    }

    private void ReadCargo()
    {
        var path = Path.Combine(_folder, "Cargo.json");
        if (!File.Exists(path))
        {
            return;
        }

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var document = JsonDocument.Parse(stream);
            var root = document.RootElement;
            if (!string.Equals(GetString(root, "Vessel"), "Ship", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _cargoCount = GetInt(root, "Count") ?? _cargoCount;
        }
        catch (IOException)
        {
        }
        catch (JsonException)
        {
        }
    }

    private void ReadExternalHull()
    {
        var path = Path.Combine(_folder, "EDOPS-Hull.json");
        if (!File.Exists(path))
        {
            return;
        }

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var document = JsonDocument.Parse(stream);
            var root = document.RootElement;
            var hullHealth = GetDouble(root, "hullHealth");
            var timestamp = GetTimestamp(root);
            var shipId = GetLong(root, "shipId");

            if (hullHealth is null || timestamp is null || hullHealth is < 0 or > 1)
            {
                return;
            }

            if (_shipId is not null && shipId is not null && _shipId != shipId)
            {
                return;
            }

            if (_hullUpdatedUtc is null || timestamp >= _hullUpdatedUtc)
            {
                _hullHealth = hullHealth;
                _hullUpdatedUtc = timestamp;
                _hullHealthIsEstimate = false;
            }
        }
        catch (IOException)
        {
        }
        catch (JsonException)
        {
        }
    }

    private static bool HasFlag(long flags, int bit) => (flags & (1L << bit)) != 0;

    private void ReadCarrierCourse()
    {
        var workspace = StorageService.LoadWorkspace();
        var route = workspace.CurrentCarrierRoute;
        if (route is null || route.Targets.Count == 0)
        {
            _carrierCourseTarget = "None";
            _carrierCourseRemaining = 0;
            return;
        }

        var index = workspace.CarrierIndex;
        if (index < 0 || index >= route.Targets.Count)
        {
            index = route.Targets.ToList().FindIndex(target => !target.Completed);
        }

        if (index < 0 || index >= route.Targets.Count)
        {
            _carrierCourseTarget = "Course complete";
            _carrierCourseRemaining = 0;
            return;
        }

        _carrierCourseTarget = route.Targets[index].System;
        _carrierCourseRemaining = route.Targets.Skip(index).Count(target => !target.Completed);
    }

    private void ReadRoute()
    {
        var path = Path.Combine(_folder, "NavRoute.json");
        if (!File.Exists(path))
        {
            ClearRoute();
            return;
        }

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var document = JsonDocument.Parse(stream);
            if (!document.RootElement.TryGetProperty("Route", out var route) || route.ValueKind != JsonValueKind.Array)
            {
                return;
            }

            var legs = route.EnumerateArray()
                .Select(ReadRouteLeg)
                .Where(leg => !string.IsNullOrWhiteSpace(leg.StarSystem))
                .ToList();
            if (legs.Count == 0)
            {
                ClearRoute();
                return;
            }

            var currentIndex = legs.FindIndex(leg =>
                string.Equals(leg.StarSystem, _currentSystem, StringComparison.OrdinalIgnoreCase));
            var nextIndex = currentIndex >= 0 ? currentIndex + 1 : 0;
            _routeSteps = BuildRouteVisualSteps(legs, currentIndex);
            if (nextIndex >= legs.Count)
            {
                _nextSystem = "Destination reached";
                _routeRemaining = 0;
                _nextStarClass = "-";
                _nextDistanceLy = null;
                _estimatedFuelTonnes = null;
                _nextStarScoopable = false;
                _nextScoopableSystem = "None on route";
                _jumpsToScoopable = null;
            }
            else
            {
                var next = legs[nextIndex];
                _nextSystem = next.StarSystem;
                _routeRemaining = legs.Count - nextIndex;
                _nextStarClass = string.IsNullOrWhiteSpace(next.StarClass) ? "-" : next.StarClass;
                _nextDistanceLy = _currentPosition is { } position && next.Position is { } target
                    ? Distance(position, target)
                    : null;
                _estimatedFuelTonnes = EstimateFuelForDistance(_nextDistanceLy);
                _nextStarScoopable = IsScoopable(next.StarClass);

                var scoopableIndex = legs.FindIndex(nextIndex, leg => IsScoopable(leg.StarClass));
                if (scoopableIndex >= 0)
                {
                    _nextScoopableSystem = legs[scoopableIndex].StarSystem;
                    _jumpsToScoopable = scoopableIndex - nextIndex + 1;
                }
                else
                {
                    _nextScoopableSystem = "None on route";
                    _jumpsToScoopable = null;
                }
            }

            _routeDestination = legs[^1].StarSystem;
        }
        catch (IOException)
        {
        }
        catch (JsonException)
        {
        }
    }

    private void UpdateRouteContext(JsonElement root, string eventName)
    {
        if (TryReadStarPosition(root, out var position))
        {
            _currentPosition = position;
        }

        if (eventName == "FSDJump")
        {
            var fuelUsed = GetDouble(root, "FuelUsed");
            var jumpDistance = GetDouble(root, "JumpDist");
            if (fuelUsed is > 0 && jumpDistance is > 0)
            {
                _fuelPerLy = fuelUsed.Value / jumpDistance.Value;
                _recentFuelSamples.Add((jumpDistance.Value, fuelUsed.Value));
                if (_recentFuelSamples.Count > 40)
                {
                    _recentFuelSamples.RemoveAt(0);
                }
            }
        }
    }

    private double? EstimateFuelForDistance(double? distance)
    {
        if (distance is not > 0)
        {
            return null;
        }

        if (_recentFuelSamples.Count > 0)
        {
            var nearest = _recentFuelSamples.MinBy(sample => Math.Abs(sample.Distance - distance.Value));
            var scale = Math.Pow(distance.Value / nearest.Distance, 2.5);
            return nearest.FuelUsed * scale;
        }

        return _fuelPerLy is > 0 ? distance.Value * _fuelPerLy.Value : null;
    }

    private static RouteLeg ReadRouteLeg(JsonElement item)
    {
        (double X, double Y, double Z)? position =
            TryReadStarPosition(item, out var parsedPosition) ? parsedPosition : null;
        return new RouteLeg(
            GetString(item, "StarSystem") ?? string.Empty,
            GetString(item, "StarClass") ?? string.Empty,
            position);
    }

    private static bool TryReadStarPosition(JsonElement root, out (double X, double Y, double Z) position)
    {
        position = default;
        if (!root.TryGetProperty("StarPos", out var starPos) ||
            starPos.ValueKind != JsonValueKind.Array ||
            starPos.GetArrayLength() < 3 ||
            !starPos[0].TryGetDouble(out var x) ||
            !starPos[1].TryGetDouble(out var y) ||
            !starPos[2].TryGetDouble(out var z))
        {
            return false;
        }

        position = (x, y, z);
        return true;
    }

    private static double Distance(
        (double X, double Y, double Z) from,
        (double X, double Y, double Z) to)
    {
        var dx = to.X - from.X;
        var dy = to.Y - from.Y;
        var dz = to.Z - from.Z;
        return Math.Sqrt(dx * dx + dy * dy + dz * dz);
    }

    private IReadOnlyList<RouteVisualStep> BuildRouteVisualSteps(
        IReadOnlyList<RouteLeg> legs,
        int currentIndex)
    {
        var steps = new List<RouteVisualStep>();
        var firstRouteIndex = currentIndex >= 0 ? currentIndex : 0;

        if (currentIndex < 0)
        {
            steps.Add(new RouteVisualStep(
                _currentSystem,
                string.Empty,
                null,
                false,
                true));
        }

        (double X, double Y, double Z)? previousPosition = currentIndex >= 0
            ? legs[currentIndex].Position ?? _currentPosition
            : _currentPosition;

        for (var index = firstRouteIndex; index < legs.Count; index++)
        {
            var leg = legs[index];
            var isCurrent = currentIndex >= 0 && index == currentIndex;
            double? distance = null;
            if (!isCurrent && previousPosition is { } from && leg.Position is { } to)
            {
                distance = Distance(from, to);
            }

            steps.Add(new RouteVisualStep(
                leg.StarSystem,
                leg.StarClass,
                distance,
                IsScoopable(leg.StarClass),
                isCurrent));

            if (leg.Position is { } position)
            {
                previousPosition = position;
            }
        }

        return steps;
    }

    private static bool IsScoopable(string starClass)
    {
        if (string.IsNullOrWhiteSpace(starClass))
        {
            return false;
        }

        return "OBAFGKM".Contains(char.ToUpperInvariant(starClass.Trim()[0]));
    }

    private void ClearRoute()
    {
        _nextSystem = "Route not plotted";
        _routeDestination = "None";
        _routeRemaining = 0;
        _nextStarClass = "-";
        _nextDistanceLy = null;
        _estimatedFuelTonnes = null;
        _nextStarScoopable = false;
        _nextScoopableSystem = "None on route";
        _jumpsToScoopable = null;
        _routeSteps = [];
    }

    private async Task RefreshServerStatusAsync()
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://ed-server-status.orerve.net/");
            request.Headers.Accept.ParseAdd("application/json");
            request.Headers.UserAgent.ParseAdd("EDExploration-EDOPS/1.0");
            using var response = await _httpClient.SendAsync(request).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(stream).ConfigureAwait(false);
            var status = GetString(document.RootElement, "status") ?? "Unknown";
            var message = GetString(document.RootElement, "message");

            lock (_gate)
            {
                _serverStatus = string.IsNullOrWhiteSpace(message) ? status : $"{status} · {message}";
                _serverOnline = status.Equals("Good", StringComparison.OrdinalIgnoreCase) ||
                                status.Equals("OK", StringComparison.OrdinalIgnoreCase) ||
                                status.Equals("Online", StringComparison.OrdinalIgnoreCase);
            }
        }
        catch
        {
            lock (_gate)
            {
                _serverStatus = "Unavailable";
                _serverOnline = false;
            }
        }

        Publish();
    }

    private void ApplyKnownCreditChange(JsonElement root, string eventName)
    {
        if (GetLong(root, "PlayerBalance") is { } exactBalance)
        {
            _credits = exactBalance;
            return;
        }

        var additions = eventName switch
        {
            "MarketSell" or "SellDrones" => GetLong(root, "TotalSale") ?? 0,
            "RedeemVoucher" => GetLong(root, "Amount") ?? 0,
            "ShipyardSell" => GetLong(root, "ShipPrice") ?? 0,
            "ModuleSell" or "SellSuit" or "SellWeapon" => GetLong(root, "SellPrice") ?? GetLong(root, "Price") ?? 0,
            _ => 0
        };
        var deductions = eventName switch
        {
            "MarketBuy" or "BuyDrones" => GetLong(root, "TotalCost") ?? 0,
            "ShipyardBuy" => GetLong(root, "ShipPrice") ?? 0,
            "ModuleBuy" => Math.Max(0, (GetLong(root, "BuyPrice") ?? 0) - (GetLong(root, "SellPrice") ?? 0)),
            "BuySuit" or "BuyWeapon" or "UpgradeSuit" or "UpgradeWeapon" => GetLong(root, "Price") ?? GetLong(root, "Cost") ?? 0,
            "RefuelAll" or "RefuelPartial" or "Repair" or "RepairAll" or "BuyAmmo" or "RestockVehicle" or
            "BookTaxi" or "BookDropship" or "PayBounties" or "PayFines" or "PayLegacyFines" or "BuyTradeData" =>
                GetLong(root, "Cost") ?? GetLong(root, "Amount") ?? 0,
            _ => 0
        };
        ApplyCreditDelta(additions - deductions);
    }

    private void ApplyCreditDelta(long delta)
    {
        if (_credits is not null && delta != 0)
        {
            _credits += delta;
        }
    }

    private long SumOrganicSale(JsonElement root)
    {
        if (!root.TryGetProperty("BioData", out var data) || data.ValueKind != JsonValueKind.Array)
        {
            return 0;
        }

        return data.EnumerateArray().Sum(item => (GetLong(item, "Value") ?? 0) + (GetLong(item, "Bonus") ?? 0));
    }

    private void LoadOrganicCatalog()
    {
        _organicValues.Clear();
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "EDBIO", "Data", "exobiology_catalog.json"),
            Path.Combine(AppContext.BaseDirectory, "Data", "exobiology_catalog.json")
        };
        var path = candidates.FirstOrDefault(File.Exists);
        if (path is null)
        {
            return;
        }

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            foreach (var genus in document.RootElement.GetProperty("catalog").EnumerateArray())
            {
                foreach (var species in genus.GetProperty("species").EnumerateArray())
                {
                    var code = GetString(species, "speciesCode");
                    var value = GetLong(species, "baseValue");
                    if (!string.IsNullOrWhiteSpace(code) && value is not null)
                    {
                        _organicValues[code] = value.Value;
                    }
                }
            }
        }
        catch (JsonException)
        {
        }
        catch (IOException)
        {
        }
    }

    private void MarkOrganicCodexEntry(string? codexName)
    {
        if (string.IsNullOrWhiteSpace(codexName))
        {
            return;
        }

        foreach (var speciesCode in _organicValues.Keys)
        {
            var prefix = speciesCode.Replace("_Name;", "_", StringComparison.OrdinalIgnoreCase);
            if (string.Equals(speciesCode, codexName, StringComparison.OrdinalIgnoreCase) ||
                codexName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                _organicCodexSpecies.Add(speciesCode);
                return;
            }
        }
    }

    private void MarkCodexEntry(JsonElement root)
    {
        if (_hasSrvSurveyCodexBaseline)
        {
            var entryId = GetLong(root, "EntryID");
            if (entryId is { } id && IsSrvSurveyCompletionEntry(id))
            {
                _srvSurveyCodexEntries.Add(id);
            }
            return;
        }

        MarkOrganicCodexEntry(GetString(root, "Name"));
    }

    private void LoadSrvSurveyCodexBaseline()
    {
        _srvSurveyCodexEntries.Clear();
        _srvSurveyCodexTotal = 0;
        _hasSrvSurveyCodexBaseline = false;

        try
        {
            var dataFolder = FindSrvSurveyDataFolder();
            if (dataFolder is null)
            {
                return;
            }

            var settingsPath = Path.Combine(dataFolder, "settings.json");
            var referencePath = Path.Combine(dataFolder, "codexRef.json");
            if (!File.Exists(settingsPath) || !File.Exists(referencePath))
            {
                return;
            }

            using var settingsDocument = JsonDocument.Parse(File.ReadAllText(settingsPath));
            var fid = GetString(settingsDocument.RootElement, "lastFid");
            if (string.IsNullOrWhiteSpace(fid))
            {
                return;
            }

            var commanderPath = Path.Combine(dataFolder, $"{fid}-codex.json");
            if (!File.Exists(commanderPath))
            {
                return;
            }

            using var referenceDocument = JsonDocument.Parse(File.ReadAllText(referencePath));
            if (referenceDocument.RootElement.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            using var commanderDocument = JsonDocument.Parse(File.ReadAllText(commanderPath));
            if (!commanderDocument.RootElement.TryGetProperty("codexFirsts", out var firsts) ||
                firsts.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            _srvSurveyCodexTotal = referenceDocument.RootElement.EnumerateObject().Count();
            if (_srvSurveyCodexTotal == 0)
            {
                return;
            }

            foreach (var entry in firsts.EnumerateObject())
            {
                if (long.TryParse(entry.Name, NumberStyles.Integer, CultureInfo.InvariantCulture, out var entryId) &&
                    IsSrvSurveyCompletionEntry(entryId))
                {
                    _srvSurveyCodexEntries.Add(entryId);
                }
            }

            _hasSrvSurveyCodexBaseline = true;
        }
        catch (JsonException)
        {
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private string? FindSrvSurveyDataFolder()
    {
        if (!string.IsNullOrWhiteSpace(_srvSurveyDataFolderOverride))
        {
            return Directory.Exists(_srvSurveyDataFolderOverride) ? _srvSurveyDataFolderOverride : null;
        }

        var root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "SrvSurvey",
            "SrvSurvey");
        if (!Directory.Exists(root))
        {
            return null;
        }

        return Directory.EnumerateDirectories(root)
            .Where(path => File.Exists(Path.Combine(path, "settings.json")))
            .OrderByDescending(Directory.GetLastWriteTimeUtc)
            .FirstOrDefault();
    }

    private static bool IsSrvSurveyCompletionEntry(long entryId) =>
        entryId >= MinimumBiologyCodexEntryId || GreenGasGiantCodexEntryIds.Contains(entryId);

    private void ResetTrackedState()
    {
        _bodyRewards.Clear();
        _organicRewards.Clear();
        _organicCodexSpecies.Clear();
        _surfaceTemperatures.Clear();
        _srvSurveyCodexEntries.Clear();
        _srvSurveyCodexTotal = 0;
        _hasSrvSurveyCodexBaseline = false;
        _bodyWasFootfalled.Clear();
        _carrierLocations.Clear();
        _sessionSystems.Clear();
        _sessionScannedBodies.Clear();
        _sessionMappedBodies.Clear();
        _sessionOrganicSamples.Clear();
        _recentFuelSamples.Clear();
        _commander = "Unknown commander";
        _gameMode = "Unknown";
        _gameGroup = string.Empty;
        _ship = "Unknown vessel";
        _flightState = "Unknown";
        _currentBody = string.Empty;
        _currentSurfaceTemperatureKelvin = null;
        _currentSystemAddress = null;
        _currentStation = string.Empty;
        _currentSystem = "Unknown system";
        _nextSystem = "Route not plotted";
        _routeDestination = "None";
        _routeRemaining = 0;
        _nextStarClass = "-";
        _nextDistanceLy = null;
        _estimatedFuelTonnes = null;
        _nextStarScoopable = false;
        _nextScoopableSystem = "None on route";
        _jumpsToScoopable = null;
        _routeSteps = [];
        _currentPosition = null;
        _fuelPerLy = null;
        _fuelMain = null;
        _fuelCapacity = null;
        _hullHealth = null;
        _hullUpdatedUtc = null;
        _hullHealthIsEstimate = false;
        _shipId = null;
        _shieldsUp = false;
        _hardpointsDeployed = false;
        _landingGearDown = false;
        _lowFuel = false;
        _inMainShip = true;
        _cargoCount = 0;
        _cargoCapacity = 0;
        _maxJumpRange = null;
        _rebuy = null;
        _latitude = null;
        _longitude = null;
        _gravity = null;
        _sessionStartedUtc = null;
        _sessionJumps = 0;
        _sessionDistanceLy = 0;
        _sessionStartCredits = null;
        _credits = null;
        _carrierBalance = null;
        _ownCarrierId = null;
        _carrierName = "Carrier not identified";
        _carrierCallsign = string.Empty;
        _carrierLocation = "Unknown";
        _carrierNextDestination = string.Empty;
        _carrierNextDepartureUtc = null;
        _carrierFuelLevel = null;
        _carrierJumpRange = null;
        _carrierCourseTarget = "None";
        _carrierCourseRemaining = 0;
        _carrierMovementUtc = null;
        _carrierScheduleUpdatedUtc = null;
        _squadronCarrierId = null;
        _squadronCarrierName = "Squadron carrier not identified";
        _squadronCarrierCallsign = string.Empty;
        _squadronCarrierLocation = "Unknown";
        _squadronCarrierNextDestination = string.Empty;
        _squadronCarrierNextDepartureUtc = null;
        _squadronCarrierFuelLevel = null;
        _squadronCarrierJumpRange = null;
        _squadronCarrierUpdatedUtc = null;
        _squadronCarrierMovementUtc = null;
        _squadronCarrierScheduleUpdatedUtc = null;
        _squadronCarrierLastEvent = "Awaiting squadron carrier telemetry";
        _lastJournalUtc = null;
        _carrierUpdatedUtc = null;
    }

    private void Publish()
    {
        StatsSnapshot snapshot;
        lock (_gate)
        {
            bool? fuelSufficient = _estimatedFuelTonnes is { } required && _fuelMain is { } available
                ? available >= required
                : null;
            var (operationalAlert, alertSeverity) = BuildOperationalAlert(fuelSufficient);
            long? sessionNetCredits = _credits is { } credits && _sessionStartCredits is { } startCredits
                ? credits - startCredits
                : null;
            var codexEntries = _hasSrvSurveyCodexBaseline
                ? _srvSurveyCodexEntries.Count
                : _organicCodexSpecies.Count;
            var codexTotal = _hasSrvSurveyCodexBaseline
                ? _srvSurveyCodexTotal
                : _organicValues.Count;

            snapshot = new StatsSnapshot(
                _commander,
                _gameMode,
                _gameGroup,
                _ship,
                _flightState,
                _currentBody,
                _currentSurfaceTemperatureKelvin,
                _currentStation,
                _currentSystem,
                _nextSystem,
                _routeDestination,
                _routeRemaining,
                _nextStarClass,
                _nextDistanceLy,
                _estimatedFuelTonnes,
                _nextScoopableSystem,
                _jumpsToScoopable,
                _nextStarScoopable,
                _routeSteps.ToArray(),
                fuelSufficient,
                _lowFuel,
                _fuelMain,
                _fuelCapacity,
                _hullHealth,
                _hullHealthIsEstimate,
                _shieldsUp,
                _hardpointsDeployed,
                _landingGearDown,
                _cargoCount,
                _cargoCapacity,
                _maxJumpRange,
                _rebuy,
                _latitude,
                _longitude,
                _gravity,
                _sessionStartedUtc,
                _sessionJumps,
                _sessionDistanceLy,
                _sessionSystems.Count,
                _sessionScannedBodies.Count,
                _sessionMappedBodies.Count,
                _sessionOrganicSamples.Count,
                sessionNetCredits,
                operationalAlert,
                alertSeverity,
                _credits,
                _carrierBalance,
                _carrierName,
                _carrierCallsign,
                _carrierLocation,
                _carrierNextDestination,
                _carrierNextDepartureUtc,
                _carrierFuelLevel,
                _carrierJumpRange,
                _carrierCourseTarget,
                _carrierCourseRemaining,
                _carrierMovementUtc,
                _squadronCarrierName,
                _squadronCarrierCallsign,
                _squadronCarrierLocation,
                _squadronCarrierNextDestination,
                _squadronCarrierNextDepartureUtc,
                _squadronCarrierFuelLevel,
                _squadronCarrierJumpRange,
                _squadronCarrierUpdatedUtc,
                _squadronCarrierLastEvent,
                _bodyRewards.Values.Sum(body => body.Value),
                _organicRewards.Values.Sum(reward => reward.Value),
                _bodyRewards.Count,
                _organicRewards.Count,
                codexEntries,
                codexTotal,
                codexTotal == 0 ? 0 : codexEntries * 100d / codexTotal,
                _serverStatus,
                _serverOnline,
                _lastJournalUtc,
                _carrierUpdatedUtc,
                _statusMessage);
        }

        StateUpdated?.Invoke(this, snapshot);
    }

    private (string Message, string Severity) BuildOperationalAlert(bool? fuelSufficient)
    {
        if (_lastJournalUtc is null)
        {
            return ("TELEMETRY OFFLINE  //  AWAITING ELITE DANGEROUS JOURNAL", "danger");
        }

        if (_lowFuel)
        {
            return ("LOW FUEL  //  SCOOP OR DIVERT BEFORE CONTINUING", "danger");
        }

        if (fuelSufficient == false)
        {
            return ($"INSUFFICIENT FUEL FOR {_nextSystem.ToUpperInvariant()}  //  SCOOP OR RE-PLOT", "danger");
        }

        var hullForWarning = _hullHealth is { } hull
            ? _hullHealthIsEstimate ? GetHullEstimateLowerBound(hull) : hull
            : (double?)null;
        var hullReadout = FormatHullPercentage(_hullHealth, _hullHealthIsEstimate);

        if (hullForWarning is < 0.5)
        {
            return ($"HULL CRITICAL  //  {hullReadout} INTEGRITY", "danger");
        }

        if (hullForWarning is < 0.8)
        {
            return ($"HULL DEGRADED  //  {hullReadout} INTEGRITY", "warning");
        }

        if (_routeRemaining > 0 && _nextStarClass != "-" && !_nextStarScoopable)
        {
            var scoopable = _jumpsToScoopable is { } jumps
                ? $"NEXT SCOOPABLE {_nextScoopableSystem.ToUpperInvariant()} IN {jumps:N0} JUMP{(jumps == 1 ? string.Empty : "S")}" 
                : "NO SCOOPABLE STAR ON CURRENT ROUTE";
            return ($"NEXT STAR {_nextStarClass.ToUpperInvariant()} IS NOT SCOOPABLE  //  {scoopable}", "warning");
        }

        if (_routeRemaining > 0)
        {
            var starStatus = _nextStarClass == "-" ? "NEXT STAR CLASS UNKNOWN" : "NEXT STAR SCOOPABLE";
            return ($"ROUTE READY  //  {_routeRemaining:N0} JUMP{(_routeRemaining == 1 ? string.Empty : "S")} REMAIN  //  {starStatus}", "good");
        }

        return ("ALL SYSTEMS NOMINAL  //  NO ACTIVE ROUTE", "good");
    }

    private static double GetHullEstimateLowerBound(double reportedHull)
    {
        var crossedBand = Math.Ceiling((reportedHull * 5.0) - 0.000001) / 5.0;
        return Math.Max(0.0, crossedBand - 0.2);
    }

    private static string FormatHullPercentage(double? hull, bool isEstimate)
    {
        if (hull is null)
        {
            return "-";
        }

        var upper = (int)Math.Ceiling(Math.Clamp(hull.Value, 0.0, 1.0) * 100.0);
        if (!isEstimate)
        {
            return $"{upper}%";
        }

        var lower = (int)Math.Ceiling(GetHullEstimateLowerBound(hull.Value) * 100.0);
        return $"{lower}\u2013{upper}% JOURNAL RANGE";
    }

    private static long EstimateExplorationReward(BodyReward body)
    {
        if (!TryGetBodyValueFactors(body.PlanetClass, out var baseValue, out var terraformableBonus, out var alwaysTerraformable))
        {
            return 0;
        }

        var mass = body.MassEarths is > 0 ? body.MassEarths.Value : 1.0;
        var valueK = baseValue + (body.IsTerraformable || alwaysTerraformable ? terraformableBonus : 0);
        var fssValue = Math.Max(valueK + valueK * Math.Pow(mass, 0.2) * ExplorationValueQ, 500);
        var scanValue = fssValue * (body.WasDiscovered ? 1 : FirstDiscoveryMultiplier);
        if (!body.WasMappedByCommander)
        {
            return (long)Math.Round(scanValue);
        }

        var mappedMultiplier = !body.WasDiscovered && !body.WasPreviouslyMapped
            ? FirstDiscoveryMultiplier * FirstDiscoveredFirstMappedMultiplier
            : !body.WasPreviouslyMapped
                ? FirstMappedMultiplier
                : body.WasDiscovered
                    ? DetailedScanMultiplier
                    : FirstDiscoveryMultiplier * DetailedScanMultiplier;
        if (body.MappedWithEfficiency ?? true)
        {
            mappedMultiplier *= EfficiencyMultiplier;
        }

        mappedMultiplier *= OdysseyMappingMultiplier;
        return (long)Math.Round(Math.Max(fssValue * mappedMultiplier, scanValue));
    }

    private static bool TryGetBodyValueFactors(string planetClass, out double baseValue, out double terraformableBonus, out bool alwaysTerraformable)
    {
        var normalized = planetClass.ToLowerInvariant();
        baseValue = 300;
        terraformableBonus = 93_328;
        alwaysTerraformable = false;
        if (normalized.Contains("earthlike"))
        {
            baseValue = 64_831; terraformableBonus = 116_295; alwaysTerraformable = true; return true;
        }
        if (normalized.Contains("ammonia world"))
        {
            baseValue = 96_932; terraformableBonus = 0; return true;
        }
        if (normalized.Contains("water world"))
        {
            baseValue = 64_831; terraformableBonus = 116_295; return true;
        }
        if (normalized.Contains("high metal content"))
        {
            baseValue = 9_654; terraformableBonus = 100_677; return true;
        }
        if (normalized.Contains("metal rich"))
        {
            baseValue = 21_790; terraformableBonus = 65_631; return true;
        }
        if (normalized.Contains("class ii gas giant") || normalized.Contains("sudarsky class ii gas giant"))
        {
            baseValue = 9_654; terraformableBonus = 100_677; return true;
        }
        return normalized.Contains("rocky ice") || normalized.Contains("rocky");
    }

    private static bool IsFleetCarrier(JsonElement root) =>
        !root.TryGetProperty("CarrierType", out var type) ||
        string.Equals(type.GetString(), "FleetCarrier", StringComparison.OrdinalIgnoreCase);

    private static bool IsSquadronCarrier(JsonElement root) =>
        root.TryGetProperty("CarrierType", out var type) &&
        string.Equals(type.GetString(), "SquadronCarrier", StringComparison.OrdinalIgnoreCase);

    private static bool IsSurfaceVehicle(JsonElement root)
    {
        var ship = GetString(root, "Ship") ?? string.Empty;
        var localized = GetString(root, "Ship_Localised") ?? string.Empty;
        return ship.Contains("lander", StringComparison.OrdinalIgnoreCase) ||
               localized.Equals("Nomad", StringComparison.OrdinalIgnoreCase) ||
               localized.Contains("Scarab", StringComparison.OrdinalIgnoreCase) ||
               localized.Contains("Scorpion", StringComparison.OrdinalIgnoreCase);
    }

    private static string? GetShipName(JsonElement root)
    {
        var name = GetString(root, "ShipName");
        var ident = GetString(root, "ShipIdent");
        var type = GetString(root, "Ship_Localised") ?? GetString(root, "Ship");
        if (!string.IsNullOrWhiteSpace(name))
        {
            return string.IsNullOrWhiteSpace(ident) ? name : $"{name}  //  {ident}";
        }
        return type;
    }

    private static string? GetString(JsonElement root, string property) =>
        root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static long? GetLong(JsonElement root, string property) =>
        root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : null;

    private static int? GetInt(JsonElement root, string property) =>
        root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : null;

    private static double? GetDouble(JsonElement root, string property) =>
        root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) ? number : null;

    private static bool? GetBool(JsonElement root, string property)
    {
        if (!root.TryGetProperty(property, out var value)) return null;
        return value.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => null };
    }

    private static DateTime? GetTimestamp(JsonElement root)
    {
        return GetDateTimeUtc(root, "timestamp");
    }

    private static DateTime? GetDateTimeUtc(JsonElement root, string property)
    {
        var value = GetString(root, property);
        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed.UtcDateTime
            : null;
    }

    public void Dispose()
    {
        _disposed = true;
        Stop();
        _httpClient.Dispose();
    }

    private sealed class BodyReward
    {
        public string PlanetClass { get; init; } = string.Empty;
        public bool IsTerraformable { get; init; }
        public double? MassEarths { get; init; }
        public bool WasDiscovered { get; init; }
        public bool WasPreviouslyMapped { get; init; }
        public bool WasMappedByCommander { get; set; }
        public bool? MappedWithEfficiency { get; set; }
        public long Value { get; set; }
    }

    private readonly record struct OrganicReward(long Value, bool FirstFootfallLikely);

    private readonly record struct RouteLeg(
        string StarSystem,
        string StarClass,
        (double X, double Y, double Z)? Position);
}
