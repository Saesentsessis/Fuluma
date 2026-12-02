# Lookup textures in the analytical light model

Exploration of 2026-12-01; the point table prototype of section 7 step 1 is implemented (section 8). Script: `docs/dev/Scripts/PointLight/point_lut.py` (point chord table
against a 20,001-point reference, r = 1, e = 0.02 r).

## What the shader evaluates today

Per ray and light: `glow = scale / H * integral of window(d)^2 * angular(cos) * phase(cos) dphi`.

| Term | Spot | Point | Depends on |
|---|---|---|---|
| radial falloff `window(d)^2` | per sample, 3 ALU | polynomial in tan(phi): closed form | d / range |
| phase (Henyey-Greenstein) | per sample, rsqrt + 3 muls | 3-5 node deviation sample on top of the closed form | cos = -s / d |
| angular falloff `saturate(x)^2` | per sample | none | cos to the axis |
| `FulumaSpotFalloffProfile` (Fast) | 1 sqrt + 1 rcp + polynomial | none | x |
| chord geometry (cones, caps, boxes, depth) | ALU | ALU | ray vs shapes |

A lookup can replace a **1D function of one scalar** (cheap, exact up to the table), a **pre-integrated chord** (the
whole integral in a few fetches), or add an **authored curve** the closed forms can't express. Geometry never goes in a
table.

## 1. Point light: the pre-integrated chord table (the big one)

Everything but the 1/H factor depends on the ray only through `h` (line distance from the lamp) and the two chord ends.
So with the cumulative `Q(h, phi) = integral from -pi/2 to phi of window^2 * phase dphi`:

    glow = scale / H * (Q(h, phi1) - Q(h, phi0))

Table axes (range-normalized, so **one table serves every range**):
- x = row, uniform in `sqrt(h / range)` (the prototype's `h_vals = hs ** 2`): dense near the lamp. **Required**; uniform
  in h was 10-30x worse (rays near the lamp). (This line said "rows uniform in h^2" before the implementation; the script
  and the implementation use sqrt(h / range) = `(h^2 / range^2)^(1/4)`, two `sqrt`s in the shader.)
- y = a monotone angle coordinate. `sin(phi)` (free: `u * cosPhi` is already computed) is ~20x worse than phi at the
  same size because Q has structure near +-90 degrees. **`tan(phi / 2) = sinPhi / (1 + cosPhi)`** (one rcp, no trig) matches
  phi's accuracy (table below). The shader keeps `1 / H` outside: exact, so the table stays smooth.

Accuracy of the bilinear lookup (bake in float64; "% of brightest ray" = error of one ray's glow; "rel" = error relative
to the ray's own value over rays at least 1% of the peak; random chords, so scene-depth cuts, camera inside and clip
pieces are all covered):

| Phase | Table (R16F) | p99 % of peak | max % of peak | rel mean / p99 | Today (docs/dev/PointLightModel.md, rel mean / p99, rays >= 1% of peak) |
|---|---|---|---|---|---|
| isotropic | 128 x 256, phi axis | 0.02 | 0.04 | 0.03 / 0.25% | exact (1e-6) |
| g 0.6 | 128 x 256 | 0.09 | 0.19 | 0.14 / 1.2% | 2.4 / 5.6% (far) |
| g 0.8 | 128 x 256 | 0.16 | 0.45 | 0.4-0.6 / 4-7% | 19 / 23% |
| g 0.9 | 128 x 256 | 0.22 | 0.95 | 1.2 / 9-12% | 15 / 19% |
| g 0.8 | 64 x 128 | 0.62 | 1.64 | 2.4 / 24% | |
| g 0.9 | 256 x 256 | 0.07 | 0.26 | 0.3 / 3.2% | |

- Storage format does not matter at this size: R16F, R16_UNorm and float32 are within noise of each other (R16_UNorm
  needs the table normalized by its maximum). **R16F** is filterable on every target (GLES 3, WebGL 2; float32 linear
  filtering is an extension).
- 128 x 256 R16F = 64 KB (tens of KB, in the texture cache). Baking 128 rows x 20k integrand evaluations is ~2.6 M
  evaluations: a Burst job, well under a frame, so even an animated `g` can rebake.
- The comparison metrics aren't identical (the old table's error is relative per ray, mine is reported both ways), but
  the direction is clear: **the table is exact where the quadrature fails (g >= 0.8)**, and the cost no longer depends
  on g.

Cost (not measured on a device; ALU counts from the existing dumps): the HG point variant is 169 DXBC instructions
against 96 for isotropic (outside, fragment): the 3-5 node deviation sum is ~70 of them. The table path is the
isotropic path's size plus two fetches: HG would cost about what isotropic costs. **Isotropic itself would not get
cheaper**: the closed form is 6 SFU and one atan2; the table needs two angle coordinates plus two fetches. So the table
is for HG, for anything the closed form can't do, and for variant count.

