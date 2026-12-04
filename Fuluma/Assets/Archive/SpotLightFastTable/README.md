# Archived spot light qualities with the lookup table: prototype A and Balanced

Not part of the package (`Assets/root`): kept for reference only.

| File | What it is |
|---|---|
| `FulumaSpotOneSampleTable.hlsl.txt` | Prototype A's shader function |
| `fasttable_matrix.sh.txt` | The phone script that measured A and B4 (Balanced's first form) |
| `Balanced.patch.txt` | The whole `LightQuality.Balanced` change in its last form (continuous, trapezoid in phi): shader, runtime, stripping, tests, dev tools. A `git diff` against commit `6df4cc3`; `git apply` it there to bring Balanced back. It also carries a few unrelated dev-tool changes of the same day that were kept (shader dump entries for the table and Fast variants, the shader memory line in the stress test, `LogShaderSizes` and the Automatic-stripping player in `FulumaProfilingBuild`) |
| `BalancedTests.cs.txt` | Balanced's tests as they stood: brute-force accuracy, the continuity test, the side-by-side gallery, Balanced without the table, the default LODs |
| `balanced_matrix.sh.txt` | The phone script that measured Balanced against Accurate and Fast |

Every number, view and decision: `docs/dev/LookupTextures.md`, "Fast spot lights with the table" and "Balanced's
seam".

## Prototype A (2026-12-03)

Fast spot lights (`_FULUMA_ONE_SAMPLE`: one sample per ray, no inner cone) reading the lookup table: the table gives the
integral of window^2 * phase between any two points of a ray (two fetches), so A took the whole segment's table integral
and multiplied it by Fast's closed-form mean of the angular falloff (`FulumaSpotFalloffProfile`) at the segment's middle.
No inner cone, no new varyings: 162 DXBC instructions against Fast's 157 (165 with Henyey-Greenstein: the phase is in the
table).

**Dropped (user, 2026-12-03):** cheap but no better overall: more accurate toward the lamp at high anisotropy, less from
the side, and inside the cone as far off as Fast (the falloff's mean is the part that is wrong there). Worst / mean per
pixel against the brute force:

| View | Fast | A |
|---|---|---|
| side, g 0 / 0.7 / 0.9 | 14.4/5.0, 9.0/3.9, 10.9/7.2 | 7.4/3.3, 12.0/5.5, 14.8/9.9 |
| behind and above the light, g 0.7 | 10.7/4.4 | 20.1/9.7 |
| facing the lamp, g 0.7 / 0.9 | 33.6/15.8, 75.8/33.2 | 39.6/28.0, 48.4/35.4 |
| inside the cone, g 0.8 / 0.9 / 0 | 56.3/44.6, 76.0/52.2, 18.6/17.3 | 40.2/36.3, 44.8/38.3, 20.7/19.9 |

GPU Mcycles per frame (1024 static spot lights, every LOD Fast, 300 occluders, full resolution, 2 rounds): Xiaomi 15C
(Mali-G52) 17.38 -> 18.39 isotropic (+5.8%), 17.89 -> 18.38 at g 0.8 (+2.7%); Xiaomi 11T (Mali-G77) 5.41 -> 5.96 (+10%),
5.53 -> 5.93 (+7%).

## Balanced (2026-12-03 to 2026-12-04)

A third quality, `LightQuality { Accurate = 0, Balanced = 1, Fast = 2 }` (keyword `_FULUMA_BALANCED` in the quality
multi_compile; Fast's lean ray, `FULUMA_ONE_SAMPLE_PATH` for both): the ray split at the inner cone (intersection in the
fragment), the inner part from the table exactly, each penumbra part in two halves, each its table integral times the
mean of the angular falloff saturate(x)^2. Needed the table: with it off the pass drew Balanced LODs as Fast. Defaults
were LOD 0 Accurate, LOD 1 Balanced, then Fast.

- **B4** (first shipped form): rays missing the inner cone took Fast's one sample. The user saw a seam where view rays
  start touching the inner cone (two estimators); a continuity test (Balanced over the brute force, neighbor-to-neighbor
  steps, 128 x 128) found 10-19% jumps in three of five views.
- **Continuous** (last form): one formula for every ray, near -> A -> B -> far; a miss splits at the falloff's peak along
  the ray (s = axialSlope h^2 / axialClosest), so hit and miss meet at tangency. The penumbra halves' middle point is
  placed evenly in the airlight angle phi (rays passing near the lamp). Steps 0.3-3.6% (Accurate's own 0.2-4.2%),
  accuracy ~5% worst / 2.4% mean. Simpson's rule (quarter points) was more accurate (3.5 / 1.1%) but cost as much as
  Accurate.

**Dropped (user, 2026-12-04):** no measurable gain. It looks like Accurate (except a slightly dimmer band near the apex
in a ratio map) and costs about as much: every LOD Balanced, GPU Mcycles, 3 rounds:

| | Accurate + table | Balanced (continuous) | Fast |
|---|---|---|---|
| Xiaomi 15C (Mali-G52), isotropic / g 0.8 | 36.57 / 39.86 | 32.86 / 32.59 | 17.37 / 17.84 |
| Xiaomi 11T (Mali-G77), isotropic / g 0.8 | 10.19 / 10.86 | 10.13 / 10.12 | 5.39 / 5.54 |

`LightQuality` went back to `{ Accurate = 0, Fast = 1 }` and the default LODs to all Accurate (user's pick).
