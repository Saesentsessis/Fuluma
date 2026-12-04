#ifndef FULUMA_POINT_LIGHT_SCATTERING_INCLUDED
#define FULUMA_POINT_LIGHT_SCATTERING_INCLUDED

// In-scattering of a fake point light along a view ray: the spot light's model (FulumaSpotLightScattering.hlsl) without the
// angular falloff, integrated over the ray's chord through the light's sphere, clipped at the scene depth.
// Study: docs/dev/PointLightModel.md and docs/dev/LookupTextures.md in the repository.
//
// With h the ray line's distance from the lamp, H^2 = h^2 + e^2 (e: the lamp size, FULUMA_SOURCE_RADIUS * range; the point
// lamp keeps H >= FULUMA_POINT_LAMP_MIN_H * range instead) and s = t - tClosest = H tan(phi) (the airlight angle),
// ds / (d^2 + e^2) = dphi / H exactly, so
//   glow = scale / H * integral of window(d)^2 * phase dphi,   d^2 = h^2 + s^2,
// scale = range / (4 pi) (or 1 for URP's falloff; _FulumaPointLightModel.yz).
//
// Two ways to get the integral, picked per light class by the pass (FULUMA_POINT_CLOSED_FORM, FulumaPointLightInput.hlsl):
//
// The chord table (default): a pre-integrated table Q(h, phi), the cumulative integral of window^2 * phase from -90
// degrees, baked on the CPU or GPU (PointLightChordTableHolder.cs) into a table array, one slice per light profile (the
// Scattering settings' slice for unprofiled lights). A piece of the chord is Q(far) - Q(near): two bilinear fetches, whatever
// the phase, falloff window or profile. The fetches' coordinates need only the ray (h^2) and the chord end (u = tan(phi)),
// so the fragment program issues them as early as it can and uses the values last (see FulumaPointLightGlow).
//
// The closed form (unprofiled lights with the feature's Point Light Lookup Table off): isotropic, with m = H^2 + s^2 the
// window is a polynomial in m whose coefficients depend on the light only, and ds / m = dphi / H, so the whole integral is
// exact in s (FulumaPointWindowIntegral): no samples, within 1e-6 in float32, also for rays passing 1e-4 of the range from
// a point lamp. Henyey-Greenstein, Accurate: the phase straight back (p_min) times the closed form, plus a 3-node
// Gauss-Legendre estimate of window^2 * (phase - p_min) in a rational variable that flattens the forward peak (mean error
// 0.3-1.2% over g 0.1-0.95). Fast (the LOD's LightQuality): the closed form plus 3 Gauss-Legendre nodes in phi of
// window^2 * (phase - 1) (cheaper on the phones; mean error 0.25% at g 0.1, 1.1% at 0.3, 10% at 0.8, 46% at 0.95). Study
// and derivation: docs/dev/PointLightClosedFormStudy.md. Kept from the repository's
// Fuluma/Assets/Archive/PointLightClosedForm (the falloff is a material value now, FulumaPointUnityFalloff).

// The drawn light's lamp padding times range^2 (FulumaPointLampPadding), set once per fragment (FulumaPointLightGlow)
// before any piece: the clipped paths build their constants deep inside, where the varyings aren't at hand.
static float s_FulumaPointPadding;

// What pads the ray's distance from the lamp, times range^2: the source radius^2 (_FulumaPointLightModel.x), 0 for a point
// lamp (whose h^2 is kept above FULUMA_POINT_LAMP_MIN_H^2 instead, FulumaMakePointConstants).
float FulumaPointLampPadding(float range2)
{
    return _FulumaPointLightModel.x * range2;
}

// Two-color gradient profiles: the drawn light's slice is in the colored table, and a piece integrates two values
// (FULUMA_POINT_VALUE): the chord integral (x) and its Blend-weighted part (y).
#if defined(FULUMA_POINT_TWO_COLOR)
#define FULUMA_POINT_VALUE float2
#else
#define FULUMA_POINT_VALUE float
#endif

