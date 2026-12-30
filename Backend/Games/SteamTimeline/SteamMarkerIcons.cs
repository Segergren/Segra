using Microsoft.Win32;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Segra.Backend.Games.SteamTimeline
{
    /// <summary>
    /// The icons a game uses for its Steam timeline markers. Steam downloads them for every game that has them, as one
    /// markers.svg in appcache\librarycache\&lt;appId&gt;, holding each icon under the name the markers give. They are
    /// read from there when shown, Segra ships none of them.
    /// </summary>
    internal static class SteamMarkerIcons
    {
        private const string PngPrefix = "data:image/png;base64,";
        private static readonly XNamespace Svg = "http://www.w3.org/2000/svg";
        private static readonly XNamespace XLink = "http://www.w3.org/1999/xlink";

        // The last file read, all icons of a game come from one
        private static readonly object _lock = new();
        private static (string Path, DateTime Written, XDocument Document)? _loaded;

        /// <summary>
        /// Returns an icon as a PNG or SVG image, null when Steam has no icon by that name.
        /// </summary>
        public static (byte[] Image, string ContentType)? Get(int appId, string name)
        {
            try
            {
                var icon = Load(appId)?.Root?.Elements(Svg + "defs").Elements()
                    .FirstOrDefault(e => (string?)e.Attribute("id") == name);
                if (icon == null)
                    return null;

                // Most icons are a single embedded PNG, the others are drawn on a 36x36 canvas
                var children = icon.Elements().ToList();
                if (children.Count == 1 && children[0].Name == Svg + "image" &&
                    (string?)children[0].Attribute(XLink + "href") is string href && href.StartsWith(PngPrefix, StringComparison.Ordinal))
                {
                    return (Convert.FromBase64String(href[PngPrefix.Length..]), "image/png");
                }

                var document = new XElement(Svg + "svg",
                    new XAttribute("viewBox", "0 0 36 36"),
                    new XAttribute("width", 128),
                    new XAttribute("height", 128),
                    icon);
                return (Encoding.UTF8.GetBytes(document.ToString(SaveOptions.DisableFormatting)), "image/svg+xml");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException or FormatException)
            {
                return null;
            }
        }

        private static XDocument? Load(int appId)
        {
            using var steam = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            if (steam?.GetValue("SteamPath") is not string steamPath)
                return null;

            var cache = Path.Combine(Path.GetFullPath(steamPath), "appcache", "librarycache", appId.ToString());
            if (!Directory.Exists(cache))
                return null;

            // A game that changes its icons gets a new folder next to the old one
            var file = new DirectoryInfo(cache).EnumerateFiles("markers.svg", SearchOption.AllDirectories)
                .MaxBy(f => f.LastWriteTimeUtc);
            if (file == null)
                return null;

            lock (_lock)
            {
                if (_loaded is not { } loaded || loaded.Path != file.FullName || loaded.Written != file.LastWriteTimeUtc)
                    _loaded = loaded = (file.FullName, file.LastWriteTimeUtc, XDocument.Load(file.FullName));

                return loaded.Document;
            }
        }
    }
}
