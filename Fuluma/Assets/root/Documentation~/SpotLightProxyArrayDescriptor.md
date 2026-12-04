# Spot Light Proxy Array

Asset (`ScriptableObject`): `SpotLightProxyArrayDescriptor`, created from **Assets > Create > Saesentsessis > Fuluma > Spot Light Proxy Array Descriptor**

The proxy mesh LODs a render feature draws spot lights with, picked per light by its size on screen, and how
accurately each LOD's lights are shaded. When the feature has none, a built-in set is used.

![A Spot Light Proxy Array: the LOD bar (LOD 0 to 4 from 100% screen size down to 2%), the LOD list with each LOD's band resolutions, screen size and quality, and in the Scene view the ring of screen sizes LOD 1 covers](https://raw.githubusercontent.com/Saesentsessis/Fuluma/main/resources/images/SpotLightProxyArrayInspector.png)

## Overview

Each fake spot light is drawn as a proxy mesh: a cone with a rounded cap that encloses the light's volume. The shader
computes the glow exactly for every pixel the proxy covers, so the proxy's resolution decides only how tightly it
encloses the volume, not how the glow looks.

- **Bands.** A LOD is a list of band resolutions: vertices per ring, from the rim (which is also the cone side's
  resolution) toward the tip of the cap. Each band needs at least 3 vertices.
- **Screen sizes.** A light uses the first LOD whose screen size it reaches (its bounding-sphere diameter over the
  screen height); the last LOD takes every smaller light. Screen sizes must not increase from one LOD to the next.
- **The trade-off.** A coarse proxy has fewer vertices, but it must be inflated more to still enclose the cone, so
  it covers more pixels that miss the volume. Fewer vertices save vertex work and add fragment work.
- **Quality.** Each LOD picks how its lights are shaded: **Accurate** (the full model) or **Fast** (one sample per
  view ray, about half the pixel cost). Far lights are small on screen and rarely need the accurate path, so a common
  setup keeps LOD 0 Accurate and makes the coarser LODs Fast. Fast on LOD 0 makes every light Fast. See
  [Quality](#quality).

Assign the asset to the render feature's **Spot Light Descriptor**. Without one, the feature uses a built-in set of
three LODs:

| LOD | Band resolutions | Screen size | Quality  |
|-----|------------------|-------------|----------|
| 0   | 16, 12, 9, 7, 4  | ≥ 0.25      | Accurate |
| 1   | 12, 9, 7, 4      | ≥ 0.08      | Accurate |
| 2   | 10, 7, 4         | the rest    | Accurate |

The inspector shows the LODs on a bar above the list: drag a boundary to change where a LOD ends, right-click a LOD to
insert or delete one. Selecting a LOD in the bar draws its range of screen sizes in the Scene view: a ring between the
circles a light fills on screen at that LOD's largest and smallest size.

> [!NOTE]
> **Spot Light LODs off.** With the Spot Light LODs fidelity feature off, every light uses LOD0 only.

## Properties

| Property                | Description                                                                     | Default         | Range    | Runtime change                                              |
|-------------------------|---------------------------------------------------------------------------------|-----------------|----------|-------------------------------------------------------------|
| LODs                    | Proxy LODs, finest first, with non-increasing screen sizes. At most 8 are used. | None (built-in) | 1 to 8   | Applies when a feature's pass is next recreated (see below) |
| LODs > Band Resolutions | Vertices per ring, from the rim toward the cap tip.                             | Per LOD         | ≥ 3 each | As above                                                    |
| LODs > Screen Size      | Smallest screen size drawn with this LOD; smaller lights use the next one.      | Per LOD         | ≥ 0      | As above                                                    |
| LODs > Quality          | How accurately this LOD's lights are shaded: Accurate or Fast.                  | Accurate        | -        | As above                                                    |

> [!IMPORTANT]
> **Edits apply when the pass is recreated.** The render feature builds its proxy mesh when its pass is created,
> and doesn't notice edits to an asset it already uses. After editing one, clear the feature's Spot Light
> Descriptor field and assign the asset again, or change any other setting that recreates the pass.

## Quality

| Quality  | What it does                                                                                                             | Cost (pixel shader)       |
|----------|--------------------------------------------------------------------------------------------------------------------------|---------------------------|
| Accurate | Splits the view ray at the inner cone and integrates each part with three samples. Within a few percent of the exact glow. | The reference             |
| Fast     | One sample per view ray, with the angular falloff averaged in closed form.                                               | About half of Accurate    |

Fast looks the same as Accurate in shape and color, with these differences:

- **From outside a light's cone** it is a few percent off: 3-5% on average, up to about 11% on single pixels.
- **From inside the cone** (the camera in the beam) the glow is evenly dimmer: about 23%, up to 40% for long beams.
- **Where the glow is cut** by the scene depth or a clip box face, it is dimmer next to the cut, by up to about half,
  fading smoothly with distance from it. Lights with clip boxes average 2-13% off in the tests, and up to 43% where
  most of the beam lies between two boxes.
- **Very wide cones** (Wide Cone Precision, beyond about 160°) come out brighter: 6-25% on average.
- **Henyey-Greenstein** scattering seen toward the lamp: 16-26% dimmer on average (the phase peaks inside the ray,
  between samples).

Fast supports everything Accurate does: clip boxes, every light model (Scattering settings), Wide Cone Precision, the
near-plane fade, every depth source and GPU buffer type.

> [!NOTE]
> **Lights near the camera use LOD 0's quality.** Lights the camera is inside or close to are drawn by a separate pass
> that always uses LOD 0, so they take LOD 0's quality whatever their screen size.

> [!TIP]
> **Mixing qualities costs no extra draws.** Every LOD is already drawn separately; each draws with its quality's
> material. Variant stripping keeps the Fast shader variants only when a descriptor in the build uses Fast.

## Scripting

| Member     | Description                                                             |
|------------|-------------------------------------------------------------------------|
| `LodCount` | Number of LODs.                                                         |
| `Lods`     | The LODs (`SpotLightProxyDescriptor`: `ScreenSize`, `BandResolutions`, `Quality`). |

Assigning a descriptor from code:

```C#
using Saesentsessis.Fuluma.Rendering.Proxy;
using Saesentsessis.Fuluma.Rendering.URP;

public static void UseProxies(FulumaRenderFeature fuluma, SpotLightProxyArrayDescriptor proxies)
{
    fuluma.SpotLightDescriptor = proxies; // Recreates the pass; null returns to the built-in set.
}
```
