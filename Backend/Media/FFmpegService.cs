using Serilog;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Segra.Backend.Media
{
    public class FFmpegException : Exception
    {
        public int ExitCode { get; }
        public string? Detail { get; }

        public FFmpegException(int exitCode, string? detail = null)
            : base($"FFmpeg process exited with non-zero exit code: {exitCode}")
        {
            ExitCode = exitCode;
            Detail = detail;
        }
    }

    // Keeps the lines that explain a failure from ffmpeg run with -loglevel level+info.
    // A hardware encoder logs why it can't run as warnings, so those are kept when that encoder also failed.
    internal sealed class FFmpegErrorCollector
    {
        private const int MaxLines = 2;
        private static readonly Regex _levelLineRegex = new(
            @"^(?:\[([^\]@]+?)(?: @ [^\]]*)?\] )?(?:\[[^\]]+\] )*\[(warning|error|fatal)\] (.+)$",
            RegexOptions.Compiled);
        private static readonly Regex _hardwareEncoderRegex = new(@"^\w+_(nvenc|amf|qsv|vaapi)$", RegexOptions.Compiled);

        private readonly List<(string Context, string Message)> _errors = [];
        private readonly List<(string Context, string Message)> _encoderWarnings = [];

        public void Add(string line)
        {
            var match = _levelLineRegex.Match(line);
            if (!match.Success) return;

            string context = match.Groups[1].Value;
            string message = match.Groups[3].Value.Trim();
            if (match.Groups[2].Value == "warning")
            {
                if (_hardwareEncoderRegex.IsMatch(context) && _encoderWarnings.Count < 4 && !_encoderWarnings.Any(w => w.Message == message))
                    _encoderWarnings.Add((context, message));
            }
            else if (_errors.Count < MaxLines && !_errors.Any(e => e.Message == message))
            {
                _errors.Add((context, message));
            }
        }

        public string? Detail
        {
            get
            {
                var failedContexts = _errors.Select(e => e.Context).ToHashSet();
                var lines = _encoderWarnings
                    .Where(w => failedContexts.Contains(w.Context))
                    .Concat(_errors)
                    .Select(l => l.Message)
                    .Distinct()
                    .Take(MaxLines)
                    .ToList();
                return lines.Count > 0 ? string.Join("\n", lines) : null;
            }
        }
    }

    public static class FFmpegErrors
    {
        // FFmpeg-specific AVERROR constants from libavutil/error.h.
        // FFERRTAG packs four bytes: -(a | b<<8 | c<<16 | d<<24).
        public const int AVERROR_BSF_NOT_FOUND = -(0xF8 | ('B' << 8) | ('S' << 16) | ('F' << 24));
        public const int AVERROR_BUG = -('B' | ('U' << 8) | ('G' << 16) | ('!' << 24));
        public const int AVERROR_BUFFER_TOO_SMALL = -('B' | ('U' << 8) | ('F' << 16) | ('S' << 24));
        public const int AVERROR_DECODER_NOT_FOUND = -(0xF8 | ('D' << 8) | ('E' << 16) | ('C' << 24));
        public const int AVERROR_DEMUXER_NOT_FOUND = -(0xF8 | ('D' << 8) | ('E' << 16) | ('M' << 24));
        public const int AVERROR_ENCODER_NOT_FOUND = -(0xF8 | ('E' << 8) | ('N' << 16) | ('C' << 24));
        public const int AVERROR_EOF = -('E' | ('O' << 8) | ('F' << 16) | (' ' << 24));
        public const int AVERROR_EXIT = -('E' | ('X' << 8) | ('I' << 16) | ('T' << 24));
        public const int AVERROR_EXTERNAL = -('E' | ('X' << 8) | ('T' << 16) | (' ' << 24));
        public const int AVERROR_FILTER_NOT_FOUND = -(0xF8 | ('F' << 8) | ('I' << 16) | ('L' << 24));
        public const int AVERROR_INVALIDDATA = -('I' | ('N' << 8) | ('D' << 16) | ('A' << 24));
        public const int AVERROR_MUXER_NOT_FOUND = -(0xF8 | ('M' << 8) | ('U' << 16) | ('X' << 24));
        public const int AVERROR_OPTION_NOT_FOUND = -(0xF8 | ('O' << 8) | ('P' << 16) | ('T' << 24));
        public const int AVERROR_PATCHWELCOME = -('P' | ('A' << 8) | ('W' << 16) | ('E' << 24));
        public const int AVERROR_PROTOCOL_NOT_FOUND = -(0xF8 | ('P' << 8) | ('R' << 16) | ('O' << 24));
        public const int AVERROR_STREAM_NOT_FOUND = -(0xF8 | ('S' << 8) | ('T' << 16) | ('R' << 24));
        public const int AVERROR_BUG2 = -('B' | ('U' << 8) | ('G' << 16) | (' ' << 24));
        public const int AVERROR_UNKNOWN = -('U' | ('N' << 8) | ('K' << 16) | ('N' << 24));
        public const int AVERROR_EXPERIMENTAL = -0x2BB2AFA8;
        public const int AVERROR_INPUT_CHANGED = -0x636E6701;
        public const int AVERROR_OUTPUT_CHANGED = -0x636E6702;
        public const int AVERROR_HTTP_BAD_REQUEST = -(0xF8 | ('4' << 8) | ('0' << 16) | ('0' << 24));
        public const int AVERROR_HTTP_UNAUTHORIZED = -(0xF8 | ('4' << 8) | ('0' << 16) | ('1' << 24));
        public const int AVERROR_HTTP_FORBIDDEN = -(0xF8 | ('4' << 8) | ('0' << 16) | ('3' << 24));
        public const int AVERROR_HTTP_NOT_FOUND = -(0xF8 | ('4' << 8) | ('0' << 16) | ('4' << 24));
        public const int AVERROR_HTTP_TOO_MANY_REQUESTS = -(0xF8 | ('4' << 8) | ('2' << 16) | ('9' << 24));
        public const int AVERROR_HTTP_OTHER_4XX = -(0xF8 | ('4' << 8) | ('X' << 16) | ('X' << 24));
        public const int AVERROR_HTTP_SERVER_ERROR = -(0xF8 | ('5' << 8) | ('X' << 16) | ('X' << 24));

        private const string BugReportSuffix =
            "\n\nThis is likely a bug. Please report it on our Discord or on GitHub:\nhttps://github.com/Segergren/Segra/issues";

        public static (string Message, bool LikelyBug) Describe(int exitCode)
        {
            return exitCode switch
            {
                // POSIX errno (AVERROR(errno) = -errno)
                -1 => ("Segra was not permitted to perform the operation.", false),
                -2 => ("A required file could not be found. It may have been moved or deleted while the operation was running.", false),
                -5 => ("A read or write error occurred while accessing your drive.", false),
                -11 => ("The system was temporarily busy. Please try again in a moment.", false),
                -12 => ("Segra ran out of memory while processing the video.", false),
                -13 => ("Access to a file was denied. It may be locked by another program (e.g. antivirus or a video player).", false),
                -16 => ("A file could not be accessed because it is currently in use by another program.", false),
                -17 => ("An existing file was in the way and could not be replaced.", false),
                -22 => ("The video could not be processed. The source file may be corrupted or in an unsupported format.", false),
                -24 => ("Too many files are open. Please restart Segra and try again.", false),
                -28 => ("Ran out of disk space while writing temporary files. Free up space on your system drive (C:) and try again.", false),
                -30 => ("The output destination is read-only and cannot be written to.", false),
                -32 => ("The video processing tool was closed unexpectedly before finishing.", false),
                -40 => ("The selected encoder is not supported on this system.", false),

                // FFmpeg-specific
                AVERROR_INVALIDDATA => ("The source video appears to be corrupted or in an unexpected format.", false),
                AVERROR_EOF => ("The source video ended sooner than expected.", false),
                AVERROR_EXIT => ("The operation was cancelled before it could finish.", false),
                AVERROR_BUG or AVERROR_BUG2 => ("The video processing tool reported an internal bug.", true),
                AVERROR_UNKNOWN => ("An unknown error occurred while processing the video.", true),
                AVERROR_EXTERNAL => ("An error occurred in a component used by the video processor.", true),
                AVERROR_BUFFER_TOO_SMALL => ("The video data did not fit into an internal buffer.", true),
                AVERROR_BSF_NOT_FOUND => ("A bitstream filter required for this operation is missing.", true),
                AVERROR_DECODER_NOT_FOUND => ("A video decoder required for this file is missing.", true),
                AVERROR_ENCODER_NOT_FOUND => ("A video encoder required for the output is missing.", true),
                AVERROR_MUXER_NOT_FOUND => ("A component required to produce the output format is missing.", true),
                AVERROR_DEMUXER_NOT_FOUND => ("A component required to read the input format is missing.", true),
                AVERROR_PROTOCOL_NOT_FOUND => ("A protocol handler required for this operation is missing.", true),
                AVERROR_FILTER_NOT_FOUND => ("A filter required for this operation is missing.", true),
                AVERROR_STREAM_NOT_FOUND => ("An expected video or audio stream was missing from the source file.", true),
                AVERROR_OPTION_NOT_FOUND => ("An invalid option was passed to the video processor.", true),
                AVERROR_PATCHWELCOME => ("This feature is not yet supported by the video processor.", true),
                AVERROR_INPUT_CHANGED => ("The input changed unexpectedly during processing.", true),
                AVERROR_OUTPUT_CHANGED => ("The output changed unexpectedly during processing.", true),
                AVERROR_EXPERIMENTAL => ("This file needs an experimental codec that is not enabled.", true),

                // HTTP (rare in this app, but cheap to cover)
                AVERROR_HTTP_BAD_REQUEST => ("The remote server rejected the request (HTTP 400).", false),
                AVERROR_HTTP_UNAUTHORIZED => ("The remote server requires authentication (HTTP 401).", false),
                AVERROR_HTTP_FORBIDDEN => ("The remote server denied access (HTTP 403).", false),
                AVERROR_HTTP_NOT_FOUND => ("The remote resource was not found (HTTP 404).", false),
                AVERROR_HTTP_TOO_MANY_REQUESTS => ("The remote server is rate-limiting requests (HTTP 429).", false),
                AVERROR_HTTP_OTHER_4XX => ("The remote server returned a client error (HTTP 4xx).", false),
                AVERROR_HTTP_SERVER_ERROR => ("The remote server returned a server error (HTTP 5xx).", false),

                _ => ($"Video processing failed unexpectedly (code {exitCode}).", true),
            };
        }

        public static string DescribeForUser(int exitCode)
        {
            var (message, likelyBug) = Describe(exitCode);
            return likelyBug ? message + BugReportSuffix : message;
        }

        // FFmpeg's own error lines when it printed any, otherwise a description of the exit code.
        public static string DescribeForUser(FFmpegException ex) => ex.Detail ?? DescribeForUser(ex.ExitCode);

        public static string Summarize(FFmpegException ex) => ex.Detail?.Split('\n')[0] ?? Describe(ex.ExitCode).Message;
    }

    public static class FFmpegService
    {
#if WINDOWS
        private const string FFmpegExecutable = "ffmpeg.exe";
#else
        private const string FFmpegExecutable = "ffmpeg";
#endif

        /// <summary>
        /// Gets the path to the ffmpeg executable.
        /// </summary>
        public static string GetFFmpegPath()
        {
#if !WINDOWS
            // Prefer a bundled ./ffmpeg next to the app (resolved to an absolute path, since a bare
            // name is looked up on PATH, not the working directory); otherwise resolve via PATH.
            string bundled = Path.Combine(AppContext.BaseDirectory, FFmpegExecutable);
            return File.Exists(bundled) ? bundled : "ffmpeg";
#else
            return FFmpegExecutable;
#endif
        }

        /// <summary>
        /// Builds a single line for an FFmpeg concat-demuxer list file. The demuxer treats text
        /// inside single quotes literally (backslash is not an escape character there), so paths are
        /// normalized to forward slashes and embedded single quotes are written as the '\'' sequence.
        /// </summary>
        public static string BuildConcatListLine(string filePath)
        {
            string escaped = filePath.Replace("\\", "/").Replace("'", "'\\''");
            return $"file '{escaped}'";
        }

        /// <summary>
        /// Checks if ffmpeg executable exists
        /// </summary>
        public static bool FFmpegExists()
        {
#if !WINDOWS
            if (File.Exists(Path.Combine(AppContext.BaseDirectory, FFmpegExecutable)))
                return true;
            // On Linux ffmpeg is typically on PATH rather than bundled in the app directory.
            return IsOnPath("ffmpeg");
#else
            return File.Exists(FFmpegExecutable);
#endif
        }

#if !WINDOWS
        private static bool IsOnPath(string executable)
        {
            try
            {
                string? pathEnv = Environment.GetEnvironmentVariable("PATH");
                if (string.IsNullOrEmpty(pathEnv)) return false;
                foreach (var dir in pathEnv.Split(':', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (File.Exists(Path.Combine(dir, executable)))
                        return true;
                }
            }
            catch { /* ignore */ }
            return false;
        }
#endif

        /// <summary>
        /// Returns the codec name of the first video stream (e.g. "av1", "h264"), or null if it cannot be determined.
        /// </summary>
        public static async Task<string?> DetectVideoCodec(string filePath)
        {
            // Reading the MP4 index is much faster than starting ffmpeg
            if ((await Mp4BoxReader.ReadVideoInfoAsync(filePath))?.Codec is { } codec)
                return codec;

            try
            {
                var processStartInfo = new ProcessStartInfo
                {
                    FileName = GetFFmpegPath(),
                    Arguments = $"-hide_banner -i \"{filePath}\"",
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };

                using var process = Process.Start(processStartInfo);
                if (process == null) return null;

                var stderrTask = process.StandardError.ReadToEndAsync();
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                try
                {
                    await process.WaitForExitAsync(cts.Token);
                }
                catch (OperationCanceledException)
                {
                    try { process.Kill(); } catch { /* ignore */ }
                    return null;
                }

                string stderr = await stderrTask;
                var match = Regex.Match(stderr, @"Stream #\d+:\d+.*?Video: (\w+)");
                return match.Success ? match.Groups[1].Value.ToLowerInvariant() : null;
            }
            catch (Exception ex)
            {
                Log.Warning($"Failed to detect video codec for {filePath}: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Runs ffmpeg with progress tracking and callbacks
        /// </summary>
        public static async Task RunWithProgress(
            int processId,
            string arguments,
            double? totalDuration,
            Action<double> progressCallback,
            Action<Process>? onProcessStarted = null)
        {
            if (!FFmpegExists())
            {
                throw new FileNotFoundException($"FFmpeg executable not found at: {FFmpegExecutable}");
            }

            arguments = "-loglevel level+info " + arguments;
            var errors = new FFmpegErrorCollector();

            Log.Information($"[Process {processId}] Starting FFmpeg");
            Log.Information($"[Process {processId}] FFmpeg path: {FFmpegExecutable}");
            Log.Information($"[Process {processId}] FFmpeg arguments: {arguments}");

            var processStartInfo = new ProcessStartInfo
            {
                FileName = FFmpegExecutable,
                Arguments = arguments,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            using (var process = new Process { StartInfo = processStartInfo })
            {
                // Handle standard output (non-blocking)
                process.OutputDataReceived += (sender, e) =>
                {
                    if (!string.IsNullOrEmpty(e.Data))
                    {
                        Log.Information($"[Process {processId}] FFmpeg stdout: {e.Data}");
                    }
                };

                // Handle standard error (non-blocking)
                process.ErrorDataReceived += (sender, e) =>
                {
                    if (string.IsNullOrEmpty(e.Data)) return;

                    Log.Information($"[Process {processId}] FFmpeg stderr: {e.Data}");
                    errors.Add(e.Data);

                    try
                    {
                        if (totalDuration.HasValue)
                        {
                            var timeMatch = Regex.Match(e.Data, @"time=(\d+:\d+:\d+\.\d+)");
                            if (timeMatch.Success)
                            {
                                var ts = TimeSpan.Parse(timeMatch.Groups[1].Value, CultureInfo.InvariantCulture);
                                var progress = ts.TotalSeconds / totalDuration.Value;
                                progressCallback?.Invoke(progress);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Warning($"[Process {processId}] Failed to parse FFmpeg progress: {ex.Message}");
                    }
                };

                try
                {
                    process.Start();
                    Log.Information($"[Process {processId}] FFmpeg process started (PID: {process.Id})");

                    // Notify caller that process has started (for tracking)
                    onProcessStarted?.Invoke(process);

                    // Begin async reading of both streams to prevent buffer blocking
                    process.BeginOutputReadLine();
                    process.BeginErrorReadLine();

                    await process.WaitForExitAsync();

                    Log.Information($"[Process {processId}] FFmpeg process completed with exit code: {process.ExitCode}");

                    if (process.ExitCode != 0)
                    {
                        throw new FFmpegException(process.ExitCode, errors.Detail);
                    }
                }
                catch (Exception ex)
                {
                    Log.Error($"[Process {processId}] Error in FFmpeg process: {ex.Message}");
                    Log.Error($"[Process {processId}] Stack trace: {ex.StackTrace}");
                    throw;
                }
            }
        }

        /// <summary>
        /// Runs ffmpeg without progress tracking (simple execution)
        /// </summary>
        public static async Task RunSimple(IEnumerable<string> arguments)
        {
            if (!FFmpegExists())
            {
                throw new FileNotFoundException($"FFmpeg executable not found at: {FFmpegExecutable}");
            }

            var processStartInfo = new ProcessStartInfo
            {
                FileName = FFmpegExecutable,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            processStartInfo.ArgumentList.Add("-loglevel");
            processStartInfo.ArgumentList.Add("level+info");
            foreach (var arg in arguments)
            {
                processStartInfo.ArgumentList.Add(arg);
            }

            Log.Information("Running simple ffmpeg with arguments: {Arguments}", string.Join(" ", processStartInfo.ArgumentList));

            var errors = new FFmpegErrorCollector();
            using (var process = new Process { StartInfo = processStartInfo })
            {
                try
                {
                    // Attach event handlers before starting
                    process.OutputDataReceived += (sender, e) => { };
                    process.ErrorDataReceived += (sender, e) =>
                    {
                        if (!string.IsNullOrEmpty(e.Data)) errors.Add(e.Data);
                    };

                    process.Start();

                    // Begin async reading to prevent buffer deadlock
                    process.BeginOutputReadLine();
                    process.BeginErrorReadLine();

                    await process.WaitForExitAsync();

                    Log.Information($"FFmpeg process completed with exit code: {process.ExitCode}");

                    if (process.ExitCode != 0)
                    {
                        throw new FFmpegException(process.ExitCode, errors.Detail);
                    }
                }
                catch (Exception ex)
                {
                    Log.Error($"Error in FFmpeg process: {ex.Message}");
                    if (ex is FFmpegException { Detail: not null } ffEx)
                        Log.Error($"FFmpeg error: {ffEx.Detail}");
                    throw;
                }
            }
        }

        /// <summary>
        /// Runs ffmpeg and returns stdout as byte array (useful for piping images)
        /// </summary>
        public static async Task<byte[]> RunAndCaptureOutput(IEnumerable<string> arguments)
        {
            if (!FFmpegExists())
            {
                throw new FileNotFoundException($"FFmpeg executable not found at: {FFmpegExecutable}");
            }

            var processInfo = new ProcessStartInfo
            {
                FileName = FFmpegExecutable,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            foreach (var arg in arguments)
            {
                processInfo.ArgumentList.Add(arg);
            }

            using (var ffmpegProcess = new Process { StartInfo = processInfo })
            {
                ffmpegProcess.Start();

                // Read streams concurrently to prevent deadlocks from full buffers, using BaseStream for raw binary
                using var ms = new MemoryStream();
                var stdoutTask = ffmpegProcess.StandardOutput.BaseStream.CopyToAsync(ms);
                var stderrTask = ffmpegProcess.StandardError.ReadToEndAsync();

                await Task.WhenAll(stdoutTask, stderrTask);
                await ffmpegProcess.WaitForExitAsync();

                string ffmpegStdErr = stderrTask.Result;

                if (ffmpegProcess.ExitCode != 0)
                {
                    Log.Error("FFmpeg error (exit={ExitCode}). Stderr={StdErr}", ffmpegProcess.ExitCode, ffmpegStdErr);
                    throw new Exception($"FFmpeg error: {ffmpegStdErr}");
                }

                return ms.ToArray();
            }
        }

        /// <summary>
        /// Runs ffmpeg to get metadata and returns stderr output
        /// </summary>
        public static async Task<string> GetMetadata(string inputFilePath, int timeoutSeconds = 2)
        {
            if (!FFmpegExists())
            {
                throw new FileNotFoundException($"FFmpeg executable not found at: {FFmpegExecutable}");
            }

            if (!File.Exists(inputFilePath))
            {
                throw new FileNotFoundException($"Input file not found at: {inputFilePath}");
            }

            var processStartInfo = new ProcessStartInfo
            {
                FileName = FFmpegExecutable,
                Arguments = $"-i \"{inputFilePath}\"",
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var process = new Process { StartInfo = processStartInfo };
            process.Start();

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
            try
            {
                string output = await process.StandardError.ReadToEndAsync(cts.Token);
                await process.WaitForExitAsync(cts.Token);
                return output;
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(); } catch { }
                throw new TimeoutException($"FFmpeg metadata read timed out for: {inputFilePath}");
            }
        }

        /// <summary>
        /// Extracts video duration from ffmpeg metadata output
        /// </summary>
        public static TimeSpan ExtractDuration(string ffmpegOutput)
        {
            const string durationKeyword = "Duration: ";
            int startIndex = ffmpegOutput.IndexOf(durationKeyword);
            if (startIndex != -1)
            {
                startIndex += durationKeyword.Length;
                int endIndex = ffmpegOutput.IndexOf(",", startIndex);
                if (endIndex != -1)
                {
                    string durationString = ffmpegOutput.Substring(startIndex, endIndex - startIndex).Trim();
                    if (TimeSpan.TryParse(durationString, out var duration))
                    {
                        return duration;
                    }
                }
            }
            return TimeSpan.Zero;
        }

        // HDR transfer as ffmpeg reports it in the stream info: PQ = smpte2084, HLG = arib-std-b67.
        private static readonly Regex _hdrTransferRegex = new(
            @"\b(smpte2084|arib-std-b67)\b",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        /// <summary>
        /// Returns true if ffmpeg metadata reports an HDR transfer (PQ or HLG).
        /// </summary>
        public static bool ExtractIsHdr(string ffmpegOutput) =>
            !string.IsNullOrEmpty(ffmpegOutput) && _hdrTransferRegex.IsMatch(ffmpegOutput);

        // A file's HDR-ness never changes, so cache it to avoid a metadata probe on every call.
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _hdrCache = new();

        /// <summary>
        /// Detects whether a video is HDR by inspecting its transfer characteristics.
        /// Returns false on any error so callers degrade gracefully to the SDR path.
        /// </summary>
        public static async Task<bool> IsHdrVideo(string filePath)
        {
            string cacheKey = filePath;
            try { cacheKey = $"{filePath}|{File.GetLastWriteTimeUtc(filePath).Ticks}"; }
            catch { /* file may be gone; fall back to a path-only key */ }

            if (_hdrCache.TryGetValue(cacheKey, out bool cached))
                return cached;

            try
            {
                // Reading the MP4 index is much faster than starting ffmpeg
                bool isHdr = (await Mp4BoxReader.ReadVideoInfoAsync(filePath))?.IsHdr
                             ?? ExtractIsHdr(await GetMetadata(filePath));
                _hdrCache[cacheKey] = isHdr;
                return isHdr;
            }
            catch (Exception ex)
            {
                Log.Warning("Could not determine HDR status for {File}: {Message}", filePath, ex.Message);
                return false;
            }
        }

        private static readonly Regex _videoSizeRegex = new(
            @"Video: [^\n]*?, (\d{2,5})x(\d{2,5})",
            RegexOptions.Compiled);

        /// <summary>
        /// Returns the first video stream's size and whether it is HDR, or null if it can't be read.
        /// </summary>
        public static async Task<(int Width, int Height, bool IsHdr)?> GetVideoFormat(string filePath)
        {
            // Reading the MP4 index is much faster than starting ffmpeg
            if (await Mp4BoxReader.ReadVideoInfoAsync(filePath) is { Width: > 0, Height: > 0, IsHdr: { } isHdr } info)
                return (info.Width, info.Height, isHdr);

            try
            {
                // Longer than the default timeout, since a sleeping drive can take seconds to spin up
                string metadata = await GetMetadata(filePath, timeoutSeconds: 10);
                var match = _videoSizeRegex.Match(metadata);
                if (!match.Success) return null;

                return (int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture),
                        int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture),
                        ExtractIsHdr(metadata));
            }
            catch (Exception ex)
            {
                Log.Warning("Could not read the video format of {File}: {Message}", filePath, ex.Message);
                return null;
            }
        }

        private const double ObsSdrWhiteNits = 300;

        /// <summary>
        /// Filter chain that tone maps HDR to SDR the way OBS does when it records HDR as SDR.
        /// </summary>
        public static string BuildHdrToSdrFilter()
        {
            string toSdrWhite = (10000 / ObsSdrWhiteNits).ToString(CultureInfo.InvariantCulture);
            string curve = $"st(0,val/65535*{toSdrWhite});st(1,pow(ld(0)/(ld(0)+1),1/2.4));" +
                           "if(lte(ld(1),0.04045),ld(1)/12.92,pow((ld(1)+0.055)/1.055,2.4))*65535";
            return $"zscale=t=linear:npl=10000,format=gbrp16le,lutrgb=r='{curve}':g='{curve}':b='{curve}'," +
                   "zscale=tin=linear:pin=bt2020:p=bt709:t=iec61966-2-1:m=bt709:r=tv,format=yuv420p";
        }

        /// <summary>
        /// Builds the thumbnail -vf chain. HDR sources get the tone map OBS uses when recording HDR as SDR.
        /// </summary>
        private static string BuildThumbnailVideoFilter(int width, bool isHdr)
        {
            string scale = $"scale={width}:-1";
            return isHdr ? $"{BuildHdrToSdrFilter()},{scale}" : scale;
        }

        private static readonly Regex _streamHeaderRegex = new(
            @"^\s*Stream #\d+:\d+[^\n]*?:\s*(\w+):",
            RegexOptions.Compiled);

        private static readonly Regex _metadataTagRegex = new(
            @"^\s+(\w+)\s*:\s*(.+?)\s*$",
            RegexOptions.Compiled);

        private static readonly HashSet<string> _genericHandlerNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "SoundHandler",
            "OBS Audio Handler"
        };

        /// <summary>
        /// Extracts per-track audio names from the stderr output of `ffmpeg -i`.
        /// Used as a fallback for non-OBS MP4s that carry standard `title` or
        /// non-generic `handler_name` tags. Entries are null for tracks with
        /// no usable tag, so callers can decide how to label them. Returns
        /// null if fewer than two audio streams are present.
        /// </summary>
        public static List<string?>? ExtractAudioTrackNames(string ffmpegOutput)
        {
            if (string.IsNullOrEmpty(ffmpegOutput))
            {
                return null;
            }

            var tracks = new List<string?>();
            bool inAudioStream = false;
            string? currentTitle = null;
            string? currentHandler = null;

            void Flush()
            {
                if (!inAudioStream) return;
                string? resolved = null;
                if (!string.IsNullOrWhiteSpace(currentTitle))
                {
                    resolved = currentTitle;
                }
                else if (!string.IsNullOrWhiteSpace(currentHandler) && !_genericHandlerNames.Contains(currentHandler!))
                {
                    resolved = currentHandler;
                }
                tracks.Add(resolved);
                inAudioStream = false;
                currentTitle = null;
                currentHandler = null;
            }

            foreach (var rawLine in ffmpegOutput.Split('\n'))
            {
                var line = rawLine.TrimEnd('\r');

                var streamMatch = _streamHeaderRegex.Match(line);
                if (streamMatch.Success)
                {
                    Flush();
                    string streamType = streamMatch.Groups[1].Value;
                    if (streamType.Equals("Audio", StringComparison.OrdinalIgnoreCase))
                    {
                        inAudioStream = true;
                    }
                    continue;
                }

                if (!inAudioStream) continue;

                var tagMatch = _metadataTagRegex.Match(line);
                if (!tagMatch.Success) continue;

                string key = tagMatch.Groups[1].Value;
                string value = tagMatch.Groups[2].Value;
                if (key.Equals("title", StringComparison.OrdinalIgnoreCase))
                {
                    currentTitle = value;
                }
                else if (key.Equals("handler_name", StringComparison.OrdinalIgnoreCase))
                {
                    currentHandler = value;
                }
            }

            Flush();

            return tracks.Count >= 2 ? tracks : null;
        }

        /// <summary>
        /// Gets video duration from a file
        /// </summary>
        public static async Task<TimeSpan> GetVideoDuration(string videoFilePath, int maxRetries = 3, int delayMs = 2000)
        {
            for (int attempt = 1; attempt <= maxRetries; attempt++)
            {
                // Reading the MP4 index is much faster than starting ffmpeg
                if (await Mp4BoxReader.ReadVideoInfoAsync(videoFilePath) is { Duration.Ticks: > 0 } info)
                    return info.Duration;

                try
                {
                    string metadata = await GetMetadata(videoFilePath);
                    var duration = ExtractDuration(metadata);
                    if (duration != TimeSpan.Zero)
                    {
                        return duration;
                    }

                    Log.Warning($"Could not extract duration from {videoFilePath} (attempt {attempt}/{maxRetries}). FFmpeg output: {metadata.Substring(0, Math.Min(500, metadata.Length))}");
                }
                catch (Exception ex)
                {
                    Log.Warning($"Error getting video duration for {videoFilePath} (attempt {attempt}/{maxRetries}): {ex.Message}");
                }

                if (attempt < maxRetries)
                {
                    await Task.Delay(delayMs);
                }
            }

            Log.Error($"Failed to get video duration for {videoFilePath} after {maxRetries} attempts");
            return TimeSpan.Zero;
        }

        /// <summary>
        /// Generates a thumbnail from a video at a specific timestamp
        /// </summary>
        public static async Task<byte[]> GenerateThumbnail(string inputFilePath, double timeSeconds, int width = 320, int quality = 20)
        {
            string timeString = timeSeconds.ToString(CultureInfo.InvariantCulture);
            bool isHdr = await IsHdrVideo(inputFilePath);
            var args = new[]
            {
                "-y",
                "-ss", timeString,
                "-i", inputFilePath,
                "-frames:v", "1",
                "-vf", BuildThumbnailVideoFilter(width, isHdr),
                "-f", "image2pipe",
                "-vcodec", "mjpeg",
                "-q:v", quality.ToString(CultureInfo.InvariantCulture),
                "pipe:1"
            };
            return await RunAndCaptureOutput(args);
        }

        private const byte _liveBlackPixelThreshold = 20;

        /// <summary>
        /// Generates a thumbnail of the recording in progress, or null when the frame is fully black
        /// </summary>
        public static async Task<byte[]?> GenerateLiveThumbnail(string inputFilePath, double timeSeconds, int width)
        {
            string tempPath = Path.Combine(Path.GetTempPath(), $"segra-live-thumbnail-{Guid.NewGuid():N}.jpg");
            try
            {
                bool isHdr = await IsHdrVideo(inputFilePath);
                var arguments = new[]
                {
                    "-y",
                    "-ss", timeSeconds.ToString(CultureInfo.InvariantCulture),
                    "-i", inputFilePath,
                    "-vf", BuildThumbnailVideoFilter(width, isHdr),
                    "-qscale:v", "6",
                    "-frames:v", "1",
                    tempPath,
                    "-vf", "scale=32:18,format=gray",
                    "-frames:v", "1",
                    "-f", "rawvideo",
                    "pipe:1"
                };
                byte[] gray = await RunAndCaptureOutput(arguments);
                if (gray.Length == 0 || gray.Max() <= _liveBlackPixelThreshold)
                    return null;

                return await File.ReadAllBytesAsync(tempPath);
            }
            finally
            {
                try { File.Delete(tempPath); } catch { }
            }
        }

        // Positions tried in order until a frame that is not black is found (tabbed-out game capture is black).
        private static readonly double[] _thumbnailPositions = { 0.5, 0.25, 0.75, 0.1, 0.9, 0.4, 0.6 };
        private const double _blackFrameLumaThreshold = 12.0;

        /// <summary>
        /// Generates a thumbnail from a video at the midpoint, falling back to other positions when the frame is black
        /// </summary>
        public static async Task CreateThumbnailFile(string inputFilePath, string outputFilePath, int width = 960, int quality = 6)
        {
            TimeSpan duration = await GetVideoDuration(inputFilePath);

            if (duration == TimeSpan.Zero)
            {
                throw new Exception("Video duration is not available.");
            }

            bool isHdr = await IsHdrVideo(inputFilePath);

            foreach (double position in _thumbnailPositions)
            {
                TimeSpan seek = TimeSpan.FromTicks((long)(duration.Ticks * position));
                string seekTime = seek.ToString(@"hh\:mm\:ss\.fff", CultureInfo.InvariantCulture);

                // Writes the JPEG and pipes a tiny grayscale copy of the same frame to measure brightness.
                var arguments = new[]
                {
                    "-y",
                    "-ss", seekTime,
                    "-i", inputFilePath,
                    "-vf", BuildThumbnailVideoFilter(width, isHdr),
                    "-qscale:v", quality.ToString(CultureInfo.InvariantCulture),
                    "-vframes", "1",
                    outputFilePath,
                    "-vf", "scale=32:18,format=gray",
                    "-vframes", "1",
                    "-f", "rawvideo",
                    "pipe:1"
                };
                byte[] gray = await RunAndCaptureOutput(arguments);

                double meanLuma = gray.Length > 0 ? gray.Average(b => (double)b) : 255;
                if (meanLuma >= _blackFrameLumaThreshold)
                    return;

                Log.Information("Thumbnail frame at {Position:P0} is black (luma {Luma:F1}), trying next position", position, meanLuma);
            }
        }

        /// <summary>
        /// Streams decoded mono 16-bit PCM audio from FFmpeg's stdout to the consumer.
        /// When audioStreamCount is above 1, mixes that many streams together via amix so
        /// the waveform represents every audio device. Otherwise only the first audio stream is decoded.
        /// </summary>
        public static async Task StreamPcmAudio(string inputFilePath, Func<Stream, Task> consumePcm, int sampleRate = 11025, int audioStreamCount = 1)
        {
            if (!FFmpegExists())
            {
                throw new FileNotFoundException($"FFmpeg executable not found at: {FFmpegExecutable}");
            }

            var processStartInfo = new ProcessStartInfo
            {
                FileName = GetFFmpegPath(),
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            processStartInfo.ArgumentList.Add("-loglevel");
            processStartInfo.ArgumentList.Add("level+info");
            processStartInfo.ArgumentList.Add("-i");
            processStartInfo.ArgumentList.Add(inputFilePath);
            processStartInfo.ArgumentList.Add("-vn");

            if (audioStreamCount > 1)
            {
                var inputs = string.Concat(Enumerable.Range(0, audioStreamCount).Select(i => $"[0:a:{i}]"));
                processStartInfo.ArgumentList.Add("-filter_complex");
                processStartInfo.ArgumentList.Add($"{inputs}amix=inputs={audioStreamCount}:normalize=0[aout]");
                processStartInfo.ArgumentList.Add("-map");
                processStartInfo.ArgumentList.Add("[aout]");
            }
            else
            {
                processStartInfo.ArgumentList.Add("-map");
                processStartInfo.ArgumentList.Add("0:a:0");
            }

            processStartInfo.ArgumentList.Add("-ac");
            processStartInfo.ArgumentList.Add("1");
            processStartInfo.ArgumentList.Add("-ar");
            processStartInfo.ArgumentList.Add(sampleRate.ToString(CultureInfo.InvariantCulture));
            processStartInfo.ArgumentList.Add("-f");
            processStartInfo.ArgumentList.Add("s16le");
            processStartInfo.ArgumentList.Add("-acodec");
            processStartInfo.ArgumentList.Add("pcm_s16le");
            processStartInfo.ArgumentList.Add("pipe:1");

            var errors = new FFmpegErrorCollector();
            using var process = new Process { StartInfo = processStartInfo };
            process.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrEmpty(e.Data)) errors.Add(e.Data);
            };

            process.Start();
            process.BeginErrorReadLine();

            try
            {
                await consumePcm(process.StandardOutput.BaseStream);
                await process.WaitForExitAsync();

                if (process.ExitCode != 0)
                {
                    throw new FFmpegException(process.ExitCode, errors.Detail);
                }
            }
            catch
            {
                try { if (!process.HasExited) process.Kill(); } catch { }
                throw;
            }
        }
    }
}
