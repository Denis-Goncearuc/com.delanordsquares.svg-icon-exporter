using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace DelanordSquares.SvgIconExporter
{
    /// Creates the project's SvgIconStyle when the package is imported, unless the project already has one.
    /// It goes to Assets/Data/Settings when the project has an Assets/Data folder, else to Assets/Settings.
    [InitializeOnLoad]
    public static class SvgIconExporterSetup
    {
        private const string SessionKey = "DelanordSquares.SvgIconExporter.SetupDone";

        static SvgIconExporterSetup()
        {
            if (SessionState.GetBool(SessionKey, false)) return;
            EditorApplication.delayCall += EnsureProjectSettings;
        }

        /// Assets/Data/Settings when the project has an Assets/Data folder, else Assets/Settings. Created if missing.
        public static string SettingsFolder
        {
            get
            {
                var folder = AssetDatabase.IsValidFolder("Assets/Data") ? "Assets/Data/Settings" : "Assets/Settings";
                if (!AssetDatabase.IsValidFolder(folder))
                    AssetDatabase.CreateFolder(Path.GetDirectoryName(folder)!.Replace('\\', '/'), Path.GetFileName(folder));
                return folder;
            }
        }

        /// Creates a SvgIconStyle asset in the settings folder.
        public static SvgIconStyle CreateSvgIconStyle()
        {
            var asset = ScriptableObject.CreateInstance<SvgIconStyle>();
            var path = AssetDatabase.GenerateUniqueAssetPath(SettingsFolder + "/SvgIconStyle.asset");
            AssetDatabase.CreateAsset(asset, path);
            AssetDatabase.SaveAssets();
            Debug.Log("[SvgIconExporter] Created " + path + ".");
            return asset;
        }

        private static void EnsureProjectSettings()
        {
            if (EditorApplication.isCompiling || EditorApplication.isUpdating)
            {
                EditorApplication.delayCall += EnsureProjectSettings; // still importing: try again later
                return;
            }

            SessionState.SetBool(SessionKey, true);
            if (!AssetDatabase.FindAssets("t:SvgIconStyle").Any()) CreateSvgIconStyle();
        }
    }
}
