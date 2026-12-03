using System;
using System.Text;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.IO.LowLevel.Unsafe;
using UnityEngine;

namespace Unity.Pipeline.ScenePreview
{
    /// <summary>
    /// The small JSON file packed into every Scene Preview content archive (.ca), describing what a
    /// loader needs to load it: the content file's name inside the archive, and whether that content
    /// file references the engine's default resources. Written by the Scene Preview importer, read by
    /// <see cref="ContentArchiveLoader"/>.
    /// </summary>
    /// <remarks>Format 1 is an asset archive. Format 2, <see cref="ContentArchiveSceneManifest"/>, is a scene archive.</remarks>
    [Serializable]
    class ContentArchiveManifest
    {
        /// <summary>Name of the manifest file inside the archive.</summary>
        internal const string FileName = "archive_manifest.json";

        /// <summary>The asset archive format this package writes and reads.</summary>
        internal const int CurrentVersion = 1;

        /// <summary>The scene archive format this package writes and reads.</summary>
        internal const int SceneVersion = 2;

        /// <summary>Whether this package can read an archive of <paramref name="version"/>.</summary>
        internal static bool IsReadable(int version) => version == CurrentVersion || version == SceneVersion;

        [SerializeField] int m_Version;
        [SerializeField] string m_ContentFileName;
        [SerializeField] bool m_RequiresDefaultResources;

        internal ContentArchiveManifest(string contentFileName, bool requiresDefaultResources, int version = CurrentVersion)
        {
            m_Version = version;
            m_ContentFileName = contentFileName;
            m_RequiresDefaultResources = requiresDefaultResources;
        }

        /// <summary>The archive format, or 0 for an archive written before formats were numbered.</summary>
        internal int Version => m_Version;

        /// <summary>Name of the content file inside the archive.</summary>
        internal string ContentFileName => m_ContentFileName;

        /// <summary>
        /// Whether the content file references the engine's default resources, so loading it needs
        /// exactly one <c>ContentFile.GlobalTableDependency</c>.
        /// </summary>
        internal bool RequiresDefaultResources => m_RequiresDefaultResources;

        /// <summary>True for a scene archive (format 2), which <see cref="ContentArchiveLoader.LoadScene"/> loads.</summary>
        internal virtual bool IsScene => false;

        /// <summary>Read the manifest of a mounted archive.</summary>
        /// <param name="mountPath">The archive's mount path, as returned by <c>ArchiveHandle.GetMountPath()</c>.</param>
        /// <returns>The manifest, a <see cref="ContentArchiveSceneManifest"/> for a scene archive, or null when the archive has none.</returns>
        internal static ContentArchiveManifest Read(string mountPath)
        {
            var bytes = ReadAllBytesFromVfs(mountPath + FileName);
            if (bytes == null)
                return null;

            var json = Encoding.UTF8.GetString(bytes);
            var manifest = new ContentArchiveManifest(null, false, 0);
            JsonUtility.FromJsonOverwrite(json, manifest);
            if (manifest.Version != SceneVersion)
                return manifest;

            var sceneManifest = new ContentArchiveSceneManifest();
            JsonUtility.FromJsonOverwrite(json, sceneManifest);
            return sceneManifest;
        }

        // Files inside a mounted archive live on Unity's virtual file system, which System.IO cannot read.
        internal static unsafe byte[] ReadAllBytesFromVfs(string vfsPath)
        {
            FileInfoResult info;
            var infoHandle = AsyncReadManager.GetFileInfo(vfsPath, &info);
            infoHandle.JobHandle.Complete();
            infoHandle.Dispose();

            if (info.FileState != FileState.Exists || info.FileSize <= 0)
                return null;

            var size = (int)info.FileSize;
            var buffer = new NativeArray<byte>(size, Allocator.Temp);
            try
            {
                var command = new ReadCommand
                {
                    Buffer = NativeArrayUnsafeUtility.GetUnsafePtr(buffer),
                    Offset = 0,
                    Size = size
                };

                var readHandle = AsyncReadManager.Read(vfsPath, &command, 1);
                readHandle.JobHandle.Complete();
                var status = readHandle.Status;
                readHandle.Dispose();

                if (status != ReadStatus.Complete)
                {
                    Debug.LogFormat(LogType.Error, LogOption.NoStacktrace, null, "{0}", $"Scene Preview: failed to read the manifest at '{vfsPath}': {status}");
                    return null;
                }

                return buffer.ToArray();
            }
            finally
            {
                buffer.Dispose();
            }
        }
    }
    /// <summary>
    /// The manifest of a scene archive (format 2): one scene serialized file, written by
    /// <c>WriteSceneSerializedFile</c>, and the content files holding what it references.
    /// <see cref="ContentArchiveManifest.ContentFileName"/> names the first of those content files.
    /// </summary>
    [Serializable]
    class ContentArchiveSceneManifest : ContentArchiveManifest
    {
        /// <summary>The dependency entry that stands for the engine's default resources (the global table).</summary>
        internal const string GlobalTableDependency = "<global>";

        internal const string SceneKind = "scene";

        [SerializeField] string m_Kind;
        [SerializeField] string m_SceneName;
        [SerializeField] string m_SceneFileName;
        [SerializeField] string[] m_ContentFileNames;
        [SerializeField] string[] m_SceneDependencies;
        [SerializeField] string[] m_Files;

        internal ContentArchiveSceneManifest() : base(null, false, SceneVersion) { }

        internal ContentArchiveSceneManifest(string sceneName, string sceneFileName, string contentFileName,
            bool contentFileRequiresDefaultResources, string[] sceneDependencies, string[] files)
            : base(contentFileName, contentFileRequiresDefaultResources, SceneVersion)
        {
            m_Kind = SceneKind;
            m_SceneName = sceneName;
            m_SceneFileName = sceneFileName;
            m_ContentFileNames = string.IsNullOrEmpty(contentFileName) ? new string[0] : new[] { contentFileName };
            m_SceneDependencies = sceneDependencies ?? new string[0];
            m_Files = files ?? new string[0];
        }

        internal override bool IsScene => m_Kind == SceneKind;

        /// <summary>The scene's name, as the loaded scene reports it.</summary>
        internal string SceneName => m_SceneName;

        /// <summary>Name of the scene serialized file inside the archive.</summary>
        internal string SceneFileName => m_SceneFileName;

        /// <summary>
        /// The content files to load before the scene, in load order. Each references the engine's default
        /// resources when <see cref="ContentArchiveManifest.RequiresDefaultResources"/> is set.
        /// </summary>
        internal string[] ContentFileNames => m_ContentFileNames ?? new string[0];

        /// <summary>
        /// The scene file's dependencies in the order the build wrote them: content file names, or
        /// <see cref="GlobalTableDependency"/> for the engine's default resources.
        /// </summary>
        internal string[] SceneDependencies => m_SceneDependencies ?? new string[0];

        /// <summary>Every file in the archive, the manifest excepted.</summary>
        internal string[] Files => m_Files ?? new string[0];
    }
}
