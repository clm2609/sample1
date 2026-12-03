using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Rendering;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

namespace Unity.Pipeline.Editor.Previews
{
    /// <summary>
    /// Trims the shader variants of a scene archive to those the scene's materials can draw with in the preview player,
    /// during a <see cref="PreviewSceneArchiveBuilder"/> build only. For each shader the scene's materials use, a pass keeps
    /// the variants nearest to each material's keywords (plus a lightmapped renderer's lightmap keywords); keywords
    /// the pipeline switches within a frame, and fog, keep both states. Other shaders keep every variant.
    /// </summary>
    class PreviewSceneVariantFilter : IPreprocessShaders
    {
        // Per-object keywords decided by a renderer's own state.
        static readonly string[] k_Modelled = { "LIGHTMAP_ON", "DIRLIGHTMAP_COMBINED", "DYNAMICLIGHTMAP_ON", "LOD_FADE_CROSSFADE", "INSTANCING_ON" };

        // Keywords the pipeline or the camera decides at draw time: both states stay.
        static readonly string[] k_Free =
        {
            "PROCEDURAL_INSTANCING_ON", "DOTS_INSTANCING_ON", "STEREO_INSTANCING_ON", "STEREO_MULTIVIEW_ON", "UNITY_SINGLE_PASS_STEREO",
            "_CASTING_PUNCTUAL_LIGHT_SHADOW", "LIGHTMAP_BICUBIC_SAMPLING", "USE_LEGACY_LIGHTMAPS",
            "_SHADOWS_SOFT", "_SHADOWS_SOFT_LOW", "_SHADOWS_SOFT_MEDIUM", "_SHADOWS_SOFT_HIGH", "_MAIN_LIGHT_SHADOWS_CASCADE",
            "_MAIN_LIGHT_SHADOWS_SCREEN", "_SCREEN_SPACE_OCCLUSION", "_DBUFFER_MRT1", "_DBUFFER_MRT2", "_DBUFFER_MRT3",
            "LIGHTMAP_SHADOW_MIXING", "SHADOWS_SHADOWMASK", "_MIXED_LIGHTING_SUBTRACTIVE", "PROBE_VOLUMES_L1", "PROBE_VOLUMES_L2",
            "EVALUATE_SH_MIXED", "EVALUATE_SH_VERTEX", "_LIGHT_LAYERS", "_WRITE_RENDERING_LAYERS",
            "_LIGHT_COOKIES", "REFLECTION_PROBE_ROTATION", "PRE_EXPOSE_SKY", "_MAIN_LIGHT_SHADOWS",
            "_ADDITIONAL_LIGHT_SHADOWS", "_ADDITIONAL_LIGHTS", "_ADDITIONAL_LIGHTS_VERTEX", "_REFLECTION_PROBE_BLENDING",
            "_REFLECTION_PROBE_BOX_PROJECTION", "_REFLECTION_PROBE_ATLAS",
            // Either state in a WebGL player.
            "BILLBOARD_FACE_CAMERA_POS", "_CLUSTER_LIGHT_LOOP", "_FOG_ANALYTIC", "_FORWARD_PLUS",
            // The scene decides its fog, and built-in stripping keeps only its mode.
            "FOG_LINEAR", "FOG_EXP", "FOG_EXP2",
        };

        sealed class Use
        {
            public HashSet<string> Keywords;
            public HashSet<string> Free;
        }

        static Dictionary<string, List<Use>> s_Uses;
        static readonly HashSet<string> s_FreeSet = new HashSet<string>(k_Free, StringComparer.Ordinal);

        public int callbackOrder => 1000;

        /// <summary>Whether the filter's keyword model fits the render pipeline in use: only URP's frame keywords are modelled.</summary>
        internal static bool SupportsCurrentPipeline() => IsUniversal(GraphicsSettings.currentRenderPipeline);

        internal static bool IsUniversal(RenderPipelineAsset asset)
        {
            // By name: the package does not reference the URP assembly.
            for (var type = asset == null ? null : asset.GetType(); type != null; type = type.BaseType)
            {
                if (type.FullName == "UnityEngine.Rendering.Universal.UniversalRenderPipelineAsset")
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Collect the material uses of the scene at <paramref name="scenePath"/> and turn the filter on, unless the scene is
        /// loaded in this editor with unsaved changes: it would be read as open while the archive is written from the saved file.
        /// </summary>
        /// <param name="scenePath">Asset path of the scene.</param>
        /// <returns>False when the scene has unsaved changes and the filter stays off.</returns>
        internal static bool Begin(string scenePath)
        {
            s_Uses = null;

            var loaded = SceneManager.GetSceneByPath(scenePath);
            if (loaded.IsValid() && loaded.isLoaded && loaded.isDirty)
                return false;
            var opened = false;
            Scene scene;
            var activeBefore = SceneManager.GetActiveScene();
            if (loaded.IsValid() && loaded.isLoaded)
                scene = loaded;
            else if (AssetDatabase.IsAssetImportWorkerProcess())
                scene = EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Single);
            else
            {
                // Never close or replace the user's scenes.
                scene = EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Additive);
                opened = true;
            }

            try
            {
                if (scene.IsValid() && scene.isLoaded)
                    SceneManager.SetActiveScene(scene);
                s_Uses = Collect(scene);
            }
            finally
            {
                if (activeBefore.IsValid() && activeBefore.isLoaded)
                    SceneManager.SetActiveScene(activeBefore);
                if (opened)
                    EditorSceneManager.CloseScene(scene, true);
            }
            return true;
        }

