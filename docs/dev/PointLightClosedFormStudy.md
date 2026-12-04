# Point light closed form: a cheaper formulation

Study of 2026-12-04. Question: draw the same unprofiled point light as the closed form of
`Shaders/Analytical/PointLight/FulumaPointLightScattering.hlsl` (`FULUMA_POINT_CLOSED_FORM`) for fewer GPU operations:
the same value within float32 noise for the isotropic phase, the same or a better accuracy for Henyey-Greenstein.
Nothing was compiled or run in Unity: accuracy is measured in Python (float64 brute force, float32 emulation of the
shader's operations), **cost is a hand count of operations until the shader is dumped and measured**.

Scripts: `docs/dev/Scripts/PointLight/ClosedFormStudy/` (list at the end). Model and earlier study:
`docs/dev/PointLightModel.md`.

## Result

| | Today | Proposed | Accuracy | Cost of the integration (hand count, ALU / SFU) |
|---|---|---|---|---|
| Isotropic, range-scaled falloff | polynomial in u = s / H, `atan2` | the same integral in s, per-ray constants | identical (differs by <= 1.5e-6 relative) | 46 / 2 -> 39 / 2 |
| Isotropic, URP's falloff | recurrence J_k in u | one Horner polynomial per chord end | identical (<= 1e-6) | 73 / 2 -> 62 / 2 (51 / 2 with material constants) |
| HG Accurate | closed form + 5 samples in phi | p_min x closed form + 4 samples in a rational variable | mean error 0.14-16.6% -> 0.16-0.34% (g 0.1-0.95) | 166 / 25 -> 196 / 17 (same in the mobile model) |
| HG, 3 samples | | the same with 3 samples | 0.3-1.2%: better than today's Accurate from g ~0.5 | 166 / 25 -> 166 / 15 (-15%) |
| HG Fast | closed form + 3 samples | the same with 2 samples | 0.25-46% -> 0.8-4.8% | 121 / 16 -> 134 / 13 (same) |

- The isotropic gain is small (7-11 ALU of ~100 in the fragment program): the form was already near its floor. The
  transcendental part (one `atan2`, one `rsqrt` for H) cannot go: section "What did not work".
- The Henyey-Greenstein gain is accuracy per sample, not cost per sample: a sample costs the same in the mobile model
  (ALU + 4 SFU: 37 today, 37 proposed), but 3 samples now do better than 5 did from g ~0.5, and the 20-25% error from
  g 0.8 is gone (0.3% with 4 samples, 1.2% with 3).
- Side finding: the shared `FulumaAtan2NonNegativeY` (spot lights) is off by up to 2.1e-2 rad, not ~1e-4 (section
  "atan").

## 1. Isotropic: the integral in s

Notation: s the offset along the ray from its closest point to the lamp, h the line's distance from the lamp,
H^2 = h^2 + padding (the shader's `paddedH2`), d^2 = h^2 + s^2, and **m = H^2 + s^2** the padded squared distance,
so ds / m = dphi / H. With K1 = range^2 + padding (a per-light constant; for a point lamp K1 = range^2 within 1e-8):

    range^2 - d^2 = K1 - m

so the range-scaled window is a polynomial in m, whose coefficients do not depend on the ray:

    window^2 range^4 / m = (K1 - m)^2 / m = m - 2 K1 + K1^2 / m
    range^4 * integral of window^2 ds / m = K1^2 dphi / H + ds (q / 3 - M)
    q = s0^2 + s0 s1 + s1^2 = (s0 + s1)^2 - s0 s1,   M = 2 K1 - H^2 = K1 + (range^2 - h^2)
    dphi = atan2(H ds, H^2 + s0 s1) = atan2(ds, (H^2 + s0 s1) / H)

It is the current polynomial (`(A + B)^2 dphi - (2AB + B^2) du + B^2 du^3 / 3`, A + B = K1 / range^2) without
u0, u1 = s / H, a and b: no division of the chord ends by H, the product s0 s1 serves both the angle and q, and
range^2 - h^2 is the half chord's square the caller already has.

URP's falloff, window = (1 - x)(1 + x) with x = d^2 / range^2, in range units (padding x_p = `_FulumaPointLightModel.x`,
mu = m / range^2): 1 - x = k1 - mu and 1 + x = k3 + mu with k1 = 1 + x_p, k3 = 1 - x_p, so

    window^2 / mu = mu^3 + 2 alpha mu^2 + gamma mu - 2 alpha beta + beta^2 / mu
    alpha = k3 - k1 = -2 x_p,   beta = k1 k3 = 1 - x_p^2,   gamma = alpha^2 - 2 beta
    integral of window^2 dphi = (H / range^2) (s1 G(z1) - s0 G(z0)) + beta^2 dphi,   z = s^2 / range^2
    G(z) = c0 + z (c1 + z (c2 + z / 7)),   b = H^2 / range^2
    c0 = b (b (b + 2 alpha) + gamma) - 2 alpha beta,   c1 = b (b + 4/3 alpha) + gamma / 3,   c2 = 0.6 b + 0.4 alpha

alpha, beta, gamma depend only on the material: eleven of the operations are uniform arithmetic that material
constants would remove.

### Accuracy (float32 emulation against the float64 brute force)

`verify_isotropic.py`, 4000 rays per scene, ranges 1, 7.3 and 250 world units (the results do not depend on the range;
`verify_ranges.py` covers 0.01 to 10000 without overflow). Relative error over the rays worth at least 1% of the scene's
brightest, range-scaled falloff, padded lamp, range 7.3:

| Scene | Current, max / mean % | Proposed, max / mean % | Proposed vs current, max % |
|---|---|---|---|
| far (camera 4 ranges away) | 0.0014 / 0.0006 | 0.0014 / 0.0006 | 0.0001 |
| inside (camera at 0.5 range) | 0.0018 / 0.0006 | 0.0018 / 0.0006 | 0.0001 |
| inside, 0.05 range from the lamp | 0.0034 / 0.0006 | 0.0034 / 0.0006 | 0.0001 |
| cut by the scene depth | 0.0201 / 0.0008 | 0.0201 / 0.0008 | 0.0001 |
| rays through the lamp (h 1e-6 to 0.1) | 0.0007 / 0.0002 | 0.0007 / 0.0002 | 0.0000 |
| the same, cut by depth | 0.0222 / 0.0023 | 0.0221 / 0.0023 | 0.0001 |
| short pieces (clip boxes) | 0.0290 / 0.0035 | 0.0290 / 0.0035 | 0.0001 |
| grazing (h 0.9 to 0.9999 range) | 5.68 / 1.03 | 5.64 / 1.02 | 0.04 |

Point lamp and URP's falloff: the same picture; the largest difference between the two forms
outside the grazing rays is 1.5e-6 relative (`output_isotropic.txt`, last column). The grazing rays' 5.7% is not new: there the integral is O(c^5) (c the half
chord) while its terms are O(c), so every error is magnified by (1 + x^2)^2 atan(x) / G(x), x = c / H (270 at
h = 0.96 range); the absolute error stays 0.06% of the brightest ray.