**Variants disappear.** Phase, falloff curve (Unity vs range-scaled), lamp size and "Fast vs Accurate" are all table
content: `_FULUMA_PHASE_HG`, `_FULUMA_FALLOFF_UNITY`, `_FULUMA_POINT_LAMP`, `_FULUMA_ONE_SAMPLE` (point) collapse into
one lookup variant (keep the closed form as the cheapest isotropic variant). Smaller stripping schema, fewer compiles,
fewer test combinations.

Clip boxes: every piece is two fetches (`Q(far) - Q(near)`), so three pieces cost six; pieces are already
integrated one by one, so the structure stays. Orthographic and inside-the-sphere cases need nothing special (ends are
anywhere in phi).

## 2. Artistic control, mostly free with the table

Because the table is baked from a description, the user can author the description:
- **Radial profile curve** (`AnimationCurve` or gradient over d / range, replacing `window^2`): the closed form needs a
  polynomial; the table takes anything. Examples: flat core and sharp edge, banded, "Unity-like", neon rim.
- **Colored profile**: RGB table (RGB16F, ~192 KB at 128 x 256 x 3 channels as RGBA16F 256 KB): warm core to cool edge
  along the distance, still two fetches. The light's color multiplies as now.
- **Custom phase curve** over cos (any two-lobe or measured Mie curve; HG is one function). Baked into the same table.
- **Per light profile**: a `Texture2DArray`, profile index in the point record's reserved half (`PackedPointLightData`
  has a half `Reserved`, planned for softness). One material texture, no per-draw cost. The inner radius ("softness")
  can be a profile family instead of an axis; a third table axis is possible but not needed.
- **Authoring**: `LightProfile` ScriptableObject (curves + g + lamp size) baked on enable/OnValidate; "raw table" override
  texture for advanced users (format contract: R16F, row = h^2, column = tan(phi/2), cumulative from -90 degrees).

## 3. Spot light

A spot's chord integral depends on h, axialClosest, axialSlope and both cone angles: five or more dimensions, too many
for a table. What does fit (all 1D, indexed by a scalar the shader already has):

| Table | Replaces | Gain |
|---|---|---|
| **angular profile**, indexed by `x = (cos - cosOuter) * angleScale` | `saturate(x)^2` | artistic: any penumbra shape (soft, hard, banded, flicker-free "gobo ring"); the inner/outer cones still define the extents, the table only shapes the transition |
| **mean angular profile** `M(x) = integral over w of P(x (1 - w^2))` | `FulumaSpotFalloffProfile` (Fast) | exact generalization of Fast to any profile; replaces sqrt + rcp + polynomial with one fetch. `M` is a function of x only, baked from `P` |
| **phase** over cos | `FulumaPhaseHG` (rsqrt, 3 muls) | any phase curve; 1 fetch per sample vs ~4 ALU: no speed gain, but one variant fewer |
| **radial profile** over d / range | `window^2` | artistic only (a fetch costs more than 3 ALU), per sample |
| **Fast with an exact radial part (hypothesis, unmeasured)** | `width * window(mid)^2` | the point table's `Q(far) - Q(near)` replaces the width atan2 and the mid-sample window with the exact radial integral between the ends, keeping the angular mean at the midpoint: should make Fast's radial part exact and drop the atan2; the angular part keeps its error. Needs a prototype before any claim |

Not worth it for spots: a full pre-integrated spot chord, and ray-axis tables (anything with the cone's axis in it).

**Cookies / gobos** (a 2D texture projected through the cone): possible per sample, but it needs the light's roll (the
packed data has only an axis), a fetch per sample, and it makes the inner-cone split meaningless (a cookie is not a
cone). Deferred: a different feature.

## 4. At the composite (light buffer only)

When lights go through the downsampled buffer, the composite can run a **1D / 3D response LUT** on the accumulated glow:
soft clipping so 10-20 overlapping lights don't blow out, or a hue shift toward white at high intensity, one fetch per
pixel. Full resolution draws use hardware additive blending, so no response curve exists there: it is a buffer-only
feature, and it works for both light types at once.

## 5. What not to replace

Cone, cap and box intersections (geometry), depth and near fade, the culling LOD selection, the Henyey-Greenstein
*sample positions* (the table replaces the integral, not the nodes), the isotropic point closed form (cheaper than its
table), `exp2` weights in the depth-aware composite.

## 6. Risks and open questions

- **Device cost is unmeasured.** The fetch is dependent (coordinates come from the ray) and the table is small, so it
  should stay in the texture cache; Mali G52 is the one to check (it is ALU-bound on the Fast path today). Prototype:
  point shader with `_FULUMA_LUT`, measured against HG Accurate and Fast on the phones.
- **Fetch scheduling (user, 2026-12-01):** no Fuluma shader samples a texture today, so fetch cost was never measured.
  Issue the fetches as early as possible and use their results as late as possible, so the GPU overlaps the latency with
  ALU work. Here the coordinates need only `u`, `cosPhi` and `h2`, which come right after the ray setup, so both table
  fetches can be issued before `FulumaPointConstants`' rsqrt/rcp chain and the clip logic; the subtraction and the
  `1 / H` scale come last. Compilers (FXC, mobile drivers) reorder freely, so check the dumped assembly: the sample
  instructions should sit well before their first use. Measure on the phones either way.
