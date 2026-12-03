using System;
using System.Text.RegularExpressions;
using Unity.Pipeline.Editor.ArtifactImporters;
using UnityEditor;
using UnityEditor.AssetImporters;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Unity.Pipeline.Editor.Previews
{
    // Non-primary: its only extension is override-only, so it never imports a file and never conflicts with another importer's extension.
    // Produced on demand via AssetDatabaseExperimental.ProduceArtifact(new ArtifactKey(guid, typeof(Preview2DArtifactImporter))).
    [ScriptedImporter(Version, exts: new string[0], overrideExts: new[] { Extension }, AllowCaching = true)]
    sealed class Preview2DArtifactImporter : ScriptedImporter
    {
        internal const string Extension = "unitypipeline_preview2d";

        internal const int Version = 2;
        internal const string OutputExt = "png";

        public override void OnImportAsset(AssetImportContext ctx)
        {
            ctx.DependsOnCustomDependency(ArtifactImportUtility.RenderPipelineDependency);
            ctx.DependsOnCustomDependency(ArtifactImportUtility.ColorSpaceDependency);

            ctx.DependsOnArtifact(ctx.assetPath);

            if (IsSkipped(ctx.assetPath))
                return;

            if (IsScene(ctx.assetPath))
            {
                ImportScene(ctx);
                return;
            }

            if (!Preview2DRenderer.CanRender(out var reason))
            {
                Fail(ctx, reason);
                return;
            }

            Object asset = AssetDatabase.LoadMainAssetAtPath(ctx.assetPath);
            if (asset == null)
            {
                Fail(ctx, "the asset could not be loaded");
                return;
            }

            byte[] png;
            try
            {
                png = Preview2DRenderer.RenderAssetToPng(asset, ctx.assetPath);
            }
            catch (Exception e)
            {
                Fail(ctx, e.ToString());
                return;
            }

            // The Editor draws no preview for this asset type: a real result, safe to cache.
            if (png == null)
                return;

            ArtifactImportUtility.DependOnReferencedAssets(ctx, asset);
            ArtifactImportUtility.WriteOutput(ctx, OutputExt, png);
        }

        // A scene's preview is what its main camera sees, drawn in an opened copy of the scene.
        static void ImportScene(AssetImportContext ctx)
        {
            // Opening the scene loads what it uses, and none of that is a dependency the AssetDatabase can see by itself.
            ctx.DependsOnSourceAsset(ctx.assetPath);
            foreach (var dependency in AssetDatabase.GetDependencies(ctx.assetPath, true))
            {
                if (dependency != ctx.assetPath && (dependency.StartsWith("Assets/", StringComparison.Ordinal) || dependency.StartsWith("Packages/", StringComparison.Ordinal)))
                    ctx.DependsOnSourceAsset(dependency);
            }

            if (!Preview2DSceneRenderer.CanRender(out var reason))
            {
                Fail(ctx, reason);
                return;
            }

            byte[] png;
            try
            {
                png = Preview2DSceneRenderer.RenderToPng(ctx.assetPath, out reason);
            }
            catch (Exception e)
            {
                Fail(ctx, e.ToString());
                return;
            }

            if (png == null)
            {
                Fail(ctx, reason);
                return;
            }
            ArtifactImportUtility.WriteOutput(ctx, OutputExt, png);
        }

        // Files that have no preview: scripts, assembly definitions and plugins.
        static readonly Regex s_SkippedPaths = new Regex(@"\.(cs|cpp|c|h|m|mm|asmref|asmdef|rsp|dll|dylib|bundle|xcprivacy|androidlib|so(\.[0-9]+)*)$", RegexOptions.IgnoreCase);

        static bool IsScene(string assetPath) => assetPath.EndsWith(".unity", StringComparison.OrdinalIgnoreCase);

        static bool IsSkipped(string assetPath) => s_SkippedPaths.IsMatch(assetPath) || AssetDatabase.IsValidFolder(assetPath);

        static void Fail(AssetImportContext ctx, string reason) => ArtifactImportUtility.Fail(ctx, $"No preview for {ctx.assetPath}: {reason}");
    }
}