## 2. Henyey-Greenstein: a variable that flattens the phase

### Why few samples in phi fail

With the true angle phi' = atan(s / h), the scattering cosine is cos = -sin(phi'), and with

    w = (s + d) / h = tan(phi' / 2 + pi / 4),   kappa = (1 - g) / (1 + g),   w = kappa tan(psi)

the phase times its measure becomes

    phase dphi' = 2 / (1 - g) * sqrt(cos^2(psi) + kappa^2 sin^2(psi)) dpsi

an incomplete elliptic integral of the second kind: **no closed form exists for Henyey-Greenstein times the window**,
but in psi the forward peak (height (1 + g) / (1 - g)^2, width ~(1 - g) / sqrt(g) in phi') is flat: the integrand
varies between kappa and 1. Gauss-Legendre in phi has to resolve the peak (0.22 rad wide at g 0.8, 0.05 at 0.95)
with nodes ~0.5 rad apart: the 20-25% of `PointLightModel.md`.

### The scheme

    I = p_min * I_isotropic + integral of window^2 (phase - p_min) ds / m,   p_min = (1 - g) / (1 + g)^2

- p_min is the phase's value straight back (cos = -1). The remainder phase - p_min is positive, carries the whole
  forward peak and vanishes behind the lamp (s >> h), so its samples can **stop at s = 4 h**: past it the closed form
  alone is right within 1.6% (g 0.3) to 2.3% (g 0.8) of that part's own value at the cut, less beyond. The current
  control variate (phase - 1) changes sign and needs the whole chord.
- The samples are Gauss-Legendre nodes in the rational variable

      t = w / (w + k) = h / (h + k (d - s)),   k = min(kappa, h / H)

  a rational stand-in for psi (t and psi both map w in (0, inf) to a bounded interval with density ~1 / (1 + (w / k)^2)).
  No trigonometry: a chord end costs one `sqrt` and one division, a node gives back
  P = k t, Q = 1 - t, w = P / Q and everything else is rational in P and Q:

      cos = (Q^2 - P^2) / X,   X = P^2 + Q^2          (so the phase needs no rsqrt of the distance)
      d^2 = h^2 X^2 / (4 P^2 Q^2),   m = d^2 + (H^2 - h^2)
      ds / m = (h k / 2) X / (m P^2 Q^2) dt

  One `rcp` (shared by d^2 and the measure) and one `rsqrt` (the phase) per sample; today a sample costs two `rsqrt`
  and its share of a `tan` and two divisions.
- k = min(kappa, h / H) handles the lamp's core. For h well above the lamp size H ~ h and k = kappa: the exact
  flattening. For h << lamp size the padding hides the lamp before the phase's lobe ends (the integrand is
  p_fwd / (H^2 + s^2) on s < 0, a step at s = 0); k = h / H makes t follow the padded angle there, and the cut at
  s = 4 h ~ 0 puts the step at the interval's end instead of inside it. Today's rule has the step inside its interval:
  5-27% off for rays within 0.02 range of the lamp.
- h is kept above 1e-3 H in the samples only (a ray through the lamp's exact center would give w = 0); it also keeps
  the smallest product, P^2 Q^2 m ~ 6e-30 for a point lamp, inside float32.
- Isotropic settings with the keyword on (g = 0): kappa = 1, p_min = 1, every sample is exactly 0.

### Accuracy

`verify_hg.py summary`: float32 emulation of both shaders against the brute force, 3000 rays in each of 10 scenes
(camera far, near, inside, 0.05 range from the lamp; cut by depth; rays through the lamp; grazing; short pieces),
both lamps (padded, point) and both falloffs. "Mean" = the mean over scenes and models of each scene's mean relative
error (rays worth at least 1% of the scene's brightest); "p99" = the worst scene's 99th percentile; "core" = rays
within 0.02 range of the lamp (their own columns: they are a few pixels, but the brightest).

| g | Today 5 (Accurate): mean / p99 / core mean % | Today 3 (Fast) | New 4 | New 3 | New 2 |
|---|---|---|---|---|---|
| 0.1 | 0.14 / 5.5 / 1.5 | 0.25 / 5.5 / 2.6 | 0.16 / 4.1 / 0.20 | 0.28 / 4.1 / 0.32 | 0.80 / 4.3 / 1.7 |
| 0.2 | 0.23 / 5.9 / 4.0 | 0.53 / 5.9 / 6.9 | 0.21 / 3.3 / 0.37 | 0.44 / 3.2 / 0.59 | 1.44 / 6.6 / 3.3 |
| 0.3 | 0.36 / 6.6 / 6.7 | 1.14 / 6.6 / 11.9 | 0.24 / 2.8 / 0.51 | 0.58 / 2.8 / 0.79 | 1.95 / 8.1 / 4.6 |
| 0.45 | 0.68 / 8.7 / 9.8 | 3.32 / 10.7 / 18.3 | 0.26 / 2.3 / 0.64 | 0.76 / 3.4 / 0.98 | 2.49 / 9.5 / 5.8 |
| 0.6 | 1.47 / 12.9 / 11.0 | 6.47 / 19.5 / 20.9 | 0.26 / 2.0 / 0.74 | 0.94 / 4.0 / 1.2 | 2.93 / 10.2 / 6.4 |
| 0.8 | 6.87 / 30.4 / 11.6 | 10.5 / 38.1 / 26.5 | 0.29 / 1.9 / 0.81 | 1.14 / 4.3 / 1.6 | 3.81 / 13.3 / 6.8 |
| 0.9 | 9.91 / 66.7 / 13.6 | 27.8 / 75.1 / 33.9 | 0.34 / 1.9 / 0.76 | 1.23 / 3.7 / 1.7 | 4.74 / 14.7 / 7.1 |
| 0.95 | 16.6 / 140 / 19.9 | 46.2 / 145 / 38.5 | 0.33 / 1.8 / 0.74 | 1.22 / 3.6 / 1.9 | 4.79 / 15.1 / 7.4 |

- The "p99" of New 4 (1.8-4.1%) is the grazing scene: the isotropic closed form's own cancellation (dim rays, today
  5.5-140% there), not the samples.
- New 4 is at least as accurate as today's Accurate at every g (equal at g 0.1). New 3 passes today's Accurate at
  g ~0.5 in the mean (from g 0.2 in the 99th percentile and the core) and today's Fast from g 0.2. New 2 passes today's
  Fast from g 0.45 and today's Accurate from g 0.8.
- By scene, g 0.8, range-scaled falloff, padded lamp (mean / p99 %; all scenes and g: `output_tables.txt`):

| Scene | Today 5 | Today 3 | New 4 | New 3 | New 2 |
|---|---|---|---|---|---|
| far | 17.1 / 23.4 | 9.4 / 16.2 | 0.31 / 0.57 | 2.81 / 3.09 | 1.12 / 2.41 |
| inside | 2.0 / 8.3 | 17.1 / 25.9 | 0.02 / 0.16 | 0.30 / 0.74 | 2.06 / 3.35 |
| cut by depth | 10.3 / 23.4 | 11.0 / 24.7 | 0.22 / 0.56 | 2.00 / 3.09 | 1.94 / 4.93 |
| lamp core, h < 0.001 | 24.7 / 27.5 | 40.9 / 43.3 | 1.62 / 2.07 | 0.67 / 1.34 | 7.29 / 8.93 |
| lamp core, h < 0.02 | 5.6 / 15.3 | 12.4 / 26.8 | 1.87 / 3.34 | 2.39 / 4.72 | 8.62 / 21.7 |
| short pieces | 0.19 / 2.4 | 1.5 / 11.6 | 0.00 / 0.02 | 0.05 / 0.32 | 0.44 / 3.01 |

The picture changes: forward scattering gets brighter from g 0.6 (today's rule underestimates it by 8-23%, as the
lookup table comparison showed). Render tests that pin today's Henyey-Greenstein values need new references.

## 3. Cost

Hand count of scalar operations of `FulumaPointLightScattering` (constants + one piece + the final scale), as
`dxbc_cost.py` classes them: ALU = add, mul, mad, min, max, abs, compare, select, branch test; SFU = rcp, rsqrt, sqrt,
sin, cos, and a division = SFU + 1 ALU. Uniform-only arithmetic is counted (FXC does not hoist it). The rest of the
fragment program (ray, chord, depth, radiance, discard) is unchanged: 53 ALU / 3 SFU in the measured dump.

| Variant | Today, ALU / SFU | Proposed, ALU / SFU | Mobile model (ALU + 4 SFU), today -> proposed |
|---|---|---|---|
| isotropic, range scaled | 46 / 2 | 39 / 2 | 54 -> 47 |
| isotropic, URP's falloff | 73 / 2 | 62 / 2 | 81 -> 70 |
| HG, 5 samples -> 4 | 166 / 25 | 196 / 17 | 266 -> 264 |
| HG, 5 samples -> 3 | 166 / 25 | 166 / 15 | 266 -> 226 |
| HG, 3 samples -> 2 | 121 / 16 | 134 / 13 | 185 -> 186 |

- Calibration: the measured DXBC of today's shader (`LookupTextures.md`, whole fragment, longest path) is 99 / 5
  isotropic, 185 / 28 Accurate, 151 / 19 Fast. Minus the 53 / 3 outside the integration: 46 / 2, 132 / 25, 98 / 16.
  The hand count gives the same SFU and, for the sample loops, ~25% more ALU than FXC emits (shared subexpressions).
  The proposed numbers were counted the same way, so compare columns, not absolute values.
- Per sample: today 16 ALU + 2 SFU, plus per pair of samples their placement (a `tan` and two divisions: 11 ALU +
  5 SFU): 37 units per sample in the mobile model, averaged over five. Proposed: 29 ALU + 2 SFU = 37 units. Fixed part (mapping constants, the two chord
  ends): today 7 ALU + 3 SFU, proposed 36 ALU + 7 SFU, of which 4 ALU + 2 SFU go when kappa and p_min become material
  constants (below).
- The proposed samples are ALU-heavier and SFU-lighter. The Mali-G52 measured as ALU-bound
  (`~/.claude/docs/mobile-texture-sampling.md`), so on it 4 new samples may cost more than 5 old ones; measure before
  choosing the sample counts.
- Isotropic as whole fragment in the mobile model: 119 -> 112 (-6%); HG with 3 samples instead of 5: 297 -> 257 (-13%).
  The table path stays at 120 whatever the phase.

Not counted, possible on top (none verified in a dump):

| Step | Saves | Needs |
|---|---|---|
| kappa and p_min as material constants (`_FulumaPhase.w`, `_FulumaPointLightModel.w` are free) | 4 ALU + 2 SFU per HG fragment | C#: `PhaseConstants`, `ShaderModel` |
| alpha, beta, gamma and their products as material constants | 11 ALU per fragment, URP's falloff | a new material vector |
| K1^2 and 2 range^2 + padding as flat varyings, 1 / range^4 folded into the radiance | 4 ALU, isotropic range scaled without clip boxes | a second meaning for `radianceInverseRange2.w` and the slice's row; not worth a second path unless measured |
| `FulumaSceneDistance`: `rcp((z * depth + w) * dot(ray, forward))` instead of `LinearEyeDepth(...) / dot(...)` | 1 SFU in every light shader (spot, point, table), if the dump shows two divisions | shared file; rounding differs in the last bit |

## 4. HLSL

Replaces the block `#if defined(FULUMA_POINT_CLOSED_FORM)` ... `#else` of `FulumaPointLightScattering.hlsl`
(`FulumaPointUnityFalloff` to `FulumaPointLightScattering`). Signatures kept: `FulumaMakePointConstants(ray, range2,
inverseRange2)`, `FulumaPointPiece(ray, constants, near, far)`, `FulumaPointLightScattering(ray, range2, inverseRange2,
near, far)`. `python verify_*.py` emulate exactly these operations (`shader_emulation.py`, class `NewConstants`,
`new_piece`).

Edits outside the block:

- The three clip functions end with `value * constants.inverseH`: make it `value * constants.pieceScale`, and give the
  table's `FulumaPointConstants` a `pieceScale` equal to its `inverseH` (a piece is no longer "the integral in dphi":
  the range-scaled form keeps range^4 / H inside it and scales once by 1 / range^4).
- `FulumaPointWindowSquared`, `FulumaPointPhaseDeviation`, `FulumaTanPlusMinus` go.
- Sample counts: 4 and 2 (`FULUMA_POINT_ONE_SAMPLE`) below; 3 and 5 are written out too.

```hlsl
#if defined(FULUMA_POINT_CLOSED_FORM)
// ---------------------------------------------------------------------------------------------------------------------
// Closed form

// 1 for URP's falloff (window 1 - (d^2 / range^2)^2), 0 for the range-scaled one (window 1 - d^2 / range^2), without a
// keyword (_FulumaPointLightModel.z, the scale's constant term, is 1 only for URP's falloff).
float FulumaPointUnityFalloff()
{
    return _FulumaPointLightModel.z;
}

// atan2(y, x) in [0, pi] for y >= 0 and x, y not both 0, with the 5-term polynomial FXC's own atan2 uses (1.2e-5 rad),
// without the general atan2's sign handling.
float FulumaPointAtan2NonNegativeY(float y, float x)
{
    float ax = abs(x);
    float r = min(ax, y) / max(ax, y);
    float r2 = r * r;
    float p = r * (0.999866 + r2 * (-0.3302995 + r2 * (0.180141 + r2 * (-0.085133 + r2 * 0.0208351))));
    p = y > ax ? HALF_PI - p : p;
    return x < 0.0 ? PI - p : p;
}

#if defined(FULUMA_POINT_PHASE_HG)
// Samples of the Henyey-Greenstein part: 4, or 2 on Fast LODs (FULUMA_POINT_ONE_SAMPLE); 3 and 5 are written out below.
#if defined(FULUMA_POINT_ONE_SAMPLE)
#define FULUMA_POINT_PHASE_SAMPLES 2
#else
#define FULUMA_POINT_PHASE_SAMPLES 4
#endif

// The samples stop this many h past the ray's closest point to the lamp: behind it the phase is its back-scattering
// value within ~2%, which the closed form carries.
#define FULUMA_POINT_PHASE_CUT 4.0

// The samples' variable takes h no smaller than this fraction of the padded H (a ray through the lamp's center has
// h = 0); it also keeps the samples' smallest product inside float32.
#define FULUMA_POINT_PHASE_MIN_H 1.0e-3
#endif

// What every piece of one ray shares. With m = H^2 + s^2 (s: the offset from the ray's closest point to the lamp),
// ds / m = dphi / H and the window is a polynomial in m whose coefficients depend on the light only:
//   range scaled: window^2 range^4 / m = (K1 - m)^2 / m,  K1 = range^2 + padding
//   URP's (range units, x the lamp's padding): window^2 / m = m^3 + 2 alpha m^2 + gamma m - 2 alpha beta + beta^2 / m,
//     alpha = -2 x, beta = 1 - x^2, gamma = alpha^2 - 2 beta
// The pieces' integrals are multiplied by pieceScale (and the light's scale, FulumaPointLightScale).
struct FulumaPointConstants
{
    float pieceScale;       // 1 / range^4 (range scaled) or 1 / H (URP's falloff)
    float inverseH;
    float paddedH2;
    float inverseRange2;
    float angleScale;       // what a piece's angle is worth: K1^2 / H (range scaled), beta^2 (URP's falloff)
    float4 polynomial;      // range scaled: x = M = 2 K1 - H^2. URP's falloff: xyz = c0, c1, c2 of G, w = H / range^2
#if defined(FULUMA_POINT_PHASE_HG)
    float pMin;             // the phase straight back: (1 - g) / (1 + g)^2
    float2 phaseTerms;      // (1 + g)^2, (1 - g)^2
    float h2;               // h^2, kept above (FULUMA_POINT_PHASE_MIN_H H)^2
    float h;
    float k;                // the samples' variable t = w / (w + k): min((1 - g) / (1 + g), h / H)
    float quarterH2;        // h^2 / (4 range^2)
    float paddingTerm;      // (H^2 - h^2) / range^2
    float cut;              // the samples end at s = cut
    float sampleScale;      // the samples' sum times their interval's half width, in the pieces' units
#endif
};

// range2: range^2, inverseRange2: 1 / range^2 (per light, from the vertex stage).
FulumaPointConstants FulumaMakePointConstants(FulumaPointRay ray, float range2, float inverseRange2)
{
    // h^2 + (source radius * range)^2, or for a point lamp (padding 0) h^2 kept above (FULUMA_POINT_LAMP_MIN_H * range)^2,
    // which the padded lamp never reaches; as the chord table's rows.
    float paddedH2 = max(ray.h2 + s_FulumaPointPadding, FULUMA_POINT_LAMP_MIN_H * FULUMA_POINT_LAMP_MIN_H * range2);

    FulumaPointConstants constants;
    constants.paddedH2 = paddedH2;
    constants.inverseH = rsqrt(paddedH2);
    constants.inverseRange2 = inverseRange2;

    // The falloff is a material value: every pixel of a draw takes the same side.
    UNITY_BRANCH
    if (FulumaPointUnityFalloff() > 0.5)
    {
        float x = _FulumaPointLightModel.x;
        float alpha = -2.0 * x;
        float beta = 1.0 - x * x;
        float gamma = alpha * alpha - 2.0 * beta;
        float b = paddedH2 * inverseRange2;
        constants.polynomial = float4(
            b * (b * (b + 2.0 * alpha) + gamma) - 2.0 * alpha * beta,
            b * (b + (4.0 / 3.0) * alpha) + (1.0 / 3.0) * gamma,
            0.6 * b + 0.4 * alpha,
            paddedH2 * constants.inverseH * inverseRange2);
        constants.angleScale = beta * beta;
        constants.pieceScale = constants.inverseH;
    }
    else
    {
        float k1 = range2 + s_FulumaPointPadding;
        // range2 - h2 is the half chord's square the caller took the root of.
        constants.polynomial = float4(k1 + (range2 - ray.h2), 0.0, 0.0, 0.0);
        constants.angleScale = k1 * k1 * constants.inverseH;
        constants.pieceScale = inverseRange2 * inverseRange2;
    }

#if defined(FULUMA_POINT_PHASE_HG)
    // From (1 - g^2, 1 + g^2, 2g). kappa and pMin cost a division and an rsqrt here: material constants would save them.
    constants.phaseTerms = float2(_FulumaPhase.y + _FulumaPhase.z, _FulumaPhase.y - _FulumaPhase.z);
    float kappa = constants.phaseTerms.y / _FulumaPhase.x;
    float inverseOnePlusG = rsqrt(constants.phaseTerms.x);
    constants.pMin = _FulumaPhase.x * inverseOnePlusG * inverseOnePlusG * inverseOnePlusG;

    float h2 = max(ray.h2, FULUMA_POINT_PHASE_MIN_H * FULUMA_POINT_PHASE_MIN_H * paddedH2);
    constants.h2 = h2;
    constants.h = h2 * rsqrt(h2);
    constants.k = min(kappa, constants.h * constants.inverseH);
    constants.quarterH2 = 0.25 * h2 * inverseRange2;
    constants.paddingTerm = (paddedH2 - h2) * inverseRange2;
    constants.cut = FULUMA_POINT_PHASE_CUT * constants.h;

    // integral of f ds / m = (h k / (2 range^2)) * sum of f X / (m P^2 Q^2 / range^2) dt, brought to the pieces' units:
    // times range^4 (range scaled) or H (URP's falloff).
    float halfHK = 0.5 * constants.h * constants.k;
    constants.sampleScale = FulumaPointUnityFalloff() > 0.5
        ? halfHK * inverseRange2 * (paddedH2 * constants.inverseH)
        : halfHK * range2;
#endif
    return constants;
}

// The isotropic integral of window^2 over s0..s1 (ds = s1 - s0 >= 0), in closed form, before pieceScale.
float FulumaPointWindowIntegral(FulumaPointConstants constants, float s0, float s1, float ds)
{
    float product = s0 * s1;

    // tan(phi1 - phi0) = H ds / (H^2 + s0 s1); ds >= 0, so the angle is in [0, pi) and one atan gives it. Its second
    // argument is positive when ds is 0.
    float dphi = FulumaPointAtan2NonNegativeY(ds, (constants.paddedH2 + product) * constants.inverseH);

    UNITY_BRANCH
    if (FulumaPointUnityFalloff() > 0.5)
    {
        // (H / range^2) (s1 G(z1) - s0 G(z0)) + beta^2 dphi, z = s^2 / range^2.
        float2 z = float2(s0 * s0, s1 * s1) * constants.inverseRange2;
        float2 G = constants.polynomial.x + z * (constants.polynomial.y + z * (constants.polynomial.z + z * (1.0 / 7.0)));
        return constants.polynomial.w * (s1 * G.y - s0 * G.x) + constants.angleScale * dphi;
    }

    // K1^2 dphi / H + ds (q / 3 - M), q = s0^2 + s0 s1 + s1^2.
    float sum = s0 + s1;
    float q = sum * sum - product;
    return constants.angleScale * dphi + ds * (q * (1.0 / 3.0) - constants.polynomial.x);
}

#if defined(FULUMA_POINT_PHASE_HG)
// window^2 * (phase - pMin) * ds / (m dt) at the node t of the samples' variable, without the constant factors
// (sampleScale). With P = k t, Q = 1 - t: w = P / Q = (s + d) / h, so cos = (Q^2 - P^2) / X (X = P^2 + Q^2),
// d^2 = h^2 X^2 / (4 P^2 Q^2), m = d^2 + H^2 - h^2 and ds / m = (h k / 2) X / (m P^2 Q^2) dt.
float FulumaPointPhaseSample(FulumaPointConstants constants, float t)
{
    float Q = 1.0 - t;
    float P = constants.k * t;
    float P2 = P * P;
    float Q2 = Q * Q;
    float X = P2 + Q2;
    float PQ2 = P2 * Q2;

    float numerator = constants.quarterH2 * (X * X);                        // d^2 / range^2 * PQ2
    float denominator = numerator + constants.paddingTerm * PQ2;            // m / range^2 * PQ2
    float reciprocal = rcp(PQ2 * denominator);
    float x = numerator * denominator * reciprocal;                            // d^2 / range^2
    float window = (1.0 - x) * (1.0 + FulumaPointUnityFalloff() * x);

    // (b - m cos)^(-1/2) = sqrt(X / ((1 + g)^2 P^2 + (1 - g)^2 Q^2)).
    float q = X * rsqrt(X * (constants.phaseTerms.x * P2 + constants.phaseTerms.y * Q2));
    return window * window * (X * PQ2 * reciprocal) * (_FulumaPhase.x * q * q * q - constants.pMin);
}

// The integral of window^2 * (phase - pMin) over s0..s1 by Gauss-Legendre in t = h / (h + k (d - s)), in the pieces'
// units. The interval stops at constants.cut: a piece wholly behind it gets two equal ends and exactly 0.
float FulumaPointPhaseQuadrature(FulumaPointConstants constants, float s0, float s1)
{
    float sEnd = max(min(s1, constants.cut), s0);

    // d - s: no cancellation, s is at most FULUMA_POINT_PHASE_CUT h.
    float e0 = sqrt(constants.h2 + s0 * s0) - s0;
    float e1 = sqrt(constants.h2 + sEnd * sEnd) - sEnd;
    float t0 = constants.h / (constants.h + constants.k * e0);
    float t1 = constants.h / (constants.h + constants.k * e1);
    float center = 0.5 * (t0 + t1);
    float halfWidth = 0.5 * (t1 - t0);

#if FULUMA_POINT_PHASE_SAMPLES == 2
    float offset = 0.5773502692 * halfWidth;
    float sum = FulumaPointPhaseSample(constants, center + offset) + FulumaPointPhaseSample(constants, center - offset);
#elif FULUMA_POINT_PHASE_SAMPLES == 3
    float offset = 0.7745966692 * halfWidth;
    float sum = (8.0 / 9.0) * FulumaPointPhaseSample(constants, center)
              + (5.0 / 9.0) * (FulumaPointPhaseSample(constants, center + offset)
                               + FulumaPointPhaseSample(constants, center - offset));
#elif FULUMA_POINT_PHASE_SAMPLES == 4
    float inner = 0.3399810436 * halfWidth;
    float outer = 0.8611363116 * halfWidth;
    float sum = 0.6521451549 * (FulumaPointPhaseSample(constants, center + inner)
                                + FulumaPointPhaseSample(constants, center - inner))
              + 0.3478548451 * (FulumaPointPhaseSample(constants, center + outer)
                                + FulumaPointPhaseSample(constants, center - outer));
#else
    float inner = 0.5384693101 * halfWidth;
    float outer = 0.9061798459 * halfWidth;
    float sum = 0.5688888889 * FulumaPointPhaseSample(constants, center)
              + 0.4786286705 * (FulumaPointPhaseSample(constants, center + inner)
                                + FulumaPointPhaseSample(constants, center - inner))
              + 0.2369268851 * (FulumaPointPhaseSample(constants, center + outer)
                                + FulumaPointPhaseSample(constants, center - outer));
#endif
    return sum * (halfWidth * constants.sampleScale);
}
#endif

// The integral of window^2 * phase over the ray from t = near to t = far (near < far, both inside the sphere), before
// constants.pieceScale and the light's scale.
float FulumaPointPiece(FulumaPointRay ray, FulumaPointConstants constants, float near, float far)
{
    float s0 = near - ray.tClosest;
    float s1 = far - ray.tClosest;
    float integral = FulumaPointWindowIntegral(constants, s0, s1, far - near);

#if defined(FULUMA_POINT_PHASE_HG)
    // phase = pMin + (phase - pMin): the closed form carries the first term, samples the second.
    integral = constants.pMin * integral + FulumaPointPhaseQuadrature(constants, s0, s1);
#endif

    return integral;
}

// The glow of one light (before its radiance and FulumaPointLightScale) along the ray from t = near to t = far
// (near < far, both inside the sphere).
float FulumaPointLightScattering(FulumaPointRay ray, float range2, float inverseRange2, float near, float far)
{
    FulumaPointConstants constants = FulumaMakePointConstants(ray, range2, inverseRange2);
    return FulumaPointPiece(ray, constants, near, far) * constants.pieceScale;
}

#else
```

Notes on the code:

- Everything is `float`: the angle, the chord ends and the samples' P, Q need 32 bits (P^2 Q^2 m reaches 6e-30).
- A sample needs no `saturate` on the window: nodes lie strictly inside the piece, which lies inside the sphere.
- With clip boxes each piece pays the chord-end mapping again (2 `sqrt`, 2 divisions) plus its samples, as today each
  pays its `atan2`, `tan`s and samples.

## 5. atan

`atan_fit.py`, `verify_atan.py`. atan(r) on [0, 1] as r P(r^2):

| Polynomial | Max abs error, rad | Max relative error |
|---|---|---|
| FXC / Abramowitz-Stegun 4.4.49, 5 terms (`FulumaPointAtan2NonNegativeY`) | 1.2e-5 | 1.3e-4 (at r -> 0) |
| 5 terms fitted for relative error: 0.999973213, -0.331803083, 0.18572827, -0.092748066, 0.0242745848 | 2.7e-5 | 3.4e-5 |
| 4 terms, minimax: 0.999213741, -0.321174211, 0.146262576, -0.0389852215 | 8.1e-5 | 7.9e-4 |
| **Shared `FulumaAtan2NonNegativeY` (4 terms, spot lights)** | **2.1e-2** | **2.65e-2** |

- The shared polynomial is the 5-term one with its last term dropped, not a 4-term fit: at r = 1 it gives 0.76457
  instead of 0.78540. Its comment says ~1e-4 rad. That, not cancellation, raised the point closed form to 1.3-1.5%
  on 2026-11-30 (reproduced: worst ray 1.2-6.2% per scene, `output_atan.txt`). **Spot lights use it for every segment's width**
  (`FulumaSpotLightScattering.hlsl` lines 488 and 653): a segment spanning 45 or 135 degrees in phi is integrated
  2.65% short. The 4-term minimax coefficients above cost the same and are 250 times closer. Not changed here.
- The closed form's cancellation does magnify the atan's error, but only where the result is small against its
  terms: grazing rays (5.7% at 1.2e-5 rad, 22% with a true 4-term polynomial) and, mildly, short pieces (0.02-0.03%).
  A cheaper atan is therefore not an option, and removing the cancellation would need the integral's remainder
  atan(u) - u + u^3 / 3 at each chord end (two evaluations instead of one combined angle): more work, for dim rays.
- The relative-error 5-term fit costs the same as FXC's and cuts the worst error of depth-cut rays and short pieces
  from 0.02-0.03% to 0.004-0.011%, the grazing rays' from 5.6% to 3.0%; elsewhere it is 0.001% worse. Optional.

## 6. What did not work

| Idea | Outcome |
|---|---|
| Exact closed form for Henyey-Greenstein x window | The phase's measure is an elliptic integral of the second kind (section 2): none. |
| Gauss-Legendre in psi itself (`hg_explore.py`) | As accurate as t without the control variate (0.6-1.1% with 3 nodes), but an `atan` per chord end and a `tan` per node; fails in the lamp's core with an odd node count (the phase's step sits inside the interval). |
| y = sin(psi) = w / sqrt(w^2 + k^2), algebraic, exact flattening for s < 0 (`hg_explore2.py`) | Squeezes the back half of the chord into the last ~kappa^2 / 2 of the interval: 1.0-1.6% floor at g 0.8 whatever the node count. |
| The same variable from the padded angle (w = (s + D) / H, `hg_explore3.py`) | Works (0.2-0.6% with 4 nodes), but the phase then needs the true distance: 3 SFU per sample instead of 2, and 3-10% in the lamp's core. |
| No control variate (samples of the whole phase, no `atan2`, -16% by the hand count) | Fine from g 0.6 (0.3% with 4 nodes, 1.6% in the core), but 0.5-0.6% at g <= 0.3 where today's Accurate has 0.02-0.2%, 10-30% in the core, and it does not tend to the exact value as g -> 0. Float64 only (it needs the two-sided form of the chord-end mapping). A g-dependent variant choice could use it. |
| Keeping (phase - 1) as the control variate in the new variable | Its negative back half lands in the variable's compressed end: 8-33% at g >= 0.8. p_min makes the remainder vanish there. |
| Cut at 1-2 h instead of 4 h | Slightly better in the core, but pieces just behind the cut are up to 6% (g 0.3) short of their own value. 4 h: 1.6-2.3%. |
| Fewer SFU for the isotropic form | `rsqrt` for H and the atan's division stay: the angle is transcendental, and 1 / H multiplies it. |
| 4-term atan, half precision anywhere in the angle | 10 times the error for one `mad` (section 5); half would lose the chord ends. |
| Schlick's phase, Legendre series of the phase as richer control variates | Not tried numerically: Schlick is another phase (rejected for spots), the series needs ~20 terms at g 0.8 and an extra `atan` per term under padding. |

