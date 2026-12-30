using System.Text.Json.Serialization;

namespace Segra.Backend.Core.Models
{
    public class Bookmark
    {
        private static readonly Random random = new();
        public int Id { get; set; } = random.Next(1, int.MaxValue);
        [JsonConverter(typeof(JsonStringEnumConverter))]
        public BookmarkType Type { get; set; }
        [JsonConverter(typeof(JsonStringEnumConverter))]
        public BookmarkSubtype? Subtype { get; set; }
        public TimeSpan Time { get; set; }
        // How the marker looks when its integration says so, see TimelineMarker
        public string? Icon { get; set; }
        public string? Label { get; set; }
        public string? Color { get; set; }

        // For another file, where the bookmark is at another time. Everything else comes along.
        public Bookmark CopyAt(TimeSpan time, bool keepId = false)
        {
            var copy = (Bookmark)MemberwiseClone();
            copy.Time = time;
            if (!keepId)
                copy.Id = random.Next(1, int.MaxValue);
            return copy;
        }
    }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum BookmarkType
    {
        Manual,
        [IncludeInHighlight] Kill,
        [IncludeInHighlight] Goal,
        Assist,
        Death,
        Objective
    }

    /// <summary>
    /// Marks a BookmarkType as one that should be included in auto-generated highlights.
    /// </summary>
    [AttributeUsage(AttributeTargets.Field)]
    public class IncludeInHighlightAttribute : Attribute { }

    public static class BookmarkTypeExtensions
    {
        /// <summary>
        /// Returns true if this bookmark type should be included in auto-generated highlights.
        /// </summary>
        public static bool IncludeInHighlight(this BookmarkType type) =>
            typeof(BookmarkType).GetField(type.ToString())!
                .GetCustomAttributes(typeof(IncludeInHighlightAttribute), false).Length > 0;
    }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum BookmarkSubtype
    {
        Headshot
    }
}
