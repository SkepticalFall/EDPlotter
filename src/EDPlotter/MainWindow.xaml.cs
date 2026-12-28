using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using EDShared;
using EDSTATS;
using EDPlotter.Models;
using EDPlotter.Services;
using Forms = System.Windows.Forms;
using WpfBrush = System.Windows.Media.Brush;
using WpfBrushes = System.Windows.Media.Brushes;
using WpfButton = System.Windows.Controls.Button;
using WpfClipboard = System.Windows.Clipboard;
using WpfKey = System.Windows.Input.Key;
using WpfKeyEventArgs = System.Windows.Input.KeyEventArgs;
using WpfListBox = System.Windows.Controls.ListBox;
using WpfOpenFileDialog = Microsoft.Win32.OpenFileDialog;
using WpfSaveFileDialog = Microsoft.Win32.SaveFileDialog;
using WpfTextBox = System.Windows.Controls.TextBox;

namespace EDPlotter;

public partial class MainWindow : Window
{
    private const int MaxBoxelTargetCount = 256;
    private static readonly TimeSpan CarrierCooldownDuration = TimeSpan.FromMinutes(5) - TimeSpan.FromSeconds(55);

    public sealed class CarrierChoice
    {
        public long? CarrierId { get; init; }

        public string CarrierType { get; init; } = "FleetCarrier";

        public string Name { get; set; } = string.Empty;

        public string Callsign { get; set; } = string.Empty;

        private string _jumpCountdownText = "NO JUMP SCHEDULED";
        private string _cooldownCountdownText = "NO COOLDOWN DATA";

