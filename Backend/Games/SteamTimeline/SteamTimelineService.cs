using Serilog;
using System.ComponentModel;
using System.Diagnostics;
using Segra.Backend.Media;
using Segra.Backend.Core.Models;

namespace Segra.Backend.Games.SteamTimeline
{
    /// <summary>
    /// Watches the Steam timeline of the Steam games Segra records without an integration that reads the game itself.
    /// Steam only hands the timeline over a few seconds after the game closes. For the games in
    /// <see cref="SteamTimelineGames"/> its markers then correct the bookmarks the OCR integration found, see
    /// <see cref="SteamTimelineReconciler"/>. An integration that is an <see cref="ISteamTimelineSource"/> instead gets
    /// all its bookmarks and matches from the timeline. Saving a recording that stopped because the game closed waits
    /// for them. Other games only have their markers logged.
    /// </summary>
    internal static class SteamTimelineService
    {
        // Steam writes the timeline 2 to 8 s after the game closes
        private static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(20);

        // Running games by process id
        private static readonly Dictionary<int, GameRun> _runs = [];

        public static void Start(string? exePath, ISteamTimelineSource? source = null)
        {
            var recording = AppState.Instance.Recording;
            var app = string.IsNullOrEmpty(exePath) ? null : SteamUtils.GetAppInfoFromExePath(exePath);
            if (recording?.Pid is not int pid || app?.AppId is not int appId)
                return;

            var game = SteamTimelineGames.Find(appId);
            string name = game?.Name ?? app.Name;
            lock (_runs)
            {
                if (!_runs.TryGetValue(pid, out var run))
                {
                    run = new GameRun(pid, appId, name, game);
                    _runs[pid] = run;
                    _ = Task.Run(run.Watch);
                }
                run.Add(recording, source);
            }

            Log.Information($"[Steam timeline] Watching the timeline of {name} (app {appId}), it is read when the game closes");
        }

        /// <summary>
        /// Call before a stopped recording's bookmarks are saved. With wait set and the game closed, waits for the
        /// timeline so its markers are in the saved session. Markers that arrive later go to the saved session.
        /// </summary>
        public static async Task BeforeSaving(Recording recording, bool wait)
        {
            GameRun? run;
            lock (_runs)
                run = _runs.Values.FirstOrDefault(r => r.Has(recording));
            if (run != null)
                await run.BeforeSaving(recording, wait);
        }

        private sealed class GameRun(int pid, int appId, string name, SteamTimelineGame? game)
        {
            private sealed class Target(Recording recording, ISteamTimelineSource? source)
            {
                public Recording Recording { get; } = recording;

                public ISteamTimelineSource? Source { get; } = source;

                // Its bookmarks are being saved, changes after this go to the saved session. Guarded by the target.
                public bool Saved { get; set; }
            }

            // Guarded by the lock on _runs
            private readonly List<Target> _targets = [];

            // Set once the recordings that are not saved yet have their markers
            private readonly TaskCompletionSource _imported = new(TaskCreationOptions.RunContinuationsAsynchronously);

            private readonly Dictionary<string, SteamTimelineFile> _kept = [];

            // Timelines from before the game started belong to an earlier run that Steam still has recordings of
            private DateTime? _since = StartTime(pid);

            // An integration is only there when it is turned on
            private bool Enabled => _hasSource || RulesEnabled;

            private bool RulesEnabled => game != null && game.IsEnabled(Settings.Instance.GameIntegrations);

            private volatile bool _hasSource;

            public void Add(Recording recording, ISteamTimelineSource? source)
            {
                _hasSource |= source != null;
                if (!Has(recording))
                    _targets.Add(new Target(recording, source));
            }

            public bool Has(Recording recording) => _targets.Any(t => ReferenceEquals(t.Recording, recording));

