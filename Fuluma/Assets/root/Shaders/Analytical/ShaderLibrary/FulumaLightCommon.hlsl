#ifndef FULUMA_LIGHT_COMMON_INCLUDED
#define FULUMA_LIGHT_COMMON_INCLUDED

// Pieces every analytical light shares (spot and point): the light model's constants, color decoding, the phase function
// and a cheap atan2. Needs URP's Core.hlsl before the include.

// Source size as a fraction of the range: keeps 1 / d^2 finite at the lamp.
#define FULUMA_SOURCE_RADIUS 0.02

// _FULUMA_POINT_LAMP: the closest a ray's line is taken to pass by the lamp, as a fraction of the range.
#define FULUMA_POINT_LAMP_MIN_H 1.0e-4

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

// atan2(y, x) for y >= 0, in [0, pi]: odd polynomial on [0, 1] (max error ~1e-4 rad) and two reflections, without the
// general atan2's sign handling.
float FulumaAtan2NonNegativeY(float y, float x)
{
    float ax = abs(x);
    float r = min(ax, y) * rcp(max(max(ax, y), 1.0e-30));
    float r2 = r * r;
    float p = r * (0.9998660 + r2 * (-0.3302995 + r2 * (0.1801410 + r2 * -0.0851330)));
    p = y > ax ? HALF_PI - p : p;
    return x < 0.0 ? PI - p : p;
}

#endif // FULUMA_LIGHT_COMMON_INCLUDED
