using Segra.Backend.Core.Models;

namespace Segra.Backend.Games.SteamTimeline
{
    /// <summary>
    /// An integration that takes its bookmarks from the game's Steam timeline, in place of the
    /// <see cref="SteamTimelineGames"/> rules that correct bookmarks read on screen. <see cref="SteamTimelineService"/>
    /// reads the timeline once the game closes and asks the integration what is in it.
    /// </summary>
    internal interface ISteamTimelineSource
    {
        /// <summary>The marker for a timeline event, null for events that get no bookmark.</summary>
        TimelineMarker? GetMarker(SteamTimelineEvent timelineEvent);

        /// <summary>The matches in a timeline, with times since the start of the timeline.</summary>
        IEnumerable<GameMatch> GetMatches(SteamTimeline timeline);
    }

    internal static class SteamTimelineSourceImport
    {
        /// <summary>The bookmarks for a recording that ran from start to end, with times since its start.</summary>
        public static IEnumerable<Bookmark> Bookmarks(this ISteamTimelineSource source, IEnumerable<SteamTimeline> timelines, DateTime start, DateTime end)
        {
            foreach (var timeline in timelines)
            {
                foreach (var timelineEvent in timeline.Events)
                {
                    var time = timeline.Start + timelineEvent.Time;
                    if (time >= start && time <= end && source.GetMarker(timelineEvent) is TimelineMarker marker)
                        yield return marker.At(time - start);
                }
            }
        }

        /// <summary>The parts of the matches that a recording covers, with times since its start.</summary>
        public static IEnumerable<GameMatch> Matches(this ISteamTimelineSource source, IEnumerable<SteamTimeline> timelines, DateTime start, DateTime end)
        {
            foreach (var timeline in timelines)
            {
                foreach (var match in source.GetMatches(timeline))
                {
                    var shifted = match.Shifted(timeline.Start - start);
                    if (shifted.StartTime < TimeSpan.Zero)
                        shifted.StartTime = TimeSpan.Zero;
                    if (shifted.EndTime > end - start)
                        shifted.EndTime = end - start;
                    if (shifted.EndTime > shifted.StartTime)
                        yield return shifted;
                }
            }
        }
    }
}