            public async Task BeforeSaving(Recording recording, bool wait)
            {
                Target? target;
                lock (_runs)
                    target = _targets.FirstOrDefault(t => ReferenceEquals(t.Recording, recording));
                if (target == null)
                    return;

                if (wait && Enabled && !IsRunning())
                {
                    var waited = Stopwatch.StartNew();
                    await Task.WhenAny(_imported.Task, Task.Delay(WriteTimeout + TimeSpan.FromSeconds(5)));
                    Log.Information($"[Steam timeline] Waited {waited.Elapsed.TotalSeconds:0.0} s for the timeline of {name} before saving the session");
                }

                lock (target)
                    target.Saved = true;
            }

            public async Task Watch()
            {
                try
                {
                    SteamTimelineReader.RemoveLeftovers();

                    // Steam lists a timeline a few seconds after the game starts it, and starts a new one after sleep
                    for (int tick = 0; IsRunning(); tick++)
                    {
                        if (tick % 50 == 0)
                            KeepTimelines();
                        await Task.Delay(100);
                    }

                    KeepTimelines();
                    if (_kept.Count == 0)
                    {
                        Log.Information($"[Steam timeline] Steam had no timeline for {name}");
                        return;
                    }

                    var timelines = await ReadTimelines();
                    if (timelines.Count == 0 || !Enabled)
                        return;

                    List<Target> targets;
                    lock (_runs)
                        targets = [.. _targets];

                    // Recordings that are not saved yet are changed in place, which the saving is waiting for
                    var saved = targets.Where(t => !ImportIntoRecording(timelines, t)).ToList();
                    _imported.TrySetResult();

                    foreach (var target in saved)
                        await ImportIntoSession(timelines, target);
                }
                catch (Exception ex)
                {
                    Log.Warning($"[Steam timeline] Failed to import the timeline of {name}: {ex.Message}");
                }
                finally
                {
                    _imported.TrySetResult();
                    foreach (var timeline in _kept.Values)
                        SteamTimelineReader.Release(timeline);

                    lock (_runs)
                    {
                        if (_runs.TryGetValue(pid, out var run) && run == this)
                            _runs.Remove(pid);
                    }
                }
            }

            private void KeepTimelines()
            {
                var found = SteamTimelineReader.FindTimelines(appId);
                if (found.Count == 0)
                    return;

                _since ??= found[^1].Started;
                foreach (var timeline in found)
                {
                    if (timeline.Started < _since || !_kept.TryAdd(timeline.Id, timeline))
                        continue;

                    if (SteamTimelineReader.Keep(timeline))
                        Log.Information($"[Steam timeline] Keeping timeline {timeline.Id} of {name}");
                    else
                        Log.Warning($"[Steam timeline] Could not link timeline {timeline.Id} of {name}, it is only read if Steam leaves the file");
                }
            }

            // Steam writes the last timeline a few seconds after the game closes, earlier ones when they ended
            private async Task<List<SteamTimeline>> ReadTimelines()
            {
                var closed = Stopwatch.StartNew();
                var pending = _kept.Values.OrderBy(t => t.Started).ToList();
                var newest = pending[^1];
                var timelines = new List<SteamTimeline>();
                while (pending.Contains(newest) && closed.Elapsed < WriteTimeout)
                {
                    await Task.Delay(100);
                    Read(pending, timelines, closed.Elapsed);
                }

                if (pending.Count > 0 && !pending.Contains(newest))
                {
                    await Task.Delay(1000);
                    Read(pending, timelines, closed.Elapsed);
                }

                foreach (var missing in pending)
                    Log.Warning($"[Steam timeline] Steam did not write {missing.Id} of {name} within {WriteTimeout.TotalSeconds:0} s, its markers are not imported");
                return timelines;
            }

