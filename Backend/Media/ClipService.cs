using Serilog;
using Segra.Backend.App;
using Segra.Backend.Core;
using System.Collections.Concurrent;
using System.Diagnostics;
using Segra.Backend.Shared;
using System.Globalization;
using Segra.Backend.Core.Models;
using Segra.Backend.Windows.Storage;
using static Segra.Backend.Shared.GeneralUtils;

namespace Segra.Backend.Media
{
    public static class ClipService
    {
        private static readonly Dictionary<int, List<Process>> ActiveFFmpegProcesses = new();
        // Clip IDs that were explicitly cancelled by the user, so their FFmpeg failures are not surfaced as errors
        private static readonly HashSet<int> CancelledClipIds = new();
        private static readonly object ProcessLock = new();
        // Reading a long session's index takes a moment, and the frontend asks on every selection change
        private static readonly ConcurrentDictionary<string, StreamFormats?> StreamFormatsCache = new();
        // Further back than this, a stream-copied clip would start noticeably early, so it is re-encoded instead
        private const double MaxKeyframeSnapSeconds = 2.0;
        private const int MaxParallelCopies = 4;
        private const string FastStartArgs = "-movflags +faststart ";

        // copyMatchingVideo is for segments that cover whole videos: when all of them share identical
        // encoder headers, their video is joined as is instead of being re-encoded
        public static async Task CreateClips(List<Segment> segments, bool createSeparateClips = false, bool copyMatchingVideo = false)
        {
            using var work = BackgroundWork.Begin();
            int id = Guid.NewGuid().GetHashCode();
            List<string> tempClipFiles = new List<string>();
            List<Segment> extractedSegments = new List<Segment>();
            List<List<string>?> extractedSegmentTrackNames = new List<List<string>?>();
            List<List<string>?> extractedSegmentTrackTypes = new List<List<string>?>();
            List<string> outputFilePaths = new List<string>();
            string? concatFilePath = null;
            string? outputFilePath = null;

            try
            {
                await MessageService.SendFrontendMessage("ClipProgress", new { id, progress = 0, segments });
                string videoFolder = Settings.Instance.ContentFolder;

                if (segments == null || !segments.Any())
                {
                    Log.Error("No segments provided.");
                    await MessageService.SendFrontendMessage("ClipProgress", new { id, progress = -1, segments, error = "No segments provided" });
                    return;
                }

                double totalDuration = segments.Sum(s => s.EndTime - s.StartTime);
                if (totalDuration <= 0)
                {
                    Log.Error("Total clip duration is zero or negative.");
                    await MessageService.SendFrontendMessage("ClipProgress", new { id, progress = -1, segments, error = "Invalid clip duration" });
                    return;
                }

                // Use game from first segment for the output folder
                var firstSegment = segments.FirstOrDefault();
                string outputFolder = StorageService.GetOutputFolder(PathUtils.Combine(videoFolder, FolderNames.Clips), firstSegment?.Game);
                Directory.CreateDirectory(outputFolder);

                if (!FFmpegService.FFmpegExists())
                {
                    Log.Error($"FFmpeg executable not found at path: {FFmpegService.GetFFmpegPath()}");
                    await MessageService.SendFrontendMessage("ClipProgress", new { id, progress = -1, segments, error = "FFmpeg not found" });
                    return;
                }

                // Read per-segment audio track names and build union layout
                bool anySegmentHasMutedTracks = segments.Any(s => s.MutedAudioTracks != null && s.MutedAudioTracks.Count > 0);
                var perSegmentTrackNames = new List<List<string>?>();
                var perSegmentTrackTypes = new List<List<string>?>();
                if (Settings.Instance.ClipKeepSeparateAudioTracks || anySegmentHasMutedTracks)
                {
                    foreach (var seg in segments)
                    {
                        perSegmentTrackNames.Add(GetSourceAudioTrackNames(seg));
                        perSegmentTrackTypes.Add(GetSourceAudioTrackTypes(seg));
                    }
                }
                else
                {
                    perSegmentTrackNames.AddRange(Enumerable.Repeat<List<string>?>(null, segments.Count));
                    perSegmentTrackTypes.AddRange(Enumerable.Repeat<List<string>?>(null, segments.Count));
                }

                // Union of all track names across sources -- used to normalise every temp clip to the same stream layout
                List<string>? unionAudioLayout = Settings.Instance.ClipKeepSeparateAudioTracks
                    ? BuildUnionAudioLayout(perSegmentTrackNames)
                    : null;
                List<string>? unionAudioTrackTypes = BuildUnionAudioTrackTypes(
                    unionAudioLayout,
                    perSegmentTrackNames,
                    perSegmentTrackTypes);

                // Use the actual file path from metadata when available, fall back to reconstructed path
                List<string> inputFilePaths = segments.Select(segment =>
                {
                    if (!string.IsNullOrEmpty(segment.FilePath) && File.Exists(segment.FilePath))
                        return segment.FilePath;

                    string inputGameFolder = StorageService.SanitizeGameNameForFolder(segment.Game);
                    string inputFolderName = FolderNames.GetVideoFolderName(Enum.Parse<Content.ContentType>(segment.Type));
                    return PathUtils.Combine(videoFolder, inputFolderName, inputGameFolder, $"{segment.FileName}.mp4");
                }).ToList();

                // The join copies the encoded streams, so clips cut from different videos must share one format
                List<string> sourceVideos = inputFilePaths.Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                bool joinsVideos = !createSeparateClips && sourceVideos.Count > 1;
                List<WebcamLayer?> webcams = segments.Select(GetVisibleWebcam).ToList();
                bool streamCopyRequested = Settings.Instance.ClipStreamCopy;
                bool copyVideo = joinsVideos
                    ? (copyMatchingVideo || streamCopyRequested) && webcams.All(w => w == null) && await HaveSameStreamFormats(sourceVideos, includeAudio: false)
                    : streamCopyRequested && !createSeparateClips && webcams.All(w => w == null);
                Dictionary<string, string?> joinVideoFilters = joinsVideos && !copyVideo
                    ? await BuildJoinVideoFilters(sourceVideos)
                    : new Dictionary<string, string?>();

                var segmentIndexes = Enumerable.Range(0, segments.Count).Where(i =>
                {
                    if (File.Exists(inputFilePaths[i])) return true;
                    Log.Information($"Input video file not found: {inputFilePaths[i]}");
                    return false;
                }).ToList();
                bool concatenates = !createSeparateClips && segmentIndexes.Count > 1;
                bool[] segmentCopiesVideo = segments.Select((_, i) => copyVideo || (createSeparateClips && streamCopyRequested && webcams[i] == null)).ToArray();
                string[] tempFileNames = segments.Select(_ => PathUtils.Combine(Path.GetTempPath(), $"clip{Guid.NewGuid()}.mp4")).ToArray();
                tempClipFiles.AddRange(segmentIndexes.Select(i => tempFileNames[i]));

                double[] segmentProgress = new double[segments.Count];
                async Task ExtractSegment(int i)
                {
                    if (IsClipCancelled(id))
                    {
                        throw new OperationCanceledException();
                    }

                    var segment = segments[i];
                    double clipDuration = segment.EndTime - segment.StartTime;
                    List<string>? targetLayout = Settings.Instance.ClipKeepSeparateAudioTracks ? unionAudioLayout : null;
                    joinVideoFilters.TryGetValue(inputFilePaths[i], out string? videoFilter);

                    await ExtractClip(id, inputFilePaths[i], tempFileNames[i], segment.StartTime, segment.EndTime, perSegmentTrackNames[i], segment.MutedAudioTracks, segment.AudioTrackVolumes, targetLayout, videoFilter, joinsVideos, segmentCopiesVideo[i], webcams[i], !concatenates, progress =>
                    {
                        double currentProgress;
                        lock (segmentProgress)
                        {
                            segmentProgress[i] = Math.Min(progress, 1.0) * clipDuration;
                            currentProgress = segmentProgress.Sum() / totalDuration * 95;
                        }
                        _ = MessageService.SendFrontendMessage("ClipProgress", new { id, progress = currentProgress, segments });
                    });

                    if (!File.Exists(tempFileNames[i]))
                    {
                        Log.Error($"Failed to create temp clip file: {tempFileNames[i]}");
                        throw new Exception($"Failed to extract clip from {segment.FileName}");
                    }
                }

                // Copying is mostly ffmpeg reading the source's index, so copies run side by side; encodes would compete for the encoder
                if (segmentIndexes.All(i => segmentCopiesVideo[i]))
                {
                    using var slots = new SemaphoreSlim(MaxParallelCopies);
                    await Task.WhenAll(segmentIndexes.Select(async i =>
                    {
                        await slots.WaitAsync();
                        try
                        {
                            await ExtractSegment(i);
                        }
                        finally
                        {
                            slots.Release();
                        }
                    }));
                }
                else
                {
                    foreach (int i in segmentIndexes)
                    {
                        await ExtractSegment(i);
                    }
                }

                foreach (int i in segmentIndexes)
                {
                    extractedSegments.Add(segments[i]);
                    extractedSegmentTrackNames.Add(perSegmentTrackNames[i]);
                    extractedSegmentTrackTypes.Add(perSegmentTrackTypes[i]);
                }

                if (!tempClipFiles.Any())
                {
                    Log.Error("No valid clips were extracted.");
                    await MessageService.SendFrontendMessage("ClipProgress", new { id, progress = -1, segments, error = "No valid clips were extracted" });
                    return;
                }

                _ = MessageService.SendFrontendMessage("ClipProgress", new { id, progress = 96, segments });

                if (createSeparateClips)
                {
                    string batchTimestamp = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture);
                    for (int i = 0; i < tempClipFiles.Count; i++)
                    {
                        var segment = extractedSegments[i];
                        string segmentOutputFolder = StorageService.GetOutputFolder(PathUtils.Combine(videoFolder, FolderNames.Clips), segment.Game);
                        Directory.CreateDirectory(segmentOutputFolder);

                        string outputFileName = $"{batchTimestamp}_segment-{i + 1:000}.mp4";
                        string segmentOutputFilePath = GetUniqueOutputFilePath(PathUtils.Combine(segmentOutputFolder, outputFileName));
                        outputFilePaths.Add(segmentOutputFilePath);
                        File.Move(tempClipFiles[i], segmentOutputFilePath);
                        tempClipFiles[i] = string.Empty;

                        await EnsureFileReady(segmentOutputFilePath);
                        var segmentAudioTrackNames = Settings.Instance.ClipKeepSeparateAudioTracks
                            ? extractedSegmentTrackNames[i]
                            : null;
                        var segmentAudioTrackTypes = Settings.Instance.ClipKeepSeparateAudioTracks
                            ? extractedSegmentTrackTypes[i]
                            : null;
                        string? segmentClipId = await ContentService.CreateMetadataFile(segmentOutputFilePath, Content.ContentType.Clip, segment.Game ?? "Unknown", null, segment.Title, igdbId: segment.IgdbId, audioTrackNames: segmentAudioTrackNames, audioTrackTypes: segmentAudioTrackTypes, gameExePath: GetSourceGameExePath(segment));
                        await Task.WhenAll(
                            ContentService.CreateThumbnail(segmentOutputFilePath, Content.ContentType.Clip, segmentClipId),
                            ContentService.CreateWaveformFile(segmentOutputFilePath, Content.ContentType.Clip, segmentClipId));
                    }
                }
                else
                {
                    string outputFileName = $"{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.mp4";
                    outputFilePath = GetUniqueOutputFilePath(PathUtils.Combine(outputFolder, outputFileName));
                    outputFilePaths.Add(outputFilePath);

                    if (tempClipFiles.Count == 1)
                    {
                        File.Move(tempClipFiles[0], outputFilePath);
                        tempClipFiles.Clear();
                    }
                    else
                    {
                        concatFilePath = PathUtils.Combine(Path.GetTempPath(), $"concat_list_{Guid.NewGuid()}.txt");
                        await File.WriteAllLinesAsync(concatFilePath, tempClipFiles.Select(FFmpegService.BuildConcatListLine));

                        try
                        {
                            string mapAllArg = unionAudioLayout != null ? "-map 0 " : "";
                            string concatMetadataArgs = "";
                            // When multi-track is active, re-encode audio during concat to fix
                            // DTS misalignment between streams (different seek offsets cause
                            // slightly different AAC frame counts per stream).
                            // Video is always stream-copied.
                            string codecArg = unionAudioLayout != null
                                ? $"-c:v copy -c:a aac -b:a {Settings.Instance.ClipAudioQuality} "
                                : "-c copy ";
                            if (unionAudioLayout != null)
                            {
                                concatMetadataArgs = string.Join(" ", unionAudioLayout.Select((name, i) => $"-metadata:s:a:{i} title=\"{name}\"")) + " ";
                            }
                            // Copied segments start on the keyframe before the cut, so each can run up to MaxKeyframeSnapSeconds longer
                            double maxConcatDuration = totalDuration + tempClipFiles.Count * MaxKeyframeSnapSeconds;
                            int concatAudioTracks = unionAudioLayout?.Count ?? extractedSegmentTrackNames.Max(names => names?.Count ?? 1);
                            await RunWithReservedIndex(id, ReservedIndexArgs(maxConcatDuration, concatAudioTracks), indexArgs =>
                                FFmpegService.RunWithProgress(id,
                                    $"-y -f concat -safe 0 -i \"{concatFilePath}\" {mapAllArg}{codecArg}{concatMetadataArgs}-avoid_negative_ts make_zero {indexArgs}\"{outputFilePath}\"",
                                    totalDuration,
                                    progress => { },
                                    process =>
                                    {
                                        lock (ProcessLock)
                                        {
                                            if (!ActiveFFmpegProcesses.ContainsKey(id))
                                            {
                                                ActiveFFmpegProcesses[id] = new List<Process>();
                                            }
                                            ActiveFFmpegProcesses[id].Add(process);
                                            Log.Information($"[Clip {id}] Tracking concatenation FFmpeg process (PID: {process.Id})");
                                        }
                                    }
                                ));
                        }
                        finally
                        {
                            lock (ProcessLock)
                            {
                                ActiveFFmpegProcesses.Remove(id);
                            }
                        }
                    }
                }

                _ = MessageService.SendFrontendMessage("ClipProgress", new { id, progress = 97, segments });

                if (!createSeparateClips)
                {
                    if (!File.Exists(outputFilePath))
                    {
                        throw new Exception("Failed to create final clip file");
                    }

                    await EnsureFileReady(outputFilePath);
                }

                _ = MessageService.SendFrontendMessage("ClipProgress", new { id, progress = 98, segments });

                if (!createSeparateClips)
                {
                    string? clipId = await ContentService.CreateMetadataFile(outputFilePath!, Content.ContentType.Clip, firstSegment?.Game!, null, firstSegment?.Title, igdbId: firstSegment?.IgdbId, audioTrackNames: unionAudioLayout, audioTrackTypes: unionAudioTrackTypes, gameExePath: firstSegment != null ? GetSourceGameExePath(firstSegment) : null);
                    await Task.WhenAll(
                        ContentService.CreateThumbnail(outputFilePath!, Content.ContentType.Clip, clipId),
                        ContentService.CreateWaveformFile(outputFilePath!, Content.ContentType.Clip, clipId));
                }

                _ = MessageService.SendFrontendMessage("ClipProgress", new { id, progress = 99, segments });

                // Load silently then await the state send before progress=100 removes the loading card,
                // so the clip is on screen first (avoids a skeleton-removed-before-content flicker).
                await SettingsService.LoadContentFromFolderIntoState(sendToFrontend: false);
                await MessageService.SendStateToFrontend("Clip created");
                await MessageService.SendFrontendMessage("ClipProgress", new { id, progress = 100, segments });
            }
            catch (Exception ex)
            {
                // If the user cancelled this clip, the FFmpeg process was killed on purpose.
                // Don't surface that as an error - CancelClip already cleared the UI.
                bool wasCancelled;
                lock (ProcessLock)
                {
                    wasCancelled = CancelledClipIds.Remove(id);
                }

                if (wasCancelled)
                {
                    Log.Information($"[Clip {id}] Clip creation stopped due to user cancellation");
                }
                else
                {
                    Log.Error($"[Clip {id}] Error creating clip: {ex.Message}");
                    Log.Error($"[Clip {id}] Stack trace: {ex.StackTrace}");
                }

                // Clean up any partially created output file
                if (!string.IsNullOrEmpty(outputFilePath))
                {
                    SafeDelete(outputFilePath);
                }
                outputFilePaths.ForEach(SafeDelete);

                if (!wasCancelled)
                {
                    string cardError = ex.Message;
                    if (ex is FFmpegException ffEx)
                    {
                        cardError = FFmpegErrors.Summarize(ffEx);
                        _ = MessageService.ShowModal(
                            "Clip creation failed",
                            FFmpegErrors.DescribeForUser(ffEx),
                            "error");
                    }

                    await MessageService.SendFrontendMessage("ClipProgress", new { id, progress = -1, segments, error = cardError });
                }
            }
            finally
            {
                // Always cleanup temp files
                tempClipFiles.ForEach(SafeDelete);
                if (!string.IsNullOrEmpty(concatFilePath))
                {
                    SafeDelete(concatFilePath);
                }

                // Drop any cancellation marker for this clip in case it completed before the kill landed
                lock (ProcessLock)
                {
                    CancelledClipIds.Remove(id);
                }
            }
        }

