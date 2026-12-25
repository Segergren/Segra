using Serilog;
using ObsKit.NET;
using ObsKit.NET.Video;
using ObsKit.NET.Scenes;
using Segra.Backend.App;
using ObsKit.NET.Outputs;
using ObsKit.NET.Sources;
using ObsKit.NET.Signals;
using Segra.Backend.Core;
using System.Diagnostics;
using ObsKit.NET.Encoders;
using Segra.Backend.Games;
using Segra.Backend.Media;
using Segra.Backend.Shared;
using Segra.Backend.Platform;
using System.Net.Http.Json;
using System.IO.Compression;
using ObsKit.NET.Native.Types;
using Segra.Backend.Core.Models;
using System.Threading.Channels;
using Segra.Backend.Windows.Input;
using Segra.Backend.Windows.Storage;
using System.Text.RegularExpressions;
using static Segra.Backend.App.MessageService;
using static Segra.Backend.Shared.GeneralUtils;
#if WINDOWS
using System.Runtime.InteropServices;
using Segra.Backend.Windows.Display;
using Segra.Backend.Games.SteamTimeline;
#endif

namespace Segra.Backend.Recorder
{
    public static partial class OBSService
    {
        private const uint OBS_SOURCE_FLAG_FORCE_MONO = 1u << 1; // from obs.h

        [GeneratedRegex(@"BufferDesc\.Width:\s*(\d+)")]
        private static partial Regex BufferDescWidthRegex();

        [GeneratedRegex(@"BufferDesc\.Height:\s*(\d+)")]
        private static partial Regex BufferDescHeightRegex();

        public static bool IsInitialized { get; private set; }
        public static uint? CapturedWindowWidth { get; private set; } = null;
        public static uint? CapturedWindowHeight { get; private set; } = null;
        public static string? InstalledOBSVersion { get; private set; } = null;

        private static ObsContext? _obsContext;

        private static Scene? _mainScene;
        private static SceneItem? _gameCaptureItem;
        private static SceneItem? _windowCaptureItem;
        private static SceneItem? _displayItem;

        private static RecordingOutput? _output;
        private static ReplayBuffer? _bufferOutput;
        // Set when the session output can start a new file mid-recording (see SplitRecordingFile)
        private static volatile bool _canSplitRecording;
        private static SignalConnection? _fileChangedConnection;

        // Set while the always-on display buffer owns the outputs; holds what its saves are tagged with.
        // The key is the configuration it was last started with (see SyncAlwaysOnBuffer).
        private static volatile Recording? _alwaysOnBuffer;
        private static volatile string? _alwaysOnBufferKey;
        private static volatile bool _isExiting;
#if !WINDOWS
        private static volatile bool _portalFailed;
#endif

        private static CancellationTokenSource _userStop = new();

        public static bool IsAlwaysOnBufferActive => _alwaysOnBuffer != null;

        public static GameCapture? GameCaptureSource { get; set; }
        private static Source? _displaySource;
        private static int _displayMonitorIndex = -1;
        // Game recordings follow the game's monitor; the selected display is for manual recordings
        private static bool _displayFollowsGame;

        // Video fallback for games the graphics hook can't attach to
        private static WindowCapture? _windowCaptureSource;
        private static SignalConnection? _windowHookedConnection;
        private static SignalConnection? _windowUnhookedConnection;
        private static bool _isWindowCaptureHooked;
        private static string? _captureWindowSpec;
        private static readonly object _fallbackCaptureLock = new();

        // Game process audio, independent of which video source is live
        private static ApplicationAudioCapture? _gameAudioSource;
        private static readonly List<AudioInputCapture> _micSources = [];
        private static readonly List<AudioOutputCapture> _desktopSources = [];
        private static readonly List<(string Name, string Window, Source Source)> _voiceChatSources = [];
        private static readonly List<(string Name, Source Source)> _appAudioSources = [];

        // Mixer mask of the shared "Voice Chat" track, so sources created mid-recording land on the same track
        private static uint _voiceChatMixerMask = 1u << 0;
        private static AudioOutputMode _recordingAudioOutputMode;

        private static readonly (string Name, string Window)[] VoiceChatApps =
        [
            ("Discord", "Discord:Chrome_WidgetWin_1:Discord.exe"),
            ("Discord Canary", "DiscordCanary:Chrome_WidgetWin_1:DiscordCanary.exe"),
            ("Discord PTB", "DiscordPTB:Chrome_WidgetWin_1:DiscordPTB.exe"),
            ("TeamSpeak", "TeamSpeak:Chrome_WidgetWin_1:TeamSpeak.exe"),
            ("TeamSpeak 3", "TeamSpeak 3:Qt5152QWindowIcon:ts3client_win64.exe"),
            ("TeamSpeak 3", "TeamSpeak 3:Qt5152QWindowIcon:ts3client_win32.exe"),
        ];

        private static VideoEncoder? _videoEncoder;
        private static readonly List<AudioEncoder> _audioEncoders = [];

        private static string? _hookedExecutableFileName;
        private static System.Threading.Timer? _gameCaptureHookTimeoutTimer = null;
        private const int FastHookWindowMs = 5000;
        // NVENC, AMF, QSV and VAAPI can't encode H.264 wider than this
        private const uint MaxHardwareH264Width = 4096;
        private const int HookWaitMs = 2000;
        private static bool _isStillHookedAfterUnhook = false;
        private static DateTime _lastDeviceRebuildUtc = DateTime.MinValue;
        private static int _deviceRemovedCheckPending;

        // WGC can't capture exclusive fullscreen or minimized windows, so poll for both while window capture is the fallback
        private static System.Threading.Timer? _captureFallbackTimer = null;
        private const int CaptureFallbackCheckIntervalMs = 1000;
        // Blocking is immediate; unblocking waits this many consecutive clean checks, because a restored
        // exclusive-fullscreen game (or an overlay popping up) reads as windowed for a moment
        private const int WindowCaptureUnblockChecks = 3;
        private static bool _isWindowCaptureBlocked = false;
        private static string? _windowCaptureBlockReason;
        private static int _windowCaptureClearChecks;

        // Periodic low-disk-space monitor while recording
        private static System.Threading.Timer? _diskSpaceMonitorTimer = null;
        private const int DiskSpaceCheckIntervalMs = 60000; // 1 minute
        // Quality-based rate controls (CRF/CQP) have no bitrate cap, so assume a high worst case when sizing headroom
        private const int QualityModeAssumedMbps = 150;

#if WINDOWS
        private static int _obsCheckPending;
        private static DateTime _gameCaptureAddedAt;
        private const int ObsCheckDelayMs = 2000;
#endif

        private static int _freeingDiskSpace;
        private static bool _isStoppingOrStopped = false;
        private static ObsBoundsType _captureBoundsType = ObsBoundsType.ScaleInner;
        private static uint _currentBaseWidth;
        private static uint _currentBaseHeight;
        private static uint _currentOutputWidth;
        private static uint _currentOutputHeight;

        // libobs renders a frame at this rate even while nothing records
        private const uint IdleCanvasWidth = 64;
        private const uint IdleCanvasHeight = 36;
        private const uint IdleFps = 2;
        // On the idle canvas with nothing destroyed since its flush
        private static bool _videoIdle = true;

        // HDR state for the current recording. Decided once at StartRecording from the captured
        // display's HDR mode, because the OBS canvas color space cannot change while an output is
        // active. Both the display-capture fallback and the game capture inherit this canvas.
        private static bool _isHdrRecording = false;
        private static string? _hdrEncoderId = null;
        // HDR encoders that failed to start (e.g. no 10-bit support). Guarded by _recorderLock.
        private static readonly HashSet<string> _hdrStartFailedEncoders = new(StringComparer.OrdinalIgnoreCase);
#if WINDOWS
        private static bool _isHdrDisplay = false;

        private static readonly ManualResetEventSlim _colorSpaceChecked = new(true);
        private const int ColorSpaceCheckWaitMs = 3000;
#endif
        private static readonly object _colorSpaceCheckLock = new();

        // When the connected displays disagree on HDR, an auto-started game's HDR decision depends on
        // which monitor the game opens on. The game's window doesn't exist the instant the process is
        // detected, so we wait for it before locking the canvas color space. StartRecording already
        // blocks waiting for the window to resolve capture dimensions, so this adds no real delay.
        private const int HdrWindowWaitAttempts = 120;
        private const int HdrWindowWaitDelayMs = 500; // ~60s, matching StartRecording's dimension-resolution wait

        // Correlates the one in-flight replay save with OBS's 'saved' signal. The signal
        // carries no path or identity and OBS has no failure signal at all, so only one save
        // may be in flight at a time (_replaySaveSemaphore) and completion is delivered
        // through the request's task: the saved file path on success, null on failure.
        private static ReplaySaveRequest? _activeReplaySave;
        private static readonly object _replaySaveLock = new();
        private static readonly SemaphoreSlim _replaySaveSemaphore = new(1, 1);
        // The pending delayed save from ReplayClipAfterSeconds; a new hotkey press cancels it so
        // one press makes one clip that ends at the latest press. Guarded by _replaySaveLock.
        private static CancellationTokenSource? _delayedReplaySaveCts;

        // True when a save timed out with its OBS-side mux state unknown. Until the old mux
        // resolves (late 'saved' signal, failure line, or output teardown), arming a new
        // request is unsafe: the old mux's signal would resolve it with the wrong file.
        // Guarded by _replaySaveLock.
        private static bool _previousSaveIndeterminate;

        private sealed class ReplaySaveRequest
        {
            // Recording context captured when the save was requested; a save to slow storage
            // (e.g. a network share) can outlive the game session that produced it.
            public required string Game { get; init; }
            public int? IgdbId { get; init; }
            public string? ExePath { get; init; }
            public List<string>? AudioTrackNames { get; init; }
            public List<string>? AudioTrackTypes { get; init; }
            public string? FailureReason;
            public readonly TaskCompletionSource<string?> Signal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        // Ensures an unexpected stop is handled once even if multiple outputs stop together (e.g. hybrid mode)
        private static int _unexpectedStopHandled = 0;

        /// <summary>
        /// Gets whether the game capture is currently hooked.
        /// Uses the built-in IsHooked property from OBSKit.NET.
        /// </summary>
        private static bool IsGameCaptureHooked => GameCaptureSource?.IsHooked ?? false;
        private static bool IsUsingWindowCapture =>
            !IsGameCaptureHooked && _windowCaptureItem != null && _isWindowCaptureHooked && !_isWindowCaptureBlocked;

        private static readonly SemaphoreSlim _recorderLock = new(1, 1);
        private static readonly SemaphoreSlim _finishLock = new(1, 1);

        // Log processing queue - prevents OBS thread from blocking on log operations
        private static readonly Channel<(int level, string message)> _logChannel =
            Channel.CreateUnbounded<(int, string)>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false
            });

        // The always-on buffer, or a recording in a buffer mode, has a replay to save.
        public static bool CanSaveReplay
        {
            get
            {
                var mode = ActiveEffectiveSettings?.RecordingMode ?? Settings.Instance.RecordingMode;
                return IsAlwaysOnBufferActive || (AppState.Instance.Recording != null && (mode == RecordingMode.Buffer || mode == RecordingMode.Hybrid));
            }
        }

