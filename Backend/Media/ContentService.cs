using Serilog;
using System.Buffers;
using System.Text.Json;
using Segra.Backend.App;
using Segra.Backend.Core;
using Segra.Backend.Games;
using Segra.Backend.Shared;
using Segra.Backend.Core.Models;
using Segra.Backend.Windows.Storage;

namespace Segra.Backend.Media
{
    internal class ContentService
    {
        private static readonly JsonSerializerOptions _jsonOptions = new()
        {
            WriteIndented = true
        };

        /// <summary>
        /// Writes the metadata file for a video and returns the new content id, or null when it could not be written.
        /// The id is the file name of the metadata, thumbnail and waveform files.
        /// </summary>
        public static async Task<string?> CreateMetadataFile(string filePath, Content.ContentType type, string game, List<Bookmark>? bookmarks = null, string? title = null, DateTime? createdAt = null, int? igdbId = null, bool isImported = false, List<string>? audioTrackNames = null, List<string>? audioTrackTypes = null, bool compressed = false, string? gameExePath = null, WebcamLayer? webcam = null, List<GameMatch>? matches = null)
        {
            bookmarks ??= [];
            filePath = PathUtils.Normalize(filePath);
            if (string.Equals(gameExePath, "Unknown", StringComparison.OrdinalIgnoreCase))
            {
                gameExePath = null;
            }

            try
            {
                if (!File.Exists(filePath))
                {
                    Log.Information($"Video file not found: {filePath}");
                    return null;
                }

                string contentFileName = Path.GetFileNameWithoutExtension(filePath);

                string metadataFolderPath = FolderNames.GetMetadataFolderPath(type);
                if (!Directory.Exists(metadataFolderPath))
                {
                    Directory.CreateDirectory(metadataFolderPath);
                }

                // Reuse the id when this file is already tracked, so a repeat call rewrites that entry
                // instead of adding a second one for the same video.
                string? existingId = AppState.Instance.Content.FirstOrDefault(c =>
                    c.Type == type &&
                    string.Equals(c.FilePath, filePath, StringComparison.OrdinalIgnoreCase))?.Id;

                string id = string.IsNullOrEmpty(existingId) ? NewContentId() : existingId;
                string metadataFilePath = FolderNames.GetMetadataFilePath(type, id);
                var (displaySize, sizeKb) = GetFileSize(filePath);

                var duration = await GetVideoDurationAsync(filePath);
                var metadataContent = new Content
                {
                    Id = id,
                    Type = type,
                    Title = title ?? string.Empty,
                    Game = game,
                    Bookmarks = bookmarks,
                    Matches = matches is { Count: > 0 } ? matches.OrderBy(m => m.StartTime).ToList() : null,
                    FileName = contentFileName,
                    FilePath = filePath,
                    FileSize = displaySize,
                    FileSizeKb = sizeKb,
                    CreatedAt = createdAt ?? DateTime.Now,
                    Duration = duration,
                    AudioTrackNames = audioTrackNames,
                    AudioTrackTypes = audioTrackTypes,
                    IgdbId = igdbId,
                    GameExePath = gameExePath,
                    IsImported = isImported,
                    Compressed = compressed,
                    Webcam = webcam
                };

                string metadataJson = JsonSerializer.Serialize(metadataContent, _jsonOptions);

                await File.WriteAllTextAsync(metadataFilePath, metadataJson);
                Log.Information($"Metadata file created at: {metadataFilePath}");

                await EmbeddedMetadataService.EmbedAsync(metadataContent);
                return id;
            }
            catch (Exception ex)
            {
                Log.Error($"Error creating metadata file: {ex.Message}");
                return null;
            }
        }

        public static string NewContentId() => Guid.NewGuid().ToString("N");

        // The startup content load and the migrations backfill the same legacy files concurrently.
        // Serializing the check-then-write prevents two ids from ever being claimed for one video.
        private static readonly object _ensureContentIdLock = new();

        /// <summary>
        /// Gives metadata written before ids existed an id, and moves its file-name keyed thumbnail
        /// and waveform to the id-based names. Returns true when the content was updated.
        /// </summary>
        public static bool EnsureContentId(string metadataFilePath, Content content)
        {
            if (!string.IsNullOrEmpty(content.Id))
                return false;

            lock (_ensureContentIdLock)
            {
                if (!string.IsNullOrEmpty(content.Id))
                    return false;

                // A concurrent caller (migration 0014 vs. the content load) may have already claimed
                // this video under its own id. Reuse it instead of writing a second id-keyed entry.
                string? existingId = FindContentIdForFilePath(content.Type, content.FilePath);
                if (existingId != null)
                {
                    content.Id = existingId;
                    MoveSidecarsToId(metadataFilePath, content.Type, existingId);
                    DeleteLegacyMetadata(metadataFilePath, FolderNames.GetMetadataFilePath(content.Type, existingId));
                    return false;
                }

                content.Id = NewContentId();
                string legacyName = Path.GetFileNameWithoutExtension(metadataFilePath);

                // Metadata first: if this throws, nothing has moved yet and the old naming still resolves.
                string newMetadataFilePath = FolderNames.GetMetadataFilePath(content.Type, content.Id);
                File.WriteAllText(newMetadataFilePath, JsonSerializer.Serialize(content, _jsonOptions));

                MoveSidecarsToId(metadataFilePath, content.Type, content.Id);
                DeleteLegacyMetadata(metadataFilePath, newMetadataFilePath);

                return true;
            }
        }

