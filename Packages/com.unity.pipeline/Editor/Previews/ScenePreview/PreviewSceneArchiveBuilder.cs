using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Unity.Pipeline.Editor.ArtifactImporters;
using Unity.Pipeline.ScenePreview;
using UnityEditor;
using UnityEditor.AssetImporters;
using UnityEditor.Build.Content;
using UnityEngine;

namespace Unity.Pipeline.Editor.Previews
{
    /// <summary>
    /// Builds the Scene Preview archive of a whole scene (format 2), for <see cref="PreviewSceneArtifactImporter"/>:
    /// a content file holding everything the scene references, the scene serialized file that references it, and a
    /// <see cref="ContentArchiveSceneManifest"/> naming both and the order the scene's dependencies load in.
    /// <see cref="ContentArchiveLoader.LoadScene"/> loads the result.
    /// </summary>
    static class PreviewSceneArchiveBuilder
    {
        const string k_DefaultResources = "unity default resources";
        const string k_SharedAssets = ".sharedAssets";

        internal static byte[] Build(AssetImportContext ctx, string scenePath, GUID sceneGuid, BuildTarget target,
            BuildUsageTagGlobal profileUsage, int maxTextureSize, Func<string, string> sanitizeName)
        {
            var filter = PreviewSceneVariantFilter.SupportsCurrentPipeline() && PreviewSceneVariantFilter.Begin(scenePath);
            if (!filter && PreviewSceneVariantFilter.SupportsCurrentPipeline())
                ctx.LogImportWarning($"Scene Preview: {scenePath} has unsaved changes in this editor, so its shader variants are not filtered and the archive is larger. Save the scene to filter them.");
            try
            {
                return BuildArchive(ctx, scenePath, sceneGuid, target, profileUsage, maxTextureSize, sanitizeName);
            }
            finally
            {
                if (filter)
                    PreviewSceneVariantFilter.End();
            }
        }

