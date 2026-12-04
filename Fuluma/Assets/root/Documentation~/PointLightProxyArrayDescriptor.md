# Point Light Proxy Array

Asset (`ScriptableObject`): `PointLightProxyArrayDescriptor`, created from **Assets > Create > Saesentsessis > Fuluma > Point Light Proxy Array Descriptor**

The proxy mesh LODs a render feature draws point lights with, picked per light by its size on screen, and how
accurately each LOD's lights are shaded. When the feature has none, a built-in set is used.

![A Point Light Proxy Array: the LOD bar (LOD 0 to 3 from 100% screen size down to 6%), LOD 0 open with its screen size, quality and octahedron mesh, and in the Scene view the ring of screen sizes LOD 1 covers](https://raw.githubusercontent.com/Saesentsessis/Fuluma/main/resources/images/PointLightProxyArrayInspector.png)

## Overview

Each fake point light is drawn as a proxy mesh: a closed sphere that encloses the light's range. The shader computes
the glow exactly for every pixel the proxy covers, so the proxy's resolution decides only how tightly it encloses the
sphere, not how the glow looks.

- **Mesh.** Each LOD picks its shape:
  - **Octahedron**: a subdivided octahedron moved onto the sphere, the tightest sphere for its vertex count.
    **Resolution** is the vertices added inside each octahedron edge: 0 gives the bare octahedron (6 vertices), then
    18, 38, 66 and 102 vertices. **Mapping** picks how the vertices are moved onto the sphere: Cubic Warp (the most
    even edge lengths) or Equal Area (every triangle covers the same area).
  - **Banded**: rings of vertices on each half, from the equator toward the pole (at least 3 each), to fill the
    octahedron's vertex-count gaps.
- **Inflation.** Every LOD's mesh is scaled just enough that its flat faces enclose the round sphere (the octahedron
  with resolution 2 by 1.085, with resolution 3 by 1.048). A coarse proxy has fewer vertices but covers more pixels
  that miss the sphere.
- **Screen sizes.** A light uses the first LOD whose screen size it reaches (its diameter over the screen height); the
  last LOD takes every smaller light. Screen sizes must not increase from one LOD to the next.
- **Quality.** Each LOD picks **Accurate** or **Fast**. Only point lights drawn in closed form with Henyey-Greenstein
  scattering read it (no profile, and the render feature's **Point Light Lookup Table** fidelity feature off): Accurate
  samples the phase in a variable that keeps it within about 1% at any anisotropy, Fast samples it in the angle, about a
  fifth cheaper on Mali phones and about 10% off from an anisotropy of 0.8. Lights drawn through the lookup table,
  and isotropic scattering, ignore it ([Lookup Tables](LookupTables.md#point-lights-in-closed-form)).

Assign the asset to the render feature's **Point Light Descriptor**. Without one, the feature uses a built-in set of
three LODs:

| LOD | Mesh       | Resolution | Screen size | Quality  |
|-----|------------|------------|-------------|----------|
| 0   | Octahedron | 3          | ≥ 0.25      | Accurate |
| 1   | Octahedron | 2          | ≥ 0.08      | Accurate |
| 2   | Octahedron | 1          | the rest    | Accurate |

A new asset starts with four octahedron LODs (resolutions 3, 2, 1 and 0 at screen sizes 0.3, 0.15, 0.06 and 0). The
inspector has the same LOD bar as the spot light asset and shows only the chosen mesh's fields. Selecting a LOD in the bar
draws its range of screen sizes in the Scene view: a ring between the circles a light fills on screen at
that LOD's largest and smallest size.

> [!NOTE]
> **Point Light LODs off.** With the Point Light LODs fidelity feature off, every light uses LOD0 only. Render
> features saved before point lights existed keep their fidelity flags as they were: tick Point Light LODs on them.

## Properties

| Property                | Description                                                                     | Default         | Range           | Runtime change                                              |
|-------------------------|---------------------------------------------------------------------------------|-----------------|-----------------|-------------------------------------------------------------|
| LODs                    | Proxy LODs, finest first, with non-increasing screen sizes. At most 8 are used. | None (built-in) | 1 to 8          | Applies when a feature's pass is next recreated (see below) |
| LODs > Screen Size      | Smallest screen size drawn with this LOD; smaller lights use the next one.      | Per LOD         | ≥ 0             | As above                                                    |
| LODs > Quality          | Accurate or Fast; read only by the closed form (see Quality above).             | Accurate        | -               | As above                                                    |
| LODs > Mesh             | Octahedron or Banded.                                                           | Octahedron      | -               | As above                                                    |
| LODs > Resolution       | Octahedron: vertices added inside each edge.                                    | Per LOD         | 0 to 32         | As above                                                    |
| LODs > Mapping          | Octahedron: Cubic Warp or Equal Area.                                           | Cubic Warp      | -               | As above                                                    |
| LODs > Band Resolutions | Banded: vertices per ring of one half, from the equator toward the pole.        | Per LOD         | ≥ 3 each        | As above                                                    |

> [!IMPORTANT]
> **Edits apply when the pass is recreated.** The render feature builds its proxy mesh when its pass is created,
> and doesn't notice edits to an asset it already uses. After editing one, clear the feature's Point Light
> Descriptor field and assign the asset again, or change any other setting that recreates the pass.

An invalid asset (no LODs, a missing entry, a ring below 3 vertices, a resolution above 32) is reported as an error
and the feature falls back to the built-in LODs.
