---
uid: scene-preview
---
# Scene Preview

Build a content archive (`.ca`) for any asset, or a whole scene, on demand, and load it into a running player. A preview player built from your project can then show an asset an artist just pushed, inside a scene you control, without a full game build. The **Scene Preview** sample in `com.unity.pipeline.samples` is a complete preview player that uses this through Project Service.

The package provides three pieces:

| **Piece** | **Assembly** | **Purpose** |
| :--- | :--- | :--- |
| `PreviewSceneArtifactImporter` | `Unity.Pipeline.Editor` (`Unity.Pipeline.Editor.Previews`) | Builds the archive for one asset, for the platform the import runs under. |
| `ContentArchiveLoader` | `Unity.Pipeline.ScenePreview` | Mounts an archive in a player and loads its content. |
| Scene Preview settings | `Assets/Settings/ScenePreview/ScenePreviewSettings.asset`, edited in **Project Settings → Pipeline → Editor** | The preview build profile and the assemblies a preview may contain. |
| `ScenePreviewProfileSettings` | A component of a build profile (Unity 6000.7 and later), edited in **Project Settings → Pipeline → Editor → Scene Preview** | What a preview built under that profile looks like, such as its largest texture. |

`Unity.Pipeline.ScenePreview` compiles into a player only when the `ENABLE_PIPELINE_SCENE_PREVIEW` scripting define is set, so your game's own builds leave it out. The preview build profile sets it, independently of the **Project Settings → Pipeline → Runtime** toggles.