        static byte[] BuildArchive(AssetImportContext ctx, string scenePath, GUID sceneGuid, BuildTarget target,
            BuildUsageTagGlobal profileUsage, int maxTextureSize, Func<string, string> sanitizeName)
        {
            // The scene's baked lighting lives in its LightingDataAsset and LightingSettings, not in the scene file.
            PreviewSceneUsage.DependOnScene(ctx, scenePath);
            // A prefab or material behind the scene's instances changes without the scene file being rewritten.
            foreach (var dependency in AssetDatabase.GetDependencies(scenePath, true))
            {
                if (dependency.StartsWith("Assets/", StringComparison.Ordinal) || dependency.StartsWith("Packages/", StringComparison.Ordinal))
                    ctx.DependsOnSourceAsset(dependency);
            }

            var settings = new BuildSettings { target = target, group = BuildPipeline.GetBuildTargetGroup(target), typeDB = null };
            var sceneUsageSet = new BuildUsageTagSet();
            var sceneInfo = ContentBuildInterface.CalculatePlayerDependenciesForScene(scenePath, settings, sceneUsageSet);

            // Variant stripping then keeps what the scene's lightmap, shadowmask and fog modes need.
            var globalUsage = profileUsage | sceneInfo.globalUsage;

            var referenced = sceneInfo.referencedObjects.ToArray();
            var defaultDependencies = referenced.Where(o => o.filePath.Contains(k_DefaultResources)).ToArray();
            var contentObjects = referenced.Where(o => !o.filePath.Contains(k_DefaultResources)).Distinct().ToList();

            // A referenced asset changing does not reimport the scene referencing it, so depend on each one.
            foreach (var dependencyGuid in contentObjects.Select(o => o.guid).Distinct())
            {
                if (dependencyGuid.Empty() || dependencyGuid == sceneGuid)
                    continue;
                var dependencyPath = AssetDatabase.GUIDToAssetPath(dependencyGuid);
                if (string.IsNullOrEmpty(dependencyPath) || dependencyPath.StartsWith("Resources/"))
                    continue;
                ctx.DependsOnArtifact(dependencyGuid);
                // The AssetDatabase drops an artifact dependency the import never loads.
                AssetDatabase.LoadMainAssetAtPath(dependencyPath);
            }

            var allowedAssemblies = PreviewLinkXml.ReadAllowList();
            if (allowedAssemblies.Count > 0)
            {
                var dropped = new Dictionary<string, int>();
                contentObjects = contentObjects.Where(o =>
                {
                    var type = ContentBuildInterface.GetTypeForObject(o);
                    // A component whose script is dropped loads as missing even when the player has its class.
                    if (type == typeof(MonoScript) || (type != null && allowedAssemblies.Contains(type.Assembly.GetName().Name)))
                        return true;
                    var key = type == null ? "(unknown type)" : $"{type.FullName} ({type.Assembly.GetName().Name})";
                    dropped[key] = dropped.TryGetValue(key, out var n) ? n + 1 : 1;
                    return false;
                }).ToList();
                if (dropped.Count > 0)
                    ctx.LogImportWarning($"Scene Preview: {scenePath} references {dropped.Values.Sum()} objects of types the preview player does not have; " +
                        "they load as null: " + string.Join(", ", dropped.OrderByDescending(d => d.Value).Select(d => $"{d.Key} x{d.Value}")));
            }

            ReportScriptsThePlayerLacks(ctx, scenePath, contentObjects, allowedAssemblies);

            var capped = new List<Texture2D>();
            var madeReadable = new List<Mesh>();
            var outputFolder = Path.Combine("Temp", "ScenePreview_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(outputFolder);
            try
            {
                if (maxTextureSize > 0)
                    PreviewTextureCap.Apply(contentObjects, maxTextureSize, capped);
                // The player ray-tests the scene's meshes to place props, and a scene may have no colliders.
                MakeMeshesReadable(contentObjects, madeReadable);

                var baseName = sanitizeName(Path.GetFileNameWithoutExtension(scenePath));
                // internalName and fileName must match, or an archived .resS alias differs from the one its serialized file references.
                var contentName = baseName + "_content";
                var sceneFileName = baseName + "_scene";

                var contentCommand = new WriteCommand
                {
                    internalName = contentName,
                    fileName = contentName,
                    serializeObjects = new List<SerializationInfo>()
                };
                // Serialization index 0 is reserved for null references.
                for (int i = 0; i < contentObjects.Count; i++)
                    contentCommand.serializeObjects.Add(new SerializationInfo { serializationObject = contentObjects[i], serializationIndex = i + 1 });

                var objectIds = contentObjects.ToArray();
                var usageSet = new BuildUsageTagSet();
                ContentBuildInterface.CalculateBuildUsageTags(objectIds, objectIds, globalUsage, usageSet);
                // How the scene's renderers use its meshes and materials (lightmap UVs, lightmapped keywords).
                usageSet.UnionWith(sceneUsageSet);

                var referenceMap = new BuildReferenceMap();
                referenceMap.AddMappings(contentName, contentCommand.serializeObjects.ToArray());
                foreach (var dependency in defaultDependencies)
                    referenceMap.AddMapping(dependency.filePath, dependency.localIdentifierInFile, dependency);

                var contentResult = ContentBuildInterface.WriteSerializedFile(outputFolder, new WriteParameters
                {
                    writeCommand = contentCommand,
                    settings = settings,
                    globalUsage = globalUsage,
                    usageSet = usageSet,
                    referenceMap = referenceMap,
                    bundleInfo = null
                });

                // The shared assets name must differ from the scene's own file name, or one overwrites the other.
                var sceneCommand = new WriteCommand
                {
                    internalName = sceneFileName + k_SharedAssets,
                    fileName = sceneFileName + k_SharedAssets,
                    serializeObjects = new List<SerializationInfo>()
                };
                var sceneResult = ContentBuildInterface.WriteSceneSerializedFile(outputFolder, new WriteSceneParameters
                {
                    scenePath = scenePath,
                    writeCommand = sceneCommand,
                    settings = settings,
                    globalUsage = globalUsage,
                    usageSet = usageSet,
                    referenceMap = referenceMap,
                    preloadInfo = new PreloadInfo { preloadObjects = contentObjects },
                    sceneBundleInfo = null
                });

                var contentExternals = contentResult.externalFileReferences.Select(r => r.filePath).ToArray();
                if (contentExternals.Any(p => !p.Contains(k_DefaultResources)))
                {
                    ArtifactImportUtility.Fail(ctx, $"Cannot archive {scenePath}: its content file references files outside the archive: {string.Join(", ", contentExternals)}");
                    return null;
                }
                var contentRequiresDefaultResources = contentExternals.Length > 0;

                // The write lists a file both the shared assets and the scene reference twice; the scene file's own table has it once.
                var sceneDependencies = new List<string>();
                foreach (var external in sceneResult.externalFileReferences)
                {
                    string entry;
                    if (external.filePath == contentName)
                        entry = contentName;
                    else if (external.filePath.Contains(k_DefaultResources))
                        entry = ContentArchiveSceneManifest.GlobalTableDependency;
                    else
                    {
                        ArtifactImportUtility.Fail(ctx, $"Cannot archive {scenePath}: the scene references a file outside the archive: '{external.filePath}'.");
                        return null;
                    }
                    if (!sceneDependencies.Contains(entry))
                        sceneDependencies.Add(entry);
                }

                // The archive takes each alias once, and the writes can list one twice.
                var resourceFiles = new List<ResourceFile>();
                foreach (var file in contentResult.resourceFiles.Concat(sceneResult.resourceFiles))
                {
                    var existing = resourceFiles.FirstOrDefault(r => r.fileAlias == file.fileAlias);
                    if (existing.fileAlias == null)
                        resourceFiles.Add(file);
                    else if (existing.fileName != file.fileName)
                    {
                        ArtifactImportUtility.Fail(ctx, $"Cannot archive {scenePath}: two files share the alias '{file.fileAlias}' ('{existing.fileName}', '{file.fileName}').");
                        return null;
                    }
                }
                if (!resourceFiles.Any(r => r.serializedFile && r.fileAlias == sceneFileName))
                {
                    ArtifactImportUtility.Fail(ctx, $"Cannot archive {scenePath}: writing the scene produced no '{sceneFileName}' serialized file " +
                        $"(wrote {string.Join(", ", resourceFiles.Select(r => r.fileAlias))}).");
                    return null;
                }

                var manifest = new ContentArchiveSceneManifest(
                    sceneName: Path.GetFileNameWithoutExtension(scenePath),
                    sceneFileName: sceneFileName,
                    contentFileName: contentName,
                    contentFileRequiresDefaultResources: contentRequiresDefaultResources,
                    sceneDependencies: sceneDependencies.ToArray(),
                    files: resourceFiles.Select(r => r.fileAlias).ToArray());
                resourceFiles.Add(ContentArchiveManifestWriter.WriteScene(outputFolder, manifest));

                var missing = resourceFiles.Where(r => !File.Exists(r.fileName)).ToList();
                if (missing.Count > 0)
                {
                    ArtifactImportUtility.Fail(ctx, "Cannot archive; resource files not on disk: " + string.Join(", ", missing.Select(m => Path.GetFileName(m.fileName))));
                    return null;
                }

                var archivePath = Path.Combine(outputFolder, baseName + ".ca");
                if (ContentBuildInterface.ArchiveAndCompress(resourceFiles.ToArray(), archivePath, UnityEngine.BuildCompression.LZ4) == 0)
                {
                    ArtifactImportUtility.Fail(ctx, "Failed to archive the scene.");
                    return null;
                }

                return File.ReadAllBytes(archivePath);
            }
            finally
            {
                PreviewTextureCap.Restore(capped);
                foreach (var mesh in madeReadable)
                {
                    if (mesh != null)
                        Resources.UnloadAsset(mesh);
                }
                if (Directory.Exists(outputFolder))
                    Directory.Delete(outputFolder, true);
            }
        }

        static void MakeMeshesReadable(IEnumerable<ObjectIdentifier> objects, List<Mesh> changed)
        {
            foreach (var id in objects)
            {
                if (ContentBuildInterface.GetTypeForObject(id) != typeof(Mesh) || !(ObjectIdentifier.ToObject(id) is Mesh mesh))
                    continue;
                // Unloading the mesh afterwards drops unsaved edits, so a dirty one is left as it is.
                if (mesh.isReadable || EditorUtility.IsDirty(mesh))
                    continue;
                var serialized = new SerializedObject(mesh);
                var property = serialized.FindProperty("m_IsReadable");
                if (property == null)
                    continue;
                // Recorded first, so a failure below still unloads it.
                changed.Add(mesh);
                property.boolValue = true;
                serialized.ApplyModifiedPropertiesWithoutUndo();
            }
        }

        // A scene's components whose scripts are not in the preview player load as missing scripts: say which.
        static void ReportScriptsThePlayerLacks(AssetImportContext ctx, string scenePath, List<ObjectIdentifier> objects, HashSet<string> allowedAssemblies)
        {
            if (allowedAssemblies.Count == 0)
                return;
            var lacking = new SortedSet<string>();
            foreach (var guid in objects.Where(o => ContentBuildInterface.GetTypeForObject(o) == typeof(MonoScript)).Select(o => o.guid).Distinct())
            {
                var path = AssetDatabase.GUIDToAssetPath(guid);
                if (string.IsNullOrEmpty(path))
                    continue;
                foreach (var script in AssetDatabase.LoadAllAssetsAtPath(path).OfType<MonoScript>())
                {
                    var type = script.GetClass();
                    var assembly = type?.Assembly.GetName().Name;
                    if (assembly == null || !allowedAssemblies.Contains(assembly))
                        lacking.Add(type == null ? script.name : $"{type.FullName} ({assembly})");
                }
            }
            if (lacking.Count > 0)
                ctx.LogImportWarning($"Scene Preview: {scenePath} uses {lacking.Count} scripts the preview player does not have; " +
                    "their components load as missing scripts: " + string.Join(", ", lacking));
        }
    }
}
