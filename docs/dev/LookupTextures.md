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
  needs the table normalized by its maximum). **Wrong for dim rays** (found 2026-12-02): these metrics only count rays at least 1% of
  the peak. A camera inside a forward-scattering light looking away from the lamp sees only such dim rays, and R16F
  accumulated from -90 degrees was 20-1400% off there (rings, black pixels). The table is two-sided since: section
  "Two-sided table (RG16F)". **R16F** is filterable on every target (GLES 3, WebGL 2; float32 linear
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
  had a half `Reserved`, then planned for softness). One material texture, no per-draw cost. The inner radius
  ("softness") can be a profile family instead of an axis; a third table axis is possible but not needed. (Softness was
  dropped on 2026-12-02: a Curve profile gives it; the half is spare now.)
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
| Bake (Burst `IJobParallelFor` over rows, one job per column layout, about 3 ms; double precision, Simpson with 32 intervals per column segment, cumulative from -90 degrees) | `Runtime/Rendering/Lookup/PointLight{Angle,Asinh,Log,Sqrt}ColumnsBakeJob.cs`, shared steps `PointLightChordBake.cs`, `PointLightChordIntegrand.cs` |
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
`PreferGpuCompute` default, `GpuRaster`, `CPU`). Each falls back to the next one the device can do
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

### On device (2026-12-02: Xiaomi 11T, Mali-G77 MC9, Vulkan 1.1.177; Xiaomi 15C, Mali-G52 MC2)

Player: `FulumaProfilingBuild.BuildAndroidLutFromCommandLine`. It is a Vulkan APK,
`Fuluma/Builds/Profiling/Fuluma_lut.apk`. It keeps only the variants this comparison needs, and it assigns the point
light shader and both bake shaders to the feature (the dev renderer asset predates them).

Script: `Fuluma/Builds/Profiling/lut_matrix.sh` (git-ignored, in this worktree).

Stress test switches added for point lights:

- `-fulumaPointLightCount <n>` (`-fulumaLightCount 0` now allowed, for a point-only scene)
- `-fulumaPointLods`, `-fulumaPointFastFromLod <n>`
- `-fulumaPointLut`, `-fulumaPointLutRows <n>`, `-fulumaPointLutBaking <type>`

The overlay and log show the lights drawn and which bake really ran.

Scene: 1024 static point lights in the 100 x 20 x 100 box (464 drawn), 300 occluders, full resolution, MSAA off, point LODs
on, range-scaled falloff, g 0.8. Mali GPU active cycles per frame, mean of the last 3 s, 2 interleaved rounds, thermal
status 0 throughout:

| Variant | round 1 | round 2 | vs HG Accurate |
|---|---|---|---|
| isotropic (closed form) | 18.6 M | 18.4 M | |
| HG Accurate (closed form + 5 samples) | 39.1 M | 39.2 M | 1.00 |
| HG Fast (closed form + 3 samples) | 30.6 M | 30.7 M | 0.78 |
| **HG + lookup table, compute bake** | **16.6 M** | **16.6 M** | **0.42** |
| HG + lookup table, raster bake | 16.6 M | 16.6 M | 0.42 |
| HG + lookup table, CPU bake | 16.5 M | 16.5 M | 0.42 |

Xiaomi 15C (Mali-G52 MC2, 1600 x 720), same scene and procedure:

| Variant | round 1 | round 2 | vs HG Accurate |
|---|---|---|---|
| isotropic (closed form) | 52.0 M | 52.3 M | |
| HG Accurate | 112.2 M | 112.8 M | 1.00 |
| HG Fast | 87.2 M | 85.1 M | 0.77 |
| **HG + lookup table, compute bake** | **48.7 M** | **49.2 M** | **0.43** |
| HG + lookup table, raster bake | 48.1 M | 48.7 M | 0.43 |
| HG + lookup table, CPU bake | 48.5 M | 48.7 M | 0.43 |

- **The table is 2.3-2.4x cheaper than HG Accurate and 1.75-1.85x cheaper than Fast, on both GPUs.** It is also 7-10%
  cheaper than the isotropic closed form, matching the DXBC count: no atan2, so 85 instructions against 96.
- The bake type doesn't show in the frame; the table is baked once.
- Side by side (`Captures/Android/21081111RG/lut_showcase_11t.png`, `Captures/Android/25078RA3EE/lut_showcase_15c.png`): the table's forward-scattering glow is visibly brighter
  than Accurate's. That matches the quadrature's 8-23% underestimate at g 0.8 measured against the brute force.

**Compute bake hang on the G77 (found and fixed here).** The first compute kernel hung the 11T for good: one frame, then
nothing, the app alive but stuck.

- It was bisected on the device with temporary kernels:
  - writing zeros: runs;
  - the segment integrals alone: run;
  - the shared-memory Hillis-Steele scan alone: hangs.
- The scan (8 steps, a barrier pair each) is now a single barrier followed by each thread summing the totals before its
  own, at most 255 shared reads.
- The fixed kernel runs on the 11T, gives the same table in the Editor (all 16 GPU bake tests pass, identical
  differences), and the Mali-G52 (Xiaomi 15C) ran the original kernel without a hang.
- The cause is the G77's Vulkan driver (1.1.177). It reports 512-thread groups, 32 KB shared memory and format-less
  storage writes, so nothing the kernel asks for is out of its limits.

The 15C ran both the original kernel (with the eight-step scan) and the fixed one without a hang.

**Mistake during this run, for the record:** another session's profiling on both phones started a minute after this
session checked they were free. This session's cleanup killed two of that session's `android_run.sh` processes, matched
by script name only. It also installed `Fuluma_lut.apk` (same application id) over that session's player on both
phones. Check a process's full command line before killing it (`~/.claude/docs/android-device-profiling.md`).

### Light profiles: the table as a Texture2DArray (2026-12-02)

The user's decisions:

- The asset is one shared `LightProfile` for every light type.
- A light picks it by index into the feature's **Point Light Profiles** (0 = the feature's Scattering settings).
- The index is 16-bit, in a point record padded to 16 B.
- The table replaces the phase keyword, so isotropic scattering is just a slice.
- The user can provide a raw table texture.

What exists:

- **Data.** `PackedPointLightData` is 16 B: color 4, half intensity 2, spare 2 (was a reserved half for softness, dropped
  2026-12-02), `Profile` 2, spare 6.
  `PointLightData.Profile` is a `ushort`.
  - Constant-buffer path: 3 rows per light instead of 2 (transform; light data; clip box references in xy, zw spare).
    A 16 KB window holds 341 lights instead of 512.
- **`LightProfile`** (`Runtime/Rendering/Lookup`): sources Model (anisotropy), Curve (anisotropy + an `AnimationCurve`
  radial profile in place of the window, sampled at 256 points) and Raw Table (a user `Texture2D`; red channel, any size,
  resampled). A version counter makes edits rebake the profile's slice on the next frame.
  - User documentation: `Documentation~/LightProfile.md`, with the raw table format.
- **Table array.** `PointLightChordTableHolder` keeps one slice per profile (slice 0: the feature's model). A change of
  rows, baking type or slice count recreates the array; a changed slice rebakes alone.
  - CPU: one job set per slice. A Raw Table slice is resampled by a Burst job (`PointLightRawTableResampleJob`) straight
    from the texture's pixel data (no managed pixel array), so the texture must be readable and in a layout the job
    decodes (R/RG/RGBA in 32 or 16-bit float, 8 or 16-bit UNorm, 8-bit sRGB); otherwise it falls back to the model with
    a warning (once per texture).
  - Compute: one dispatch per slice into a `RWTexture2DArray`.
  - Raster: two draws per slice, into the slice.
  - Raw tables on the GPU: a third draw, resampling with an inline bilinear sampler.
  - Curves reach the GPU bakes through a small `RFloat` texture, one row per slice.
- **Shader.** `TEXTURE2D_ARRAY`. The vertex stage passes the light's slice as one more flat varying (`TEXCOORD10`; an
  index past the list draws with slice 0). The fragment's table fetches take the slice.
  - The lookup variant no longer needs `_FULUMA_PHASE_HG`: the pass turns that keyword off while the table draws, and
    stripping keeps the lookup variants without it.
- **Tests (pass level, 6000.7, every baking type where it applies).** Worst pixel against the brute force, 0.24-0.31% in
  every case:
  - an HG g 0.8 profile under an isotropic feature;
  - an index past the list (slice 0);
  - a Curve profile;
  - a Raw Table profile (a 256-row CPU bake resampled into 128 rows);
  - an edited profile rebaking, and back to the same picture;
  - profiles through constant buffers;
  - isotropic scattering through the table.

  Suite: 613 tests, 566 pass, 47 skipped, 0 fail.

#### Measured: what a profile owns (the user picks)

- **A, phase only (built).** Profiles vary the phase (and curve or raw data); falloff and lamp stay feature-wide
  keywords.
- **B, phase + falloff + lamp.** A per-profile constant array (x: Unity falloff, y: point lamp) read in the vertex
  stage. The range scale moves there, and the lamp padding becomes a run-time select on a second flat component. Built
  temporarily, dumped, reverted.

DXBC instructions (outside pass, `fxc`):

| Variant | A fragment | B fragment | A vertex | B vertex |
|---|---|---|---|---|
| lookup table | 86 | 90 | 78 | 83 |
| + one clip box | 124 | 128 | 116 | 120 |
| + general clip boxes | 233 | 237 | 205 | 209 |
| + Unity falloff + point lamp | 87 | 90 | 76 | 83 |

`dxbc_cost.py`, longest fragment path: A 80 ALU / 10 SFU, desktop 90, mobile 120; B 84 / 10, desktop 94, mobile 124.

- **B costs:** about 4 fragment and 5 vertex instructions (+4-5%) and one more varying component.
- **B saves:** the falloff and lamp keywords in the lookup variants (4x fewer of them; Automatic stripping already
  keeps only the used ones), and it allows per-light falloff and lamp.
On device (2026-12-02, `ab_matrix.sh`: the same lut_matrix scene, table on with the compute bake, two builds installed
alternately, 2 rounds; Mali GPU active cycles per frame, thermal status 0 throughout):

| Phone | A, HG g 0.8 | A, isotropic | B, HG g 0.8 | B, isotropic | B vs A |
|---|---|---|---|---|---|
| 11T (Mali-G77) | 16.56 / 16.62 M | 16.57 / 16.63 M | 17.06 / 17.06 M | 17.07 / 17.06 M | +2.8% |
| 15C (Mali-G52) | 51.98 / 51.34 M | 52.33 / 51.42 M | 53.89 / 54.08 M | 53.85 / 54.01 M | +4.4% |

- **Rebakes don't favor A.** Both options bake the falloff and lamp into the table, so changing them rebakes in A too.
  A rebakes every slice (the settings are feature-wide); B rebakes only the edited profile's slice.
- **Cost of the profiles work itself, measured with A:**
  - 11T: unchanged, 16.6 M before and after.
  - 15C: the table path went from 48.7-49.2 M (before profiles) to 51.3-52.3 M, about +6%. Isotropic through the table
    now costs what the closed form did (52.2 M).
  - Suspects, not yet separated: the extra flat varying (`TEXCOORD10`), the 2D array fetch, and the 16 B light record.
    The G52 is the more bandwidth- and varying-sensitive of the two.

#### Decision: A, with the falloff and lamp as material values (user, 2026-12-02)

A stays (profiles own the phase, curve or raw table); per-profile falloff and lamp ("B-lite") may follow. While the
table draws, the falloff and lamp keywords are off as well as the phase keyword: the table holds the window, and the
two terms it doesn't hold come from the material's `_FulumaPointLightModel` (`PointLightChordTable.ShaderModel`),
select-free: scale = range x + y (range / 4pi or 1), padded h^2 = max(h^2 + z range^2, w range^2) (the source disc
added, or the point lamp's minimum). The lookup variants no longer multiply by the falloff and lamp keywords.

| Lookup table variant (outside pass) | fragment | vertex |
|---|---|---|
| A, keywords | 86 | 78 |
| material values, uniform selects (first try) | 90 | 80 |
| material values, select-free | 88 | 78 |

**Keywords back (user, 2026-12-02, after "Cost isolation" below):** the select-free material values cost 1.8% GPU time
on the 11T against constants, so the lookup variants use the falloff and lamp keywords again (`_FulumaPointLightModel`
and `PointLightChordTable.ShaderModel` are gone); the phase keyword stays off with the table. Fragment -2 DXBC
instructions per lookup variant (table 91 -> 89, one box 127 -> 125, general 238 -> 236); the lookup variants are x4
again in the schema, and Automatic stripping keeps only the feature's falloff and lamp.

**Keywords gone again (user, 2026-12-04, for the variant count):** `_FULUMA_NEAR_FADE` (both shaders), `_FULUMA_POINT_LAMP`
(both) and the point shader's `_FULUMA_FALLOFF_UNITY` (vertex only) are material values: `_FulumaNearFadeScale` (1 /
distance, 1e9 off), `_FulumaPhase.w` (spot lamp padding), `_FulumaPointLightModel` (point padding, scale). The spot
shader keeps `_FULUMA_FALLOFF_UNITY` (fragment, every sample). Spot 51,840 -> 17,280 variants, point 4,320 -> 720.
Phones (`Builds/Profiling/model_ab.sh`, 3 interleaved rounds, 1024 lights, thermal 0; "constants" = a build with the
defaults hard-coded, i.e. the old keyword-off variants; GPU Mcycles):

