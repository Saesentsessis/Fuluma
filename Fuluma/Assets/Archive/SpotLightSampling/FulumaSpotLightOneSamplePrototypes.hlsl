#ifndef FULUMA_SPOT_LIGHT_CHEAP_FORWARD_PASS_INCLUDED
#define FULUMA_SPOT_LIGHT_CHEAP_FORWARD_PASS_INCLUDED

// ARCHIVED (2026-11-30), not compiled or included anywhere: the one-sample prototypes of docs/dev/CheapSpotLight.md, as
// they were at commit 5c22651 (branch dev/spot_light_quality), written against the package's forward pass of that time.
// LEAN shipped as SpotLightQuality.Fast (_FULUMA_ONE_SAMPLE); the others were rejected (see README.md here). The empty
// floor fragment, the dev shader that wired these keywords (Hidden/Fuluma/Dev/SpotLightCheap), its dump tool, render test
// and the stress-test switch were deleted; git history has them.
//
// Prototype fragment programs for a cheap spot light variant. Not part of the package: the vertex stage, data access and
// helpers came from the package's forward pass unchanged; only the fragment differed.
//
// Global keywords picked the prototype (CheapSpotLightPrototypeTests / CheapSpotLightDump set them):
//   FULUMA_CHEAP_ONE_SAMPLE     exact outer cone + cap, no inner cone; one sample at the airlight-angle midpoint times
//                               the closed-form inverse-square integral, angular falloff averaged by FulumaCheapProfile.
//   FULUMA_CHEAP_ONE_SAMPLE_ENDS  the same, but where the ray starts inside the cone (camera) or ends inside it (scene
//                               depth) the profile is a quadratic through the falloff at both ends and the middle.
//   FULUMA_CHEAP_PROXY_ENDS     one sample + profile, ray ends from the proxy fragment and the cone's roots without the
//                               validity tests of the capped-cone intersection.
//   FULUMA_CHEAP_ONE_SEGMENT    the current 3-point quadrature on one segment (no split at the inner cone).
//   FULUMA_CHEAP_LEAN           proxy ends, one sample + profile, perspective terms from the vertex stage, cheaper atan2.
//   FULUMA_CHEAP_MIXED          lean in the outside pass, one 3-point segment over the proxy ends in the inside pass.
//   none                        the package's fragment program (for side-by-side dumps).

#include "Assets/root/Shaders/Analytical/SpotLight/FulumaSpotLightForwardPass.hlsl"

// Mean of saturate(x (1 - w^2))^2 over w in [0, 1]: the angular falloff along a chord whose falloff argument
// x = (cos - cosOuter) * angleScale is a parabola in the airlight angle, x at the middle, 0 at both ends. Below x = 1 it
// is 8/15 x^2; above, the clamped part w < w1 = sqrt(1 - 1/x) counts 1. Branch-free.
float FulumaCheapProfile(float x)
{
    x = max(x, 0.0);
    float w1 = sqrt(saturate(1.0 - rcp(max(x, 1.0))));
    float w2 = w1 * w1;
    float primitive = w1 * (1.0 - w2 * (2.0 / 3.0) + w2 * w2 * 0.2);
    return w1 + x * x * ((8.0 / 15.0) - primitive);
}

// Mean of saturate(q(w))^2 over w in [-1, 1] for the quadratic through q(-1) = x0, q(0) = xm, q(1) = x1: 2-point Gauss on
// each half.
float FulumaCheapProfileQuadratic(float x0, float xm, float x1)
{
    float b = 0.5 * (x1 - x0);
    float c = 0.5 * (x0 + x1) - xm;
    const float4 w = float4(-0.7886751346, -0.2113248654, 0.2113248654, 0.7886751346);
    float4 q = saturate(xm + w * (b + w * c));
    return 0.25 * dot(q, q);
}

