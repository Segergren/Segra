using Serilog;
using System.Text.Json;
using Segra.Backend.App;
using Segra.Backend.Media;
using Segra.Backend.Shared;
using Segra.Backend.Recorder;
using Segra.Backend.Core.Models;
using Segra.Backend.Platform;
using Segra.Backend.Windows.Input;
using Segra.Backend.Windows.Storage;
using System.Text.Json.Serialization;
using System.Reflection;

namespace Segra.Backend.Core
{
    internal static class SettingsService
    {
        public static readonly string SettingsFilePath = PathUtils.Normalize(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Segra", "settings.json"));
        private static readonly string BackupFilePath = SettingsFilePath + ".bak";
        private static readonly object _saveLock = new();
        private static string? _lastSavedJson;

        public static void SaveSettings(bool force = false, bool suppressLog = false)
        {
            if (!force && !Program.hasLoadedInitialSettings)
            {
                Log.Error("Program has not loaded initial settings. Can't save!");
                return;
            }

            try
            {
                var directory = Path.GetDirectoryName(SettingsFilePath);
                if (directory != null && !Directory.Exists(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                var json = JsonSerializer.Serialize(Settings.Instance, new JsonSerializerOptions
                {
                    WriteIndented = true,
                    TypeInfoResolver = SettingsJsonContext.Resolver
                });

                bool unchanged;
                lock (_saveLock)
                {
                    unchanged = json == _lastSavedJson;
                    if (!unchanged)
                    {
                        string tempPath = SettingsFilePath + ".tmp";
                        using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                        using (var writer = new StreamWriter(stream))
                        {
                            writer.Write(json);
                            writer.Flush();
                            stream.Flush(true);
                        }

                        bool replaced = false;
                        if (File.Exists(SettingsFilePath))
                        {
                            try
                            {
                                File.Replace(tempPath, SettingsFilePath, BackupFilePath);
                                replaced = true;
                            }
                            catch (Exception ex)
                            {
                                Log.Warning($"Could not keep a settings backup: {ex.Message}");
                            }
                        }
                        if (!replaced)
                            File.Move(tempPath, SettingsFilePath, true);
                        _lastSavedJson = json;
                    }
                }

                if (!unchanged && !suppressLog)
                {
                    Log.Information($"Settings saved to {SettingsFilePath}");
                }
            }
            catch (Exception ex)
            {
                Log.Error($"Failed to save settings: {ex.Message}");
            }

            // Every settings change is saved through here, so the always-on buffer picks up new values
            OBSService.SyncAlwaysOnBuffer();
        }

        // Matches the JSON key by [JsonPropertyName] so renaming a C# property can't orphan a saved setting
        private static PropertyInfo? FindSettingsProperty(string jsonName)
        {
            var properties = typeof(Settings).GetProperties(BindingFlags.Public | BindingFlags.Instance);
            return properties.FirstOrDefault(p => p.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name == jsonName)
                ?? properties.FirstOrDefault(p => p.Name == char.ToUpperInvariant(jsonName[0]) + jsonName.Substring(1));
        }

        public static bool LoadSettings()
        {
            if (File.Exists(SettingsFilePath))
            {
                if (TryLoadSettingsFile(SettingsFilePath))
                    return true;

                try
                {
                    File.Move(SettingsFilePath, SettingsFilePath + ".corrupt", true);
                }
                catch (Exception ex)
                {
                    Log.Warning($"Could not move the unreadable settings file aside: {ex.Message}");
                }
            }

            if (!File.Exists(BackupFilePath))
            {
                Log.Information($"Settings file not found at {SettingsFilePath}. Using default settings.");
                return false;
            }

            if (!TryLoadSettingsFile(BackupFilePath))
                return false;

            Log.Warning($"Settings restored from {BackupFilePath}");
            _lastSavedJson = null;
            return true;
        }

        // A lock (antivirus, a profile still syncing) must not get a good file set aside as corrupt
        private static string ReadAllTextWithRetry(string path)
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    return File.ReadAllText(path);
                }
                catch (IOException) when (attempt < 5)
                {
                    Thread.Sleep(200);
                }
            }
        }

        private static bool TryLoadSettingsFile(string path)
        {
            try
            {
                var json = ReadAllTextWithRetry(path);
                _lastSavedJson = json;

                var options = new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true,
                    Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
                    ReadCommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true,
                    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
                    TypeInfoResolver = SettingsJsonContext.Resolver
                };

                Settings.Instance.BeginBulkUpdate();

                using (JsonDocument document = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }))
                {
                    JsonElement root = document.RootElement;

                    foreach (JsonProperty property in root.EnumerateObject())
                    {
                        try
                        {
                            if (property.Value.ValueKind == JsonValueKind.Array)
                            {
                                var targetProperty = FindSettingsProperty(property.Name);

                                if (targetProperty != null && targetProperty.CanWrite)
                                {
                                    try
                                    {
                                        Type collectionType = targetProperty.PropertyType;

                                        Type elementType = collectionType.IsGenericType ?
                                            collectionType.GetGenericArguments()[0] : typeof(object);

                                        var listType = typeof(List<>).MakeGenericType(elementType);
                                        var validItems = Activator.CreateInstance(listType);

                                        var addMethod = listType.GetMethod("Add");

                                        foreach (JsonElement itemElement in property.Value.EnumerateArray())
                                        {
                                            try
                                            {
                                                var item = JsonSerializer.Deserialize(itemElement.GetRawText(), elementType, options);
                                                if (item != null)
                                                {
                                                    addMethod?.Invoke(validItems, new[] { item });
                                                }
                                            }
                                            catch (Exception itemEx)
                                            {
                                                Log.Warning($"Failed to deserialize an item in {property.Name}: {itemEx.Message}");
                                            }
                                        }

                                        targetProperty.SetValue(Settings.Instance, validItems);
                                    }
                                    catch (Exception collEx)
                                    {
                                        Log.Warning($"Failed to process collection property {property.Name}: {collEx.Message}");
                                    }
                                }
                            }
                            else
                            {
                                var targetProperty = FindSettingsProperty(property.Name);

                                if (targetProperty != null && targetProperty.CanWrite)
                                {
                                    try
                                    {
                                        var value = JsonSerializer.Deserialize(property.Value.GetRawText(), targetProperty.PropertyType, options);
                                        if (value != null)
                                        {
                                            targetProperty.SetValue(Settings.Instance, value);
                                        }
                                    }
                                    catch (Exception valEx)
                                    {
                                        Log.Warning($"Failed to deserialize property {property.Name}: {valEx.Message}");
                                    }
                                }
                            }
                        }
                        catch (Exception propEx)
                        {
                            Log.Warning($"Error processing property {property.Name}: {propEx.Message}");
                        }
                    }

                    // Settings written by a version without Discord Rich Presence: ask once after the update
                    if (!root.TryGetProperty("discordRichPresence", out _))
                        Settings.Instance.DiscordRichPresencePromptPending = true;
                }

                Settings.Instance.RunOnStartup = PlatformServices.Startup.GetStartupStatus();

                Log.Information("Settings loaded from {0}", path);