- Precision: a chord's glow is a difference of two table values: for chords much shorter than their cumulative value the
  relative error grows (R16F gives ~1e-3 of Q). Visible only for tiny glows next to a bright neighbour; the random chords
  above include such cases (max 0.2-1% of peak).
- The lamp size (2% of range) and the table's h axis are tied: a per-light lamp size is a profile choice, not a runtime
  value. Same for range-independent falloff curves (the table is in units of range).
- Bake changes (g, curves) must rebake and rebind: material texture swap, no pass rebuild needed.
- GLES 3.0 / WebGL 2: R16F filterable, texture arrays supported. Texture binding adds one sampler per point shader
  (the limit is 16, nowhere near).

## 7. Suggested order (if it goes ahead)

1. Point table, HG only (one variant `_FULUMA_LUT`), baked in C#/Burst from the current falloff and `g`, test against the
   brute force like the existing point tests, device profile. This answers the performance question with the least work.
2. `LightProfile` asset: radial curve, phase curve, lamp size; per-light profile index in the reserved half.
3. Spot: angular profile + mean profile tables (artistic and Fast).
4. Composite response LUT.

## 8. Implementation: point chord table, step 1 (2026-12-01, branch `claude/point-chord-lut-17853f`, uncommitted)

Shader keyword `_FULUMA_LUT` of `Hidden/Fuluma/Analytical/PointLight` (both passes), **Henyey-Greenstein only** (the
pass sets it only with HG; isotropic keeps the closed form, which is cheaper than the table). The closed form stays the
default: the feature gets an opt-in setting "Point Light Lookup Table" (`FulumaRenderFeature.UsePointLightLookupTable`,
Point Lights header, default off). A prototype setting, name and place are the user's to decide.

### What exists

| Piece | Where |
|---|---|
| Table class (size, axes, `Create` / `Bake`) | `Runtime/Rendering/Lookup/PointLightChordTable.cs` (default 128 rows x 256 columns, rows are a setting and columns = 2 x rows, R16F `RHalf`, bilinear, clamp, no mips) |
| Bake (Burst `IJobParallelFor` over rows, about 3 ms; double precision, Simpson with 32 intervals per column segment, cumulative from -90 degrees) | `Runtime/Rendering/Lookup/PointLightChordTableBakeJob.cs` |
| Shader | `FulumaPointLightScattering.hlsl` (`FULUMA_POINT_LUT`, `FulumaSamplePointChordTable`, `tableRow` in `FulumaPointConstants`), `FulumaPointLightInput.hlsl` (the table texture and `_FulumaPointChordScale`), `FulumaPointLightForwardPass.hlsl` (early near fetch), `FulumaPointLight.shader` (`_FulumaPointChordTable` property, `multi_compile_local _ _FULUMA_LUT`) |
| Pass | `FulumaPointLightRenderPass.SetLookupTable(bool)`: bakes for the current g / falloff / lamp, keyword + texture on both holders (copies sync), **rebakes on a settings change without a pass rebuild**; every LOD draws Accurate (no Fast variant with the table) |
| Stripping | keyword group `PointLightLookup` in `FulumaShaderKeywords.PointLight` (Custom total 4320 -> 8640); Automatic keeps the variant only with the setting on and HG |
| Variant dump | `SpotLightShaderDump.PointVariants` has HG + LUT with depth source, falloff / lamp, and every clip class |

Axes as in section 1: row = `sqrt(h / range)` (texel centers), column = `tan(phi / 2) = sinPhi / (1 + cosPhi)` with
`cosPhi = rsqrt(1 + u^2)`, `u = (t - tClosest) / H` already known per chord end. The table holds `Q(h, phi)` of
`window^2 * phase` in range units; the shader multiplies by `1 / H` and the light's scale as before. The lamp padding
(`H^2 = h^2 + 0.02^2` or `max(h, 1e-4)`) and the falloff window are baked in, so `_FULUMA_FALLOFF_UNITY` and
`_FULUMA_POINT_LAMP` change the table, not the code. Pieces of clipped lights are two fetches each (`Q(far) - Q(near)`).

### Accuracy

Bake against a fine reference (`PointLightChordTableTests`, 1500 random chords, bilinear lookup on the R16F data,
percent of the brightest ray of the sample; matches `point_lut.py`):

| Phase | mean | p99 | max |
|---|---|---|---|
| isotropic (g 0) | 0.002 | 0.025 | 0.037 |
| g 0.3 | 0.003 | 0.037 | 0.065 |
| g 0.6 | 0.005 | 0.093 | 0.214 |
| g 0.8 | 0.007 | 0.171 | 0.466 |
| g 0.9 | 0.011 | 0.289 | 0.991 |
| g 0.6, Unity falloff | 0.005 | 0.090 | 0.199 |