struct FulumaPointRay
{
    float tClosest;     // t of the ray point closest to the lamp
    float h2;           // squared distance of the ray line from the lamp
};

// rayToLight: ray origin minus light position.
FulumaPointRay FulumaMakePointRay(float3 rayToLight, float3 rayDirection)
{
    FulumaPointRay ray;
    ray.tClosest = -dot(rayToLight, rayDirection);

    // From the closest point itself rather than |o|^2 - tc^2: no cancellation of two large squares far from the light.
    float3 closest = rayToLight + rayDirection * ray.tClosest;
    ray.h2 = dot(closest, closest);
    return ray;
}

// The light's scale without the 1 / H every ray adds: range / (4 pi), or 1 for URP's falloff. Per light: the vertex stage
// folds it into the radiance. Neither the chord table nor the closed form holds this scale.
float FulumaPointLightScale(float range)
{
    return range * _FulumaPointLightModel.y + _FulumaPointLightModel.z;
}

#if defined(FULUMA_POINT_CLOSED_FORM)
// ---------------------------------------------------------------------------------------------------------------------
// Closed form

// 1 for URP's falloff (window 1 - (d^2 / range^2)^2), 0 for the range-scaled one (window 1 - d^2 / range^2), without a
// keyword: the light's scale terms already tell them apart (_FulumaPointLightModel.z, the scale's constant term, is 1 only
// for URP's falloff; PointLightChordTable.ShaderModel).
float FulumaPointUnityFalloff()
{
    return _FulumaPointLightModel.z;
}

// atan2(y, x) in [0, pi] for y >= 0 and x, y not both 0, with the 5-term polynomial FXC's own atan2 uses (1.2e-5 rad):
// the closed form magnifies the angle's error where its terms cancel (FulumaAtan2NonNegativeY's 4 terms would make the
// grazing rays' 5.7% 22%; docs/dev/PointLightClosedFormStudy.md, "atan"), without the general atan2's sign handling.
float FulumaPointAtan2NonNegativeY(float y, float x)
{
    float ax = abs(x);
    float r = min(ax, y) / max(ax, y);
    float r2 = r * r;
    float p = r * (0.999866 + r2 * (-0.3302995 + r2 * (0.180141 + r2 * (-0.085133 + r2 * 0.0208351))));
    p = y > ax ? HALF_PI - p : p;
    return x < 0.0 ? PI - p : p;
}

#if defined(FULUMA_POINT_PHASE_HG) && !defined(FULUMA_POINT_ONE_SAMPLE)
// Accurate: the samples of the Henyey-Greenstein part above the phase straight back, in the rational variable.

// The samples stop this many h past the ray's closest point to the lamp: behind it the phase is its back-scattering
// value within ~2%, which the closed form carries.
#define FULUMA_POINT_PHASE_CUT 4.0

// The samples' variable takes h no smaller than this fraction of the padded H (a ray through the lamp's center has
// h = 0); it also keeps the samples' smallest product inside float32.
#define FULUMA_POINT_PHASE_MIN_H 1.0e-3

#define FULUMA_POINT_PHASE_RATIONAL
#elif defined(FULUMA_POINT_PHASE_HG)
// Fast: 3 samples in phi of the phase's deviation from isotropic (the rational variable's 2 samples cost 3-10% more on
// the phones: Fuluma/Assets/Archive/PointLightHgFast).
#define FULUMA_POINT_PHASE_DEVIATION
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
#if defined(FULUMA_POINT_PHASE_RATIONAL)
    float2 phaseTerms;      // (1 + g)^2, (1 - g)^2
    float h2;               // h^2, kept above (FULUMA_POINT_PHASE_MIN_H H)^2
    float h;
    float k;                // the samples' variable t = w / (w + k): min((1 - g) / (1 + g), h / H)
    float quarterH2;        // h^2 / (4 range^2)
    float paddingTerm;      // (H^2 - h^2) / range^2
    float cut;              // the samples end at s = cut
    float sampleScale;      // the samples' sum times their interval's half width, in the pieces' units
