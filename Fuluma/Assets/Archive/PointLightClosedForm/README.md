# Archived point light closed form

Not part of the package (`Assets/root`): kept for reference only. Nothing includes these files; the `.txt` extension keeps
Unity from compiling the shader.

The four files are `Shaders/Analytical/PointLight/` as it was at commit `cdabc41` (2026-12-02), when point lights had two
paths: the closed form below, and the pre-integrated chord table (`_FULUMA_LUT`), opt-in through the render feature's
**Point Light Lookup Table**. On 2026-12-02 the user made the table the only path (light profiles need it; "LUTs look too
good to not use them"; isotropic through the table costs +2-4% GPU cycles on OpenGL ES phones, accepted).

What the closed form did (study: `docs/dev/PointLightModel.md`):

| Part | What it did |
|---|---|
| `FulumaPointWindowIntegral` | The isotropic chord integral of the range window squared, exact: the window is a polynomial in u = tan(φ) and each power integrates in closed form. Within 1e-6 in float32, also for a point lamp and URP's falloff (`_FULUMA_FALLOFF_UNITY`). |
| `FulumaPointPhaseQuadrature` (`_FULUMA_PHASE_HG`) | Henyey-Greenstein's deviation from isotropic, window² × (phase − 1), by Gauss-Legendre in φ over the chord: 5 nodes (Accurate) or 3 (Fast, `_FULUMA_ONE_SAMPLE`, the LOD's `LightQuality`). About 0.2% mean at g 0.3, 2.4% at g 0.6, ~20-25% off from g 0.8 (the forward peak is too narrow for few nodes). |
| `FulumaPointAtan2NonNegativeY` | atan2 for y ≥ 0 with FXC's 5-term polynomial: the shared 4-term one was magnified to 1.3-1.5% error by the closed form's cancellation. |

Cost (outside pass fragment, DXBC instructions, before the removal): closed form isotropic 96, HG 169, the table 89. Mali GPU cycles per frame, 1024 point lights, g 0.8 (`docs/dev/LookupTextures.md`): table 17.5 M vs closed
form HG Accurate 39.1 M (Mali-G77, Vulkan), 53.5 M vs 112.5 M (Mali-G52); OpenGL ES 3.2 isotropic closed form 15.94 M vs
table 16.64 M (G77), 58.34 M vs 59.61 M (G52).
