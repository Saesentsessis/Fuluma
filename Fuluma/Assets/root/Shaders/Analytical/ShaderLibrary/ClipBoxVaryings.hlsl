#ifndef FULUMA_CLIP_BOX_VARYINGS_INCLUDED
#define FULUMA_CLIP_BOX_VARYINGS_INCLUDED

// The clip box variants' vertex-side boxes and the region they give a pixel's ray, shared by every light type. Needs,
// before the include: the light pass's Varyings with the clip box fields the variant uses (clipBoxReferences;
// clipBox0Flat/Ray and clipBox1Flat/Ray; clipBoxFlatA-C and clipBoxRayA-C, see ClipBoxVariants.hlsl) and viewVectorWS
// (world position minus camera position), and FulumaLoadClipBox (the light type's storage).
//
// A light pass that packs these fields with its own values (flat with flat, interpolated with interpolated) names them
// before the include; the defaults are the fields above:
// - FULUMA_CLIP_REFERENCES(varyings): the references (uint2), in the one-box and general variants;
// - FULUMA_CLIP_BOX0_FLAT(varyings): box 0's flat term (float3);
// - FULUMA_CLIP_SINGLE_SUBTRACT(varyings): the one-box variant's role (bool, true for a subtract box). A pass defining
//   it keeps no references row in that variant and writes the role itself.

#ifndef FULUMA_CLIP_REFERENCES
#define FULUMA_CLIP_REFERENCES(varyings) (varyings).clipBoxReferences
#endif

#ifndef FULUMA_CLIP_BOX0_FLAT
#define FULUMA_CLIP_BOX0_FLAT(varyings) (varyings).clipBox0Flat
#endif

#if defined(_FULUMA_CLIP_BOXES) || (defined(_FULUMA_CLIP_BOX_SINGLE) && !defined(FULUMA_CLIP_SINGLE_SUBTRACT))
#define FULUMA_CLIP_REFERENCES_VARYING
#endif

#ifndef FULUMA_CLIP_SINGLE_SUBTRACT
#define FULUMA_CLIP_SINGLE_SUBTRACT(varyings) FulumaClipIsSubtract(FULUMA_CLIP_REFERENCES(varyings).x & 0xFFFFu)
#endif

#if defined(FULUMA_CLIPPING)
// One box's view ray in box space, as two terms that reach every pixel exactly. The map to box space is affine and t is
// the same in both spaces.
// - Perspective: every ray starts at the camera (flat: the camera in box space); its direction is the normalized view
//   vector, and the box-space image of the view vector interpolates linearly (interpolated). The pixel rescales it.
// - Orthographic: the direction is the camera's forward axis (flat, in box space); the origin, on the camera plane, is
//   an affine function of the vertex position (interpolated).
// No reference (0): box 0, the store's empty box (zeros), gives both terms 0 in perspective (the orthographic direction
// gets the minimum below); either way the slot's role marks it unused. Loaded like any box, without a branch: FXC
// flattened the branch this function used to skip it with, and Metal then read out of range (Unity translates FXC's
// output); a load that is always in range can't fault wherever it ends up.
void FulumaClipBoxVaryings(uint reference, float3 cameraPosition, float3 viewVector, out float3 flatTerm,
    out float3 interpolatedTerm)
{
    FulumaPackedClipBox box = FulumaLoadClipBox(reference & FULUMA_CLIP_BOX_INDEX_MASK);
    float3x3 toBox = float3x3(box.row0.xyz, box.row1.xyz, box.row2.xyz);
    float3 offset = float3(box.row0.w, box.row1.w, box.row2.w);

    if (IsPerspectiveProjection())
    {
        flatTerm = mul(toBox, cameraPosition) + offset;
        interpolatedTerm = mul(toBox, viewVector);
    }
    else
    {
        float3 forward = GetViewForwardDir();
        float3 origin = cameraPosition + viewVector - forward * dot(viewVector, forward);
        flatTerm = mul(toBox, forward);
        interpolatedTerm = mul(toBox, origin) + offset;

        // A camera looking along a box axis gives exact zeros here, and the slab test divides by the direction:
        // Direct3D defines x / 0 as +-inf, OpenGL leaves it undefined (clip boxes then cut the wrong region). A tiny
        // direction gives the same slabs with finite numbers.
        flatTerm = abs(flatTerm) < FULUMA_CLIP_MIN_DIRECTION ? FULUMA_CLIP_MIN_DIRECTION : flatTerm;
    }
}

// The box's interval along this pixel's ray from its two terms (FulumaClipBoxVaryings). inverseViewLength: 1 / |view
// vector| (perspective only).
float2 FulumaClipBoxIntervalFromVaryings(float3 flatTerm, float3 interpolatedTerm, float inverseViewLength)
{
    bool perspective = IsPerspectiveProjection();
    float3 origin = perspective ? flatTerm : interpolatedTerm;
    float3 direction = perspective ? interpolatedTerm * inverseViewLength : flatTerm;
    return FulumaClipBoxSlab(origin, direction);
}

