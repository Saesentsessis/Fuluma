#ifndef FULUMA_POINT_CHORD_TABLE_INTEGRAND_INCLUDED
#define FULUMA_POINT_CHORD_TABLE_INTEGRAND_INCLUDED

// The point light chord table's bake on the GPU (PointLightChordTableGpuBaker.cs): the same integrals as the CPU job
// jobs (PointLightChordBake.cs: one job per column layout), in float. Q(h, phi) = integral from -90 degrees of window^2 (or a Curve profile's
// radial profile) * phase over the airlight angle, in range units; a table texel is the sum of the column segments up
// to its column. One slice of the table array at a time.

// FULUMA_SOURCE_RADIUS, FULUMA_POINT_LAMP_MIN_H.
#include "../Analytical/ShaderLibrary/FulumaLightConstants.hlsl"

// Simpson intervals per column segment (PointLightChordBake.SegmentIntervals).
#define FULUMA_SEGMENT_INTERVALS 32

// x: Henyey-Greenstein mean cosine (0 = isotropic, at most PointLightChordTable.MaxAnisotropy), y: 1 for Unity's
// falloff, z: 1 for the point lamp, w: 1 to read the radial profile (_FulumaBakeCurves) in place of the falloff window.
float4 _FulumaBakeModel;

// x: rows, y: columns (PointLightChordTable: columns = 2 x rows), z: the slice being baked (its row of
// _FulumaBakeCurves, two rows with FULUMA_BAKE_COLORED, and the compute output's slice). The axes are
// PointLightChordTable.RowToDistance and ColumnToU (per row).
float4 _FulumaBakeSize;

// Curve profiles' radial profiles (LightProfile.CurveSamples per row, one row per slice), over the distance 0 to the range.
// A colored table (FULUMA_BAKE_COLORED, LookupTableKind.PointColored) has two rows per slice: the chord's radial profile
// (2 slice) and the Blend-weighted one (2 slice + 1, LightProfile.SampleGradientWeight).
Texture2D<float> _FulumaBakeCurves;

// Row row of the radial profiles at distance d (range units), linearly interpolated; 0 past the range.
float FulumaBakeCurveRow(float d, uint row)
{
    // No early return: FXC warned of a potentially uninitialized result where the integrand inlines this into the
    // Simpson loop.
    uint width, height;
    _FulumaBakeCurves.GetDimensions(width, height);
    float position = min(d, 1.0) * (width - 1);
    uint i0 = min((uint)position, width - 2);
    float v0 = _FulumaBakeCurves.Load(int3(i0, row, 0));
    float v1 = _FulumaBakeCurves.Load(int3(i0 + 1, row, 0));
    return d < 1.0 ? lerp(v0, v1, position - i0) : 0.0;
}

// The slice's radial profile at distance d (its chord row in a colored table).
float FulumaBakeCurve(float d)
{
#if defined(FULUMA_BAKE_COLORED)
    return FulumaBakeCurveRow(d, 2u * (uint)_FulumaBakeSize.z);
#else
    return FulumaBakeCurveRow(d, (uint)_FulumaBakeSize.z);
#endif
}

// The bake's value per texel: the chord integral, or with FULUMA_BAKE_COLORED the chord and the Blend-weighted integrals.
#if defined(FULUMA_BAKE_COLORED)
#define FULUMA_BAKE_VALUE float2
#else
#define FULUMA_BAKE_VALUE float
#endif

float FulumaBakeRowDistance(uint row)
{
    float v = (float)row / (_FulumaBakeSize.x - 1.0);
    return v * v;
}

// The column coordinate x (-1 to 1) of a column.
float FulumaBakeColumnX(uint column)
{
    return (float)column / (_FulumaBakeSize.y - 1.0) * 2.0 - 1.0;
}

float FulumaBakeAsinh(float v)
{
    return log(v + sqrt(v * v + 1.0));
}

// window^2 (or the radial profile) * phase at angle phi for a ray at distance h (h2 = h^2) with padded distance H.
// The table's column layout (_FulumaBakeSize.w: PointLightLookupAccuracy's value).
#define FULUMA_BAKE_SQRT_COLUMNS 0
#define FULUMA_BAKE_ASINH_COLUMNS 1