## 7. Risks and what to verify in Unity

- Costs are hand counts. Dump both shaders (`SpotLightShaderDump`, `dxbc_cost.py`), then measure on both phones: the
  samples trade SFU for ALU, which the cost model favors and the Mali-G52 may not.
- Isotropic: expect byte-different programs with pictures equal to the last bit or two of the half-float target;
  `FulumaPointLightRenderPassTests` (0.19-0.29% today) should not move.
- Henyey-Greenstein changes value by design (closer to the brute force and to the table). Tests pinned at 2.3% / 8.5%
  for g 0.3 should pass more tightly; a continuity check across the lamp's core is worth adding (the k = min(kappa,
  h / H) switch is continuous, its derivative is not).
- `UNITY_BRANCH` on the falloff now appears in the constants and in the piece (uniform, so coherent); FXC may flatten
  one of them: check the dump.
- The sample count per quality is a product decision: 4 / 2 keeps today's costs, 3 for Accurate saves ~13% of the
  fragment and is better than today's Accurate from g ~0.5 only (the pass could pick the count from g).

## 8. On device (2026-12-04)

All three changes were implemented as the default for this A/B; the old code was reachable through temporary switches
in `Shaders/Analytical/ShaderLibrary/FulumaLightConstants.hlsl` (`FULUMA_PROTOTYPE_OLD_POINT_ISOTROPIC`,
`FULUMA_PROTOTYPE_OLD_POINT_HG`, `FULUMA_PROTOTYPE_OLD_ATAN2`; removed after the decision below, where Fast went back to
its old rule).

