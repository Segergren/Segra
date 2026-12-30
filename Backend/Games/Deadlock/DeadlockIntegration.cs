using Serilog;
using Segra.Backend.Core.Models;
using Segra.Backend.Games.SteamTimeline;

namespace Segra.Backend.Games.Deadlock
{
    /// <summary>
    /// Bookmarks kills, deaths and destroyed objectives of either team from the markers Deadlock sends to the Steam
    /// timeline, see <see cref="DeadlockMarkers"/>. The timeline has no assists.
    ///
    /// A match runs from one loading screen to the next and has destroyed objectives. The timeline has no result, so the
    /// "Victory" or "Defeat" of the end screen is read with OCR while recording. When that was not seen, it is taken from
    /// the Patrons: the team whose Patron was destroyed lost, unless both fell. Both ways need the game in English.
    ///
    /// The timeline arrives when the game closes, so SteamTimelineService adds the bookmarks and matches at that point.
    /// </summary>
    internal class DeadlockIntegration : OcrIntegration, ISteamTimelineSource
    {
        private readonly List<(DateTime At, MatchResult Result)> _seen = [];
        private MatchResult? _last;

        protected override OcrConfig GetConfig() => new()
        {
            LogPrefix = "Deadlock",
            CropRegion = new CropRegion(0.2, 0.44, 0.6, 0.22),
            Keywords = [],
            // Only the cream text of the word passes, over the blue and the orange of either team's end screen
            Threshold = 200,
            // The word is large, Windows OCR reads it best scaled down
            ReferenceHeight = 360,
            PollIntervalMs = 500,
        };

        // Reads the large "Victory" or "Defeat" in the middle of the end screen and remembers when it was shown
        protected override void ProcessText(string text)
        {
            var word = text.Replace(" ", "").ToLowerInvariant();
            MatchResult? result =
                LevenshteinDistance(word, "victory") <= 1 ? MatchResult.Win :
                LevenshteinDistance(word, "defeat") <= 1 ? MatchResult.Loss : null;

            // Two reads in a row, the end screen stays for seconds
            if (result is MatchResult confirmed && result == _last)
            {
                lock (_seen)
                {
                    if (_seen.Count == 0 || _seen[^1].Result != confirmed || DateTime.Now - _seen[^1].At > TimeSpan.FromMinutes(1))
                    {
                        _seen.Add((DateTime.Now, confirmed));
                        Log.Information($"[Deadlock] End screen read: {confirmed}");
                    }
                }
            }

            _last = result;
        }

        private MatchResult? ResultBetween(DateTime from, DateTime to)
        {
            lock (_seen)
                return _seen.Where(s => s.At >= from && s.At < to).Select(s => (MatchResult?)s.Result).LastOrDefault();
        }

        public TimelineMarker? GetMarker(SteamTimelineEvent timelineEvent) => DeadlockMarkers.For(timelineEvent);

        public IEnumerable<GameMatch> GetMatches(SteamTimeline.SteamTimeline timeline)
        {
            var screens = timeline.LoadingScreens.Order().ToList();
            for (int i = 0; i < screens.Count; i++)
            {
                var next = i + 1 < screens.Count ? screens[i + 1] : TimeSpan.MaxValue;
                var events = timeline.Events.Where(e => e.Time >= screens[i] && e.Time < next).ToList();

                // The hideout and the sandbox have no objectives to destroy
                if (!events.Any(e => GetMarker(e)?.Type == BookmarkType.Objective))
                    continue;

                bool lost = events.Any(e => e.Icon == "patron_t1" && e.Title == "Allied Patron");
                bool won = events.Any(e => e.Icon == "patron_t1" && e.Title == "Enemy Patron");
                var seen = ResultBetween(
                    timeline.Start + screens[i], next == TimeSpan.MaxValue ? DateTime.MaxValue : timeline.Start + next);
                yield return new GameMatch
                {
                    StartTime = screens[i],
                    EndTime = next == TimeSpan.MaxValue ? events.Max(e => e.Time) : next,
                    Result = seen ?? (won == lost ? null : won ? MatchResult.Win : MatchResult.Loss),
                    Kills = events.Count(e => GetMarker(e)?.Type == BookmarkType.Kill),
                    Deaths = events.Count(e => GetMarker(e)?.Type == BookmarkType.Death),
                };
            }
        }
    }
}