// Four float3 into three float4 and back (the general variant's packed varyings).
void FulumaPackClipBoxTerms(float3 term0, float3 term1, float3 term2, float3 term3, out float4 a, out float4 b, out float4 c)
{
    a = float4(term0, term1.x);
    b = float4(term1.yz, term2.xy);
    c = float4(term2.z, term3);
}

void FulumaUnpackClipBoxTerms(float4 a, float4 b, float4 c, out float3 term0, out float3 term1, out float3 term2,
    out float3 term3)
{
    term0 = a.xyz;
    term1 = float3(a.w, b.xy);
    term2 = float3(b.zw, c.x);
    term3 = c.yzw;
}
#endif

#if defined(FULUMA_CLIPPING)
// Whether a reference (one 16-bit slot) is a subtract box; no reference is not.
bool FulumaClipIsSubtract(uint reference)
{
    return reference != FULUMA_CLIP_BOX_NONE && (reference & FULUMA_CLIP_BOX_SUBTRACT) != 0;
}

// The vertex stage's clip box varyings of a light with these references: the references themselves (one-box and
// general variants), and each box's two terms (FulumaClipBoxVaryings); output.viewVectorWS must be set.
void FulumaSetClipBoxVaryings(inout Varyings output, uint2 clipBoxReferences, float3 cameraPosition)
{
#if defined(FULUMA_CLIP_REFERENCES_VARYING)
    FULUMA_CLIP_REFERENCES(output) = clipBoxReferences;
#endif
#if defined(FULUMA_CLIP_BOX_PACKED_VARYINGS)
    {
        // One box load in a real loop, not four inlined: FXC's time grows with every dynamically indexed read of a large
        // constant array (constant buffer variants), so four copies took it 2x as long (docs/dev/VariantStripping.md).
        float3 flat0 = 0.0, flat1 = 0.0, flat2 = 0.0, flat3 = 0.0, ray0 = 0.0, ray1 = 0.0, ray2 = 0.0, ray3 = 0.0;
        UNITY_LOOP
        for (uint slot = 0; slot < 4; slot++)
        {
            uint packed = slot < 2 ? clipBoxReferences.x : clipBoxReferences.y;
            uint reference = (slot & 1u) != 0 ? packed >> 16 : packed & 0xFFFFu;
            float3 flat, ray;
            FulumaClipBoxVaryings(reference, cameraPosition, output.viewVectorWS, flat, ray);
            flat0 = slot == 0 ? flat : flat0;
            flat1 = slot == 1 ? flat : flat1;
            flat2 = slot == 2 ? flat : flat2;
            flat3 = slot == 3 ? flat : flat3;
            ray0 = slot == 0 ? ray : ray0;
            ray1 = slot == 1 ? ray : ray1;
            ray2 = slot == 2 ? ray : ray2;
            ray3 = slot == 3 ? ray : ray3;
        }
        FulumaPackClipBoxTerms(flat0, flat1, flat2, flat3, output.clipBoxFlatA, output.clipBoxFlatB, output.clipBoxFlatC);
        FulumaPackClipBoxTerms(ray0, ray1, ray2, ray3, output.clipBoxRayA, output.clipBoxRayB, output.clipBoxRayC);
    }
#endif
#if defined(FULUMA_CLIP_BOX_VARYINGS)
    uint firstBox = clipBoxReferences.x & 0xFFFFu;
#if defined(FULUMA_CLIP_BOX_PAIR_VARYINGS)
    uint secondBox = clipBoxReferences.x >> 16;
#if defined(_FULUMA_CLIP_BOX_PAIR)
    // The keep box first.
    if ((firstBox & FULUMA_CLIP_BOX_SUBTRACT) != 0)
    {
        uint keepBox = secondBox;
        secondBox = firstBox;
        firstBox = keepBox;
    }
#endif
    // Both boxes through one load in a loop (see the general variant above).
    float3 firstFlat = 0.0, firstRay = 0.0, secondFlat = 0.0, secondRay = 0.0;
    UNITY_LOOP
    for (uint slot = 0; slot < 2; slot++)
    {
        float3 flat, ray;
        FulumaClipBoxVaryings(slot == 0 ? firstBox : secondBox, cameraPosition, output.viewVectorWS, flat, ray);
        firstFlat = slot == 0 ? flat : firstFlat;
        firstRay = slot == 0 ? ray : firstRay;
        secondFlat = slot == 1 ? flat : secondFlat;
        secondRay = slot == 1 ? ray : secondRay;
    }
    output.clipBox1Flat = secondFlat;
    output.clipBox1Ray = secondRay;
    FULUMA_CLIP_BOX0_FLAT(output) = firstFlat;
    output.clipBox0Ray = firstRay;
#else
    FulumaClipBoxVaryings(firstBox, cameraPosition, output.viewVectorWS, FULUMA_CLIP_BOX0_FLAT(output), output.clipBox0Ray);
#endif
#endif
}