#elif defined(FULUMA_POINT_PHASE_DEVIATION)
    float H;
    float deviationScale;   // an integral in phi in the pieces' units: range^4 / H (range scaled) or 1 (URP's falloff)
#endif
};

#if defined(FULUMA_POINT_PHASE_RATIONAL)
// The phase straight back, (1 - g) / (1 + g)^2: the part of the phase the closed form carries (a material value,
// FulumaPointLightRenderPass.ClosedFormModel).
float FulumaPointBackScatteringPhase()
{
    return _FulumaPointLightModel.w;
}
#endif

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
#if defined(FULUMA_POINT_PHASE_DEVIATION)
        constants.deviationScale = 1.0;
#endif
    }
    else
    {
        float k1 = range2 + s_FulumaPointPadding;
        // range2 - h2 is the half chord's square the caller took the root of.
        constants.polynomial = float4(k1 + (range2 - ray.h2), 0.0, 0.0, 0.0);
        constants.angleScale = k1 * k1 * constants.inverseH;
        constants.pieceScale = inverseRange2 * inverseRange2;
#if defined(FULUMA_POINT_PHASE_DEVIATION)
        constants.deviationScale = range2 * range2 * constants.inverseH;
#endif
    }

#if defined(FULUMA_POINT_PHASE_RATIONAL)
    // From (1 - g^2, 1 + g^2, 2g) and kappa = (1 - g) / (1 + g) in w (FulumaPointLightRenderPass.ClosedFormPhase).
    constants.phaseTerms = float2(_FulumaPhase.y + _FulumaPhase.z, _FulumaPhase.y - _FulumaPhase.z);

    float h2 = max(ray.h2, FULUMA_POINT_PHASE_MIN_H * FULUMA_POINT_PHASE_MIN_H * paddedH2);
    constants.h2 = h2;
    constants.h = h2 * rsqrt(h2);
    constants.k = min(_FulumaPhase.w, constants.h * constants.inverseH);
    constants.quarterH2 = 0.25 * h2 * inverseRange2;
    constants.paddingTerm = (paddedH2 - h2) * inverseRange2;
    constants.cut = FULUMA_POINT_PHASE_CUT * constants.h;

    // integral of f ds / m = (h k / (2 range^2)) * sum of f X / (m P^2 Q^2 / range^2) dt, brought to the pieces' units:
    // times range^4 (range scaled) or H (URP's falloff).
    float halfHK = 0.5 * constants.h * constants.k;
    constants.sampleScale = FulumaPointUnityFalloff() > 0.5
        ? halfHK * inverseRange2 * (paddedH2 * constants.inverseH)
        : halfHK * range2;
#elif defined(FULUMA_POINT_PHASE_DEVIATION)
    constants.H = paddedH2 * constants.inverseH;
#endif
    return constants;
}

// The isotropic integral of window^2 over s0..s1 (ds = s1 - s0 >= 0, dphi the angle it spans at the lamp), in closed
// form, before pieceScale.
float FulumaPointWindowIntegral(FulumaPointConstants constants, float s0, float s1, float ds, float dphi)
{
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
    float q = sum * sum - s0 * s1;
    return constants.angleScale * dphi + ds * (q * (1.0 / 3.0) - constants.polynomial.x);
}

