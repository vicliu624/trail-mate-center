using Avalonia.Threading;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Mapsui.Projections;
using Microsoft.Extensions.Logging;
using NetTopologySuite.Geometries;
using NetTopologySuite.Geometries.Prepared;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using TrailMateCenter.Localization;
using TrailMateCenter.Maps;
using TrailMateCenter.Models;
using TrailMateCenter.Osm;
using TrailMateCenter.Places;
using TrailMateCenter.Protocol;
using TrailMateCenter.Services;
using TrailMateCenter.StateMachine;
using TrailMateCenter.Storage;
using TrailMateCenter.Styling;
using TrailMateCenter.Transport;

namespace TrailMateCenter.ViewModels;

public sealed partial class MainWindowViewModel : ViewModelBase
{
    private const byte TeamStateFlagInTeam = 1 << 0;
    private const byte TeamStateFlagPendingJoin = 1 << 1;
    private const byte TeamStateFlagHasTeamId = 1 << 4;
    private const int DashboardTabIndex = 0;
    private const int PropagationTabIndex = 1;
    private const int ChatTabIndex = 2;
    private const int LogsTabIndex = 4;
    private const int EventsTabIndex = 5;
    private const int ExportTabIndex = 7;
    private const int DeviceToolsTabIndex = 8;
    private static readonly string[] LocationMessageKeywords =
    [
        "shared their position",
        "shared location",
        "share location",
        "share your location",
        "位置",
        "分享位置",
        "共享位置",
    ];
    private static readonly HashSet<string> AutoSaveProperties = new(StringComparer.Ordinal)
    {
        nameof(AutoReconnect),
        nameof(AutoConnectOnDetect),
        nameof(ReplayFile),
        nameof(AckTimeoutMs),
        nameof(MaxRetries),
        nameof(OnlineThresholdSeconds),
        nameof(WeakThresholdSeconds),
        nameof(CommandChannel),
        nameof(ContoursEnabled),
        nameof(ContoursUltraFine),
        nameof(EarthdataToken),
        nameof(OfflineMode),
        nameof(MapShowLogs),
        nameof(MapShowMqtt),
        nameof(MapShowGibs),
        nameof(SelectedMapBaseLayer),
        nameof(AprsEnabled),
        nameof(AprsServerHost),
        nameof(AprsServerPort),
        nameof(AprsIgateCallsign),
        nameof(AprsIgateSsid),
        nameof(AprsPasscode),
        nameof(AprsToCall),
        nameof(AprsPath),
        nameof(AprsFilter),
        nameof(AprsTxMinIntervalSec),
        nameof(AprsDedupeWindowSec),
        nameof(AprsPositionIntervalSec),
        nameof(AprsSymbolTable),
        nameof(AprsSymbolCode),
        nameof(AprsUseCompressed),
        nameof(AprsEmitStatus),
        nameof(AprsEmitTelemetry),
        nameof(AprsEmitWeather),
        nameof(AprsEmitMessages),
        nameof(AprsEmitWaypoints),
    };
    private readonly HostLinkClient _client;
    private readonly MeshtasticMqttClient _meshtasticMqtt;
    private readonly AprsGatewayService _aprsGateway;
    private readonly AprsIsClient _aprsClient;
    private readonly ISerialPortEnumerator _portEnumerator;
    private readonly SqliteStore _sqliteStore;
    private readonly SettingsStore _settingsStore;
    private readonly SessionStore _sessionStore;
    private readonly ApproximateLocationService _approximateLocationService;
    private readonly IPropagationUnityProcessManager _propagationUnityProcessManager;
    private readonly bool _keepPropagationUnityAlive;
    private readonly bool _autoAttachExternalUnity;
    private readonly ILogger<MainWindowViewModel> _logger;
    private AppSettings _settings = new();
    private readonly DispatcherTimer _presenceTimer;
    private readonly DispatcherTimer _portScanTimer;
    private readonly HashSet<MapCacheRegionViewModel> _trackedOfflineCacheRegions = new();
    private bool _autoConnectBusy;
    private DateTimeOffset _lastAutoConnectAttempt = DateTimeOffset.MinValue;
    private readonly HashSet<string> _knownPortNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<TacticalEventViewModel> _allTacticalEvents = new();
    private string? _lastHotplugPortName;
    private readonly HashSet<uint> _subjectListeners = new();
    private uint? _selfNodeId;
    private bool _settingsLoaded;
    private DeviceInfo? _lastDeviceInfo;
    private StatusInfo? _lastStatusInfo;
    private MeshProtocolKind _activeMeshProtocol = MeshProtocolKind.Unknown;
    private AprsIsStatus? _lastAprsStatus;
    private AprsGatewayStats? _lastAprsStats;
    private TeamStateEvent? _lastTeamState;
    private bool _teamStateSeenInCurrentConnection;
    private string? _lastErrorKey;
    private object[] _lastErrorArgs = Array.Empty<object>();
    private string? _earthdataStatusKey;
    private object[] _earthdataStatusArgs = Array.Empty<object>();
    private string? _earthdataStatusDetail;
    private bool _earthdataTestBusy;
    private int _settingsSaveDebounceVersion;
    private bool _eventsHistoryLoadTriggered;
    private bool _eventsHistoryLoadInProgress;
    private bool _logsHistoryLoadTriggered;
    private bool _logsHistoryLoadInProgress;
    private bool _initialMapLocationResolved;

