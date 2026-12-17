using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityEngine.Networking;

namespace DelanordSquares.SvgIconExporter.Iconify
{
    /// <summary>Metadata for one Iconify icon set (a "package"), as returned by the collections endpoint.</summary>
    public readonly struct IconifyCollectionMeta
    {
        public readonly string Prefix;
        public readonly string Name;
        public readonly int Total;
        public readonly string AuthorName;
        public readonly string LicenseTitle;
        public readonly string LicenseUrl;

        public IconifyCollectionMeta(string prefix, string name, int total, string authorName, string licenseTitle, string licenseUrl)
        {
            Prefix = prefix;
            Name = name;
            Total = total;
            AuthorName = authorName;
            LicenseTitle = licenseTitle;
            LicenseUrl = licenseUrl;
        }
    }

    public readonly struct IconifySearchResult
    {
        public readonly string[] IconIds; // "prefix:name"
        public readonly int Total;

        public IconifySearchResult(string[] iconIds, int total)
        {
            IconIds = iconIds;
            Total = total;
        }
    }

    /// <summary>
    ///     Thin wrapper over the public Iconify Icon API (https://iconify.design/docs/api/)
    ///     for browsing its 200k+ icon catalog: listing icon sets, listing/searching the
    ///     icons within one, and fetching icon markup in bulk for grid thumbnails. Requires
    ///     network access. The icon-set list is cached in Library for a week; everything else
    ///     lives in memory for the current editor session.
    /// </summary>
    public static class IconifyApi
    {
        private const string ApiRoot = "https://api.iconify.design";

        private const string CacheFolder = "Library/DelanordSquares/SvgIconExporter";
        private static readonly string CollectionsCache = CacheFolder + "/collections.json";
        private static readonly TimeSpan CollectionsCacheAge = TimeSpan.FromDays(7);

        /// <summary>
        ///     Lists every icon set (name, icon count, author, license) for the packages panel. Served from the
        ///     Library cache when it is less than a week old, unless <paramref name="refresh"/> is set.
        /// </summary>
        public static void GetCollections(Action<List<IconifyCollectionMeta>> onSuccess, Action<string> onError, bool refresh = false)
        {
            if (!refresh && File.Exists(CollectionsCache) &&
                DateTime.UtcNow - File.GetLastWriteTimeUtc(CollectionsCache) < CollectionsCacheAge)
            {
                try
                {
                    onSuccess?.Invoke(ParseCollections(File.ReadAllText(CollectionsCache)));
                    return;
                }
                catch
                {
                    // Corrupt cache: fall through and download again.
                }
            }

            Get($"{ApiRoot}/collections", text =>
            {
                var list = ParseCollections(text);
                try
                {
                    Directory.CreateDirectory(CacheFolder);
                    File.WriteAllText(CollectionsCache, text);
                }
                catch
                {
                    // The cache is only a speed-up.
                }
                onSuccess?.Invoke(list);
            }, onError);
        }

        private static List<IconifyCollectionMeta> ParseCollections(string text)
        {
            var root = JObject.Parse(text);
            var list = new List<IconifyCollectionMeta>();
            foreach (var prop in root.Properties())
            {
                if (prop.Value is not JObject c) continue;
                if ((bool?)c["hidden"] == true) continue;
                string name = (string)c["name"] ?? prop.Name;
                int total = (int?)c["total"] ?? 0;
                string author = (string)c["author"]?["name"] ?? "Unknown";
                string licenseTitle = (string)c["license"]?["title"] ?? "Unknown";
                string licenseUrl = (string)c["license"]?["url"] ?? "";
                list.Add(new IconifyCollectionMeta(prop.Name, name, total, author, licenseTitle, licenseUrl));
            }
            list.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
            return list;
        }

        /// <summary>Lists every icon name (unprefixed) belonging to one set, for browsing it without a search query.</summary>
        public static void GetCollectionIconNames(string prefix, Action<string[]> onSuccess, Action<string> onError)
        {
            Get($"{ApiRoot}/collection?prefix={Uri.EscapeDataString(prefix)}", text =>
            {
                var root = JObject.Parse(text);
                var names = new HashSet<string>();

                if (root["uncategorized"] is JArray uncategorized)
                    foreach (var n in uncategorized) names.Add((string)n);

                if (root["categories"] is JObject categories)
                    foreach (var cat in categories.Properties())
                        if (cat.Value is JArray catNames)
                            foreach (var n in catNames) names.Add((string)n);

                if (root["aliases"] is JObject aliases)
                    foreach (var alias in aliases.Properties())
                        names.Add(alias.Name);

                var sorted = names.ToArray();
                Array.Sort(sorted, StringComparer.OrdinalIgnoreCase);
                onSuccess?.Invoke(sorted);
            }, onError);
        }