// The parts of a ray's [near, far] inside the light's region (FulumaClipToRegion): up to two or three pieces from the
// vertex-side boxes, or the four slots' intervals for the general walk. An empty piece has end <= start.
struct FulumaClipRegion
{
#if defined(FULUMA_CLIP_BOX_VARYINGS)
    float2 firstPiece;
    float2 secondPiece;
#if defined(_FULUMA_CLIP_BOX_EXCLUDE)
    float2 thirdPiece;
#endif
#else
    FulumaClipIntervals intervals;
#endif
};

// Limits [near, far] to the light's clip box region. Returns false when nothing of it is left: the caller returns before
// the integration. inverseViewLength: 1 / |viewVectorWS|, which the caller computes once for its view ray too (FXC
// inlines but didn't merge a second rsqrt here with the caller's, which sat in its perspective branch).
bool FulumaClipToRegion(Varyings input, float inverseViewLength, float near, float far, out FulumaClipRegion region)
{
    region = (FulumaClipRegion)0;

#if defined(FULUMA_CLIP_BOX_VARYINGS)
    // One or two boxes, from the vertex stage (no loads, no matrix math).
    float2 box0 = FulumaClipBoxIntervalFromVaryings(FULUMA_CLIP_BOX0_FLAT(input), input.clipBox0Ray, inverseViewLength);

#if defined(_FULUMA_CLIP_BOX_SINGLE)
    // The box's interval (keep) or the ray around it (subtract).
    bool subtract = FULUMA_CLIP_SINGLE_SUBTRACT(input);
    return FulumaClipSingleBoxPieces(box0, subtract, near, far, region.firstPiece, region.secondPiece);
#elif defined(_FULUMA_CLIP_BOX_PAIR)
    // The room (box 0) minus the cut-out (box 1). Where a whole warp misses the room, the cut-out's slab is skipped.
    if (FulumaClipRoomMissed(box0, near, far))
        return false;

    float2 box1 = FulumaClipBoxIntervalFromVaryings(input.clipBox1Flat, input.clipBox1Ray, inverseViewLength);
    return FulumaClipKeepMinusSubtractPieces(box0, box1, near, far, region.firstPiece, region.secondPiece);
#elif defined(_FULUMA_CLIP_BOX_UNION)
    // Two keeps: the union of two rooms.
    float2 box1 = FulumaClipBoxIntervalFromVaryings(input.clipBox1Flat, input.clipBox1Ray, inverseViewLength);
    return FulumaClipKeepUnionPieces(box0, box1, near, far, region.firstPiece, region.secondPiece);
#else
    // Two subtracts: the ray minus both boxes, up to three pieces.
    float2 box1 = FulumaClipBoxIntervalFromVaryings(input.clipBox1Flat, input.clipBox1Ray, inverseViewLength);
    return FulumaClipExcludeTwoPieces(box0, box1, near, far, region.firstPiece, region.secondPiece, region.thirdPiece);
#endif
#else
    // Several boxes (or any lights, when culling didn't sort them by clip class): the four slots' intervals, walked
    // breakpoint by breakpoint when integrating.
    float3 flat0, flat1, flat2, flat3, ray0, ray1, ray2, ray3;
    FulumaUnpackClipBoxTerms(input.clipBoxFlatA, input.clipBoxFlatB, input.clipBoxFlatC, flat0, flat1, flat2, flat3);
    FulumaUnpackClipBoxTerms(input.clipBoxRayA, input.clipBoxRayB, input.clipBoxRayC, ray0, ray1, ray2, ray3);
    float2 slot0 = FulumaClipBoxIntervalFromVaryings(flat0, ray0, inverseViewLength);
    float2 slot1 = FulumaClipBoxIntervalFromVaryings(flat1, ray1, inverseViewLength);
    float2 slot2 = FulumaClipBoxIntervalFromVaryings(flat2, ray2, inverseViewLength);
    float2 slot3 = FulumaClipBoxIntervalFromVaryings(flat3, ray3, inverseViewLength);
    region.intervals = FulumaClipIntervalsFromSlots(FULUMA_CLIP_REFERENCES(input),
        float4(slot0.x, slot1.x, slot2.x, slot3.x), float4(slot0.y, slot1.y, slot2.y, slot3.y), near, far);

    return FulumaClipAnyInside(region.intervals);
#endif
}
#else
// Without clip boxes there is nothing to pass on.
void FulumaSetClipBoxVaryings(inout Varyings output, uint2 clipBoxReferences, float3 cameraPosition)
{
}
#endif

#endif // FULUMA_CLIP_BOX_VARYINGS_INCLUDED
