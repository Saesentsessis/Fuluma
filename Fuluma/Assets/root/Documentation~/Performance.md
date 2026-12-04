# Performance

Measured costs of Fuluma on mobile and desktop hardware, with the methodology behind every number. Values on other
hardware and in other scenes will differ: test on your target platforms.

## Methodology

**Mobile** (measured 2026-11-23, Fuluma 0.1.0, Unity 6000.7.0b4, URP 17.7):

- **Devices:** Xiaomi Redmi 15C (Mali-G52 MC2, 1600×720) and Xiaomi 11T (Mali-G77 MC9, 2400×1080), both on Vulkan at
  native resolution, MSAA off unless a table says otherwise.
- **Scene:** the development project's stress scene: 1024 static spot lights with random colors, ranges of 4 to 6
  units and outer angles of 60 to 90 degrees, spread through a 100 × 20 × 100 box with 300 random occluder boxes (2 to
  10 units); a fixed camera pose from which 433 lights are visible. Lights don't move during a run.
- **Settings:** the render feature's defaults, pinned from the command line (Isotropic, Range Scaled, no glare, event
  After Rendering Skybox, Depth Aware upsample, All lights in the buffer, Auto timing, Scene Depth, Near Plane Fade
  and LODs on, Wide Cone Precision off); each run changes one thing.
- **Build:** a development IL2CPP ARM64 player that keeps every Fuluma shader variant, so settings can switch at run
  time.
- **Measure:** each configuration runs 22 seconds; the result is the mean of the last 3 one-second averages of the
  Mali counter *GPU active cycles per frame* (read through Unity's `com.unity.profiling.systemmetrics.mali`). Cycles
  rather than milliseconds, because the GPU clock moves (DVFS) and vsync rounds frame times. Two rounds, interleaved
  (all configurations, then all again): the two rounds agreed within 2%, most within 1%; the thermal status stayed
  at 0 throughout.
- **Percentages** compare a configuration with the baseline at the same light buffer scale.

**Desktop** (measured 2026-11-23): RTX 3060 on Direct3D 12, a development Windows player of the same stress scene with
16,384 lights at native 4K (3840×2160, fullscreen), 6321 of them visible.

- **Feature costs:** the same configurations and pinned defaults as on the phones, with 300 occluders; GPU frame time
  from Unity's `FrameTimingManager` at normal clocks, mean of the last 3 one-second averages of a 24-second run. Each
  run holds steady within 0.5%, but the card's boost clock settles differently per launch (whole runs land up to
  about 5% apart), so four interleaved rounds were averaged: differences under about 3% are within that noise.
- **Light passes:** Nsight Graphics GPU Trace with clocks locked to base (about 35% slower than in normal play), no
  occluders, 600 warm-up frames, then 3 traced frames. The 2026-11-23 traces match the 2026-11-18 ones within 1%.

**CPU:** main-thread and worker times from Fuluma's profiler markers, averaged per frame, in the same phone runs;
culling at scale from an Editor benchmark on an Intel i5-11400F.

**Point lights, lookup tables and light profiles** (measured 2026-12-02 to 2026-12-04, Unity 6000.7.0b4): the same
phones, counter and run length as above, with development Vulkan (and OpenGL ES) players built for each comparison.
Rounds were interleaved (each table gives their number), the thermal status stayed at 0, and one phone ran at a time.
The point light scene is the stress scene's box and occluders with 1024 static point lights instead of the spot lights
(ranges of 4 to 6 units, random hues; 464 visible from the same pose). The Adreno 618 phone (Xiaomi Poco X3,
2400×1080) has no Mali counters: its numbers are GPU frame times from `FrameTimingManager`.

## Mobile GPU (Mali-G52, Mali-G77)

### Light buffer scale

| Scale               |   Mali-G52    |   Mali-G77   |
|---------------------|:-------------:|:------------:|
| 1 (full resolution) | 39.0 M cycles | 9.0 M cycles |
| 0.5 (default)       | 17.0 M (−56%) | 4.7 M (−48%) |
| 0.25                | 10.9 M (−72%) | 3.5 M (−61%) |
| 0.1                 | 9.6 M (−75%)  | 3.6 M (−60%) |