        public string JumpCountdownText
        {
            get => _jumpCountdownText;
            private set
            {
                if (string.Equals(_jumpCountdownText, value, StringComparison.Ordinal))
                {
                    return;
                }

                _jumpCountdownText = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(JumpCountdownText)));
            }
        }

        public string CooldownCountdownText
        {
            get => _cooldownCountdownText;
            private set
            {
                if (string.Equals(_cooldownCountdownText, value, StringComparison.Ordinal))
                {
                    return;
                }

                _cooldownCountdownText = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CooldownCountdownText)));
            }
        }

        public DateTime? NextDepartureUtc { get; set; }

        public DateTime? CooldownEndsUtc { get; set; }

        public string DisplayName =>
            $"{(CarrierType.Equals("SquadronCarrier", StringComparison.OrdinalIgnoreCase) ? "Squadron" : "Fleet")}  //  " +
            $"{(string.IsNullOrWhiteSpace(Name) ? "Unnamed carrier" : Name)}" +
            (string.IsNullOrWhiteSpace(Callsign) ? string.Empty : $"  ({Callsign})");

        public event PropertyChangedEventHandler? PropertyChanged;

        public void RefreshCountdown(DateTime utcNow)
        {
            JumpCountdownText = NextDepartureUtc is not { } departureUtc
                ? "NO JUMP SCHEDULED"
                : FormatCarrierTimer(departureUtc - utcNow, "DUE");

            CooldownCountdownText = CooldownEndsUtc is not { } cooldownEndsUtc
                ? "NO COOLDOWN DATA"
                : FormatCarrierTimer(cooldownEndsUtc - utcNow, "READY");
        }

        private static string FormatCarrierTimer(TimeSpan remaining, string elapsedLabel)
        {
            if (remaining.TotalSeconds <= 0)
            {
                return elapsedLabel;
            }

            var remainingSeconds = (int)Math.Ceiling(remaining.TotalSeconds);
            return $"T-{remainingSeconds / 60:D2}:{remainingSeconds % 60:D2}";
        }
    }

    private enum ActiveRouteKind
    {
        None,
        Boxel,
        Neutron,
        Carrier
    }

    private readonly AppSettings _settings;
    private readonly JournalWatcher _journalWatcher = new();
    private readonly AutoJumpAutomation _autoJumpAutomation = new();
    private readonly ScreenshotConverter _screenshotConverter = new();
    private readonly SpanshClient _spanshClient = new();
    private readonly EdsmClient _edsmClient = new();
    private readonly StatsTelemetryService _statsTelemetry = new();
    private readonly HashSet<string> _visitedSystems = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CancellationTokenSource> _lookupCancellations = new(StringComparer.OrdinalIgnoreCase);
    private readonly Popup _lookupPopup = new() { AllowsTransparency = true, Placement = PlacementMode.Bottom, StaysOpen = false };
    private readonly WpfListBox _lookupListBox = new() { MaxHeight = 180, MinWidth = 260 };
    private readonly DispatcherTimer _carrierTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly Dictionary<CarrierDataView, CarrierDataWindow> _carrierDataWindows = [];
    private CarrierState _carrier = new();
    private IReadOnlyList<JournalUpdate> _carrierJournalUpdates = [];
    private long? _selectedCarrierId;
    private string _selectedCarrierType = "FleetCarrier";
    private bool _changingCarrierSelection;
    private DateTime? _lastJournalUpdateUtc;
    private DateTime? _lastMiningCargoWriteUtc;
    private int _miningCargoCount;
    private int _miningLimpetCount;
    private int _miningCargoCapacity;
    private bool _hasMiningCargoSnapshot;
    private SurfaceMiningTarget? _miningTarget;
    private string? _miningTargetSignature;
    private string _currentBody = string.Empty;
    private double? _currentLatitude;
    private double? _currentLongitude;
    private DateTime? _miningSessionStartedUtc;
    private DateTime? _miningSessionEndedUtc;
    private int _miningSessionStartingCargo;
    private int _miningSessionLastCargo;
    private int _miningSessionCollectedCargo;

    private ActiveRouteKind _activeRouteKind = ActiveRouteKind.None;
    private int _boxelIndex = -1;
    private int _neutronIndex = -1;
    private int _carrierIndex = -1;
    private string _currentSystem = string.Empty;
    private string _commander = string.Empty;
    private CancellationTokenSource? _routeCancellation;
    private WpfTextBox? _lookupTargetTextBox;
    private bool _applyingLookupSuggestion;
    private bool _lookupsEnabled;
    private bool _applyingSettingsToUi;

    public ObservableCollection<TargetItem> BoxelTargets { get; } = [];

    public ObservableCollection<TargetItem> NeutronTargets { get; } = [];

    public ObservableCollection<TargetItem> CarrierTargets { get; } = [];

    public ObservableCollection<CarrierFactItem> CarrierFacts { get; } = [];

    public ObservableCollection<CarrierJumpRecord> CarrierJumpHistory { get; } = [];

    public ObservableCollection<CarrierManifestItem> CarrierManifest { get; } = [];

    public ObservableCollection<MiningCargoItem> MiningCargoItems { get; } = [];

    public ObservableCollection<SurfaceMiningSiteNote> MiningSiteNotes { get; } = [];

    public ObservableCollection<SurfaceMiningSavedLocation> MiningSavedLocations { get; } = [];

    public ObservableCollection<CarrierChoice> CarrierChoices { get; } = [];

    public MainWindow()
    {
        _settings = StorageService.LoadSettings();
        InitializeComponent();
        InitializeSystemCopyMenus();
        TradePlotterTab.SetRealizedProfit(_settings.TradePlotterProfitTally);
        InitializeLookupDropdown();
        ApplyWindowIcon();
        RestoreWindowPlacement();
        DataContext = this;
        LoadSurfaceMiningSavedLocations();
        UpdateMiningPositionDisplay();

        ApplySettingsToUi();
        LoadWorkspaceState();
        HookServices();
        _statsTelemetry.StateUpdated += StatsTelemetry_StateUpdated;
        _statsTelemetry.SetExobiologyEarningsResetUtc(_settings.ExobiologyEarningsResetUtc);
        _statsTelemetry.Start(_settings.JournalFolder);
        _carrierTimer.Tick += (_, _) =>
        {
            RefreshCarrierCountdowns();
            UpdateCarrierSummary();
            UpdateJournalFreshness();
            RefreshMiningCargoSnapshot();
            RefreshMiningTarget();
            UpdateMiningSessionDisplay();
        };
        _carrierTimer.Start();
        _lookupsEnabled = true;
        QueueSystemLookup(BoxelPrefixTextBox);
        QueueSystemLookup(NeutronSourceTextBox);
        QueueSystemLookup(NeutronDestinationTextBox);
        QueueSystemLookup(CarrierSourceTextBox);
        QueueSystemLookup(CarrierDestinationTextBox);
        UpdateNeutronSourceFromCurrentSystem();
        RefreshJournalWatcher();
        RefreshMiningCargoSnapshot();
        RefreshMiningTarget();
        UpdateMiningSessionDisplay();
        StartScreenshotWatcher();
        UpdateAllRouteSummaries();
    }

    private void ApplyWindowIcon()
    {
        try
        {
            var processPath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(processPath))
            {
                return;
            }

            using var icon = System.Drawing.Icon.ExtractAssociatedIcon(processPath);
            if (icon is null)
            {
                return;
            }

            Icon = Imaging.CreateBitmapSourceFromHIcon(
                icon.Handle,
                Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());
        }
        catch
        {
            // The application icon is cosmetic; startup should never depend on it.
        }
    }

    private void RestoreWindowPlacement()
    {
        var maxWidth = Math.Max(MinWidth, SystemParameters.VirtualScreenWidth);
        var maxHeight = Math.Max(MinHeight, SystemParameters.VirtualScreenHeight);
        if (_settings.WindowWidth is { } savedWidth && double.IsFinite(savedWidth))
        {
            Width = Math.Clamp(savedWidth, MinWidth, maxWidth);
        }
        if (_settings.WindowHeight is { } savedHeight && double.IsFinite(savedHeight))
        {
            Height = Math.Clamp(savedHeight, MinHeight, maxHeight);
        }

        if (_settings.WindowLeft is { } savedLeft && _settings.WindowTop is { } savedTop &&
            double.IsFinite(savedLeft) && double.IsFinite(savedTop))
        {
            var virtualLeft = SystemParameters.VirtualScreenLeft;
            var virtualTop = SystemParameters.VirtualScreenTop;
            var virtualRight = virtualLeft + SystemParameters.VirtualScreenWidth;
            var virtualBottom = virtualTop + SystemParameters.VirtualScreenHeight;
            var isVisible = savedLeft + Width > virtualLeft + 100 && savedLeft < virtualRight - 100 &&
                            savedTop + Height > virtualTop + 40 && savedTop < virtualBottom - 40;
            if (isVisible)
            {
                Left = savedLeft;
                Top = savedTop;
            }
            else
            {
                WindowStartupLocation = WindowStartupLocation.CenterScreen;
            }
        }
        else
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        if (_settings.WindowWasMaximized)
        {
            WindowState = WindowState.Maximized;
        }
    }

    private void CaptureWindowPlacement()
    {
        var bounds = WindowState == WindowState.Normal
            ? new Rect(Left, Top, ActualWidth, ActualHeight)
            : RestoreBounds;
        if (!bounds.IsEmpty && bounds.Width >= MinWidth && bounds.Height >= MinHeight &&
            double.IsFinite(bounds.Left) && double.IsFinite(bounds.Top))
        {
            _settings.WindowLeft = bounds.Left;
            _settings.WindowTop = bounds.Top;
            _settings.WindowWidth = bounds.Width;
            _settings.WindowHeight = bounds.Height;
        }
        _settings.WindowWasMaximized = WindowState == WindowState.Maximized ||
                                       (WindowState == WindowState.Minimized && _settings.WindowWasMaximized);
    }

    private static string NormalizeAutomationKeyName(string? value, WpfKey fallback)
    {
        if (!Enum.TryParse<WpfKey>(value, ignoreCase: true, out var key) || key == WpfKey.None ||
            KeyInterop.VirtualKeyFromKey(key) is <= 0 or > ushort.MaxValue)
        {
            key = fallback;
        }
        return key.ToString();
    }

    private static ushort GetAutomationVirtualKey(string? value, WpfKey fallback) =>
        (ushort)KeyInterop.VirtualKeyFromKey(Enum.TryParse<WpfKey>(value, ignoreCase: true, out var key) && key != WpfKey.None
            ? key
            : fallback);

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || e.ButtonState != MouseButtonState.Pressed)
        {
            return;
        }

        if (e.ClickCount == 2)
        {
            WindowState = WindowState == WindowState.Maximized
                ? WindowState.Normal
                : WindowState.Maximized;
            return;
        }

        if (WindowState == WindowState.Maximized)
        {
            WindowState = WindowState.Normal;
        }

        DragMove();
    }

    private void MinimizeWindowButton_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState.Minimized;

    private void MaximizeWindowButton_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;

    private void CloseWindowButton_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        _routeCancellation?.Cancel();
        CaptureWindowPlacement();
        CaptureSettingsFromUi();
        StorageService.SaveSettings(_settings);
        SaveWorkspaceState();
        _journalWatcher.Dispose();
        _statsTelemetry.StateUpdated -= StatsTelemetry_StateUpdated;
        _statsTelemetry.Dispose();
        _screenshotConverter.Dispose();
        _autoJumpAutomation.Dispose();
        _carrierTimer.Stop();
        base.OnClosed(e);
    }

    private void HookServices()
    {
        TradePlotterTab.RealizedProfitChanged += profit =>
        {
            _settings.TradePlotterProfitTally = profit;
            StorageService.SaveSettings(_settings);
        };
        _journalWatcher.JournalEvent += (_, update) => Dispatcher.Invoke(() =>
        {
            _lastJournalUpdateUtc = update.TimestampUtc ?? DateTime.UtcNow;
            UpdateJournalFreshness();
            HandleJournalUpdate(update);
            TradePlotterTab.HandleJournalUpdate(update);
            if (!update.IsInitialSnapshot && update.EventName.Equals("FSDJump", StringComparison.Ordinal))
            {
                _autoJumpAutomation.TriggerJump();
            }
        });
        _autoJumpAutomation.StatusUpdated += (_, message) => Dispatcher.Invoke(() => UpdateAutoJumpStatus(message));
        _journalWatcher.VisitedSystemsLoaded += (_, args) => Dispatcher.Invoke(() =>
        {
            _visitedSystems.Clear();
            foreach (var system in args.Systems)
            {
                _visitedSystems.Add(system);
            }

            VisitedText.Text = $"Visited loaded: {_visitedSystems.Count:N0}";
        });
        _journalWatcher.CarrierEventsLoaded += (_, args) => Dispatcher.Invoke(() => LoadCarrierSnapshot(args.Events));
        _journalWatcher.StatusChanged += (_, message) => Dispatcher.Invoke(() => Log(message));
        _screenshotConverter.StatusChanged += (_, message) => Dispatcher.Invoke(() =>
        {
            ScreenshotStatusText.Text = message;
            Log(message);
        });
    }

    private void StatsTelemetry_StateUpdated(object? sender, StatsSnapshot snapshot)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
        {
            return;
        }

        Dispatcher.Invoke(() =>
        {
            _currentSystem = string.IsNullOrWhiteSpace(snapshot.CurrentSystem)
                ? _currentSystem
                : snapshot.CurrentSystem;
            _currentBody = snapshot.CurrentBody;
            _currentLatitude = snapshot.Latitude;
            _currentLongitude = snapshot.Longitude;
            UpdateMiningPositionDisplay();

            ExobiologyProfitText.Text = $"EXO-BIO EARNINGS  ·  {snapshot.ExobiologyRewards:N0} CR";
            if (snapshot.CurrentSurfaceTemperatureKelvin is not { } kelvin)
            {
                CurrentTemperatureText.Text = "TEMP  ·  K —  ·  C —  ·  F —";
                return;
            }

            var celsius = kelvin - 273.15;
            var fahrenheit = celsius * (9d / 5d) + 32d;
            CurrentTemperatureText.Text = $"TEMP  ·  K {kelvin:N1}  ·  C {celsius:N1}  ·  F {fahrenheit:N1}";
        });
    }

    private void ResetExobiologyEarningsButton_Click(object sender, RoutedEventArgs e)
    {
        var previousResetUtc = _settings.ExobiologyEarningsResetUtc;
        var resetUtc = DateTime.UtcNow;
        _settings.ExobiologyEarningsResetUtc = resetUtc;

        try
        {
            StorageService.SaveSettings(_settings);
            _statsTelemetry.ResetExobiologyEarnings(resetUtc);
            Log("Exobiology earnings reset. New organic scans will start the tally again.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _settings.ExobiologyEarningsResetUtc = previousResetUtc;
            Log($"Could not reset exobiology earnings: {ex.Message}");
        }
    }

    private void InitializeLookupDropdown()
    {
        var border = new Border
        {
            BorderThickness = new Thickness(1),
            MaxHeight = 190
        };
        border.SetResourceReference(Border.BackgroundProperty, "PanelBrush");
        border.SetResourceReference(Border.BorderBrushProperty, "BorderBrushSoft");

        _lookupListBox.SetResourceReference(System.Windows.Controls.Control.BackgroundProperty, "PanelBrush");
        _lookupListBox.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, "TextBrush");
        _lookupListBox.SetResourceReference(System.Windows.Controls.Control.BorderBrushProperty, "BorderBrushSoft");
        _lookupListBox.MouseLeftButtonUp += (_, _) => ApplySelectedLookupSuggestion();
        border.Child = _lookupListBox;
        _lookupPopup.Child = border;

        foreach (var textBox in GetLookupTextBoxes())
        {
            textBox.PreviewKeyDown += LookupTextBox_PreviewKeyDown;
            textBox.GotKeyboardFocus += (_, _) => QueueSystemLookup(textBox);
        }
    }

    private void ApplySettingsToUi()
    {
        _applyingSettingsToUi = true;
        _currentSystem = _settings.LastCurrentSystem;
        _commander = _settings.LastCommander;

        CommanderText.Text = string.IsNullOrWhiteSpace(_commander) ? "Unknown" : _commander;
        CurrentSystemText.Text = string.IsNullOrWhiteSpace(_currentSystem) ? "Unknown" : _currentSystem;
        BoxelPrefixTextBox.Text = _settings.LastBoxelPrefix;
        BoxelStartTextBox.Text = _settings.LastBoxelStart.ToString(CultureInfo.InvariantCulture);
        BoxelCountTextBox.Text = _settings.LastBoxelCount.ToString(CultureInfo.InvariantCulture);
        BoxelSkipVisitedCheckBox.IsChecked = _settings.LastBoxelSkipVisited;
        BoxelSkipEdsmCheckBox.IsChecked = _settings.LastBoxelSkipEdsm;
        JumpRangeTextBox.Text = _settings.LastJumpRange.ToString(CultureInfo.InvariantCulture);
        EfficiencyTextBox.Text = _settings.LastEfficiency.ToString(CultureInfo.InvariantCulture);
        JournalFolderTextBox.Text = _settings.JournalFolder;
        ScreenshotInputTextBox.Text = _settings.ScreenshotInputFolder;
        ScreenshotOutputTextBox.Text = _settings.ScreenshotOutputFolder;
        ScreenshotFormatTextBox.Text = _settings.ScreenshotNameFormat;
        _settings.ConvertScreenshots = true;
        ConvertScreenshotsCheckBox.IsChecked = true;
        ConvertScreenshotsCheckBox.IsEnabled = false;
        AutoCopyCheckBox.IsChecked = _settings.AutoCopyNextSystem;
        AutoHonkCheckBox.IsChecked = _settings.AutoHonkEnabled;
        AutoMapCheckBox.IsChecked = _settings.AutoMapEnabled;
        _settings.AutoHonkKey = NormalizeAutomationKeyName(_settings.AutoHonkKey, WpfKey.C);
        _settings.AutoMapKey = NormalizeAutomationKeyName(_settings.AutoMapKey, WpfKey.M);
        AutoHonkKeyTextBox.Text = _settings.AutoHonkKey;
        AutoMapKeyTextBox.Text = _settings.AutoMapKey;
        _autoJumpAutomation.AutoHonkEnabled = _settings.AutoHonkEnabled;
        _autoJumpAutomation.AutoMapEnabled = _settings.AutoMapEnabled;
        _autoJumpAutomation.AutoHonkVirtualKey = GetAutomationVirtualKey(_settings.AutoHonkKey, WpfKey.C);
        _autoJumpAutomation.AutoMapVirtualKey = GetAutomationVirtualKey(_settings.AutoMapKey, WpfKey.M);
        _applyingSettingsToUi = false;
        UpdateAutoJumpStatus(_autoJumpAutomation.Status);
    }

    private void CaptureSettingsFromUi()
    {
        _settings.LastCurrentSystem = _currentSystem;
        _settings.LastCommander = _commander;
        _settings.LastBoxelPrefix = BoxelPrefixTextBox.Text.Trim();
        _settings.LastBoxelStart = ParseInt(BoxelStartTextBox.Text, 0);
        _settings.LastBoxelCount = Math.Clamp(ParseInt(BoxelCountTextBox.Text, MaxBoxelTargetCount), 1, MaxBoxelTargetCount);
        _settings.LastBoxelSkipVisited = BoxelSkipVisitedCheckBox.IsChecked == true;
        _settings.LastBoxelSkipEdsm = BoxelSkipEdsmCheckBox.IsChecked == true;
        _settings.LastJumpRange = ParseDouble(JumpRangeTextBox.Text, 70);
        _settings.LastEfficiency = ParseDouble(EfficiencyTextBox.Text, 60);
        _settings.JournalFolder = JournalFolderTextBox.Text.Trim();
        _settings.ScreenshotInputFolder = ScreenshotInputTextBox.Text.Trim();
        _settings.ScreenshotOutputFolder = ScreenshotOutputTextBox.Text.Trim();
        _settings.ScreenshotNameFormat = ScreenshotFormatTextBox.Text.Trim();
        _settings.ConvertScreenshots = true;
        ConvertScreenshotsCheckBox.IsChecked = true;
        _settings.AutoCopyNextSystem = AutoCopyCheckBox.IsChecked == true;
        _settings.AutoHonkEnabled = AutoHonkCheckBox.IsChecked == true;
        _settings.AutoMapEnabled = AutoMapCheckBox.IsChecked == true;
        _settings.AutoHonkKey = NormalizeAutomationKeyName(AutoHonkKeyTextBox.Text, WpfKey.C);
        _settings.AutoMapKey = NormalizeAutomationKeyName(AutoMapKeyTextBox.Text, WpfKey.M);
        _autoJumpAutomation.AutoHonkEnabled = _settings.AutoHonkEnabled;
        _autoJumpAutomation.AutoMapEnabled = _settings.AutoMapEnabled;
        _autoJumpAutomation.AutoHonkVirtualKey = GetAutomationVirtualKey(_settings.AutoHonkKey, WpfKey.C);
        _autoJumpAutomation.AutoMapVirtualKey = GetAutomationVirtualKey(_settings.AutoMapKey, WpfKey.M);
    }

    private void LoadWorkspaceState()
    {
        var state = StorageService.LoadWorkspace();

        if (state.CurrentSurvey is not null)
        {
            BoxelPrefixTextBox.Text = state.CurrentSurvey.Prefix;
            BoxelStartTextBox.Text = state.CurrentSurvey.StartIndex.ToString(CultureInfo.InvariantCulture);
            BoxelCountTextBox.Text = state.CurrentSurvey.Count.ToString(CultureInfo.InvariantCulture);
            BoxelSkipVisitedCheckBox.IsChecked = state.CurrentSurvey.SkipVisitedSystems;
            BoxelSkipEdsmCheckBox.IsChecked = state.CurrentSurvey.SkipEdsmSystems;
            ReplaceTargets(BoxelTargets, state.CurrentSurvey.Targets);
            SortBoxelTargetsByNumber();
            _boxelIndex = ClampRouteIndex(state.BoxelIndex, BoxelTargets);
            MarkNext(BoxelTargets, _boxelIndex);
        }

        if (state.CurrentNeutronRoute is not null)
        {
            NeutronSourceTextBox.Text = state.CurrentNeutronRoute.Source;
            NeutronDestinationTextBox.Text = state.CurrentNeutronRoute.Destination;
            JumpRangeTextBox.Text = state.CurrentNeutronRoute.Range.ToString(CultureInfo.InvariantCulture);
            EfficiencyTextBox.Text = state.CurrentNeutronRoute.Efficiency.ToString(CultureInfo.InvariantCulture);
            NeutronModeComboBox.SelectedIndex = state.CurrentNeutronRoute.Mode == NeutronMode.CaspianOvercharge ? 1 : 0;
            ReplaceTargets(NeutronTargets, state.CurrentNeutronRoute.Targets);
            _neutronIndex = ClampRouteIndex(state.NeutronIndex, NeutronTargets);
            MarkNext(NeutronTargets, _neutronIndex);
        }

        if (state.CurrentCarrierRoute is not null)
        {
            CarrierSourceTextBox.Text = state.CurrentCarrierRoute.Source;
            CarrierDestinationTextBox.Text = state.CurrentCarrierRoute.Destination;
            ReplaceTargets(CarrierTargets, state.CurrentCarrierRoute.Targets);
            _carrierIndex = ClampRouteIndex(state.CarrierIndex, CarrierTargets);
            MarkNext(CarrierTargets, _carrierIndex);
        }

        _carrier = state.Carrier ?? new CarrierState();
        _selectedCarrierId = state.SelectedCarrierId;
        _selectedCarrierType = string.IsNullOrWhiteSpace(state.SelectedCarrierType)
            ? "FleetCarrier"
            : state.SelectedCarrierType;
        ReplaceCarrierFacts(state.CarrierFacts);
        ReplaceCarrierJumpHistory(state.CarrierJumpHistory);
        ReplaceCarrierManifest(state.CarrierManifest);
        _activeRouteKind = ParseActiveRouteKind(state.ActiveRouteKind);

        if (BoxelTargets.Count > 0 || NeutronTargets.Count > 0 || CarrierTargets.Count > 0)
        {
            Log("Restored previous workspace.");
        }

        UpdateCarrierSummary();
    }

    private void SaveWorkspaceState()
    {
        try
        {
            var state = new WorkspaceState
            {
                CurrentSurvey = BoxelTargets.Count > 0
                    ? new SavedSurvey
                    {
                        Name = "Auto-saved Boxel Survey",
                        Prefix = NormalizeBoxelPrefix(BoxelPrefixTextBox.Text),
                        StartIndex = ParseInt(BoxelStartTextBox.Text, 0),
                        Count = ParseInt(BoxelCountTextBox.Text, BoxelTargets.Count),
                        SkipVisitedSystems = BoxelSkipVisitedCheckBox.IsChecked == true,
                        SkipEdsmSystems = BoxelSkipEdsmCheckBox.IsChecked == true,
                        Targets = new ObservableCollection<TargetItem>(BoxelTargets)
                    }
                    : null,
                CurrentNeutronRoute = NeutronTargets.Count > 0
                    ? new SavedNeutronRoute
                    {
                        Name = "Auto-saved Neutron Route",
                        Source = NeutronSourceTextBox.Text.Trim(),
                        Destination = NeutronDestinationTextBox.Text.Trim(),
                        Range = ParseDouble(JumpRangeTextBox.Text, 0),
                        Efficiency = ParseDouble(EfficiencyTextBox.Text, 60),
                        Mode = GetSelectedNeutronMode(),
                        Targets = new ObservableCollection<TargetItem>(NeutronTargets)
                    }
                    : null,
                CurrentCarrierRoute = CarrierTargets.Count > 0
                    ? new SavedCarrierRoute
                    {
                        Name = "Auto-saved Fleet Carrier Course",
                        Source = CarrierSourceTextBox.Text.Trim(),
                        Destination = CarrierDestinationTextBox.Text.Trim(),
                        Targets = new ObservableCollection<TargetItem>(CarrierTargets)
                    }
                    : null,
                Carrier = _carrier,
                CarrierFacts = new ObservableCollection<CarrierFactItem>(CarrierFacts),
                CarrierJumpHistory = new ObservableCollection<CarrierJumpRecord>(CarrierJumpHistory),
                CarrierManifest = new ObservableCollection<CarrierManifestItem>(CarrierManifest),
                BoxelIndex = _boxelIndex,
                NeutronIndex = _neutronIndex,
                CarrierIndex = _carrierIndex,
                SelectedCarrierId = _selectedCarrierId,
                SelectedCarrierType = _selectedCarrierType,
                ActiveRouteKind = _activeRouteKind.ToString()
            };

            StorageService.SaveWorkspace(state);
        }
        catch (Exception ex)
        {
            Log($"Workspace auto-save failed: {ex.Message}");
        }
    }

    private void UpdateNeutronSourceFromCurrentSystem()
    {
        if (string.IsNullOrWhiteSpace(_currentSystem) || NeutronSourceTextBox is null)
        {
            return;
        }

        if (!SameSystem(NeutronSourceTextBox.Text, _currentSystem))
        {
            NeutronSourceTextBox.Text = _currentSystem;
        }
    }

    private void RefreshJournalWatcher()
    {
        CaptureSettingsFromUi();
        _hasMiningCargoSnapshot = false;
        _lastMiningCargoWriteUtc = null;
        _miningCargoCount = 0;
        _miningLimpetCount = 0;
        _miningCargoCapacity = 0;
        MiningCargoItems.Clear();
        UpdateMiningSummary();
        _lastJournalUpdateUtc = Directory.Exists(_settings.JournalFolder)
            ? Directory.EnumerateFiles(_settings.JournalFolder, "Journal*.log")
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .Select(path => (DateTime?)File.GetLastWriteTimeUtc(path))
                .FirstOrDefault()
            : null;
        _journalWatcher.Start(_settings.JournalFolder);
        TradePlotterTab.SetJournalFolder(_settings.JournalFolder);
        RefreshMiningCargoSnapshot();
        UpdateJournalFreshness();
    }

    private void UpdateJournalFreshness()
    {
        if (JournalFreshnessText is null || JournalFreshnessDot is null)
        {
            return;
        }

        if (_lastJournalUpdateUtc is null)
        {
            JournalFreshnessText.Text = "JOURNAL · WAITING";
            JournalFreshnessDot.Fill = WpfBrushes.Gray;
            AutomationProperties.SetName(JournalFreshnessText, "Journal is waiting for data");
            return;
        }

        var age = DateTime.UtcNow - DateTime.SpecifyKind(_lastJournalUpdateUtc.Value, DateTimeKind.Utc);
        if (age < TimeSpan.Zero)
        {
            age = TimeSpan.Zero;
        }

        var ageText = age < TimeSpan.FromSeconds(5)
            ? "JUST NOW"
            : age < TimeSpan.FromMinutes(1)
                ? $"{Math.Max(1, (int)age.TotalSeconds)}S AGO"
                : age < TimeSpan.FromHours(1)
                    ? $"{Math.Max(1, (int)age.TotalMinutes)}M AGO"
                    : age < TimeSpan.FromDays(1)
                        ? $"{Math.Max(1, (int)age.TotalHours)}H AGO"
                        : $"{Math.Max(1, (int)age.TotalDays)}D AGO";
        JournalFreshnessText.Text = $"JOURNAL · {ageText}";
        JournalFreshnessDot.Fill = FindResource(age >= TimeSpan.FromMinutes(5) ? "WarningBrush" : "GoodBrush") as WpfBrush
            ?? WpfBrushes.Gray;
        JournalFreshnessText.ToolTip = $"Latest journal event: {_lastJournalUpdateUtc.Value.ToLocalTime():g}";
        AutomationProperties.SetName(JournalFreshnessText, $"Journal updated {ageText.ToLowerInvariant()}");
    }

    private void SystemLookupTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_lookupsEnabled || _applyingLookupSuggestion || sender is not WpfTextBox textBox)
        {
            return;
        }

        QueueSystemLookup(textBox);
    }

    private void BoxelStartTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_lookupsEnabled)
        {
            QueueSystemLookup(BoxelPrefixTextBox);
        }
    }

    private async void SystemLookupTextBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (!_lookupsEnabled || sender is not WpfTextBox textBox || textBox == BoxelPrefixTextBox)
        {
            return;
        }

        var value = textBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        try
        {
            var canonical = await ResolveExactSpanshSystemAsync(value, CancellationToken.None);
            if (!string.IsNullOrWhiteSpace(canonical) && !SameSystem(value, canonical))
            {
                textBox.Text = canonical;
            }
        }
        catch
        {
            // The live status text already reports lookup failures; losing focus should stay quiet.
        }
    }

    private void QueueSystemLookup(WpfTextBox textBox)
    {
        var lookup = GetLookupDescriptor(textBox);
        if (lookup is null)
        {
            return;
        }

        var (key, label, query, statusText, allowUnknown) = lookup.Value;
        _lookupCancellations.TryGetValue(key, out var previous);
        previous?.Cancel();
        previous?.Dispose();

        if (string.IsNullOrWhiteSpace(query))
        {
            SetLookupStatus(statusText, $"{label}: waiting for input", "muted");
            HideLookupSuggestions(textBox);
            return;
        }

        var cancellation = new CancellationTokenSource();
        _lookupCancellations[key] = cancellation;

        Task.Run(async () =>
        {
            try
            {
                await Task.Delay(650, cancellation.Token).ConfigureAwait(false);
                var names = await _spanshClient.SearchSystemNamesAsync(query, cancellation.Token).ConfigureAwait(false);
                cancellation.Token.ThrowIfCancellationRequested();

                Dispatcher.Invoke(() =>
                {
                    var currentLookup = GetLookupDescriptor(textBox);
                    if (currentLookup is null ||
                        !string.Equals(currentLookup.Value.Key, key, StringComparison.OrdinalIgnoreCase) ||
                        !string.Equals(currentLookup.Value.Query, query, StringComparison.OrdinalIgnoreCase))
                    {
                        return;
                    }

                    ShowLookupSuggestions(textBox, names);

                    var exact = names.FirstOrDefault(name => SameSystem(name, query));
                    if (exact is not null)
                    {
                        SetLookupStatus(statusText, $"{label}: Spansh exact match: {exact}", "good");
                        return;
                    }

                    if (names.Count > 0)
                    {
                        var suggestions = string.Join(", ", names.Take(3));
                        SetLookupStatus(statusText, $"{label}: closest on Spansh: {suggestions}", "warn");
                        return;
                    }

                    SetLookupStatus(
                        statusText,
                        allowUnknown
                            ? $"{label}: not found on Spansh; generated systems may still be valid"
                            : $"{label}: not found on Spansh",
                        allowUnknown ? "warn" : "bad");
                });
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Dispatcher.Invoke(() =>
                {
                    HideLookupSuggestions(textBox);
                    SetLookupStatus(statusText, $"{label}: Spansh lookup failed: {ex.Message}", "bad");
                });
            }
        });
    }

    private IEnumerable<WpfTextBox> GetLookupTextBoxes()
    {
        yield return BoxelPrefixTextBox;
        yield return NeutronSourceTextBox;
        yield return NeutronDestinationTextBox;
        yield return CarrierSourceTextBox;
        yield return CarrierDestinationTextBox;
    }

    private void ShowLookupSuggestions(WpfTextBox textBox, IReadOnlyList<string> names)
    {
        if (names.Count == 0 || !textBox.IsKeyboardFocusWithin)
        {
            HideLookupSuggestions(textBox);
            return;
        }

        var suggestions = names
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(8)
            .ToList();

        if (suggestions.Count == 0)
        {
            HideLookupSuggestions(textBox);
            return;
        }

        _lookupTargetTextBox = textBox;
        _lookupListBox.ItemsSource = suggestions;
        _lookupListBox.SelectedIndex = 0;
        _lookupListBox.MinWidth = Math.Max(260, textBox.ActualWidth);
        _lookupPopup.PlacementTarget = textBox;
        _lookupPopup.IsOpen = true;
    }

    private void HideLookupSuggestions(WpfTextBox? textBox = null)
    {
        if (textBox is not null && _lookupTargetTextBox is not null && textBox != _lookupTargetTextBox)
        {
            return;
        }

        _lookupPopup.IsOpen = false;
        _lookupTargetTextBox = null;
        _lookupListBox.ItemsSource = null;
    }

    private void LookupTextBox_PreviewKeyDown(object sender, WpfKeyEventArgs e)
    {
        if (_lookupPopup.IsOpen != true ||
            sender is not WpfTextBox textBox ||
            textBox != _lookupTargetTextBox ||
            _lookupListBox.Items.Count == 0)
        {
            return;
        }

        if (e.Key == WpfKey.Down)
        {
            _lookupListBox.SelectedIndex = Math.Min(_lookupListBox.Items.Count - 1, _lookupListBox.SelectedIndex + 1);
            _lookupListBox.ScrollIntoView(_lookupListBox.SelectedItem);
            e.Handled = true;
        }
        else if (e.Key == WpfKey.Up)
        {
            _lookupListBox.SelectedIndex = Math.Max(0, _lookupListBox.SelectedIndex - 1);
            _lookupListBox.ScrollIntoView(_lookupListBox.SelectedItem);
            e.Handled = true;
        }
        else if (e.Key is WpfKey.Enter or WpfKey.Tab)
        {
            ApplySelectedLookupSuggestion();
            e.Handled = true;
        }
        else if (e.Key == WpfKey.Escape)
        {
            HideLookupSuggestions(textBox);
            e.Handled = true;
        }
    }

    private void ApplySelectedLookupSuggestion()
    {
        if (_lookupTargetTextBox is null || _lookupListBox.SelectedItem is not string selected)
        {
            return;
        }

        var textBox = _lookupTargetTextBox;
        _applyingLookupSuggestion = true;
        textBox.Text = selected;
        textBox.CaretIndex = selected.Length;
        _applyingLookupSuggestion = false;

        HideLookupSuggestions(textBox);
        if (GetLookupDescriptor(textBox) is { } lookup)
        {
            SetLookupStatus(lookup.StatusText, $"{lookup.Label}: Spansh exact match: {selected}", "good");
        }

        textBox.Focus();
    }

    private (string Key, string Label, string Query, TextBlock StatusText, bool AllowUnknown)? GetLookupDescriptor(WpfTextBox textBox)
    {
        if (textBox == BoxelPrefixTextBox)
        {
            return ("Boxel", "Boxel prefix", BoxelPrefixTextBox.Text.Trim(), BoxelLookupText, true);
        }

        if (textBox == NeutronSourceTextBox)
        {
            return ("NeutronSource", "From", NeutronSourceTextBox.Text.Trim(), NeutronSourceLookupText, false);
        }

        if (textBox == NeutronDestinationTextBox)
        {
            return ("NeutronDestination", "To", NeutronDestinationTextBox.Text.Trim(), NeutronDestinationLookupText, false);
        }

        if (textBox == CarrierSourceTextBox)
        {
            return ("CarrierSource", "From", CarrierSourceTextBox.Text.Trim(), CarrierSourceLookupText, false);
        }

        if (textBox == CarrierDestinationTextBox)
        {
            return ("CarrierDestination", "To", CarrierDestinationTextBox.Text.Trim(), CarrierDestinationLookupText, false);
        }

        return null;
    }

    private string BuildBoxelLookupQuery()
    {
        var raw = BoxelPrefixTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        if (Regex.IsMatch(raw, @"-\d+$"))
        {
            return raw;
        }

        return $"{NormalizeBoxelPrefix(raw)}{ParseInt(BoxelStartTextBox.Text, 0)}";
    }

    private void SetLookupStatus(TextBlock textBlock, string message, string tone)
    {
        textBlock.Text = message;
        textBlock.Foreground = tone switch
        {
            "good" => FindResource("AccentBrush") as WpfBrush,
            "warn" => FindResource("WarningBrush") as WpfBrush,
            "bad" => FindResource("TextBrush") as WpfBrush,
            _ => FindResource("MutedTextBrush") as WpfBrush
        } ?? WpfBrushes.White;
    }

    private async Task<string?> ResolveExactSpanshSystemAsync(string system, CancellationToken cancellationToken)
    {
        var names = await _spanshClient.SearchSystemNamesAsync(system, cancellationToken).ConfigureAwait(false);
        return names.FirstOrDefault(name => SameSystem(name, system));
    }

    private async Task<string?> RequireSpanshSystemAsync(string system, string label, CancellationToken cancellationToken)
    {
        var names = await _spanshClient.SearchSystemNamesAsync(system, cancellationToken).ConfigureAwait(false);
        var exact = names.FirstOrDefault(name => SameSystem(name, system));
        if (exact is not null)
        {
            return exact;
        }

        var suggestions = names.Count > 0 ? $" Closest: {string.Join(", ", names.Take(3))}" : string.Empty;
        Log($"{label} system is not an exact Spansh match: {system}.{suggestions}");
        return null;
    }

    private void HandleJournalUpdate(JournalUpdate update)
    {
        if (update.IsMiningEvent &&
            TryGetInt(update.Properties, out var cargoCapacity, "CargoCapacity"))
        {
            _miningCargoCapacity = Math.Max(0, cargoCapacity);
            UpdateMiningSummary();
        }

        if (update.IsCarrierEvent)
        {
            if (!update.IsInitialSnapshot)
            {
                _carrierJournalUpdates = _carrierJournalUpdates
                    .Append(update)
                    .OrderBy(item => item.TimestampUtc ?? DateTime.MinValue)
                    .ToList();
                UpdateCarrierCooldowns();
            }

            ApplyCarrierJournalUpdate(update, replay: update.IsInitialSnapshot);
        }

        if (!string.IsNullOrWhiteSpace(update.Commander))
        {
            _commander = update.Commander;
            CommanderText.Text = _commander;
        }

        if (!string.IsNullOrWhiteSpace(update.StarSystem))
        {
            _currentSystem = update.StarSystem;
            CurrentSystemText.Text = _currentSystem;
            UpdateNeutronSourceFromCurrentSystem();
            _visitedSystems.Add(_currentSystem);
            VisitedText.Text = $"Visited loaded: {_visitedSystems.Count:N0}";

            if (!update.IsInitialSnapshot)
            {
                Log($"Arrived: {_currentSystem}");
                AdvanceActiveRouteIfArrived(_currentSystem);
            }
        }
    }

    private void RefreshMiningCargoSnapshot()
    {
        var snapshot = MiningTelemetry.ReadCargoSnapshot(_settings.JournalFolder);
        if (snapshot is null)
        {
            if (!_hasMiningCargoSnapshot)
            {
                UpdateMiningSummary();
            }

            return;
        }

        if (_hasMiningCargoSnapshot && snapshot.LastWriteUtc == _lastMiningCargoWriteUtc)
        {
            return;
        }

        _hasMiningCargoSnapshot = true;
        _lastMiningCargoWriteUtc = snapshot.LastWriteUtc;
        _miningCargoCount = snapshot.CargoCount;
        _miningLimpetCount = snapshot.LimpetCount;
        ReplaceMiningCargoItems(snapshot.Inventory);
        TrackMiningSessionCargo();
        UpdateMiningSummary();
    }

    private void RefreshMiningTargetButton_Click(object sender, RoutedEventArgs e) =>
        RefreshMiningTarget(force: true);

    private void RefreshMiningTarget(bool force = false)
    {
        var target = SurfaceMiningWorkspace.LoadTarget();
        if (target is null)
        {
            if (_miningTarget is null || force)
            {
                _miningTarget = null;
                _miningTargetSignature = null;
                MiningTargetTitleText.Text = "No target selected in EDSCAN";
                MiningTargetDetailsText.Text = "Select a ⛏ body in EDSCAN and choose Use for Mining.";
                MiningTargetStatusText.Text = "Waiting for EDSCAN";
                MiningSiteNotes.Clear();
            }

            return;
        }

        var signature = $"{target.Identity}:{target.SelectedUtc.Ticks}";
        if (!force && string.Equals(signature, _miningTargetSignature, StringComparison.Ordinal))
        {
            return;
        }

        _miningTarget = target;
        _miningTargetSignature = signature;
        MiningTargetTitleText.Text = $"{target.SystemName} / {target.BodyName}";
        var distance = target.DistanceFromArrivalLs is { } distanceFromArrival
            ? $"{distanceFromArrival:N0} ls from arrival"
            : "arrival distance unknown";
        var dss = target.IsDssMapped ? "DSS mapped" : "DSS not yet confirmed";
        var locationCount = target.LocationCount > 0
            ? $"{target.LocationCount:N0} mining location{(target.LocationCount == 1 ? string.Empty : "s")}"
            : "mining locations detected";
        MiningTargetDetailsText.Text = $"{target.PlanetClass}  •  {locationCount}  •  {distance}  •  {dss}";
        MiningTargetStatusText.Text = $"Selected {target.SelectedUtc.ToLocalTime():g}";
        MiningDssCheckBox.IsChecked = target.IsDssMapped;
        MiningLandCheckBox.IsChecked = false;
        MiningRhinoCheckBox.IsChecked = false;
        MiningRigsCheckBox.IsChecked = false;
        MiningUnloadCheckBox.IsChecked = false;
        ReplaceMiningSiteNotes(target.Identity);
        Log($"Surface-mining target loaded: {target.SystemName} / {target.BodyName}.");
    }

    private void SaveMiningNoteButton_Click(object sender, RoutedEventArgs e)
    {
        if (_miningTarget is null)
        {
            Log("Choose a surface-mining target in EDSCAN before saving a field note.");
            return;
        }

        var site = MiningSiteTextBox.Text.Trim();
        var commodity = MiningCommodityTextBox.Text.Trim();
        var coordinates = MiningCoordinatesTextBox.Text.Trim();
        var detail = MiningNoteTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(site) && string.IsNullOrWhiteSpace(commodity) && string.IsNullOrWhiteSpace(detail))
        {
            Log("Enter a site, observed commodity, or note before saving.");
            return;
        }

        SurfaceMiningWorkspace.SaveNote(new SurfaceMiningSiteNote
        {
            TargetIdentity = _miningTarget.Identity,
            SiteLabel = string.IsNullOrWhiteSpace(site) ? "Unlabelled location" : site,
            Commodity = commodity,
            Coordinates = coordinates,
            Detail = detail,
            RecordedUtc = DateTime.UtcNow
        });
        ReplaceMiningSiteNotes(_miningTarget.Identity);
        MiningSiteTextBox.Clear();
        MiningCommodityTextBox.Clear();
        MiningCoordinatesTextBox.Clear();
        MiningNoteTextBox.Clear();
        Log($"Surface-mining note saved for {_miningTarget.BodyName}.");
    }

    private void SaveCurrentMiningLocationButton_Click(object sender, RoutedEventArgs e)
    {
        var name = MiningLocationNameTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            MiningLocationSaveStatusText.Text = "Enter a name for this location.";
            MiningLocationNameTextBox.Focus();
            return;
        }

        if (string.IsNullOrWhiteSpace(_currentSystem) ||
            string.IsNullOrWhiteSpace(_currentBody) ||
            _currentLatitude is not { } latitude ||
            _currentLongitude is not { } longitude)
        {
            MiningLocationSaveStatusText.Text = "Waiting for landed journal coordinates and body details.";
            return;
        }

        var location = new SurfaceMiningSavedLocation
        {
            Name = name,
            SystemName = _currentSystem,
            BodyName = _currentBody,
            Latitude = latitude,
            Longitude = longitude,
            SavedUtc = DateTime.UtcNow
        };

        MiningSavedLocations.Insert(0, location);
        try
        {
            SurfaceMiningLocationStore.Save(MiningSavedLocations);
            MiningLocationNameTextBox.Clear();
            MiningLocationSaveStatusText.Text = $"Saved {location.Name}.";
            Log($"Surface-mining location saved: {location.Name} in {location.SystemName} / {location.BodyName}.");
        }
        catch (IOException ex)
        {
            MiningSavedLocations.Remove(location);
            MiningLocationSaveStatusText.Text = $"Could not save location: {ex.Message}";
        }
        catch (UnauthorizedAccessException ex)
        {
            MiningSavedLocations.Remove(location);
            MiningLocationSaveStatusText.Text = $"Could not save location: {ex.Message}";
        }
    }

    private void LoadSurfaceMiningSavedLocations()
    {
        MiningSavedLocations.Clear();
        foreach (var location in SurfaceMiningLocationStore.Load().OrderByDescending(item => item.SavedUtc))
        {
            MiningSavedLocations.Add(location);
        }
    }

    private void UpdateMiningPositionDisplay()
    {
        if (MiningCurrentPositionText is null)
        {
            return;
        }

        var system = string.IsNullOrWhiteSpace(_currentSystem) ? "Unknown system" : _currentSystem;
        var body = string.IsNullOrWhiteSpace(_currentBody) ? "body unknown" : _currentBody;
        var coordinates = _currentLatitude is { } latitude && _currentLongitude is { } longitude
            ? $"Lat {latitude:F6}  ·  Long {longitude:F6}"
            : "Coordinates unavailable; land on a body and wait for journal status";
        MiningCurrentPositionText.Text = $"{system}  /  {body}  ·  {coordinates}";
    }

    private void ReplaceMiningSiteNotes(string targetIdentity)
    {
        MiningSiteNotes.Clear();
        foreach (var note in SurfaceMiningWorkspace.LoadNotes(targetIdentity))
        {
            MiningSiteNotes.Add(note);
        }
    }

    private void MiningSessionButton_Click(object sender, RoutedEventArgs e)
    {
        if (_miningSessionStartedUtc is not null && _miningSessionEndedUtc is null)
        {
            _miningSessionEndedUtc = DateTime.UtcNow;
            MiningSessionButton.Content = "Start New Session";
            Log("Surface-mining session ended.");
        }
        else
        {
            _miningSessionStartedUtc = DateTime.UtcNow;
            _miningSessionEndedUtc = null;
            _miningSessionStartingCargo = CargoExcludingLimpets();
            _miningSessionLastCargo = _miningSessionStartingCargo;
            _miningSessionCollectedCargo = 0;
            MiningSessionButton.Content = "End Session";
            Log($"Surface-mining session started at {_miningSessionStartingCargo:N0} t cargo.");
        }

        UpdateMiningSessionDisplay();
    }

    private void ResetMiningSessionButton_Click(object sender, RoutedEventArgs e)
    {
        _miningSessionStartedUtc = null;
        _miningSessionEndedUtc = null;
        _miningSessionStartingCargo = 0;
        _miningSessionLastCargo = 0;
        _miningSessionCollectedCargo = 0;
        MiningSessionButton.Content = "Start Session";
        MiningLandCheckBox.IsChecked = false;
        MiningRhinoCheckBox.IsChecked = false;
        MiningRigsCheckBox.IsChecked = false;
        MiningUnloadCheckBox.IsChecked = false;
        MiningDssCheckBox.IsChecked = _miningTarget?.IsDssMapped ?? false;
        UpdateMiningSessionDisplay();
        Log("Surface-mining session reset.");
    }

    private int CargoExcludingLimpets() => Math.Max(0, _miningCargoCount - _miningLimpetCount);

    private void TrackMiningSessionCargo()
    {
        if (_miningSessionStartedUtc is null || _miningSessionEndedUtc is not null)
        {
            return;
        }

        var currentCargo = CargoExcludingLimpets();
        if (currentCargo > _miningSessionLastCargo)
        {
            _miningSessionCollectedCargo += currentCargo - _miningSessionLastCargo;
        }

        _miningSessionLastCargo = currentCargo;
    }

    private void UpdateMiningSessionDisplay()
    {
        if (MiningSessionTimeText is null || MiningSessionHaulText is null || MiningSessionButton is null)
        {
            return;
        }

        if (_miningSessionStartedUtc is null)
        {
            MiningSessionTimeText.Text = "--:--:--";
            MiningSessionHaulText.Text = "No active session";
            return;
        }

        var ending = _miningSessionEndedUtc ?? DateTime.UtcNow;
        var elapsed = ending - _miningSessionStartedUtc.Value;
        var hourlyRate = elapsed.TotalHours > 0 ? _miningSessionCollectedCargo / elapsed.TotalHours : 0;
        MiningSessionTimeText.Text = elapsed.ToString(@"hh\:mm\:ss");
        MiningSessionHaulText.Text = $"{_miningSessionCollectedCargo:N0} t collected  •  {hourlyRate:0.#} t/h";
        if (_miningSessionEndedUtc is not null)
        {
            MiningSessionHaulText.Text += "  •  complete";
        }
    }

    private void UpdateMiningSummary()
    {
        if (MiningLimpetCountText is null || MiningHoldAmountText is null || MiningHoldStatusBox is null)
        {
            return;
        }

        MiningLimpetCountText.Text = _hasMiningCargoSnapshot
            ? _miningLimpetCount.ToString("N0", CultureInfo.CurrentCulture)
            : "--";

        if (!_hasMiningCargoSnapshot)
        {
            MiningHoldAmountText.Text = "-- / -- T";
            MiningHoldFreeText.Text = "-- T FREE";
            MiningCargoCountText.Text = "-- T";
            MiningInventorySummaryText.Text = "Waiting for the live cargo manifest";
            MiningHoldPercentText.Text = "WAITING FOR CARGO DATA";
            MiningHoldGauge.Value = 0;
            MiningHoldStatusBox.Background = WpfBrushes.DimGray;
            MiningHoldGauge.Foreground = WpfBrushes.DimGray;
            MiningHoldPercentText.Foreground = WpfBrushes.White;
            MiningDataStatusText.Text = "Waiting for Elite Dangerous Cargo.json";
            return;
        }

        MiningHoldAmountText.Text = _miningCargoCapacity > 0
            ? $"{_miningCargoCount:N0} / {_miningCargoCapacity:N0} T"
            : $"{_miningCargoCount:N0} / -- T";
        MiningHoldFreeText.Text = _miningCargoCapacity > 0
            ? $"{Math.Max(0, _miningCargoCapacity - _miningCargoCount):N0} T FREE"
            : "CAPACITY UNKNOWN";
        var cargoExcludingLimpets = CargoExcludingLimpets();
        MiningCargoCountText.Text = $"{cargoExcludingLimpets:N0} T";

        var percent = _miningCargoCapacity > 0
            ? Math.Clamp(_miningCargoCount * 100.0 / _miningCargoCapacity, 0, 100)
            : 0;
        MiningHoldGauge.Value = percent;
        MiningHoldPercentText.Text = _miningCargoCapacity > 0
            ? $"{percent:N0}% FULL"
            : "HOLD CAPACITY UNKNOWN";

        var level = MiningTelemetry.ClassifyHold(_miningCargoCount, _miningCargoCapacity);
        var brushKey = level switch
        {
            HoldFillLevel.Green => "LowFillBrush",
            HoldFillLevel.Yellow => "MidFillBrush",
            HoldFillLevel.Red => "HighFillBrush",
            _ => "PanelAltBrush"
        };
        var brush = FindResource(brushKey) as WpfBrush ?? WpfBrushes.Gray;
        MiningHoldStatusBox.Background = brush;
        MiningHoldGauge.Foreground = brush;
        MiningHoldPercentText.Foreground = level is HoldFillLevel.Yellow or HoldFillLevel.Red
            ? WpfBrushes.Black
            : WpfBrushes.White;

        MiningDataStatusText.Text = _lastMiningCargoWriteUtc is { } lastWrite
            ? $"Live cargo data updated {lastWrite.ToLocalTime():HH:mm:ss}"
            : "Live cargo data loaded";

        var stolen = MiningCargoItems.Where(item => item.IsStolen).Sum(item => item.Count);
        MiningInventorySummaryText.Text = MiningCargoItems.Count == 0
            ? "Hold is empty"
            : $"{MiningCargoItems.Count:N0} type{(MiningCargoItems.Count == 1 ? string.Empty : "s")}  •  {cargoExcludingLimpets:N0} t cargo  •  {stolen:N0} t stolen";
        UpdateMiningSessionDisplay();
    }

    private void ReplaceMiningCargoItems(IEnumerable<MiningCargoItem> items)
    {
        MiningCargoItems.Clear();
        foreach (var item in items)
        {
            MiningCargoItems.Add(item);
        }
    }

    private void AddDBoxelButton_Click(object sender, RoutedEventArgs e)
    {
        var prefix = NormalizeBoxelPrefix(BoxelPrefixTextBox.Text);
        if (string.IsNullOrWhiteSpace(prefix))
        {
            Log("Enter a boxel prefix first.");
            return;
        }

        BoxelPrefixTextBox.Text = $"{prefix.TrimEnd('-')}-D-";
        BoxelStartTextBox.Text = "0";
        GenerateBoxelButton_Click(sender, e);
    }

    private void NextBoxelSectorButton_Click(object sender, RoutedEventArgs e)
    {
        var prefix = NormalizeBoxelPrefix(BoxelPrefixTextBox.Text);
        if (string.IsNullOrWhiteSpace(prefix))
        {
            Log("Enter a boxel prefix first.");
            return;
        }

        var match = Regex.Match(
            prefix,
            @"(?<sector>[A-Z]{2}-[A-Z])(?=\s+[A-Z]\d+(?:-[A-Z])?-?$|[-\s]*$)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!match.Success)
        {
            Log("Enter a boxel prefix containing a **-* sector code before the mass code.");
            return;
        }

        var sector = match.Groups["sector"].Value.ToUpperInvariant();
        var letters = sector.Replace("-", string.Empty, StringComparison.Ordinal);
        var pairValue = (letters[0] - 'A') + (letters[1] - 'A') * 26;
        pairValue = (pairValue + 1) % (26 * 26);
        var nextSector = string.Concat(
            (char)('A' + pairValue % 26),
            (char)('A' + pairValue / 26),
            "-",
            letters[2]);

        BoxelPrefixTextBox.Text = $"{prefix[..match.Index]}{nextSector}{prefix[(match.Index + match.Length)..]}";
        BoxelStartTextBox.Text = "0";
        Log($"Advanced boxel sector from {sector} to {nextSector}.");
        GenerateBoxelButton_Click(sender, e);
    }

    private async void GenerateBoxelButton_Click(object sender, RoutedEventArgs e)
    {
        var prefix = NormalizeBoxelPrefix(BoxelPrefixTextBox.Text);
        if (string.IsNullOrWhiteSpace(prefix))
        {
            Log("Enter a boxel prefix first.");
            return;
        }

        var start = ParseInt(BoxelStartTextBox.Text, 0);
        var requestedCount = ParseInt(BoxelCountTextBox.Text, MaxBoxelTargetCount);
        var count = Math.Clamp(requestedCount, 1, MaxBoxelTargetCount);
        BoxelCountTextBox.Text = count.ToString(CultureInfo.InvariantCulture);
        if (requestedCount > MaxBoxelTargetCount)
        {
            Log($"Boxel search capped at {MaxBoxelTargetCount:N0} systems.");
        }
        var skipVisited = BoxelSkipVisitedCheckBox.IsChecked == true;
        var skipEdsm = BoxelSkipEdsmCheckBox.IsChecked == true;
        var skippedVisited = 0;
        var skippedEdsm = 0;
        var button = sender as WpfButton;

        if (button is not null)
        {
            button.IsEnabled = false;
        }

        try
        {
            var candidates = new List<string>();
            for (var i = start; i < start + count; i++)
            {
                var system = $"{prefix}{i}";
                if (skipVisited && _visitedSystems.Contains(system))
                {
                    skippedVisited++;
                    continue;
                }

                candidates.Add(system);
            }

            HashSet<string> edsmSystems = [];
            if (skipEdsm && candidates.Count > 0)
            {
                var progress = new Progress<string>(message =>
                {
                    BoxelSummaryText.Text = message;
                    Log(message);
                });
                Log($"Checking {candidates.Count:N0} candidate systems in EDSM.");
                edsmSystems = await _edsmClient.FindExistingSystemsAsync(candidates, progress, CancellationToken.None);
            }

            BoxelTargets.Clear();
            foreach (var system in candidates)
            {
                if (skipEdsm && edsmSystems.Contains(system))
                {
                    skippedEdsm++;
                    continue;
                }

                BoxelTargets.Add(new TargetItem
                {
                    Number = BoxelTargets.Count + 1,
                    System = system,
                    Note = BuildBoxelNote(skipVisited, skipEdsm)
                });
            }

            SortBoxelTargetsByNumber();
            _boxelIndex = BoxelTargets.Count > 0 ? 0 : -1;
            MarkNext(BoxelTargets, _boxelIndex);
            BoxelSummaryText.Text = $"{BoxelTargets.Count:N0} targets, {skippedVisited:N0} journal skipped, {skippedEdsm:N0} EDSM skipped";
            Log($"Generated boxel survey from {prefix}{start} ({BoxelTargets.Count:N0} targets).");
            CaptureSettingsFromUi();
            ActivateRoute(ActiveRouteKind.Boxel);
        }
        catch (Exception ex)
        {
            BoxelSummaryText.Text = "Boxel generation failed.";
            Log($"Boxel generation failed: {ex.Message}");
        }
        finally
        {
            if (button is not null)
            {
                button.IsEnabled = true;
            }
        }
    }

    private void UseCurrentBoxelButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_currentSystem))
        {
            Log("No current system has been read from the journal yet.");
            return;
        }

        if (TrySplitBoxelSystem(_currentSystem, allowSingleDigitCompactSuffix: true, out var prefix, out var index))
        {
            BoxelPrefixTextBox.Text = prefix;
            BoxelStartTextBox.Text = index.ToString(CultureInfo.InvariantCulture);
            Log($"Boxel prefix set from current system: {prefix} (start {index}).");
            return;
        }

        BoxelPrefixTextBox.Text = NormalizeBoxelPrefix(_currentSystem);
        BoxelStartTextBox.Text = "0";
        Log($"Boxel prefix set from current system: {BoxelPrefixTextBox.Text}");
    }

    private void FollowBoxelButton_Click(object sender, RoutedEventArgs e)
    {
        ActivateRoute(ActiveRouteKind.Boxel);
    }

    private void CopyBoxelButton_Click(object sender, RoutedEventArgs e)
    {
        _activeRouteKind = ActiveRouteKind.Boxel;
        CopyCurrentTarget(ActiveRouteKind.Boxel, manual: true);
        SaveWorkspaceState();
    }

    private void PreviousBoxelButton_Click(object sender, RoutedEventArgs e)
    {
        MoveRouteIndex(ActiveRouteKind.Boxel, -1);
    }

    private void NextBoxelButton_Click(object sender, RoutedEventArgs e)
    {
        MoveRouteIndex(ActiveRouteKind.Boxel, 1);
    }

    private void SetSelectedBoxelButton_Click(object sender, RoutedEventArgs e)
    {
        SetSelectedTarget(ActiveRouteKind.Boxel);
    }

    private void ClearBoxelSurveyButton_Click(object sender, RoutedEventArgs e)
    {
        BoxelTargets.Clear();
        BoxelGrid.SelectedItem = null;
        _boxelIndex = -1;
        if (_activeRouteKind == ActiveRouteKind.Boxel)
        {
            _activeRouteKind = ActiveRouteKind.None;
        }

        UpdateAllRouteSummaries();
        BoxelSummaryText.Text = "No survey loaded";
        SaveWorkspaceState();
        Log("Cleared boxel survey system list.");
    }

    private void BoxelGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
    }

    private void ExportBoxelXlsxButton_Click(object sender, RoutedEventArgs e)
    {
        ExportTargetsToXlsx(
            "Export Boxel Survey",
            "boxel-survey.xlsx",
            "Boxel Survey",
            BoxelTargets,
            ["#", "Done", "System", "Note"],
            target => [target.Number, target.Completed, target.System, target.Note]);
    }

    private void ExportNeutronXlsxButton_Click(object sender, RoutedEventArgs e)
    {
        ExportTargetsToXlsx(
            "Export Neutron Route",
            "neutron-route.xlsx",
            "Neutron Route",
            NeutronTargets,
            ["#", "Done", "System", "Distance", "Distance Left", "Estimated Jumps", "Note"],
            target => [target.Number, target.Completed, target.System, target.DistanceJumped, target.DistanceLeft, target.EstimatedJumps, target.Note]);
    }

    private void ExportCarrierXlsxButton_Click(object sender, RoutedEventArgs e)
    {
        ExportTargetsToXlsx(
            "Export Fleet Carrier Course",
            "fleet-carrier-course.xlsx",
            "Carrier Course",
            CarrierTargets,
            ["#", "Done", "System", "Distance", "Distance Left", "Fuel Remaining", "Fuel Used", "Note"],
            target => [target.Number, target.Completed, target.System, target.DistanceJumped, target.DistanceLeft, target.FuelRemaining, target.FuelUsed, target.Note]);
    }

    private void ExportTargetsToXlsx(
        string title,
        string fileName,
        string sheetName,
        IEnumerable<TargetItem> targets,
        IReadOnlyList<string> headers,
        Func<TargetItem, object?[]> makeRow)
    {
        var items = targets.ToList();
        if (items.Count == 0)
        {
            Log("There is no generated list to export.");
            return;
        }

        var dialog = new WpfSaveFileDialog
        {
            Title = title,
            Filter = "Excel workbook (*.xlsx)|*.xlsx",
            DefaultExt = ".xlsx",
            AddExtension = true,
            InitialDirectory = StorageService.DataFolder,
            FileName = fileName
        };
        if (dialog.ShowDialog(this) != true) return;

        try
        {
            XlsxExportService.Save(dialog.FileName, sheetName, headers, items.Select(item => (IReadOnlyList<object?>)makeRow(item)));
            Log($"Exported {items.Count:N0} rows to {dialog.FileName}.");
        }
        catch (Exception ex)
        {
            Log($"XLSX export failed: {ex.Message}");
        }
    }

    private void SaveSurveyButton_Click(object sender, RoutedEventArgs e)
    {
        if (BoxelTargets.Count == 0)
        {
            Log("No boxel survey to save.");
            return;
        }

        var dialog = new WpfSaveFileDialog
        {
            Title = "Save Boxel Survey",
            Filter = "EDPlotter survey (*.edplottersurvey)|*.edplottersurvey|JSON (*.json)|*.json",
            InitialDirectory = StorageService.DataFolder,
            FileName = MakeSafeFileName($"{NormalizeBoxelPrefix(BoxelPrefixTextBox.Text).TrimEnd('-')} survey.edplottersurvey")
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        var survey = new SavedSurvey
        {
            Name = Path.GetFileNameWithoutExtension(dialog.FileName),
            Prefix = NormalizeBoxelPrefix(BoxelPrefixTextBox.Text),
            StartIndex = ParseInt(BoxelStartTextBox.Text, 0),
            Count = ParseInt(BoxelCountTextBox.Text, BoxelTargets.Count),
            SkipVisitedSystems = BoxelSkipVisitedCheckBox.IsChecked == true,
            SkipEdsmSystems = BoxelSkipEdsmCheckBox.IsChecked == true,
            Targets = new ObservableCollection<TargetItem>(BoxelTargets)
        };

        StorageService.SaveJson(dialog.FileName, survey);
        Log($"Saved survey: {dialog.FileName}");
    }

    private void OpenSurveyButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new WpfOpenFileDialog
        {
            Title = "Open Boxel Survey",
            Filter = "EDPlotter survey (*.edplottersurvey;*.json)|*.edplottersurvey;*.json|All files (*.*)|*.*",
            InitialDirectory = StorageService.DataFolder
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            var survey = StorageService.LoadJson<SavedSurvey>(dialog.FileName);
            if (survey is null)
            {
                Log("Survey file was empty.");
                return;
            }

            BoxelPrefixTextBox.Text = survey.Prefix;
            BoxelStartTextBox.Text = survey.StartIndex.ToString(CultureInfo.InvariantCulture);
            BoxelCountTextBox.Text = survey.Count.ToString(CultureInfo.InvariantCulture);
            BoxelSkipVisitedCheckBox.IsChecked = survey.SkipVisitedSystems;
            BoxelSkipEdsmCheckBox.IsChecked = survey.SkipEdsmSystems;
            ReplaceTargets(BoxelTargets, survey.Targets);
            SortBoxelTargetsByNumber();
            _boxelIndex = FindFirstIncomplete(BoxelTargets);
            MarkNext(BoxelTargets, _boxelIndex);
            BoxelSummaryText.Text = $"{BoxelTargets.Count:N0} loaded from {Path.GetFileName(dialog.FileName)}";
            Log($"Opened survey: {dialog.FileName}");
            ActivateRoute(ActiveRouteKind.Boxel);
        }
        catch (Exception ex)
        {
            Log($"Could not open survey: {ex.Message}");
        }
    }

    private void UseCurrentNeutronButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_currentSystem))
        {
            Log("No current system has been read from the journal yet.");
            return;
        }

        NeutronSourceTextBox.Text = _currentSystem;
        Log($"Neutron route source set to {_currentSystem}.");
    }

    private async void PlotNeutronButton_Click(object sender, RoutedEventArgs e)
    {
        var source = NeutronSourceTextBox.Text.Trim();
        var destination = NeutronDestinationTextBox.Text.Trim();
        var range = ParseDouble(JumpRangeTextBox.Text, 0);
        var efficiency = ParseDouble(EfficiencyTextBox.Text, 60);

        if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(destination))
        {
            Log("Enter both source and destination systems.");
            return;
        }

        if (range <= 0)
        {
            Log("Enter a valid jump range.");
            return;
        }

        _routeCancellation?.Cancel();
        _routeCancellation = new CancellationTokenSource();
        var button = sender as WpfButton;
        if (button is not null)
        {
            button.IsEnabled = false;
        }

        try
        {
            var mode = GetSelectedNeutronMode();
            var progress = new Progress<string>(message =>
            {
                NeutronSummaryText.Text = message;
                Log(message);
            });
            NeutronSummaryText.Text = "Checking source and destination on Spansh.";
            Log("Checking source and destination on Spansh.");

            var sourceMatch = await RequireSpanshSystemAsync(source, "From", _routeCancellation.Token);
            var destinationMatch = await RequireSpanshSystemAsync(destination, "To", _routeCancellation.Token);
            if (sourceMatch is null || destinationMatch is null)
            {
                NeutronSummaryText.Text = "Fix the system name before plotting.";
                return;
            }

            source = sourceMatch;
            destination = destinationMatch;
            NeutronSourceTextBox.Text = source;
            NeutronDestinationTextBox.Text = destination;

            var result = await _spanshClient.PlotNeutronRouteAsync(
                source,
                destination,
                range,
                efficiency,
                mode,
                progress,
                _routeCancellation.Token);

            ReplaceTargets(NeutronTargets, result.Targets);
            _neutronIndex = FindStartIndexForCurrentSystem(ActiveRouteKind.Neutron);
            MarkNext(NeutronTargets, _neutronIndex);
            NeutronSummaryText.Text = $"{NeutronTargets.Count:N0} targets, {result.TotalEstimatedJumps:N0} estimated jumps, job {result.Job}";
            Log($"Loaded neutron route from Spansh job {result.Job}.");
            ActivateRoute(ActiveRouteKind.Neutron);
        }
        catch (OperationCanceledException)
        {
            Log("Neutron route request canceled.");
        }
        catch (Exception ex)
        {
            NeutronSummaryText.Text = "Spansh route failed.";
            Log($"Spansh route failed: {ex.Message}");
        }
        finally
        {
            if (button is not null)
            {
                button.IsEnabled = true;
            }
        }
    }

    private void FollowNeutronButton_Click(object sender, RoutedEventArgs e)
    {
        ActivateRoute(ActiveRouteKind.Neutron);
    }

    private void CopyNeutronButton_Click(object sender, RoutedEventArgs e)
    {
        _activeRouteKind = ActiveRouteKind.Neutron;
        CopyCurrentTarget(ActiveRouteKind.Neutron, manual: true);
        SaveWorkspaceState();
    }

    private void PreviousNeutronButton_Click(object sender, RoutedEventArgs e)
    {
        MoveRouteIndex(ActiveRouteKind.Neutron, -1);
    }

    private void NextNeutronButton_Click(object sender, RoutedEventArgs e)
    {
        MoveRouteIndex(ActiveRouteKind.Neutron, 1);
    }

    private void SetSelectedNeutronButton_Click(object sender, RoutedEventArgs e)
    {
        SetSelectedTarget(ActiveRouteKind.Neutron);
    }

    private void ClearNeutronRouteButton_Click(object sender, RoutedEventArgs e)
    {
        _routeCancellation?.Cancel();
        NeutronTargets.Clear();
        NeutronGrid.SelectedItem = null;
        _neutronIndex = -1;
        if (_activeRouteKind == ActiveRouteKind.Neutron)
        {
            _activeRouteKind = ActiveRouteKind.None;
        }

        UpdateAllRouteSummaries();
        NeutronSummaryText.Text = "No route loaded";
        SaveWorkspaceState();
        Log("Cleared neutron route system list.");
    }

    private void NeutronGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
    }

    private void SaveRouteButton_Click(object sender, RoutedEventArgs e)
    {
        if (NeutronTargets.Count == 0)
        {
            Log("No neutron route to save.");
            return;
        }

        var dialog = new WpfSaveFileDialog
        {
            Title = "Save Neutron Route",
            Filter = "EDPlotter route (*.edplotterroute)|*.edplotterroute|JSON (*.json)|*.json",
            InitialDirectory = StorageService.DataFolder,
            FileName = MakeSafeFileName($"{NeutronSourceTextBox.Text.Trim()} to {NeutronDestinationTextBox.Text.Trim()}.edplotterroute")
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        var route = new SavedNeutronRoute
        {
            Name = Path.GetFileNameWithoutExtension(dialog.FileName),
            Source = NeutronSourceTextBox.Text.Trim(),
            Destination = NeutronDestinationTextBox.Text.Trim(),
            Range = ParseDouble(JumpRangeTextBox.Text, 0),
            Efficiency = ParseDouble(EfficiencyTextBox.Text, 60),
            Mode = GetSelectedNeutronMode(),
            Targets = new ObservableCollection<TargetItem>(NeutronTargets)
        };

        StorageService.SaveJson(dialog.FileName, route);
        Log($"Saved route: {dialog.FileName}");
    }

    private void OpenRouteButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new WpfOpenFileDialog
        {
            Title = "Open Neutron Route",
            Filter = "EDPlotter route (*.edplotterroute;*.json)|*.edplotterroute;*.json|All files (*.*)|*.*",
            InitialDirectory = StorageService.DataFolder
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            var route = StorageService.LoadJson<SavedNeutronRoute>(dialog.FileName);
            if (route is null)
            {
                Log("Route file was empty.");
                return;
            }

            NeutronSourceTextBox.Text = route.Source;
            NeutronDestinationTextBox.Text = route.Destination;
            JumpRangeTextBox.Text = route.Range.ToString(CultureInfo.InvariantCulture);
            EfficiencyTextBox.Text = route.Efficiency.ToString(CultureInfo.InvariantCulture);
            NeutronModeComboBox.SelectedIndex = route.Mode == NeutronMode.CaspianOvercharge ? 1 : 0;
            ReplaceTargets(NeutronTargets, route.Targets);
            _neutronIndex = FindFirstIncomplete(NeutronTargets);
            MarkNext(NeutronTargets, _neutronIndex);
            NeutronSummaryText.Text = $"{NeutronTargets.Count:N0} loaded from {Path.GetFileName(dialog.FileName)}";
            Log($"Opened route: {dialog.FileName}");
            ActivateRoute(ActiveRouteKind.Neutron);
        }
        catch (Exception ex)
        {
            Log($"Could not open route: {ex.Message}");
        }
    }

    private async void PlotCarrierRouteButton_Click(object sender, RoutedEventArgs e)
    {
        var source = CarrierSourceTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(source))
        {
            source = GetCurrentCarrierRouteSource();
            CarrierSourceTextBox.Text = source;
        }

        var destination = CarrierDestinationTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(destination))
        {
            Log("Enter carrier source and destination systems.");
            return;
        }

        _routeCancellation?.Cancel();
        _routeCancellation = new CancellationTokenSource();
        PlotCarrierRouteButton.IsEnabled = false;

        try
        {
            CarrierSummaryText.Text = "Checking carrier source and destination on Spansh.";
            Log("Checking carrier source and destination on Spansh.");

            var sourceMatch = await RequireSpanshSystemMatchAsync(source, "Carrier source", _routeCancellation.Token);
            var destinationMatch = await RequireSpanshSystemMatchAsync(destination, "Carrier destination", _routeCancellation.Token);
            if (sourceMatch is null || destinationMatch is null)
            {
                CarrierSummaryText.Text = "Fix the carrier system names before plotting.";
                return;
            }

            CarrierSourceTextBox.Text = sourceMatch.Name;
            CarrierDestinationTextBox.Text = destinationMatch.Name;

            var progress = new Progress<string>(message =>
            {
                CarrierSummaryText.Text = message;
                Log(message);
            });

            var result = await _spanshClient.PlotFleetCarrierRouteAsync(
                sourceMatch,
                destinationMatch,
                GetCarrierCapacityUsed(),
                _carrier.FuelLevel ?? 1000,
                0,
                calculateStartingFuel: true,
                progress,
                _routeCancellation.Token);

            ReplaceTargets(CarrierTargets, result.Targets);
            _carrierIndex = FindStartIndexForCurrentSystem(ActiveRouteKind.Carrier);
            MarkNext(CarrierTargets, _carrierIndex);

            var fuelText = result.RequiredStartingFuel > 0
                ? $", {result.RequiredStartingFuel:N0} t starting fuel"
                : string.Empty;
            CarrierSummaryText.Text = $"{CarrierTargets.Count:N0} jumps, {result.TotalDistance:N1} ly, {result.TotalFuelUsed:N0} t fuel{fuelText}, job {result.Job}";
            Log($"Loaded fleet carrier route from Spansh job {result.Job}.");
            ActivateRoute(ActiveRouteKind.Carrier);
        }
        catch (OperationCanceledException)
        {
            Log("Fleet carrier route request canceled.");
        }
        catch (Exception ex)
        {
            CarrierSummaryText.Text = "Spansh carrier route failed.";
            Log($"Spansh carrier route failed: {ex.Message}");
        }
        finally
        {
            PlotCarrierRouteButton.IsEnabled = true;
        }
    }

    private void UseCurrentCarrierSourceButton_Click(object sender, RoutedEventArgs e)
    {
        var system = GetCurrentCarrierRouteSource();
        if (string.IsNullOrWhiteSpace(system))
        {
            Log("No current carrier or commander system has been read from the journal yet.");
            return;
        }

        CarrierSourceTextBox.Text = system;
        Log($"Carrier route source set to {system}.");
    }

    private async Task<SpanshSystemMatch?> RequireSpanshSystemMatchAsync(string system, string label, CancellationToken cancellationToken)
    {
        var match = await _spanshClient.ResolveSystemAsync(system, cancellationToken);
        if (match is null)
        {
            Log($"{label} system was not found on Spansh: {system}.");
            return null;
        }

        if (SameSystem(match.Name, system))
        {
            return match;
        }

        Log($"{label} system is not an exact Spansh match: {system}. Closest: {match.Name}");
        return null;
    }

    private string GetCurrentCarrierRouteSource()
    {
        return !string.IsNullOrWhiteSpace(_carrier.CurrentSystem) ? _carrier.CurrentSystem : _currentSystem;
    }

    private int GetCarrierCapacityUsed()
    {
        if (_carrier.TotalCapacity is { } total && _carrier.FreeSpace is { } free)
        {
            return Math.Clamp(total - free, 0, 25000);
        }

        return 0;
    }

    private void ClearCarrierCourseButton_Click(object sender, RoutedEventArgs e)
    {
        CarrierTargets.Clear();
        _carrierIndex = -1;
        if (_activeRouteKind == ActiveRouteKind.Carrier)
        {
            _activeRouteKind = ActiveRouteKind.None;
        }

        CarrierSummaryText.Text = "No carrier course loaded";
        UpdateAllRouteSummaries();
        SaveWorkspaceState();
        Log("Cleared fleet carrier course.");
    }

    private void FollowCarrierButton_Click(object sender, RoutedEventArgs e)
    {
        ActivateRoute(ActiveRouteKind.Carrier);
    }

    private void CopyCarrierButton_Click(object sender, RoutedEventArgs e)
    {
        _activeRouteKind = ActiveRouteKind.Carrier;
        CopyCurrentTarget(ActiveRouteKind.Carrier, manual: true);
        SaveWorkspaceState();
    }

    private void CarrierGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
    }

    private void SaveCarrierRouteButton_Click(object sender, RoutedEventArgs e)
    {
        if (CarrierTargets.Count == 0)
        {
            Log("No fleet carrier course to save.");
            return;
        }

        var dialog = new WpfSaveFileDialog
        {
            Title = "Save Fleet Carrier Course",
            Filter = "EDPlotter carrier course (*.edplottercarrier)|*.edplottercarrier|JSON (*.json)|*.json",
            InitialDirectory = StorageService.DataFolder,
            FileName = MakeSafeFileName($"Fleet Carrier Course {DateTime.Now:yyyy-MM-dd HH-mm}.edplottercarrier")
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        var route = new SavedCarrierRoute
        {
            Name = Path.GetFileNameWithoutExtension(dialog.FileName),
            Source = CarrierSourceTextBox.Text.Trim(),
            Destination = CarrierDestinationTextBox.Text.Trim(),
            Targets = new ObservableCollection<TargetItem>(CarrierTargets)
        };

        StorageService.SaveJson(dialog.FileName, route);
        Log($"Saved fleet carrier course: {dialog.FileName}");
    }

    private void OpenCarrierRouteButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new WpfOpenFileDialog
        {
            Title = "Open Fleet Carrier Course",
            Filter = "Course files (*.xlsx;*.csv)|*.xlsx;*.csv|EDPlotter carrier course (*.edplottercarrier;*.json)|*.edplottercarrier;*.json|All files (*.*)|*.*",
            InitialDirectory = StorageService.DataFolder
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            IReadOnlyList<TargetItem> importedTargets;
            string source;
            string destination;
            if (Path.GetExtension(dialog.FileName).Equals(".xlsx", StringComparison.OrdinalIgnoreCase) ||
                Path.GetExtension(dialog.FileName).Equals(".csv", StringComparison.OrdinalIgnoreCase))
            {
                importedTargets = CarrierCourseFileService.Load(dialog.FileName);
                source = string.Empty;
                destination = string.Empty;
            }
            else
            {
                var route = StorageService.LoadJson<SavedCarrierRoute>(dialog.FileName);
                if (route is null)
                {
                    Log("Carrier course file was empty.");
                    return;
                }

                importedTargets = route.Targets;
                source = route.Source;
                destination = route.Destination;
            }

            if (importedTargets.Count == 0)
            {
                Log("No course systems were found in the selected file.");
                return;
            }

            ReplaceTargets(CarrierTargets, importedTargets);
            CarrierSourceTextBox.Text = source.Length > 0 ? source : CarrierTargets[0].System;
            CarrierDestinationTextBox.Text = destination.Length > 0 ? destination : CarrierTargets[^1].System;
            _carrierIndex = FindFirstIncomplete(CarrierTargets);
            MarkNext(CarrierTargets, _carrierIndex);
            CarrierSummaryText.Text = $"{CarrierTargets.Count:N0} loaded from {Path.GetFileName(dialog.FileName)}";
            Log($"Opened fleet carrier course: {dialog.FileName}");
            ActivateRoute(ActiveRouteKind.Carrier);
        }
        catch (Exception ex)
        {
            Log($"Could not open fleet carrier course: {ex.Message}");
        }
    }

    private void CopyCarrierBriefButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            WpfClipboard.SetText(BuildCarrierClipboardBrief());
            Log("Copied fleet carrier brief.");
        }
        catch (Exception ex)
        {
            Log($"Clipboard copy failed: {ex.Message}");
        }
    }

    private void BrowseScreenshotInputButton_Click(object sender, RoutedEventArgs e)
    {
        var selected = BrowseFolder(ScreenshotInputTextBox.Text);
        if (selected is not null)
        {
            ScreenshotInputTextBox.Text = selected;
        }
    }

    private void BrowseJournalFolderButton_Click(object sender, RoutedEventArgs e)
    {
        var selected = BrowseFolder(JournalFolderTextBox.Text);
        if (selected is not null)
        {
            JournalFolderTextBox.Text = selected;
            RefreshJournalWatcher();
        }
    }

    private void BrowseScreenshotOutputButton_Click(object sender, RoutedEventArgs e)
    {
        var selected = BrowseFolder(ScreenshotOutputTextBox.Text);
        if (selected is not null)
        {
            ScreenshotOutputTextBox.Text = selected;
        }
    }

    private void ToggleScreenshotWatcherButton_Click(object sender, RoutedEventArgs e)
    {
        StartScreenshotWatcher();
    }

    private async void ConvertExistingScreenshotsButton_Click(object sender, RoutedEventArgs e)
    {
        CaptureSettingsFromUi();
        await _screenshotConverter.ConvertExistingAsync(
            _settings.ScreenshotInputFolder,
            _settings.ScreenshotOutputFolder,
            _settings.ScreenshotNameFormat,
            () => _currentSystem);
    }

    private void SaveSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        CaptureSettingsFromUi();
        StorageService.SaveSettings(_settings);
        SaveWorkspaceState();
        Log("Settings saved.");
    }

    private void AutoJumpCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_applyingSettingsToUi || AutoHonkCheckBox is null || AutoMapCheckBox is null)
        {
            return;
        }

        CaptureSettingsFromUi();
        StorageService.SaveSettings(_settings);
        UpdateAutoJumpStatus(_autoJumpAutomation.Status);
    }

    private void AutoKeyTextBox_PreviewKeyDown(object sender, WpfKeyEventArgs e)
    {
        if (sender is not WpfTextBox textBox)
        {
            return;
        }

        if (Keyboard.Modifiers != ModifierKeys.None)
        {
            e.Handled = true;
            return;
        }

        var key = e.Key == WpfKey.System ? e.SystemKey : e.Key;
        var virtualKey = KeyInterop.VirtualKeyFromKey(key);
        if (key == WpfKey.None || virtualKey <= 0 || virtualKey > ushort.MaxValue)
        {
            e.Handled = true;
            return;
        }

        textBox.Text = key.ToString();
        CaptureSettingsFromUi();
        StorageService.SaveSettings(_settings);
        UpdateAutoJumpStatus(_autoJumpAutomation.Status);
        e.Handled = true;
    }

    private void UpdateAutoJumpStatus(string message)
    {
        if (AutoJumpStatusText is not null)
        {
            AutoJumpStatusText.Text = message;
        }
    }

    private void StartScreenshotWatcher()
    {
        CaptureSettingsFromUi();

        _screenshotConverter.Start(
            _settings.ScreenshotInputFolder,
            _settings.ScreenshotOutputFolder,
            _settings.ScreenshotNameFormat,
            () => _currentSystem);
        ToggleScreenshotWatcherButton.Content = _screenshotConverter.IsRunning ? "Restart Watcher" : "Retry Watcher";
        ScreenshotStatusText.Text = _screenshotConverter.IsRunning ? "Running" : "Stopped";
    }

    private void LoadCarrierSnapshot(IReadOnlyList<JournalUpdate> updates)
    {
        _carrierJournalUpdates = updates
            .OrderBy(update => update.TimestampUtc ?? DateTime.MinValue)
            .ToList();

        if (updates.Count == 0)
        {
            UpdateCarrierSummary();
            return;
        }

        UpdateCarrierChoices(_carrierJournalUpdates);
        RefreshCarrierCountdowns();
        var selected = CarrierChoices.FirstOrDefault(choice => choice.CarrierId == _selectedCarrierId) ??
                       CarrierChoices.FirstOrDefault(choice => choice.CarrierType.Equals(_selectedCarrierType, StringComparison.OrdinalIgnoreCase)) ??
                       CarrierChoices.FirstOrDefault(choice => choice.CarrierType.Equals("FleetCarrier", StringComparison.OrdinalIgnoreCase)) ??
                       CarrierChoices.FirstOrDefault();
        if (selected is not null)
        {
            _selectedCarrierId = selected.CarrierId;
            _selectedCarrierType = selected.CarrierType;
            _changingCarrierSelection = true;
            CarrierSelector.SelectedItem = selected;
            _changingCarrierSelection = false;
        }

        ReplaySelectedCarrier();
        SaveWorkspaceState();
        Log($"Loaded {updates.Count:N0} carrier journal events across {CarrierChoices.Count:N0} carrier(s).");
    }

    private void ReplaySelectedCarrier()
    {
        _carrier = new CarrierState();
        CarrierFacts.Clear();
        CarrierJumpHistory.Clear();
        CarrierManifest.Clear();

        foreach (var update in _carrierJournalUpdates)
        {
            ApplyCarrierJournalUpdate(update, replay: true);
        }

        RenumberCarrierJumpHistory();
        UpdateCarrierSummary();
        UpdateCarrierManifestSummary();
    }

    private void UpdateCarrierChoices(IEnumerable<JournalUpdate> updates)
    {
        var choices = new Dictionary<string, CarrierChoice>(StringComparer.OrdinalIgnoreCase);
        foreach (var update in updates)
        {
            // CarrierStats is management telemetry for a carrier the commander can
            // control. Location and jump events can also describe nearby or historic
            // carriers, so they must not create selector entries.
            if (!update.EventName.Equals("CarrierStats", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var carrierType = GetExplicitCarrierType(update);
            if (string.IsNullOrWhiteSpace(carrierType))
            {
                continue;
            }

            TryGetLong(update.Properties, out var carrierId, "CarrierID", "MarketID");
            var choice = new CarrierChoice
            {
                CarrierId = carrierId == 0 ? null : carrierId,
                CarrierType = carrierType
            };

            if (TryGetString(update.Properties, out var name, "Name"))
            {
                choice.Name = name;
            }

            if (TryGetString(update.Properties, out var callsign, "Callsign", "StationName"))
            {
                choice.Callsign = callsign;
            }

            // Updates are chronological, so the last management snapshot for each
            // carrier type is the one the commander can currently control.
            choices[carrierType] = choice;
        }

        _changingCarrierSelection = true;
        CarrierChoices.Clear();
        foreach (var choice in choices.Values
                     .OrderBy(choice => choice.CarrierType.Equals("FleetCarrier", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                     .ThenBy(choice => choice.Name, StringComparer.OrdinalIgnoreCase))
        {
            CarrierChoices.Add(choice);
        }
        UpdateCarrierCooldowns();
        _changingCarrierSelection = false;
    }

    private void UpdateCarrierCooldowns()
    {
        foreach (var choice in CarrierChoices)
        {
            DateTime? cooldownEndsUtc = null;
            string? pendingDestination = null;
            DateTime? nextDepartureUtc = null;
            foreach (var update in _carrierJournalUpdates)
            {
                if (!IsCarrierUpdateForChoice(update, choice))
                {
                    continue;
                }

                if (update.EventName.Equals("CarrierJumpRequest", StringComparison.OrdinalIgnoreCase))
                {
                    TryGetString(update.Properties, out pendingDestination, "SystemName", "StarSystem");
                    nextDepartureUtc = TryGetDateTimeUtc(update.Properties, "DepartureTime");
                }
                else if (update.EventName.Equals("CarrierJumpCancelled", StringComparison.OrdinalIgnoreCase))
                {
                    pendingDestination = null;
                    nextDepartureUtc = null;
                }
                else if (update.EventName.Equals("CarrierJump", StringComparison.OrdinalIgnoreCase))
                {
                    cooldownEndsUtc = (update.TimestampUtc ?? DateTime.UtcNow) + CarrierCooldownDuration;
                    pendingDestination = null;
                    nextDepartureUtc = null;
                }
                else if (update.EventName.Equals("CarrierLocation", StringComparison.OrdinalIgnoreCase) &&
                         pendingDestination is not null &&
                         TryGetString(update.Properties, out var location, "StarSystem", "SystemName") &&
                         SameSystem(location, pendingDestination))
                {
                    cooldownEndsUtc = (update.TimestampUtc ?? DateTime.UtcNow) + CarrierCooldownDuration;
                    pendingDestination = null;
                    nextDepartureUtc = null;
                }
            }

            choice.NextDepartureUtc = nextDepartureUtc;
            choice.CooldownEndsUtc = cooldownEndsUtc;
        }
    }

    private bool IsCarrierUpdateForChoice(JournalUpdate update, CarrierChoice choice)
    {
        if (TryGetLong(update.Properties, out var carrierId, "CarrierID", "MarketID") && carrierId != 0)
        {
            return choice.CarrierId == carrierId;
        }

        var carrierType = GetCarrierType(update);
        if (!string.IsNullOrWhiteSpace(carrierType))
        {
            return carrierType.Equals(choice.CarrierType, StringComparison.OrdinalIgnoreCase);
        }

        return CarrierChoices.Count == 1;
    }

    private void RefreshCarrierCountdowns()
    {
        var utcNow = DateTime.UtcNow;
        foreach (var choice in CarrierChoices)
        {
            choice.RefreshCountdown(utcNow);
        }

        // Keep the small timer list live even while the carrier selector or its
        // parent tab is re-templated by WPF after a journal update.
        CarrierCountdownItemsControl.Items.Refresh();
    }

    private void CarrierSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_changingCarrierSelection || CarrierSelector.SelectedItem is not CarrierChoice selected)
        {
            return;
        }

        _selectedCarrierId = selected.CarrierId;
        _selectedCarrierType = selected.CarrierType;
        ReplaySelectedCarrier();
        if (!string.IsNullOrWhiteSpace(_carrier.CurrentSystem))
        {
            CarrierSourceTextBox.Text = _carrier.CurrentSystem;
        }

        SaveWorkspaceState();
        Log($"Carrier control switched to {selected.DisplayName}.");
    }

    private void ApplyCarrierJournalUpdate(JournalUpdate update, bool replay)
    {
        if (!update.IsCarrierEvent || !IsSelectedCarrierUpdate(update))
        {
            return;
        }

        if (!update.EventName.Equals("CargoTransfer", StringComparison.OrdinalIgnoreCase))
        {
            MergeCarrierFacts(update);
        }

        UpdateCarrierFromFields(update.Properties, update);
        UpdateCarrierManifest(update);
        UpdateCarrierJumpTracking(update, replay);
        UpdateCarrierSummary();

        if (!replay)
        {
            SaveWorkspaceState();
        }
    }

    private void MergeCarrierFacts(JournalUpdate update)
    {
        foreach (var (key, value) in update.Properties.OrderBy(item => item.Key, StringComparer.OrdinalIgnoreCase))
        {
            SetCarrierFact(key, value);
        }

        SetCarrierFact("EDPlotter.LastCarrierEvent", update.EventName);
        if (update.TimestampUtc is { } timestamp)
        {
            SetCarrierFact("EDPlotter.LastCarrierEventTime", timestamp.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"));
        }
    }

    private void SetCarrierFact(string key, string value)
    {
        var existing = CarrierFacts.FirstOrDefault(item => string.Equals(item.Key, key, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            existing.Value = value;
            return;
        }

        CarrierFacts.Add(new CarrierFactItem { Key = key, Value = value });
    }

    private void UpdateCarrierFromFields(IReadOnlyDictionary<string, string> fields, JournalUpdate update)
    {
        _carrier.LastCarrierEvent = update.EventName;
        _carrier.LastUpdatedUtc = update.TimestampUtc ?? DateTime.UtcNow;

        if (TryGetLong(fields, out var carrierId, "CarrierID", "MarketID"))
        {
            _carrier.CarrierId = carrierId;
        }

        if (TryGetString(fields, out var callsign, "Callsign"))
        {
            _carrier.Callsign = callsign;
        }

        if (TryGetString(fields, out var name, "Name"))
        {
            _carrier.Name = name;
        }

        if (TryGetString(fields, out var dockingAccess, "DockingAccess"))
        {
            _carrier.DockingAccess = dockingAccess;
        }

        if (TryGetBool(fields, out var allowNotorious, "AllowNotorious"))
        {
            _carrier.AllowNotorious = allowNotorious;
        }

        if (TryGetInt(fields, out var fuelLevel, "FuelLevel", "Total"))
        {
            _carrier.FuelLevel = Math.Clamp(fuelLevel, 0, _carrier.FuelCapacity);
        }

        if (TryGetDouble(fields, out var jumpRangeCurrent, "JumpRangeCurr", "JumpRangeCurrent"))
        {
            _carrier.JumpRangeCurrent = jumpRangeCurrent;
        }

        if (TryGetDouble(fields, out var jumpRangeMaximum, "JumpRangeMax", "JumpRangeMaximum"))
        {
            _carrier.JumpRangeMaximum = jumpRangeMaximum;
        }

        if (TryGetLong(fields, out var carrierBalance, "Finance.CarrierBalance", "CarrierBalance"))
        {
            _carrier.CarrierBalance = carrierBalance;
        }

        if (TryGetLong(fields, out var reserveBalance, "Finance.ReserveBalance", "ReserveBalance"))
        {
            _carrier.ReserveBalance = reserveBalance;
        }

        if (TryGetLong(fields, out var availableBalance, "Finance.AvailableBalance", "AvailableBalance"))
        {
            _carrier.AvailableBalance = availableBalance;
        }

        if (TryGetInt(fields, out var taxRate, "Finance.TaxRate", "TaxRate"))
        {
            _carrier.TaxRate = taxRate;
        }

        if (TryGetInt(fields, out var totalCapacity, "SpaceUsage.TotalCapacity", "TotalCapacity"))
        {
            _carrier.TotalCapacity = totalCapacity;
        }

        if (TryGetInt(fields, out var freeSpace, "SpaceUsage.FreeSpace", "FreeSpace"))
        {
            _carrier.FreeSpace = freeSpace;
        }

        var currentSystem = update.StarSystem ?? string.Empty;
        if (string.IsNullOrWhiteSpace(currentSystem))
        {
            TryGetString(fields, out currentSystem, "StarSystem", "SystemName");
        }

        if (update.EventName is "CarrierJump" or "CarrierLocation" && !string.IsNullOrWhiteSpace(currentSystem))
        {
            _carrier.CurrentSystem = currentSystem;
        }
    }

    private void UpdateCarrierJumpTracking(JournalUpdate update, bool replay)
    {
        var fields = update.Properties;
        var timestamp = update.TimestampUtc ?? DateTime.UtcNow;

        switch (update.EventName)
        {
            case "CarrierJumpRequest":
            {
                TryGetString(fields, out var destination, "SystemName", "StarSystem");
                var departureUtc = TryGetDateTimeUtc(fields, "DepartureTime");
                if (string.IsNullOrWhiteSpace(destination))
                {
                    return;
                }

                _carrier.NextDestination = destination;
                _carrier.NextDepartureUtc = departureUtc;

                var existing = FindOpenCarrierJump(destination, departureUtc);
                if (existing is null)
                {
                    CarrierJumpHistory.Insert(0, new CarrierJumpRecord
                    {
                        FromSystem = !string.IsNullOrWhiteSpace(_carrier.CurrentSystem) ? _carrier.CurrentSystem : _currentSystem,
                        DestinationSystem = destination,
                        RequestedUtc = timestamp,
                        DepartureUtc = departureUtc,
                        Status = BuildCarrierJumpStatus(departureUtc),
                        FuelLevel = _carrier.FuelLevel,
                        Note = "Requested"
                    });
                    RenumberCarrierJumpHistory();
                }
                else
                {
                    existing.RequestedUtc ??= timestamp;
                    existing.DepartureUtc = departureUtc;
                    existing.Status = BuildCarrierJumpStatus(departureUtc);
                }

                if (!replay)
                {
                    Log($"Carrier jump scheduled: {destination}.");
                }

                break;
            }
            case "CarrierJumpCancelled":
            {
                var pending = CarrierJumpHistory.FirstOrDefault(IsOpenCarrierJump);
                if (pending is not null)
                {
                    pending.Status = "Cancelled";
                    pending.Note = "Cancelled";
                }

                _carrier.NextDestination = string.Empty;
                _carrier.NextDepartureUtc = null;

                if (!replay)
                {
                    Log("Carrier jump cancelled.");
                }

                break;
            }
            case "CarrierJump":
            {
                var destination = update.StarSystem ?? string.Empty;
                if (string.IsNullOrWhiteSpace(destination))
                {
                    TryGetString(fields, out destination, "StarSystem", "SystemName");
                }

                if (string.IsNullOrWhiteSpace(destination))
                {
                    return;
                }

                _carrier.CurrentSystem = destination;
                var completed = FindOpenCarrierJump(destination, null) ?? CarrierJumpHistory.FirstOrDefault(IsOpenCarrierJump);
                if (completed is null)
                {
                    completed = new CarrierJumpRecord
                    {
                        FromSystem = string.Empty,
                        DestinationSystem = destination,
                        RequestedUtc = null,
                        DepartureUtc = null,
                        Note = "Observed"
                    };
                    CarrierJumpHistory.Insert(0, completed);
                    RenumberCarrierJumpHistory();
                }

                completed.DestinationSystem = destination;
                completed.ArrivedUtc = timestamp;
                completed.Status = "Arrived";
                completed.FuelLevel = _carrier.FuelLevel;
                _carrier.CooldownEndsUtc = timestamp + CarrierCooldownDuration;

                if (TryGetInt(fields, out var fuelUsed, "FuelUsed"))
                {
                    completed.FuelUsed = fuelUsed;
                }

                if (SameSystem(_carrier.NextDestination, destination))
                {
                    _carrier.NextDestination = string.Empty;
                    _carrier.NextDepartureUtc = null;
                }

                if (!replay)
                {
                    Log($"Carrier arrived: {destination}.");
                }

                break;
            }
            case "CarrierLocation":
            {
                TryGetString(fields, out var destination, "StarSystem", "SystemName");
                if (string.IsNullOrWhiteSpace(destination) || !SameSystem(_carrier.NextDestination, destination))
                {
                    break;
                }

                var completed = FindOpenCarrierJump(destination, null);
                if (completed is not null)
                {
                    completed.ArrivedUtc = timestamp;
                    completed.Status = "Arrived";
                    completed.Note = "Location confirmed";
                }

                _carrier.CooldownEndsUtc = timestamp + CarrierCooldownDuration;
                _carrier.NextDestination = string.Empty;
                _carrier.NextDepartureUtc = null;
                if (!replay)
                {
                    Log($"Carrier location confirmed: {destination}.");
                }

                break;
            }
            case "CarrierDepositFuel":
                if (TryGetInt(fields, out var total, "Total"))
                {
                    _carrier.FuelLevel = Math.Clamp(total, 0, _carrier.FuelCapacity);
                }

                if (!replay && TryGetInt(fields, out var amount, "Amount"))
                {
                    Log($"Carrier fuel deposited: {amount:N0} t.");
                }

                break;
        }
    }

    private void UpdateCarrierManifest(JournalUpdate update)
    {
        if (update.EventName.Equals("CargoTransfer", StringComparison.OrdinalIgnoreCase))
        {
            ApplyCargoTransfer(update.Properties);
        }
        else if (update.EventName.Equals("CarrierTradeOrder", StringComparison.OrdinalIgnoreCase))
        {
            ApplyCarrierTradeOrder(update.Properties);
        }

        SortCarrierManifest();
        UpdateCarrierManifestSummary();
    }

    private void ApplyCargoTransfer(IReadOnlyDictionary<string, string> fields)
    {
        for (var index = 1; ; index++)
        {
            if (!TryGetString(fields, out var rawCommodity, $"Transfers[{index}].Type"))
            {
                break;
            }

            if (!TryGetInt(fields, out var count, $"Transfers[{index}].Count") || count <= 0 ||
                !TryGetString(fields, out var direction, $"Transfers[{index}].Direction"))
            {
                continue;
            }

            TryGetString(fields, out var localizedCommodity, $"Transfers[{index}].Type_Localised");
            var item = GetOrCreateManifestItem(rawCommodity, localizedCommodity);

            if (direction.Equals("tocarrier", StringComparison.OrdinalIgnoreCase))
            {
                item.Aboard += count;
            }
            else if (direction.Equals("toship", StringComparison.OrdinalIgnoreCase))
            {
                item.Aboard -= count;
            }
        }
    }

    private void ApplyCarrierTradeOrder(IReadOnlyDictionary<string, string> fields)
    {
        if (!TryGetString(fields, out var rawCommodity, "Commodity"))
        {
            return;
        }

        TryGetString(fields, out var localizedCommodity, "Commodity_Localised");
        var item = GetOrCreateManifestItem(rawCommodity, localizedCommodity);
        TryGetInt(fields, out var purchaseOrder, "PurchaseOrder");
        TryGetInt(fields, out var saleOrder, "SaleOrder");
        TryGetLong(fields, out var price, "Price");

        item.Buying = purchaseOrder;
        item.BuyPrice = purchaseOrder > 0 ? price : null;
        item.ForSale = saleOrder;
        item.SalePrice = saleOrder > 0 ? price : null;
    }

    private CarrierManifestItem GetOrCreateManifestItem(string rawCommodity, string localizedCommodity)
    {
        var key = NormalizeCommodityKey(rawCommodity);
        var existing = CarrierManifest.FirstOrDefault(item =>
            string.Equals(item.Key, key, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            if (!string.IsNullOrWhiteSpace(localizedCommodity))
            {
                existing.Commodity = localizedCommodity;
            }

            return existing;
        }

        var item = new CarrierManifestItem
        {
            Key = key,
            Commodity = !string.IsNullOrWhiteSpace(localizedCommodity)
                ? localizedCommodity
                : FormatCommodityName(rawCommodity)
        };
        CarrierManifest.Add(item);
        return item;
    }

    private static string NormalizeCommodityKey(string value)
    {
        return value.Trim().Trim('$').Replace("_name;", string.Empty, StringComparison.OrdinalIgnoreCase).ToLowerInvariant();
    }

    private static string FormatCommodityName(string value)
    {
        var normalized = NormalizeCommodityKey(value).Replace('_', ' ');
        return CultureInfo.InvariantCulture.TextInfo.ToTitleCase(normalized);
    }

    private void SortCarrierManifest()
    {
        var sorted = CarrierManifest
            .Where(item => item.Aboard > 0 || item.ForSale > 0 || item.Buying > 0)
            .OrderBy(item => item.Commodity, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        var stale = CarrierManifest.Except(sorted).ToList();
        foreach (var item in stale)
        {
            CarrierManifest.Remove(item);
        }

        for (var index = 0; index < sorted.Count; index++)
        {
            var currentIndex = CarrierManifest.IndexOf(sorted[index]);
            if (currentIndex != index)
            {
                CarrierManifest.Move(currentIndex, index);
            }
        }
    }

    private void UpdateCarrierManifestSummary()
    {
        var tracked = CarrierManifest.Sum(item => item.Aboard);
        var forSale = CarrierManifest.Sum(item => item.ForSale);
        var buying = CarrierManifest.Sum(item => item.Buying);
        CarrierManifestSummaryText.Text = CarrierManifest.Count == 0
            ? "No journal-tracked cargo or trade orders"
            : $"Journal tracked: {tracked:N0} t aboard · {forSale:N0} t for sale · {buying:N0} t wanted  (*transfers observed in journals)";
        RefreshCarrierDataWindows();
    }

    private void OpenCarrierManifestWindow_Click(object sender, RoutedEventArgs e) =>
        OpenCarrierDataWindow(CarrierDataView.Manifest);

    private void OpenCarrierJumpLogWindow_Click(object sender, RoutedEventArgs e) =>
        OpenCarrierDataWindow(CarrierDataView.JumpLog);

    private void OpenCarrierDataWindow(CarrierDataView view)
    {
        if (_carrierDataWindows.TryGetValue(view, out var existing) && existing.IsLoaded)
        {
            existing.RefreshContext(FormatCarrierDataIdentity(), CarrierManifestSummaryText.Text);
            if (existing.WindowState == WindowState.Minimized)
            {
                existing.WindowState = WindowState.Normal;
            }

            existing.Activate();
            return;
        }

        var window = new CarrierDataWindow(
            view,
            this,
            FormatCarrierDataIdentity(),
            CarrierManifestSummaryText.Text);
        _carrierDataWindows[view] = window;
        window.Closed += (_, _) => _carrierDataWindows.Remove(view);
        window.Show();
    }

    private string FormatCarrierDataIdentity()
    {
        var name = string.IsNullOrWhiteSpace(_carrier.Name) ? "Carrier not identified" : _carrier.Name;
        return string.IsNullOrWhiteSpace(_carrier.Callsign) ? name : $"{name}  //  {_carrier.Callsign}";
    }

    private void RefreshCarrierDataWindows()
    {
        var identity = FormatCarrierDataIdentity();
        var manifestSummary = CarrierManifestSummaryText.Text;
        foreach (var window in _carrierDataWindows.Values.Where(window => window.IsLoaded))
        {
            window.RefreshContext(identity, manifestSummary);
        }
    }

    private CarrierJumpRecord? FindOpenCarrierJump(string destination, DateTime? departureUtc)
    {
        return CarrierJumpHistory.FirstOrDefault(record =>
            IsOpenCarrierJump(record) &&
            SameSystem(record.DestinationSystem, destination) &&
            (departureUtc is null || record.DepartureUtc is null || record.DepartureUtc.Value == departureUtc.Value));
    }

    private static bool IsOpenCarrierJump(CarrierJumpRecord record)
    {
        return record.ArrivedUtc is null && !string.Equals(record.Status, "Cancelled", StringComparison.OrdinalIgnoreCase);
    }

    private void RenumberCarrierJumpHistory()
    {
        for (var i = 0; i < CarrierJumpHistory.Count; i++)
        {
            CarrierJumpHistory[i].Number = CarrierJumpHistory.Count - i;
        }
    }

    private void UpdateCarrierSummary()
    {
        UpdateOpenCarrierJumpStatuses();
        UpdateCarrierSourceFromCurrentIfEmpty();

        CarrierNameText.Text = string.IsNullOrWhiteSpace(_carrier.Name) ? "Unknown" : _carrier.Name;
        CarrierCallsignText.Text = string.IsNullOrWhiteSpace(_carrier.Callsign) ? "Unknown" : _carrier.Callsign;
        CarrierIdText.Text = _carrier.CarrierId?.ToString(CultureInfo.InvariantCulture) ?? "Unknown";
        CarrierSystemText.Text = string.IsNullOrWhiteSpace(_carrier.CurrentSystem) ? "Unknown" : _carrier.CurrentSystem;
        CarrierFuelText.Text = _carrier.FuelLevel is { } fuel
            ? $"{fuel:N0}/{_carrier.FuelCapacity:N0} t"
            : "Unknown";
        CarrierRangeText.Text = (_carrier.JumpRangeCurrent, _carrier.JumpRangeMaximum) switch
        {
            ({ } current, { } maximum) => $"{current:N1}/{maximum:N1} ly",
            ({ } current, null) => $"{current:N1} ly",
            _ => "Unknown"
        };
        CarrierBalanceText.Text = FormatCarrierBalance();
        CarrierCargoText.Text = FormatCarrierCargo();
        CarrierDockingText.Text = FormatCarrierDocking();
        SetCarrierNextJumpText(FormatCarrierNextJump());
        UpdateCarrierCooldown();

        RefreshCarrierDataWindows();
        UpdateAllRouteSummaries();
    }

    private void SetCarrierNextJumpText(string text)
    {
        const string countdownMarker = "T-";
        var countdownStart = text.LastIndexOf(countdownMarker, StringComparison.Ordinal);
        if (countdownStart < 0)
        {
            CarrierNextJumpText.Text = text;
            return;
        }

        var countdownEnd = text.IndexOf(')', countdownStart);
        if (countdownEnd < 0)
        {
            countdownEnd = text.Length;
        }

        CarrierNextJumpText.Inlines.Clear();
        CarrierNextJumpText.Inlines.Add(new System.Windows.Documents.Run(text[..countdownStart]));

        var countdown = new System.Windows.Documents.Run(text[countdownStart..countdownEnd]);
        countdown.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "AccentBrush");
        CarrierNextJumpText.Inlines.Add(countdown);
        CarrierNextJumpText.Inlines.Add(new System.Windows.Documents.Run(text[countdownEnd..]));
    }

    private void UpdateCarrierCooldown()
    {
        if (_carrier.CooldownEndsUtc is not { } cooldownEndsUtc)
        {
            CarrierCooldownText.Text = "READY";
            return;
        }

        var remaining = cooldownEndsUtc - DateTime.UtcNow;
        if (remaining.TotalSeconds > 0)
        {
            CarrierCooldownText.Text = $"COOLING  //  T-{Math.Max(0, remaining.Minutes):D2}:{Math.Max(0, remaining.Seconds):D2}";
            return;
        }

        CarrierCooldownText.Text = $"READY  //  {cooldownEndsUtc.ToLocalTime():HH:mm:ss}";
    }

    private void UpdateCarrierSourceFromCurrentIfEmpty()
    {
        if (!string.IsNullOrWhiteSpace(CarrierSourceTextBox.Text))
        {
            return;
        }

        var system = GetCurrentCarrierRouteSource();
        if (!string.IsNullOrWhiteSpace(system))
        {
            CarrierSourceTextBox.Text = system;
        }
    }

    private void UpdateOpenCarrierJumpStatuses()
    {
        foreach (var record in CarrierJumpHistory.Where(IsOpenCarrierJump))
        {
            record.Status = BuildCarrierJumpStatus(record.DepartureUtc);
        }
    }

    private string FormatCarrierBalance()
    {
        if (_carrier.AvailableBalance is { } available)
        {
            return $"{FormatCredits(available)} available";
        }

        if (_carrier.CarrierBalance is { } balance)
        {
            return FormatCredits(balance);
        }

        return "Unknown";
    }

    private string FormatCarrierCargo()
    {
        if (_carrier.FreeSpace is { } free && _carrier.TotalCapacity is { } total)
        {
            return $"{free:N0}/{total:N0} free";
        }

        return _carrier.FreeSpace is { } freeOnly ? $"{freeOnly:N0} free" : "Unknown";
    }

    private string FormatCarrierDocking()
    {
        if (string.IsNullOrWhiteSpace(_carrier.DockingAccess))
        {
            return "Unknown";
        }

        var notorious = _carrier.AllowNotorious is true ? ", notorious allowed" : string.Empty;
        return $"{_carrier.DockingAccess}{notorious}";
    }

    private string FormatCarrierNextJump()
    {
        if (string.IsNullOrWhiteSpace(_carrier.NextDestination))
        {
            return "None";
        }

        var status = BuildCarrierJumpStatus(_carrier.NextDepartureUtc);
        var departure = _carrier.NextDepartureUtc is { } utc
            ? $" at {utc.ToLocalTime():HH:mm:ss}"
            : string.Empty;
        return $"{_carrier.NextDestination}{departure} ({status})";
    }

    private string BuildCarrierClipboardBrief()
    {
        var name = FormatDiscordInline(UnknownIfBlank(_carrier.Name));
        var callsign = FormatDiscordInline(UnknownIfBlank(_carrier.Callsign));
        var currentLocation = FormatDiscordInline(UnknownIfBlank(_carrier.CurrentSystem));
        var nextLocation = FormatDiscordInline(GetCarrierNextLocationForBrief());
        var timeUntilJump = FormatDiscordInline(FormatCarrierJumpCountdownForBrief(_carrier.NextDepartureUtc));
        var jumpUtc = FormatDiscordInline(FormatCarrierJumpUtcForBrief(_carrier.NextDepartureUtc));
        var discordRelativeTime = _carrier.NextDepartureUtc is { } utc
            ? $" (<t:{new DateTimeOffset(utc).ToUnixTimeSeconds()}:R>)"
            : string.Empty;

        return string.Join(Environment.NewLine, [
            "════════════════════════════════════════════════════════",
            $"**Fleet Carrier:** {name} ({callsign})",
            $"**Current Location:** {currentLocation}",
            $"**Next Location:** {nextLocation}",
            $"**Time Until Jump:** {timeUntilJump}",
            $"**Jump Time (UTC):** {jumpUtc}{discordRelativeTime}"
        ]);
    }

    private string GetCarrierNextLocationForBrief()
    {
        if (!string.IsNullOrWhiteSpace(_carrier.NextDestination))
        {
            return _carrier.NextDestination;
        }

        var routeTarget = GetCurrentTarget(ActiveRouteKind.Carrier)?.System;
        if (!string.IsNullOrWhiteSpace(routeTarget))
        {
            return routeTarget;
        }

        return "None";
    }

    private static string FormatCarrierJumpCountdownForBrief(DateTime? departureUtc)
    {
        if (departureUtc is null)
        {
            return "No scheduled jump";
        }

        var remaining = departureUtc.Value - DateTime.UtcNow;
        if (remaining.TotalSeconds > 0)
        {
            return $"T-{FormatCountdown(remaining)}";
        }

        return remaining.TotalMinutes > -5 ? "Departing" : "Departure passed";
    }

    private static string FormatCarrierJumpUtcForBrief(DateTime? departureUtc)
    {
        return departureUtc is null
            ? "Unknown"
            : departureUtc.Value.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);
    }

    private static string UnknownIfBlank(string value)
    {
        return string.IsNullOrWhiteSpace(value) ? "Unknown" : value;
    }

    private static string FormatDiscordInline(string value)
    {
        return $"`{value.Replace("`", "'")}`";
    }

    private static string BuildCarrierJumpStatus(DateTime? departureUtc)
    {
        if (departureUtc is null)
        {
            return "Scheduled";
        }

        var remaining = departureUtc.Value - DateTime.UtcNow;
        if (remaining.TotalSeconds > 0)
        {
            return $"T-{FormatCountdown(remaining)}";
        }

        return remaining.TotalMinutes > -5 ? "Departing" : "Departure passed";
    }

    private static string FormatCountdown(TimeSpan remaining)
    {
        return remaining.TotalHours >= 1
            ? $"{(int)remaining.TotalHours}h {remaining.Minutes:D2}m {remaining.Seconds:D2}s"
            : $"{remaining.Minutes:D2}m {remaining.Seconds:D2}s";
    }

    private static string FormatCredits(long credits)
    {
        return $"{credits:N0} cr";
    }

    private void ReplaceCarrierFacts(IEnumerable<CarrierFactItem> facts)
    {
        CarrierFacts.Clear();
        foreach (var fact in facts)
        {
            CarrierFacts.Add(fact);
        }
    }

    private void ReplaceCarrierJumpHistory(IEnumerable<CarrierJumpRecord> records)
    {
        CarrierJumpHistory.Clear();
        foreach (var record in records)
        {
            CarrierJumpHistory.Add(record);
        }

        RenumberCarrierJumpHistory();
    }

    private void ReplaceCarrierManifest(IEnumerable<CarrierManifestItem> items)
    {
        CarrierManifest.Clear();
        foreach (var item in items)
        {
            CarrierManifest.Add(item);
        }

        SortCarrierManifest();
        UpdateCarrierManifestSummary();
    }

    private static bool TryGetString(IReadOnlyDictionary<string, string> values, out string value, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (values.TryGetValue(key, out var candidate) && !string.IsNullOrWhiteSpace(candidate))
            {
                value = candidate;
                return true;
            }
        }

        value = string.Empty;
        return false;
    }

    private bool IsSelectedCarrierUpdate(JournalUpdate update)
    {
        if (_selectedCarrierId is { } selectedId &&
            TryGetLong(update.Properties, out var eventCarrierId, "CarrierID", "MarketID"))
        {
            return eventCarrierId == selectedId;
        }

        var carrierType = GetCarrierType(update);
        if (!string.IsNullOrWhiteSpace(carrierType) &&
            !carrierType.Equals(_selectedCarrierType, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (update.EventName.Equals("CargoTransfer", StringComparison.OrdinalIgnoreCase) &&
            !_selectedCarrierType.Equals("FleetCarrier", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    private static string GetCarrierType(JournalUpdate update)
    {
        if (!TryGetString(update.Properties, out var carrierType, "CarrierType", "StationType"))
        {
            return string.Empty;
        }

        if (carrierType.Equals("SquadronCarrier", StringComparison.OrdinalIgnoreCase))
        {
            return "SquadronCarrier";
        }

        return carrierType.Equals("FleetCarrier", StringComparison.OrdinalIgnoreCase)
            ? "FleetCarrier"
            : string.Empty;
    }

    private static string GetExplicitCarrierType(JournalUpdate update)
    {
        if (!TryGetString(update.Properties, out var carrierType, "CarrierType"))
        {
            return string.Empty;
        }

        if (carrierType.Equals("SquadronCarrier", StringComparison.OrdinalIgnoreCase))
        {
            return "SquadronCarrier";
        }

        return carrierType.Equals("FleetCarrier", StringComparison.OrdinalIgnoreCase)
            ? "FleetCarrier"
            : string.Empty;
    }

    private static bool TryGetInt(IReadOnlyDictionary<string, string> values, out int value, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (values.TryGetValue(key, out var text) &&
                int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
            {
                return true;
            }
        }

        value = 0;
        return false;
    }

    private static bool TryGetLong(IReadOnlyDictionary<string, string> values, out long value, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (values.TryGetValue(key, out var text) &&
                long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
            {
                return true;
            }
        }

        value = 0;
        return false;
    }

    private static bool TryGetDouble(IReadOnlyDictionary<string, string> values, out double value, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (values.TryGetValue(key, out var text) &&
                double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value))
            {
                return true;
            }
        }

        value = 0;
        return false;
    }

    private static bool TryGetBool(IReadOnlyDictionary<string, string> values, out bool value, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (!values.TryGetValue(key, out var text))
            {
                continue;
            }

            if (bool.TryParse(text, out value))
            {
                return true;
            }

            if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var numeric))
            {
                value = numeric != 0;
                return true;
            }
        }

        value = false;
        return false;
    }

    private static DateTime? TryGetDateTimeUtc(IReadOnlyDictionary<string, string> values, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (!values.TryGetValue(key, out var text) || string.IsNullOrWhiteSpace(text))
            {
                continue;
            }

            if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
            {
                return parsed.UtcDateTime;
            }
        }

        return null;
    }

    private void CopyActiveButton_Click(object sender, RoutedEventArgs e)
    {
        CopyCurrentTarget(_activeRouteKind, manual: true);
    }

    private void MainTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.Source == MainTabs)
        {
            UpdateAllRouteSummaries();
            if (MainTabs.SelectedItem is TabItem selectedTab && ReferenceEquals(selectedTab.Content, TradePlotterTab))
            {
                _ = TradePlotterTab.OnTabSelectedAsync();
            }
        }
    }

    private void ActivateRoute(ActiveRouteKind kind)
    {
        var targets = GetTargets(kind);
        if (targets.Count == 0)
        {
            Log($"No {GetRouteLabel(kind)} is loaded.");
            return;
        }

        _activeRouteKind = kind;
        SetRouteIndex(kind, FindStartIndexForCurrentSystem(kind));
        Log($"Started {GetRouteLabel(kind)}.");
        CopyCurrentTarget(kind, manual: false);
        UpdateAllRouteSummaries();
        SaveWorkspaceState();
    }

    private void AdvanceActiveRouteIfArrived(string arrivedSystem)
    {
        if (_activeRouteKind == ActiveRouteKind.None)
        {
            if (!TryInferRouteFromArrival(arrivedSystem, out var inferredKind, out _))
            {
                if (BoxelTargets.Count > 0 || NeutronTargets.Count > 0 || CarrierTargets.Count > 0)
                {
                    Log("No active survey or route is following arrivals. Press Start on the route you want to run.");
                }

                return;
            }

            _activeRouteKind = inferredKind;
            Log($"Auto-started {GetRouteLabel(_activeRouteKind)} from arrival match.");
        }

        var targets = GetTargets(_activeRouteKind);
        if (targets.Count == 0)
        {
            return;
        }

        if (!TryFindArrivalMatch(_activeRouteKind, arrivedSystem, out var matchIndex))
        {
            var current = GetCurrentTarget(_activeRouteKind);
            Log($"Arrival did not match active {GetRouteLabel(_activeRouteKind)} target: {current?.System ?? "None"}.");
            UpdateAllRouteSummaries();
            return;
        }

        RepairBoxelAliasTargetsIfNeeded(_activeRouteKind, matchIndex, arrivedSystem);
        targets[matchIndex].Completed = true;
        var next = FindFirstIncomplete(targets, matchIndex + 1);
        SetRouteIndex(_activeRouteKind, next);

        if (next >= 0)
        {
            CopyCurrentTarget(_activeRouteKind, manual: false);
        }
        else
        {
            Log("Route complete.");
        }

        SaveWorkspaceState();
    }

    private void MoveRouteIndex(ActiveRouteKind kind, int delta)
    {
        var targets = GetTargets(kind);
        if (targets.Count == 0)
        {
            return;
        }

        var index = GetRouteIndex(kind);
        if (index < 0)
        {
            index = FindFirstIncomplete(targets);
        }
        else
        {
            if (delta > 0)
            {
                targets[index].Completed = true;
            }

            index = Math.Clamp(index + delta, 0, targets.Count - 1);
            if (delta < 0)
            {
                targets[index].Completed = false;
            }
        }

        SetRouteIndex(kind, index);
        _activeRouteKind = kind;
        CopyCurrentTarget(kind, manual: true);
        SaveWorkspaceState();
    }

    private void SetSelectedTarget(ActiveRouteKind kind)
    {
        var grid = kind switch
        {
            ActiveRouteKind.Boxel => BoxelGrid,
            ActiveRouteKind.Neutron => NeutronGrid,
            ActiveRouteKind.Carrier => CarrierGrid,
            _ => null
        };

        if (grid is null)
        {
            return;
        }

        if (grid.SelectedItem is not TargetItem target)
        {
            Log("Select a target row first.");
            return;
        }

        var targets = GetTargets(kind);
        var index = targets.IndexOf(target);
        if (index < 0)
        {
            return;
        }

        target.Completed = false;
        SetRouteIndex(kind, index);
        _activeRouteKind = kind;
        CopyCurrentTarget(kind, manual: true);
        SaveWorkspaceState();
    }

    private void CopyCurrentTarget(ActiveRouteKind kind, bool manual)
    {
        if (kind == ActiveRouteKind.None)
        {
            Log("No active survey or route. Press Start on a loaded survey or route first.");
            UpdateAllRouteSummaries();
            return;
        }

        var target = GetCurrentTarget(kind);
        if (target is null)
        {
            Log("No next target to copy.");
            UpdateAllRouteSummaries();
            return;
        }

        if (!manual && AutoCopyCheckBox.IsChecked != true)
        {
            Log($"Next target ready (auto-copy off): {target.System}");
            UpdateAllRouteSummaries();
            return;
        }

        try
        {
            WpfClipboard.SetText(target.System);
            Log($"{(manual ? "Copied" : "Auto-copied")}: {target.System}");
        }
        catch (Exception ex)
        {
            Log($"Clipboard copy failed: {ex.Message}");
        }

        UpdateAllRouteSummaries();
    }

    private ObservableCollection<TargetItem> GetTargets(ActiveRouteKind kind)
    {
        return kind switch
        {
            ActiveRouteKind.Boxel => BoxelTargets,
            ActiveRouteKind.Neutron => NeutronTargets,
            ActiveRouteKind.Carrier => CarrierTargets,
            _ => []
        };
    }

    private TargetItem? GetCurrentTarget(ActiveRouteKind kind)
    {
        var targets = GetTargets(kind);
        var index = GetRouteIndex(kind);
        return index >= 0 && index < targets.Count ? targets[index] : null;
    }

    private bool TryInferRouteFromArrival(string arrivedSystem, out ActiveRouteKind kind, out int matchIndex)
    {
        var matches = new List<(ActiveRouteKind Kind, int Index)>();

        if (TryFindArrivalMatch(ActiveRouteKind.Boxel, arrivedSystem, out var boxelIndex))
        {
            matches.Add((ActiveRouteKind.Boxel, boxelIndex));
        }

        if (TryFindArrivalMatch(ActiveRouteKind.Neutron, arrivedSystem, out var neutronIndex))
        {
            matches.Add((ActiveRouteKind.Neutron, neutronIndex));
        }

        if (TryFindArrivalMatch(ActiveRouteKind.Carrier, arrivedSystem, out var carrierIndex))
        {
            matches.Add((ActiveRouteKind.Carrier, carrierIndex));
        }

        if (matches.Count == 1)
        {
            kind = matches[0].Kind;
            matchIndex = matches[0].Index;
            return true;
        }

        kind = ActiveRouteKind.None;
        matchIndex = -1;
        return false;
    }

    private bool TryFindArrivalMatch(ActiveRouteKind kind, string arrivedSystem, out int matchIndex)
    {
        matchIndex = -1;
        var targets = GetTargets(kind);
        if (targets.Count == 0)
        {
            return false;
        }

        var currentIndex = GetRouteIndex(kind);
        if (currentIndex >= 0 &&
            currentIndex < targets.Count &&
            SameSystem(targets[currentIndex].System, arrivedSystem))
        {
            matchIndex = currentIndex;
            return true;
        }

        for (var i = 0; i < targets.Count; i++)
        {
            if (!targets[i].Completed && SameSystem(targets[i].System, arrivedSystem))
            {
                matchIndex = i;
                return true;
            }
        }

        return false;
    }

    private void RepairBoxelAliasTargetsIfNeeded(ActiveRouteKind kind, int matchIndex, string arrivedSystem)
    {
        if (kind != ActiveRouteKind.Boxel || matchIndex < 0 || matchIndex >= BoxelTargets.Count)
        {
            return;
        }

        var matchedTarget = BoxelTargets[matchIndex].System;
        if (!TryGetZeroBoxelAlias(matchedTarget, out var matchedAlias) ||
            !SameDirectSystem(matchedAlias, arrivedSystem) ||
            !TrySplitBoxelSystem(matchedTarget, allowSingleDigitCompactSuffix: true, out var oldPrefix, out _) ||
            !TrySplitBoxelSystem(arrivedSystem, allowSingleDigitCompactSuffix: true, out var repairedPrefix, out _))
        {
            return;
        }

        var changed = 0;
        foreach (var target in BoxelTargets)
        {
            if (!target.System.StartsWith(oldPrefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var suffix = target.System[oldPrefix.Length..];
            if (!int.TryParse(suffix, NumberStyles.Integer, CultureInfo.InvariantCulture, out var index))
            {
                continue;
            }

            target.System = $"{repairedPrefix}{index}";
            changed++;
        }

        if (changed == 0)
        {
            return;
        }

        BoxelPrefixTextBox.Text = repairedPrefix;
        Log($"Adjusted boxel prefix from {oldPrefix} to {repairedPrefix} after journal matched {arrivedSystem}.");
    }

    private int GetRouteIndex(ActiveRouteKind kind)
    {
        return kind switch
        {
            ActiveRouteKind.Boxel => _boxelIndex,
            ActiveRouteKind.Neutron => _neutronIndex,
            ActiveRouteKind.Carrier => _carrierIndex,
            _ => -1
        };
    }

    private void SetRouteIndex(ActiveRouteKind kind, int index)
    {
        if (kind == ActiveRouteKind.Boxel)
        {
            _boxelIndex = index;
            MarkNext(BoxelTargets, _boxelIndex);
        }
        else if (kind == ActiveRouteKind.Neutron)
        {
            _neutronIndex = index;
            MarkNext(NeutronTargets, _neutronIndex);
        }
        else if (kind == ActiveRouteKind.Carrier)
        {
            _carrierIndex = index;
            MarkNext(CarrierTargets, _carrierIndex);
        }

        UpdateAllRouteSummaries();
    }

    private int FindStartIndexForCurrentSystem(ActiveRouteKind kind)
    {
        var targets = GetTargets(kind);
        var currentSystem = kind == ActiveRouteKind.Carrier && !string.IsNullOrWhiteSpace(_carrier.CurrentSystem)
            ? _carrier.CurrentSystem
            : _currentSystem;

        if (!string.IsNullOrWhiteSpace(currentSystem))
        {
            for (var i = 0; i < targets.Count; i++)
            {
                if (SameSystem(targets[i].System, currentSystem))
                {
                    RepairBoxelAliasTargetsIfNeeded(kind, i, currentSystem);
                    targets[i].Completed = true;
                    return FindFirstIncomplete(targets, i + 1);
                }
            }
        }

        return FindFirstIncomplete(targets);
    }

    private static int FindFirstIncomplete(ObservableCollection<TargetItem> targets, int startIndex = 0)
    {
        for (var i = Math.Max(0, startIndex); i < targets.Count; i++)
        {
            if (!targets[i].Completed)
            {
                return i;
            }
        }

        return -1;
    }

    private static int ClampRouteIndex(int index, ObservableCollection<TargetItem> targets)
    {
        if (targets.Count == 0)
        {
            return -1;
        }

        return index >= 0 && index < targets.Count ? index : FindFirstIncomplete(targets);
    }

    private static ActiveRouteKind ParseActiveRouteKind(string value)
    {
        return Enum.TryParse<ActiveRouteKind>(value, ignoreCase: true, out var result) ? result : ActiveRouteKind.None;
    }

    private static void MarkNext(ObservableCollection<TargetItem> targets, int index)
    {
        for (var i = 0; i < targets.Count; i++)
        {
            targets[i].IsNext = i == index;
        }
    }

    private void SortBoxelTargetsByNumber()
    {
        var orderedTargets = BoxelTargets.OrderBy(target => target.Number).ToArray();
        if (!orderedTargets.SequenceEqual(BoxelTargets))
        {
            ReplaceTargets(BoxelTargets, orderedTargets);
        }
    }

    private void UpdateAllRouteSummaries()
    {
        UpdateCurrentRouteHighlights();
        ActiveRouteText.Text = GetRouteLabel(_activeRouteKind);
        BoxelNextText.Text = GetCurrentTarget(ActiveRouteKind.Boxel)?.System ?? "None";

        var neutronTarget = GetCurrentTarget(ActiveRouteKind.Neutron)?.System ?? "None";
        NeutronNextText.Text = neutronTarget;

        CarrierNextText.Text = GetCurrentTarget(ActiveRouteKind.Carrier)?.System ?? "None";

        var activeTarget = GetCurrentTarget(_activeRouteKind);
        ActiveNextText.Text = activeTarget?.System ?? "None";

        if (BoxelTargets.Count > 0)
        {
            var done = BoxelTargets.Count(t => t.Completed);
            BoxelSummaryText.Text = $"{BoxelTargets.Count:N0} targets, {done:N0} complete";
        }

        if (NeutronTargets.Count > 0 && !NeutronSummaryText.Text.Contains("Spansh", StringComparison.OrdinalIgnoreCase))
        {
            var done = NeutronTargets.Count(t => t.Completed);
            var jumps = NeutronTargets.Sum(t => t.EstimatedJumps ?? 0);
            NeutronSummaryText.Text = $"{NeutronTargets.Count:N0} targets, {done:N0} complete, {jumps:N0} estimated jumps";
        }

        if (CarrierTargets.Count > 0)
        {
            var done = CarrierTargets.Count(t => t.Completed);
            CarrierSummaryText.Text = $"{CarrierTargets.Count:N0} targets, {done:N0} complete";
        }
    }

    private void UpdateCurrentRouteHighlights()
    {
        UpdateCurrentRouteHighlights(BoxelTargets, _currentSystem);
        UpdateCurrentRouteHighlights(NeutronTargets, _currentSystem);

        var carrierSystem = string.IsNullOrWhiteSpace(_carrier.CurrentSystem)
            ? _currentSystem
            : _carrier.CurrentSystem;
        UpdateCurrentRouteHighlights(CarrierTargets, carrierSystem);
    }

    private static void UpdateCurrentRouteHighlights(IEnumerable<TargetItem> targets, string currentSystem)
    {
        foreach (var target in targets)
        {
            target.IsCurrent = !string.IsNullOrWhiteSpace(currentSystem) && SameSystem(target.System, currentSystem);
        }
    }

    private static string GetRouteLabel(ActiveRouteKind kind)
    {
        return kind switch
        {
            ActiveRouteKind.Boxel => "Boxel survey",
            ActiveRouteKind.Neutron => "Neutron route",
            ActiveRouteKind.Carrier => "Fleet carrier course",
            _ => "None"
        };
    }

    private static void ReplaceTargets(ObservableCollection<TargetItem> destination, IEnumerable<TargetItem> source)
    {
        destination.Clear();
        var number = 1;

        foreach (var item in source)
        {
            item.Number = number++;
            item.IsNext = false;
            destination.Add(item);
        }
    }

    private NeutronMode GetSelectedNeutronMode()
    {
        return NeutronModeComboBox.SelectedIndex == 1 ? NeutronMode.CaspianOvercharge : NeutronMode.Standard;
    }

    private static string BuildBoxelNote(bool skipVisited, bool skipEdsm)
    {
        return (skipVisited, skipEdsm) switch
        {
            (true, true) => "Not in local journals or EDSM",
            (true, false) => "Not in local journals",
            (false, true) => "Not in EDSM",
            _ => string.Empty
        };
    }

    private static string NormalizeBoxelPrefix(string value)
    {
        var prefix = NormalizeSystemNameForDisplay(value);
        if (string.IsNullOrWhiteSpace(prefix))
        {
            return string.Empty;
        }

        if (TrySplitBoxelSystem(prefix, allowSingleDigitCompactSuffix: false, out var splitPrefix, out _))
        {
            return splitPrefix;
        }

        if (Regex.IsMatch(prefix, @"\s[a-hA-H]$"))
        {
            return prefix;
        }

        return prefix.EndsWith('-') ? prefix : $"{prefix}-";
    }

    private static string? BrowseFolder(string currentPath)
    {
        using var dialog = new Forms.FolderBrowserDialog
        {
            SelectedPath = Directory.Exists(currentPath) ? currentPath : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            UseDescriptionForTitle = true,
            Description = "Choose folder"
        };

        return dialog.ShowDialog() == Forms.DialogResult.OK ? dialog.SelectedPath : null;
    }

    private static bool SameSystem(string left, string right)
    {
        return string.Equals(NormalizeSystemName(left), NormalizeSystemName(right), StringComparison.OrdinalIgnoreCase);
    }

    private static bool SameDirectSystem(string left, string right)
    {
        return string.Equals(NormalizeSystemNameForDisplay(left), NormalizeSystemNameForDisplay(right), StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeSystemName(string value)
    {
        var normalized = NormalizeSystemNameForDisplay(value);
        return TryGetZeroBoxelAlias(normalized, out var alias) ? alias : normalized;
    }

    private static string NormalizeSystemNameForDisplay(string value)
    {
        return Regex.Replace(value.Trim().Replace('\u00A0', ' '), @"\s+", " ");
    }

    private static bool TrySplitBoxelSystem(
        string value,
        bool allowSingleDigitCompactSuffix,
        out string prefix,
        out int index)
    {
        prefix = string.Empty;
        index = 0;

        var normalized = NormalizeSystemNameForDisplay(value);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return false;
        }

        var hyphenMatch = Regex.Match(normalized, @"^(?<prefix>.+-)(?<index>\d+)$");
        if (hyphenMatch.Success &&
            int.TryParse(hyphenMatch.Groups["index"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out index))
        {
            prefix = hyphenMatch.Groups["prefix"].Value;
            return true;
        }

        var compactMatch = Regex.Match(normalized, @"^(?<prefix>.+\s[a-hA-H])(?<index>\d+)$");
        if (!compactMatch.Success)
        {
            return false;
        }

        var indexText = compactMatch.Groups["index"].Value;
        if (!allowSingleDigitCompactSuffix && indexText.Length == 1)
        {
            return false;
        }

        if (!int.TryParse(indexText, NumberStyles.Integer, CultureInfo.InvariantCulture, out index))
        {
            return false;
        }

        prefix = compactMatch.Groups["prefix"].Value;
        return true;
    }

    private static bool TryGetZeroBoxelAlias(string system, out string alias)
    {
        alias = string.Empty;
        var match = Regex.Match(NormalizeSystemNameForDisplay(system), @"^(?<prefix>.+\s[a-hA-H])0-(?<index>\d+)$");
        if (!match.Success)
        {
            return false;
        }

        alias = $"{match.Groups["prefix"].Value}{match.Groups["index"].Value}";
        return true;
    }

    private static int ParseInt(string value, int fallback)
    {
        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result) ? result : fallback;
    }

    private static double ParseDouble(string value, double fallback)
    {
        return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var result) ? result : fallback;
    }

    private static string MakeSafeFileName(string name)
    {
        var result = string.IsNullOrWhiteSpace(name) ? "EDPlotter file" : name;
        foreach (var invalid in Path.GetInvalidFileNameChars())
        {
            result = result.Replace(invalid, '_');
        }

        return result;
    }

    private void Log(string message)
    {
        StatusText.Text = message;
    }

    private void InitializeSystemCopyMenus()
    {
        foreach (var grid in new[] { BoxelGrid, NeutronGrid, CarrierGrid })
        {
            var menu = new ContextMenu();
            var copy = new MenuItem { Header = "Copy system name" };
            copy.Click += CopySystemNameFromGrid_Click;
            menu.Items.Add(copy);
            grid.ContextMenu = menu;
            grid.PreviewMouseRightButtonDown += ResultsGrid_PreviewMouseRightButtonDown;
        }
    }

    private void ResultsGrid_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is DataGrid grid && e.OriginalSource is DependencyObject source &&
            ItemsControl.ContainerFromElement(grid, source) is DataGridRow row)
        {
            grid.SelectedItem = row.Item;
        }
    }

    private void CopySystemNameFromGrid_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem menuItem && menuItem.Parent is ContextMenu { PlacementTarget: DataGrid grid } &&
            grid.SelectedItem is TargetItem { System.Length: > 0 } target)
        {
            WpfClipboard.SetText(target.System);
        }
    }

    private void CopyDisplayedSystemName_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem menuItem && menuItem.Parent is ContextMenu { PlacementTarget: TextBlock textBlock } &&
            !string.IsNullOrWhiteSpace(textBlock.Text) && !string.Equals(textBlock.Text, "Unknown", StringComparison.OrdinalIgnoreCase))
        {
            WpfClipboard.SetText(textBlock.Text);
        }
    }
}
