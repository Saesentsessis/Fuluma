# Archived point light profile remap: material array

Not part of the package (`Assets/root`): kept for reference only.

With lazy light profile slices (2026-12-02), only profiles some light uses have a slice of the point light chord table
array, so the shader remaps a light's profile index to its slice. Two stores were built and measured; the user kept the
**R16_SFloat texture** (one texel per profile index, read with a load in the vertex stage: no practical cap). This is the
other one: a material array behind the measurement-only keyword `_FULUMA_PROFILE_ARRAY`, 3 slice bytes per float (exact
integers), 12 profiles per vector, 86 vectors = 1032 profiles at most, 256 slices at once (86 vectors fit GLES 3.0's
256-vector vertex uniform minimum).

Shader (`FulumaPointLightInput.hlsl`):

```hlsl
float4 _FulumaPointProfileSliceArray[86];

uint FulumaPointSliceOfProfile(uint profile)
{
    profile = profile < (uint)_FulumaPointProfileCount ? profile : 0u;
    profile = profile < 1032u ? profile : 0u;
    float4 entries = _FulumaPointProfileSliceArray[profile / 12u];
    uint component = profile % 12u / 3u;
    float packed = component == 0u ? entries.x : component == 1u ? entries.y : component == 2u ? entries.z : entries.w;
    return ((uint)packed >> (8u * (profile % 3u))) & 0xFFu;
}
```

(HLSL reserves `vector`: the first version named the local that and failed to compile.)

Upload (`FulumaPointLightRenderPass.UploadProfileRemap`, bound with `Material.SetVectorArray`; material copies needed it
set again, `CopyPropertiesFromMaterial` aside):

```csharp
Array.Clear(_profileRemapArray, 0, _profileRemapArray.Length);
for (var profile = 0; profile < math.min(remap.Length, 1032); profile++)
{
	var vector = profile / 12;
	var component = profile % 12 / 3;
	_profileRemapArray[vector][component] += math.min((int)remap[profile], 255) << (8 * (profile % 3));
}
```

## Measurement (2026-12-02)

1024 point lights (465 drawn), 300 occluders, Henyey-Greenstein g 0.8, 128-row table, compute bake, Vulkan, Mali GPU active
cycles per frame, three rounds, thermal status 0:

| Remap | Xiaomi 15C (Mali-G52) | Xiaomi 11T (Mali-G77) |
|---|---|---|
| R16 texture (one vertex-stage load) | 54.28 / 54.23 / 53.13 M | 17.34 / 17.33 / 17.45 M |
| Material array (~6 ALU per vertex) | 53.93 / 53.91 / 53.86 M | 17.32 / 17.37 / 17.36 M |

No measurable difference (both also match the same scene without lazy slices earlier that day), so the texture won on its
missing cap. Phone script: `remap_matrix.sh.txt`.