A 0.5 buffer about halves the GPU cost. Below 0.25 the buffer's fixed cost (depth downsample, composite, extra
render passes) dominates, and smaller scales save little more.

### Light buffer options (scale 0.5)

| Option                                                                | Mali-G52 | Mali-G77 |
|-----------------------------------------------------------------------|:--------:|:--------:|
| Upsample Bilinear instead of Depth Aware                              |   −5%    |   −3%    |
| Lights Large Only instead of All (threshold 0.15)                     |   +25%   |   +16%   |
| Timing Before Opaques instead of Auto (no depth prepass in the scene) |  −0.5%   |  +1.3%   |

On these tile-based GPUs, *All* is the cheaper choice. Before Opaques saves nothing here because the scene has no
depth prepass to reuse: it forces one.

### MSAA

With MSAA 4x the light buffer can't read the camera's multisampled depth attachment; URP copies the depth to a
texture and the buffer reads that copy.

| Scale | Mali-G52, MSAA off → 4x | Mali-G77, MSAA off → 4x |
|-------|:-----------------------:|:-----------------------:|
| 1     |      39.0 → 46.2 M      |       9.0 → 9.7 M       |
| 0.5   |      17.0 → 32.1 M      |      4.7 → 14.0 M       |
| 0.25  |      10.9 → 26.2 M      |      3.5 → 12.7 M       |
| 0.1   |      9.6 → 24.6 M       |      3.6 → 13.1 M       |

