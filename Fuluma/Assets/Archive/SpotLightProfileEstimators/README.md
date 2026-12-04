# Archived profiled spot light estimators: option 1 and the angular profile in ALU

Not part of the package (`Assets/root`): kept for reference only. Copies of the files as they stood on 2026-12-04 with
every measured option behind temporary switches (`FULUMA_SPOT_PROFILE_SIMPSON`, `FULUMA_SPOT_PROFILE_ANGULAR_TEXTURE` in
`FulumaSpotLightScattering.hlsl.txt`).

| File | What it is |
|---|---|
| `FulumaSpotLightScattering.hlsl.txt` | The profiled block with every option: option 1 (`FulumaSpotWeightedPart` per penumbra part: a 3-point Gauss-Legendre mean of P in phi weighted by the table's own weight, the radial proxy times the profile's phase, times one table difference; 4 table fetches, 3 on misses), option 3 (Simpson with P as a polynomial), the angular texture path that stayed, and the weighted Fast path |
| `FulumaSpotLightInput.hlsl.txt` | `_FulumaSpotProfileData` (five float4 rows per profile index) and the packed slice + profile varying |
| `SpotLightProfileFit.cs.txt` | The least-squares fits: P as a degree 7 polynomial in sqrt(x) with P(0) and P(1) exact (`FitAngular`), the radial proxy in d / range, the phase row |

**Why archived (user, 2026-12-04):** on the phones the ALU that replaced the angular texture cost more than the fetches.
Option 1 was the most accurate (Unity tests: worst <= 0.8%, mean <= 0.2%, neighbour steps <= 0.49%) but cost
16.21 / 56.9 Mcycles (11T / 15C) against unprofiled Accurate's 10.19 / 36.6; option 3 (Simpson, P in ALU) 15.2 / 45.9
against the texture Simpson's 14.13 / 43.91. The texture Simpson with the miss and empty-part branches (12.72 / 41.91)
was kept. Numbers and the Fable 5.2 studies: `docs/dev/LookupTextures.md`, "Cutting the texture reads", scripts in
`docs/dev/Scripts/SpotProfile/`.
