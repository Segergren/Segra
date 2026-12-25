using Serilog;
using Segra.Backend.App;
using Segra.Backend.Platform;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Segra.Backend.Core.Models
{
    internal class Settings
    {
        // Declared before _instance so this list exists by the time `new Settings()` runs
        // its field initializers (static fields initialize in source order).
        public static readonly List<string> KnownMenuItemIds = new List<string>
        {
            "Full Sessions",
            "Replay Buffer",
            "Clips",
            "Highlights",
            "Settings"
        };

        private static Settings _instance = new Settings();
        public static Settings Instance => _instance;
        public bool _isBulkUpdating = false;

        // On Linux, MyVideos is "" when ~/Videos doesn't exist. Runs during Settings init, so it must not throw.
        public static string DefaultContentFolder()
        {
            string videos;
            try
            {
                videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos, Environment.SpecialFolderOption.Create);
            }
            catch (Exception)
            {
                videos = "";
            }
            if (string.IsNullOrEmpty(videos))
                videos = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Shared.PathUtils.Normalize(Path.Combine(videos, "Segra"));
        }

        private string _contentFolder = DefaultContentFolder();
        private string _cacheFolder = Shared.PathUtils.Normalize(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Segra"));
        private string _resolution = "1440p";
        private int _frameRate = 60;
        private bool _stretch4By3 = true;
        private bool _enableHdr = true;
        private GpuPriority _gpuPriority = GpuPriority.Realtime;
        private int _bitrate = 50;
        private int _minBitrate = 35;
        private int _maxBitrate = 70;
        private string _rateControl = "VBR";
        private int _crfValue = 23;
        private int _cqLevel = 20;
        private string _encoder = "gpu";
        private Codec? _codec = null; // Set in SelectDefaultCodec()
        private string? _selectedOBSVersion = null; // null means automatic (latest non-beta)
        private string? _hotkeyBrokerDeclinedVersion = null; // bundled broker version whose install was declined or failed
        private string? _pipeWireRestoreToken = null; // lets the Wayland screen-share portal skip its picker
        private bool _pendingOBSUpdate = false;
        private int _storageLimit = 100;
        private bool _unlimitedStorage = false;
        private bool _excludeClipsFromStorageLimit = false;
        private bool _gameSubfolders = true;
        private List<DeviceSetting> _inputDevices = new List<DeviceSetting>();
        private List<DeviceSetting> _outputDevices = new List<DeviceSetting>();
        private Display? _selectedDisplay = null;
        private WindowState? _lastWindowState = null;
        private bool _enableAi = true;
        private bool _autoGenerateHighlights = true;
        private double _highlightPaddingBefore = 4;
        private double _highlightPaddingAfter = 4;
        private bool _runOnStartup = false;
        private StartupWindowMode _startupWindowMode = StartupWindowMode.Minimized;
        // Linux has no tray, so closing to it left the app running with no visible way to quit
        private CloseButtonAction _closeButtonAction = OperatingSystem.IsWindows() ? CloseButtonAction.Minimize : CloseButtonAction.Exit;
        private bool _receiveBetaUpdates = false;
        private bool _airplaneMode = false;
        private RecordingMode _recordingMode = RecordingMode.Hybrid;
        private int _replayBufferDuration = 30;

        private int _replayClipAfterSeconds = 0;
        private int _replayBufferMaxSize = 1000;
        private bool _alwaysOnReplayBuffer = false;
        private bool _clearReplayBufferAfterSave = true;
        private List<Hotkey> _hotkeys;
        private List<GameSetting> _games = new List<GameSetting>();
        private bool _autoRecordGames = true;
        private Auth _auth = new Auth();
        private bool _clipClearSegmentsAfterCreatingClip = false;
        private bool _clipShowInBrowserAfterUpload = false;
        private string _clipEncoder = "cpu";
        private int _clipQualityCpu = 23; // CPU CRF: 17 (High) to 28 (Low)
        private int _clipQualityGpu = 23; // GPU (CQ/QP/ICQ): 0-1 (High) to 51 (Low)
        private string _clipCodec = "h264";
        private int _clipFps = 60; // 0 for 'Original'
        private string _clipAudioQuality = "128k";
        private string _clipPreset = "veryfast";
        private bool _clipKeepSeparateAudioTracks = false;
        private bool _clipStreamCopy = false;
        private List<int> _copyCompressSizesMb = new List<int> { 20, 50, 100, 500 };
        private float _soundEffectsVolume = 0.5f;
        private bool _showNewBadgeOnVideos = false;
        private bool _showGameBackground = true;
        private bool _showAudioWaveformInTimeline = true;
        private bool _showBookmarksInFullscreen = true;
        private bool _showVideoNavigation = false;
        private bool _showLiveSessionCard = true;
        private bool _enableSeparateAudioTracks = false;
        private AudioOutputMode _audioOutputMode = AudioOutputMode.All;
        private List<AppAudioCapture> _applicationAudioCaptures = new List<AppAudioCapture>();
        private string _videoQualityPreset = "high";
        private string _clipQualityPreset = "standard";
        private bool _confirmBeforeDeleting = false;
        private bool _removeOriginalAfterCompression = false;
        private bool _discardSessionsWithoutBookmarks = false;
        private GameIntegrations _gameIntegrations = new GameIntegrations();

        private List<MenuItemPreference> _menuItems = KnownMenuItemIds
            .Select(id => new MenuItemPreference { Id = id, Visible = true })
            .ToList();
        private string _defaultMenuItem = "Full Sessions";

        private static List<Hotkey> GetDefaultHotkeys()
        {
            return new List<Hotkey>
            {
                new Hotkey(new List<int> { 119 }, HotkeyAction.CreateBookmark, true), // 119 is F8
                new Hotkey(new List<int> { 120 }, HotkeyAction.ToggleRecording, true), // 120 is F9
                new Hotkey(new List<int> { 121 }, HotkeyAction.SaveReplayBuffer, true), // 121 is F10
                new Hotkey(new List<int> { 122 }, HotkeyAction.TogglePreview, true) // 122 is F11
            };
        }

        public Settings()
        {
            SetDefaultResolution();
            _hotkeys = GetDefaultHotkeys();
        }

        public void BeginBulkUpdate()
        {
            _isBulkUpdating = true;
        }

        public void EndBulkUpdateAndSaveSettings(bool force = false)
        {
            _isBulkUpdating = false;
            Log.Information("End bulk update");
            SendToFrontend("End bulk update");
            SettingsService.SaveSettings(force);
        }

        private void SendToFrontend(string cause)
        {
            if (!_isBulkUpdating)
            {
                _ = MessageService.SendSettingsToFrontend(cause);
            }
        }

        private void SetDefaultResolution()
        {
            int screenHeight = 1080; // Fallback value

            if (PlatformServices.Display != null &&
                PlatformServices.Display.GetPrimaryMonitorPhysicalResolution(out _, out uint height) && height > 0)
            {
                screenHeight = (int)height;
            }

            if (screenHeight >= 2160)
            {
                _resolution = "4K";
            }
            else if (screenHeight >= 1440)
            {
                _resolution = "1440p";
            }
            else
            {
                _resolution = "1080p";
            }
        }

        [JsonPropertyName("contentFolder")]
        public string ContentFolder
        {
            get => _contentFolder;
            set
            {
                string normalized = Shared.PathUtils.Normalize(value);
                bool hasChanged = _contentFolder != normalized;

                _contentFolder = normalized;

                // UpdateSettings deserializes a copy; only the instance itself may apply the change
                if (!ReferenceEquals(this, Instance)) return;

                if (hasChanged || AppState.Instance.Content.Count == 0)
                {
                    _ = Task.Run(async () =>
                    {
                        await SettingsService.LoadContentFromFolderIntoState();
                        if (Instance != null && !Instance._isBulkUpdating)
                        {
                            SettingsService.SaveSettings();
                        }
                    });
                }
            }
        }

        [JsonPropertyName("cacheFolder")]
        public string CacheFolder
        {
            get => _cacheFolder;
            set
            {
                _cacheFolder = Shared.PathUtils.Normalize(value);
            }
        }

        [JsonPropertyName("resolution")]
        public string Resolution
        {
            get => _resolution;
            set
            {
                _resolution = value;
            }
        }

        [JsonPropertyName("frameRate")]
        public int FrameRate
        {
            get => _frameRate;
            set
            {
                _frameRate = value;
            }
        }

        [JsonPropertyName("stretch4By3")]
        public bool Stretch4By3
        {
            get => _stretch4By3;
            set
            {
                _stretch4By3 = value;
            }
        }

        // When false, recordings are always SDR even if the captured display is in HDR mode
        [JsonPropertyName("enableHdr")]
        public bool EnableHdr
        {
            get => _enableHdr;
            set
            {
                _enableHdr = value;
            }
        }

        [JsonPropertyName("gpuPriority")]
        public GpuPriority GpuPriority
        {
            get => _gpuPriority;
            set
            {
                _gpuPriority = value;
            }
        }

        [JsonPropertyName("rateControl")]
        public string RateControl
        {
            get => _rateControl;
            set
            {
                _rateControl = value;
            }
        }

        [JsonPropertyName("crfValue")]
        public int CrfValue
        {
            get => _crfValue;
            set
            {
                _crfValue = value;
            }
        }

        [JsonPropertyName("cqLevel")]
        public int CqLevel
        {
            get => _cqLevel;
            set
            {
                _cqLevel = value;
            }
        }

        [JsonPropertyName("bitrate")]
        public int Bitrate
        {
            get => _bitrate;
            set
            {
                _bitrate = value;
            }
        }

        // Minimum bitrate in Mbps (used for VBR only)
        [JsonPropertyName("minBitrate")]
        public int MinBitrate
        {
            get => _minBitrate;
            set
            {
                _minBitrate = value;
            }
        }

        // Maximum bitrate in Mbps (used for VBR only)
        [JsonPropertyName("maxBitrate")]
        public int MaxBitrate
        {
            get => _maxBitrate;
            set
            {
                _maxBitrate = value;
            }
        }

        [JsonPropertyName("encoder")]
        public string Encoder
        {
            get => _encoder;
            set
            {
                _encoder = value;
            }
        }

        [JsonPropertyName("codec")]
        public Codec? Codec
        {
            get => _codec;
            set
            {
                _codec = value;
            }
        }

        // Codec replaced by the startup fallback, restored once it is available again
        [JsonPropertyName("unavailableCodec")]
        public Codec? UnavailableCodec { get; set; }

        [JsonPropertyName("storageLimit")]
        public int StorageLimit
        {
            get => _storageLimit;
            set
            {
                _storageLimit = value;
            }
        }

        // Turns off the storage limit cleanup. The low drive space stop while recording still applies.
        [JsonPropertyName("unlimitedStorage")]
        public bool UnlimitedStorage
        {
            get => _unlimitedStorage;
            set
            {
                _unlimitedStorage = value;
            }
        }

        [JsonPropertyName("excludeClipsFromStorageLimit")]
        public bool ExcludeClipsFromStorageLimit
        {
            get => _excludeClipsFromStorageLimit;
            set
            {
                _excludeClipsFromStorageLimit = value;
            }
        }

        [JsonPropertyName("autoDeleteOldContent")]
        public bool AutoDeleteOldContent { get; set; } = false;

        [JsonPropertyName("autoDeleteAfterDays")]
        public int AutoDeleteAfterDays { get; set; } = 180;

        [JsonPropertyName("autoDeleteClipsAndHighlights")]
        public bool AutoDeleteClipsAndHighlights { get; set; } = false;

        [JsonPropertyName("gameSubfolders")]
        public bool GameSubfolders
        {
            get => _gameSubfolders;
            set
            {
                _gameSubfolders = value;
            }
        }

        [JsonPropertyName("inputDevices")]
        public List<DeviceSetting> InputDevices
        {
            get => _inputDevices;
            set
            {
                _inputDevices = value;
            }
        }

        [JsonPropertyName("outputDevices")]
        public List<DeviceSetting> OutputDevices
        {
            get => _outputDevices;
            set
            {
                _outputDevices = value;
            }
        }

        [JsonPropertyName("selectedDisplay")]
        public Display? SelectedDisplay
        {
            get => _selectedDisplay;
            set
            {
                _selectedDisplay = value;
            }
        }

        // Last known main-window position, restored on next launch. Backend-only.
        [JsonPropertyName("lastWindowState")]
        public WindowState? LastWindowState
        {
            get => _lastWindowState;
            set
            {
                _lastWindowState = value;
            }
        }

        [JsonPropertyName("enableAi")]
        public bool EnableAi
        {
            get => _enableAi;
            set
            {
                if (_enableAi != value)
                {
                    _enableAi = value;
                }
            }
        }

        [JsonPropertyName("autoGenerateHighlights")]
        public bool AutoGenerateHighlights
        {
            get => _autoGenerateHighlights;
            set
            {
                if (_autoGenerateHighlights != value)
                {
                    _autoGenerateHighlights = value;
                }
            }
        }

        [JsonPropertyName("highlightPaddingBefore")]
        public double HighlightPaddingBefore
        {
            get => _highlightPaddingBefore;
            set
            {
                if (_highlightPaddingBefore != value)
                {
                    _highlightPaddingBefore = value;
                }
            }
        }

        [JsonPropertyName("highlightPaddingAfter")]
        public double HighlightPaddingAfter
        {
            get => _highlightPaddingAfter;
            set
            {
                if (_highlightPaddingAfter != value)
                {
                    _highlightPaddingAfter = value;
                }
            }
        }

        [JsonPropertyName("gameIntegrations")]
        public GameIntegrations GameIntegrations
        {
            get => _gameIntegrations;
            set
            {
                _gameIntegrations = value ?? new GameIntegrations();
            }
        }

        [JsonPropertyName("runOnStartup")]
        public bool RunOnStartup
        {
            get => _runOnStartup;
            set
            {
                if (_runOnStartup != value)
                {
                    _runOnStartup = value;
                    PlatformServices.Startup.SetStartupStatus(value);
                }
            }
        }

        // Whether the window opens normally or stays minimized to tray when launched from startup.
        [JsonPropertyName("startupWindowMode")]
        public StartupWindowMode StartupWindowMode
        {
            get => _startupWindowMode;
            set
            {
                if (_startupWindowMode != value)
                {
                    _startupWindowMode = value;
                }
            }
        }

        [JsonPropertyName("closeButtonAction")]
        public CloseButtonAction CloseButtonAction
        {
            get => _closeButtonAction;
            set
            {
                if (_closeButtonAction != value)
                {
                    _closeButtonAction = value;
                }
            }
        }

        [JsonPropertyName("receiveBetaUpdates")]
        public bool ReceiveBetaUpdates
        {
            get => _receiveBetaUpdates;
            set
            {
                if (_receiveBetaUpdates != value)
                {
                    _receiveBetaUpdates = value;
                }
            }
        }

        [JsonPropertyName("showReleaseNotes")]
        public bool ShowReleaseNotes { get; set; } = true;

        [JsonPropertyName("airplaneMode")]
        public bool AirplaneMode
        {
            get => _airplaneMode;
            set
            {
                if (_airplaneMode != value)
                {
                    _airplaneMode = value;
                }
            }
        }

        [JsonPropertyName("recordingMode")]
        public RecordingMode RecordingMode
        {
            get => _recordingMode;
            set
            {
                if (_recordingMode != value)
                {
                    _recordingMode = value;
                }
            }
        }

        // Unified per-game settings list (replaces the old whitelist/blacklist).
        // Each entry decides whether to record the game (Record) and can override
        // recording quality, recording mode and the discard-without-bookmarks behavior.
        [JsonPropertyName("games")]
        public List<GameSetting> Games
        {
            get => _games;
            set
            {
                _games = value ?? new List<GameSetting>();
            }
        }

        // When false, Segra won't automatically start recording when a game launches.
        // Per-game entries with Record == true still record, and manual recording still works.
        [JsonPropertyName("autoRecordGames")]
        public bool AutoRecordGames
        {
            get => _autoRecordGames;
            set => _autoRecordGames = value;
        }

        // Legacy lists kept only so the pre-rework whitelist/blacklist survive a settings load until the
        // "whitelist_blacklist_to_games" migration converts them into Games and nulls them out (after which
        // WhenWritingNull stops them from being written back). Do not use these for anything else.
        // (Named to match the JSON keys because the settings loader maps json key -> PascalCase property.)
        [JsonPropertyName("whitelist")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<Game>? Whitelist { get; set; }

        [JsonPropertyName("blacklist")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<Game>? Blacklist { get; set; }

        [JsonPropertyName("replayBufferDuration")]
        public int ReplayBufferDuration
        {
            get => _replayBufferDuration;
            set
            {
                if (_replayBufferDuration != value)
                {
                    _replayBufferDuration = value;
                }
            }
        }

        [JsonPropertyName("replayBufferMaxSize")]
        public int ReplayBufferMaxSize
        {
            get => _replayBufferMaxSize;
            set
            {
                if (_replayBufferMaxSize != value)
                {
                    _replayBufferMaxSize = value;
                }
            }
        }

        // Keeps a display replay buffer running whenever no game or manual recording is active.
        [JsonPropertyName("alwaysOnReplayBuffer")]
        public bool AlwaysOnReplayBuffer
        {
            get => _alwaysOnReplayBuffer;
            set => _alwaysOnReplayBuffer = value;
        }

        // When false, saving a replay keeps the buffer, so saves can overlap.
        [JsonPropertyName("clearReplayBufferAfterSave")]
        public bool ClearReplayBufferAfterSave
        {
            get => _clearReplayBufferAfterSave;
            set => _clearReplayBufferAfterSave = value;
        }

        // Seconds to keep recording after the replay hotkey before saving, so the clip also
        // contains what happened right after the moment. 0 saves immediately.
        [JsonPropertyName("replayClipAfterSeconds")]
        public int ReplayClipAfterSeconds
        {
            get => _replayClipAfterSeconds;
            set
            {
                if (_replayClipAfterSeconds != value)
                {
                    _replayClipAfterSeconds = value;
                }
            }
        }

        // Legacy global flags, read only by the "per_device_input_options" migration, which copies them
        // onto each input device and nulls them out. Do not use these for anything else.
        [JsonPropertyName("forceMonoInputSources")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? ForceMonoInputSources { get; set; }

        [JsonPropertyName("inputNoiseSuppression")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? InputNoiseSuppression { get; set; }

        [JsonPropertyName("auth")]
        public Auth Auth
        {
            get => _auth;
            set
            {
                _auth = value;
            }
        }

        [JsonPropertyName("clipClearSegmentsAfterCreatingClip")]
        public bool ClipClearSegmentsAfterCreatingClip
        {
            get => _clipClearSegmentsAfterCreatingClip;
            set
            {
                if (_clipClearSegmentsAfterCreatingClip != value)
                {
                    _clipClearSegmentsAfterCreatingClip = value;
                }
            }
        }

        [JsonPropertyName("clipShowInBrowserAfterUpload")]
        public bool ClipShowInBrowserAfterUpload
        {
            get => _clipShowInBrowserAfterUpload;
            set
            {
                if (_clipShowInBrowserAfterUpload != value)
                {
                    _clipShowInBrowserAfterUpload = value;
                }
            }
        }

        // Hidden setting (no UI), editable via settings.json
        [JsonPropertyName("copyCompressSizesMb")]
        public List<int> CopyCompressSizesMb
        {
            get => _copyCompressSizesMb;
            set
            {
                _copyCompressSizesMb = value ?? new List<int> { 20, 50, 100, 500 };
            }
        }

        [JsonPropertyName("clipEncoder")]
        public string ClipEncoder
        {
            get => _clipEncoder;
            set
            {
                if (_clipEncoder != value)
                {
                    _clipEncoder = value;
                }
            }
        }

        [JsonPropertyName("clipQualityCpu")]
        public int ClipQualityCpu
        {
            get => _clipQualityCpu;
            set
            {
                if (_clipQualityCpu != value)
                {
                    _clipQualityCpu = value;
                }
            }
        }

        [JsonPropertyName("clipQualityGpu")]
        public int ClipQualityGpu
        {
            get => _clipQualityGpu;
            set
            {
                if (_clipQualityGpu != value)
                {
                    _clipQualityGpu = value;
                }
            }
        }

        [JsonPropertyName("clipCodec")]
        public string ClipCodec
        {
            get => _clipCodec;
            set
            {
                if (_clipCodec != value)
                {
                    _clipCodec = value;
                }
            }
        }

        [JsonPropertyName("clipFps")]
        public int ClipFps
        {
            get => _clipFps;
            set
            {
                if (_clipFps != value)
                {
                    _clipFps = value;
                }
            }
        }

        [JsonPropertyName("clipAudioQuality")]
        public string ClipAudioQuality
        {
            get => _clipAudioQuality;
            set
            {
                if (_clipAudioQuality != value)
                {
                    _clipAudioQuality = value;
                }
            }
        }

        [JsonPropertyName("clipPreset")]
        public string ClipPreset
        {
            get => _clipPreset;
            set
            {
                if (_clipPreset != value)
                {
                    _clipPreset = value;
                }
            }
        }

        [JsonPropertyName("clipKeepSeparateAudioTracks")]
        public bool ClipKeepSeparateAudioTracks
        {
            get => _clipKeepSeparateAudioTracks;
            set
            {
                if (_clipKeepSeparateAudioTracks != value)
                {
                    _clipKeepSeparateAudioTracks = value;
                }
            }
        }

        [JsonPropertyName("clipStreamCopy")]
        public bool ClipStreamCopy
        {
            get => _clipStreamCopy;
            set
            {
                if (_clipStreamCopy != value)
                {
                    _clipStreamCopy = value;
                }
            }
        }

        [JsonPropertyName("soundEffectsVolume")]
        public float SoundEffectsVolume
        {
            get => _soundEffectsVolume;
            set
            {
                if (_soundEffectsVolume != value)
                {
                    _soundEffectsVolume = value;
                }
            }
        }

        [JsonPropertyName("showNewBadgeOnVideos")]
        public bool ShowNewBadgeOnVideos
        {
            get => _showNewBadgeOnVideos;
            set
            {
                if (_showNewBadgeOnVideos != value)
                {
                    _showNewBadgeOnVideos = value;
                }
            }
        }

        [JsonPropertyName("showGameBackground")]
        public bool ShowGameBackground
        {
            get => _showGameBackground;
            set
            {
                if (_showGameBackground != value)
                {
                    _showGameBackground = value;
                }
            }
        }

        [JsonPropertyName("showAudioWaveformInTimeline")]
        public bool ShowAudioWaveformInTimeline
        {
            get => _showAudioWaveformInTimeline;
            set
            {
                if (_showAudioWaveformInTimeline != value)
                {
                    _showAudioWaveformInTimeline = value;
                }
            }
        }

        [JsonPropertyName("showBookmarksInFullscreen")]
        public bool ShowBookmarksInFullscreen
        {
            get => _showBookmarksInFullscreen;
            set
            {
                if (_showBookmarksInFullscreen != value)
                {
                    _showBookmarksInFullscreen = value;
                }
            }
        }

        [JsonPropertyName("showVideoNavigation")]
        public bool ShowVideoNavigation
        {
            get => _showVideoNavigation;
            set => _showVideoNavigation = value;
        }

        [JsonPropertyName("showClipToolsOnClips")]
        public bool ShowClipToolsOnClips { get; set; } = false;

        // Only set by editing settings.json: enables browser shortcuts such as F12 (DevTools) and F5 (reload)
        [JsonPropertyName("enableFrontendDebugShortcuts")]
        public bool EnableFrontendDebugShortcuts { get; set; } = false;

        [JsonPropertyName("showLiveSessionCard")]
        public bool ShowLiveSessionCard
        {
            get => _showLiveSessionCard;
            set => _showLiveSessionCard = value;
        }

        [JsonPropertyName("discordRichPresence")]
        public bool DiscordRichPresence { get; set; } = false;

        // Backend-owned: an install from before Discord Rich Presence existed has not been asked about it yet
        [JsonPropertyName("discordRichPresencePromptPending")]
        public bool DiscordRichPresencePromptPending { get; set; } = false;

        [JsonPropertyName("enableSeparateAudioTracks")]
        public bool EnableSeparateAudioTracks
        {
            get => _enableSeparateAudioTracks;
            set
            {
                if (_enableSeparateAudioTracks != value)
                {
                    _enableSeparateAudioTracks = value;
                }
            }
        }

        [JsonPropertyName("audioOutputMode")]
        public AudioOutputMode AudioOutputMode
        {
            get => _audioOutputMode;
            set
            {
                if (_audioOutputMode != value)
                {
                    _audioOutputMode = value;
                }
            }
        }

        // Apps captured as separate application audio sources
        [JsonPropertyName("applicationAudioCaptures")]
        public List<AppAudioCapture> ApplicationAudioCaptures
        {
            get => _applicationAudioCaptures;
            set
            {
                _applicationAudioCaptures = value ?? new List<AppAudioCapture>();
            }
        }

        [JsonPropertyName("webcamEnabled")]
        public bool WebcamEnabled { get; set; } = false;

        [JsonPropertyName("webcamDeviceId")]
        public string? WebcamDeviceId { get; set; } = null;

        // Top-left of the overlay in percent of the canvas; default is the bottom-right corner
        [JsonPropertyName("webcamX")]
        public double WebcamX { get; set; } = 80;

        [JsonPropertyName("webcamY")]
        public double WebcamY { get; set; } = 80;

        // Percent of the canvas width
        [JsonPropertyName("webcamSize")]
        public double WebcamSize { get; set; } = 20;

        [JsonPropertyName("videoQualityPreset")]
        public string VideoQualityPreset
        {
            get => _videoQualityPreset;
            set
            {
                if (_videoQualityPreset != value)
                {
                    _videoQualityPreset = value;
                }
            }
        }

        [JsonPropertyName("clipQualityPreset")]
        public string ClipQualityPreset
        {
            get => _clipQualityPreset;
            set
            {
                if (_clipQualityPreset != value)
                {
                    _clipQualityPreset = value;
                }
            }
        }

        [JsonPropertyName("confirmBeforeDeleting")]
        public bool ConfirmBeforeDeleting
        {
            get => _confirmBeforeDeleting;
            set
            {
                if (_confirmBeforeDeleting != value)
                {
                    _confirmBeforeDeleting = value;
                }
            }
        }

        [JsonPropertyName("removeOriginalAfterCompression")]
        public bool RemoveOriginalAfterCompression
        {
            get => _removeOriginalAfterCompression;
            set
            {
                if (_removeOriginalAfterCompression != value)
                {
                    _removeOriginalAfterCompression = value;
                }
            }
        }

        [JsonPropertyName("discardSessionsWithoutBookmarks")]
        public bool DiscardSessionsWithoutBookmarks
        {
            get => _discardSessionsWithoutBookmarks;
            set
            {
                if (_discardSessionsWithoutBookmarks != value)
                {
                    _discardSessionsWithoutBookmarks = value;
                }
            }
        }

        [JsonPropertyName("splitSessionsIntoMatches")]
        public bool SplitSessionsIntoMatches { get; set; } = false;

        [JsonPropertyName("selectedOBSVersion")]
        public string? SelectedOBSVersion
        {
            get => _selectedOBSVersion;
            set
            {
                if (_selectedOBSVersion != value)
                {
                    _selectedOBSVersion = value;
                }
            }
        }

        // Backend-owned: set when the automatic hotkey broker install is declined or fails, so the
        // prompt is not repeated for the same broker version. Not applied from frontend updates.
        [JsonPropertyName("hotkeyBrokerDeclinedVersion")]
        public string? HotkeyBrokerDeclinedVersion
        {
            get => _hotkeyBrokerDeclinedVersion;
            set
            {
                if (_hotkeyBrokerDeclinedVersion != value)
                {
                    _hotkeyBrokerDeclinedVersion = value;
                }
            }
        }

        // Backend-owned: the portal's restore token from the last Wayland display capture,
        // so the next recording reuses the picked screen. Not applied from frontend updates.
        [JsonPropertyName("pipeWireRestoreToken")]
        public string? PipeWireRestoreToken
        {
            get => _pipeWireRestoreToken;
            set
            {
                if (_pipeWireRestoreToken != value)
                {
                    _pipeWireRestoreToken = value;
                }
            }
        }

        [JsonPropertyName("pendingOBSUpdate")]
        public bool PendingOBSUpdate
        {
            get => _pendingOBSUpdate;
            set
            {
                if (_pendingOBSUpdate != value)
                {
                    _pendingOBSUpdate = value;
                }
            }
        }

        [JsonPropertyName("menuItems")]
        public List<MenuItemPreference> MenuItems
        {
            get => _menuItems;
            set
            {
                var incoming = value ?? new List<MenuItemPreference>();

                // Drop unknown ids and de-duplicate while preserving order
                var seen = new HashSet<string>();
                var sanitized = new List<MenuItemPreference>();
                foreach (var item in incoming)
                {
                    if (item == null || string.IsNullOrEmpty(item.Id)) continue;
                    if (!KnownMenuItemIds.Contains(item.Id)) continue;
                    if (!seen.Add(item.Id)) continue;
                    sanitized.Add(new MenuItemPreference
                    {
                        Id = item.Id,
                        Visible = item.Id == "Settings" ? true : item.Visible
                    });
                }

                // Append any known ids that were missing (e.g., new menu items added in a later version)
                foreach (var id in KnownMenuItemIds)
                {
                    if (!seen.Contains(id))
                    {
                        sanitized.Add(new MenuItemPreference
                        {
                            Id = id,
                            Visible = true
                        });
                    }
                }

                _menuItems = sanitized;
            }
        }

        [JsonPropertyName("defaultMenuItem")]
        public string DefaultMenuItem
        {
            get => _defaultMenuItem;
            set
            {
                if (string.IsNullOrEmpty(value) || !KnownMenuItemIds.Contains(value))
                {
                    _defaultMenuItem = "Full Sessions";
                    return;
                }
                _defaultMenuItem = value;
            }
        }

        [JsonPropertyName("keybindings")]
        public List<Hotkey> Hotkeys
        {
            get => _hotkeys;
            set
            {
                _hotkeys = value ?? GetDefaultHotkeys();

                // Ensure all default actions exist
                foreach (var defaultHotkey in GetDefaultHotkeys())
                {
                    if (!_hotkeys.Any(k => k.Action == defaultHotkey.Action))
                    {
                        _hotkeys.Add(defaultHotkey);
                    }
                }
            }
        }
    }

    public class MenuItemPreference
    {
        [JsonPropertyName("id")]
        public required string Id { get; set; }

        [JsonPropertyName("visible")]
        public bool Visible { get; set; } = true;
    }

    public class DeviceSetting
    {
        [JsonPropertyName("id")]
        public required string Id { get; set; }
        [JsonPropertyName("name")]
        public required string Name { get; set; }
        [JsonPropertyName("volume")]
        public float Volume { get; set; } = 1.0f; // Default volume for all devices initially

        // Input devices only
        [JsonPropertyName("noiseSuppression")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool NoiseSuppression { get; set; }

        [JsonPropertyName("forceMono")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool ForceMono { get; set; }
    }

    public record AppAudioCapture
    {
        [JsonPropertyName("exe")]
        public required string Exe { get; init; }

        [JsonPropertyName("name")]
        public required string Name { get; init; }

        // Full exe path, used to show the icon when the app is not running
        [JsonPropertyName("path")]
        public string? Path { get; init; }
    }

    // Equality comparer for DeviceSetting based on Id and Name
    public class DeviceSettingEqualityComparer : IEqualityComparer<DeviceSetting>
    {
        public bool Equals(DeviceSetting? x, DeviceSetting? y)
        {
            if (ReferenceEquals(x, y)) return true;
            if (ReferenceEquals(x, null) || ReferenceEquals(y, null))
                return false;
            return x.Id == y.Id && x.Name == y.Name && x.Volume == y.Volume
                && x.NoiseSuppression == y.NoiseSuppression && x.ForceMono == y.ForceMono;
        }

        public int GetHashCode(DeviceSetting obj)
        {
            if (ReferenceEquals(obj, null)) return 0;
            int hashId = obj.Id == null ? 0 : obj.Id.GetHashCode();
            int hashName = obj.Name == null ? 0 : obj.Name.GetHashCode();
            return hashId ^ hashName;
        }
    }

    internal class PreRecording
    {
        [JsonPropertyName("game")]
        public required string Game { get; set; }

        [JsonPropertyName("status")]
        public required string Status { get; set; }

        [JsonPropertyName("coverImageId")]
        public string? CoverImageId { get; set; }

        [JsonPropertyName("pid")]
        public int? Pid { get; set; }

        [JsonPropertyName("exe")]
        public string? Exe { get; set; }
    }

    internal class Recording
    {
        private readonly object _bookmarksLock = new();
        private readonly object _matchesLock = new();
        private readonly List<GameMatch> _matches = [];

        [JsonPropertyName("startTime")]
        public DateTime StartTime { get; set; }

        [JsonPropertyName("endTime")]
        public DateTime? EndTime { get; set; } // Nullable in case recording is ongoing

        private string? _filePath;
        [JsonPropertyName("filePath")]
        public string? FilePath
        {
            get => _filePath;
            set => _filePath = Segra.Backend.Shared.PathUtils.NormalizeOrNull(value);
        } // Nullable in case recording is buffer

        [JsonPropertyName("game")]
        public required string Game { get; set; }

        [JsonPropertyName("fileName")]
        public required string FileName { get; set; }

        [JsonPropertyName("pid")]
        public int? Pid { get; set; }

        [JsonPropertyName("isUsingGameHook")]
        public bool IsUsingGameHook { get; set; }

        [JsonPropertyName("isUsingWindowCapture")]
        public bool IsUsingWindowCapture { get; set; }

        [JsonPropertyName("exePath")]
        public string? ExePath { get; set; }

        [JsonPropertyName("bookmarks")]
        public List<Bookmark> Bookmarks { get; set; } = new List<Bookmark>();

        [JsonPropertyName("coverImageId")]
        public string? CoverImageId { get; set; }

        [JsonPropertyName("audioTrackNames")]
        public List<string>? AudioTrackNames { get; set; }

        [JsonPropertyName("audioTrackTypes")]
        public List<string>? AudioTrackTypes { get; set; }

        // Global settings at start, so the frontend can flag changes that only apply to the next recording
        [JsonPropertyName("startSettings")]
        public JsonObject? StartSettings { get; set; }

        // The Split Sessions Into Matches setting when the recording started
        [JsonIgnore]
        public bool SplitIntoMatches { get; set; }

        // Webcam layout at start, with the session's webcam file when there is one
        [JsonIgnore]
        public WebcamLayer? Webcam { get; set; }

        // Lets saved replays pick up bookmarks that integrations add after the save
        public event Action<Bookmark>? BookmarkAdded;

        public void AddBookmark(Bookmark bookmark)
        {
            lock (_bookmarksLock)
            {
                Bookmarks.Add(bookmark);
            }
            AppState.Instance.NotifyRecordingUpdated();
            BookmarkAdded?.Invoke(bookmark);
        }

        public List<Bookmark> GetBookmarks()
        {
            lock (_bookmarksLock)
            {
                return [.. Bookmarks];
            }
        }

        // Saved replays keep their copies, only added bookmarks reach them
        public void UpdateBookmarks(Action<List<Bookmark>> update)
        {
            lock (_bookmarksLock)
            {
                update(Bookmarks);
            }
            AppState.Instance.NotifyRecordingUpdated();
        }

        public void AddMatch(GameMatch match)
        {
            lock (_matchesLock)
            {
                _matches.Add(match);
            }
        }

        public void UpdateMatch(GameMatch match, Action<GameMatch> update)
        {
            lock (_matchesLock)
            {
                update(match);
            }
        }

        public List<GameMatch> GetMatches()
        {
            lock (_matchesLock)
            {
                return _matches.Select(m => m.Clone()).ToList();
            }
        }

        private readonly object _filesLock = new();
        // Files the recording continued in after a split, with when each one started
        private readonly List<(string Path, TimeSpan Start)> _splitFiles = [];

        public void AddSplitFile(string path, TimeSpan start)
        {
            lock (_filesLock)
            {
                _splitFiles.Add((Segra.Backend.Shared.PathUtils.Normalize(path), start));
            }
        }

        // Every file of the recording in order, starting with FilePath, with when each one started
        public List<(string Path, TimeSpan Start)> GetFiles()
        {
            lock (_filesLock)
            {
                return [(FilePath!, TimeSpan.Zero), .. _splitFiles];
            }
        }

        // The file being written now and where it starts in the recording
        [JsonIgnore]
        public (string? Path, TimeSpan Start) CurrentFile
        {
            get
            {
                lock (_filesLock)
                {
                    return _splitFiles.Count > 0 ? _splitFiles[^1] : (FilePath, TimeSpan.Zero);
                }
            }
        }

        [JsonPropertyName("duration")]
        public TimeSpan? Duration
        {
            get
            {
                if (EndTime.HasValue)
                {
                    return EndTime.Value - StartTime;
                }
                else
                {
                    return null;
                }
            }
        }
    }

    public class Content
    {
        private readonly object _bookmarksLock = new();

        [JsonConverter(typeof(JsonStringEnumConverter))]
        public enum ContentType
        {
            Session,
            Buffer,
            Clip,
            Highlight
        }

        // Stable identity for the metadata, thumbnail and waveform files, so renaming the
        // video never has to move them and titles can't collide across game folders.
        public string Id { get; set; } = string.Empty;

        public ContentType Type { get; set; } = ContentType.Session;

        public string Title { get; set; } = string.Empty;

        public string Game { get; set; } = string.Empty;
        public List<Bookmark> Bookmarks { get; set; } = new List<Bookmark>();
        public List<GameMatch>? Matches { get; set; }

        public void AddBookmark(Bookmark bookmark)
        {
            lock (_bookmarksLock)
            {
                Bookmarks.Add(bookmark);
            }
            AppState.Instance.NotifyContentUpdated();
        }

        public string FileName { get; set; } = string.Empty;

        private string _filePath = string.Empty;
        // Paths are stored with forward slashes so logs, metadata, and the WebSocket
        // payload to the frontend stay consistent regardless of how the path was built.
        public string FilePath
        {
            get => _filePath;
            set => _filePath = Segra.Backend.Shared.PathUtils.Normalize(value ?? string.Empty);
        }

        public string FileSize { get; set; } = string.Empty;

        public long FileSizeKb { get; set; } = 0;

        public TimeSpan Duration { get; set; }

        public DateTime CreatedAt { get; set; }

        public string? UploadUrl { get; set; }

        public int? IgdbId { get; set; }

        // Full path of the game exe this video was recorded from, for diagnostics.
        private string? _gameExePath;
        public string? GameExePath
        {
            get => _gameExePath;
            set => _gameExePath = Segra.Backend.Shared.PathUtils.NormalizeOrNull(value);
        }

        // Names for the audio tracks in the recording/container.
        // Track 1 is always the mixed track ("Full Mix").
        // Subsequent tracks correspond to each configured audio source
        // in the same order they are added (inputs, then outputs), up to 6 total tracks in OBS.
        public List<string>? AudioTrackNames { get; set; }

        // Semantic type for each audio track: "mix", "input", or "output".
        // Kept parallel to AudioTrackNames so older metadata remains compatible.
        public List<string>? AudioTrackTypes { get; set; }

        public bool IsImported { get; set; } = false;

        public bool Compressed { get; set; } = false;

        public WebcamLayer? Webcam { get; set; }
    }

    // A webcam recorded next to the video, shown on top of it in the editor and in clips
    public class WebcamLayer
    {
        private string _filePath = string.Empty;
        public string FilePath
        {
            get => _filePath;
            set => _filePath = Segra.Backend.Shared.PathUtils.Normalize(value ?? string.Empty);
        }

        // Seconds into the video where the webcam video starts
        public double Offset { get; set; }

        // Top-left in percent of the video, size in percent of its width (16:9 box)
        public double X { get; set; }
        public double Y { get; set; }
        public double Size { get; set; }

        public bool Hidden { get; set; }

        // The session's webcam output stopped on its own during the recording
        [JsonIgnore]
        public bool Failed { get; set; }
    }

    internal class AudioDevice : IEquatable<AudioDevice>
    {
        public required string Id { get; set; }
        public required string Name { get; set; }
        public bool IsDefault { get; set; }

        public bool Equals(AudioDevice? other)
        {
            if (other == null)
                return false;
            return Id == other.Id && Name == other.Name;
        }

        public override int GetHashCode()
        {
            return (Id + Name).GetHashCode();
        }
    }

    // Auth class for storing authentication tokens
    internal class Auth
    {
        private string _jwt = string.Empty;
        private string _refreshToken = string.Empty;

        [JsonPropertyName("jwt")]
        public string Jwt
        {
            get => _jwt;
            set
            {
                if (_jwt != value)
                {
                    bool hasChanged = !Settings.Instance.Auth.Jwt.Equals(value);
                    _jwt = value;

                    if (Settings.Instance != null && hasChanged && !Settings.Instance._isBulkUpdating)
                    {
                        SettingsService.SaveSettings();
                    }
                }
            }
        }

        [JsonPropertyName("refreshToken")]
        public string RefreshToken
        {
            get => _refreshToken;
            set
            {
                if (_refreshToken != value)
                {
                    bool hasChanged = !Settings.Instance.Auth.RefreshToken.Equals(value);
                    _refreshToken = value;
                    if (Settings.Instance != null && hasChanged && !Settings.Instance._isBulkUpdating)
                    {
                        SettingsService.SaveSettings();
                    }
                }
            }
        }

        public bool HasCredentials()
        {
            return !string.IsNullOrEmpty(_jwt) && !string.IsNullOrEmpty(_refreshToken);
        }
    }

    [JsonConverter(typeof(JsonStringEnumConverter<RecordingMode>))]
    public enum RecordingMode
    {
        Session,
        Buffer,
        Hybrid
    }

    [JsonConverter(typeof(JsonStringEnumConverter<GpuPriority>))]
    public enum GpuPriority
    {
        High,
        Realtime
    }

    [JsonConverter(typeof(JsonStringEnumConverter<StartupWindowMode>))]
    public enum StartupWindowMode
    {
        Normal,
        Minimized
    }

    [JsonConverter(typeof(JsonStringEnumConverter<CloseButtonAction>))]
    public enum CloseButtonAction
    {
        Minimize,
        Exit
    }

    [JsonConverter(typeof(JsonStringEnumConverter<AudioOutputMode>))]
    public enum AudioOutputMode
    {
        All,
        GameOnly,
        GameAndDiscord
    }

    public class Game
    {
        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("paths")]
        public List<string> Paths { get; set; } = new List<string>();

        // TODO: Remove this property after migration is deployed and users have upgraded
        [JsonPropertyName("path")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public string Path { get; set; } = string.Empty;
    }

    public class GameEqualityComparer : IEqualityComparer<Game>
    {
        public bool Equals(Game? x, Game? y)
        {
            if (x == null && y == null) return true;
            if (x == null || y == null) return false;

            // Games are equal if they have the same name and at least one common path
            if (x.Name != y.Name) return false;
            return x.Paths.Intersect(y.Paths, StringComparer.OrdinalIgnoreCase).Any();
        }

        public int GetHashCode(Game obj)
        {
            if (obj == null) return 0;
            // Use name for hash code since paths can vary
            return obj.Name.GetHashCode();
        }
    }

    // A single entry in the unified per-game settings list. Replaces the old whitelist/blacklist:
    // Record == true means "always record this game" (old whitelist), false means "never record" (old blacklist),
    // null follows AutoRecordGames (played games are added this way).
    // Each override is null when the game inherits the corresponding global setting.
    public class GameSetting
    {
        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("paths")]
        public List<string> Paths { get; set; } = new List<string>();

        // Stable link to the games.json catalog entry. Set when added from the catalog and used to keep
        // Name/Icon in sync with the catalog on startup (so a renamed game is reflected here too).
        [JsonPropertyName("igdbId")]
        public int? IgdbId { get; set; }

        // CDN icon id from games.json (https://segra.tv/api/games/icon/{icon}); refreshed from the
        // catalog on startup. Null for custom games (those use CustomIcon instead).
        [JsonPropertyName("icon")]
        public string? Icon { get; set; }

        // Base64-encoded PNG icon extracted from the executable, for custom games not in the catalog.
        [JsonPropertyName("customIcon")]
        public string? CustomIcon { get; set; }

        [JsonPropertyName("record")]
        public bool? Record { get; set; } = true;

        [JsonPropertyName("qualityOverride")]
        public GameQualityOverride? QualityOverride { get; set; }

        [JsonPropertyName("recordingModeOverride")]
        public GameRecordingModeOverride? RecordingModeOverride { get; set; }

        [JsonPropertyName("discardSessionsWithoutBookmarksOverride")]
        public bool? DiscardSessionsWithoutBookmarksOverride { get; set; }

        [JsonPropertyName("enableHdrOverride")]
        public bool? EnableHdrOverride { get; set; }

        // Multiplier applied on top of the configured device volume for this game's captured
        // audio (desktop/game capture), independent of the player's own in-game/OS volume.
        [JsonPropertyName("volumeOverride")]
        public float? VolumeOverride { get; set; }

        [JsonPropertyName("highlightPaddingOverride")]
        public GameHighlightPaddingOverride? HighlightPaddingOverride { get; set; }
    }

    public class GameHighlightPaddingOverride
    {
        [JsonPropertyName("before")]
        public double Before { get; set; } = 4;

        [JsonPropertyName("after")]
        public double After { get; set; } = 4;
    }

    // Mirrors the global video quality settings. When Preset is "low"/"standard"/"high" the concrete
    // values are resolved from PresetsService at record time; when "custom" the explicit fields are used.
    public class GameQualityOverride
    {
        [JsonPropertyName("preset")]
        public string Preset { get; set; } = "high";

        [JsonPropertyName("resolution")]
        public string Resolution { get; set; } = "1080p";

        [JsonPropertyName("frameRate")]
        public int FrameRate { get; set; } = 60;

        [JsonPropertyName("rateControl")]
        public string RateControl { get; set; } = "VBR";

        [JsonPropertyName("crfValue")]
        public int CrfValue { get; set; } = 23;

        [JsonPropertyName("cqLevel")]
        public int CqLevel { get; set; } = 20;

        [JsonPropertyName("bitrate")]
        public int Bitrate { get; set; } = 50;

        [JsonPropertyName("minBitrate")]
        public int MinBitrate { get; set; } = 40;

        [JsonPropertyName("maxBitrate")]
        public int MaxBitrate { get; set; } = 70;

        [JsonPropertyName("encoder")]
        public string Encoder { get; set; } = "gpu";

        [JsonPropertyName("codec")]
        public Codec? Codec { get; set; }
    }

    public class GameRecordingModeOverride
    {
        [JsonPropertyName("recordingMode")]
        public RecordingMode RecordingMode { get; set; } = RecordingMode.Hybrid;

        [JsonPropertyName("replayBufferDuration")]
        public int ReplayBufferDuration { get; set; } = 30;

        [JsonPropertyName("replayBufferMaxSize")]
        public int ReplayBufferMaxSize { get; set; } = 1000;
    }

    // Game integration settings - each game has its own settings object
    public class GameIntegrationSettings
    {
        [JsonPropertyName("enabled")]
        public bool Enabled { get; set; }

        public GameIntegrationSettings(bool enabled = true)
        {
            Enabled = enabled;
        }

        public GameIntegrationSettings() : this(true) { }
    }

    public class GameIntegrations
    {
        [JsonPropertyName("counterStrike2")]
        public GameIntegrationSettings CounterStrike2 { get; set; } = new GameIntegrationSettings(true);

        [JsonPropertyName("leagueOfLegends")]
        public GameIntegrationSettings LeagueOfLegends { get; set; } = new GameIntegrationSettings(true);

        [JsonPropertyName("pubg")]
        public GameIntegrationSettings Pubg { get; set; } = new GameIntegrationSettings(true);

        [JsonPropertyName("rocketLeague")]
        public GameIntegrationSettings RocketLeague { get; set; } = new GameIntegrationSettings(true);

        [JsonPropertyName("dota2")]
        public GameIntegrationSettings Dota2 { get; set; } = new GameIntegrationSettings(true);

        [JsonPropertyName("rust")]
        public GameIntegrationSettings Rust { get; set; } = new GameIntegrationSettings(true);

        [JsonPropertyName("minecraft")]
        public GameIntegrationSettings Minecraft { get; set; } = new GameIntegrationSettings(true);

        [JsonPropertyName("runescapeDragonwilds")]
        public GameIntegrationSettings RunescapeDragonwilds { get; set; } = new GameIntegrationSettings(true);

        [JsonPropertyName("warThunder")]
        public GameIntegrationSettings WarThunder { get; set; } = new GameIntegrationSettings(true);

        [JsonPropertyName("gta")]
        public GameIntegrationSettings Gta { get; set; } = new GameIntegrationSettings(true);

        [JsonPropertyName("rainbowSixSiege")]
        public GameIntegrationSettings RainbowSixSiege { get; set; } = new GameIntegrationSettings(true);

        [JsonPropertyName("wardogs")]
        public GameIntegrationSettings Wardogs { get; set; } = new GameIntegrationSettings(true);

        [JsonPropertyName("deadlock")]
        public GameIntegrationSettings Deadlock { get; set; } = new GameIntegrationSettings(true);

        [JsonPropertyName("battlefield6")]
        public GameIntegrationSettings Battlefield6 { get; set; } = new GameIntegrationSettings(true);

        [JsonPropertyName("valorant")]
        public GameIntegrationSettings Valorant { get; set; } = new GameIntegrationSettings(true);

        [JsonPropertyName("overwatch")]
        public GameIntegrationSettings Overwatch { get; set; } = new GameIntegrationSettings(true);

        [JsonPropertyName("fortnite")]
        public GameIntegrationSettings Fortnite { get; set; } = new GameIntegrationSettings(true);

        [JsonPropertyName("theFinals")]
        public GameIntegrationSettings TheFinals { get; set; } = new GameIntegrationSettings(true);

        [JsonPropertyName("modernWarfare4")]
        public GameIntegrationSettings ModernWarfare4 { get; set; } = new GameIntegrationSettings(true);
    }
}