With MSAA, a downsampled buffer loses most of its advantage, and on the Mali-G77 it costs more than full resolution.
Before Opaques timing (the buffer then reads URP's depth prepass) recovered 36% (Mali-G52) and 64% (Mali-G77) at
scale 0.5.

### Clip boxes

The scene is divided into 12-unit rooms, and every light gets its room's boxes; costs are compared with the same
lights without boxes.

| Boxes per light                   | Mali-G52, full / 0.5 | Mali-G77, full / 0.5 |
|-----------------------------------|:--------------------:|:--------------------:|
| One Keep box                      |      +6% / +2%       |       0% / −1%       |
| Keep + Subtract                   |      +9% / +7%       |      +3% / +1%       |
| Two Keep boxes                    |     +22% / +16%      |      +14% / +6%      |
| Two Subtract boxes                |     +36% / +24%      |     +24% / +11%      |
| Three boxes (Keep + two Subtract) |     +70% / +44%      |     +47% / +22%      |

Lights without boxes keep the cheapest shader; one Keep box per room is nearly free, and each further box adds an
integrated piece on the pixels that have it.

### Fidelity features

| Change from the defaults             | Mali-G52, full / 0.5 | Mali-G77, full / 0.5 |
|--------------------------------------|:--------------------:|:--------------------:|
| Scene Depth off                      |     +97% / +58%      |     +74% / +33%      |
| Scene Depth off, at scale 0.25 / 0.1 |     +19% / −20%      |      +6% / −21%      |
| Near Plane Fade off                  |       0% / 0%        |       0% / 0%        |
| Wide Cone Precision on               |      +4% / +3%       |      +1% / +1%       |
| Spot Light LODs off                  |      +2% / +2%       |      +1% / +1%       |

Scene Depth pays for itself through occlusion unless the buffer is very small. Near Plane Fade only costs on lights
the camera is near or inside of, which this view has few of.

### Scattering and pass event

| Change from the defaults                                        | Mali-G52, full / 0.5 | Mali-G77, full / 0.5 |
|-----------------------------------------------------------------|:--------------------:|:--------------------:|
| Henyey-Greenstein phase (anisotropy 0.7)                        |     +14% / +11%      |      +7% / +4%       |
| Unity distance falloff                                          |      +3% / +3%       |       0% / 0%        |
| Point lamp glare                                                |       0% / 0%        |       0% / 0%        |
| Event After Rendering Opaques instead of After Rendering Skybox |       0% / 0%        |       0% / 0%        |

Henyey-Greenstein is the only scattering option with a noticeable cost; drawing after the skybox costs nothing.

## OpenGL ES (constant buffers)

Measured 2026-11-28 with Fuluma 0.3.0 in development, Unity 6000.7.0b4: the same scene, settings and method as the
mobile runs above, with an OpenGL ES player and a Vulkan player of the same build. On OpenGL ES, **GPU Buffer Type**
Auto picks constant buffers (64 KB windows on both phones); on Vulkan, structured buffers. GPU active cycles per frame:

| Scenario                        | Mali-G52, OpenGL ES | Mali-G52, Vulkan | Mali-G77, OpenGL ES | Mali-G77, Vulkan |
|---------------------------------|:-------------------:|:----------------:|:-------------------:|:----------------:|
| Full resolution                 |       40.0 M        |      41.3 M      |        9.5 M        |      8.95 M      |
| Clip boxes (rooms and cut-outs) |       41.1 M        |      40.6 M      |        9.6 M        |      9.05 M      |
| Light buffer scale 0.25         |       12.1 M        |      11.1 M      |       3.55 M        |      3.50 M      |

The two APIs are within −3% to +9% of each other; this compares whole APIs and drivers, not only the buffer type.
No errors, and the pictures match the Vulkan ones.

**CPU** (measured 2026-11-30): with constant buffers, each camera gathers its visible lights' data into the buffers
and uploads it on the main thread: 0.13–0.20 ms on the Mali-G52 phone and 0.08–0.12 ms on the Mali-G77 phone with 433
visible lights (with or without clip boxes), 0.24–0.28 ms and 0.17–0.19 ms with 1759.

## Point lights and lookup tables

Measured 2026-12-02 to 2026-12-04 on the Mali-G52 and Mali-G77 phones (see Methodology): Vulkan, full resolution, MSAA
off, 300 occluders, a 128-row lookup table with Sqrt Chord Columns, compute bake. Profiled lights always draw through
the lookup table, and point lights without a profile too while **Point Light Lookup Table** is on (the default; off,
they draw in closed form, compared in [Lookup Tables](LookupTables.md#point-lights-in-closed-form)); spot lights
without a profile use it for their inner cone while **Spot Light Lookup Table** is on (the default).

### Point lights

1024 static point lights (464 visible), Henyey-Greenstein phase (anisotropy 0.8), Point Light LODs on; every light
uses a light profile with the same anisotropy. Three rounds:

| Profile            |   Mali-G52    |   Mali-G77    |
|--------------------|:-------------:|:-------------:|
| Monochrome         | 51.7 M cycles | 16.4 M cycles |
| Two-color gradient | 58.4 M (+13%) | 18.9 M (+15%) |

A monochrome profile draws with the same shader as a light without one, and the phase is baked into the table
(isotropic and anisotropy 0.8 measured the same). A two-color gradient reads a 64-bit texel per table lookup instead of
a 32-bit one; only lights with such a profile pay for it, since they draw with their own shader variant.

### Spot light profiles

1024 static spot lights (the stress scene, 433 visible), every LOD Accurate, Spot Light Lookup Table on; every light
profiled with a plain Light Profile (the default penumbra), compared with the same lights without a profile. Three
rounds:

| Spot lights        | Mali-G52, isotropic / anisotropy 0.8 | Mali-G77, isotropic / anisotropy 0.8 |
|--------------------|:------------------------------------:|:------------------------------------:|
| No profile         |          36.5 M / 40.0 M             |           10.2 M / 10.9 M            |
| Monochrome profile |    41.9 M (+15%) / 41.8 M (+5%)      |    12.7 M (+25%) / 12.7 M (+17%)     |

A two-color gradient on the same profiled lights (isotropic, a separate run of three rounds):

| Spot lights, isotropic |   Mali-G52   |   Mali-G77   |
|------------------------|:------------:|:------------:|
| Monochrome profile     |    41.1 M    |    12.6 M    |
| Two-color gradient     | 43.7 M (+6%) | 13.4 M (+6%) |

A profile costs 5–25% over the same Accurate spot lights without one. Profiled lights cost the same at any anisotropy
(the phase is in the table), so the gap is smaller with Henyey-Greenstein. A two-color gradient adds about 6%.

### Spot Light Lookup Table

1024 static spot lights without profiles, every LOD Accurate; the inner cone from the quadrature (Spot Light Lookup
Table off) compared with the table (on, the default). Two rounds, 2026-12-03:

| Scattering                               |   Mali-G52, off → on   |    Mali-G77, off → on    |
|------------------------------------------|:----------------------:|:------------------------:|
| Isotropic                                | 38.0 → 36.4 M (−4.3%)  | 10.58 → 10.31 M (−2.6%)  |
| Henyey-Greenstein phase (anisotropy 0.8) | 43.2 → 39.8 M (−7.9%)  | 11.50 → 10.83 M (−5.8%)  |

The table is cheaper than the quadrature it replaces, and more accurate facing the lamp at high anisotropy (worst pixel
against a brute-force integral at anisotropy 0.9: 3.9% → 0.2%).

### OpenGL ES 3.2 (Mali-G52)

The point light and spot light profile scenes above on an OpenGL ES 3.2 player (constant buffers; both tables baked by
GPU raster there), mean of two runs, compared with the Vulkan rows above:

| 1024 lights                                  | OpenGL ES 3.2 | Vulkan |
|----------------------------------------------|:-------------:|:------:|
| Point, monochrome profile                    | 57.8 M (+12%) | 51.7 M |
| Point, two-color gradient                    | 66.2 M (+13%) | 58.4 M |
| Spot, monochrome profile (isotropic)         | 44.0 M (+7%)  | 41.1 M |
| Spot, two-color gradient (isotropic)         | 46.7 M (+7%)  | 43.7 M |

OpenGL ES costs 7–13% more than Vulkan on every row; the two-color gradient adds the same share on both APIs (point
+15% / +13%, spot +6% / +6%). The pictures match Vulkan's.

**Adreno 618** (Xiaomi Poco X3, 2400×1080, Vulkan, the same point and spot scenes, three rounds, battery at 15–17%):
`FrameTimingManager` GPU times moved 5–7% between rounds of unchanged configurations, so smaller effects can't be
resolved. Point lights took 41.3 ms with a monochrome profile and 40.8 ms with a two-color gradient; spot lights
34.8 ms and 37.3 ms.

## Desktop GPU (RTX 3060)

16,384 lights at native 4K.

### Light buffer scale

| Scale               | GPU frame (normal clocks) |
|---------------------|:-------------------------:|
| 1 (full resolution) |          21.9 ms          |
| 0.5 (default)       |       6.5 ms (−70%)       |
| 0.25                |       2.5 ms (−89%)       |
| 0.1                 |       2.2 ms (−90%)       |

At this density many lights overlap on every pixel and the full-resolution frame is shader-bound (87% of the SMs'
instruction throughput); a 0.5 buffer cuts it to under a third.

### Light passes (Nsight, base clocks, no occluders)

| Light buffer                 | GPU frame | Light passes                                                                          |
|------------------------------|:---------:|---------------------------------------------------------------------------------------|
| Full resolution              |  59.3 ms  | 59.0 ms                                                                               |
| Scale 0.5, All               |  16.7 ms  | 16.0 ms, plus 0.4 ms downsample and composite                                         |
| Scale 0.5, Large Only (0.15) |  30.0 ms  | 18.6 ms full resolution + 10.8 ms in the buffer, plus 0.4 ms downsample and composite |

### Features

| Change from the defaults                                        | Full resolution | Scale 0.5 |
|-----------------------------------------------------------------|-----------------|-----------|
| Scene Depth off                                                 | +90%            | +80%      |
| Scene Depth off, at scale 0.25 / 0.1                            | +61% / −1%      |           |
| One Keep box                                                    | +6%             | +8%       |
| Keep + Subtract                                                 | +12%            | +14%      |
| Two Keep boxes                                                  | +25%            | +22%      |
| Two Subtract boxes                                              | +37%            | +34%      |
| Three boxes (Keep + two Subtract)                               | +81%            | +74%      |
| Henyey-Greenstein phase (anisotropy 0.7)                        | +10%            | +9%       |
| Wide Cone Precision on                                          | +3%             | +3%       |
| Unity distance falloff                                          | +3%             | +3%       |
| Near Plane Fade off                                             | −1%             | 0%        |
| Spot Light LODs off                                             | 0%              | +1%       |
| Point lamp glare                                                | 0%              | 0%        |
| Event After Rendering Opaques instead of After Rendering Skybox | +1%             | +1%       |
| Upsample Bilinear instead of Depth Aware                        |                 | 0%        |
| Lights Large Only instead of All (threshold 0.15)               |                 | +15%      |
| Timing Before Opaques instead of Auto                           |                 | +1%       |

Desktop GPUs follow the phones in direction but not in size: clip boxes and Henyey-Greenstein cost about as much as
on the Mali-G52, and turning Scene Depth off never pays off here (the buffer's fixed cost is small on this GPU).

## CPU

**Per frame on the phones** (1024 lights, 433 visible, full resolution; main thread unless noted):

| Step                                               | Mali-G52 phone | Mali-G77 phone |
|----------------------------------------------------|:--------------:|:--------------:|
| Culling: schedule                                  |    0.089 ms    |    0.074 ms    |
| Culling: job (all workers)                         |    0.103 ms    |    0.052 ms    |
| Culling: wait                                      |    0.005 ms    |    0.004 ms    |
| Culling: index upload                              |    0.019 ms    |    0.020 ms    |
| GPU mirror upload (static lights, nothing changed) |    0.016 ms    |    0.012 ms    |
| Material binding                                   |    0.014 ms    |    0.010 ms    |
| Draw pass recording and draws                      |    0.258 ms    |    0.141 ms    |

Culling runs on worker threads while URP culls and records, so the main thread mostly pays for scheduling and the
draws. Turning Spot Light LODs off made no measurable difference to culling here. In the desktop runs (16,384 lights,
i5-11400F), the culling job took 0.34 ms across the workers and the draw pass 0.12 ms on the main thread.

**Per draw** (2026-11-19): each instanced draw costs about 22 µs of main-thread time on the Mali-G52 phone. With clip
boxes, every further clip class in use adds draws of about 35 µs each (17 µs on the Mali-G77).

**Culling at scale** (65,536 static lights, Editor benchmark, i5-11400F):

| Job                                                   | 11 worker threads |  One thread  |
|-------------------------------------------------------|:-----------------:|:------------:|
| With LODs                                             |  0.065–0.093 ms   | 0.40–0.53 ms |
| One LOD (Spot Light LODs off or a one-LOD descriptor) |  0.063–0.070 ms   |      -       |
| One LOD, Large Only split                             |  0.077–0.082 ms   |      -       |

The index upload stayed under 0.016 ms.

**Dynamic clip boxes** (162 boxes following Transforms): the mirror's main-thread upload took 0.12 ms on the Mali-G52
phone and 0.08 ms on the Mali-G77 phone; the copy itself runs on a worker.

**Point light culling at scale** (65,536 static point lights, the same benchmark and scenes as the spot lights above,
one run with both):

| Lights       | 11 worker threads | One thread, per light |
|--------------|:-----------------:|:---------------------:|
| Point lights |  0.061–0.084 ms   |       4.6–7.0 ns      |
| Spot lights  |  0.069–0.103 ms   |       5.6–8.2 ns      |

A point light's culling input is its bounding sphere alone. The index upload stayed under 0.019 ms.

**Culling reuse** (2026-12-04, still camera, 1024 static spot lights in clip box rooms): a pass reuses its last culling
while the camera's view and projection and the store are unchanged. The main-thread culling schedule dropped from
0.136 to 0.004 ms on the Mali-G52 phone and from 0.061 to 0.003 ms on the Mali-G77 phone; the job (0.153 / 0.051 ms
on the workers), the wait and the index upload dropped to zero. Material binding and draw recording still run for
every camera. Point lights reuse their culling the same way (not measured separately).

**Lookup tables** (2026-12-03, the phones' spot light scene, 1024 lights per type, main thread, steady state): the
registry settles every table once per frame, before any camera renders (`Fuluma.Lookup.Settle`):

| Lookup settle                                                     | Mali-G52 phone | Mali-G77 phone |
|-------------------------------------------------------------------|:--------------:|:--------------:|
| No slice requested (Spot Light Lookup Table off, no point lights) |  0.02–0.03 ms  |  0.02–0.03 ms  |
| Spot light inner cones                                            |    0.058 ms    |    0.044 ms    |
| Spot and point lights sharing the table                           | 0.065–0.081 ms |    0.047 ms    |

A slice is baked once, when a profile or the Scattering settings it depends on change, by the first camera that draws
with the table. Editor benchmark (i5-11400F, RTX 3060, Direct3D 12, median of 8 cold tables, Accurate Chord Columns):
a 128-row table with 1 / 4 / 16 slices took 2.1 / 5.6 / 21 ms with the CPU bake, 0.38–1.8 ms with the GPU raster bake
and 0.31–1.6 ms with the compute bake (any size, 1 to 16 slices); one compute run of a 4-slice table took 372 ms once.

## Memory

Per item of a store's capacity:

|            | CPU                                          | GPU                                                           |
|------------|----------------------------------------------|---------------------------------------------------------------|
| Spot light  | 88 B, plus the slot allocator's bookkeeping  | 64 B, plus 16 B per dynamic buffer (112 B with the default 3) |
| Point light | 56 B, plus the slot allocator's bookkeeping  | 64 B, plus 16 B per dynamic buffer (112 B with the default 3) |
| Clip box    | 140 B, plus the slot allocator's bookkeeping | 48 B, plus 48 B per dynamic buffer (192 B with the default 3) |

- **CPU** memory is allocated with a store's first light or box and grows as needed. Dynamic lights and boxes also
  take an entry in the store's `TransformAccessArray`.
- **GPU** buffers start at **Spot Light Buffer Size** and **Point Light Buffer Size** (each at least 64, rounded up to
  a power of two) and **Clip Box Buffer Size** (at least 16) and grow as needed; the defaults allocate 28 KB for spot
  lights, 28 KB for point lights and 3 KB for clip boxes. **Dynamic Buffer Count** sets the dynamic buffers. The render
  feature's inspector shows these sizes under each field.
- Each camera also keeps a GPU list of its visible lights (4 B per entry).

**Lookup tables** (GPU; one table per row count and column layout, shared by every render feature):

| Slice                                                       | Texels            | Size per slice                    |
|-------------------------------------------------------------|-------------------|-----------------------------------|
| Scattering settings or monochrome profile (RG16F)           | rows × (2 × rows) | 4 B per texel: 128 KB at 128 rows |
| Two-color gradient profile (RGBA16F, in a table of its own) | rows × (2 × rows) | 8 B per texel: 256 KB at 128 rows |

- **Lookup Table Rows** (default 128) sets the size: 512 rows take 16 times as much (2 MB per monochrome slice).
- A slice exists only while some light uses its profile (the Scattering settings count as one), and goes **Lookup
  Table Release Delay** (15 s) after its last light; `ReleaseUnusedLookupSlices()` frees unused slices at once. A
  two-color profile takes a slice in the colored table instead of one in the monochrome table.
- **Lookup Table Strategy** Fewer Rebuilds (the default) doubles the slice count when the table is full and shrinks it
  only once a quarter or less is used: up to about twice the slices of Least Memory, which holds exactly the slices in
  use.
- A table gets its texture when a camera first draws with it, and loses it when no camera has read it for the release
  delay. The CPU bake keeps no CPU copy where the GPU can copy between textures; elsewhere the table also stays in CPU
  memory.
- Per light pass, a remap texture maps the store's profile slots to slices (R16_SFloat, 2 B per slot: one row up to
  256 slots, rounded up to a power of two, then rows of 256, so all 65535 slots fit in 256 rows on every graphics API).
  Point lights with two-color profiles add a color texture (RGBA16F, 16 B per slot, two rows per row of slots);
  profiled spot lights add, per table slice, an angular profile row (RG16F, 1 KB) and a data row (RGBA32F, 80 B).

**Shader variants** (resident in a player's memory, decompressed: about 24 KB per spot light variant and 14 KB per
point light variant, plus their build compile time):

- The profile fidelity features are on by default, and Automatic stripping keeps a light type's profiled variants
  with its **Profiles** feature on and its two-color ones with **Profile Colors** too, whatever profiles the lights
  use (profiles can be created at runtime): with all four on, about three times the spot light variants and twice the
  point light variants of a project without profiles.
- A project that uses no light profiles: untick **Spot Light Profiles**, **Spot Light Profile Colors**, **Point Light
  Profiles** and **Point Light Profile Colors** in the render feature. One that uses only monochrome profiles: untick
  the two **Profile Colors**. A build with Automatic stripping logs a note for a feature with them on when the project
  has no Light Profile asset.