| | 11T constants -> material | 15C constants -> material |
|---|---|---|
| Spot iso | 10.71 -> 10.51 (-1.9%) | 36.65 -> 37.21 (+1.5%) |
| Spot g 0.8 | 11.21 -> 11.22 (0%) | 40.48 -> 40.83 (+0.9%) |
| Point g 0.8, padding per pixel | 16.30 -> 16.96 (+4.1%) | 52.68 -> 52.79 (+0.2%) |

The point cost was the per-pixel padding (uniform x range^2, then the max), not the near fade (fade on and off measured
the same). **Padding in the vertex stage** (without clip boxes: the slice row becomes `chordSlicePadding`, x slice, y
padding x range^2; TEXCOORD1.w carries range^2 instead of the range; clip variants compute the padding per pixel):

| Point g 0.8 | 11T fade on / off | 15C fade on / off |
|---|---|---|
| constants | 16.28 / 16.28 | 52.18 / 52.38 |
| padding per pixel | 16.97 (+4.2%) / 16.95 | 52.90 (+1.4%) / 52.98 |
| padding in vertex | 16.46 (+1.1%) / 16.47 | 51.79 (-0.7%) / 51.86 |

#### Varyings packed (user's request, 2026-12-02)

Flat values share rows only with flat values, interpolated with interpolated. The point shader's spare components:
the one-box variant keeps its role (keep +1, subtract -1) in box 0's flat term's w instead of a references row; the
table's slice rides with it (sign × (slice + 1)), in the general variant's references row (z), in box 0's flat w for
pair / union / exclude, and without clip boxes in the radiance row's w, where 1 / range^2 was (now an `rcp` per
pixel). The clip box code is shared with spot lights through name hooks (`FULUMA_CLIP_REFERENCES`,
`FULUMA_CLIP_BOX0_FLAT`, `FULUMA_CLIP_SINGLE_SUBTRACT` in `ClipBoxVaryings.hlsl`); every spot program compiled
byte-identical (296, all targets).

Varying rows (TEXCOORD, plus `SV_Position`) and DXBC instructions, outside pass, before → after:

| Variant | rows | fragment | vertex |
|---|---|---|---|
| default, HG, Fast, falloff, lamp, pair, union, exclude, general | unchanged | unchanged | unchanged |
| one box (any phase) | 6 → 5 | 141 → 139 | 111 → 112 |
| lookup table | 4 → 3 (4 again since, "Cost isolation") | 88 → 89 | 78 → 75 |
| lookup table + one box | 7 → 5 | 126 → 124 | 116 → 119 |
| lookup table + pair / union / exclude | 8 → 7 | unchanged | unchanged |
| lookup table + general | 11 → 10 | 235 | 205 → 204 |

### Two-sided table (RG16F, 2026-12-02)