        /// <summary>
        /// Returns the id of an existing id-keyed metadata entry in the same folder that already
        /// points at the given video file, or null when the video isn't tracked yet.
        /// </summary>
        private static string? FindContentIdForFilePath(Content.ContentType type, string filePath)
        {
            string metadataFolder = FolderNames.GetMetadataFolderPath(type);
            if (!Directory.Exists(metadataFolder)) return null;

            string normalizedPath = PathUtils.Normalize(filePath);
            foreach (var existingMetadataFilePath in Directory.EnumerateFiles(metadataFolder, "*.json"))
            {
                if (Path.GetFileName(existingMetadataFilePath).StartsWith('.')) continue;

                try
                {
                    var existing = JsonSerializer.Deserialize<Content>(File.ReadAllText(existingMetadataFilePath));
                    if (existing == null || string.IsNullOrEmpty(existing.Id)) continue;
                    if (string.Equals(PathUtils.Normalize(existing.FilePath), normalizedPath, StringComparison.OrdinalIgnoreCase))
                        return existing.Id;
                }
                catch
                {
                    // Unreadable metadata can't claim a video
                }
            }
            return null;
        }

        private static void MoveSidecarsToId(string metadataFilePath, Content.ContentType type, string id)
        {
            string legacyName = Path.GetFileNameWithoutExtension(metadataFilePath);
            MoveSidecar(PathUtils.Combine(FolderNames.GetThumbnailsFolderPath(type), $"{legacyName}.jpeg"),
                        FolderNames.GetThumbnailFilePath(type, id));
            MoveSidecar(PathUtils.Combine(FolderNames.GetWaveformsFolderPath(type), $"{legacyName}.peaks.json"),
                        FolderNames.GetWaveformFilePath(type, id));
        }

        private static void DeleteLegacyMetadata(string metadataFilePath, string newMetadataFilePath)
        {
            if (string.Equals(PathUtils.Normalize(metadataFilePath), newMetadataFilePath, StringComparison.OrdinalIgnoreCase))
                return;

            try
            {
                if (File.Exists(metadataFilePath))
                    File.Delete(metadataFilePath);
            }
            catch (Exception ex)
            {
                // Both the old and the new metadata remain. The new one is id-keyed and the load-time
                // backfill reuses its id for the old file, so this resolves without duplicates.
                Log.Warning($"Failed deleting legacy metadata {metadataFilePath}: {ex.Message}");
            }
        }

        private static void MoveSidecar(string from, string to)
        {
            try
            {
                if (File.Exists(from))
                    File.Move(from, to, true);
            }
            catch (Exception ex)
            {
                Log.Warning($"Failed moving sidecar {from} -> {to}: {ex.Message}");
            }
        }

        // Serializes sidecar read-modify-write so concurrent writers don't drop each other's changes; update actions must not re-enter
        private static readonly SemaphoreSlim _metadataWriteLock = new(1, 1);

        public static async Task<Content?> UpdateMetadataFile(string metadataFilePath, Action<Content> updateAction)
        {
            await _metadataWriteLock.WaitAsync();
            try
            {
                if (!File.Exists(metadataFilePath))
                {
                    Log.Error($"Metadata file not found: {metadataFilePath}");
                    return null;
                }

                string metadataJson = await File.ReadAllTextAsync(metadataFilePath);
                var content = JsonSerializer.Deserialize<Content>(metadataJson);

                if (content == null)
                {
                    Log.Error($"Failed to deserialize metadata: {metadataFilePath}");
                    return null;
                }

                updateAction(content);

                string updatedJson = JsonSerializer.Serialize(content, _jsonOptions);

                await File.WriteAllTextAsync(metadataFilePath, updatedJson);

                return content;
            }
            catch (Exception ex)
            {
                Log.Error($"Error updating metadata file {metadataFilePath}: {ex.Message}");
                return null;
            }
            finally
            {
                _metadataWriteLock.Release();
            }
        }

        public static async Task SyncContentGameNamesByIgdb()
        {
            var list = AppState.Instance.Content;
            if (list == null || list.Count == 0) return;

            int changed = await ReconcileGameNamesByIgdb(list);
            if (changed > 0)
            {
                AppState.Instance.SetContent(list, sendToFrontend: true);
            }
        }

