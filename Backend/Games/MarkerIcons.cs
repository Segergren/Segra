using System.Reflection;
#if WINDOWS
using Segra.Backend.Games.SteamTimeline;
#endif

namespace Segra.Backend.Games
{
    /// <summary>
    /// The icons of <see cref="TimelineMarker"/>s. A bookmark names its icon as a string, which is resolved here when the
    /// timeline shows it:
    /// <list type="bullet">
    /// <item>"asset:&lt;folder&gt;/&lt;file&gt;", a file in Backend\Games\&lt;folder&gt;\Assets, built into Segra.</item>
    /// <item>"steam:&lt;appId&gt;/&lt;name&gt;", a game's own Steam timeline marker icon, see SteamMarkerIcons.</item>
    /// </list>
    /// </summary>
    internal static class MarkerIcons
    {
        private const string AssetPrefix = "asset:";
        private const string SteamPrefix = "steam:";

        /// <summary>An svg, png, jpg or webp file in the Assets folder next to the integration.</summary>
        public static string Asset<TIntegration>(string file) where TIntegration : Integration =>
            $"{AssetPrefix}{typeof(TIntegration).Namespace!.Split('.')[^1]}/{file}";

        public static string Steam(int appId, string name) => $"{SteamPrefix}{appId}/{name}";

        /// <summary>
        /// Returns the icon as an image, null when there is none by that name.
        /// </summary>
        public static (byte[] Image, string ContentType)? Get(string icon)
        {
            bool asset = icon.StartsWith(AssetPrefix, StringComparison.Ordinal);
            var path = asset ? icon[AssetPrefix.Length..]
                : icon.StartsWith(SteamPrefix, StringComparison.Ordinal) ? icon[SteamPrefix.Length..]
                // Videos saved before icons had a prefix hold "appId/name"
                : icon;

            if (path.Split('/', 2) is not [var source, var name])
                return null;
            if (asset)
                return GetAsset(source, name);
#if WINDOWS
            if (int.TryParse(source, out int appId))
                return SteamMarkerIcons.Get(appId, name);
#endif
            return null;
        }

        private static (byte[] Image, string ContentType)? GetAsset(string folder, string file)
        {
            var contentType = Path.GetExtension(file).ToLowerInvariant() switch
            {
                ".svg" => "image/svg+xml",
                ".png" => "image/png",
                ".jpg" or ".jpeg" => "image/jpeg",
                ".webp" => "image/webp",
                _ => null,
            };
            if (contentType == null)
                return null;

            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream($"Segra.Backend.Games.{folder}.Assets.{file}");
            if (stream == null)
                return null;

            var image = new byte[stream.Length];
            stream.ReadExactly(image);
            return (image, contentType);
        }
    }
}
