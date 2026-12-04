# Lookup Tables

Render feature settings under **Lookup Table** (`FulumaRenderFeature`), shared by every Fuluma render feature

Fuluma bakes the integral of a light's glow along a view ray into a lookup table: for every distance at which a ray
passes the lamp, how much light it gathers up to every point along its chord through the light. A ray's glow is then
the difference of two texture reads, whatever the phase or the radial profile. This page covers what reads the table,
how point lights draw without it, what it holds, what it costs and how it is baked. The settings themselves are listed on
[Fuluma Render Feature](FulumaRenderFeature.md#properties); how the table works inside is in the
[Technical Deep Dive](TechnicalDeepDive.md).

## What reads it

| Lights | What comes from the table |
|---|---|
| Point lights without a profile | With **Point Light Lookup Table** on (the default), everything, with any phase, falloff or glare. Off: nothing; they draw in closed form ([below](#point-lights-in-closed-form)). |
| Point lights with a profile | Everything, whatever Point Light Lookup Table says. |
| Spot lights without a profile | With **Spot Light Lookup Table** on (the default), the part of each view ray inside the inner cone, on Accurate LODs; the penumbra keeps its samples, Fast LODs their one sample. Off: nothing. |
| Spot lights with a profile | The inner cone and the penumbra, on every LOD ([Spot Light Profile](SpotLightProfile.md)). |
| Lights with a Two-Color Gradient profile | Both of the gradient's integrals, from the colored table (below), in one read. |

**Spot Light Lookup Table** and **Point Light Lookup Table** are fidelity features of the render feature (on by
default). Profiled lights read the table while the light type's **Spot Light Profiles** / **Point Light Profiles**
fidelity feature is on; off, they draw like lights without a profile. Two-color gradients need **Spot Light Profile
Colors** / **Point Light Profile Colors** too; off, those profiles draw monochrome, from a plain slice.

Point lights stay within about 1% of an exact integral at any anisotropy. Spot lights' inner cones from the table are
exact toward the lamp where their samples weren't (worst pixel at anisotropy 0.9: 0.2% instead of 3.9%), and cheaper:
−4.3% (isotropic) to −7.9% (anisotropy 0.8) GPU time on a Mali-G52, −2.6% to −5.8% on a Mali-G77.

## Point lights in closed form

With **Point Light Lookup Table** off, point lights without a profile integrate the Scattering settings in closed form
instead of reading the table, and take no slice (with no profiled point lights either, point lights need no table at
all).

- **Isotropic** scattering: exact (within 10⁻⁶ in 32-bit floats, also with Unity falloff and Point lamp glare), at
  about the table's cost: within a few percent either way on Mali phones.
- **Henyey-Greenstein**: three samples of the phase per ray on top of the closed form, by the LOD's **Quality** in
  the [Point Light Proxy Array](PointLightProxyArrayDescriptor.md):
  - **Accurate**: the phase's minimum times the closed form, plus three samples of the rest in a variable that
    flattens the forward peak: 0.3% off on average at an anisotropy of 0.1, 0.6% at 0.3, 1.1% at 0.8, 1.2% at 0.95
    (worst rays 3-4%). About 2.2 times the table's GPU time with 1024 point lights at 0.8 on a Mali-G52 and G77.
  - **Fast**: three Gauss-Legendre samples of the phase's deviation in the airlight angle: about 1% off on average at
    0.3 and 10% from 0.8, where the forward peak is too narrow for them (worst rays up to about 40%). 1.75-1.85 times
    the table's GPU time.
- Shader keywords `_FULUMA_POINT_CLOSED_FORM`, `_FULUMA_PHASE_HG` and `_FULUMA_ONE_SAMPLE` on the point light shader
  (stripping groups Point Light Lookup Table, Scattering Phase and Point Light Quality). Automatic stripping keeps them
  only for features with Point Light Lookup Table off, with the feature's phase and the qualities its point LODs use.

The closed form suits isotropic projects that want no table memory or bakes for point lights; with forward scattering
the table is both faster and more accurate.

## Slices

The table is a texture array with one **slice** per scattering model some light uses:

- the feature's **Scattering** settings (anisotropy, distance falloff, lamp glare): one slice, used by lights without
  a profile (point lights only with Point Light Lookup Table on, spot lights only with Spot Light Lookup Table on);
- each [Light Profile](LightProfile.md) some light uses: one slice. Profiles no light uses take none.

A profile with a Two-Color Gradient takes a slice of a second table, the **colored table**, instead: each of its texels
holds both integrals of the gradient (four 16-bit channels, so a colored slice takes twice the memory), read in one
fetch.

- **Shared by every feature.** Tables are shared across render features and renderers, like light stores: two features
  with the same **Lookup Table Rows** and **Lookup Table Accuracy** use one table, and with the same Scattering settings
  (or the same profile) one slice. Where features sharing a table disagree, the best baking type and Fewer Rebuilds
  win.
- **Release Delay.** When the last light using a slice is gone, the slice stays for **Lookup Table Release Delay**
  (15 s), so a light that comes back reuses it without a rebake; then it is freed.
  `FulumaRenderFeature.ReleaseUnusedLookupSlices()` frees every unused slice at the next frame, for every feature, and
  shrinks the tables as far as their strategies allow (after a level load, for example).
- **Strategy.** *Fewer Rebuilds* (default) doubles the slice count when the table is full (1, 2, 4, 8...), keeps freed
  slices for the next ones and shrinks only at a quarter use: up to twice the memory in use, rarely a rebuild.
  *Least Memory* holds exactly the slices in use and recreates the texture on every change. When the slice count
  changes, the slices kept are copied over on the GPU (where the device copies textures) instead of rebaked.
- **No lights, no table.** A table gets its texture from the first camera that reads it; a feature no camera draws
  never creates one. A table no camera read for its slices' release delay drops its texture (its slices stay, and
  rebake on the next read).

## Memory

A slice is **Lookup Table Rows** × twice as many columns × 4 bytes (two 16-bit float channels; 8 bytes, four channels,
in the colored table):

| Lookup Table Rows | Per slice | Per colored slice | Notes |
|:---:|:---:|:---:|---|
| 64 | 32 KB | 64 KB | |
| 128 (default) | 128 KB | 256 KB | within about 1% for point lights |
| 256 | 512 KB | 1 MB | |
| 512 | 2 MB | 4 MB | the maximum |

With Fewer Rebuilds a table holds up to twice the slices in use. Lights reach their profile's slice through a remap
texture per light pass (2 bytes per profile slot of the store, read once per vertex); profiled spot lights add two
small per-profile textures (the angular profile and its fit). Fewer rows than the default soften the glow's fine
detail near the lamp; more rows cost memory and bake time.

## Baking

| Lookup Table Baking | How | Needs |
|---|---|---|
| **Prefer GPU Compute** (default) | A compute shader. | Compute shaders, the kernel supported on the API, random writes to RG16F (RGBA16F for the colored table). |
| **GPU Raster** | Full-screen triangles into the table: segments, then a running sum. | The table format (RG16F, RGBA16F) and the segments' format (R32F, RG32F) renderable. |
| **CPU** | Burst jobs on worker threads, uploaded when done. | Nothing. |

A type the device can't do falls back to the next one in the table. Seen on devices: Direct3D 12 and Vulkan bake the
table by compute; OpenGL ES 3.2 (Mali-G52) bakes both tables by raster, its compute kernels being reported unsupported.
WebGL 2 has no compute shaders, so it bakes by raster where float targets are renderable, else on the CPU, like an
OpenGL ES 3.0 device without float render targets.

- **When.** Bakes are deferred to the first camera that reads a table, and redo only the slices whose inputs changed:
  a profile's source, anisotropy, radial profile or raw table, the Scattering settings, or the table's rows or
  accuracy. A profile's colors rebake nothing; its Blend curve rebakes only its colored slice.
- **No gap.** While a changed slice bakes, its lights keep drawing what they drew, until the next frame has the new
  slice. A light whose profile has no slice at all yet (a setting changed between two cameras of one frame) is skipped
  for that frame.
- **GPU bakes** are recorded by the first camera that reads the table after a change; a table whose texture loses its
  content is rebaked.
- **CPU bakes** keep no CPU copy of the table where the device copies textures on the GPU.
- **Raw Table** profiles are resampled into the table's size, on the GPU or, with CPU baking, from the texture's pixel
  data (Read/Write enabled; format rules on [Light Profile](LightProfile.md#raw-table-format)).

## Accuracy

**Lookup Table Accuracy** chooses how the table's columns are laid out along each row's chord through the light. Both
layouts span exactly the chord, so a camera inside a light, or a surface inside one, shows no rings.

| Lookup Table Accuracy | Columns | Cost |
|---|---|---|
| **Sqrt Chord Columns** (default) | denser toward the chord's ends | the cheapest; rays passing very close to a point lamp (Lamp Glare Point) up to about 0.7% of the brightest ray off |
| **Accurate Chord Columns** | densest at the ray's closest point to the lamp | about a fifth more point light shading; those rays about 0.1% off |

Spot lights always read sqrt columns. Raw tables must be authored for the layout the feature uses.

## Profiling

- Marker `Fuluma.PointLights.LookupBake` (CPU bakes and GPU bake recording) and `Fuluma.Lookup.Settle` (the once per
  frame update of the tables' slices; 0.04-0.08 ms per frame on the Mali phones).
- GPU samplers "Fuluma Bake PointLight Chord Table" and "Fuluma Bake PointLight Chord Segments" (raster bakes).

## Scripting

| Member | Notes |
|---|---|
| `LookupTableRows`, `LookupTableBaking`, `LookupTableAccuracy`, `LookupTableReleaseDelay`, `LookupTableStrategy` | The settings above; they apply from the next frame. |
| `UseSpotLightLookupTable`, `UsePointLightLookupTable` | The fidelity features: spot lights' inner cone from the table; point lights without a profile through the table (off: closed form). |
| `UseSpotLightProfiles`, `UseSpotLightProfileColors`, `UsePointLightProfiles`, `UsePointLightProfileColors` | The fidelity features drawing profiles and their two-color gradients, per light type. |
| `LightStore.SetProfile(light, profile)`, `LightStore.TryGetProfile(light, out profile)` | A light's profile; editing a profile asset rebakes only what changed. |
| `ReleaseUnusedLookupSlices()` | Frees every unused slice at the next frame, for every feature. |

> [!NOTE]
> Player builds include the bake shaders through the feature's **Lookup Table Compute Shader** and **Lookup Table
> Raster Shader**, which the Editor fills in when empty. A build without them bakes on the CPU.