        public static async Task<int> ReconcileGameNamesByIgdb(List<Content> contents)
        {
            if (contents == null || contents.Count == 0) return 0;

            var idToName = GameUtils.GetIgdbIdToNameMap();
            if (idToName.Count == 0) return 0;

            int changedCount = 0;
            int errorCount = 0;

            foreach (var content in contents)
            {
                try
                {
                    if (content.IgdbId is not int igdbId) continue;
                    if (!idToName.TryGetValue(igdbId, out string? canonicalName) || string.IsNullOrEmpty(canonicalName)) continue;
                    if (string.Equals(content.Game, canonicalName, StringComparison.Ordinal)) continue;

                    string newSanitized = StorageService.SanitizeGameNameForFolder(canonicalName);

                    string? newFilePath = null;
                    bool moved = false;

                    if (!string.IsNullOrEmpty(content.FilePath) && File.Exists(content.FilePath))
                    {
                        string? currentDir = Path.GetDirectoryName(content.FilePath);
                        string? typeFolder = currentDir != null ? Path.GetDirectoryName(currentDir) : null;
                        string typeFolderName = FolderNames.GetVideoFolderName(content.Type);

                        // Files saved without a game subfolder stay where they are
                        if (!string.IsNullOrEmpty(typeFolder) &&
                            string.Equals(Path.GetFileName(typeFolder), typeFolderName, StringComparison.OrdinalIgnoreCase) &&
                            !string.Equals(Path.GetFileName(currentDir), typeFolderName, StringComparison.OrdinalIgnoreCase))
                        {
                            string newDir = PathUtils.Combine(typeFolder, newSanitized);
                            string candidatePath = PathUtils.Combine(newDir, Path.GetFileName(content.FilePath));

                            bool sameAsCurrent = string.Equals(
                                Path.GetFullPath(candidatePath),
                                Path.GetFullPath(content.FilePath),
                                StringComparison.OrdinalIgnoreCase);

                            if (!sameAsCurrent)
                            {
                                if (File.Exists(candidatePath))
                                {
                                    Log.Warning("Skipping move for {File}: destination already exists at {Dest}", content.FilePath, candidatePath);
                                }
                                else
                                {
                                    Directory.CreateDirectory(newDir);
                                    File.Move(content.FilePath, candidatePath);
                                    newFilePath = candidatePath;
                                    moved = true;
                                    Log.Information("Moved content for IGDB {Id}: {Old} -> {New}", igdbId, content.FilePath, candidatePath);
                                }
                            }
                        }
                    }

                    string sidecar = FolderNames.GetMetadataFilePath(content.Type, content.Id);
                    await UpdateMetadataFile(sidecar, c =>
                    {
                        c.Game = canonicalName;
                        if (moved && newFilePath != null) c.FilePath = newFilePath;
                    });

                    content.Game = canonicalName;
                    if (moved && newFilePath != null) content.FilePath = newFilePath;
                    EmbeddedMetadataService.Schedule(content.Id);

                    changedCount++;
                }
                catch (Exception ex)
                {
                    errorCount++;
                    Log.Error(ex, "Failed reconciling game name for content {File}", content?.FilePath ?? "(unknown)");
                }
            }

            if (changedCount > 0 || errorCount > 0)
            {
                Log.Information("ReconcileGameNamesByIgdb: changed={Changed}, errors={Errors}", changedCount, errorCount);
            }

            return changedCount;
        }

        private static readonly SemaphoreSlim _gameFolderMoveLock = new(1, 1);

        /// <summary>
        /// Moves videos in the recording folder into or out of game subfolders to match the setting.
        /// </summary>
        public static async Task ApplyGameSubfoldersAsync()
        {
            using var work = BackgroundWork.Begin();
            await _gameFolderMoveLock.WaitAsync();
            try
            {
                if (MigrationService.IsRunning)
                    await MigrationService.WaitForMigrationsAsync();

                bool useGameFolders = Settings.Instance.GameSubfolders;
                string root = Settings.Instance.ContentFolder;
                int moved = 0;
                int failed = 0;

                foreach (var content in AppState.Instance.Content.ToList())
                {
                    try
                    {
                        if (string.IsNullOrEmpty(content.FilePath) || !File.Exists(content.FilePath)) continue;

                        string typeFolder = Path.GetFullPath(PathUtils.Combine(root, FolderNames.GetVideoFolderName(content.Type)));
                        string currentDir = Path.GetFullPath(Path.GetDirectoryName(content.FilePath)!);
                        bool isFlat = string.Equals(currentDir, typeFolder, StringComparison.OrdinalIgnoreCase);
                        bool isInGameFolder = string.Equals(Path.GetDirectoryName(currentDir), typeFolder, StringComparison.OrdinalIgnoreCase);

                        // Imported videos outside the recording folder are left alone
                        if (useGameFolders ? !isFlat : !isInGameFolder) continue;

                        string destDir = useGameFolders
                            ? PathUtils.Combine(typeFolder, StorageService.SanitizeGameNameForFolder(content.Game ?? "Unknown"))
                            : typeFolder;
                        string destPath = PathUtils.Combine(destDir, Path.GetFileName(content.FilePath));

                        if (File.Exists(destPath))
                        {
                            Log.Warning("Skipping move for {File}: destination already exists at {Dest}", content.FilePath, destPath);
                            failed++;
                            continue;
                        }

                        string sourcePath = content.FilePath;
                        Directory.CreateDirectory(destDir);

                        bool ok = await EmbeddedMetadataService.RunExclusiveAsync(async () =>
                        {
                            File.Move(sourcePath, destPath);

                            string sidecar = FolderNames.GetMetadataFilePath(content.Type, content.Id);
                            if (await UpdateMetadataFile(sidecar, c => c.FilePath = destPath) == null)
                            {
                                try
                                {
                                    File.Move(destPath, sourcePath);
                                }
                                catch (Exception ex)
                                {
                                    Log.Error("Could not move {Dest} back to {Source} after a metadata error: {Message}", destPath, sourcePath, ex.Message);
                                }
                                return false;
                            }

                            content.FilePath = destPath;
                            return true;
                        });

                        if (!ok)
                        {
                            failed++;
                            continue;
                        }
                        moved++;

                        try
                        {
                            if (!useGameFolders && !Directory.EnumerateFileSystemEntries(currentDir).Any())
                                Directory.Delete(currentDir);
                        }
                        catch (Exception ex)
                        {
                            Log.Warning("Could not delete empty game folder {Dir}: {Message}", currentDir, ex.Message);
                        }
                    }
                    catch (Exception ex)
                    {
                        failed++;
                        Log.Warning("Could not move {File}: {Message}", content.FilePath, ex.Message);
                    }
                }

                Log.Information("Moved {Moved} videos {Direction} game folders ({Failed} skipped)", moved, useGameFolders ? "into" : "out of", failed);
                // Reload from the sidecars, a library reload during the run may have dropped moved videos
                if (moved > 0)
                    await SettingsService.LoadContentFromFolderIntoState();
            }
            finally
            {
                _gameFolderMoveLock.Release();
            }
        }