                // Program.Main saves once the app state is initialized
                Settings.Instance._isBulkUpdating = false;
                return true;
            }
            catch (Exception ex)
            {
                Log.Error($"Failed to load settings from {path}: {ex.Message}");
                Settings.Instance._isBulkUpdating = false;
                return false;
            }
        }

        public static async Task HandleUpdateSettings(JsonElement settingsElement)
        {
            try
            {
                var options = new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true,
                    Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
                };

                // Deserialize the settings from the parameters
                var updatedSettings = JsonSerializer.Deserialize<Settings>(settingsElement.GetRawText(), options);

                if (updatedSettings != null)
                {
                    await UpdateSettingsInstance(updatedSettings);
                }
            }
            catch (Exception ex)
            {
                Log.Error($"Failed to update settings: {ex.Message}");
            }
        }

        private static async Task UpdateSettingsInstance(Settings updatedSettings)
        {
            var settings = Settings.Instance;
            bool hasChanges = false;

            // Begin bulk update to suppress multiple state updates
            settings.BeginBulkUpdate();

            if (settings.ClipClearSegmentsAfterCreatingClip != updatedSettings.ClipClearSegmentsAfterCreatingClip)
            {
                Log.Information($"ClipClearSegmentsAfterCreatingClip changed from '{settings.ClipClearSegmentsAfterCreatingClip}' to '{updatedSettings.ClipClearSegmentsAfterCreatingClip}'");
                settings.ClipClearSegmentsAfterCreatingClip = updatedSettings.ClipClearSegmentsAfterCreatingClip;
                hasChanges = true;
            }

            bool hasAutoSelectedClipCodec = false;
            if (settings.ClipEncoder != updatedSettings.ClipEncoder)
            {
                Log.Information($"ClipEncoder changed from '{settings.ClipEncoder}' to '{updatedSettings.ClipEncoder}'");
                settings.ClipEncoder = updatedSettings.ClipEncoder;

                Log.Information($"Automatically changing ClipCodec to 'h264' due to ClipEncoder change");
                settings.ClipCodec = "h264";
                hasAutoSelectedClipCodec = true;

                hasChanges = true;
            }

            if (!settings.CopyCompressSizesMb.SequenceEqual(updatedSettings.CopyCompressSizesMb))
            {
                Log.Information($"CopyCompressSizesMb changed from '[{string.Join(", ", settings.CopyCompressSizesMb)}]' to '[{string.Join(", ", updatedSettings.CopyCompressSizesMb)}]'");
                settings.CopyCompressSizesMb = updatedSettings.CopyCompressSizesMb;
                hasChanges = true;
            }

            if (settings.ClipShowInBrowserAfterUpload != updatedSettings.ClipShowInBrowserAfterUpload)
            {
                Log.Information($"ClipShowInBrowserAfterUpload changed from '{settings.ClipShowInBrowserAfterUpload}' to '{updatedSettings.ClipShowInBrowserAfterUpload}'");
                settings.ClipShowInBrowserAfterUpload = updatedSettings.ClipShowInBrowserAfterUpload;
                hasChanges = true;
            }

            if (settings.ClipQualityCpu != updatedSettings.ClipQualityCpu)
            {
                Log.Information($"ClipQualityCpu changed from '{settings.ClipQualityCpu}' to '{updatedSettings.ClipQualityCpu}'");
                settings.ClipQualityCpu = updatedSettings.ClipQualityCpu;
                hasChanges = true;
            }

            if (settings.ClipQualityGpu != updatedSettings.ClipQualityGpu)
            {
                Log.Information($"ClipQualityGpu changed from '{settings.ClipQualityGpu}' to '{updatedSettings.ClipQualityGpu}'");
                settings.ClipQualityGpu = updatedSettings.ClipQualityGpu;
                hasChanges = true;
            }

            if (settings.ClipCodec != updatedSettings.ClipCodec && !hasAutoSelectedClipCodec)
            {
                Log.Information($"ClipCodec changed from '{settings.ClipCodec}' to '{updatedSettings.ClipCodec}'");
                settings.ClipCodec = updatedSettings.ClipCodec;
                hasChanges = true;
            }

            if (settings.ClipFps != updatedSettings.ClipFps)
            {
                Log.Information($"ClipFps changed from '{settings.ClipFps}' to '{updatedSettings.ClipFps}'");
                settings.ClipFps = updatedSettings.ClipFps;
                hasChanges = true;
            }

            if (settings.ClipAudioQuality != updatedSettings.ClipAudioQuality)
            {
                Log.Information($"ClipAudioQuality changed from '{settings.ClipAudioQuality}' to '{updatedSettings.ClipAudioQuality}'");
                settings.ClipAudioQuality = updatedSettings.ClipAudioQuality;
                hasChanges = true;
            }

            if (settings.ClipPreset != updatedSettings.ClipPreset)
            {
                Log.Information($"ClipPreset changed from '{settings.ClipPreset}' to '{updatedSettings.ClipPreset}'");
                settings.ClipPreset = updatedSettings.ClipPreset;
                hasChanges = true;
            }

            if (settings.ClipKeepSeparateAudioTracks != updatedSettings.ClipKeepSeparateAudioTracks)
            {
                Log.Information($"ClipKeepSeparateAudioTracks changed from '{settings.ClipKeepSeparateAudioTracks}' to '{updatedSettings.ClipKeepSeparateAudioTracks}'");
                settings.ClipKeepSeparateAudioTracks = updatedSettings.ClipKeepSeparateAudioTracks;
                hasChanges = true;
            }

            if (settings.ClipStreamCopy != updatedSettings.ClipStreamCopy)
            {
                Log.Information($"ClipStreamCopy changed from '{settings.ClipStreamCopy}' to '{updatedSettings.ClipStreamCopy}'");
                settings.ClipStreamCopy = updatedSettings.ClipStreamCopy;
                hasChanges = true;
            }

            if (settings.SoundEffectsVolume != updatedSettings.SoundEffectsVolume)
            {
                Log.Information($"SoundEffectsVolume changed from '{settings.SoundEffectsVolume}' to '{updatedSettings.SoundEffectsVolume}'");
                settings.SoundEffectsVolume = updatedSettings.SoundEffectsVolume;
                // Play the sound with the new volume to provide immediate feedback
                _ = Task.Run(() => OBSService.PlaySound("start"));
                hasChanges = true;
            }

            if (settings.ShowNewBadgeOnVideos != updatedSettings.ShowNewBadgeOnVideos)
            {
                Log.Information($"ShowNewBadgeOnVideos changed from '{settings.ShowNewBadgeOnVideos}' to '{updatedSettings.ShowNewBadgeOnVideos}'");
                settings.ShowNewBadgeOnVideos = updatedSettings.ShowNewBadgeOnVideos;
                hasChanges = true;
            }

            if (settings.ShowGameBackground != updatedSettings.ShowGameBackground)
            {
                Log.Information($"ShowGameBackground changed from '{settings.ShowGameBackground}' to '{updatedSettings.ShowGameBackground}'");
                settings.ShowGameBackground = updatedSettings.ShowGameBackground;
                hasChanges = true;
            }

            if (settings.ShowAudioWaveformInTimeline != updatedSettings.ShowAudioWaveformInTimeline)
            {
                Log.Information($"ShowAudioWaveformInTimeline changed from '{settings.ShowAudioWaveformInTimeline}' to '{updatedSettings.ShowAudioWaveformInTimeline}'");
                settings.ShowAudioWaveformInTimeline = updatedSettings.ShowAudioWaveformInTimeline;
                hasChanges = true;
            }

            if (settings.ShowBookmarksInFullscreen != updatedSettings.ShowBookmarksInFullscreen)
            {
                Log.Information($"ShowBookmarksInFullscreen changed from '{settings.ShowBookmarksInFullscreen}' to '{updatedSettings.ShowBookmarksInFullscreen}'");
                settings.ShowBookmarksInFullscreen = updatedSettings.ShowBookmarksInFullscreen;
                hasChanges = true;
            }

            if (settings.ShowVideoNavigation != updatedSettings.ShowVideoNavigation)
            {
                Log.Information($"ShowVideoNavigation changed from '{settings.ShowVideoNavigation}' to '{updatedSettings.ShowVideoNavigation}'");
                settings.ShowVideoNavigation = updatedSettings.ShowVideoNavigation;
                hasChanges = true;
            }

            if (settings.ShowClipToolsOnClips != updatedSettings.ShowClipToolsOnClips)
            {
                Log.Information($"ShowClipToolsOnClips changed from '{settings.ShowClipToolsOnClips}' to '{updatedSettings.ShowClipToolsOnClips}'");
                settings.ShowClipToolsOnClips = updatedSettings.ShowClipToolsOnClips;
                hasChanges = true;
            }

            if (settings.ShowLiveSessionCard != updatedSettings.ShowLiveSessionCard)
            {
                Log.Information($"ShowLiveSessionCard changed from '{settings.ShowLiveSessionCard}' to '{updatedSettings.ShowLiveSessionCard}'");
                settings.ShowLiveSessionCard = updatedSettings.ShowLiveSessionCard;
                hasChanges = true;
            }

            if (settings.DiscordRichPresence != updatedSettings.DiscordRichPresence)
            {
                Log.Information($"DiscordRichPresence changed from '{settings.DiscordRichPresence}' to '{updatedSettings.DiscordRichPresence}'");
                settings.DiscordRichPresence = updatedSettings.DiscordRichPresence;
                DiscordPresenceService.Refresh();
                hasChanges = true;
            }

            if (settings.EnableSeparateAudioTracks != updatedSettings.EnableSeparateAudioTracks)
            {
                Log.Information($"EnableSeparateAudioTracks changed from '{settings.EnableSeparateAudioTracks}' to '{updatedSettings.EnableSeparateAudioTracks}'");
                settings.EnableSeparateAudioTracks = updatedSettings.EnableSeparateAudioTracks;
                hasChanges = true;
            }

            if (settings.AudioOutputMode != updatedSettings.AudioOutputMode)
            {
                Log.Information($"AudioOutputMode changed from '{settings.AudioOutputMode}' to '{updatedSettings.AudioOutputMode}'");
                settings.AudioOutputMode = updatedSettings.AudioOutputMode;
                hasChanges = true;
            }

            if (!settings.ApplicationAudioCaptures.SequenceEqual(updatedSettings.ApplicationAudioCaptures))
            {
                Log.Information($"ApplicationAudioCaptures changed from '[{string.Join(", ", settings.ApplicationAudioCaptures.Select(a => a.Exe))}]' to '[{string.Join(", ", updatedSettings.ApplicationAudioCaptures.Select(a => a.Exe))}]'");
                settings.ApplicationAudioCaptures = updatedSettings.ApplicationAudioCaptures;
                hasChanges = true;
            }

            if (settings.WebcamEnabled != updatedSettings.WebcamEnabled)
            {
                Log.Information($"WebcamEnabled changed from '{settings.WebcamEnabled}' to '{updatedSettings.WebcamEnabled}'");
                settings.WebcamEnabled = updatedSettings.WebcamEnabled;
                hasChanges = true;
            }

            if (settings.WebcamDeviceId != updatedSettings.WebcamDeviceId)
            {
                Log.Information($"WebcamDeviceId changed from '{settings.WebcamDeviceId}' to '{updatedSettings.WebcamDeviceId}'");
                settings.WebcamDeviceId = updatedSettings.WebcamDeviceId;
                hasChanges = true;
            }

            if (settings.WebcamX != updatedSettings.WebcamX || settings.WebcamY != updatedSettings.WebcamY)
            {
                Log.Information($"Webcam position changed from '{settings.WebcamX}, {settings.WebcamY}' to '{updatedSettings.WebcamX}, {updatedSettings.WebcamY}'");
                settings.WebcamX = updatedSettings.WebcamX;
                settings.WebcamY = updatedSettings.WebcamY;
                hasChanges = true;
            }

            if (settings.WebcamSize != updatedSettings.WebcamSize)
            {
                Log.Information($"WebcamSize changed from '{settings.WebcamSize}' to '{updatedSettings.WebcamSize}'");
                settings.WebcamSize = updatedSettings.WebcamSize;
                hasChanges = true;
            }

            if (settings.VideoQualityPreset != updatedSettings.VideoQualityPreset)
            {
                Log.Information($"VideoQualityPreset changed from '{settings.VideoQualityPreset}' to '{updatedSettings.VideoQualityPreset}'");
                settings.VideoQualityPreset = updatedSettings.VideoQualityPreset;
                hasChanges = true;
            }

            if (settings.ClipQualityPreset != updatedSettings.ClipQualityPreset)
            {
                Log.Information($"ClipQualityPreset changed from '{settings.ClipQualityPreset}' to '{updatedSettings.ClipQualityPreset}'");
                settings.ClipQualityPreset = updatedSettings.ClipQualityPreset;
                hasChanges = true;
            }

            if (settings.ConfirmBeforeDeleting != updatedSettings.ConfirmBeforeDeleting)
            {
                Log.Information($"ConfirmBeforeDeleting changed from '{settings.ConfirmBeforeDeleting}' to '{updatedSettings.ConfirmBeforeDeleting}'");
                settings.ConfirmBeforeDeleting = updatedSettings.ConfirmBeforeDeleting;
                hasChanges = true;
            }

            if (settings.RemoveOriginalAfterCompression != updatedSettings.RemoveOriginalAfterCompression)
            {
                Log.Information($"RemoveOriginalAfterCompression changed from '{settings.RemoveOriginalAfterCompression}' to '{updatedSettings.RemoveOriginalAfterCompression}'");
                settings.RemoveOriginalAfterCompression = updatedSettings.RemoveOriginalAfterCompression;
                hasChanges = true;
            }

            if (settings.DiscardSessionsWithoutBookmarks != updatedSettings.DiscardSessionsWithoutBookmarks)
            {
                Log.Information($"DiscardSessionsWithoutBookmarks changed from '{settings.DiscardSessionsWithoutBookmarks}' to '{updatedSettings.DiscardSessionsWithoutBookmarks}'");
                settings.DiscardSessionsWithoutBookmarks = updatedSettings.DiscardSessionsWithoutBookmarks;
                hasChanges = true;
            }

            if (settings.SplitSessionsIntoMatches != updatedSettings.SplitSessionsIntoMatches)
            {
                Log.Information($"SplitSessionsIntoMatches changed from '{settings.SplitSessionsIntoMatches}' to '{updatedSettings.SplitSessionsIntoMatches}'");
                settings.SplitSessionsIntoMatches = updatedSettings.SplitSessionsIntoMatches;
                hasChanges = true;
            }

            if (updatedSettings.GameIntegrations != null)
            {
                var current = settings.GameIntegrations;
                var updated = updatedSettings.GameIntegrations;

                if (current.CounterStrike2.Enabled != updated.CounterStrike2.Enabled)
                {
                    Log.Information($"GameIntegrations.CounterStrike2.Enabled changed from '{current.CounterStrike2.Enabled}' to '{updated.CounterStrike2.Enabled}'");
                    current.CounterStrike2.Enabled = updated.CounterStrike2.Enabled;
                    hasChanges = true;
                }
                if (current.LeagueOfLegends.Enabled != updated.LeagueOfLegends.Enabled)
                {
                    Log.Information($"GameIntegrations.LeagueOfLegends.Enabled changed from '{current.LeagueOfLegends.Enabled}' to '{updated.LeagueOfLegends.Enabled}'");
                    current.LeagueOfLegends.Enabled = updated.LeagueOfLegends.Enabled;
                    hasChanges = true;
                }
                if (current.Pubg.Enabled != updated.Pubg.Enabled)
                {
                    Log.Information($"GameIntegrations.Pubg.Enabled changed from '{current.Pubg.Enabled}' to '{updated.Pubg.Enabled}'");
                    current.Pubg.Enabled = updated.Pubg.Enabled;
                    hasChanges = true;
                }
                if (current.RocketLeague.Enabled != updated.RocketLeague.Enabled)
                {
                    Log.Information($"GameIntegrations.RocketLeague.Enabled changed from '{current.RocketLeague.Enabled}' to '{updated.RocketLeague.Enabled}'");
                    current.RocketLeague.Enabled = updated.RocketLeague.Enabled;
                    hasChanges = true;
                }
                if (current.Gta.Enabled != updated.Gta.Enabled)
                {
                    Log.Information($"GameIntegrations.Gta.Enabled changed from '{current.Gta.Enabled}' to '{updated.Gta.Enabled}'");
                    current.Gta.Enabled = updated.Gta.Enabled;
                    hasChanges = true;
                }
                if (current.Dota2.Enabled != updated.Dota2.Enabled)
                {
                    Log.Information($"GameIntegrations.Dota2.Enabled changed from '{current.Dota2.Enabled}' to '{updated.Dota2.Enabled}'");
                    current.Dota2.Enabled = updated.Dota2.Enabled;
                    hasChanges = true;
                }
                if (current.Rust.Enabled != updated.Rust.Enabled)
                {
                    Log.Information($"GameIntegrations.Rust.Enabled changed from '{current.Rust.Enabled}' to '{updated.Rust.Enabled}'");
                    current.Rust.Enabled = updated.Rust.Enabled;
                    hasChanges = true;
                }
                if (current.Minecraft.Enabled != updated.Minecraft.Enabled)
                {
                    Log.Information($"GameIntegrations.Minecraft.Enabled changed from '{current.Minecraft.Enabled}' to '{updated.Minecraft.Enabled}'");
                    current.Minecraft.Enabled = updated.Minecraft.Enabled;
                    hasChanges = true;
                }
                if (current.RunescapeDragonwilds.Enabled != updated.RunescapeDragonwilds.Enabled)
                {
                    Log.Information($"GameIntegrations.RunescapeDragonwilds.Enabled changed from '{current.RunescapeDragonwilds.Enabled}' to '{updated.RunescapeDragonwilds.Enabled}'");
                    current.RunescapeDragonwilds.Enabled = updated.RunescapeDragonwilds.Enabled;
                    hasChanges = true;
                }
                if (current.WarThunder.Enabled != updated.WarThunder.Enabled)
                {
                    Log.Information($"GameIntegrations.WarThunder.Enabled changed from '{current.WarThunder.Enabled}' to '{updated.WarThunder.Enabled}'");
                    current.WarThunder.Enabled = updated.WarThunder.Enabled;
                    hasChanges = true;
                }
                if (current.RainbowSixSiege.Enabled != updated.RainbowSixSiege.Enabled)
                {
                    Log.Information($"GameIntegrations.RainbowSixSiege.Enabled changed from '{current.RainbowSixSiege.Enabled}' to '{updated.RainbowSixSiege.Enabled}'");
                    current.RainbowSixSiege.Enabled = updated.RainbowSixSiege.Enabled;
                    hasChanges = true;
                }
                if (current.Wardogs.Enabled != updated.Wardogs.Enabled)
                {
                    Log.Information($"GameIntegrations.Wardogs.Enabled changed from '{current.Wardogs.Enabled}' to '{updated.Wardogs.Enabled}'");
                    current.Wardogs.Enabled = updated.Wardogs.Enabled;
                    hasChanges = true;
                }
                if (current.Deadlock.Enabled != updated.Deadlock.Enabled)
                {
                    Log.Information($"GameIntegrations.Deadlock.Enabled changed from '{current.Deadlock.Enabled}' to '{updated.Deadlock.Enabled}'");
                    current.Deadlock.Enabled = updated.Deadlock.Enabled;
                    hasChanges = true;
                }
                if (current.Battlefield6.Enabled != updated.Battlefield6.Enabled)
                {
                    Log.Information($"GameIntegrations.Battlefield6.Enabled changed from '{current.Battlefield6.Enabled}' to '{updated.Battlefield6.Enabled}'");
                    current.Battlefield6.Enabled = updated.Battlefield6.Enabled;
                    hasChanges = true;
                }
                if (current.Valorant.Enabled != updated.Valorant.Enabled)
                {
                    Log.Information($"GameIntegrations.Valorant.Enabled changed from '{current.Valorant.Enabled}' to '{updated.Valorant.Enabled}'");
                    current.Valorant.Enabled = updated.Valorant.Enabled;
                    hasChanges = true;
                }
                if (current.Overwatch.Enabled != updated.Overwatch.Enabled)
                {
                    Log.Information($"GameIntegrations.Overwatch.Enabled changed from '{current.Overwatch.Enabled}' to '{updated.Overwatch.Enabled}'");
                    current.Overwatch.Enabled = updated.Overwatch.Enabled;
                    hasChanges = true;
                }
                if (current.Fortnite.Enabled != updated.Fortnite.Enabled)
                {
                    Log.Information($"GameIntegrations.Fortnite.Enabled changed from '{current.Fortnite.Enabled}' to '{updated.Fortnite.Enabled}'");
                    current.Fortnite.Enabled = updated.Fortnite.Enabled;
                    hasChanges = true;
                }
                if (current.TheFinals.Enabled != updated.TheFinals.Enabled)
                {
                    Log.Information($"GameIntegrations.TheFinals.Enabled changed from '{current.TheFinals.Enabled}' to '{updated.TheFinals.Enabled}'");
                    current.TheFinals.Enabled = updated.TheFinals.Enabled;
                    hasChanges = true;
                }
                if (current.ModernWarfare4.Enabled != updated.ModernWarfare4.Enabled)
                {
                    Log.Information($"GameIntegrations.ModernWarfare4.Enabled changed from '{current.ModernWarfare4.Enabled}' to '{updated.ModernWarfare4.Enabled}'");
                    current.ModernWarfare4.Enabled = updated.ModernWarfare4.Enabled;
                    hasChanges = true;
                }
            }

            if (updatedSettings.Games != null)
            {
                // The per-game list carries nested overrides; compare by serialized JSON to detect any change.
                string currentGamesJson = JsonSerializer.Serialize(settings.Games);
                string updatedGamesJson = JsonSerializer.Serialize(updatedSettings.Games);
                if (currentGamesJson != updatedGamesJson)
                {
                    Log.Information($"Games changed from {settings.Games.Count} entries to {updatedSettings.Games.Count} entries");
                    settings.Games = updatedSettings.Games;
                    hasChanges = true;
                }
            }

            if (settings.AutoRecordGames != updatedSettings.AutoRecordGames)
            {
                Log.Information($"AutoRecordGames changed from '{settings.AutoRecordGames}' to '{updatedSettings.AutoRecordGames}'");
                settings.AutoRecordGames = updatedSettings.AutoRecordGames;
                hasChanges = true;
            }

            bool rejectedFolder = false;
            if (settings.ContentFolder != updatedSettings.ContentFolder)
            {
                Log.Information($"ContentFolder changed from '{settings.ContentFolder}' to '{updatedSettings.ContentFolder}'");

                if (!IsAbsolutePath(updatedSettings.ContentFolder) || !TryCreateDirectory(updatedSettings.ContentFolder))
                {
                    Log.Warning($"Ignoring content folder '{updatedSettings.ContentFolder}': not an absolute path or can't be created");
                    rejectedFolder = true;
                }
                // Check if the new folder would exceed storage limit
                else if (await StorageWarningService.CheckContentFolderChange(updatedSettings.ContentFolder))
                {
                    settings.ContentFolder = updatedSettings.ContentFolder;
                    hasChanges = true;
                }
                // If not proceeding, a warning modal was sent to the frontend
            }

            string? previousCacheFolder = null;
            if (settings.CacheFolder != updatedSettings.CacheFolder)
            {
                Log.Information($"CacheFolder changed from '{settings.CacheFolder}' to '{updatedSettings.CacheFolder}'");

                if (!IsAbsolutePath(updatedSettings.CacheFolder) || !TryCreateDirectory(updatedSettings.CacheFolder))
                {
                    Log.Warning($"Ignoring cache folder '{updatedSettings.CacheFolder}': not an absolute path or can't be created");
                    rejectedFolder = true;
                }
                else
                {
                    previousCacheFolder = settings.CacheFolder;
                    settings.CacheFolder = updatedSettings.CacheFolder;
                    hasChanges = true;
                }
            }

            if (settings.RecordingMode != updatedSettings.RecordingMode)
            {
                Log.Information($"RecordingMode changed from '{settings.RecordingMode}' to '{updatedSettings.RecordingMode}'");
                settings.RecordingMode = updatedSettings.RecordingMode;
                hasChanges = true;
            }

            if (settings.ReplayBufferDuration != updatedSettings.ReplayBufferDuration)
            {
                Log.Information($"ReplayBufferDuration changed from '{settings.ReplayBufferDuration}' to '{updatedSettings.ReplayBufferDuration}'");
                settings.ReplayBufferDuration = updatedSettings.ReplayBufferDuration;
                hasChanges = true;
            }

            if (settings.ReplayBufferMaxSize != updatedSettings.ReplayBufferMaxSize)
            {
                Log.Information($"ReplayBufferMaxSize changed from '{settings.ReplayBufferMaxSize}' to '{updatedSettings.ReplayBufferMaxSize}'");
                settings.ReplayBufferMaxSize = updatedSettings.ReplayBufferMaxSize;
                hasChanges = true;
            }

            if (settings.AlwaysOnReplayBuffer != updatedSettings.AlwaysOnReplayBuffer)
            {
                Log.Information($"AlwaysOnReplayBuffer changed from '{settings.AlwaysOnReplayBuffer}' to '{updatedSettings.AlwaysOnReplayBuffer}'");
                settings.AlwaysOnReplayBuffer = updatedSettings.AlwaysOnReplayBuffer;
                hasChanges = true;
            }

            if (settings.ClearReplayBufferAfterSave != updatedSettings.ClearReplayBufferAfterSave)
            {
                Log.Information($"ClearReplayBufferAfterSave changed from '{settings.ClearReplayBufferAfterSave}' to '{updatedSettings.ClearReplayBufferAfterSave}'");
                settings.ClearReplayBufferAfterSave = updatedSettings.ClearReplayBufferAfterSave;
                hasChanges = true;
            }

            if (settings.ReplayClipAfterSeconds != updatedSettings.ReplayClipAfterSeconds)
            {
                Log.Information($"ReplayClipAfterSeconds changed from '{settings.ReplayClipAfterSeconds}' to '{updatedSettings.ReplayClipAfterSeconds}'");
                settings.ReplayClipAfterSeconds = updatedSettings.ReplayClipAfterSeconds;
                hasChanges = true;
            }

            if (settings.Resolution != updatedSettings.Resolution)
            {
                Log.Information($"Resolution changed from '{settings.Resolution}' to '{updatedSettings.Resolution}'");
                settings.Resolution = updatedSettings.Resolution;
                hasChanges = true;
            }

            if (settings.FrameRate != updatedSettings.FrameRate)
            {
                Log.Information($"FrameRate changed from '{settings.FrameRate}' to '{updatedSettings.FrameRate}'");
                settings.FrameRate = updatedSettings.FrameRate;
                hasChanges = true;
            }

            if (settings.Stretch4By3 != updatedSettings.Stretch4By3)
            {
                Log.Information($"Stretch4By3 changed from '{settings.Stretch4By3}' to '{updatedSettings.Stretch4By3}'");
                settings.Stretch4By3 = updatedSettings.Stretch4By3;
                hasChanges = true;
            }

            if (settings.EnableHdr != updatedSettings.EnableHdr)
            {
                Log.Information($"EnableHdr changed from '{settings.EnableHdr}' to '{updatedSettings.EnableHdr}'");
                settings.EnableHdr = updatedSettings.EnableHdr;
                hasChanges = true;
            }

            if (settings.GpuPriority != updatedSettings.GpuPriority)
            {
                Log.Information($"GpuPriority changed from '{settings.GpuPriority}' to '{updatedSettings.GpuPriority}'");
                settings.GpuPriority = updatedSettings.GpuPriority;
                OBSService.ApplyGpuPrioritySetting();
                hasChanges = true;
            }

            if (settings.Bitrate != updatedSettings.Bitrate)
            {
                Log.Information($"Bitrate changed from '{settings.Bitrate} Mbps' to '{updatedSettings.Bitrate} Mbps'");
                settings.Bitrate = updatedSettings.Bitrate;
                hasChanges = true;
            }

            // Update MinBitrate (VBR only)
            if (settings.MinBitrate != updatedSettings.MinBitrate)
            {
                Log.Information($"MinBitrate changed from '{settings.MinBitrate} Mbps' to '{updatedSettings.MinBitrate} Mbps'");
                settings.MinBitrate = updatedSettings.MinBitrate;
                hasChanges = true;
            }

            // Update MaxBitrate (VBR only)
            if (settings.MaxBitrate != updatedSettings.MaxBitrate)
            {
                Log.Information($"MaxBitrate changed from '{settings.MaxBitrate} Mbps' to '{updatedSettings.MaxBitrate} Mbps'");
                settings.MaxBitrate = updatedSettings.MaxBitrate;
                hasChanges = true;
            }

            bool hasAutoSelectedCodec = false;
            bool hasAutoSelectedRateControl = false;
            if (settings.Encoder != updatedSettings.Encoder)
            {
                Log.Information($"Encoder changed from '{settings.Encoder}' to '{updatedSettings.Encoder}'");
                settings.Encoder = updatedSettings.Encoder;
                settings.UnavailableCodec = null;

                // When encoder changes, automatically select an appropriate codec
                var newCodec = OBSService.SelectDefaultCodec(settings.Encoder, AppState.Instance.Codecs);
                if (newCodec != null && (settings.Codec == null || !settings.Codec.Equals(newCodec)))
                {
                    Log.Information($"Automatically changing codec to '{newCodec.FriendlyName}' based on encoder change");
                    settings.Codec = newCodec;
                    hasAutoSelectedCodec = true;
                }

                // Ensure CRF is only used with CPU encoder; if user switches to GPU, switch to CQP
                if (settings.Encoder == "gpu" && settings.RateControl == "CRF")
                {
                    Log.Information($"Automatically changing RateControl from 'CRF' to 'CQP' because encoder is GPU");
                    settings.RateControl = "CQP";
                    hasAutoSelectedRateControl = true;
                }
                else if (settings.Encoder == "cpu" && settings.RateControl == "CQP")
                {
                    Log.Information($"Automatically changing RateControl from 'CQP' to 'CRF' because encoder is CPU");
                    settings.RateControl = "CRF";
                    hasAutoSelectedRateControl = true;
                }

                hasChanges = true;
            }

            if (settings.Codec != null && updatedSettings.Codec != null && !settings.Codec.Equals(updatedSettings.Codec) && !hasAutoSelectedCodec)
            {
                if (!OBSService.IsInitialized)
                {
                    Log.Warning($"Codec change before OBS initialization, skipping");
                }
                else if (!AppState.Instance.Codecs.Any(c => c.InternalEncoderId.Equals(updatedSettings.Codec.InternalEncoderId, StringComparison.OrdinalIgnoreCase)))
                {
                    Log.Warning($"Codec '{updatedSettings.Codec.FriendlyName}' is not available on this system, keeping '{settings.Codec.FriendlyName}'");
                    hasChanges = true;
                }
                else
                {
                    Log.Information($"Codec changed from '{settings.Codec.FriendlyName}' to '{updatedSettings.Codec.FriendlyName}'");
                    settings.Codec = updatedSettings.Codec;
                    settings.UnavailableCodec = null;
                    hasChanges = true;
                }
            }

            if (settings.StorageLimit != updatedSettings.StorageLimit)
            {
                Log.Information($"StorageLimit changed from '{settings.StorageLimit} GB' to '{updatedSettings.StorageLimit} GB'");
                settings.StorageLimit = updatedSettings.StorageLimit;
                hasChanges = true;
            }

            if (settings.UnlimitedStorage != updatedSettings.UnlimitedStorage)
            {
                Log.Information($"UnlimitedStorage changed from '{settings.UnlimitedStorage}' to '{updatedSettings.UnlimitedStorage}'");
                settings.UnlimitedStorage = updatedSettings.UnlimitedStorage;
                hasChanges = true;
            }

            if (settings.ExcludeClipsFromStorageLimit != updatedSettings.ExcludeClipsFromStorageLimit)
            {
                Log.Information($"ExcludeClipsFromStorageLimit changed from '{settings.ExcludeClipsFromStorageLimit}' to '{updatedSettings.ExcludeClipsFromStorageLimit}'");
                settings.ExcludeClipsFromStorageLimit = updatedSettings.ExcludeClipsFromStorageLimit;
                hasChanges = true;
            }

            bool autoDeleteChanged = false;
            if (settings.AutoDeleteOldContent != updatedSettings.AutoDeleteOldContent)
            {
                Log.Information($"AutoDeleteOldContent changed from '{settings.AutoDeleteOldContent}' to '{updatedSettings.AutoDeleteOldContent}'");
                settings.AutoDeleteOldContent = updatedSettings.AutoDeleteOldContent;
                autoDeleteChanged = true;
            }

            if (settings.AutoDeleteAfterDays != updatedSettings.AutoDeleteAfterDays)
            {
                Log.Information($"AutoDeleteAfterDays changed from '{settings.AutoDeleteAfterDays}' to '{updatedSettings.AutoDeleteAfterDays}'");
                settings.AutoDeleteAfterDays = Math.Max(1, updatedSettings.AutoDeleteAfterDays);
                autoDeleteChanged = true;
            }

            if (settings.AutoDeleteClipsAndHighlights != updatedSettings.AutoDeleteClipsAndHighlights)
            {
                Log.Information($"AutoDeleteClipsAndHighlights changed from '{settings.AutoDeleteClipsAndHighlights}' to '{updatedSettings.AutoDeleteClipsAndHighlights}'");
                settings.AutoDeleteClipsAndHighlights = updatedSettings.AutoDeleteClipsAndHighlights;
                autoDeleteChanged = true;
            }

            if (autoDeleteChanged)
            {
                hasChanges = true;
                _ = Task.Run(StorageService.DeleteExpiredContent);
            }

            if (settings.GameSubfolders != updatedSettings.GameSubfolders)
            {
                Log.Information($"GameSubfolders changed from '{settings.GameSubfolders}' to '{updatedSettings.GameSubfolders}'");
                settings.GameSubfolders = updatedSettings.GameSubfolders;
                hasChanges = true;
                _ = Task.Run(ContentService.ApplyGameSubfoldersAsync);
            }

            if (!settings.InputDevices.SequenceEqual(updatedSettings.InputDevices, new DeviceSettingEqualityComparer()))
            {
                static string Describe(DeviceSetting d) => $"{d.Name} (noiseSuppression={d.NoiseSuppression}, forceMono={d.ForceMono})";
                Log.Information($"InputDevice changed from '[{string.Join(", ", settings.InputDevices.Select(Describe))}]' to '[{string.Join(", ", updatedSettings.InputDevices.Select(Describe))}]'");
                settings.InputDevices = updatedSettings.InputDevices;
                hasChanges = true;
            }

            if (!settings.OutputDevices.SequenceEqual(updatedSettings.OutputDevices, new DeviceSettingEqualityComparer()))
            {
                Log.Information($"OutputDevice changed from '[{string.Join(", ", settings.OutputDevices.Select(d => $"{d.Name}"))}]' to '[{string.Join(", ", updatedSettings.OutputDevices.Select(d => $"{d.Name}"))}]'");
                settings.OutputDevices = updatedSettings.OutputDevices;
                hasChanges = true;
            }

            if (settings.RateControl != updatedSettings.RateControl && !hasAutoSelectedRateControl)
            {
                Log.Information($"RateControl changed from '{settings.RateControl}' to '{updatedSettings.RateControl}'");
                settings.RateControl = updatedSettings.RateControl;
                hasChanges = true;
            }

            if (settings.CrfValue != updatedSettings.CrfValue)
            {
                Log.Information($"CrfValue changed from '{settings.CrfValue}' to '{updatedSettings.CrfValue}'");
                settings.CrfValue = updatedSettings.CrfValue;
                hasChanges = true;
            }

            if (settings.CqLevel != updatedSettings.CqLevel)
            {
                Log.Information($"CqLevel changed from '{settings.CqLevel}' to '{updatedSettings.CqLevel}'");
                settings.CqLevel = updatedSettings.CqLevel;
                hasChanges = true;
            }

            if ((settings.SelectedDisplay == null && updatedSettings.SelectedDisplay != null) ||
                (settings.SelectedDisplay != null && updatedSettings.SelectedDisplay == null) ||
                (settings.SelectedDisplay != null && updatedSettings.SelectedDisplay != null && !settings.SelectedDisplay.Equals(updatedSettings.SelectedDisplay)))
            {
                Log.Information($"SelectedDisplay changed from '{settings.SelectedDisplay}' to '{updatedSettings.SelectedDisplay}'");
                settings.SelectedDisplay = updatedSettings.SelectedDisplay;

                // Update the live display capture in place; only meaningful while recording without a game hook.
                if (AppState.Instance.Recording != null && !AppState.Instance.Recording.IsUsingGameHook)
                {
                    OBSService.UpdateMonitorCapture();
                }
                hasChanges = true;
            }

            if (settings.EnableAi != updatedSettings.EnableAi)
            {
                Log.Information($"EnableAi changed from '{settings.EnableAi}' to '{updatedSettings.EnableAi}'");
                settings.EnableAi = updatedSettings.EnableAi;
                hasChanges = true;
            }

            if (settings.AutoGenerateHighlights != updatedSettings.AutoGenerateHighlights)
            {
                Log.Information($"AutoGenerateHighlights changed from '{settings.AutoGenerateHighlights}' to '{updatedSettings.AutoGenerateHighlights}'");
                settings.AutoGenerateHighlights = updatedSettings.AutoGenerateHighlights;
                hasChanges = true;
            }

            if (settings.HighlightPaddingBefore != updatedSettings.HighlightPaddingBefore)
            {
                Log.Information($"HighlightPaddingBefore changed from '{settings.HighlightPaddingBefore}' to '{updatedSettings.HighlightPaddingBefore}'");
                settings.HighlightPaddingBefore = updatedSettings.HighlightPaddingBefore;
                hasChanges = true;
            }

            if (settings.HighlightPaddingAfter != updatedSettings.HighlightPaddingAfter)
            {
                Log.Information($"HighlightPaddingAfter changed from '{settings.HighlightPaddingAfter}' to '{updatedSettings.HighlightPaddingAfter}'");
                settings.HighlightPaddingAfter = updatedSettings.HighlightPaddingAfter;
                hasChanges = true;
            }

            if (settings.ReceiveBetaUpdates != updatedSettings.ReceiveBetaUpdates)
            {
                Log.Information($"ReceiveBetaUpdates changed from '{settings.ReceiveBetaUpdates}' to '{updatedSettings.ReceiveBetaUpdates}'");
                settings.ReceiveBetaUpdates = updatedSettings.ReceiveBetaUpdates;
                hasChanges = true;
                _ = Task.Run(() => UpdateService.UpdateAppIfNecessary(forceCheck: true));
                _ = Task.Run(() => UpdateService.GetReleaseNotes(forceCheck: true));
            }

            if (settings.ShowReleaseNotes != updatedSettings.ShowReleaseNotes)
            {
                Log.Information($"ShowReleaseNotes changed from '{settings.ShowReleaseNotes}' to '{updatedSettings.ShowReleaseNotes}'");
                settings.ShowReleaseNotes = updatedSettings.ShowReleaseNotes;
                hasChanges = true;
            }

            if (settings.RunOnStartup != updatedSettings.RunOnStartup)
            {
                Log.Information($"RunOnStartup changed from '{settings.RunOnStartup}' to '{updatedSettings.RunOnStartup}'");
                settings.RunOnStartup = updatedSettings.RunOnStartup;
                hasChanges = true;
            }

            if (settings.StartupWindowMode != updatedSettings.StartupWindowMode)
            {
                Log.Information($"StartupWindowMode changed from '{settings.StartupWindowMode}' to '{updatedSettings.StartupWindowMode}'");
                settings.StartupWindowMode = updatedSettings.StartupWindowMode;
                hasChanges = true;
            }

            if (settings.CloseButtonAction != updatedSettings.CloseButtonAction)
            {
                Log.Information($"CloseButtonAction changed from '{settings.CloseButtonAction}' to '{updatedSettings.CloseButtonAction}'");
                settings.CloseButtonAction = updatedSettings.CloseButtonAction;
                hasChanges = true;
            }

            if (settings.AirplaneMode != updatedSettings.AirplaneMode)
            {
                Log.Information($"AirplaneMode changed from '{settings.AirplaneMode}' to '{updatedSettings.AirplaneMode}'");
                settings.AirplaneMode = updatedSettings.AirplaneMode;
                hasChanges = true;
            }

            if (settings.SelectedOBSVersion != updatedSettings.SelectedOBSVersion)
            {
                Log.Information($"SelectedOBSVersion changed from '{settings.SelectedOBSVersion ?? "Automatic"}' to '{updatedSettings.SelectedOBSVersion ?? "Automatic"}'");
                settings.SelectedOBSVersion = updatedSettings.SelectedOBSVersion;
                hasChanges = true;

                // If we're changing OBS version, check if we need to download it
                if (OBSService.IsInitialized)
                {
                    _ = Task.Run(() => OBSService.CheckIfExistsOrDownloadAsync(true));
                }
            }

            if (updatedSettings.MenuItems != null)
            {
                bool menuItemsChanged = settings.MenuItems.Count != updatedSettings.MenuItems.Count ||
                    settings.MenuItems.Zip(updatedSettings.MenuItems, (a, b) => a.Id == b.Id && a.Visible == b.Visible).Any(eq => !eq);

                if (menuItemsChanged)
                {
                    Log.Information("MenuItems changed");
                    settings.MenuItems = updatedSettings.MenuItems;
                    hasChanges = true;
                }
            }

            if (!string.IsNullOrEmpty(updatedSettings.DefaultMenuItem) && settings.DefaultMenuItem != updatedSettings.DefaultMenuItem)
            {
                Log.Information($"DefaultMenuItem changed from '{settings.DefaultMenuItem}' to '{updatedSettings.DefaultMenuItem}'");
                settings.DefaultMenuItem = updatedSettings.DefaultMenuItem;
                hasChanges = true;
            }

            if (updatedSettings.Hotkeys != null)
            {
                settings.Hotkeys = updatedSettings.Hotkeys;
                HotkeyCaptureService.RefreshHotkeysCache();
                hasChanges = true;
            }

            // Only save settings and send to frontend if changes were actually made
            if (hasChanges)
            {
                Log.Information("Settings updated, saving changes");
                settings.EndBulkUpdateAndSaveSettings();
            }
            else
            {
                // End bulk update without saving if no changes were made
                settings._isBulkUpdating = false;
                Log.Information("No settings changes detected");

                if (rejectedFolder)
                    await MessageService.SendSettingsToFrontend("Folder path rejected");
            }

            if (previousCacheFolder != null)
                await MigrateCacheFolder(previousCacheFolder, settings.CacheFolder);
        }

        private static bool IsAbsolutePath(string? path) =>
            !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path);

        private static bool TryCreateDirectory(string path)
        {
            try
            {
                Directory.CreateDirectory(path);
                return true;
            }
            catch (Exception ex)
            {
                Log.Warning($"Could not create folder '{path}': {ex.Message}");
                return false;
            }
        }

        private static int _invalidMetadataLogged;

        public static async Task LoadContentFromFolderIntoState(bool sendToFrontend = true, bool awaitMigrations = true)
        {
            // Migrations rename metadata files while they backfill ids. Loading alongside them
            // (e.g. from the WebSocket connect handler) could read files mid-rename; wait for the
            // backfill to finish first. Migration-internal reloads pass awaitMigrations: false,
            // since they run while the migration is still in progress.
            if (awaitMigrations && MigrationService.IsRunning)
                await MigrationService.WaitForMigrationsAsync();

            var contentTypes = Enum.GetValues(typeof(Content.ContentType)).Cast<Content.ContentType>().ToArray();
            var content = new List<Content>();
            int invalidMetadataCount = 0;

            try
            {
                foreach (var contentType in contentTypes)
                {
                    string metadataPath = FolderNames.GetMetadataFolderPath(contentType);

                    if (!Directory.Exists(metadataPath))
                    {
                        continue;
                    }

                    // Materialized because the id backfill below can write a renamed metadata file into this folder
                    var metadataFiles = Directory.EnumerateFiles(metadataPath, "*.json", SearchOption.TopDirectoryOnly)
                                                 .Where(file => IsMetadataFile(file))
                                                 .ToList();

                    foreach (var metadataFilePath in metadataFiles)
                    {
                        var serializedMetadataFilePath = PathUtils.Normalize(metadataFilePath);
                        try
                        {
                            var metadataContent = File.ReadAllText(serializedMetadataFilePath);
                            var metadata = JsonSerializer.Deserialize<Content>(metadataContent);

                            if (metadata == null || !File.Exists(metadata.FilePath))
                            {
                                invalidMetadataCount++;
                                continue;
                            }

                            // Safety net for metadata that reached disk without an id
                            if (ContentService.EnsureContentId(serializedMetadataFilePath, metadata))
                            {
                                Log.Information($"Assigned content id {metadata.Id} to {metadata.FilePath}");
                            }

                            // Update FileSizeKb if it is 0 (migration, remove this in the future)
                            if (metadata.FileSizeKb == 0)
                            {
                                Log.Information($"[MIGRATION] Adding FileSizeKb to {metadata.FilePath}");
                                var updatedMetadata = await ContentService.UpdateMetadataFile(FolderNames.GetMetadataFilePath(metadata.Type, metadata.Id), c =>
                                {
                                    c.FileSizeKb = ContentService.GetFileSize(c.FilePath).sizeKb;
                                });

                                if (updatedMetadata != null)
                                {
                                    metadata = updatedMetadata;
                                }
                            }

                            content.Add(metadata);
                        }
                        catch (Exception ex)
                        {
                            Log.Error($"Error processing metadata file '{serializedMetadataFilePath}': {ex.Message}");
                        }
                    }
                }

                content = content.OrderByDescending(v => v.CreatedAt).ToList();

                if (invalidMetadataCount > 0 && Interlocked.Exchange(ref _invalidMetadataLogged, 1) == 0)
                    Log.Warning($"Skipped {invalidMetadataCount} metadata files with invalid content or a missing video");
            }
            catch (Exception ex)
            {
                Log.Error($"Error reading videos: {ex.Message}");
            }

            await ContentService.ReconcileGameNamesByIgdb(content);

            AppState.Instance.SetContent(content, sendToFrontend);

            // Honor sendToFrontend so a silent reload doesn't leak a state send via the folder size.
            Windows.Storage.StorageService.UpdateFolderSizeInState(sendToFrontend);
        }

        public static void GetPrimaryMonitorResolution(out uint boundsWidth, out uint boundsHeight)
        {
            if (PlatformServices.Display.GetPrimaryMonitorPhysicalResolution(out boundsWidth, out boundsHeight))
            {
                Log.Information($"Primary monitor resolution: {boundsWidth}x{boundsHeight}");
                return;
            }

            boundsWidth = 1920;
            boundsHeight = 1080;
            Log.Warning("Could not query primary monitor resolution, defaulting to 1920x1080");
        }

        public static void GetResolution(string resolution, out uint width, out uint height)
        {
            switch (resolution)
            {
                case "720p":
                    width = 1280;
                    height = 720;
                    break;
                case "1080p":
                    width = 1920;
                    height = 1080;
                    break;
                case "1440p":
                    width = 2560;
                    height = 1440;
                    break;
                case "4K":
                    width = 3840;
                    height = 2160;
                    break;
                default:
                    width = 1920;
                    height = 1080;
                    break;
            }
        }

        public static void SetAvailableOBSVersions(List<Core.Models.OBSVersion> versions)
        {
            if (versions == null || versions.Count == 0)
            {
                Log.Warning("Received empty OBS versions list");
                return;
            }

            Log.Information($"Setting {versions.Count} available OBS versions");
            AppState.Instance.AvailableOBSVersions = versions;

            // If the selected version is not in the list anymore, reset it to null (automatic)
            if (!string.IsNullOrEmpty(Settings.Instance.SelectedOBSVersion) &&
                !versions.Any(v => v.Version == Settings.Instance.SelectedOBSVersion))
            {
                Log.Warning($"Selected OBS version {Settings.Instance.SelectedOBSVersion} is no longer available, resetting to automatic");
                Settings.Instance.SelectedOBSVersion = null;
            }
        }

        /// <summary>
        /// Reconciles selected device settings with currently available devices.
        /// If a selected device's ID no longer exists but a device with a matching name is found,
        /// the selected device's ID is updated to the new ID. This handles cases where Windows
        /// assigns new IDs to devices after updates or hardware changes.
        /// </summary>
        public static void ReconcileDeviceSettings(List<DeviceSetting> selectedDevices, List<AudioDevice> availableDevices, string deviceType)
        {
            bool hasChanges = false;

            foreach (DeviceSetting selectedDevice in selectedDevices)
            {
                // "default" is a virtual device that always resolves at capture time — skip reconciliation
                if (selectedDevice.Id == "default")
                {
                    continue;
                }

                bool idExists = availableDevices.Any(d => d.Id == selectedDevice.Id);
                if (idExists)
                {
                    continue;
                }

                string savedNameNormalized = NormalizeDeviceName(selectedDevice.Name);

                // Prevent matching the same device multiple times if they have the same name
                HashSet<string> alreadyUsedIds = selectedDevices.Select(d => d.Id).ToHashSet();

                AudioDevice? matchingDevice = availableDevices
                    .Where(d => !alreadyUsedIds.Contains(d.Id) &&
                        NormalizeDeviceName(d.Name).Equals(savedNameNormalized, StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(d => d.IsDefault)
                    .FirstOrDefault();

                if (matchingDevice != null)
                {
                    Log.Information($"Reconciling {deviceType} device: '{selectedDevice.Name}' ID changed from '{selectedDevice.Id}' to '{matchingDevice.Id}'");
                    selectedDevice.Id = matchingDevice.Id;
                    selectedDevice.Name = matchingDevice.Name;
                    hasChanges = true;
                }
                else
                {
                    Log.Warning($"Saved {deviceType} device '{selectedDevice.Name}' (ID: {selectedDevice.Id}) not found in available devices");
                }
            }

            if (hasChanges)
            {
                SaveSettings();
            }
        }

        public static void SelectDefaultDevices()
        {
            Settings.Instance.BeginBulkUpdate();
            Settings.Instance.InputDevices.Add(new DeviceSetting
            {
                Id = "default",
                Name = "Default Device",
                Volume = 1.0f,
                NoiseSuppression = true
            });
            Settings.Instance.OutputDevices.Add(new DeviceSetting
            {
                Id = "default",
                Name = "Default Device",
                Volume = 1.0f
            });
            Settings.Instance.EndBulkUpdateAndSaveSettings();
            Log.Information("Auto-selected default input and output devices");
        }

        /// <summary>
        /// Migrates cache contents (metadata, thumbnails, waveforms) from the old folder to the new folder.
        /// </summary>
        public static async Task MigrateCacheFolder(string oldCacheFolder, string newCacheFolder)
        {
            using var work = BackgroundWork.Begin();
            if (string.IsNullOrEmpty(oldCacheFolder) || string.IsNullOrEmpty(newCacheFolder))
            {
                Log.Warning("Cannot migrate cache: old or new folder path is empty");
                return;
            }

            static string Canonical(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (string.Equals(Canonical(oldCacheFolder), Canonical(newCacheFolder),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            {
                Log.Information("Cache folder unchanged, no migration needed");
                return;
            }

            var foldersToMigrate = new[] { FolderNames.Metadata, FolderNames.Thumbnails, FolderNames.Waveforms };

            foreach (var folderName in foldersToMigrate)
            {
                string sourcePath = Path.Combine(Canonical(oldCacheFolder), folderName);
                string destPath = Path.Combine(Canonical(newCacheFolder), folderName);

                if (!Directory.Exists(sourcePath))
                {
                    Log.Information($"Source folder does not exist, skipping: {sourcePath}");
                    continue;
                }

                try
                {
                    Directory.CreateDirectory(destPath);

                    foreach (var dir in Directory.GetDirectories(sourcePath, "*", SearchOption.AllDirectories))
                    {
                        string targetDir = dir.Replace(sourcePath, destPath);
                        Directory.CreateDirectory(targetDir);
                    }

                    foreach (var file in Directory.GetFiles(sourcePath, "*", SearchOption.AllDirectories))
                    {
                        string targetFile = file.Replace(sourcePath, destPath);
                        if (File.Exists(targetFile))
                        {
                            File.Delete(targetFile);
                        }
                        File.Move(file, targetFile);
                    }

                    Directory.Delete(sourcePath, true);
                    Log.Information($"Successfully migrated {folderName} from {sourcePath} to {destPath}");
                }
                catch (Exception ex)
                {
                    Log.Error($"Error migrating {folderName}: {ex.Message}");
                }
            }

            await LoadContentFromFolderIntoState();
            Log.Information("Cache migration completed");
        }

        private static bool IsMetadataFile(string filePath)
        {
            return Path.GetExtension(filePath).Equals(".json", StringComparison.OrdinalIgnoreCase) &&
                   !Path.GetFileName(filePath).StartsWith(".");
        }

        private static string NormalizeDeviceName(string name)
        {
            if (string.IsNullOrEmpty(name))
            {
                return string.Empty;
            }

            const string defaultSuffix = " (Default)";
            if (name.EndsWith(defaultSuffix, StringComparison.OrdinalIgnoreCase))
            {
                return name[..^defaultSuffix.Length];
            }

            return name;
        }
    }
}
