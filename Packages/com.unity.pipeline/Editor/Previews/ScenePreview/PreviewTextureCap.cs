using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.Build.Content;
using UnityEngine;

namespace Unity.Pipeline.Editor.Previews
{
    /// <summary>
    /// Shrinks the textures of an archive to the maximum texture size of the active build profile's
    /// <see cref="ScenePreviewProfileSettings"/> (0: no cap).
    /// </summary>
    /// <remarks>
    /// A texture larger than the cap is replaced, in the importing editor's memory only, by its own mip chain from the
    /// first level within the cap, then unloaded after the archive is written. A texture without mipmaps, or of a
    /// crunched format, is kept whole, and so is one a sprite, a terrain's alphamaps or a TextMesh Pro atlas uses.
    /// </remarks>
    static class PreviewTextureCap
    {
        /// <summary>
        /// Shrink, in memory, every texture among <paramref name="objects"/> larger than <paramref name="cap"/>. Each one
        /// is added to <paramref name="changed"/> before it is touched, to hand to <see cref="Restore"/> once the archive is written.
        /// </summary>
        internal static void Apply(IEnumerable<ObjectIdentifier> objects, int cap, List<Texture2D> changed)
        {
            var list = objects.ToList();
            var texelBased = TexelBasedTextures(list);
            foreach (var id in list)
            {
                if (ContentBuildInterface.GetTypeForObject(id) != typeof(Texture2D))
                    continue;
                if (!(ObjectIdentifier.ToObject(id) is Texture2D texture) || Mathf.Max(texture.width, texture.height) <= cap)
                    continue;
                // Unloading drops unsaved edits, and a texture in texels is read at its own size.
                if (EditorUtility.IsDirty(texture) || texelBased.Contains(texture))
                    continue;
                changed.Add(texture);
                if (!Shrink(texture, cap))
                    changed.Remove(texture);
            }
        }

        // Textures whose users address them in pixels: sprites, terrain alphamaps and TextMesh Pro atlases.
        static HashSet<Texture> TexelBasedTextures(List<ObjectIdentifier> objects)
        {
            var result = new HashSet<Texture>();
            foreach (var id in objects)
            {
                var type = ContentBuildInterface.GetTypeForObject(id);
                if (type == typeof(Sprite))
                {
                    if (ObjectIdentifier.ToObject(id) is Sprite sprite && sprite.texture != null)
                        result.Add(sprite.texture);
                }
#if PIPELINE_HAS_TERRAIN_MODULE
                else if (type == typeof(TerrainData))
                {
                    if (ObjectIdentifier.ToObject(id) is TerrainData terrain)
                        result.UnionWith(terrain.alphamapTextures);
                }
#endif
                else if (type != null && type.FullName == "TMPro.TMP_FontAsset")
                {
                    var serialized = new SerializedObject(ObjectIdentifier.ToObject(id));
                    var atlases = serialized.FindProperty("m_AtlasTextures");
                    for (var i = 0; atlases != null && atlases.isArray && i < atlases.arraySize; i++)
                    {
                        if (atlases.GetArrayElementAtIndex(i).objectReferenceValue is Texture atlas)
                            result.Add(atlas);
                    }
                }
            }
            return result;
        }

        /// <summary>Drop the shrunk textures from memory, so they load again from their imported artifacts.</summary>
        internal static void Restore(List<Texture2D> textures)
        {
            foreach (var texture in textures)
            {
                if (texture != null)
                    Resources.UnloadAsset(texture);
            }
        }

        static bool Shrink(Texture2D texture, int cap)
        {
            var format = texture.format;
            if (texture.mipmapCount <= 1 || format.ToString().Contains("Crunched"))
                return false;

            var skip = 0;
            while (Mathf.Max(texture.width >> skip, texture.height >> skip) > cap && skip < texture.mipmapCount - 1)
                skip++;
            if (skip == 0)
                return false;

            var readable = texture.isReadable;
            if (!readable)
                SetReadable(texture, true);
            try
            {
                var mips = new List<byte[]>();
                for (var mip = skip; mip < texture.mipmapCount; mip++)
                    mips.Add(texture.GetPixelData<byte>(mip).ToArray());
                var width = Mathf.Max(1, texture.width >> skip);
                var height = Mathf.Max(1, texture.height >> skip);
                // Reinitialize makes a full mip chain: keep only textures whose own chain is full, or the levels misalign.
                var fullChain = 1 + (int)Math.Floor(Math.Log(Math.Max(width, height), 2));
                if (mips.Count != fullChain)
                    return false;
                // The graphics format, not the texture format, keeps an sRGB or linear texture as it was.
                if (!texture.Reinitialize(width, height, texture.graphicsFormat, true))
                    return false;
                for (var mip = 0; mip < mips.Count; mip++)
                {
                    texture.SetPixelData(mips[mip], mip);
                }
                texture.Apply(false, false);
                return true;
            }
            finally
            {
                if (!readable)
                    SetReadable(texture, false);
            }
        }

        static void SetReadable(Texture2D texture, bool readable)
        {
            var serialized = new SerializedObject(texture);
            var property = serialized.FindProperty("m_IsReadable");
            if (property == null)
                return;
            property.boolValue = readable;
            serialized.ApplyModifiedPropertiesWithoutUndo();
        }
    }
}
