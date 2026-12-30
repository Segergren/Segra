using Segra.Backend.Core.Models;
using Segra.Backend.Games.SteamTimeline;

namespace Segra.Backend.Games.Deadlock
{
    /// <summary>
    /// Deadlock's timeline markers, shown with the game's own Steam timeline icons. To use an icon of ours instead, put
    /// it in the Assets folder here and set <c>Icon = MarkerIcons.Asset&lt;DeadlockIntegration&gt;("file.svg")</c>.
    /// </summary>
    internal static class DeadlockMarkers
    {
        private const int AppId = 1422450;

        // Heroes the timeline names differently from Steam's icon file: McGinnis and Grey Talon
        private static readonly Dictionary<string, string> IconNames = new()
        {
            ["forge_sm"] = "engineer_sm",
            ["orion_sm"] = "archer_sm",
        };

        /// <summary>
        /// The marker for a timeline event, null for events that get none. Events are told apart by icon, the titles
        /// are localized display text.
        /// </summary>
        public static TimelineMarker? For(SteamTimelineEvent timelineEvent)
        {
            BookmarkType? type = timelineEvent.Icon switch
            {
                "death" => BookmarkType.Death,
                // The killed hero's minimap icon, such as "atlas_sm"
                var icon when icon.EndsWith("_sm", StringComparison.Ordinal) => BookmarkType.Kill,
                var icon when icon.StartsWith("objective_", StringComparison.Ordinal) ||
                              icon.StartsWith("patron_", StringComparison.Ordinal) => BookmarkType.Objective,
                _ => null,
            };

            return type is BookmarkType marked
                ? new TimelineMarker(marked) { Icon = MarkerIcons.Steam(AppId, IconNames.GetValueOrDefault(timelineEvent.Icon, timelineEvent.Icon)) }
                : null;
        }
    }
}
