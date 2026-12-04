#ifndef FULUMA_SPOT_LIGHT_STORAGE_INCLUDED
#define FULUMA_SPOT_LIGHT_STORAGE_INCLUDED

// Where a drawn light's data and its clip boxes come from, for each GPU buffer type (FulumaRenderFeature.GpuBufferType;
// design: docs/dev/GpuBufferTypes.md in the repository). The rest of the shader only calls FulumaLoadDrawLight and
// FulumaLoadClipBox.
//
// Needs, before the include: FulumaPackedTransformData and FulumaPackedSpotLightData (FulumaSpotLightInput.hlsl), and for
// the clip box variants FULUMA_CLIPPING and FulumaPackedClipBox (../ShaderLibrary/ClipBoxes.hlsl).

#if defined(_FULUMA_CONSTANT_BUFFERS) || defined(_FULUMA_CONSTANT_BUFFERS_LARGE)
#define FULUMA_CONSTANT_BUFFERS
#endif

#if defined(FULUMA_CONSTANT_BUFFERS)
// ---------------------------------------------------------------------------------------------------------------------
// Constant buffers: the drawn lights' records, gathered in draw order (SpotLightCuller), bound per draw as a window of
// FULUMA_CONSTANT_WINDOW_ROWS rows at an aligned offset; _FulumaVisibleOffset is the draw's first record row inside it.
// Rows are float4 read as bits: transform (position, packed direction), light data, and for the clip variants the box
// references (x: slots 0-1, y: slots 2-3) with 8 B of padding. Clip boxes: the camera's table of the boxes its visible
// lights use (3 rows each), references rewritten to table indices. Layouts: Runtime/Rendering/Culling/SpotLightRecords.cs.

#if defined(_FULUMA_CONSTANT_BUFFERS_LARGE)
#define FULUMA_CONSTANT_WINDOW_ROWS 4096    // 64 KB, where the device binds that much
#else
#define FULUMA_CONSTANT_WINDOW_ROWS 1024    // 16 KB, every device
#endif

#if defined(FULUMA_CLIPPING)
#define FULUMA_RECORD_ROWS 3
#else
#define FULUMA_RECORD_ROWS 2
#endif

CBUFFER_START(FulumaSpotLightRecords)
    float4 _FulumaSpotLightRecords[FULUMA_CONSTANT_WINDOW_ROWS];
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
StructuredBuffer<FulumaPackedTransformData> _FulumaSpotTransforms;
StructuredBuffer<FulumaPackedSpotLightData> _FulumaSpotLights;

// Visible lights of this draw, from CPU culling (SpotLightCuller): dense indices into the two buffers above. Each draw
// reads its own list, starting at _FulumaVisibleOffset.
StructuredBuffer<uint> _FulumaVisibleSpotLights;
uint _FulumaVisibleOffset;

#if defined(FULUMA_CLIPPING)
// The store's clip boxes, by box index, and this draw's pool's per-light references (index-aligned with
// _FulumaSpotLights; 0xFFFF slots for a light without boxes).
StructuredBuffer<FulumaPackedClipBox> _FulumaClipBoxes;
StructuredBuffer<uint2> _FulumaSpotClipBoxReferences;
#endif
#endif

// ---------------------------------------------------------------------------------------------------------------------
// Loaders

// The instance's light: its packed transform and data, and its clip box references (four 16-bit slots: 15-bit box
// index + Subtract bit, 0xFFFF unused; clip box variants only, every slot unused otherwise).
void FulumaLoadDrawLight(uint instanceID, out FulumaPackedTransformData transform, out FulumaPackedSpotLightData data,
    out uint2 clipBoxReferences)
{
#if defined(FULUMA_CONSTANT_BUFFERS)
    uint row = _FulumaVisibleOffset + instanceID * FULUMA_RECORD_ROWS;
    float4 transformRow = _FulumaSpotLightRecords[row];
    uint4 dataRow = asuint(_FulumaSpotLightRecords[row + 1]);

    transform.position = transformRow.xyz;
    transform.packedDirection = asuint(transformRow.w);
    data.packedColor = dataRow.x;
    data.range = asfloat(dataRow.y);
    data.cosOuter = asfloat(dataRow.z);
    data.packedHalves = dataRow.w;

#if defined(FULUMA_CLIPPING)
    clipBoxReferences = asuint(_FulumaSpotLightRecords[row + 2].xy);
#else
    clipBoxReferences = uint2(0xFFFFFFFFu, 0xFFFFFFFFu);
#endif
#else
    uint lightIndex = _FulumaVisibleSpotLights[_FulumaVisibleOffset + instanceID];
    transform = _FulumaSpotTransforms[lightIndex];
    data = _FulumaSpotLights[lightIndex];

#if defined(FULUMA_CLIPPING)
    clipBoxReferences = _FulumaSpotClipBoxReferences[lightIndex];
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

#endif // FULUMA_SPOT_LIGHT_STORAGE_INCLUDED