        // Saves with immediate feedback (sound + the app's shockwave); "ReplayBufferSaved" follows once OBS has written the file.
        public static void SaveReplayWithFeedback()
        {
            _ = SendFrontendMessage("ReplayBufferSaveStarted", new { });
            _ = Task.Run(() => PlatformServices.Sound.Play(Properties.Resources.bookmark, Settings.Instance.SoundEffectsVolume));

            int afterSeconds = Settings.Instance.ReplayClipAfterSeconds;
            if (afterSeconds > 0)
            {
                // Keep the delay inside the buffer so the moment that triggered the save is not
                // pushed out before it is written.
                int delaySeconds = Math.Min(afterSeconds, Math.Max(Settings.Instance.ReplayBufferDuration - 2, 0));
                if (delaySeconds > 0)
                {
                    lock (_replaySaveLock)
                    {
                        _delayedReplaySaveCts?.Cancel();
                        _delayedReplaySaveCts?.Dispose();
                        _delayedReplaySaveCts = new CancellationTokenSource();
                    }
                    var token = _delayedReplaySaveCts.Token;
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await Task.Delay(delaySeconds * 1000, token);
                            await SaveReplayBuffer();
                        }
                        catch (OperationCanceledException)
                        {
                            // Superseded by a newer hotkey press
                        }
                    });
                    return;
                }
            }

            _ = Task.Run(SaveReplayBuffer);
        }

        public static async Task<bool> SaveReplayBuffer()
        {
            // One save at a time: OBS defers a save requested while a previous one is still
            // muxing, and its 'saved' signal carries no identity, so correlation is only sound
            // with a single save in flight. Concurrent requests queue here and run in order.
            await _replaySaveSemaphore.WaitAsync();
            try
            {
                if (_bufferOutput == null || !_bufferOutput.IsActive)
                {
                    Log.Warning("Cannot save replay buffer: buffer is not active");
                    return false;
                }

                var recording = AppState.Instance.Recording ?? _alwaysOnBuffer;
                string? exePath = recording?.ExePath;
                var request = new ReplaySaveRequest
                {
                    Game = recording?.Game ?? "Unknown",
                    IgdbId = !string.IsNullOrEmpty(exePath) ? GameUtils.GetIgdbIdFromExePath(exePath) : null,
                    ExePath = exePath,
                    AudioTrackNames = recording?.AudioTrackNames,
                    AudioTrackTypes = recording?.AudioTrackTypes
                };

                lock (_replaySaveLock)
                    _activeReplaySave = request;

                // A previously timed-out save left OBS's mux state unknown; arming a request
                // now would let that old mux's 'saved' signal resolve it with the wrong file.
                if (!await WaitForPriorSaveResolutionAsync(GetReplaySaveExpectedTimeout()))
                {
                    Log.Warning("Cannot save replay buffer: a previous save is still unresolved.");
                    await MessageService.ShowModal("Replay Save Failed", "A previous replay save is still being written. Try again once it finishes.", "error");
                    return false;
                }

                Log.Information("Attempting to save replay buffer...");
                // The saved replay ends at this moment
                DateTime requestedAt = DateTime.Now;
                try
                {
                    _bufferOutput.Save();
                }
                catch (Exception ex)
                {
                    Log.Warning($"Failed to save replay buffer: {ex.Message}");
                    return false;
                }
                Task<string?>? webcamSave = BeginWebcamReplaySave();

                string? savedPath = await WaitForReplaySavedAsync(request);
                string? webcamPath = await EndWebcamReplaySave(webcamSave);

                if (string.IsNullOrEmpty(savedPath))
                {
                    ContentService.DeleteWebcamFile(webcamPath);
                    string reason = request.FailureReason ?? "OBS did not confirm the replay was written. See the logs for details.";
                    Log.Error($"Replay buffer save failed: {reason}");
                    await MessageService.ShowModal("Replay Save Failed", reason, "error");
                    return false;
                }

                savedPath = PathUtils.Normalize(savedPath);
                Log.Information($"Replay buffer saved to: {savedPath}");

                // The file is fully written at this point; let the frontend confirm the save.
                _ = MessageService.SendFrontendMessage("ReplayBufferSaved", new { });

                // Ensure file is fully written to disk/network before thumbnail generation
                await EnsureFileReady(savedPath);
                WebcamLayer? webcam = await FinishWebcamLayer(recording?.Webcam, webcamPath, savedPath);

                // Create metadata for the buffer recording
                string? bufferId = await ContentService.CreateMetadataFile(savedPath, Content.ContentType.Buffer, request.Game, igdbId: request.IgdbId, audioTrackNames: request.AudioTrackNames, audioTrackTypes: request.AudioTrackTypes, gameExePath: request.ExePath, webcam: webcam);
                if (bufferId == null)
                    ContentService.DeleteWebcamFile(webcam?.FilePath);
                await ContentService.CreateThumbnail(savedPath, Content.ContentType.Buffer, bufferId);
                await ContentService.CreateWaveformFile(savedPath, Content.ContentType.Buffer, bufferId);

                // Reload content list to include the new buffer file
                await SettingsService.LoadContentFromFolderIntoState(true);

                if (bufferId != null && recording != null)
                    await AddReplayBookmarks(recording, bufferId, requestedAt);

                Log.Information("Replay buffer save process completed successfully");

                // Restart replay buffer so subsequent saves only include new footage, unless the
                // user turned clearing off or a recording stop began while the save was completing.
                if (!_isStoppingOrStopped && Settings.Instance.ClearReplayBufferAfterSave)
                    await ResetReplayBuffer();

                return true;
            }
            finally
            {
                lock (_replaySaveLock)
                    _activeReplaySave = null;
                _replaySaveSemaphore.Release();
            }
        }

        /// <summary>
        /// Copies the recording's bookmarks that fall inside a saved replay into it, including
        /// ones integrations add later (e.g. Rainbow Six Siege after the round ends).
        /// </summary>
        private static async Task AddReplayBookmarks(Recording recording, string contentId, DateTime endedAt)
        {
            try
            {
                var content = AppState.Instance.Content.FirstOrDefault(c => c.Id == contentId);
                if (content == null)
                    return;

                TimeSpan duration = content.Duration;
                DateTime startedAt = endedAt - duration;

                List<Bookmark> InReplay(IEnumerable<Bookmark> bookmarks) => bookmarks
                    .Select(b => new Bookmark { Id = b.Id, Type = b.Type, Subtype = b.Subtype, Time = recording.StartTime + b.Time - startedAt })
                    .Where(b => b.Time >= TimeSpan.Zero && b.Time <= duration)
                    .ToList();

                // Subscribe before taking the snapshot so none fall in between; duplicates are skipped by id
                recording.BookmarkAdded += b => _ = Task.Run(() => ContentService.AddBookmarks(contentId, InReplay([b])));
                await ContentService.AddBookmarks(contentId, InReplay(recording.GetBookmarks()));
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Failed to copy bookmarks into the saved replay");
            }
        }

        /// <summary>
        /// Waits for OBS to finish writing the replay. The 'saved' signal fires only after the
        /// mux process has written the entire file, which is paced by the destination - on a
        /// network share this can take minutes. OBS has no failure signal, so this wait is
        /// resolved by OnReplaySaved (success), a mux failure line in the OBS log
        /// (ProcessLogQueueAsync), buffer teardown (DisposeOutput), or the backstop below.
        /// </summary>
        private static async Task<string?> WaitForReplaySavedAsync(ReplaySaveRequest request)
        {
            TimeSpan expected = GetReplaySaveExpectedTimeout();
            TimeSpan backstop = TimeSpan.FromMinutes(15);

            Task<string?> signal = request.Signal.Task;

            try
            {
                return await signal.WaitAsync(expected);
            }
            catch (TimeoutException) { }

            Log.Warning($"Replay save not confirmed after {expected.TotalSeconds:F0}s; the destination may be slow (network share?). Waiting up to {backstop.TotalMinutes:F0} minutes.");

            try
            {
                return await signal.WaitAsync(backstop - expected);
            }
            catch (TimeoutException) { }

            // OBS never told us how the save ended, so its mux may still be writing; mark the
            // state indeterminate so the next save waits for it instead of arming a request
            // the old mux's 'saved' signal would resolve with the wrong file.
            FailActiveReplaySave($"The replay was still being written after {backstop.TotalMinutes:F0} minutes.", obsSideStateUnknown: true);
            return await signal;
        }

        /// <summary>
        /// How long a legitimate save is expected to take: worst case flushes the whole buffer,
        /// assuming conservative ~5 MB/s sustained write for slow/network storage.
        /// </summary>
        private static TimeSpan GetReplaySaveExpectedTimeout()
        {
            int maxSizeMb = _activeEffectiveSettings?.ReplayBufferMaxSize ?? Settings.Instance.ReplayBufferMaxSize;
            return TimeSpan.FromSeconds(Math.Clamp(maxSizeMb / 5.0, 60d, 600d));
        }

        /// <summary>
        /// Fails the in-flight replay save, if any. Used when OBS logs a mux error (there is
        /// no failure signal) and when the buffer output is torn down mid-save. Pass
        /// obsSideStateUnknown when the OBS-side mux may still be running (backstop timeout).
        /// </summary>
        private static void FailActiveReplaySave(string reason, bool obsSideStateUnknown = false)
        {
            lock (_replaySaveLock)
            {
                if (_activeReplaySave == null || _activeReplaySave.Signal.Task.IsCompleted)
                    return;

                _activeReplaySave.FailureReason = reason;
                _activeReplaySave.Signal.TrySetResult(null);

                if (obsSideStateUnknown)
                    _previousSaveIndeterminate = true;
            }
        }

        /// <summary>
        /// Waits for a previously timed-out save's OBS-side mux to resolve (late 'saved'
        /// signal, failure line, or teardown). Returns false if it is still unresolved.
        /// </summary>
        private static async Task<bool> WaitForPriorSaveResolutionAsync(TimeSpan limit)
        {
            long deadline = Environment.TickCount64 + (long)limit.TotalMilliseconds;
            while (true)
            {
                lock (_replaySaveLock)
                {
                    if (!_previousSaveIndeterminate)
                        return true;
                }

                if (Environment.TickCount64 >= deadline)
                    return false;

                await Task.Delay(500);
            }
        }

        /// <summary>
        /// Called when OBS logs a replay-mux failure line (scoped to 'replay_buffer_output' by
        /// the caller). Fails the in-flight save, or resolves a previously indeterminate one.
        /// </summary>
        private static void OnReplayMuxFailureLine(string logLine)
        {
            lock (_replaySaveLock)
            {
                if (_activeReplaySave != null && !_activeReplaySave.Signal.Task.IsCompleted)
                {
                    _activeReplaySave.FailureReason = $"OBS reported a write failure: {logLine}";
                    _activeReplaySave.Signal.TrySetResult(null);
                }
                else if (_previousSaveIndeterminate)
                {
                    // The mux errored out, so nothing is writing anymore; new saves may proceed.
                    Log.Warning("A previously timed-out replay save has now failed in OBS.");
                    _previousSaveIndeterminate = false;
                }
            }
        }

        /// <summary>
        /// Lets an in-flight replay save finish before the buffer is stopped. Disposing the
        /// output blocks on the mux thread anyway (libobs joins it in destroy), so this wait
        /// is nearly free and turns a would-be orphaned file into a proper clip. The limit
        /// matches what the save flow itself considers normal for this buffer size.
        /// </summary>
        private static async Task WaitForInFlightReplaySaveAsync()
        {
            Task<string?>? pending;
            lock (_replaySaveLock)
                pending = _activeReplaySave?.Signal.Task;

            if (pending == null || pending.IsCompleted)
                return;

            TimeSpan limit = GetReplaySaveExpectedTimeout();
            Log.Information($"Waiting up to {limit.TotalSeconds:F0}s for the in-flight replay save before stopping the replay buffer...");
            try
            {
                await pending.WaitAsync(limit);
            }
            catch (TimeoutException) { }
        }

        /// <summary>
        /// Stops and restarts the replay buffer so that subsequent saves
        /// only contain footage recorded after the last save.
        /// </summary>
        private static async Task ResetReplayBuffer()
        {
            // Take the recorder lock so StopRecording cannot dispose the output between our
            // checks and Stop/Start. If a stop already holds it, skip the reset entirely.
            if (!await _recorderLock.WaitAsync(0))
            {
                Log.Information("Skipping replay buffer reset: a recording stop is in progress.");
                return;
            }

            try
            {
                var buffer = _bufferOutput;
                if (buffer == null || _isStoppingOrStopped)
                    return;

                Log.Information("Resetting replay buffer...");

                bool started = await buffer.ResetAsync(TimeSpan.FromSeconds(30));
                await ResetWebcamReplayBuffer();

                if (!started)
                {
                    string error = buffer.LastError ?? "Unknown error";
                    Log.Error($"Failed to restart replay buffer after reset: {error}");
                    if (_alwaysOnBuffer != null)
                        StopAlwaysOnBufferCore(failed: true);
                }
                else
                {
                    Log.Information("Replay buffer restarted successfully");
                }
            }
            finally
            {
                _recorderLock.Release();
            }
        }

        /// <summary>
        /// Processes OBS log messages from the queue asynchronously.
        /// This runs on a background thread to prevent blocking OBS's internal logging thread.
        /// </summary>
        private static async Task ProcessLogQueueAsync()
        {
            await foreach (var (level, message) in _logChannel.Reader.ReadAllAsync())
            {
                try
                {
                    if (message.Contains("there's no UI task handler") || message.Contains("segra_track_probe") || message.Contains("CoInitializeEx failed") || message.Contains("NVAudioEffects") || message.Contains("NVVideoEffects") || message.Contains("update_hook_file") || message.StartsWith("send_off_encoder_packet: Encoder packet timing for PTS") || (message.StartsWith("send_interleaved: Track") && message.Contains("encoder packet timing")))
                        continue;

                    switch ((ObsLogLevel)level)
                    {
                        case ObsLogLevel.Error:
                            Log.Error("{ObsMessage}", message);
                            break;
                        case ObsLogLevel.Warning:
                            Log.Warning("{ObsMessage}", message);
                            break;
                        case ObsLogLevel.Debug:
                            Log.Debug("{ObsMessage}", message);
                            break;
                        default:
                            Log.Information("{ObsMessage}", message);
                            break;
                    }

                    if (message.Contains("capture window no longer exists, terminating capture"))
                    {
                        // Some games will show the "capture window no longer exists" message when they are still running, so we wait a second to make sure it's not a false positive
                        Log.Information("Capture window no longer exists, waiting a second to make sure it's not a false positive.");
                        await Task.Delay(1000);
                        Log.Information("Checking if hook is still active: {_isStillHookedAfterUnhook}", _isStillHookedAfterUnhook);

                        // Check if any output is still active
                        if ((_output != null || _bufferOutput != null) && !_isStillHookedAfterUnhook)
                        {
                            Log.Information("Capture stopped. Stopping recording.");
                            _ = Task.Run(() => StopRecording());
                        }
                        _isStillHookedAfterUnhook = false;
                    }

                    // This means the game is still running after unhooking. We need this to prevent the method above to accidentally stop the recording.
                    if (message.Contains("existing hook found"))
                    {
                        _isStillHookedAfterUnhook = true;
                    }

#if !WINDOWS
                    // The screen-share dialog was cancelled or the portal failed (screencast-portal.c)
                    if (message.Contains("[pipewire] Failed to") || message.Contains("[pipewire] Error") || message.Contains("[portals] Error"))
                        _portalFailed = true;
#endif

                    // libobs rebuilds a lost D3D11 device when the probe display presents (d3d11-rebuild.cpp).
                    if (message.Contains("Rebuilding all assets"))
                    {
                        _lastDeviceRebuildUtc = DateTime.UtcNow;
                        Log.Warning("Graphics device was reset; libobs rebuilt it in place");
                    }

                    // A removed device is normally rebuilt within the same frame, so only restart when no rebuild follows.
                    if (message.Contains("Device Removed Reason") && Interlocked.Exchange(ref _deviceRemovedCheckPending, 1) == 0)
                    {
                        DateTime removedAtUtc = DateTime.UtcNow;
                        string removedLine = message.Trim();
                        _ = Task.Run(async () =>
                        {
                            await Task.Delay(3000);
                            Interlocked.Exchange(ref _deviceRemovedCheckPending, 0);
                            if (_lastDeviceRebuildUtc < removedAtUtc)
                                RecorderHealthService.MarkRecorderLost(removedLine);
                        });
                    }

                    // The replay mux thread has no failure signal; these warn lines from
                    // obs-ffmpeg-mux.c are the only evidence a replay save failed. Fail the
                    // pending save immediately instead of waiting out the timeout. Scoped to
                    // the replay output's log prefix ("[ffmpeg muxer: 'replay_buffer_output']")
                    // so a session/HLS muxer failure can't kill a healthy replay save.
                    if ((_activeReplaySave != null || _previousSaveIndeterminate) &&
                        message.Contains("'replay_buffer_output'") &&
                        (message.Contains("Failed to create process pipe") ||
                         message.Contains("Could not write headers for file") ||
                         message.Contains("Could not write packet for file") ||
                         message.Contains("Failed to create muxer thread") ||
                         message.Contains("Could not save buffer because")))
                    {
                        OnReplayMuxFailureLine(message.Trim());
                    }

                    // Parse window dimensions from OBS game capture logs
                    if (message.Contains("BufferDesc.Width:"))
                    {
                        var match = BufferDescWidthRegex().Match(message);
                        if (match.Success && uint.TryParse(match.Groups[1].Value, out uint width))
                        {
                            CapturedWindowWidth = width;
                            Log.Information($"Captured window width: {width}");
                        }
                    }

                    if (message.Contains("BufferDesc.Height:"))
                    {
                        var match = BufferDescHeightRegex().Match(message);
                        if (match.Success && uint.TryParse(match.Groups[1].Value, out uint height))
                        {
                            CapturedWindowHeight = height;
                            Log.Information($"Captured window height: {height}");
                        }
                    }

                }
                catch (Exception e)
                {
                    Log.Error(e.ToString());
                    if (e.StackTrace != null)
                    {
                        Log.Error(e.StackTrace);
                    }
                }
            }
        }

        public static async Task InitializeAsync()
        {
            // Detect GPU vendor early in initialization
            DetectGpuVendor();

            if (IsInitialized)
                return;

            // Set by the CI UI smoke test, whose runner has no GPU
            if (Environment.GetEnvironmentVariable("SEGRA_SKIP_OBS") == "1")
            {
                Log.Information("SEGRA_SKIP_OBS is set, skipping OBS");
                AppState.Instance.HasLoadedObs = true;
                return;
            }

            try
            {
                await CheckIfExistsOrDownloadAsync();
            }
            catch (Exception ex)
            {
                Log.Error($"OBS installation failed: {ex.Message}");
#if WINDOWS
                // A running game keeps the previous graphics-hook loaded, so the update can't replace it
                bool hookInUse = ex is UnauthorizedAccessException or IOException
                    && ex.Message.Contains("graphics-hook", StringComparison.OrdinalIgnoreCase);
                await MessageService.ShowModal(
                    "Recorder Error",
                    hookInUse
                        ? "The recorder could not be updated because a game is still using the old capture hook. Please close all games, then restart Segra."
                        : "The recorder installation failed. Please check your internet connection and try again. If you have any games running, please close them and restart Segra.",
                    "error",
                    hookInUse ? "Close your game and restart Segra" : "Could not install recorder"
                );
#else
                await MessageService.ShowModal(
                    "Recorder not found",
                    "Segra's Linux recorder needs OBS Studio's libraries (libobs). Install OBS with your package manager, for example:\n\n    sudo apt install obs-studio\n\nThen restart Segra.",
                    "error",
                    "OBS Studio not found"
                );
#endif
                AppState.Instance.HasLoadedObs = true;
                return;
            }

#if WINDOWS
            // Probe NVENC capabilities in the background (cached in AppData until the GPU,
            // driver or OBS bundle changes) so encoder setup can disable unsupported features
            // like b-frames. The test exe ships with the OBS bundle, so this must run after
            // CheckIfExistsOrDownloadAsync.
            NvencCapsService.StartProbe();
#endif

            if (Obs.IsInitialized)
                throw new Exception("Error: OBS is already initialized.");

            // Start the log queue processor before setting the log handler
            _ = Task.Run(ProcessLogQueueAsync);

            try
            {
                // Initialize OBS using ObsKit.NET fluent API
#if WINDOWS
                string baseDir = AppContext.BaseDirectory;
                // OBS 33+ bundles keep each module in core/<module>/
                bool coreLayout = Directory.Exists(Path.Combine(baseDir, "core"));
                string obsModulePath = coreLayout ? Path.Combine(baseDir, "core", "%module%") : Path.Combine(baseDir, "obs-plugins", "64bit");
                string obsModuleDataPath = coreLayout ? Path.Combine(baseDir, "core", "%module%", "data") : Path.Combine(baseDir, "data", "obs-plugins", "%module%");
                string obsDataPath = Path.Combine(baseDir, "data", "libobs");
                Log.Information($"OBS runtime paths: data='{obsDataPath}', modules='{obsModulePath}'");
#else
                // The launcher/re-exec resolves the OBS runtime and passes paths via env vars.
                string obsModulePath = Environment.GetEnvironmentVariable("SEGRA_OBS_MODULE_PATH") ?? "./obs-plugins/";
                string obsModuleDataPath = Environment.GetEnvironmentVariable("SEGRA_OBS_MODULE_DATA_PATH") ?? "./data/obs-plugins/%module%/";
                string obsDataPath = Environment.GetEnvironmentVariable("SEGRA_OBS_DATA_PATH") ?? "./data/libobs/";
                Log.Information($"Linux OBS runtime: data='{obsDataPath}', modules='{obsModulePath}'");
#endif
                _obsContext = Obs.Initialize(config =>
                {
                    config
                        .WithLocale("en-US")
                        .WithDataPath(obsDataPath)
                        .WithModulePath(obsModulePath, obsModuleDataPath)
#if !WINDOWS
                        .ForHeadlessOperation()
#endif
                        .WithVideo(v => v
                            .Resolution(IdleCanvasWidth, IdleCanvasHeight)
                            .Fps(IdleFps))
                        .WithAudio(a => a
                            .WithSampleRate(44100)
                            .WithSpeakers(SpeakerLayout.Stereo))
                        .WithLogging((level, message) =>
                        {
                            try
                            {
                                // Queue the message for async processing - this is non-blocking
                                // Some libobs messages end with '\n', which adds a blank line after the log entry
                                _logChannel.Writer.TryWrite(((int)level, message.TrimEnd()));
                            }
                            catch
                            {
                                // Silently ignore marshaling errors to never block OBS
                            }
                        })
                        .WithCrashHandler(RecorderHealthService.OnLibobsCrash);
                });

                // Disable auto-dispose for manual resource management
                Obs.AutoDispose = false;

                InstalledOBSVersion = Obs.Version;
                Log.Information("OBS version: " + InstalledOBSVersion);

                // Set available encoders in state
                SetAvailableEncodersInState();

                IsInitialized = true;
                AppState.Instance.HasLoadedObs = true;
                Log.Information("OBS initialized successfully!");

                AppState.Instance.MaxAudioTracks = ObsAudioTrackLimit.Value;

                // Hotkeys register through OBS's own hotkey system, so this can only run
                // once OBS is initialized. A failure here must not be reported as an OBS
                // initialization failure - OBS itself is already up at this point.
                try
                {
                    HotkeyCaptureService.Start();
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Failed to register hotkeys");
                }

                _ = Task.Run(RecoveryService.CheckForOrphanedFilesAsync);
                RecorderHealthService.StartWatchdog();
                SyncAlwaysOnBuffer();
#if WINDOWS
                _ = CreateDeviceLossProbeAsync();
#endif
                _ = GameDetectionService.StartAsync();
                BackgroundWork.ScheduleMemoryRelease();
            }
            catch (Exception ex)
            {
                Log.Error($"Failed to initialize OBS: {ex.Message}");
                await MessageService.ShowModal(
                    "Recorder Error",
                    "Failed to initialize the recorder. Please check the logs for more details.",
                    "error",
                    "Could not initialize recorder"
                );
                AppState.Instance.HasLoadedObs = true;
            }
        }

        public static void Shutdown()
        {
            _isExiting = true;
            CancelPendingStart();

            if (!IsInitialized)
            {
                Log.Information("OBS is not initialized, skipping shutdown");
                return;
            }

            // Let an in-flight start or stop finish before OBS is torn down
            if (!_recorderLock.Wait(TimeSpan.FromSeconds(5)))
            {
                Log.Warning("Recorder is still busy; skipping OBS shutdown");
                return;
            }

            try
            {
                Log.Information("Shutting down OBS...");

                HotkeyCaptureService.Stop();

                // Manually clean up all resources since AutoDispose is false
                DisposeOutput();
                DisposeSources();
                DisposeEncoders();

#if WINDOWS
                _deviceLossProbe?.Dispose();
                _deviceLossProbe = null;
#endif

                // Dispose the OBS context last
                _obsContext?.Dispose();
                _obsContext = null;

                IsInitialized = false;
                Log.Information("OBS shutdown completed successfully");
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Error during OBS shutdown");
            }
            finally
            {
                _recorderLock.Release();
            }
        }

        // Not for process-exit stops: launcher chains exit PIDs while the start moves on to the real game
        private static void CancelPendingStart() =>
            Interlocked.Exchange(ref _userStop, new CancellationTokenSource()).Cancel();

#if WINDOWS
        // libobs only detects a lost D3D11 device when presenting a swap chain, and rebuilds it right there
        // (libobs-d3d11/d3d11-rebuild.cpp). Segra renders to no window, so this hidden display supplies the present.
        private static PreviewDisplay? _deviceLossProbe;

        private static async Task CreateDeviceLossProbeAsync()
        {
            try
            {
                nint windowHandle = await OBSWindow.HandleReady.Task;
                _deviceLossProbe = new PreviewDisplay(windowHandle, 16, 16);
                Log.Information("Device-loss probe display created");
            }
            catch (Exception ex)
            {
                Log.Warning($"Could not create the device-loss probe display: {ex.Message}");
            }
        }

        private enum GpuSchedulingClass { Idle, BelowNormal, Normal, AboveNormal, High, Realtime }

        [LibraryImport("gdi32.dll")]
        private static partial int D3DKMTGetProcessSchedulingPriorityClass(nint process, out GpuSchedulingClass priorityClass);

        [LibraryImport("gdi32.dll")]
        private static partial int D3DKMTSetProcessSchedulingPriorityClass(nint process, GpuSchedulingClass priorityClass);

        private static readonly object _gpuPriorityLock = new();
        private static GpuSchedulingClass? _idleGpuSchedulingClass;

        private static void SetGpuSchedulingClass(GpuSchedulingClass priorityClass)
        {
            using var process = Process.GetCurrentProcess();
            if (D3DKMTGetProcessSchedulingPriorityClass(process.Handle, out var current) == 0 && current == priorityClass)
                return;

            int status = D3DKMTSetProcessSchedulingPriorityClass(process.Handle, priorityClass);
            if (status == 0)
                Log.Information($"GPU priority set to {priorityClass}");
            else
                Log.Warning($"Failed to set GPU priority to {priorityClass}: 0x{status:X8}");
        }