**Rendered**, one light of range 1 on the axis, worst pixel of those at least 1% of the brightest against the C#
brute force (`PointLightShaderTests.Render_LookupTable_VersusQuadrature`), the current 5-node variant next to the table:

| g | camera inside: quadrature worst / mean | table worst / mean | outside (3 ranges): quadrature | table |
|---|---|---|---|---|
| 0.3 | 3.09 / 0.11 % | **0.09 / 0.02 %** | 0.84 / 0.17 % | **0.10 / 0.05 %** |
| 0.6 | 1.74 / 0.70 % | **0.11 / 0.03 %** | 5.17 / 1.14 % | **0.15 / 0.04 %** |
| 0.8 | 8.38 / 2.34 % | **0.14 / 0.04 %** | 22.87 / 9.26 % | **0.10 / 0.04 %** |
| 0.9 | 12.19 / 8.30 % | **0.23 / 0.05 %** | 24.54 / 17.76 % | **0.12 / 0.04 %** |

g 0 (isotropic through the table): 0.08-0.11% worst. Through the full pass (`Render_LookupTable_*`): every case within
0.1-0.3%, also the Unity falloff and the point lamp, the camera inside, clip boxes of every class (one, pair, two
subtracts, general, five pieces) and constant buffers. The table is the more accurate everywhere, **two orders of
magnitude from g 0.8**, and its error does not depend on g (the closed form + 3 / 5 node estimate does).