        // Joins whole sessions into a new session by stream copy only, since re-encoding hours of video
        // would take too long. Each session's bookmarks move by the length of the sessions before it.
        public static async Task MergeSessions(List<Content> sessions)
        {
            using var work = BackgroundWork.Begin();
            int id = Guid.NewGuid().GetHashCode();
            // For the progress card's thumbnail; outputType tells the frontend it isn't a clip
            var segments = sessions.Select((session, i) => new Segment
            {
                Id = i,
                Type = session.Type.ToString(),
                ContentId = session.Id,
                EndTime = session.Duration.TotalSeconds,
                FileName = session.FileName,
                FilePath = session.FilePath,
                Game = session.Game
            }).ToList();
            Task SendProgress(double progress, string? error = null) =>
                MessageService.SendFrontendMessage("ClipProgress", new { id, progress, segments, error, outputType = "Session" });

            string? concatFilePath = null;
            string? outputFilePath = null;
            try
            {
                await SendProgress(0);
                if (!await CanMergeWithoutReencoding(sessions))
                {
                    Log.Warning($"[Clip {id}] Sessions differ in video or audio format, not merging");
                    await SendProgress(-1, "These sessions can't be merged without re-encoding");
                    return;
                }

                long neededBytes = sessions.Sum(s => new FileInfo(s.FilePath).Length);
                if (StorageService.GetContentDriveFreeBytes() is long freeBytes && freeBytes < neededBytes)
                {
                    await SendProgress(-1, "Not enough free disk space");
                    _ = MessageService.ShowModal(
                        "Merge failed",
                        $"The merged session needs about {neededBytes / 1e9:F1} GB of free space on the drive your recordings are saved to.",
                        "error");
                    return;
                }

                Content first = sessions[0];
                string outputFolder = StorageService.GetOutputFolder(PathUtils.Combine(Settings.Instance.ContentFolder, FolderNames.Sessions), first.Game);
                Directory.CreateDirectory(outputFolder);
                outputFilePath = GetUniqueOutputFilePath(PathUtils.Combine(outputFolder, $"{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.mp4"));

                concatFilePath = PathUtils.Combine(Path.GetTempPath(), $"concat_list_{Guid.NewGuid()}.txt");
                await File.WriteAllLinesAsync(concatFilePath, sessions.Select(s => FFmpegService.BuildConcatListLine(s.FilePath)));

                // The data track holds the old bookmark chapters; the merged bookmarks are embedded again below
                string trackNameArgs = string.Concat((first.AudioTrackNames ?? []).Select((name, i) =>
                    $"-metadata:s:a:{i} title=\"{name.Replace("\"", "\\\"")}\" "));
                try
                {
                    await FFmpegService.RunWithProgress(id,
                        $"-y -f concat -safe 0 -i \"{concatFilePath}\" -map 0 -map -0:d -c copy -map_chapters -1 {trackNameArgs}-avoid_negative_ts make_zero \"{outputFilePath}\"",
                        sessions.Sum(s => s.Duration.TotalSeconds),
                        progress => _ = SendProgress(Math.Min(progress, 1.0) * 95),
                        process =>
                        {
                            lock (ProcessLock)
                            {
                                ActiveFFmpegProcesses[id] = new List<Process> { process };
                            }
                        });
                }
                finally
                {
                    lock (ProcessLock)
                    {
                        ActiveFFmpegProcesses.Remove(id);
                    }
                }