            private void Read(List<SteamTimelineFile> pending, List<SteamTimeline> timelines, TimeSpan sinceClosed)
            {
                foreach (var file in pending.ToList())
                {
                    if (SteamTimelineReader.Read(file) is not SteamTimeline timeline)
                        continue;

                    pending.Remove(file);
                    timelines.Add(timeline);

                    // Unmapped markers keep a title, so a new game can be mapped from the log
                    var kinds = timeline.Events
                        .GroupBy(e => (e.Icon, e.Priority))
                        .Select(g => game?.FindRule(g.First()) is SteamTimelineRule rule
                            ? $"{g.Count()}x {g.Key.Icon} ({g.Key.Priority}) -> {rule.Type}{(rule.Count > 1 ? $" x{rule.Count}" : "")}"
                            : $"{g.Count()}x {g.Key.Icon} ({g.Key.Priority}) \"{g.First().Title}\"");
                    Log.Information($"[Steam timeline] Timeline {file.Id} of {name} with {timeline.Events.Count} markers, read {sinceClosed.TotalSeconds:0.0} s after the game closed: {string.Join(", ", kinds)}");
                    foreach (var timelineEvent in timeline.Events)
                        Log.Debug($"[Steam timeline] {timeline.Start + timelineEvent.Time:HH:mm:ss.fff} +{timelineEvent.Duration.TotalSeconds:0.0} s {timelineEvent.Title} | {timelineEvent.Description} | {timelineEvent.Icon} ({timelineEvent.Priority})");
                }
            }

            // False when the recording is already being saved
            private bool ImportIntoRecording(List<SteamTimeline> timelines, Target target)
            {
                lock (target)
                {
                    if (target.Saved)
                        return false;

                    var recording = target.Recording;
                    var changes = Changes(timelines, target, recording.GetBookmarks());
                    recording.UpdateBookmarks(changes.RemoveAndMove);
                    foreach (var bookmark in changes.Added)
                        recording.AddBookmark(bookmark);
                    foreach (var match in Matches(timelines, target))
                        recording.AddMatch(match);

                    LogChanges(changes, Path.GetFileName(recording.FilePath) ?? "the replay buffer");
                    return true;
                }
            }

            private async Task ImportIntoSession(List<SteamTimeline> timelines, Target target)
            {
                var recording = target.Recording;
                var session = await FindSession(recording);
                if (session == null)
                {
                    // Saved in parts or not kept, the replays saved from it still get what the screen missed
                    var added = Changes(timelines, target, recording.GetBookmarks()).Added;
                    foreach (var bookmark in added)
                        recording.AddBookmark(bookmark);
                    Log.Information($"[Steam timeline] {Path.GetFileName(recording.FilePath) ?? "The replay buffer"} has no whole session, only replays saved from it got {added.Count} bookmarks");
                    return;
                }

                var before = session.Bookmarks.ToList();
                var changes = Changes(timelines, target, before);
                if (!changes.IsEmpty)
                {
                    await ContentService.UpdateBookmarks(session.Id, bookmarks =>
                    {
                        changes.RemoveAndMove(bookmarks);
                        bookmarks.AddRange(changes.Added);
                    });
                }

                foreach (var bookmark in changes.Added)
                    recording.AddBookmark(bookmark);
                await ContentService.AddMatches(session.Id, Matches(timelines, target));
                LogChanges(changes, Path.GetFileName(session.FilePath));

                // The session was saved without anything to make a highlight from
                if (Settings.Instance.EnableAi && Settings.Instance.AutoGenerateHighlights &&
                    !before.Any(b => b.Type.IncludeInHighlight()) && changes.Added.Any(b => b.Type.IncludeInHighlight()))
                    _ = AiService.CreateHighlight(session.Id);
            }

            // A source has every bookmark of its game in the timeline, there is nothing on screen to correct
            private BookmarkChanges Changes(List<SteamTimeline> timelines, Target target, IReadOnlyList<Bookmark> bookmarks)
            {
                if (target.Source is ISteamTimelineSource source)
                {
                    var changes = new BookmarkChanges();
                    changes.Added.AddRange(source.Bookmarks(timelines, target.Recording.StartTime, target.Recording.EndTime ?? DateTime.Now));
                    return changes;
                }

                return RulesEnabled ? Reconcile(timelines, target.Recording, bookmarks) : new BookmarkChanges();
            }

