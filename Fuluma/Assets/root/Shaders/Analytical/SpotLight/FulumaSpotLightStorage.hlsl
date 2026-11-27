#ifndef FULUMA_SPOT_LIGHT_STORAGE_INCLUDED
#define FULUMA_SPOT_LIGHT_STORAGE_INCLUDED

// Where a drawn light's data and its clip boxes come from, for each GPU buffer type (FulumaRenderFeature.GpuBufferType;
// design: docs/dev/GpuBufferTypes.md in the repository). The rest of the shader only calls FulumaLoadDrawLight and
// FulumaLoadClipBox.
//
// Needs, before the include: FulumaPackedTransformData and FulumaPackedSpotLightData (FulumaSpotLightInput.hlsl), and for
// the clip box variants FULUMA_CLIPPING and FulumaPackedClipBox (../ShaderLibrary/ClipBoxes.hlsl).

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

// ---------------------------------------------------------------------------------------------------------------------
// Loaders

// The instance's light: its packed transform and data, and its clip box references (four 16-bit slots: 15-bit box
// index + Subtract bit, 0xFFFF unused; clip box variants only, every slot unused otherwise).
void FulumaLoadDrawLight(uint instanceID, out FulumaPackedTransformData transform, out FulumaPackedSpotLightData data,
    out uint2 clipBoxReferences)
{
    uint lightIndex = _FulumaVisibleSpotLights[_FulumaVisibleOffset + instanceID];
    transform = _FulumaSpotTransforms[lightIndex];
    data = _FulumaSpotLights[lightIndex];

#if defined(FULUMA_CLIPPING)
    clipBoxReferences = _FulumaSpotClipBoxReferences[lightIndex];
#else
    clipBoxReferences = uint2(0xFFFFFFFFu, 0xFFFFFFFFu);
#endif
}

#if defined(FULUMA_CLIPPING)
// A clip box by the index a reference holds (the reference without its Subtract bit).
FulumaPackedClipBox FulumaLoadClipBox(uint index)
{
    return _FulumaClipBoxes[index];
}
#endif

#endif // FULUMA_SPOT_LIGHT_STORAGE_INCLUDED