- Point closed form (as measured): section 4's code, with **3 samples on Accurate LODs and 2 on Fast ones**. kappa and p_min are
  material constants (`_FulumaPhase.w`, `_FulumaPointLightModel.w`: `FulumaPointLightRenderPass.ClosedFormPhase`,
  `ClosedFormModel`), not per pixel; the clip box paths scale a piece by `constants.pieceScale` (the table's constants
  have one too, equal to `inverseH`). The point shader keeps its own 5-term `FulumaPointAtan2NonNegativeY` (no guard).
- Spot lights: `FulumaAtan2NonNegativeY` takes the 4-term minimax coefficients. Only programs that read it change, and
  only in their three constants: Fast (one sample per segment: its width) and the inner cone table's penumbra; 34 of the
  50 dumped spot programs are byte-identical. Accurate's quadrature is a ratio of sums, so the width's error cancelled
  there anyway.

DXBC (`SpotLightShaderDump`, `fxc -dumpbin`, `dxbc_cost.py`, outside pass, longest path, ALU / SFU, mobile model):

| Variant | A (old) | B (new) |
|---|---|---|
| Isotropic | 131 / 5 (151) | 121 / 5 (141) |
| HG Accurate (A: 5 phi samples, B: 3) | 231 / 28 (343) | 246 / 16 (310) |
| HG Fast (A: 3 phi samples, B: 2) | 193 / 19 (269) | 215 / 14 (271) |
| Isotropic, one clip box | 194 / 9 (230) | 184 / 9 (220) |
| HG, general clip boxes | 555 / 41 (719) | 568 / 29 (684) |

