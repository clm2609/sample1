using System;
using System.Collections;
using System.IO;
using System.Threading;
using Unity.Collections;
using Unity.Content;
using Unity.IO.Archive;
using Unity.Jobs;
using Unity.Loading;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace Unity.Pipeline.ScenePreview
{
    /// <summary>
    /// Loads one Scene Preview content archive (.ca): mounts it, reads its manifest, and loads its
    /// content file (<see cref="Load"/>), or, for a scene archive, its scene (<see cref="LoadScene"/>).
    /// Dispose it to unload.
    /// </summary>
    /// <remarks>
    /// Destroy every object instantiated from <see cref="Objects"/> (with <c>DestroyImmediate</c>)
    /// before disposing, so the content file can unload within <see cref="Dispose"/>. Unload a scene
    /// with <see cref="UnloadScene"/>, which disposes the loader once the scene is gone.
    /// </remarks>
    public sealed class ContentArchiveLoader : IDisposable
    {
        // A mount prefix is never reused, even after a domain reload: a remounted prefix yields a content file that never finishes loading.
        static readonly string s_MountToken = Guid.NewGuid().ToString("N");
        static int s_MountSequence;

        const int k_UnloadTimeoutMs = 5000;
        const int k_SceneUnloadFrames = 600;

        ArchiveHandle m_Archive;
        bool m_HasArchive;
        ContentFile m_ContentFile;
        bool m_HasContentFile;
        string m_Error;
        string m_ArchivePath;
        bool m_Disposed;

        // Scene archives: the content files the scene references, in the manifest's load order, and the scene.
        readonly bool m_IsScene;
        readonly bool m_SetActive;
        ContentFile[] m_SceneContentFiles = Array.Empty<ContentFile>();
        ContentSceneFile m_SceneFile;
        bool m_HasSceneFile;
        bool m_Activated;

        ContentArchiveLoader(bool isScene = false, bool setActive = false)
        {
            m_IsScene = isScene;
            m_SetActive = setActive;
        }

        /// <summary>
        /// Mount the archive and start loading its content file.
        /// </summary>
        /// <param name="archivePath">Path of the .ca file on disk.</param>
        /// <returns>The loader. Poll <see cref="IsDone"/> or yield <see cref="WaitForLoad"/>.</returns>
        public static ContentArchiveLoader Load(string archivePath)
        {
            var loader = new ContentArchiveLoader();
            loader.Begin(archivePath);
            return loader;
        }

        /// <summary>
        /// Mount a scene archive and start loading its scene, additively. Once it has loaded, the scene
        /// becomes the active one when <paramref name="setActive"/> is set, so its lightmaps, skybox, fog
        /// and ambient light apply.
        /// </summary>
        /// <param name="archivePath">Path of the .ca file on disk, written for a scene (archive format 2).</param>
        /// <param name="setActive">Make the scene the active one once it has loaded.</param>
        /// <returns>The loader. Poll <see cref="IsDone"/> or yield <see cref="WaitForLoad"/>, then use <see cref="Scene"/>.</returns>
        public static ContentArchiveLoader LoadScene(string archivePath, bool setActive = true)
        {
            var loader = new ContentArchiveLoader(isScene: true, setActive: setActive);
            loader.Begin(archivePath);
            return loader;
        }

        /// <summary>
        /// Whether the archive at <paramref name="archivePath"/> holds a scene, to load with <see cref="LoadScene"/>,
        /// rather than an asset, to load with <see cref="Load"/>. False when it cannot be read.
        /// </summary>
        /// <param name="archivePath">Path of the .ca file on disk.</param>
        /// <returns>True for a scene archive.</returns>
        public static bool IsSceneArchive(string archivePath)
        {
            if (string.IsNullOrEmpty(archivePath) || !File.Exists(archivePath))
                return false;
            var archive = ArchiveFileInterface.MountAsync(ContentNamespace.Default, archivePath, NextMountPrefix());
            archive.JobHandle.Complete();
            try
            {
                return archive.Status == ArchiveStatus.Complete && ContentArchiveManifest.Read(archive.GetMountPath())?.IsScene == true;
            }
            catch (ArgumentException)
            {
                return false;
            }
            finally
            {
                archive.Unmount().Complete();
            }
        }

        internal ContentArchiveManifest Manifest { get; private set; }

        /// <summary>True for a loader made by <see cref="LoadScene"/>.</summary>
        public bool IsScene => m_IsScene;

        /// <summary>The loaded scene, once a <see cref="LoadScene"/> load has succeeded; otherwise an invalid scene.</summary>
        public Scene Scene => Succeeded && m_HasSceneFile ? m_SceneFile.Scene : default;

        /// <summary>True once loading has finished, successfully or not.</summary>
        public bool IsDone
        {
            get
            {
                if (m_Disposed || m_Error != null)
                    return true;
                if (m_IsScene)
                {
                    if (!m_HasSceneFile)
                        return true;
                    var status = m_SceneFile.Status;
                    if (status == SceneLoadingStatus.Complete)
                        Activate();
                    return status == SceneLoadingStatus.Complete || status == SceneLoadingStatus.Failed;
                }
                return !m_HasContentFile || m_ContentFile.LoadingStatus != LoadingStatus.InProgress;
            }
        }

        /// <summary>True when the content file, or for a scene archive the scene, loaded.</summary>
        public bool Succeeded
        {
            get
            {
                if (m_Disposed || m_Error != null)
                    return false;
                if (m_IsScene)
                    return m_HasSceneFile && m_SceneFile.Status == SceneLoadingStatus.Complete;
                return m_HasContentFile && m_ContentFile.LoadingStatus == LoadingStatus.Completed;
            }
        }

        /// <summary>Why loading failed, or null while loading or after success.</summary>
        public string Error
        {
            get
            {
                if (m_Error != null)
                    return m_Error;
                if (m_Disposed)
                    return "the loader was disposed";
                if (!IsDone || Succeeded)
                    return null;
                if (m_IsScene)
                {
                    if (!m_HasSceneFile)
                        return "the scene is unloaded";
                    foreach (var file in m_SceneContentFiles)
                    {
                        if (file.LoadingStatus == LoadingStatus.Failed)
                            return "a content file of the scene failed to load";
                    }
                    return $"the scene failed to load (status {m_SceneFile.Status})";
                }
                return $"the content file failed to load (status {m_ContentFile.LoadingStatus})";
            }
        }

        /// <summary>The objects in the loaded content file, or an empty array until it has loaded. Empty for a scene archive.</summary>
        public Object[] Objects => Succeeded && !m_IsScene ? m_ContentFile.GetObjects() : Array.Empty<Object>();

        /// <summary>Coroutine that waits until <see cref="IsDone"/>.</summary>
        /// <returns>An enumerator to yield from a coroutine.</returns>
        public IEnumerator WaitForLoad()
        {
            while (!IsDone)
                yield return null;
        }

        void Begin(string archivePath)
        {
            if (string.IsNullOrEmpty(archivePath) || !File.Exists(archivePath))
            {
                m_Error = $"archive not found: '{archivePath}'";
                return;
            }

            m_ArchivePath = archivePath;
            m_Archive = ArchiveFileInterface.MountAsync(ContentNamespace.Default, archivePath, NextMountPrefix());
            m_HasArchive = true;
            m_Archive.JobHandle.Complete();
            if (m_Archive.Status != ArchiveStatus.Complete)
            {
                m_Error = $"failed to mount '{archivePath}' (status {m_Archive.Status})";
                return;
            }

            var mountPath = m_Archive.GetMountPath();
            try
            {
                Manifest = ContentArchiveManifest.Read(mountPath);
            }
            catch (ArgumentException e)
            {
                m_Error = $"'{archivePath}' has an unreadable {ContentArchiveManifest.FileName}: {e.Message}";
                Dispose();
                return;
            }
            if (Manifest != null && !ContentArchiveManifest.IsReadable(Manifest.Version))
            {
                m_Error = $"'{archivePath}' uses Scene Preview archive format {Manifest.Version}, and this player reads format " +
                    $"{ContentArchiveManifest.CurrentVersion} (assets) or {ContentArchiveManifest.SceneVersion} (scenes): " +
                    "build the player and the archive with the same com.unity.pipeline version";
                return;
            }
            if (Manifest != null && Manifest.IsScene != m_IsScene)
            {
                m_Error = Manifest.IsScene
                    ? $"'{archivePath}' holds a scene: load it with ContentArchiveLoader.LoadScene"
                    : $"'{archivePath}' holds an asset, not a scene: load it with ContentArchiveLoader.Load";
                return;
            }
            if (string.IsNullOrEmpty(Manifest?.ContentFileName))
            {
                m_Error = $"'{archivePath}' has no {ContentArchiveManifest.FileName} naming its content file";
                return;
            }

            // Exactly one global-table dependency when the content references default resources, else none:
            // too many fails the load as surely as too few.
            var dependencies = new NativeArray<ContentFile>(Manifest.RequiresDefaultResources ? 1 : 0, Allocator.Temp);
            if (Manifest.RequiresDefaultResources)
                dependencies[0] = ContentFile.GlobalTableDependency;
            if (m_IsScene)
            {
                BeginScene(mountPath, (ContentArchiveSceneManifest)Manifest, dependencies);
                dependencies.Dispose();
                return;
            }
            m_ContentFile = ContentLoadInterface.LoadContentFileAsync(ContentNamespace.Default, Path.Combine(mountPath, Manifest.ContentFileName), dependencies);
            m_HasContentFile = true;
            dependencies.Dispose();
        }

        // Load the scene's content files, then the scene, which references them in the order the build recorded.
        void BeginScene(string mountPath, ContentArchiveSceneManifest manifest, NativeArray<ContentFile> contentFileDependencies)
        {
            if (string.IsNullOrEmpty(manifest.SceneFileName))
            {
                m_Error = $"'{m_ArchivePath}' has no scene file in its {ContentArchiveManifest.FileName}";
                return;
            }

            var names = manifest.ContentFileNames;
            m_SceneContentFiles = new ContentFile[names.Length];
            for (int i = 0; i < names.Length; i++)
                m_SceneContentFiles[i] = ContentLoadInterface.LoadContentFileAsync(ContentNamespace.Default, Path.Combine(mountPath, names[i]), contentFileDependencies);

            var order = manifest.SceneDependencies;
            var sceneDependencies = new NativeArray<ContentFile>(order.Length, Allocator.Temp);
            try
            {
                for (int i = 0; i < order.Length; i++)
                {
                    if (order[i] == ContentArchiveSceneManifest.GlobalTableDependency)
                    {
                        sceneDependencies[i] = ContentFile.GlobalTableDependency;
                        continue;
                    }
                    var index = Array.IndexOf(names, order[i]);
                    if (index < 0)
                    {
                        m_Error = $"'{m_ArchivePath}': the scene depends on '{order[i]}', which its {ContentArchiveManifest.FileName} does not list";
                        return;
                    }
                    sceneDependencies[i] = m_SceneContentFiles[index];
                }

                var parameters = new ContentSceneParameters
                {
                    loadSceneMode = LoadSceneMode.Additive,
                    localPhysicsMode = LocalPhysicsMode.None,
                    autoIntegrate = true
                };
                m_SceneFile = ContentLoadInterface.LoadSceneAsync(ContentNamespace.Default, Path.Combine(mountPath, manifest.SceneFileName),
                    manifest.SceneName, parameters, sceneDependencies, default(JobHandle));
                m_HasSceneFile = true;
            }
            finally
            {
                sceneDependencies.Dispose();
            }
        }

        // Once, when the scene has loaded: its RenderSettings and lightmaps apply only as the active scene.
        void Activate()
        {
            if (m_Activated || !m_SetActive)
                return;
            m_Activated = true;
            var scene = m_SceneFile.Scene;
            if (scene.IsValid() && scene.isLoaded)
                SceneManager.SetActiveScene(scene);
        }

        /// <summary>
        /// Coroutine that unloads a <see cref="LoadScene"/> scene at the end of the frame, waits until it is gone,
        /// then disposes the loader. For an asset archive it just disposes.
        /// </summary>
        /// <returns>An enumerator to yield from a coroutine.</returns>
        public IEnumerator UnloadScene()
        {
            if (m_HasSceneFile)
            {
                // A scene still loading cannot be unloaded: let it finish first.
                while (m_SceneFile.Status == SceneLoadingStatus.InProgress || m_SceneFile.Status == SceneLoadingStatus.WillIntegrateNextFrame)
                    yield return null;
                if (m_SceneFile.Status == SceneLoadingStatus.WaitingForIntegrate)
                {
                    m_SceneFile.IntegrateAtEndOfFrame();
                    yield return null;
                }

                if (m_SceneFile.Status == SceneLoadingStatus.Failed)
                    m_HasSceneFile = false;
                else if (m_SceneFile.IsValid && m_SceneFile.UnloadAtEndOfFrame())
                {
                    for (int frame = 0; frame < k_SceneUnloadFrames && m_SceneFile.IsValid; frame++)
                        yield return null;
                }
                if (m_HasSceneFile && m_SceneFile.IsValid)
                {
                    Debug.LogFormat(LogType.Error, LogOption.NoStacktrace, null, "{0}", $"Scene Preview: the scene of '{m_ArchivePath}' did not unload within {k_SceneUnloadFrames} frames, so its archive stays mounted.");
                    yield break;
                }
                m_HasSceneFile = false;
            }
            Dispose();
        }

        static string NextMountPrefix() => $"scenepreview{s_MountToken}{Interlocked.Increment(ref s_MountSequence)}:";

        /// <summary>
        /// Unload the content file, then unmount the archive. When the content file does not unload in
        /// time, the archive stays mounted and an error is logged; call again once its objects are destroyed.
        /// </summary>
        public void Dispose()
        {
            if (m_HasSceneFile && m_SceneFile.IsValid && m_SceneFile.Status != SceneLoadingStatus.Failed)
            {
                // The scene's content files cannot unload under a loaded scene; unloading it takes a frame.
                Debug.LogFormat(LogType.Error, LogOption.NoStacktrace, null, "{0}", $"Scene Preview: '{m_ArchivePath}' holds a loaded scene, so it stays mounted. Yield UnloadScene() instead of disposing.");
                return;
            }
            m_HasSceneFile = false;

            for (int i = m_SceneContentFiles.Length - 1; i >= 0; i--)
            {
                if (!m_SceneContentFiles[i].IsValid)
                    continue;
                if (!m_SceneContentFiles[i].UnloadAsync().WaitForCompletion(k_UnloadTimeoutMs))
                {
                    Debug.LogFormat(LogType.Error, LogOption.NoStacktrace, null, "{0}", $"Scene Preview: a content file of '{m_ArchivePath}' did not unload within {k_UnloadTimeoutMs} ms, so it stays mounted.");
                    return;
                }
            }
            m_SceneContentFiles = Array.Empty<ContentFile>();

            if (m_HasContentFile)
            {
                if (!m_ContentFile.UnloadAsync().WaitForCompletion(k_UnloadTimeoutMs))
                {
                    // Unmounting under a content file that is still loaded or loading is unsafe; leaking the mount is not.
                    Debug.LogFormat(LogType.Error, LogOption.NoStacktrace, null, "{0}", $"Scene Preview: '{m_ArchivePath}' did not unload within {k_UnloadTimeoutMs} ms, so it stays mounted. " +
                        "Destroy every object instantiated from it, and let its load finish, before disposing the loader.");
                    return;
                }
                m_HasContentFile = false;
            }

            if (m_HasArchive)
            {
                m_Archive.Unmount().Complete();
                m_HasArchive = false;
            }
            m_Disposed = true;
        }
    }
}