**Known limit, `_FULUMA_POINT_LAMP`:** the lamp's `H` is 1e-4 range, which squeezes the whole radial profile of a ray
passing near the lamp into the last ~1e-2 rad of the angle axis (columns are 0.0078 apart in tan(phi/2)). Rays within
~2e-3 range of a point lamp are off by up to ~14% of their own value (6.4% of the brightest ray of the random sample,
which has glows 1e3-1e4 times a normal ray's); the rest of that test is 0.02 mean / 0.11 p99 % of peak, and the rendered
point-lamp case is 0.12%. Fix if it shows: more columns near +-90 degrees, or a different column map for the point
lamp.

### Cost (DXBC, fragment, outside pass, `fxc`, `dxbc_cost.py`)

| Variant | Instructions | Longest path ALU / SFU / mem | desktop / mobile model |
|---|---|---|---|
| isotropic closed form | 96 | 99 / 5 / 1 | 104 / 119 |
| HG Accurate (5 nodes) | 169 | 185 / 28 / 1 | 224 / 297 |
| HG Fast (3 nodes) | 146 | 151 / 19 / 1 | 170 / 227 |
| **HG + LUT** | **86** | 80 / 10 / 3 | **90 / 120** |
| HG + LUT + Unity falloff + point lamp | 87 | | |
| HG one box: quadrature -> LUT | 209 -> 124 | | |
| HG pair / two subtracts, LUT | 143 / 145 | | |
| HG general (4 boxes): quadrature -> LUT | 315 -> 233 | | |

The LUT variant is **smaller than isotropic** (no atan2: the angle is never needed) and half of HG Accurate; static
instructions are a proxy for device time, which is unmeasured (the model's mem count of 3 is the depth load and two
fetches, which the model counts as ALU-equivalents, not latency).

All 140 LUT variant entries of the dump compile on D3D11, D3D12, Vulkan, GLES3x (`textureLod`, the table is a plain
`sampler2D`) and Metal.

### Fetch scheduling (the user's rule)

The coordinates need only `h^2` (for the row, per ray) and the chord end's `u`. The near end of an unclipped chord
doesn't depend on the scene, so the fragment issues its fetch **before the scene depth read**; the far end can only
follow the depth (`far = min(far, sceneDistance)`), and `(qFar - qNear) * inverseH` comes last. FXC placed things
differently from the source at first, which the dump showed:

- First version (early `if (far <= near) return` kept): FXC **sank the near fetch below the branch**, 34 lines after
  the depth load, next to its use.
- Now: for the unclipped variant the early return is gone (`far = max(far, near)`: an empty chord gives two equal
  fetches, a glow of exactly 0, which the final `discard` removes) and the near `sample_l` sits at instruction 45, before
  the depth `ld` (48) and the 26 instructions of depth conversion / far coordinate; the far fetch is used immediately
  after the only work left (`mul`, `mul`). That last part is inherent: the far coordinate depends on the depth fetch.
  FXC is not the final scheduler (the driver recompiles), but it no longer pushes the fetch down.
- Clipped variants (`_FULUMA_CLIP_BOX_*`): every piece issues its two fetches together at the integration (the ends come
  from the clip logic), so only a piece's own coordinate math is overlapped; the loops (two / three pieces) give the
  compiler the loop to pipeline, not more. Hoisting the first piece's near fetch above the clip logic is possible if the
  device profile says the latency matters.
- Cost of the unclipped change: pixels with an empty chord now run the fetches and the ALU instead of returning early.
  They are rare after the outside pass's early-Z (hidden proxy faces are rejected there); the inside pass has them where
  the sphere is behind the camera ray.

### Resolution (setting) and accuracy by size

The size is one number, **rows** (`FulumaRenderFeature.PointLightLookupRows`, 8-512, default 128); the table is always
**twice as wide** (columns = 2 x rows), enforced everywhere. The shader reads its addressing from the material
(`_FulumaPointChordScale` = column scale/offset, row scale/offset, `PointLightChordTable.ShaderScale`), not from constants;
changing the rows recreates the texture and rebakes, without a pass rebuild. Any size works, odd ones too (50 x 100).

Bake vs the fine reference (`PointLightChordTableSizeTests`, 3000 random chords, bilinear on the half data; % of the
brightest ray: mean / p99 / max, then relative to the ray's own glow for rays >= 1% of peak: mean / p99):

| Size | g 0.3 | g 0.6 | g 0.8 | g 0.9 | memory |
|---|---|---|---|---|---|
| 32 x 64 | 0.02 / 0.47 / 0.85; 0.3 / 2.6 % | 0.06 / 1.3 / 2.7; 1.5 / 16 % | 0.10 / 2.6 / 5.1; 6.4 / 41 % | 0.13 / 4.1 / 7.8; 17 / 137 % | 4 KB |
| **64 x 128** | 0.007 / 0.12 / 0.22; 0.1 / 1.3 % | 0.016 / 0.35 / 0.73; 0.5 / 5.7 % | 0.026 / 0.67 / 1.6; 1.7 / 10 % | 0.038 / 1.2 / 3.0; 4.6 / 26 % | 16 KB |
| 96 x 192 | 0.004 / 0.06 / 0.12; 0.07 / 0.8 % | 0.007 / 0.14 / 0.35; 0.2 / 1.8 % | 0.011 / 0.27 / 0.78; 0.7 / 4.5 % | 0.016 / 0.48 / 1.6; 1.8 / 11 % | 36 KB |
| 128 x 256 | 0.003 / 0.04 / 0.08; 0.07 / 0.7 % | 0.005 / 0.09 / 0.21; 0.16 / 1.7 % | 0.007 / 0.16 / 0.47; 0.4 / 3.4 % | 0.011 / 0.29 / 0.99; 1.3 / 7.7 % | 64 KB |
| 256 x 256 (not 2:1) | 0.002 / 0.03 / 0.06; 0.06 / 0.7 % | 0.002 / 0.03 / 0.05; 0.1 / 1.1 % | 0.002 / 0.04 / 0.12; 0.13 / 1.2 % | 0.003 / 0.07 / 0.28; 0.35 / 1.9 % | 128 KB |

(g 0 is 0.04-0.09% max at every size.) **64 x 128 is about 3-4x the error of 128 x 256 at g >= 0.6** (max 1.6% of the
brightest ray at g 0.8, 3% at 0.9) in a quarter of the memory and a quarter of the bake; at g <= 0.3 it is below 0.25%.
Rendered through the pass (`Render_LookupTable_CustomResolution`, camera inside the light, g 0.8, worst pixel): 16 rows
14.7%, 50 rows 1.5%, 64 rows 1.2%, 128 rows 0.11%, 256 rows 0.13%, 512 rows 0.12% (the last two are limited by the
half-precision table, not the resolution). CPU bake at 64 x 128: 0.76 ms; 256 x 512: 11 ms; 512 x 1024: 46 ms.

### Baking on the GPU (compute, and the full-screen triangle fallback)

`PointLightChordTableGpuBaker` (records the bakes; `PointLightChordTableHolder` picks and runs them for the pass) writes the table straight into a render texture the
shader can sample, with no CPU job or upload: shaders in `Shaders/Lookup/` (`FulumaPointChordTableBake.compute`,
`FulumaPointChordTableBake.shader` `Hidden/Fuluma/PointChordTableBake`, shared `FulumaPointChordTableIntegrand.hlsl`;
float32, Simpson 32 intervals, as the CPU job).

- **Compute:** one thread group per row, 256 threads, each thread integrates 1-4 consecutive columns (up to 1024
  columns), then a Hillis-Steele prefix sum over the threads' totals. One dispatch of `rows` groups.
- **Fallback (no compute: GLES 3.0, WebGL 2):** one triangle (3 vertices from `SV_VertexID`, clip-space (-1,-1), (-1,3),
  (3,-1)) drawn twice: pass 0 writes every texel's segment integral into an R32F target; pass 1 sums a row's segments up
  to the texel's column (<= `columns` loads) into the R16F table. Needs a renderable R32F target (GLES 3.0: the float
  render target extension); an R16F intermediate would be the alternative.
- Both match the CPU bake to **0.05-0.09% of the table's peak** at every size and model (half rounding level):
  `Compute_MatchesTheCpuBake`, `Triangle_MatchesTheCpuBake`.

Cost (RTX 3060, D3D12, `Benchmark_GpuBake`; GPU per bake = 100 bakes in one command buffer, minus a 1-texel readback wait;
"CPU" = recording + submission on the main thread; GPU clocks were not locked):

| Size | compute GPU | triangle GPU | CPU to record + submit (compute / triangle) | CPU job + upload (for comparison) |
|---|---|---|---|---|
| 64 x 128 | 0.036-0.051 ms | 0.08-0.17 ms | 0.02 / 0.04 ms | 0.75 ms |
| 128 x 256 | 0.065-0.072 ms | 0.18-0.21 ms | 0.02 / 0.04 ms | 2.6-3.0 ms |
| 256 x 512 | 0.05-0.15 ms | 0.19-0.29 ms | 0.02 / 0.04-0.05 ms | 10-11 ms |
| 512 x 1024 | 0.18-0.20 ms | 0.92-1.01 ms | 0.02 / 0.04-0.06 ms | 40-46 ms |

(Medians of two runs on 2026-12-01 and 2026-12-02; the GPU's clocks were not locked, so the spread between runs is the
clock state, not the bake.)

A single bake with its result in the sampler (recorded, submitted, finished, one readback wait) took 0.3-0.5 ms including
a readback wait of ~0.3 ms that a real use doesn't have. So the GPU bake is **~40x (128 x 256) to ~250x (512 x 1024)
faster than the CPU job in GPU time, and removes the 3 ms of worker threads**; the main thread pays 20-60 microseconds
either way. **Animated `g` becomes free** (0.07 ms per frame). The triangle path is 3x (128) to 5.5x (512) slower than
compute but still 15-45x faster than the CPU. Other GPUs will differ (mobile GPUs especially: the compute path's
shared-memory scan and the fallback's 256 loads per texel are the things to profile there).

**Wired into the pass (2026-12-01):** feature setting `PointLightLookupBaking` (enum `LookupTableBaking`:
`PreferGPUCompute` default, `GPURaster`, `CPU`). Each falls back to the next one the device can do
(`PointLightChordTableHolder.Resolve`, from ShaderWorks' `GpuCapabilities` like the buffer type):

- **Compute** needs `GpuCapabilities.SupportsComputeShaders`, the kernel on this API, and R16F
  `GraphicsFormatUsage.LoadStore`. The kernel is limited to `#pragma only_renderers d3d11 playstation xboxone
  xboxseries vulkan metal switch`, checked at runtime with `ComputeShader.HasKernel` / `IsSupported`. This copies how
  URP's `VolumetricLightingFiltering.compute` / `VolumetricFilteringPass` write half-float textures: OpenGL ES and Core
  give an image declared `RWTexture2D<float>` the `r32f` qualifier, which an R16F texture doesn't match, and WebGPU needs
  an explicit storage format. On those APIs the bake falls back to raster.
- **Raster** needs the bake shader (`Shader.isSupported`) and renderable R16F + R32F. GLES 3.0 needs the float render
  target extension for the R32F intermediate.
- **CPU** works everywhere, also with no graphics device.

The light model is one struct, `PointLightChordModel` (anisotropy, `DistanceFalloff`, `LampGlare`; the user's choice,
2026-12-02), in every table and bake signature.

### Deferred bakes (2026-12-02)

A setting change never bakes on the spot any more. `PointLightChordTableHolder.Update` recreates the texture if the
size or baking type changed, then only queues the bake:

- **CPU:** the jobs are scheduled at once (`ScheduleBake`: the shared-nodes job, then the rows). They run on the
  workers while the frame goes on. The first camera that draws completes and uploads them (`BeforeCamera`, from
  `FinishPreparingCamera`), so the main thread waits only for what is left. Persistent memory, freed by the jobs, so a
  bake that waits several frames for a camera doesn't trip the TempJob age check.
- **GPU, RenderGraph:** the camera's preparation (`TryPrepareCamera`, which runs before any of its draws, the light
  buffer's included) imports the table (`RTHandles.Alloc` without ownership, `ImportTexture`). When a bake is pending it
  records it there:
  - Compute: `AddComputePass`, table `UseTexture(Write)`, no culling.
  - Raster: two `AddRasterRenderPass`es: segments into a transient R32F `CreateTexture` (`WriteAll`), then the table
    reading them.

  Every draw pass declares the table read (`UseTexture`), so the graph orders the draws after the bake and inserts the
  UAV-to-shader-resource barrier a compute write needs (the material binds the texture directly, which the graph can't
  see). The bake's render function clears the pending flag, so a graph recorded but never executed bakes again next
  time. Cameras record and execute one after another.
- **GPU, Compatibility path:** `OnCameraSetup`, which URP runs for every enqueued pass before any pass executes, records
  the bake into the camera-setup command buffer (compute dispatch, or the two draws with a temporary R32F target). It
  runs before the light buffer's early draws.
- **Lost render textures:** `BeforeCamera` recreates a table whose `RenderTexture.IsCreated()` is false and bakes it
  again, as HDRP's `PreIntegratedFGD.RenderInit` does for its lookup textures.
- Profiling: marker `Fuluma.PointLights.LookupBake` (CPU scheduling and completion), samplers `Fuluma Bake PointLight
  Chord Table` / `Fuluma Bake PointLight Chord Segments` (GPU passes).

### CPU bake speed-up (2026-12-02)

The per-row work no longer evaluates `tan`. The Simpson nodes' tan(phi) and weights depend only on the column, so
`PointLightChordTableNodesJob` computes them once per bake: (columns - 1) x 9 `double4`, 33 nodes padded to 36 with zero
weights. Each row then sums `weight * window^2 * phase` four nodes at a time in `double4`, with the window choice a
`select` and the phase branch uniform per bake. Same nodes and arithmetic, so the bake accuracy tables above are
unchanged (all bake accuracy tests pass at their old limits).

Measured (`Benchmark_Bake` / `Benchmark_GpuBake`, i5-11400F, 11 workers, 2026-12-02):

| | before | after |
|---|---|---|
| 128 x 256, job + upload | 2.5-2.6 ms | **0.67 ms** |
| 128 x 256, job only, one thread | 19.0 ms | **3.0 ms** (6.3x) |
| 64 x 128 / 256 x 512 / 512 x 1024, job + upload | 0.75 / 10.1 / 40.2 ms | **0.24 / 2.4 / 8.7 ms** |
| isotropic (no phase) | 2.0 ms | 0.29 ms |

The CPU bake at 128 x 256 now costs about what the raster GPU bake costs (0.2 ms GPU), though on 11 worker threads.

**Deferred cost through the pass** (`Benchmark_PassSettingsAndRender`, CPU bake):

- A model change now only schedules the bake: **0.017 ms**.
  - Before this it measured 0.62 ms, because a change made while a previous bake was still in flight waited for that
    bake (`CancelCpuBake` completed it).
  - A dropped bake now frees its memory after its own jobs (`NativeArray.Dispose(JobHandle)`), so dragging a slider
    never waits for bakes it has superseded.
- The camera after a change completes the remaining jobs and uploads the table.
  - On a quiet machine that render took about 2.6 ms against 1.9-2.1 ms for a plain render (2026-12-02 run).
  - In the later run the whole renders were 3.6-5.2 ms with wide spread (a busy machine), so the difference was lost
    in the noise.
  - The job's own cost is the 0.67 ms above, spread over the workers.

GPU bakes measured again: compute 0.06 / 0.08 / 0.05 / 0.16 ms, raster 0.09 / 0.20 / 0.16 / 0.91 ms (64 to 512 rows).
They are within the earlier spread (clocks not locked).

### Constant folding with the table's size no longer fixed

With 128 x 256 in `#define`s the compiler had literals; now the addressing is one material vector. Compared the DXBC
(same variants, before/after): **nothing was lost**. FXC never folded the old expression `(x * 127 + 0.5) * (1/128)` (two
dependent operations, a multiply that can't be merged into the mad without reassociating floats), so the old row address
cost `mad` + `mul`; the new one is the single `mad x, scale, offset` from the cbuffer. The column address was one `mad`
with immediates and is one `mad` with cbuffer operands. Result: every LUT variant is **one instruction shorter**
(86 -> 85; clip variants 124 -> 123, 143 -> 142, 145 -> 144, 233 -> 232; Unity falloff + lamp 87 -> 86). The cost of
not-literals is that the constants come from the material cbuffer (a uniform read, usually free on desktop and a
push-constant/uniform register on Mali), which only a device profile can price.

### Test structure after dev/main's fast brute force (2026-12-02)

`dev/main` (up to `8e79738`) was merged into this branch, staged and not committed, at the user's request. Its
`9cdf9ca` moved the
brute-force references into `Tests/Editor/Utils/BruteForceGlow` (spot, point and unit point integrals, Burst jobs
checked against Mono), with `ClipRegion` and `LightModel`. The point light tests now use it:

- `FulumaPointLightRenderPassTests.CompareWithBruteForce` batches its rays through `BruteForceGlow.Point` with a
  `ClipRegion`. Its private brute force is gone, and so is the spot tests' `InClipRegion`.
- `PointLightShaderTests` uses `BruteForceGlow.PointRelative`.
- The chord table's own reference, `ChordTableReference.Integral` (the table's integral, not a glow), is built the same
  way: the specification in Mono, a Burst batch `Integrals`, and a Burst-vs-Mono check before the first batch and as
  `Reference_BurstMatchesManaged` (difference 0).

`8e79738` builds the spot proxy enclosure test's LODs once and compares plainly, asserting only on a failure. The same
"assert only on a failure" change went into this branch's loops:

- the point proxy enclosure test, per triangle;
- the chord table's monotonic check, per texel (about 32,000 formatted asserts before);
- the faint-pixel checks of both point brute-force comparisons;
- the point pass tests' pixel-by-pixel picture comparisons (constant vs structured buffers, light buffer, static vs
  dynamic, spot + point).

Full suite on 6000.7.0b4 with `FULUMA_BENCHMARK=1` after both merges and the deferred-dispose change: 595 tests, 591
pass, 0 fail, 4 skipped (three image galleries without `FULUMA_TEST_IMAGE_DIR`, one N/A benchmark case), 81 s for the
whole run.

### Tests (6000.7.0b4, with a GPU)

`PointLightChordTableTests` (new, 10: format and monotonic table, isotropic total, the bake accuracy table above, rebake
follows the model), `PointLightShaderTests` (+ `Render_LookupTable_MatchesBruteForce` 11 cases, `Render_LookupTable_VersusQuadrature` 4,
every LUT keyword set compiles), `FulumaPointLightRenderPassTests` (+ 16: g 0 to 0.9, falloff and lamp, isotropic ignores
the setting, six clip box setups, constant buffers), stripping (Custom total 8640). Full suite: 562 tests (before the bake timing test), 518 pass, 44
skipped (benchmarks), 0 fail. Not run: 2022.3 / 6000.0 scratch copies.

### Device profiling note (ready to run; none was possible from the session)

1. Build the profiling players from this branch (`docs/dev` / CLAUDE.md "Profiling build"); the stress test
   (`SpotLightStressTest`) has **no point lights yet**, so first add them (a count switch mirroring `-fulumaLightCount`
   with `FakePointLight` / the store's `AddPointLight`, large overlap like the spot stress) and a switch
   `-fulumaPointLut` that sets `Feature.UsePointLightLookupTable` (and `-fulumaPhase HenyeyGreenstein -fulumaAnisotropy
   0.8`; pin `-fulumaMsaa 1`).
2. Compare on the phones (Mali G52 / G77, `android_matrix.sh`; Poco X3 Adreno on request), same light count and
   overlap, full resolution and scale 0.5: **(a)** isotropic, **(b)** HG Accurate, **(c)** HG Fast (point LOD quality
   Fast), **(d)** HG + LUT; g 0.3 and 0.8. Check `Mali counters` for the texture unit (T cycles) next to A (arithmetic):
   the table is 64 KB, so it should stay in the L1 / texture cache; if T dominates, try 64 x 128 (error x4) or a 2-LOD
   split.
3. Questions it answers: is the table faster than 3-5 node HG (static: yes, ~half the instructions); does the dependent
   far fetch stall (compare unclipped vs the clip variants); does the early near fetch help (toggle the `far = max(...)`
   change in `FulumaPointLightForwardPass.hlsl`); rebake cost when `g` is animated (below).
4. Desktop: `desktop_matrix.sh` with the same switches (RTX 3060 numbers for HG Accurate / Fast are in
   `PixelShaderIdeas.md` for spots, none for points yet).

### CPU cost (i5-11400F, 11 workers, Editor, `PointLightChordTableBenchmarks`, `FULUMA_BENCHMARK=1`)

The first version of the bake used `math.pow(x, 1.5)` for the phase and took 13.9 ms (job 13.2 ms, 115 ms on one thread).
`x * sqrt(x)` instead cut it 4.4x with identical accuracy (the bake accuracy table above is from the new job):

| What | Median (min - p90) |
|---|---|
| **Rebake, g > 0** (job + upload), any g / falloff / lamp | **3.1 ms** (2.7 - 3.5) |
| job only, 11 workers / one thread | 3.0 ms / 19.9 ms (before: 13.2 / 115) |
| rebake, g = 0 (no phase math) | 2.4 ms |
| upload only (`SetPixelData` + `Apply`, 64 KB) | 0.009 ms |
| `Create` (allocate + bake + upload + destroy) | 3.3 ms |
| feature setting off -> on -> off, same model (keyword + texture on two holders, no rebake) | 0.006 ms |
| `ScatteringAnisotropy` changed with the table on (setter + rebake) | 3.1 ms |
| `ScatteringAnisotropy` same value / changed with the table off | 0.001-0.002 ms |
| whole render of one camera + one light with readback, table off vs on | 2.9-3.2 vs 3.0-3.3 ms: no measurable difference (noise 0.2 ms) |

So a settings change costs one ~3 ms frame (an animated `g` would be 3 ms of mostly worker time per frame; fewer Simpson
intervals or spreading the rows over frames would cut it if needed), and nothing runs per camera or per frame
otherwise: the table is a texture on the holder materials that the quality copies take when a holder changes, so camera
binding and draws record the same as before. Not measurable here: a profiler marker for the per-camera binding (recorders
don't update within the one frame a test runs in) and the device (Mali / Adreno) CPU costs.

### Not done / open

- Steps 2-4 of section 7 (`LightProfile`, spot tables, composite LUT).
- Per-light profile index (the reserved half), RGB tables, custom curves.
- The point-lamp resolution limit above; GLES / WebGL 2 and Metal were compiled, not run.
- A stress-test point light switch (see the profiling note).
