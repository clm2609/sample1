using UnityEditor;
using UnityEditor.Build.Profile;
using UnityEngine;

namespace Unity.Pipeline.Editor.Previews
{
    /// <summary>
    /// Keys every Scene Preview import on the build profile it resolves to (<see cref="ScenePreviewSettings.ResolveBuildProfilePath"/>),
    /// so a result built under one profile is never served under another, while a change of the active profile
    /// that does not change that profile leaves results alone.
    /// </summary>
    static class ScenePreviewProfileKey
    {
        internal const string DependencyName = "ScenePreview/PreviewBuildProfile";

        static Hash128 s_Registered;
        static Hash128 s_Refreshed;

        /// <summary>The value the dependency takes: the GUID of the resolved build profile, or "none".</summary>
        internal static Hash128 CurrentHash()
        {
            var path = ScenePreviewSettings.ResolveBuildProfilePath(out _);
            var guid = string.IsNullOrEmpty(path) ? string.Empty : AssetDatabase.AssetPathToGUID(path);
            return Hash128.Compute(string.IsNullOrEmpty(guid) ? "none" : guid);
        }

        /// <summary>Register the dependency from the resolved build profile. True when its value changed.</summary>
        internal static bool Register()
        {
            // An import worker cannot register it, and reads the value the editor registered.
            if (AssetDatabase.IsAssetImportWorkerProcess())
                return false;
            var hash = CurrentHash();
            if (s_Registered == hash)
                return false;
            s_Registered = hash;
            AssetDatabase.RegisterCustomDependency(DependencyName, hash);
            return true;
        }

        /// <summary>
        /// Register the dependency, then refresh once for each value, so imports see it. The first value of a
        /// session refreshes too. Projects with no Scene Preview configuration are left alone.
        /// </summary>
        internal static void RegisterAndRefresh()
        {
            Register();
            if (s_Refreshed == s_Registered || !IsConfigured())
                return;
            s_Refreshed = s_Registered;
            AssetDatabase.Refresh();
        }

        static bool IsConfigured() =>
            !string.IsNullOrEmpty(ScenePreviewSettings.ConfiguredBuildProfilePath) || ScenePreviewProfiles.AnyHasSettings();

        [InitializeOnLoadMethod]
        static void RegisterOnLoad()
        {
            if (AssetDatabase.IsAssetImportWorkerProcess())
                return;
            Register();
#if UNITY_6000_7_OR_NEWER
            BuildProfile.activeProfileChanged += (_, __) =>
            {
                Register();
                EditorApplication.delayCall += RegisterAndRefresh;
            };
#endif
        }

        // A profile or the settings asset can change under version control, which can change what they resolve to.
        class Postprocessor : AssetPostprocessor
        {
            static void OnPostprocessAllAssets(string[] imported, string[] deleted, string[] moved, string[] movedFrom)
            {
                if (AssetDatabase.IsAssetImportWorkerProcess() || !(Touches(imported) || Touches(deleted) || Touches(moved)))
                    return;
                ScenePreviewProfiles.Invalidate();
                Register();
            }

            static bool Touches(string[] paths)
            {
                foreach (var path in paths)
                {
                    if (path.EndsWith(".asset", System.StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                return false;
            }
        }
    }
}
