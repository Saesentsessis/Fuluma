#ifndef FULUMA_POINT_LIGHT_STORAGE_INCLUDED
#define FULUMA_POINT_LIGHT_STORAGE_INCLUDED

// Where a drawn point light's data and its clip box references come from, for each GPU buffer type
// (FulumaRenderFeature.GpuBufferType; design: docs/dev/GpuBufferTypes.md in the repository). The rest of the shader only
// calls FulumaLoadDrawPointLight.
//
// Needs, before the include: FulumaPackedPointTransformData and FulumaPackedPointLightData (FulumaPointLightInput.hlsl),
// and for the clip box variants FULUMA_CLIPPING and FulumaPackedClipBox (../ShaderLibrary/ClipBoxes.hlsl).

#if defined(_FULUMA_CONSTANT_BUFFERS) || defined(_FULUMA_CONSTANT_BUFFERS_LARGE)
#define FULUMA_CONSTANT_BUFFERS
#endif

#if defined(FULUMA_CONSTANT_BUFFERS)
// ---------------------------------------------------------------------------------------------------------------------
// Constant buffers: the drawn lights' records, gathered in draw order (PointLightCuller), bound per draw as a window of
// FULUMA_CONSTANT_WINDOW_ROWS rows at an aligned offset; _FulumaVisibleOffset is the draw's first record row inside it.
// Three rows per light, read as bits: the transform (position, range), the light data (color, halves, profile, spare),
// then the clip box references in xy. Clip boxes: the camera's table of the boxes its visible lights use (3 rows each), references
// rewritten to table indices. Layout: Runtime/Rendering/Culling/PointLightRecords.cs.

#if defined(_FULUMA_CONSTANT_BUFFERS_LARGE)
#define FULUMA_CONSTANT_WINDOW_ROWS 4096    // 64 KB, where the device binds that much
#else
#define FULUMA_CONSTANT_WINDOW_ROWS 1024    // 16 KB, every device
#endif

#define FULUMA_POINT_RECORD_ROWS 3

CBUFFER_START(FulumaPointLightRecords)
    float4 _FulumaPointLightRecords[FULUMA_CONSTANT_WINDOW_ROWS];
CBUFFER_END

#if defined(FULUMA_CLIPPING)
// A whole number of boxes: 341 or 1365.
CBUFFER_START(FulumaClipBoxRecords)
    float4 _FulumaClipBoxRecords[FULUMA_CONSTANT_WINDOW_ROWS / 3 * 3];
CBUFFER_END
#endif

uint _FulumaVisibleOffset;

#else
// ---------------------------------------------------------------------------------------------------------------------
// Structured buffers

// One pair per light pool (static or dynamic), bound on that pool's materials once per camera.
StructuredBuffer<FulumaPackedPointTransformData> _FulumaPointTransforms;
StructuredBuffer<FulumaPackedPointLightData> _FulumaPointLights;

// Visible lights of this draw, from CPU culling (PointLightCuller): dense indices into the two buffers above. Each draw
// reads its own list, starting at _FulumaVisibleOffset.
StructuredBuffer<uint> _FulumaVisiblePointLights;
uint _FulumaVisibleOffset;

#if defined(FULUMA_CLIPPING)
// The store's clip boxes, by box index, and this draw's pool's per-light references (index-aligned with
// _FulumaPointLights; 0xFFFF slots for a light without boxes).
StructuredBuffer<FulumaPackedClipBox> _FulumaClipBoxes;
StructuredBuffer<uint2> _FulumaPointClipBoxReferences;
#endif
#endif

// ---------------------------------------------------------------------------------------------------------------------
// Loader

// The instance's light: its packed transform and data, and its clip box references (four 16-bit slots: 15-bit box index +
// Subtract bit, 0xFFFF unused).
void FulumaLoadDrawPointLight(uint instanceID, out FulumaPackedPointTransformData transform,
    out FulumaPackedPointLightData data, out uint2 clipBoxReferences)
{
#if defined(FULUMA_CONSTANT_BUFFERS)
    uint row = _FulumaVisibleOffset + instanceID * FULUMA_POINT_RECORD_ROWS;
    float4 transformRow = _FulumaPointLightRecords[row];
    uint4 dataRow = asuint(_FulumaPointLightRecords[row + 1]);

    transform.position = transformRow.xyz;
    transform.range = transformRow.w;
    data.packedColor = dataRow.x;
    data.packedHalves = dataRow.y;
    data.packedProfile = dataRow.z;
    data.spare = dataRow.w;
    clipBoxReferences = asuint(_FulumaPointLightRecords[row + 2].xy);
#else
    uint lightIndex = _FulumaVisiblePointLights[_FulumaVisibleOffset + instanceID];
    transform = _FulumaPointTransforms[lightIndex];
    data = _FulumaPointLights[lightIndex];

#if defined(FULUMA_CLIPPING)
    clipBoxReferences = _FulumaPointClipBoxReferences[lightIndex];
#else
    clipBoxReferences = uint2(0xFFFFFFFFu, 0xFFFFFFFFu);
#endif
#endif
}

#if defined(FULUMA_CLIPPING)
// A clip box by the index a reference holds (the reference without its Subtract bit): the store's box index with
// structured buffers, the camera table's index with constant buffers.
FulumaPackedClipBox FulumaLoadClipBox(uint index)
{
#if defined(FULUMA_CONSTANT_BUFFERS)
    // One read in a loop, not three: FXC's time grows with every dynamically indexed read of the large records array
    // (docs/dev/VariantStripping.md).
    FulumaPackedClipBox box;
    box.row0 = 0.0;
    box.row1 = 0.0;
    box.row2 = 0.0;
    UNITY_LOOP
    for (uint r = 0; r < 3; r++)
    {
        float4 value = _FulumaClipBoxRecords[index * 3 + r];
        box.row0 = r == 0 ? value : box.row0;
        box.row1 = r == 1 ? value : box.row1;
        box.row2 = r == 2 ? value : box.row2;
    }
    return box;
#else
    return _FulumaClipBoxes[index];
#endif
}
#endif

#endif // FULUMA_POINT_LIGHT_STORAGE_INCLUDED
