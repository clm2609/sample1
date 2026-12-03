using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Build.Profile;
using UnityEngine;

namespace Unity.Pipeline.Editor.Previews
{
    /// <summary>
    /// Reads and writes the Scene Preview settings asset (<see cref="ScenePreviewSettingsAsset"/>) the
    /// importers depend on: the preview build profile and the assemblies a preview may contain.
    /// </summary>
    static class ScenePreviewSettings
    {
        internal const string AssetPath = "Assets/Settings/ScenePreview/ScenePreviewSettings.asset";

        /// <summary>
        /// Scripting define of the preview build profile. The Scene Preview runtime assemblies compile
        /// into a player only when it is set, so the game's own builds leave them out.
        /// </summary>
        internal const string ScriptingDefine = "ENABLE_PIPELINE_SCENE_PREVIEW";

        static ScenePreviewSettingsAsset Load() => AssetDatabase.LoadAssetAtPath<ScenePreviewSettingsAsset>(AssetPath);

        static ScenePreviewSettingsAsset LoadOrCreate()
        {
            var settings = Load();
            if (settings != null)
                return settings;

            CreateFolders(Path.GetDirectoryName(AssetPath).Replace('\\', '/'));
            settings = ScriptableObject.CreateInstance<ScenePreviewSettingsAsset>();
            AssetDatabase.CreateAsset(settings, AssetPath);
            return settings;
        }

        static void CreateFolders(string folder)
        {
            if (AssetDatabase.IsValidFolder(folder))
                return;
            var parent = Path.GetDirectoryName(folder).Replace('\\', '/');
            CreateFolders(parent);
            AssetDatabase.CreateFolder(parent, Path.GetFileName(folder));
        }

        static void Save(ScenePreviewSettingsAsset settings)
        {
            EditorUtility.SetDirty(settings);
            AssetDatabase.SaveAssetIfDirty(settings);
        }

        /// <summary>The configured preview build profile's path, or an empty string when none is set or it no longer exists.</summary>
        internal static string ConfiguredBuildProfilePath
        {
            get
            {
                var settings = Load();
                return settings == null || string.IsNullOrEmpty(settings.BuildProfileGuid)
                    ? string.Empty
                    : AssetDatabase.GUIDToAssetPath(settings.BuildProfileGuid);
            }
        }

        /// <summary>Where the build profile a preview is built against comes from.</summary>
        internal enum BuildProfileSource
        {
            /// <summary>No build profile.</summary>
            None,
            /// <summary>The active build profile, because it carries Scene Preview settings.</summary>
            Active,
            /// <summary>The configured preview build profile.</summary>
            Configured,
            /// <summary>The active build profile, because none is configured and it carries no settings.</summary>
            ActiveFallback
        }

        /// <summary>
        /// The build profile previews are built against: the active one when it carries Scene Preview
        /// settings, which marks it as a preview profile; else the configured preview build profile; else the
        /// active one, with a warning. Empty when none exists.
        /// </summary>
        internal static string ResolveBuildProfilePath(out BuildProfileSource source)
        {
            var active = ScenePreviewEngine.GetActiveBuildProfile();
            var activePath = active != null ? AssetDatabase.GetAssetPath(active) : string.Empty;
            if (!string.IsNullOrEmpty(activePath) && ScenePreviewProfiles.ReadFile(activePath).HasSettings)
            {
                source = BuildProfileSource.Active;
                return activePath;
            }

            var configured = ConfiguredBuildProfilePath;
            if (!string.IsNullOrEmpty(configured))
            {
                source = BuildProfileSource.Configured;
                return configured;
            }
            source = string.IsNullOrEmpty(activePath) ? BuildProfileSource.None : BuildProfileSource.ActiveFallback;
            return activePath;
        }

        /// <summary>A sentence saying which build profile previews use now, and why.</summary>
        internal static string DescribeResolvedProfile()
        {
            var path = ResolveBuildProfilePath(out var source);
            switch (source)
            {
                case BuildProfileSource.Active:
                    return $"Previews use '{path}': the active build profile, which carries Scene Preview settings.";
                case BuildProfileSource.Configured:
                    return $"Previews use '{path}': the Preview Build Profile. The active build profile, if any, carries no Scene Preview settings.";
                case BuildProfileSource.ActiveFallback:
                    return $"Previews use '{path}': the active build profile, because no Preview Build Profile is set and it carries no Scene Preview settings.";
                default:
                    return "Previews cannot be built: no build profile is active with Scene Preview settings, and no Preview Build Profile is set.";
            }
        }

        /// <summary>Set the preview build profile, creating the settings asset if needed. Empty clears it.</summary>
        internal static void SetBuildProfilePath(string buildProfilePath)
        {
            var settings = LoadOrCreate();
            settings.BuildProfileGuid = string.IsNullOrEmpty(buildProfilePath)
                ? string.Empty
                : AssetDatabase.AssetPathToGUID(buildProfilePath);
            Save(settings);
            ScenePreviewProfileKey.Register();
        }

        /// <summary>The assemblies a preview may contain. Empty, meaning no filtering, when none are set.</summary>
        internal static IReadOnlyList<string> PreservedAssemblies =>
            Load()?.PreservedAssemblies ?? Array.Empty<string>();

        /// <summary>Set the assemblies a preview may contain, creating the settings asset if needed.</summary>
        internal static void SetPreservedAssemblies(IEnumerable<string> assemblies)
        {
            var settings = LoadOrCreate();
            settings.SetPreservedAssemblies(assemblies);
            Save(settings);
        }

        /// <summary>The active build profile when it is a preview profile, configured or carrying Scene Preview settings, else null.</summary>
        internal static BuildProfile ActivePreviewBuildProfile()
        {
            var active = ScenePreviewEngine.GetActiveBuildProfile();
            if (active == null)
                return null;
            var path = AssetDatabase.GetAssetPath(active);
            return path == ConfiguredBuildProfilePath || ScenePreviewProfiles.ReadFile(path).HasSettings ? active : null;
        }

        internal static bool HasScriptingDefine(BuildProfile profile) =>
            profile.scriptingDefines != null && profile.scriptingDefines.Contains(ScriptingDefine);

        /// <summary>Add <see cref="ScriptingDefine"/> to the profile. Scripts recompile when the profile is active.</summary>
        internal static void AddScriptingDefine(BuildProfile profile)
        {
            if (!HasScriptingDefine(profile))
                profile.scriptingDefines = (profile.scriptingDefines ?? Array.Empty<string>()).Append(ScriptingDefine).ToArray();
        }
    }
}