        public static async Task CreateThumbnail(string filePath, Content.ContentType type, string? id)
        {
            try
            {
                if (string.IsNullOrEmpty(id))
                {
                    Log.Warning($"Skipping thumbnail for {filePath}: no content id");
                    return;
                }

                string thumbnailsFolderPath = FolderNames.GetThumbnailsFolderPath(type);
                if (!Directory.Exists(thumbnailsFolderPath))
                {
                    Directory.CreateDirectory(thumbnailsFolderPath);
                }

                string thumbnailFilePath = FolderNames.GetThumbnailFilePath(type, id);

                if (!FFmpegService.FFmpegExists())
                {
                    Log.Information("FFmpeg binary not found!");
                    return;
                }

                await FFmpegService.CreateThumbnailFile(filePath, thumbnailFilePath);
                Log.Information($"Thumbnail successfully created at: {thumbnailFilePath}");
            }
            catch (Exception ex)
            {
                Log.Error($"Error creating thumbnail: {ex.Message}");
            }
        }

        public static async Task CreateWaveformFile(string videoFilePath, Content.ContentType type, string? id)
        {
            try
            {
                if (string.IsNullOrEmpty(id))
                {
                    Log.Warning($"Skipping waveform for {videoFilePath}: no content id");
                    return;
                }
                if (!FFmpegService.FFmpegExists())
                {
                    Log.Error($"FFmpeg executable not found at: {FFmpegService.GetFFmpegPath()}");
                    return;
                }
                if (!File.Exists(videoFilePath))
                {
                    Log.Error($"Video file not found at: {videoFilePath}");
                    return;
                }

                string waveformFolderPath = FolderNames.GetWaveformsFolderPath(type);
                if (!Directory.Exists(waveformFolderPath))
                {
                    Directory.CreateDirectory(waveformFolderPath);
                }

                string waveformJsonPathTemp = PathUtils.Combine(waveformFolderPath, $"{id}.peaks.temp.json");
                string waveformJsonPath = FolderNames.GetWaveformFilePath(type, id);

                // Decode audio to raw mono 16-bit PCM at a modest sample rate for efficiency.
                // A Full Mix track already contains every source, so only multi-track files
                // without one need all their tracks decoded and mixed.
                int sampleRate = 11025;
                double columnsPerSecond = 50.0;
                int samplesPerPixel = Math.Max(1, (int)Math.Ceiling(sampleRate / columnsPerSecond));

                var audioTrackNames = await Mp4BoxReader.ReadAudioTrackNamesAsync(videoFilePath);
                int audioStreamCount = audioTrackNames == null || audioTrackNames[0] == "Full Mix" ? 1 : audioTrackNames.Count;

                // Stream PCM directly from FFmpeg and compute min/max pairs as 8-bit integers
                // similar to audiowaveform output, without writing a temporary PCM file to disk.
                var data = new List<int>();
                long samplesRead = 0;
                short min16 = short.MaxValue;
                short max16 = short.MinValue;
                long blockCount = 0;

                void FlushBlock()
                {
                    // Scale 16-bit PCM to 8-bit range approximately -128..127
                    int min8 = (int)Math.Round(min16 / 256.0);
                    int max8 = (int)Math.Round(max16 / 256.0);
                    // Clamp to [-128,127]
                    min8 = Math.Max(-128, Math.Min(127, min8));
                    max8 = Math.Max(-128, Math.Min(127, max8));
                    data.Add(min8);
                    data.Add(max8);
                    min16 = short.MaxValue;
                    max16 = short.MinValue;
                    blockCount = 0;
                }

                void Consume(short sample)
                {
                    if (sample < min16) min16 = sample;
                    if (sample > max16) max16 = sample;
                    if (++blockCount == samplesPerPixel) FlushBlock();
                }

                await FFmpegService.StreamPcmAudio(videoFilePath, async pcmStream =>
                {
                    byte[] buffer = ArrayPool<byte>.Shared.Rent(1 << 16);
                    try
                    {
                        bool hasCarry = false;
                        byte carry = 0;
                        int read;

                        while ((read = await pcmStream.ReadAsync(buffer)) > 0)
                        {
                            int offset = 0;
                            if (hasCarry)
                            {
                                Consume((short)(carry | (buffer[0] << 8)));
                                samplesRead++;
                                offset = 1;
                                hasCarry = false;
                            }

                            int pairs = (read - offset) / 2;
                            for (int p = 0; p < pairs; p++, samplesRead++)
                            {
                                Consume(BitConverter.ToInt16(buffer, offset + p * 2));
                            }

                            if ((read - offset) % 2 == 1)
                            {
                                carry = buffer[read - 1];
                                hasCarry = true;
                            }
                        }
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(buffer);
                    }
                }, sampleRate, audioStreamCount);

                if (samplesRead == 0)
                {
                    Log.Warning("No audio samples found when generating waveform peaks.");
                    var emptyJson = new
                    {
                        version = 2,
                        channels = 1,
                        sample_rate = sampleRate,
                        samples_per_pixel = 1,
                        bits = 8,
                        length = 0,
                        data = Array.Empty<int>()
                    };
                    await File.WriteAllTextAsync(waveformJsonPathTemp, JsonSerializer.Serialize(emptyJson));
                    File.Move(waveformJsonPathTemp, waveformJsonPath, true);
                    return;
                }

                if (blockCount > 0) FlushBlock();

                var wrapper = new
                {
                    version = 2,
                    channels = 1,
                    sample_rate = sampleRate,
                    samples_per_pixel = samplesPerPixel,
                    bits = 8,
                    length = data.Count,
                    data
                };
                var json = JsonSerializer.Serialize(wrapper);
                await File.WriteAllTextAsync(waveformJsonPathTemp, json);
                File.Move(waveformJsonPathTemp, waveformJsonPath, true);
                Log.Information($"Waveform JSON successfully created at: {waveformJsonPath}");
                await MessageService.SendFrontendMessage("WaveformCreated", new { id, type = type.ToString() });
            }
            catch (Exception ex)
            {
                Log.Error($"Error creating waveform JSON: {ex.Message}");
            }
        }