// The falloff argument (cos - cosOuter) * angleScale at offset s from the ray's closest point to the apex.
float FulumaCheapFalloffArgument(FulumaSpotRay ray, float s, FulumaSpotSampleConstants constants)
{
    float d2 = ray.h2 + s * s;
    float cosAngle = (ray.axialClosest + s * ray.axialSlope) * rsqrt(max(d2, 1.0e-12));
    return cosAngle * constants.angleScale - constants.falloffBias;
}

// Glow of [near, far] (near < far) with one sample: (1 / H) * (phi1 - phi0) * window^2 * angular * scale, sampled at the
// midpoint in the airlight angle phi. angular: the profile-averaged angular falloff, from the sample's falloff argument.
float FulumaCheapOneSample(FulumaSpotRay ray, FulumaSpotLight light, float near, float far, bool startInside, bool endInside)
{
    float inverseH;
    FulumaSpotSampleConstants constants = FulumaMakeSpotSampleConstants(ray, light, inverseH);
    FulumaSpotSegmentEnd start = FulumaMakeSpotSegmentEnd(ray, near, inverseH);
    FulumaSpotSegmentEnd end = FulumaMakeSpotSegmentEnd(ray, far, inverseH);

    float width = atan2(end.u - start.u, 1.0 + start.u * end.u);
    float s = constants.h * (start.u * start.cosPhi + end.u * end.cosPhi) / (start.cosPhi + end.cosPhi);

    float d2 = ray.h2 + s * s;
#if defined(_FULUMA_FALLOFF_UNITY)
    float range2 = d2 * constants.inverseRange2;
    float window = saturate(1.0 - range2 * range2);
#else
    float window = saturate(1.0 - d2 * constants.inverseRange2);
#endif
    float x = FulumaCheapFalloffArgument(ray, s, constants);

#if defined(FULUMA_CHEAP_ONE_SAMPLE_ENDS)
    float angular;
    UNITY_BRANCH
    if (startInside || endInside)
    {
        float x0 = startInside ? max(FulumaCheapFalloffArgument(ray, near - ray.tClosest, constants), 0.0) : 0.0;
        float x1 = endInside ? max(FulumaCheapFalloffArgument(ray, far - ray.tClosest, constants), 0.0) : 0.0;
        angular = FulumaCheapProfileQuadratic(x0, x, x1);
    }
    else
    {
        angular = FulumaCheapProfile(x);
    }
#else
    float angular = FulumaCheapProfile(x);
#endif

    float value = width * window * window * angular;
#if defined(_FULUMA_PHASE_HG)
    value *= FulumaSpotPhase(-s * rsqrt(max(d2, 1.0e-12)));
#endif
    return value * FulumaSpotScale(light, inverseH);
}

// The proxy fragment's distance along its view ray: from the camera (perspective) or the camera plane (orthographic).
float FulumaCheapFragmentDistance(Varyings input)
{
    return IsPerspectiveProjection() ? length(input.viewVectorWS) : dot(input.viewVectorWS, GetViewForwardDir());
}

// Ray ends without the capped-cone intersection's validity tests: the proxy fragment is one end (front face: entry,
// back face: exit), the other comes from the cone's roots and the range sphere. Slightly wide where the proxy (which
// encloses the cone) is outside it; the sample's falloff is 0 there.
bool FulumaCheapProxyEnds(Varyings input, FulumaConeRay coneRay, FulumaSpotLight light, bool insideOuter,
    out float near, out float far)
{
    float cos2 = light.cosOuter * light.cosOuter;
    float a = coneRay.directionDot * coneRay.directionDot - cos2;
    a = abs(a) < 1.0e-6 ? -1.0e-6 : a;
    float halfB = coneRay.directionDot * coneRay.rayToConeAxialDot - coneRay.rayDirectionRayToCone * cos2;
    float c = coneRay.rayToConeAxialDot * coneRay.rayToConeAxialDot - coneRay.rayToConeLengthSquared * cos2;
    float rootOffset = sqrt(max(halfB * halfB - a * c, 0.0));
    float inverseA = rcp(a);
    // r1 <= r2 whatever the sign of a.
    float r1 = (-halfB - sign(a) * rootOffset) * inverseA;
    float r2 = (-halfB + sign(a) * rootOffset) * inverseA;

    float sphereOffset = sqrt(max(coneRay.rayDirectionRayToCone * coneRay.rayDirectionRayToCone
        - coneRay.rayToConeLengthSquared + light.range * light.range, 0.0));
    float sphereNear = -coneRay.rayDirectionRayToCone - sphereOffset;
    float sphereFar = -coneRay.rayDirectionRayToCone + sphereOffset;
    float fragment = FulumaCheapFragmentDistance(input);

    // a < 0: the cone is between the roots; a > 0: outside them (the ray is steeper than the cone's surface).
#if defined(FULUMA_CHEAP_INSIDE_PASS)
    far = min(fragment, sphereFar);
    near = insideOuter ? 0.0 : max(max(a < 0.0 ? r1 : r2, sphereNear), 0.0);
#else
    near = fragment;
    far = min(a < 0.0 ? r2 : (near < r1 ? r1 : sphereFar), sphereFar);
#endif
    return far > near;
}

