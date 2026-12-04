# Light Profile

Asset (`ScriptableObject`): `LightProfile`, created from **Assets > Create > Saesentsessis > Fuluma > Light Profile**

How a light's haze scatters and fades. A profile is shared by every light type: point and spot lights bake it into the
same lookup table. A [Spot Light Profile](SpotLightProfile.md) adds the shape of a spot light's penumbra.

![A Light Profile with a Curve source (a radial profile with two dips), anisotropy 0.45 and a yellow-to-magenta two-color gradient, and its preview: the lookup table slice tinted by the gradient](https://raw.githubusercontent.com/Saesentsessis/Fuluma/main/resources/images/LightProfileInspector.png)

> [!NOTE]
> A profiled light draws through the lookup table, point or spot. Without a profile, point lights draw the
> Scattering settings through the table too (or in closed form with the feature's **Point Light Lookup Table**
> fidelity feature off), and spot lights keep their own integration of the Scattering settings.

## Using profiles

1. Create a profile, then set it as the **Profile** of a Fake Point Light, Fake Spot Light or Fake Light (Linked). The
   field's **…** button lists the project's profiles with their tables (Spot Light Profiles only for spot lights), the
   **E** button opens the chosen profile, and the line under the field says what the light draws with.
2. From code: `LightStore.SetProfile(light, profile)` on any light of the store, `TryGetProfile` to read it back, or
   the components' `Profile` property. The light keeps its profile until it is set again or the light is removed;
   changing its data (`SetPointLight`, `SetSpotLight`) keeps it.
3. **None** (null, the default) uses the render feature's own **Scattering** settings; so does a destroyed profile.

```C#
LightHandle glow = store.AddPointLight(new Vector3(2f, 2.5f, 0f), PointLightData.Default);
store.SetProfile(glow, warmHaze);

pointLight.Profile = warmHaze; // a FakePointLight: pushed to its store at once
```

- **The store holds the profiles.** A light's profile is part of the light, so every render feature drawing its store
  draws it the same. A store holds up to `LightStore.MaxProfiles` (65535) different profiles at once; past that,
  `SetProfile` returns false. A profile no light of the store uses any more leaves it at the next frame's upload.
- **The feature decides whether it draws them.** With its **Spot Light Profiles** / **Point Light Profiles** fidelity
  features off, a render feature draws that type's profiled lights like unprofiled ones; with **Spot Light Profile
  Colors** / **Point Light Profile Colors** off, two-color profiles draw monochrome. All four are on by default; the
  light's inspector warns when a feature drawing its store has them off.

A profile takes one slice of the lookup table, rows × rows × 8 bytes (128 KB at the default 128 rows), only while some
light uses it: profiles no light uses cost nothing. Slices are shared: lights of several stores, drawn by features with
the same Distance Falloff, Lamp Glare and lookup table settings, use one slice per profile. When the last light using
a profile is gone, its slice stays for the feature's **Lookup Table Release Delay** (15 s by default), so a light that
comes back reuses it, then it is freed (`FulumaRenderFeature.ReleaseUnusedLookupSlices()` frees unused slices at once).
How the table grows and shrinks is the feature's **Lookup Table Strategy**. Editing a profile rebakes its slice on the
next frame (the Blend curve or the raw gradient table: only a colored profile's slice); its colors and color mode
rebake nothing, the lights take them on the next frame.

## Sources

| Source | Baked from |
|---|---|
| **Model** | Henyey-Greenstein's **Anisotropy** (0: every direction alike), with the feature's distance falloff and lamp glare. |
| **Curve** | **Anisotropy**, with the **Radial Profile** curve in place of the distance falloff's window. |
| **Raw Table** | **Raw Table**, a texture you provide (format below), used as it is. |

- **Preview.** With a Model or Curve source, the Inspector shows the profile's table slice at the bottom, baked on the
  CPU at 96 rows and kept until the profile changes: rows are a ray's distance from the lamp (bottom to top), columns the
  angle along it, brightness on a square-root scale; a two-color profile is tinted with its core and edge colors. It
  uses Range Scaled falloff and no lamp glare, since those come from the render feature drawing the light.
- **Radial Profile** is the haze's brightness over the distance from the lamp: 0 is the lamp, 1 the light's range.
  Values past 1 count as 0. It replaces the whole radial weighting (the range-scaled window is `(1 - x²)²`); the light's
  intensity and range still scale it.
- **A soft edge**, like a spot light's inner and outer cone: keys at (0, 1) and (inner radius / range, 1) with flat
  tangents, then down to (1, 0) in whatever shape the transition should have. Inside the inner radius the haze keeps its
  full brightness (the inverse-square falloff toward the lamp stays); past it, it fades to nothing at the range.
- A curve or texture edited in place (not through the property setters) needs `MarkChanged()` to rebake.

> [!WARNING]
> Nothing checks a raw table: a table that isn't cumulative, or has the wrong scale, draws whatever it encodes,
> including negative or exploding glow.

## Spot Light Profile

A `SpotLightProfile` (**Assets > Create > Saesentsessis > Fuluma > Spot Light Profile**) is a Light Profile plus an
**Angular Profile** curve, the shape of a spot light's penumbra; how profiled spot lights draw, their accuracy and
cost: [Spot Light Profile](SpotLightProfile.md).

## Color

**Color Mode** colors the glow on top of the light's own color:

| Mode | Glow color |
|---|---|
| **None** | The light's color everywhere. |
| **Two-Color Gradient** | **Core Color** mixed into **Edge Color** by the **Blend** curve over the distance from the lamp (0 at the lamp, 1 at the range; values clamped to 0..1), times the light's color. |

- The mix is exact along every view ray, not one color per ray: the glow is
  `core · ∫ weight · phase + (edge − core) · ∫ weight · phase · blend`. A colored profile's lookup table slice holds both
  integrals (an RGBA16F slice in its own table: the first in RG, the second, baked from its radial weight times the Blend
  curve, in BA), so one fetch gives both.
- Colors are HDR and picked as the Inspector shows them (sRGB), converted to linear like any color in a linear project.
- **Cost:** only lights whose profile is colored pay. Culling draws them apart from the others, with their own shader
  variant (one fetch of a twice as wide texel per chord end, and one flat value more per vertex); every other light draws
  exactly as it would without colored profiles. A colored profile in use takes one slice of the colored table instead of
  a lookup table slice: twice its size (8 bytes per texel), freed like it.
- **Raw Table** profiles need their **Raw Gradient Table**: the Raw Table's integral with the Blend weight inside it, in
  the same format (below). Without it the profile draws uncolored.

> [!NOTE]
> Player builds with Automatic stripping keep a light type's colored variants while the render feature has that type's
> **Profiles** and **Profile Colors** fidelity features on (the default), whatever profiles the lights use, so profiles
> set or recolored at runtime draw in players. Turning Profile Colors off strips them and draws two-color profiles
> monochrome.

## Raw table format

The table holds `Q(h, x)`: for a view ray passing at distance `h` from the lamp, the integral of the haze's radial
weight × phase over the ray's airlight angle `φ`, from where the ray enters the light's sphere up to the point at column
coordinate `x`. The glow of a ray's piece between two points is `Q(h, x₁) − Q(h, x₀)`, divided by the padded distance
`H` and multiplied by the light's color, intensity and scale.

| | |
|---|---|
| **Value** | the texture's red channel, in a float format (R32F keeps the precision it needs, see below); not sRGB |
| **Size** | any; resampled bilinearly (texel centers to texel centers) into the feature's table size |
| **Rows** (bottom to top) | uniform in `√(h / range)`: the first row is a ray through the lamp, the last one grazes the range |
| **Columns** (left to right) | uniform in `x` from −1 to 1, in the layout of the render feature's **Lookup Table Accuracy** (below) |
| **Each row** | cumulative: 0 in the first column, growing to the whole chord's integral in the last |
| **Units** | range units: the light's range is 1, so one table serves every range |

The angle `φ` is measured at the lamp: `tan φ = u = s / H`, where `s` is the distance along the ray from its point
closest to the lamp, and `H² = h² + (0.02 × range)²`. With the feature's **Lamp Glare** set to **Point**,
`H = max(h, 10⁻⁴ × range)` instead. A column's point on the ray depends on the layout:

| Lookup Table Accuracy | Column `x` |
|---|---|
| **Sqrt Chord Columns** (default) | `u = sign(x) · x² · u_edge`, with `u_edge = √(range² − h²) / H`: every row spans exactly its chord through the sphere (`u_edge`: where the ray leaves it), more columns toward its ends |
| **Accurate Chord Columns** | `u = sinh(x · A) / 4`, with `A = asinh(4 · u_edge)`: densest at the ray's closest point to the lamp |

A raw table must be authored for the layout the feature uses: with another one it draws wrong.

> [!NOTE]
> There is no command yet to save a baked table as a texture to start from; one is planned.

Fuluma stores each table with a second channel, accumulated from the chord's end instead (the row's last value minus `Q`), and
subtracts in whichever channel holds the smaller values at a ray: a small difference of two large 16-bit values would
lose its digits. A raw table needs only the red channel; the second one is derived when it is resampled, in float. That
subtraction is only as precise as the texture: in a 16-bit texture, a ray whose glow is a thousandth of its row's total
keeps about one significant digit, so use **R32F** for profiles that scatter strongly forward.

- **The Inspector warns** about textures that make the glow wrong: smaller than 8 × 16 texels, 8 bits per channel or
  block-compressed, normalized formats (they store 0 to 1 only, and the table's values reach about 3), and sRGB
  textures (their values are decoded when read). None of these stops the bake.
- **CPU baking** reads the raw texture on the CPU, so its import settings need **Read/Write** enabled, and its format
  must be one the CPU bake reads: 32 or 16-bit float, or 8 or 16-bit normalized, with one, two or four channels
  (R, RG or RGBA). Otherwise the slice uses the profile's model and a warning is logged once.
- **GPU baking** (compute or raster) resamples it on the GPU and has no such requirement.