        /// <summary>Keyword search across the catalog, optionally restricted to one icon set, paginated via start/limit.</summary>
        public static void Search(string query, string prefixFilter, int limit, int start, Action<IconifySearchResult> onSuccess, Action<string> onError)
        {
            string url = $"{ApiRoot}/search?query={Uri.EscapeDataString(query)}&limit={limit}&start={start}";
            if (!string.IsNullOrEmpty(prefixFilter))
                url += $"&prefix={Uri.EscapeDataString(prefixFilter)}";

            Get(url, text =>
            {
                var root = JObject.Parse(text);
                var icons = root["icons"]?.ToObject<string[]>() ?? Array.Empty<string>();
                int total = root["total"]?.ToObject<int?>() ?? icons.Length;
                onSuccess?.Invoke(new IconifySearchResult(icons, total));
            }, onError);
        }

        /// <summary>
        ///     Fetches icon body markup for many icons from one set in a single request, and
        ///     wraps each into standalone SVG text keyed by "prefix:name" - used to populate
        ///     grid thumbnails (and, once cached, the edit/export preview) without one round
        ///     trip per icon.
        /// </summary>
        public static void FetchIconsBulk(string prefix, IEnumerable<string> names, Action<Dictionary<string, string>> onSuccess, Action<string> onError)
        {
            string iconsParam = string.Join(",", names.Select(Uri.EscapeDataString));
            string url = $"{ApiRoot}/{Uri.EscapeDataString(prefix)}.json?icons={iconsParam}";

            Get(url, text =>
            {
                var root = JObject.Parse(text);
                float defaultWidth = (float?)root["width"] ?? 24f;
                float defaultHeight = (float?)root["height"] ?? 24f;

                // Icon sets store shared glyphs once and reference them elsewhere via
                // "aliases" (a bare rename, or a rename plus hFlip/vFlip/rotate) instead of
                // duplicating the body - e.g. solar's "4k-bold" is an alias of "four-k-bold".
                // Resolve those against the icons collected below so aliased names still get
                // a thumbnail/preview instead of silently having no SVG.
                var bodies = new Dictionary<string, (string body, float w, float h)>();
                if (root["icons"] is JObject icons)
                {
                    foreach (var prop in icons.Properties())
                    {
                        if (prop.Value is not JObject icon) continue;
                        string body = (string)icon["body"] ?? "";
                        float w = (float?)icon["width"] ?? defaultWidth;
                        float h = (float?)icon["height"] ?? defaultHeight;
                        bodies[prop.Name] = (body, w, h);
                    }
                }

                var result = new Dictionary<string, string>();
                foreach (var kv in bodies)
                    result[$"{prefix}:{kv.Key}"] = BuildSvg(kv.Value.body, kv.Value.w, kv.Value.h, false, false, 0);

                if (root["aliases"] is JObject aliases)
                {
                    foreach (var prop in aliases.Properties())
                    {
                        if (prop.Value is not JObject alias) continue;
                        string parent = (string)alias["parent"];
                        if (parent == null || !bodies.TryGetValue(parent, out var b)) continue;
                        bool hFlip = (bool?)alias["hFlip"] ?? false;
                        bool vFlip = (bool?)alias["vFlip"] ?? false;
                        int rotate = (int?)alias["rotate"] ?? 0;
                        result[$"{prefix}:{prop.Name}"] = BuildSvg(b.body, b.w, b.h, hFlip, vFlip, rotate);
                    }
                }

                onSuccess?.Invoke(result);
            }, onError);
        }

        private static string BuildSvg(string body, float w, float h, bool hFlip, bool vFlip, int rotate)
        {
            if (!hFlip && !vFlip && rotate == 0)
                return $"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 {w} {h}\">{body}</svg>";

            float cx = w / 2f, cy = h / 2f;
            var parts = new List<string>();
            if (rotate != 0) parts.Add($"rotate({rotate * 90} {cx} {cy})");
            if (hFlip) parts.Add($"translate({w} 0) scale(-1 1)");
            if (vFlip) parts.Add($"translate(0 {h}) scale(1 -1)");
            string transformAttr = string.Join(" ", parts);
            return $"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 {w} {h}\"><g transform=\"{transformAttr}\">{body}</g></svg>";
        }

        private static void Get(string url, Action<string> onSuccess, Action<string> onError)
        {
            var req = UnityWebRequest.Get(url);
            req.SendWebRequest().completed += _ =>
            {
                using (req)
                {
                    if (req.result != UnityWebRequest.Result.Success)
                    {
                        onError?.Invoke(req.error);
                        return;
                    }
                    try
                    {
                        onSuccess?.Invoke(req.downloadHandler.text);
                    }
                    catch (Exception e)
                    {
                        onError?.Invoke($"Failed to parse response from {url}: {e.Message}");
                    }
                }
            };
        }
    }
}
