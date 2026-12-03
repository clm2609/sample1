using System;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace Unity.Pipeline.Editor.Previews
{
    // Draws a scene's opening view: its main camera, else a camera that frames what the scene renders.
    static class Preview2DSceneRenderer
    {
        // 16:9, with the long side at the 2D previews' size.
        public const int Width = Preview2DRenderer.PreviewSize;
        public const int Height = Width * 9 / 16;

        public static bool CanRender(out string reason)
        {
            reason = SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null ? "no graphics device"
                : !ShaderUtil.hardwareSupportsRectRenderTexture ? "render textures not supported"
                : null;
            return reason == null;
        }

        /// <summary>Renders the scene file at <paramref name="scenePath"/> to a PNG, or returns null and says why.</summary>
        public static byte[] RenderToPng(string scenePath, out string failure)
        {
            failure = null;
            var loaded = SceneManager.GetSceneByPath(scenePath);
            var isLoaded = loaded.IsValid() && loaded.isLoaded;
            if (isLoaded && loaded.isDirty)
            {
                failure = "the scene has unsaved changes open in the editor";
                return null;
            }

            var activeBefore = SceneManager.GetActiveScene();
            var inWorker = AssetDatabase.IsAssetImportWorkerProcess();
            Scene scene;
            if (isLoaded)
                scene = loaded;
            else if (inWorker)
                scene = EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Single);
            else
                // Never close or replace the user's scenes.
                scene = EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Additive);

            var allowAsync = ShaderUtil.allowAsyncCompilation;
            ShaderUtil.allowAsyncCompilation = false;
            GameObject framing = null;
            try
            {
                // Skybox, ambient light, fog and lightmaps follow the active scene.
                SceneManager.SetActiveScene(scene);
                EnsureRenderPipelineReady();

                var camera = FindMainCamera(scene);
                if (camera == null)
                {
                    framing = CreateFramingCamera(scene);
                    camera = framing != null ? framing.GetComponent<Camera>() : null;
                }
                if (camera == null)
                {
                    failure = "the scene has no camera and nothing to draw";
                    return null;
                }
                var png = Render(camera);
                if (png == null)
                    failure = "nothing was rendered: the render pipeline drew no pixels";
                return png;
            }
            finally
            {
                ShaderUtil.allowAsyncCompilation = allowAsync;
                if (framing != null)
                    Object.DestroyImmediate(framing);
                if (inWorker)
                {
                    // The worker keeps its open scene for its next job.
                    EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                }
                else
                {
                    if (activeBefore.IsValid() && activeBefore.isLoaded)
                        SceneManager.SetActiveScene(activeBefore);
                    if (!isLoaded)
                        EditorSceneManager.CloseScene(scene, true);
                }
            }
        }

        static Camera FindMainCamera(Scene scene)
        {
            var cameras = scene.GetRootGameObjects().SelectMany(r => r.GetComponentsInChildren<Camera>(true)).ToList();
            return cameras.FirstOrDefault(c => c.CompareTag("MainCamera") && c.isActiveAndEnabled)
                ?? cameras.FirstOrDefault(c => c.CompareTag("MainCamera"));
        }

        // Looks at the renderers' bounds from above and in front, like a default scene view.
        static GameObject CreateFramingCamera(Scene scene)
        {
            var renderers = scene.GetRootGameObjects().SelectMany(r => r.GetComponentsInChildren<Renderer>()).Where(r => r.enabled).ToList();
            if (renderers.Count == 0)
                return null;

            var bounds = renderers[0].bounds;
            foreach (var renderer in renderers)
                bounds.Encapsulate(renderer.bounds);

            var go = new GameObject("__PreviewSceneCamera__") { hideFlags = HideFlags.HideAndDontSave };
            SceneManager.MoveGameObjectToScene(go, scene);
            var camera = go.AddComponent<Camera>();
            camera.enabled = false;
            camera.fieldOfView = 50;
            camera.clearFlags = CameraClearFlags.Skybox;
            var radius = Mathf.Max(bounds.extents.magnitude, 0.01f);
            var distance = radius / Mathf.Sin(camera.fieldOfView * 0.5f * Mathf.Deg2Rad);
            go.transform.position = bounds.center + new Vector3(-1, 0.8f, -1).normalized * distance;
            go.transform.LookAt(bounds.center);
            camera.nearClipPlane = Mathf.Max(0.01f, distance - radius * 2);
            camera.farClipPlane = distance + radius * 2;
            return go;
        }

        static byte[] Render(Camera camera)
        {
            var rt = new RenderTexture(new RenderTextureDescriptor(Width, Height, RenderTextureFormat.ARGB32, 24) { sRGB = true, msaaSamples = 4 });
            var previousTarget = camera.targetTexture;
            var previousActive = RenderTexture.active;
            Texture2D texture = null;
            try
            {
                camera.targetTexture = rt;
                camera.aspect = (float)Width / Height;
                camera.Render();
                RenderTexture.active = rt;
                texture = new Texture2D(Width, Height, TextureFormat.RGBA32, false);
                texture.ReadPixels(new Rect(0, 0, Width, Height), 0, 0);
                texture.Apply();
                // A render pipeline that does not draw leaves the texture empty, which must not be cached as the preview.
                return texture.GetPixels32().All(c => (c.r | c.g | c.b | c.a) == 0) ? null : texture.EncodeToPNG();
            }
            finally
            {
                camera.targetTexture = previousTarget;
                camera.ResetAspect();
                RenderTexture.active = previousActive;
                rt.Release();
                Object.DestroyImmediate(rt);
                if (texture != null)
                    Object.DestroyImmediate(texture);
            }
        }

        // Batch-mode workers never pump a frame, so the first render creates the render pipeline.
        static void EnsureRenderPipelineReady()
        {
            if (RenderPipelineManager.pipelineSwitchCompleted || GraphicsSettings.currentRenderPipeline == null)
                return;

            Preview2DRenderer.WarmUpRenderPipeline();
            if (!RenderPipelineManager.pipelineSwitchCompleted)
                throw new InvalidOperationException("Render pipeline did not finish initializing after a warm-up render; check GraphicsSettings/QualitySettings.");
        }
    }
}
