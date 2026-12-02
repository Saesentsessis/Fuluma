#ifndef FULUMA_LIGHT_CONSTANTS_INCLUDED
#define FULUMA_LIGHT_CONSTANTS_INCLUDED

// The light model's constants, without dependencies: shared by the light shaders (FulumaLightCommon.hlsl) and the point
// light chord table's GPU bake (../../Lookup/FulumaPointChordTableIntegrand.hlsl). PointLightChordTable.cs mirrors them.

// Source size as a fraction of the range: keeps 1 / d^2 finite at the lamp.
#define FULUMA_SOURCE_RADIUS 0.02

// _FULUMA_POINT_LAMP: the closest a ray's line is taken to pass by the lamp, as a fraction of the range.
#define FULUMA_POINT_LAMP_MIN_H 1.0e-4

// The point light chord table's columns: uniform in asinh(u / k) / asinh(u_b / k) per row, u = s / H along the ray,
// u_b the sphere's edge (PointLightChordTable.ColumnSoftness).
#define FULUMA_POINT_CHORD_COLUMN_SOFTNESS 0.25

#endif // FULUMA_LIGHT_CONSTANTS_INCLUDED
