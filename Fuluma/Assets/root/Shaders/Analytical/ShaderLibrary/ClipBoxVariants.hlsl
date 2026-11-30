#ifndef FULUMA_CLIP_BOX_VARIANTS_INCLUDED
#define FULUMA_CLIP_BOX_VARIANTS_INCLUDED

// Clip box variants, one per clip class (the light passes draw each class with its own, ClipClassJob): _FULUMA_CLIP_BOX_SINGLE
// for lights with one box, _FULUMA_CLIP_BOX_PAIR for one keep and one subtract box, _FULUMA_CLIP_BOX_UNION for two keep
// boxes, _FULUMA_CLIP_BOX_EXCLUDE for two subtract boxes, _FULUMA_CLIP_BOXES for the rest (three or four boxes; or any
// lights, when culling didn't sort them).
#if defined(_FULUMA_CLIP_BOX_SINGLE) || defined(_FULUMA_CLIP_BOX_PAIR) || defined(_FULUMA_CLIP_BOX_UNION) \
    || defined(_FULUMA_CLIP_BOX_EXCLUDE) || defined(_FULUMA_CLIP_BOXES)
#define FULUMA_CLIPPING
#endif

// Every clip variant transforms its boxes in the vertex stage (ClipBoxVaryings.hlsl): the pixel gets each
// box's ray in box space through varyings and does no buffer loads or matrix math. The general variant (up to four
// boxes) packs its four boxes' terms into float4s (FULUMA_CLIP_BOX_PACKED_VARYINGS) to stay well inside the 15 fragment
// input rows GLES 3.0 guarantees.
#if defined(_FULUMA_CLIP_BOX_SINGLE) || defined(_FULUMA_CLIP_BOX_PAIR) || defined(_FULUMA_CLIP_BOX_UNION) \
    || defined(_FULUMA_CLIP_BOX_EXCLUDE)
#define FULUMA_CLIP_BOX_VARYINGS
#endif
#if defined(_FULUMA_CLIP_BOX_PAIR) || defined(_FULUMA_CLIP_BOX_UNION) || defined(_FULUMA_CLIP_BOX_EXCLUDE)
#define FULUMA_CLIP_BOX_PAIR_VARYINGS
#endif
#if defined(_FULUMA_CLIP_BOXES)
#define FULUMA_CLIP_BOX_PACKED_VARYINGS
#endif

#if defined(FULUMA_CLIPPING)
#include "../ShaderLibrary/ClipBoxes.hlsl"
#endif

#endif // FULUMA_CLIP_BOX_VARIANTS_INCLUDED
