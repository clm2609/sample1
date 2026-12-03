using System.Linq;
using UnityEditor;
using UnityEngine;

namespace Unity.Pipeline.Editor.Previews
{
    /// <summary>
    /// Saves an undone or redone edit of the Scene Preview settings. Imports read the saved files, and the settings
    /// page that made the edit may be closed by then, so this does not belong to its inspector.
    /// </summary>
    static class ScenePreviewSettingsUndo
    {
        [InitializeOnLoadMethod]
        static void Hook()
        {
            if (AssetDatabase.IsAssetImportWorkerProcess())
                return;
            Undo.undoRedoPerformed -= SaveDirtySettings;
            Undo.undoRedoPerformed += SaveDirtySettings;
        }

        /// <summary>Save the Scene Preview settings assets that are dirty, and no other asset.</summary>
        internal static void SaveDirtySettings()
        {
            var saved = false;
            foreach (var settings in Resources.FindObjectsOfTypeAll<ScriptableObject>()
                         .Where(o => o is ScenePreviewProfileSettings || o is ScenePreviewSettingsAsset))
            {
                if (!EditorUtility.IsPersistent(settings) || !EditorUtility.IsDirty(settings))
                    continue;
                // A component held by a build profile is saved with the profile's file.
                var holder = AssetDatabase.LoadMainAssetAtPath(AssetDatabase.GetAssetPath(settings));
                AssetDatabase.SaveAssetIfDirty(holder != null ? holder : settings);
                saved = true;
            }
            if (saved)
                ScenePreviewProfiles.Invalidate();
        }
    }
}
