# Light Profile

Asset (`ScriptableObject`): `LightProfile`, created from **Assets > Create > Saesentsessis > Fuluma > Light Profile**

How a light's haze scatters and fades. A profile is shared by every light type: point lights bake it into their lookup
table today; spot lights will bake the same description later.

> [!NOTE]
> Point lights draw through their lookup table, so every point light uses its profile. Spot lights don't use profiles
> yet.

## Using profiles

1. Create profiles and add them to the render feature's **Point Light Profiles** list.
2. Give each point light the profile's position in that list: `PointLightData.Profile` 1 uses the first entry, 2 the
   second, and so on. **0** (the default) uses the feature's own **Scattering** settings.
3. An index past the list, or an empty list entry, uses the feature's settings.

A profile takes one slice of the lookup table, rows × rows × 8 bytes (128 KB at the default 128 rows), only while some
light uses it: profiles in the list that no light picks cost nothing. When the last light using a profile is gone, its
slice stays for the feature's **Light Profile Release Delay** (15 s by default), so a light that comes back reuses it,
then it is freed (`FulumaRenderFeature.ReleaseUnusedLightProfiles()` frees unused slices at once). How the table grows
and shrinks is the feature's **Lookup Table Strategy**. Editing a profile rebakes its slice on the next frame; reordering
the list moves no slice.

## Sources

| Source | Baked from |
|---|---|
| **Model** | Henyey-Greenstein's **Anisotropy** (0: every direction alike), with the feature's distance falloff and lamp glare. |
| **Curve** | **Anisotropy**, with the **Radial Profile** curve in place of the distance falloff's window. |
| **Raw Table** | **Raw Table**, a texture you provide (format below), used as it is. |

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

## Raw table format

The table holds `Q(h, φ)`: for a view ray passing at distance `h` from the lamp, the integral of the haze's radial
weight × phase over the ray's airlight angle `φ`, from −90° up to `φ`. The glow of a ray's piece between two angles is
`Q(h, φ₁) − Q(h, φ₀)`, divided by the padded distance `H` and multiplied by the light's color, intensity and scale.

| | |
|---|---|
| **Value** | the texture's red channel, in a float format (R32F keeps the precision it needs, see below); not sRGB |
| **Size** | any; resampled bilinearly (texel centers to texel centers) into the feature's table size |
| **Rows** (bottom to top) | uniform in `√(h / range)`: the first row is a ray through the lamp, the last one grazes the range |
| **Columns** (left to right) | uniform in `tan(φ / 2)` from −1 to 1, that is `φ` from −90° to +90° |
| **Each row** | cumulative: 0 in the first column, growing to the whole chord's integral in the last |
| **Units** | range units: the light's range is 1, so one table serves every range |

The angle `φ` is measured at the lamp: `tan φ = s / H`, where `s` is the distance along the ray from its point closest
to the lamp, and `H² = h² + (0.02 × range)²`. With the feature's **Lamp Glare** set to **Point**, `H = max(h, 10⁻⁴ × range)`
instead.

> [!NOTE]
> There is no command yet to save a baked table as a texture to start from; one is planned.

Fuluma stores each table with a second channel, accumulated from +90° instead (the row's last value minus `Q`), and
subtracts in whichever channel holds the smaller values at a ray: a small difference of two large 16-bit values would
lose its digits. A raw table needs only the red channel; the second one is derived when it is resampled, in float. That
subtraction is only as precise as the texture: in a 16-bit texture, a ray whose glow is a thousandth of its row's total
keeps about one significant digit, so use **R32F** for profiles that scatter strongly forward.

- **The Inspector warns** about textures that make the glow wrong: smaller than 8 × 16 texels, 8 bits per channel or
  block-compressed, normalized formats (they store 0 to 1 only, and the table's values reach about 3), and sRGB
  textures (their values are decoded when read). None of these stops the bake.
- **CPU baking** reads the raw texture on the CPU, so its import settings need **Read/Write** enabled; otherwise the
  slice uses the profile's model and a warning is logged.
- **GPU baking** (compute or raster) resamples it on the GPU and has no such requirement.