#endif

        private static void SetRecordingGpuPriority(bool recording)
        {
#if WINDOWS
            lock (_gpuPriorityLock)
            {
                if (recording)
                {
                    // libobs never changes the class on Intel adapters
                    if (AppState.Instance.GpuVendor == GpuVendor.Intel)
                        return;

                    if (_idleGpuSchedulingClass == null)
                    {
                        using var process = Process.GetCurrentProcess();
                        if (D3DKMTGetProcessSchedulingPriorityClass(process.Handle, out var current) != 0)
                            return;
                        _idleGpuSchedulingClass = current;
                    }
                    SetGpuSchedulingClass(Settings.Instance.GpuPriority == GpuPriority.Realtime ? GpuSchedulingClass.Realtime : GpuSchedulingClass.High);
                }
                else if (_idleGpuSchedulingClass is { } idle)
                {
                    _idleGpuSchedulingClass = null;
                    SetGpuSchedulingClass(idle);
                }
            }
#endif
        }

        public static void ApplyGpuPrioritySetting()
        {
#if WINDOWS
            lock (_gpuPriorityLock)
            {
                if (_idleGpuSchedulingClass != null)
                    SetRecordingGpuPriority(true);
            }
#endif
        }

        // Bounded variants for exit paths: a wedged libobs must never keep Segra from exiting.
        public static bool TryStopRecording(TimeSpan timeout)
        {
            _isExiting = true;
            try
            {
                Task stop = Task.Run(async () =>
                {
                    await StopRecording(userRequested: true);
                    while (AppState.Instance.IsFinishingRecording)
                        await Task.Delay(100);
                });
                if (stop.Wait(timeout))
                    return true;

                Log.Warning($"StopRecording did not finish within {timeout.TotalSeconds:F0}s; continuing");
                return false;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Error stopping recording");
                return false;
            }
        }

        public static void TryShutdown(TimeSpan timeout)
        {
            try
            {
                if (!Task.Run(Shutdown).Wait(timeout))
                    Log.Warning($"OBS shutdown did not finish within {timeout.TotalSeconds:F0}s; continuing");
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Error during OBS shutdown");
            }
        }

        private static string? GetActiveEncoderId(EffectiveRecordingSettings eff) =>
            _hdrEncoderId ?? eff.Codec?.InternalEncoderId;

        private static void CapHardwareH264Width(ref uint outputWidth, ref uint outputHeight, string? encoderId)
        {
            if (outputWidth <= MaxHardwareH264Width || encoderId == null
                || EncoderInfo.Get(encoderId) is not { IsHardware: true, Codec: "h264" })
                return;

            outputHeight = (uint)(Math.Round(outputHeight * ((double)MaxHardwareH264Width / outputWidth) / 4.0) * 4);
            outputWidth = MaxHardwareH264Width;

            Log.Information($"Downscaling to {outputWidth}x{outputHeight}, the widest {encoderId} can encode");
        }

        /// <summary>
        /// Configures OBS video settings based on the provided dimensions.
        /// </summary>
        /// <param name="is4by3">True if the content was detected as 4:3 and stretched to 16:9.</param>
        private static void ResetVideoSettings(out bool is4by3, uint? customFps = null, uint? customOutputWidth = null, uint? customOutputHeight = null, string? customResolution = null, string? encoderId = null)
        {
            SettingsService.GetPrimaryMonitorResolution(out uint baseWidth, out uint baseHeight);

            // Use custom values if provided, otherwise use defaults
            baseWidth = customOutputWidth ?? baseWidth;
            baseHeight = customOutputHeight ?? baseHeight;

            // Get the maximum height from resolution setting (per-game override may substitute the resolution)
            SettingsService.GetResolution(customResolution ?? Settings.Instance.Resolution, out uint maxWidth, out uint maxHeight);

            // Calculate output dimensions respecting the max height cap while preserving aspect ratio
            uint outputWidth = baseWidth;
            uint outputHeight = baseHeight;

            // Check if the input aspect ratio is close to 4:3 (1.33)
            double aspectRatio = (double)baseWidth / baseHeight;
            is4by3 = Math.Abs(aspectRatio - 4.0 / 3.0) < 0.1 && Settings.Instance.Stretch4By3;

            // If the content is 4:3 and stretching is enabled, stretch it to 16:9 while preserving height
            // Only modify output dimensions, not base dimensions (base = actual capture size)
            if (is4by3)
            {
                // Calculate 16:9 width based on the current height for output only
                outputWidth = (uint)(baseHeight * (16.0 / 9.0));
                Log.Information($"Stretching 4:3 content to 16:9: {baseWidth}x{baseHeight} -> {outputWidth}x{outputHeight}");
            }

            // If content height exceeds max height setting, downscale proportionally
            if (outputHeight > maxHeight)
            {
                double scale = (double)maxHeight / outputHeight;
                outputWidth = (uint)(outputWidth * scale);
                outputHeight = maxHeight;

                // Round to nearest multiple of 4 (required by video encoders)
                // Example: 1279 → 1280 instead of OBS rounding down to 1276
                outputWidth = (uint)(Math.Round(outputWidth / 4.0) * 4);
                outputHeight = (uint)(Math.Round(outputHeight / 4.0) * 4);

                Log.Information($"Downscaling from {baseWidth}x{baseHeight} to {outputWidth}x{outputHeight} (max height: {maxHeight})");
            }

            CapHardwareH264Width(ref outputWidth, ref outputHeight, encoderId);

            _currentBaseWidth = baseWidth;
            _currentBaseHeight = baseHeight;
            _currentOutputWidth = outputWidth;
            _currentOutputHeight = outputHeight;

            // Coming from a clean idle canvas there is nothing to flush, and the flush would wait out an idle frame
            if (!_videoIdle)
                FlushGraphicsTasks();
            _videoIdle = false;

            // Must be set on every reset: OBSKit reuses its settings object, so a prior HDR
            // recording would otherwise leave the next SDR one in P010/PQ.
            Obs.SetVideo(v =>
            {
                v.BaseResolution(baseWidth, baseHeight)
                 .OutputResolution(outputWidth, outputHeight)
                 .Fps(customFps ?? 60);

                if (_isHdrRecording)
                    v.Hdr();
                else
                    v.Sdr();
            });
        }

        private static void ResetVideoToIdle()
        {
            // A reset on broken graphics can hang (issue 231)
            if (!IsInitialized || _isExiting || RecorderHealthService.IsRecorderLost)
                return;

            try
            {
                FlushGraphicsTasks();
                Obs.SetVideo(v => v
                    .BaseResolution(IdleCanvasWidth, IdleCanvasHeight)
                    .OutputResolution(IdleCanvasWidth, IdleCanvasHeight)
                    .Fps(IdleFps)
                    .Sdr());
                _videoIdle = true;
            }
            catch (Exception ex)
            {
                Log.Warning($"Failed to reset video to idle: {ex.Message}");
            }
        }

        // obs_reset_video drops queued graphics tasks, which is where destroyed display captures release their DXGI duplicator
        // (https://github.com/obsproject/obs-studio/pull/14004)
        private static void FlushGraphicsTasks()
        {
            if (Obs.WaitForDestroyQueue())
                Obs.QueueTask(ObsTaskType.Graphics, () => { }, wait: true);
        }

        // Effective recording settings (global overlaid with per-game overrides) resolved at the start of
        // the active recording. Consumed by StartRecording, OnRecordingStopped and the hotkey handler so
        // they all agree on the same values for the duration of the recording.
        private static EffectiveRecordingSettings? _activeEffectiveSettings;
        public static EffectiveRecordingSettings? ActiveEffectiveSettings => _activeEffectiveSettings;

        public static bool StartRecording(string name = "Manual Recording", string exePath = "Unknown", bool startManually = false, int? pid = null)
        {
            // Read before waiting for the lock, so a user stop while this start is queued cancels it too
            CancellationToken cancel = Volatile.Read(ref _userStop).Token;
            bool started = false;
            // Held for the whole call (not just a wait-then-release at entry) so Start and Stop can never interleave.
            _recorderLock.Wait();
            try
            {
                StopAlwaysOnBufferCore();
                started = StartRecordingCore(name, exePath, startManually, pid, cancel);
                return started;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Failed to start recording");
                AppState.Instance.PreRecording = null;
                GameDetectionService.PreventRetryRecording = true;

                // A failed video reset means libobs's graphics are gone for this process; every later start would fail the same way.
                // Marked before the cleanup so its idle video reset is skipped.
                bool videoLost = ex is ObsKit.NET.Exceptions.ObsVideoResetException;
                if (videoLost)
                    RecorderHealthService.MarkRecorderLost(ex.Message);

                try
                {
                    DisposeRecording();
                }
                catch (Exception cleanupEx)
                {
                    Log.Error(cleanupEx, "Cleanup after the failed start also failed");
                }

                if (!videoLost)
                {
                    Task.Run(() => ShowModal("Recording failed", "Failed to start recording. Check the log for more details.", "error"));
                    Task.Run(() => PlaySound("error"));
                }

                return false;
            }
            finally
            {
                _recorderLock.Release();

                if (!started)
                    SyncAlwaysOnBuffer();
            }
        }

        private static bool StartRecordingCore(string name, string exePath, bool startManually, int? pid, CancellationToken cancel, bool alwaysOn = false)
        {
#if !WINDOWS
            _portalFailed = false;
#endif
            if (!IsOBSInstalled())
            {
                Log.Information("OBS is not installed. Skipping recording.");
                AppState.Instance.PreRecording = null;
                return false;
            }

            if (!IsInitialized)
            {
                Log.Information("OBS is not initialized. Skipping recording.");
                AppState.Instance.PreRecording = null;
                return false;
            }

            if (IsHeldForSleep)
            {
                Log.Information("The system is going to sleep or just woke up. Skipping recording.");
                AppState.Instance.PreRecording = null;
                return false;
            }

            // Resolve global settings overlaid with any per-game overrides for this game.
            // Note: the static _activeEffectiveSettings is only published once the early-return guards
            // below have passed, so a blocked start attempt can never clobber an active recording's settings.
            EffectiveRecordingSettings eff = GameSettingsService.Resolve(exePath);
            var startSettings = alwaysOn ? null : MessageService.GetRecordingStartSettings();
            bool splitIntoMatches = Settings.Instance.SplitSessionsIntoMatches;
            if (alwaysOn)
                eff.RecordingMode = RecordingMode.Buffer;

            bool isReplayBufferMode = eff.RecordingMode == RecordingMode.Buffer;
            bool isSessionMode = eff.RecordingMode == RecordingMode.Session;
            bool isHybridMode = eff.RecordingMode == RecordingMode.Hybrid;

            string fileName = Path.GetFileName(exePath);

            // Prevent starting if any output is already active
            if (_bufferOutput != null || _output != null)
            {
                Log.Information("A recording or replay buffer is already in progress.");
                AppState.Instance.PreRecording = null;
                return false;
            }

            // Publish the effective settings only now that we know no other recording is active, so a
            // blocked start can never overwrite the in-progress recording's settings. The disk-space
            // checks below intentionally run after this so they estimate using the per-game bitrate.
            _activeEffectiveSettings = eff;

            // Prevent starting if any of the system, recording or temp drives are almost full.
            // The always-on buffer lives in memory until a save, so it skips these checks.
            List<StorageService.FullDrive> fullDrives = StorageService.GetFullDrives();
            if (!alwaysOn && fullDrives.Count > 0)
            {
                string drivesText = string.Join(", ", fullDrives.Select(d => $"{d.Label} ({d.Root.TrimEnd('\\')}) only has {d.FreeGb:F1} GB free"));
                Log.Error($"Cannot start recording, drive(s) below {StorageService.MinimumSystemFreeSpaceBytes / StorageService.BYTES_PER_GB} GB free: {drivesText}");
                // Stop the game detection polling loop from retrying until the user switches foreground window
                GameDetectionService.PreventRetryRecording = true;
                Task.Run(() => ShowModal("Not enough disk space", $"Recording cannot start because {drivesText}. Free up some space and try again.", "error"));
                Task.Run(() => PlaySound("error"));
                AppState.Instance.PreRecording = null;
                return false;
            }

            // Prevent starting if the recording drive does not have enough free space to record at the
            // configured bitrate (same threshold the in-recording monitor would immediately stop at).
            long? freeBytes = StorageService.GetContentDriveFreeBytes();
            long freeSpaceThreshold = GetRecordingFreeSpaceThresholdBytes();
            if (!alwaysOn && freeBytes != null && freeBytes.Value < freeSpaceThreshold)
            {
                double freeMb = freeBytes.Value / (1024.0 * 1024.0);
                long thresholdMb = freeSpaceThreshold / (1024 * 1024);
                Log.Error($"Cannot start recording, recording drive low on space ({freeMb:F0} MB free, need {thresholdMb} MB for the configured bitrate).");
                // Stop the game detection polling loop from retrying until the user switches foreground window
                GameDetectionService.PreventRetryRecording = true;
                Task.Run(() => ShowModal("Not enough disk space", $"Recording cannot start because the recording drive only has {freeMb:F0} MB free. Free up some space and try again.", "error"));
                Task.Run(() => PlaySound("error"));
                AppState.Instance.PreRecording = null;
                return false;
            }

            // Reset the stopping flag when starting a new recording
            _isStoppingOrStopped = false;
            _unexpectedStopHandled = 0;

            // Decide HDR up front (the canvas color space cannot change once recording starts) and
            // switch to an HDR-capable encoder when the captured display is in HDR mode.
            _isHdrRecording = false;
            _hdrEncoderId = null;
#if WINDOWS
            _isHdrDisplay = false;
            try
            {
                // Base HDR on the monitor whose content we actually capture: for a game, the monitor
                // the game window is on (so a game on an SDR monitor is never forced to PQ); for a
                // manual recording, the selected display.
                string? hdrTargetDeviceId = startManually
                    ? GetCaptureTargetDeviceId()
                    : ResolveGameHdrTargetDeviceId(cancel);
                _isHdrDisplay = DisplayConfigService.IsDisplayHdrActive(hdrTargetDeviceId);

                if (_isHdrDisplay)
                {
                    if (!eff.EnableHdr)
                    {
                        Log.Information("HDR recording is disabled in settings; tone-mapping HDR to SDR.");
                    }
                    else
                    {
                        string userEncoderId = eff.Codec?.InternalEncoderId ?? string.Empty;
                        string? hdrEncoderId = EncoderInfo.FindHdrCapable(userEncoderId)?.Id;
                        if (hdrEncoderId != null && _hdrStartFailedEncoders.Contains(hdrEncoderId))
                        {
                            Log.Warning($"HDR encoder '{hdrEncoderId}' failed to start earlier; tone-mapping HDR to SDR.");
                        }
                        else if (hdrEncoderId != null)
                        {
                            _isHdrRecording = true;
                            _hdrEncoderId = hdrEncoderId;
                            if (!string.Equals(hdrEncoderId, userEncoderId, StringComparison.OrdinalIgnoreCase))
                                Log.Information($"HDR display detected; using HDR-capable encoder '{hdrEncoderId}' instead of '{userEncoderId}'");
                            Log.Information("Recording in HDR (Rec.2100 PQ, 10-bit P010)");
                        }
                        else
                        {
                            Log.Warning("HDR display detected but no HDR-capable (HEVC/AV1) encoder is available; tone-mapping HDR to SDR.");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warning($"HDR detection failed, recording in SDR: {ex.Message}");
                _isHdrRecording = false;
                _hdrEncoderId = null;
                _isHdrDisplay = false;
            }
#endif

            // Clean slate before creating new objects: dispose any stale scene/sources/encoders left by a
            // skipped or partial teardown. No-op on the normal path where StopRecording already cleaned up.
            DisposeOutput();
            DisposeSources();
            DisposeEncoders();

            // Configure video settings specifically for this recording/buffer
            var displaySize = startManually ? GetSelectedDisplaySize() : null;
            ResetVideoSettings(out _, customFps: (uint)eff.FrameRate, customOutputWidth: displaySize?.Width, customOutputHeight: displaySize?.Height,
                customResolution: eff.Resolution, encoderId: GetActiveEncoderId(eff));

            _mainScene = new Scene("Recording Scene");
            Log.Information("Created recording scene");

            // For manual recording, use display capture directly without game hooking
            if (startManually)
            {
                Log.Information("Manual recording started - using display capture");
                // The always-on buffer restarts often; a missing display shouldn't raise a modal each time
                AddMonitorCapture(warnIfNotFound: !alwaysOn);
                // Use base dimensions for bounds - scene canvas is at base resolution
                _displayItem?.SetBounds(ObsBoundsType.ScaleInner, _currentBaseWidth, _currentBaseHeight).SetPosition(0, 0);
            }
#if WINDOWS
            else
            {
                // Layers, bottom to top: display capture, window capture, game capture
                AddMonitorCapture();
                // A launcher's game exe can start before the sources exist, so take the latest one
                string? preRecordingExe = AppState.Instance.PreRecording?.Exe;
                string captureFileName = string.IsNullOrEmpty(preRecordingExe) ? fileName : Path.GetFileName(preRecordingExe);
                _captureWindowSpec = $"*:*:{captureFileName}";
                AddWindowCapture(_captureWindowSpec);

                // The game hook serves one app per game, so leave it to OBS Studio while it streams or records
                if (ObsStudioOutput.IsStreamingOrRecording())
                    Log.Information("OBS Studio is streaming or recording, skipping game capture");
                else if (IsGameHookTaken(captureFileName))
                    Log.Information("Another app has the game hook, skipping game capture");
                else
                    AddGameCapture(_captureWindowSpec, withHookTimeout: true);

                // Try to get the window dimensions for the game
                if (WindowUtils.GetWindowDimensionsByPreRecordingExeOrPid(out uint windowWidth, out uint windowHeight, cancel))
                {
                    ResetVideoSettings(
                        out bool is4by3,
                        customFps: (uint)eff.FrameRate,
                        customOutputWidth: windowWidth,
                        customOutputHeight: windowHeight,
                        customResolution: eff.Resolution,
                        encoderId: GetActiveEncoderId(eff)
                    );

                    // Scene item bounds must use BASE dimensions (not output) because the scene canvas is at base resolution.
                    // For 4:3 content: base is 4:3, output is 16:9 - OBS handles the stretch at the output level.
                    // For non-4:3: base == output, ScaleInner ensures content scales with black bars if window shrinks.
                    _captureBoundsType = is4by3 ? ObsBoundsType.Stretch : ObsBoundsType.ScaleInner;
                    ApplyCaptureBounds(_gameCaptureItem);
                    ApplyCaptureBounds(_windowCaptureItem);
                    ApplyCaptureBounds(_displayItem);

                    FollowGameMonitor(WindowUtils.TryGetPreRecordingWindowHandle());
                }
                else
                {
                    if (cancel.IsCancellationRequested)
                        Log.Information("Recording start cancelled");
                    AppState.Instance.PreRecording = null;
                    DisposeRecording();
                    return false;
                }
            }
#else
            else
            {
                // Linux: graphics-hook game_capture does not exist; record the desktop via PipeWire.
                Log.Information("Linux game recording - using desktop (PipeWire) capture");
                AddMonitorCapture();
                _displayItem?.SetBounds(ObsBoundsType.ScaleInner, _currentBaseWidth, _currentBaseHeight).SetPosition(0, 0);
            }

            if (!FitCanvasToPortalScreen(eff, cancel))
            {
                AppState.Instance.PreRecording = null;
                DisposeRecording();
                return false;
            }
#endif

            // Fastest retries the hook every 0.2s instead of 2s. If it hasn't hooked by then it
            // isn't going to, so back off instead of retrying that fast for the whole session.
            // Bound to this start's source so a quick handoff can't cut the next recording's window short.
            var gameCapture = GameCaptureSource;
            gameCapture?.SetHookRate(GameCapture.HookRate.Fastest);
            _ = Task.Run(async () =>
            {
                await Task.Delay(FastHookWindowMs);
                try { if (gameCapture != null && gameCapture == GameCaptureSource) gameCapture.SetHookRate(GameCapture.HookRate.Normal); }
                catch (Exception ex) { Log.Warning($"Failed to reset game capture hook rate: {ex.Message}"); }
            });

            // Set scene as program output (channel 0)
            Obs.SetOutputSource(_mainScene);

            // OBS doesn't try to hook until the scene is live, so give it a moment here rather
            // than opening the recording on display capture for a hook that was about to land.
            for (int i = 0; i < HookWaitMs / 50 && GameCaptureSource?.IsHooked == false && !cancel.IsCancellationRequested; i++)
                cancel.WaitHandle.WaitOne(50);
#if WINDOWS
            if (GameCaptureSource?.IsHooked == true)
                WaitHandle.WaitAny([_colorSpaceChecked.WaitHandle, cancel.WaitHandle], ColorSpaceCheckWaitMs);
#endif

            if (cancel.IsCancellationRequested)
            {
                Log.Information("Recording start cancelled");
                AppState.Instance.PreRecording = null;
                DisposeRecording();
                return false;
            }

#if WINDOWS
            // The hook can report its real size after the window size was used, so redo the 4:3 check
            if (Settings.Instance.Stretch4By3 && _captureBoundsType != ObsBoundsType.Stretch && GameCaptureSource?.IsHooked == true
                && CapturedWindowWidth is uint hookedWidth && CapturedWindowHeight is uint hookedHeight && hookedHeight > 0
                && Math.Abs((double)hookedWidth / hookedHeight - 4.0 / 3.0) < 0.1)
            {
                ResetVideoSettings(
                    out bool hookedIs4by3,
                    customFps: (uint)eff.FrameRate,
                    customOutputWidth: hookedWidth,
                    customOutputHeight: hookedHeight,
                    customResolution: eff.Resolution,
                    encoderId: GetActiveEncoderId(eff)
                );
                _captureBoundsType = hookedIs4by3 ? ObsBoundsType.Stretch : ObsBoundsType.ScaleInner;
                ApplyCaptureBounds(_gameCaptureItem);
            }
#endif

            string encoderId = GetActiveEncoderId(eff)!;
            Log.Information($"Using encoder: {encoderId}{(_isHdrRecording ? " (HDR)" : "")}");

            using var videoEncoderSettings = new ObsKit.NET.Core.Settings();
            videoEncoderSettings.Set("keyint_sec", 1);

            // Encoder families expose different settings schemas, so each is configured on its own
            // terms rather than configuring one and patching for the others. VAAPI (the Linux GPU
            // path) is the second family; NVENC/QSV/AMF/x264 share the schema below.
            if (IsVaapiEncoder(encoderId))
            {
                ConfigureVaapiVideoEncoder(videoEncoderSettings, encoderId, eff);
            }
            else
            {
                // Only AMF has a preset by this name, the other encoders keep their default preset
                if (encoderId.Contains("amf", StringComparison.OrdinalIgnoreCase))
                    videoEncoderSettings.Set("preset", "Quality");
                // HEVC needs the Main 10 profile for 10-bit HDR; AV1 derives bit depth from the P010 input.
                videoEncoderSettings.Set("profile", _isHdrRecording && EncoderInfo.Get(encoderId)?.Codec == "hevc" ? "main10" : "high");
                videoEncoderSettings.Set("use_bufsize", true);
                videoEncoderSettings.Set("rate_control", eff.RateControl);

                switch (eff.RateControl)
                {
                    case "CBR":
                        int targetBitrateKbps = eff.Bitrate * 1000;
                        videoEncoderSettings.Set("bitrate", targetBitrateKbps);
                        videoEncoderSettings.Set("max_bitrate", targetBitrateKbps);
                        videoEncoderSettings.Set("bufsize", targetBitrateKbps);
                        break;

                    case "VBR":
                        int minBitrateKbps = eff.MinBitrate * 1000;
                        int maxBitrateKbps = eff.MaxBitrate * 1000;
                        videoEncoderSettings.Set("bitrate", minBitrateKbps);
                        videoEncoderSettings.Set("max_bitrate", maxBitrateKbps);
                        videoEncoderSettings.Set("bufsize", maxBitrateKbps);
                        break;

                    case "CRF":
                        // Software x264 path mainly; no explicit bitrate
                        videoEncoderSettings.Set("crf", eff.CrfValue);
                        break;

                    case "CQP":
                        // Hardware encoders (NVENC/QSV/AMF) often use cqp/cq; provide both cqp and qp for compatibility
                        videoEncoderSettings.Set("cqp", eff.CqLevel);
                        videoEncoderSettings.Set("qp", eff.CqLevel);
                        break;

                    default:
                        AppState.Instance.PreRecording = null;
                        throw new Exception("Unsupported Rate Control method.");
                }

                ApplyNvencBFrameLimit(videoEncoderSettings, encoderId);

                if (encoderId.Contains("nvenc", StringComparison.OrdinalIgnoreCase))
                {
                    // Two-pass, adaptive quantization and look-ahead add GPU work that a GPU-bound game starves until the encoder falls behind
                    videoEncoderSettings.Set("multipass", "disabled");
                    videoEncoderSettings.Set("adaptive_quantization", false);
                    videoEncoderSettings.Set("lookahead", false);
                }
                else if (encoderId.Contains("qsv", StringComparison.OrdinalIgnoreCase) && (eff.RateControl is "CBR" or "VBR"))
                {
                    // Look-ahead adds GPU work and has failed to start on some Intel GPUs; "ultra-low" is the only QSV latency that turns it off
                    videoEncoderSettings.Set("latency", "ultra-low");
                }
            }

            try
            {
                _videoEncoder = new VideoEncoder(encoderId, "Segra Recorder", videoEncoderSettings);
            }
            catch (Exception ex) when (_isHdrRecording)
            {
                // Some older GPUs expose an HEVC/AV1 encoder but cannot encode 10-bit; fall back to SDR.
                Log.Warning($"Failed to create HDR encoder '{encoderId}' ({ex.Message}); falling back to SDR.");
                _isHdrRecording = false;
                _hdrEncoderId = null;

                CapHardwareH264Width(ref _currentOutputWidth, ref _currentOutputHeight, GetActiveEncoderId(eff));
                Obs.SetVideo(v => v
                    .BaseResolution(_currentBaseWidth, _currentBaseHeight)
                    .OutputResolution(_currentOutputWidth, _currentOutputHeight)
                    .Fps((uint)eff.FrameRate)
                    .Sdr());

                encoderId = eff.Codec!.InternalEncoderId;
                videoEncoderSettings.Set("profile", "high");
                ApplyNvencBFrameLimit(videoEncoderSettings, encoderId);
                _videoEncoder = new VideoEncoder(encoderId, "Segra Recorder", videoEncoderSettings);
            }

            AddWebcam(encoderId, eff);

            // Without a microphone, Linux's default input is a speaker monitor, which would record the desktop audio twice
            bool skipDefaultInput = false;
#if !WINDOWS
            skipDefaultInput = Settings.Instance.InputDevices?.Any(d => d.Id == "default") == true
                && Platform.Linux.LinuxAudioDeviceService.DefaultSourceIsMonitor();
            if (skipDefaultInput)
                Log.Information("No microphone found; skipping the default input device");
#endif

            // Create audio sources and add to scene
            if (Settings.Instance.InputDevices != null && Settings.Instance.InputDevices.Count > 0)
            {
                foreach (var deviceSetting in Settings.Instance.InputDevices)
                {
                    if (!string.IsNullOrEmpty(deviceSetting.Id))
                    {
                        if (skipDefaultInput && deviceSetting.Id == "default")
                            continue;

                        string sourceName = $"Microphone_{_micSources.Count + 1}";
                        var micSource = deviceSetting.Id == "default"
                            ? AudioInputCapture.FromDefault(sourceName)
                            : AudioInputCapture.FromDevice(deviceSetting.Id, sourceName);

                        SetForceMono(micSource, deviceSetting.ForceMono);

                        micSource.Volume = deviceSetting.Volume;

                        _mainScene!.AddSource(micSource);
                        _micSources.Add(micSource);

                        if (deviceSetting.NoiseSuppression)
                        {
                            try
                            {
                                var noiseSuppression = new Source("noise_suppress_filter", $"{sourceName}_NoiseSuppression");
                                noiseSuppression.Update(s =>
                                {
                                    s.Set("method", "rnnoise");
                                    s.Set("suppress_level", -30L);
                                });
                                micSource.AddFilter(noiseSuppression);
                                Log.Information($"Added RNNoise noise suppression filter to {sourceName}");
                            }
                            catch (Exception ex)
                            {
                                Log.Warning($"Failed to add noise suppression filter to {sourceName}: {ex.Message}");
                            }
                        }

                        Log.Information($"Added input device: {deviceSetting.Id} as {sourceName} with volume {deviceSetting.Volume}");
                    }
                }
            }

            var audioOutputMode = Settings.Instance.AudioOutputMode;
            _recordingAudioOutputMode = audioOutputMode;

            // Game audio is captured from the game process; output devices are only used in Everything
            // mode, for manual recordings, or when process capture is unavailable
            if (audioOutputMode != AudioOutputMode.All && !startManually && _captureWindowSpec != null)
                TryAddGameAudioSource(_captureWindowSpec, eff.VolumeMultiplier);
            bool useGameAudio = _gameAudioSource != null;

            if (!useGameAudio && Settings.Instance.OutputDevices != null && Settings.Instance.OutputDevices.Count > 0)
            {
                foreach (var deviceSetting in Settings.Instance.OutputDevices)
                {
                    if (!string.IsNullOrEmpty(deviceSetting.Id))
                    {
                        string sourceName = $"DesktopAudio_{_desktopSources.Count + 1}";
                        var desktopSource = deviceSetting.Id == "default"
                            ? AudioOutputCapture.FromDefault(sourceName)
                            : AudioOutputCapture.FromDevice(deviceSetting.Id, sourceName);

                        desktopSource.Volume = deviceSetting.Volume * eff.VolumeMultiplier;

                        _mainScene!.AddSource(desktopSource);
                        _desktopSources.Add(desktopSource);

                        Log.Information($"Added output device: {deviceSetting.Name} ({deviceSetting.Id}) as {sourceName} with volume {desktopSource.Volume}");
                    }
                }
            }

            // In GameAndDiscord mode, capture audio from running voice chat apps; apps launched
            // mid-recording are added via OnVoiceChatAppStarted.
            if (useGameAudio && audioOutputMode == AudioOutputMode.GameAndDiscord)
            {
                foreach (var app in VoiceChatApps)
                {
                    string processName = Path.GetFileNameWithoutExtension(app.Window.Split(':')[^1]);
                    if (IsProcessRunning(processName))
                        TryAddVoiceChatSource(app);
                }
            }

#if WINDOWS
            // Desktop audio already contains these apps, so they are only added on top of game audio
            if (useGameAudio)
            {
                // Skip apps already captured by the game audio or voice chat sources
                var capturedExes = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { _captureWindowSpec!.Split(':')[^1] };
                if (audioOutputMode == AudioOutputMode.GameAndDiscord)
                    capturedExes.UnionWith(VoiceChatApps.Select(a => a.Window.Split(':')[^1]));

                foreach (var app in Settings.Instance.ApplicationAudioCaptures
                    .Where(a => !string.IsNullOrWhiteSpace(a.Exe) && !capturedExes.Contains(a.Exe))
                    .DistinctBy(a => a.Exe, StringComparer.OrdinalIgnoreCase))
                {
                    TryAddApplicationAudioSource(app.Exe, app.Name);
                }
            }
#endif

            // Configure mixers and audio encoders based on setting.
            // If enabled: Track 1 = Full Mix, Tracks 2..6 = per-group isolated (up to 5 groups)
            // If disabled: Track 1 only (Full Mix)
            // Each group shares one isolated track; all voice chat apps form a single "Voice Chat" group.
            var trackGroups = new List<List<Source>>();
            var trackGroupTypes = new List<string>();
            foreach (var micSource in _micSources)
            {
                trackGroups.Add([micSource]);
                trackGroupTypes.Add("input");
            }

            int voiceChatGroupIndex = -1;
            if (useGameAudio)
            {
                trackGroups.Add([_gameAudioSource!]);
                trackGroupTypes.Add("output");

                // The voice chat group is reserved even when currently empty so apps launched
                // mid-recording can still join its track (the encoders are fixed once recording starts)
                if (audioOutputMode == AudioOutputMode.GameAndDiscord)
                {
                    voiceChatGroupIndex = trackGroups.Count;
                    trackGroups.Add(_voiceChatSources.Select(v => v.Source).ToList());
                    trackGroupTypes.Add("output");
                }
            }
            else
            {
                foreach (var desktopSource in _desktopSources)
                {
                    trackGroups.Add([desktopSource]);
                    trackGroupTypes.Add("output");
                }
            }

            foreach (var (_, appSource) in _appAudioSources)
            {
                trackGroups.Add([appSource]);
                trackGroupTypes.Add("output");
            }

            // Build list of device names for encoder naming
            var audioDeviceNames = new List<string>();
            if (Settings.Instance.InputDevices != null)
            {
                foreach (var device in Settings.Instance.InputDevices.Where(d => !string.IsNullOrEmpty(d.Id) && !(skipDefaultInput && d.Id == "default")))
                {
                    audioDeviceNames.Add(device.Name.Replace(" (Default)", "") ?? "Microphone");
                }
            }
            if (!useGameAudio)
            {
                if (Settings.Instance.OutputDevices != null)
                {
                    foreach (var device in Settings.Instance.OutputDevices.Where(d => !string.IsNullOrEmpty(d.Id)))
                    {
                        audioDeviceNames.Add(device.Name.Replace(" (Default)", "") ?? "Desktop Audio");
                    }
                }
            }
            else
            {
                audioDeviceNames.Add("Game Audio");
                if (audioOutputMode == AudioOutputMode.GameAndDiscord)
                {
                    // Named after the voice chat app running at start, if there is just one kind
                    var voiceApps = _voiceChatSources.Select(v => v.Name.StartsWith("Discord") ? "Discord" : "TeamSpeak").Distinct().ToList();
                    audioDeviceNames.Add(voiceApps.Count == 1 ? voiceApps[0] : "Voice Chat");
                }
            }
            audioDeviceNames.AddRange(_appAudioSources.Select(a => a.Name));

            bool separateTracks = Settings.Instance.EnableSeparateAudioTracks;
            int maxTracks = ObsAudioTrackLimit.Value;
            int perSourceTracks = separateTracks ? Math.Min(trackGroups.Count, maxTracks - 1) : 0; // tracks 2..6 for groups
            int trackCount = 1 + perSourceTracks; // Track 1 is always the full mix

            _voiceChatMixerMask = 1u << 0;
            for (int i = 0; i < trackGroups.Count; i++)
            {
                // Always include Track 1 (bit 0) as a full mix
                uint mixersMask = 1u << 0;

                // If enabled, give first 5 groups their own isolated tracks on 2..6 (bits 1..5)
                if (separateTracks && i < (maxTracks - 1))
                {
                    mixersMask |= (uint)(1 << (i + 1));
                }
                else if (separateTracks)
                {
                    Log.Warning($"Audio group index {i} exceeds {maxTracks - 1} dedicated tracks. It will be available in the master mix (Track 1) only.");
                }

                if (i == voiceChatGroupIndex)
                    _voiceChatMixerMask = mixersMask;

                foreach (var source in trackGroups[i])
                {
                    try
                    {
                        source.AudioMixers = mixersMask;
                    }
                    catch (Exception ex)
                    {
                        Log.Warning($"Failed to set mixers for audio source in group {i}: {ex.Message}");
                    }
                }
            }

            // Create one audio encoder per track and bind to corresponding mixer index.
            // Also capture the authoritative track name list so downstream code (metadata,
            // clip creation, UI) matches what OBS actually recorded.
            _audioEncoders.Clear();
            var actualAudioTrackNames = new List<string>(trackCount);
            var actualAudioTrackTypes = new List<string>(trackCount);
            for (int t = 0; t < trackCount; t++)
            {
                // Track 0 is the full mix, tracks 1+ are individual devices
                string encoderName = t == 0
                    ? "Full Mix"
                    : (t - 1 < audioDeviceNames.Count ? audioDeviceNames[t - 1] : $"Audio Track {t + 1}");

                actualAudioTrackNames.Add(encoderName);
                actualAudioTrackTypes.Add(t == 0
                    ? "mix"
                    : trackGroupTypes[t - 1]);
                var audioEncoder = AudioEncoder.CreateAac(encoderName, 128, t);
                _audioEncoders.Add(audioEncoder);
            }

            string sessionDir = StorageService.GetOutputFolder(PathUtils.Combine(Settings.Instance.ContentFolder, FolderNames.Sessions), name);
            string bufferDir = StorageService.GetOutputFolder(PathUtils.Combine(Settings.Instance.ContentFolder, FolderNames.Buffers), name);
            if (!Directory.Exists(sessionDir)) Directory.CreateDirectory(sessionDir);
            if (!Directory.Exists(bufferDir)) Directory.CreateDirectory(bufferDir);

            string? videoOutputPath = null; // only set for session/hybrid session output

            // Configure outputs depending on mode
            if (isReplayBufferMode || isHybridMode)
            {
                uint bufferTracksMask = trackCount >= 32 ? uint.MaxValue : (1u << trackCount) - 1u;

                _bufferOutput = new ReplayBuffer("replay_buffer_output", eff.ReplayBufferDuration, eff.ReplayBufferMaxSize);
                _bufferOutput.SetDirectory(bufferDir);
                _bufferOutput.SetFilenameFormat("%CCYY-%MM-%DD_%hh-%mm-%ss");
                _bufferOutput.Update(s => s.Set("extension", "mp4").Set("tracks", (long)bufferTracksMask));

                _bufferOutput.WithVideoEncoder(_videoEncoder);
                for (int t = 0; t < _audioEncoders.Count; t++)
                {
                    _bufferOutput.WithAudioEncoder(_audioEncoders[t], track: t);
                }

                // Connect handler for replay saved
                _bufferOutput!.Saved += OnReplaySaved;

                // Detect unexpected stops (e.g. disk full mid-recording) so we can notify the user
                _bufferOutput!.Stopped += OnOutputStopped;
            }

            if (isSessionMode || isHybridMode)
            {
                videoOutputPath = $"{sessionDir}/{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.mp4";

                uint recordTracksMask = trackCount >= 32 ? uint.MaxValue : (1u << trackCount) - 1u;

                // Try Hybrid MP4 (crash-resilient, chapter markers; OBS 30.2+) and fall back to
                // the plain ffmpeg muxer if this OBS build doesn't register mp4_output. The
                // output is already a working ffmpeg_muxer recorder at this point (constructed
                // that way, with the .mp4 path already set), so a failed SetFormat needs no
                // further fallback construction - just leave it as-is.
                bool useHybridMp4 = true;
                _output = new RecordingOutput("simple_output", videoOutputPath);
                try
                {
                    _output.SetFormat(RecordingFormat.HybridMp4);
                }
                catch (NotSupportedException)
                {
                    useHybridMp4 = false;
                }
                Log.Information($"Using recording output type: {(useHybridMp4 ? "mp4_output" : "ffmpeg_muxer")} (Hybrid MP4: {useHybridMp4})");
                _output.Update(s => s.Set("tracks", (long)recordTracksMask));

                _output.WithVideoEncoder(_videoEncoder);
                for (int t = 0; t < _audioEncoders.Count; t++)
                {
                    _output.WithAudioEncoder(_audioEncoders[t], track: t);
                }

                // Detect unexpected stops (e.g. disk full mid-recording) so we can notify the user
                _output.Stopped += OnOutputStopped;
            }

            WebcamLayer? webcamLayer = CreateWebcamOutputs(_bufferOutput != null, _output != null, videoOutputPath, eff);

            // Integrations can then end the file at a match end, so saving the matches needs no copying.
            // The webcam file would need the same cuts, so sessions with a webcam are cut afterwards instead.
            if (_output != null && webcamLayer == null && splitIntoMatches)
            {
                _output.Update(s => s.Set("split_file", true));
                _fileChangedConnection = _output.ConnectSignal(OutputSignal.FileChanged, OnRecordingFileChanged);
                _canSplitRecording = true;
            }

            // Overwrite the file name with the hooked executable name if using game hook
            fileName = _hookedExecutableFileName ?? fileName;

            DateTime? startTime = null;
            bool hasPlayedStartSound = false;

            if (_output != null)
            {
                if (!_output.Start())
                {
                    string error = _output.LastError ?? "Unknown error";
                    Log.Error($"Failed to start recording: {error}");
                    if (RetryWithoutHdr(() => StartRecordingCore(name, exePath, startManually, pid, cancel, alwaysOn)) is bool startedInSdr)
                        return startedInSdr;

                    // Stop the game detection polling loop from retrying until the user switches foreground window
                    GameDetectionService.PreventRetryRecording = true;
                    Task.Run(() => ShowModal("Recording failed", "Failed to start recording. Check the log for more details.", "error"));
                    Task.Run(() => PlaySound("error"));
                    AppState.Instance.PreRecording = null;
                    DisposeRecording();
                    return false;
                }

                // Set the exact start time for session recording (Full Session has bookmarks)
                startTime = DateTime.Now;

                // Names the files after a split. Set after starting, or the first file would be renamed too.
                if (_canSplitRecording)
                {
                    _output.Update(s => s
                        .Set("directory", sessionDir)
                        .Set("format", "%CCYY-%MM-%DD_%hh-%mm-%ss")
                        .Set("extension", "mp4")
                        .Set("allow_spaces", false));
                }
                _ = Task.Run(() => PlaySound("start"));
                hasPlayedStartSound = true;

                Log.Information("Session recording started successfully");
            }

            if (_bufferOutput != null)
            {
                if (!_bufferOutput.Start())
                {
                    string error = _bufferOutput.LastError ?? "Unknown error";
                    Log.Error($"Failed to start replay buffer: {error}");
                    if (_output == null && RetryWithoutHdr(() => StartRecordingCore(name, exePath, startManually, pid, cancel, alwaysOn)) is bool bufferStartedInSdr)
                        return bufferStartedInSdr;
                    if (alwaysOn)
                        return false;

                    GameDetectionService.PreventRetryRecording = true;
                    Task.Run(() => ShowModal("Replay buffer failed", "Failed to start replay buffer. Check the log for more details.", "error"));
                    Task.Run(() => PlaySound("error"));
                    AppState.Instance.PreRecording = null;
                    DisposeRecording();
                    return false;
                }

                if (!hasPlayedStartSound && !alwaysOn)
                {
                    _ = Task.Run(() => PlaySound("start"));
                    hasPlayedStartSound = true;
                }

                Log.Information("Replay buffer started successfully");
            }

            StartWebcamOutputs(webcamLayer);

            // The always-on buffer is not a recording: no card, tray state, priority boost or integrations
            if (alwaysOn)
            {
                _alwaysOnBuffer = new Recording()
                {
                    StartTime = DateTime.Now,
                    Game = name,
                    FileName = fileName,
                    ExePath = exePath,
                    AudioTrackNames = actualAudioTrackNames,
                    AudioTrackTypes = actualAudioTrackTypes,
                    Webcam = webcamLayer
                };
                AppState.Instance.AlwaysOnBufferActive = true;
                return true;
            }

            AppState.Instance.Recording = new Recording()
            {
                StartTime = startTime ?? DateTime.Now,
                Game = name,
                FilePath = videoOutputPath,
                FileName = fileName,
                Pid = AppState.Instance.PreRecording?.Pid ?? pid, // may have been corrected to the real game PID
                IsUsingGameHook = IsGameCaptureHooked,
                IsUsingWindowCapture = IsUsingWindowCapture,
                ExePath = exePath,
                CoverImageId = GameUtils.GetCoverImageIdFromExePath(exePath),
                AudioTrackNames = actualAudioTrackNames,
                AudioTrackTypes = actualAudioTrackTypes,
                StartSettings = startSettings,
                SplitIntoMatches = splitIntoMatches,
                Webcam = webcamLayer
            };
            AppState.Instance.PreRecording = null;
            _ = MessageService.SendStateToFrontend("OBS Start recording");

            if (GameSettingsService.AddPlayedGame(name, exePath, null))
            {
                SettingsService.SaveSettings();
                _ = MessageService.SendSettingsToFrontend("Added played game");
            }

            RecordingPreviewService.OnRecordingStarted((uint)eff.FrameRate);
            LiveThumbnailService.OnRecordingStarted(AppState.Instance.Recording);

            PlatformServices.Tray.SetRecording(true);

            StartDiskSpaceMonitor();

            Log.Information("Recording started: " + videoOutputPath);
            GeneralUtils.SetProcessPriority(ProcessPriorityClass.High);
            SetRecordingGpuPriority(true);
            _ = GameIntegrationService.Start(GameUtils.GetIgdbIdFromExePath(exePath), GameUtils.GetGameNameFromExePath(exePath), exePath);
            return true;
        }

        public static void AddMonitorCapture(bool warnIfNotFound = true)
        {
            if (_mainScene == null)
            {
                Log.Warning("Cannot add monitor capture: scene not created");
                return;
            }

            int monitorIndex = ResolveSelectedMonitorIndex(warnIfNotFound);
            _displayMonitorIndex = monitorIndex;

#if WINDOWS
            int obsMonitorIndex = ToObsMonitorIndex(monitorIndex);
            // DXGI captures exclusive fullscreen but only works when OBS's GPU drives the monitor
            bool useDxgi = IsMonitorOnObsAdapter(obsMonitorIndex);
            _displaySource = MonitorCapture.FromMonitor(obsMonitorIndex, "display")
                .SetCaptureMethod(useDxgi ? MonitorCaptureMethod.DesktopDuplication : MonitorCaptureMethod.WindowsGraphicsCapture);

            Log.Information(useDxgi
                ? $"Display capture added for monitor {monitorIndex} using DXGI"
                : $"Display capture added for monitor {monitorIndex} using WGC (monitor is on another GPU)");
#else
            // Linux: on X11 use OBS's xshm screen capture. The PipeWire desktop-portal source is
            // Wayland-oriented and yields black frames on X11, so only use it when actually on Wayland.
            bool isWayland = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
            if (isWayland)
            {
                // The portal picks the screen; the last restore token lets it skip its picker (see SavePortalRestoreToken)
                using var portalSettings = new ObsKit.NET.Core.Settings();
                portalSettings.Set("ShowCursor", true);
                if (!string.IsNullOrEmpty(Settings.Instance.PipeWireRestoreToken))
                    portalSettings.Set("RestoreToken", Settings.Instance.PipeWireRestoreToken);
                _displaySource = new Source(MonitorCapture.LinuxTypeId, "display", portalSettings);
                Log.Information($"Display capture added for monitor {monitorIndex} using PipeWire (portal)");
            }
            else
            {
                var xshm = new Source("xshm_input", "display");
                xshm.Update(s =>
                {
                    s.Set("screen", monitorIndex);
                    s.Set("show_cursor", true);
                });
                _displaySource = xshm;
                Log.Information($"Display capture added for screen {monitorIndex} using X11 (xshm)");
            }
#endif

            // Add to scene (display is behind game capture in layer order)
            _displayItem = _mainScene.AddSource(_displaySource);
        }

#if WINDOWS
        // OBSKit numbers monitors in EnumDisplayMonitors order, which can differ from AppState.Displays
        private static int ToObsMonitorIndex(int displayIndex)
        {
            var displays = AppState.Instance.Displays;
            if (displays == null || displayIndex < 0 || displayIndex >= displays.Count)
                return displayIndex;

            string deviceId = displays[displayIndex].DeviceId;
            var monitor = MonitorCapture.AvailableMonitors
                .FirstOrDefault(m => string.Equals(m.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase));
            return monitor?.Index ?? displayIndex;
        }

        private static bool IsMonitorOnObsAdapter(int obsMonitorIndex)
        {
            var monitor = MonitorCapture.AvailableMonitors.FirstOrDefault(m => m.Index == obsMonitorIndex);
            if (monitor == null) return true;

            // Hybrid laptops also list the iGPU's panel under the dGPU, so compare the GPU that actually drives it.
            // libobs always runs on adapter 0.
            long? monitorLuid = DisplayConfigService.GetDisplayAdapterLuid(monitor.DeviceId);
            long? obsLuid = DisplayConfigService.GetDxgiAdapterLuid(0);
            return monitorLuid == null || obsLuid == null || monitorLuid == obsLuid;
        }
#endif

#if !WINDOWS
        // The portal, not xrandr, decides which screen is shared, so size the canvas from the stream.
        // It has a size once a screen is picked (right away with a restore token), before any output starts.
        // Returns false when a stop or exit cancelled the start during the wait.
        private static bool FitCanvasToPortalScreen(EffectiveRecordingSettings eff, CancellationToken cancel)
        {
            var source = _displaySource;
            // Without a ScreenCast portal the source type isn't registered and never gets a size
            if (source?.TypeId != MonitorCapture.LinuxTypeId || source.DisplayName == null) return true;

            var waited = Stopwatch.StartNew();
            while (source.Width == 0 && waited.Elapsed < TimeSpan.FromSeconds(30) && !_portalFailed && !cancel.IsCancellationRequested && !_isExiting)
                cancel.WaitHandle.WaitOne(100);

            if (cancel.IsCancellationRequested || _isExiting)
            {
                Log.Information("Recording cancelled while waiting for the share dialog");
                return false;
            }

            uint width = source.Width, height = source.Height;
            if (width == 0 || height == 0)
            {
                Log.Information(_portalFailed
                    ? "Screen sharing was declined or failed; recording without video"
                    : $"No screen picked in the share dialog yet; recording at {_currentBaseWidth}x{_currentBaseHeight}");
                return true;
            }

            // Saved now so a crash during the recording can't lose the pick
            SavePortalRestoreToken(source);
            if (width == _currentBaseWidth && height == _currentBaseHeight) return true;

            ResetVideoSettings(out _, customFps: (uint)eff.FrameRate, customOutputWidth: width, customOutputHeight: height, customResolution: eff.Resolution, encoderId: GetActiveEncoderId(eff));
            _displayItem?.SetBounds(ObsBoundsType.ScaleInner, _currentBaseWidth, _currentBaseHeight).SetPosition(0, 0);
            Log.Information($"Canvas set to the shared screen's {width}x{height}");
            return true;
        }

        // The portal gives the source a restore token once a screen is picked; passing it back next time skips the picker
        private static void SavePortalRestoreToken(Source source)
        {
            try
            {
                using var sourceSettings = source.GetSettings();
                string? token = sourceSettings.GetString("RestoreToken");
                if (!string.IsNullOrEmpty(token) && token != Settings.Instance.PipeWireRestoreToken)
                {
                    Settings.Instance.PipeWireRestoreToken = token;
                    SettingsService.SaveSettings(suppressLog: true);
                    _ = MessageService.SendSettingsToFrontend("Screen picked");
                }
            }
            catch (Exception ex)
            {
                Log.Warning($"Failed to save the screen-share restore token: {ex.Message}");
            }
        }
#endif

        /// <summary>
        /// Switches the live display capture to the selected monitor in place (keeping the source and its
        /// scene-item bounds), so a mid-recording monitor change has no gap. No-op if no display source is
        /// active (e.g. a game is hooked); the new monitor then applies on the next recording.
        /// </summary>
        public static void UpdateMonitorCapture()
        {
            if (_displaySource == null)
            {
                Log.Information("Monitor selection changed but no active display capture to update; it will apply on the next recording.");
                return;
            }

            if (_displayFollowsGame)
            {
                Log.Information("Monitor selection changed but this recording follows the game's monitor; it applies to manual recordings.");
                return;
            }

            int monitorIndex = ResolveSelectedMonitorIndex(warnIfNotFound: true);
            if (_displaySource is MonitorCapture monitorCapture)
            {
#if WINDOWS
                monitorCapture.SetMonitor(ToObsMonitorIndex(monitorIndex));
#else
                monitorCapture.SetMonitor(monitorIndex);
#endif
                _displayMonitorIndex = monitorIndex;
                Log.Information($"Updated live display capture to monitor {monitorIndex}");
            }
            else
            {
                // xshm/other source types: no in-place monitor switch; applies on next recording.
                Log.Information("Monitor selection changed; will apply on the next recording.");
            }
        }

        /// <summary>
        /// Points the display fallback at the game window's monitor; keeps the selected display if it can't be resolved.
        /// </summary>
        private static void FollowGameMonitor(IntPtr gameWindow)
        {
#if WINDOWS
            if (_displaySource is not MonitorCapture monitorCapture) return;

            try
            {
                string? deviceId = DisplayService.GetDeviceIdForWindow(gameWindow);
                if (deviceId == null) return;

                int index = AppState.Instance.Displays.FindIndex(d => d.DeviceId == deviceId);
                if (index < 0) return;

                _displayFollowsGame = true;
                if (index == _displayMonitorIndex) return;

                monitorCapture.SetMonitor(ToObsMonitorIndex(index));
                _displayMonitorIndex = index;
                Log.Information($"Display capture switched to monitor {index} (the game's monitor)");
            }
            catch (Exception ex)
            {
                Log.Warning($"Failed to follow the game's monitor: {ex.Message}");
            }
#endif
        }

        private static (uint Width, uint Height)? GetSelectedDisplaySize()
        {
            var displays = AppState.Instance.Displays;
            int index = ResolveSelectedMonitorIndex(warnIfNotFound: false);
            if (displays == null || index >= displays.Count)
                return null;

            var display = displays[index];
            return display.Width > 0 && display.Height > 0 ? ((uint)display.Width, (uint)display.Height) : null;
        }

        /// <summary>
        /// Resolves the monitor index to capture from the selected display setting, falling back to the
        /// primary monitor when no display is selected or the selected one can't be found.
        /// </summary>
        private static int ResolveSelectedMonitorIndex(bool warnIfNotFound)
        {
            if (Settings.Instance.SelectedDisplay == null)
                return PrimaryDisplayIndex();

            int? foundIndex = AppState.Instance.Displays
                .Select((d, i) => new { Display = d, Index = i })
                .Where(x => x.Display.DeviceId == Settings.Instance.SelectedDisplay?.DeviceId)
                .Select(x => (int?)x.Index)
                .FirstOrDefault();

            if (foundIndex.HasValue)
                return foundIndex.Value;

            if (warnIfNotFound)
                _ = MessageService.ShowModal("Display recording", "Could not find selected display. Defaulting to the primary display.", "warning");

            return PrimaryDisplayIndex();
        }

        private static int PrimaryDisplayIndex()
        {
            int index = AppState.Instance.Displays?.FindIndex(d => d.IsPrimary) ?? -1;
            return index >= 0 ? index : 0;
        }

        /// <summary>
        /// Resolves the device id of the display that will be captured, mirroring the selection
        /// AddMonitorCapture makes (the selected display if found, otherwise the primary display).
        /// Used to decide whether to record in HDR.
        /// </summary>
#if WINDOWS
        private static string? GetCaptureTargetDeviceId()
        {
            var displays = AppState.Instance.Displays;
            if (displays == null || displays.Count == 0)
                return null;

            if (Settings.Instance.SelectedDisplay != null)
            {
                var match = displays.FirstOrDefault(d => d.DeviceId == Settings.Instance.SelectedDisplay!.DeviceId);
                if (match != null)
                    return match.DeviceId;
            }

            return displays[PrimaryDisplayIndex()].DeviceId;
        }

        /// <summary>
        /// Resolves the display whose HDR state should drive an auto-started game recording. Prefers
        /// the monitor the game window is on. Because the window doesn't exist the instant the process
        /// is detected, we wait (bounded) for it - but only when the connected displays disagree on
        /// HDR, since otherwise the game's monitor can't change the decision and waiting would delay
        /// the recording for nothing. Falls back to the captured display if the window never appears.
        /// </summary>
        private static string? ResolveGameHdrTargetDeviceId(CancellationToken cancel)
        {
            string? fallbackDeviceId = GetCaptureTargetDeviceId();

            // If every connected display shares the fallback's HDR state (single monitor / all-SDR /
            // all-HDR), which monitor the game opens on is irrelevant - decide now without waiting.
            bool needWindow = DisplaysDisagreeOnHdr(fallbackDeviceId);
            int attempts = needWindow ? HdrWindowWaitAttempts : 3;
            int delayMs = needWindow ? HdrWindowWaitDelayMs : 100;

            if (needWindow)
                Log.Information("HDR detection: displays disagree on HDR; waiting up to {TimeoutMs}ms for the game window to determine its monitor.", attempts * delayMs);

            string? windowDeviceId = DisplayService.GetDeviceIdForWindow(
                WindowUtils.TryGetPreRecordingWindowHandle(maxAttempts: attempts, delayMs: delayMs, cancel: cancel));

            if (windowDeviceId != null)
                return windowDeviceId;

            if (needWindow)
                Log.Information("HDR detection: game window not found within wait budget; using fallback display for the HDR decision.");
            return fallbackDeviceId;
        }

        /// <summary>
        /// True when the connected displays don't all share the fallback display's HDR state, meaning
        /// the monitor a game opens on actually changes whether the recording should be HDR.
        /// </summary>
        private static bool DisplaysDisagreeOnHdr(string? fallbackDeviceId)
        {
            var displays = AppState.Instance.Displays;
            if (displays == null || displays.Count < 2)
                return false;

            bool fallbackHdr = DisplayConfigService.IsDisplayHdrActive(fallbackDeviceId);
            return displays.Any(d => DisplayConfigService.IsDisplayHdrActive(d.DeviceId) != fallbackHdr);
        }
#endif

        /// <summary>
        /// Clamps b-frames to what the GPU's NVENC block supports for this codec, based on the
        /// obs-nvenc-test probe result. OBS defaults to 2 b-frames regardless of hardware, and
        /// support is per codec: the GTX 1650 (TU117) for example handles H.264 b-frames but not
        /// HEVC b-frames, making every encode fail with "B-frames not supported on the current HW" (#151).
        /// On Linux the NVENC probe is not run, so this is a no-op.
        /// </summary>
        private static void ApplyNvencBFrameLimit(ObsKit.NET.Core.Settings videoEncoderSettings, string encoderId)
        {
#if WINDOWS
            int? maxBFrames = NvencCapsService.GetMaxBFrames(encoderId);
            if (maxBFrames == null)
                return;

            int bf = Math.Min(2, maxBFrames.Value);
            videoEncoderSettings.Set("bf", bf);
            if (bf < 2)
                Log.Information($"NVENC b-frames limited to {bf} ({encoderId} supports max {maxBFrames} on this GPU)");
#endif
        }

        // The Linux GPU encoders are FFmpeg VAAPI (ffmpeg_vaapi_tex / hevc_ffmpeg_vaapi_tex / av1_...).
        private static bool IsVaapiEncoder(string encoderId) =>
            encoderId.Contains("vaapi", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Configures the FFmpeg VAAPI encoder (the Linux GPU path). Its settings schema differs from
        /// the NVENC/QSV/AMF/x264 family: an <em>integer</em> AVCodecContext "profile" (not the
        /// "high"/"main10" strings), the VBR ceiling read from "maxrate" (not "max_bitrate"), and only
        /// CBR/VBR/CQP rate control. Mismatched keys make libavcodec fail to open the codec with
        /// "Function not implemented".
        /// </summary>
        private static void ConfigureVaapiVideoEncoder(ObsKit.NET.Core.Settings s, string encoderId, EffectiveRecordingSettings eff)
        {
            // Integer AVCodecContext.profile values (libavcodec AV_PROFILE_*). OBS auto-upgrades HEVC
            // Main -> Main10 for P010, but we pick the right one up front anyway.
            const int H264_HIGH = 100, HEVC_MAIN = 1, HEVC_MAIN_10 = 2, AV1_MAIN = 0;
            string codec = EncoderInfo.Get(encoderId)?.Codec ?? "h264";
            int profile = codec switch
            {
                "hevc" => _isHdrRecording ? HEVC_MAIN_10 : HEVC_MAIN,
                "av1" => AV1_MAIN,
                _ => H264_HIGH,
            };
            s.Set("profile", profile);

            // VAAPI supports CBR / VBR / CQP; map the x264-only CRF mode onto CQP.
            string rc = eff.RateControl == "CRF" ? "CQP" : eff.RateControl;
            s.Set("rate_control", rc);

            switch (rc)
            {
                case "CBR":
                    s.Set("bitrate", eff.Bitrate * 1000);
                    break;
                case "VBR":
                    // "maxrate" is VAAPI's VBR ceiling (kbps); "bitrate" is the target.
                    s.Set("bitrate", eff.MinBitrate * 1000);
                    s.Set("maxrate", eff.MaxBitrate * 1000);
                    break;
                case "CQP":
                    s.Set("qp", eff.RateControl == "CRF" ? eff.CrfValue : eff.CqLevel);
                    break;
            }
        }

        // expectedPid: skip the stop if the tracked recording has since moved to a different PID.
        // userRequested: a user or exit stop, which also cancels a start still waiting for its game window.
        public static async Task StopRecording(int? expectedPid = null, bool userRequested = false)
        {
            if (userRequested)
            {
                // Game recordings only; the still-focused game shouldn't restart until the foreground window changes
                if (AppState.Instance.PreRecording != null || AppState.Instance.Recording?.Pid != null)
                    GameDetectionService.PreventRetryRecording = true;
                CancelPendingStart();
            }

            Recording? session = null;
            bool discardSession = false;
            try
            {
                // Prevent race conditions when multiple callers try to stop recording simultaneously
                await _recorderLock.WaitAsync();
                try
                {
                    // Check if already stopping or stopped (the always-on buffer is not a recording to stop)
                    if (_isStoppingOrStopped || _alwaysOnBuffer != null)
                    {
                        Log.Information("StopRecording called but already stopping or stopped.");
                        return;
                    }

                    if (expectedPid.HasValue)
                    {
                        int? currentPid = AppState.Instance.Recording?.Pid ?? AppState.Instance.PreRecording?.Pid;
                        if (currentPid.HasValue && currentPid.Value != expectedPid.Value)
                        {
                            Log.Information($"StopRecording({expectedPid}) skipped: recording is now tracking PID {currentPid}.");
                            return;
                        }
                    }

                    // Mark as stopping to prevent concurrent stop attempts
                    _isStoppingOrStopped = true;

                    GeneralUtils.SetProcessPriority(ProcessPriorityClass.Normal);
                    SetRecordingGpuPriority(false);

                    RecordingPreviewService.OnRecordingStopped();

                    StopGameCaptureHookTimeoutTimer();
                    StopCaptureFallbackMonitor();
                    StopDiskSpaceMonitor();

                    Recording? recording = AppState.Instance.Recording;
                    session = recording?.FilePath != null ? recording : null;
                    discardSession = _activeEffectiveSettings?.DiscardSessionsWithoutBookmarks ?? Settings.Instance.DiscardSessionsWithoutBookmarks;

                    if (session != null)
                        AppState.Instance.BeginFinishingRecording();
                    if (recording != null)
                        AppState.Instance.UpdateRecordingEndTime(DateTime.Now);

                    try
                    {
                        if (_bufferOutput != null)
                        {
                            // Let an in-flight replay save finish before stopping the buffer.
                            await WaitForInFlightReplaySaveAsync();
                            StopOutput(_bufferOutput, "replay buffer");
                        }
                        BeginStopWebcamRecording();
                        StopOutput(_output, "recording");
                        StopWebcamOutputs();
                    }
                    catch (Exception ex)
                    {
                        Log.Error(ex, "Failed to stop the recording outputs");
                    }

                    DisposeRecording();
                    PlatformServices.Tray.SetRecording(false);
                    _ = GameIntegrationService.Shutdown();

                    AppState.Instance.Recording = null;
                    AppState.Instance.PreRecording = null;
                    Log.Information("Recording stopped and disposed.");
                }
                finally
                {
                    _recorderLock.Release();
                    SyncAlwaysOnBuffer();
                }

                await FinishStoppedRecording(session, discardSession);
            }
            finally
            {
                if (session != null)
                    AppState.Instance.EndFinishingRecording();
            }
        }

        // Runs outside the recorder lock so a new recording can start meanwhile
        // The stopped session while it is being saved, so its card can still open it
        internal static Recording? FinishingSession { get; private set; }

        private static async Task FinishStoppedRecording(Recording? session, bool discardSession)
        {
            using var work = BackgroundWork.Begin();
            await _finishLock.WaitAsync();
            FinishingSession = session;
            try
            {
                // Saved sessions with their bookmarks, for auto highlights
                var savedSessions = new List<MatchSplitService.SplitSession>();
                if (session != null)
                {
                    string filePath = session.FilePath!;

                    // Check if we should discard the session due to no manual bookmarks
                    bool hasManualBookmarks = session.Bookmarks.Any(b => b.Type == BookmarkType.Manual);
#if WINDOWS
                    // A game that closed hands over its timeline markers a few seconds later, they correct the bookmarks
                    await SteamTimelineService.BeforeSaving(session, wait: !discardSession || hasManualBookmarks);
#endif
                    if (discardSession && !hasManualBookmarks)
                    {
                        Log.Information("Discarding session recording without manual bookmarks");
                        await MatchSplitService.DiscardUnsavedFilesAsync(session);
                    }
                    else
                    {
                        // Ensure file is fully written to disk/network before thumbnail generation
                        // After a split, FilePath is the first file, which is already saved
                        await EnsureFileReady(session.CurrentFile.Path ?? filePath);

                        int? igdbId = !string.IsNullOrEmpty(session.ExePath)
                            ? GameUtils.GetIgdbIdFromExePath(session.ExePath)
                            : null;
                        WebcamLayer? webcam = await FinishWebcamLayer(session.Webcam, session.Webcam?.FilePath, filePath);
                        // A recording that was split while recording is always saved per file
                        var matchSessions = session.SplitIntoMatches || session.GetFiles().Count > 1
                            ? await MatchSplitService.SplitAsync(session, filePath, webcam, igdbId, keepOnlyBookmarked: discardSession)
                            : null;
                        if (matchSessions != null)
                        {
                            savedSessions.AddRange(matchSessions);
                        }
                        else
                        {
                            string? sessionContentId = await ContentService.CreateMetadataFile(filePath, Content.ContentType.Session, session.Game, session.Bookmarks, igdbId: igdbId, audioTrackNames: session.AudioTrackNames, audioTrackTypes: session.AudioTrackTypes, gameExePath: session.ExePath, webcam: webcam, matches: session.GetMatches());
                            if (sessionContentId == null)
                                ContentService.DeleteWebcamFile(webcam?.FilePath);
                            else
                                savedSessions.Add(new(sessionContentId, session.Bookmarks));
                            await ContentService.CreateThumbnail(filePath, Content.ContentType.Session, sessionContentId);
                            // Decoding a long session's audio takes seconds, so it doesn't hold up the finishing state
                            var waveformWork = BackgroundWork.Begin();
                            string? waveformId = sessionContentId;
                            _ = Task.Run(async () =>
                            {
                                using (waveformWork)
                                    await ContentService.CreateWaveformFile(filePath, Content.ContentType.Session, waveformId);
                            });
                        }

                        Log.Information($"Recording details:");
                        Log.Information($"Start Time: {session.StartTime}");
                        Log.Information($"End Time: {session.EndTime}");
                        Log.Information($"Duration: {session.Duration}");
                        Log.Information($"File Path: {filePath}");
                    }
                }

                await SettingsService.LoadContentFromFolderIntoState(false);
                await StorageService.EnsureStorageBelowLimit();
                await StorageService.DeleteExpiredContent();

                MatchSplitService.CreateHighlights(savedSessions);
            }
            finally
            {
                FinishingSession = null;
                _finishLock.Release();
            }
        }

        private static void StopOutput(Output? output, string name)
        {
            if (output == null)
                return;

            Log.Information($"Stopping {name}...");
            if (!output.Stop(waitForCompletion: true, timeoutMs: 30000))
            {
                Log.Warning($"Stopping {name} timed out after 30s, forcing stop.");
                output.ForceStop();
            }
        }

        // Caller holds _recorderLock.
        private static void DisposeRecording()
        {
            DisposeOutput();
            DisposeSources();
            DisposeEncoders();
            _isStoppingOrStopped = true;
            _activeEffectiveSettings = null;
            _isHdrRecording = false;
            _hdrEncoderId = null;
#if WINDOWS
            _isHdrDisplay = false;
#endif
            _hookedExecutableFileName = null;
            CapturedWindowWidth = null;
            CapturedWindowHeight = null;
            ResetVideoToIdle();
        }

        // Null when the failed start wasn't in HDR, otherwise whether the SDR retry started
        private static bool? RetryWithoutHdr(Func<bool> start)
        {
            if (!_isHdrRecording || _hdrEncoderId == null)
                return null;

            string encoderId = _hdrEncoderId;
            Log.Warning($"Output failed to start with HDR encoder '{encoderId}'; retrying in SDR.");
            _hdrStartFailedEncoders.Add(encoderId);
            DisposeRecording();

            bool started = false;
            try
            {
                started = start();
                return started;
            }
            finally
            {
                // Failing in SDR as well means HDR wasn't the cause
                if (!started)
                    _hdrStartFailedEncoders.Remove(encoderId);
            }
        }

        /// <summary>
        /// Brings the always-on buffer in line with its setting: running while nothing records, restarted
        /// when its configuration changes. A failed buffer is only retried after the configuration
        /// changes, a recording has run or the setting is toggled. Safe to call from anywhere.
        /// </summary>
        public static void SyncAlwaysOnBuffer()
        {
            // Nothing to do while it's off or a recording runs, unless it is running or has a failed start to forget
            bool idle = AppState.Instance.Recording == null && AppState.Instance.PreRecording == null;
            if (_alwaysOnBuffer == null && _alwaysOnBufferKey == null && !(Settings.Instance.AlwaysOnReplayBuffer && idle))
                return;

            _ = Task.Run(async () =>
            {
                await _recorderLock.WaitAsync();
                try
                {
                    bool wanted = Settings.Instance.AlwaysOnReplayBuffer && IsInitialized && !_isExiting
                        && !RecorderHealthService.IsRecorderLost && !IsHeldForSleep
                        && AppState.Instance.Recording == null && AppState.Instance.PreRecording == null;

                    if (_alwaysOnBuffer != null)
                    {
                        if (wanted && GetAlwaysOnBufferKey() == _alwaysOnBufferKey)
                            return;

                        StopAlwaysOnBufferCore();
                    }

                    if (!wanted)
                    {
                        _alwaysOnBufferKey = null;
                        return;
                    }

                    string key = GetAlwaysOnBufferKey();
                    if (key == _alwaysOnBufferKey || _output != null || _bufferOutput != null)
                        return;

                    Log.Information("Starting always-on replay buffer");
                    _alwaysOnBufferKey = key;
                    try
                    {
                        if (StartRecordingCore("Manual Recording", "Unknown", startManually: true, pid: null, cancel: CancellationToken.None, alwaysOn: true))
                            return;
                    }
                    catch (Exception ex)
                    {
                        Log.Error(ex, "Failed to start the always-on replay buffer");
                        if (ex is ObsKit.NET.Exceptions.ObsVideoResetException)
                            RecorderHealthService.MarkRecorderLost(ex.Message);
                    }

                    DisposeAlwaysOnBuffer();
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Failed to update the always-on replay buffer");
                }
                finally
                {
                    _recorderLock.Release();
                }
            });
        }

        // Caller holds _recorderLock. A failed buffer keeps its key so it isn't restarted as is.
        private static void StopAlwaysOnBufferCore(bool failed = false)
        {
            if (!failed)
                _alwaysOnBufferKey = null;

            if (_alwaysOnBuffer == null)
                return;

            Log.Information("Stopping always-on replay buffer");
            _alwaysOnBuffer = null;
            _isStoppingOrStopped = true;
            try
            {
                WaitForInFlightReplaySaveAsync().GetAwaiter().GetResult();
                if (_bufferOutput?.Stop(waitForCompletion: true, timeoutMs: 30000) == false)
                    _bufferOutput.ForceStop();
                StopWebcamOutputs();
            }
            finally
            {
                DisposeAlwaysOnBuffer();
            }
        }

        private static void DisposeAlwaysOnBuffer()
        {
            DisposeRecording();
            _alwaysOnBuffer = null;
            AppState.Instance.AlwaysOnBufferActive = false;
        }

        private static async Task StopFailedAlwaysOnBuffer(Recording failed)
        {
            // A buffer that ran for a while likely hit something transient (e.g. a GPU reset), so it gets
            // one retry; one that fails soon after starting stays off until something changes.
            bool retry = DateTime.Now - failed.StartTime > TimeSpan.FromMinutes(5);

            await _recorderLock.WaitAsync();
            try
            {
                if (_alwaysOnBuffer != failed)
                    return;

                StopAlwaysOnBufferCore(failed: !retry);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Failed to stop the always-on replay buffer");
            }
            finally
            {
                _recorderLock.Release();
            }

            if (retry)
            {
                await Task.Delay(TimeSpan.FromSeconds(30));
                SyncAlwaysOnBuffer();
            }
        }

        // Everything the always-on buffer is built from; any change restarts it
        private static string GetAlwaysOnBufferKey()
        {
            var s = Settings.Instance;
            return System.Text.Json.JsonSerializer.Serialize(new object?[]
            {
                s.Resolution, s.FrameRate, s.RateControl, s.Bitrate, s.MinBitrate, s.MaxBitrate, s.CrfValue, s.CqLevel,
                s.Codec?.InternalEncoderId, s.EnableHdr, s.Stretch4By3, s.ReplayBufferDuration, s.ReplayBufferMaxSize,
                s.InputDevices, s.OutputDevices, s.EnableSeparateAudioTracks,
                s.SelectedDisplay?.DeviceId, s.ContentFolder, AppState.Instance.Displays,
                s.WebcamEnabled, s.WebcamDeviceId
            });
        }

        // Recording is held around a system sleep: on wake libobs would encode every frame interval it slept through.
        // An Environment.TickCount64 deadline, which counts time asleep, so a lost wake notice can't hold it for long.
        private static long _sleepHoldUntil;
        private const int SleepHoldMs = 60000;
        // Windows waits about two seconds for a suspend notification
        private const int SuspendStopTimeoutMs = 1500;
        // Lets audio devices and the graphics driver come back before the always-on buffer restarts
        private const int ResumeSettleMs = 10000;

        private static bool IsHeldForSleep => Environment.TickCount64 < Volatile.Read(ref _sleepHoldUntil);

        public static void OnSystemSuspend()
        {
            Volatile.Write(ref _sleepHoldUntil, Environment.TickCount64 + SleepHoldMs);
            CancelPendingStart();
            Task.Run(() => StopForSleepAsync(resumed: false)).Wait(SuspendStopTimeoutMs);
        }

        public static void OnSystemResume()
        {
            long hold = Environment.TickCount64 + SleepHoldMs;
            Volatile.Write(ref _sleepHoldUntil, hold);
            _ = Task.Run(async () =>
            {
                await StopForSleepAsync(resumed: true);
                await Task.Delay(ResumeSettleMs);

                // Unless the system went to sleep again meanwhile
                if (Interlocked.CompareExchange(ref _sleepHoldUntil, 0, hold) == hold)
                    SyncAlwaysOnBuffer();
            });
        }

        // Force-stopped: after a sleep a normal stop first encodes every frame it skipped
        private static async Task StopForSleepAsync(bool resumed)
        {
            try
            {
                bool recording;
                await _recorderLock.WaitAsync();
                try
                {
                    bool bufferActive = _bufferOutput?.IsActive == true;
                    bool outputActive = _output?.IsActive == true;
                    if (resumed && (bufferActive || outputActive))
                        Log.Warning("The recorder ran through the sleep; force-stopping it");

                    if (bufferActive)
                        _bufferOutput!.ForceStop();
                    if (outputActive)
                        _output!.ForceStop();
                    ForceStopWebcamOutputs();

                    StopAlwaysOnBufferCore();
                    recording = AppState.Instance.Recording != null;
                }
                finally
                {
                    _recorderLock.Release();
                }

                if (recording)
                    await StopRecording();
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Failed to stop recording for the system sleep");
            }
        }

        /// <summary>
        /// Event handler for GameCapture.Hooked event.
        /// </summary>
        private static void OnGameCaptureHookedEvent(GameCapture capture)
        {
            try
            {
                // GameCapture now provides hooked info directly via its properties
                string? title = capture.HookedWindowTitle?.Trim();
                string? windowClass = capture.HookedWindowClass?.Trim();
                string? executable = capture.HookedExecutable?.Trim();

                // IsHooked is now managed by GameCapture automatically
                StopGameCaptureHookTimeoutTimer();

                Log.Information($"Game hooked: Title='{title}', Class='{windowClass}', Executable='{executable}'");

                // Remove both fallbacks to save resources while game is hooked
                DisposeDisplaySource();
#if WINDOWS
                // Kept as the reference for the color space check
                if (!_colorSpaceChecked.IsSet && _windowCaptureSource != null && _isWindowCaptureHooked && !_isWindowCaptureBlocked)
                {
                    _ = Task.Run(() => CheckGameColorSpace(capture));
                }
                else
                {
                    _colorSpaceChecked.Set();
                    DisposeWindowCaptureSource();
                }
#else
                DisposeWindowCaptureSource();
#endif

                if (AppState.Instance.Recording != null)
                {
                    AppState.Instance.Recording.IsUsingGameHook = true;
                    AppState.Instance.Recording.IsUsingWindowCapture = false;
                    _ = MessageService.SendStateToFrontend("Updated game hook");
#if WINDOWS
                    UpdateBoundsForLateHook();
#endif
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Error processing OnGameCaptureHookedEvent");
            }
        }


        /// <summary>
        /// Event handler for GameCapture.Unhooked event.
        /// </summary>
        private static void OnGameCaptureUnhookedEvent(GameCapture capture)
        {
            // IsHooked is now managed by GameCapture automatically
            Log.Information("Game unhooked.");
        }

        private static void OnReplaySaved(object? sender, ReplaySavedEventArgs e)
        {
            Log.Information("Replay buffer saved callback received");

            // ReplayBuffer.Saved resolves the path on the signal itself: get_last_replay only
            // returns a value when no mux is in flight, so this is the one moment it is
            // guaranteed to be this save's.
            string? path = e.Path;

            lock (_replaySaveLock)
            {
                if (_activeReplaySave == null || _activeReplaySave.Signal.Task.IsCompleted)
                {
                    // A save whose request was already abandoned finished late. Leave the file
                    // for the orphaned-file recovery scan; new saves may proceed again.
                    Log.Warning($"Replay 'saved' signal arrived with no pending request (file: {path ?? "unknown"}); leaving it for recovery.");
                    _previousSaveIndeterminate = false;
                    return;
                }

                if (string.IsNullOrEmpty(path))
                {
                    _activeReplaySave.FailureReason = "OBS reported the replay as saved but did not return its path.";
                    _activeReplaySave.Signal.TrySetResult(null);
                }
                else
                {
                    _activeReplaySave.Signal.TrySetResult(path);
                }
            }
        }

        /// <summary>
        /// Fires whenever an output stops. OBS reports Success for normal stops (including ones
        /// Segra initiates). Any other code means OBS stopped the output on its own (disk full,
        /// encoder error, etc.), so we tear down our state and notify the user.
        /// Runs on an OBS thread, so heavy work is dispatched off it.
        /// </summary>
        private static void OnOutputStopped(object? sender, OutputStoppedEventArgs e)
        {
            if (e.IsSuccess)
                return;

            var code = e.Code;

            // Segra already initiated the stop; the teardown is running, so don't double-handle.
            if (_isStoppingOrStopped)
            {
                Log.Warning($"Output stopped with code {code} while already stopping.");
                return;
            }

            // In hybrid mode both outputs can stop together (same drive), so only handle the first.
            if (Interlocked.CompareExchange(ref _unexpectedStopHandled, 1, 0) != 0)
            {
                Log.Warning($"Output stopped with code {code}; an unexpected stop is already being handled.");
                return;
            }

            // OBS only reports a coarse code (e.g. the MP4/ffmpeg muxer reports a full disk as
            // EncodeError), so the actual cause - "No space left on device", a path/permission
            // problem, an encoder error, etc. - lives only in this string. We surface it directly
            // rather than guessing from the code. e.LastError comes from the output that actually
            // fired this signal, straight from obs_output_get_last_error at the moment it stopped.
            string? lastError = e.LastError;

            // The always-on buffer is a background convenience: no modal, it just stays off until something changes
            if (_alwaysOnBuffer is { } alwaysOn)
            {
                Log.Error($"OBS stopped the always-on replay buffer unexpectedly (code {code}); last error: {lastError ?? "(none)"}");
                _ = Task.Run(() => StopFailedAlwaysOnBuffer(alwaysOn));
                return;
            }

            Log.Error($"OBS stopped the recording output unexpectedly (code {code}); last error: {lastError ?? "(none)"}");
            _ = Task.Run(() => HandleUnexpectedOutputStop(code, lastError));
        }

        /// <summary>
        /// Notifies the user about an unexpected output stop with a Segra-friendly message,
        /// then brings Segra's recording state in line with OBS (which already tore the output down).
        /// </summary>
        private static async Task HandleUnexpectedOutputStop(ObsOutputStopCode code, string? lastError)
        {
            try
            {
                // The game is still in the foreground, so stop the detection loop from immediately
                // retrying into the same failure until the user switches foreground window.
                GameDetectionService.PreventRetryRecording = true;

                var (title, description) = MapOutputStopToMessage(code, lastError);
                await ShowModal(title, description, "error");
                _ = Task.Run(() => PlaySound("error"));
            }
            catch (Exception ex)
            {
                Log.Error($"Error notifying frontend of unexpected output stop: {ex.Message}");
            }
            finally
            {
                // OBS has already stopped the output; run the normal teardown to clean up sources,
                // encoders, state and reload the content list.
                await StopRecording();
            }
        }

        /// <summary>
        /// Maps the failure OBS reports - the coarse stop code plus the raw last-error string OBS
        /// writes (see obs-ffmpeg-mux.c / ffmpeg-mux.c / obs-nvenc) - to a clean Segra message.
        /// OBS's own text is never shown to the user; it is only inspected here to pick the message.
        /// The string is matched first because the code is unreliable (e.g. the MP4 muxer reports a
        /// full disk as OBS_OUTPUT_ENCODE_ERROR with "No space left on device" only in the string).
        /// </summary>
        private static (string Title, string Description) MapOutputStopToMessage(ObsOutputStopCode code, string? lastError)
        {
            string e = lastError ?? string.Empty;
            bool Has(string sub) => e.Contains(sub, StringComparison.OrdinalIgnoreCase);

            // Out of disk space: muxer subprocess stderr "Error writing to '<path>', No space left on device"
            if (code == ObsOutputStopCode.NoSpace || Has("No space left on device") || Has("ENOSPC"))
            {
                return ("Recording stopped: out of disk space",
                    "The drive ran out of space while recording, so the recording was stopped and may be incomplete. Free up some space and try again.");
            }

            // Recording helper process could not start (HelperProcessFailed) - usually antivirus blocking
            if (Has("recording helper process"))
            {
                return ("Recording stopped: helper process blocked",
                    "The recording helper process could not run. It may have been blocked or removed by antivirus or security software. Add Segra to your antivirus exclusions and try again.");
            }

            // Cannot write to the recording folder: "Unable to write to %1", "Couldn't open '<path>', Permission denied"
            if (code == ObsOutputStopCode.BadPath || Has("Unable to write to") || Has("Couldn't open") ||
                Has("Permission denied") || Has("Access is denied"))
            {
                return ("Recording stopped: cannot write to folder",
                    "Segra could not write the recording to your selected folder. Make sure the folder still exists and that your account is allowed to write to it.");
            }

            // Encoder failure: NVENC / CUDA / codec errors (obs-nvenc sets these on the encoder)
            if (Has("NVENC") || Has("CUDA") || Has("codec"))
            {
                return ("Recording stopped: encoder error",
                    "The video encoder failed while recording, so the recording was stopped. Update your graphics drivers or try a different encoder in settings, then start again.");
            }

            // HDR enabled but the encoder cannot encode it (OBS reports codec-specific strings).
            if (code == ObsOutputStopCode.HdrDisabled || Has("Rec. 2100") || Has("10bitUnsupported") ||
                Has("8bitUnsupportedHdr") || Has("HdrUnsupported"))
            {
                return ("Recording stopped: HDR not supported by encoder",
                    "The recording stopped because the selected encoder cannot record HDR. Update your graphics drivers, or switch to an encoder that supports HDR (such as HEVC or AV1), then start again.");
            }

            // Output settings not supported by the selected encoder/format
            if (code == ObsOutputStopCode.Unsupported)
            {
                return ("Recording stopped: unsupported settings",
                    "The recording stopped because the current output settings are not supported. Try a different encoder or format in settings, then start again.");
            }

            // Any other write failure reported by the muxer ("Error writing to '<path>', <reason>")
            if (Has("Error writing to"))
            {
                return ("Recording stopped: write error",
                    "An error occurred while writing the recording, so it was stopped and may be incomplete. Check the log for more details.");
            }

            // Remaining encoder failures surface as EncodeError without a recognizable string
            if (code == ObsOutputStopCode.EncodeError)
            {
                return ("Recording stopped: encoder error",
                    "The video encoder failed while recording, so the recording was stopped. Update your graphics drivers or try a different encoder in settings, then start again.");
            }

            return ("Recording stopped unexpectedly",
                "Recording was stopped unexpectedly and the file may be incomplete. Check the log for more details.");
        }

        private static void SetForceMono(Source source, bool forceMono)
        {
            try
            {
                uint flags = source.Flags;
                bool currentlyMono = (flags & OBS_SOURCE_FLAG_FORCE_MONO) != 0;
                if (forceMono && !currentlyMono)
                {
                    source.Flags = flags | OBS_SOURCE_FLAG_FORCE_MONO;
                }
                else if (!forceMono && currentlyMono)
                {
                    source.Flags = flags & ~OBS_SOURCE_FLAG_FORCE_MONO;
                }
            }
            catch (Exception ex)
            {
                Log.Warning($"Failed to set force mono on source: {ex.Message}");
            }
        }

        private static Source? TryAddVoiceChatSource((string Name, string Window) app)
        {
            try
            {
                var voiceSource = new ApplicationAudioCapture($"{app.Name} Audio")
                    .SetWindow(app.Window, ApplicationAudioCapture.WindowPriority.Executable);
                _mainScene!.AddSource(voiceSource);
                _voiceChatSources.Add((app.Name, app.Window, voiceSource));
                Log.Information($"Added {app.Name} application audio capture source");
                return voiceSource;
            }
            catch (Exception ex)
            {
                Log.Warning($"Failed to create {app.Name} audio capture source: {ex.Message}");
                return null;
            }
        }

        private static void TryAddApplicationAudioSource(string exe, string? displayName)
        {
            string exeName = Path.GetFileNameWithoutExtension(exe);
            string name = string.IsNullOrWhiteSpace(displayName) ? exeName : displayName;
            try
            {
                var source = new ApplicationAudioCapture($"{exeName} Audio")
                    .SetWindow($"*:*:{exe}", ApplicationAudioCapture.WindowPriority.Executable);
                _mainScene!.AddSource(source);
                _appAudioSources.Add((name, source));
                Log.Information($"Added application audio capture source for {exe}");
            }
            catch (Exception ex)
            {
                Log.Warning($"Failed to create application audio capture source for {exe}: {ex.Message}");
            }
        }

        // The recording canvas as BGRA, or null when no recording scene is up
        public static ScreenshotData? TakeCanvasScreenshot()
        {
            var scene = _mainScene;
            if (scene == null || _isStoppingOrStopped) return null;
            try
            {
                using var source = scene.AsSource;
                return source.TakeScreenshot();
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Called by GameDetectionService's process watcher. Starts capturing a voice chat app
        /// that launches while a GameAndDiscord-mode recording is active.
        /// </summary>
        public static void OnVoiceChatAppStarted(string exePath)
        {
            try
            {
                if (_recordingAudioOutputMode != AudioOutputMode.GameAndDiscord) return;
                if (_mainScene == null || _gameAudioSource == null || _isStoppingOrStopped) return;

                string fileName = Path.GetFileName(exePath);
                foreach (var app in VoiceChatApps)
                {
                    string appExe = app.Window.Split(':')[^1];
                    if (!string.Equals(fileName, appExe, StringComparison.OrdinalIgnoreCase)) continue;
                    if (_voiceChatSources.Any(v => v.Window == app.Window)) return;

                    var voiceSource = TryAddVoiceChatSource(app);
                    if (voiceSource != null)
                    {
                        try { voiceSource.AudioMixers = _voiceChatMixerMask; }
                        catch (Exception ex) { Log.Warning($"Failed to set mixer for {app.Name} source: {ex.Message}"); }
                    }
                    return;
                }
            }
            catch (Exception ex)
            {
                Log.Warning($"Failed to handle voice chat app start for {exePath}: {ex.Message}");
            }
        }

        /// <summary>
        /// Repoints the game, window and game audio sources at a newly launched game executable.
        /// Safe during teardown: each source is captured once and null-guarded.
        /// </summary>
        public static void UpdateGameCaptureWindow(string exePath)
        {
            try
            {
                if (_isStoppingOrStopped) return;
                if (GameCaptureSource == null && _windowCaptureSource == null && _gameAudioSource == null) return;

                string fileName = Path.GetFileName(exePath);
                string spec = $"*:*:{fileName}";
                _captureWindowSpec = spec;
                GameCaptureSource?.SetWindow(spec);
                _windowCaptureSource?.SetWindow(spec);
                _gameAudioSource?.SetWindow(spec, ApplicationAudioCapture.WindowPriority.Executable);
                Log.Information($"Updated capture sources to: {fileName}");
            }
            catch (Exception ex)
            {
                Log.Warning($"Failed to update game capture window for {exePath}: {ex.Message}");
            }
        }

        public static void DisposeSources()
        {
            // Destroyed sources queue graphics tasks that the next video reset must flush
            if (_mainScene != null)
                _videoIdle = false;

            // Dispose these first, while the scene is still alive, so SceneItem.Remove() can run
            // (the helpers no-op once the item fields are null).
            DisposeDisplaySource();
            DisposeWindowCaptureSource();
            DisposeGameCaptureSource();
            DisposeWebcamSource();
            _captureWindowSpec = null;

            if (_mainScene != null)
            {
                try
                {
                    if (Obs.IsInitialized)
                        Obs.ClearOutputSource(0);
                }
                catch (Exception ex)
                {
                    Log.Warning($"Failed to clear output channel: {ex.Message}");
                }

                try
                {
                    // Remove() is required, not just Dispose(): OBS's main canvas holds a strong
                    // reference to the scene, so without it the scene (and every audio source still
                    // parented to it) leaks and accumulates across recordings.
                    _mainScene.Remove();
                    _mainScene.Dispose();
                    Log.Information("Scene disposed");
                }
                catch (Exception ex)
                {
                    Log.Warning($"Failed to dispose scene: {ex.Message}");
                }
                _mainScene = null;
            }

            // Dispose mic sources
            foreach (var micSource in _micSources)
            {
                try
                {
                    micSource.Dispose();
                }
                catch (Exception ex)
                {
                    Log.Warning($"Failed to dispose mic source: {ex.Message}");
                }
            }
            _micSources.Clear();

            // Dispose desktop audio sources
            foreach (var desktopSource in _desktopSources)
            {
                try
                {
                    desktopSource.Dispose();
                }
                catch (Exception ex)
                {
                    Log.Warning($"Failed to dispose desktop source: {ex.Message}");
                }
            }
            _desktopSources.Clear();

            if (_gameAudioSource != null)
            {
                try
                {
                    _gameAudioSource.Hooked -= OnGameAudioHooked;
                    _gameAudioSource.Unhooked -= OnGameAudioUnhooked;
                    _gameAudioSource.Dispose();
                }
                catch (Exception ex)
                {
                    Log.Warning($"Failed to dispose game audio source: {ex.Message}");
                }
                _gameAudioSource = null;
            }

            // Dispose voice chat audio sources
            foreach (var (voiceName, _, voiceSource) in _voiceChatSources)
            {
                try
                {
                    voiceSource.Dispose();
                }
                catch (Exception ex)
                {
                    Log.Warning($"Failed to dispose {voiceName} audio source: {ex.Message}");
                }
            }
            _voiceChatSources.Clear();

            foreach (var (appName, appSource) in _appAudioSources)
            {
                try
                {
                    appSource.Dispose();
                }
                catch (Exception ex)
                {
                    Log.Warning($"Failed to dispose {appName} audio source: {ex.Message}");
                }
            }
            _appAudioSources.Clear();
        }

        public static void DisposeGameCaptureSource()
        {
            if (_gameCaptureItem != null)
            {
                try
                {
                    _gameCaptureItem.Remove();
                    _gameCaptureItem.Dispose();
                }
                catch (Exception ex)
                {
                    Log.Warning($"Failed to remove game capture scene item: {ex.Message}");
                }
                _gameCaptureItem = null;
            }

            if (GameCaptureSource != null)
            {
                try
                {
                    // Unsubscribe from events
                    GameCaptureSource.Hooked -= OnGameCaptureHookedEvent;
                    GameCaptureSource.Unhooked -= OnGameCaptureUnhookedEvent;
                }
                catch (Exception ex)
                {
                    Log.Warning($"Failed to unsubscribe from game capture events: {ex.Message}");
                }

                lock (_colorSpaceCheckLock)
                {
                    try
                    {
                        GameCaptureSource.Dispose();
                    }
                    catch (Exception ex)
                    {
                        Log.Warning($"Failed to dispose game capture source: {ex.Message}");
                    }
                    GameCaptureSource = null;
                }
            }
            // Dispose the timer if it exists
            StopGameCaptureHookTimeoutTimer();
        }

        private static void ApplyCaptureBounds(SceneItem? item) =>
            item?.SetBounds(_captureBoundsType, _currentBaseWidth, _currentBaseHeight).SetPosition(0, 0);

#if WINDOWS
        // The canvas can't be resized while recording, so a 4:3 hook on a 16:9 canvas is stretched by its bounds instead
        private static void UpdateBoundsForLateHook()
        {
            if (!Settings.Instance.Stretch4By3 || _currentBaseHeight == 0
                || Math.Abs((double)_currentBaseWidth / _currentBaseHeight - 16.0 / 9.0) > 0.1
                || CapturedWindowWidth is not uint width || CapturedWindowHeight is not uint height || height == 0)
                return;

            var boundsType = Math.Abs((double)width / height - 4.0 / 3.0) < 0.1 ? ObsBoundsType.Stretch : ObsBoundsType.ScaleInner;
            if (boundsType == _captureBoundsType)
                return;

            _captureBoundsType = boundsType;
            ApplyCaptureBounds(_gameCaptureItem);
            Log.Information($"Game hooked at {width}x{height} while recording, capture bounds set to {boundsType}");
        }
#endif

#if WINDOWS
        private static void AddGameCapture(string windowSpec, bool withHookTimeout)
        {
            try
            {
                GameCaptureSource = new GameCapture("gameplay", GameCapture.CaptureMode.SpecificWindow);
                GameCaptureSource.SetWindow(windowSpec);
                _gameCaptureAddedAt = DateTime.Now;

                // OBS can't auto-detect HDR game capture and defaults a 10-bit (R10G10B10A2)
                // swapchain to sRGB, which looks washed out. Force Rec.2100 PQ.
                if (_isHdrDisplay)
                {
                    GameCaptureSource.SetRgb10A2ColorSpace(GameCapture.Rgb10A2ColorSpace.Pq2100);
                    _colorSpaceChecked.Reset();
                    Log.Information("Game capture color space set to Rec.2100 PQ");
                }
                else
                {
                    _colorSpaceChecked.Set();
                }

                Log.Information($"Game capture configured for: {windowSpec.Split(':')[^1]}");

                // Add game capture to scene (top layer - visible when hooked)
                _gameCaptureItem = _mainScene!.AddSource(GameCaptureSource);

                // Start a timer to check if game capture hooks within 90 seconds
                if (withHookTimeout)
                    StartGameCaptureHookTimeoutTimer();

                // Subscribe to GameCapture's hooked/unhooked events (IsHooked is tracked automatically)
                GameCaptureSource.Hooked += OnGameCaptureHookedEvent;
                GameCaptureSource.Unhooked += OnGameCaptureUnhookedEvent;
            }
            catch (Exception ex)
            {
                Log.Warning($"Game Capture source not available: {ex.Message}. Using Display Capture only.");
                GameCaptureSource = null;
            }
        }

        // Whoever holds a game's hook (OBS Studio's preview, Streamlabs, ...) owns its log pipe
        private static bool IsGameHookTaken(string exeFileName)
        {
            var processes = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exeFileName));
            try
            {
                return processes.Any(p => Directory.GetFiles(@"\\.\pipe\", $"CaptureHook_Pipe{p.Id}").Length > 0);
            }
            catch (Exception ex)
            {
                Log.Warning($"Failed to check the game hook pipe: {ex.Message}");
                return false;
            }
            finally
            {
                foreach (var process in processes) process.Dispose();
            }
        }

        /// <summary>
        /// Called when the recorded game regains focus: hands the game hook to OBS Studio while it streams or
        /// records, and retries game capture once the hook is free.
        /// </summary>
        public static void OnGameFocused(IntPtr gameWindow)
        {
            if (Interlocked.Exchange(ref _obsCheckPending, 1) == 1) return;

            _ = Task.Run(async () =>
            {
                // OBS only logs a stream start once connected, which can land after a quick tab back
                await Task.Delay(ObsCheckDelayMs);
                Interlocked.Exchange(ref _obsCheckPending, 0);
                SyncGameCaptureWithObs(gameWindow);
            });
        }

        private static void SyncGameCaptureWithObs(IntPtr gameWindow)
        {
            // Start and stop hold this for their whole run; skip rather than race them
            if (!_recorderLock.Wait(0)) return;
            try
            {
                if (_isStoppingOrStopped || _mainScene == null || _captureWindowSpec == null || AppState.Instance.Recording == null) return;

                bool obsActive = ObsStudioOutput.IsStreamingOrRecording();
                if (GameCaptureSource != null && (obsActive || ObsStudioOutput.IsHookingGame(_captureWindowSpec.Split(':')[^1], _gameCaptureAddedAt)))
                    ReleaseGameCaptureToObs(gameWindow);
                else if (!obsActive && GameCaptureSource == null && !IsGameHookTaken(_captureWindowSpec.Split(':')[^1]))
                    RetryGameCapture();
            }
            catch (Exception ex)
            {
                Log.Warning($"Failed to update game capture on focus: {ex.Message}");
            }
            finally
            {
                _recorderLock.Release();
            }
        }

        private static void ReleaseGameCaptureToObs(IntPtr gameWindow)
        {
            Log.Information("OBS Studio wants the game hook, releasing game capture");

            // A late hook would remove the fallbacks added below
            GameCaptureSource!.Hooked -= OnGameCaptureHookedEvent;

            // The hooked handler removed the fallbacks; bring them back before the game capture goes
            if (_displayItem == null)
            {
                AddMonitorCapture(warnIfNotFound: false);
                ApplyCaptureBounds(_displayItem);
                FollowGameMonitor(gameWindow);
            }
            if (_windowCaptureItem == null)
            {
                AddWindowCapture(_captureWindowSpec!);
                ApplyCaptureBounds(_windowCaptureItem);
                for (int i = 0; i < HookWaitMs / 50 && !_isWindowCaptureHooked && !_isWindowCaptureBlocked; i++)
                    Thread.Sleep(50);
            }

            DisposeGameCaptureSource();

            if (AppState.Instance.Recording is { } recording)
                recording.IsUsingGameHook = false;
            UpdateFallbackCapture();
            _ = MessageService.SendStateToFrontend("Released game capture");
        }

        private static void RetryGameCapture()
        {
            Log.Information("Game hook is free, retrying game capture");

            // If the hook times out again, the next tab-in tries again
            AddGameCapture(_captureWindowSpec!, withHookTimeout: true);
            ApplyCaptureBounds(_gameCaptureItem);
        }
#endif

#if WINDOWS
        /// <summary>
        /// Game capture can't tell 10-bit HDR from 10-bit SDR, but window capture gets the frame from DWM
        /// with the real color space applied, so keep whichever interpretation matches it.
        /// </summary>
        private static void CheckGameColorSpace(GameCapture capture)
        {
            const int delayMs = 250;
            const double minContrast = 6;
            const double matchDiff = 5;
            string? lastDiffs = null;

            try
            {
                for (var deadline = DateTime.UtcNow.AddSeconds(60); DateTime.UtcNow < deadline;)
                {
                    Thread.Sleep(delayMs);
                    var pq = SampleCaptures(capture);
                    if (pq == null) return;
                    if (pq.Value.Contrast < minContrast) continue;

                    double hdrDiff = GridDiff(LumaGrid(pq.Value.Game, 1, null), pq.Value.Window);
                    if (hdrDiff <= matchDiff)
                    {
                        Log.Information($"Game capture color space matches window capture (difference {hdrDiff:F1})");
                        return;
                    }

                    // Motion can offset the captures by a frame, so only test sRGB when the image looks SDR
                    double sdrDiff = SdrDiff(pq.Value.Game, pq.Value.Window);
                    lastDiffs = $" (difference {hdrDiff:F1} as HDR, {sdrDiff:F1} as SDR)";
                    if (sdrDiff >= hdrDiff) continue;

                    if (!SetCheckedColorSpace(capture, GameCapture.Rgb10A2ColorSpace.Srgb)) return;
                    Thread.Sleep(delayMs);
                    var srgb = SampleCaptures(capture);
                    if (srgb == null) return;
                    double srgbDiff = SdrDiff(srgb.Value.Game, srgb.Value.Window);
                    if (srgbDiff <= matchDiff && srgbDiff < sdrDiff / 2)
                    {
                        Log.Information($"Game output is 10-bit SDR; game capture color space set to sRGB (difference {srgbDiff:F1}, {sdrDiff:F1} as PQ)");
                        return;
                    }
                    if (!SetCheckedColorSpace(capture, GameCapture.Rgb10A2ColorSpace.Pq2100)) return;

                    if (sdrDiff <= matchDiff)
                    {
                        Log.Information($"Game output is SDR; game capture color space matches window capture (difference {sdrDiff:F1})");
                        return;
                    }
                }
                Log.Information($"Game capture color space could not be checked against window capture{lastDiffs}; keeping Rec.2100 PQ");
            }
            catch (Exception ex)
            {
                Log.Warning($"Game capture color space check failed: {ex.Message}");
            }
            finally
            {
                _colorSpaceChecked.Set();
                if (GameCaptureSource == capture && capture.IsHooked)
                    DisposeWindowCaptureSource();
            }
        }

        private static bool SetCheckedColorSpace(GameCapture capture, GameCapture.Rgb10A2ColorSpace colorSpace)
        {
            lock (_colorSpaceCheckLock)
            {
                if (GameCaptureSource != capture)
                    return false;
                capture.SetRgb10A2ColorSpace(colorSpace);
                return true;
            }
        }

        // Frames are downsampled to 128x72 pixels and compared as 32x18 cell averages, so the cursor and small motion don't count
        private const int SampleW = 128, SampleH = 72, GridW = 32, GridH = 18;

        private static (byte[] Game, double[] Window, double Contrast)? SampleCaptures(GameCapture capture)
        {
            ScreenshotData? game, window;
            lock (_colorSpaceCheckLock)
            {
                if (GameCaptureSource != capture || !capture.IsHooked || _windowCaptureSource is not { } windowSource)
                    return null;
                game = capture.TakeScreenshot();
                window = windowSource.TakeScreenshot();
            }

            var gameSamples = SamplePixels(game);
            var windowSamples = SamplePixels(window);
            if (gameSamples == null || windowSamples == null)
                return (Array.Empty<byte>(), Array.Empty<double>(), 0);

            var windowGrid = LumaGrid(windowSamples, 1, null);
            double mean = windowGrid.Average();
            double contrast = Math.Sqrt(windowGrid.Average(v => (v - mean) * (v - mean)));
            return (gameSamples, windowGrid, contrast);
        }

        // DWM puts SDR white at the Windows SDR brightness, so fit that ratio
        private static double SdrDiff(byte[] game, double[] window)
        {
            double best = double.MaxValue;
            for (double k = 0.2; k <= 4; k *= 1.05)
                best = Math.Min(best, GridDiff(LumaGrid(game, k, SdrThroughWindowCapture), window));
            return best;
        }

        // OBS's Reinhard tone map, applied in Rec.2020
        private static void SdrThroughWindowCapture(ref double r, ref double g, ref double b, double k)
        {
            r = SrgbToLinear(r) * k;
            g = SrgbToLinear(g) * k;
            b = SrgbToLinear(b) * k;
            double r2 = Tonemap(0.627403895934699 * r + 0.329283038377884 * g + 0.0433130656874172 * b);
            double g2 = Tonemap(0.0690972893582321 * r + 0.919540395075459 * g + 0.0113623155663092 * b);
            double b2 = Tonemap(0.0163914388751503 * r + 0.0880133078772257 * g + 0.895595253247624 * b);
            r = LinearToSrgb(1.66049100210843 * r2 - 0.58764113878855 * g2 - 0.0728498633198849 * b2);
            g = LinearToSrgb(-0.124550474521591 * r2 + 1.13289989712596 * g2 - 0.00834942260436948 * b2);
            b = LinearToSrgb(-0.0181507633549053 * r2 - 0.100578898008007 * g2 + 1.11872966136291 * b2);

            static double Tonemap(double x)
            {
                x = Math.Clamp(x / (x + 1), 0, 1);
                return SrgbToLinear(Math.Pow(x, 1 / 2.4));
            }
        }

        private static double SrgbToLinear(double c) => c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);

        private static double LinearToSrgb(double c)
        {
            c = Math.Clamp(c, 0, 1);
            return c <= 0.0031308 ? c * 12.92 : 1.055 * Math.Pow(c, 1 / 2.4) - 0.055;
        }

        private delegate void PixelTransform(ref double r, ref double g, ref double b, double k);

        private static double GridDiff(double[] a, double[] b)
        {
            double sum = 0;
            for (int i = 0; i < a.Length; i++)
                sum += Math.Abs(a[i] - b[i]);
            return sum / a.Length;
        }

        private static byte[]? SamplePixels(ScreenshotData? shot)
        {
            if (shot == null || shot.Width == 0 || shot.Height == 0)
                return null;

            var samples = new byte[SampleW * SampleH * 3];
            for (int sy = 0; sy < SampleH; sy++)
            {
                int y = (int)((sy + 0.5) * shot.Height / SampleH);
                for (int sx = 0; sx < SampleW; sx++)
                {
                    int x = (int)((sx + 0.5) * shot.Width / SampleW);
                    int i = (y * (int)shot.Width + x) * 4;
                    int o = (sy * SampleW + sx) * 3;
                    samples[o] = shot.Pixels[i + 2];
                    samples[o + 1] = shot.Pixels[i + 1];
                    samples[o + 2] = shot.Pixels[i];
                }
            }
            return samples;
        }

        private static double[] LumaGrid(byte[] samples, double k, PixelTransform? transform)
        {
            var grid = new double[GridW * GridH];
            for (int sy = 0; sy < SampleH; sy++)
            {
                int row = sy * GridH / SampleH * GridW;
                for (int sx = 0; sx < SampleW; sx++)
                {
                    int o = (sy * SampleW + sx) * 3;
                    double r = samples[o] / 255.0, g = samples[o + 1] / 255.0, b = samples[o + 2] / 255.0;
                    transform?.Invoke(ref r, ref g, ref b, k);
                    grid[row + sx * GridW / SampleW] += (r * 0.2126 + g * 0.7152 + b * 0.0722) * 255;
                }
            }
            double perCell = SampleW / GridW * (SampleH / GridH);
            for (int i = 0; i < grid.Length; i++)
                grid[i] /= perCell;
            return grid;
        }
#endif

        /// <summary>
        /// WGC window capture of the game window, between display and game capture, for games the hook can't attach to.
        /// </summary>
        private static void AddWindowCapture(string windowSpec)
        {
            try
            {
                var source = new WindowCapture("window", windowSpec);
                // Auto picks BitBlt for game window classes (black frames); force WGC and match by exe
                source.Update(s => s.Set("method", 2).Set("priority", 2));
                _windowHookedConnection = source.ConnectSignal(SourceSignal.Hooked, OnWindowCaptureHooked);
                _windowUnhookedConnection = source.ConnectSignal(SourceSignal.Unhooked, OnWindowCaptureUnhooked);
                _windowCaptureItem = _mainScene!.AddSource(source);
                _windowCaptureSource = source;
                _isWindowCaptureBlocked = false;
                _windowCaptureBlockReason = null;
                _windowCaptureClearChecks = 0;
                StartCaptureFallbackMonitor();
                Log.Information($"Window capture (WGC) added for: {windowSpec}");

                // Check now so the recording doesn't start out reporting window capture for a blocked window
                OnCaptureFallbackCheck(null);
            }
            catch (Exception ex)
            {
                Log.Warning($"Window capture not available: {ex.Message}. Using display capture as fallback.");
            }
        }

        private static void OnWindowCaptureHooked(nint calldata)
        {
            _isWindowCaptureHooked = true;
            UpdateFallbackCapture();
        }

        private static void OnWindowCaptureUnhooked(nint calldata)
        {
            _isWindowCaptureHooked = false;
            UpdateFallbackCapture();
        }

        /// <summary>
        /// Window capture carries the video when it has the window and WGC can deliver frames for it
        /// (not exclusive fullscreen, not minimized); display capture otherwise.
        /// </summary>
        private static void UpdateFallbackCapture()
        {
            // Hiding the window item fires "unhooked" synchronously and re-enters here
            if (Monitor.IsEntered(_fallbackCaptureLock)) return;

            lock (_fallbackCaptureLock)
            {
                var windowItem = _windowCaptureItem;
                var displayItem = _displayItem;
                if (windowItem == null || displayItem == null || IsGameCaptureHooked) return;

                bool useWindow = _isWindowCaptureHooked && !_isWindowCaptureBlocked;
                try
                {
                    windowItem.SetVisible(!_isWindowCaptureBlocked);
                    displayItem.SetVisible(!useWindow);
                }
                catch (Exception ex)
                {
                    Log.Warning($"Failed to switch fallback capture: {ex.Message}");
                }

                var recording = AppState.Instance.Recording;
                if (recording != null && recording.IsUsingWindowCapture != useWindow)
                {
                    recording.IsUsingWindowCapture = useWindow;
                    Log.Information(useWindow
                        ? "Using window capture"
                        : $"Using display capture ({_windowCaptureBlockReason ?? "window not captured"})");
                    _ = MessageService.SendStateToFrontend("Updated capture method");
                }
            }
        }

        private static void StartCaptureFallbackMonitor()
        {
            StopCaptureFallbackMonitor();
            _captureFallbackTimer = new System.Threading.Timer(
                OnCaptureFallbackCheck,
                null,
                CaptureFallbackCheckIntervalMs,
                CaptureFallbackCheckIntervalMs
            );
        }

        private static void StopCaptureFallbackMonitor()
        {
            _captureFallbackTimer?.Dispose();
            _captureFallbackTimer = null;
        }

        private static void OnCaptureFallbackCheck(object? state)
        {
            try
            {
                var source = _windowCaptureSource;
                var spec = _captureWindowSpec;
                if (_isStoppingOrStopped || source == null || spec == null) return;

                string? reason = GetWindowCaptureBlockReason(spec.Split(':')[^1]);
                if (reason != null)
                {
                    _windowCaptureClearChecks = 0;
                    if (_isWindowCaptureBlocked) return;
                    _isWindowCaptureBlocked = true;
                    _windowCaptureBlockReason = reason;
                    UpdateFallbackCapture();
                    return;
                }

                if (!_isWindowCaptureBlocked) return;
                if (++_windowCaptureClearChecks < WindowCaptureUnblockChecks) return;

                _isWindowCaptureBlocked = false;
                _windowCaptureBlockReason = null;

                // A failed WGC init is sticky per window; an update resets it so capture is retried
                source.SetWindow(spec);
                UpdateFallbackCapture();
            }
            catch (Exception ex)
            {
                Log.Warning($"Capture fallback check failed: {ex.Message}");
            }
        }

        private static string? GetWindowCaptureBlockReason(string exeFileName)
        {
#if WINDOWS
            if (WindowUtils.IsExclusiveFullscreenActive())
                return "exclusive fullscreen";
            if (WindowUtils.IsExeWindowMinimized(exeFileName))
                return "window minimized";
#endif
            return null;
        }

        private static void DisposeWindowCaptureSource()
        {
            StopCaptureFallbackMonitor();

            // Disconnect first so the item removal below doesn't re-enter the handlers
            _windowHookedConnection?.Dispose();
            _windowHookedConnection = null;
            _windowUnhookedConnection?.Dispose();
            _windowUnhookedConnection = null;

            var item = _windowCaptureItem;
            _windowCaptureItem = null;
            if (item != null)
            {
                try
                {
                    item.Remove();
                }
                catch (Exception ex)
                {
                    Log.Warning($"Failed to remove window capture scene item: {ex.Message}");
                }
            }

            WindowCapture? source;
            lock (_colorSpaceCheckLock)
            {
                source = _windowCaptureSource;
                _windowCaptureSource = null;
            }
            if (source != null)
            {
                try
                {
                    source.Dispose();
                }
                catch (Exception ex)
                {
                    Log.Warning($"Failed to dispose window capture source: {ex.Message}");
                }
            }

            _isWindowCaptureHooked = false;
            _isWindowCaptureBlocked = false;
            _windowCaptureBlockReason = null;
            _windowCaptureClearChecks = 0;
        }

        private static void TryAddGameAudioSource(string windowSpec, float volume)
        {
            try
            {
                var source = new ApplicationAudioCapture("Game Audio")
                    .SetWindow(windowSpec, ApplicationAudioCapture.WindowPriority.Executable);
                source.Volume = volume;
                source.Hooked += OnGameAudioHooked;
                source.Unhooked += OnGameAudioUnhooked;
                _mainScene!.AddSource(source);
                _gameAudioSource = source;
                Log.Information($"Game audio capture added for: {windowSpec}");
            }
            catch (Exception ex)
            {
                Log.Warning($"Game audio capture not available: {ex.Message}. Recording the selected output devices instead.");
            }
        }

        private static void OnGameAudioHooked(ApplicationAudioCapture capture)
        {
            Log.Information($"Game audio captured from {capture.HookedExecutable}");
        }

        private static void OnGameAudioUnhooked(ApplicationAudioCapture capture)
        {
            Log.Information("Game audio capture lost its process");
        }

        private static void StartGameCaptureHookTimeoutTimer()
        {
            // Dispose any existing timer first
            StopGameCaptureHookTimeoutTimer();

            // Create a new timer that checks after 90 seconds
            _gameCaptureHookTimeoutTimer = new System.Threading.Timer(
                CheckGameCaptureHookStatus,
                null,
                90000, // 90 seconds delay
                Timeout.Infinite // Don't repeat
            );

            Log.Information("Started game capture hook timer (90 seconds)");
        }

        private static void StopGameCaptureHookTimeoutTimer()
        {
            if (_gameCaptureHookTimeoutTimer != null)
            {
                _gameCaptureHookTimeoutTimer.Dispose();
                _gameCaptureHookTimeoutTimer = null;
                Log.Information("Stopped game capture hook timer");
            }
        }

        private static void StartDiskSpaceMonitor()
        {
            StopDiskSpaceMonitor();

            _diskSpaceMonitorTimer = new System.Threading.Timer(
                OnDiskSpaceCheck,
                null,
                DiskSpaceCheckIntervalMs,
                DiskSpaceCheckIntervalMs
            );

            Log.Information($"Started disk space monitor (every {DiskSpaceCheckIntervalMs / 1000}s, stop below {GetRecordingFreeSpaceThresholdBytes() / (1024 * 1024)} MB free)");
        }

        // Estimates worst-case bytes/sec written to disk based on the configured rate control,
        // so the low-space threshold can scale with bitrate (a single 60s gap at a high bitrate
        // can otherwise burn through hundreds of MB before the next check).
        private static long EstimateRecordingBytesPerSecond()
        {
            // Use the active recording's effective settings (per-game override aware) when present,
            // falling back to the global settings for the pre-start check / when nothing is recording.
            string rateControl = _activeEffectiveSettings?.RateControl ?? Settings.Instance.RateControl;
            int bitrate = _activeEffectiveSettings?.Bitrate ?? Settings.Instance.Bitrate;
            int maxBitrate = _activeEffectiveSettings?.MaxBitrate ?? Settings.Instance.MaxBitrate;

            int videoMbps = rateControl switch
            {
                "CBR" => bitrate,
                "VBR" => maxBitrate,
                // CRF/CQP are quality-based with no explicit cap; assume a high worst case.
                _ => Math.Max(maxBitrate, QualityModeAssumedMbps)
            };

            // Add 1 Mbps of headroom for audio tracks (a few AAC tracks at 128 kbps each).
            long bitsPerSecond = (videoMbps + 1L) * 1_000_000L;
            return bitsPerSecond / 8L;
        }

        // Free-space threshold at which we stop recording: enough to cover one check interval of
        // writing (with margin) plus a finalization buffer, never below the absolute floor.
        private static long GetRecordingFreeSpaceThresholdBytes()
        {
            long intervalSeconds = DiskSpaceCheckIntervalMs / 1000;
            long perIntervalWithMargin = (long)(EstimateRecordingBytesPerSecond() * intervalSeconds * 1.5);
            const long finalizationBufferBytes = 128L * 1024 * 1024; // 128 MB to finalize the file
            long threshold = perIntervalWithMargin + finalizationBufferBytes;
            return Math.Max(StorageService.MinimumRecordingFreeSpaceBytes, threshold);
        }

        private static void StopDiskSpaceMonitor()
        {
            if (_diskSpaceMonitorTimer != null)
            {
                _diskSpaceMonitorTimer.Dispose();
                _diskSpaceMonitorTimer = null;
                Log.Information("Stopped disk space monitor");
            }
        }

        // Stops the recording when the drive runs low on space, while OBS can still finalize the file
        // cleanly. Runs on a thread pool thread (System.Threading.Timer).
        private static void OnDiskSpaceCheck(object? state)
        {
            try
            {
                var driveSpace = StorageService.GetContentDriveSpaceGb();
                AppState.Instance.SetRecordingDriveSpaceGb(
                    driveSpace?.UsedGb,
                    driveSpace?.FreeGb,
                    sendToFrontend: false
                );

                long? freeBytes = StorageService.GetContentDriveFreeBytes();
                if (freeBytes == null || freeBytes.Value >= GetRecordingFreeSpaceThresholdBytes())
                    return;

                if (Settings.Instance.UnlimitedStorage)
                {
                    StopForLowDiskSpace(freeBytes.Value);
                    return;
                }

                // A cleanup can outlast the next tick
                if (Interlocked.CompareExchange(ref _freeingDiskSpace, 1, 0) != 0)
                    return;

                string? recordingPath = AppState.Instance.Recording?.FilePath;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        long threshold = GetRecordingFreeSpaceThresholdBytes();
                        // Enough headroom that the next checks don't delete one file at a time
                        long target = threshold + EstimateRecordingBytesPerSecond() * 600;
                        if (await StorageService.TryFreeSpaceForRecording(threshold, target, recordingPath))
                            return;
                    }
                    catch (Exception ex)
                    {
                        Log.Warning($"Failed to free disk space during recording: {ex.Message}");
                    }
                    finally
                    {
                        Interlocked.Exchange(ref _freeingDiskSpace, 0);
                    }

                    // The cleanup can outlast the recording it was started for
                    if (AppState.Instance.Recording?.FilePath != recordingPath)
                        return;

                    long? currentFree = StorageService.GetContentDriveFreeBytes();
                    if (currentFree != null && currentFree.Value < GetRecordingFreeSpaceThresholdBytes())
                        StopForLowDiskSpace(currentFree.Value);
                });
            }
            catch (Exception ex)
            {
                Log.Warning($"Disk space monitor check failed: {ex.Message}");
            }
        }

        private static void StopForLowDiskSpace(long freeBytes)
        {
            try
            {
                // Only act once, and not if a failure stop (e.g. OBS output stop) is already being handled.
                if (Interlocked.CompareExchange(ref _unexpectedStopHandled, 1, 0) != 0)
                    return;

                // Stop the timer so we don't fire again while tearing down.
                StopDiskSpaceMonitor();

                // The game is still in the foreground and the drive is still low, so stop the detection
                // loop from immediately retrying until the user switches foreground window.
                GameDetectionService.PreventRetryRecording = true;

                double freeMb = freeBytes / (1024.0 * 1024.0);
                long thresholdMb = GetRecordingFreeSpaceThresholdBytes() / (1024 * 1024);
                Log.Warning($"Recording drive low on space ({freeMb:F0} MB free, threshold {thresholdMb} MB). Stopping recording to finalize the file safely.");

                _ = Task.Run(async () =>
                {
                    try
                    {
                        await ShowModal("Recording stopped: running low on disk space",
                            $"The recording drive is running low on space ({freeMb:F0} MB free), so recording was stopped to save the file safely. Free up some space before recording again.",
                            "error");
                        _ = Task.Run(() => PlaySound("error"));
                    }
                    catch (Exception ex)
                    {
                        Log.Error($"Error notifying frontend of low disk space stop: {ex.Message}");
                    }
                    finally
                    {
                        // Segra-initiated graceful stop: OBS finalizes the file, then Output.Stopped
                        // fires with ObsOutputStopCode.Success and is ignored by OnOutputStopped.
                        await StopRecording();
                    }
                });
            }
            catch (Exception ex)
            {
                Log.Warning($"Disk space monitor check failed: {ex.Message}");
            }
        }

        private static void CheckGameCaptureHookStatus(object? state)
        {
            // Check if game capture has hooked
            if (!IsGameCaptureHooked)
            {
                Log.Warning("Game capture did not hook within 90 seconds. Removing game capture source.");
                DisposeGameCaptureSource();
            }
            else
            {
                Log.Information("Game capture hook check completed. Hook status: {0}", IsGameCaptureHooked ? "Hooked" : "Not hooked");
                // Just stop the timer without disposing the game capture source if it's hooked
                StopGameCaptureHookTimeoutTimer();
            }
        }

        public static void DisposeDisplaySource()
        {
            if (_displayItem != null)
            {
                try
                {
                    Log.Information("Removing display scene item from scene");
                    _displayItem.Remove();
                }
                catch (Exception ex)
                {
                    Log.Warning($"Failed to remove display scene item: {ex.Message}");
                }
                _displayItem = null;
            }

            if (_displaySource != null)
            {
#if !WINDOWS
                // Covers a screen picked after the start stopped waiting for it
                SavePortalRestoreToken(_displaySource);
#endif
                try
                {
                    Log.Information("Disposing display source");
                    _displaySource.Dispose();
                }
                catch (Exception ex)
                {
                    Log.Warning($"Failed to dispose display source: {ex.Message}");
                }
                _displaySource = null;
            }

            _displayFollowsGame = false;
            _displayMonitorIndex = -1;
        }

        /// <summary>
        /// Clears encoder references. Encoders are manually disposed since AutoDispose is false.
        /// </summary>
        public static void DisposeEncoders()
        {
            try { _videoEncoder?.Dispose(); } catch (Exception ex) { Log.Warning($"Error disposing video encoder: {ex.Message}"); }
            _videoEncoder = null;

            foreach (var audioEncoder in _audioEncoders)
            {
                try { audioEncoder.Dispose(); } catch (Exception ex) { Log.Warning($"Error disposing audio encoder: {ex.Message}"); }
            }
            _audioEncoders.Clear();
        }

        /// <summary>
        /// Continues the session recording in a new file from the next keyframe. Returns false when the
        /// recording can't be split, e.g. while it is stopping.
        /// </summary>
        internal static bool SplitRecordingFile()
        {
            if (!_recorderLock.Wait(0))
                return false;
            try
            {
                return _canSplitRecording && _output != null && _output.SplitFile();
            }
            finally
            {
                _recorderLock.Release();
            }
        }

        private static void OnRecordingFileChanged(nint calldata)
        {
            string? nextFile = Calldata.GetString(calldata, "next_file");
            var recording = AppState.Instance.Recording;
            if (string.IsNullOrEmpty(nextFile) || recording?.FilePath == null)
                return;

            recording.AddSplitFile(nextFile, DateTime.Now - recording.StartTime);
            Log.Information($"Recording continues in {nextFile}");
            MatchSplitService.SaveFinishedFile(recording, _activeEffectiveSettings?.DiscardSessionsWithoutBookmarks ?? Settings.Instance.DiscardSessionsWithoutBookmarks);
        }

        /// <summary>
        /// Clears output references. Outputs are manually disposed since AutoDispose is false;
        /// disposing an Output/ReplayBuffer also disconnects its Stopped/Saved subscriptions.
        /// </summary>
        public static void DisposeOutput()
        {
            // The 'saved' signal cannot be delivered past this point; fail any pending save so
            // its waiter doesn't sit out the backstop. If OBS still completes the file during
            // disposal, the orphaned-file recovery scan picks it up. Disposing the output also
            // joins any in-flight mux thread, so nothing stays unresolved on the OBS side.
            FailActiveReplaySave("The recording stopped before the replay finished saving. If the file completed, it can be recovered when Segra restarts.");
            lock (_replaySaveLock)
                _previousSaveIndeterminate = false;

            _canSplitRecording = false;
            try { _fileChangedConnection?.Dispose(); } catch (Exception ex) { Log.Warning($"Error disconnecting file split signal: {ex.Message}"); }
            _fileChangedConnection = null;
            try { _output?.Dispose(); } catch (Exception ex) { Log.Warning($"Error disposing output: {ex.Message}"); }
            _output = null;

            try { _bufferOutput?.Dispose(); } catch (Exception ex) { Log.Warning($"Error disposing buffer output: {ex.Message}"); }
            _bufferOutput = null;

            DisposeWebcamOutputs();
        }

#if WINDOWS
        private const string ObsVersionsUrl = "https://segra.tv/api/obs/versions";

        public static async Task AvailableOBSVersionsAsync()
        {
            try
            {
                // SEGRA_OBS_VERSIONS_URL overrides the endpoint (useful for staging / local testing).
                string url = Environment.GetEnvironmentVariable("SEGRA_OBS_VERSIONS_URL") ?? ObsVersionsUrl;
                List<OBSVersion>? response = null;
                using (HttpClient client = new())
                {
                    // Fail fast instead of the default 100s timeout when unreachable.
                    client.Timeout = TimeSpan.FromSeconds(15);
                    if (!Settings.Instance.AirplaneMode)
                    {
                        client.DefaultRequestHeaders.UserAgent.TryParseAdd($"Segra/{UpdateService.GetCurrentVersion()}");
                        client.DefaultRequestHeaders.UserAgent.TryParseAdd($"(Windows {Environment.OSVersion.Version.ToString(3)})");
                        client.DefaultRequestHeaders.Add("X-Segra-First-Run", Program.IsFirstRun ? "1" : "0");
                    }

                    try
                    {
                        response = await client.GetFromJsonAsync<List<Core.Models.OBSVersion>>(url);
                        if (response != null)
                        {
                            Log.Information($"Available OBS versions: {string.Join(", ", response.Select(v => v.Version))}");
                        }
                        else
                        {
                            Log.Warning("Received null OBS versions list from API");
                            response = [];
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Error($"Error parsing OBS versions from API: {ex.Message}");
                        response = [];
                    }
                }

#if DEBUG || LOCAL_BUILD
                // Dev and local builds skip the compatibility filter so every version is selectable for testing.
                Log.Information($"Debug or local build: showing all OBS versions: {string.Join(", ", (response ?? []).Select(v => v.Version))}");
#else
                // Filter versions based on current Segra version compatibility
                if (response != null && response.Count > 0)
                {
                    // Get the current Segra version
                    NuGet.Versioning.SemanticVersion currentVersion = UpdateService.GetCurrentVersion();

                    // Filter to only compatible versions
                    List<Core.Models.OBSVersion> compatibleVersions = response.Where(v =>
                    {
                        // SupportsFrom: null or empty means no lower limit
                        bool supportsFrom = string.IsNullOrEmpty(v.SupportsFrom) ||
                                          (NuGet.Versioning.SemanticVersion.TryParse(v.SupportsFrom, out var minVersion) &&
                                           currentVersion >= minVersion);

                        // SupportsTo: null or empty means no upper limit
                        bool supportsTo = v.SupportsTo == null ||
                                        string.IsNullOrEmpty(v.SupportsTo) ||
                                        (NuGet.Versioning.SemanticVersion.TryParse(v.SupportsTo, out var maxVersion) &&
                                         currentVersion <= maxVersion);

                        return supportsFrom && supportsTo;
                    }).ToList();

                    Log.Information($"Compatible OBS versions for Segra {currentVersion}: {string.Join(", ", compatibleVersions.Select(v => v.Version))}");
                    response = compatibleVersions;
                }
#endif

                SettingsService.SetAvailableOBSVersions(response ?? []);
            }
            catch (Exception ex)
            {
                Log.Error($"Failed to get available OBS versions: {ex.Message}");
            }
        }
#endif

        public static bool IsOBSInstalled()
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
#if WINDOWS
            return File.Exists(Path.Combine(baseDir, "obs.dll"));
#else
            // The launcher / re-exec resolves a runtime and exports SEGRA_OBS_DATA_PATH when it
            // succeeds; treat that as installed. Otherwise detect a downloaded bundle, a bundled
            // libobs, or a system obs-studio install.
            string? dataPath = Environment.GetEnvironmentVariable("SEGRA_OBS_DATA_PATH");
            if (!string.IsNullOrEmpty(dataPath) && Directory.Exists(dataPath))
                return true;

            return File.Exists(Path.Combine(Platform.Linux.LinuxObsRuntime.DownloadedBundleDir(), "lib", "libobs.so.0"))
                || File.Exists(Path.Combine(baseDir, "lib", "libobs.so.0"))
                || File.Exists(Path.Combine(baseDir, "libobs.so.0"))
                || LinuxSystemLibObsPath() != null;
#endif
        }

#if !WINDOWS
        // Locate a system-installed libobs (obs-studio package) across common library directories.
        private static string? LinuxSystemLibObsPath()
        {
            string[] dirs =
            {
                "/usr/lib/x86_64-linux-gnu",
                "/usr/lib64",
                "/usr/lib",
                "/usr/local/lib",
                "/usr/local/lib/x86_64-linux-gnu",
            };
            foreach (var d in dirs)
            {
                var p = Path.Combine(d, "libobs.so.0");
                if (File.Exists(p)) return p;
            }
            return null;
        }
#endif

        public static async Task CheckIfExistsOrDownloadAsync(bool isUpdate = false)
        {
            Log.Information("Checking if OBS is installed");

#if !WINDOWS
            // Linux: use an already-resolved runtime (downloaded/bundled/system), the caller shows install steps otherwise
            if (IsOBSInstalled())
            {
                Log.Information("OBS runtime found (downloaded, bundled, or system)");
                // Deliberately no version list: a resolved runtime can't be switched, see AdvancedSection.tsx.
                return;
            }

            throw new Exception("No OBS runtime found");
#else
            if (isUpdate)
            {
                // We need to reinstall the Segra app to apply the update, because all OBS resources are placed in the app directory
                Settings.Instance.PendingOBSUpdate = true;
                SettingsService.SaveSettings();
                await UpdateService.ForceReinstallCurrentVersionAsync();
                await ShowModal("OBS Update", "Please restart Segra to apply the update.");
                return;
            }

            if (IsOBSInstalled() && !Settings.Instance.PendingOBSUpdate)
            {
                Log.Information("OBS is installed");
                // Refresh versions for the UI in the background; don't stall init on this network call.
                _ = AvailableOBSVersionsAsync();
                return;
            }

            await AvailableOBSVersionsAsync();

            string currentDirectory = AppDomain.CurrentDomain.BaseDirectory;

            // Store obs.zip and hash in AppData to preserve them across updates
            string appDataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Segra");
            Directory.CreateDirectory(appDataDir); // Ensure directory exists

            string zipPath = Path.Combine(appDataDir, "obs.zip");
            string localHashPath = Path.Combine(appDataDir, "obs.hash");
            bool needsDownload = true;

            // Determine which version to download
            string? selectedVersion = Settings.Instance.SelectedOBSVersion;
            Core.Models.OBSVersion? versionToDownload = null;

            // If a specific version is selected, try to find it
            if (!string.IsNullOrEmpty(selectedVersion))
            {
                versionToDownload = AppState.Instance.AvailableOBSVersions
                    .FirstOrDefault(v => v.Version == selectedVersion);

                if (versionToDownload == null)
                {
                    Log.Warning($"Selected OBS version {selectedVersion} not found in available versions. Using latest stable version.");
                }
            }

            // If no specific version was selected or found, use the latest non-beta version
            if (versionToDownload == null)
            {
                versionToDownload = AppState.Instance.AvailableOBSVersions
                    .Where(v => !v.IsBeta)
                    .OrderByDescending(v => System.Version.TryParse(v.Version, out var parsed) ? parsed : new System.Version(0, 0))
                    .FirstOrDefault();

                Log.Information($"Using latest stable OBS version: {versionToDownload?.Version}");
            }

            // Download the selected or latest version
            if (versionToDownload != null)
            {
                Log.Information($"Using OBS version: {versionToDownload.Version}");
                string metadataUrl = versionToDownload.Url; // This is the GitHub metadata URL

                using (var httpClient = new HttpClient())
                {
                    httpClient.Timeout = Timeout.InfiniteTimeSpan;

                    // Fetch the metadata from GitHub to resolve the real download URL + hash.
                    var metadata = await FetchGitHubFileMetadataAsync(httpClient, metadataUrl, versionToDownload.Version);
                    string remoteHash = metadata.Sha;
                    string actualDownloadUrl = metadata.DownloadUrl;

                    // Check if we already have the file with the correct hash
                    if (!isUpdate && File.Exists(zipPath) && File.Exists(localHashPath))
                    {
                        string localHash = await File.ReadAllTextAsync(localHashPath);
                        if (localHash == remoteHash)
                        {
                            Log.Information("Found existing obs.zip with matching hash. Skipping download.");
                            needsDownload = false;
                        }
                        else
                        {
                            Log.Information("Found existing obs.zip but hash doesn't match. Downloading new version.");
                            needsDownload = true;
                        }
                    }

                    // If this is an update or we need to download, proceed with download
                    if (needsDownload)
                    {
                        Log.Information($"Downloading OBS version {versionToDownload.Version}");

                        httpClient.DefaultRequestHeaders.Clear();

                        // Download with progress reporting
                        using var downloadResponse = await httpClient.GetAsync(actualDownloadUrl, HttpCompletionOption.ResponseHeadersRead);
                        downloadResponse.EnsureSuccessStatusCode();

                        var totalBytes = downloadResponse.Content.Headers.ContentLength ?? -1L;
                        using var contentStream = await downloadResponse.Content.ReadAsStreamAsync();
                        using var fileStream = new FileStream(zipPath, FileMode.Create, FileAccess.Write, FileShare.None, 8192, true);

                        var buffer = new byte[8192];
                        long totalBytesRead = 0;
                        int bytesRead;
                        int lastReportedProgress = -1;

                        while ((bytesRead = await contentStream.ReadAsync(buffer, 0, buffer.Length)) > 0)
                        {
                            await fileStream.WriteAsync(buffer, 0, bytesRead);
                            totalBytesRead += bytesRead;

                            if (totalBytes > 0)
                            {
                                int progress = (int)((totalBytesRead * 100) / totalBytes);
                                // Only send update if progress changed (avoid flooding)
                                if (progress != lastReportedProgress)
                                {
                                    lastReportedProgress = progress;
                                    await SendFrontendMessage("ObsDownloadProgress", new { progress, status = "downloading" });
                                }
                            }
                        }

                        // Save the hash for future reference
                        await File.WriteAllTextAsync(localHashPath, remoteHash);

                        Log.Information("Download complete");
                    }
                }

                // This should already be deleted on reinstall, but just in case
                if (Settings.Instance.PendingOBSUpdate)
                {
                    string dataPath = Path.Combine(currentDirectory, "data");
                    if (Directory.Exists(dataPath))
                    {
                        Directory.Delete(dataPath, true);
                    }

                    string obsPluginsPath = Path.Combine(currentDirectory, "obs-plugins");
                    if (Directory.Exists(obsPluginsPath))
                    {
                        Directory.Delete(obsPluginsPath, true);
                    }

                    string corePath = Path.Combine(currentDirectory, "core");
                    if (Directory.Exists(corePath))
                    {
                        Directory.Delete(corePath, true);
                    }
                }

                try
                {
                    ZipFile.ExtractToDirectory(zipPath, currentDirectory, true);

                    if (Settings.Instance.PendingOBSUpdate)
                    {
                        await ShowModal("OBS Update", $"OBS update to {versionToDownload.Version} applied successfully.");
                        Settings.Instance.PendingOBSUpdate = false;
                        SettingsService.SaveSettings();
                    }
                }
                catch (Exception ex)
                {
                    Log.Error($"Failed to extract OBS: {ex.Message}");
                    await ShowModal("OBS Update", "Failed to apply OBS update. Please try again.", "error");
                    throw;
                }

                Log.Information("OBS setup complete");
                return;
            }

            // Throw so InitializeAsync shows the recorder-error modal instead of failing silently.
            Log.Error("No OBS versions available to install the recorder (version server unreachable).");
            throw new InvalidOperationException("No OBS versions available to install the recorder.");
#endif
        }

        // Resolves a GitHub contents-API URL to the file's metadata (download_url + sha). Shared by the
        // Windows OBS zip download and the Linux runtime download.
        private static async Task<GitHubFileMetadata> FetchGitHubFileMetadataAsync(HttpClient client, string metadataUrl, string versionLabel)
        {
            client.DefaultRequestHeaders.UserAgent.TryParseAdd("Segra");
            client.DefaultRequestHeaders.Accept.TryParseAdd("application/vnd.github.v3.json");

            Log.Information($"Fetching metadata for OBS version {versionLabel} from {metadataUrl}");
            var response = await client.GetAsync(metadataUrl);
            if (!response.IsSuccessStatusCode)
            {
                Log.Error($"Failed to fetch metadata from {metadataUrl}. Status: {response.StatusCode}");
                throw new Exception($"Failed to fetch file metadata: {response.ReasonPhrase}");
            }

            var metadata = System.Text.Json.JsonSerializer.Deserialize<GitHubFileMetadata>(
                await response.Content.ReadAsStringAsync());
            if (metadata?.DownloadUrl == null)
            {
                Log.Error("Download URL not found in the API response.");
                throw new Exception("Invalid API response: Missing download URL.");
            }
            return metadata;
        }

        private class GitHubFileMetadata
        {
            [System.Text.Json.Serialization.JsonPropertyName("sha")]
            public required string Sha { get; set; }
            [System.Text.Json.Serialization.JsonPropertyName("download_url")]
            public required string DownloadUrl { get; set; }
        }

        public static void PlaySound(string resourceName, int delay = 0)
        {
            Thread.Sleep(delay);
            using var stream = Properties.Resources.ResourceManager.GetStream(resourceName);
            if (stream == null)
                throw new ArgumentException($"Resource '{resourceName}' not found or not a stream.");

            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            PlatformServices.Sound.Play(ms.ToArray(), Settings.Instance.SoundEffectsVolume);
        }


        private static readonly Dictionary<string, string> EncoderFriendlyNames =
            new(StringComparer.OrdinalIgnoreCase)
            {
                // ── NVIDIA NVENC ────────────────────────────────────
                ["obs_nvenc_h264_tex"] = "NVIDIA NVENC H.264",
                ["obs_nvenc_hevc_tex"] = "NVIDIA NVENC H.265",
                ["obs_nvenc_av1_tex"] = "NVIDIA NVENC AV1",

                // ── AMD AMF ────────────────────────────────────────
                ["h264_texture_amf"] = "AMD AMF H.264",
                ["h265_texture_amf"] = "AMD AMF H.265",
                ["av1_texture_amf"] = "AMD AMF AV1",

                // ── Intel Quick Sync ───────────────────────────────
                ["obs_qsv11_v2"] = "Intel QSV H.264",
                ["obs_qsv11_hevc"] = "Intel QSV H.265",
                ["obs_qsv11_av1"] = "Intel QSV AV1",

                // ── VAAPI (Linux hardware) ─────────────────────────
                // The texture ('_tex') variants carry OBS_ENCODER_CAP_PASS_TEXTURE, so
                // EncoderInfo reports IsHardware=true; the non-tex variants are internal
                // (software) and are intentionally left out so they don't appear under GPU.
                ["ffmpeg_vaapi_tex"] = "VAAPI H.264",
                ["hevc_ffmpeg_vaapi_tex"] = "VAAPI H.265",
                ["av1_ffmpeg_vaapi_tex"] = "VAAPI AV1",

                // ── CPU / software paths ───────────────────────────
                ["obs_x264"] = "Software x264",
                ["ffmpeg_openh264"] = "Software OpenH264",
            };

        // One entry per group; the name column is only set for encoders offered in the UI
        private static void LogEncoderGroup(string title, List<(string Id, bool IsHardware, string? Name)> encoders, int idWidth)
        {
            var rows = encoders.Select(e =>
                $"\n    {e.Id.PadRight(idWidth)}  {(e.IsHardware ? "hardware" : "software")}{(e.Name != null ? $"  {e.Name}" : "")}");
            Log.Information("{EncoderList}", $"{title} ({encoders.Count}):{string.Concat(rows)}");
        }

        private static void SetAvailableEncodersInState()
        {
            // Enumerate all encoder types using ObsKit.NET
            var encoderTypes = Obs.EnumerateEncoderTypes().ToList();
            var videoEncoders = new List<(string Id, bool IsHardware, string? Name)>();
            var audioEncoders = new List<(string Id, bool IsHardware, string? Name)>();

            // Includes internal encoders, which are enumerated and logged too. Built once since
            // EncoderInfo.Get() re-enumerates every registered encoder internally.
            var encoderInfoById = EncoderInfo.GetAll(includeInternal: true)
                .ToDictionary(e => e.Id, StringComparer.OrdinalIgnoreCase);

            foreach (var encoderId in encoderTypes)
            {
                encoderInfoById.TryGetValue(encoderId, out var info);

                // Deprecated ids are aliases that libobs reroutes to a current encoder
                if (info?.IsDeprecated == true)
                    continue;

                EncoderFriendlyNames.TryGetValue(encoderId, out var name);
                string friendlyName = name ?? encoderId;
                bool isHardware = info?.IsHardware == true;

                (info?.IsAudio == true ? audioEncoders : videoEncoders).Add((encoderId, isHardware, name));

                if (name != null)
                {
                    AppState.Instance.Codecs.Add(new Codec { InternalEncoderId = encoderId, FriendlyName = friendlyName, IsHardwareEncoder = isHardware });
                }
            }

            int idWidth = videoEncoders.Concat(audioEncoders).Select(e => e.Id.Length).DefaultIfEmpty().Max();
            LogEncoderGroup("Video encoders", videoEncoders, idWidth);
            LogEncoderGroup("Audio encoders", audioEncoders, idWidth);

            _ = EnsureCodecAvailableAsync();
        }

        private static async Task EnsureCodecAvailableAsync()
        {
            // A pending migration can still rename the saved codec id
            await MigrationService.WaitForMigrationsAsync();

            static bool IsAvailable(Codec? c) =>
                c != null && AppState.Instance.Codecs.Any(a => a.InternalEncoderId.Equals(c.InternalEncoderId, StringComparison.OrdinalIgnoreCase));

            var codec = Settings.Instance.Codec;
            var unavailable = Settings.Instance.UnavailableCodec;
            if (unavailable != null && IsAvailable(unavailable))
            {
                Log.Information($"Codec '{unavailable.FriendlyName}' is available again, switched back from '{codec?.FriendlyName}'");
                Settings.Instance.Codec = unavailable;
                Settings.Instance.UnavailableCodec = null;
                SettingsService.SaveSettings();
                _ = MessageService.SendSettingsToFrontend("Codec restored");
                return;
            }

            if (!IsAvailable(codec))
            {
                Settings.Instance.Codec = SelectDefaultCodec(Settings.Instance.Encoder, AppState.Instance.Codecs);
                if (codec != null)
                {
                    Settings.Instance.UnavailableCodec ??= codec;
                    Log.Information($"Codec '{codec.FriendlyName}' is no longer available, switched to '{Settings.Instance.Codec?.FriendlyName}'");
                    _ = Task.Run(() => MessageService.ShowModal(
                        "Codec changed",
                        $"The codec {codec.FriendlyName} is no longer available on this system, likely because the GPU was changed or disabled. Segra will use {Settings.Instance.Codec?.FriendlyName} until it is available again.",
                        "warning"));
                    SettingsService.SaveSettings();
                    _ = MessageService.SendSettingsToFrontend("Codec fallback");
                }
            }
        }

        public static Codec? SelectDefaultCodec(string encoderType, List<Codec> availableCodecs)
        {
            if (availableCodecs == null || availableCodecs.Count == 0)
            {
                return null;
            }

            Codec? selectedCodec = null;

            if (encoderType == "cpu")
            {
                // Prefer obs_x264 if available
                selectedCodec = availableCodecs.FirstOrDefault(
                    c => c.InternalEncoderId.Equals(
                        "obs_x264",
                        StringComparison.OrdinalIgnoreCase
                    )
                );

                // If not found, fallback to first software (CPU) encoder
                if (selectedCodec == null)
                {
                    selectedCodec = availableCodecs.FirstOrDefault(
                        c => !c.IsHardwareEncoder
                    );
                }
            }
            else if (encoderType == "gpu")
            {
                // Prefer NVIDIA NVENC H.264
                selectedCodec = availableCodecs.FirstOrDefault(
                    c => c.InternalEncoderId.Equals(
                        "obs_nvenc_h264_tex",
                        StringComparison.OrdinalIgnoreCase
                    )
                );

                // If not found, try AMD AMF H.264
                if (selectedCodec == null)
                {
                    selectedCodec = availableCodecs.FirstOrDefault(
                        c => c.InternalEncoderId.Equals(
                            "h264_texture_amf",
                            StringComparison.OrdinalIgnoreCase
                        )
                    );
                }

                // If not found, try VAAPI H.264 (Linux hardware)
                if (selectedCodec == null)
                {
                    selectedCodec = availableCodecs.FirstOrDefault(
                        c => c.InternalEncoderId.Equals(
                            "ffmpeg_vaapi_tex",
                            StringComparison.OrdinalIgnoreCase
                        )
                    );
                }

                // If still not found, fallback to first hardware encoder
                if (selectedCodec == null)
                {
                    selectedCodec = availableCodecs.FirstOrDefault(
                        c => c.IsHardwareEncoder
                    );
                }
            }

            // Ultimate fallback: First available encoder if no match or no selection
            if (selectedCodec == null)
            {
                selectedCodec = availableCodecs.FirstOrDefault();
            }

            return selectedCodec;
        }

    }
}
