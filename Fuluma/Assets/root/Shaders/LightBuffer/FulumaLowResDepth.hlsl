#ifndef FULUMA_LOW_RES_DEPTH_INCLUDED
#define FULUMA_LOW_RES_DEPTH_INCLUDED

// The light buffer's low-resolution linear eye depth (_FulumaLowResDepth): an R32_UInt target holding the float's bits,
// written by the depth downsample and read by the light shader and the depth-aware composite. An integer format renders
// on every OpenGL ES 3.0 device (R32F needs EXT_color_buffer_float) and keeps all 32 bits; the texture is only ever loaded
// or gathered, never filtered. Include after URP's Core.hlsl.

// Declares the texture: 2D, or a texture array with single-pass XR, like TEXTURE2D_X. Plain HLSL rather than core's
// TYPED_TEXTURE2D, which core 14 (Unity 2022.3) doesn't have; every API's shaders are compiled from this HLSL.
#if defined(USE_TEXTURE2D_X_AS_ARRAY)
#define FULUMA_LOW_RES_DEPTH_TEXTURE(textureName) Texture2DArray<uint> textureName
#else
#define FULUMA_LOW_RES_DEPTH_TEXTURE(textureName) Texture2D<uint> textureName
#endif

// One texel's eye depth.
#define FULUMA_LOAD_LOW_RES_DEPTH(textureName, unCoord2) asfloat(LOAD_TEXTURE2D_X(textureName, unCoord2).r)

// What the downsample writes: the eye depth's bits.
uint FulumaEncodeLowResDepth(float eyeDepth)
{
    return asuint(eyeDepth);
}

#endif // FULUMA_LOW_RES_DEPTH_INCLUDED
