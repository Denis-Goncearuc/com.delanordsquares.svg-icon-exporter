using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace DelanordSquares.SvgIconExporter
{
    /// <summary>
    ///     Writes icons to PNG sprites. Each PNG remembers, in its importer's userData, the icon id, its SVG
    ///     and the style it was made with, so it can be re-exported later without the network.
    /// </summary>
    public static class SvgIconExport
    {
        private const string UserDataPrefix = "SvgIconExporter:";

        [Serializable]
        public class Record
        {
            public string iconId;
            public string styleGuid;
            public string svg;
        }

        public readonly struct ExportedIcon
        {
            public readonly string AssetPath;
            public readonly Record Record;
            public ExportedIcon(string assetPath, Record record) { AssetPath = assetPath; Record = record; }
        }

        /// <summary>The sprite colour used for SVGs that rely on "currentColor" (most single-colour icon sets).</summary>
        public static Color CurrentColorFallback => Color.white;

        public static string AssetPathFor(SvgIconStyle style, string fileName) =>
            Path.Combine(style.outputFolder, fileName + ".png").Replace('\\', '/');

        /// <summary>Renders and writes one icon, then imports it as a sprite. Returns the asset path.</summary>
        public static string Export(string iconId, string svgText, SvgIconStyle style, string assetPath)
        {
            var tex = SvgIconRasterizer.Render(svgText, style.ToOptions(CurrentColorFallback), style.Pixels);
            try
            {
                string folder = Path.GetDirectoryName(assetPath);
                if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);
                File.WriteAllBytes(assetPath, tex.EncodeToPNG());
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(tex);
            }

            AssetDatabase.ImportAsset(assetPath, ImportAssetOptions.ForceUpdate);
            if (AssetImporter.GetAtPath(assetPath) is TextureImporter importer)
            {
                importer.textureType = TextureImporterType.Sprite;
                importer.spriteImportMode = SpriteImportMode.Single;
                importer.alphaIsTransparency = true;
                importer.mipmapEnabled = false;
                importer.filterMode = FilterMode.Bilinear;
                importer.maxTextureSize = Mathf.Max(style.Pixels, 256);
                importer.textureCompression = TextureImporterCompression.Uncompressed;

                AssetDatabase.TryGetGUIDAndLocalFileIdentifier(style, out string styleGuid, out long _);
                importer.userData = UserDataPrefix + JsonUtility.ToJson(new Record { iconId = iconId, styleGuid = styleGuid, svg = svgText });
                importer.SaveAndReimport();
            }
            return assetPath;
        }

        public static bool TryGetRecord(string assetPath, out Record record)
        {
            record = null;
            if (AssetImporter.GetAtPath(assetPath) is not TextureImporter importer) return false;
            string data = importer.userData;
            if (string.IsNullOrEmpty(data) || !data.StartsWith(UserDataPrefix)) return false;
            try { record = JsonUtility.FromJson<Record>(data.Substring(UserDataPrefix.Length)); }
            catch { return false; }
            return record != null && !string.IsNullOrEmpty(record.svg);
        }

        /// <summary>Every PNG in the project exported with this style (any style when null).</summary>
        public static List<ExportedIcon> FindExported(SvgIconStyle style)
        {
            string wanted = null;
            if (style != null) AssetDatabase.TryGetGUIDAndLocalFileIdentifier(style, out wanted, out long _);

            var result = new List<ExportedIcon>();
            foreach (string guid in AssetDatabase.FindAssets("t:Texture2D", new[] { "Assets" }))
            {
                string path = AssetDatabase.GUIDToAssetPath(guid);
                if (!path.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) continue;
                if (!TryGetRecord(path, out var record)) continue;
                if (wanted != null && record.styleGuid != wanted) continue;
                result.Add(new ExportedIcon(path, record));
            }
            return result;
        }

        /// <summary>Re-renders the given PNGs in place with <paramref name="style"/>. Returns how many succeeded.</summary>
        public static int Reexport(IReadOnlyList<ExportedIcon> icons, SvgIconStyle style)
        {
            int done = 0;
            try
            {
                for (int i = 0; i < icons.Count; i++)
                {
                    var icon = icons[i];
                    if (EditorUtility.DisplayCancelableProgressBar("SVG Icon Exporter", icon.AssetPath, i / (float)icons.Count)) break;
                    try
                    {
                        Export(icon.Record.iconId, icon.Record.svg, style, icon.AssetPath);
                        done++;
                    }
                    catch (Exception e)
                    {
                        Debug.LogError($"SVG Icon Exporter: re-export of {icon.AssetPath} failed: {e.Message}");
                    }
                }
            }
            finally
            {
                EditorUtility.ClearProgressBar();
            }
            return done;
        }
    }
}
