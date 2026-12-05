# Fuluma Render Feature

URP Renderer Feature: `FulumaRenderFeature`

The URP renderer feature that culls and draws the fake lights of one light store, at full resolution or through a
downsampled light buffer.

![Fuluma Render Feature on a Universal Renderer, with its default settings (sections folded)](https://raw.githubusercontent.com/Saesentsessis/Fuluma/main/resources/images/FulumaRenderFeatureInspector.png)

## Overview

Add it to a Universal Renderer (**Add Renderer Feature > Fuluma Render Feature**). Every frame, for every camera
that draws it, the feature culls the lights of its store on worker threads, picks a proxy LOD per light, and draws
them additively with an analytical shader, straight onto the camera or into a downsampled light buffer that is then
upscaled. It works with URP's RenderGraph and in URP's Compatibility Mode (see
[Render paths](#render-paths)).

> [!IMPORTANT]
> **The renderer must be the one in use.** The feature draws only on the renderers it is added to, so every quality
> level's URP asset (and every renderer a camera may use) needs one. The inspector of every light and clip box warns
> when no renderer draws its store, or when a quality level doesn't.

- **One store per feature.** The feature draws its **Override Store**, or the default store when that is empty.
  Lights in another store need a feature of their own. See
  [Light Stores & Cameras](../README.md#light-stores--cameras).
- **Camera filter.** A camera draws the lights only if its culling mask includes one of **Camera Layers**. Preview
  cameras (inspector and asset previews) and cameras rendering into a depth-only texture never draw them.
- **Pass event.** The default, **After Rendering Skybox**, is recommended: the lights read the scene depth the
  opaques leave behind, glow in front of the sky, and transparent objects drawn afterwards blend over the glow behind
  them. **After Rendering Opaques** is fine where no sky shows: URP draws the skybox after it, over any glow in front
  of the sky. **After Rendering Transparents** draws the glow over transparent objects instead, even those in front
  of it, since they write no depth. Events before the opaques have no scene depth to read. A downsampled buffer with
  Before Opaques timing is shaded after URP's depth prepass whatever the event; only its composite runs at the event.

## Properties

| Property | Description                                              | Default                | Range                 | Runtime change              |
|----------|----------------------------------------------------------|------------------------|-----------------------|-----------------------------|
| Event    | When in URP's frame the lights are drawn (see Overview). | After Rendering Skybox | Any `RenderPassEvent` | Applies from the next frame |

**Lights**

![The Lights section: Override Store, Camera Layers, Light Intensity, at their defaults](https://raw.githubusercontent.com/Saesentsessis/Fuluma/main/resources/images/InspectorLights.png)

| Property        | Description                                                                                                                                       | Default              | Range           | Runtime change     |
|-----------------|---------------------------------------------------------------------------------------------------------------------------------------------------|----------------------|-----------------|--------------------|
| Override Store  | The store whose lights this feature draws. Empty: the default store, where components register unless they name a store of their own.             | None (default store) | Any Light Store | Recreates the pass |
| Camera Layers   | Cameras draw the lights only if their culling mask includes one of these layers, as if the lights lived on them. Preview cameras never draw them. | Everything           | Any layer mask  | Immediate          |
| Light Intensity | Global multiplier on the brightness of every fake light the feature draws, whatever its type. 0 skips the feature: no culling, no passes.         | 1                    | ≥ 0             | Immediate          |

> [!NOTE]
> **Lights that emit nothing** (intensity 0, color alpha 0, or a black color) are skipped by culling at no extra
> cost, so dimming a light to 0 removes its draw too. With **Light Intensity** at 0 the whole feature does nothing.

**Scattering**

![The Scattering section: Scattering Phase, Scattering Anisotropy, Distance Falloff, Lamp Glare, at their defaults](https://raw.githubusercontent.com/Saesentsessis/Fuluma/main/resources/images/InspectorScattering.png)

They apply to every light without a [light profile](LightProfile.md). Point lights draw every option through the
[lookup table](LookupTables.md); for spot lights Henyey-Greenstein and Unity falloff are shader variants, Lamp Glare a
material value, and so is Henyey-Greenstein for point lights in closed form (**Point Light Lookup Table** off). See
[Scattering](../README.md#scattering) for how they look and cost.

| Property              | Description                                                                                                                                                                                                                                                                                                                                                                                                       | Default      | Range                        | Runtime change |
|-----------------------|-------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|--------------|------------------------------|----------------|
| Scattering Phase      | How the haze scatters light toward the camera. Isotropic: equally in every direction, a beam looks the same from every side. Henyey-Greenstein: mostly onward, as real haze does, so beams look faint from the side and bright when looking toward their lamp.                                                                                                                                                    | Isotropic    | Isotropic, Henyey-Greenstein | Immediate      |
| Scattering Anisotropy | With Henyey-Greenstein: how strongly the haze scatters onward (the mean cosine of the scattering angle). 0 scatters equally in every direction; real haze sits around 0.7 to 0.85. It redistributes light without adding any. Point lights and spot lights' inner cones (from the lookup table) stay within about 1% at any value; above 0.8 a spot light's penumbra gets less accurate toward the lamp (worst view ray off by up to about 14% at 0.8 and a third at 0.9 against an exact integral), and point lights in closed form stay within about 1% on average on Accurate LODs (Fast LODs: about 10% off); the whole range stays available. | 0.7          | 0 to 0.95                    | Immediate      |
| Distance Falloff      | How the glow fades with the distance from the lamp. Range Scaled: inverse square scaled by the light's range, so a light looks the same at any size. Unity: URP's own light attenuation, inverse square in world units with URP's fade toward the range, so intensity means what a Unity Light's does.                                                                                                            | Range Scaled | Range Scaled, Unity          | Immediate      |
| Lamp Glare            | How bright a light gets at its lamp. None: the lamp has a small size (2% of the range), keeping the glow next to it finite. Point: a point lamp, glaring where rays pass close to it.                                                                                                                                                                                                                             | None         | None, Point                  | Immediate      |

**Fidelity**

![The Fidelity section with the Fidelity Features list open: every fidelity feature but Wide Cone Precision ticked by default](https://raw.githubusercontent.com/Saesentsessis/Fuluma/main/resources/images/InspectorFidelity.png)

| Property                 | Description                                                                                                                                                                                                                               | Default                     | Range           | Runtime change                                                                  |
|--------------------------|-------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|-----------------------------|-----------------|---------------------------------------------------------------------------------|
| Fidelity Features        | Optional parts of the rendering, each trading quality against cost: Scene Depth, Clip Boxes, Near Plane Fade, Wide Cone Precision, Spot Light LODs, Point Light LODs, Spot Light Lookup Table, Point Light Lookup Table, Spot Light Profiles, Spot Light Profile Colors, Point Light Profiles, Point Light Profile Colors (below). See [Fidelity Features](../README.md#fidelity-features) for what each does and costs. | All but Wide Cone Precision | Any combination | Scene Depth, the LOD flags, the lookup table and profile flags apply from the next frame; the others immediately                        |
| Near Plane Fade Distance | Distance past the near clipping plane, along the view direction, over which the glow fades in (with Near Plane Fade on).                                                                                                                  | 0.5                         | ≥ 0.001         | Immediate                                                                       |

The lookup table and profile flags:

| Flag | On (the default) | Off |
|---|---|---|
| Spot Light Lookup Table | Accurate spot lights without a profile take the part of each ray inside the inner cone from the [lookup table](LookupTables.md)'s Scattering slice (two fetches, exact with any phase): cheaper, and more accurate facing the lamp at high anisotropy. | The inner cone is sampled like the penumbra. Profiled spot lights draw through the table either way. |
| Point Light Lookup Table | Point lights without a profile draw through the lookup table's Scattering slice. | They draw in closed form, with no table slice: exact with Isotropic scattering; Henyey-Greenstein takes 3 phase samples per ray, within about 1% on average on Accurate point LODs (Fast LODs: about 10% from an anisotropy of 0.8) ([Lookup Tables](LookupTables.md#point-lights-in-closed-form)). Profiled point lights draw through the table either way. |
| Spot Light Profiles, Point Light Profiles | Lights of that type draw with their [light profile](LightProfile.md) (`LightStore.SetProfile`, a component's Profile). | Profiled lights of that type draw like unprofiled ones (the Scattering settings); Automatic stripping drops that type's profiled variants. |
| Spot Light Profile Colors, Point Light Profile Colors | Profiles with a Two-Color Gradient draw it on lights of that type (with that type's Profiles on). | Those profiles draw monochrome, in the light's color; Automatic stripping drops that type's two-color variants. |

**Memory**

![The Memory section: Dynamic Buffer Count and GPU Buffer Type, at their defaults](https://raw.githubusercontent.com/Saesentsessis/Fuluma/main/resources/images/InspectorMemory.png)

| Property             | Description                                                                                                                                                                                                                                                                                                                                                                                                            | Default | Range  | Runtime change                                                      |
|----------------------|------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|---------|--------|---------------------------------------------------------------------|
| Dynamic Buffer Count | GPU buffers that per-frame data (dynamic lights' transforms, dynamic clip boxes) rotates through; each frame writes the next one, so the GPU can still read the frames before. 3 covers a GPU running one to two frames behind; 2 saves memory where it runs at most one frame behind; 1 rewrites a buffer the GPU may still be reading (a stall, or moving lights a frame off), fine without dynamic lights or boxes. | 3       | 1 to 3 | Inspector only; used when the store's GPU buffers are first created |
| GPU Buffer Type | How the light data reaches the shader. **Auto**: constant buffers on OpenGL ES 3, OpenGL Core and Switch (as URP does for its own lights: usually faster there), structured buffers elsewhere, each falling back to the other. **Prefer Structured**: structured buffers (SSBOs) wherever the device has them in vertex shaders, else constant buffers. **Constant**: constant buffers only. Without GPU instancing, or without any type the setting allows, nothing draws and the pass logs why. `ActiveGpuBufferType` tells which type is in use. | Auto | Auto, Prefer Structured, Constant | Recreates the pass |

> [!NOTE]
> **Constant buffers** (GPU Buffer Type Constant, or Auto on OpenGL ES 3, OpenGL Core and Switch): each frame and camera, the
> visible lights' data is copied into constant buffers and drawn in windows of 16 KB, or 64 KB where the device binds
> that much (`SystemInfo.maxConstantBufferSize`).
>
> | Limit | 16 KB windows | 64 KB windows |
> |---|---|---|
> | Lights per draw without clip boxes | 512 | 2,048 |
> | Lights per draw with clip boxes | 341 | 1,365 |
> | Distinct clip boxes a camera's visible lights can use | 341 | 1,365 |
>
> More lights than a draw holds just take more draws. Lights sharing boxes (a room's keep box for all its lights) count
> each box once.

> [!WARNING]
> Past the clip box limit, the lights whose boxes don't fit are **not drawn**: never drawn without their boxes, which
> would let them glow through walls. A warning is logged once, and `FulumaProfiling.LastSkippedClipBoxSpotLights`
> counts them.

> [!IMPORTANT]
> **GPU instancing is required.** Without it (`SystemInfo.supportsInstancing`; Unity turns it off on some older GPUs,
> such as the Adreno 3xx series) the feature logs an error and draws nothing.

**Spot Lights**

![The Spot Lights section: descriptor, Max Spot Lights, Spot Light Buffer Size with its GPU memory, shader](https://raw.githubusercontent.com/Saesentsessis/Fuluma/main/resources/images/InspectorSpotLights.png)

| Property               | Description                                                                                                                                      | Default              | Range                                                     | Runtime change                                                      |
|------------------------|--------------------------------------------------------------------------------------------------------------------------------------------------|----------------------|-----------------------------------------------------------|---------------------------------------------------------------------|
| Spot Light Descriptor  | Proxy mesh LODs for spot lights, picked per light by its size on screen. See [Spot Light Proxy Array](SpotLightProxyArrayDescriptor.md).         | None (built-in set)  | Any Spot Light Proxy Array                                | Recreates the pass                                                  |
| Max Spot Lights        | Most spot lights drawn per camera, static and dynamic together. Visible lights past it are skipped, with a warning.                              | 65536                | ≥ 1                                                       | Immediate                                                           |
| Spot Light Buffer Size | Initial capacity, in spot lights, of the store's GPU buffers; they grow when needed. The line under the field shows the GPU memory it allocates. | 256                  | ≥ 1 (allocates at least 64, rounded up to a power of two) | Inspector only; used when the store's GPU buffers are first created |
| Spot Light Shader      | `Hidden/Fuluma/Analytical/SpotLight`, filled in by the Editor when empty so builds include it.                                                   | The package's shader | Shader                                                    | Next camera                                                         |

> [!NOTE]
> **Max Spot Lights.** Visible lights past the limit are skipped, with a warning logged once.

**Point Lights**

![The Point Lights section: descriptor, Max Point Lights, Point Light Buffer Size with its GPU memory, shader](https://raw.githubusercontent.com/Saesentsessis/Fuluma/main/resources/images/InspectorPointLights.png)

| Property                | Description                                                                                                                                        | Default              | Range                                                     | Runtime change                                                      |
|-------------------------|----------------------------------------------------------------------------------------------------------------------------------------------------|----------------------|-----------------------------------------------------------|---------------------------------------------------------------------|
| Point Light Descriptor  | Proxy mesh LODs for point lights, picked per light by its size on screen. See [Point Light Proxy Array](PointLightProxyArrayDescriptor.md).        | None (built-in set)  | Any Point Light Proxy Array                               | Recreates the pass                                                  |
| Max Point Lights        | Most point lights drawn per camera, static and dynamic together. Visible lights past it are skipped, with a warning.                               | 65536                | ≥ 1                                                       | Immediate                                                           |
| Point Light Buffer Size | Initial capacity, in point lights, of the store's GPU buffers; they grow when needed. The line under the field shows the GPU memory it allocates. | 256                  | ≥ 1 (allocates at least 64, rounded up to a power of two) | Inspector only; used when the store's GPU buffers are first created |
| Point Light Shader      | `Hidden/Fuluma/Analytical/PointLight`, filled in by the Editor when empty so builds include it.                                                    | The package's shader | Shader                                                    | Next camera                                                         |

**Lookup Table**

![The Lookup Table section: rows, baking, accuracy, release delay, strategy and the bake shaders, at their defaults](https://raw.githubusercontent.com/Saesentsessis/Fuluma/main/resources/images/InspectorLookupTable.png)

| Property                   | Description                                                                                                                                        | Default              | Range                 | Runtime change                                |
|----------------------------|----------------------------------------------------------------------------------------------------------------------------------------------------|----------------------|-----------------------|-----------------------------------------------|
| Lookup Table Rows          | Rows of the lookup table the point lights and the spot lights' inner cones draw through; it is twice as wide, 8 bytes per row² and slice (128 KB at 128 rows). | 128 | 8 to 512 | Next frame (recreates and rebakes the table) |
| Lookup Table Baking        | How the table is baked: Prefer GPU Compute, GPU Raster (a full-screen triangle) or CPU (Burst jobs). A type the device can't do falls back to the next one. | Prefer GPU Compute | Lookup Table Baking | Next frame |
| Lookup Table Accuracy      | How the table lays out its columns along each row's chord: Sqrt Chord Columns (the cheapest) or Accurate Chord Columns (denser at the ray's closest point to the lamp, about a fifth more point light shading). | Sqrt Chord Columns | Point Light Lookup Accuracy | Next frame (rebakes the table) |
| Lookup Table Release Delay | Seconds a table slice (a profile's, or the Scattering settings') stays after the last light using it is gone (0: freed at the next frame). Lights that come back within it reuse the slice without a rebake. | 15 | ≥ 0 | Next frame |
| Lookup Table Strategy      | How the table's slice count follows the slices in use. Fewer Rebuilds: doubles when full (1, 2, 4, 8...), keeps freed slices for the next ones and shrinks only at a quarter use (up to twice the memory). Least Memory: exactly the slices in use, recreated on every change. | Fewer Rebuilds | Lookup Table Strategy | Next frame |
| Lookup Table Compute Shader, Lookup Table Raster Shader | The table's bake shaders, filled in by the Editor when empty so builds include them. | The package's shaders | Shaders | Next bake          |

Point lights draw through a pre-integrated chord lookup table: two texture fetches per light and view ray, whatever the
phase, falloff window or profile (without a profile, only with the **Point Light Lookup Table** fidelity feature on;
off, they draw in closed form); with **Spot Light Lookup Table**, Accurate spot lights integrate the part of each ray
inside their inner cone from it too. The table holds one slice per profile some light uses (the feature's Scattering
settings count as one; no lights reading it, no table). Every Fuluma render feature shares the same tables: two
features with the same Lookup Table Rows and Accuracy and the same Scattering settings bake one slice. It is baked on
the first camera that draws and rebaked, slice by slice, when what it is baked from changes; when its slice count
changes, the slices it keeps are copied over on the GPU instead of rebaked. Features sharing a table: the best baking type and Fewer Rebuilds win.
Memory, baking per graphics API and when changes apply: [Lookup Tables](LookupTables.md).

Point lights share the feature's Light Intensity, Scattering settings, Scene Depth, near-plane fade, clip boxes, light
buffer and event with spot lights.

> [!NOTE]
> **New fidelity flags on existing features.** Point Light LODs and the lookup table and profile flags are on for new
> render features. Features saved before they existed keep their flags as they were, so these are off: tick them, or
> every point light uses LOD0, spot lights sample their inner cone, point lights draw in closed form and profiles draw
> as if unset.

> [!WARNING]
> **Shaders in builds.** Builds include only referenced shaders. The Editor fills in empty shader fields; a build
> flow that clears them leaves the player without the shaders, and the lights don't draw.

**Clip Boxes**

![The Clip Boxes section: Clip Box Piece Limit and Clip Box Buffer Size with its GPU memory](https://raw.githubusercontent.com/Saesentsessis/Fuluma/main/resources/images/InspectorClipBoxes.png)

| Property             | Description                                                                                                                                                                                                                                                                | Default | Range                                                     | Runtime change                                                      |
|----------------------|----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|---------|-----------------------------------------------------------|---------------------------------------------------------------------|
| Clip Box Piece Limit | Most pieces a clipped light's ray is integrated in. Each piece costs one more integration on the pixels that have it; past the limit, further pieces merge into the last one (the gaps between them glow). 3 covers rooms with one cut-out; 5 is exact for any four boxes. | 3       | 3 to 5                                                    | Immediate                                                           |
| Clip Box Buffer Size | Initial capacity, in clip boxes, of the store's GPU box buffers; they grow when needed.                                                                                                                                                                                    | 16      | ≥ 1 (allocates at least 16, rounded up to a power of two) | Inspector only; used when the store's GPU buffers are first created |

**Light Buffer**

![The Light Buffer section: scale, lights, large light screen size, upsample, timing and shader, at their defaults](https://raw.githubusercontent.com/Saesentsessis/Fuluma/main/resources/images/InspectorLightBuffer.png)

| Property                | Description                                                                                                                                                                                                                                                                          | Default              | Range                               | Runtime change                                                                  |
|-------------------------|--------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|----------------------|-------------------------------------|---------------------------------------------------------------------------------|
| Light Buffer Scale      | Resolution the lights are shaded at, as a fraction of the camera's width and height (0.5 = a quarter of the pixels). Below 1 they draw into a smaller buffer that is then upscaled onto the camera. 1 draws straight onto the camera. See [Light Buffer](../README.md#light-buffer). | 0.5                  | 0.01 to 1                           | Between two values below 1: from the next camera; crossing 1 recreates the pass |
| Light Buffer Lights     | All: the buffer shades every light. Large Only: only lights at least Large Light Screen Size on screen, and lights the camera is inside of; smaller lights draw at full resolution (one more pass; consider All on tile-based mobile GPUs).                                          | All                  | All, Large Only                     | Next frame                                                                      |
| Large Light Screen Size | With Large Only: a light's bounding-sphere diameter, as a fraction of the screen height, from which it is shaded in the buffer.                                                                                                                                                      | 0.15                 | 0.01 to 1                           | Next frame                                                                      |
| Light Buffer Upsample   | Depth Aware keeps glow from bleeding over nearer geometry (3 texture reads per pixel, 6 at depth edges); Bilinear is the cheapest (1).                                                                                                                                               | Depth Aware          | Depth Aware, Bilinear               | Next frame                                                                      |
| Light Buffer Timing     | When a downsampled buffer is shaded: Before Opaques (from URP's depth prepass), After Opaques, or Auto (before only when the renderer's settings already make URP render a depth prepass; in Compatibility Mode by URP's rules for that mode).                                       | Auto                 | Auto, After Opaques, Before Opaques | Immediate                                                                       |
| Light Buffer Shader     | `Hidden/Fuluma/LightBuffer`, filled in by the Editor when empty so builds include it. Used only with a downsampled buffer.                                                                                                                                                           | The package's shader | Shader                              | Next camera                                                                     |

> [!NOTE]
> **No lights, no buffer.** A downsampled buffer's passes (depth downsample, clear, composite) are whole-screen work,
> so a camera that sees no lights skips them. In Compatibility Mode the frame's own culling decides. With RenderGraph
> the frame is recorded before culling ends, so the camera's previous frame decides: with Large Only, a frame after one
> without large lights draws everything at full resolution; with All, the same happens only where full-resolution
> drawing reads the depth input attachment (Unity 6.6 and newer), and elsewhere the buffer's passes always run. A light
> appearing in such a frame is drawn at full resolution for that frame, never lost.

> [!NOTE]
> **Deferred paths.** With Light Buffer Timing on Auto, Deferred and Deferred+ never use a prepass, so the buffer is
> shaded after the opaques there.

## Scripting

| Member                                                                                                                           | Description                                                                                   |
|----------------------------------------------------------------------------------------------------------------------------------|-----------------------------------------------------------------------------------------------|
| `RenderPassEvent`                                                                                                                | The pass event.                                                                               |
| `OverrideStore`                                                                                                                  | The store drawn; null means `LightStore.Default`. Reading it never creates the default store. |
| `Store`                                                                                                                          | The store actually drawn: `OverrideStore`, or `LightStore.Default`.                           |
| `CameraLayers`, `LightIntensity`                                                                                                 | Camera filter and global intensity.                                                           |
| `ScatteringPhase`, `ScatteringAnisotropy`, `DistanceFalloff`, `LampGlare`                                                        | Scattering settings; they apply at once, without recreating the pass (the point lights' table slice from the next frame). |
| `FidelityFeatures`                                                                                                               | All fidelity features as one flags value; changed bits are applied only.                      |
| `UseSceneDepth`, `UseClipBoxes`, `UseNearPlaneFade`, `UseWideConePrecision`, `UseSpotLightLods`, `UsePointLightLods`             | One fidelity feature each.                                                                    |
| `UseSpotLightLookupTable`, `UsePointLightLookupTable`, `UseSpotLightProfiles`, `UseSpotLightProfileColors`, `UsePointLightProfiles`, `UsePointLightProfileColors` | One lookup table or profile fidelity feature each; they apply from the next frame. |
| `NearPlaneFadeDistance`, `ClipBoxPieceLimit`, `MaxSpotLights`, `SpotLightDescriptor`, `SpotLightShader`                          | As in the Inspector.                                                                          |
| `LightBufferScale`, `LightBufferLights`, `LargeLightScreenSize`, `LightBufferUpsample`, `LightBufferTiming`, `LightBufferShader` | Light buffer settings.                                                                        |
| `SpotLightBufferSize`, `ClipBoxBufferSize`, `DynamicBufferCount`                                                                 | Read-only: the capacities used when a store's GPU buffers are created.                        |
| `LookupTableRows`, `LookupTableBaking`, `LookupTableAccuracy`, `LookupTableReleaseDelay`, `LookupTableStrategy` | Lookup table settings; they apply from the next frame. |
| `ReleaseUnusedLookupSlices()` | Frees, at the next frame, every lookup table slice no light uses (of every feature), without waiting for the release delay, and shrinks the tables as far as their strategies allow. |
| `ReleaseUnusedProxyLods()` | Frees, at once, every cached spot light proxy LOD no pass draws with (of every feature): the LODs of descriptors or LOD sets no longer assigned. A rebuild that needs one again builds it (about 0.1 ms per LOD) instead of copying it. |
| `GpuBufferType`, `ActiveGpuBufferType` | The GPU Buffer Type setting (setting it recreates the pass), and the type it resolved to on this device (`GpuBufferStorage`: None, Structured or Constant). |

> [!WARNING]
> **Shader variants in builds.** By default a build keeps only the shader variants its features' settings use
> ([Shader Variant Stripping](../README.md#shader-variant-stripping)). Settings that switch a variant (the Scattering
> options and most fidelity features) and are changed from scripts at runtime need those variants kept: list the
> setups in a shader variant collection on Project Settings > Fuluma, or use Custom mode there. Light Buffer Scale is
> safe to change at runtime.

> [!NOTE]
> **Profile variants.** The four profile fidelity features are on by default, so Automatic stripping keeps every
> profiled and two-color variant (about three times the spot light variants and twice the point light variants of a
> project without profiles; about 24 KB resident per spot light variant and 14 KB per point light variant). Untick
> those a project doesn't use ([Performance](Performance.md#memory)); a build notes a feature that has them on while
> the project has no Light Profile asset.

> [!TIP]
> **Pass rebuilds.** Settings marked "Recreates the pass" rebuild the materials and proxy mesh, so change them on
> events such as a settings menu, not every frame. Setting them from a script only marks the passes for a rebuild,
> which runs once at the start of the next frame's rendering: changing several such settings in a row costs one
> rebuild. The values themselves are corrected at once, and reading the feature's state that depends on the passes
> (such as `ActiveGpuBufferType`) rebuilds them first.

Pointing the feature at another store, for example one per loaded level:

```C#
using Saesentsessis.Fuluma.Core;
using Saesentsessis.Fuluma.Rendering.URP;
using UnityEngine.Rendering.Universal;

public static void DrawStore(UniversalRendererData rendererData, LightStore levelStore)
{
    if (rendererData.TryGetRendererFeature(out FulumaRenderFeature fuluma))
        fuluma.OverrideStore = levelStore; // Recreates the pass; null draws LightStore.Default again.
}
```

## Render paths

URP runs renderer features through its RenderGraph or, where it still has it, through Compatibility Mode. The feature
supports both and draws the same picture.

| Unity             | URP          | RenderGraph | Compatibility Mode                                              |
|-------------------|--------------|-------------|-----------------------------------------------------------------|
| 2022.3            | 14           | No          | Always                                                          |
| 6000.0 to 6000.2  | 17.0 to 17.2 | Yes         | When enabled in Project Settings > Graphics (deprecated by URP) |
| 6000.3            | 17.3         | Yes         | When enabled, with Unity's `URP_COMPATIBILITY_MODE` define      |
| 6000.4 and newer  | 17.4 and up  | Yes         | No (removed from URP)                                           |

The pass reads the mode when it is created; switching it recreates URP's pipeline, and with it the pass.

Differences in Compatibility Mode:

- **Scene depth at full resolution** comes from URP's depth texture: there are no depth input attachments, so URP
  adds a depth copy (requested by the feature itself; nothing to enable). A downsampled buffer reads the camera's
  depth attachment directly where the camera certainly renders into an intermediate depth texture (HDR on, the
  default, or the opaque texture), and URP's depth texture otherwise.
- **Render pass merging** on tile-based GPUs: on Unity 2022.3, URP turns its native render passes off for a camera
  that runs any third-party feature. The 2-7% that Before Opaques timing saves with RenderGraph by keeping URP's
  passes merged hasn't been measured in Compatibility Mode.
- **Several cameras** of different sizes share one set of light buffer textures, reallocated when the size changes
  (measured with up to 8 split-screen cameras on two phones: no measurable cost).

With RenderGraph, depth input attachments (full-resolution draws reading the depth from tile memory) need Unity 6.6 or
newer and a graphics API that supports them; Deferred+ needs Unity 6.1 or newer.