**The bug (user's screenshot):** inside a light with the Forward Haze profile (g 0.7), looking away from the lamp:
concentric rings, a ragged black spot in the middle. Every such ray covers only phi in (0, 90 degrees), the back-scatter
half, where g 0.7 sends almost nothing toward the camera, while Q accumulated from -90 degrees already holds the whole
forward lobe there: the glow is a small difference of two large 16-bit values. Rings = rays at one h (one table row);
black = differences at or below 0 (exact discard).

Python model of the bake and the fetch (scratch `inside_rings.py`, `anchor_compare.py`; bilinear at texel centres, 8-bit
GPU weights tried: no effect). Error of a pixel's glow along an image row, camera inside looking away (mean / max):

| g | Camera (of range) | float64 table | R16F from -90 (was) | R16F from phi = 0 | RG16F two-sided |
|---|---|---|---|---|---|
| 0 | 0.6 | 0.59 / 6.9% | 3.3 / 30% | 1.7 / 12% | 0.59 / 7.0% |
| 0.7 | 0.3 | 0.02 / 0.18% | 22 / 496%, 16 pixels <= 0 | 0.4 / 3.4% | 0.03 / 0.22% |
| 0.7 | 0.6 | 0.60 / 6.9% | 55 / 1440%, 56 pixels <= 0 | 2.3 / 36% | 0.60 / 6.9% |
| 0.95 | 0.6 | 0.60 / 6.9% | 71 / 1130% | 2.1 / 16% | 0.60 / 7.0% |

Looking toward the lamp all agree with float64. The 6.9% left in float64 is a few pixels on the axis: chords shorter
than one column near 89 degrees (the angle axis's resolution there).

**Options weighed (user's pick: RG16F):**
- RG16F, two-sided: R from -90 degrees, G from +90; the shader subtracts in the channel with the smaller values
  (`FulumaPointChordDifference`: `qFar.x < qNear.y ? qFar.x - qNear.x : qNear.y - qFar.y`). Matches the float64 table.
- R16F anchored at phi = 0: free, but up to 36% off at the dim centre.
- R32F: linear filtering isn't core in GLES 3 / WebGL 2 (`OES_texture_float_linear`), optional per format on Vulkan, and
  missing on older Apple GPUs; a manual bilinear (4 fetches per lookup) path would be needed there. Same 4 B per texel
  as RG16F. R32_UInt: never filterable, manual bilinear everywhere.
- RG16F as hi + lo halves of one value: GPUs that filter 16-bit formats at 16-bit precision round the filtered result
  again; the two-sided table doesn't depend on filter precision (its subtracted values are small themselves).
- Sampling cost: R16F and RG16F are both <= 32 bits per texel, full-rate bilinear on practically every GPU (64-bit
  formats are often half rate); the sample instruction returns 4 components either way (registers only). The difference
  is cache footprint and bytes per miss: to measure on the phones.

**Bakes:** CPU: the row's cumulative values in double, G = total - R before rounding. Compute: each thread also sums
the later threads' totals (`after`), G = its own segments past the column + after (no large subtraction). Raster: the
cumulative pass splits the row's segment sum at the texel. Raw tables keep the documented single R channel; the resample
(GPU pass and CPU) derives G = the row's last value - R in float (as precise as the user's texture; LightProfile.md says
to use R32F).

**Cost:** fragment +3 DXBC instructions per lookup variant (outside pass: table 89 -> 92, one box 124 -> 127, pair 145 ->
148, exclude 147 -> 150, general 235 -> 238); fetch count unchanged.

**Memory (measured, `PointLightChordTableBenchmarks.Benchmark_Memory`, D3D12; Profiler.GetRuntimeMemorySizeLong):**

| Baking | Table, 128 x 256 per slice | Curves (256 floats per slice) | Transient per slice bake |
|---|---|---|---|
| CPU | 128 KB on the GPU (no CPU copy since the slices are copied in on the GPU, below; 256 KB before: readable, CPU + GPU copies) | ~10 KB for 1 slice (1 KB of data, readable, the rest object overhead), +1 KB per slice | CPU: values 128 KB + shared nodes 143 KB + 2 KB per worker; the upload's one-slice staging array (128 KB CPU + 128 KB GPU, destroyed after the copy) |
| Raster | 129 KB (RenderTexture, GPU) | same | GPU: R32F segments 128 KB |
| Compute | 129 KB (RenderTexture, GPU) | same | 1 KB group shared memory |

Scales with rows^2: 64 rows = a quarter, 512 rows (the maximum) = 16x (2 MB per slice on the GPU, 4 MB with the CPU
bake). Slices = 1 + the feature's profiles. R16F was half of every table figure. Nothing is allocated with the table
off (the default).

**Tests:** `Render_LookupTable_InsideLookingAway_MatchesBruteForce` (camera inside, looking away; g 0.7 for every
baking type, g 0.95, isotropic: worst pixel 0.34-0.42%; deeper inside and off axis 3.96%, the column limit above);
`PointLightChordTableTests` checks R + G = the row's total per texel; the GPU bake tests compare both channels. 6000.7
suite: 959 tests, 911 pass, 48 skipped.

**On device (2026-12-02, `Builds/Profiling/rg_matrix.sh`):** the current build (RG16F two-sided table, packed varyings,
select-free light model) against `Fuluma_lutA.apk` (R16F, before all three), installed alternately; lut_matrix's scene
(1024 point lights, 300 occluders, full resolution, no MSAA), table baked by compute. Mali GPU active cycles per frame,
mean of 4 runs (R16F) and 3 runs (current); thermal status 0 throughout. The three changes aren't separated.

| Phone | LUT, HG g 0.8 | LUT, isotropic | Closed form isotropic (control) |
|---|---|---|---|
| 11T (Mali-G77) | 16.62 -> 17.46 M (+5.1%) | 16.61 -> 17.44 M (+5.0%) | 18.50 -> 18.52 M (+0.1%) |
| 15C (Mali-G52) | 52.23 -> 53.45 M (+2.3%) | 52.12 -> 53.38 M (+2.4%) | 51.87 -> 52.09 M (+0.4%) |

On the 11T the table stays 6% below the closed form (isotropic); on the 15C it is now 2.5% above it, and far below
the Henyey-Greenstein quadrature (112.5 M Accurate, 86.2 M Fast, section "On device"). A first attempt lost its
round 2: Google Play Protect's review popup blocked the install of the new build and the script ran the old one under
the new label (the script now checks every install).

**Cost isolation (user's request, 2026-12-02, `Builds/Profiling/exp_matrix.sh`):** four players, each undoing one change
of the current build with temporary shader / C# switches (removed again), lookup table baked on the CPU in all of them
(same table; the CPU bake measured the same as compute), Henyey-Greenstein g 0.8, same scene. Mali GPU active cycles per
frame, 3 runs each, thermal status 0; the 11T's runs agree within 0.3%, the 15C's within about 1%.

| Build (undoes) | 11T (Mali-G77) | 15C (Mali-G52) | Control (closed form) 11T / 15C |
|---|---|---|---|
| Current | 17.45 M | 53.21 M | 18.52 / 51.79 M |
| E1: the two-sided difference (single channel on the RG16F table) | 16.97 M, -2.8% | 52.98 M, -0.4% | +0.1% / -0.3% |
| E2: the two-sided difference and RG16F (R16F table) | 16.98 M, -2.7% | 52.49 M, -1.4% | 0.0% / -0.5% |
| E3: the slice in the radiance row (own row again, 1 / range^2 passed) | 16.94 M, -2.9% | 52.67 M, -1.0% | -0.1% / +0.1% |
| E4: the select-free light model (constants, as the keyword variant) | 17.14 M, -1.8% | 52.60 M, -1.2% | -0.1% / +0.1% |

- **RG16F's footprint costs nothing measurable on the G77** (E2 = E1); on the G52 about 1% (E2 vs E1, inside its noise).
- **The two-sided difference** (compare + select, 3 instructions) costs 2.8% on the G77, little on the G52: the price of
  correctness.
- **Packing the slice into the radiance row** costs 2.9% on the G77: the per-pixel `rcp` costs more than the varying row
  it saves (the unclipped lookup variant has 4 rows, far from GLES's 15).
- **The select-free light model** costs 1.8% / 1.2% against constants (what the falloff and lamp keywords compiled to).
- The four don't add up exactly to the +5.0% against the old R16F build, which also differed in other ways (keywords).
- **Unpacked again (user's pick):** the unclipped lookup variant keeps its slice in a row of its own (`TEXCOORD3`, free
  there: only the clip box variants use it) and gets 1 / range^2 passed again; 4 rows instead of 3, fragment 92 -> 91
  DXBC instructions. The other packings stay (no per-pixel cost; the one-box variant got 2 instructions cheaper).

**CPU bake without the CPU copy (user's request, 2026-12-02):** the CPU bake's table array dropped its CPU copy
(`Apply(false, makeNoLongerReadable: true)` at creation); each baked slice is written into a one-slice staging
`Texture2DArray`, uploaded, and `Graphics.CopyTexture`d into its slice, then the staging array is destroyed. Array to
array needs only `CopyTextureSupport.Basic` (a Texture2D into an array slice would need `DifferentTypes`); without it
(`PointLightChordTableHolder.CopiesSlicesOnGpu` false: some GLES 3.0 devices) the table stays readable and slices are
written in place as before. Test `CpuBake_UploadsEverySliceExactly_WithoutACpuCopyWhereTheGpuCopies` (3 slices read
back bit-exact; D3D12 reports Basic, Copy3D, DifferentTypes, TextureToRT, RTToTexture).

### OpenGL ES 3 and WebGL 2 (2026-12-02)

**OpenGL ES 3.2 on both phones** (`Fuluma_lut_gles.apk`, `Builds/Profiling/gles_matrix.sh`; the lookup player with every
GPU buffer type kept): Fuluma resolved to constant buffers on both (3-row records with the profile index), no shader
errors, the table's picture matches the closed form's (screenshots). Compute isn't available (no kernel on GLES): the
requested compute bake falls back to raster. Mali GPU active cycles per frame, same scene as lut_matrix, 2 runs each,
thermal status 0:

| Phone | Closed form isotropic | Closed form HG 0.8 (Accurate) | Table, raster bake | Table, CPU bake |
|---|---|---|---|---|
| 11T (Mali-G77) | 15.94 M | 32.14 M | 16.64 M | 16.61 M |
| 15C (Mali-G52) | 58.34 M | 119.24 M | 59.61 M | 59.26 M |

**WebGL 2** (`Builds/Profiling/WebGL_lut`, `FulumaProfilingBuild.BuildWebGlLutPlayer`: uncompressed, every GPU buffer
type kept; the stress test reads its switches from the page URL's query in WebGL players, e.g.
`index.html?-fulumaPointLut&-fulumaPhase=HenyeyGreenstein&-fulumaAnisotropy=0.8`; served with the worktree's
`.claude/launch.json` entry `fuluma-webgl-lut`, port 8097). Chromium (desktop): the table draws, the requested compute
bake falls back to raster (no compute on WebGL), the CPU bake works too; the table (raster and CPU) and the closed form
with phase samples give the same picture (user's screenshots, 1024 point lights, 394 drawn). Frame times sit at the
browser's 60 fps cap, so no cost comparison. **Occluders off** (`-fulumaOccluders=0`): URP's own `Simple Lit` (the
occluders' material) fails to compile for WebGL 2 on Unity 6000.7.0b4 (`'readonly' : Illegal use of reserved word`, a
storage-buffer qualifier) and the SRP Batcher then crashes drawing it ("memory access out of bounds" in
`ScriptableBatchRenderer::ApplyShaderPass`): a Unity beta issue, not Fuluma's.

### The table only (user, 2026-12-02)

The closed form is gone from point lights: "Table should be used when profiled. We can fully exclude the other option
(closed form) if possible. LUTs look too good to not use them." Profiles had silently done nothing while the table was
off (that was never a decision, only how profiles came in, as the table's authoring side). Nothing blocks it: the
table needs a filterable RG16F `Texture2DArray`, which OpenGL ES 3.0 and WebGL 2 have, and the CPU bake works where no
GPU bake does.

- **Isotropic too** (user: "Point lights are already dirt cheap, we can lose a bit of performance here"): OpenGL ES 3.2,
  1024 point lights, the isotropic closed form 15.94 M / 58.34 M vs the table 16.64 M / 59.61 M (11T / 15C).
- **Removed:** the feature's `UsePointLightLookupTable` (`pointLightLookupTable`), the point shader's `_FULUMA_LUT`,
  `_FULUMA_PHASE_HG`, `_FULUMA_ONE_SAMPLE` and `_FulumaPhase`, the stripping schema's point Scattering Phase, Point Light
  Quality and Point Light Lookup groups, the pass's per-quality materials, `UsesLookupTable`, `LodQuality`, the stress
  test's `-fulumaPointLut` (`-fulumaPointLutRows` / `-fulumaPointLutBaking` stay). The closed-form shader files are
  archived in `Fuluma/Assets/Archive/PointLightClosedForm/`.
- **Kept, unused:** `PointLightProxyDescriptor.Quality` (user: "Keep, unused for now"), for a cheaper table mode later
  (a lower-resolution table for far LODs: a second, smaller array or mip 1 of this one sampled at an explicit level,
  since a `Texture2DArray`'s slices share one size).
- **Pass:** `SetScattering` / `SetLookupTable(rows, baking, profiles)` only describe the table; it is created and
  updated when a camera is prepared (`RefreshLookupTable`), so a feature rebuild doesn't bake twice.

### A smaller table for Fast LODs (prototype, 2026-12-02): no gain, archived

The user's idea: Fast point LODs read a second table array at a fraction of the full one's size (feature slider, default
0.5), Accurate LODs the full one, no shader variant. On both phones, 1024 point lights, g 0.8, every configuration (Fast
from LOD 1, every LOD Fast at half and quarter size, a 64-row Accurate table) stayed within noise of all-Accurate 128 rows:
15C 53.3-54.3 M, 11T 17.3-17.4 M cycles. A 128 KB slice stays in cache and a fetch costs the same at any size, while the
accuracy drops (worst pixel 1.0% at half size, 4.0% at quarter, 0.2% full). Patch, script and numbers:
`Fuluma/Assets/Archive/PointLightFastTable/`.

### Lazy profile slices (2026-12-02)

The user's design: a profile's slice exists only while lights use it; freeing is deferred by a timeout unless something
asks for a cleanup; the slice count follows a strategy. Decisions: consumers are the store's lights (any light, not only
visible ones); unused profiles get no slice at all (a remap per pass, since several features may draw one store with
different lists); release delay 15 s (`LightProfileReleaseDelay`); `LookupTableStrategy { FewerRebuilds, LeastMemory }`
(a "Balanced" grid growth was considered: doubling an atlas's shorter side is exactly FewerRebuilds' doubling, so it was
dropped).

- **Store:** each point pool counts lights per profile index (`ProfileUsers`, `ProfileUsageVersion`; updated on add, set,
  remove and clear). `LightStore.PointLightProfileRange` / `IsPointLightProfileUsed` / `PointLightProfileUsageKey`.
- **Slots** (`PointLightProfileSlots`, an IDisposable struct on native memory): slice = a stable ID of
  `UnsafeSlotAllocator` (Collections.Specialized; freed IDs reused, the latest first), state in a `NativeList` by ID, a
  `NativeHashMap<UnityObjectId, int>` from profile identity to slice (`UnityObjectId`: `EntityId` on 6000.3+, the instance
  ID before). Shrinking packs the IDs through a fresh allocator.
- **Holder:** `Update(rows, slices, used, baking)`: unused slices aren't baked, a count of 0 frees the texture, a resize
  copies every finished slice still wanted (`Graphics.CopyTexture`, or between readable CPU arrays; rebaked otherwise).
- **Remap:** R16_SFloat texture, one texel per profile index, `Load` in the vertex stage (`FulumaPointSliceOfProfile`);
  R16_UInt can't be created ("not supported for Sample usage"). A material array (3 slice bytes per float, 1032 profiles
  at most) measured the same: 15C 53.9 M vs 53.1-54.3 M (texture), 11T 17.32-17.37 M vs 17.33-17.45 M, so the texture
  won on its missing cap (`Fuluma/Assets/Archive/PointLightProfileRemapArray/`).

### Colored profiles: two-color gradient (user, 2026-12-02)

A free RGB profile needs each channel's integral two-sided: 6 values per texel, more than an RGBA16F texel (and 64-bit
texels filter at half rate on Mali). A two-color gradient needs only two integrals: with the glow color
`c(d) = core + (edge - core) * t(d)` (t: the profile's Blend curve, any shape),
`glow = core * Q + (edge - core) * Q_t`, `Q_t` the chord integral with `t(d)` inside the radial weight. Decisions (user):
- **Option B, two RG16F arrays:** the chord table stays as it is; a second array (the gradient table) holds `Q_t`, one
  slice per colored profile in use (`PointLightProfileSlots` in gradient mode, the same lazy slots and strategy), baked
  as a Curve slice of the composed weight (`LightProfile.SampleGradientWeight`: the profile's radial weight times the
  clamped Blend curve, 256 samples), so every baking type needs nothing new (`PointLightChordSlice.Gradient`). Colored
  lights fetch both tables (two 32-bit fetches per end, about one 64-bit fetch on Mali); monochrome lights one.
- **Split, not a branch** ("we absolutely don't want any excess overhead if that doesn't add up any artistic control"):
  `PointLightClassJob` orders each region by `key = clipClass * 2 + colored` (an in-place counting sort, 12 classes;
  it took over the point lights' clip classes from the shared `ClipClassJob`, which stays the spot lights'); the pass
  draws class by class with materials per key, so monochrome draws use exactly the old variants. The per-profile colored
  flags are computed from the profile list when culling is scheduled (and copied by the culler), matching what the
  gradient slots and color texture hold by the time the draws record.
- **Keyword** `_FULUMA_2COLOR_GRADIENT_PROFILE` (user's name); stripping group Point Light Profile Color, kept in Auto
  only when a feature's profile list has a colored profile.
- **Colors in a separate texture** (user's pick, not merged into the remap): RGBA16F, 2 rows per profile index (core +
  gradient slice in w, -1 none; edge), read in the vertex stage, multiplied by the light's radiance there: the core in
  the existing radiance row, `edge - core` and the slice in one more flat row (`TEXCOORD10`; 12 of 15 rows at most, the
  general clip variant). Monochrome profiles hold white, so a light drawn colored a frame early still looks right.
- **Authoring:** a Color section on every profile, orthogonal to its source (user's pick): Color Mode None / Two-Color
  Gradient, Core Color, Edge Color (HDR), Blend curve. Raw Table profiles take a second texture, `rawGradientTable`, now
  (user's pick); without it they draw uncolored.
- **Accuracy** (`PointLightColorProfileTests`, 48 x 48, every third pixel, per channel): Model and Curve sources, g 0 and
  0.6, CPU / compute / raster bakes within 0.31% of a per-channel brute force (totals 0.19%); same colors vs the tinted
  monochrome light 0.11%; Raw Table with its gradient table vs the Model's monochrome glow 0.18%; a keep box around the
  light bit-identical to unclipped; a mixed scene equals its lights drawn alone (0.05%).
- Not measured yet: the colored variant's cost on the phones (two fetches per end), and whether monochrome draws are
  unchanged on device (they compile to the old variants).
- Later (user): a free-gradient mode (R11G11B10 cumulative color) as a second value of the keyword group.

### Per-row asinh columns: Point Light Lookup Accuracy (user, 2026-12-02)

**Seen** by the user in the Editor: a camera inside a point light looking away from the lamp showed rings around that
direction (32 rows: wide, 128: finer), since the first table. **Cause** (scratch `inside_away.py`, `column_maps.py`,
`column_k.py`, `column_k2.py`: the shipped table modelled with texel-center addressing, RG16F, 8-bit bilinear weights,
against the exact integral): columns uniform in tan(phi / 2) put the outer half of a ray passing near the lamp (H = the
2% lamp size, so distances 0.5-1 sit within ~1 degree of 90) into 2-3 of 256 columns; from inside, looking away, only
that part is in front of the camera, and its glow is the difference of two lookups less than a texel apart on a curve
with a kink at the sphere's edge, a kink that moves across columns from row to row. Camera at 0.5 / 0.8 / 0.95 of the
range: 26% / 490% / 8000% off at 32 rows, 2.2% / 90% / 2200% at 128.

**Fix:** per-row columns x = asinh(u / k) / asinh(u_b / k), u = s / H, u_b the sphere's edge: every row spans its chord,
the edge on the last column. k trades the outer part against the closest point, where Henyey-Greenstein's phase turns
for rays passing near the lamp: k 8 cut looking away to 0.55% (128 rows) but random chords at g 0.6 to 2.7% of the
brightest ray (9x worse); k 0.25 keeps random chords as accurate as tan(phi / 2) at 64 and 128 rows (g 0.6 max 0.25% vs
0.29%) and looking away at 0.8 of the range 2.2% (128 rows), 35% (32). C# reference and render tests: inside looking away
1.8% (0.8 of the range), 0.24% (0.5); `Accuracy_BySize` 128 rows g 0.8 max 0.47% of the brightest ray.

**Cost** (DXBC, 6000.0, FXC; `dxbc_cost.py` longest path): fragment +14-16 instructions in every variant, +4 SFU +11 ALU
(the row's span: sqrt, log, sqrt, rcp per ray; per chord end log + sqrt replace rsqrt + rcp), vertex unchanged; mobile
model default 123 -> 150 (+22%), clip variants +5-13%. Significant, so (user's rule) a **feature-wide variant**: setting
**Point Light Lookup Accuracy** (`PointLightLookupAccuracy { FastAngleColumns, AccurateChordColumns }`, default Fast;
names and default the user's guidance: cheap first, accurate from every viewpoint second), keyword
`_FULUMA_ACCURATE_CHORD_COLUMNS`, stripping group Point Light Lookup Accuracy (Auto keeps the feature's value). The
layout is part of `PointLightChordModel` (`Columns`), so a change rebakes every slice. Both bakes integrate in the
column coordinate x for both layouts (Simpson, 32 intervals per column: angle u = 2x / (1 - x^2), dphi/dx = 2 / (1 + x^2);
chord u = k sinh(x A), sinh/cosh by one exp per row and a recurrence): the CPU bake's shared nodes job is gone. Raw
tables must match the feature's layout. Phone numbers: next section.

### Per-row chord columns without asinh: log and sqrt layouts (user, 2026-12-02)

The user asked for cheaper packings than asinh, as separate keywords for now (and raised drawing the accurate variant
only for lights around the camera, below). Research (scratch `column_alt.py`, `column_lamp.py`, Python model of the
shipped addressing): log(1 + |u| / k) has asinh's shape (both ~ u / k near 0, ~ log(2u / k) far out) without its square
root; sqrt(|u| / u_b) needs one square root per chord end and an rsqrt per ray. Both are now values of
`PointLightLookupAccuracy` (`LogChordColumns = 2`, `_FULUMA_LOG_CHORD_COLUMNS`; `SqrtChordColumns = 3`,
`_FULUMA_SQRT_CHORD_COLUMNS`); the stripping group has four values (point schema 8640 variants).

**Bake: one Burst job per layout** (user's request): `PointLight{Angle,Asinh,Log,Sqrt}ColumnsBakeJob` each hold only
their layout (span, x -> u with dphi/dx, u -> x, and a walk along the row's nodes; asinh and log step exp by a recurrence:
no transcendental per node); the shared steps live in `PointLightChordBake` (Simpson over a row through a generic
`IPointLightChordColumnWalk`, the two channels, empty rows) and `PointLightChordIntegrand` (window or Curve profile times
Henyey-Greenstein). `PointLightChordTable.ColumnSpan/ColumnToU/UToColumn` dispatch to the jobs' mappings (references,
tests; `Columns_MappingsAreInversesWithTheirDerivative`). The GPU bakes keep one kernel with the layout in
`_FulumaBakeSize.w`.

**Cost** (DXBC, 6000.0, FXC, `dxbc_cost.py` longest path, fragment; vertex unchanged in every layout):

| Variant | Angle | Asinh | Log | Sqrt |
|---|---|---|---|---|
| default: instructions, ALU/SFU, mobile model | 89, 83/10, 123 | 103, 93/13, 145 (+18%) | 93, 86/10, 126 (+2%) | 84, 77/9, 113 (-8%) |
| low-resolution depth | 82, 118 | 96, 140 (+19%) | 86, 121 (+3%) | 77, 108 (-8%) |
| one clip box | 125, 201 | 138, 223 (+11%) | 131, 204 (+1%) | 125, 191 (-5%) |
| general clip boxes | 236, 497 | 248, 519 (+4%) | 241, 500 (+1%) | 235, 487 (-2%) |

Sqrt is cheaper than the angle columns: those need sinPhi / (1 + cosPhi) per chord end (a reciprocal each plus the ray's
own), sqrt one square root per end and one rsqrt per ray.

**Accuracy** (128 rows; C# reference over 3000 random chords, % of the brightest ray, max; render tests against the brute
force, worst pixel):

| | Angle | Asinh | Log | Sqrt |
|---|---|---|---|---|
| random chords, isotropic | 0.028 | 0.034 | 0.035 | 0.046 |
| random chords, g 0.8 | 0.464 | 0.473 | 0.474 | 0.479 |
| random chords, Point lamp glare, g 0.6 | 0.031 | 0.124 | 0.115 | 0.725 |
| render, camera inside at 0.8 looking away, isotropic | (rings; model 90%) | within 3.5%* | 1.17% | 0.32% |
| render, same, g 0.8 | | 1.78% | 1.30% | 0.30% |
| render, camera at 0.5 looking away | | 0.24% | 0.24% | 0.25% |
| render, outside, g 0 / g 0.8 (CPU bake) | | 0.24 / 0.23% | 0.24 / 0.19% | 0.23 / 0.22% |

(* that run logged a shader warning instead of the case's numbers; it passed its 3.5% tolerance, the model says 2.2%.) Sqrt gives the outer part
of rays through the lamp the most columns (looking straight away from 0.8: 13.5 columns per side, asinh 4.7, angle 0.6)
and the peak of a ray passing a Point lamp (no lamp size, H down to 1e-4) the fewest (u in [-1, 1] within x < 0.01).
Sizes (`PointLightChordTableSizeTests.Accuracy_BySize`, now every layout; random chords: max % of the brightest ray;
inside looking away, camera at 0.8, 0-85 degrees: max relative error):

| Rows, g | Angle | Asinh | Log | Sqrt |
|---|---|---|---|---|
| 32, g 0: random / away | 0.108 / 458% | 0.154 / 34.4% | 0.172 / 34.8% | 0.658 / 7.7% |
| 32, g 0.8 | 5.14 / 458% | 5.18 / 34.4% | 5.18 / 34.8% | 5.30 / 7.8% |
| 128, g 0 | 0.029 / 90.5% | 0.033 / 2.1% | 0.033 / 2.2% | 0.049 / 0.51% |
| 128, g 0.8 | 0.463 / 90.6% | 0.471 / 2.2% | 0.472 / 2.3% | 0.477 / 0.55% |

Sqrt trades random-chord accuracy at few rows (32 rows isotropic: 4-6x the others, still 0.66% of the brightest ray)
for the far parts of chords.

**On the phones** (`Builds/Profiling/color_matrix.sh`, 2 interleaved rounds, 1024 static point lights, 465 drawn, 300
occluders, full resolution, no MSAA, point LODs, g 0.8, 128 rows; GPU Mcycles per frame, mean of the rounds):

| Config | Xiaomi 15C (Mali-G52 MC2) | Xiaomi 11T (Mali-G77 MC9) |
|---|---|---|
| angle columns, no profile | 54.6 | 17.33 |
| one profile without color / colored profile only listed | 54.5 / 53.9 | 17.37 / 17.35 |
| two-color gradient, every light / half the lights | 66.6 (+22%) / 60.7 (+11%) | 20.67 (+19%) / 18.79 (+8%) |
| asinh columns / + colored | 62.8 (+15%) / 74.4 | 20.63 (+19%) / 24.10 |
| log columns / + colored | 57.8 (+6%) / 69.7 | 17.93 (+3.5%) / 22.00 |
| sqrt columns / + colored | 53.9 (-1%) / 64.9 | 16.94 (-2.3%) / 20.63 |

The phones agree with the cost model: sqrt is the cheapest layout, log costs a few percent, asinh 15-19%. **Default
(user, 2026-12-02): Sqrt Chord Columns** (the feature's field and its sanitize fallback; `RenderScene` pins it, so the
render tests cover the shipped layout; `Render_EveryLayout_MatchesBruteForce` covers the rest).

**Angle and log layouts archived (user, 2026-12-02):** "sqrt looks spectacular, no artifacts whatsoever". Kept: Sqrt
Chord Columns (`SqrtChordColumns = 0`, first in the dropdown, no keyword) and Accurate Chord Columns
(`AccurateChordColumns = 1`, `_FULUMA_ACCURATE_CHORD_COLUMNS`); point schema 4320 variants. The angle and log layouts
(their bake jobs, shader paths, GPU bake branches, keywords, tests) are a patch on the commit that had all four:
`Fuluma/Assets/Archive/PointLightColumnLayouts/`. The numbers above stay as the record.

**Preview:** `PointLightChordTableGpuBakeTests.Preview_SavesEveryLayoutAndBakePath` (with `FULUMA_TEST_IMAGE_DIR`) saves
one table (128 rows, g 0.6) per layout and bake path; `docs/dev/Scripts/chord_table_sheet.py <dir>` makes the contact
sheet (R red, G green, log scale; R / row total per row). Every GPU bake is within one half step of the CPU bake at the
peak (0.051%).

**Lights around the camera only** (the user's idea): draw the expensive layout only for lights whose volume holds the
camera (the inside pass). It needs a second table per profile in the other layout (2x table memory and bakes) and a
keyword declared in the inside pass only (like `_FULUMA_NEAR_FADE`). But the rings need only a visible chord holding
just the outer part of a ray that passes near the lamp, and an outside camera gets one too where a surface inside the
light, between the camera and the lamp, cuts the chord (scratch `wall_cut.py`: entry to a surface at 0.2 / 0.5 / 0.8 of
the range before the lamp, rays within 0.3 of it, worst relative error):

| Rows, g | Angle | Asinh | Log | Sqrt |
|---|---|---|---|---|
| 32, g 0 / 0.8 | 491% / 475% | 11.2% / 11.1% | 34.8% / 34.8% | 9.0% / 7.7% |
| 128, g 0 / 0.8 | 91% / 91% | 0.78% / 0.77% | 2.3% / 2.3% | 0.60% / 0.53% |

So the angle columns would keep rings on geometry inside outside lights; a chord layout for every light avoids both.
Sqrt is cheaper than the angle columns and the most accurate in both cases; its one weak spot is the peak of rays very
close to a Point lamp glare (random chords 0.7% of the brightest ray, the others 0.1%).

### Spot lights: the inner cone from the chord table (prototype, user, 2026-12-03)

Inside the inner cone a spot light's integrand is exactly the point light's: the same window, padding of h, phase
(cos = -s / d) and change of variable to the airlight angle, the angular falloff being 1. So the inner cone's segment of a
ray is Q(h, phi1) - Q(h, phi0) from the point lights' chord table, the same quantity `FulumaSpotQuadratureSegment`
returned for it (the caller scales it by `FulumaSpotScale`). Section 3 ruled out a whole spot table (five or more
parameters); this only needs the two the point table has.

**Prototype:** feature setting **Spot Light Lookup Table** (`UseSpotLightLookupTable`, default off at first; now on and
on the shared table, next section), fragment-only keyword
`_FULUMA_SPOT_INNER_TABLE` (stripping group Spot Light Lookup Table; spot schema 8640 -> 17280 variants), Accurate only:
`FulumaSpotInnerTableSegment` (two fetches, the two-sided difference, sqrt columns) replaces the inner segment's
quadrature in `FulumaSpotQuadrature` and `FulumaSpotQuadraturePiece` (clip boxes); the penumbra keeps its quadrature,
Fast its one sample. The spot pass owns its own `PointLightChordTableHolder` (one slice from the scattering settings,
baked on the CPU, `Point Light Lookup Rows` rows); sharing the point pass's table is open (its slices are lazy: no point
lights, no table). Stress switch `-fulumaSpotLut`; phone script `Builds/Profiling/spot_lut_matrix.sh`.

**Accuracy** (`Render_InnerConeTable_AgainstQuadrature`, render vs brute force, worst / mean per pixel): equal where the
quadrature was already exact (side and along-the-beam views, g 0-0.9: 1-2.3% worst, from the penumbra); facing the lamp
the quadrature's inner cone was off and the table isn't: g 0.9 from outside 3.9% -> 0.2%, from inside the cone 2.0% ->
0.2%, g 0.7 0.5% -> 0.2%.

**Cost** (DXBC, 6000.0, FXC, fragment; vertex unchanged): default 509 -> 487 instructions (mobile model -7%), Henyey-
Greenstein 539 -> 508 (-12%), one clip box 552 -> 530 (-6%), general clip boxes 661 -> 637 (-4%), low-resolution depth
502 -> 480 (-7%). Phones (1024 static spot lights, 433 drawn, 300 occluders, full resolution, no MSAA, Accurate LODs;
GPU Mcycles per frame, two rounds each):

| | Xiaomi 15C (Mali-G52) | Xiaomi 11T (Mali-G77) |
|---|---|---|
| isotropic: quadrature / table | 38.20 / 36.29 (-5.0%) | 10.56 / 10.30 (-2.5%) |
| Henyey-Greenstein g 0.8: quadrature / table | 43.40 / 40.16 (-7.5%) | 11.49 / 10.88 (-5.3%) |

Cheaper and more accurate. Open: share the point pass's table (and its profiles: spot lights with light profiles,
colored ones too), GPU baking for this table, Fast (table inner part + one penumbra sample, direction 3), the penumbra
basis tables (direction 2, precision), and whether to keep the quadrature variant at all.

### One registry for every lookup table (user, 2026-12-03)

The user's picks: a single shared registry instead of one table per pass or feature ("I would rather have a single
registry, than multiple with duplicates"), shared like `LightStore`, lazy (no texture until a slice is asked for,
generation as late as possible), table kinds planned for future circle / rect area / shaped lights, spot lights share it
and it is their default, tables kept across play mode switches, per-material binding (not global textures: two features
or a test renderer would overwrite each other's globals, and a pass recorded before a rebind would read the wrong slice).
The architecture was audited by Fable 5.2 before the implementation; its findings are in the design below.

- `Runtime/Rendering/Lookup/LookupTableRegistry` (static, `[NoAutoStaticsCleanup]`, released on code unload):
  `Acquire(LookupTableKey)` / `Release` hold a table by key (Kind, Rows, Columns; `LookupTableKind` PointChord,
  PointGradient, room for more), `Register` / `Unregister` an `ILookupTableConsumer`.
- **Three phases.** Request: at every settle each consumer adds its slices to a `LookupRequestList` (table, role, slice
  key, profile, release delay) and configures each table it uses (baking, bake shaders, strategy). Settle: once per
  rendering context from `LightGpuMirror`'s `beginContextRendering` hook, after `GpuUploadEvents.BeforeUpload` (pending
  feature rebuilds applied) and the mirrors' uploads (which apply light removals deferred last frame: settling before
  them counted a removed light's profile one more frame, found by a test); the only place a layout or texture changes, so every pass of a
  frame sees the same slices. Prepare: per camera, `BeforeCamera` uploads finished CPU bakes; RenderGraph imports the
  table and records its GPU bakes once per camera (`LookupTableRegistry.Import`, memoized in `FulumaCameraContext`),
  Compatibility records them from the first pass's `OnCameraSetup` (`LookupTable.BakeOnGpu`).
- **Slices** (`LookupTable`): keyed by `LookupSliceKey` (profile `UnityObjectId` or none, anisotropy, falloff, glare), ids
  from an `UnsafeSlotAllocator`, state in a `NativeList`, key lookup in a `NativeHashMap`. Each settle counts the requests
  per slice; a slice nothing asked for stays for the largest delay of its last askers, then goes (`ReleaseUnused`: at
  once). A key no slice holds takes, in order: the slice its asker (consumer and role) was counted on at the last settle
  when every asker of that slice moved to this one key (re-keyed and rebaked in place: dragging the anisotropy doesn't
  fill the array, also with several features sharing the slice; the user's pick after Fable's review), a free slice, a
  new one. The askers per slice are two native maps swapped each settle (they follow a pack).
  Capacity per strategy (FewerRebuilds wins between consumers), compacted in place when it shrinks below the highest
  occupied slice. Baking is the table's (best requested type), not part of its key. `LayoutVersion` tells consumers to
  rebind.
- **Consumers.** The point pass asks for its profiles' chord slices (role = profile index) and colored profiles'
  gradient slices, and keeps its own remap (profile index to slice) and colors. The spot pass asks for the Scattering
  slice while the store has spot lights and binds keyword, texture, addressing and `_FulumaSpotChordSlice`. Feature
  settings moved to a **Lookup Table** header (`LookupTableRows`, `LookupTableBaking`, `LookupTableAccuracy`,
  `LookupTableReleaseDelay`, `LookupTableStrategy`, bake shaders), no migration; `UseSpotLightLookupTable` defaults on.
- **Camera context per feature.** `FulumaCameraContext` (RenderGraph `ContextItem`) was one per camera for every feature:
  two Fuluma features on a renderer read each other's light buffer decisions. The light-buffer state is now kept per
  owner (`LightBufferOf(pass)` -> `LightBufferCameraState`); the imported tables are per camera on purpose (shared).
- **Allocations:** none per frame. Requests go into reused lists; `Pack` compacts in place (a new slot allocator only
  then: `UnsafeSlotAllocator.Clear` doesn't reissue IDs in order).
- Tests `LookupTableRegistryTests` (sharing, ref counts, re-key, delays, strategies, pack),
  `Render_TwoFeatures_ShareTheTable_EachWithItsOwnLightBuffer`, the store's profile counts in `PointLightStoreTests`.
  `RenderScene` pins the spot table on (the default) and releases earlier tests' unused slices.

### Features that draw nothing (user, 2026-12-03)

Fable's review: a feature whose passes ask for slices gets textures and CPU bakes at the settle even when nothing draws
with it. Two causes, two answers:

- **A deactivated feature** (`ScriptableRendererFeature.SetActive(false)`): its passes (`Owner` = the feature) ask for
  nothing while it is inactive or destroyed, so its slices go after their release delay and come back on reactivation
  (test `Render_InactiveFeature_HoldsNoSlices`). Done.
- **An active feature no camera draws** (no camera matches its Camera Layers): option B, keep the slice bookkeeping at the
  settle but create the texture and start the bakes at the first camera that reads the table. Implemented after the
  measurement (user, 2026-12-03): a table some camera read since the last settle is still updated at the settle (its CPU
  bakes start with the frame); any other is updated by its first reader (`LookupTable.BeforeCamera`, which `Import`,
  `BakeOnGpu` and the consumers' bindings go through; `LayoutVersion` changes when the texture is new); a table no
  camera read for its slices' largest release delay drops its texture and keeps its slices (the next reader rebakes).
  The point pass draws while its table has slices (`Capacity > 0`), not only a texture. Tests
  `Texture_CreatedByTheFirstReader_KeptWhileRead_DroppedAfterTheDelay`, `Texture_UnreadWithinTheDelay_IsKept`.
  Measured before it (`LookupTableFirstUseBenchmarks`, i5-11400F + RTX 3060, D3D12, 6000.7.0b4, median of 8 cold tables, Accurate columns):

| Baking, table | Settle (texture + bakes started), ms | First camera (wait + upload / GPU bake recorded), ms |
|---|---|---|
| CPU 64x128, 1 / 4 / 16 slices | 0.19 / 1.0 / 1.1 | 0.41 / 1.4 / 5.1 |
| CPU 128x256, 1 / 4 / 16 | 0.85 / 1.0 / 1.2 | 1.5 / 5.2 / 19.7 |
| CPU 256x512, 1 / 4 / 16 | 0.68 / 2.5 / 6.5 | 4.8 / 18.5 / 71 |
| CPU 512x1024, 1 / 4 / 16 | 2.0 / 8.4 / 27 | 19 / 72 / 333 |
| GPU raster, every size, 1-16 slices | 0.35-1.7 | 0.05-0.25 |
| GPU compute, every size, 1-16 slices | 0.32-1.6 | 0.02-0.07 |

  (one compute settle of 378 ms among the runs: a one-off hitch, likely a shader or allocator warm-up.)

  The time a real frame leaves between the settle and its first camera's start, which is all a bake started at the
  settle gets to run in before that camera, is **0.023 ms median, 0.17 ms max** (`Benchmark_FrameGap_SettleToFirstCamera`;
  the camera's own culling and setup before the light pass add some, not measured). So today a cold CPU bake already
  stalls the first camera by nearly its whole time; option B would move the settle's part (0.2-27 ms CPU, 0.3-1.7 ms GPU)
  into that camera too and lose only the gap. GPU bakes are recorded at the camera in both schemes. Option B's gain: a
  feature no camera draws pays neither the settle part nor the memory (8 bytes x rows x 2 rows per slice: 256 KB at 128
  rows, 4 MB at 512).

  **After it** (same benchmark, cold tables, so updated by their first reader): the settle is 0.003-0.02 ms for every
  baking type and size, and the first camera pays what both halves cost before, within noise: CPU 128x256 1 / 4 / 16
  slices 2.1 / 5.6 / 21 ms (was 2.4 / 6.2 / 21 in total), 512x1024 x16 321 ms (was 360); GPU raster 0.38-1.8 ms, compute
  0.31-1.6 ms (was 0.40-1.95 / 0.35-1.64). The compute 128x256 x4 case had one 372 ms run again (before: in the settle,
  now in the first camera): the same configuration both times, so likely a one-time compile or allocation there, not
  investigated. The frame gap measured 0.030 ms median this time.

### On device with the registry (2026-12-03, commit 4257af9)

`Builds/Profiling/registry_matrix.sh` (git-ignored), Vulkan player with only the variants it draws
(`FulumaProfilingBuild.BuildAndroidRegistryPlayer`: spot 16 programs, point 4, light buffer 6; it cleans the build cache,
since an incremental build reused the previous build's shaders without running the stripper). 1024 static spot lights,
300 occluders, full resolution, no MSAA, frozen lights, 2 interleaved rounds; GPU Mcycles per frame (last 3 s):

| | Xiaomi 15C (Mali-G52) | Xiaomi 11T (Mali-G77) |
|---|---|---|
| isotropic: quadrature / table (default) | 38.04 / 36.42 (-4.3%) | 10.58 / 10.31 (-2.6%) |
| Henyey-Greenstein g 0.8: quadrature / table | 43.22 / 39.80 (-7.9%) | 11.50 / 10.83 (-5.8%) |
| g 0.8, + 1024 point lights sharing the table | 87.0 | 28.4 |

The same as the prototype's own table (-5.0 / -7.5%, -2.5 / -5.3%). Main thread per frame (profiler markers through
`ProfilerRecorder`, steady state, development player): the settle `Fuluma.Lookup.Settle` 0.058 ms on the 15C, 0.044 ms
on the 11T with the spot table (0.022-0.030 ms with no slice asked for: the quadrature runs), 0.065-0.081 / 0.047 ms
with spot and point lights; the texture update `Fuluma.PointLights.LookupBake` 0.016-0.021 / 0.011 ms (a read table was
brought up to date at every settle: the holder compared every slice's description even when nothing changed). Since
then a dirty flag (user, 2026-12-03) skips that: the settle updates a read table's texture only when a slice's layout or
description (model, profile, profile version) or the baking type changed, bake shaders it lacked arrived, or it has no
texture for its slices; a holder left without slices is disposed. Test `ReadTable_UpdatedOnlyWhenSomethingChanged`. Single frames up to ~1 ms on the 15C (also in the quadrature runs: scheduling noise). The first
use (texture creation and compute bake) happened before the overlay's recorders started, so it was not captured.

### Gaps from the review (user, 2026-12-03)

The user's picks after listing Fable's open points, each handled:

- **Previous tables and slices until the new ones exist (2b; spot lights like point lights).** A rows or columns change
  acquires the new tables as pending: requests go to them, the lights keep drawing from the current ones, and the pass
  switches once a settle has given them its slices (`SwitchToSettledTables`, before culling, so a camera never finds the
  current tables already without slices); the column keyword follows the table drawn. Each profile index (the spot pass's
  one slice too) remembers the slice key it last drew with and draws that slice while its new key has none yet (a
  Scattering change or profile edit between the settle and a camera). Spot lights with the table on no longer fall back
  to the quadrature: automatic stripping keeps only the table variant when it is on, so the fallback would have drawn
  with a stripped variant in players. Test `Render_TableChangedBetweenCameras_BothLightTypesDrawThePreviousTableUntilTheSettle`.
- **The remap sentinel (1).** A profile index with neither (first drawn after the settle) maps to -1; the point vertex
  shader moves such a light's vertices outside the clip volume (`FulumaPointSliceOfProfile` returns a float, one compare
  and select). A spot pass with the table on and no slice at all skips the camera. Since the uploads (which apply the
  store's deferred changes) now run before the settle, lights added or edited between cameras draw from the next frame
  anyway: what reaches the sentinel is a feature setting changed between the settle and a camera (the profile list,
  the table turned on). Cost: DXBC fragment programs unchanged (34 of 34), vertex +2 instructions (+3 with clip boxes)
  on 79-253, +6 in the mobile cost model; phones, 2048 point lights all LOD0, g 0.8, 4 swapped rounds (`sentinel_ab.sh`):
  Xiaomi 15C 84.47 -> 83.46 M cycles (noise, +-1.5), Xiaomi 11T 26.75 -> 26.89 (+0.55%, after above before every round).
  Tests `Render_ProfileWithoutASliceYet_IsSkippedForTheFrame`, `Render_InnerTableTurnedOnBetweenCameras_SkipsTheFrameThenDrawsWithIt`.
- **Spot table columns (found while doing it):** the spot pass acquired its table with the feature's columns, but the
  spot shader reads sqrt columns only: with Accurate Chord Columns spot lights read the wrong layout. Their table is now
  always sqrt (it is shared with point lights only while those use sqrt columns too).
- **Tests:** spot and point sharing one GPU bake add up to each alone (compute and raster; the Compatibility suites run
  it through both passes' `OnCameraSetup`); a released render texture table is rebaked (compute and raster); Least
  Memory packs a slice down and its light draws as before; the spot inner table through constant buffers against the
  brute force; a consumer without bake shaders, then one with the compute shader (the holder is recreated, compute
  bakes); code unload with CPU bakes in flight (complete, dispose, no exception); no managed allocation on the registry's
  per-frame path (settle and both passes' refresh, `ConstraintExtensions.AllocatingGCMemory`). Suite with
  `FULUMA_LEGACY_LIFECYCLE` (temporary `csc.rsp`): 1029 passed of 1091, 0 failed.
- **Second Fable review of this work (2026-12-03), applied:** the previous slice is drawn only when it differs from
  the new key in anisotropy alone (the same profile, falloff and lamp: those keywords already follow the new settings,
  so another falloff would flash); the current tables keep being asked for their slices until the switch (a second
  change before it, or a release delay of 0, no longer empties them); the spot pass keeps a pending table when the
  settings are applied again with the same rows (every scattering change does); a table with slices but no texture
  after its first read counts as missing (both passes skip the camera); the Compatibility path switches tables before
  its GPU bakes. Tests `Render_ScatteringChangedBetweenCameras_*` (an anisotropy change keeps the previous slice, a
  falloff change skips the frame, for both light types) and `Render_TableChangedAndRevertedBetweenCameras_KeepsTheTable`.
- **Accepted (user, 2026-12-03):** a URP renderer rebuilt in the middle of a frame together with new table rows or
  columns leaves the rebuilt passes without a previous table, so that one camera draws no fake lights: a single frame
  without them is an acceptable trade-off.

### Fast spot lights with the table (prototype, user, 2026-12-03)

Fast (`_FULUMA_ONE_SAMPLE`) has no inner cone: one sample per ray and the closed-form mean of the angular falloff along
a parabola. The table gives the integral of window^2 * phase between any two points of a ray (two fetches), so two
prototypes (switch `FULUMA_FAST_TABLE_SPLIT` in `FulumaSpotLightScattering.hlsl`, the table keyword on Fast LODs):

- **A:** the whole segment's table integral times Fast's falloff mean at the segment's middle.
- **B4 (after B, B2, B3):** split at the inner cone (its intersection in the fragment, from the light's data and the
  camera's or pixel's inside test): the inner part from the table exactly; each penumbra part in two halves, each its
  table integral times the trapezoid of saturate(x)^2 at its ends (x = 1 at the inner cone); rays that miss the inner
  cone take Fast's one sample. Six fetches. (B: one ramp mean per penumbra part; B2: Simpson; B3: B2 with Fast's sample
  for penumbra-only rays.)

Accuracy (`Render_FastWithTable_AgainstBruteForce`, the inner-cone test's views, worst / mean per pixel):

| View | Fast | A | B4 | Accurate + table |
|---|---|---|---|---|
| side, g 0 / 0.7 / 0.9 | 14.4/5.0, 9.0/3.9, 10.9/7.2 | 7.4/3.3, 12.0/5.5, 14.8/9.9 | 7.7/2.0, 7.3/2.7, 8.4/4.1 | 2.3/0.4, 1.8/0.4, 2.2/0.6 |
| behind and above the light, g 0.7 | 10.7/4.4 | 20.1/9.7 | 10.7/5.1 | 1.1/0.4 |
| facing the lamp, g 0.7 / 0.9 | 33.6/15.8, 75.8/33.2 | 39.6/28.0, 48.4/35.4 | 2.4/1.4, 1.3/0.6 | 0.2/0.2, 0.2/0.2 |
| inside the cone, g 0.8 / 0.9 / 0 | 56.3/44.6, 76.0/52.2, 18.6/17.3 | 40.2/36.3, 44.8/38.3, 20.7/19.9 | 0.6/0.3, 0.6/0.2, 3.1/2.8 | 0.3/0.2, 0.3/0.1, 0.2/0.2 |

Cost: DXBC fragment, outside pass, isotropic (longest path, mobile model): Fast 157 instructions (209), A 162 (227), B4
389 (469), Accurate + table 487 (578); with Henyey-Greenstein Fast 165, A 162 (the phase is in the table), B4 396.
Phones (1024 static spot lights, every LOD Fast via `-fulumaFastFromLod 0`, 300 occluders, full resolution, 2 rounds;
`fasttable_matrix.sh`, build `BuildAndroidFastTablePlayer`: 24 spot programs, Accurate without the table excluded),
GPU Mcycles per frame:

| | Fast | A | B4 | Accurate + table |
|---|---|---|---|---|
| Xiaomi 15C (Mali-G52), isotropic | 17.38 | 18.39 (+5.8%) | 27.93 (+61%) | 36.58 |
| Xiaomi 15C, g 0.8 | 17.89 | 18.38 (+2.7%) | 28.90 (+62%) | 40.06 |
| Xiaomi 11T (Mali-G77), isotropic | 5.41 | 5.96 (+10%) | 8.44 (+56%) | 10.18 |
| Xiaomi 11T, g 0.8 | 5.53 | 5.93 (+7%) | 8.46 (+53%) | 10.86 |

A costs little but is no better overall (better toward the lamp at high g, worse from the side). B4 is close to Accurate
inside the cone and toward the lamp and better than Fast everywhere but one view, at 17-28% below Accurate + table and
53-62% above Fast.

**Decision (user, 2026-12-03; reversed 2026-12-04, see "Balanced's seam"):** B4 ships as a new quality, **`LightQuality.Balanced`** (keyword `_FULUMA_BALANCED`
in the quality group, `FulumaSpotBalanced`; Fast's vertex layout, `FULUMA_ONE_SAMPLE_PATH` for both); A is archived
(`Fuluma/Assets/Archive/SpotLightFastTable/`). Enum values Accurate 0, Balanced 1, Fast 2 (BREAKING, no migration).
Balanced needs the table: with Spot Light Lookup Table off its LODs draw as Fast (the pass maps them; stripping keeps
Fast for them). Defaults (user): LOD 0 Accurate, LOD 1 Balanced, then Fast, in the built-in set and new descriptor
assets; `RenderScene` pins an all-Accurate copy of the built-in LODs so the brute-force tests keep testing Accurate.
Tests `Render_BalancedQuality_MatchesBruteForce` (12% / 6%), `Render_BalancedWithoutTheTable_DrawsAsFast`,
`DefaultLods_AccurateThenBalancedThenFast`.

### Balanced's seam (user, 2026-12-03)

The user saw a seam in B4 where view rays start touching the inner cone: rays that hit it took the split estimate, rays
that missed it Fast's one sample, two estimators with different errors. **Continuous version:** one formula for every
ray, near -> A -> B -> far: a hit splits at the inner cone's ends (falloff 1 there, the inner part from the table);
a miss splits at the falloff's peak along the ray, s = axialSlope h^2 / axialClosest (A = B; a ray grazing the inner
cone touches it there), so both meet at tangency. Each penumbra part in two halves (table difference x mean falloff).

**Continuity test** `Render_BalancedQuality_IsContinuous`: 128 x 128, rendered over the brute force (all pixels,
Burst), pixels above 10% of the brightest (the 2% fringe holds a smooth but steep relative error), largest change of
that ratio between two neighbors, limit 3%. Five views (side g 0.7, toward the lamp, behind and above, inside the cone
off the axis isotropic, side g 0.9 at 30°). Accurate's own steps, logged: 1.69, 0.25, 4.17, 0.16, 1.53%. With
`FULUMA_TEST_IMAGE_DIR` it saves ratio and step maps.

| Penumbra half's mean falloff | Worst step per view (%) | Accuracy worst / mean (%) | DXBC longest path (mobile) | 15C iso / g 0.8 | 11T iso / g 0.8 |
|---|---|---|---|---|---|
| B4 (miss = Fast's sample) | 10.1, -, 18.9, -, 10.0 (fails) | 10.7 / 5.1 | 469 | 27.93 / 28.90 | 8.44 / 8.46 |
| continuous, trapezoid, middle in t | 2.92, 0.34, 6.58, 0.44, 2.34 (fails) | 9.2 / 4.8 | - | - | - |
| continuous, Simpson, points in t | 1.07, 0.20, 8.52, 0.20, 0.29 (fails) | 10.8 / 4.8 | - | - | - |
| continuous, Simpson, points in phi | 2.45, 0.40, 0.81, 0.14, 0.91 | 3.5 / 1.1 | 606 | 36.62 / 36.75 | 12.46 / 12.48 |
| continuous, trapezoid, middle in phi | 1.63, 0.34, 3.64, 0.41, 1.59 | ~5.1 / 2.4 | 517 | 32.86 / 32.59 | 10.13 / 10.12 |
| Accurate + table | 1.69, 0.25, 4.17, 0.16, 1.53 | (quadrature) | 763 | 36.57 / 39.86 | 10.19 / 10.86 |
| Fast | | | 234 | 17.37 / 17.84 | 5.39 / 5.54 |

(B4's dashes: views it passed, not logged. Phones: `balanced_matrix.sh`, 3 rounds, 1024 lights, every LOD at the
quality via `-fulumaFastFromLod 99/0` or `-fulumaBalancedFromLod 0`, table on; the measured B4 row is from 2 rounds of
`fasttable_matrix.sh`.) Behind and above the light, rays pass close to the lamp, so their 1/d^2 weight bunches near
the apex: points evenly spaced in t miss it, points evenly spaced in the airlight angle phi (s = h tan phi; the middle
tan = (sin0 + sin1) / (cos0 + cos1), one rsqrt per point) don't. Simpson (quarter points) fixes grazing rays' steep
rise from the outer cone but costs as much as Accurate. The trapezoid in phi has no seam and Accurate-like errors at
10-18% (15C) and 1-7% (11T) below Accurate; B4 was 24-28% / 17-22% below.

**Decision (user, 2026-12-04): Balanced is archived.** No measurable gain: side by side (512 x 512, the five views) it
looks like Accurate, apart from a band a few percent dimmer near the apex that shows only in a ratio map, and it costs
about as much. Everything is in `Fuluma/Assets/Archive/SpotLightFastTable/` (a patch against `6df4cc3`, the tests, the
phone script); `LightQuality` is back to `{ Accurate = 0, Fast = 1 }` and the default LODs to all Accurate (user's
pick).

### Spot light profiles (user, 2026-12-04)

Decisions, in the order they were made:
- **`1 - cosOuter` as a half** frees 16 bits in `PackedSpotLightData` (`OneMinusCosOuter`, rounded toward zero; `Spare`
  for the profile index). Plain `cosOuter` as a half rounds a 1 degree half-angle to 0 (the first value below 1 is
  1.79 degrees) and is 0.16 degrees off at 5; `1 - cos` stays within 0.016 degrees everywhere (relative 0.03% above
  0.5 degrees). The pack computes it as `2 sin^2(angle / 2)` and builds the angle scale from the decoded value, so the
  inner cone the shader rebuilds is exact; culling reads the decoded value (`PackedSpotLightData.CosOuter`). Done.
- **`SpotLightProfile : LightProfile`**: a light profile plus an **angular profile** (the penumbra's shape over
  x = 0 at the outer cone to 1 at the inner cone, output clamped to 0-1; **flipped by the user the same day**: the curve
  runs from the inner cone (0) to the outer cone (1), default `(1 - x)^2`, read at 1 - x when its texture row is baked). One asset per spot light; the feature gets a
  **Spot Light Profiles** list; a spot light holds a 16-bit index (0 = the feature's Scattering settings, as point
  lights). A plain `LightProfile` in the list draws with today's `saturate(x)^2` penumbra.
- **Profiled spot lights use the table penumbra** (every profile kind alike: Model, Curve, Raw Table): the inner cone
  from the profile's chord slice exactly, each penumbra part as table differences times the angular profile's mean per
  piece (the archived Balanced estimator, continuous, middle in phi; `Archive/SpotLightFastTable/Balanced.patch.txt`).
  Unprofiled spot lights keep the quadrature. (Asked whether a penumbra can use the tables at all: not exactly, the
  angular falloff depends on the ray against the cone, five or more dimensions; table differences times an angular
  estimate per piece is the way, measured ~5% worst / 2.4% mean with two trapezoid halves, 3.5% / 1.1% with Simpson.)
- **Fast LODs of profiled lights**: measure both, preferably one table difference over the whole segment times the
  angular profile's mean (a baked mean table M(x)); the other candidate is the table penumbra at every LOD.
- **Two-color gradients** on spot lights later (a gradient profile draws monochrome on spot lights until then).
  **Done the same day (user):** see "Two-color spot lights" below.
- **`LinkedFakeLight`** gets a profile index (spot and point Lights alike).
- **Names (user):** `SpotLightProfile` (field `angularProfile`, "Angular Profile"), feature list `spotLightProfiles`
  ("Spot Light Profiles"), `SpotLightData.Profile`, `LinkedFakeLight.profile`, keyword `_FULUMA_SPOT_PROFILE`.
- **Profiled spot lights always draw through the table** with their profile, like point lights (which have no table
  toggle since 2026-12-02); the feature's Spot Light Lookup Table setting keeps choosing only the unprofiled lights'
  inner cone (table or quadrature).

Implementation (2026-12-04):
- **Profiled** = the index names a set entry of the list (0, an empty entry or an index past the list: unprofiled).
  The spot pass holds the chord table while the inner cone table is on **or** some entry is set (`HoldChordTable`), asks
  for the Scattering settings' slice (role 0, inner table on) and the slice of every set profile some light uses (role =
  the index; `LightStore.IsSpotLightProfileUsed`), hashes the asked keys (an edited profile can land on a kept slice),
  and per camera rebuilds the remap (profile index to slice, R16_SFloat, -1: unprofiled or no slice yet, bound keys as
  the point pass) and the **angular table** (RGHalf, 256 texels per chord slice: R = P(x), G = the Fast mean M at
  u = x / (1 + x); rows of the slices its profiles use, rebaked when a profile's `AngularVersion` or the layout changes).
- **Culling**: `PointLightClassJob` became the generic `LightClassJob<TLight>` (`IProfiledLightData`; spot: profiled,
  point: two-color gradient) with `LightClassCounts` / `LightClasses.Key(clipClass, flagged)` (12 classes);
  `ClipClassJob`'s sort and `ClipClassCounts` were removed (its constants and `ClipClass` are `ClipClasses` /
  `ClipClasses.Of`). The spot culler partitions by profile whenever some entry is set; constant-buffer records keep
  "plain" = both classes without boxes. The culling reuse key's pass version is the profiled flags' version.
- **Materials**: per pool and resolution quality x 12 classes; profiled copies add `_FULUMA_SPOT_PROFILE` and keep the
  holder's inner table keyword (unread), so stripping's independent groups keep one profiled variant per feature
  setting. Profiled classes draw only while the table has a texture (`ProfilesDrawing`).
- **Shader**: the vertex stage reads the slice from the remap (`TEXCOORD4.w`; -1 moves the light off screen for the
  frame). Accurate = `FulumaSpotProfiledPiece` (near -> A -> B -> far, A/B the inner cone's ends or the falloff's peak;
  six table and five angular fetches), Fast = `FulumaSpotProfiledOneSample` (two table fetches, one mean fetch);
  every clip class goes through `FulumaSpotPiece`. Stripping group `spotLightProfile` (Automatic keeps the profiled
  variants only when the feature has a set entry).
- **Fast candidates**: `ProfiledFastAsAccurate` (pass and feature, internal) draws profiled Fast LODs with the table
  penumbra, for measurements (`Render_SpotProfile_Fast_BothCandidates`).

**Penumbra estimator, measured (2026-12-04, desktop, 48 x 48 against the brute force; `FULUMA_SPOT_PROFILE_SIMPSON`
switches):** the trapezoid in phi (each half: table difference x the mean of P at its ends) against Simpson in phi (P
also at the quarter points: two more angular fetches per penumbra part, no table fetch).

| View (worst / mean %) | Unprofiled Accurate + table | Profiled, Simpson | Profiled, trapezoid |
|---|---|---|---|
| side g 0 / 0.7 / 0.9 | 2.3/0.4, 1.8/0.4, 2.1/0.6 | 1.5/0.6, 2.6/0.6, 3.4/1.1 | 3.1/1.5, 4.0/2.4, >5 |
| behind and above g 0.7 | 1.1/0.4 | 1.7/0.7 | >5 |
| toward the lamp g 0.7 / 0.9 | 0.2/0.2, 0.2/0.2 | 1.5/0.8, 1.4/1.0 | 1.9/1.0, 0.8/0.3 |
| inside facing the lamp g 0 / 0.8 | 0.3/0.2, 0.3/0.2 | 0.1/0.0, 0.9/0.8 | 2.3/2.3, 0.5/0.2 |
| angular x^0.5 / x / x^4 (three views) | - | 1.9/1.2, 6.0/1.7, 1.4/0.4 | ~13 (x^0.5), ~5, ~6 |
| continuity, worst neighbor step | - | 0.17-2.36 | 0.26-3.68 (fails 3%) |
| DXBC longest path desktop / mobile | 607 / 763 | 522 / 660 | 462 / 570 |

Why profiled is less exact than unprofiled Accurate: Accurate integrates window x phase x angular falloff with 3-point
Gauss-Legendre per segment (the true integrand at each node); the angular profile can't go into the 2D table (it
depends on the ray against the cone), so profiled lights take the table's exact window x phase and estimate P per half
from a few samples weighted by the table difference. Errors grow where P and the 1/d^2 weight both change fast inside one
half (rays near the apex, steep curves). Fast candidates on the same views: A (one table difference x mean) 5.5-37%
mean (inside the cone and facing the lamp worst, like unprofiled Fast), B (the table penumbra) as profiled Accurate.

**Phones (2026-12-04, `Builds/Profiling/spot_profile_matrix.sh`, `Fuluma_profile_{simpson,trapezoid}.apk` from
`BuildAndroidSpotProfilePlayer`):** 1024 static spot lights, 300 occluders, full resolution, inner cone table on, every
light profiled with a plain profile (default penumbra) or none; GPU Mcycles, 3 rounds, thermal 0 throughout.

| | 11T iso | 11T g 0.8 | 15C iso | 15C g 0.8 |
|---|---|---|---|---|
| Accurate, unprofiled (+ inner table) | 10.19 | 10.82 | 36.54 | 39.93 |
| Accurate, profiled Simpson (= Fast candidate B) | 14.13 (+39%) | 14.11 (+30%) | 43.91 (+20%) | 43.67 (+9%) |
| Accurate, profiled trapezoid | 12.34 (+21%) | 12.35 (+14%) | 36.96 (+1%) | 37.11 (-7%) |
| Fast, unprofiled | 5.37 | 5.55 | 17.40 | 17.82 |
| Fast, profiled candidate A | 5.97 (+11%) | 5.97 (+8%) | 18.41 (+6%) | 18.41 (+3%) |

The DXBC count (660 / 570 against 763) underestimates the profiled path on Mali: its texture fetches per pixel (six
table and five angular for the trapezoid, nine angular for Simpson, against two for the unprofiled inner cone) cost
more than the ALU they replace.

**Cutting the texture reads (user's top priority, 2026-12-04; study by a Fable 5.2 agent, Python only:
`docs/dev/Scripts/SpotProfile/`, `spotprof.py` model + reference, `accuracy.py`, `continuity.py`, `pfit.py`, `fast.py`,
`fractions.py`).** The model reproduces the Unity numbers (side g 0.9 Simpson 3.49 / 1.29% vs 3.4 / 1.1%; continuity
trapezoid 3.67% vs 3.68%); the chord table is modeled exact (its ~0.2-0.5% is common to all). Its matrix is harsher than
the tests (5 views x g 0 / 0.7 / 0.9, full 48 x 48): there, from behind and above at g 0, today's Simpson is 18% worst /
4.5% mean and the trapezoid 33 / 9.4% (default x^2; not verified in Unity). Worst / mean % over that matrix:

| Option | Fetches (table + angular) | x^2 | x | sqrt(x) | x^4 | Worst step | ALU (estimate, mobile) |
|---|---|---|---|---|---|---|---|
| Trapezoid (now) | 6 + 5 | 39.6/9.3 | 9.2/3.8 | 16.5/10.8 | 73.8/13.8 | 3.7-9.1% | 570 |
| Simpson (now) | 6 + 9 | 21.3/4.5 | 12.1/3.5 | 3.8/1.5 | 38.9/5.0 | 1.2-2.1% | 660 |
| 1: GL3 per penumbra part, weight in ALU (window x phase proxy) x one table difference, P in ALU | 4 + 0 (3 on misses) | 1.4/0.3 | 0.6/0.2 | 1.0/0.5 | 5.2/0.5 | 0.13-0.48% | ~950 |
| 2: GL3, linear weight from a middle table fetch (no proxy; any radial source) | 6 + 0 | 3.4/0.3 | 4.6/0.5 | 4.5/0.7 | 7.1/1.2 | 0.5-1.1% | ~900 |
| 3: Simpson, P in ALU | 6 + 0 (5 on misses) | as Simpson | | | | as Simpson | ~760 |
| 4: Model profiles only, GL3 of the true integrand, table for the inner cone | 2 + 0 | 1.8/0.3 | 1.2/0.3 | 0.9/0.4 | 5.6/0.5 | 0.05-0.48% | ~900 |
| 5: GL2 instead of GL3 in 1 | 4 + 0 | 8.2/1.5 | 3.5/0.8 | 3.2/1.4 | 14.5/3.8 | 1.0-5.5% | ~870 |
| 6: first-moment table channel (RGBA16F, bake change) | 4 + 0 | 3.4/0.4 | 4.6/0.6 | 4.5/0.7 | 7.3/1.0 | 0.4-1.2% | ~900 |

- **P in ALU:** degree 7 in sqrt(x) (8 coefficients, 2 float4 per slice; x^2 = v^4 exact) fits x^2, x, x^4, sqrt(x)
  exactly and x^0.25 within 4.4; curves with kinks don't fit any small polynomial (~7% max). Coefficients in a per-slice
  constant array read by the fragment with the slice varying (flat varyings don't fit: the general clip variant uses 13
  of GLES's 15 rows).
- **Option 1's weight** needs the window: without it, 89%. Curve profiles need a per-profile radial proxy (degree 3-5
  polynomial in d / range: 0.3-5% worst, 0-1% mean on four curves; the model window as proxy on a mismatched curve:
  17-48% worst); Raw Table profiles have none (option 2 for them, or proxy 1). Phase per profile in ALU.
- **Duplicate fetches:** rays missing the inner cone (A = B) are 38-66% of lit pixels from outside; an empty penumbra
  part 100% from inside the inner cone, 74-80% from behind and above: reuse qA and branch on empty parts (explicit-LOD
  fetches can sit in branches).
- **Gather / packing:** nothing to gain (a gather returns one unfiltered channel; columns differ per fetch).
- **Fast:** one table difference x a weighted GL3 mean of P over the whole piece (2 + 0, no inner-cone branch):
  15/9.8 (x^2) vs today's 51/38; GL5 5.2/2.9.
- **Cost outlook (weak: a fit through the three phone points):** a fetch ~72 ALU units on the 11T, ~23 on the 15C (ALU
  bound; the trapezoid was only +1% there). Predicted 11T / 15C Mcycles: option 3 ~11.5 / ~40, option 1 ~11.8 / ~46,
  option 5 ~11.4 / ~42, option 4 ~10.9 / ~42 (measured unprofiled 10.19 / 36.54, Simpson 14.13 / 43.91).

**Options 1 and 3 built and measured (user's pick, 2026-12-04).** P and the radial proxy as degree 7 polynomials
(`SpotLightProfileFit`, five float4 rows per profile in `_FulumaSpotProfileData`, profile index packed into the slice
varying: slice + 4096 x profile, at most 31 profiled entries), the angular table removed, miss and empty-part branches;
temporary switch `FULUMA_SPOT_PROFILE_SIMPSON` (option 3) in `FulumaSpotLightScattering.hlsl`. Fast = one table
difference x the weighted GL3 mean (both options). Unity tests (worst / mean per pixel):
- Option 1: <= 0.8 / 0.2% in every view and curve, steps <= 0.49%. Option 3: identical to the texture Simpson (the
  polynomial fit loses nothing). Fast weighted GL3: 5.3-14.4 / 3.4-9.1% (candidate A was 12-43 / 5.5-37%).

| GPU Mcycles (11T / 15C), DXBC mobile | Accurate | Fast |
|---|---|---|
| Unprofiled (+ inner table) | 10.19 / 36.6, 763 | 5.38 / 17.4, 234 |
| Profiled, texture trapezoid | 12.34 / 36.96, 570 | - |
| Profiled, texture Simpson | 14.13 / 43.91, 660 | candidate A 5.97 / 18.41, 250 |
| Profiled option 3 (Simpson, P in ALU, 6 table fetches) | 15.2 / 45.9, 766 | weighted GL3 10.77 / 29.4, 436 |
| Profiled option 1 (weighted GL3, 4 table fetches) | 16.21 / 56.9, 894 | weighted GL3 10.77 / 29.4, 436 |

Cutting fetches doesn't pay on these phones: the ALU (polynomials, sqrt and the phase per sample) that replaces the
angular fetches costs more than the fetches did. Option 3 is above the texture Simpson on both phones; option 1 is the
most accurate and the most expensive (+59% / +56% over unprofiled Accurate).

**Rounds 2 and 3 (Fable 5.2, free to change the table data; `docs/dev/Scripts/SpotProfile/round2/`).** Round 2's option
A: each penumbra part integrated in a cone-local variable tau = sqrt(x_peak - x) (x along a ray is exactly
k (C cos(phi - phi0) - cosOuter): no atan / tan, P's argument in two ops), the weight a quadratic pinned by a third table
channel holding the integrand itself (RGBA16F, 256 KB per slice), no radial proxy (Raw Table profiles work), 4 table
fetches; tests' cases 1.4-1.9% worst / 0.3-0.4% mean, steps <= 1.6%. B: the weight's tilt from a middle fetch per part
(6 fetches, no table change); C: both. Round 3 refitted the cost model on the seven phone points: fetches are nearly free
(~2 units on the 11T, ~0.4 on the 15C), ALU and SFU are the cost, and unprofiled Accurate averages far below its
longest path (54% / 73% "effective"): rays missing its inner cone take one segment and no table, while every profiled
design runs two parts plus the table setup. Estimates: A with P from the angular texture ~Simpson's cost (~14.1 / ~42),
A with P as a polynomial ~15.7 / ~47; it predicted option 3 above Simpson, which the phones confirmed (15.2 / 45.9 vs
14.13 / 43.91). Tried and rejected: a miss as one part through the peak (15% seams), P's moments baked per profile (no
gain), a per-part baked mean without a weight (89% worst). **Verdict: nothing found reaches unprofiled Accurate's cycles
on both phones at Simpson's accuracy;** profiled Accurate costs about +15-40% over unprofiled (or accuracy is relaxed).

**Simpson with branches (user's pick, 2026-12-04):** the texture Simpson (P from a 256 x 32 R16_SFloat angular texture,
one row per profile index; switch `FULUMA_SPOT_PROFILE_ANGULAR_TEXTURE`) plus the miss branch (B's fetch only when the ray
hits the inner cone) and the empty-part branch (a penumbra part with no length does nothing). Accuracy as Simpson (all
34 profile tests pass); DXBC 678 mobile (660 without the branches). Phones, 3 rounds, thermal 0:

| GPU Mcycles | 11T iso / g 0.8 | 15C iso / g 0.8 |
|---|---|---|
| Unprofiled Accurate | 10.18 / 10.86 | 36.49 / 39.99 |
| Profiled Simpson + branches | **12.72 / 12.74 (+25% / +17%)** | **41.91 / 41.83 (+15% / +5%)** |
| (Profiled Simpson without branches) | 14.13 / 14.11 | 43.91 / 43.67 |
| Unprofiled Fast | 5.39 / 5.55 | 17.43 / 17.81 |
| Profiled Fast, weighted GL3 with P from the texture | 10.32 / 10.30 | 27.30 / 27.31 |

**Kept (user, 2026-12-04): profiled Accurate = Simpson with the branches, P from the angular texture** (RG16F, 256
texels per row: R = P, G = Fast candidate A's mean M). Profile index 0 stays the default (unprofiled, the
feature's settings). Profiled Fast keeps both candidates behind the temporary switch `FULUMA_SPOT_PROFILE_FAST_WEIGHTED`
(defined: weighted GL3, needs `_FulumaSpotProfileData`'s radial proxy and phase, three RGBA32F texels per row, loaded;
else candidate A) until per-device overrides exist (Backlog). **No limit on the profile count (user, 2026-12-04):** both
textures have a row per chord table slice (a slice belongs to one profile), as many rows as the table has slices; the
fragment reads them with the slice it already has. (A first version keyed them by profile index in a fixed 32-row
texture and uniform array, with the index packed into the slice varying: 31 profiled entries at most.) Option 1, option 3 and the polynomial fit of P are archived in
`Fuluma/Assets/Archive/SpotLightProfileEstimators/`.

### Two-color spot lights (user, 2026-12-04)

Profiled spot lights whose profile has a two-color gradient draw like point lights: the culling flag per profile index
becomes three-valued (`LightClasses`: 0 unprofiled, `Profiled`, `ProfiledTwoColor`; point lights keep 0 / 1, the shared
`LightClassJob` reads the byte), spot materials per pool quality x 6 clip classes x 3, one keyword group
`_ _FULUMA_SPOT_PROFILE _FULUMA_SPOT_PROFILE_2COLOR` (2COLOR defines `_FULUMA_SPOT_PROFILE` too). The spot pass holds the
shared gradient table with the chord table (same rows and sqrt columns as the point lights', so slices are shared) and
asks for a gradient slice per colored profile some light uses; the profile data row (per chord slice, RGBA32F) gains the
core color with the gradient slice and the edge color (white for monochrome). The vertex stage folds both colors into the
radiance (one more flat row, `TEXCOORD12`: 14 of GLES's 15 at most); every profiled table read also reads the gradient
table at the same coordinates, every difference is a pair (`FULUMA_SPOT_VALUE`), and the glow is
core * x + (edge - core) * y, so each channel gets the monochrome estimate of its own integral (Accurate, both Fast
candidates, every clip piece path).

Tests (`SpotLightColorProfileTests`): per channel against a brute force (g 0 / 0.7 default penumbra, g 0.5 linear):
worst 1.5-2.2%, mean 0.22-0.36%; Blend 1 equals the edge-tinted monochrome light within 0.15% (Accurate and Fast); a keep
box and a mixed scene (unprofiled + monochrome + colored) identical. Phones (`spot_profile_matrix.sh`, `ONLY=colored`,
1024 lights, 3 rounds, thermal 0), GPU Mcycles 11T / 15C:

| | Accurate iso | Accurate g 0.8 | Fast iso |
|---|---|---|---|
| Profiled monochrome | 12.66 / 41.60 | 12.66 / 41.70 | 10.25 / 28.14 |
| Profiled two-color | 14.82 / 46.22 (+17% / +11%) | 14.81 / 46.52 | 10.89 / 29.09 (+6% / +3%) |

(Unprofiled Accurate: 10.18 / 36.49.) Above the round-3 cost model's +5-10%: the doubled table reads cost more than its
per-fetch estimate.

**Gradient at the part ends only (user, 2026-12-04; temporary switch `FULUMA_SPOT_GRADIENT_AT_PART_ENDS`, defined):**
Accurate reads the gradient table only at the penumbra parts' ends; each part's two Simpson halves take the part's
gradient-to-chord ratio (its mean blend), so the middle reads the chord table alone (12 -> 10 table reads). Phones
(`color_ab.sh`, 3 interleaved rounds, A = every read, B = part ends; GPU Mcycles):

| | 11T A -> B | 15C A -> B |
|---|---|---|
| Two-color iso | 14.87 -> 14.05 (-5.5%) | 46.54 -> 44.66 (-4.0%) |
| Two-color g 0.8 | 14.79 -> 14.04 (-5.1%) | 46.55 -> 44.72 (-3.9%) |
| Mono profiled (same shader in both) | 12.69 -> 12.57 | 41.54 -> 40.79 |

Against mono in the same APK (B always ran second): -4.6% (11T), -2.2% (15C); the colored overhead +17% -> +12% (11T),
+12% -> +9.5% (15C). Only the core/edge mix loses accuracy (brute force per channel, worst / mean): g 0 x^2 1.6 / 0.35%
-> 2.3 / 0.53%, g 0.7 x^2 2.2 / 0.36% -> 4.4 / 0.64%, g 0.5 x 1.5 / 0.22% -> 2.7 / 0.41%. Next candidate: one RGBA16F
table for colored profiles (one fetch per read, no accuracy loss).

**One RGBA16F read, prototype (user, 2026-12-04; `FULUMA_PROTOTYPE_RGBA_TABLE`, `ColoredTablePrototype.cs`, the bake
shader's PrototypeCombine pass):** an RGBA16F render texture array the chord table's size, indexed by chord slice, whose
colored profiles' slices hold the chord table (RG) and the profile's gradient slice (BA), copied by immediate blits for
240 frames after each binding (GPU bakes land in the graph after them; the measured frames have no copies). Colored
point and spot variants read it once per table read (spot Accurate at every Simpson read again, no part-ends ratio).
Pictures equal to the two-table build (mean abs pixel difference 0.00-0.11 of 255, as between two runs of one build);
render tests pass with CPU baking (GPU baking: the one-render tests see the copy before the bake). A first try with a
synthetic ramp (every row equal) measured point -8.1% on the 11T: data that compresses well flatters the fetch, so
measure with real data. Phones (`Builds/Profiling/rgba_ab.sh`, 3 interleaved rounds, 1024 lights, thermal 0, GPU
Mcycles; "two tables" = the shipped variants, spot with the gradient at part ends):

| | 11T two tables -> RGBA | 15C two tables -> RGBA |
|---|---|---|
| Point colored (g 0.8, LODs) | 20.23 -> 18.94 (-6.4%) | 62.99 -> 58.22 (-7.6%) |
| Point mono (same shader) | 16.45 / 16.46 | 51.65 / 51.76 |
| Spot Accurate colored (iso) | 14.01 -> 13.47 (-3.9%) | 45.22 -> 43.66 (-3.4%) |
| Spot mono (same shader) | 12.56 / 12.59 | 41.02 / 41.00 |

Colored overhead over mono: point +23% -> +15% (11T), +22% -> +12.5% (15C); spot +11.5% -> +7% (11T), +10% -> +6.5% (15C),
with the full Simpson accuracy back (the part-ends ratio no longer needed).

### Colored table (user, 2026-12-04): `LookupTableKind.PointColored`

The prototype paid on both phones, so the gradient table became an RGBA16F **colored table**: one slice per colored
profile holding the chord integral's two sides (RG) and the Blend-weighted ones (BA), baked together, and no chord
slice for that profile. The separate gradient table, the part-ends switch and the prototype are gone.

- **Format support:** RGBA16F is core and filterable on OpenGL ES 3.0 / WebGL 2, like RG16F; rendering into it needs the
  same half-float color-buffer extension before GLES 3.2; GLES 3.1 image stores take `rgba16f` (not `rg16f`). Where
  documented (Mali Bifrost/Valhall, PowerVR) a 64-bit texel filters at half rate, the same filter work as two 32-bit
  fetches; Adreno is undocumented (research 2026-12-04, `~/.claude/docs/mobile-texture-sampling.md`).
- **Bakes:** compute kernel `BakeColored` (`#pragma kernel BakeColored FULUMA_BAKE_COLORED`: float2 sums, float4 store),
  raster keyword `FULUMA_BAKE_COLORED` on the colored holder's material (segments target RG32F, cumulative and resample
  passes float4), CPU: the two halves baked apart then interleaved (`PointLightColoredInterleaveJob`), raw tables: both
  textures resampled. The curves texture has two rows per colored slice (the chord's radial weight, the composed Blend
  weight, `PointLightChordSlice.SampleGradientCurve`). A colored slice is resampled only with both raw tables.
- **Passes:** colored profiles request a colored slice only; the remap points them at it (point lights: the slice;
  spot lights: a data row `ColoredRowOffset + slice`, the colored variant subtracting `_FulumaSpotProfileParams.z`).
  The point pass draws while either table has a texture (with every light colored the chord table is empty; the
  colored table then stands in for the chord binding, whose draws all skip).
- **Phones** (`Builds/Profiling/rgba_ab.sh`, `VARIANTS="off real"`, 3 interleaved rounds, 1024 lights, thermal 0, GPU
  Mcycles; pictures equal to the two-table build, mean abs pixel difference 0.000-0.003):

| | 11T two tables -> colored | 15C two tables -> colored |
|---|---|---|
| Point colored (g 0.8, LODs) | 20.23 -> 18.94 (-6.4%) | 63.93 -> 58.43 (-8.6%) |
| Spot Accurate colored (iso) | 13.94 -> 13.39 (-3.9%) | 44.90 -> 43.65 (-2.8%, 2 rounds) |
| Mono (unchanged) | 16.45 / 16.42, 12.55 / 12.60 | 51.79 / 51.72, 41.09 / 41.11 |

- **Half-precision table samplers (tried 2026-12-04, dropped):** declaring the chord, colored and angular tables
  `TEXTURE2D_ARRAY_HALF` / `TEXTURE2D_HALF` (medium-precision samplers on Vulkan/GLES/Metal; Arm notes that
  highp samplers can halve the filter rate on wide formats) changed no picture and cost slightly more, every round
  consistent (`half_ab.sh`, 3 rounds, GPU Mcycles float -> half): 15C point mono +1.9%, colored +0.8%, spot mono +0.4%,
  colored +3.0%; 11T +1.5%, +0.2%, +0.6%, +1.4%. The tables stay float samplers.
- **Measuring pitfall found here:** two phones measured at once on one adb server got contaminated logs (`logcat -c`
  didn't clear, a run's stats were an earlier launch's). `android_run.sh` now keeps only the run's own launch and marks a
  mismatch (`gpu_metric.sh` prints "bad"); run one phone at a time.
- **Adreno 618** (Poco X3, Vulkan, FrameTimingManager GPU ms, battery 15-17%, run alone, thermal 0; the metric moves
  +-5-7% between builds on unchanged paths, so effects under ~5% are invisible): colored point 41.67 -> 40.75 ms (-2%),
  colored spot 39.59 -> 37.26 ms (-6%, but unprofiled spot moved -4% too), unprofiled point 38.50 -> 41.30 (+7%, noise).
  No sign of a 64-bit-texel penalty on Adreno. Light model keywords on the same phone (old constants -> vertex padding):
  point 40.31 -> 41.78 ms (+3.6%), spot iso 32.62 -> 31.94, HG 33.52 -> 32.49: within its noise.
- **OpenGL ES 3.2** (15C, `Fuluma_rgba_gles.apk`, same scene and resolution as the Vulkan rows, 1 round, GPU Mcycles):
  point mono 57.63, colored 66.18 (+14.8%; Vulkan +13.0%), spot mono 44.03, colored 46.66 (+6.0%; Vulkan +6.2%).
  GLES costs 7-13% more than Vulkan on every row, colored or not, so the colored table costs the same on both APIs.
  Pictures equal to Vulkan's (mean abs pixel difference 0.002 for points; for spots only the stats overlay's text column
  differs). Both tables bake by GPU raster there, the colored one too (rebuilt with the overlay printing both tables'
  bake paths; it had read only the chord table, whose type echoes the request while it has no texture): the chord
  kernel stores `rg16f`, which GLES 3.1 image stores lack, and `BakeColored` is reported unsupported as well although
  `rgba16f` stores exist (cause not checked; the bake runs once). A second round with that build: 57.92 / 66.26 /
  43.93 / 46.64.
- **WebGL 2** (`Builds/Profiling/WebGL_lut`, 6000.7.0b4, Chromium in the app's browser pane, WebGL 2.0 / GLES 3.0
  context, constant-buffer path): colored point lights (g 0.8, LODs, 394 of 1024 drawn) and Accurate two-color spot lights
  (358 drawn) render without errors. No GPU timing there (FrameTimingManager unsupported). With `-fulumaOccluders` the
  player halts: URP Simple Lit (the occluders' material) fails to compile (`'readonly' : Illegal use of reserved word`,
  a storage-buffer variant) and the SRP batcher then reads out of bounds; the 2026-12-02 build does the same, so it is
  not from the tables.

### Not done / open

- Step 4 of section 7: the composite response LUT (light buffer only; nothing built yet).
- Step 3 of section 7 (spot tables) is done (checked 2026-12-04): angular profile P and Fast mean M (per-slice angular
  texture, `31fa3f1`), radial profile through the chord table (profiled spot lights), the exact-radial Fast for profiled
  lights (table difference x mean of P; for unprofiled lights it became Balanced, archived), phase from the chord table
  (no 1D phase table needed), two-color spot lights (`be90eff`, `96c0419`). Left from it: the temporary switch
  `FULUMA_SPOT_PROFILE_FAST_WEIGHTED` (weighted mean vs candidate A), until per-device overrides (Backlog).
- From step 2 / section 2: a custom phase curve over cos (`LightProfile` has only the Model's anisotropy).
- RGB tables beyond the two-color gradient; a tool baking raw tables into project textures.
- The 15C's +6% from the profiles work: re-measure now that the slice varying is packed.
- The point-lamp resolution limit above; Metal was compiled, not run.
- A cheaper mode for far LODs (the kept Quality field) that removes work, e.g. a 1D whole-chord table for uncut rays.
  A smaller table alone was measured and dropped (below).
