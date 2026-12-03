using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Unity.Pipeline.Editor.ArtifactImporters;
using Unity.Pipeline.ScenePreview;
using UnityEditor;
using UnityEditor.AssetImporters;
using UnityEditor.Build.Content;
using UnityEditor.Experimental;
using UnityEngine;

namespace Unity.Pipeline.Editor.Previews
{
    /// <summary>
    /// Builds a Scene Preview content archive (.ca) for one asset of any type, to show in a preview
    /// player's scene: a single content file holding the
    /// asset and what it references, plus a <see cref="ContentArchiveManifest"/>, for the platform the
    /// import runs under. A scene (.unity) gets a scene archive instead (<see cref="PreviewSceneArchiveBuilder"/>),
    /// which <see cref="ContentArchiveLoader.LoadScene"/> loads. Project Service runs it on demand by its type name,
    /// <c>T:{guid}+Unity.Pipeline.Editor.Previews.PreviewSceneArtifactImporter</c>, artifact name
    /// <c>ca</c>; <see cref="ContentArchiveLoader"/> loads the result in a player.
    /// </summary>
    /// <remarks>
    /// Shader variants are stripped for the scenes of the active build profile (else the preview build profile),
    /// textures are capped at that profile's maximum texture size, and the content keeps only types from the
    /// assemblies the Scene Preview settings preserve, so the preview player can always load it.
    /// </remarks>
    // Non-primary: its only extension is override-only, so it never imports a file and never conflicts with another importer's extension.
    [ScriptedImporter(Version, exts: new string[0], overrideExts: new[] { Extension }, AllowCaching = true)]
    public sealed class PreviewSceneArtifactImporter : ScriptedImporter
    {
        internal const string Extension = "unitypipeline_previewscene";

        internal const int Version = 17;

        /// <summary>Name of the import result file holding the archive.</summary>
        public const string ArchiveArtifactName = "ca";

        /// <summary>Build the archive. Called by the AssetDatabase.</summary>
        /// <param name="ctx">The import context.</param>
        public override void OnImportAsset(AssetImportContext ctx)
        {
            // Recorded by path, so the import is also redone when the settings asset first appears.
            ctx.DependsOnSourceAsset(ScenePreviewSettings.AssetPath);

            var assetPath = ctx.assetPath;
            var assetGuid = AssetDatabase.GUIDFromAssetPath(assetPath);
            if (assetGuid.Empty())
            {
                ArtifactImportUtility.Fail(ctx, $"Asset not found: {assetPath}");
                return;
            }
            ctx.DependsOnArtifact(assetGuid);

            // Object identifiers come from the file's headers, so an asset that fails to load would still be archived, as a null object.
            var mainAsset = AssetDatabase.LoadMainAssetAtPath(assetPath);
            if (mainAsset == null)
            {
                ArtifactImportUtility.Fail(ctx, $"The asset could not be loaded: {assetPath}");
                return;
            }

            // Reading the target also records it as a dependency, so platforms never share a result.
            var buildTarget = ctx.selectedBuildTarget;

            // Both are needed: which profile this resolves to, and (through the usage below) its file, which holds its settings.
            ctx.DependsOnCustomDependency(ScenePreviewProfileKey.DependencyName);
            var profilePath = ScenePreviewSettings.ResolveBuildProfilePath(out var source);
            var profileGuid = string.IsNullOrEmpty(profilePath) ? default : AssetDatabase.GUIDFromAssetPath(profilePath);
            if (profileGuid.Empty())
            {
                ArtifactImportUtility.Fail(ctx, source == ScenePreviewSettings.BuildProfileSource.None
                    ? "No build profile for the preview: activate one, or set the Preview Build Profile in Project Settings > Pipeline > Editor > Scene Preview."
                    : $"Preview build profile not found: '{profilePath}'.");
                return;
            }
            if (source == ScenePreviewSettings.BuildProfileSource.ActiveFallback)
                ctx.LogImportWarning($"No preview build profile is set and the active build profile carries no Scene Preview settings; using '{profilePath}'.");
            else if (source == ScenePreviewSettings.BuildProfileSource.Active)
                PipelineLog.Info($"Scene Preview: building {assetPath} against the active build profile '{profilePath}'.");

            var globalUsage = PreviewSceneUsage.Compute(ctx, profilePath, out var maxTextureSize);
            if (globalUsage == null)
                return;
            Func<byte[]> build;
            if (mainAsset is SceneAsset)
                build = () => PreviewSceneArchiveBuilder.Build(ctx, assetPath, assetGuid, buildTarget, globalUsage.Value, maxTextureSize, SanitizeName);
            else
                build = () => BuildContentArchive(ctx, assetPath, assetGuid, buildTarget, globalUsage.Value, maxTextureSize);
            var archive = ScenePreviewEngine.WithShaderStrippingCallbacks(ctx, build);
            if (archive == null)
                return;

            ScenePreviewEngine.WriteArtifact(ctx, ArchiveArtifactName, archive);
        }

