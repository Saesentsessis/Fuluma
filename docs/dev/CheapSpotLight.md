# Cheap spot light variant: one sample per pixel (investigation, 2026-11-30)

The user reopened GPU optimization after 0.3.0 for one question: what is the cheapest spot light that still looks
acceptable, close to the cost of a bare Fresnel rim plus 15-20 multiplies? That is about what the Asset Store asset
"FakeLight - Light Beam & Point Light" (anthonyc) costs. The asset was only a cost and look yardstick: none of its code,
shaders or art was looked at or copied (its inspector, shared by the user, is discussed in section 6).

> [!NOTE]
> **The `LEAN` prototype shipped** as `SpotLightQuality.Fast` (section 11). The prototypes were dev-project code
> (`Fuluma/Assets/DevTools/CheapSpotLight/`, commit `5c22651`) and were removed after that: the rejected fragment programs
> are archived in `Fuluma/Assets/Archive/SpotLightSampling/` (section 12). Tool names in sections 4-7 refer to them.

Measured:
- static cost;
- accuracy against the brute-force integral;
- desktop GPU time;
- Mali GPU cycles on the 15C (G52) and 11T (G77), section 4;
- discard on desktop and on both phones (section 7).

Decisions: section 10 (user, 2026-11-30).

## 1. Summary

- **One sample per pixel works without seams** if two things change from the archived one-sample shader:
  - the whole in-volume part of the ray is one segment (no split at the inner cone, so nothing switches between
    neighbouring pixels);
  - the angular falloff is averaged over the chord in closed form (A(x), section 3) instead of being read at one point.
    That point reading made the old shader +60% too bright.
- **Cheapest prototype: `LEAN`**:
  - Cost: 142 DXBC instructions, longest path 153 modelled operations, against 505 / 496 for the default
    (3.2× cheaper statically).
  - GPU: **−50%** in the overlapping-lights benchmark (0.77 vs 1.54 ms), −36% behind a wall.
  - Accuracy: 3–5% mean error from outside the cone. From inside the cone it is a smooth 23–40% too dim.
- **`MIXED`** (`LEAN` outside, a one-segment 3-point quadrature in the camera-inside pass):
  - Cost: −48% GPU.
  - Accuracy: 1% from inside the cone too.
  - Caveat: an expected ~12% brightness jump when the culler moves a light between the two passes (section 5; inferred
    from the per-view errors, not yet seen in motion).
- **On this desktop GPU the Fresnel target can't buy much more.** A fragment program that does nothing (`FLOOR`) still
  costs 0.71 ms of the default's 1.54 ms in the overlapping benchmark: rasterizing and additively blending ~64 lights of
  overdraw into an RGBA16F target.
  - `LEAN` is 9% above that floor and `MIXED` 13%.
  - A ~30-instruction Fresnel-class shader would land in between: at most ~8% faster than `LEAN` here.
- **Phones do differ.** In the stress scene (1024 lights, 433 drawn, 300 occluders):
  - `LEAN` takes **−55% GPU cycles on the 15C and −47% on the 11T** at full resolution.
  - Through the 0.5 light buffer it takes −33% and −21%.
  - On the 15C, `LEAN` (17.7 Mcycles) is still 2× the empty fragment program (8.3). Unlike desktop, shading stays a
    large share on Mali, so a Fresnel-class shader would still have room there: at most ~9 of the 17.7 Mcycles, as an
    upper bound.
  - `MIXED` costs the same as `LEAN` in this scene: almost no lights use the camera-inside pass.