                if (!File.Exists(outputFilePath))
                    throw new Exception("Failed to create the merged session");
                await EnsureFileReady(outputFilePath);
                await SendProgress(97);

                var bookmarks = new List<Bookmark>();
                var matches = new List<GameMatch>();
                TimeSpan offset = TimeSpan.Zero;
                foreach (var session in sessions)
                {
                    bookmarks.AddRange(session.Bookmarks.Select(b => new Bookmark { Type = b.Type, Subtype = b.Subtype, Time = b.Time + offset }));
                    matches.AddRange((session.Matches ?? []).Select(m => m.Shifted(offset)));
                    offset += session.Duration;
                }

                string? sessionId = await ContentService.CreateMetadataFile(outputFilePath, Content.ContentType.Session, first.Game, bookmarks, igdbId: first.IgdbId, audioTrackNames: first.AudioTrackNames, audioTrackTypes: first.AudioTrackTypes, gameExePath: first.GameExePath, matches: matches);
                await ContentService.CreateThumbnail(outputFilePath, Content.ContentType.Session, sessionId);
                await ContentService.CreateWaveformFile(outputFilePath, Content.ContentType.Session, sessionId);
                await SendProgress(99);

                await SettingsService.LoadContentFromFolderIntoState(sendToFrontend: false);
                await MessageService.SendStateToFrontend("Sessions merged");
                await SendProgress(100);
            }
            catch (Exception ex)
            {
                bool wasCancelled;
                lock (ProcessLock)
                {
                    wasCancelled = CancelledClipIds.Remove(id);
                }

                if (!string.IsNullOrEmpty(outputFilePath))
                {
                    SafeDelete(outputFilePath);
                }

                if (wasCancelled)
                {
                    Log.Information($"[Clip {id}] Session merge stopped due to user cancellation");
                    return;
                }

                Log.Error(ex, $"[Clip {id}] Error merging sessions");
                string cardError = ex.Message;
                if (ex is FFmpegException ffEx)
                {
                    cardError = FFmpegErrors.Summarize(ffEx);
                    _ = MessageService.ShowModal("Merge failed", FFmpegErrors.DescribeForUser(ffEx), "error");
                }
                await SendProgress(-1, cardError);
            }
            finally
            {
                if (!string.IsNullOrEmpty(concatFilePath))
                {
                    SafeDelete(concatFilePath);
                }
                lock (ProcessLock)
                {
                    CancelledClipIds.Remove(id);
                }
            }
        }

        public static async void CancelClip(int clipId)
        {
            Log.Information($"[Clip {clipId}] Cancel requested");

            bool wasCancelled = false;

            lock (ProcessLock)
            {
                if (ActiveFFmpegProcesses.TryGetValue(clipId, out var processes))
                {
                    // Mark as cancelled so the resulting FFmpeg failure isn't surfaced as an error
                    CancelledClipIds.Add(clipId);
                    Log.Information($"[Clip {clipId}] Found {processes.Count} active process(es) to cancel");

                    foreach (var process in processes.ToList())
                    {
                        try
                        {
                            int processId = process.Id; // Capture ID before killing

                            if (!process.HasExited)
                            {
                                Log.Information($"[Clip {clipId}] Killing FFmpeg process (PID: {processId})");
                                process.Kill(true); // Force kill the process and child processes
                                Log.Information($"[Clip {clipId}] Successfully killed process (PID: {processId})");
                            }
                            else
                            {
                                Log.Information($"[Clip {clipId}] Process (PID: {processId}) already exited");
                            }
                        }
                        catch (Exception ex)
                        {
                            Log.Error($"[Clip {clipId}] Error killing FFmpeg process: {ex.Message}");
                        }
                    }

                    ActiveFFmpegProcesses.Remove(clipId);
                    Log.Information($"[Clip {clipId}] Removed from active processes after cancellation");
                    wasCancelled = true;
                }
                else
                {
                    Log.Warning($"[Clip {clipId}] No active processes found to cancel (may have already completed)");
                }
            }

            if (wasCancelled)
            {
                await MessageService.SendFrontendMessage("ClipProgress", new { id = clipId, progress = 100, segments = new List<Segment>() });
            }
        }

        private static double? FindKeyframeAtOrBefore(double[]? keyframes, double time)
        {
            if (keyframes == null) return null;

            // Tolerates the rounding between the selection and the keyframe timestamps
            double limit = time + 0.0005;
            double? result = null;
            foreach (double keyframe in keyframes)
            {
                if (keyframe > limit) break;
                result = keyframe;
            }
            return result;
        }

        private static async Task ExtractClip(int clipId, string inputFilePath, string outputFilePath, double startTime, double endTime,
                            List<string>? audioTrackNames, List<int>? mutedAudioTracks, Dictionary<int, double>? audioTrackVolumes, List<string>? targetAudioLayout,
                            string? videoFilter, bool normalizeAudio, bool copyVideo, WebcamLayer? webcam, bool isFinalOutput, Action<double> progressCallback)
        {
            // A copied video must start on a keyframe, so the audio starts there too
            if (copyVideo && startTime > 0)
            {
                double? keyframe = FindKeyframeAtOrBefore(await Mp4BoxReader.ReadKeyframeTimesAsync(inputFilePath), startTime);
                if (keyframe.HasValue && startTime - keyframe.Value <= MaxKeyframeSnapSeconds)
                    startTime = keyframe.Value;
                else
                    copyVideo = false;
            }

            double duration = endTime - startTime;
            var settings = Settings.Instance;

            string videoCodec;
            string qualityArgs;
            string presetArgs;
            // VAAPI needs the device named before the input and frames uploaded to it; empty otherwise.
            string hwDeviceArgs = "";
            string? hwUploadFilter = null;
            if (copyVideo)
            {
                videoCodec = "copy";
                qualityArgs = "";
                presetArgs = "";
            }
            else if (settings.ClipEncoder.Equals("gpu", StringComparison.OrdinalIgnoreCase))
            {
#if !WINDOWS
                // Our Linux ffmpeg only ships VAAPI hardware encoders, regardless of GPU vendor.
                string? vaapiNode = FindVaapiRenderNode();
                if (vaapiNode != null)
                {
                    if (settings.ClipCodec.Equals("h265", StringComparison.OrdinalIgnoreCase))
                        videoCodec = "hevc_vaapi";
                    else if (settings.ClipCodec.Equals("av1", StringComparison.OrdinalIgnoreCase))
                        videoCodec = "av1_vaapi";   // only on devices with an AV1 encode block
                    else
                        videoCodec = "h264_vaapi";

                    // CQP is VAAPI's constant-quality mode; it has no -preset.
                    qualityArgs = $"-rc_mode CQP -qp {settings.ClipQualityGpu}";
                    presetArgs = "";
                    hwDeviceArgs = $"-vaapi_device {vaapiNode} ";
                    hwUploadFilter = "format=nv12,hwupload";
                }
                else
                {
                    Log.Warning("No VAAPI-capable render node found; falling back to CPU encoding for this clip");
                    videoCodec = settings.ClipCodec.Equals("h265", StringComparison.OrdinalIgnoreCase)
                        ? "libx265"
                        : "libx264";
                    qualityArgs = $"-crf {settings.ClipQualityCpu}";
                    presetArgs = $"-preset {settings.ClipPreset}";
                }
#else
                // GPU encoder uses hardware-accelerated codecs based on GPU vendor
                GpuVendor gpuVendor = DetectGpuVendor();

                switch (gpuVendor)
                {
                    case GpuVendor.Nvidia:
                        if (settings.ClipCodec.Equals("h265", StringComparison.OrdinalIgnoreCase))
                            videoCodec = "hevc_nvenc";
                        else if (settings.ClipCodec.Equals("av1", StringComparison.OrdinalIgnoreCase))
                            videoCodec = "av1_nvenc";
                        else
                            videoCodec = "h264_nvenc";

                        // NVENC uses -cq for quality control and specific presets
                        qualityArgs = $"-cq {settings.ClipQualityGpu}";
                        presetArgs = $"-preset {settings.ClipPreset}";
                        break;

                    case GpuVendor.AMD:
                        if (settings.ClipCodec.Equals("h265", StringComparison.OrdinalIgnoreCase))
                            videoCodec = "hevc_amf";
                        else if (settings.ClipCodec.Equals("av1", StringComparison.OrdinalIgnoreCase))
                            videoCodec = "av1_amf";
                        else
                            videoCodec = "h264_amf";

                        // AMF uses -rc cqp (Constant QP) rate control with -qp_i, -qp_p for quality control
                        qualityArgs = $"-rc cqp -qp_i {settings.ClipQualityGpu} -qp_p {settings.ClipQualityGpu}";
                        // "quality" is an AMF quality preset, not a usage mode
                        presetArgs = settings.ClipPreset == "quality"
                            ? "-usage transcoding -quality quality"
                            : $"-usage {settings.ClipPreset}";
                        break;

                    case GpuVendor.Intel:
                        if (settings.ClipCodec.Equals("h265", StringComparison.OrdinalIgnoreCase))
                            videoCodec = "hevc_qsv";
                        else if (settings.ClipCodec.Equals("av1", StringComparison.OrdinalIgnoreCase))
                            videoCodec = "av1_qsv";
                        else
                            videoCodec = "h264_qsv";

                        // QSV uses -global_quality for ICQ mode
                        qualityArgs = $"-global_quality {settings.ClipQualityGpu}";
                        presetArgs = $"-preset {settings.ClipPreset}";
                        break;

                    default:
                        // Fall back to CPU encoding if GPU vendor is unknown
                        Log.Warning("Unknown GPU vendor detected, falling back to CPU encoding");
                        if (settings.ClipCodec.Equals("h265", StringComparison.OrdinalIgnoreCase))
                            videoCodec = "libx265";
                        else
                            videoCodec = "libx264";

                        // CPU codecs use -crf and standard presets
                        qualityArgs = $"-crf {settings.ClipQualityCpu}";
                        presetArgs = $"-preset {settings.ClipPreset}";
                        break;
                }
#endif
            }
            else
            {
                // CPU encoder uses software codecs
                if (settings.ClipCodec.Equals("h265", StringComparison.OrdinalIgnoreCase))
                    videoCodec = "libx265";
                else
                    videoCodec = "libx264";

                // CPU codecs use -crf and standard presets
                qualityArgs = $"-crf {settings.ClipQualityCpu}";
                presetArgs = $"-preset {settings.ClipPreset}";
            }

            string fpsArg = settings.ClipFps > 0 && !copyVideo ? $"-r {settings.ClipFps}" : "";

            // Build audio mapping, filter, and metadata based on per-segment muted tracks
            string mapArgs = "";
            string metadataArgs = "";
            string filterArgs = "";
            string extraInputArgs = "";
            int extraInputCount = 0;

            if (targetAudioLayout != null && targetAudioLayout.Count > 0)
            {
                // Normalise output to the union layout so every temp clip has identical stream layout.
                // Silent (muted/missing) tracks use separate -f lavfi inputs so they are never mixed
                // with real decoded streams inside filter_complex -- mixing synthetic sources and real
                // streams in the same filtergraph causes a scheduler deadlock in FFmpeg.
                var filterParts = new List<string>();
                var mapParts = new List<string> { "-map 0:v:0" };
                var metaParts = new List<string>();
                var extraInputParts = new List<string>();
                int silenceInputIdx = 1; // lavfi inputs start at 1 (0 is the main file)

                bool sourceHasIndividualTracks = audioTrackNames != null && audioTrackNames.Count > 1;

                // Enabled individual source tracks (index > 0, not muted)
                var enabledSourceTracks = new List<int>();
                if (sourceHasIndividualTracks)
                {
                    for (int i = 1; i < audioTrackNames!.Count; i++)
                    {
                        if (mutedAudioTracks == null || !mutedAudioTracks.Contains(i))
                            enabledSourceTracks.Add(i);
                    }
                }

                // Pre-compute which individual track positions map to an enabled source stream
                var indivSourceMap = new Dictionary<int, int>(); // layout position j -> source audio index
                if (sourceHasIndividualTracks)
                {
                    for (int j = 1; j < targetAudioLayout.Count; j++)
                    {
                        int srcIdx = FindTrack(audioTrackNames!, targetAudioLayout[j], NameOccurrence(targetAudioLayout, j));
                        if (srcIdx > 0 && (mutedAudioTracks == null || !mutedAudioTracks.Contains(srcIdx)))
                            indivSourceMap[j] = srcIdx;
                    }
                }

                // Count how many times each source audio stream index is referenced
                var refCount = new Dictionary<int, int>();
                foreach (int i in enabledSourceTracks)
                {
                    refCount.TryGetValue(i, out int c);
                    refCount[i] = c + 1;
                }
                foreach (int srcIdx in indivSourceMap.Values)
                {
                    refCount.TryGetValue(srcIdx, out int c);
                    refCount[srcIdx] = c + 1;
                }

                // Build asplit filters for streams referenced more than once
                var available = new Dictionary<int, Queue<string>>();
                foreach (var (srcIdx, count) in refCount)
                {
                    if (count <= 1)
                    {
                        available[srcIdx] = new Queue<string>(new[] { $"[0:a:{srcIdx}]" });
                    }
                    else
                    {
                        var labels = Enumerable.Range(0, count).Select(k => $"[split_{srcIdx}_{k}]").ToList();
                        filterParts.Add($"[0:a:{srcIdx}]asplit={count}{string.Join("", labels)}");
                        available[srcIdx] = new Queue<string>(labels);
                    }
                }

                string durationStr = duration.ToString(CultureInfo.InvariantCulture);
                string silenceInput = $"-f lavfi -t {durationStr} -i \"anullsrc=cl=stereo:r=48000\"";
                string atrim = $"atrim=end={durationStr},asetpts=PTS-STARTPTS";

                // Position 0: Full Mix
                if (!sourceHasIndividualTracks)
                {
                    // No individual track metadata -- pass through the source's default audio
                    filterParts.Add($"[0:a:0]{atrim}[out_a0]");
                    mapParts.Add("-map \"[out_a0]\"");
                }
                else if (enabledSourceTracks.Count == 0 && mutedAudioTracks?.Contains(0) != true)
                {
                    filterParts.Add($"[0:a:0]{WithAtrim(GetVolumeFilter(audioTrackVolumes, 0), durationStr)}[out_a0]");
                    mapParts.Add("-map \"[out_a0]\"");
                }
                else if (enabledSourceTracks.Count == 0)
                {
                    extraInputParts.Add(silenceInput);
                    filterParts.Add($"[{silenceInputIdx}:a:0]{atrim}[out_a0]");
                    mapParts.Add("-map \"[out_a0]\"");
                    silenceInputIdx++;
                }
                else if (enabledSourceTracks.Count == 1)
                {
                    int trackIdx = enabledSourceTracks[0];
                    string volFilter = WithAtrim(GetVolumeFilter(audioTrackVolumes, trackIdx), durationStr);
                    filterParts.Add($"{available[trackIdx].Dequeue()}{volFilter}[out_a0]");
                    mapParts.Add("-map \"[out_a0]\"");
                }
                else
                {
                    // Apply per-track volume before mixing
                    var mixInputLabels = new List<string>();
                    foreach (int i in enabledSourceTracks)
                    {
                        double vol = GetTrackVolume(audioTrackVolumes, i);
                        string srcLabel = available[i].Dequeue();
                        if (Math.Abs(vol - 1.0) > 0.001)
                        {
                            string volLabel = $"[vol_mix_{i}]";
                            filterParts.Add($"{srcLabel}volume={vol.ToString(CultureInfo.InvariantCulture)}{volLabel}");
                            mixInputLabels.Add(volLabel);
                        }
                        else
                        {
                            mixInputLabels.Add(srcLabel);
                        }
                    }
                    string inputs = string.Join("", mixInputLabels);
                    filterParts.Add($"{inputs}amix=inputs={enabledSourceTracks.Count}:duration=longest:normalize=0,{atrim}[out_a0]");
                    mapParts.Add("-map \"[out_a0]\"");
                }
                metaParts.Add($"-metadata:s:a:0 title=\"{targetAudioLayout[0]}\"");

                // Positions 1+: individual tracks aligned by name
                for (int j = 1; j < targetAudioLayout.Count; j++)
                {
                    if (indivSourceMap.TryGetValue(j, out int srcIdx))
                    {
                        string volFilter = WithAtrim(GetVolumeFilter(audioTrackVolumes, srcIdx), durationStr);
                        filterParts.Add($"{available[srcIdx].Dequeue()}{volFilter}[out_a{j}]");
                        mapParts.Add($"-map \"[out_a{j}]\"");
                    }
                    else
                    {
                        extraInputParts.Add(silenceInput);
                        filterParts.Add($"[{silenceInputIdx}:a:0]{atrim}[out_a{j}]");
                        mapParts.Add($"-map \"[out_a{j}]\"");
                        silenceInputIdx++;
                    }
                    metaParts.Add($"-metadata:s:a:{j} title=\"{targetAudioLayout[j]}\"");
                }

                filterArgs = filterParts.Count > 0 ? $"-filter_complex \"{string.Join(";", filterParts)}\" " : "";
                extraInputArgs = extraInputParts.Count > 0 ? string.Join(" ", extraInputParts) + " " : "";
                extraInputCount = extraInputParts.Count;
                mapArgs = string.Join(" ", mapParts) + " ";
                metadataArgs = string.Join(" ", metaParts) + " ";
            }
            else
            {
                // Legacy paths (keepSeparate=false or no track metadata)
                bool hasMutedTracks = mutedAudioTracks != null && mutedAudioTracks.Count > 0 && audioTrackNames != null && audioTrackNames.Count > 1;
                bool hasVolumeChanges = audioTrackVolumes != null && audioTrackVolumes.Any(kv => Math.Abs(kv.Value - 1.0) > 0.001);
                bool needsAudioProcessing = hasMutedTracks || (hasVolumeChanges && audioTrackNames != null && audioTrackNames.Count > 1);

                if (needsAudioProcessing && audioTrackNames != null)
                {
                    var enabledTracks = new List<int>();
                    for (int i = 1; i < audioTrackNames.Count; i++)
                    {
                        if (mutedAudioTracks == null || !mutedAudioTracks.Contains(i))
                            enabledTracks.Add(i);
                    }

                    if (enabledTracks.Count > 0)
                    {
                        bool anyVolChange = enabledTracks.Any(i => Math.Abs(GetTrackVolume(audioTrackVolumes, i) - 1.0) > 0.001);

                        if (enabledTracks.Count == 1 && !anyVolChange)
                        {
                            mapArgs = $"-map 0:v:0 -map 0:a:{enabledTracks[0]} ";
                        }
                        else
                        {
                            var filterPartsList = new List<string>();
                            var mixInputLabels = new List<string>();

                            foreach (int i in enabledTracks)
                            {
                                double vol = GetTrackVolume(audioTrackVolumes, i);
                                if (Math.Abs(vol - 1.0) > 0.001)
                                {
                                    filterPartsList.Add($"[0:a:{i}]volume={vol.ToString(CultureInfo.InvariantCulture)}[vol_{i}]");
                                    mixInputLabels.Add($"[vol_{i}]");
                                }
                                else
                                {
                                    mixInputLabels.Add($"[0:a:{i}]");
                                }
                            }

                            if (enabledTracks.Count == 1)
                            {
                                // Single track with volume change
                                filterArgs = $"-filter_complex \"{string.Join(";", filterPartsList)}\" ";
                                mapArgs = $"-map 0:v:0 -map \"{mixInputLabels[0]}\" ";
                            }
                            else
                            {
                                string allInputs = string.Join("", mixInputLabels);
                                filterPartsList.Add($"{allInputs}amix=inputs={enabledTracks.Count}:duration=longest:normalize=0[mix]");
                                filterArgs = $"-filter_complex \"{string.Join(";", filterPartsList)}\" ";
                                mapArgs = "-map 0:v:0 -map \"[mix]\" ";
                            }
                        }

                        metadataArgs = "-metadata:s:a:0 title=\"Full Mix\" ";
                    }
                    else
                    {
                        double fullMixVol = mutedAudioTracks?.Contains(0) == true ? 0 : GetTrackVolume(audioTrackVolumes, 0);
                        if (Math.Abs(fullMixVol - 1.0) > 0.001)
                        {
                            filterArgs = $"-filter_complex \"[0:a:0]volume={fullMixVol.ToString(CultureInfo.InvariantCulture)}[vol_0]\" ";
                            mapArgs = "-map 0:v:0 -map \"[vol_0]\" ";
                        }
                        else
                        {
                            mapArgs = "-map 0:v:0 -map 0:a:0 ";
                        }

                        metadataArgs = "-metadata:s:a:0 title=\"Full Mix\" ";
                    }
                }
                else if (settings.ClipKeepSeparateAudioTracks && audioTrackNames != null)
                {
                    mapArgs = "-map 0:v:0 -map 0:a ";
                    for (int i = 0; i < audioTrackNames.Count; i++)
                        metadataArgs += $"-metadata:s:a:{i} title=\"{audioTrackNames[i]}\" ";
                }
            }

            // When using the union layout, force a consistent sample rate on every output audio stream.
            // Source tracks may be 44.1 kHz while the anullsrc silence inputs are 48 kHz, so without this
            // each temp clip's per-slot sample rate depends on whether the slot got real audio or silence.
            // The concat demuxer then uses the first clip's stream params for subsequent clips, playing
            // mismatched samples at the wrong rate (the reported "shrunken audio").
            // Clips joined from different videos can differ the same way, and in channel count.
            string audioRateArg = normalizeAudio ? "-ar 48000 -ac 2 " : targetAudioLayout != null ? "-ar 48000 " : "";
            string videoFilterChain = string.Join(",", new[] { videoFilter, hwUploadFilter }.Where(f => !string.IsNullOrEmpty(f)));
            string videoFilterArgs = videoFilterChain.Length > 0 ? $"-vf \"{videoFilterChain}\" " : "";

            // The webcam is drawn into the video graph, so the video moves from -vf into -filter_complex
            string webcamInputArgs = "";
            if (webcam != null && !copyVideo && await BuildWebcamOverlay(webcam, inputFilePath, startTime, duration, 1 + extraInputCount) is { } overlay)
            {
                webcamInputArgs = overlay.InputArgs;
                string videoGraph = overlay.Graph + (videoFilterChain.Length > 0 ? $",{videoFilterChain}" : "") + "[vout]";
                filterArgs = filterArgs.Length > 0
                    ? filterArgs.Replace("-filter_complex \"", $"-filter_complex \"{videoGraph};")
                    : $"-filter_complex \"{videoGraph}\" ";
                mapArgs = mapArgs.Length > 0
                    ? mapArgs.Replace("-map 0:v:0", "-map \"[vout]\"")
                    : "-map \"[vout]\" -map 0:a:0? ";
                videoFilterArgs = "";
            }
            string hwDecodeArgs = copyVideo ? "" : await BuildHwDecodeArgs(inputFilePath);
            // A temp clip that gets joined needs no index at the front, the joined file gets one
            string initialIndexArgs = isFinalOutput
                ? ReservedIndexArgs(duration, targetAudioLayout?.Count ?? audioTrackNames?.Count ?? 1)
                : "";
            string BuildArguments(string decodeArgs, string indexArgs) =>
                             $"-y {decodeArgs}{hwDeviceArgs}-ss {startTime.ToString(CultureInfo.InvariantCulture)} -t {duration.ToString(CultureInfo.InvariantCulture)} " +
                             $"-i \"{inputFilePath}\" {extraInputArgs}{webcamInputArgs}{filterArgs}{mapArgs}{videoFilterArgs}-c:v {videoCodec} {presetArgs} {qualityArgs} {fpsArg} " +
                             $"-c:a aac -b:a {settings.ClipAudioQuality} {audioRateArg}{metadataArgs}-map_chapters -1 -t {duration.ToString(CultureInfo.InvariantCulture)} {indexArgs}\"{outputFilePath}\"";
            Log.Information("Extracting clip");
            Log.Information($"FFmpeg arguments: {BuildArguments(hwDecodeArgs, initialIndexArgs)}");

            // Segments can be extracted side by side, so each removes only its own processes afterwards
            var ownProcesses = new List<Process>();
            Action<Process> trackProcess = process =>
            {
                // Track the process so it can be cancelled
                lock (ProcessLock)
                {
                    if (!ActiveFFmpegProcesses.ContainsKey(clipId))
                    {
                        ActiveFFmpegProcesses[clipId] = new List<Process>();
                    }
                    ActiveFFmpegProcesses[clipId].Add(process);
                    ownProcesses.Add(process);
                    Log.Information($"[Clip {clipId}] Tracking FFmpeg process (PID: {process.Id})");
                }
            };

            Task Run(string decodeArgs) => RunWithReservedIndex(clipId, initialIndexArgs, indexArgs =>
                FFmpegService.RunWithProgress(clipId, BuildArguments(decodeArgs, indexArgs), duration, progressCallback, trackProcess));

            try
            {
                try
                {
                    await Run(hwDecodeArgs);
                }
                catch (FFmpegException) when (hwDecodeArgs.Length > 0 && !IsClipCancelled(clipId))
                {
                    Log.Warning($"[Clip {clipId}] Hardware-accelerated decode failed, retrying with software decode");
                    await Run("");
                }
            }
            finally
            {
                // Clean up the process from tracking after completion or error
                lock (ProcessLock)
                {
                    if (ActiveFFmpegProcesses.TryGetValue(clipId, out var processes))
                    {
                        processes.RemoveAll(ownProcesses.Contains);
                        if (processes.Count == 0)
                        {
                            ActiveFFmpegProcesses.Remove(clipId);
                        }
                    }
                    Log.Information($"[Clip {clipId}] Removed from active processes");
                }
            }
        }

        // Room for the index at the front of the file, sized for up to 240 fps video, so the file needs no
        // faststart pass afterwards and the embedded metadata can be added in place
        private static string ReservedIndexArgs(double duration, int audioTracks)
        {
            long bytes = 64 * 1024 + (long)(duration * (240 * 16 + audioTracks * 50 * 8));
            return $"-moov_size {bytes} ";
        }

        private static async Task RunWithReservedIndex(int clipId, string indexArgs, Func<string, Task> run)
        {
            try
            {
                await run(indexArgs);
            }
            catch (FFmpegException ex) when (indexArgs.Contains("-moov_size") && ex.Detail?.Contains("reserved_moov_size") == true && !IsClipCancelled(clipId))
            {
                Log.Warning($"[Clip {clipId}] Reserved index space was too small, retrying with faststart");
                await run(FastStartArgs);
            }
        }

        // dav1d ignores -hwaccel, so AV1 sources need ffmpeg's hwaccel-only native decoder forced.
        // If the GPU can't decode AV1 this fails hard; the caller retries with software decode.
        private static async Task<string> BuildHwDecodeArgs(string inputFilePath)
        {
#if WINDOWS
            string? sourceCodec = await FFmpegService.DetectVideoCodec(inputFilePath);
            if (string.Equals(sourceCodec, "av1", StringComparison.OrdinalIgnoreCase))
            {
                return DetectGpuVendor() switch
                {
                    GpuVendor.Nvidia => "-hwaccel cuda -c:v av1 ",
                    GpuVendor.AMD or GpuVendor.Intel => "-hwaccel d3d11va -c:v av1 ",
                    _ => "",
                };
            }
            return "-hwaccel auto ";
#else
            await Task.CompletedTask;
            return "-hwaccel auto ";
#endif
        }

        private static bool IsClipCancelled(int clipId)
        {
            lock (ProcessLock)
            {
                return CancelledClipIds.Contains(clipId);
            }
        }

        /// <summary>
        /// Whether merging these whole videos can skip re-encoding. Sessions are copied entirely, so
        /// their audio tracks must match as well; other videos only copy their video.
        /// </summary>
        public static async Task<bool> CanMergeWithoutReencoding(List<Content> contents)
        {
            List<string> paths = contents.Select(c => c.FilePath).ToList();
            if (contents.Count < 2) return false;
            if (contents.Any(c => c.Type != Content.ContentType.Session))
                return await HaveSameStreamFormats(paths, includeAudio: false);

            // Tracks are matched by device name everywhere else, so a different device is a different track
            List<string> firstTrackNames = contents[0].AudioTrackNames ?? [];
            return contents.All(c => (c.AudioTrackNames ?? []).SequenceEqual(firstTrackNames, StringComparer.OrdinalIgnoreCase))
                && await HaveSameStreamFormats(paths, includeAudio: true);
        }

        // Copied streams are decoded with the first file's headers, so they must match byte for byte
        private static async Task<bool> HaveSameStreamFormats(List<string> inputFilePaths, bool includeAudio)
        {
            StreamFormats? first = null;
            foreach (string inputFilePath in inputFilePaths)
            {
                StreamFormats? formats = await GetStreamFormats(inputFilePath);
                if (formats == null) return false;
                first ??= formats;
                if (!formats.Video.SequenceEqual(first.Video) || (includeAudio && !formats.Audio.SequenceEqual(first.Audio)))
                    return false;
            }
            return first != null;
        }

        private static async Task<StreamFormats?> GetStreamFormats(string filePath)
        {
            string key;
            try
            {
                var info = new FileInfo(filePath);
                key = $"{filePath}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
            }
            catch (Exception)
            {
                return null;
            }

            if (StreamFormatsCache.TryGetValue(key, out StreamFormats? cached))
                return cached;

            StreamFormats? formats = await Mp4BoxReader.ReadStreamFormatsAsync(filePath);
            StreamFormatsCache[key] = formats;
            return formats;
        }

        // Scales every video to the largest size, and tone maps HDR ones when they're mixed with SDR
        private static async Task<Dictionary<string, string?>> BuildJoinVideoFilters(List<string> inputFilePaths)
        {
            var formats = new Dictionary<string, (int Width, int Height, bool IsHdr)?>(StringComparer.OrdinalIgnoreCase);
            foreach (string inputFilePath in inputFilePaths)
            {
                formats[inputFilePath] = await FFmpegService.GetVideoFormat(inputFilePath);
            }

            var filters = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            var known = formats.Values.Where(f => f.HasValue).Select(f => f!.Value).ToList();
            if (known.Count == 0) return filters;

            var largest = known.MaxBy(f => f.Width * f.Height);
            bool sameSize = known.Count == formats.Count && known.All(f => f.Width == largest.Width && f.Height == largest.Height);
            bool mixedHdr = known.Any(f => f.IsHdr) && known.Any(f => !f.IsHdr);

            foreach (var (inputFilePath, format) in formats)
            {
                var parts = new List<string>();
                if (mixedHdr && format?.IsHdr == true)
                    parts.Add(FFmpegService.BuildHdrToSdrFilter());
                if (!sameSize)
                    parts.Add($"scale={largest.Width}:{largest.Height}:force_original_aspect_ratio=decrease:force_divisible_by=2," +
                              $"pad={largest.Width}:{largest.Height}:-1:-1,setsar=1");
                filters[inputFilePath] = parts.Count > 0 ? string.Join(",", parts) : null;
            }
            return filters;
        }

        private static List<string>? BuildUnionAudioLayout(List<List<string>?> perSegmentTrackNames)
        {
            var union = new List<string> { "Full Mix" };
            foreach (var trackNames in perSegmentTrackNames)
            {
                if (trackNames == null) continue;
                for (int i = 1; i < trackNames.Count; i++)
                {
                    if (FindTrack(union, trackNames[i], NameOccurrence(trackNames, i)) < 0)
                        union.Add(trackNames[i]);
                }
            }
            return union.Count > 1 ? union : null;
        }

        // Names can repeat (default mic and speakers are both "Default Device"), so tracks match by name and occurrence
        private static int NameOccurrence(List<string> trackNames, int index)
        {
            int occurrence = 0;
            for (int i = 1; i < index; i++)
            {
                if (string.Equals(trackNames[i], trackNames[index], StringComparison.OrdinalIgnoreCase))
                    occurrence++;
            }
            return occurrence;
        }

        // Skips the full mix at index 0
        private static int FindTrack(List<string> trackNames, string name, int occurrence)
        {
            for (int i = 1; i < trackNames.Count; i++)
            {
                if (!string.Equals(trackNames[i], name, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (occurrence == 0)
                    return i;
                occurrence--;
            }
            return -1;
        }

        private static List<string>? BuildUnionAudioTrackTypes(List<string>? unionNames, List<List<string>?> sourceNames, List<List<string>?> sourceTypes)
        {
            if (unionNames == null) return null;

            var unionTypes = new List<string>(unionNames.Count) { "mix" };
            for (int unionIndex = 1; unionIndex < unionNames.Count; unionIndex++)
            {
                int occurrence = NameOccurrence(unionNames, unionIndex);
                string? type = null;
                for (int sourceIndex = 0; sourceIndex < sourceNames.Count; sourceIndex++)
                {
                    int trackIndex = sourceNames[sourceIndex] is { } names ? FindTrack(names, unionNames[unionIndex], occurrence) : -1;
                    if (trackIndex >= 0 && sourceTypes[sourceIndex] != null && trackIndex < sourceTypes[sourceIndex]!.Count)
                    {
                        type = sourceTypes[sourceIndex]![trackIndex];
                        break;
                    }
                }

                // Legacy recordings do not have type metadata. Avoid showing a misleading icon
                // on their exported clips when the source type cannot be established.
                if (type == null) return null;
                unionTypes.Add(type);
            }
            return unionTypes;
        }

        // Library content plus the session being recorded, when it was opened
        private static IEnumerable<Content> SourceContent() =>
            MessageService.LiveContent is Content live ? AppState.Instance.Content.Append(live) : AppState.Instance.Content;

        private static List<string>? GetSourceAudioTrackNames(Segment segment)
        {
            try
            {
                var contentType = Enum.Parse<Content.ContentType>(segment.Type);
                var source = SourceContent().FirstOrDefault(c =>
                    c.Type == contentType &&
                    (!string.IsNullOrEmpty(segment.FilePath)
                        ? string.Equals(PathUtils.Normalize(c.FilePath), PathUtils.Normalize(segment.FilePath), StringComparison.OrdinalIgnoreCase)
                        : string.Equals(c.FileName, segment.FileName, StringComparison.OrdinalIgnoreCase)));

                if (source?.AudioTrackNames != null && source.AudioTrackNames.Count > 1)
                {
                    return source.AudioTrackNames;
                }
            }
            catch (Exception ex)
            {
                Log.Warning($"Failed to read source audio track names: {ex.Message}");
            }

            return null;
        }

        private static List<string>? GetSourceAudioTrackTypes(Segment segment)
        {
            try
            {
                var contentType = Enum.Parse<Content.ContentType>(segment.Type);
                var source = SourceContent().FirstOrDefault(c =>
                    c.Type == contentType &&
                    (!string.IsNullOrEmpty(segment.FilePath)
                        ? string.Equals(PathUtils.Normalize(c.FilePath), PathUtils.Normalize(segment.FilePath), StringComparison.OrdinalIgnoreCase)
                        : string.Equals(c.FileName, segment.FileName, StringComparison.OrdinalIgnoreCase)));

                if (source?.AudioTrackTypes != null && source.AudioTrackTypes.Count > 1)
                    return source.AudioTrackTypes;
            }
            catch (Exception ex)
            {
                Log.Warning($"Failed to read source audio track types: {ex.Message}");
            }

            return null;
        }

        private static string? GetSourceGameExePath(Segment segment)
        {
            try
            {
                var contentType = Enum.Parse<Content.ContentType>(segment.Type);
                var source = SourceContent().FirstOrDefault(c =>
                    c.Type == contentType &&
                    (!string.IsNullOrEmpty(segment.FilePath)
                        ? string.Equals(PathUtils.Normalize(c.FilePath), PathUtils.Normalize(segment.FilePath), StringComparison.OrdinalIgnoreCase)
                        : string.Equals(c.FileName, segment.FileName, StringComparison.OrdinalIgnoreCase)));

                return source?.GameExePath;
            }
            catch (Exception ex)
            {
                Log.Warning($"Failed to read source game exe path: {ex.Message}");
                return null;
            }
        }

        private static WebcamLayer? GetVisibleWebcam(Segment segment)
        {
            try
            {
                var contentType = Enum.Parse<Content.ContentType>(segment.Type);
                var webcam = SourceContent().FirstOrDefault(c =>
                    c.Type == contentType &&
                    (!string.IsNullOrEmpty(segment.FilePath)
                        ? string.Equals(PathUtils.Normalize(c.FilePath), PathUtils.Normalize(segment.FilePath), StringComparison.OrdinalIgnoreCase)
                        : string.Equals(c.FileName, segment.FileName, StringComparison.OrdinalIgnoreCase)))?.Webcam;

                return webcam != null && !webcam.Hidden && File.Exists(webcam.FilePath) ? webcam : null;
            }
            catch (Exception ex)
            {
                Log.Warning($"Failed to read the source webcam layer: {ex.Message}");
                return null;
            }
        }

        // Scales the webcam into its 16:9 box (the same placement as the editor) and overlays it
        private static async Task<(string InputArgs, string Graph)?> BuildWebcamOverlay(WebcamLayer webcam, string inputFilePath, double startTime, double duration, int inputIndex)
        {
            if (await FFmpegService.GetVideoFormat(inputFilePath) is not { } format)
                return null;

            static int Even(double value) => Math.Max(2, (int)Math.Round(value / 2) * 2);
            // One global layout, the same one the editor shows
            var settings = Settings.Instance;
            int width = Even(format.Width * Math.Clamp(settings.WebcamSize, 5, 50) / 100.0);
            int height = Even(Math.Min(width * 9 / 16.0, format.Height));
            int x = (int)Math.Clamp(Math.Round(format.Width * settings.WebcamX / 100), 0, format.Width - width);
            int y = (int)Math.Clamp(Math.Round(format.Height * settings.WebcamY / 100), 0, format.Height - height);

            // A webcam that starts after the clip does is delayed to its place
            double webcamStart = startTime - webcam.Offset;
            double delay = Math.Max(0, -webcamStart);
            string inputArgs = $"-ss {Math.Max(0, webcamStart).ToString(CultureInfo.InvariantCulture)} -t {duration.ToString(CultureInfo.InvariantCulture)} -i \"{webcam.FilePath}\" ";
            // Rounded corners, radius 6% of the height (matches the editor)
            int r = Math.Max(1, (int)Math.Round(height * 0.06));
            string corners = $"format=yuva420p,geq=lum='p(X,Y)':cb='p(X,Y)':cr='p(X,Y)':a='if(gt(pow(max(max({r}-X,X-(W-1-{r})),0),2)+pow(max(max({r}-Y,Y-(H-1-{r})),0),2),{r}*{r}),0,255)',";
            string graph = $"[{inputIndex}:v:0]scale={width}:{height}:force_original_aspect_ratio=increase,crop={width}:{height},setsar=1,{corners}" +
                           $"setpts=PTS-STARTPTS+{delay.ToString(CultureInfo.InvariantCulture)}/TB[cam];" +
                           $"[0:v:0][cam]overlay={x}:{y}:eof_action=pass:format=auto";
            return (inputArgs, graph);
        }

        private static void SafeDelete(string path)
        {
            try { File.Delete(path); }
            catch (Exception ex) { Log.Information($"Error deleting file {path}: {ex.Message}"); }
        }

        private static string GetUniqueOutputFilePath(string filePath)
        {
            if (!File.Exists(filePath))
                return filePath;

            string directory = Path.GetDirectoryName(filePath) ?? string.Empty;
            string fileName = Path.GetFileNameWithoutExtension(filePath);
            string extension = Path.GetExtension(filePath);

            for (int i = 1; ; i++)
            {
                string candidate = PathUtils.Combine(directory, $"{fileName}_{i}{extension}");
                if (!File.Exists(candidate))
                    return candidate;
            }
        }

        private static string WithAtrim(string filterChain, string durationStr)
        {
            if (filterChain == "acopy")
                return $"atrim=end={durationStr},asetpts=PTS-STARTPTS";
            return $"{filterChain},atrim=end={durationStr},asetpts=PTS-STARTPTS";
        }

        private static double GetTrackVolume(Dictionary<int, double>? audioTrackVolumes, int trackIndex)
        {
            if (audioTrackVolumes != null && audioTrackVolumes.TryGetValue(trackIndex, out double vol))
                return Math.Max(0, Math.Min(1, vol));
            return 1.0;
        }

        private static string GetVolumeFilter(Dictionary<int, double>? audioTrackVolumes, int trackIndex)
        {
            double vol = GetTrackVolume(audioTrackVolumes, trackIndex);
            if (Math.Abs(vol - 1.0) > 0.001)
                return $"volume={vol.ToString(CultureInfo.InvariantCulture)}";
            return "acopy";
        }
    }
}