        static byte[] BuildContentArchive(AssetImportContext ctx, string assetPath, GUID assetGuid,
            BuildTarget target, BuildUsageTagGlobal globalUsage, int maxTextureSize)
        {
            var includedObjects = ContentBuildInterface.GetPlayerObjectIdentifiersInAsset(assetGuid, target);
            if (includedObjects.Length == 0)
            {
                ArtifactImportUtility.Fail(ctx, $"No objects found in asset: {assetPath}");
                return null;
            }

            var dependencies = ContentBuildInterface.GetPlayerDependenciesForObjects(includedObjects, target, null);

            // Default resources ship with every player: map them rather than serialize them, and tell
            // the loader through the manifest that it must supply the global table.
            var filteredDependencies = dependencies.Where(o => !o.filePath.Contains("unity default resources")).ToArray();
            var defaultDependencies = dependencies.Where(o => o.filePath.Contains("unity default resources")).ToArray();

            // A referenced asset changing does not reimport the asset referencing it, so depend on each one.
            foreach (var dependencyGuid in filteredDependencies.Select(o => o.guid).Distinct())
            {
                if (dependencyGuid.Empty() || dependencyGuid == assetGuid)
                    continue;
                var dependencyPath = AssetDatabase.GUIDToAssetPath(dependencyGuid);
                if (string.IsNullOrEmpty(dependencyPath) || dependencyPath.StartsWith("Resources/"))
                    continue;
                ctx.DependsOnArtifact(dependencyGuid);
                // The AssetDatabase drops an artifact dependency the import never loads.
                AssetDatabase.LoadMainAssetAtPath(dependencyPath);
            }

            var objects = new List<ObjectIdentifier>(includedObjects);
            objects.AddRange(filteredDependencies);

            var allowedAssemblies = PreviewLinkXml.ReadAllowList();
            if (allowedAssemblies.Count > 0)
            {
                objects = objects.Where(o =>
                {
                    var type = ContentBuildInterface.GetTypeForObject(o);
                    return type != null && allowedAssemblies.Contains(PipelineUtils.GetAssemblyName(type.Assembly));
                }).ToList();
            }

            var capped = new List<Texture2D>();
            var outputFolder = Path.Combine("Temp", "ScenePreview_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(outputFolder);
            try
            {
                if (maxTextureSize > 0)
                    PreviewTextureCap.Apply(objects, maxTextureSize, capped);

                // internalName and fileName must match, or the archived .resS alias differs from the one the content file references.
                var internalName = SanitizeName(Path.GetFileNameWithoutExtension(assetPath));
                var command = new WriteCommand
                {
                    internalName = internalName,
                    fileName = internalName,
                    serializeObjects = new List<SerializationInfo>()
                };

                // Serialization index 0 is reserved for null references.
                for (int i = 0; i < objects.Count; i++)
                    command.serializeObjects.Add(new SerializationInfo { serializationObject = objects[i], serializationIndex = i + 1 });

                var objectIds = objects.ToArray();
                var usageSet = new BuildUsageTagSet();
                ContentBuildInterface.CalculateBuildUsageTags(objectIds, objectIds, globalUsage, usageSet);

                var referenceMap = new BuildReferenceMap();
                referenceMap.AddMappings(internalName, command.serializeObjects.ToArray());
                foreach (var dependency in defaultDependencies)
                    referenceMap.AddMapping(dependency.filePath, dependency.localIdentifierInFile, dependency);

                var writeResult = ContentBuildInterface.WriteSerializedFile(outputFolder, new WriteParameters
                {
                    writeCommand = command,
                    settings = new BuildSettings { target = target, group = BuildPipeline.GetBuildTargetGroup(target), typeDB = null },
                    globalUsage = globalUsage,
                    usageSet = usageSet,
                    referenceMap = referenceMap,
                    bundleInfo = null
                });

                var resourceFiles = writeResult.resourceFiles.ToList();
                resourceFiles.Add(ContentArchiveManifestWriter.Write(outputFolder, internalName, defaultDependencies.Length > 0));

                var missing = resourceFiles.Where(r => !File.Exists(r.fileName)).ToList();
                if (missing.Count > 0)
                {
                    ArtifactImportUtility.Fail(ctx, "Cannot archive; resource files not on disk: " + string.Join(", ", missing.Select(m => Path.GetFileName(m.fileName))));
                    return null;
                }

                var archivePath = Path.Combine(outputFolder, internalName + ".ca");
                if (ContentBuildInterface.ArchiveAndCompress(resourceFiles.ToArray(), archivePath, UnityEngine.BuildCompression.LZ4) == 0)
                {
                    ArtifactImportUtility.Fail(ctx, "Failed to archive the content file.");
                    return null;
                }

                return File.ReadAllBytes(archivePath);
            }
            finally
            {
                PreviewTextureCap.Restore(capped);
                if (Directory.Exists(outputFolder))
                    Directory.Delete(outputFolder, true);
            }
        }

        /// <summary>
        /// Produce the archive for an asset now, in this editor. The user's open scenes are left as they are.
        /// </summary>
        /// <param name="assetPath">Project-relative path of the asset.</param>
        /// <returns>True when the archive was produced.</returns>
        public static bool Produce(string assetPath)
        {
            var guid = AssetDatabase.GUIDFromAssetPath(assetPath);
            if (guid.Empty())
            {
                PipelineLog.Error($"Scene Preview: asset not found: '{assetPath}'.");
                return false;
            }

            // A change of the resolved profile that no event reported yet must be seen before the import.
            ScenePreviewProfileKey.RegisterAndRefresh();

            if (!ScenePreviewEngine.ProduceArtifact(new ArtifactKey(guid, typeof(PreviewSceneArtifactImporter))))
            {
                PipelineLog.Error($"Scene Preview: could not build the content archive for '{assetPath}'.");
                return false;
            }
            return true;
        }

        /// <summary>Path of an asset's produced archive, or null if it has not been produced.</summary>
        /// <param name="assetPath">Project-relative path of the asset.</param>
        /// <returns>The archive's path, which may be virtual: copy it out with <c>FileUtil.ReplaceFile</c>.</returns>
        public static string GetArchivePath(string assetPath)
        {
            var guid = AssetDatabase.GUIDFromAssetPath(assetPath);
            if (guid.Empty())
                return null;

            // The artifact looked up is the one under the profile resolved now.
            ScenePreviewProfileKey.Register();
            var paths = ScenePreviewEngine.GetArtifactPaths(new ArtifactKey(guid, typeof(PreviewSceneArtifactImporter)));
            return paths?.FirstOrDefault(p => p.EndsWith("." + ArchiveArtifactName, StringComparison.OrdinalIgnoreCase));
        }

        // Content file names are aliases inside the archive, so keep them lower-case and path-safe.
        static string SanitizeName(string name)
        {
            if (string.IsNullOrEmpty(name))
                return "previewcontent";
            return new string(name.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) || c == '_' || c == '-' ? c : '_').ToArray());
        }
    }
}