### Builds

`FulumaProfilingBuild.BuildAndroidClosedFormPlayer` (`-executeMethod FulumaProfilingBuild.BuildAndroidClosedFormFromCommandLine`):
Vulkan only, Custom stripping set for the build only (`ClosedFormSpotVariants`, `ClosedFormPointVariants`,
`ClosedFormPointExclusions`, light buffer pinned like the registry build), `Builds/Profiling/Fuluma_closedform.apk`, the
profiling application id. Kept (stripping report): **spot 16 of 17,280** (depth texture or input attachment x isotropic /
HG x Accurate / Fast, inner cone table on, unprofiled, no clip boxes, structured buffers), **point 12 of 5,760** (depth
texture or input attachment x closed form isotropic Accurate, HG Accurate, HG Fast), **light buffer 6 of 14**. Packed
shaders: spot 88 KB, point 25 KB (A) / 24 KB (B). A = all three switches on (`Fuluma_closedform_A.apk`, 167 s with the
platform switch), B = new (`Fuluma_closedform_B.apk`, 22 s). Both depth sources are kept because the runs don't log
which one the phone's driver gets.

### Method

`Builds/Profiling/closedform_ab.sh <rounds>`: three interleaved rounds per phone (install A, all configurations, install
B, all configurations; every install checked by its result and `lastUpdateTime`), 22 s per run with frozen lights,
Mali GPU active cycles of the last 3 s, thermal status 0 before every run (all 84 runs started and ended at 0).
Pinned: `-fulumaOccluders 300 -fulumaMsaa 1 -fulumaLightBufferScale 1 -fulumaFalloff RangeScaled -fulumaGlare None`.
Point: 1024 point lights, no spot lights, `-fulumaPointClosedForm`, LODs on with the built-in octahedron LODs all Accurate
(`-fulumaPointFastFromLod 3`) or all Fast (`0`), 464 drawn. Spot: 1024 spot lights, `-fulumaSpotLut`, all Accurate
(`-fulumaFastFromLod 3`) or all Fast (`0`), 433 drawn. HG at g 0.8. Picture: mean |A - B| of the screenshots (0-255,
the stats overlay masked); A-A / B-B are round 1 vs round 2 of one build.