- **Discard** (the user's alpha-clip idea): within the noise on desktop and on both phones (exact and threshold, ±1–5%).
  The early bound costs +6…+21%. Section 7 explains why. **Decided (user, 2026-11-30): keep the exact discard (glow
  exactly 0), remove the early bound and the threshold.**
- **Recommendation (section 9; decisions in section 10):**
  - Offer a "Fast" quality built on `LEAN` as a feature setting (keyword + Automatic stripping rule). Lights with clip
    boxes stay on the accurate shader.
  - Decide `LEAN` vs `MIXED` after testing `MIXED`'s pass-switch jump in motion: the phones show no cost difference
    between them in the stress scene.
  - Don't pursue the Fresnel class as a Fuluma variant. It is a different, non-integrating model (section 6). On desktop
    it would gain little over `LEAN`; on Mali it could gain up to about half, so it is the user's call whether that is
    worth a non-physical mode.

## 2. What the default pays for

Fragment program, pass 1 (outside), default variant, D3D11 DXBC, `dxbc_cost.py`. "Ops" are scalar operations; the desktop
and mobile figures are modelled cycles per warp (`docs/dev/ShaderInspection.md` section 10). Each row comes from removing
one part (the prototypes in section 4); the longest path includes the orthographic branches.

| Removed | What it was | Desktop model, longest path |
|---|---|---|
| Inner cone + 2 more segments | a second capped-cone intersection, up to 3 segments instead of 1 | 496 → 266 (`ONE_SEGMENT`) |
| 3-point quadrature → 1 sample | `tan` + 2 samples, replaced by the profile factor A(x) | 266 → 234 (`ONE_SAMPLE`) |
| Exact capped-cone intersection → proxy ends | validity tests of 4 roots (nappe, height range), cap roots | 234 → 177 (`PROXY_ENDS`) |
| Per-light terms per pixel, general `atan2` | 2 dot products moved to the vertex stage, an `atan2` for y ≥ 0 | 177 → 153 (`LEAN`) |

What `LEAN` still pays for, roughly (read off its listing): ray setup ~15 ops, cone roots + range sphere ~30, scene depth ~10,
airlight angle (`atan2` + 2 `rsqrt` + the midpoint) ~35, the sample (window, angular argument, A(x)) ~35, the rest
(early outs, output) ~25. The perspective-only path is ~5% shorter (148).

## 3. The one-sample model

Today the ray is split at the inner cone into up to 3 segments, and each is integrated with 3-point Gauss-Legendre in the
airlight angle φ (u = tan φ = (t − t_closest) / H, H² = h² + ε²). The cheap model keeps the same light model (inverse
square × range window × angular falloff, isotropic, clipped at the scene depth). It integrates the whole in-volume part
of the ray **[near, far]** as **one** segment with one sample:

```
glow = range / (4 pi) · (1 / H) · Δφ · window(d_mid)² · A(x_mid)
Δφ  = atan2(u1 − u0, 1 + u0 u1)          the inverse-square integral in closed form (exact)
mid = the φ midpoint: tan φ_mid = (u0 c0 + u1 c1) / (c0 + c1),  c = 1 / sqrt(1 + u²)   (no trig)
x   = (cos θ_mid − cosOuter) · angleScale   the angular falloff's argument, unclamped
A(x) = mean of saturate(x (1 − w²))² over w in [0, 1]
     = 8/15 x²                                                 for x ≤ 1
     = w1 + x² (8/15 − w1 + 2/3 w1³ − 1/5 w1⁵),  w1 = sqrt(1 − 1/x)   for x > 1
```

A(x) is continuous and branch-free in HLSL (`FulumaCheapProfile`: 1 `sqrt`, 1 `rcp`, ~10 ALU).

- **Δφ / H** carries the inverse-square falloff exactly, which keeps the lamp's hot core right from every side.
  - Dropping it (one sample at the middle of the ray, times its length): 72–80% off from inside and along the beam (Python
    model).
  - It is the one term the Fresnel class can't afford.
- **A(x)** is the new part.
  - The angular falloff read at the midpoint alone (the archived shader's way) is +62…66% too bright on every view: the
    falloff peaks mid-chord and reaches 0 at both ends.
  - A(x) is its mean over the chord, assuming the argument is a parabola along the chord with both ends at 0 (true for a
    chord across the cone; the clamp at the inner cone is included).
  - It is wrong where an end of the ray lies *inside* the cone:
    - the camera inside it (a one-sided chord: −23%);
    - the scene depth cutting the beam (up to −33% just in front of the cut);
    - the range cap (front views, ~5%).
- **No inner cone and no split:** nothing structural changes between neighbouring pixels, so there are no seams. The
  archived cheap shader's lines and seams came from one sample per *split* segment.
- **Camera inside the cone:** the inside pass starts the ray at t = 0 when the vertex stage's "camera inside the outer
  cone" flag is set, as today.
- **Occlusion:** as today, `far = min(far, tScene)`, and the pixel leaves early when the scene is in front of `near`.

The ends of the ray:
- `ONE_SAMPLE` uses today's exact capped-cone intersection (outer cone only).
- `PROXY_ENDS` / `LEAN` take one end from the proxy fragment itself: the front face is the entry in the outside pass, the
  back face is the exit in the inside pass.
  - The other end comes from the cone's two roots (one `sqrt`, no validity tests) and the range sphere's far root:
    a < 0 (the ray is shallower than the cone's surface) → far = r2; a > 0 → far = r1 if it lies ahead, else the sphere.
  - The proxy encloses the cone, so these ends are slightly wide at the silhouette, where A(x) is 0 anyway.
  - Same accuracy as the exact intersection in the render test (section 5).

Rejected on the way (Python model, then HLSL):
- `ONE_SAMPLE_ENDS`: an end-aware profile, a quadratic through the falloff at both ends and the middle, used where the
  camera is inside or the depth cuts the ray.
  - It fixes those cases (inside 8.5%, wall 2%).
  - It switches models where the depth cut meets the range cap, which is a visible curved seam (floor view).
- A polynomial `atan`: same accuracy as the built-in (kept in `LEAN` as the cheaper y ≥ 0 form).
- A t-midpoint sample: see Δφ above.

## 4. Options measured: cost

- **Static:** `CheapSpotLightDump` → `fxc -dumpbin` → `dxbc_cost.py`; pass 1 unless noted.
- **GPU:** the 1024² benchmarks of `ShaderInspection.md` section 8 (64 overlapping lights around the camera; 64 lights
  behind a wall), RTX 3060, D3D12. 4 interleaved rounds × 3 runs, median of 12. Runs repeat within ~5%; "behind wall" is
  noisy (its spread is ±30%).

| Option | Drops (vs the row above it) | DXBC instr. | Longest ALU / SFU | Desktop / mobile model | GPU overlapping | GPU behind wall |
|---|---|---|---|---|---|---|
| Current default | – | 505 | 456 / 40 | 496 / 616 | 1.539 ms | 0.267 ms |
| `ONE_SEGMENT` | inner cone, split | 235 | 247 / 19 | 266 / 323 | 1.176 (−24%) | 0.231 |
| `ONE_SAMPLE` | quadrature | 226 | 220 / 14 | 234 / 276 | 1.020 (−34%) | 0.208 |
| `ONE_SAMPLE_ENDS` | (end-aware profile, rejected) | 257 | 248 / 14 | 262 / 304 | 1.038 (−33%) | 0.221 |
| `PROXY_ENDS` | exact intersection | 153 | 162 / 15 | 177 / 222 | 0.861 (−44%) | 0.174 |
| **`LEAN`** | per-pixel light terms, general `atan2` | **142** | **139 / 14** | **153 / 195** | **0.773 (−50%)** | **0.172** |
| `MIXED` | `LEAN` outside; inside pass: | 142 / 169 | 139 / 14; 184 / 19 | 153 / 195; 203 / 260 | 0.804 (−48%) | 0.181 |
| `FLOOR` (returns a constant) | everything | 3 | 4 / 0 | 4 / 4 | 0.710 (−54%) | 0.169 |
| Target: Fresnel rim + ~20 multiplies | – | 30 | 45 / 8 (+1 load) | 64 / 77 | (between `FLOOR` and `LEAN`) | – |
| Bare Fresnel rim | – | 14 | 24 / 4 | 32 / 40 | – | – |

- `LEAN`'s inside pass is 153 instructions (164 desktop model).
- **`LEAN` as it stands now** (after the coarse-LOD entry fix, section 8, and the kept exact discard, section 7): 157 DXBC
  instructions, longest path 153 ALU / 14 SFU, desktop / mobile model 167 / 209 (+14 over the measured version). The
  default shader with the exact discard: 499 / 619 (+3).
- The vertex stage is unchanged: `LEAN` adds two dot products and drops the inner-cone flag, 268 vs 278.
- The target rows are a yardstick written from scratch (`target.hlsl`, section 6): normalize the normal and the view
  vector, `pow(saturate(n·v), p)`, then a falloff along the beam, a soft depth fade (one depth load) and a camera fade.
- **Reading the GPU column:**
  - Of the default's 1.54 ms, 0.71 ms is fixed: rasterization, depth test, additive RGBA16F blending of the overdraw, and
    the vertex stage. No fragment program removes it.
  - The fragment work proper drops from ~0.83 ms (default) to ~0.06 ms (`LEAN`): the GPU now hides most of `LEAN`'s ALU
    behind blending.
  - The static 3.2× is therefore not what desktop shows. Phones (ALU-bound, on-chip blending) show more of it (below).
- Fewer fragments (the light buffer, LODs, culling) is the lever beyond this, not cheaper ones.

**Phones** (2026-11-30):
- Setup: Vulkan development player with the prototype shader (`-fulumaCheapPrototype <keyword>` swaps the feature's
  shader at start). Stress scene: 1024 frozen static lights (433 drawn), 300 occluders, MSAA off. The feature defaults
  are pinned as in the 2026-11-23 matrix (`Builds/Profiling/cheap_matrix.sh`).
- Metric: Mali GPU active Mcycles per frame, mean of 3 interleaved rounds of 22 s. Rounds agreed within 1%; thermal
  status 0 throughout.

| Mcycles / frame | Default | `LEAN` | `MIXED` | `FLOOR` (empty fragment) |
|---|---|---|---|---|
| 15C (Mali-G52), full resolution | 39.3 | **17.7 (−55%)** | 17.9 (−55%) | 8.3 (−79%) |
| 15C, light buffer 0.5 | 18.7 | **12.6 (−33%)** | 12.6 | 10.1 (−46%) |
| 11T (Mali-G77), full resolution | 9.0 | **4.8 (−47%)** | 4.8 | 2.8 (−68%) |
| 11T, light buffer 0.5 | 5.0 | **3.9 (−21%)** | 3.9 | 3.4 (−31%) |

- The default matches the 2026-11-23 matrix (39.0 / 9.0 at full resolution).
- On Mali the fragment program is a much larger share than on desktop:
  - At full resolution `LEAN` is still 2.1× (15C) and 1.7× (11T) the empty fragment program; on desktop it was 1.1×.
  - So a cheaper shader would still pay off on phones. The ~30-instruction Fresnel class could approach the floor:
    at most −9 Mcycles of the 15C's 17.7, as an upper bound.
- Through the light buffer the fixed cost of the buffer (downsample, composite) dominates, so the shader saves less.
- `MIXED` = `LEAN` here: almost all lights are outside-pass lights in this scene. A scene with the camera among many
  lights would separate them.
- Screenshots of every run were checked:
  - every non-floor run shows the lights, about as bright as the default;
  - the `FLOOR` runs show none, as intended;
  - one 15C screencap came back empty (an adb hiccup); its log shows the right command line, the prototype and 20
    counter samples, so its numbers stand.
- These runs used `LEAN` before the coarse-LOD entry fix (section 8). The fix adds a few ops (not re-costed yet); the discard APK has it.

## 5. Options measured: accuracy and look

Render test (`CheapSpotLightPrototypeTests`):
- each view rendered at 96² through the project's URP renderer;
- compared per pixel with a brute-force integral (12000 steps per ray, clipped at the occluder) over the pixels above
  2% of the peak;
- relative error: mean (p95).

Views:
- the four of `Render_MatchesBruteForceIntegral`;
- a light facing the camera;
- a narrow cone (8°/4°) and a wide one (150°/100°);
- a wall cutting the beam;
- the camera inside the cone above a floor;
- an orthographic side view.

Light: range 8, 60°/30° (a wide penumbra, the hard case for A(x)).

| View | Current | `ONE_SEGMENT` | `ONE_SAMPLE` | `ONE_SAMPLE_ENDS` | `LEAN` (= `PROXY_ENDS` ±0.2) | `MIXED` |
|---|---|---|---|---|---|---|
| side | 0.2% (0.4) | 8.6% (13.7) | 2.8% (7.7) | 2.8% (7.7) | 3.4% (8.1) | 3.4% (8.1) |
| along the beam | 0.5% (1.4) | 3.4% (11.3) | 4.6% (11.6) | 4.6% (11.6) | 4.6% (11.5) | 4.6% (11.5) |
| camera inside the cone | 0.4% (0.8) | 1.2% (1.9) | 23.2% (24.8) | 8.5% (9.6) | 23.2% (24.8) | **1.2% (1.9)** |
| far, zoomed | 0.2% (0.5) | 8.5% (13.7) | 2.8% (7.4) | 2.8% (7.4) | 3.3% (7.7) | 3.3% (7.7) |
| facing the camera | 0.5% (0.6) | 6.5% (8.7) | 4.9% (13.3) | 4.9% (13.3) | 5.0% (13.2) | 5.0% (13.2) |
| narrow 8°/4° | 0.2% (0.4) | 7.3% (13.6) | 0.1% (0.4) | 0.1% (0.4) | 0.4% (1.3) | 0.4% (1.3) |
| wide 150°/100° (camera inside) | 0.2% (0.7) | 2.5% (5.2) | 6.6% (20.0) | 12.4% (16.4) | 6.6% (20.0) | 2.5% (5.2) |
| wall cuts the beam | 0.2% (0.4) | 5.8% (13.6) | 11.3% (33.1) | 2.0% (6.7) | 11.7% (33.1) | 11.7% (33.1) |
| inside, above a floor | 0.3% (0.8) | 0.6% (1.1) | 39.8% (56.2) | 9.3% (15.1) | 39.9% (56.6) | **0.6% (1.1)** |
| orthographic (inside pass) | 0.2% (0.3) | 8.8% (13.7) | 2.5% (6.2) | 2.5% (6.2) | 3.0% (6.5) | 8.9% (13.9) |

Total glow (sum over the image) vs brute force:
- `LEAN`: +3% (side), −2% (along), −23% (inside), −37% (inside, floor), −6% (wall).
- `ONE_SEGMENT`: −9% from outside, −1% from inside.

What it looks like (contact sheet in the shared notes folder, section 11):
- **No seams, lines or holes in any prototype except `ONE_SAMPLE_ENDS`.** Shape, the hot core near the lamp, soft edges
  and occlusion are kept everywhere.
- The one-sample errors are **smooth, low-frequency intensity differences**:
  - the penumbra a little brighter seen from the side;
  - from inside the cone the whole glow evenly dimmer, with a faint arc where the range cap crosses the view (floor view);
  - in front of a wall, the glow just before the cut weaker.
- `ONE_SEGMENT` is the opposite trade:
  - excellent from inside (rays starting inside see a smooth integrand);
  - a uniform −9% from outside (the inner cone's kink sits inside its one 3-point segment);
  - and it costs more.
- **`MIXED`'s catch:** the inside pass also draws lights the camera is *near* but outside of (the culler's padded test).
  For those, the one-segment math is −9% where `LEAN` was +3%, so a light should change brightness by ~12% in the frame
  it moves between passes. The orthographic row shows the inside-pass number. Inferred from these errors; not yet
  observed with a moving camera.
  - `LEAN` uses one formula in both passes, so it is continuous everywhere.
  - Possible fix, not tried: switch to the segment only on the vertex stage's camera-inside-cone flag. That moves the
    switch to the moment the camera enters the cone, where both estimates are closer (unmeasured).

## 6. The Fresnel-class approach (the target cost)

The yardstick asset's inspector (screenshot from the user) lists:
- Inherit from Light, Intensity Multiplier, Range Multiplier;
- Side Softness, Distance Attenuation, Cone Sharpness, Tip Radius;
- Front / Rear Glare Intensity;
- positional / rotational offset;
- animated Fog and Noise (tiling, speed, intensity);
- Camera Fade and Geometry Fade.

That is the vocabulary of a **surface shader on a beam mesh**:
- a rim term (side softness, cone sharpness);
- a falloff along the beam (distance attenuation, tip radius);
- a glare toward the lamp;
- a soft depth fade where the mesh meets geometry (geometry fade);
- a fade when the camera gets close.

Each is a few multiplies, which is where "Fresnel + 15-20 multiplies" comes from. This is inferred from the setting
names and the cost; the asset's shaders were not looked at.

What Fuluma would give up to get there. None of it fits in ~30 more operations: the airlight `atan` and the cone's roots
alone are ~60.

| Fuluma (any option above) | Surface beam |
|---|---|
| Glow integrated along the ray: right from every viewpoint, including inside the cone | Right from the side; inside the cone there is no volume to integrate, hence a camera fade |
| Inverse-square core: the lamp's hot spot is right whichever way a ray passes it | Tip radius + glare stand in for it |
| Occlusion at the exact scene depth inside the volume (a pillar in the beam cuts the glow behind it) | Soft fade where the mesh surface meets geometry; an object inside the beam doesn't cut the glow behind it |
| Physical parameters (inner/outer angle, range, intensity) and the brute-force tests | Artistic parameters; no reference to test against |

Yardsticks measured (`target.hlsl`, written from scratch for this comparison):

```hlsl
float4 Bare(Varyings input) : SV_Target   // 14 DXBC instructions, 24 ALU + 4 SFU
{
    float3 n = normalize(input.normalWS);
    float3 v = normalize(_CameraPosition - input.positionWS);
    return _Color * pow(saturate(abs(dot(n, v))), _Power);
}
// Target: the same + falloff along the beam + soft depth fade (1 load) + camera fade: 30 instructions, 45 ALU + 8 SFU.
```

A Fuluma surface mode would be possible: the proxy has the cone's shape, the rim could come from the proxy's normal, and
scene depth would give the soft fade. It would share almost nothing with the analytical model, though, and on desktop it
would gain at most ~8% over `LEAN` (section 4). It was not prototyped; it would be its own design (section 10).

## 7. Discard (alpha clip) of faint or empty light pixels

The user's suggestion: discard light fragments below a threshold (e.g. 0.5/255), so they skip the blend.

Prototype as measured:
- a second global keyword set in the prototype shader, wrapped around any fragment program (default or `LEAN`);
- `_FulumaDiscardThreshold`, a global float compared per channel (the brightest one: a luminance test would cut visible
  blue lights);
- the stress test switches `-fulumaCheapDiscard` / `-fulumaCheapDiscardThreshold`, and `discard_matrix.sh`.

After the decision below, the threshold and the bound were removed with their keywords, switches, test and script. The
prototype now always applies the exact discard. The numbers below are the record.

Where a discard can go:

| Option | Where | What it saves | Visual change |
|---|---|---|---|
| `FULUMA_DISCARD_EXACT` | at the existing early outs: glow exactly 0 (the pixel misses the cone, or the scene hides it) | the blend of proxy pixels outside the cone and, in the inside pass (no depth test), of hidden pixels | none |
| `FULUMA_DISCARD_THRESHOLD` | at the end, if the brightest channel < threshold | the blend of faint pixels (range ends, penumbra tails) | each light loses < threshold per pixel; with N lights up to N × threshold |
| `FULUMA_DISCARD_BOUND` | first, before any intersection: an upper bound of the glow, max(radiance) · range / (4H) (Δφ ≤ π, window and angular falloff ≤ 1), then the threshold test at the end | also the shading of pixels far from the apex of dim lights | same as the threshold |
| per light on the CPU (contribution culling) | culling | everything | not useful: a ray through the apex has H = ε, so every light peaks at ~12.5 × its radiance; only lights below threshold / 12.5 could go |
| per vertex / per triangle | vertex stage | – | not conservative (the bound's minimum lies inside triangles); not tried |

What discard does to the hardware, from vendor and driver documentation:
- The usual costs of discard come from depth **writes**: the GPU can't know whether a fragment survives until it is
  shaded.
  - Arm Mali: late ZS and no Forward Pixel Kill for such draws.
  - PowerVR: deferred depth writes, losing hidden-surface removal.
  - Adreno: no LRZ writes; the LRZ test itself still runs.
- The light passes write no depth (`ZWrite Off`) and already blend, so they had none of those optimizations to lose. The
  early depth test stays.
- So discard can only save blending (and with the bound, shading). It can't make the hidden-surface removal worse.

Measured on desktop (RTX 3060, 1024², 64 overlapping lights; same method as section 4; threshold 0.5/255 linear):

| ms | none | exact | threshold | bound + threshold |
|---|---|---|---|---|
| Default | 1.586 | 1.547 (−2%) | 1.528 (−4%) | 1.641 (+3%) |
| `LEAN` | 0.831 | 0.799 (−4%) | 0.814 (−2%) | 1.009 (+21%) |
| `FLOOR` | 0.743 | – | 0.350 (every fragment discarded) | – |

- **The blend is ~0.39 ms of the 0.74 ms floor**: `FLOOR` with everything discarded still costs 0.35 ms for
  rasterization, the depth test and the vertex stage.
- A discard only saves its fragment's share of the blend. In this scene nearly every fragment of these large, near
  lights is brighter than 0.5/255, so exact and threshold discards land within the run-to-run noise (±5%).
- **The bound makes it slower** (+3%, +21%): its early exit diverges inside warps, so the warp still runs the shading
  for its other pixels. Meanwhile the bound adds its own math. It would only pay where whole screen regions of a light
  are dim.
- Behind the wall: everything within the noise (±30% there).

What a threshold does to the image (the same 64 lights at 256², with the since-removed `CheapSpotLightDiscardTests`):
- Linear 0.5/255 = 0.00196: 78% of the pixels lose something, at most 0.013 (up to ~7 lights cut at one pixel), mean
  0.002. Invisible in this bright overlap.
- Around a single light on a black background it is a hard edge. Linear 0.002 displays as sRGB ~6.6/255, a visible step.
- 0.5/255 measured **after** sRGB encoding is linear 0.5/255 / 12.92 = 0.00015: 3% of the pixels change.
- A real threshold depends on exposure and tonemapping, so it would have to be a setting in display terms. Any
  threshold cuts the range ends of every light: the window (1 − d²/r²)² makes each light's far end the faintest part.

Phones (2026-11-30, `Builds/Profiling/discard_matrix.sh`, same scene and metric as section 4; APK with the
coarse-LOD fix):
- Run setup:
  - Round 1 only: the user stopped the run early, once the trend was clear.
  - Every completed configuration has 20 counter samples.
  - The screenshots were checked: the lights draw in every non-floor run. One 15C screencap is truncated (adb); the
    part that arrived shows the lights and its log is complete.

| Mcycles / frame | none | exact | threshold | bound + threshold |
|---|---|---|---|---|
| 15C, default, full resolution | 39.1 | 39.3 (+1%) | 39.1 (0%) | 42.7 (**+9%**) |
| 15C, `LEAN`, full resolution | 18.1 | 17.8 (−2%) | 17.5 (−3%) | 19.6 (**+8%**) |
| 15C, `FLOOR` | 8.2 | – | 7.8 (every fragment discarded, −5%) | – |
| 15C, default, light buffer 0.5 | 19.3 | 18.8 (−3%) | 18.4 (−5%) | not run |
| 11T, default, full resolution | 8.9 | 8.9 (0%) | 8.9 (0%) | 9.4 (**+6%**) |
| 11T, `LEAN`, full resolution | 4.9 | 4.9 (0%) | 4.9 (0%) | 5.4 (**+10%**) |
| 11T, `FLOOR` | 2.8 | – | 2.5 (every fragment discarded, −11%) | – |
| 11T, default, light buffer 0.5 | 5.0 | 5.0 (0%) | 5.0 (0%) | not run |

- **On Mali the blend itself is cheap** (on-chip): discarding *every* fragment saves only 5% (15C) and 11% (11T) of the
  empty-fragment floor. A discard that removes some fragments saves a fraction of that.
- The early bound costs +6…+10% here too.
- `LEAN` with this APK (coarse-LOD fix included): 18.1 / 4.9 Mcycles, against 17.7 / 4.8 before the fix (within the
  run-to-run spread).

**Decision (user, 2026-11-30): keep the exact discard; remove the early bound and the threshold.** The user's rule: a
discard stays if it doesn't hurt, goes if it does.
- **Exact discard (glow exactly 0): kept.**
  - No visual change; cost within the noise everywhere (desktop −2…−4%, Mali −3…+1%).
  - The prototype's fragment wrapper (`FulumaSpotLightCheapFragment`) now always discards pixels whose brightest channel
    is ≤ 0.
- **Bound: removed.** It hurts everywhere: +3…+21% desktop, +6…+10% Mali.
- **Threshold: removed.**
  - Its cost doesn't hurt (desktop −2…−4%, Mali 0…−5%), but it changes the image: each light loses up to the
    threshold, so a single light on black gets a hard edge.
  - A useful value depends on exposure and tonemapping.

Sources (vendor and driver docs on discard):
- Arm, hidden-surface removal in Mali GPUs:
  https://developer.arm.com/community/arm-community-blogs/b/mobile-graphics-and-gaming-blog/posts/hidden-surface-graphics-removal-methods-in-mali-gpus
- Arm, killing pixels (Forward Pixel Kill):
  https://developer.arm.com/community/arm-community-blogs/b/mobile-graphics-and-gaming-blog/posts/killing-pixels---a-new-optimization-for-shading-on-arm-mali-gpus
- Imagination, "Do not use discard":
  https://docs.imgtec.com/starter-guides/powervr-architecture/html/topics/rules/do-not-use-discard.html
- Mesa freedreno, Low Resolution Z buffer: https://docs.mesa3d.org/drivers/freedreno/hw/lrz.html
- Igalia, LRZ on Adreno: https://blogs.igalia.com/dpiliaiev/adreno-lrz/

## 8. Feature compatibility

What the one-sample variant (`LEAN`) keeps as is:
- every depth source: `_DEPTH_NONE` simply leaves far at the volume's exit;
- the light buffer in every mode, timing and upsample (they only change where the depth comes from and where the glow is
  drawn): the `_DEPTH_LOW_RES` variants compile through the same `FulumaSceneDistance` (not rendered in the test);
- near-plane fade (one multiply; compiled, not rendered: the render test pins it off like `RenderScene` does);
- orthographic cameras (rendered and measured above);
- GPU buffer types (vertex stage only) and culling (unchanged);
- proxy LODs: fixed on 2026-11-30.
  - `LEAN` first took the outside pass's entry straight from the proxy fragment. That is right for LOD0, which hugs
    the cone, but early for coarse LODs (inflated to enclose the cone).
  - It now takes the later of the cone's entry root, the range sphere and the fragment.
  - With the 3-segment LOD only (the views of `Render_CoarsestLod_MatchesBruteForceIntegral`) it now matches its LOD0
    accuracy: 3.2–3.4% mean, 10–11% worst.

Light model keywords (**`LEAN` ignores them today**; the larger `ONE_SAMPLE` prototype applies them):
- Unity falloff: only the window and the scale change.
- Point lamp: only H's floor changes.
- Henyey-Greenstein: one phase sample per ray instead of three per segment. Less accurate; not measured.
- Each is about 3–10 ops in `LEAN`.

What it gives up or needs work:
- **Clip boxes:** each piece of the ray would need its own sample, and A(x)'s assumption (both ends on the cone) fails
  at every box face, like at a depth cut.
  - Simplest: lights with clip boxes keep the accurate shader. The pass already draws per clip class with separate
    materials, so only the plain class switches.
  - Next step if needed: the one-box class (a keep box only clips [near, far], still one sample).
- **Wide cone precision:** `LEAN`'s roots use the plain discriminant, so cones wider than ~160° get the float32
  artefacts `_FULUMA_WIDE_CONES` fixes today. Port the stable form (a few ops) if wide cones matter in Fast mode.
- **Accuracy:**
  - `LEAN` is evenly dimmer from inside the cone (−23%, −37% looking down at a floor).
  - The glow just in front of a depth cut is up to a third weaker.
  - Documented as the price, or `MIXED` for the inside part.

## 9. Recommendation and how it would fit (proposal before the decisions; section 10 overrides it)

1. **Add a "Fast" spot light quality built on `LEAN`.**
   - On desktop it halves the light pass in the overlapping benchmark and lands within ~9% of a do-nothing fragment
     program. On the phones it takes −55% (15C) and −47% (11T) of the GPU cycles at full resolution.
   - It keeps the look (hot core, soft edges, occlusion, no seams).
   - It is one formula in both passes (no jump at the pass switch).
   - Its weak spot is a smooth dimming from inside the cone.
2. **`LEAN` or `MIXED`:** they cost the same on the phones in the stress scene, where the camera is outside nearly every
   light. `MIXED` costs +24% (modelled) only for camera-inside lights, which are few but full screen. Test its
   pass-switch jump with a moving camera before adopting it.
3. **Don't build the Fresnel-class shader as a Fuluma variant** (section 6) unless the user wants a non-physical mode.
   On phones it would have room (`LEAN` is ~2× the empty fragment program there), but it is a different model.
4. **Discard** (section 7, decided by the user): the Fast variant discards pixels whose glow is exactly 0. No threshold,
   no early bound.

How it would fit:
- **Keyword:** e.g. `_FULUMA_ONE_SAMPLE`, as `#pragma multi_compile_local _ _FULUMA_ONE_SAMPLE` in both passes.
  - The pass sets it per material like `_FULUMA_NEAR_FADE` (no pass rebuild).
  - The passes already differ by a define, so `MIXED` would need no second keyword.
- **Feature setting:** an enum under the "Scattering" header, e.g. `SpotLightQuality { Accurate, Fast }`, default
  Accurate, with a public property like the others.
  - A `FidelityFeatures` bit is the alternative, but this is a quality mode rather than a feature on/off.
- **Stripping:**
  - `FulumaShaderKeywords`: a new `KeywordGroup` (`new("spotLightQuality", "Spot Light Quality", { None("Accurate"),
    Of("_FULUMA_ONE_SAMPLE", "Fast") })`) in the `SpotLight` schema, which `Schema_MatchesTheShadersKeywords` checks.
  - `FulumaShaderStrippingSource.SpotLightPattern`:
    `schema.WithValue(pattern, FulumaShaderKeywords.SpotLightQuality, feature.SpotLightQuality == Fast ? 1 : 0)`.
  - Variants before stripping double. After Automatic stripping a project keeps one value per feature, as with the light
    model settings.
- **Granularity alternatives:**
  - Per feature: one renderer, one quality.
  - **Per LOD:** the pass already draws every LOD separately, so "Fast from LOD n on" costs one more material set and no
    extra draw. It puts the cheap shader on distant, small lights where its errors are least visible. Those cover few
    pixels, so the gain is smaller.
  - Per light: a flag would split every draw list (like a clip class), meaning more draws and more culling work.
- **With it:**
  - a brute-force test per view with the tolerances above;
  - a column in `Render_LightModelSheet`;
  - performance notes in the README and Documentation~;
  - a CHANGELOG entry.
  - If dropped later, the shader goes to `Assets/Archive/SpotLightSampling/` with these numbers (archive rule).

## 10. Decisions (user, 2026-11-30)

| Topic | Decision |
|---|---|
| Base of the Fast variant | **`LEAN`**: one formula in both passes, no brightness jump at the pass switch. `MIXED` dropped. |
| Granularity | **Per LOD.** Far lights (coarse LODs), which needn't look perfect, take the Fast path; close lights keep the accurate one. A per-feature toggle is the special case "Fast from LOD 0". |
| Where the per-LOD quality lives | **A `SpotLightQuality` field on each LOD entry** (`SpotLightProxyDescriptor`, next to `screenSize` and `bandResolutions`; one integer per LOD as serialized), not one "Fast from LOD n" integer on the array descriptor. It takes a future `Cheapest` without a format change. |
| Names | `SpotLightQuality { Accurate, Fast }`, keyword `_FULUMA_ONE_SAMPLE`. A cheaper value (e.g. `Cheapest`) may join the enum soon. |
| Clip boxes | **Every shader supports every shaping option**, Fast included. The user plans more shaping options beyond clip boxes, and every light should support them. |
| Light models | **Fast supports every light model**, no exceptions: Henyey-Greenstein, Unity falloff, point lamp. |
| Wide cones | **Ported to Fast**: the stable root form under `_FULUMA_WIDE_CONES`. |
| Discard | Exact discard (glow exactly 0) in every shader; no threshold, no early bound. Default shader: done, "for now" (`FulumaSpotLightForwardPass.hlsl`, CHANGELOG [Unreleased]). |
| Fresnel-style mode | Of interest. It may not fit Fuluma, but worth a try: a design of its own, later. |
| Results | Stay where they are (this doc, the dev-project prototypes); the work moves to its own branch. |
| Cleanup | Deferred, then done (user, 2026-11-30): prototype folder, its `Resources` material and the `-fulumaCheapPrototype` stress-test switch deleted; the rejected fragment programs archived (not the empty `FLOOR` one); the prototype APK and `cheap_matrix.sh` deleted. Unused APK copies removed. |

What these decisions imply for the implementation (not started):
- **Per-LOD quality: a `SpotLightQuality` on each LOD entry** (decided). The pass already draws every LOD separately,
  so the quality only picks that draw's material (with or without `_FULUMA_ONE_SAMPLE`) on the CPU: a material set per
  quality, no extra draw, nothing on the GPU or in culling.
  - The inside pass always uses LOD0, so the camera-inside lights get LOD0's quality.
  - Decided (user, 2026-11-30): the built-in LODs and a new descriptor asset's LODs are all Accurate; an odd order (an
    Accurate LOD after a Fast one) is allowed silently.
- **Clip boxes in Fast:**
  - One sample per piece of the ray. Each piece costs about one `LEAN` sample (Δφ + A(x)).
  - A(x) assumes both ends of a piece lie on the cone, which is wrong at box faces, as at a depth cut (up to −33% next
    to the cut, smooth).
  - All five clip classes need their one-sample piece functions.
  - The accuracy has to be measured against `Render_ClipBoxes_MatchBruteForceIntegral`'s setups.
- **Light models in `LEAN`:**
  - Unity falloff: the window and the scale.
  - Point lamp: H's floor.
  - Henyey-Greenstein: the phase at the φ midpoint, times A(x). Accuracy unmeasured: the phase can peak inside a chord,
    as the angular falloff does.
- **Wide cones:** the stable discriminant needs the ray's moment terms (`FulumaConeRay`'s `momentLengthSquared`,
  `momentAxialDot`), a few ops, under `_FULUMA_WIDE_CONES` only.

## 11. Implementation (2026-11-30, branch `dev/spot_light_quality`)

What shipped in the package, following section 10:
- **Data:** `SpotLightQuality { Accurate, Fast }` (`Runtime/Rendering/Proxy`), a `quality` field on
  `SpotLightProxyDescriptor` (default Accurate; constructor overload with the quality), carried by
  `SpotLightProxyArrayData` (a fourth native array; values outside the enum read as Accurate) into
  `SpotLightProxyLods.Qualities`. The built-in LODs are all Accurate.
- **Pass:** the material sets gained a quality dimension (`MaterialIndex` = quality × clip class); a copy for Fast adds
  `_FULUMA_ONE_SAMPLE`. `DrawPool` draws quality by quality, each LOD with its own quality, the inside pass with LOD 0's.
  Only qualities some LOD uses are bound per camera (`_qualityMask`). No extra draws: every LOD was a draw already.
- **Shader:** `#pragma multi_compile_local _ _FULUMA_ONE_SAMPLE` in both passes, `FULUMA_INSIDE_PASS` defined in pass 0.
  - `FulumaSpotLightGlowOneSample` (forward pass): `LEAN`'s ray ends (perspective terms from the vertex stage, which
    passes dot(o, axis) and |o|² instead of cosInner and the inner-cone flag), with the coarse-LOD entry fix in both
    passes (the inside pass starts at the camera instead of the fragment; it no longer clamps the far end to the back
    face, which lies outside the volume anyway).
  - Wide cones: the cancellation-free quarter discriminant from the ray's moment, under `_FULUMA_WIDE_CONES`.
  - `FulumaSpotOneSample` (scattering): Δφ with the y ≥ 0 `atan2`, the φ-midpoint sample, the falloff profile
    `FulumaSpotFalloffProfile`, every light model (Unity window, point-lamp H floor through
    `FulumaMakeSpotSampleConstants`, Henyey-Greenstein's phase at the sample).
  - Clip boxes: the clip block of the accurate fragment moved into `FulumaClipToRegion` (+ `FulumaClipRegion`) and
    `FulumaSpotLightScatteringInRegion`, shared by both qualities; the piece integrator is `FulumaSpotPiece` (one
    sample, or the quadrature split at the inner cone). The clipped scattering functions take a `FulumaSpotRay`.
  - The near fade is `FulumaNearFade`, shared. Accurate's compiled fragment is unchanged (509 instructions).
- **Stripping:** keyword group `spotLightQuality` ("Spot Light Quality": Accurate / Fast). Automatic keeps Accurate
  always (the built-in LODs an invalid descriptor falls back to) and Fast when a LOD the feature draws is Fast
  (`FulumaShaderStrippingSource.Qualities`). Custom-mode total: 4320 → 8640 spot light variants.
- **Variants compiled** (D3D11 every quality × clip class × light model × wide cones; depth sources and GPU buffer types
  on D3D11, Vulkan and GLES3x): all pass except D3D11 + constant buffers + MSAA input attachment ("Unsized MSAA
  textures aren't supported on this target"), which fails for Accurate as well (not reachable: D3D11 uses structured
  buffers).

### Cost (dxbc_cost.py, outside pass fragment, longest path desktop / mobile)

| Variant | Accurate | Fast | Change |
|---|---|---|---|
| No boxes | 509 instr, 498 / 618 | 157 instr, 163 / 205 | −67% |
| One box | 554, 567 / 699 | 195, 230 / 284 | −59% |
| Keep − subtract | 577, 599 / 740 | 220, 262 / 325 | −56% |
| Two keeps | 572, 609 / 750 | 214, 272 / 335 | −55% |
| Two subtracts | 576, 611 / 752 | 219, 274 / 337 | −55% |
| General (3-4 boxes) | 661, 823 / 982 | 306, 486 / 567 | −41% |

Vertex: 117 → 107 instructions (no inner-cone test).

### Desktop benchmark (RTX 3060, 2026-11-30)

Profiling player built from the branch, 4K fullscreen, 16,384 frozen lights (6,321 drawn), 300 occluders, MSAA off,
4 interleaved rounds (`Builds/Profiling/quality_matrix.sh` in the worktree, stress switch `-fulumaFastFromLod <n>`: the
built-in LODs, Fast from LOD n; logs `Captures/Desktop/slq_rtx3060_*`). GPU frame time (FrameTimingManager), spread
between rounds ≤ 1.6%:

| Configuration | Accurate | Fast, every LOD | Fast from LOD 1 |
|---|---|---|---|
| Full resolution | 22.15 ms | 10.49 ms (−53%) | 18.94 ms (−15%) |
| Full resolution, rooms + cut-outs (`-fulumaClipRooms 12 -fulumaClipCutOuts`) | 25.64 ms | 15.09 ms (−41%) | - |
| Light buffer 0.5 | 6.44 ms | 3.77 ms (−42%) | 5.73 ms (−11%) |

Culling and draw CPU unchanged (the qualities add no draws). "Fast from LOD 1" saves less: lights per LOD are
645 / 5036 / 640, so LOD 0 has a tenth of the lights but, being the largest on screen, most of the shaded pixels.

### Phones (Mali, Vulkan, 2026-11-30)

Profiling APK built from the branch with `-fulumaMatrixVariants` (Vulkan only, the matrix's variants only: 4 min
instead of most of an hour), `Builds/Profiling/quality_android.sh` (stress scene, 1024 frozen lights, 433 drawn, 300
occluders, MSAA off, 2 interleaved rounds of 22 s, spread ≤ 1.8%; then one run with 2048 Fast lights, 849 drawn). GPU
active Mcycles per frame, last 3 s:

| Configuration | 15C (G52) Accurate | Fast | Fast from LOD 1 | 11T (G77) Accurate | Fast | Fast from LOD 1 |
|---|---|---|---|---|---|---|
| Full resolution | 39.9 | 17.9 (−55%) | 31.7 (−20%) | 9.0 | 5.0 (−45%) | 7.6 (−16%) |
| Light buffer 0.5 | 18.9 | 12.7 (−33%) | 16.5 (−13%) | 5.0 | 4.0 (−20%) | 4.6 (−7%) |
| 2048 Fast lights, full resolution | | 35.0 (−12% vs 1024 Accurate) | | | 9.4 (+4% vs 1024 Accurate) | |

Same as the `LEAN` prototype (39.3 → 17.7 and 9.0 → 4.8, section 4): the port lost nothing. Twice the lights drawn
Fast cost about what the Accurate lights did. Logs and screenshots: `Captures/Android/<model>/fm_quality_*`.

### Accuracy (render tests against the brute-force integral, 48², worst pixel / mean)

| Case | Accurate | Fast |
|---|---|---|
| Side, along the beam, far, coarsest LOD, orthographic | ≤ 1.8% / ≤ 0.4% | 8-11% / 3.5-5% |
| Camera inside the cone | 0.7% / 0.2% | 26% / 23% (dimmer) |
| Clip boxes (9 setups, perspective) | ≤ 1.2% / ≤ 0.2% | 8-56% / 2-43% (TwoRoomsApart: 56 / 43%) |
| Clip boxes, orthographic (4 setups) | ≤ 0.7% / ≤ 0.2% | 2-49% / 1-13% |
| Wide cones 170-179.8° (7 views) | ≤ 2.1% / ≤ 0.8% | 6.5-38% / 6-25% |
| Henyey-Greenstein g 0.7, side / along | ≤ 1.7% / ≤ 0.3% | 9-11% / 4% |
| Henyey-Greenstein facing the lamp (+ Unity, point) | ≤ 1.7% / ≤ 0.1% | 34-43% / 16-26% |
| Unity falloff side / along | ≤ 2.4% / ≤ 0.5% | 14-22% / 4-13% |
| Point lamp side | 0.9% / 0.1% | 8% / 3.6% |

Where Fast is far off, a ray's piece doesn't end on the cone's side, so the profile's assumption (falloff 0 at both
ends) fails: box faces, the range cap (wide cones: most rays end there), the camera inside the cone. Henyey-Greenstein
toward the lamp peaks inside the piece, between samples. The errors are smooth (no seams). Their sign (the worst
pixels of each test): dimmer from inside the cone, next to box faces and toward the lamp with Henyey-Greenstein;
brighter for wide cones (rays ending on the range cap) and a little brighter from the side. The Fast tests pin each
case's tolerance a little above these numbers (`Render_Fast*` in `FulumaSpotLightRenderPassTests`).

**Decision (user, 2026-11-30): Fast may be inaccurate with clip boxes; that's its trade-off.** No end-aware profile
for box faces.

## 12. Files

- Archived prototypes: `Fuluma/Assets/Archive/SpotLightSampling/FulumaSpotLightOneSamplePrototypes.hlsl` (every
  prototype fragment program but the empty `FLOOR` one), described in that folder's README. Not compiled or included.
- Deleted with the cleanup (2026-11-30; in git history at `5c22651`): the dev shader
  `Hidden/Fuluma/Dev/SpotLightCheap`, `CheapSpotLightDump`, `CheapSpotLightPrototypeTests.cs.txt` (the render test of
  sections 4 and 5), the `Resources` material, the stress test's `-fulumaCheapPrototype` switch and the git-ignored
  `Builds/Profiling/cheap_matrix.sh`. The discard test of section 7 was deleted earlier with the removed options.
- Fast (section 11): stress switch `-fulumaFastFromLod <n>`, profiling build switch `-fulumaMatrixVariants` and the
  Vulkan-only Android build; git-ignored scripts `Builds/Profiling/quality_matrix.sh` (desktop) and `quality_android.sh`
  (phones).
- Phone logs and screenshots: `Captures/Android/<model>/fm_cheap_*`, `fm_discard_*`, `fm_quality_*`.
- Outside the repository, in the shared notes folder of this investigation (`side-session-notes/.../cheap-spot-light/`):
  - `cheap-prototypes.png`: the contact sheet. Rows top to bottom: orthographic, inside above a floor, wall, wide,
    narrow, facing, far, inside, along, side. Columns: brute force, current, then the prototypes in the test's order.
  - `sheet_selected.png`: brute force, current, `ONE_SEGMENT`, `ONE_SAMPLE`, `LEAN`, `MIXED`, enlarged.
  - `cheap-prototypes.txt`: every accuracy line.
  - `target.hlsl`: the Fresnel yardsticks.
  - `shots_*.png`: the phone screenshots of every run, tiled.
  - `discard-threshold.png`: the 64 overlapping lights, default (bottom) and `LEAN` (top). Columns: no discard,
    threshold 0.00015, threshold 0.00196, and the loss of the latter (white = 2 thresholds or more).
  - `eval.py` / `eval3.py`: the Python model used to pick A(x) before writing HLSL. Its numbers match the render test
    within ~1 percentage point.
