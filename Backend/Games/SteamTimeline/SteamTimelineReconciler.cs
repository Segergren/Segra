using Segra.Backend.Core.Models;

namespace Segra.Backend.Games.SteamTimeline
{
    /// <summary>A timeline marker mapped to a bookmark type, with its time relative to the recording.</summary>
    /// <param name="Count">How many events the marker stands for, more than one for a streak.</param>
    /// <param name="AtLeast">The streak can be longer than <paramref name="Count"/>.</param>
    internal sealed record TimelineMark(BookmarkType Type, TimeSpan Time, TimeSpan Duration, int Count = 1, bool AtLeast = false)
    {
        public bool IsStreak => Count > 1 || AtLeast;
        public TimeSpan End => Time + Duration;
    }

    internal sealed class BookmarkChanges
    {
        public List<Bookmark> Added { get; } = [];
        public HashSet<int> Removed { get; } = [];
        public Dictionary<int, TimeSpan> Moved { get; } = [];

        // Bookmarks that matched a marker and stay
        public int Confirmed { get; set; }

        public bool IsEmpty => Added.Count == 0 && Removed.Count == 0 && Moved.Count == 0;

        /// <summary>Removes and moves bookmarks in the list, the added ones are left to the caller.</summary>
        public void RemoveAndMove(List<Bookmark> bookmarks)
        {
            bookmarks.RemoveAll(b => Removed.Contains(b.Id));
            foreach (var bookmark in bookmarks)
            {
                if (Moved.TryGetValue(bookmark.Id, out var time))
                    bookmark.Time = time;
            }
        }
    }

    /// <summary>
    /// Merges the markers a game sent to the Steam timeline into the bookmarks an integration found on screen. The game
    /// knows what happened, so its markers decide how many kills, deaths and assists there were. The screen is only
    /// trusted for the times of kills inside a streak, since the game sends one marker for the whole streak.
    /// </summary>
    internal static class SteamTimelineReconciler
    {
        // How far an on-screen detection can be from the marker of the same event
        public static readonly TimeSpan Tolerance = TimeSpan.FromSeconds(4);

        // Between the kills added to a streak that has no duration
        private static readonly TimeSpan StreakSpacing = TimeSpan.FromMilliseconds(500);

        /// <param name="existing">The bookmarks so far, times relative to the recording.</param>
        /// <param name="marks">The markers inside the recording.</param>
        /// <param name="covered">
        /// The types the game sent markers of during its run. Bookmarks of other types are left alone, in case the game
        /// stopped sending a kind of marker.
        /// </param>
        /// <param name="coverage">When the timelines ran, relative to the recording. Bookmarks outside them are left alone.</param>
        /// <param name="streakWindow">How far apart the kills of one streak can be.</param>
        public static BookmarkChanges Reconcile(IReadOnlyList<Bookmark> existing, IReadOnlyList<TimelineMark> marks,
            IReadOnlyCollection<BookmarkType> covered, IReadOnlyList<(TimeSpan Start, TimeSpan End)> coverage, TimeSpan streakWindow)
        {
            var changes = new BookmarkChanges();
            foreach (var type in covered)
            {
                var unmatched = existing.Where(b => b.Type == type).OrderBy(b => b.Time).ToList();
                var typeMarks = marks.Where(m => m.Type == type).OrderBy(m => m.Time).ToList();

                // Single markers first, so a streak can't take the detection of a kill that has its own marker
                foreach (var mark in typeMarks.Where(m => !m.IsStreak))
                {
                    var match = unmatched
                        .Where(b => Distance(b.Time, mark.Time, mark.End) <= Tolerance)
                        .MinBy(b => Distance(b.Time, mark.Time, mark.End));
                    if (match == null)
                    {
                        changes.Added.Add(new Bookmark { Type = type, Time = mark.Time });
                        continue;
                    }

                    unmatched.Remove(match);
                    changes.Confirmed++;
                    if ((match.Time - mark.Time).Duration() > TimeSpan.FromMilliseconds(100))
                        changes.Moved[match.Id] = mark.Time;
                }

                foreach (var mark in typeMarks.Where(m => m.IsStreak))
                {
                    // Where the marker sits in its streak is unknown, so the streak can reach either way
                    var reach = streakWindow * (mark.Count - 1) + Tolerance;
                    var inStreak = unmatched
                        .Where(b => b.Time >= mark.Time - reach && b.Time <= mark.End + reach)
                        .OrderBy(b => Distance(b.Time, mark.Time, mark.End))
                        .ToList();
                    if (!mark.AtLeast)
                        inStreak = [.. inStreak.Take(mark.Count)];

                    foreach (var bookmark in inStreak)
                        unmatched.Remove(bookmark);
                    changes.Confirmed += inStreak.Count;

                    // One slot per kill across the streak, each detection takes its nearest and the rest are added
                    var slots = Enumerable.Range(0, mark.Count)
                        .Select(i => mark.Duration > TimeSpan.Zero && mark.Count > 1
                            ? mark.Time + mark.Duration * ((double)i / (mark.Count - 1))
                            : mark.Time + StreakSpacing * i)
                        .ToList();
                    foreach (var bookmark in inStreak)
                    {
                        if (slots.Count > 0)
                            slots.Remove(slots.MinBy(s => (s - bookmark.Time).Duration()));
                    }
                    foreach (var slot in slots)
                        changes.Added.Add(new Bookmark { Type = type, Time = slot });
                }

                // Detections the game has no marker for
                foreach (var bookmark in unmatched)
                {
                    if (coverage.Any(c => bookmark.Time >= c.Start - Tolerance && bookmark.Time <= c.End + Tolerance))
                        changes.Removed.Add(bookmark.Id);
                }
            }

            return changes;
        }

        private static TimeSpan Distance(TimeSpan time, TimeSpan start, TimeSpan end) =>
            time < start ? start - time : time > end ? time - end : TimeSpan.Zero;
    }
}