### Xiaomi 15C (Mali-G52 MC2), M cycles per frame, mean of 3 rounds (min-max)

| Config | A | B | Delta | Picture A-B | A-A / B-B |
|---|---|---|---|---|---|
| point isotropic | 56.14 (55.50-56.48) | 54.85 (54.46-55.26) | **-2.3%** | 0.00 | 0.07 / 0.00 |
| point HG g 0.8 Accurate | 125.41 (120.56-129.84) | 119.80 (117.42-122.70) | **-4.5%** | 1.51 | 0.22 / 0.23 |
| point HG g 0.8 Fast | 94.13 (93.72-94.55) | 103.89 (102.65-105.92) | **+10.4%** | 4.23 | 0.23 / 0.25 |
| spot Accurate isotropic | 36.54 | 36.29 | -0.7% | 0.02 | 0.02 / 0.02 |
| spot Accurate HG g 0.8 | 40.13 | 40.06 | -0.2% | 0.05 | 0.02 / 0.05 |
| spot Fast isotropic | 17.41 | 17.41 | 0.0% | 0.03 | 0.04 / 0.02 |
| spot Fast HG g 0.8 | 17.79 | 17.79 | 0.0% | 0.03 | 0.05 / 0.02 |

### Xiaomi 11T (Mali-G77 MC9)