    public MainWindowViewModel(
        HostLinkClient client,
        MeshtasticMqttClient meshtasticMqtt,
        AprsGatewayService aprsGateway,
        AprsIsClient aprsClient,
        ISerialPortEnumerator portEnumerator,
        SqliteStore sqliteStore,
        SettingsStore settingsStore,
        LogStore logStore,
        SessionStore sessionStore,
        ExportService exportService,
        ApproximateLocationService approximateLocationService,
        PropagationServiceProcessManager propagationServiceProcessManager,
        IPropagationSimulationService propagationSimulationService,
        IPropagationUnityBridge propagationUnityBridge,
        IPropagationUnityProcessManager propagationUnityProcessManager,
        ILogger<MainWindowViewModel> logger)
    {
        _client = client;
        _meshtasticMqtt = meshtasticMqtt;
        _aprsGateway = aprsGateway;
        _aprsClient = aprsClient;
        _portEnumerator = portEnumerator;
        _sqliteStore = sqliteStore;
        _settingsStore = settingsStore;
        _sessionStore = sessionStore;
        _approximateLocationService = approximateLocationService;
        _propagationUnityProcessManager = propagationUnityProcessManager;
        _keepPropagationUnityAlive = ParseEnvironmentFlag("TRAILMATE_PROPAGATION_UNITY_KEEPALIVE", defaultValue: false);
        _autoAttachExternalUnity = ParseEnvironmentFlag("TRAILMATE_PROPAGATION_UNITY_AUTO_ATTACH", defaultValue: false);
        _logger = logger;

        Config = new ConfigViewModel(_client, logger);
        Propagation = new PropagationViewModel(propagationSimulationService, logStore, propagationServiceProcessManager, propagationUnityBridge);
        Propagation.AttachMap(Map);
        Logs = new LogsViewModel(logStore);
        Events = new EventsViewModel(sessionStore);
        RawFrames = new RawFramesViewModel(sessionStore);
        Export = new ExportViewModel(exportService, sessionStore);

        RefreshPortsCommand = new AsyncRelayCommand(RefreshPortsAsync);
        ConnectCommand = new AsyncRelayCommand(ConnectAsync, CanConnect);
        DisconnectCommand = new AsyncRelayCommand(DisconnectAsync, () => IsConnected);
        Fleet = new DeviceFleetViewModel(_portEnumerator, UnavailableToFleet);
        Fleet.ReservationsChanged += () => ConnectCommand.NotifyCanExecuteChanged();
        Firmware = new FirmwareViewModel(_client, new AvailablePorts(_portEnumerator, ReservedForCompanion));
        Weave = new WeaveViewModel(new AvailablePorts(_portEnumerator, Fleet.Occupied), _aprsClient,
            port => !Firmware.Reserved && !Firmware.Writing &&
                (_client.ConnectionState == ConnectionState.Disconnected || port != _client.ApplicationPort),
            packet =>
            {
                Map.AddWaypoint(null, packet.Latitude!.Value, packet.Longitude!.Value,
                    $"{packet.Call} · {packet.Origin}", pulseDuration: TimeSpan.FromSeconds(6));
                SelectedTabIndex = DashboardTabIndex;
                Map.FocusOn(packet.Latitude.Value, packet.Longitude.Value, 14);
            });
        Weave.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(Weave.Selected)) ConnectCommand.NotifyCanExecuteChanged();
        };
        Firmware.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName is nameof(Firmware.Reserved) or nameof(Firmware.Writing))
                ConnectCommand.NotifyCanExecuteChanged();
        };
        SendCommand = new AsyncRelayCommand(SendAsync, CanSend);
        RetryCommand = new AsyncRelayCommand(RetryAsync, CanRetry);
        QuickSendCommand = new AsyncRelayCommand(QuickSendAsync, CanQuickSend);
        SetTargetToSelectedSubjectCommand = new RelayCommand(SetTargetToSelectedSubject, CanSetTargetToSelectedSubject);
        SaveSettingsCommand = new AsyncRelayCommand(SaveSettingsAsync);
        AddMqttSourceCommand = new RelayCommand(AddMqttSource);
        RemoveMqttSourceCommand = new RelayCommand(RemoveSelectedMqttSource, CanRemoveSelectedMqttSource);
        SaveOfflineCacheRegionCommand = new RelayCommand(SaveOfflineCacheRegionFromSelection, CanSaveOfflineCacheRegionFromSelection);
        ApplyOfflineCacheRegionCommand = new RelayCommand(ApplySelectedOfflineCacheRegion, CanApplySelectedOfflineCacheRegion);
        BuildOfflineCacheRegionCommand = new AsyncRelayCommand(BuildSelectedOfflineCacheRegionAsync, CanBuildSelectedOfflineCacheRegion);
        RemoveOfflineCacheRegionCommand = new RelayCommand(RemoveSelectedOfflineCacheRegion, CanRemoveSelectedOfflineCacheRegion);
        TestEarthdataCommand = new AsyncRelayCommand(TestEarthdataAsync, CanTestEarthdata);
        RallyCommand = new AsyncRelayCommand(() => SendTeamCommandAsync(TeamCommandType.RallyTo));
        MoveCommand = new AsyncRelayCommand(() => SendTeamCommandAsync(TeamCommandType.MoveTo));
        HoldCommand = new AsyncRelayCommand(() => SendTeamCommandAsync(TeamCommandType.Hold));

        _client.ConnectionStateChanged += OnConnectionStateChanged;
        _client.MessageAdded += OnMessageAdded;
        _client.MessageUpdated += OnMessageUpdated;
        _client.DeviceInfoReceived += OnDeviceInfo;
        _client.StatusUpdated += OnStatusUpdated;
        _client.GpsUpdated += OnGpsUpdated;
        _client.PositionUpdated += OnPositionUpdated;
        _client.NodeInfoUpdated += OnNodeInfoUpdated;
        _client.TeamStateUpdated += OnTeamStateUpdated;
        _client.TeamContextChanged += OnTeamContextChanged;
        _client.TacticalEventReceived += OnTacticalEventReceived;
        _meshtasticMqtt.MessageReceived += OnMqttMessageReceived;
        _meshtasticMqtt.PositionReceived += OnMqttPositionReceived;
        _meshtasticMqtt.NodeInfoReceived += OnMqttNodeInfoReceived;
        _meshtasticMqtt.TacticalEventReceived += OnMqttTacticalEventReceived;
        _aprsGateway.StatsChanged += OnAprsStatsChanged;
        _aprsClient.StatusChanged += OnAprsStatusChanged;
        _propagationUnityProcessManager.ProcessStateChanged += OnPropagationUnityProcessStateChanged;

        Propagation.ApplyUnityProcessState(new PropagationUnityProcessStateChangedEventArgs
        {
            ProcessState = _propagationUnityProcessManager.ProcessState,
            ProcessId = _propagationUnityProcessManager.ProcessId,
            Message = "Unity process manager initialized.",
            TimestampUtc = DateTimeOffset.UtcNow,
        });

        var loc = LocalizationService.Instance;
        ConnectionStateText = loc.GetString("Status.Connection.Disconnected");
        AprsConnectionText = loc.GetString("Status.Aprs.Disconnected");

        Languages.Add(new LanguageOptionViewModel("en-US", "Ui.Language.English"));
        Languages.Add(new LanguageOptionViewModel("zh-CN", "Ui.Language.Chinese"));
        foreach (var theme in ThemeService.BuiltInThemes)
        {
            Themes.Add(new ThemeOptionViewModel(theme));
        }
        MapBaseLayers.Add(new MapBaseLayerOptionViewModel(MapBaseLayerKind.Osm, "Ui.Dashboard.BaseMap.Osm"));
        MapBaseLayers.Add(new MapBaseLayerOptionViewModel(MapBaseLayerKind.Terrain, "Ui.Dashboard.BaseMap.Terrain"));
        MapBaseLayers.Add(new MapBaseLayerOptionViewModel(MapBaseLayerKind.Satellite, "Ui.Dashboard.BaseMap.Satellite"));
        SelectedMapBaseLayer = MapBaseLayers.FirstOrDefault();
        SelectedLanguage = Languages.FirstOrDefault(l => l.Culture.Name == loc.CurrentCulture.Name)
            ?? Languages.FirstOrDefault(l => l.Culture.TwoLetterISOLanguageName == loc.CurrentCulture.TwoLetterISOLanguageName)
            ?? Languages.FirstOrDefault();
        SelectedTheme = Themes.FirstOrDefault(t => t.Definition.Id == ThemeService.Instance.CurrentTheme.Id)
            ?? Themes.FirstOrDefault();
        LocalizationService.Instance.CultureChanged += (_, _) => RefreshLocalization();

        LoadMqttSources(null);
        _ = LoadSettingsAsync();
        _ = RefreshPortsAsync();

        Map.EnableCluster = MapEnableCluster;
        Map.FollowLatest = MapFollowLatest;
        UpdateMapMqttVisibility();
        Map.SetGibsVisibility(MapShowGibs);
        Map.PropertyChanged += OnMapPropertyChanged;
        _ = EnsureInitialMapLocationAsync();

        _presenceTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _presenceTimer.Tick += (_, _) => RefreshSubjectStatuses();
        _presenceTimer.Start();

        LoadSeverityRules(new Dictionary<TacticalEventKind, TacticalSeverity>());

        _portScanTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _portScanTimer.Tick += async (_, _) => await AutoScanAsync();

        SelectedChannel = Channels.FirstOrDefault();

        LoadHistoryFromSession();

        PropertyChanged += OnSettingsPropertyChanged;

        Teams.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasTeams));
            OnPropertyChanged(nameof(HasNoTeams));
        };
    }

    public ObservableCollection<SerialPortInfoViewModel> Ports { get; } = new();
    public ObservableCollection<MessageItemViewModel> Messages { get; } = new();
    public ObservableCollection<MessageItemViewModel> FilteredMessages { get; } = new();
    public ObservableCollection<LanguageOptionViewModel> Languages { get; } = new();
    public ObservableCollection<ThemeOptionViewModel> Themes { get; } = new();
    public ObservableCollection<MapBaseLayerOptionViewModel> MapBaseLayers { get; } = new();
    public ObservableCollection<ChannelOptionViewModel> Channels { get; } = new()
    {
        new ChannelOptionViewModel(0),
        new ChannelOptionViewModel(1),
        new ChannelOptionViewModel(2),
    };
    public ObservableCollection<ConversationItemViewModel> Conversations { get; } = new();
    public ObservableCollection<TacticalEventViewModel> TacticalEvents { get; } = new();
    public ObservableCollection<SubjectViewModel> Subjects { get; } = new();
    public ObservableCollection<TeamGroupViewModel> Teams { get; } = new();
    public ObservableCollection<SubjectViewModel> UngroupedSubjects { get; } = new();
    public ObservableCollection<SeverityRuleViewModel> SeverityRules { get; } = new();
    public ObservableCollection<MqttSourceViewModel> MqttSources { get; } = new();
    public ObservableCollection<MapCacheRegionViewModel> OfflineCacheRegions { get; } = new();

    public MapViewModel Map { get; } = new();

    public ConfigViewModel Config { get; }
    public PropagationViewModel Propagation { get; }
    public LogsViewModel Logs { get; }
    public EventsViewModel Events { get; }
    public RawFramesViewModel RawFrames { get; }
    public ExportViewModel Export { get; }

    [ObservableProperty]
    private SerialPortInfoViewModel? _selectedPort;

    [ObservableProperty]
    private bool _useReplay;

    [ObservableProperty]
    private string _replayFile = string.Empty;

    [ObservableProperty]
    private bool _autoReconnect = true;

    [ObservableProperty]
    private bool _autoConnectOnDetect;

    [ObservableProperty]
    private string _connectionStateText = string.Empty;

    [ObservableProperty]
    private string _lastError = string.Empty;

    [ObservableProperty]
    private bool _isConnected;

    [ObservableProperty]
    private string _managementReport = string.Empty;

    [ObservableProperty]
    private NativeSettingsViewModel? _nativeSettings;

    [ObservableProperty]
    private ManagedChatViewModel? _managedChat;

    [ObservableProperty]
    private ManagementSession? _authorSession;

    public WorkspaceProtocol SharedTool(string tool)
    {
        if (UseReplay || !IsConnected || AuthorSession is not { } session ||
            session != _client.Management || _client.DeviceInfo is not { } info || Firmware.Reserved)
            throw new InvalidOperationException("HostLink Management");
        return new WorkspaceProtocol(tool, session, info);
    }

    [ObservableProperty]
    private OutdoorViewModel? _outdoor;

    [ObservableProperty]
    private GeocacheViewModel? _geocaches;

    [RelayCommand]
    private async Task ProbeManagementAsync(CancellationToken token)
    {
        var loc = LocalizationService.Instance;
        ManagementReport = "…";
        try
        {
            var caps = await _client.ReadManagementCapabilitiesAsync(token);
            var groups = caps.Operations.Order().GroupBy(op => op switch
            {
                0 or 3 => "Session",
                10 => "Flash",
                < 16 => "Identity",
                < 32 => "Config",
                < 48 => "Transfer",
                < 64 => "Jobs",
                < 80 => "Cache",
                < 112 => "Tracks",
                <= 118 => "Chat",
                _ => "Other"
            });
            if (!token.IsCancellationRequested)
                ManagementReport = loc.Format("Tools.Limits", caps.FrameBytes, caps.ChunkBytes, caps.Window, caps.Schema)
                    + Environment.NewLine + string.Join(Environment.NewLine, groups.Select(group =>
                        loc.GetString("Tools." + group.Key + "Ops") + "  " + string.Join(", ", group)));
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            ManagementReport = ex is NotSupportedException ? loc.GetString("Tools.Legacy") : ex.Message;
        }
        catch (Exception) when (token.IsCancellationRequested) { }
    }

    [ObservableProperty]
    private string _target = string.Empty;

    [ObservableProperty]
    private ChannelOptionViewModel? _selectedChannel;

    [ObservableProperty]
    private ConversationItemViewModel? _selectedConversation;

    [ObservableProperty]
    private string _outgoingText = string.Empty;

    [ObservableProperty]
    private MessageItemViewModel? _selectedMessage;

    [ObservableProperty]
    private string _deviceInfo = string.Empty;

    [ObservableProperty]
    private string _statusPanel = string.Empty;

    [ObservableProperty]
    private string _capabilitiesInfo = string.Empty;

    [ObservableProperty]
    private int _ackTimeoutMs = 1500;

    [ObservableProperty]
    private int _maxRetries = 2;

    [ObservableProperty]
    private int _onlineThresholdSeconds = 30;

    [ObservableProperty]
    private int _weakThresholdSeconds = 120;

    [ObservableProperty]
    private int _commandChannel = 0;

    [ObservableProperty]
    private int _commandRadiusMeters = 50;

    [ObservableProperty]
    private int _commandPriority = 0;

    [ObservableProperty]
    private string _commandNote = string.Empty;

    [ObservableProperty]
    private bool _mapFollowLatest;

    [ObservableProperty]
    private bool _mapEnableCluster = true;

    [ObservableProperty]
    private bool _contoursEnabled = true;

    [ObservableProperty]
    private bool _contoursUltraFine;

    [ObservableProperty]
    private string _earthdataToken = string.Empty;

    [ObservableProperty]
    private bool _offlineMode;

    [ObservableProperty]
    private bool _mapShowLogs;

    [ObservableProperty]
    private bool _mapShowMqtt = true;

    [ObservableProperty]
    private bool _mapShowGibs;

    [ObservableProperty]
    private MapBaseLayerOptionViewModel? _selectedMapBaseLayer;

    [ObservableProperty]
    private MqttSourceViewModel? _selectedMqttSource;

    [ObservableProperty]
    private MapCacheRegionViewModel? _selectedOfflineCacheRegion;

    [ObservableProperty]
    private string _offlineCacheRegionName = string.Empty;

    [ObservableProperty]
    private bool _isOfflineCacheHealthRefreshing;

    [ObservableProperty]
    private bool _isOfflineCacheExporting;

    [ObservableProperty]
    private string _offlineCacheExportStatusText = string.Empty;

    [ObservableProperty]
    private bool _isMessagePanelExpanded = true;

    [ObservableProperty]
    private SubjectViewModel? _selectedSubject;

    [ObservableProperty]
    private string _selectedSubjectDisplayId = "--";

    [ObservableProperty]
    private TacticalEventViewModel? _selectedTacticalEvent;

    [ObservableProperty]
    private bool _showTeamEventsOnly;

    [ObservableProperty]
    private string _quickMessageText = string.Empty;

    [ObservableProperty]
    private bool _hasSelectedSubject;

    [ObservableProperty]
    private bool _aprsEnabled;

    [ObservableProperty]
    private string _aprsServerHost = string.Empty;

    [ObservableProperty]
    private int _aprsServerPort = 14580;

    [ObservableProperty]
    private string _aprsIgateCallsign = string.Empty;

    [ObservableProperty]
    private int _aprsIgateSsid;

    [ObservableProperty]
    private string _aprsPasscode = string.Empty;

    [ObservableProperty]
    private string _aprsToCall = string.Empty;

    [ObservableProperty]
    private string _aprsPath = string.Empty;

    [ObservableProperty]
    private string _aprsFilter = string.Empty;

    [ObservableProperty]
    private int _aprsTxMinIntervalSec = 30;

    [ObservableProperty]
    private int _aprsDedupeWindowSec = 30;

    [ObservableProperty]
    private int _aprsPositionIntervalSec = 60;

    [ObservableProperty]
    private string _aprsSymbolTable = "/";

    [ObservableProperty]
    private string _aprsSymbolCode = ">";

    [ObservableProperty]
    private bool _aprsUseCompressed = true;

    [ObservableProperty]
    private bool _aprsEmitStatus = true;

    [ObservableProperty]
    private bool _aprsEmitTelemetry = true;

    [ObservableProperty]
    private bool _aprsEmitWeather = true;

    [ObservableProperty]
    private bool _aprsEmitMessages = true;

    [ObservableProperty]
    private bool _aprsEmitWaypoints = true;

    [ObservableProperty]
    private string _aprsConnectionText = string.Empty;

    [ObservableProperty]
    private string _aprsConnectionColor = "#9AA3AE";

    [ObservableProperty]
    private string _aprsStatsText = string.Empty;

    [ObservableProperty]
    private string _earthdataStatusText = string.Empty;

    [ObservableProperty]
    private string _earthdataStatusColor = "#9AA3AE";

    public bool HasNoSelectedSubject => !HasSelectedSubject;

    [ObservableProperty]
    private LanguageOptionViewModel? _selectedLanguage;

    [ObservableProperty]
    private ThemeOptionViewModel? _selectedTheme;

    [ObservableProperty]
    private int _selectedTabIndex;

    [ObservableProperty]
    private int _unreadChatCount;

    public bool HasUnreadChat => UnreadChatCount > 0;
    public MeshProtocolKind ActiveMeshProtocol => _activeMeshProtocol;
    public bool IsMeshCoreMode => _activeMeshProtocol == MeshProtocolKind.MeshCore;
    public bool IsMeshtasticMode => _activeMeshProtocol == MeshProtocolKind.Meshtastic;
    public bool CanUseExternalFeeds => CanUseMeshtasticExternalFeeds();
    public bool CanUseAprsGateway => CanUseMeshtasticExternalFeeds();
    public bool CanUseMeshtasticMqtt => CanUseMeshtasticExternalFeeds();
    public bool CanContinueSelectedOfflineCacheRegion => CanBuildRegion(SelectedOfflineCacheRegion);
    public bool CanExportSelectedOfflineCacheRegion => SelectedOfflineCacheRegion is not null &&
                                                      !Map.IsOfflineCacheRunning &&
                                                      !IsOfflineCacheExporting;
    public bool CanResumeSelectedOfflineCacheRegionExport => CanExportSelectedOfflineCacheRegion &&
                                                             SelectedOfflineCacheRegion?.CanResumeExport == true;
    public bool HasTeams => Teams.Count > 0 || HasAnyTeamSignal();
    public bool HasNoTeams => Teams.Count == 0 && IsConfirmedNotInTeam();
    public bool SupportsTeamAppPosting => _client.SupportsTxAppDataCommand;

    public IAsyncRelayCommand RefreshPortsCommand { get; }
    public IAsyncRelayCommand ConnectCommand { get; }
    public FirmwareViewModel Firmware { get; }
    public DeviceFleetViewModel Fleet { get; }
    public WeaveViewModel Weave { get; }
    public IAsyncRelayCommand DisconnectCommand { get; }
    public IAsyncRelayCommand SendCommand { get; }
    public IAsyncRelayCommand RetryCommand { get; }
    public IAsyncRelayCommand QuickSendCommand { get; }
    public IRelayCommand SetTargetToSelectedSubjectCommand { get; }
    public IAsyncRelayCommand SaveSettingsCommand { get; }
    public IRelayCommand AddMqttSourceCommand { get; }
    public IRelayCommand RemoveMqttSourceCommand { get; }
    public IRelayCommand SaveOfflineCacheRegionCommand { get; }
    public IRelayCommand ApplyOfflineCacheRegionCommand { get; }
    public IAsyncRelayCommand BuildOfflineCacheRegionCommand { get; }
    public IRelayCommand RemoveOfflineCacheRegionCommand { get; }
    public IAsyncRelayCommand TestEarthdataCommand { get; }
    public IAsyncRelayCommand RallyCommand { get; }
    public IAsyncRelayCommand MoveCommand { get; }
    public IAsyncRelayCommand HoldCommand { get; }

    partial void OnSelectedLanguageChanged(LanguageOptionViewModel? value)
    {
        if (value is null)
            return;

        var current = LocalizationService.Instance.CurrentCulture;
        if (string.Equals(current.Name, value.Culture.Name, StringComparison.OrdinalIgnoreCase))
            return;

        LocalizationService.Instance.ApplyCulture(value.Culture);

        if (_settingsLoaded)
        {
            _ = SaveSettingsAsync();
        }
    }

    partial void OnSelectedThemeChanged(ThemeOptionViewModel? value)
    {
        if (value is null)
            return;

        if (ThemeService.Instance.CurrentTheme.Id == value.Definition.Id)
            return;

        ThemeService.Instance.ApplyTheme(value.Definition);

        if (_settingsLoaded)
        {
            _ = SaveSettingsAsync();
        }
    }

    partial void OnContoursEnabledChanged(bool value)
    {
        Map.UpdateContourSettings(BuildContourSettings());
    }

    partial void OnContoursUltraFineChanged(bool value)
    {
        Map.UpdateContourSettings(BuildContourSettings());
    }

    partial void OnEarthdataTokenChanged(string value)
    {
        Map.UpdateContourSettings(BuildContourSettings());
        ScheduleSettingsSave();
    }

    private void ScheduleSettingsSave()
    {
        if (!_settingsLoaded)
            return;

        var scheduledVersion = Interlocked.Increment(ref _settingsSaveDebounceVersion);

        _ = Task.Run(async () =>
        {
            await Task.Delay(800).ConfigureAwait(false);
            if (scheduledVersion != Volatile.Read(ref _settingsSaveDebounceVersion))
                return;

            Dispatcher.UIThread.Post(async () =>
            {
                try
                {
                    await SaveSettingsAsync();
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to auto-save settings");
                }
            });
        });
    }

    private void SetLastError(string message)
    {
        _lastErrorKey = null;
        _lastErrorArgs = Array.Empty<object>();
        LastError = message;
    }

    private void SetLastErrorLocalized(string key, params object[] args)
    {
        _lastErrorKey = key;
        _lastErrorArgs = args ?? Array.Empty<object>();
        LastError = _lastErrorArgs.Length == 0
            ? LocalizationService.Instance.GetString(key)
            : LocalizationService.Instance.Format(key, _lastErrorArgs);
    }

    private void SetEarthdataStatus(string key, string color, string? detail, params object[] args)
    {
        _earthdataStatusKey = key;
        _earthdataStatusArgs = args ?? Array.Empty<object>();
        _earthdataStatusDetail = detail;
        EarthdataStatusColor = color;
        EarthdataStatusText = _earthdataStatusArgs.Length == 0
            ? LocalizationService.Instance.GetString(key)
            : LocalizationService.Instance.Format(key, _earthdataStatusArgs);
        if (!string.IsNullOrWhiteSpace(_earthdataStatusDetail))
        {
            EarthdataStatusText = $"{EarthdataStatusText}\n{_earthdataStatusDetail}";
        }
    }

    private void SetEarthdataStatus(string key, string color, params object[] args)
    {
        SetEarthdataStatus(key, color, null, args);
    }

    private async Task LoadSettingsAsync()
    {
        try
        {
            _settings = await _settingsStore.LoadAsync(CancellationToken.None);
            AutoReconnect = _settings.AutoReconnect;
            AutoConnectOnDetect = _settings.AutoConnectOnDetect;
            ReplayFile = _settings.LastReplayFile ?? string.Empty;
            AckTimeoutMs = _settings.AckTimeoutMs;
            MaxRetries = _settings.MaxRetries;

            OnlineThresholdSeconds = _settings.Tactical.OnlineThresholdSeconds;
            WeakThresholdSeconds = _settings.Tactical.WeakThresholdSeconds;
            CommandChannel = _settings.Tactical.CommandChannel;
            LoadSeverityRules(_settings.Tactical.SeverityOverrides);

            AprsEnabled = _settings.Aprs.Enabled;
            AprsServerHost = _settings.Aprs.ServerHost;
            AprsServerPort = _settings.Aprs.ServerPort;
            AprsIgateCallsign = _settings.Aprs.IgateCallsign;
            AprsIgateSsid = _settings.Aprs.IgateSsid;
            AprsPasscode = _settings.Aprs.Passcode;
            AprsToCall = _settings.Aprs.ToCall;
            AprsPath = _settings.Aprs.Path;
            AprsFilter = _settings.Aprs.Filter;
            AprsTxMinIntervalSec = _settings.Aprs.TxMinIntervalSec;
            AprsDedupeWindowSec = _settings.Aprs.DedupeWindowSec;
            AprsPositionIntervalSec = _settings.Aprs.PositionIntervalSec;
            AprsSymbolTable = _settings.Aprs.SymbolTable.ToString();
            AprsSymbolCode = _settings.Aprs.SymbolCode.ToString();
            AprsUseCompressed = _settings.Aprs.UseCompressed;
            AprsEmitStatus = _settings.Aprs.EmitStatus;
            AprsEmitTelemetry = _settings.Aprs.EmitTelemetry;
            AprsEmitWeather = _settings.Aprs.EmitWeather;
            AprsEmitMessages = _settings.Aprs.EmitMessages;
            AprsEmitWaypoints = _settings.Aprs.EmitWaypoints;

            OfflineMode = _settings.Ui.OfflineMode;
            _aprsGateway.ApplySettings(BuildEffectiveAprsSettings(_settings.Aprs));

            ContoursEnabled = _settings.Contours.Enabled;
            ContoursUltraFine = _settings.Contours.EnableUltraFine;
            EarthdataToken = _settings.Contours.Earthdata.Token;
            Map.UpdateContourSettings(_settings.Contours);

            if (!string.IsNullOrWhiteSpace(_settings.Ui.Language))
            {
                var language = Languages.FirstOrDefault(l => string.Equals(l.Culture.Name, _settings.Ui.Language, StringComparison.OrdinalIgnoreCase))
                    ?? Languages.FirstOrDefault(l => string.Equals(l.Culture.TwoLetterISOLanguageName, _settings.Ui.Language, StringComparison.OrdinalIgnoreCase));
                if (language is not null)
                {
                    SelectedLanguage = language;
                }
            }

            if (!string.IsNullOrWhiteSpace(_settings.Ui.Theme))
            {
                var theme = Themes.FirstOrDefault(t => string.Equals(t.Definition.Id, _settings.Ui.Theme, StringComparison.OrdinalIgnoreCase));
                if (theme is not null)
                {
                    SelectedTheme = theme;
                }
            }

            MapShowLogs = _settings.Ui.ShowMapLogs;
            MapShowMqtt = _settings.Ui.ShowMapMqtt;
            MapShowGibs = _settings.Ui.ShowMapGibs;
            var desiredBaseLayer = ParseMapBaseLayer(_settings.Ui.MapBaseLayer);
            SelectedMapBaseLayer = MapBaseLayers.FirstOrDefault(item => item.Kind == desiredBaseLayer)
                ?? MapBaseLayers.FirstOrDefault();
            var mqttSettings = await LoadMqttSettingsAsync(CancellationToken.None);
            _settings = _settings with { Mqtt = mqttSettings };
            LoadMqttSources(mqttSettings.Sources);
            _meshtasticMqtt.ApplySettings(BuildEffectiveMqttSettings(mqttSettings));
            UpdateMapMqttVisibility();

            var cacheRegions = await _sqliteStore.LoadMapCacheRegionsAsync(CancellationToken.None);
            LoadOfflineCacheRegions(cacheRegions);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load settings");
        }
        finally
        {
            _settingsLoaded = true;
        }
    }

    private async Task RefreshPortsAsync()
    {
        var ports = await _portEnumerator.GetPortsAsync(CancellationToken.None);
        var deduped = ports
            .GroupBy(p => p.PortName, StringComparer.OrdinalIgnoreCase)
            .Select(group => group
                .OrderByDescending(p => !string.IsNullOrWhiteSpace(p.FriendlyName))
                .ThenByDescending(p => !string.IsNullOrWhiteSpace(p.Description))
                .ThenByDescending(p => !string.IsNullOrWhiteSpace(p.VendorId) || !string.IsNullOrWhiteSpace(p.ProductId))
                .First())
            .OrderBy(p => p.PortName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var added = deduped
            .Where(p => !_knownPortNames.Contains(p.PortName))
            .OrderByDescending(p => IsLikelyExternalSerialPort(p.PortName))
            .ThenByDescending(p => !string.IsNullOrWhiteSpace(p.VendorId) || !string.IsNullOrWhiteSpace(p.ProductId))
            .ThenBy(p => p.PortName, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (added.Count > 0)
        {
            _lastHotplugPortName = added[0].PortName;
            _logger.LogInformation("Detected serial port: {Port}", _lastHotplugPortName);
        }

        _knownPortNames.Clear();
        foreach (var port in deduped)
            _knownPortNames.Add(port.PortName);

        var previous = SelectedPort?.PortName;
        Ports.Clear();
        foreach (var port in deduped)
            Ports.Add(new SerialPortInfoViewModel(port));

        var target = Ports.FirstOrDefault(p => string.Equals(p.PortName, previous, StringComparison.OrdinalIgnoreCase))
            ?? Ports.FirstOrDefault(p => string.Equals(p.PortName, _settings.LastPort, StringComparison.OrdinalIgnoreCase))
            ?? Ports.FirstOrDefault(p => string.Equals(p.PortName, _lastHotplugPortName, StringComparison.OrdinalIgnoreCase))
            ?? Ports.FirstOrDefault();
        SelectedPort = target;
    }

    private bool UnavailableToFleet(string port) =>
        Firmware.Reserved || Firmware.Writing || Firmware.Busy || port == Weave.Selected?.PortName ||
        (_client.ConnectionState != ConnectionState.Disconnected && port == _client.ApplicationPort);

    private bool ReservedForCompanion(string port) => Fleet.Occupied(port) || port == Weave.Selected?.PortName;

    private bool CanConnect()
    {
        return !Firmware.Reserved && !Firmware.Writing &&
            (UseReplay || SelectedPort is not null && !ReservedForCompanion(SelectedPort.PortName));
    }

    private async Task ConnectAsync()
    {
        if (!CanConnect()) return;
        try
        {
            var options = new ConnectionOptions
            {
                AutoReconnect = AutoReconnect,
                AckTimeout = TimeSpan.FromMilliseconds(AckTimeoutMs),
                MaxRetries = MaxRetries,
            };

            TransportEndpoint endpoint = UseReplay
                ? new ReplayEndpoint(ReplayFile, _settings.ReplaySpeed)
                : new SerialEndpoint(SelectedPort?.PortName ?? string.Empty);

            await _client.ConnectAsync(endpoint, options, CancellationToken.None);
            await SaveSettingsAsync();
        }
        catch (Exception ex)
        {
            SetLastError(ex.Message);
        }
    }

    private async Task SaveSettingsAsync()
    {
        var overrides = SeverityRules.ToDictionary(r => r.Kind, r => r.Severity);
        var mqttSettings = BuildMqttSettings();
        var newSettings = _settings with
        {
            AutoReconnect = AutoReconnect,
            AutoConnectOnDetect = AutoConnectOnDetect,
            LastPort = SelectedPort?.PortName,
            LastReplayFile = ReplayFile,
            AckTimeoutMs = AckTimeoutMs,
            MaxRetries = MaxRetries,
            Ui = _settings.Ui with
            {
                Language = SelectedLanguage?.Culture.Name ?? string.Empty,
                Theme = SelectedTheme?.Definition.Id ?? string.Empty,
                OfflineMode = OfflineMode,
                ShowMapLogs = MapShowLogs,
                ShowMapMqtt = MapShowMqtt,
                ShowMapGibs = MapShowGibs,
                MapBaseLayer = (SelectedMapBaseLayer?.Kind ?? MapBaseLayerKind.Osm).ToString(),
            },
            Tactical = _settings.Tactical with
            {
                OnlineThresholdSeconds = OnlineThresholdSeconds,
                WeakThresholdSeconds = WeakThresholdSeconds,
                CommandChannel = (byte)Math.Clamp(CommandChannel, 0, 255),
                SeverityOverrides = overrides,
            },
            Aprs = _settings.Aprs with
            {
                Enabled = AprsEnabled,
                ServerHost = AprsServerHost.Trim(),
                ServerPort = AprsServerPort,
                IgateCallsign = AprsIgateCallsign.Trim(),
                IgateSsid = (byte)Math.Clamp(AprsIgateSsid, 0, 15),
                Passcode = AprsPasscode.Trim(),
                ToCall = AprsToCall.Trim(),
                Path = AprsPath.Trim(),
                Filter = AprsFilter.Trim(),
                TxMinIntervalSec = Math.Max(1, AprsTxMinIntervalSec),
                DedupeWindowSec = Math.Max(1, AprsDedupeWindowSec),
                PositionIntervalSec = Math.Max(5, AprsPositionIntervalSec),
                SymbolTable = string.IsNullOrWhiteSpace(AprsSymbolTable) ? '/' : AprsSymbolTable[0],
                SymbolCode = string.IsNullOrWhiteSpace(AprsSymbolCode) ? '>' : AprsSymbolCode[0],
                UseCompressed = AprsUseCompressed,
                EmitStatus = AprsEmitStatus,
                EmitTelemetry = AprsEmitTelemetry,
                EmitWeather = AprsEmitWeather,
                EmitMessages = AprsEmitMessages,
                EmitWaypoints = AprsEmitWaypoints,
            },
            // MQTT source definitions are stored in SQLite.
            Mqtt = new MeshtasticMqttSettings
            {
                Sources = new List<MeshtasticMqttSourceSettings>(),
            },
            Contours = _settings.Contours with
            {
                Enabled = ContoursEnabled,
                EnableUltraFine = ContoursUltraFine,
                Earthdata = _settings.Contours.Earthdata with
                {
                    Token = EarthdataToken.Trim(),
                },
            },
        };
        _settings = newSettings with { Mqtt = mqttSettings };
        await _settingsStore.SaveAsync(newSettings, CancellationToken.None);
        await _sqliteStore.SaveMqttSourcesAsync(mqttSettings.Sources, CancellationToken.None);
        ApplyExternalFeedRuntimeState();
        Map.UpdateContourSettings(newSettings.Contours);
    }

    private bool CanTestEarthdata()
    {
        return !_earthdataTestBusy;
    }

    private async Task TestEarthdataAsync()
    {
        if (_earthdataTestBusy)
            return;

        _earthdataTestBusy = true;
        TestEarthdataCommand.NotifyCanExecuteChanged();
        SetEarthdataStatus("Status.Earthdata.Testing", "#9AA3AE");
        try
        {
            var result = await Map.TestEarthdataCredentialsAsync();
            switch (result.Status)
            {
                case EarthdataTestStatus.Success:
                    SetEarthdataStatus("Status.Earthdata.Ok", "#9FE870", result.Detail);
                    break;
                case EarthdataTestStatus.MissingCredentials:
                    SetEarthdataStatus("Status.Earthdata.Missing", "#F59E0B", result.Detail);
                    break;
                case EarthdataTestStatus.NoDataInView:
                    SetEarthdataStatus("Status.Earthdata.NoData", "#A4AFBC", result.Detail);
                    break;
                case EarthdataTestStatus.NoViewport:
                    SetEarthdataStatus("Status.Earthdata.NoViewport", "#A4AFBC", result.Detail);
                    break;
                case EarthdataTestStatus.Unauthorized:
                    SetEarthdataStatus("Status.Earthdata.Unauthorized", "#EF4444", result.Detail);
                    break;
                case EarthdataTestStatus.AccessDenied:
                    SetEarthdataStatus("Status.Earthdata.AccessDenied", "#F59E0B", result.Detail);
                    break;
                case EarthdataTestStatus.Error:
                    SetEarthdataStatus("Status.Earthdata.Error", "#EF4444", result.Detail ?? "Unknown");
                    break;
            }
        }
        finally
        {
            _earthdataTestBusy = false;
            TestEarthdataCommand.NotifyCanExecuteChanged();
        }
    }

    private ContourSettings BuildContourSettings()
    {
        var baseSettings = _settings.Contours;
        return baseSettings with
        {
            Enabled = ContoursEnabled,
            EnableUltraFine = ContoursUltraFine,
            Earthdata = baseSettings.Earthdata with
            {
                Token = EarthdataToken.Trim(),
            },
        };
    }

    private static MapBaseLayerKind ParseMapBaseLayer(string? value)
    {
        if (Enum.TryParse<MapBaseLayerKind>(value, true, out var parsed))
            return parsed;

        return MapBaseLayerKind.Osm;
    }

    private MeshtasticMqttSettings BuildMqttSettings()
    {
        var sources = MqttSources
            .Select(s => s.ToSettings())
            .ToList();

        if (sources.Count == 0)
            sources.Add(MeshtasticMqttSourceSettings.CreateDefault());

        return new MeshtasticMqttSettings
        {
            Sources = sources,
        };
    }

    private bool CanUseMeshtasticExternalFeeds()
    {
        return !OfflineMode && _activeMeshProtocol != MeshProtocolKind.MeshCore;
    }

    private string GetActiveMeshProtocolTag()
    {
        return _activeMeshProtocol.ToShortTag();
    }

    private AprsSettings BuildEffectiveAprsSettings(AprsSettings settings)
    {
        return !CanUseMeshtasticExternalFeeds()
            ? settings with { Enabled = false }
            : settings;
    }

    private MeshtasticMqttSettings BuildEffectiveMqttSettings(MeshtasticMqttSettings settings)
    {
        if (CanUseMeshtasticExternalFeeds())
            return settings;

        return settings with
        {
            Sources = (settings.Sources ?? new List<MeshtasticMqttSourceSettings>())
                .Select(source => source with { Enabled = false })
                .ToList(),
        };
    }

    private void UpdateMapMqttVisibility()
    {
        Map.SetMqttVisibility(CanUseMeshtasticExternalFeeds() && MapShowMqtt);
    }

    private void ApplyExternalFeedRuntimeState()
    {
        if (!_settingsLoaded)
            return;

        _aprsGateway.ApplySettings(BuildEffectiveAprsSettings(_settings.Aprs));
        _meshtasticMqtt.ApplySettings(BuildEffectiveMqttSettings(BuildMqttSettings()));
        UpdateMapMqttVisibility();
    }

    private async Task<MeshtasticMqttSettings> LoadMqttSettingsAsync(CancellationToken cancellationToken)
    {
        var sqliteSources = await _sqliteStore.LoadMqttSourcesAsync(cancellationToken);
        if (sqliteSources.Count > 0)
        {
            return new MeshtasticMqttSettings
            {
                Sources = sqliteSources.ToList(),
            };
        }

        var fallbackSources = (_settings.Mqtt.Sources ?? new List<MeshtasticMqttSourceSettings>())
            .ToList();
        if (fallbackSources.Count == 0)
            fallbackSources = MeshtasticMqttSettings.CreateDefault().Sources.ToList();

        await _sqliteStore.SaveMqttSourcesAsync(fallbackSources, cancellationToken);

        return new MeshtasticMqttSettings
        {
            Sources = fallbackSources,
        };
    }

    private void LoadMqttSources(IEnumerable<MeshtasticMqttSourceSettings>? sources)
    {
        foreach (var source in MqttSources)
        {
            source.PropertyChanged -= OnMqttSourcePropertyChanged;
        }

        MqttSources.Clear();

        var list = (sources ?? Array.Empty<MeshtasticMqttSourceSettings>()).ToList();
        if (list.Count == 0)
        {
            list.Add(MeshtasticMqttSourceSettings.CreateDefault());
        }

        foreach (var source in list)
        {
            var vm = MqttSourceViewModel.FromSettings(source);
            vm.PropertyChanged += OnMqttSourcePropertyChanged;
            MqttSources.Add(vm);
        }

        SelectedMqttSource = MqttSources.FirstOrDefault();
        RemoveMqttSourceCommand.NotifyCanExecuteChanged();
    }

    private void AddMqttSource()
    {
        var source = MqttSourceViewModel.CreateDefault();
        source.Name = $"MQTT {MqttSources.Count + 1}";
        source.PropertyChanged += OnMqttSourcePropertyChanged;
        MqttSources.Add(source);
        SelectedMqttSource = source;
        RemoveMqttSourceCommand.NotifyCanExecuteChanged();
        ScheduleSettingsSave();
    }

    private bool CanRemoveSelectedMqttSource()
    {
        return SelectedMqttSource is not null && MqttSources.Count > 1;
    }

    private void RemoveSelectedMqttSource()
    {
        if (SelectedMqttSource is null)
            return;
        if (MqttSources.Count <= 1)
            return;

        var index = MqttSources.IndexOf(SelectedMqttSource);
        if (index < 0)
            return;

        SelectedMqttSource.PropertyChanged -= OnMqttSourcePropertyChanged;
        MqttSources.RemoveAt(index);
        if (MqttSources.Count == 0)
        {
            AddMqttSource();
        }
        else
        {
            SelectedMqttSource = MqttSources[Math.Min(index, MqttSources.Count - 1)];
            ScheduleSettingsSave();
        }
        RemoveMqttSourceCommand.NotifyCanExecuteChanged();
    }

    private void OnMqttSourcePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(e.PropertyName))
            return;
        ScheduleSettingsSave();
    }

    private void LoadOfflineCacheRegions(IEnumerable<MapCacheRegionSettings>? regions)
    {
        foreach (var tracked in _trackedOfflineCacheRegions.ToArray())
        {
            UntrackOfflineCacheRegion(tracked);
        }

        OfflineCacheRegions.Clear();
        foreach (var region in (regions ?? Array.Empty<MapCacheRegionSettings>()))
        {
            var vm = MapCacheRegionViewModel.FromSettings(region);
            TrackOfflineCacheRegion(vm);
            OfflineCacheRegions.Add(vm);
        }

        SelectedOfflineCacheRegion = OfflineCacheRegions.FirstOrDefault();
        ApplyOfflineCacheRegionCommand.NotifyCanExecuteChanged();
        NotifyOfflineCacheBuildAvailabilityChanged();
        RemoveOfflineCacheRegionCommand.NotifyCanExecuteChanged();
    }

    private async Task SaveOfflineCacheRegionsAsync(bool allowEmpty = false)
    {
        var regions = OfflineCacheRegions
            .Select(item => item.ToSettings())
            .ToList();
        if (regions.Count == 0 && !allowEmpty)
        {
            _logger.LogWarning("Refusing to persist an empty map cache region list without an explicit clear operation.");
            return;
        }

        await _sqliteStore.SaveMapCacheRegionsAsync(regions, CancellationToken.None);
    }

    private bool CanSaveOfflineCacheRegionFromSelection()
    {
        return Map.HasOfflineCacheSelection;
    }

    private void SaveOfflineCacheRegionFromSelection()
    {
        SaveOfflineCacheRegionFromSelectionCore(OfflineCacheRegionName);
    }

    public void SaveOfflineCacheRegionFromCurrentSelection(string? preferredName, OfflineCacheBuildOptions? options = null)
    {
        SaveOfflineCacheRegionFromSelectionCore(preferredName, options);
    }

    private void SaveOfflineCacheRegionFromSelectionCore(string? preferredName, OfflineCacheBuildOptions? options = null)
    {
        if (!Map.TryGetOfflineCacheSelectionBounds(out var bounds))
            return;

        var name = preferredName?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(name))
        {
            name = SelectedOfflineCacheRegion?.Name;
        }
        if (string.IsNullOrWhiteSpace(name))
        {
            name = $"Area {OfflineCacheRegions.Count + 1}";
        }

        MapCacheRegionViewModel region;
        if (SelectedOfflineCacheRegion is not null &&
            string.Equals(SelectedOfflineCacheRegion.Name, name, StringComparison.OrdinalIgnoreCase))
        {
            region = SelectedOfflineCacheRegion;
            region.UpdateBounds(bounds);
            region.Name = name;
            if (options is not null)
            {
                region.ApplyBuildOptions(options);
            }
        }
        else
        {
            region = new MapCacheRegionViewModel
            {
                Name = name,
            };
            region.UpdateBounds(bounds);
            if (options is not null)
            {
                region.ApplyBuildOptions(options);
            }
            TrackOfflineCacheRegion(region);
            OfflineCacheRegions.Add(region);
        }

        SelectedOfflineCacheRegion = region;
        OfflineCacheRegionName = region.Name;
        Map.SetOfflineCacheSelectionBounds(bounds, region.Name);

        _ = PersistOfflineCacheRegionsSafeAsync();
    }

    public Task RunOfflineCacheForCurrentSelectionAsync(OfflineCacheBuildOptions options)
    {
        return Map.RunOfflineCacheForSelectionAsync(options);
    }

    public async Task<MapCacheRegionViewModel> RegisterMapPackExportTaskAsync(
        MapPackExportPlan plan,
        CancellationToken cancellationToken = default)
    {
        if (plan is null)
            throw new ArgumentNullException(nameof(plan));

        var settings = CreateMapCacheRegionSettings(plan);
        var region = UpsertOfflineCacheRegion(settings);
        region.MarkExportStarted(plan.OutputDirectory);
        SelectedOfflineCacheRegion = region;
        OfflineCacheRegionName = region.Name;
        await SaveOfflineCacheRegionsAsync();
        NotifyOfflineCacheBuildAvailabilityChanged();
        return region;
    }

    public async Task MarkMapPackExportTaskCanceledAsync(MapCacheRegionViewModel? region)
    {
        if (region is null)
            return;

        region.MarkExportCanceled();
        await SaveOfflineCacheRegionsAsync();
        NotifyOfflineCacheBuildAvailabilityChanged();
    }

    private MapCacheRegionViewModel UpsertOfflineCacheRegion(MapCacheRegionSettings settings)
    {
        var region = FindMatchingOfflineCacheRegion(settings);
        if (region is not null)
        {
            region.ApplySettings(settings);
            return region;
        }

        var newSettings = settings with
        {
            Id = string.IsNullOrWhiteSpace(settings.Id) ? Guid.NewGuid().ToString("N") : settings.Id.Trim(),
        };
        region = MapCacheRegionViewModel.FromSettings(newSettings);
        TrackOfflineCacheRegion(region);
        OfflineCacheRegions.Add(region);
        return region;
    }

    private MapCacheRegionViewModel? FindMatchingOfflineCacheRegion(MapCacheRegionSettings settings)
    {
        return OfflineCacheRegions.FirstOrDefault(region =>
            string.Equals(region.Name, settings.Name, StringComparison.OrdinalIgnoreCase) &&
            AreSameBounds(region, settings));
    }

    private static bool AreSameBounds(MapCacheRegionViewModel region, MapCacheRegionSettings settings)
    {
        const double epsilon = 0.000001;
        return Math.Abs(region.West - settings.West) < epsilon &&
               Math.Abs(region.South - settings.South) < epsilon &&
               Math.Abs(region.East - settings.East) < epsilon &&
               Math.Abs(region.North - settings.North) < epsilon;
    }

    public bool FocusSelectedOfflineCacheRegionOnMap()
    {
        return TryApplySelectedOfflineCacheRegion(focusMap: true);
    }

    private bool CanApplySelectedOfflineCacheRegion()
    {
        return SelectedOfflineCacheRegion is not null && !Map.IsOfflineCacheRunning;
    }

    private void ApplySelectedOfflineCacheRegion()
    {
        TryApplySelectedOfflineCacheRegion(focusMap: false);
    }

    private bool CanBuildSelectedOfflineCacheRegion()
    {
        return CanBuildRegion(SelectedOfflineCacheRegion);
    }

    private async Task BuildSelectedOfflineCacheRegionAsync()
    {
        if (SelectedOfflineCacheRegion is null)
            return;

        // Preflight: always re-check local cache coverage before starting a new run.
        await RefreshOfflineCacheRegionHealthAsync(SelectedOfflineCacheRegion, CancellationToken.None);
        NotifyOfflineCacheBuildAvailabilityChanged();
        if (!CanBuildRegion(SelectedOfflineCacheRegion))
            return;

        ApplySelectedOfflineCacheRegion();
        await Map.RunOfflineCacheForSelectionAsync(SelectedOfflineCacheRegion.ToBuildOptions());
        await RefreshOfflineCacheRegionHealthAsync(SelectedOfflineCacheRegion, CancellationToken.None);
        NotifyOfflineCacheBuildAvailabilityChanged();
    }

    public async Task ContinueSelectedOfflineCacheRegionAsync()
    {
        if (SelectedOfflineCacheRegion is null || Map.IsOfflineCacheRunning || IsOfflineCacheHealthRefreshing)
            return;

        await BuildSelectedOfflineCacheRegionAsync();
    }

    public async Task<OfflineCacheRegionExportResult> ExportSelectedOfflineCacheRegionAsync(
        string destinationRoot,
        CancellationToken cancellationToken = default)
    {
        var selectedRegion = SelectedOfflineCacheRegion;
        if (selectedRegion is null)
        {
            return OfflineCacheRegionExportResult.Fail("No cache region selected.");
        }

        var targetRoot = destinationRoot?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(targetRoot))
        {
            return OfflineCacheRegionExportResult.Fail("Destination folder is empty.");
        }

        if (Map.IsOfflineCacheRunning)
        {
            return OfflineCacheRegionExportResult.Fail("Offline cache is running.");
        }

        if (IsOfflineCacheExporting)
        {
            return OfflineCacheRegionExportResult.Fail("Export is already running.");
        }

        var loc = LocalizationService.Instance;
        IsOfflineCacheExporting = true;
        OfflineCacheExportStatusText = loc.GetString("Ui.MapPack.Status.PreparingTiles");
        selectedRegion.MarkExportStarted(targetRoot);
        await SaveOfflineCacheRegionsAsync();
        var exportProgress = CreateRegionExportProgress(
            new Progress<OfflineCacheExportProgress>(progress =>
            {
                OfflineCacheExportStatusText = BuildOfflineCacheProgressStatus(loc, progress);
            }),
            selectedRegion);
        try
        {
            await PrepareOfflineCacheRegionTilesForExportAsync(selectedRegion, cancellationToken);
            var region = selectedRegion.ToSettings();
            region = await EnsurePlaceSearchPbfSourceAsync(
                region,
                status => OfflineCacheExportStatusText = status,
                cancellationToken);
            selectedRegion.ApplySettings(region);
            await SaveOfflineCacheRegionsAsync();

            OfflineCacheExportStatusText = loc.GetString("Status.OfflineCache.ExportInProgress");
            var result = await Task.Run(
                () => ExportOfflineCacheRegion(region, GetOfflineCacheRoot(), targetRoot, cancellationToken, exportProgress),
                cancellationToken);

            if (result.Success)
            {
                if (region.TmapPlan?.Tmap is not null) Map.ReloadTmapPackages();
                OfflineCacheExportStatusText = BuildOfflineCacheExportStatus(loc, result);
                selectedRegion.ApplyExportResult(
                    true,
                    result.ExpectedTiles,
                    result.SourceTiles,
                    result.CopiedTiles,
                    result.SkippedTiles,
                    result.UnreadableEntries,
                    result.ErrorMessage);
                await SaveOfflineCacheRegionsAsync();
                _logger.LogInformation(
                    "Offline cache region '{RegionName}' exported to '{TargetRoot}'. copied={Copied}, source={Source}, expected={Expected}, missing={Missing}, skipped={Skipped}, unreadable={Unreadable}",
                    region.Name,
                    result.TargetMapRoot,
                    result.CopiedTiles,
                    result.SourceTiles,
                    result.ExpectedTiles,
                    result.MissingSourceTiles,
                    result.SkippedTiles,
                    result.UnreadableEntries);
            }
            else
            {
                OfflineCacheExportStatusText = loc.Format(
                    "Status.OfflineCache.ExportFailed",
                    result.ErrorMessage ?? "unknown");
                selectedRegion.ApplyExportResult(false, 0, 0, 0, 0, 0, result.ErrorMessage);
                await SaveOfflineCacheRegionsAsync();
            }

            return result;
        }
        catch (OperationCanceledException)
        {
            selectedRegion.MarkExportCanceled();
            await SaveOfflineCacheRegionsAsync();
            OfflineCacheExportStatusText = loc.GetString("Status.OfflineCache.ExportCanceled");
            return OfflineCacheRegionExportResult.Fail("Canceled");
        }
        catch (Exception ex)
        {
            selectedRegion.ApplyExportResult(false, 0, 0, 0, 0, 0, ex.Message);
            await SaveOfflineCacheRegionsAsync();
            _logger.LogWarning(ex, "Failed to export offline cache region '{RegionName}'", selectedRegion.Name);
            OfflineCacheExportStatusText = loc.Format("Status.OfflineCache.ExportFailed", ex.Message);
            return OfflineCacheRegionExportResult.Fail(ex.Message);
        }
        finally
        {
            IsOfflineCacheExporting = false;
            NotifyOfflineCacheBuildAvailabilityChanged();
        }
    }

    private async Task PrepareOfflineCacheRegionTilesForExportAsync(
        MapCacheRegionViewModel region,
        CancellationToken cancellationToken)
    {
        var options = region.ToBuildOptions();
        var isTmap = region.ToSettings().TmapPlan?.Tmap is not null;
        if (!isTmap && options.EnablePoiSeparation && options.IncludeSatellite)
            throw new InvalidOperationException("Local PBF rendering cannot produce satellite imagery. Deselect Satellite.");
        if (isTmap)
            options = options with { IncludeOsm = false, IncludeTerrain = false, IncludeSatellite = false };
        else if (options.EnablePoiSeparation)
            options = options with { IncludeOsm = false, IncludeTerrain = false, IncludeSatellite = false };
        var hasRasterLayers = options.IncludeOsm ||
                              options.IncludeTerrain ||
                              options.IncludeSatellite ||
                              options.IncludeContours;
        if (!hasRasterLayers)
            return;

        SelectedOfflineCacheRegion = region;
        TryApplySelectedOfflineCacheRegion(focusMap: false);
        await Map.RunOfflineCacheForSelectionAsync(options with
        {
            EnablePoiSeparation = false,
        }, cancellationToken);
        if (!region.EnablePoiSeparation)
            await RefreshOfflineCacheRegionHealthAsync(region, cancellationToken);
    }

    public async Task<OfflineCacheRegionExportResult> ResumeSelectedOfflineCacheRegionExportAsync(
        CancellationToken cancellationToken = default)
    {
        if (SelectedOfflineCacheRegion is null)
        {
            return OfflineCacheRegionExportResult.Fail("No cache region selected.");
        }

        var destinationRoot = SelectedOfflineCacheRegion.ExportOutputDirectory;
        if (string.IsNullOrWhiteSpace(destinationRoot))
        {
            return OfflineCacheRegionExportResult.Fail("No export destination saved.");
        }

        return await ExportSelectedOfflineCacheRegionAsync(destinationRoot, cancellationToken);
    }

    public async Task<OfflineCacheRegionExportResult> ExportMapPackAsync(
        MapPackExportPlan plan,
        CancellationToken cancellationToken = default,
        IProgress<OfflineCacheExportProgress>? progress = null,
        MapCacheRegionViewModel? exportTaskRegion = null)
    {
        if (plan is null)
            throw new ArgumentNullException(nameof(plan));

        var targetRoot = plan.OutputDirectory?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(targetRoot))
        {
            return OfflineCacheRegionExportResult.Fail("Destination folder is empty.");
        }

        if (Map.IsOfflineCacheRunning)
        {
            return OfflineCacheRegionExportResult.Fail("Offline cache is running.");
        }

        if (IsOfflineCacheExporting)
        {
            return OfflineCacheRegionExportResult.Fail("Export is already running.");
        }

        var region = CreateMapCacheRegionSettings(plan);
        exportTaskRegion ??= await RegisterMapPackExportTaskAsync(plan, cancellationToken);
        exportTaskRegion.ApplySettings(region);
        exportTaskRegion.MarkExportStarted(targetRoot);
        await SaveOfflineCacheRegionsAsync();

        var loc = LocalizationService.Instance;
        IsOfflineCacheExporting = true;
        OfflineCacheExportStatusText = loc.GetString("Status.OfflineCache.ExportInProgress");
        var exportProgress = CreateRegionExportProgress(progress, exportTaskRegion);
        exportProgress?.Report(OfflineCacheExportProgress.Preparing());
        try
        {
            region = await EnsurePlaceSearchPbfSourceAsync(
                region,
                status => OfflineCacheExportStatusText = status,
                cancellationToken);
            exportTaskRegion.ApplySettings(region);
            await SaveOfflineCacheRegionsAsync();

            var result = await Task.Run(
                () => plan.Tmap is not null
                    ? ExportTmapPack(plan with { Poi = plan.Poi with { PbfPath = region.PoiPbfPath } }, region, GetOfflineCacheRoot(), cancellationToken, exportProgress)
                    : ExportOfflineCacheRegion(region, GetOfflineCacheRoot(), targetRoot, cancellationToken, exportProgress),
                cancellationToken);

            if (result.Success && plan.Tmap is not null) Map.ReloadTmapPackages();
            OfflineCacheExportStatusText = result.Success
                ? BuildOfflineCacheExportStatus(loc, result)
                : loc.Format("Status.OfflineCache.ExportFailed", result.ErrorMessage ?? "unknown");
            exportTaskRegion.ApplyExportResult(
                result.Success,
                result.ExpectedTiles,
                result.SourceTiles,
                result.CopiedTiles,
                result.SkippedTiles,
                result.UnreadableEntries,
                result.ErrorMessage);
            await SaveOfflineCacheRegionsAsync();
            exportProgress?.Report(result.Success
                ? OfflineCacheExportProgress.Done()
                : OfflineCacheExportProgress.Failed());
            return result;
        }
        catch (OperationCanceledException)
        {
            exportTaskRegion.MarkExportCanceled();
            await SaveOfflineCacheRegionsAsync();
            exportProgress?.Report(OfflineCacheExportProgress.Failed());
            OfflineCacheExportStatusText = loc.GetString("Status.OfflineCache.ExportCanceled");
            return OfflineCacheRegionExportResult.Fail("Canceled");
        }
        catch (Exception ex)
        {
            exportTaskRegion.ApplyExportResult(false, 0, 0, 0, 0, 0, ex.Message);
            await SaveOfflineCacheRegionsAsync();
            exportProgress?.Report(OfflineCacheExportProgress.Failed());
            _logger.LogWarning(ex, "Failed to export map pack '{Name}'", plan.Name);
            OfflineCacheExportStatusText = loc.Format("Status.OfflineCache.ExportFailed", ex.Message);
            return OfflineCacheRegionExportResult.Fail(ex.Message);
        }
        finally
        {
            IsOfflineCacheExporting = false;
        }
    }

    private static string BuildOfflineCacheExportStatus(
        LocalizationService loc,
        OfflineCacheRegionExportResult result)
    {
        var statusText = loc.Format(
            "Status.OfflineCache.ExportDone",
            result.CopiedTiles,
            result.SourceTiles,
            result.SkippedTiles);
        if (result.PoiEnabled)
        {
            statusText = result.PoiSuccess
                ? $"{statusText} {loc.Format("Status.OfflineCache.PoiExportDone", result.PoiCount, result.PoiTileFiles)}"
                : $"{statusText} {loc.Format("Status.OfflineCache.PoiExportFailed", result.PoiErrorMessage ?? "unknown")}";
        }
        if (result.PlaceSearchEnabled)
        {
            statusText = result.PlaceSearchSuccess
                ? $"{statusText} {loc.Format("Status.OfflineCache.PlaceSearchExportDone", result.PlaceSearchCount, result.PlaceSearchNameRows)}"
                : $"{statusText} {loc.Format("Status.OfflineCache.PlaceSearchExportFailed", result.PlaceSearchErrorMessage ?? "unknown")}";
        }
        if (result.UnreadableEntries > 0)
        {
            statusText = $"{statusText} {loc.Format("Status.OfflineCache.ExportUnreadableEntries", result.UnreadableEntries)}";
        }

        if (result.MissingSourceTiles > 0)
        {
            statusText = $"{statusText} {loc.Format("Status.OfflineCache.ExportSourceIncomplete", result.MissingSourceTiles, result.ExpectedTiles)}";
        }

        return statusText;
    }

    private static string BuildOfflineCacheProgressStatus(
        LocalizationService loc,
        OfflineCacheExportProgress progress)
    {
        return progress.Kind switch
        {
            OfflineCacheExportProgressKind.Layer => loc.Format(
                "Ui.MapPack.Status.ExportLayerProgress",
                loc.GetString(progress.LayerResourceKey),
                progress.Zoom,
                progress.Completed,
                progress.Total,
                progress.CopiedTiles,
                progress.SkippedTiles),
            OfflineCacheExportProgressKind.Poi => loc.Format(
                "Ui.MapPack.Status.ExportPoiProgress",
                progress.ProcessedElements,
                progress.ExtractedPoiCount),
            OfflineCacheExportProgressKind.PlaceSearch => loc.Format(
                "Ui.MapPack.Status.ExportPlaceSearchProgress",
                progress.ProcessedElements,
                progress.ExtractedPoiCount),
            OfflineCacheExportProgressKind.Finalizing => loc.GetString("Ui.MapPack.Status.ExportFinalizing"),
            OfflineCacheExportProgressKind.Completed => loc.GetString("Ui.MapPack.Status.ExportCompleted"),
            OfflineCacheExportProgressKind.Failed => loc.GetString("Ui.MapPack.Status.ExportFailedShort"),
            _ => loc.GetString("Status.OfflineCache.ExportInProgress"),
        };
    }

    private bool TryApplySelectedOfflineCacheRegion(bool focusMap)
    {
        if (SelectedOfflineCacheRegion is null)
            return false;

        var bounds = (
            SelectedOfflineCacheRegion.West,
            SelectedOfflineCacheRegion.South,
            SelectedOfflineCacheRegion.East,
            SelectedOfflineCacheRegion.North);
        if (string.IsNullOrWhiteSpace(SelectedOfflineCacheRegion.BoundaryGeoJson) ||
            !Map.SetOfflineCacheSelectionGeoJson(SelectedOfflineCacheRegion.BoundaryGeoJson, SelectedOfflineCacheRegion.Name, focusMap))
        {
            Map.SetOfflineCacheSelectionBounds(bounds, SelectedOfflineCacheRegion.Name);
            if (focusMap)
            {
                Map.IsOfflineCacheSelectionMode = false;
                Map.FocusOnBounds(bounds);
            }

            return true;
        }

        return true;
    }

    private static OfflineCacheRegionExportResult ExportOfflineCacheRegion(
        MapCacheRegionSettings region,
        string cacheRoot,
        string destinationRoot,
        CancellationToken cancellationToken,
        IProgress<OfflineCacheExportProgress>? progress = null)
    {
        try
        {
            if (region.TmapPlan is { Tmap: not null } tmapPlan)
                return ExportTmapPack(tmapPlan with { OutputDirectory = destinationRoot, Poi = tmapPlan.Poi with { PbfPath = region.PoiPbfPath } },
                    region, cacheRoot, cancellationToken, progress);
            if (region.EnablePoiSeparation || region.Annotations is not null)
                return ExportLocalMapPack(region, cacheRoot, destinationRoot, cancellationToken, progress);
            var mapsRoot = ResolveMapsExportRoot(destinationRoot);
            var bounds = (region.West, region.South, region.East, region.North);
            var buildOptions = new OfflineCacheBuildOptions
            {
                IncludeOsm = region.IncludeOsm,
                IncludeTerrain = region.IncludeTerrain,
                IncludeSatellite = region.IncludeSatellite,
                IncludeContours = region.IncludeContours,
                IncludeUltraFineContours = region.IncludeUltraFineContours,
                MinimumZoom = region.MinimumZoom,
                MaximumZoom = region.MaximumZoom,
                EnablePoiSeparation = region.EnablePoiSeparation,
                PoiPbfPath = region.PoiPbfPath,
                GenerateFullPoisJsonl = region.GenerateFullPoisJsonl,
                GenerateTileIndexedPoiFiles = region.GenerateTileIndexedPoiFiles,
                PoiIndexMinimumZoom = region.PoiIndexMinimumZoom,
                PoiIndexMaximumZoom = region.PoiIndexMaximumZoom,
                PoiEnabledZoomLevels = region.PoiEnabledZoomLevels,
                Annotations = region.Annotations,
                MaxPoiPerTile = region.MaxPoiPerTile,
                IncludePoiLabels = region.IncludePoiLabels,
                IncludeOriginalOsmTags = region.IncludeOriginalOsmTags,
                PoiOutputFormat = string.Equals(region.PoiOutputFormat, "compact", StringComparison.OrdinalIgnoreCase)
                    ? PoiOutputFormat.Compact
                    : PoiOutputFormat.Readable,
                SelectedPoiTypes = region.SelectedPoiTypes,
            }.Normalize();
            var tileSelector = OfflineTileSelector.FromRegion(region);
            var stats = new ExportCopyStats();
            stats.ProgressTotalTiles = CountExpectedExportTiles(buildOptions, bounds, tileSelector);
            progress?.Report(OfflineCacheExportProgress.Preparing());

            var osmMinZoom = Math.Max(buildOptions.MinimumZoom, OfflineCacheBuildOptions.DefaultMinimumZoom);
            var osmMaxZoom = Math.Min(buildOptions.MaximumZoom, OfflineCacheBuildOptions.DefaultMaximumZoom);
            if (buildOptions.IncludeOsm && osmMinZoom <= osmMaxZoom)
            {
                ExportBaseTiles(
                    sourceRoot: Path.Combine(cacheRoot, "tilecache"),
                    targetRoot: Path.Combine(mapsRoot, "base", "osm"),
                    sourceExtension: "png",
                    targetExtension: "png",
                    convertToPng: false,
                    minZoom: osmMinZoom,
                    maxZoom: osmMaxZoom,
                    bounds: bounds,
                    tileSelector: tileSelector,
                    stats: stats,
                    layerResourceKey: "Ui.MapPack.Layer.Osm",
                    progress: progress,
                    cancellationToken: cancellationToken);
            }

            var terrainMinZoom = Math.Max(buildOptions.MinimumZoom, OfflineCacheBuildOptions.DefaultMinimumZoom);
            var terrainMaxZoom = Math.Min(buildOptions.MaximumZoom, OfflineCacheBuildOptions.TerrainMaximumZoom);
            if (buildOptions.IncludeTerrain && terrainMinZoom <= terrainMaxZoom)
            {
                ExportBaseTiles(
                    sourceRoot: Path.Combine(cacheRoot, "terrain-cache"),
                    targetRoot: Path.Combine(mapsRoot, "base", "terrain"),
                    sourceExtension: "png",
                    targetExtension: "png",
                    convertToPng: false,
                    minZoom: terrainMinZoom,
                    maxZoom: terrainMaxZoom,
                    bounds: bounds,
                    tileSelector: tileSelector,
                    stats: stats,
                    layerResourceKey: "Ui.MapPack.Layer.Terrain",
                    progress: progress,
                    cancellationToken: cancellationToken);
            }

            var satelliteMinZoom = Math.Max(buildOptions.MinimumZoom, OfflineCacheBuildOptions.DefaultMinimumZoom);
            var satelliteMaxZoom = Math.Min(buildOptions.MaximumZoom, OfflineCacheBuildOptions.DefaultMaximumZoom);
            if (buildOptions.IncludeSatellite && satelliteMinZoom <= satelliteMaxZoom)
            {
                ExportBaseTiles(
                    sourceRoot: Path.Combine(cacheRoot, "satellite-cache"),
                    targetRoot: Path.Combine(mapsRoot, "base", "satellite"),
                    sourceExtension: "jpg",
                    targetExtension: "png",
                    convertToPng: true,
                    minZoom: satelliteMinZoom,
                    maxZoom: satelliteMaxZoom,
                    bounds: bounds,
                    tileSelector: tileSelector,
                    stats: stats,
                    layerResourceKey: "Ui.MapPack.Layer.Satellite",
                    progress: progress,
                    cancellationToken: cancellationToken);
            }

            var contourMinZoom = Math.Max(buildOptions.MinimumZoom, OfflineCacheBuildOptions.DefaultMinimumZoom);
            var contourMaxZoom = Math.Min(buildOptions.MaximumZoom, OfflineCacheBuildOptions.DefaultMaximumZoom);
            if (buildOptions.IncludeContours && contourMinZoom <= contourMaxZoom)
            {
                ExportTrailMateContours(
                    contourRoot: Path.Combine(cacheRoot, "contours", "tiles"),
                    targetRoot: Path.Combine(mapsRoot, "contour"),
                    minZoom: contourMinZoom,
                    maxZoom: contourMaxZoom,
                    bounds: bounds,
                    allowUltraFineContours: buildOptions.IncludeUltraFineContours,
                    tileSelector: tileSelector,
                    stats: stats,
                    layerResourceKey: "Ui.MapPack.Layer.Contours",
                    progress: progress,
                    cancellationToken: cancellationToken);
            }

            PoiExportResult? poiResult = null;
            if (buildOptions.HasPoiExport)
            {
                progress?.Report(OfflineCacheExportProgress.Poi(0, 0));
                var poiService = new MapPoiExportService();
                poiResult = poiService.ExportFromPbfAsync(
                        new PoiExportRequest
                        {
                            MapsRoot = mapsRoot,
                            PbfPath = buildOptions.PoiPbfPath,
                            Bounds = new GeoBounds(bounds.West, bounds.South, bounds.East, bounds.North),
                            BoundaryGeoJson = region.BoundaryGeoJson,
                            AreaName = region.Name,
                            AreaAdminLevel = region.AdminLevel,
                            SourceProvider = region.PoiSourceProvider,
                            SourceDownloadUrl = region.PoiSourceDownloadUrl,
                            SelectedPoiTypes = buildOptions.SelectedPoiTypes,
                            IndexOptions = buildOptions.ToPoiIndexOptions(),
                        },
                        progress: new Progress<OsmPoiExtractionProgress>(p =>
                        {
                            progress?.Report(OfflineCacheExportProgress.Poi(p.ProcessedElements, p.ExtractedPoiCount));
                        }),
                        cancellationToken)
                    .GetAwaiter()
                    .GetResult();
            }

            PlaceSearchPackExportResult? placeSearchResult = null;
            if (HasPlaceSearchSource(buildOptions))
            {
                progress?.Report(OfflineCacheExportProgress.PlaceSearch(0, 0));
                var placeService = new PlaceSearchPackExportService();
                placeSearchResult = placeService.ExportFromPbfAsync(
                        new PlaceSearchPackExportRequest
                        {
                            OutputRoot = ResolveMapPackOutputRoot(mapsRoot, destinationRoot),
                            PbfPath = buildOptions.PoiPbfPath,
                            Bounds = new GeoBounds(bounds.West, bounds.South, bounds.East, bounds.North),
                            BoundaryGeoJson = region.BoundaryGeoJson,
                            AreaName = region.Name,
                            AreaAdminLevel = region.AdminLevel,
                            SourceProvider = region.PoiSourceProvider,
                            SourceDownloadUrl = region.PoiSourceDownloadUrl,
                        },
                        progress: new Progress<PlaceExtractionProgress>(p =>
                        {
                            progress?.Report(OfflineCacheExportProgress.PlaceSearch(p.ProcessedElements, p.ExtractedPlaceCount));
                        }),
                        cancellationToken: cancellationToken)
                    .GetAwaiter()
                    .GetResult();
            }

            progress?.Report(OfflineCacheExportProgress.Finalizing());

            return OfflineCacheRegionExportResult.Ok(
                mapsRoot,
                stats.ExpectedTiles,
                stats.SourceTiles,
                stats.CopiedTiles,
                stats.SkippedTiles,
                stats.UnreadableEntries,
                poiResult,
                placeSearchResult);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return OfflineCacheRegionExportResult.Fail(ex.Message);
        }
    }

    private static OfflineCacheRegionExportResult ExportTmapPack(MapPackExportPlan plan, MapCacheRegionSettings region,
        string cacheRoot, CancellationToken token, IProgress<OfflineCacheExportProgress>? progress)
    {
        var localProgress = new Progress<TrailMateCenter.Maps.Rendering.LocalMapPackProgress>(p =>
            progress?.Report(new OfflineCacheExportProgress(OfflineCacheExportProgressKind.LocalRendering,
                string.Empty, p.Zoom, 0, 0, 0, 0, p.Completed, 0)));
        var result = new TrailMateCenter.Maps.Tmap.TmapPackExporter().ExportAsync(plan, localProgress,
            (maps, ct) =>
            {
                var stats = new ExportCopyStats();
                ExportTrailMateContours(Path.Combine(cacheRoot, "contours", "tiles"), Path.Combine(maps, "contour"),
                    plan.BaseLayers.MinimumZoom, plan.BaseLayers.MaximumZoom,
                    (plan.Area.Bounds.West, plan.Area.Bounds.South, plan.Area.Bounds.East, plan.Area.Bounds.North),
                    plan.BaseLayers.IncludeUltraFineContours, OfflineTileSelector.FromRegion(region), stats,
                    "Ui.MapPack.Layer.Contours", progress, ct);
                if (stats.SourceTiles < stats.ExpectedTiles || stats.UnreadableEntries > 0 || stats.SkippedTiles > 0)
                    throw new InvalidDataException("Contour cache is incomplete.");
                return Task.CompletedTask;
            }, token).GetAwaiter().GetResult();
        return OfflineCacheRegionExportResult.Ok(TrailMateCenter.Maps.Tmap.TmapLayout.Root(plan.OutputDirectory), result.TileCount, result.TileCount, result.TileCount, 0, 0,
            new PoiExportResult { Success = true, PoiRoot = result.FilePath, SourcePoiCount = result.PoiCount },
            new PlaceSearchPackExportResult { Success = true, PlaceRoot = result.FilePath, PlaceCount = result.PoiCount, NameRowsWritten = result.NameCount }) with
        {
            GeometryReportPath = result.GeometryReportPath
        };
    }

    private static OfflineCacheRegionExportResult ExportLocalMapPack(
        MapCacheRegionSettings region, string cacheRoot, string destinationRoot,
        CancellationToken cancellationToken, IProgress<OfflineCacheExportProgress>? progress)
    {
        var bounds = (region.West, region.South, region.East, region.North);
        var plan = new MapPackExportPlan
        {
            Name = region.Name,
            StrictGeometry = region.StrictGeometry,
            OutputDirectory = destinationRoot,
            Annotations = region.Annotations,
            Area = new MapPackAreaSelection
            {
                Name = region.Name,
                AdminLevel = region.AdminLevel,
                Bounds = new GeoBounds(region.West, region.South, region.East, region.North),
                BoundaryGeoJson = region.BoundaryGeoJson,
            },
            BaseLayers = new MapPackBaseLayerSelection
            {
                IncludeOsm = region.IncludeOsm,
                IncludeTerrain = region.IncludeTerrain,
                IncludeSatellite = region.IncludeSatellite,
                IncludeContours = region.IncludeContours,
                IncludeUltraFineContours = region.IncludeUltraFineContours,
                MinimumZoom = region.MinimumZoom,
                MaximumZoom = region.MaximumZoom,
            },
            Poi = new MapPackPoiSelection
            {
                EnablePoiSeparation = true,
                PbfPath = region.PoiPbfPath,
                SourceProvider = region.PoiSourceProvider,
                SourceDownloadUrl = region.PoiSourceDownloadUrl,
                GenerateFullPoisJsonl = region.GenerateFullPoisJsonl,
                GenerateTileIndex = region.GenerateTileIndexedPoiFiles,
                SelectedPoiTypes = region.SelectedPoiTypes,
                IndexOptions = new PoiIndexOptions
                {
                    MinZoom = region.PoiIndexMinimumZoom,
                    MaxZoom = region.PoiIndexMaximumZoom,
                    EnabledZoomLevels = region.PoiEnabledZoomLevels,
                    MaxPoiPerTile = region.MaxPoiPerTile,
                    IncludeLabels = region.IncludePoiLabels,
                    IncludeOriginalTags = region.IncludeOriginalOsmTags,
                    OutputFormat = region.PoiOutputFormat == "compact" ? PoiOutputFormat.Compact : PoiOutputFormat.Readable,
                },
            },
        };
        var contourStats = new ExportCopyStats();
        var localProgress = new Progress<TrailMateCenter.Maps.Rendering.LocalMapPackProgress>(p =>
            progress?.Report(p.Stage == "tiles"
                ? OfflineCacheExportProgress.Layer(p.Layer == "terrain" ? "Ui.MapPack.Layer.Terrain" : "Ui.MapPack.Layer.Osm",
                    p.Zoom, p.Completed, p.Total, p.Completed, 0)
                : new OfflineCacheExportProgress(OfflineCacheExportProgressKind.LocalRendering,
                    string.Empty, 0, 0, 0, 0, 0, p.Completed, 0)));
        var result = new TrailMateCenter.Maps.Rendering.LocalMapPackExporter().ExportAsync(plan, localProgress,
            (stagedMaps, token) =>
            {
                ExportTrailMateContours(Path.Combine(cacheRoot, "contours", "tiles"), Path.Combine(stagedMaps, "contour"),
                    region.MinimumZoom, region.MaximumZoom, bounds, region.IncludeUltraFineContours,
                    OfflineTileSelector.FromRegion(region), contourStats, "Ui.MapPack.Layer.Contours", progress, token);
                if (contourStats.SourceTiles < contourStats.ExpectedTiles || contourStats.UnreadableEntries > 0 || contourStats.SkippedTiles > 0)
                    throw new InvalidDataException("Contour cache is incomplete. Finish generating contours or deselect Contours before exporting.");
                return Task.CompletedTask;
            }, cancellationToken).GetAwaiter().GetResult();
        var count = result.TileCount + contourStats.CopiedTiles;
        progress?.Report(OfflineCacheExportProgress.PlaceSearch(0, 0));
        var placeSearchResult = new PlaceSearchPackExportService().ExportFromPbfAsync(
            new PlaceSearchPackExportRequest
            {
                OutputRoot = ResolveMapPackOutputRoot(result.MapsRoot, destinationRoot),
                PbfPath = region.PoiPbfPath,
                Bounds = plan.Area.Bounds,
                BoundaryGeoJson = region.BoundaryGeoJson,
                AreaName = region.Name,
                AreaAdminLevel = region.AdminLevel,
                SourceProvider = region.PoiSourceProvider,
                SourceDownloadUrl = region.PoiSourceDownloadUrl,
            },
            progress: new Progress<PlaceExtractionProgress>(p =>
                progress?.Report(OfflineCacheExportProgress.PlaceSearch(p.ProcessedElements, p.ExtractedPlaceCount))),
            cancellationToken: cancellationToken).GetAwaiter().GetResult();
        return OfflineCacheRegionExportResult.Ok(result.MapsRoot, count, count, count, 0, 0, result.Poi, placeSearchResult);
    }

    private static string ResolveMapsExportRoot(string destinationRoot)
    {
        var normalizedRoot = destinationRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.IsNullOrWhiteSpace(normalizedRoot))
        {
            normalizedRoot = destinationRoot;
        }
        if (string.IsNullOrWhiteSpace(normalizedRoot))
        {
            throw new InvalidOperationException("Destination folder is empty.");
        }

        if (string.Equals(Path.GetFileName(normalizedRoot), "maps", StringComparison.OrdinalIgnoreCase))
        {
            Directory.CreateDirectory(normalizedRoot);
            return normalizedRoot;
        }

        var mapsRoot = Path.Combine(normalizedRoot, "maps");
        Directory.CreateDirectory(mapsRoot);
        return mapsRoot;
    }

    private static string ResolveMapPackOutputRoot(string mapsRoot, string destinationRoot)
    {
        var parent = Path.GetDirectoryName(mapsRoot);
        return string.IsNullOrWhiteSpace(parent) ? destinationRoot : parent;
    }

    private static bool HasPlaceSearchSource(OfflineCacheBuildOptions buildOptions)
    {
        return !string.IsNullOrWhiteSpace(buildOptions.PoiPbfPath);
    }

    private static async Task<MapCacheRegionSettings> EnsurePlaceSearchPbfSourceAsync(
        MapCacheRegionSettings region,
        Action<string>? setStatus,
        CancellationToken cancellationToken)
    {
        var localPbfPath = region.PoiPbfPath?.Trim() ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(localPbfPath) && File.Exists(localPbfPath))
        {
            return region with { PoiPbfPath = localPbfPath };
        }

        var sourceUrl = region.PoiSourceDownloadUrl?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(sourceUrl))
        {
            return region with { PoiPbfPath = localPbfPath };
        }

        var loc = LocalizationService.Instance;
        var sourceName = string.IsNullOrWhiteSpace(region.Name) ? BuildPlaceSearchSourceName(sourceUrl) : region.Name.Trim();
        var source = new GeofabrikRegionRecord
        {
            Id = BuildPlaceSearchSourceId(sourceUrl, sourceName),
            Name = sourceName,
            DisplayName = sourceName,
            PbfUrl = sourceUrl,
            Bounds = new GeoBounds(region.West, region.South, region.East, region.North),
            BoundaryGeoJson = region.BoundaryGeoJson ?? string.Empty,
        };

        setStatus?.Invoke(loc.Format("Ui.MapPack.Status.DownloadingRegion", source.DisplayName));
        var downloadService = new GeofabrikPbfDownloadService();
        var entry = await downloadService
            .DownloadAsync(
                source,
                forceRefresh: false,
                progress: new Progress<GeofabrikDownloadProgress>(progress =>
                {
                    var text = progress.Percent.HasValue
                        ? loc.Format(
                            "Ui.MapPack.Status.DownloadingPbfPercent",
                            progress.Percent.Value,
                            ExportEstimator.FormatBytes(progress.BytesReceived),
                            ExportEstimator.FormatBytes(progress.TotalBytes ?? 0))
                        : loc.Format("Ui.MapPack.Status.DownloadingPbfBytes", ExportEstimator.FormatBytes(progress.BytesReceived));
                    setStatus?.Invoke(text);
                }),
                cancellationToken);

        setStatus?.Invoke(loc.Format(
            "Ui.MapPack.Status.PbfReady",
            Path.GetFileName(entry.LocalPath),
            ExportEstimator.FormatBytes(entry.SizeBytes)));

        return region with
        {
            PoiPbfPath = entry.LocalPath,
            PoiSourceProvider = string.IsNullOrWhiteSpace(region.PoiSourceProvider)
                ? "geofabrik"
                : region.PoiSourceProvider.Trim(),
            PoiSourceDownloadUrl = entry.Url,
        };
    }

    private static string BuildPlaceSearchSourceName(string sourceUrl)
    {
        try
        {
            var fileName = Path.GetFileName(new Uri(sourceUrl).LocalPath);
            if (!string.IsNullOrWhiteSpace(fileName))
                return fileName;
        }
        catch
        {
        }

        return "OSM PBF";
    }

    private static string BuildPlaceSearchSourceId(string sourceUrl, string fallback)
    {
        try
        {
            var uri = new Uri(sourceUrl);
            var id = uri.AbsolutePath.Trim('/').Replace('/', '-');
            if (!string.IsNullOrWhiteSpace(id))
                return id;
        }
        catch
        {
        }

        return string.IsNullOrWhiteSpace(fallback) ? "osm-pbf" : fallback.Trim();
    }

    private static long CountExpectedExportTiles(
        OfflineCacheBuildOptions buildOptions,
        (double West, double South, double East, double North) bounds,
        OfflineTileSelector tileSelector)
    {
        var total = 0L;

        static long CountBaseTiles(
            int minZoom,
            int maxZoom,
            (double West, double South, double East, double North) bounds,
            OfflineTileSelector tileSelector)
        {
            var total = 0L;
            for (var zoom = minZoom; zoom <= maxZoom; zoom++)
            {
                var range = GetOfflineRange(bounds, zoom);
                if (!range.IsEmpty)
                    total += tileSelector.CountTiles(range, zoom);
            }

            return total;
        }

        var osmMinZoom = Math.Max(buildOptions.MinimumZoom, OfflineCacheBuildOptions.DefaultMinimumZoom);
        var osmMaxZoom = Math.Min(buildOptions.MaximumZoom, OfflineCacheBuildOptions.DefaultMaximumZoom);
        if (buildOptions.IncludeOsm && osmMinZoom <= osmMaxZoom)
            total += CountBaseTiles(osmMinZoom, osmMaxZoom, bounds, tileSelector);

        var terrainMinZoom = Math.Max(buildOptions.MinimumZoom, OfflineCacheBuildOptions.DefaultMinimumZoom);
        var terrainMaxZoom = Math.Min(buildOptions.MaximumZoom, OfflineCacheBuildOptions.TerrainMaximumZoom);
        if (buildOptions.IncludeTerrain && terrainMinZoom <= terrainMaxZoom)
            total += CountBaseTiles(terrainMinZoom, terrainMaxZoom, bounds, tileSelector);

        var satelliteMinZoom = Math.Max(buildOptions.MinimumZoom, OfflineCacheBuildOptions.DefaultMinimumZoom);
        var satelliteMaxZoom = Math.Min(buildOptions.MaximumZoom, OfflineCacheBuildOptions.DefaultMaximumZoom);
        if (buildOptions.IncludeSatellite && satelliteMinZoom <= satelliteMaxZoom)
            total += CountBaseTiles(satelliteMinZoom, satelliteMaxZoom, bounds, tileSelector);

        var contourMinZoom = Math.Max(buildOptions.MinimumZoom, OfflineCacheBuildOptions.DefaultMinimumZoom);
        var contourMaxZoom = Math.Min(buildOptions.MaximumZoom, OfflineCacheBuildOptions.DefaultMaximumZoom);
        if (buildOptions.IncludeContours && contourMinZoom <= contourMaxZoom)
        {
            for (var zoom = contourMinZoom; zoom <= contourMaxZoom; zoom++)
            {
                var profiles = GetContourProfilesForZoom(zoom, buildOptions.IncludeUltraFineContours);
                if (profiles.Count == 0)
                    continue;

                var range = GetOfflineRange(bounds, zoom);
                if (!range.IsEmpty)
                    total += tileSelector.CountTiles(range, zoom) * profiles.Count;
            }
        }

        return total;
    }

    private static void ExportBaseTiles(
        string sourceRoot,
        string targetRoot,
        string sourceExtension,
        string targetExtension,
        bool convertToPng,
        int minZoom,
        int maxZoom,
        (double West, double South, double East, double North) bounds,
        OfflineTileSelector tileSelector,
        ExportCopyStats stats,
        string layerResourceKey,
        IProgress<OfflineCacheExportProgress>? progress,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(targetRoot);

        for (var zoom = minZoom; zoom <= maxZoom; zoom++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var range = GetOfflineRange(bounds, zoom);
            if (range.IsEmpty)
                continue;

            var expectedTiles = tileSelector.CountTiles(range, zoom);
            if (expectedTiles <= 0)
                continue;

            stats.ExpectedTiles += expectedTiles;
            CopyTilesInRange(
                sourceRoot,
                targetRoot,
                sourceExtension,
                targetExtension,
                convertToPng,
                zoom,
                range,
                expectedTiles,
                tileSelector,
                stats,
                layerResourceKey,
                progress,
                cancellationToken);
        }
    }

    private static MapCacheRegionSettings CreateMapCacheRegionSettings(MapPackExportPlan plan)
    {
        var bounds = plan.Area.Bounds.Normalize();
        return new MapCacheRegionSettings
        {
            TmapPlan = plan.Tmap is null ? null : plan,
            StrictGeometry = plan.StrictGeometry,
            Id = Guid.NewGuid().ToString("N"),
            Name = string.IsNullOrWhiteSpace(plan.Area.Name) ? plan.Name : plan.Area.Name,
            West = bounds.West,
            South = bounds.South,
            East = bounds.East,
            North = bounds.North,
            AdminLevel = plan.Area.AdminLevel,
            BoundaryGeoJson = plan.Area.BoundaryGeoJson,
            IncludeOsm = plan.BaseLayers.IncludeOsm,
            IncludeTerrain = plan.BaseLayers.IncludeTerrain,
            IncludeSatellite = plan.BaseLayers.IncludeSatellite,
            IncludeContours = plan.BaseLayers.IncludeContours,
            IncludeUltraFineContours = plan.BaseLayers.IncludeContours && plan.BaseLayers.IncludeUltraFineContours,
            MinimumZoom = plan.BaseLayers.MinimumZoom,
            MaximumZoom = plan.BaseLayers.MaximumZoom,
            EnablePoiSeparation = plan.Poi.EnablePoiSeparation,
            PoiPbfPath = plan.Poi.PbfPath,
            PoiSourceProvider = plan.Poi.SourceProvider,
            PoiSourceDownloadUrl = plan.Poi.SourceDownloadUrl,
            GenerateFullPoisJsonl = plan.Poi.GenerateFullPoisJsonl,
            GenerateTileIndexedPoiFiles = plan.Poi.GenerateTileIndex,
            PoiIndexMinimumZoom = plan.Poi.IndexOptions.MinZoom,
            PoiIndexMaximumZoom = plan.Poi.IndexOptions.MaxZoom,
            PoiEnabledZoomLevels = plan.Poi.IndexOptions.Normalize().EnabledZoomLevels,
            Annotations = plan.Annotations,
            MaxPoiPerTile = plan.Poi.IndexOptions.MaxPoiPerTile,
            IncludePoiLabels = plan.Poi.IndexOptions.IncludeLabels,
            IncludeOriginalOsmTags = plan.Poi.IndexOptions.IncludeOriginalTags,
            PoiOutputFormat = plan.Poi.IndexOptions.OutputFormat == PoiOutputFormat.Compact ? "compact" : "readable",
            SelectedPoiTypes = plan.Poi.SelectedPoiTypes.ToArray(),
            ExportOutputDirectory = plan.OutputDirectory,
            ExportState = "exporting",
        };
    }

    private static IProgress<OfflineCacheExportProgress>? CreateRegionExportProgress(
        IProgress<OfflineCacheExportProgress>? downstream,
        MapCacheRegionViewModel? region)
    {
        if (downstream is null && region is null)
            return null;

        return new Progress<OfflineCacheExportProgress>(progress =>
        {
            downstream?.Report(progress);
            if (region is null || progress.Kind != OfflineCacheExportProgressKind.Layer)
                return;

            region.ApplyExportProgress(progress.Completed, progress.Total, progress.CopiedTiles, progress.SkippedTiles);
        });
    }

    private static void ExportTrailMateContours(
        string contourRoot,
        string targetRoot,
        int minZoom,
        int maxZoom,
        (double West, double South, double East, double North) bounds,
        bool allowUltraFineContours,
        OfflineTileSelector tileSelector,
        ExportCopyStats stats,
        string layerResourceKey,
        IProgress<OfflineCacheExportProgress>? progress,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(targetRoot);

        for (var zoom = minZoom; zoom <= maxZoom; zoom++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var profiles = GetContourProfilesForZoom(zoom, allowUltraFineContours);
            if (profiles.Count == 0)
                continue;

            var range = GetOfflineRange(bounds, zoom);
            if (range.IsEmpty)
                continue;

            var expectedTiles = tileSelector.CountTiles(range, zoom);
            if (expectedTiles <= 0)
                continue;

            foreach (var profile in profiles)
            {
                var profileSourceRoot = Path.Combine(contourRoot, profile);
                var profileTargetRoot = Path.Combine(targetRoot, profile);
                stats.ExpectedTiles += expectedTiles;
                CopyTilesInRange(
                    profileSourceRoot,
                    profileTargetRoot,
                    "png",
                    "png",
                    false,
                    zoom,
                    range,
                    expectedTiles,
                    tileSelector,
                    stats,
                    layerResourceKey,
                    progress,
                    cancellationToken);
            }
        }
    }

    private static void CopyTilesInRange(
        string sourceRoot,
        string targetRoot,
        string sourceExtension,
        string targetExtension,
        bool convertToPng,
        int zoom,
        TileRange range,
        long expectedTiles,
        OfflineTileSelector tileSelector,
        ExportCopyStats stats,
        string layerResourceKey,
        IProgress<OfflineCacheExportProgress>? progress,
        CancellationToken cancellationToken)
    {
        var zoomText = zoom.ToString(CultureInfo.InvariantCulture);
        var sourceZoomRoot = Path.Combine(sourceRoot, zoomText);
        var totalTiles = Math.Max(1L, expectedTiles);
        var progressTotalTiles = Math.Max(1L, stats.ProgressTotalTiles);
        if (!Directory.Exists(sourceZoomRoot))
        {
            stats.ProcessedTiles += totalTiles;
            progress?.Report(OfflineCacheExportProgress.Layer(
                layerResourceKey,
                zoom,
                Math.Min(stats.ProcessedTiles, progressTotalTiles),
                progressTotalTiles,
                stats.CopiedTiles,
                stats.SkippedTiles));
            return;
        }

        var searchPattern = $"*.{sourceExtension}";
        var targetZoomRoot = Path.Combine(targetRoot, zoomText);
        var processedZoomTiles = 0L;
        progress?.Report(OfflineCacheExportProgress.Layer(
            layerResourceKey,
            zoom,
            Math.Min(stats.ProcessedTiles, progressTotalTiles),
            progressTotalTiles,
            stats.CopiedTiles,
            stats.SkippedTiles));
        for (var x = range.MinX; x <= range.MaxX; x++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var columnTiles = Math.Min(
                tileSelector.CountTilesInColumn(range, zoom, x, cancellationToken),
                totalTiles - processedZoomTiles);
            if (columnTiles <= 0)
                continue;

            processedZoomTiles += columnTiles;
            stats.ProcessedTiles += columnTiles;
            var processedTiles = Math.Min(stats.ProcessedTiles, progressTotalTiles);

            var xText = x.ToString(CultureInfo.InvariantCulture);
            var sourceXRoot = Path.Combine(sourceZoomRoot, xText);
            if (!Directory.Exists(sourceXRoot))
            {
                ReportExportTileProgress(progress, layerResourceKey, zoom, processedTiles, progressTotalTiles, stats);
                continue;
            }

            string? targetXRoot = null;
            string[] sourceFiles;
            try
            {
                sourceFiles = Directory.GetFiles(sourceXRoot, searchPattern, SearchOption.TopDirectoryOnly);
            }
            catch (Exception ex) when (IsSkippableFileSystemException(ex))
            {
                stats.UnreadableEntries++;
                ReportExportTileProgress(progress, layerResourceKey, zoom, processedTiles, progressTotalTiles, stats);
                continue;
            }

            foreach (var sourceFile in sourceFiles)
            {
                try
                {
                    var fileName = Path.GetFileNameWithoutExtension(sourceFile);
                    if (!int.TryParse(fileName, NumberStyles.Integer, CultureInfo.InvariantCulture, out var y))
                        continue;
                    if (y < range.MinY || y > range.MaxY)
                        continue;
                    if (!tileSelector.IncludesTile(zoom, x, y))
                        continue;

                    stats.SourceTiles++;
                    targetXRoot ??= Path.Combine(targetZoomRoot, xText);
                    Directory.CreateDirectory(targetXRoot);
                    var targetFile = Path.Combine(targetXRoot, $"{y}.{targetExtension}");
                    if (IsTargetTileCurrent(sourceFile, targetFile, convertToPng))
                    {
                        stats.SkippedTiles++;
                        continue;
                    }

                    WriteExportTile(sourceFile, targetFile, convertToPng);
                    stats.CopiedTiles++;
                }
                catch (Exception ex) when (IsSkippableTileExportException(ex))
                {
                    stats.UnreadableEntries++;
                    stats.SkippedTiles++;
                }
            }

            ReportExportTileProgress(progress, layerResourceKey, zoom, processedTiles, progressTotalTiles, stats);
        }
    }

    private static void ReportExportTileProgress(
        IProgress<OfflineCacheExportProgress>? progress,
        string layerResourceKey,
        int zoom,
        long processedTiles,
        long totalTiles,
        ExportCopyStats stats)
    {
        if (progress is null)
            return;

        if (processedTiles == totalTiles ||
            processedTiles % 500 == 0 ||
            (stats.CopiedTiles > 0 && stats.CopiedTiles % 200 == 0))
        {
            progress.Report(OfflineCacheExportProgress.Layer(
                layerResourceKey,
                zoom,
                processedTiles,
                totalTiles,
                stats.CopiedTiles,
                stats.SkippedTiles));
        }
    }

    private static void WriteExportTile(string sourceFile, string targetFile, bool convertToPng)
    {
        if (!convertToPng)
        {
            File.Copy(sourceFile, targetFile, overwrite: true);
            return;
        }

        ConvertTileToPng(sourceFile, targetFile);
    }

    private static void ConvertTileToPng(string sourceFile, string targetFile)
    {
        var targetDirectory = Path.GetDirectoryName(targetFile);
        if (!string.IsNullOrWhiteSpace(targetDirectory))
            Directory.CreateDirectory(targetDirectory);

        var tempFile = Path.Combine(
            targetDirectory ?? string.Empty,
            $"{Path.GetFileNameWithoutExtension(targetFile)}.{Guid.NewGuid():N}.tmp.png");
        try
        {
            using var bitmap = new Bitmap(sourceFile);
            bitmap.Save(tempFile);
            if (!IsNonEmptyFile(tempFile))
                throw new IOException("Converted tile is empty.");

            File.Move(tempFile, targetFile, overwrite: true);
            File.SetLastWriteTimeUtc(targetFile, File.GetLastWriteTimeUtc(sourceFile));
        }
        finally
        {
            TryDeleteExportTempFile(tempFile);
        }
    }

    private static bool IsTargetTileCurrent(string sourceFile, string targetFile, bool converted)
    {
        if (!File.Exists(targetFile) || !IsNonEmptyFile(targetFile))
            return false;

        if (!converted)
            return IsSameSizeTile(sourceFile, targetFile);

        try
        {
            return File.GetLastWriteTimeUtc(targetFile) >= File.GetLastWriteTimeUtc(sourceFile);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsNonEmptyFile(string file)
    {
        try
        {
            var info = new FileInfo(file);
            return info.Exists && info.Length > 0;
        }
        catch
        {
            return false;
        }
    }

    private static void TryDeleteExportTempFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Best effort cleanup; export stats account for the original conversion failure.
        }
    }

    private static bool IsSameSizeTile(string sourceFile, string targetFile)
    {
        try
        {
            var sourceInfo = new FileInfo(sourceFile);
            var targetInfo = new FileInfo(targetFile);
            return sourceInfo.Exists && targetInfo.Exists && sourceInfo.Length == targetInfo.Length;
        }
        catch
        {
            return false;
        }
    }

    private bool CanRemoveSelectedOfflineCacheRegion()
    {
        return SelectedOfflineCacheRegion is not null;
    }

    private void RemoveSelectedOfflineCacheRegion()
    {
        if (SelectedOfflineCacheRegion is null)
            return;

        var removed = SelectedOfflineCacheRegion;
        var index = OfflineCacheRegions.IndexOf(removed);
        if (index < 0)
            return;

        if (Map.IsOfflineCacheRunning)
            Map.CancelOfflineCache();

        OfflineCacheRegions.RemoveAt(index);
        UntrackOfflineCacheRegion(removed);
        SelectedOfflineCacheRegion = OfflineCacheRegions.Count == 0
            ? null
            : OfflineCacheRegions[Math.Min(index, OfflineCacheRegions.Count - 1)];

        _ = PersistOfflineCacheRegionsSafeAsync(allowEmpty: OfflineCacheRegions.Count == 0);
    }

    private async Task PersistOfflineCacheRegionsSafeAsync(bool allowEmpty = false)
    {
        try
        {
            await SaveOfflineCacheRegionsAsync(allowEmpty);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to save map cache regions");
        }
    }

    public async Task RefreshOfflineCacheRegionsHealthAsync(bool selectedOnly = false)
    {
        if (IsOfflineCacheHealthRefreshing)
            return;

        IsOfflineCacheHealthRefreshing = true;
        try
        {
            if (selectedOnly)
            {
                if (SelectedOfflineCacheRegion is not null)
                {
                    await RefreshOfflineCacheRegionHealthAsync(SelectedOfflineCacheRegion, CancellationToken.None);
                }

                return;
            }

            foreach (var region in OfflineCacheRegions.ToArray())
            {
                await RefreshOfflineCacheRegionHealthAsync(region, CancellationToken.None);
            }
        }
        finally
        {
            IsOfflineCacheHealthRefreshing = false;
            NotifyOfflineCacheBuildAvailabilityChanged();
        }
    }

    private bool CanBuildRegion(MapCacheRegionViewModel? region)
    {
        if (region is null || Map.IsOfflineCacheRunning || IsOfflineCacheExporting)
            return false;

        var hasAnyLayer = region.IncludeOsm ||
                          region.IncludeTerrain ||
                          region.IncludeSatellite ||
                          region.IncludeContours;
        if (!hasAnyLayer)
            return false;

        var isComplete = region.CacheExpectedTiles > 0 &&
                         region.CacheExistingTiles >= region.CacheExpectedTiles;
        return !isComplete;
    }

    private void NotifyOfflineCacheBuildAvailabilityChanged()
    {
        BuildOfflineCacheRegionCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanContinueSelectedOfflineCacheRegion));
        OnPropertyChanged(nameof(CanExportSelectedOfflineCacheRegion));
        OnPropertyChanged(nameof(CanResumeSelectedOfflineCacheRegionExport));
    }

    private void TrackOfflineCacheRegion(MapCacheRegionViewModel region)
    {
        if (!_trackedOfflineCacheRegions.Add(region))
            return;

        region.PropertyChanged += OnOfflineCacheRegionPropertyChanged;
    }

    private void UntrackOfflineCacheRegion(MapCacheRegionViewModel region)
    {
        if (!_trackedOfflineCacheRegions.Remove(region))
            return;

        region.PropertyChanged -= OnOfflineCacheRegionPropertyChanged;
    }

    private void OnOfflineCacheRegionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(e.PropertyName))
            return;

        if (e.PropertyName is nameof(MapCacheRegionViewModel.CacheExistingTiles) or
            nameof(MapCacheRegionViewModel.CacheExpectedTiles) or
            nameof(MapCacheRegionViewModel.IncludeOsm) or
            nameof(MapCacheRegionViewModel.IncludeTerrain) or
            nameof(MapCacheRegionViewModel.IncludeSatellite) or
            nameof(MapCacheRegionViewModel.IncludeContours) or
            nameof(MapCacheRegionViewModel.EnablePoiSeparation) or
            nameof(MapCacheRegionViewModel.MinimumZoom) or
            nameof(MapCacheRegionViewModel.MaximumZoom) or
            nameof(MapCacheRegionViewModel.PoiPbfPath) or
            nameof(MapCacheRegionViewModel.PoiSourceDownloadUrl) or
            nameof(MapCacheRegionViewModel.ExportOutputDirectory) or
            nameof(MapCacheRegionViewModel.ExportState) or
            nameof(MapCacheRegionViewModel.NeedsPlaceSearchBackfill))
        {
            NotifyOfflineCacheBuildAvailabilityChanged();
        }
    }

    private async Task RefreshOfflineCacheRegionHealthAsync(
        MapCacheRegionViewModel region,
        CancellationToken cancellationToken)
    {
        region.SetCacheHealthChecking(true);
        try
        {
            var health = await Task.Run(() => InspectRegionCache(region, cancellationToken), cancellationToken);
            region.SetCacheHealth(
                health.ExistingTiles,
                health.ExpectedTiles,
                (health.OsmExistingTiles, health.OsmExpectedTiles),
                (health.TerrainExistingTiles, health.TerrainExpectedTiles),
                (health.SatelliteExistingTiles, health.SatelliteExpectedTiles),
                (health.ContourExistingTiles, health.ContourExpectedTiles));
        }
        catch (OperationCanceledException)
        {
            region.CacheHealthText = "Canceled";
            region.CacheHealthDetailText = "Cache inspection canceled.";
            region.CacheHealthColor = "#9AA3AE";
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to inspect cache health for region {RegionName}", region.Name);
            region.CacheHealthText = "Inspect failed";
            region.CacheHealthDetailText = ex.Message;
            region.CacheHealthColor = "#FF7373";
        }
        finally
        {
            region.IsCacheHealthChecking = false;
        }
    }

    private static CacheCoverage InspectRegionCache(MapCacheRegionViewModel region, CancellationToken cancellationToken)
    {
        var bounds = (
            region.West,
            region.South,
            region.East,
            region.North);
        var options = region.ToBuildOptions();
        var root = GetOfflineCacheRoot();
        var tileSelector = OfflineTileSelector.FromRegion(region.ToSettings());

        var osm = InspectBaseLayer(
            Path.Combine(root, "tilecache"),
            "png",
            Math.Max(options.MinimumZoom, OfflineCacheBuildOptions.DefaultMinimumZoom),
            Math.Min(options.MaximumZoom, OfflineCacheBuildOptions.DefaultMaximumZoom),
            options.IncludeOsm,
            bounds,
            tileSelector,
            cancellationToken);
        var terrain = InspectBaseLayer(
            Path.Combine(root, "terrain-cache"),
            "png",
            Math.Max(options.MinimumZoom, OfflineCacheBuildOptions.DefaultMinimumZoom),
            Math.Min(options.MaximumZoom, OfflineCacheBuildOptions.TerrainMaximumZoom),
            options.IncludeTerrain,
            bounds,
            tileSelector,
            cancellationToken);
        var satellite = InspectBaseLayer(
            Path.Combine(root, "satellite-cache"),
            "jpg",
            Math.Max(options.MinimumZoom, OfflineCacheBuildOptions.DefaultMinimumZoom),
            Math.Min(options.MaximumZoom, OfflineCacheBuildOptions.DefaultMaximumZoom),
            options.IncludeSatellite,
            bounds,
            tileSelector,
            cancellationToken);
        var contour = InspectContourLayer(
            root,
            bounds,
            options.IncludeContours,
            options.IncludeUltraFineContours,
            options.MinimumZoom,
            options.MaximumZoom,
            tileSelector,
            cancellationToken);

        var existingTiles = osm.ExistingTiles + terrain.ExistingTiles + satellite.ExistingTiles + contour.ExistingTiles;
        var expectedTiles = osm.ExpectedTiles + terrain.ExpectedTiles + satellite.ExpectedTiles + contour.ExpectedTiles;
        return new CacheCoverage(
            existingTiles,
            expectedTiles,
            osm.ExistingTiles,
            osm.ExpectedTiles,
            terrain.ExistingTiles,
            terrain.ExpectedTiles,
            satellite.ExistingTiles,
            satellite.ExpectedTiles,
            contour.ExistingTiles,
            contour.ExpectedTiles);
    }

    private static CacheLayerCoverage InspectBaseLayer(
        string cacheRoot,
        string extension,
        int minZoom,
        int maxZoom,
        bool enabled,
        (double West, double South, double East, double North) bounds,
        OfflineTileSelector tileSelector,
        CancellationToken cancellationToken)
    {
        if (!enabled)
            return new CacheLayerCoverage(0, 0);
        if (maxZoom < minZoom)
            return new CacheLayerCoverage(0, 0);

        long expectedTiles = 0;
        long existingTiles = 0;
        for (var zoom = minZoom; zoom <= maxZoom; zoom++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var range = GetOfflineRange(bounds, zoom);
            if (range.IsEmpty)
                continue;

            var expectedForZoom = tileSelector.CountTiles(range, zoom, cancellationToken);
            if (expectedForZoom <= 0)
                continue;

            expectedTiles += expectedForZoom;
            existingTiles += CountExistingTiles(cacheRoot, extension, zoom, range, tileSelector, cancellationToken);
        }

        return new CacheLayerCoverage(existingTiles, expectedTiles);
    }

    private static CacheLayerCoverage InspectContourLayer(
        string root,
        (double West, double South, double East, double North) bounds,
        bool includeContours,
        bool includeUltraFineContours,
        int minZoom,
        int maxZoom,
        OfflineTileSelector tileSelector,
        CancellationToken cancellationToken)
    {
        if (!includeContours)
            return new CacheLayerCoverage(0, 0);
        if (maxZoom < minZoom)
            return new CacheLayerCoverage(0, 0);

        var contourRoot = Path.Combine(root, "contours", "tiles");
        long expectedTiles = 0;
        long existingTiles = 0;
        for (var zoom = minZoom; zoom <= maxZoom; zoom++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var profiles = GetContourProfilesForZoom(zoom, includeUltraFineContours);
            if (profiles.Count == 0)
                continue;

            var range = GetOfflineRange(bounds, zoom);
            if (range.IsEmpty)
                continue;

            var expectedForZoom = tileSelector.CountTiles(range, zoom, cancellationToken);
            if (expectedForZoom <= 0)
                continue;

            expectedTiles += expectedForZoom * profiles.Count;
            foreach (var profile in profiles)
            {
                var profileRoot = Path.Combine(contourRoot, profile);
                existingTiles += CountExistingTiles(profileRoot, "png", zoom, range, tileSelector, cancellationToken);
            }
        }

        return new CacheLayerCoverage(existingTiles, expectedTiles);
    }

    private static long CountExistingTiles(
        string cacheRoot,
        string extension,
        int zoom,
        TileRange range,
        OfflineTileSelector tileSelector,
        CancellationToken cancellationToken)
    {
        var count = 0L;
        var zoomDir = Path.Combine(cacheRoot, zoom.ToString(CultureInfo.InvariantCulture));
        if (!Directory.Exists(zoomDir))
            return 0;

        var searchPattern = $"*.{extension}";
        for (var x = range.MinX; x <= range.MaxX; x++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var xDir = Path.Combine(zoomDir, x.ToString(CultureInfo.InvariantCulture));
            if (!Directory.Exists(xDir))
                continue;

            string[] files;
            try
            {
                files = Directory.GetFiles(xDir, searchPattern, SearchOption.TopDirectoryOnly);
            }
            catch (Exception ex) when (IsSkippableFileSystemException(ex))
            {
                continue;
            }

            foreach (var file in files)
            {
                try
                {
                    var fileName = Path.GetFileNameWithoutExtension(file);
                    if (!int.TryParse(fileName, NumberStyles.Integer, CultureInfo.InvariantCulture, out var y))
                        continue;
                    if (y < range.MinY || y > range.MaxY)
                        continue;
                    if (!tileSelector.IncludesTile(zoom, x, y))
                        continue;
                    count++;
                }
                catch (Exception ex) when (IsSkippableFileSystemException(ex))
                {
                    continue;
                }
            }
        }

        return count;
    }

    private static TileRange GetOfflineRange(
        (double West, double South, double East, double North) bounds,
        int zoom)
    {
        var xMin = ContourTileMath.LonToTileX(bounds.West, zoom);
        var xMax = ContourTileMath.LonToTileX(bounds.East, zoom);
        var yMin = ContourTileMath.LatToTileY(bounds.North, zoom);
        var yMax = ContourTileMath.LatToTileY(bounds.South, zoom);

        if (xMin > xMax)
            (xMin, xMax) = (xMax, xMin);
        if (yMin > yMax)
            (yMin, yMax) = (yMax, yMin);

        return new TileRange(xMin, xMax, yMin, yMax);
    }

    private sealed class OfflineTileSelector
    {
        private readonly IPreparedGeometry? _preparedSelection;

        private OfflineTileSelector(IPreparedGeometry? preparedSelection)
        {
            _preparedSelection = preparedSelection;
        }

        public static OfflineTileSelector FromRegion(MapCacheRegionSettings region)
        {
            return new OfflineTileSelector(TryCreatePreparedBoundary(region.BoundaryGeoJson));
        }

        public long CountTiles(TileRange range, int zoom, CancellationToken cancellationToken = default)
        {
            if (range.IsEmpty)
                return 0;
            if (_preparedSelection is null)
                return range.TileCount;

            var total = 0L;
            for (var x = range.MinX; x <= range.MaxX; x++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                total += CountTilesInColumn(range, zoom, x, cancellationToken);
            }

            return total;
        }

        public long CountTilesInColumn(
            TileRange range,
            int zoom,
            int x,
            CancellationToken cancellationToken = default)
        {
            if (range.IsEmpty || x < range.MinX || x > range.MaxX)
                return 0;
            if (_preparedSelection is null)
                return Math.Max(0, range.MaxY - range.MinY + 1);

            var total = 0L;
            for (var y = range.MinY; y <= range.MaxY; y++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (IncludesTile(zoom, x, y))
                    total++;
            }

            return total;
        }

        public bool IncludesTile(int zoom, int x, int y)
        {
            return _preparedSelection is null || IntersectsTile(_preparedSelection, zoom, x, y);
        }
    }

    private static IPreparedGeometry? TryCreatePreparedBoundary(string? geoJson)
    {
        if (string.IsNullOrWhiteSpace(geoJson))
            return null;

        try
        {
            using var document = JsonDocument.Parse(geoJson);
            var polygons = new List<Polygon>();
            CollectGeoJsonPolygons(document.RootElement, polygons);
            if (polygons.Count == 0)
                return null;

            Geometry geometry = polygons.Count == 1
                ? polygons[0]
                : new MultiPolygon(polygons.ToArray());
            if (!geometry.IsValid)
                geometry = geometry.Buffer(0);
            return geometry.IsEmpty ? null : PreparedGeometryFactory.Prepare(geometry);
        }
        catch
        {
            return null;
        }
    }

    private static bool IntersectsTile(IPreparedGeometry preparedSelection, int zoom, int x, int y)
    {
        var bounds = ContourTileMath.TileToBounds(x, y, zoom);
        var (westX, southY) = SphericalMercator.FromLonLat(bounds.West, bounds.South);
        var (eastX, northY) = SphericalMercator.FromLonLat(bounds.East, bounds.North);
        var minX = Math.Min(westX, eastX);
        var maxX = Math.Max(westX, eastX);
        var minY = Math.Min(southY, northY);
        var maxY = Math.Max(southY, northY);

        var tilePolygon = new Polygon(new LinearRing(new[]
        {
            new Coordinate(minX, minY),
            new Coordinate(maxX, minY),
            new Coordinate(maxX, maxY),
            new Coordinate(minX, maxY),
            new Coordinate(minX, minY),
        }));
        return preparedSelection.Intersects(tilePolygon);
    }

    private static void CollectGeoJsonPolygons(JsonElement element, List<Polygon> output)
    {
        if (element.ValueKind != JsonValueKind.Object)
            return;
        if (!element.TryGetProperty("type", out var typeElement) ||
            typeElement.ValueKind != JsonValueKind.String)
        {
            return;
        }

        var type = typeElement.GetString();
        if (string.Equals(type, "FeatureCollection", StringComparison.OrdinalIgnoreCase) &&
            element.TryGetProperty("features", out var features) &&
            features.ValueKind == JsonValueKind.Array)
        {
            foreach (var feature in features.EnumerateArray())
                CollectGeoJsonPolygons(feature, output);
            return;
        }

        if (string.Equals(type, "Feature", StringComparison.OrdinalIgnoreCase) &&
            element.TryGetProperty("geometry", out var geometry))
        {
            CollectGeoJsonPolygons(geometry, output);
            return;
        }

        if (!element.TryGetProperty("coordinates", out var coordinates))
            return;

        if (string.Equals(type, "Polygon", StringComparison.OrdinalIgnoreCase))
        {
            var polygon = TryParseGeoJsonPolygon(coordinates);
            if (polygon is not null)
                output.Add(polygon);
            return;
        }

        if (string.Equals(type, "MultiPolygon", StringComparison.OrdinalIgnoreCase) &&
            coordinates.ValueKind == JsonValueKind.Array)
        {
            foreach (var polygonElement in coordinates.EnumerateArray())
            {
                var polygon = TryParseGeoJsonPolygon(polygonElement);
                if (polygon is not null)
                    output.Add(polygon);
            }
        }
    }

    private static Polygon? TryParseGeoJsonPolygon(JsonElement polygonElement)
    {
        if (polygonElement.ValueKind != JsonValueKind.Array)
            return null;

        var rings = new List<LinearRing>();
        foreach (var ringElement in polygonElement.EnumerateArray())
        {
            var coords = ParseGeoJsonRing(ringElement);
            if (coords.Length >= 4)
                rings.Add(new LinearRing(coords));
        }

        return rings.Count == 0
            ? null
            : new Polygon(rings[0], rings.Skip(1).ToArray());
    }

    private static Coordinate[] ParseGeoJsonRing(JsonElement ringElement)
    {
        if (ringElement.ValueKind != JsonValueKind.Array)
            return Array.Empty<Coordinate>();

        var coords = new List<Coordinate>();
        foreach (var pointElement in ringElement.EnumerateArray())
        {
            if (!TryReadGeoJsonPosition(pointElement, out var lon, out var lat))
                continue;

            var (x, y) = SphericalMercator.FromLonLat(lon, lat);
            coords.Add(new Coordinate(x, y));
        }

        if (coords.Count > 0 &&
            (Math.Abs(coords[0].X - coords[^1].X) > 0.001 ||
             Math.Abs(coords[0].Y - coords[^1].Y) > 0.001))
        {
            coords.Add(coords[0]);
        }

        return coords.ToArray();
    }

    private static bool TryReadGeoJsonPosition(JsonElement pointElement, out double lon, out double lat)
    {
        lon = 0;
        lat = 0;
        if (pointElement.ValueKind != JsonValueKind.Array)
            return false;

        var values = pointElement.EnumerateArray().Take(2).ToArray();
        if (values.Length < 2)
            return false;
        if (!TryReadJsonDouble(values[0], out lon))
            return false;
        if (!TryReadJsonDouble(values[1], out lat))
            return false;

        return IsValidLonLat(lon, lat);
    }

    private static bool TryReadJsonDouble(JsonElement element, out double value)
    {
        if (element.ValueKind == JsonValueKind.Number)
            return element.TryGetDouble(out value);
        if (element.ValueKind == JsonValueKind.String)
            return double.TryParse(element.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out value);

        value = 0;
        return false;
    }

    private static bool IsValidLonLat(double lon, double lat)
    {
        return !double.IsNaN(lon) &&
               !double.IsInfinity(lon) &&
               !double.IsNaN(lat) &&
               !double.IsInfinity(lat) &&
               lon is >= -180 and <= 180 &&
               lat is >= -90 and <= 90;
    }

    private static IReadOnlyList<string> GetContourProfilesForZoom(int zoom, bool allowUltraFineContours)
    {
        if (zoom <= 7)
            return Array.Empty<string>();
        if (zoom == 8)
            return ["major-500"];
        if (zoom == 9)
            return ["major-200"];
        if (zoom == 10)
            return ["major-500", "minor-100"];
        if (zoom == 11)
            return ["major-200", "minor-50"];
        if (zoom == 12)
            return ["major-100", "minor-50"];
        if (zoom is 13 or 14)
            return ["major-100", "minor-20"];
        if (zoom is 15 or 16)
            return ["major-50", "minor-10"];
        if (zoom >= 17)
            return allowUltraFineContours
                ? ["major-25", "minor-5"]
                : ["major-25"];

        return Array.Empty<string>();
    }

    private static string GetOfflineCacheRoot()
    {
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "TrailMateCenter");
    }

    private readonly record struct CacheCoverage(
        long ExistingTiles,
        long ExpectedTiles,
        long OsmExistingTiles,
        long OsmExpectedTiles,
        long TerrainExistingTiles,
        long TerrainExpectedTiles,
        long SatelliteExistingTiles,
        long SatelliteExpectedTiles,
        long ContourExistingTiles,
        long ContourExpectedTiles);

    private readonly record struct CacheLayerCoverage(
        long ExistingTiles,
        long ExpectedTiles);

    private readonly record struct TileRange(
        int MinX,
        int MaxX,
        int MinY,
        int MaxY)
    {
        public bool IsEmpty => MaxX < MinX || MaxY < MinY;
        public long TileCount => IsEmpty ? 0 : (long)(MaxX - MinX + 1) * (MaxY - MinY + 1);
    }

    public enum OfflineCacheExportProgressKind
    {
        Preparing = 0,
        Layer = 1,
        Poi = 2,
        PlaceSearch = 3,
        Finalizing = 4,
        Completed = 5,
        Failed = 6,
        LocalRendering = 7,
    }

    public readonly record struct OfflineCacheExportProgress(
        OfflineCacheExportProgressKind Kind,
        string LayerResourceKey,
        int Zoom,
        long Completed,
        long Total,
        long CopiedTiles,
        long SkippedTiles,
        long ProcessedElements,
        long ExtractedPoiCount)
    {
        public double Percent => Total > 0
            ? Math.Clamp((double)Completed / Total * 100.0, 0.0, 100.0)
            : 0.0;

        public static OfflineCacheExportProgress Preparing()
        {
            return new OfflineCacheExportProgress(OfflineCacheExportProgressKind.Preparing, string.Empty, 0, 0, 0, 0, 0, 0, 0);
        }

        public static OfflineCacheExportProgress Layer(
            string layerResourceKey,
            int zoom,
            long completed,
            long total,
            long copiedTiles,
            long skippedTiles)
        {
            return new OfflineCacheExportProgress(OfflineCacheExportProgressKind.Layer, layerResourceKey, zoom, completed, total, copiedTiles, skippedTiles, 0, 0);
        }

        public static OfflineCacheExportProgress Poi(long processedElements, long extractedPoiCount)
        {
            return new OfflineCacheExportProgress(OfflineCacheExportProgressKind.Poi, string.Empty, 0, 0, 0, 0, 0, processedElements, extractedPoiCount);
        }

        public static OfflineCacheExportProgress PlaceSearch(long processedElements, long extractedPlaceCount)
        {
            return new OfflineCacheExportProgress(OfflineCacheExportProgressKind.PlaceSearch, string.Empty, 0, 0, 0, 0, 0, processedElements, extractedPlaceCount);
        }

        public static OfflineCacheExportProgress Finalizing()
        {
            return new OfflineCacheExportProgress(OfflineCacheExportProgressKind.Finalizing, string.Empty, 0, 0, 0, 0, 0, 0, 0);
        }

        public static OfflineCacheExportProgress Done()
        {
            return new OfflineCacheExportProgress(OfflineCacheExportProgressKind.Completed, string.Empty, 0, 100, 100, 0, 0, 0, 0);
        }

        public static OfflineCacheExportProgress Failed()
        {
            return new OfflineCacheExportProgress(OfflineCacheExportProgressKind.Failed, string.Empty, 0, 0, 0, 0, 0, 0, 0);
        }
    }

    public readonly record struct OfflineCacheRegionExportResult(
        bool Success,
        string TargetMapRoot,
        long ExpectedTiles,
        long SourceTiles,
        long CopiedTiles,
        long SkippedTiles,
        long UnreadableEntries,
        bool PoiEnabled,
        bool PoiSuccess,
        long PoiCount,
        int PoiTileFiles,
        string? PoiErrorMessage,
        bool PlaceSearchEnabled,
        bool PlaceSearchSuccess,
        long PlaceSearchCount,
        long PlaceSearchNameRows,
        string? PlaceSearchErrorMessage,
        string? ErrorMessage)
    {
        public string? GeometryReportPath { get; init; }
        public long MissingSourceTiles => Math.Max(0, ExpectedTiles - SourceTiles);

        public static OfflineCacheRegionExportResult Ok(
            string targetMapRoot,
            long expectedTiles,
            long sourceTiles,
            long copiedTiles,
            long skippedTiles,
            long unreadableEntries,
            PoiExportResult? poiResult,
            PlaceSearchPackExportResult? placeSearchResult)
        {
            return new OfflineCacheRegionExportResult(
                Success: true,
                TargetMapRoot: targetMapRoot,
                ExpectedTiles: expectedTiles,
                SourceTiles: sourceTiles,
                CopiedTiles: copiedTiles,
                SkippedTiles: skippedTiles,
                UnreadableEntries: unreadableEntries,
                PoiEnabled: poiResult is not null,
                PoiSuccess: poiResult?.Success == true,
                PoiCount: poiResult?.SourcePoiCount ?? 0,
                PoiTileFiles: poiResult?.TileFilesWritten ?? 0,
                PoiErrorMessage: poiResult?.ErrorMessage,
                PlaceSearchEnabled: placeSearchResult is not null,
                PlaceSearchSuccess: placeSearchResult?.Success == true,
                PlaceSearchCount: placeSearchResult?.PlaceCount ?? 0,
                PlaceSearchNameRows: placeSearchResult?.NameRowsWritten ?? 0,
                PlaceSearchErrorMessage: placeSearchResult?.ErrorMessage,
                ErrorMessage: null);
        }

        public static OfflineCacheRegionExportResult Fail(string errorMessage)
        {
            return new OfflineCacheRegionExportResult(
                Success: false,
                TargetMapRoot: string.Empty,
                ExpectedTiles: 0,
                SourceTiles: 0,
                CopiedTiles: 0,
                SkippedTiles: 0,
                UnreadableEntries: 0,
                PoiEnabled: false,
                PoiSuccess: false,
                PoiCount: 0,
                PoiTileFiles: 0,
                PoiErrorMessage: null,
                PlaceSearchEnabled: false,
                PlaceSearchSuccess: false,
                PlaceSearchCount: 0,
                PlaceSearchNameRows: 0,
                PlaceSearchErrorMessage: null,
                ErrorMessage: errorMessage);
        }
    }

    private sealed class ExportCopyStats
    {
        public long ExpectedTiles { get; set; }
        public long SourceTiles { get; set; }
        public long CopiedTiles { get; set; }
        public long SkippedTiles { get; set; }
        public long UnreadableEntries { get; set; }
        public long ProgressTotalTiles { get; set; }
        public long ProcessedTiles { get; set; }
    }

    private async Task DisconnectAsync()
    {
        await _client.DisconnectAsync(CancellationToken.None);
    }

    private bool CanSend()
    {
        return IsConnected && !string.IsNullOrWhiteSpace(OutgoingText);
    }

    private async Task SendAsync()
    {
        if (SelectedConversation?.IsTeamChat == true)
        {
            await SendTeamChatAsync();
            return;
        }

        if (!TryParseNodeId(Target, out var toId))
        {
            SetLastErrorLocalized("Error.InvalidTargetFormat");
            return;
        }

        var request = new MessageSendRequest
        {
            ToId = toId,
            Channel = SelectedChannel?.Id ?? (byte)0,
            Flags = 0,
            Text = OutgoingText,
        };

        await _client.SendMessageAsync(request, CancellationToken.None);
        OutgoingText = string.Empty;
    }

    private async Task SendTeamChatAsync()
    {
        var channel = SelectedConversation?.ChannelId ?? SelectedChannel?.Id ?? (byte)0;
        var result = await _client.SendTeamTextAsync(
            OutgoingText,
            to: null,
            channel,
            SelectedConversation?.TeamConversationKey,
            CancellationToken.None);
        if (result == HostLinkErrorCode.Ok)
        {
            OutgoingText = string.Empty;
            return;
        }

        if (result == HostLinkErrorCode.Unsupported)
        {
            SetLastErrorLocalized("Error.TeamChat.Unsupported");
            return;
        }

        if (result == HostLinkErrorCode.NotInMode)
        {
            SetLastErrorLocalized("Error.TeamChat.NoContext");
            return;
        }

        SetLastErrorLocalized("Error.TeamChat.SendFailed", result);
    }

    private bool CanQuickSend()
    {
        return IsConnected && SelectedSubject is not null && !string.IsNullOrWhiteSpace(QuickMessageText);
    }

    private async Task QuickSendAsync()
    {
        if (SelectedSubject is null)
        {
            SetLastErrorLocalized("Error.NoSubjectSelected");
            return;
        }

        var request = new MessageSendRequest
        {
            ToId = SelectedSubject.Id,
            Channel = SelectedChannel?.Id ?? (byte)0,
            Flags = 0,
            Text = QuickMessageText,
        };

        await _client.SendMessageAsync(request, CancellationToken.None);
        QuickMessageText = string.Empty;

        var conversation = Conversations.FirstOrDefault(c => c.PeerId == SelectedSubject.Id && c.Protocol == _activeMeshProtocol)
            ?? Conversations.FirstOrDefault(c => c.PeerId == SelectedSubject.Id);
        if (conversation is not null)
        {
            SelectedConversation = conversation;
        }
        else
        {
            Target = $"0x{SelectedSubject.Id:X8}";
        }
    }

    private bool CanRetry()
    {
        return IsConnected && SelectedMessage is not null &&
               (SelectedMessage.Status == MessageDeliveryStatus.Failed || SelectedMessage.Status == MessageDeliveryStatus.Timeout);
    }

    private async Task RetryAsync()
    {
        if (SelectedMessage is null)
            return;

        if (!TryParseNodeId(SelectedMessage.To, out var toId))
        {
            SetLastErrorLocalized("Error.InvalidTargetFormat");
            return;
        }

        var request = new MessageSendRequest
        {
            ToId = toId,
            Channel = byte.TryParse(SelectedMessage.Channel, out var ch) ? ch : (byte)0,
            Flags = 0,
            Text = SelectedMessage.Text,
        };

        await _client.SendMessageAsync(request, CancellationToken.None);
    }

    private bool CanSetTargetToSelectedSubject()
    {
        return SelectedSubject is not null;
    }

    private void SetTargetToSelectedSubject()
    {
        if (SelectedSubject is null)
            return;

        Target = $"0x{SelectedSubject.Id:X8}";
        var conversation = Conversations.FirstOrDefault(c => c.PeerId == SelectedSubject.Id && c.Protocol == _activeMeshProtocol)
            ?? Conversations.FirstOrDefault(c => c.PeerId == SelectedSubject.Id);
        if (conversation is not null)
        {
            SelectedConversation = conversation;
        }
    }

    partial void OnSelectedMessageChanged(MessageItemViewModel? value)
    {
        RetryCommand.NotifyCanExecuteChanged();
    }

    partial void OnSelectedConversationChanged(ConversationItemViewModel? value)
    {
        if (value is null)
        {
            RefreshConversationMessages();
            return;
        }

        SelectedChannel = EnsureChannelOption(value.ChannelId);

        if (value.IsTeamChat)
        {
            Target = string.Empty;
        }
        else if (value.IsBroadcast)
        {
            Target = "0";
        }
        else if (value.PeerId.HasValue)
        {
            Target = $"0x{value.PeerId.Value:X8}";
            SelectedSubject = Subjects.FirstOrDefault(s => s.Id == value.PeerId.Value) ?? SelectedSubject;
        }

        RefreshConversationMessages();
        if (SelectedTabIndex == ChatTabIndex)
        {
            ClearConversationUnread(value);
        }
    }

    partial void OnSelectedTabIndexChanged(int value)
    {
        if (value == ChatTabIndex && SelectedConversation is not null)
        {
            ClearConversationUnread(SelectedConversation);
        }

        if (value == PropagationTabIndex)
        {
            _ = EnsureInitialMapLocationAsync();
        }

        _ = LoadDeferredHistoryForTabAsync(value);
    }

    private async Task EnsureInitialMapLocationAsync()
    {
        if (_initialMapLocationResolved)
            return;

        try
        {
            var location = await _approximateLocationService.ResolveAsync(CancellationToken.None);
            if (location is null)
                return;

            Map.FocusOn(location.Latitude, location.Longitude, minZoomLevel: 12);
            _initialMapLocationResolved = true;
        }
        catch (Exception ex)
        {
            _logger.LogInformation(ex, "Failed to resolve initial map location.");
        }
    }

    partial void OnUnreadChatCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasUnreadChat));
    }

    private async Task EnsurePropagationUnityRuntimeAsync()
    {
        try
        {
            var snapshot = await _propagationUnityProcessManager.EnsureStartedAsync(CancellationToken.None);
            Propagation.ApplyUnityProcessSnapshot(snapshot);
            if (snapshot.IsManagedExternally && !_autoAttachExternalUnity)
            {
                Propagation.ApplyUnityProcessState(new PropagationUnityProcessStateChangedEventArgs
                {
                    ProcessState = PropagationUnityProcessState.ExternalManaged,
                    ProcessId = null,
                    Message = "External Unity process mode: waiting for bridge endpoint.",
                    TimestampUtc = DateTimeOffset.UtcNow,
                });
                return;
            }
            try
            {
                await Propagation.EnsureUnityViewportAttachedAsync(CancellationToken.None);
            }
            catch (Exception ex) when (snapshot.IsManagedExternally)
            {
                _logger.LogInformation(ex, "Unity bridge not reachable yet in external managed mode.");
                Propagation.ApplyUnityProcessState(new PropagationUnityProcessStateChangedEventArgs
                {
                    ProcessState = PropagationUnityProcessState.ExternalManaged,
                    ProcessId = null,
                    Message = "External Unity process mode: waiting for bridge endpoint.",
                    TimestampUtc = DateTimeOffset.UtcNow,
                });
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to ensure Unity runtime when opening propagation tab.");
            Propagation.ApplyUnityProcessState(new PropagationUnityProcessStateChangedEventArgs
            {
                ProcessState = PropagationUnityProcessState.Faulted,
                ProcessId = _propagationUnityProcessManager.ProcessId,
                Message = $"Unity runtime start failed: {ex.Message}",
                TimestampUtc = DateTimeOffset.UtcNow,
            });
        }
    }

    private static bool IsSkippableFileSystemException(Exception ex)
    {
        return ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or PathTooLongException;
    }

    private static bool IsSkippableTileExportException(Exception ex)
    {
        return IsSkippableFileSystemException(ex) || ex is InvalidOperationException;
    }

    private async Task StopPropagationUnityRuntimeAsync()
    {
        try
        {
            await Propagation.DisconnectUnityBridgeAsync(CancellationToken.None);
            await _propagationUnityProcessManager.StopAsync(CancellationToken.None);
            Propagation.ApplyUnityProcessState(new PropagationUnityProcessStateChangedEventArgs
            {
                ProcessState = _propagationUnityProcessManager.ProcessState,
                ProcessId = _propagationUnityProcessManager.ProcessId,
                Message = "Unity runtime stopped by tab lifecycle.",
                TimestampUtc = DateTimeOffset.UtcNow,
            });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to stop Unity runtime when leaving propagation tab.");
        }
    }

    private void OnPropagationUnityProcessStateChanged(object? sender, PropagationUnityProcessStateChangedEventArgs e)
    {
        Dispatcher.UIThread.Post(() => Propagation.ApplyUnityProcessState(e));
    }

    partial void OnAutoConnectOnDetectChanged(bool value)
    {
        if (value)
        {
            _portScanTimer.Start();
            _ = AutoScanAsync();
        }
        else
        {
            _portScanTimer.Stop();
        }
    }

    partial void OnSelectedTacticalEventChanged(TacticalEventViewModel? value)
    {
        if (value is null)
            return;
        if (value.SubjectId.HasValue)
        {
            SelectedSubject = Subjects.FirstOrDefault(s => s.Id == value.SubjectId.Value) ?? SelectedSubject;
        }
    }

    partial void OnShowTeamEventsOnlyChanged(bool value)
    {
        ApplyTacticalEventFilters();
    }

    partial void OnSelectedSubjectChanged(SubjectViewModel? value)
    {
        HasSelectedSubject = value is not null;
        OnPropertyChanged(nameof(HasNoSelectedSubject));
        SetTargetToSelectedSubjectCommand.NotifyCanExecuteChanged();
        QuickSendCommand.NotifyCanExecuteChanged();
        SelectedSubjectDisplayId = value?.DisplayId ?? "--";
        foreach (var team in Teams)
        {
            team.SelectedSubject = value;
        }
    }

    partial void OnQuickMessageTextChanged(string value)
    {
        QuickSendCommand.NotifyCanExecuteChanged();
    }

    partial void OnOutgoingTextChanged(string value)
    {
        SendCommand.NotifyCanExecuteChanged();
    }

    partial void OnOnlineThresholdSecondsChanged(int value)
    {
        RefreshSubjectStatuses();
    }

    partial void OnWeakThresholdSecondsChanged(int value)
    {
        RefreshSubjectStatuses();
    }

    partial void OnMapFollowLatestChanged(bool value)
    {
        Map.FollowLatest = value;
    }

    partial void OnMapEnableClusterChanged(bool value)
    {
        Map.EnableCluster = value;
        Map.Refresh();
    }

    partial void OnMapShowLogsChanged(bool value)
    {
        Map.SetLogVisibility(value);
    }

    partial void OnOfflineModeChanged(bool value)
    {
        UpdateMapMqttVisibility();
        OnPropertyChanged(nameof(CanUseExternalFeeds));
        OnPropertyChanged(nameof(CanUseAprsGateway));
        OnPropertyChanged(nameof(CanUseMeshtasticMqtt));

        if (!_settingsLoaded)
            return;

        ApplyExternalFeedRuntimeState();
    }

    partial void OnMapShowMqttChanged(bool value)
    {
        UpdateMapMqttVisibility();
    }

    partial void OnMapShowGibsChanged(bool value)
    {
        Map.SetGibsVisibility(value);
    }

    partial void OnSelectedMapBaseLayerChanged(MapBaseLayerOptionViewModel? value)
    {
        if (value is null)
            return;

        Map.SetBaseLayer(value.Kind);
    }

    partial void OnSelectedMqttSourceChanged(MqttSourceViewModel? value)
    {
        RemoveMqttSourceCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsConnectedChanged(bool value)
    {
        ProbeManagementCommand.Cancel();
        ManagementReport = string.Empty;
        NativeSettings = value && !UseReplay && _client.Management is { } session
            ? new NativeSettingsViewModel(session) : null;
        ManagedChat = NativeSettings != null ? new ManagedChatViewModel(_client.Management!) : null;
        AuthorSession = NativeSettings != null ? _client.Management : null;
        Outdoor = AuthorSession == null ? null : new OutdoorViewModel(AuthorSession, (name, parts) =>
        {
            Map.ShowDeviceTrack(name, parts);
            SelectedTabIndex = DashboardTabIndex;
        }, Map);
        Geocaches = AuthorSession == null ? null : new GeocacheViewModel(AuthorSession, entry =>
        {
            var lat = entry.LatitudeE7!.Value / 1e7;
            var lon = entry.LongitudeE7!.Value / 1e7;
            Map.AddWaypoint(null, lat, lon, "GC · " + entry.Name, pulseDuration: TimeSpan.FromSeconds(6));
            SelectedTabIndex = DashboardTabIndex;
            Map.FocusOn(lat, lon, 15);
        }, Map);
        if (NativeSettings != null) _ = ProbeManagementCommand.ExecuteAsync(null);
        OnPropertyChanged(nameof(HasTeams));
        OnPropertyChanged(nameof(HasNoTeams));
    }

    partial void OnSelectedOfflineCacheRegionChanged(MapCacheRegionViewModel? value)
    {
        ApplyOfflineCacheRegionCommand.NotifyCanExecuteChanged();
        NotifyOfflineCacheBuildAvailabilityChanged();
        RemoveOfflineCacheRegionCommand.NotifyCanExecuteChanged();
        if (value is null)
            return;

        OfflineCacheRegionName = value.Name;
    }

    partial void OnIsOfflineCacheExportingChanged(bool value)
    {
        NotifyOfflineCacheBuildAvailabilityChanged();
    }

    partial void OnOfflineCacheRegionNameChanged(string value)
    {
        SaveOfflineCacheRegionCommand.NotifyCanExecuteChanged();
    }

    private void OnConnectionStateChanged(object? sender, (ConnectionState OldState, ConnectionState NewState, string? Reason) args)
    {
        Dispatcher.UIThread.Post(() =>
        {
            Firmware.UpdateDevice();
            IsConnected = args.NewState == ConnectionState.Ready;

            if (args.NewState == ConnectionState.Ready && args.OldState != ConnectionState.Ready)
            {
                _lastTeamState = null;
                _teamStateSeenInCurrentConnection = false;
                RebuildTeamLists();
            }
            else if (args.NewState != ConnectionState.Ready && args.OldState == ConnectionState.Ready)
            {
                _lastTeamState = null;
                _teamStateSeenInCurrentConnection = false;
                RebuildTeamLists();
                _activeMeshProtocol = MeshProtocolKind.Unknown;
                OnPropertyChanged(nameof(ActiveMeshProtocol));
                OnPropertyChanged(nameof(IsMeshCoreMode));
                OnPropertyChanged(nameof(IsMeshtasticMode));
                OnPropertyChanged(nameof(CanUseExternalFeeds));
                OnPropertyChanged(nameof(CanUseAprsGateway));
                OnPropertyChanged(nameof(CanUseMeshtasticMqtt));
                ApplyExternalFeedRuntimeState();
            }

            var loc = LocalizationService.Instance;
            ConnectionStateText = args.NewState switch
            {
                ConnectionState.Connecting => loc.GetString("Status.Connection.Connecting"),
                ConnectionState.Handshaking => loc.GetString("Status.Connection.Handshaking"),
                ConnectionState.Ready => loc.GetString("Status.Connection.Ready"),
                ConnectionState.Error => loc.GetString("Status.Connection.Error"),
                ConnectionState.Reconnecting => loc.GetString("Status.Connection.Reconnecting"),
                _ => loc.GetString("Status.Connection.Disconnected"),
            };
            SetLastError(args.Reason ?? string.Empty);
            ConnectCommand.NotifyCanExecuteChanged();
            DisconnectCommand.NotifyCanExecuteChanged();
            SendCommand.NotifyCanExecuteChanged();
            RetryCommand.NotifyCanExecuteChanged();
            QuickSendCommand.NotifyCanExecuteChanged();
            SetTargetToSelectedSubjectCommand.NotifyCanExecuteChanged();
            OnPropertyChanged(nameof(SupportsTeamAppPosting));
        });
    }

    private void OnMessageAdded(object? sender, MessageEntry entry)
    {
        Dispatcher.UIThread.Post(() => ApplyMessageAdded(entry, MapSampleSource.Local));
    }

    private void OnMqttMessageReceived(object? sender, MessageEntry entry)
    {
        if (OfflineMode)
            return;

        Dispatcher.UIThread.Post(() => ApplyMessageAdded(entry, MapSampleSource.Mqtt));
    }

    private void ApplyMessageAdded(MessageEntry entry, MapSampleSource source)
    {
        var displayEntry = EnrichMessageForPreview(entry);
        var vm = new MessageItemViewModel(displayEntry, JumpToMessageLocation);
        if (entry.FromId.HasValue)
        {
            vm.From = ResolvePeerLabel(entry.FromId.Value);
        }
        if (entry.Direction == MessageDirection.Outgoing && entry.ToId.HasValue)
        {
            vm.To = ResolvePeerLabel(entry.ToId.Value);
        }
        Messages.Add(vm);
        if (SelectedMessage is null || SelectedMessage == Messages.LastOrDefault())
        {
            SelectedMessage = vm;
        }
        var conversation = UpsertConversation(entry);
        if (entry.Direction == MessageDirection.Incoming)
        {
            var isActive = SelectedTabIndex == ChatTabIndex &&
                           SelectedConversation is not null &&
                           SelectedConversation.Key == conversation.Key;
            if (!isActive)
            {
                conversation.UnreadCount++;
                RecalculateUnreadCount();
            }
        }
        RefreshConversationMessages();
        if (entry.Latitude.HasValue && entry.Longitude.HasValue)
        {
            Map.AddPoint(entry.FromId ?? entry.ToId, entry.Latitude.Value, entry.Longitude.Value, source);
        }
    }

    private void OnMessageUpdated(object? sender, MessageEntry entry)
    {
        Dispatcher.UIThread.Post(() =>
        {
            var vm = Messages.FirstOrDefault(m => m.Seq == entry.Seq);
            if (vm != null)
                vm.UpdateFrom(EnrichMessageForPreview(entry));
            UpsertConversation(entry);
            RefreshConversationMessages();
            RetryCommand.NotifyCanExecuteChanged();
        });
    }

    private void JumpToMessageLocation(MessageItemViewModel message)
    {
        if (!message.HasLocation || !message.Latitude.HasValue || !message.Longitude.HasValue)
            return;

        SelectedTabIndex = DashboardTabIndex;
        Map.FocusOn(message.Latitude.Value, message.Longitude.Value, minZoomLevel: 13);
    }

    private MessageEntry EnrichMessageForPreview(MessageEntry entry)
    {
        if (entry.Latitude.HasValue && entry.Longitude.HasValue)
            return entry;
        if (!LooksLikeLocationShareMessage(entry.Text))
            return entry;

        var candidateId = entry.Direction == MessageDirection.Outgoing
            ? entry.ToId ?? entry.FromId
            : entry.FromId ?? entry.ToId;
        if (!candidateId.HasValue)
            return entry;

        var subject = Subjects.FirstOrDefault(s => s.Id == candidateId.Value);
        if (subject?.Latitude is not double lat || subject.Longitude is not double lon)
            return entry;

        return entry with
        {
            Latitude = lat,
            Longitude = lon,
        };
    }

    private static uint? ResolveLocationPreviewCandidateNode(MessageItemViewModel message)
    {
        return message.Direction == MessageDirection.Outgoing
            ? message.ToId ?? message.FromId
            : message.FromId ?? message.ToId;
    }

    private void BackfillLocationPreviewForNode(uint nodeId, double latitude, double longitude)
    {
        foreach (var message in Messages)
        {
            if (message.HasLocation || !message.ShowLocationPreview)
                continue;

            var candidate = ResolveLocationPreviewCandidateNode(message);
            if (!candidate.HasValue || candidate.Value != nodeId)
                continue;

            message.ApplyLocation(latitude, longitude);
        }
    }

    private static bool LooksLikeLocationShareMessage(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var trimmed = text.Trim();
        var lower = trimmed.ToLowerInvariant();
        foreach (var keyword in LocationMessageKeywords)
        {
            if (keyword.Any(ch => ch > 127))
            {
                if (trimmed.Contains(keyword, StringComparison.Ordinal))
                    return true;
                continue;
            }

            if (lower.Contains(keyword, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    private void OnDeviceInfo(object? sender, DeviceInfo info)
    {
        Dispatcher.UIThread.Post(() =>
        {
            _lastDeviceInfo = info;
            var loc = LocalizationService.Instance;
            DeviceInfo = loc.Format("Status.Device.Info", info.Model, info.FirmwareVersion, info.ProtocolVersion);
            CapabilitiesInfo = loc.Format("Status.Device.Capabilities", info.Capabilities.MaxFrameLength, info.Capabilities.CapabilitiesMask);
            Config.ApplyCapabilities(info.Capabilities);
            OnPropertyChanged(nameof(SupportsTeamAppPosting));
        });
    }

    private void OnStatusUpdated(object? sender, StatusInfo info)
    {
        Dispatcher.UIThread.Post(() =>
        {
            _lastStatusInfo = info;
            var protocolChanged = _activeMeshProtocol != info.MeshProtocol;
            _activeMeshProtocol = info.MeshProtocol;
            var loc = LocalizationService.Instance;
            var batteryText = info.BatteryPercent.HasValue ? $"{info.BatteryPercent}%" : loc.GetString("Common.Unknown");
            var chargingText = info.IsCharging ? loc.GetString("Common.Yes") : loc.GetString("Common.No");
            var dutyText = info.DutyCycleEnabled ? loc.GetString("Common.On") : loc.GetString("Common.Off");
            var protocolTag = GetActiveMeshProtocolTag();
            StatusPanel = loc.Format("Status.Device.Panel", batteryText, chargingText, info.LinkState, protocolTag, info.Channel, dutyText, info.LastError);
            if (protocolChanged)
            {
                OnPropertyChanged(nameof(ActiveMeshProtocol));
                OnPropertyChanged(nameof(IsMeshCoreMode));
                OnPropertyChanged(nameof(IsMeshtasticMode));
                OnPropertyChanged(nameof(CanUseExternalFeeds));
                OnPropertyChanged(nameof(CanUseAprsGateway));
                OnPropertyChanged(nameof(CanUseMeshtasticMqtt));
                ApplyExternalFeedRuntimeState();
                RefreshConversationMessages();
            }
        });
    }

    private void OnAprsStatusChanged(object? sender, AprsIsStatus status)
    {
        Dispatcher.UIThread.Post(() =>
        {
            _lastAprsStatus = status;
            var loc = LocalizationService.Instance;
            AprsConnectionText = status.State switch
            {
                AprsIsConnectionState.Connected => loc.GetString("Status.Aprs.Connected"),
                AprsIsConnectionState.Connecting => loc.GetString("Status.Aprs.Connecting"),
                AprsIsConnectionState.Disabled => string.IsNullOrWhiteSpace(status.Message)
                    ? loc.GetString("Status.Aprs.Disabled")
                    : loc.Format("Status.Aprs.DisabledWithMessage", status.Message),
                AprsIsConnectionState.Error => loc.Format("Status.Aprs.Error", status.Message),
                _ => loc.GetString("Status.Aprs.Disconnected"),
            };
            AprsConnectionColor = status.State switch
            {
                AprsIsConnectionState.Connected => "#22C55E",
                AprsIsConnectionState.Connecting => "#F59E0B",
                AprsIsConnectionState.Error => "#EF4444",
                AprsIsConnectionState.Disabled => "#9AA3AE",
                _ => "#9AA3AE",
            };
        });
    }

    private void OnAprsStatsChanged(object? sender, AprsGatewayStats stats)
    {
        Dispatcher.UIThread.Post(() =>
        {
            _lastAprsStats = stats;
            AprsStatsText = LocalizationService.Instance.Format(
                "Status.Aprs.Stats",
                stats.Sent,
                stats.Dropped,
                stats.DedupeHits,
                stats.RateLimited,
                stats.Errors);
        });
    }

    private void OnGpsUpdated(object? sender, GpsEvent gps)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (gps.Latitude.HasValue && gps.Longitude.HasValue)
            {
                Map.AddPoint(_selfNodeId, gps.Latitude.Value, gps.Longitude.Value);
            }
        });
    }

    private async Task SendTeamCommandAsync(TeamCommandType type)
    {
        if (!IsConnected)
        {
            SetLastErrorLocalized("Error.DeviceNotConnected");
            return;
        }

        var targetLat = SelectedTacticalEvent?.Latitude ?? SelectedSubject?.Latitude;
        var targetLon = SelectedTacticalEvent?.Longitude ?? SelectedSubject?.Longitude;
        if ((type == TeamCommandType.RallyTo || type == TeamCommandType.MoveTo) &&
            (!targetLat.HasValue || !targetLon.HasValue))
        {
            SetLastErrorLocalized("Error.MissingTargetLocation");
            return;
        }

        var toId = SelectedSubject?.Id;
        var loc = LocalizationService.Instance;
        var commandLabel = type switch
        {
            TeamCommandType.RallyTo => loc.GetString("Ui.Dashboard.Command.RallyTo"),
            TeamCommandType.MoveTo => loc.GetString("Ui.Dashboard.Command.MoveTo"),
            TeamCommandType.Hold => loc.GetString("Ui.Dashboard.Command.Hold"),
            _ => type.ToString(),
        };
        var title = loc.Format("Command.DispatchTitle", commandLabel);
        var detail = loc.GetString("Command.Sending");
        var ev = new TacticalEvent(
            DateTimeOffset.UtcNow,
            TacticalRules.GetDefaultSeverity(TacticalEventKind.CommandIssued),
            TacticalEventKind.CommandIssued,
            title,
            detail,
            toId,
            toId.HasValue ? $"0x{toId:X8}" : null,
            targetLat,
            targetLon);
        var vm = new TacticalEventViewModel(ev);
        ApplySeverityOverride(vm);
        AddTacticalEvent(vm);

        try
        {
            var request = new TeamCommandRequest
            {
                CommandType = type,
                Latitude = targetLat ?? 0,
                Longitude = targetLon ?? 0,
                RadiusMeters = (ushort)Math.Clamp(CommandRadiusMeters, 0, 5000),
                Priority = (byte)Math.Clamp(CommandPriority, 0, 255),
                Note = CommandNote,
                To = toId,
                Channel = (byte)Math.Clamp(CommandChannel, 0, 255),
            };

            var result = await _client.SendTeamCommandAsync(request, CancellationToken.None);
            if (result == HostLinkErrorCode.Ok)
            {
                vm.Detail = loc.GetString("Command.Received");
            }
            else
            {
                vm.Detail = loc.Format("Command.Failed", result);
                vm.ApplySeverity(TacticalSeverity.Warning);
            }
        }
        catch (Exception ex)
        {
            vm.Detail = loc.Format("Command.Exception", ex.Message);
            vm.ApplySeverity(TacticalSeverity.Warning);
        }
    }

    public async Task SendTeamLocationPostAsync(TeamLocationSource source, double latitude, double longitude)
    {
        if (!IsConnected)
        {
            SetLastErrorLocalized("Error.DeviceNotConnected");
            return;
        }

        if (!HasTeams)
        {
            SetLastErrorLocalized("Error.TeamPosition.NoTeam");
            return;
        }

        var loc = LocalizationService.Instance;
        var markerName = ResolveTeamLocationSourceDisplayName(loc, source, (byte)source);
        var title = loc.Format("TeamPosition.DispatchTitle", markerName);
        var vm = new TacticalEventViewModel(new TacticalEvent(
            DateTimeOffset.UtcNow,
            TacticalRules.GetDefaultSeverity(TacticalEventKind.ChatLocation),
            TacticalEventKind.ChatLocation,
            title,
            loc.GetString("TeamPosition.Sending"),
            SelectedSubject?.Id,
            SelectedSubject is null ? null : $"0x{SelectedSubject.Id:X8}",
            latitude,
            longitude));
        ApplySeverityOverride(vm);
        AddTacticalEvent(vm);

        try
        {
            var request = new TeamLocationPostRequest
            {
                Source = source,
                Latitude = latitude,
                Longitude = longitude,
                AltitudeMeters = null,
                AccuracyMeters = 0,
                Label = markerName,
                To = null,
                Channel = (byte)Math.Clamp(CommandChannel, 0, 255),
            };

            var result = await _client.SendTeamLocationAsync(request, CancellationToken.None);
            if (result == HostLinkErrorCode.Ok)
            {
                vm.Detail = loc.GetString("TeamPosition.Received");
            }
            else
            {
                vm.Detail = loc.Format("TeamPosition.Failed", result);
                vm.ApplySeverity(TacticalSeverity.Warning);
            }
        }
        catch (Exception ex)
        {
            vm.Detail = loc.Format("TeamPosition.Exception", ex.Message);
            vm.ApplySeverity(TacticalSeverity.Warning);
        }
    }

    private void OnPositionUpdated(object? sender, PositionUpdate update)
    {
        Dispatcher.UIThread.Post(() => ApplyPositionUpdate(update, MapSampleSource.Local));
    }

    private void OnMqttPositionReceived(object? sender, PositionUpdate update)
    {
        if (OfflineMode)
            return;

        Dispatcher.UIThread.Post(() => ApplyPositionUpdate(update, MapSampleSource.Mqtt));
    }

    private void ApplyPositionUpdate(PositionUpdate update, MapSampleSource source)
    {
        var normalizedId = NormalizeNodeId(update.SourceId);
        if (update.Source == PositionSource.TeamWaypointApp ||
            (update.Source == PositionSource.TeamChatLocation && update.TeamLocationMarkerRaw.GetValueOrDefault() > 0))
        {
            var markerLabel = update.Source == PositionSource.TeamWaypointApp
                ? update.Label
                : BuildTeamLocationWaypointLabel(update);
            var pulseDuration = update.Source == PositionSource.TeamChatLocation &&
                                update.TeamLocationMarkerRaw.GetValueOrDefault() > 0
                ? TimeSpan.FromSeconds(10)
                : (TimeSpan?)null;
            Map.AddWaypoint(
                normalizedId,
                update.Latitude,
                update.Longitude,
                markerLabel,
                source,
                pulseDuration,
                update.TeamLocationMarker);
        }
        else
        {
            Map.AddPoint(normalizedId, update.Latitude, update.Longitude, source);
        }
        if (normalizedId is null)
            return;

        var sourceId = normalizedId.Value;
        var subject = Subjects.FirstOrDefault(s => s.Id == sourceId);
        var created = false;
        if (subject is null)
        {
            subject = new SubjectViewModel(sourceId);
            Subjects.Add(subject);
            EnsureSubjectTracked(subject);
            created = true;
        }
        subject.LastSeen = update.Timestamp;
        subject.Latitude = update.Latitude;
        subject.Longitude = update.Longitude;
        subject.UpdateStatus(ComputeStatus(update.Timestamp));
        BackfillLocationPreviewForNode(sourceId, update.Latitude, update.Longitude);
        if (created)
        {
            RebuildTeamLists();
        }
    }

    private string BuildTeamLocationWaypointLabel(PositionUpdate update)
    {
        var loc = LocalizationService.Instance;
        var markerText = ResolveTeamLocationSourceDisplayName(loc, update.TeamLocationMarker, update.TeamLocationMarkerRaw);
        var tsText = update.Timestamp.ToLocalTime().ToString("HH:mm");
        var sourceText = $"0x{update.SourceId:X8}";
        if (string.IsNullOrWhiteSpace(update.Label))
            return $"{markerText} · {sourceText} · {tsText}";

        var trimmed = update.Label.Trim();
        if (string.Equals(trimmed, markerText, StringComparison.OrdinalIgnoreCase))
            return $"{markerText} · {sourceText} · {tsText}";
        return $"{markerText} · {trimmed} · {tsText}";
    }

    private static string ResolveTeamLocationSourceDisplayName(LocalizationService loc, TeamLocationSource? source, byte? raw)
    {
        if (!source.HasValue)
        {
            return raw.HasValue
                ? loc.Format("Ui.Dashboard.TeamPosition.Unknown", raw.Value)
                : loc.GetString("Ui.Dashboard.TeamPosition.None");
        }

        return source.Value switch
        {
            TeamLocationSource.None => loc.GetString("Ui.Dashboard.TeamPosition.None"),
            TeamLocationSource.AreaCleared => loc.GetString("Ui.Dashboard.TeamPosition.AreaCleared"),
            TeamLocationSource.BaseCamp => loc.GetString("Ui.Dashboard.TeamPosition.BaseCamp"),
            TeamLocationSource.GoodFind => loc.GetString("Ui.Dashboard.TeamPosition.GoodFind"),
            TeamLocationSource.Rally => loc.GetString("Ui.Dashboard.TeamPosition.Rally"),
            TeamLocationSource.Sos => loc.GetString("Ui.Dashboard.TeamPosition.Sos"),
            _ => raw.HasValue
                ? loc.Format("Ui.Dashboard.TeamPosition.Unknown", raw.Value)
                : loc.GetString("Ui.Dashboard.TeamPosition.None"),
        };
    }

    private void OnNodeInfoUpdated(object? sender, NodeInfoUpdate info)
    {
        Dispatcher.UIThread.Post(() => ApplyNodeInfoUpdate(info, MapSampleSource.Local));
    }

    private void OnMqttNodeInfoReceived(object? sender, NodeInfoUpdate info)
    {
        if (OfflineMode)
            return;

        Dispatcher.UIThread.Post(() => ApplyNodeInfoUpdate(info, MapSampleSource.Mqtt));
    }

    private void OnMqttTacticalEventReceived(object? sender, TacticalEvent ev)
    {
        if (OfflineMode)
            return;

        OnTacticalEventReceived(sender, ev);
    }

    private void ApplyNodeInfoUpdate(NodeInfoUpdate info, MapSampleSource source)
    {
        var normalizedId = NormalizeNodeId(info.NodeId);
        if (normalizedId is null)
            return;

        if (normalizedId.Value != info.NodeId)
        {
            info = info with { NodeId = normalizedId.Value };
        }

        var subject = Subjects.FirstOrDefault(s => s.Id == info.NodeId);
        var created = false;
        if (subject is null)
        {
            subject = new SubjectViewModel(info.NodeId);
            Subjects.Add(subject);
            EnsureSubjectTracked(subject);
            created = true;
        }

        subject.ApplyNodeInfo(info);
        subject.LastSeen = info.LastHeard;
        subject.UpdateStatus(ComputeStatus(info.LastHeard));

        if (info.Latitude.HasValue && info.Longitude.HasValue)
        {
            subject.Latitude = info.Latitude;
            subject.Longitude = info.Longitude;
            Map.AddPoint(info.NodeId, info.Latitude.Value, info.Longitude.Value, source);
            BackfillLocationPreviewForNode(info.NodeId, info.Latitude.Value, info.Longitude.Value);
        }

        var label = ResolvePeerLabel(info.NodeId);
        foreach (var conv in Conversations.Where(c => c.PeerId == info.NodeId))
        {
            conv.UpdatePeerLabel(label);
        }

        foreach (var msg in Messages.Where(m => m.FromId == info.NodeId))
        {
            msg.From = label;
        }
        foreach (var msg in Messages.Where(m => m.Direction == MessageDirection.Outgoing && m.ToId == info.NodeId))
        {
            msg.To = label;
        }

        if (created)
        {
            RebuildTeamLists();
        }
    }

    private void OnTacticalEventReceived(object? sender, TacticalEvent ev)
    {
        Dispatcher.UIThread.Post(() =>
        {
            var vm = new TacticalEventViewModel(ev);
            ApplySeverityOverride(vm);
            AddTacticalEvent(vm);
            if (ev.SubjectId.HasValue)
            {
                var normalizedId = NormalizeNodeId(ev.SubjectId.Value);
                if (normalizedId is null)
                    return;

                var subject = Subjects.FirstOrDefault(s => s.Id == normalizedId.Value);
                if (subject is null)
                {
                    if (ev.Kind != TacticalEventKind.Telemetry)
                    {
                        subject = new SubjectViewModel(normalizedId.Value);
                        Subjects.Add(subject);
                        EnsureSubjectTracked(subject);
                    }
                }

                if (subject is not null)
                {
                    subject.LastSeen = ev.Timestamp;
                    subject.UpdateStatus(ComputeStatus(ev.Timestamp));
                    if (ev.Kind == TacticalEventKind.Telemetry)
                    {
                        subject.ApplyTelemetry(ev.Detail, ev.Timestamp);
                    }
                }
            }
        });
    }

    private static bool TryParseNodeId(string value, out uint result)
    {
        result = 0;
        if (string.IsNullOrWhiteSpace(value))
            return false;
        value = value.Trim();
        if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            return uint.TryParse(value[2..], System.Globalization.NumberStyles.HexNumber, null, out result);
        }
        return uint.TryParse(value, out result);
    }

    private ChannelOptionViewModel EnsureChannelOption(byte channelId)
    {
        var existing = Channels.FirstOrDefault(ch => ch.Id == channelId);
        if (existing is not null)
            return existing;

        var option = new ChannelOptionViewModel(channelId);
        var insertIndex = 0;
        while (insertIndex < Channels.Count && Channels[insertIndex].Id < channelId)
        {
            insertIndex++;
        }

        Channels.Insert(insertIndex, option);
        return option;
    }

    private ConversationItemViewModel UpsertConversation(MessageEntry entry)
    {
        EnsureChannelOption(entry.ChannelId);
        var protocolTag = entry.Protocol.ToShortTag();

        if (entry.IsTeamChat)
        {
            var teamKey = string.IsNullOrWhiteSpace(entry.TeamConversationKey)
                ? "DEFAULT"
                : entry.TeamConversationKey;
            var teamConversationId = $"{protocolTag}:TEAM:{teamKey}";
            var teamConversation = Conversations.FirstOrDefault(c => c.Key == teamConversationId);
            if (teamConversation is null)
            {
                teamConversation = new ConversationItemViewModel(
                    teamConversationId,
                    isBroadcast: false,
                    peerId: null,
                    channelId: entry.ChannelId,
                    protocol: entry.Protocol,
                    isTeamChat: true,
                    teamConversationKey: teamKey);
            }

            teamConversation.UpdateFrom(entry);
            MoveConversationToPreferredPosition(teamConversation);

            if (SelectedConversation is null)
            {
                SelectedConversation = teamConversation;
            }

            return teamConversation;
        }

        var isBroadcast = IsBroadcastDestination(entry.ToId);
        var peerId = isBroadcast
            ? (uint?)null
            : entry.Direction == MessageDirection.Outgoing ? entry.ToId : entry.FromId;
        var channelId = entry.ChannelId;
        var key = isBroadcast
            ? $"{protocolTag}:BROADCAST:{channelId}"
            : $"{protocolTag}:DM:{peerId?.ToString("X8")}";

        var existing = Conversations.FirstOrDefault(c => c.Key == key);
        if (existing is null)
        {
            existing = new ConversationItemViewModel(key, isBroadcast, peerId, channelId, protocol: entry.Protocol);
        }

        var label = peerId.HasValue ? ResolvePeerLabel(peerId.Value) : null;
        existing.UpdateFrom(entry, label);

        MoveConversationToPreferredPosition(existing);

        if (SelectedConversation is null)
        {
            SelectedConversation = existing;
        }

        return existing;
    }

    private void MoveConversationToPreferredPosition(ConversationItemViewModel conversation)
    {
        Conversations.Remove(conversation);
        var pinnedTeamCount = Conversations.Count(c => c.IsTeamChat);
        var insertIndex = conversation.IsTeamChat ? 0 : pinnedTeamCount;
        Conversations.Insert(insertIndex, conversation);
    }

    private void ClearConversationUnread(ConversationItemViewModel conversation)
    {
        if (conversation.UnreadCount == 0)
            return;
        conversation.UnreadCount = 0;
        RecalculateUnreadCount();
    }

    private void RecalculateUnreadCount()
    {
        UnreadChatCount = Conversations.Sum(c => c.UnreadCount);
    }

    private async Task LoadDeferredHistoryForTabAsync(int tabIndex)
    {
        try
        {
            if ((tabIndex == EventsTabIndex || tabIndex == ExportTabIndex) &&
                !_eventsHistoryLoadTriggered &&
                !_eventsHistoryLoadInProgress)
            {
                _eventsHistoryLoadInProgress = true;
                try
                {
                    await Events.EnsureOlderHistoryLoadedAsync(_sqliteStore, CancellationToken.None);
                    _eventsHistoryLoadTriggered = true;
                }
                finally
                {
                    _eventsHistoryLoadInProgress = false;
                }
            }

            if ((tabIndex == LogsTabIndex || tabIndex == ExportTabIndex) &&
                !_logsHistoryLoadTriggered &&
                !_logsHistoryLoadInProgress)
            {
                _logsHistoryLoadInProgress = true;
                try
                {
                    await Logs.EnsureOlderHistoryLoadedAsync(_sqliteStore, CancellationToken.None);
                    _logsHistoryLoadTriggered = true;
                }
                finally
                {
                    _logsHistoryLoadInProgress = false;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load deferred history for tab {TabIndex}", tabIndex);
        }
    }

    private void RefreshConversationMessages()
    {
        FilteredMessages.Clear();

        IEnumerable<MessageItemViewModel> source = Messages;
        if (SelectedConversation is not null)
        {
            source = Messages.Where(m => MatchesConversation(m, SelectedConversation));
        }

        foreach (var msg in source)
            FilteredMessages.Add(msg);

        if (SelectedMessage is null || !FilteredMessages.Contains(SelectedMessage))
        {
            SelectedMessage = FilteredMessages.LastOrDefault();
        }
    }

    private void LoadHistoryFromSession()
    {
        using var _ = Map.BeginBulkUpdate();

        var nodeInfos = _sessionStore.SnapshotNodeInfos()
            .OrderBy(n => n.LastHeard)
            .ToList();
        foreach (var info in nodeInfos)
        {
            var normalizedId = NormalizeNodeId(info.NodeId);
            if (normalizedId is null)
                continue;

            var normalizedInfo = normalizedId.Value == info.NodeId ? info : info with { NodeId = normalizedId.Value };
            var subject = Subjects.FirstOrDefault(s => s.Id == normalizedInfo.NodeId);
            if (subject is null)
            {
                subject = new SubjectViewModel(normalizedInfo.NodeId);
                Subjects.Add(subject);
                EnsureSubjectTracked(subject);
            }
            subject.ApplyNodeInfo(normalizedInfo);
            subject.LastSeen = normalizedInfo.LastHeard;
            subject.UpdateStatus(ComputeStatus(normalizedInfo.LastHeard));
            if (normalizedInfo.Latitude.HasValue && normalizedInfo.Longitude.HasValue)
            {
                subject.Latitude = normalizedInfo.Latitude;
                subject.Longitude = normalizedInfo.Longitude;
                Map.AddPoint(normalizedInfo.NodeId, normalizedInfo.Latitude.Value, normalizedInfo.Longitude.Value);
            }
        }

        var messages = _sessionStore.SnapshotMessages()
            .OrderBy(m => m.Timestamp)
            .ToList();
        foreach (var entry in messages)
        {
            var displayEntry = EnrichMessageForPreview(entry);
            var vm = new MessageItemViewModel(displayEntry, JumpToMessageLocation);
            if (entry.FromId.HasValue)
            {
                vm.From = ResolvePeerLabel(entry.FromId.Value);
            }
            if (entry.Direction == MessageDirection.Outgoing && entry.ToId.HasValue)
            {
                vm.To = ResolvePeerLabel(entry.ToId.Value);
            }
            Messages.Add(vm);
            UpsertConversation(entry);
            if (entry.Latitude.HasValue && entry.Longitude.HasValue)
            {
                Map.AddPoint(entry.FromId ?? entry.ToId, entry.Latitude.Value, entry.Longitude.Value);
            }
        }

        if (Messages.Count > 0)
        {
            SelectedMessage = Messages.LastOrDefault();
        }

        var tacticalEvents = _sessionStore.SnapshotTacticalEvents()
            .OrderByDescending(e => e.Timestamp)
            .ToList();
        foreach (var ev in tacticalEvents)
        {
            var vm = new TacticalEventViewModel(ev);
            ApplySeverityOverride(vm);
            AddTacticalEvent(vm, appendToTail: true);
            if (ev.Kind == TacticalEventKind.Telemetry && ev.SubjectId.HasValue)
            {
                var subject = Subjects.FirstOrDefault(s => s.Id == ev.SubjectId.Value);
                if (subject is not null)
                {
                    subject.ApplyTelemetry(ev.Detail, ev.Timestamp);
                }
            }
        }

        var positions = _sessionStore.SnapshotPositions()
            .OrderBy(p => p.Timestamp)
            .ToList();
        foreach (var update in positions)
        {
            var normalizedId = NormalizeNodeId(update.SourceId);
            if (update.Source == PositionSource.TeamWaypointApp ||
                (update.Source == PositionSource.TeamChatLocation && update.TeamLocationMarkerRaw.GetValueOrDefault() > 0))
            {
                var markerLabel = update.Source == PositionSource.TeamWaypointApp
                    ? update.Label
                    : BuildTeamLocationWaypointLabel(update);
                Map.AddWaypoint(
                    normalizedId,
                    update.Latitude,
                    update.Longitude,
                    markerLabel,
                    teamLocationMarker: update.TeamLocationMarker);
            }
            else
            {
                Map.AddPoint(normalizedId, update.Latitude, update.Longitude);
            }
            if (normalizedId is null)
                continue;

            var sourceId = normalizedId.Value;
            var subject = Subjects.FirstOrDefault(s => s.Id == sourceId);
            if (subject is null)
            {
                subject = new SubjectViewModel(sourceId);
                Subjects.Add(subject);
                EnsureSubjectTracked(subject);
            }
            subject.LastSeen = update.Timestamp;
            subject.Latitude = update.Latitude;
            subject.Longitude = update.Longitude;
            subject.UpdateStatus(ComputeStatus(update.Timestamp));
            BackfillLocationPreviewForNode(sourceId, update.Latitude, update.Longitude);
        }

        RefreshConversationMessages();
        RebuildTeamLists();

        var teamState = _sessionStore.SnapshotTeamState();
        if (teamState is not null)
        {
            _lastTeamState = teamState;
            ApplyTeamState(teamState);
        }
    }

    private void RefreshLocalization()
    {
        Dispatcher.UIThread.Post(() =>
        {
            var loc = LocalizationService.Instance;
            ConnectionStateText = _client.ConnectionState switch
            {
                ConnectionState.Connecting => loc.GetString("Status.Connection.Connecting"),
                ConnectionState.Handshaking => loc.GetString("Status.Connection.Handshaking"),
                ConnectionState.Ready => loc.GetString("Status.Connection.Ready"),
                ConnectionState.Error => loc.GetString("Status.Connection.Error"),
                ConnectionState.Reconnecting => loc.GetString("Status.Connection.Reconnecting"),
                _ => loc.GetString("Status.Connection.Disconnected"),
            };

            if (_lastDeviceInfo is not null)
            {
                DeviceInfo = loc.Format("Status.Device.Info", _lastDeviceInfo.Model, _lastDeviceInfo.FirmwareVersion, _lastDeviceInfo.ProtocolVersion);
                CapabilitiesInfo = loc.Format("Status.Device.Capabilities", _lastDeviceInfo.Capabilities.MaxFrameLength, _lastDeviceInfo.Capabilities.CapabilitiesMask);
            }

            if (_lastStatusInfo is not null)
            {
                var batteryText = _lastStatusInfo.BatteryPercent.HasValue ? $"{_lastStatusInfo.BatteryPercent}%" : loc.GetString("Common.Unknown");
                var chargingText = _lastStatusInfo.IsCharging ? loc.GetString("Common.Yes") : loc.GetString("Common.No");
                var dutyText = _lastStatusInfo.DutyCycleEnabled ? loc.GetString("Common.On") : loc.GetString("Common.Off");
                var protocolTag = _lastStatusInfo.MeshProtocol.ToShortTag();
                StatusPanel = loc.Format("Status.Device.Panel", batteryText, chargingText, _lastStatusInfo.LinkState, protocolTag, _lastStatusInfo.Channel, dutyText, _lastStatusInfo.LastError);
            }

            if (_lastAprsStatus is not null)
            {
                AprsConnectionText = _lastAprsStatus.State switch
                {
                    AprsIsConnectionState.Connected => loc.GetString("Status.Aprs.Connected"),
                    AprsIsConnectionState.Connecting => loc.GetString("Status.Aprs.Connecting"),
                    AprsIsConnectionState.Disabled => string.IsNullOrWhiteSpace(_lastAprsStatus.Message)
                        ? loc.GetString("Status.Aprs.Disabled")
                        : loc.Format("Status.Aprs.DisabledWithMessage", _lastAprsStatus.Message),
                    AprsIsConnectionState.Error => loc.Format("Status.Aprs.Error", _lastAprsStatus.Message),
                    _ => loc.GetString("Status.Aprs.Disconnected"),
                };
            }
            else
            {
                AprsConnectionText = loc.GetString("Status.Aprs.Disconnected");
            }

            if (_lastAprsStats is not null)
            {
                AprsStatsText = loc.Format(
                    "Status.Aprs.Stats",
                    _lastAprsStats.Sent,
                    _lastAprsStats.Dropped,
                    _lastAprsStats.DedupeHits,
                    _lastAprsStats.RateLimited,
                    _lastAprsStats.Errors);
            }

            foreach (var language in Languages)
            {
                language.RefreshLocalization();
            }
            foreach (var theme in Themes)
            {
                theme.RefreshLocalization();
            }
            foreach (var mapBaseLayer in MapBaseLayers)
            {
                mapBaseLayer.RefreshLocalization();
            }
            foreach (var port in Ports)
            {
                port.RefreshLocalization();
            }
            foreach (var channel in Channels)
            {
                channel.RefreshLocalization();
            }
            foreach (var conversation in Conversations)
            {
                conversation.RefreshLocalization();
            }
            foreach (var message in Messages)
            {
                message.RefreshLocalization();
            }
            foreach (var subject in Subjects)
            {
                subject.RefreshLocalization();
            }
            Events.RefreshLocalization();
            Map.RefreshLocalization();
            Config.RefreshLocalization();
            Propagation.RefreshLocalization();
            Logs.RefreshLocalization();
            Export.RefreshLocalization();

            if (_lastTeamState is not null)
            {
                ApplyTeamState(_lastTeamState);
            }

            var currentLanguage = Languages.FirstOrDefault(l => l.Culture.Name == loc.CurrentCulture.Name)
                ?? Languages.FirstOrDefault(l => l.Culture.TwoLetterISOLanguageName == loc.CurrentCulture.TwoLetterISOLanguageName);
            if (currentLanguage is not null && SelectedLanguage != currentLanguage)
            {
                SelectedLanguage = currentLanguage;
            }

            if (!string.IsNullOrWhiteSpace(_lastErrorKey))
            {
                LastError = _lastErrorArgs.Length == 0
                    ? LocalizationService.Instance.GetString(_lastErrorKey)
                    : LocalizationService.Instance.Format(_lastErrorKey, _lastErrorArgs);
            }

            if (!string.IsNullOrWhiteSpace(_earthdataStatusKey))
            {
                EarthdataStatusText = _earthdataStatusArgs.Length == 0
                    ? LocalizationService.Instance.GetString(_earthdataStatusKey)
                    : LocalizationService.Instance.Format(_earthdataStatusKey, _earthdataStatusArgs);
                if (!string.IsNullOrWhiteSpace(_earthdataStatusDetail))
                {
                    EarthdataStatusText = $"{EarthdataStatusText}\n{_earthdataStatusDetail}";
                }
            }
        });
    }

    private void OnTeamStateUpdated(object? sender, TeamStateEvent state)
    {
        _lastTeamState = state;
        _teamStateSeenInCurrentConnection = true;
        _logger.LogInformation(
            "Team state updated: flags=0x{Flags:X2}, keyId={KeyId}, lastEventSeq={LastEventSeq}, members={Members}, teamName={TeamName}",
            state.Flags,
            state.KeyId,
            state.LastEventSeq,
            state.Members.Count,
            state.TeamName);
        Dispatcher.UIThread.Post(() => ApplyTeamState(state));
    }

    private void OnTeamContextChanged(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            RebuildTeamLists();
        });
    }

    private void ApplyTeamState(TeamStateEvent state)
    {
        if (state.SelfId != 0)
        {
            _selfNodeId = state.SelfId;
        }

        var teamName = string.IsNullOrWhiteSpace(state.TeamName)
            ? LocalizationService.Instance.GetString("Status.Team.Untitled")
            : state.TeamName;
        var memberIds = new HashSet<uint>(state.Members
            .Select(m => m.NodeId == 0 && state.SelfId != 0 ? state.SelfId : m.NodeId)
            .Where(id => id != 0));

        foreach (var member in state.Members)
        {
            var nodeId = member.NodeId;
            if (nodeId == 0 && state.SelfId != 0)
            {
                nodeId = state.SelfId;
            }
            if (nodeId == 0)
                continue;

            var subject = Subjects.FirstOrDefault(s => s.Id == nodeId);
            if (subject is null)
            {
                subject = new SubjectViewModel(nodeId);
                Subjects.Add(subject);
                EnsureSubjectTracked(subject);
            }

            subject.TeamName = teamName;
            if (!string.IsNullOrWhiteSpace(member.Name) && string.IsNullOrWhiteSpace(subject.ShortName))
            {
                subject.ShortName = member.Name;
            }

            if (state.LastUpdateSeconds > 0 && member.LastSeenSeconds > 0 && state.LastUpdateSeconds >= member.LastSeenSeconds)
            {
                var delta = state.LastUpdateSeconds - member.LastSeenSeconds;
                var seenAt = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(delta);
                subject.LastSeen = seenAt;
                subject.UpdateStatus(ComputeStatus(seenAt));
            }
            else if (member.Online)
            {
                subject.LastSeen = DateTimeOffset.UtcNow;
                subject.UpdateStatus(ComputeStatus(subject.LastSeen));
            }
        }

        foreach (var subject in Subjects)
        {
            if (subject.TeamName == teamName && !memberIds.Contains(subject.Id))
            {
                subject.TeamName = string.Empty;
            }
        }

        RebuildTeamLists();
    }

    private uint? NormalizeNodeId(uint nodeId)
    {
        if (nodeId != 0)
            return nodeId;
        if (_selfNodeId.HasValue && _selfNodeId.Value != 0)
            return _selfNodeId.Value;
        return null;
    }

    public void SelectSubjectByNodeId(uint nodeId, bool switchToChatTab = false)
    {
        var normalizedId = NormalizeNodeId(nodeId);
        if (normalizedId is null)
            return;

        var subject = Subjects.FirstOrDefault(s => s.Id == normalizedId.Value);
        var created = false;
        if (subject is null)
        {
            subject = new SubjectViewModel(normalizedId.Value);
            Subjects.Add(subject);
            EnsureSubjectTracked(subject);
            created = true;
        }

        SelectedSubject = subject;
        if (switchToChatTab)
        {
            SelectedTabIndex = ChatTabIndex;
        }

        if (created)
        {
            RebuildTeamLists();
        }
    }

    public void StartChatWithSubject(SubjectViewModel? subject)
    {
        if (subject is null || subject.Id == 0)
            return;

        var existing = Subjects.FirstOrDefault(s => s.Id == subject.Id);
        if (existing is null)
        {
            existing = subject;
            Subjects.Add(existing);
            EnsureSubjectTracked(existing);
            RebuildTeamLists();
        }

        SelectedSubject = existing;
        SetTargetToSelectedSubject();
        SelectedTabIndex = ChatTabIndex;
    }

    private static bool MatchesConversation(MessageItemViewModel message, ConversationItemViewModel conversation)
    {
        if (message.Protocol != conversation.Protocol)
            return false;

        if (conversation.IsTeamChat)
        {
            var teamKey = string.IsNullOrWhiteSpace(message.TeamConversationKey)
                ? "DEFAULT"
                : message.TeamConversationKey;
            return message.IsTeamChat &&
                   string.Equals(teamKey, conversation.TeamConversationKey, StringComparison.Ordinal);
        }

        if (conversation.IsBroadcast)
        {
            return message.IsBroadcast && message.ChannelId == conversation.ChannelId;
        }

        if (!conversation.PeerId.HasValue)
            return false;

        var peerId = conversation.PeerId.Value;
        return message.ChannelId == conversation.ChannelId &&
               (message.FromId == peerId || message.ToId == peerId);
    }

    private static bool IsBroadcastDestination(uint? toId)
    {
        return !toId.HasValue || toId.Value == 0 || toId.Value == uint.MaxValue;
    }

    private string ResolvePeerLabel(uint peerId)
    {
        var subject = Subjects.FirstOrDefault(s => s.Id == peerId);
        return subject?.DisplayName ?? $"0x{peerId:X8}";
    }

    private async Task AutoScanAsync()
    {
        if (!AutoConnectOnDetect || UseReplay || Firmware.Reserved || SelectedTabIndex == DeviceToolsTabIndex)
            return;

        await RefreshPortsAsync();

        if (_autoConnectBusy || Firmware.Reserved || SelectedTabIndex == DeviceToolsTabIndex)
            return;

        if (_client.ConnectionState is ConnectionState.Connecting or ConnectionState.Handshaking or ConnectionState.Ready or ConnectionState.Reconnecting)
            return;

        var now = DateTimeOffset.UtcNow;
        if (now - _lastAutoConnectAttempt < TimeSpan.FromSeconds(3))
            return;

        var candidates = Ports.Where(p => !ReservedForCompanion(p.PortName)).ToArray();
        var target = candidates.FirstOrDefault(p => string.Equals(p.PortName, _lastHotplugPortName, StringComparison.OrdinalIgnoreCase))
            ?? candidates.FirstOrDefault(p => string.Equals(p.PortName, _settings.LastPort, StringComparison.OrdinalIgnoreCase))
            ?? candidates.FirstOrDefault(p => p == SelectedPort)
            ?? candidates.FirstOrDefault();
        if (target is null)
            return;

        SelectedPort = target;
        _autoConnectBusy = true;
        _lastAutoConnectAttempt = now;
        try
        {
            await ConnectAsync();
        }
        catch
        {
            // ConnectAsync already sets LastError.
        }
        finally
        {
            _autoConnectBusy = false;
        }
    }

    private static bool IsLikelyExternalSerialPort(string portName)
    {
        if (string.IsNullOrWhiteSpace(portName))
            return false;

        var name = portName.ToLowerInvariant();
        if (name.Contains("bluetooth-incoming-port", StringComparison.Ordinal) || name.EndsWith(".blth", StringComparison.Ordinal))
            return false;

        return name.Contains("usb", StringComparison.Ordinal) ||
               name.Contains("serial", StringComparison.Ordinal) ||
               name.Contains("uart", StringComparison.Ordinal) ||
               name.Contains("acm", StringComparison.Ordinal);
    }

    private static bool ParseEnvironmentFlag(string name, bool defaultValue)
    {
        var value = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(value))
            return defaultValue;
        if (bool.TryParse(value, out var parsed))
            return parsed;

        return value.Trim() switch
        {
            "1" => true,
            "yes" => true,
            "on" => true,
            "0" => false,
            "no" => false,
            "off" => false,
            _ => defaultValue,
        };
    }

    private void LoadSeverityRules(Dictionary<TacticalEventKind, TacticalSeverity> overrides)
    {
        SeverityRules.Clear();
        foreach (var kind in Enum.GetValues<TacticalEventKind>())
        {
            var severity = overrides.TryGetValue(kind, out var overrideSeverity)
                ? overrideSeverity
                : TacticalRules.GetDefaultSeverity(kind);
            var rule = new SeverityRuleViewModel(kind, severity);
            rule.PropertyChanged += (_, _) =>
            {
                ApplySeverityOverrides(kind, rule.Severity);
                ScheduleSettingsSave();
            };
            SeverityRules.Add(rule);
        }
    }

    private void OnSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(e.PropertyName))
            return;
        if (AutoSaveProperties.Contains(e.PropertyName))
        {
            ScheduleSettingsSave();
        }
    }

    private void OnMapPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(e.PropertyName))
            return;

        if (string.Equals(e.PropertyName, nameof(MapViewModel.HasOfflineCacheSelection), StringComparison.Ordinal) ||
            string.Equals(e.PropertyName, nameof(MapViewModel.IsOfflineCacheRunning), StringComparison.Ordinal))
        {
            SaveOfflineCacheRegionCommand.NotifyCanExecuteChanged();
            ApplyOfflineCacheRegionCommand.NotifyCanExecuteChanged();
            NotifyOfflineCacheBuildAvailabilityChanged();
        }
    }

    private void ApplySeverityOverrides(TacticalEventKind kind, TacticalSeverity severity)
    {
        foreach (var ev in _allTacticalEvents.Where(e => e.Kind == kind))
        {
            ev.ApplySeverity(severity);
        }
    }

    private void AddTacticalEvent(TacticalEventViewModel ev, bool appendToTail = false)
    {
        if (appendToTail)
        {
            _allTacticalEvents.Add(ev);
            if (MatchesTacticalEventFilter(ev))
                TacticalEvents.Add(ev);
        }
        else
        {
            _allTacticalEvents.Insert(0, ev);
            if (MatchesTacticalEventFilter(ev))
                TacticalEvents.Insert(0, ev);
        }
    }

    private void ApplyTacticalEventFilters()
    {
        TacticalEvents.Clear();
        foreach (var ev in _allTacticalEvents)
        {
            if (MatchesTacticalEventFilter(ev))
            {
                TacticalEvents.Add(ev);
            }
        }

        if (SelectedTacticalEvent is not null && !TacticalEvents.Contains(SelectedTacticalEvent))
        {
            SelectedTacticalEvent = TacticalEvents.FirstOrDefault();
        }
    }

    private bool MatchesTacticalEventFilter(TacticalEventViewModel ev)
    {
        if (!ShowTeamEventsOnly)
            return true;

        return IsTeamTacticalKind(ev.Kind);
    }

    private static bool IsTeamTacticalKind(TacticalEventKind kind)
    {
        return kind == TacticalEventKind.ChatText ||
               kind == TacticalEventKind.ChatLocation ||
               kind == TacticalEventKind.CommandIssued ||
               kind == TacticalEventKind.TrackUpdate ||
               kind == TacticalEventKind.TeamMgmt ||
               kind == TacticalEventKind.PositionUpdate ||
               kind == TacticalEventKind.Waypoint;
    }

    private void ApplySeverityOverride(TacticalEventViewModel ev)
    {
        var rule = SeverityRules.FirstOrDefault(r => r.Kind == ev.Kind);
        if (rule is not null)
        {
            ev.ApplySeverity(rule.Severity);
        }
    }

    private void RefreshSubjectStatuses()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var subject in Subjects)
        {
            subject.UpdateStatus(ComputeStatus(subject.LastSeen, now));
        }
    }

    private LinkStatus ComputeStatus(DateTimeOffset lastSeen)
    {
        return ComputeStatus(lastSeen, DateTimeOffset.UtcNow);
    }

    private LinkStatus ComputeStatus(DateTimeOffset lastSeen, DateTimeOffset now)
    {
        var age = now - lastSeen;
        if (age <= TimeSpan.FromSeconds(OnlineThresholdSeconds))
            return LinkStatus.Online;
        if (age <= TimeSpan.FromSeconds(WeakThresholdSeconds))
            return LinkStatus.Weak;
        return LinkStatus.Offline;
    }

    private void EnsureSubjectTracked(SubjectViewModel subject)
    {
        if (_subjectListeners.Add(subject.Id))
        {
            subject.PropertyChanged += OnSubjectPropertyChanged;
        }
    }

    private void OnSubjectPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SubjectViewModel.TeamName))
        {
            RebuildTeamLists();
        }
    }

    private void RebuildTeamLists()
    {
        Teams.Clear();
        UngroupedSubjects.Clear();

        var grouped = Subjects
            .Where(s => !string.IsNullOrWhiteSpace(s.TeamName))
            .GroupBy(s => s.TeamName!.Trim(), StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase);

        foreach (var group in grouped)
        {
            var members = group.OrderBy(s => s.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
            Teams.Add(new TeamGroupViewModel(group.Key, members, SelectedSubject));
        }

        if (Teams.Count == 0 && HasAnyTeamSignal())
        {
            var fallbackName = _lastTeamState is not null
                ? ResolveDisplayTeamName(_lastTeamState)
                : LocalizationService.Instance.GetString("Status.Team.Untitled");
            Teams.Add(new TeamGroupViewModel(fallbackName, Array.Empty<SubjectViewModel>(), SelectedSubject));
        }

        foreach (var subject in Subjects.Where(s => string.IsNullOrWhiteSpace(s.TeamName))
                     .OrderBy(s => s.DisplayName, StringComparer.OrdinalIgnoreCase))
        {
            UngroupedSubjects.Add(subject);
        }

        OnPropertyChanged(nameof(HasTeams));
        OnPropertyChanged(nameof(HasNoTeams));
    }

    private bool HasAnyTeamSignal()
    {
        return IsInTeamMode(_lastTeamState) || _client.HasTeamContext;
    }

    private bool IsConfirmedNotInTeam()
    {
        return !IsConnected &&
               !HasAnyTeamSignal() &&
               _teamStateSeenInCurrentConnection &&
               _lastTeamState is not null &&
               !IsInTeamMode(_lastTeamState);
    }

    private static bool IsInTeamMode(TeamStateEvent? state)
    {
        if (state is null)
            return false;
        var flags = state.Flags;
        if ((flags & TeamStateFlagInTeam) != 0)
            return true;
        if ((flags & TeamStateFlagPendingJoin) != 0)
            return true;
        if ((flags & TeamStateFlagHasTeamId) != 0)
            return true;
        if (!string.IsNullOrWhiteSpace(state.TeamName))
            return true;
        if (state.KeyId != 0)
            return true;
        if (state.LastEventSeq != 0)
            return true;
        return state.TeamId.Any(b => b != 0);
    }

    private static string ResolveDisplayTeamName(TeamStateEvent state)
    {
        if (!string.IsNullOrWhiteSpace(state.TeamName))
            return state.TeamName;
        return LocalizationService.Instance.GetString("Status.Team.Untitled");
    }
}