#if defined(FULUMA_POINT_PHASE_RATIONAL)
// window^2 * (phase - pMin) * ds / (m dt) at the node t of the samples' variable, without the constant factors
// (sampleScale). With P = k t, Q = 1 - t: w = P / Q = (s + d) / h, so cos = (Q^2 - P^2) / X (X = P^2 + Q^2),
// d^2 = h^2 X^2 / (4 P^2 Q^2), m = d^2 + H^2 - h^2 and ds / m = (h k / 2) X / (m P^2 Q^2) dt. Nodes lie strictly inside
// the piece, which lies inside the sphere: the window needs no saturate.
float FulumaPointPhaseSample(FulumaPointConstants constants, float t)
{
    float Q = 1.0 - t;
    float P = constants.k * t;
    float P2 = P * P;
    float Q2 = Q * Q;
    float X = P2 + Q2;
    float PQ2 = P2 * Q2;

    float numerator = constants.quarterH2 * (X * X);                // d^2 / range^2 * PQ2
    float denominator = numerator + constants.paddingTerm * PQ2;    // m / range^2 * PQ2
    float reciprocal = rcp(PQ2 * denominator);
    float x = numerator * denominator * reciprocal;                 // d^2 / range^2
    float window = (1.0 - x) * (1.0 + FulumaPointUnityFalloff() * x);

    // (b - m cos)^(-1/2) = sqrt(X / ((1 + g)^2 P^2 + (1 - g)^2 Q^2)).
    float q = X * rsqrt(X * (constants.phaseTerms.x * P2 + constants.phaseTerms.y * Q2));
    return window * window * (X * PQ2 * reciprocal) * (_FulumaPhase.x * q * q * q - FulumaPointBackScatteringPhase());
}

// The integral of window^2 * (phase - pMin) over s0..s1 by 3-point Gauss-Legendre in t = h / (h + k (d - s)), in the
// pieces' units. The interval stops at constants.cut: a piece wholly behind it gets two equal ends and exactly 0.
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

    float offset = 0.7745966692 * halfWidth; // sqrt(3/5)
    float sum = (8.0 / 9.0) * FulumaPointPhaseSample(constants, center)
              + (5.0 / 9.0) * (FulumaPointPhaseSample(constants, center + offset)
                               + FulumaPointPhaseSample(constants, center - offset));
    return sum * (halfWidth * constants.sampleScale);
}
#elif defined(FULUMA_POINT_PHASE_DEVIATION)
// The range window's square at squared distance d2 (inverseRange2 = 1 / range^2): 1 - x (range scaled) or 1 - x^2 (URP's
// falloff), x = d^2 / range^2. As 1 - x^2 = (1 - x)(1 + x), both are (1 - x)(1 + unity * x) without a branch.
float FulumaPointWindowSquared(float d2, float inverseRange2)
{
    float window = saturate((1.0 - d2 * inverseRange2) * (1.0 + d2 * (FulumaPointUnityFalloff() * inverseRange2)));
    return window * window;
}

// window^2 * (phase - 1) at offset s from the closest point: the phase's deviation from isotropic.
float FulumaPointPhaseDeviation(FulumaPointRay ray, float s, float inverseRange2)
{
    float d2 = ray.h2 + s * s;
    float inverseD = rsqrt(max(d2, 1.0e-12));
    return FulumaPointWindowSquared(d2, inverseRange2) * (FulumaPhaseHG(-s * inverseD, _FulumaPhase.xyz) - 1.0);
}

// The integral of window^2 * (phase - 1) dphi over the piece (u0, u1: its ends over H, dphi: the angle it spans) by
// 3-point Gauss-Legendre in phi, in the pieces' units. The samples carry only the phase's deviation from isotropic.
float FulumaPointPhaseQuadrature(FulumaPointRay ray, FulumaPointConstants constants, float u0, float u1, float dphi)
{
    // The center's tangent without trigonometry: tan((phi0 + phi1) / 2) = (sin0 + sin1) / (cos0 + cos1); the outer
    // nodes' from tan(center +- delta).
    float cos0 = rsqrt(1.0 + u0 * u0);
    float cos1 = rsqrt(1.0 + u1 * u1);
    float tanCenter = (u0 * cos0 + u1 * cos1) / (cos0 + cos1);
    float halfWidth = 0.5 * dphi;
    float tanDelta = tan(0.7745966692 * halfWidth); // sqrt(3/5)
    float2 outer = constants.H * float2((tanCenter + tanDelta) / (1.0 - tanCenter * tanDelta),
        (tanCenter - tanDelta) / (1.0 + tanCenter * tanDelta));
    float sum = (8.0 / 9.0) * FulumaPointPhaseDeviation(ray, constants.H * tanCenter, constants.inverseRange2)
              + (5.0 / 9.0) * (FulumaPointPhaseDeviation(ray, outer.x, constants.inverseRange2)
                               + FulumaPointPhaseDeviation(ray, outer.y, constants.inverseRange2));
    return sum * (halfWidth * constants.deviationScale);
}
#endif

