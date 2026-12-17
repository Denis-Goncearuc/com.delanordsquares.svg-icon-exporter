using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace DelanordSquares.SvgIconExporter
{
    /// <summary>Exported PNG size in pixels. Serialized by value.</summary>
    public enum IconSize
    {
        Px32 = 32,
        Px64 = 64,
        Px128 = 128,
        Px256 = 256,
        Px512 = 512,
        Px1024 = 1024,
    }

    /// <summary>
    ///     A reusable look for exported icons: fill, gradient, stroke, padding, size and output folder.
    ///     The SVG Icon Exporter window edits the selected style in place, so its settings survive reloads,
    ///     and every icon exported with it remembers the style so <see cref="ReexportIcons"/> can redo them.
    /// </summary>
    [CreateAssetMenu(menuName = "Delanord Squares/SVG Icon Style", fileName = "SvgIconStyle")]
    public class SvgIconStyle : ScriptableObject
    {
        [Tooltip("Replace the icon's own fill colors.")]
        public bool overrideFill;

        [Tooltip("Fill with a gradient instead of one color.")]
        public bool useGradient;

        public Color fillColor = Color.white;

        public Gradient gradient = DefaultGradient();

        [Range(0f, 360f)] public float gradientAngle;

        [Tooltip("Add an outline, or replace the icon's own one.")]
        public bool overrideStroke;

        public Color strokeColor = Color.black;

        [Tooltip("Outline width in SVG units (most icon sets are 24 units wide).")]
        [Range(0f, 60f)] public float strokeWidth = 10f;

        [Tooltip("Some icon sets draw a full-canvas square behind the icon. Hide it.")]
        public bool skipBackgroundTile;

        [Tooltip("Empty space around the icon, as a fraction of its size.")]
        [Range(0f, 0.3f)] public float padding = 0.08f;

        public IconSize size = IconSize.Px256;

        [Tooltip("Project folder the PNGs are written to.")]
        public string outputFolder = "Assets/Art/UI/Icons";

        public int Pixels => (int)size;

        public SvgIconRasterizer.Options ToOptions(Color currentColorFallback) => new()
        {
            OverrideFill = overrideFill,
            FillColor = fillColor,
            UseGradient = useGradient,
            Gradient = gradient,
            GradientAngle = gradientAngle,
            OverrideStroke = overrideStroke,
            StrokeColor = strokeColor,
            StrokeWidth = strokeWidth,
            SkipBackgroundTile = skipBackgroundTile,
            Padding = padding,
            CurrentColorFallback = currentColorFallback,
        };

        /// <summary>Changes whenever a setting that affects the picture changes (size and folder excluded).</summary>
        public string LookKey => string.Join("|", overrideFill, fillColor, useGradient, GradientKey(gradient),
            gradientAngle, overrideStroke, strokeColor, strokeWidth, skipBackgroundTile, padding);

        public static Gradient DefaultGradient()
        {
            var g = new Gradient();
            g.SetKeys(
                new[] { new GradientColorKey(new Color(1f, 0.45f, 0.1f), 0f), new GradientColorKey(new Color(1f, 0.85f, 0.2f), 1f) },
                new[] { new GradientAlphaKey(1f, 0f), new GradientAlphaKey(1f, 1f) });
            return g;
        }

        private static string GradientKey(Gradient g)
        {
            if (g == null) return "null";
            var sb = new System.Text.StringBuilder();
            foreach (var ck in g.colorKeys) sb.Append(ck.color).Append(':').Append(ck.time).Append(';');
            foreach (var ak in g.alphaKeys) sb.Append(ak.alpha).Append(':').Append(ak.time).Append(';');
            return sb.ToString();
        }

        // ---------------------------------------------------------------- buttons (Inspector / Sasquatch)

        /// <summary>Menu: browse for a folder, or pick one of the Icon Assigner's icon library folders.</summary>
        public void ChooseOutputFolder()
        {
            var menu = new GenericMenu();
            menu.AddItem(new GUIContent("Browse…"), false, BrowseOutputFolder);

            var libraryFolders = IconAssignerLibraryFolders();
            if (libraryFolders.Count > 0) menu.AddSeparator("");
            foreach (string folder in libraryFolders)
            {
                string f = folder;
                menu.AddItem(new GUIContent("Icon Assigner library/" + f.Replace('/', '∕')), outputFolder == f, () => SetOutputFolder(f));
            }
            menu.ShowAsContext();
        }

        private void BrowseOutputFolder()
        {
            string projectRoot = Path.GetDirectoryName(Application.dataPath)!.Replace('\\', '/');
            string start = Directory.Exists(outputFolder) ? outputFolder : "Assets";
            string picked = EditorUtility.OpenFolderPanel("Icon output folder", start, "");
            if (string.IsNullOrEmpty(picked)) return;
            picked = picked.Replace('\\', '/');
            if (!picked.StartsWith(projectRoot + "/Assets"))
            {
                EditorUtility.DisplayDialog("SVG Icon Exporter", "Pick a folder inside this project's Assets folder.", "OK");
                return;
            }
            SetOutputFolder(picked.Substring(projectRoot.Length + 1));
        }

        private void SetOutputFolder(string folder)
        {
            Undo.RecordObject(this, "Icon output folder");
            outputFolder = folder;
            EditorUtility.SetDirty(this);
        }

        /// <summary>Re-renders every PNG exported with this style, with its current settings.</summary>
        public void ReexportIcons()
        {
            var icons = SvgIconExport.FindExported(this);
            if (icons.Count == 0)
            {
                EditorUtility.DisplayDialog("SVG Icon Exporter", $"No icons were exported with {name} yet.", "OK");
                return;
            }
            if (!EditorUtility.DisplayDialog("SVG Icon Exporter",
                    $"Re-export {icons.Count} icon(s) made with {name}? Each PNG is replaced in place.", "Re-export", "Cancel"))
                return;
            int done = SvgIconExport.Reexport(icons, this);
            Debug.Log($"SVG Icon Exporter: re-exported {done} of {icons.Count} icon(s) with {name}.");
        }

        /// <summary>Icon library folders of the Icon Assigner package, when it is installed (found by reflection, no dependency).</summary>
        private static List<string> IconAssignerLibraryFolders()
        {
            var result = new List<string>();
            var type = AppDomain.CurrentDomain.GetAssemblies()
                .Select(a => a.GetType("DelanordSquares.IconAssigner.IconAssignmentConfig", false))
                .FirstOrDefault(t => t != null);
            var property = type?.GetProperty("IconFolders");
            if (property == null) return result;

            foreach (string guid in AssetDatabase.FindAssets("t:" + type.Name))
            {
                var config = AssetDatabase.LoadAssetAtPath(AssetDatabase.GUIDToAssetPath(guid), type);
                if (config != null && property.GetValue(config) is string[] folders)
                    foreach (string f in folders)
                        if (!result.Contains(f)) result.Add(f);
            }
            return result;
        }
    }
}