// FULUMA_CHEAP_LEAN: the vertex stage also passes the per-light terms of a perspective ray (camera relative to the light):
// x = dot(o, axis), z = dot(o, o) in lightCosInnerCameraInside (y stays the camera-inside-outer flag). cosInner isn't used.
Varyings FulumaSpotLightCheapVertex(Attributes input)
{
    Varyings output = FulumaSpotLightVertex(input);
#if defined(FULUMA_CHEAP_LEAN) || defined(FULUMA_CHEAP_MIXED)
    float3 o = output.lightToCameraRange.xyz;
    output.lightCosInnerCameraInside.x = dot(o, output.lightDirectionCosOuter.xyz);
    output.lightCosInnerCameraInside.z = dot(o, o);
#endif
    return output;
}

// atan2(y, x) for y >= 0, in [0, pi]: odd polynomial on [0, 1] (max error ~1e-4 rad) and two reflections, without the
// sign handling of the general atan2.
float FulumaCheapAtan2Positive(float y, float x)
{
    float ax = abs(x);
    float r = min(ax, y) * rcp(max(max(ax, y), 1.0e-30));
    float r2 = r * r;
    float p = r * (0.9998660 + r2 * (-0.3302995 + r2 * (0.1801410 + r2 * -0.0851330)));
    p = y > ax ? HALF_PI - p : p;
    return x < 0.0 ? PI - p : p;
}