Project Service supports Unity 6000.7 and later, so previews served through it need one of those versions. The importer and the loader work on every version `com.unity.pipeline` supports, so you can still produce an archive locally (refer to [Producing an archive](#producing-an-archive)) and load it on older versions.

## Setting up

1. Make a preview scene: your lighting, volume and camera, and a place to show the asset.
2. In **Project Settings → Pipeline → Editor → Scene Preview**, with the preview platform active and the preview scene open, press **Create Preview Build Profile**. It creates `Assets/Settings/Build Profiles/ScenePreview.asset`, a build profile whose only scene is the open one and whose scripting defines include `ENABLE_PIPELINE_SCENE_PREVIEW`, adds its [Scene Preview settings](#per-profile-settings), and selects it as the **Preview Build Profile**. You can select any other build profile instead; the section offers to add the define to it, and a build of the preview build profile fails without it.
3. Press **Generate Preview Assemblies**. It lists the engine and package assemblies a preview may contain. The section keeps both settings in `Assets/Settings/ScenePreview/ScenePreviewSettings.asset`.
4. Commit the build profile and the settings asset. Project Service imports from the repository, so both must be in it.
5. Build the preview player from the preview build profile.

## What the settings do

- **Preview Build Profile.** The profile the preview player is built from, and the profile previews are built against when the active build profile carries no Scene Preview settings. The importer strips shader variants against the lighting and fog modes of the scenes of the profile it builds against, so an archive only carries the variants the preview player can render. With no Preview Build Profile set and no active profile with settings, the active build profile is used and every import logs a warning.
- **Preview assemblies.** The importer drops any object whose type is not in one of these assemblies, so an archive never references a type the player stripped. Builds of the preview build profile receive them as a link.xml, generated under `Temp/`; your game's own builds keep their normal stripping. With no assemblies listed, nothing is filtered or added.

## Per-profile settings

Everything about a preview that is not the project's content lives on a build profile, and a service only chooses which profile is active: Project Service starts the editor with `-activeBuildProfile`. A build profile with a `ScenePreviewProfileSettings` component is a preview profile. The component is added to a profile with `BuildProfile.AddComponent` (Unity 6000.7 and later), and holds:

| **Setting** | **Effect** |
| :--- | :--- |
| `MaxTextureSize` | The largest side, in pixels, of a texture in a scene or asset archive. `0` is no cap. |

Previews are built against, in this order:

1. The active build profile, when it has Scene Preview settings. This also works in import workers.
2. Otherwise the **Preview Build Profile** setting.
3. Otherwise the active build profile, with a warning. With none, the import fails.

The settings page names the profile in use and why, and an import against the active profile logs it. The build profile's scenes decide the variants stripped, and its settings the texture cap.

**Project Settings → Pipeline → Editor → Scene Preview** lists the project's build profiles with their settings, and adds, edits (with undo) and removes them, which the Build Profiles window cannot do for a package. **Create Preview Build Profile** starts at 512 pixels for a WebGL profile and with no cap for any other. The page adds the settings inside the profile's own file. A component that refers to a separate settings asset works too: the importer follows the reference and rebuilds when that asset changes, a reference to an asset that is gone caps nothing and logs a warning, restoring the asset rebuilds, and the page can remove it.

A capped texture keeps its own mip chain from the first level within the cap, so your project's textures are untouched. A texture stays whole when it has no mipmaps, has crunch compression, is used by a sprite, a terrain's alphamaps or a TextMesh Pro font atlas (they address it in pixels), or has unsaved edits in the editor that imports.

Each archive is keyed on the profile it is built against. Changing that profile's settings rebuilds it. Changing the active profile rebuilds it when the profile previews are built against changes; an active profile without settings, while a Preview Build Profile is set, changes nothing. Unity keeps a result for each profile and settings it was built under, so switching back to a profile finds its earlier archive, as long as the editor still has it in its cache; otherwise it is built again.

An editor before 6000.7 cannot add the settings, but it reads and applies those a newer editor committed in the profile's file, and it takes a change of the active profile only when an archive is next produced.

Every preview import depends on the settings asset, so changing it, from the settings page or through version control, rebuilds existing previews, and so does creating it.

A preview is also rebuilt when anything it was built from changes: the asset or an asset it references, the build profile in use and its settings, one of its scenes or that scene's lighting settings and baked lighting data, the render pipeline assets in use and the assets they reference, or the Graphics and Quality settings.

## Producing an archive

Project Service runs the importer on demand with the import address `T:{guid}+Unity.Pipeline.Editor.Previews.PreviewSceneArtifactImporter` and the artifact name `ca`.

To build one locally, without Project Service:

```
Unity -batchmode -projectPath <project> -buildTarget <platform> \
  -executeMethod Unity.Pipeline.Editor.Previews.PreviewProducer.ProduceFromCommandLine \
  -previewAsset Assets/…/Church.prefab -previewOut /tmp/church.ca
```

From editor code, `PreviewSceneArtifactImporter.Produce(assetPath)` builds it and `PreviewSceneArtifactImporter.GetArchivePath(assetPath)` returns where it is. Your open scenes are left as they are, unsaved changes included.

## Loading an archive

```csharp
var loader = ContentArchiveLoader.Load(path);
yield return loader.WaitForLoad();
if (loader.Succeeded)
    instance = Instantiate(loader.Objects.OfType<GameObject>().First());
…
DestroyImmediate(instance);
loader.Dispose();
```

- Create one loader per archive. Each mounts under a fresh prefix, because a remounted prefix yields a content file that never finishes loading.
- Destroy every instance with `DestroyImmediate` before `Dispose`. A deferred `Destroy` keeps the content file referenced, and its unload times out.
- If the unload times out, `Dispose` logs an error and leaves the archive mounted rather than unmounting it under live content. Call `Dispose` again once the instances are gone.

An asset archive holds one content file and an `archive_manifest.json` naming it and saying whether it references the engine's default resources. The loader reads it; its format is internal to the package and numbered, and the loader refuses an archive of another format with an error naming both, so a player and its archives must come from the same package version.

## Scene archives

An archive of a scene (`.unity`) holds the scene file, one content file with everything the scene references, and a manifest that names both. Produce it as for any asset. With the Universal Render Pipeline, shader variants are trimmed to those the scene's materials draw with; with another pipeline every variant the other stripping keeps stays. The archive is rebuilt when the scene, a prefab or asset it uses, or its lighting changes. The scene's meshes are readable in the archive, so the player can ray-test them. A material that is on a scene renderer and also in a prefab that scripts spawn keeps only the renderer's variants.

```csharp
if (ContentArchiveLoader.IsSceneArchive(path))
{
    var loader = ContentArchiveLoader.LoadScene(path);
    yield return loader.WaitForLoad();
    if (loader.Succeeded)
        Debug.Log(loader.Scene.name);
    …
    yield return loader.UnloadScene();
}
```

- `LoadScene` loads the scene additively and makes it the active scene, so its lighting, skybox and fog apply. Pass `setActive: false` to keep the current one.
- `IsSceneArchive` tells a scene archive from an asset archive without loading it. `Load` refuses a scene archive and `LoadScene` an asset archive, with an error saying which to use.
- Unload with `UnloadScene`, which disposes the loader once the scene is gone. `Dispose` on a loaded scene logs an error and leaves the archive mounted.

## Additional resources

- [Asset previews](asset-previews.md)
- [Runtime connection and setup](runtime-setup.md)
- [Command reference](command-reference.md)
