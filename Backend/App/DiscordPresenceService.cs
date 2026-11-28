using Serilog;
using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Segra.Backend.Core.Models;
using Segra.Backend.Games;
using Segra.Backend.Recorder;
#if WINDOWS
using System.IO.Pipes;
#else
using System.Net.Sockets;
#endif

namespace Segra.Backend.App
{
    // Shows "Playing <game> with Segra" on the user's Discord profile while a game is recorded.
    internal static class DiscordPresenceService
    {
        private const string ClientId = "1332335141493805117";
        private const string AppAsset = "segra";
        private const string SiteUrl = "https://segra.tv";

        private const int OpHandshake = 0;
        private const int OpFrame = 1;
        private const int OpClose = 2;
        private const int OpPing = 3;
        private const int OpPong = 4;

        private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(15);
        private static readonly SemaphoreSlim _signal = new(0);
        private static readonly SemaphoreSlim _writeLock = new(1, 1);
        private static readonly Lock _lock = new();

        private static Task? _worker;
        private static Stream? _stream;
        private static string? _lastActivity;
        private static bool _loggedUnavailable;

        public static void Refresh()
        {
            lock (_lock)
            {
                _worker ??= Task.Run(RunAsync);
            }

            if (_signal.CurrentCount == 0)
                _signal.Release();
        }

        private static async Task RunAsync()
        {
            while (true)
            {
                await _signal.WaitAsync(RetryInterval);
                try
                {
                    await UpdateAsync();
                }
                catch (Exception ex)
                {
                    Log.Warning($"Discord Rich Presence update failed: {ex.Message}");
                    Disconnect();
                }
            }
        }

        private static async Task UpdateAsync()
        {
            if (!Settings.Instance.DiscordRichPresence)
            {
                if (_stream != null)
                {
                    Log.Information("Disconnected from Discord, Rich Presence turned off");
                    Disconnect();
                }
                return;
            }

            // Stay connected while idle: Discord lists activities by connection order, so connecting
            // before a game starts puts Segra ahead of the game's own Rich Presence.
            if (_stream == null && !await ConnectAsync())
                return;

            var activity = BuildActivity();
            string? activityJson = activity?.ToJsonString();
            if (activityJson == _lastActivity)
                return;

            var args = new JsonObject { ["pid"] = Environment.ProcessId };
            if (activity != null)
                args["activity"] = activity;

            var command = new JsonObject
            {
                ["cmd"] = "SET_ACTIVITY",
                ["args"] = args,
                ["nonce"] = Guid.NewGuid().ToString()
            };

            var stream = _stream;
            if (stream == null)
                return;

            await WriteFrameAsync(stream, OpFrame, command.ToJsonString());
            _lastActivity = activityJson;
            Log.Information(activity != null ? $"Set Discord Rich Presence: {activity["details"]}" : "Cleared Discord Rich Presence");
        }

        private static JsonObject? BuildActivity()
        {
            var recording = AppState.Instance.Recording;
            if (!Settings.Instance.DiscordRichPresence || recording == null)
                return null;

            string? exePath = recording.ExePath;
            if (string.IsNullOrEmpty(exePath) || exePath == "Unknown")
                return null;

            string game = recording.Game;
            var mode = OBSService.ActiveEffectiveSettings?.RecordingMode ?? Settings.Instance.RecordingMode;
            string verb = mode == RecordingMode.Buffer ? "Clipping" : "Recording";

            var assets = new JsonObject();
            string? iconUrl = GetGameIconUrl(GameUtils.GetIconFromExePath(exePath));
            if (iconUrl != null)
            {
                assets["large_image"] = iconUrl;
                assets["large_text"] = game;
                assets["small_image"] = AppAsset;
                assets["small_text"] = "Segra";
                assets["small_url"] = SiteUrl;
            }
            else
            {
                assets["large_image"] = AppAsset;
                assets["large_text"] = "Segra";
                assets["large_url"] = SiteUrl;
            }

            return new JsonObject
            {
                ["name"] = $"{game} with Segra",
                ["type"] = 0,
                ["status_display_type"] = 0,
                ["details"] = $"{verb} {game}",
                ["state"] = "Segra.tv",
                ["state_url"] = SiteUrl,
                ["timestamps"] = new JsonObject { ["start"] = new DateTimeOffset(recording.StartTime).ToUnixTimeMilliseconds() },
                ["assets"] = assets
            };
        }

        // games.json icon tokens are a big-endian Discord application id followed by the 16-byte icon hash.
        private static string? GetGameIconUrl(string? token)
        {
            if (string.IsNullOrEmpty(token))
                return null;

            try
            {
                string base64 = token.Replace('-', '+').Replace('_', '/');
                base64 = base64.PadRight(base64.Length + (4 - base64.Length % 4) % 4, '=');
                byte[] raw = Convert.FromBase64String(base64);
                if (raw.Length != 24)
                    return null;

                ulong appId = BinaryPrimitives.ReadUInt64BigEndian(raw);
                string hash = Convert.ToHexStringLower(raw, 8, 16);
                return $"https://cdn.discordapp.com/app-icons/{appId}/{hash}.png?size=256";
            }
            catch (FormatException)
            {
                return null;
            }
        }

