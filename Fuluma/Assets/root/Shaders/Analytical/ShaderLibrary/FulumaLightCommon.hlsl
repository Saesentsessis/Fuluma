#ifndef FULUMA_LIGHT_COMMON_INCLUDED
#define FULUMA_LIGHT_COMMON_INCLUDED

// Pieces every analytical light shares (spot and point): the light model's constants, the profile remap's addressing,
// color decoding, the phase function and a cheap atan2. Needs URP's Core.hlsl before the include.

// FULUMA_SOURCE_RADIUS, FULUMA_POINT_LAMP_MIN_H.
#include "FulumaLightConstants.hlsl"

// Profile remap textures (FulumaSpotLightRenderPass / FulumaPointLightRenderPass ProfileRemapWidth): rows of 256 slots, so the
// store's 65535 profile slots fit in 256 rows (OpenGL ES 3.0 guarantees 2048 texels per side).
#define FULUMA_PROFILE_REMAP_WIDTH 256u
#define FULUMA_PROFILE_REMAP_SHIFT 8u

// The texel of profile slot s in a remap texture: (s & 255, s >> 8).
int3 FulumaProfileRemapTexel(uint slot)
{
    return int3(slot & (FULUMA_PROFILE_REMAP_WIDTH - 1u), slot >> FULUMA_PROFILE_REMAP_SHIFT, 0);
}

float4 FulumaDecodeRGBA8(uint packed)
{
    return float4(packed & 0xFF, (packed >> 8) & 0xFF, (packed >> 16) & 0xFF, packed >> 24) / 255.0;
}

// Henyey-Greenstein relative to isotropic scattering (4 pi p), from the cosine of the scattering angle: with constants =
// (1 - g^2, 1 + g^2, 2g), a / (b - m c)^1.5 (FulumaSpotLightRenderPass.PhaseConstants). The angle needs no light
// direction: light leaves the lamp toward the sample (direction p / d) and scatters back along the ray, so
// cos = dot(p / d, -ray) = -s / d.
float FulumaPhaseHG(float cosScatter, float3 constants)
{
    float r = rsqrt(constants.y - constants.z * cosScatter);
    return constants.x * r * r * r;
}

// atan2(y, x) for y >= 0, in [0, pi]: odd polynomial on [0, 1] and two reflections, without the general atan2's sign
// handling. The polynomial is the 4-term minimax fit of atan(r) / r (max error 8.1e-5 rad; docs/dev/PointLightClosedFormStudy.md,
// "atan"): until 2026-12-04 it was the 5-term Abramowitz-Stegun polynomial without its last term, 2.1e-2 rad off at r = 1.
float FulumaAtan2NonNegativeY(float y, float x)
{
    float ax = abs(x);
    float r = min(ax, y) * rcp(max(max(ax, y), 1.0e-30));
    float r2 = r * r;
    float p = r * (0.999213741 + r2 * (-0.321174211 + r2 * (0.146262576 + r2 * -0.0389852215)));
    p = y > ax ? HALF_PI - p : p;
    return x < 0.0 ? PI - p : p;
}

#endif // FULUMA_LIGHT_COMMON_INCLUDED
