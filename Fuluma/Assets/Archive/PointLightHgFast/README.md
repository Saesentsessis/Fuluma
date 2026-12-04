# Archived Henyey-Greenstein Fast rule for the point closed form

Not part of the package (`Assets/root`): kept for reference only. Nothing includes these files; the `.txt` extension keeps
Unity from compiling them.

On 2026-12-04 the point closed form (`Shaders/Analytical/PointLight/FulumaPointLightScattering.hlsl`, unprofiled point
lights with the feature's Point Light Lookup Table off) got the study's new form (`docs/dev/PointLightClosedFormStudy.md`):
the isotropic integral in s, and for Henyey-Greenstein the phase straight back (p_min) times the closed form plus
Gauss-Legendre samples of (phase - p_min) in a rational variable t = h / (h + k (d - s)) that flattens the forward peak.
Accurate LODs took 3 samples, Fast LODs (`_FULUMA_ONE_SAMPLE`) 2. The user kept the new isotropic form and the new
Accurate, and archived the new Fast: on the phones it cost more than the Fast it replaced (closed form + 3 Gauss-Legendre
nodes in phi of window^2 x (phase - 1)), which is again the shipped Fast.

| File | What it is |
|---|---|
| `FulumaPointLightScattering.hlsl.txt` | The scattering include as it was during the first A/B, with temporary switches: the 2-sample Fast with one reciprocal for both chord ends (default there), the 2-sample Fast with two divisions (`FULUMA_PROTOTYPE_CURRENT_POINT_HG_FAST`), and the old closed form (`FULUMA_PROTOTYPE_OLD_POINT_ISOTROPIC`, `_OLD_POINT_HG`) |
| `FulumaLightConstants.hlsl.txt` | Where those switches lived (all commented out) |
| `verify_hg_fast.py.txt` | Float32 emulation of both 2-sample mappings against the float64 brute force; runs from `docs/dev/Scripts/PointLight/ClosedFormStudy/` (where it also lives as `verify_hg_fast.py`) |

## Accuracy

Mean of the scenes' mean relative errors / worst 99th percentile (%), both lamps and both falloffs, range 7.3
(`verify_hg.py summary`, `verify_hg_fast.py summary`; the same at ranges 0.01 and 10000):

| g | Shipped Fast (3 nodes in phi) | Archived Fast (2 rational samples) | New Accurate (3 rational samples) |
|---|---|---|---|
| 0.1 | 0.25 / 5.5 | 0.80 / 4.3 | 0.28 / 4.1 |
| 0.3 | 1.14 / 6.6 | 1.95 / 8.1 | 0.58 / 2.8 |
| 0.6 | 6.47 / 19.5 | 2.93 / 10.2 | 0.94 / 4.0 |
| 0.8 | 10.5 / 38.1 | 3.81 / 13.3 | 1.14 / 4.3 |
| 0.95 | 46.2 / 145 | 4.79 / 15.1 | 1.22 / 3.6 |

The one-reciprocal mapping matches the two divisions within 0.003% (float32 rounding). Render tests (6000.7, g 0.3,
camera inside the light): worst pixel 8.5% shipped Fast, 4.5% archived Fast.

## Cost on the phones

1024 point lights in closed form, HG g 0.8, every LOD Fast, 300 occluders, full resolution, no MSAA; three interleaved
rounds, thermal status 0, Mali GPU active cycles per frame (`Builds/Profiling/closedform_ab.sh`):

| Phone | Shipped Fast | Archived Fast (two divisions) | Delta |
|---|---|---|---|
| Xiaomi 15C (Mali-G52) | 94.13 M | 103.89 M | +10.4% |
| Xiaomi 11T (Mali-G77) | 33.31 M | 34.41 M | +3.3% |

DXBC (outside pass, longest path, ALU / SFU): shipped Fast 193 / 19, archived Fast 215 / 14. The rational samples trade
SFU for ALU, and the Mali-G52 weighs ALU more than the 4 x SFU model assumed.

The one-reciprocal mapping (one `rcp` of D0 D1 for both chord ends instead of two divisions; by hand one SFU fewer for
about two ALU more per piece) was measured afterwards on its own A/B (`Builds/Profiling/cheapfast_ab.sh`: A = the
shipped code, Fast with 3 phi samples on the new isotropic form; B = the same with the temporary switch
`FULUMA_PROTOTYPE_CHEAPER_POINT_HG_FAST`; same scene and method, HG Accurate as the control):

| Phone | Shipped Fast | One-reciprocal 2-sample Fast | Delta | HG Accurate control A -> B |
|---|---|---|---|---|
| Xiaomi 15C (Mali-G52) | 95.03 M (94.76-95.20) | 104.74 M (102.36-105.96) | +10.2% | 118.76 -> 119.70 M (+0.8%, noise) |
| Xiaomi 11T (Mali-G77) | 33.54 M (33.49-33.58) | 35.86 M (35.78-36.00) | +6.9% | 39.90 -> 39.70 M (-0.5%) |

It saves nothing on the 15C against the two divisions (+10.2% vs +10.4%) and is worse on the 11T (+6.9% vs +3.3%, a
separate session). Pictures: mean |A - B| 4.2-4.3 of 255 for Fast (the rule's own change), 0.1-0.2 for the control
(round-to-round noise 0.0-0.2). Archived with the rest; the switch was removed from the package.