// Everything in one function, perspective terms from the vertex stage, proxy ends, one sample + profile.
half4 FulumaCheapLeanFragment(Varyings input)
{
    float3 axis = input.lightDirectionCosOuter.xyz;
    float cosOuter = input.lightDirectionCosOuter.w;
    float range = input.lightToCameraRange.w;
    float angleScale = input.lightRadianceAngleScale.w;
    float3 view = input.viewVectorWS;
    float3 forward = GetViewForwardDir();

    float3 d, o;
    float oa, oo, fragment;
    bool insideOuter;
    UNITY_BRANCH
    if (IsPerspectiveProjection())
    {
        float viewLength2 = dot(view, view);
        float inverseLength = rsqrt(viewLength2);
        d = view * inverseLength;
        o = input.lightToCameraRange.xyz;
        oa = input.lightCosInnerCameraInside.x;
        oo = input.lightCosInnerCameraInside.z;
        fragment = viewLength2 * inverseLength;
        insideOuter = input.lightCosInnerCameraInside.y > 0.5;
    }
    else
    {
        d = forward;
        fragment = dot(view, forward);
        o = input.lightToCameraRange.xyz + view - forward * fragment;
        oa = dot(o, axis);
        oo = dot(o, o);
        insideOuter = oo <= range * range && oa >= 0.0 && oa * oa >= oo * cosOuter * cosOuter;
    }

    float da = dot(d, axis);
    float od = dot(o, d);
    float cos2 = cosOuter * cosOuter;

    // Cone roots (r1 <= r2) and range sphere.
    float a = da * da - cos2;
    a = abs(a) < 1.0e-6 ? -1.0e-6 : a;
    float halfB = da * oa - cos2 * od;
    float rootOffset = sqrt(max(halfB * halfB - a * (oa * oa - cos2 * oo), 0.0));
    float inverseA = rcp(a);
    float rootA = (-halfB - rootOffset) * inverseA;
    float rootB = (-halfB + rootOffset) * inverseA;
    float r1 = min(rootA, rootB);
    float r2 = max(rootA, rootB);
    float sphereOffset = sqrt(max(od * od - oo + range * range, 0.0));
    float sphereFar = sphereOffset - od;

#if defined(FULUMA_CHEAP_INSIDE_PASS)
    float far = min(fragment, sphereFar);
    float near = insideOuter ? 0.0 : max(max(a < 0.0 ? r1 : r2, -od - sphereOffset), 0.0);
#else
    // The front face is only where the proxy starts: coarse LODs sit well outside the cone (inflated to enclose it), so
    // the entry is the cone's (a < 0: r1; a > 0: r2, unless the ray is already inside the lit nappe before r1, then the
    // range sphere) or the sphere's, whichever is later, and never before the fragment.
    bool insideBeforeR1 = a > 0.0 && oa + r1 * da > 0.0 && fragment < r1;
    float coneEntry = a < 0.0 ? r1 : (insideBeforeR1 ? -1.0e30 : r2);
    float near = max(fragment, max(coneEntry, -od - sphereOffset));
    float far = min(a < 0.0 ? r2 : (near < r1 ? r1 : sphereFar), sphereFar);
#endif
    if (far <= near)
        return half4(0.0, 0.0, 0.0, 0.0);

    float tScene = FulumaSceneDistance(input.positionCS.xy, d);
    if (tScene <= near)
        return half4(0.0, 0.0, 0.0, 0.0);
    far = min(far, tScene);

    float tc = -od;
    float3 closest = o + d * tc;
    float h2 = dot(closest, closest);

#if defined(FULUMA_CHEAP_MIXED) && defined(FULUMA_CHEAP_INSIDE_PASS)
    // Mixed: the camera-inside pass integrates the same ends with one 3-point segment (accurate from inside the cone).
    FulumaSpotRay spotRay;
    spotRay.tClosest = tc;
    spotRay.h2 = h2;
    spotRay.axialClosest = oa + tc * da;
    spotRay.axialSlope = da;
    FulumaSpotLight light = FulumaUnpackSpotLightVaryings(input);
    float segmentInverseH;
    FulumaSpotSampleConstants constants = FulumaMakeSpotSampleConstants(spotRay, light, segmentInverseH);
    float scattering = FulumaSpotQuadratureSegment(spotRay, FulumaMakeSpotSegmentEnd(spotRay, near, segmentInverseH),
        FulumaMakeSpotSegmentEnd(spotRay, far, segmentInverseH), constants, false) * FulumaSpotScale(light, segmentInverseH);
#else
    // One sample in the airlight angle.
    float epsilon = FULUMA_SOURCE_RADIUS * range;
    float paddedH2 = h2 + epsilon * epsilon;
    float inverseH = rsqrt(paddedH2);
    float u0 = (near - tc) * inverseH;
    float u1 = (far - tc) * inverseH;
    float c0 = rsqrt(1.0 + u0 * u0);
    float c1 = rsqrt(1.0 + u1 * u1);
    float width = FulumaCheapAtan2Positive(u1 - u0, 1.0 + u0 * u1);
    float s = paddedH2 * inverseH * (u0 * c0 + u1 * c1) / (c0 + c1);

    float d2 = h2 + s * s;
    float window = saturate(1.0 - d2 / (range * range));
    float x = ((oa + (tc + s) * da) * rsqrt(max(d2, 1.0e-12)) - cosOuter) * angleScale;
    float scattering = width * window * window * FulumaCheapProfile(x) * inverseH * range * (0.25 / PI);
#endif

#if defined(_FULUMA_NEAR_FADE)
    float proxyDepth = dot(view, forward);
    scattering *= saturate((proxyDepth - _ProjectionParams.y) / _FulumaNearFadeDistance);
#endif

    return half4(input.lightRadianceAngleScale.xyz * scattering, 0.0);
}