// The integral of window^2 * phase over the ray from t = near to t = far (near < far, both inside the sphere), before
// constants.pieceScale and the light's scale.
float FulumaPointPiece(FulumaPointRay ray, FulumaPointConstants constants, float near, float far)
{
    float s0 = near - ray.tClosest;
    float s1 = far - ray.tClosest;
    float ds = far - near;

    // tan(phi1 - phi0) = H ds / (H^2 + s0 s1); ds >= 0, so the angle is in [0, pi) and one atan gives it. Its second
    // argument is positive when ds is 0.
    float dphi = FulumaPointAtan2NonNegativeY(ds, (constants.paddedH2 + s0 * s1) * constants.inverseH);
    float integral = FulumaPointWindowIntegral(constants, s0, s1, ds, dphi);

#if defined(FULUMA_POINT_PHASE_RATIONAL)
    // phase = pMin + (phase - pMin): the closed form carries the first term, samples the second.
    integral = FulumaPointBackScatteringPhase() * integral + FulumaPointPhaseQuadrature(constants, s0, s1);
#elif defined(FULUMA_POINT_PHASE_DEVIATION)
    // phase = 1 + (phase - 1): the closed form carries the first term, samples in phi the second.
    integral += FulumaPointPhaseQuadrature(ray, constants, s0 * constants.inverseH, s1 * constants.inverseH, dphi);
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
// ---------------------------------------------------------------------------------------------------------------------
// Chord table

// The drawn light's slice of the table array, set once per fragment (FulumaPointLightGlow) before any table fetch.
static float s_FulumaPointChordSlice;

// What every piece of one ray shares: the padded distance H from the lamp and the table row. The pieces' integrals are
// multiplied by inverseH (and the light's scale, FulumaPointLightScale).
struct FulumaPointConstants
{
    float pieceScale;   // what the clip box paths scale a piece by: inverseH
    float inverseH;
    float tableRow;     // the chord table's texture row for this ray
    float tableSlice;   // the light's slice of the table array
    float columnScale;  // texture columns per unit of the layout's warp: half the columns over the row's span
};

// range2: range^2, inverseRange2: 1 / range^2 (per light, from the vertex stage).
FulumaPointConstants FulumaMakePointConstants(FulumaPointRay ray, float range2, float inverseRange2)
{
    // The table's rows are baked with the same padding: h^2 + (source radius * range)^2, or for a point lamp (padding 0)
    // h^2 kept above (FULUMA_POINT_LAMP_MIN_H * range)^2, which the padded lamp never reaches.
    float paddedH2 = max(ray.h2 + s_FulumaPointPadding, FULUMA_POINT_LAMP_MIN_H * FULUMA_POINT_LAMP_MIN_H * range2);

    FulumaPointConstants constants;
    constants.inverseH = rsqrt(paddedH2);
    constants.pieceScale = constants.inverseH;
    // Rows are uniform in sqrt(h / range) = (h^2 / range^2)^(1/4), at texel centers.
    constants.tableRow = sqrt(sqrt(ray.h2 * inverseRange2)) * _FulumaPointChordScale.z + _FulumaPointChordScale.w;
    constants.tableSlice = s_FulumaPointChordSlice;

    // The row's columns span its chord through the sphere (PointLightChordTable.ColumnSpan, ColumnToU),
    // u_b = sqrt(range^2 - h^2) / H the sphere's edge. Every caller has h^2 < range^2, and the chord's half-length is
    // written as the glow computes it, so the compiler can share it.
#if defined(_FULUMA_ACCURATE_CHORD_COLUMNS)
    // x = asinh(u / k) / asinh(u_b / k).
    float edge = sqrt(range2 - ray.h2) * constants.inverseH * (1.0 / FULUMA_POINT_CHORD_COLUMN_SOFTNESS);
    float span = log(edge + sqrt(edge * edge + 1.0));
    constants.columnScale = 0.5 * _FulumaPointChordScale.x * rcp(max(span, 1.0e-6));
#else
    // Sqrt columns: x = sqrt(|u| / u_b) = sqrt(|s| / sqrt(range^2 - h^2)): the lamp size cancels.
    constants.columnScale = 0.5 * _FulumaPointChordScale.x * rsqrt(max(sqrt(range2 - ray.h2), 1.0e-12));
#endif
    return constants;
}

// The texture column of the ray's point at t, at texel centers: sqrt(|s|), or asinh(u / k) (accurate), scaled to the
// row's span, odd (negative s loses no digits). The angle and log layouts: Fuluma/Assets/Archive/PointLightColumnLayouts.
float FulumaPointChordColumn(FulumaPointRay ray, FulumaPointConstants constants, float t)
{
#if defined(_FULUMA_ACCURATE_CHORD_COLUMNS)
    float v = (t - ray.tClosest) * constants.inverseH * (1.0 / FULUMA_POINT_CHORD_COLUMN_SOFTNESS);
    float a = abs(v);
    float asinhA = log(a + sqrt(a * a + 1.0));
    return (v < 0.0 ? -asinhA : asinhA) * constants.columnScale + (0.5 * _FulumaPointChordScale.x + _FulumaPointChordScale.y);
#else
    float s = t - ray.tClosest;
    float warped = sqrt(abs(s));
    return (s < 0.0 ? -warped : warped) * constants.columnScale + (0.5 * _FulumaPointChordScale.x + _FulumaPointChordScale.y);
#endif
}

// Q at the ray's t from the chord table (_FulumaPointChordTable, FulumaPointLightInput.hlsl): one fetch, x accumulated from
// the chord's start, y from its end (FulumaPointChordDifference). The level is explicit (0), so the fetch can sit
// anywhere, in a branch or loop, and a compiler may hoist it freely.
float2 FulumaSamplePointChordTable(FulumaPointRay ray, FulumaPointConstants constants, float t)
{
    float column = FulumaPointChordColumn(ray, constants, t);
    return SAMPLE_TEXTURE2D_ARRAY_LOD(_FulumaPointChordTable, sampler_FulumaPointChordTable, float2(column, constants.tableRow),
        constants.tableSlice, 0.0).rg;
}

#if defined(FULUMA_POINT_TWO_COLOR)
// The colored table at the ray's t: one fetch (xy: the chord table's two sides, zw: the Blend-weighted ones).
float4 FulumaSamplePointTables(FulumaPointRay ray, FulumaPointConstants constants, float t)
{
    float2 uv = float2(FulumaPointChordColumn(ray, constants, t), constants.tableRow);
    return SAMPLE_TEXTURE2D_ARRAY_LOD(_FulumaPointColoredTable, sampler_FulumaPointColoredTable, uv, constants.tableSlice, 0.0);
}
#endif

// The chord's integral from its two fetches (qNear at the nearer end): the difference in the channel whose values are
// smaller there. A small difference of two large 16-bit values loses its digits; with the smaller end it stays near the
// table's own accuracy (a camera inside a forward-scattering light looking away from the lamp: from -90 degrees alone,
// 10-1000% off; PointLightChordTable).
float FulumaPointChordDifference(float2 qNear, float2 qFar)
{
    return qFar.x < qNear.y ? qFar.x - qNear.x : qNear.y - qFar.y;
}

// The integral of window^2 * phase dphi over the ray from t = near to t = far (near < far, both inside the sphere),
// before the scale: both fetches first, the difference when both are in. Two-color gradient: also the Blend-weighted
// integral (y), each table's difference in its own smaller channel.
FULUMA_POINT_VALUE FulumaPointPiece(FulumaPointRay ray, FulumaPointConstants constants, float near, float far)
{
#if defined(FULUMA_POINT_TWO_COLOR)
    float4 qNear = FulumaSamplePointTables(ray, constants, near);
    float4 qFar = FulumaSamplePointTables(ray, constants, far);
    return float2(FulumaPointChordDifference(qNear.xy, qFar.xy), FulumaPointChordDifference(qNear.zw, qFar.zw));
#else
    float2 qNear = FulumaSamplePointChordTable(ray, constants, near);
    float2 qFar = FulumaSamplePointChordTable(ray, constants, far);
    return FulumaPointChordDifference(qNear, qFar);
#endif
}
#endif

#if defined(FULUMA_CLIP_BOXES_INCLUDED)
// ---------------------------------------------------------------------------------------------------------------------
// Clip boxes (either way of integrating a piece)

// The glow along at most two pieces of the ray (the one- and two-box variants; an empty piece has end <= start), each
// integrated on its own. One copy of the integration in a loop, as for spot lights: flattened ifs integrated empty pieces
// too (a keep box's second piece always is).
FULUMA_POINT_VALUE FulumaPointLightScatteringTwoPieces(FulumaPointRay ray, float range2, float inverseRange2, float2 firstPiece,
    float2 secondPiece)
{
    FulumaPointConstants constants = FulumaMakePointConstants(ray, range2, inverseRange2);

    FULUMA_POINT_VALUE value = 0.0;
    float2 piece = firstPiece;

    UNITY_LOOP
    for (uint i = 0; i < 2; i++)
    {
        if (piece.y > piece.x)
            value += FulumaPointPiece(ray, constants, piece.x, piece.y);

        piece = secondPiece;
    }

    return value * constants.pieceScale;
}

// The same for three pieces (two subtract boxes).
FULUMA_POINT_VALUE FulumaPointLightScatteringThreePieces(FulumaPointRay ray, float range2, float inverseRange2, float2 firstPiece,
    float2 secondPiece, float2 thirdPiece)
{
    FulumaPointConstants constants = FulumaMakePointConstants(ray, range2, inverseRange2);

    FULUMA_POINT_VALUE value = 0.0;
    float2 piece = firstPiece;

    UNITY_LOOP
    for (uint i = 0; i < 3; i++)
    {
        if (piece.y > piece.x)
            value += FulumaPointPiece(ray, constants, piece.x, piece.y);

        piece = i == 0 ? secondPiece : thirdPiece;
    }

    return value * constants.pieceScale;
}

// The glow along the parts of [near, far] in the light's region (the general variant: up to four boxes), walked
// breakpoint by breakpoint as for spot lights (FulumaSpotLightScatteringClipped): at most pieceLimit pieces, past which
// the last one stays open over the gaps.
FULUMA_POINT_VALUE FulumaPointLightScatteringClipped(FulumaPointRay ray, float range2, float inverseRange2, FulumaClipIntervals clip,
    float near, float far, uint pieceLimit)
{
    FulumaPointConstants constants = FulumaMakePointConstants(ray, range2, inverseRange2);

    FULUMA_POINT_VALUE value = 0.0;
    float t = near;
    bool open = false;
    float pieceStart = near;
    float lastInside = near;
    uint closed = 0;

    UNITY_LOOP
    for (uint step = 0; step < 2 * FULUMA_CLIP_BOX_SLOTS + 1 && t < far; step++)
    {
        float next = FulumaClipNextBreakpoint(clip, t, far);
        bool inside = FulumaClipInside(clip, 0.5 * (t + next));

        if (inside)
        {
            pieceStart = open ? pieceStart : t;
            open = true;
            lastInside = next;
        }

        bool final = next >= far;
        if (open && ((inside == false && closed + 1 < pieceLimit) || final))
        {
            value += FulumaPointPiece(ray, constants, pieceStart, lastInside);
            closed++;
            open = false;
        }

        t = next;
    }

    return value * constants.pieceScale;
}
#endif

#endif // FULUMA_POINT_LIGHT_SCATTERING_INCLUDED