uint FulumaBakeColumnLayout()
{
    return (uint)(_FulumaBakeSize.w + 0.5);
}

// The integrand at column coordinate x: the radial weight times the phase times dphi/dx, as the CPU jobs
// (PointLightChordIntegrand, each layout job's ToU). Sqrt: u = span x^2 (span = the sphere's edge). Asinh:
// u = k sinh(x span). Colored: the chord's and the Blend-weighted radial weights, same phase and dphi/dx.
FULUMA_BAKE_VALUE FulumaBakeIntegrand(float x, float h2, float H, float span)
{
    float u, dUDx;
    uint layout = FulumaBakeColumnLayout();
    if (layout == FULUMA_BAKE_ASINH_COLUMNS)
    {
        u = FULUMA_POINT_CHORD_COLUMN_SOFTNESS * sinh(x * span);
        dUDx = FULUMA_POINT_CHORD_COLUMN_SOFTNESS * span * cosh(x * span);
    }
    else
    {
        u = (x < 0.0 ? -1.0 : 1.0) * span * x * x;
        dUDx = 2.0 * span * abs(x);
    }

    float dPhiDx = dUDx / (1.0 + u * u);

    float s = H * u;
    float d2 = h2 + s * s;
    float window = _FulumaBakeModel.y > 0.5 ? saturate(1.0 - d2 * d2) : saturate(1.0 - d2);
    float radial = _FulumaBakeModel.w > 0.5 ? FulumaBakeCurve(sqrt(d2)) : window * window;
#if defined(FULUMA_BAKE_COLORED)
    FULUMA_BAKE_VALUE weight = float2(radial, FulumaBakeCurveRow(sqrt(d2), 2u * (uint)_FulumaBakeSize.z + 1u));
#else
    FULUMA_BAKE_VALUE weight = radial;
#endif

    float phase = 1.0;
    float g = _FulumaBakeModel.x;
    if (g > 0.0)
    {
        float cosine = -s * rsqrt(max(d2, 1.0e-24));
        float denominator = 1.0 + g * g - 2.0 * g * cosine;
        phase = (1.0 - g * g) / (denominator * sqrt(denominator));
    }

    return weight * (phase * dPhiDx);
}

float FulumaBakePaddedH(float h2)
{
    float padded = _FulumaBakeModel.z > 0.5
        ? max(h2, FULUMA_POINT_LAMP_MIN_H * FULUMA_POINT_LAMP_MIN_H)
        : h2 + FULUMA_SOURCE_RADIUS * FULUMA_SOURCE_RADIUS;
    return sqrt(padded);
}

// The integral of the segment between column - 1 and column of a row: Simpson's rule in the column coordinate, as the
// CPU job. A row grazing the sphere (span 0) has none.
FULUMA_BAKE_VALUE FulumaBakeSegment(uint row, uint column)
{
    float h = FulumaBakeRowDistance(row);
    float h2 = h * h;
    float H = FulumaBakePaddedH(h2);
    // The row's span (PointLightChordTable.ColumnSpan) from the sphere's edge in u.
    float edge = sqrt(max(1.0 - h2, 0.0)) / H;
    float span = FulumaBakeColumnLayout() == FULUMA_BAKE_ASINH_COLUMNS ? FulumaBakeAsinh(edge / FULUMA_POINT_CHORD_COLUMN_SOFTNESS) : edge;
    if (span <= 0.0)
        return 0.0;

    float x0 = FulumaBakeColumnX(column - 1);
    float x1 = FulumaBakeColumnX(column);
    float step = (x1 - x0) / FULUMA_SEGMENT_INTERVALS;

    FULUMA_BAKE_VALUE sum = FulumaBakeIntegrand(x0, h2, H, span) + FulumaBakeIntegrand(x1, h2, H, span);
    for (uint i = 1; i < FULUMA_SEGMENT_INTERVALS; i++)
        sum += FulumaBakeIntegrand(x0 + i * step, h2, H, span) * ((i & 1) == 1 ? 4.0 : 2.0);

    return sum * step * (1.0 / 3.0);
}

#endif // FULUMA_POINT_CHORD_TABLE_INTEGRAND_INCLUDED