        /// <summary>Turn the filter off.</summary>
        internal static void End() => s_Uses = null;

        static Dictionary<string, List<Use>> Collect(Scene scene)
        {
            var uses = new Dictionary<string, Dictionary<string, Use>>(StringComparer.Ordinal);
            void Add(Material m, IEnumerable<string> extra, IEnumerable<string> free)
            {
                if (m == null || m.shader == null)
                    return;
                var keywords = new HashSet<string>(m.enabledKeywords.Select(k => k.name).Concat(extra), StringComparer.Ordinal);
                var freeSet = new HashSet<string>(free, StringComparer.Ordinal);
                var key = string.Join(" ", keywords.OrderBy(k => k, StringComparer.Ordinal)) + "|" + string.Join(" ", freeSet.OrderBy(k => k, StringComparer.Ordinal));
                if (!uses.TryGetValue(m.shader.name, out var byKey))
                    uses[m.shader.name] = byKey = new Dictionary<string, Use>(StringComparer.Ordinal);
                byKey[key] = new Use { Keywords = keywords, Free = freeSet };
            }

            var directional = LightmapSettings.lightmapsMode == LightmapsMode.CombinedDirectional;
            var onRenderers = new HashSet<Material>();
            var roots = scene.GetRootGameObjects();
            foreach (var root in roots)
            {
                foreach (var r in root.GetComponentsInChildren<Renderer>(true))
                {
                    var perObject = new List<string>();
                    if (r.lightmapIndex >= 0 && r.lightmapIndex < 0xFFFE)
                    {
                        perObject.Add("LIGHTMAP_ON");
                        if (directional) perObject.Add("DIRLIGHTMAP_COMBINED");
                    }
#pragma warning disable CS0618 // realtimeLightmapIndex is obsolete from 6000.7 but still set
                    if (r.realtimeLightmapIndex >= 0 && r.realtimeLightmapIndex < 0xFFFE)
                    {
                        perObject.Add("DYNAMICLIGHTMAP_ON");
                        if (directional) perObject.Add("DIRLIGHTMAP_COMBINED");
                    }
#pragma warning restore CS0618
                    var lod = r.GetComponentInParent<LODGroup>(true);
                    var free = lod != null && lod.fadeMode != LODFadeMode.None ? new[] { "LOD_FADE_CROSSFADE" } : new string[0];
                    foreach (var m in r.sharedMaterials)
                    {
                        if (m == null)
                            continue;
                        onRenderers.Add(m);
                        Add(m, perObject, free);
                        // Instanced or not is the pipeline's call: both.
                        if (m.enableInstancing)
                            Add(m, perObject.Append("INSTANCING_ON"), free);
                    }
                }
            }

            // Terrain shaders stay unfiltered. A material no renderer draws with (skybox, trees, details, spawned prefabs)
            // keeps every per-object state; widening renderer materials too would undo the filter.
            var terrainShaders = new HashSet<Shader>();
            var others = new List<UnityEngine.Object>(roots);
#if PIPELINE_HAS_TERRAIN_MODULE
            foreach (var root in roots)
            {
                foreach (var t in root.GetComponentsInChildren<Terrain>(true))
                {
                    if (t.materialTemplate != null && t.materialTemplate.shader != null)
                        terrainShaders.Add(t.materialTemplate.shader);
                }
            }
#endif
            if (RenderSettings.skybox != null)
                others.Add(RenderSettings.skybox);
            foreach (var m in EditorUtility.CollectDependencies(others.ToArray()).OfType<Material>())
            {
                if (!onRenderers.Contains(m))
                    Add(m, new string[0], k_Modelled);
            }
            foreach (var shader in terrainShaders)
                uses.Remove(shader.name);

            return uses.ToDictionary(kv => kv.Key, kv => kv.Value.Values.ToList(), StringComparer.Ordinal);
        }

        public void OnProcessShader(Shader shader, ShaderSnippetData snippet, IList<ShaderCompilerData> data)
        {
            if (s_Uses == null || data.Count == 0 || !s_Uses.TryGetValue(shader.name, out var uses))
                return;
            var keys = new List<HashSet<string>>(data.Count);
            var declared = new HashSet<string>(StringComparer.Ordinal);
            foreach (var d in data)
            {
                var k = new HashSet<string>(d.shaderKeywordSet.GetShaderKeywords().Select(w => w.name), StringComparer.Ordinal);
                keys.Add(k);
                declared.UnionWith(k);
            }

            // The player's frame keywords are none but the free ones.
            var keep = new bool[data.Count];
            var dist = new int[data.Count];
            foreach (var use in uses)
            {
                bool Counts(string k) => !s_FreeSet.Contains(k) && !use.Free.Contains(k);
                var wanted = new HashSet<string>(use.Keywords.Where(k => declared.Contains(k) && Counts(k)), StringComparer.Ordinal);
                var best = int.MaxValue;
                for (var i = 0; i < data.Count; i++)
                {
                    dist[i] = keys[i].Count(k => Counts(k) && !wanted.Contains(k)) + wanted.Count(k => !keys[i].Contains(k));
                    best = Math.Min(best, dist[i]);
                }
                for (var i = 0; i < data.Count; i++)
                {
                    if (dist[i] == best)
                        keep[i] = true;
                }
            }
            for (var i = data.Count - 1; i >= 0; i--)
            {
                if (!keep[i])
                    data.RemoveAt(i);
            }
        }
    }
}
