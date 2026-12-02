#ifndef FULUMA_POINT_CHORD_TABLE_INTEGRAND_INCLUDED
#define FULUMA_POINT_CHORD_TABLE_INTEGRAND_INCLUDED

// The point light chord table's bake on the GPU (PointLightChordTableGpuBaker.cs): the same integrals as the CPU job
// (PointLightChordTableBakeJob.cs), in float. Q(h, phi) = integral from -90 degrees of window^2 (or a Curve profile's
// radial profile) * phase over the airlight angle, in range units; a table texel is the sum of the column segments up
// to its column. One slice of the table array at a time.

// FULUMA_SOURCE_RADIUS, FULUMA_POINT_LAMP_MIN_H.
#include "../Analytical/ShaderLibrary/FulumaLightConstants.hlsl"

// Simpson intervals per column segment (PointLightChordTableNodesJob.SegmentIntervals).
#define FULUMA_SEGMENT_INTERVALS 32

// x: Henyey-Greenstein mean cosine (0 = isotropic, at most PointLightChordTable.MaxAnisotropy), y: 1 for Unity's
// falloff, z: 1 for the point lamp, w: 1 to read the radial profile (_FulumaBakeCurves) in place of the falloff window.
float4 _FulumaBakeModel;

// x: rows, y: columns (PointLightChordTable: columns = 2 x rows), z: the slice being baked (its row of
// _FulumaBakeCurves, and the compute output's slice). The axes are PointLightChordTable.RowToDistance and ColumnToAngle.
float4 _FulumaBakeSize;

// Curve profiles' radial profiles (LightProfile.CurveSamples per row, one row per slice), over the distance 0 to the range.
Texture2D<float> _FulumaBakeCurves;

// The radial profile at distance d (range units), linearly interpolated; 0 past the range.
float FulumaBakeCurve(float d)
{
    if (d >= 1.0)
        return 0.0;

    uint width, height;
    _FulumaBakeCurves.GetDimensions(width, height);
    float position = d * (width - 1);
    uint i0 = min((uint)position, width - 2);
    uint row = (uint)_FulumaBakeSize.z;
    float v0 = _FulumaBakeCurves.Load(int3(i0, row, 0));
    float v1 = _FulumaBakeCurves.Load(int3(i0 + 1, row, 0));
    return lerp(v0, v1, position - i0);
}

float FulumaBakeRowDistance(uint row)
{
    float v = (float)row / (_FulumaBakeSize.x - 1.0);
    return v * v;
}

float FulumaBakeColumnAngle(uint column)
{
    return 2.0 * atan((float)column / (_FulumaBakeSize.y - 1.0) * 2.0 - 1.0);
}

// window^2 (or the radial profile) * phase at angle phi for a ray at distance h (h2 = h^2) with padded distance H.
float FulumaBakeIntegrand(float phi, float h2, float H)
{
    float s = H * tan(phi);
    float d2 = h2 + s * s;
    float window = _FulumaBakeModel.y > 0.5 ? saturate(1.0 - d2 * d2) : saturate(1.0 - d2);
    float radial = _FulumaBakeModel.w > 0.5 ? FulumaBakeCurve(sqrt(d2)) : window * window;

    float phase = 1.0;
    float g = _FulumaBakeModel.x;
    if (g > 0.0)
    {
        float cosine = -s * rsqrt(max(d2, 1.0e-24));
        float denominator = 1.0 + g * g - 2.0 * g * cosine;
        phase = (1.0 - g * g) / (denominator * sqrt(denominator));
    }

    return radial * phase;
}

float FulumaBakePaddedH(float h2)
{
    float padded = _FulumaBakeModel.z > 0.5
        ? max(h2, FULUMA_POINT_LAMP_MIN_H * FULUMA_POINT_LAMP_MIN_H)
        : h2 + FULUMA_SOURCE_RADIUS * FULUMA_SOURCE_RADIUS;
    return sqrt(padded);
}

// The integral of the segment between column - 1 and column of a row: Simpson's rule, as the CPU job.
float FulumaBakeSegment(uint row, uint column)
{
    float h = FulumaBakeRowDistance(row);
    float h2 = h * h;
    float H = FulumaBakePaddedH(h2);

    float phi0 = FulumaBakeColumnAngle(column - 1);
    float phi1 = FulumaBakeColumnAngle(column);
    float step = (phi1 - phi0) / FULUMA_SEGMENT_INTERVALS;

    float sum = FulumaBakeIntegrand(phi0, h2, H) + FulumaBakeIntegrand(phi1, h2, H);
    for (uint i = 1; i < FULUMA_SEGMENT_INTERVALS; i++)
        sum += FulumaBakeIntegrand(phi0 + i * step, h2, H) * ((i & 1) == 1 ? 4.0 : 2.0);

    return sum * step * (1.0 / 3.0);
}

#endif // FULUMA_POINT_CHORD_TABLE_INTEGRAND_INCLUDED
