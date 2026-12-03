using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEditor.Build.Profile;
using UnityEditorInternal;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Unity.Pipeline.Editor.Previews
{
    /// <summary>
    /// Reads and edits the <see cref="ScenePreviewProfileSettings"/> component of build profiles. Build profiles
    /// take components from Unity 6000.7, so earlier editors cannot add or remove them. Reading goes through the
    /// profile's file, which works in import workers and for a component a newer editor committed.
    /// </summary>
    static class ScenePreviewProfiles
    {
        internal const int WebGlMaxTextureSize = 512;

#if UNITY_6000_7_OR_NEWER
        internal static readonly bool IsSupported = true;
#else
        internal static readonly bool IsSupported = false;
#endif

        /// <summary>What a build profile's file holds of the Scene Preview settings.</summary>
        internal readonly struct FileSettings
        {
            internal FileSettings(bool hasSettings, int maxTextureSize, string referencePath, bool brokenReference, string referenceGuid = null)
            {
                HasSettings = hasSettings;
                MaxTextureSize = maxTextureSize;
                ReferencePath = referencePath;
                BrokenReference = brokenReference;
                ReferenceGuid = referenceGuid;
            }

            /// <summary>The profile carries the component, in its file or by reference.</summary>
            internal bool HasSettings { get; }
            internal int MaxTextureSize { get; }
            /// <summary>The asset holding the settings when the component refers to one, else null.</summary>
            internal string ReferencePath { get; }
            /// <summary>The component refers to an asset that no longer exists.</summary>
            internal bool BrokenReference { get; }
            /// <summary>GUID of the asset the component refers to, kept when that asset is gone, else null.</summary>
            internal string ReferenceGuid { get; }
        }

        /// <summary>One build profile of the project and its settings.</summary>
        internal readonly struct Entry
        {
            internal Entry(string path, FileSettings info)
            {
                Path = path;
                Info = info;
            }

            internal string Path { get; }
            internal FileSettings Info { get; }
            internal string Name => System.IO.Path.GetFileNameWithoutExtension(Path);
        }

        static List<Entry> s_Entries;

        /// <summary>The cap a new component starts with: WebGL players are small by default.</summary>
        internal static int DefaultMaxTextureSize(BuildTarget? target) => target == BuildTarget.WebGL ? WebGlMaxTextureSize : 0;

        internal static int DefaultMaxTextureSize(BuildProfile profile) =>
            DefaultMaxTextureSize(ScenePreviewEngine.GetBuildProfileTarget(profile));

        /// <summary>The project's build profiles and their settings, read again after a project change.</summary>
        internal static IReadOnlyList<Entry> Entries()
        {
            if (s_Entries != null)
                return s_Entries;
            var entries = new List<Entry>();
            foreach (var guid in AssetDatabase.FindAssets("t:BuildProfile"))
            {
                var path = AssetDatabase.GUIDToAssetPath(guid);
                if (!string.IsNullOrEmpty(path))
                    entries.Add(new Entry(path, ReadFile(path)));
            }
            entries.Sort((a, b) => string.CompareOrdinal(a.Path, b.Path));
            s_Entries = entries;
            return s_Entries;
        }

        /// <summary>Forget the cached profiles, after the project's assets changed.</summary>
        internal static void Invalidate() => s_Entries = null;

        /// <summary>True when any build profile of the project carries Scene Preview settings.</summary>
        internal static bool AnyHasSettings() => Entries().Any(e => e.Info.HasSettings);

        /// <summary>Read the Scene Preview settings from a build profile's file, without loading the profile through the AssetDatabase.</summary>
        internal static FileSettings ReadFile(string profilePath)
        {
            if (string.IsNullOrEmpty(profilePath) || !File.Exists(profilePath))
                return default;
            var objects = InternalEditorUtility.LoadSerializedFileAndForget(profilePath);
            try
            {
                return Read(objects, profilePath);
            }
            finally
            {
                DestroyAll(objects);
            }
        }

        /// <summary>Find the Scene Preview settings among the objects of a build profile's file.</summary>
        internal static FileSettings Read(Object[] objects, string profilePath = null)
        {
            var own = objects.OfType<ScenePreviewProfileSettings>().FirstOrDefault();
            if (own != null)
                return new FileSettings(true, own.MaxTextureSize, null, false);

            foreach (var proxy in objects.Where(o => o != null && o.GetType().Name == "ReferencedComponent"))
            {
                var serialized = new SerializedObject(proxy);
                var type = serialized.FindProperty("m_ReferenceType")?.objectReferenceValue as MonoScript;
                if (type == null || type.GetClass() != typeof(ScenePreviewProfileSettings))
                    continue;
                var referenced = serialized.FindProperty("m_Reference")?.objectReferenceValue as ScenePreviewProfileSettings;
                if (referenced != null)
                {
                    var path = AssetDatabase.GetAssetPath(referenced);
                    return new FileSettings(true, referenced.MaxTextureSize, path, false, AssetDatabase.AssetPathToGUID(path));
                }
                // The asset is gone, but the reference still names it: restoring it must redo what was built without it.
                return new FileSettings(true, 0, null, true, ReadMissingReferenceGuid(profilePath, AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(type))));
            }
            return default;
        }

        // The loaded reference does not say which asset it lost, so read it from the file, when that is text.
        static string ReadMissingReferenceGuid(string profilePath, string scriptGuid)
        {
            if (string.IsNullOrEmpty(profilePath) || !File.Exists(profilePath))
                return null;
            foreach (var document in File.ReadAllText(profilePath).Split(new[] { "\n--- " }, StringSplitOptions.None))
            {
                if (!document.Contains("m_ReferenceType:") || (!string.IsNullOrEmpty(scriptGuid) && !document.Contains(scriptGuid)))
                    continue;
                var match = Regex.Match(document, @"m_Reference:\s*\{fileID:\s*-?\d+,\s*guid:\s*([0-9a-f]{32})");
                if (match.Success)
                    return match.Groups[1].Value;
            }
            return null;
        }

        internal static void DestroyAll(Object[] objects)
        {
            foreach (var o in objects)
            {
                if (o != null)
                    Object.DestroyImmediate(o, true);
            }
        }

        /// <summary>The profile's Scene Preview settings, which may live in another asset the profile refers to, or null when it has none.</summary>
        internal static ScenePreviewProfileSettings Get(BuildProfile profile)
        {
#if UNITY_6000_7_OR_NEWER
            return profile != null ? profile.GetComponent<ScenePreviewProfileSettings>() : null;
#else
            return null;
#endif
        }

        /// <summary>Attach Scene Preview settings to the profile and save it. Returns the existing settings when it has them, and null when the editor takes no components.</summary>
        internal static ScenePreviewProfileSettings Add(BuildProfile profile, int maxTextureSize)
        {
#if UNITY_6000_7_OR_NEWER
            var settings = Get(profile);
            if (settings != null)
                return settings;
            settings = ScriptableObject.CreateInstance<ScenePreviewProfileSettings>();
            settings.MaxTextureSize = maxTextureSize;
            profile.AddComponent(settings);
            Save(profile);
            return settings;
#else
            return null;
#endif
        }

        /// <summary>Detach the profile's Scene Preview settings, whether it holds them or refers to them, and save it.</summary>
        internal static void Remove(BuildProfile profile)
        {
#if UNITY_6000_7_OR_NEWER
            profile.RemoveComponent<ScenePreviewProfileSettings>();
            Save(profile);
#endif
        }

        /// <summary>Set the profile's cap, attaching the settings when it has none, and save the asset that holds them.</summary>
        internal static void SetMaxTextureSize(BuildProfile profile, int maxTextureSize)
        {
            var settings = Get(profile) ?? Add(profile, maxTextureSize);
            if (settings == null)
                return;
            Undo.RecordObject(settings, "Change Scene Preview Max Texture Size");
            settings.MaxTextureSize = maxTextureSize;
            EditorUtility.SetDirty(settings);
            var holder = AssetDatabase.GetAssetPath(settings);
            if (holder == AssetDatabase.GetAssetPath(profile))
                Save(profile);
            else
                AssetDatabase.SaveAssetIfDirty(settings);
            Changed();
        }

        static void Save(BuildProfile profile)
        {
            EditorUtility.SetDirty(profile);
            AssetDatabase.SaveAssetIfDirty(profile);
            Changed();
        }

        // Which profile previews use can change with a component, so the cache key follows.
        static void Changed()
        {
            Invalidate();
            ScenePreviewProfileKey.Register();
        }
    }
}