            private List<GameMatch> Matches(List<SteamTimeline> timelines, Target target)
            {
                var matches = target.Source?.Matches(timelines, target.Recording.StartTime, target.Recording.EndTime ?? DateTime.Now).ToList() ?? [];
                if (matches.Count > 0)
                    Log.Information($"[Steam timeline] Matches of {name}: {string.Join(", ", matches.Select(m => $"{m.StartTime:hh\\:mm\\:ss} {m.Result?.ToString() ?? "no result"}"))}");
                return matches;
            }

            private BookmarkChanges Reconcile(List<SteamTimeline> timelines, Recording recording, IReadOnlyList<Bookmark> bookmarks)
            {
                var start = recording.StartTime;
                var end = recording.EndTime ?? DateTime.Now;
                var marks = new List<TimelineMark>();
                var covered = new HashSet<BookmarkType>();
                foreach (var timeline in timelines)
                {
                    foreach (var timelineEvent in timeline.Events)
                    {
                        if (game!.FindRule(timelineEvent) is not SteamTimelineRule rule)
                            continue;

                        covered.Add(rule.Type);
                        var time = timeline.Start + timelineEvent.Time;
                        if (time >= start && time <= end)
                            marks.Add(new TimelineMark(rule.Type, time - start, timelineEvent.Duration, rule.Count, rule.AtLeast));
                    }
                }

                var coverage = timelines.Select(t => (t.Start - start, t.End - start)).ToList();
                return SteamTimelineReconciler.Reconcile(bookmarks, marks, covered, coverage, game!.StreakWindow);
            }

            private void LogChanges(BookmarkChanges changes, string file)
            {
                var added = changes.Added.GroupBy(b => b.Type).Select(g => $"{g.Count()} {g.Key}");
                Log.Information($"[Steam timeline] {file}: {changes.Confirmed} bookmarks confirmed, {changes.Moved.Count} moved, " +
                    $"{changes.Removed.Count} removed and {changes.Added.Count} added ({string.Join(", ", added)}) from the timeline of {name}");
            }

            // The saved session when it is the whole recording, not cut into matches or parts
            private static async Task<Content?> FindSession(Recording recording)
            {
                if (recording.FilePath == null || recording.GetFiles().Count > 1)
                    return null;

                for (int i = 0; i < 600; i++)
                {
                    var session = AppState.Instance.Content.ToList().FirstOrDefault(c =>
                        c.Type == Content.ContentType.Session &&
                        string.Equals(c.FilePath, recording.FilePath, StringComparison.OrdinalIgnoreCase));

                    // A single match is trimmed in place, which moves its bookmarks
                    if (session != null)
                        return recording.Duration is TimeSpan duration && (session.Duration - duration).Duration() < TimeSpan.FromSeconds(5) ? session : null;
                    if (!AppState.Instance.IsFinishingRecording)
                        return null;
                    await Task.Delay(500);
                }

                return null;
            }

            private static DateTime? StartTime(int pid)
            {
                try
                {
                    using var process = Process.GetProcessById(pid);
                    return process.StartTime - TimeSpan.FromSeconds(5);
                }
                catch (Exception ex) when (ex is ArgumentException or Win32Exception or InvalidOperationException)
                {
                    // Anti-cheat can deny access to the process, the newest timeline is then taken as its first
                    return null;
                }
            }

            private bool IsRunning()
            {
                try
                {
                    using var process = Process.GetProcessById(pid);
                    return !process.HasExited;
                }
                catch (ArgumentException)
                {
                    return false;
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
                {
                    // Anti-cheat can deny access to the process, it is still there
                    return true;
                }
            }
        }
    }
}