        private static async Task<bool> ConnectAsync()
        {
            for (int i = 0; i < 10; i++)
            {
                var stream = await OpenSocketAsync(i);
                if (stream == null)
                    continue;

                try
                {
                    await WriteFrameAsync(stream, OpHandshake, $"{{\"v\":1,\"client_id\":\"{ClientId}\"}}");
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    var (op, json) = await ReadFrameAsync(stream, cts.Token);
                    using var doc = JsonDocument.Parse(json);
                    bool ready = op == OpFrame
                        && doc.RootElement.TryGetProperty("evt", out var evt)
                        && evt.GetString() == "READY";
                    if (!ready)
                    {
                        stream.Dispose();
                        continue;
                    }

                    lock (_lock)
                    {
                        _stream = stream;
                        _lastActivity = null;
                    }
                    _ = ReadLoopAsync(stream);
                    _loggedUnavailable = false;
                    Log.Information("Connected to Discord for Rich Presence");
                    return true;
                }
                catch
                {
                    stream.Dispose();
                }
            }

            if (!_loggedUnavailable)
            {
                Log.Information("Discord is not running, Rich Presence will retry in the background");
                _loggedUnavailable = true;
            }
            return false;
        }

        private static async Task ReadLoopAsync(Stream stream)
        {
            try
            {
                while (true)
                {
                    var (op, json) = await ReadFrameAsync(stream, CancellationToken.None);
                    if (op == OpPing)
                        await WriteFrameAsync(stream, OpPong, json);
                    else if (op == OpClose)
                        break;
                    else if (op == OpFrame && json.Contains("\"evt\":\"ERROR\""))
                        Log.Warning($"Discord rejected the Rich Presence update: {json}");
                }
            }
            catch
            {
            }

            lock (_lock)
            {
                if (_stream != stream)
                    return;
                _stream = null;
                _lastActivity = null;
            }

            stream.Dispose();
            Log.Information("Disconnected from Discord");
            Refresh();
        }

        private static void Disconnect()
        {
            Stream? stream;
            lock (_lock)
            {
                stream = _stream;
                _stream = null;
                _lastActivity = null;
            }
            stream?.Dispose();
        }

        private static async Task<Stream?> OpenSocketAsync(int index)
        {
#if WINDOWS
            var pipe = new NamedPipeClientStream(".", $"discord-ipc-{index}", PipeDirection.InOut, PipeOptions.Asynchronous);
            try
            {
                await pipe.ConnectAsync(0);
                return pipe;
            }
            catch
            {
                pipe.Dispose();
                return null;
            }
#else
            string[] bases =
            [
                Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") ?? "",
                Environment.GetEnvironmentVariable("TMPDIR") ?? "",
                "/tmp"
            ];
            string[] subdirs = ["", "app/com.discordapp.Discord", "snap.discord", ".flatpak/dev.vencord.Vesktop/xdg-run"];

            foreach (string baseDir in bases.Where(b => b.Length > 0).Distinct())
            {
                foreach (string subdir in subdirs)
                {
                    string path = Path.Combine(baseDir, subdir, $"discord-ipc-{index}");
                    if (!File.Exists(path))
                        continue;

                    var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                    try
                    {
                        await socket.ConnectAsync(new UnixDomainSocketEndPoint(path));
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch
                    {
                        socket.Dispose();
                    }
                }
            }
            return null;
#endif
        }

        private static async Task WriteFrameAsync(Stream stream, int op, string json)
        {
            byte[] body = Encoding.UTF8.GetBytes(json);
            byte[] frame = new byte[8 + body.Length];
            BinaryPrimitives.WriteInt32LittleEndian(frame, op);
            BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(4), body.Length);
            body.CopyTo(frame, 8);

            await _writeLock.WaitAsync();
            try
            {
                await stream.WriteAsync(frame);
                await stream.FlushAsync();
            }
            finally
            {
                _writeLock.Release();
            }
        }

        private static async Task<(int Op, string Json)> ReadFrameAsync(Stream stream, CancellationToken token)
        {
            byte[] header = new byte[8];
            await stream.ReadExactlyAsync(header, token);
            int op = BinaryPrimitives.ReadInt32LittleEndian(header);
            int length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
            if (length < 0 || length > 1024 * 1024)
                throw new InvalidDataException($"Invalid Discord IPC frame length {length}");

            byte[] body = new byte[length];
            await stream.ReadExactlyAsync(body, token);
            return (op, Encoding.UTF8.GetString(body));
        }
    }
}