| Config | A | B | Delta | Picture A-B | A-A / B-B |
|---|---|---|---|---|---|
| point isotropic | 19.63 (19.59-19.67) | 19.41 (19.39-19.43) | **-1.1%** | 0.00 | 0.11 / 0.00 |
| point HG g 0.8 Accurate | 42.55 (42.30-42.92) | 39.25 (39.04-39.42) | **-7.7%** | 1.54 | 0.00 / 0.07 |
| point HG g 0.8 Fast | 33.31 (33.08-33.46) | 34.41 (34.16-34.54) | **+3.3%** | 4.33 | 0.00 / 0.00 |
| spot Accurate isotropic | 10.15 | 10.13 | -0.2% | 0.00 | 0.01 / 0.01 |
| spot Accurate HG g 0.8 | 10.89 | 10.87 | -0.2% | 0.03 | 0.04 / 0.03 |
| spot Fast isotropic | 5.41 | 5.43 | +0.3% | 0.02 | 0.02 / 0.00 |
| spot Fast HG g 0.8 | 5.55 | 5.54 | -0.2% | 0.04 | 0.00 / 0.02 |

- Isotropic point lights: 1-2% cheaper, the same picture (0.00). Spot lights: no cost change, pictures within the
  noise (the atan changes only Fast's segment widths and the table penumbra).
- HG Accurate (3 rational-variable samples instead of 5 phi samples): 4.5% / 7.7% cheaper and closer to the brute
  force. HG Fast (2 instead of 3): **10.4% more on the Mali-G52, 3.3% more on the G77**, as section 3 warned (the
  G52 weighs the extra ALU more than the 4 x SFU model; its DXBC is 215 / 14 against 193 / 19). The B Fast picture is
  far closer to B Accurate (mean |Fast - Accurate| 0.74 of 255 on the 15C) than A's Fast was to A's Accurate (2.34).
- Pictures at g 0.8: B is darker on average where the change shows (15C, signed mean of B - A outside the overlay:
  -1.4 Accurate, -3.0 Fast of 255; 28% / 51% of those pixels darker by more than 2, none / 8% brighter), up to 2.2 and
  6.8 of 255 in the worst ninth of the screen. The render tests at g 0.8 put B within 1-3% (Accurate) of the brute
  force, so the old rule overestimated this far view.

### Tests (6000.7 EditMode)

1222 tests: 1160 pass, 62 skipped, 0 fail (baseline 1212 / 1150 / 62; ten tests added). Worst pixel against the brute
force, before -> after:
- Isotropic: unchanged (0.17-0.29%, the GPU's ~0.2%; total 0.12-0.16%). New
  `Render_ClosedForm_Isotropic_MatchesBruteForceWithinTheGpusRounding` (both falloffs x both lamps, camera 0.06 range
  from the lamp and off axis): 0.19-0.20%, tolerance 0.5% (total 0.3%).
- HG g 0.3 Accurate: camera inside 2.34 -> 0.53%, outside 0.45 -> 1.55%, clip boxes 0.59 -> 1.80%, Unity falloff
  outside 0.87 -> 2.59% (3 samples are worse than 5 phi samples below g ~0.5 outside the light, as section 2 says);
  tolerances kept at 5%.
- HG g 0.3 Fast: 8.50 -> 4.53% (total 0.55 -> 0.14%): tolerance 12 -> 6%, total 5 -> 1%.
- New `Render_ClosedForm_StrongForwardScattering_MatchesBruteForce` (g 0.8; outside / inside / 0.06 range from the
  lamp): Accurate 3.0 / 0.9 / 2.2%, Fast 6.3 / 2.7 / 14.1% (totals 2.7 / 0.1 / 0.9% and 1.6 / 1.2 / 5.7%).
- Spot lights: every brute-force test passes; changes are within +-0.1 percentage point (Fast only), none tightened.

### Decision (user, 2026-12-04)

Kept: the isotropic form in s and the new Henyey-Greenstein Accurate (3 rational-variable samples): "a good step up in
quality at high anisotropy; a bit higher mean at low anisotropy is fine". Archived: the new Fast (2 rational-variable
samples, also with the cheaper chord-end mapping), for its +10.4% on the 15C (`Fuluma/Assets/Archive/PointLightHgFast/`).
Fast is again the closed form plus 3 Gauss-Legendre nodes in phi of window^2 x (phase - 1), now on top of the new
isotropic form (the isotropic part is the same within 1.5e-6, so Fast's accuracy is the old Fast's: 0.25 / 1.1 / 10.5 /
46% mean at g 0.1 / 0.3 / 0.8 / 0.95). kappa and p_min stay material constants; only Accurate reads them. The spot
lights' atan fix stays. Every temporary switch is gone.

Cheaper chord-end mapping (one `rcp` of D0 D1 for both ends, D = h + k e; center h (D0 + D1) / (2 D0 D1), half width
h k (e0 - e1) / (2 D0 D1)): `verify_hg_fast.py` (`output_hg_fast.txt`) puts it within 0.0003-0.0029% of the two
divisions at every g and at ranges 0.01, 7.3 and 10000, so its accuracy is the archived Fast's. By hand it saves one SFU
for about two ALU per piece (under 1% of the Fast program in the mobile model). Measured on the phones after the
decision (`Builds/Profiling/cheapfast_ab.sh`, A = the shipped code, B = the same with a temporary switch for the
one-reciprocal 2-sample Fast; HG g 0.8, 3 interleaved rounds, thermal status 0, HG Accurate as the control):

| Phone | Shipped Fast (3 phi samples) | One-reciprocal 2-sample Fast | Delta | Control (Accurate) |
|---|---|---|---|---|
| Xiaomi 15C | 95.03 M | 104.74 M | +10.2% | +0.8% |
| Xiaomi 11T | 33.54 M | 35.86 M | +6.9% | -0.5% |

No gain over the two divisions (+10.4% / +3.3% in the first A/B): archived with the rest
(`Fuluma/Assets/Archive/PointLightHgFast/README.md`), switch removed. Pictures: Fast 4.2-4.3 of 255 apart (the rule),
the control 0.1-0.2 (noise).

Tests after the decision: the Fast brute-force tests expect the phi rule again: g 0.3 camera inside 8.50% worst pixel,
0.55% total (tolerance back to 12% / 5%, the same numbers as before the change, so Fast's phi samples on the new
isotropic form match the old Fast); g 0.8 Fast 19.3 / 27.4 / 13.8% worst pixel and 4.5 / 15.7 / 4.0% total (outside /
inside / at the lamp), kept with tolerances 25 / 35 / 20% and 7 / 20 / 6% as a guard on its known error. Accurate's
numbers are unchanged.

## Scripts (`docs/dev/Scripts/PointLight/ClosedFormStudy/`)

| File | What it does |
|---|---|
| `reference.py` | The model, the float64 brute force (panels logarithmic towards the closest point), the test scenes |
| `shader_emulation.py` | Float32 emulation, operation by operation, of today's closed form and of section 4's code |
| `scenes32.py` | World-space float32 fragments of the scenes and their reference |
| `verify_isotropic.py`, `verify_hg.py`, `verify_atan.py`, `verify_ranges.py` | The tables above (`output_*.txt` are their saved outputs; `verify_hg.py summary` takes ~15 minutes) |
| `atan_fit.py` | Errors of the atan polynomials and the fits |
| `hg_explore.py` ... `hg_explore4.py` | The float64 explorations behind section 2 and section 6: psi, y, the padded and the true rational variable |