// ---------------------------------------------------------------------------------------------------------------------
// Exact discard (kept by the user, 2026-11-30): a pixel whose glow is exactly 0 (it missed the cone, the scene hides it)
// skips its blend. No visual change; measured cost within the noise on desktop and Mali (docs/dev/CheapSpotLight.md,
// section 7). A threshold discard and an early upper-bound discard were measured and removed.
half4 FulumaSpotLightCheapShade(Varyings input);

half4 FulumaSpotLightCheapFragment(Varyings input) : SV_Target
{
    half4 color = FulumaSpotLightCheapShade(input);
    if (max(color.r, max(color.g, color.b)) <= 0.0)
        discard;

    return color;
}

half4 FulumaSpotLightCheapShade(Varyings input)
{
#if defined(FULUMA_CHEAP_LEAN) || defined(FULUMA_CHEAP_MIXED)
    return FulumaCheapLeanFragment(input);
#elif !defined(FULUMA_CHEAP_ONE_SAMPLE) && !defined(FULUMA_CHEAP_ONE_SAMPLE_ENDS) && !defined(FULUMA_CHEAP_PROXY_ENDS) \
    && !defined(FULUMA_CHEAP_ONE_SEGMENT)
    return FulumaSpotLightGlow(input);
#else
    FulumaSpotLight light = FulumaUnpackSpotLightVaryings(input);
    float cosInner = input.lightCosInnerCameraInside.x;

    float3 rayToLight, rayDirection;
    bool insideOuter, insideInner;
    FulumaGetViewRay(input, light, cosInner, rayToLight, rayDirection, insideOuter, insideInner);
    FulumaConeRay coneRay = FulumaMakeConeRayRelative(rayToLight, light.direction, rayDirection);

    float outerNear, outerFar;
#if defined(FULUMA_CHEAP_PROXY_ENDS)
    if (!FulumaCheapProxyEnds(input, coneRay, light, insideOuter, outerNear, outerFar))
        return half4(0.0, 0.0, 0.0, 0.0);
#else
    FulumaCapSphereHits cap = FulumaIntersectCapSphere(coneRay, light.range);
    if (!FulumaRayCappedConeOfPair(coneRay, cap, light.range, light.cosOuter, insideOuter, outerNear, outerFar))
        return half4(0.0, 0.0, 0.0, 0.0);
#endif

    float tScene = FulumaSceneDistance(input.positionCS.xy, rayDirection);
    if (tScene <= outerNear)
        return half4(0.0, 0.0, 0.0, 0.0);

    FulumaSpotRay ray = FulumaMakeSpotRay(rayToLight, rayDirection, coneRay);
    float far = min(outerFar, tScene);

#if defined(FULUMA_CHEAP_ONE_SEGMENT)
    float inverseH;
    FulumaSpotSampleConstants constants = FulumaMakeSpotSampleConstants(ray, light, inverseH);
    float scattering = FulumaSpotQuadratureSegment(ray, FulumaMakeSpotSegmentEnd(ray, outerNear, inverseH),
        FulumaMakeSpotSegmentEnd(ray, far, inverseH), constants, false) * FulumaSpotScale(light, inverseH);
#else
    float scattering = FulumaCheapOneSample(ray, light, outerNear, far, insideOuter && outerNear <= 0.0, tScene < outerFar);
#endif

#if defined(_FULUMA_NEAR_FADE)
    float proxyDepth = dot(input.viewVectorWS, GetViewForwardDir());
    scattering *= saturate((proxyDepth - _ProjectionParams.y) / _FulumaNearFadeDistance);
#endif

    return half4(light.radiance * scattering, 0.0);
#endif
}

#endif // FULUMA_SPOT_LIGHT_CHEAP_FORWARD_PASS_INCLUDED
