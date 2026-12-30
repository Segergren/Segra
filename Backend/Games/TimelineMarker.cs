using Segra.Backend.Core.Models;

namespace Segra.Backend.Games
{
    /// <summary>
    /// A kind of marker an integration puts on the video timeline. Integrations define their markers in their own folder
    /// and the timeline draws what they say, so a new or changed marker needs no frontend change:
    /// <code>
    /// new TimelineMarker(BookmarkType.Kill) { Icon = MarkerIcons.Asset&lt;MyIntegration&gt;("headshot.svg"), Label = "Headshot" }
    /// </code>
    /// The bookmark keeps what it looks like, so saved videos show it without the integration running.
    /// </summary>
    /// <param name="Type">What the marker stands for, used by the timeline filters and auto highlights.</param>
    internal sealed record TimelineMarker(BookmarkType Type)
    {
        /// <summary>An icon from <see cref="MarkerIcons"/>, the type's icon when null.</summary>
        public string? Icon { get; init; }

        /// <summary>Shown when hovering the marker, the type's name when null.</summary>
        public string? Label { get; init; }

        /// <summary>The marker's color as "#RRGGBB", the timeline's own when null.</summary>
        public string? Color { get; init; }

        /// <param name="time">Time since the start of the recording.</param>
        public Bookmark At(TimeSpan time) => new() { Type = Type, Time = time, Icon = Icon, Label = Label, Color = Color };
    }
}