        public static async Task<TimeSpan> GetVideoDurationAsync(string videoFilePath)
        {
            try
            {
                return await FFmpegService.GetVideoDuration(videoFilePath);
            }
            catch (Exception ex)
            {
                Log.Error($"Error getting video duration: {ex.Message}");
                return TimeSpan.Zero;
            }
        }

        public static async Task DeleteContent(string filePath, Content.ContentType type, string? id, bool sendToFrontend = true, bool reloadState = true, bool keepWebcam = false)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(filePath))
                {
                    Log.Warning("DeleteClip called with an invalid file path.");
                    return;
                }

                string normalizedFilePath = PathUtils.Normalize(Path.GetFullPath(filePath));

                string? videoDirectory = Path.GetDirectoryName(normalizedFilePath);
                if (File.Exists(normalizedFilePath))
                {
                    int maxRetries = 3;
                    for (int i = 0; i < maxRetries; i++)
                    {
                        try
                        {
                            File.Delete(normalizedFilePath);
                            Log.Information($"Video file deleted: {normalizedFilePath}");
                            break;
                        }
                        catch (IOException)
                        {
                            if (i == maxRetries - 1) throw;
                            Log.Warning($"File is locked, retrying deletion in 500ms... (Attempt {i + 1}/{maxRetries})");
                            await Task.Delay(500);
                        }
                    }

                    if (!string.IsNullOrEmpty(videoDirectory) && Directory.Exists(videoDirectory))
                    {
                        try
                        {
                            // Only delete if the folder is empty and is a game subfolder (not the root video type folder)
                            string contentRoot = Settings.Instance.ContentFolder;
                            string normalizedVideoDirectory = PathUtils.Normalize(videoDirectory);
                            string[] rootFolders = { FolderNames.Sessions, FolderNames.Buffers, FolderNames.Clips, FolderNames.Highlights };
                            bool isGameSubfolder = rootFolders.Any(rf =>
                                normalizedVideoDirectory.StartsWith(PathUtils.Combine(contentRoot, rf), StringComparison.OrdinalIgnoreCase) &&
                                !normalizedVideoDirectory.Equals(PathUtils.Combine(contentRoot, rf), StringComparison.OrdinalIgnoreCase));

                            if (isGameSubfolder && !Directory.EnumerateFileSystemEntries(videoDirectory).Any())
                            {
                                Directory.Delete(videoDirectory);
                                Log.Information($"Deleted empty game folder: {videoDirectory}");
                            }
                        }
                        catch (Exception ex)
                        {
                            Log.Warning($"Failed to clean up empty game folder: {ex.Message}");
                        }
                    }
                }
                else
                {
                    Log.Warning($"Video file not found (already deleted?): {normalizedFilePath}");
                }

                if (string.IsNullOrEmpty(id))
                {
                    Log.Warning($"No content id for {normalizedFilePath}, leaving metadata, thumbnail and waveform in place");
                    return;
                }

                string metadataFilePath = FolderNames.GetMetadataFilePath(type, id);
                if (File.Exists(metadataFilePath))
                {
                    try
                    {
                        if (!keepWebcam)
                            DeleteWebcamFile(JsonSerializer.Deserialize<Content>(File.ReadAllText(metadataFilePath))?.Webcam?.FilePath);
                    }
                    catch (Exception ex)
                    {
                        Log.Warning($"Failed to read the webcam layer of {metadataFilePath}: {ex.Message}");
                    }

                    File.Delete(metadataFilePath);
                    Log.Information($"Metadata file deleted: {metadataFilePath}");
                }
                else
                {
                    Log.Warning($"Metadata file not found: {metadataFilePath}");
                }

