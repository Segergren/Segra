using Segra.Backend.Core.Models;

namespace Segra.Backend.Games.SteamTimeline
{
    /// <summary>
    /// Maps a timeline marker to a bookmark. The first rule that matches an event wins.
    /// </summary>
    /// <param name="Icon">The icon the game gives the marker, which is not translated. A leading * matches any start.</param>
    internal sealed record SteamTimelineRule(string Icon, BookmarkType Type)
    {
        /// <summary>The English title, for markers that share an icon and differ only by title.</summary>
        public string? Title { get; init; }

        public int? Priority { get; init; }

        public int? MinPriority { get; init; }

        /// <summary>How many events of the type the marker stands for, such as 3 for a triple kill.</summary>
        public int Count { get; init; } = 1;

        /// <summary>The marker stands for at least <see cref="Count"/> events, for streaks without an exact size.</summary>
        public bool AtLeast { get; init; }

        public bool Matches(SteamTimelineEvent timelineEvent) =>
            (Icon.StartsWith('*') ? timelineEvent.Icon.EndsWith(Icon[1..], StringComparison.Ordinal) : timelineEvent.Icon == Icon) &&
            (Title == null || string.Equals(timelineEvent.Title, Title, StringComparison.OrdinalIgnoreCase)) &&
            (Priority == null || timelineEvent.Priority == Priority) &&
            (MinPriority == null || timelineEvent.Priority >= MinPriority);
    }

    /// <param name="IsEnabled">The game's integration setting, so turning the integration off also stops the timeline bookmarks.</param>
    /// <param name="StreakWindow">How close together kills have to be for the game to group them into one streak marker.</param>
    internal sealed record SteamTimelineGame(int AppId, string Name, Func<GameIntegrations, bool> IsEnabled, TimeSpan StreakWindow, IReadOnlyList<SteamTimelineRule> Rules)
    {
        public SteamTimelineRule? FindRule(SteamTimelineEvent timelineEvent) => Rules.FirstOrDefault(r => r.Matches(timelineEvent));
    }

    /// <summary>
    /// The games whose timeline markers become bookmarks. Every other Steam game only has its markers logged, which is
    /// what a new entry here is written from. Games with an integration that reads the game itself, like Counter-Strike 2
    /// and Dota 2, don't need one.
    /// </summary>
    internal static class SteamTimelineGames
    {
        private static readonly SteamTimelineGame[] _games =
        [
            // From the game's DT_TimelineMarkers table (Season 3). Kills within 10 s of the last one are grouped into one
            // marker that replaces their "Killed {Victim}" markers. All tiers share the wd-kill icon, so outside English
            // only the priority tells them apart: 200 for a kill, 250 for a double, 300 for three or more.
            new(1867240, "WARDOGS", i => i.Wardogs.Enabled, TimeSpan.FromSeconds(10),
            [
                new("wd-kill", BookmarkType.Kill) { Title = "Double Kill", Count = 2 },
                new("wd-kill", BookmarkType.Kill) { Title = "Triple Kill", Count = 3 },
                new("wd-kill", BookmarkType.Kill) { Title = "Quad Kill", Count = 4 },
                new("wd-kill", BookmarkType.Kill) { Title = "Multi-Kill", Count = 5, AtLeast = true },
                new("wd-kill", BookmarkType.Kill) { MinPriority = 300, Count = 3, AtLeast = true },
                new("wd-kill", BookmarkType.Kill) { MinPriority = 250, Count = 2 },
                new("wd-kill", BookmarkType.Kill),
                new("wd-assist", BookmarkType.Assist),
                new("wd-killed", BookmarkType.Death),
            ]),

            // From client.dll (2026-11-28). A kill is only sent for the local player's final blow, its icon is the victim's
            // hero portrait (hero_inferno becomes inferno_sm). Objectives (objective_t1-t4, patron_t1-t2, priority 101)
            // have no bookmark type, and assists are not sent at all.
            new(1422450, "Deadlock", i => i.Deadlock.Enabled, TimeSpan.Zero,
            [
                new("*_sm", BookmarkType.Kill) { Priority = 100 },
                new("death", BookmarkType.Death),
            ]),
        ];

        public static SteamTimelineGame? Find(int appId) => _games.FirstOrDefault(g => g.AppId == appId);
    }
}
