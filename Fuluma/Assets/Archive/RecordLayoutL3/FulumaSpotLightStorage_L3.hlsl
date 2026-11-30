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
// Rows are float4 read as bits. Each light has two rows: transform (position, packed direction) and light data. The clip
// variants share one references row per block of lights (layout L3): 16-bit references for one box (8 lights per
// block), 32 bits for the two-box classes (4), 64 for the general class (2); the block's lights follow it, and draws
// start at a block. Clip boxes: the camera's table of the boxes its visible lights use (3 rows each), references
// rewritten to table indices. Layouts: Runtime/Rendering/Culling/SpotLightRecords.cs.

#if defined(_FULUMA_CONSTANT_BUFFERS_LARGE)
#define FULUMA_CONSTANT_WINDOW_ROWS 4096    // 64 KB, where the device binds that much
#else
#define FULUMA_CONSTANT_WINDOW_ROWS 1024    // 16 KB, every device
#endif

// Bits of box references per light, as the clip class this variant draws needs.
#if defined(_FULUMA_CLIP_BOX_SINGLE)
#define FULUMA_REFERENCE_BITS 16
#elif defined(_FULUMA_CLIP_BOX_PAIR) || defined(_FULUMA_CLIP_BOX_UNION) || defined(_FULUMA_CLIP_BOX_EXCLUDE)
#define FULUMA_REFERENCE_BITS 32
#elif defined(_FULUMA_CLIP_BOXES)
#define FULUMA_REFERENCE_BITS 64
#else
#define FULUMA_REFERENCE_BITS 0
#endif

#if FULUMA_REFERENCE_BITS > 0
#define FULUMA_LIGHTS_PER_BLOCK (128 / FULUMA_REFERENCE_BITS)
#define FULUMA_BLOCK_ROWS (FULUMA_LIGHTS_PER_BLOCK * 2 + 1)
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

#if defined(FULUMA_CONSTANT_BUFFERS) && FULUMA_REFERENCE_BITS > 0
// The inBlock-th light's references in its block's references row, as four 16-bit slots (x: 0-1, y: 2-3), the slots
// its class doesn't store unused. Selects rather than a dynamic component index, which some GLES compilers handle poorly.
uint2 FulumaBlockReferences(uint4 row, uint inBlock)
{
#if FULUMA_REFERENCE_BITS == 16
    uint pair = inBlock < 2 ? row.x : inBlock < 4 ? row.y : inBlock < 6 ? row.z : row.w;
    uint reference = (pair >> ((inBlock & 1u) * 16u)) & 0xFFFFu;
    return uint2(reference | 0xFFFF0000u, 0xFFFFFFFFu);
#elif FULUMA_REFERENCE_BITS == 32
    uint references = inBlock == 0 ? row.x : inBlock == 1 ? row.y : inBlock == 2 ? row.z : row.w;
    return uint2(references, 0xFFFFFFFFu);
#else
    return inBlock == 0 ? row.xy : row.zw;
#endif
}
#endif

// The instance's light: its packed transform and data, and its clip box references (four 16-bit slots: 15-bit box
// index + Subtract bit, 0xFFFF unused; clip box variants only, every slot unused otherwise).
void FulumaLoadDrawLight(uint instanceID, out FulumaPackedTransformData transform, out FulumaPackedSpotLightData data,
    out uint2 clipBoxReferences)
{
#if defined(FULUMA_CONSTANT_BUFFERS)
#if FULUMA_REFERENCE_BITS > 0
    uint block = instanceID / FULUMA_LIGHTS_PER_BLOCK;
    uint inBlock = instanceID - block * FULUMA_LIGHTS_PER_BLOCK;
    uint blockRow = _FulumaVisibleOffset + block * FULUMA_BLOCK_ROWS;
    uint row = blockRow + 1 + inBlock * 2;
#else
    uint row = _FulumaVisibleOffset + instanceID * 2;
#endif
    float4 transformRow = _FulumaSpotLightRecords[row];
    uint4 dataRow = asuint(_FulumaSpotLightRecords[row + 1]);

    transform.position = transformRow.xyz;
    transform.packedDirection = asuint(transformRow.w);
    data.packedColor = dataRow.x;
    data.range = asfloat(dataRow.y);
    data.cosOuter = asfloat(dataRow.z);
    data.packedHalves = dataRow.w;

#if FULUMA_REFERENCE_BITS > 0
    clipBoxReferences = FulumaBlockReferences(asuint(_FulumaSpotLightRecords[blockRow]), inBlock);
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
    FulumaPackedClipBox box;
    box.row0 = _FulumaClipBoxRecords[index * 3];
    box.row1 = _FulumaClipBoxRecords[index * 3 + 1];
    box.row2 = _FulumaClipBoxRecords[index * 3 + 2];
    return box;
#else
    return _FulumaClipBoxes[index];
#endif
}
#endif

#endif // FULUMA_SPOT_LIGHT_STORAGE_INCLUDED