                string thumbnailFilePath = FolderNames.GetThumbnailFilePath(type, id);
                if (File.Exists(thumbnailFilePath))
                {
                    File.Delete(thumbnailFilePath);
                    Log.Information($"Thumbnail file deleted: {thumbnailFilePath}");
                }
                else
                {
                    Log.Warning($"Thumbnail file not found: {thumbnailFilePath}");
                }

                string waveformFilePath = FolderNames.GetWaveformFilePath(type, id);
                if (File.Exists(waveformFilePath))
                {
                    File.Delete(waveformFilePath);
                    Log.Information($"Waveform file deleted: {waveformFilePath}");
                }
                else
                {
                    Log.Warning($"Waveform file not found: {waveformFilePath}");
                }
            }
            catch (UnauthorizedAccessException ex)
            {
                Log.Error($"Access denied while deleting files: {ex.Message}");
            }
            catch (IOException ex)
            {
                Log.Error($"I/O error while deleting files: {ex.Message}");
            }
            catch (Exception ex)
            {
                Log.Error($"Unexpected error while deleting clip: {ex.Message}");
            }
            finally
            {
                if (reloadState)
                {
                    await SettingsService.LoadContentFromFolderIntoState(sendToFrontend);
                }
            }
        }

        public static void DeleteWebcamFile(string? path)
        {
            if (string.IsNullOrEmpty(path))
                return;

            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                    Log.Information($"Webcam file deleted: {path}");
                }
            }
            catch (Exception ex)
            {
                Log.Warning($"Failed to delete webcam file {path}: {ex.Message}");
            }
        }

        public static (string displaySize, long sizeKb) GetFileSize(string filePath)
        {
            try
            {
                var fileInfo = new FileInfo(filePath);
                long fileSizeInKb = fileInfo.Length / 1024;
                double fileSizeInMb = fileInfo.Length / (1024.0 * 1024.0);

                if (fileSizeInMb > 1000)
                {
                    double fileSizeInGb = fileSizeInMb / 1024.0;
                    return ($"{fileSizeInGb:F2} GB", fileSizeInKb);
                }
                else
                {
                    return ($"{fileSizeInMb:F2} MB", fileSizeInKb);
                }
            }
            catch (Exception ex)
            {
                Log.Error($"Error getting file size: {ex.Message}");
                return ("Unknown", 0);
            }
        }

        /// <summary>
        /// Adds the bookmarks a content item doesn't have yet (matched by id) to its metadata and video file.
        /// Never throws, since callers include fire-and-forget bookmark propagation from game integrations.
        /// </summary>
        public static async Task AddBookmarks(string contentId, List<Bookmark> bookmarks)
        {
            if (bookmarks.Count == 0)
                return;

            try
            {
                var contentItem = AppState.Instance.Content.FirstOrDefault(c => c.Id == contentId);
                if (contentItem == null)
                    return;

                // Metadata written before bookmarks existed can deserialize with a null list
                var existing = contentItem.Bookmarks ?? [];
                var newBookmarks = bookmarks.Where(b => !existing.Any(e => e.Id == b.Id)).ToList();
                if (newBookmarks.Count == 0)
                    return;

                List<Bookmark> added = [];
                var content = await UpdateMetadataFile(FolderNames.GetMetadataFilePath(contentItem.Type, contentId), c =>
                {
                    c.Bookmarks ??= [];
                    added = newBookmarks.Where(b => !c.Bookmarks.Any(e => e.Id == b.Id)).ToList();
                    c.Bookmarks.AddRange(added);
                });
                if (content == null || added.Count == 0)
                    return;

                contentItem.Bookmarks ??= [];
                foreach (var bookmark in added)
                    contentItem.AddBookmark(bookmark);
                EmbeddedMetadataService.Schedule(contentId);
                Log.Information($"Added {added.Count} bookmarks to {contentItem.FilePath}");
            }
            catch (Exception ex)
            {
                Log.Error($"Error adding bookmarks to {contentId}: {ex.Message}");
            }
        }

        /// <summary>
        /// Changes a content item's bookmarks in its metadata and video file. Never throws.
        /// </summary>
        public static async Task UpdateBookmarks(string contentId, Action<List<Bookmark>> update)
        {
            try
            {
                var contentItem = AppState.Instance.Content.FirstOrDefault(c => c.Id == contentId);
                if (contentItem == null)
                    return;

                var content = await UpdateMetadataFile(FolderNames.GetMetadataFilePath(contentItem.Type, contentId), c =>
                {
                    c.Bookmarks ??= [];
                    update(c.Bookmarks);
                });
                if (content == null)
                    return;

                contentItem.Bookmarks = [.. content.Bookmarks];
                AppState.Instance.NotifyContentUpdated();
                EmbeddedMetadataService.Schedule(contentId);
            }
            catch (Exception ex)
            {
                Log.Error($"Error updating bookmarks of {contentId}: {ex.Message}");
            }
        }

        /// <summary>
        /// Adds the matches a content item doesn't have yet (told apart by start time) to its metadata and video file.
        /// Never throws, like <see cref="AddBookmarks"/>.
        /// </summary>
        public static async Task AddMatches(string contentId, List<GameMatch> matches)
        {
            if (matches.Count == 0)
                return;

            try
            {
                var contentItem = AppState.Instance.Content.FirstOrDefault(c => c.Id == contentId);
                if (contentItem == null || matches.All(m => contentItem.Matches?.Any(e => e.StartTime == m.StartTime) == true))
                    return;

                var content = await UpdateMetadataFile(FolderNames.GetMetadataFilePath(contentItem.Type, contentId), c =>
                    c.Matches = (c.Matches ?? [])
                        .Concat(matches.Where(m => c.Matches?.Any(e => e.StartTime == m.StartTime) != true))
                        .OrderBy(m => m.StartTime)
                        .ToList());
                if (content == null)
                    return;

                contentItem.Matches = content.Matches;
                AppState.Instance.NotifyContentUpdated();
                EmbeddedMetadataService.Schedule(contentId);
            }
            catch (Exception ex)
            {
                Log.Error($"Error adding matches to {contentId}: {ex.Message}");
            }
        }

        public static async Task HandleAddBookmark(JsonElement message)
        {
            try
            {
                if (message.TryGetProperty("ContentId", out JsonElement contentIdElement) &&
                    message.TryGetProperty("Type", out JsonElement typeElement) &&
                    message.TryGetProperty("Time", out JsonElement timeElement) &&
                    message.TryGetProperty("Id", out JsonElement idElement))
                {
                    string? contentId = contentIdElement.GetString();
                    string? bookmarkTypeStr = typeElement.GetString();
                    string? timeString = timeElement.GetString();
                    int bookmarkId = idElement.GetInt32();

                    if (string.IsNullOrEmpty(contentId) || string.IsNullOrEmpty(timeString))
                    {
                        Log.Error("Required parameters are null or empty in AddBookmark message");
                        return;
                    }

                    BookmarkType bookmarkType = BookmarkType.Manual;
                    if (!string.IsNullOrEmpty(bookmarkTypeStr) && Enum.TryParse<BookmarkType>(bookmarkTypeStr, out var parsedType))
                    {
                        bookmarkType = parsedType;
                    }

                    var contentItem = AppState.Instance.Content.FirstOrDefault(c => c.Id == contentId);

                    if (contentItem == null)
                    {
                        Log.Error($"Content item not found for {contentId}");
                        return;
                    }

                    var bookmark = new Bookmark
                    {
                        Id = bookmarkId,
                        Type = bookmarkType,
                        Time = TimeSpan.Parse(timeString)
                    };

                    await AddBookmarks(contentId, [bookmark]);
                    await MessageService.SendStateToFrontend("Added bookmark");
                }
                else
                {
                    Log.Error("Required properties missing in AddBookmark message.");
                }
            }
            catch (Exception ex)
            {
                Log.Error($"Error handling AddBookmark: {ex.Message}");
            }
        }

        public static async Task HandleDeleteBookmark(JsonElement message)
        {
            try
            {
                if (message.TryGetProperty("ContentId", out JsonElement contentIdElement) &&
                    message.TryGetProperty("Id", out JsonElement idElement))
                {
                    string? contentId = contentIdElement.GetString();
                    int bookmarkId = idElement.GetInt32();

                    if (string.IsNullOrEmpty(contentId))
                    {
                        Log.Error("Required parameters are null or empty in DeleteBookmark message");
                        return;
                    }

                    var contentItem = AppState.Instance.Content.FirstOrDefault(c => c.Id == contentId);

                    if (contentItem == null)
                    {
                        Log.Error($"Content item not found for {contentId}");
                        return;
                    }

                    string metadataFilePath = FolderNames.GetMetadataFilePath(contentItem.Type, contentItem.Id);

                    var content = await UpdateMetadataFile(metadataFilePath, c =>
                    {
                        if (c.Bookmarks != null)
                        {
                            c.Bookmarks = c.Bookmarks.Where(b => b.Id != bookmarkId).ToList();
                        }
                    });

                    if (content == null)
                    {
                        return;
                    }

                    if (contentItem.Bookmarks != null)
                    {
                        contentItem.Bookmarks = contentItem.Bookmarks.Where(b => b.Id != bookmarkId).ToList();
                    }
                    EmbeddedMetadataService.Schedule(contentItem.Id);

                    await MessageService.SendStateToFrontend("Deleted bookmark");
                    Log.Information($"Deleted bookmark with id {bookmarkId} from {metadataFilePath}");
                }
                else
                {
                    Log.Error("Required properties missing in DeleteBookmark message.");
                }
            }
            catch (Exception ex)
            {
                Log.Error($"Error handling DeleteBookmark: {ex.Message}");
            }
        }

        public static async Task HandleRenameContent(JsonElement message)
        {
            try
            {
                Log.Information($"Handling RenameContent with message: {message}");

                if (message.TryGetProperty("Id", out JsonElement idElement) &&
                    message.TryGetProperty("Title", out JsonElement titleElement))
                {
                    string id = idElement.GetString()!;
                    string newTitle = titleElement.GetString()!;

                    Content? contentItem = AppState.Instance.Content.FirstOrDefault(c => c.Id == id);
                    if (contentItem == null)
                    {
                        Log.Error($"Content not found in state for rename: {id}");
                        return;
                    }

                    string metadataFilePath = FolderNames.GetMetadataFilePath(contentItem.Type, id);

                    if (!File.Exists(metadataFilePath))
                    {
                        Log.Error($"Metadata file not found: {metadataFilePath}");
                        return;
                    }

                    string metadataJson = await File.ReadAllTextAsync(metadataFilePath);
                    var currentContent = JsonSerializer.Deserialize<Content>(metadataJson);
                    if (currentContent == null)
                    {
                        Log.Error($"Failed to deserialize metadata: {metadataFilePath}");
                        return;
                    }

                    string newFileName = currentContent.FileName;
                    string newFilePath = currentContent.FilePath;

                    string targetFileName = string.IsNullOrWhiteSpace(newTitle)
                        ? (currentContent.CreatedAt.AddTicks(-(currentContent.CreatedAt.Ticks % TimeSpan.TicksPerSecond)) - currentContent.Duration).ToString("yyyy-MM-dd_HH-mm-ss")
                        : SanitizeFileName(newTitle);

                    if (!string.IsNullOrWhiteSpace(targetFileName))
                    {
                        string currentFilePath = currentContent.FilePath;
                        string dir = PathUtils.Normalize(Path.GetDirectoryName(currentFilePath) ?? string.Empty);
                        string ext = Path.GetExtension(currentFilePath);
                        string candidatePath = PathUtils.Combine(dir, $"{targetFileName}{ext}");

                        if (!string.Equals(candidatePath, PathUtils.Normalize(currentFilePath), StringComparison.OrdinalIgnoreCase))
                        {
                            if (File.Exists(candidatePath))
                            {
                                int counter = 1;
                                do
                                {
                                    candidatePath = PathUtils.Combine(dir, $"{targetFileName} ({counter}){ext}");
                                    counter++;
                                } while (File.Exists(candidatePath));
                            }

                            if (File.Exists(currentFilePath))
                            {
                                File.Move(currentFilePath, candidatePath);
                                newFilePath = candidatePath;
                                newFileName = Path.GetFileNameWithoutExtension(candidatePath);
                                Log.Information($"Renamed video file to {candidatePath}");
                            }
                        }
                    }

                    if (await UpdateMetadataFile(metadataFilePath, c =>
                    {
                        c.Title = newTitle;
                        c.FileName = newFileName;
                        c.FilePath = newFilePath;
                    }) == null)
                        return;

                    Log.Information($"Updated title for {id} to '{newTitle}'");
                    await SettingsService.LoadContentFromFolderIntoState(true);
                    EmbeddedMetadataService.Schedule(id);
                    await MessageService.SendStateToFrontend("Renamed content");
                }
                else
                {
                    Log.Error("Id or Title property not found in RenameContent message.");
                }
            }
            catch (Exception ex)
            {
                Log.Error($"Error handling RenameContent: {ex.Message}");
            }
        }

        // Saves the editor's webcam visibility and position for one video
        public static async Task HandleSetWebcamLayer(JsonElement message)
        {
            try
            {
                if (!message.TryGetProperty("Id", out JsonElement idElement) || idElement.GetString() is not string id)
                {
                    Log.Error("Id property not found in SetWebcamLayer message.");
                    return;
                }

                Content? contentItem = AppState.Instance.Content.FirstOrDefault(c => c.Id == id);
                if (contentItem?.Webcam == null)
                {
                    Log.Error($"No webcam layer found for {id}");
                    return;
                }

                bool hidden = message.TryGetProperty("Hidden", out JsonElement hiddenElement) ? hiddenElement.GetBoolean() : contentItem.Webcam.Hidden;
                double x = message.TryGetProperty("X", out JsonElement xElement) ? Math.Clamp(xElement.GetDouble(), 0, 100) : contentItem.Webcam.X;
                double y = message.TryGetProperty("Y", out JsonElement yElement) ? Math.Clamp(yElement.GetDouble(), 0, 100) : contentItem.Webcam.Y;
                double size = message.TryGetProperty("Size", out JsonElement sizeElement) ? Math.Clamp(sizeElement.GetDouble(), 5, 50) : contentItem.Webcam.Size;

                var content = await UpdateMetadataFile(FolderNames.GetMetadataFilePath(contentItem.Type, id), c =>
                {
                    if (c.Webcam == null) return;
                    c.Webcam.Hidden = hidden;
                    c.Webcam.X = x;
                    c.Webcam.Y = y;
                    c.Webcam.Size = size;
                });
                if (content?.Webcam == null)
                    return;

                contentItem.Webcam = content.Webcam;
                AppState.Instance.NotifyContentUpdated();
            }
            catch (Exception ex)
            {
                Log.Error($"Error handling SetWebcamLayer: {ex.Message}");
            }
        }

        private static string SanitizeFileName(string title)
        {
            var invalidChars = new HashSet<char>(Path.GetInvalidFileNameChars());
            var sb = new System.Text.StringBuilder();
            foreach (char c in title)
            {
                if (!invalidChars.Contains(c))
                    sb.Append(c);
            }
            return sb.ToString().Trim();
        }
    }
}
