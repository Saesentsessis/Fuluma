# Reading Fuluma's setup from Unity YAML

Unity text assets are YAML documents separated by `--- !u!<classId> &<fileID>` headers. A reference is
`{fileID: <id>, guid: <guid>, type: <n>}`: no `guid` means "an object in this same file with that fileID";
`fileID: 0` means "none". To find the asset a GUID refers to, search the project's `.meta` files for `guid: <guid>`.

## Script GUIDs (MonoBehaviours)

A component or asset is identified by its `m_Script` GUID, and newer Unity versions also write
`m_EditorClassIdentifier: Saesentsessis.Fuluma.Runtime::<namespace>.<type>`.

| Type | `m_Script` guid |
|---|---|
| `FulumaRenderFeature` | `a950492ccd1347ca9277bdd87e5a99cd` |
| `FakeSpotLight` | `efcbc53ee21f44e895f3ca7e1d02d2d4` |
| `LinkedFakeLight` | `159c5fe021417c741a8246f76e850a3c` |
| `FakeLightClipBox` | `6753e257bb244d948a85c012286378ae` |
| `LightStore` (asset) | `bc472fd110504b0389f7976690e634ec` |
| `SpotLightProxyArrayDescriptor` (asset) | `f3f978e3c74d4704a5f8d7f956520109` |
| `FakePointLight` (0.4.0+) | `ba9114eda3ba55940886705b3158be40` |
| `LightProfile` (asset, 0.4.0+) | `29a58189f2bf5da488e8d09dc9c918ec` |
| `SpotLightProfile` (asset, 0.4.0+) | `1d2767a6b569a0643a35d8fe9b5c9f1a` |
| `PointLightProxyArrayDescriptor` (asset, 0.4.0+) | `0814a626bf26e6244b206f33c2ff0c38` |

If a GUID doesn't match (a different package version), find it in the package's `Runtime/**/*.cs.meta` files.

## Which renderer draws

- **Quality levels:** `ProjectSettings/QualitySettings.asset` lists `m_QualitySettings`, each with `name:` and
  `customRenderPipeline:` (a URP asset reference; `fileID: 0` = use the default). `m_CurrentQuality` is the Editor's
  active level (0-based). Players pick their level per platform (`m_PerPlatformDefaultQuality`).
- **Default pipeline:** `ProjectSettings/GraphicsSettings.asset` → `m_CustomRenderPipeline`, used by levels without
  their own.
- **URP asset:** `m_RendererDataList` (renderer references) and `m_DefaultRendererIndex`.
- **Camera:** its `UniversalAdditionalCameraData` component (same GameObject) has `m_RendererIndex`; `-1` = the URP
  asset's default renderer. The camera's own `m_CullingMask` (`m_Bits`) is what Camera Layers is tested against.
- **Renderer asset** (`UniversalRendererData`): `m_RendererFeatures` lists the feature sub-assets (in the same file);
  `m_RenderingMode` 0 Forward, 1 Deferred, 2 Forward+, 3 Deferred+. Each feature is its own document further down.
- **Compatibility Mode:** on Unity 6000.0 to 6000.3, `m_EnableRenderCompatibilityMode: 1` in the URP global settings
  asset means render graph is off (6000.3 also needs the `URP_COMPATIBILITY_MODE` scripting define); Unity 2022.3
  always runs this way. Fuluma 0.2.0 and newer draw in both paths; 0.1.x drew nothing in Compatibility Mode.

## FulumaRenderFeature fields

```yaml
  m_Active: 1                       # 0 = feature disabled
  event: 400                        # RenderPassEvent, see below
  overrideStore: {fileID: 0}        # 0 = draws the default store
  cameraLayers: { m_Bits: 4294967295 }
  lightIntensity: 1
  scatteringPhase: 0                # 0 Isotropic, 1 Henyey-Greenstein
  scatteringAnisotropy: 0.7
  distanceFalloff: 0                # 0 Range Scaled, 1 Unity
  lampGlare: 0                      # 0 None, 1 Point
  fidelityFeatures: 33357831        # flags, see below (65543 = a feature saved before 0.4.0)
  nearPlaneFadeDistance: 0.5
  dynamicBufferCount: 3
  gpuBufferType: 0                  # 0 Auto, 1 Prefer Structured, 2 Constant (0.3.0 and newer)
  spotLightDescriptor: {fileID: 0}  # 0 = built-in proxy LODs
  maxSpotLights: 65536
  spotLightBufferSize: 256
  spotLightShader: {...}            # must not be fileID 0
  pointLightDescriptor: {fileID: 0} # 0.4.0+; 0 = built-in point proxy LODs
  maxPointLights: 65536             # 0.4.0+
  pointLightBufferSize: 256         # 0.4.0+
  pointLightShader: {...}           # 0.4.0+; fileID 0 = no point lights drawn
  lookupTableRows: 128              # 0.4.0+, 8 to 512
  lookupTableBaking: 0              # 0.4.0+: 0 Prefer GPU Compute, 1 GPU Raster, 2 CPU
  lookupTableAccuracy: 0            # 0.4.0+: 0 Sqrt Chord Columns, 1 Accurate Chord Columns
  lookupTableReleaseDelay: 15       # 0.4.0+, seconds
  lookupTableStrategy: 0            # 0.4.0+: 0 Fewer Rebuilds, 1 Least Memory
  lookupTableComputeShader: {...}   # 0.4.0+; empty in a build = no compute bake
  lookupTableRasterShader: {...}    # 0.4.0+; empty in a build = no raster bake (CPU bake left)
  clipBoxPieceLimit: 3
  clipBoxBufferSize: 16
  lightBufferScale: 0.5             # 1 = full resolution
  lightBufferLights: 0              # 0 All, 1 Large Only
  largeLightScreenSize: 0.15
  lightBufferUpsample: 0            # 0 Depth Aware, 1 Bilinear
  lightBufferTiming: 0              # 0 Auto, 1 After Opaques, 2 Before Opaques
  lightBufferShader: {...}          # empty = full resolution only
```

**`fidelityFeatures` flags** (sum of): Scene Depth 1, Clip Boxes 2, Near Plane Fade 4, Spot Light LODs 65536, Wide
Cone Precision 131072; from 0.4.0 also Point Light LODs 262144, Spot Light Lookup Table 524288, Point Light Lookup
Table 1048576, Spot Light Profiles 2097152, Spot Light Profile Colors 4194304, Point Light Profiles 8388608, Point
Light Profile Colors 16777216. Default up to 0.3.x: 65543 = all but Wide Cone Precision; from 0.4.0: 33357831 = all but
Wide Cone Precision. **A feature saved before 0.4.0 keeps 65543 after the upgrade**: point LODs, both lookup tables and
all profile flags off (profiles ignored, two-color profiles monochrome, point lights in closed form). Example: 65541 =
Clip Boxes off on a 0.3.x feature. Decode a value by subtracting the largest flags first.

**`event` values** (URP `RenderPassEvent`): 200 After Rendering Pre Passes, 250 Before Rendering Opaques, 300 After
Rendering Opaques, 350 Before Rendering Skybox, 400 After Rendering Skybox (default), 450 Before Rendering
Transparents, 500 After Rendering Transparents, 550/600 Before/After Rendering Post Processing.

## Components

```yaml
# FakeSpotLight
  m_Enabled: 1
  overrideStore: {fileID: 0}        # 0 = default store
  syncTransform: 0                  # 0 static (moves on ApplyTransform), 1 dynamic (follows the Transform)
  clipBoxes:
    box0: {fileID: <box component>}  # box0..box3: the slots' FakeLightClipBox; fileID 0 = unused slot
    box1: {fileID: 0}
    box2: {fileID: 0}
    box3: {fileID: 0}
    role0: 0                        # role0..role3: 0 Keep, 1 Subtract (role N belongs to boxN)
    role1: 0
    role2: 0
    role3: 0
  data:
    Color: { rgba: 4294954073 }     # packed RGBA8, A (high byte) = extra 0-1 intensity multiplier
    Intensity: 1
    Range: 10
    InnerAngleDegrees: 50           # full angles
    OuterAngleDegrees: 60

  profile: {fileID: 0}              # 0.4.0+, on every light component: a LightProfile / SpotLightProfile asset, 0 = none

# FakePointLight (0.4.0+)
  overrideStore, syncTransform, clipBoxes, profile   # as above
  data:
    Color: { rgba: ... }            # as above
    Intensity: 1
    Range: 5

# LinkedFakeLight (needs a Light component on the same GameObject; Spot, and from 0.4.0 Point)
  overrideStore, syncTransform, clipBoxes, profile   # as above
  syncMode: 0                       # 0 Every Frame, 1 Editor Only
  intensityMultiplier: 1

# FakeLightClipBox
  m_Enabled: 1
  overrideStore: {fileID: 0}
  syncTransform: 0
  shape: { Center: {...}, Size: {...} }     # in the box's Transform space
```

The packed `rgba` value is a 32-bit integer: red is the lowest byte, alpha the highest (4294954073 = 0xFFFFCC59:
R 0x59, G 0xCC, B 0xFF, A 0xFF).

A `Light` component (`--- !u!108`) has `m_Type` (0 Spot, 1 Directional, 2 Point, 3 Area/Rectangle) and `m_Enabled`.

## Assets (0.4.0+)

```yaml
# LightProfile (and SpotLightProfile, which adds angularProfile)
  source: 0                         # 0 Model, 1 Curve, 2 Raw Table
  anisotropy: 0                     # Henyey-Greenstein g, 0 = isotropic
  radialProfile: {...}              # Curve source: brightness over distance / range
  rawTable: {fileID: 0}             # Raw Table source: the table texture
  colorMode: 0                      # 0 None, 1 Two-Color Gradient
  coreColor / edgeColor / colorBlend / rawGradientTable   # Two-Color Gradient only
  angularProfile: {...}             # SpotLightProfile only: penumbra brightness, inner (0) to outer cone (1)

# SpotLightProxyArrayDescriptor / PointLightProxyArrayDescriptor
  lods:
  - screenSize: 0.3                 # this LOD from this screen size down to the next LOD's
    quality: 0                      # 0 Accurate, 1 Fast (0.4.0+ on spot LODs; point LODs: read by the closed form)
    bandResolutions: [...]          # spot LODs; point LODs with mesh 1 (Banded)
    mesh: 0                         # point LODs: 0 Octahedron, 1 Banded
    resolution: 3                   # point LODs with mesh 0
```
A GameObject's `m_IsActive: 0` deactivates everything on it; a parent's inactive state also counts.

## Shader variant stripping settings

`ProjectSettings/FulumaSettings.asset` (Project Settings > Fuluma):

```yaml
  stripping:
    mode: 0                         # 0 Automatic (keep what the build's features use), 1 Custom
    countInactiveSources: 0         # Automatic: also keep what disabled features use
    collections: []                 # shader variant collections whose variants are kept too
    denied:                         # Custom: values NOT ticked, per keyword group
    - schemaId: spotLight
      groupId: lampGlare            # up to 0.3.x only (0.4.0 has no lampGlare group)
      valueIds:
      - _                           # "_" = the group's no-keyword value (here: Lamp Glare None, the default)
    customOverrides:                # Custom: replaces `denied` for one build target, or one graphics API of it
    - target: Android               # NamedBuildTarget name (Android, Standalone, WebGL, iPhone, ...)
      graphicsApi: OpenGLES3        # GraphicsDeviceType name; empty = the whole target
      denied: [...]                 # same shape as `denied` above
    exclusions:                     # both modes: every variant with all these values is stripped
    - schemaId: spotLight
      values:
      - groupId: clipClass
        valueId: _FULUMA_CLIP_BOXES
```

For a build, the most specific Custom selection wins: the target + API override, else the target's, else `denied`.
When a build for one API looks wrong, read the override for that target and API first.

Spot light groups and their values (`_` = none): `gpuBufferType` (0.3.0 and newer; no `_`, every variant has one:
`_FULUMA_STRUCTURED_BUFFERS`, `_FULUMA_CONSTANT_BUFFERS` = 16 KB windows, `_FULUMA_CONSTANT_BUFFERS_LARGE` = 64 KB
windows; stripped per graphics API in both modes, so a Custom denial of a value a device of that API picks makes the
build warn), `depthSource` (`_`, `_FULUMA_DEPTH_INPUT_ATTACHMENT`, `_FULUMA_DEPTH_INPUT_ATTACHMENT_MSAA`,
`_DEPTH_LOW_RES`, `_DEPTH_NONE`; up to 0.3.1 the input attachment values were URP's `_DEPTH_AS_INPUT_ATTACHMENT(_MSAA)`,
which URP's build stripper removed from players: on Unity 6.6+ the glow then ignored scene depth in players only),
`clipClass` (`_`, `_FULUMA_CLIP_BOX_SINGLE`, `_FULUMA_CLIP_BOX_PAIR`, `_FULUMA_CLIP_BOX_UNION`,
`_FULUMA_CLIP_BOX_EXCLUDE`, `_FULUMA_CLIP_BOXES`), `wideConePrecision` (`_`, `_FULUMA_WIDE_CONES`), `scatteringPhase`
(`_`, `_FULUMA_PHASE_HG`), `distanceFalloff` (`_`, `_FULUMA_FALLOFF_UNITY`).
Up to 0.3.x only: `nearPlaneFade` (`_`, `_FULUMA_NEAR_FADE`) and `lampGlare` (`_`, `_FULUMA_POINT_LAMP`); 0.4.0 made
both material values. 0.4.0+: `spotLightQuality` (`_` = Accurate, `_FULUMA_ONE_SAMPLE` = Fast LODs),
`spotLightLookupTable` (`_`, `_FULUMA_SPOT_INNER_TABLE`: inner cones from the table, the Spot Light Lookup Table flag),
`spotLightProfile` (`_`, `_FULUMA_SPOT_PROFILE`, `_FULUMA_SPOT_PROFILE_2COLOR`: profiled and two-color profiled lights).

Point light shader (`schemaId: pointLight`, 0.4.0+): `depthSource`, `clipClass`, `gpuBufferType` as above;
`pointLightProfileColor` (`_`, `_FULUMA_2COLOR_GRADIENT_PROFILE`), `lookupTableAccuracy` (`_` = Sqrt Chord Columns,
`_FULUMA_ACCURATE_CHORD_COLUMNS`), `pointLightLookupTable` (`_` = through the table, `_FULUMA_POINT_CLOSED_FORM` = Point
Light Lookup Table off), and, for the closed form only, `scatteringPhase` (`_`, `_FULUMA_PHASE_HG`) and
`pointLightQuality` (`_` = Accurate, `_FULUMA_ONE_SAMPLE` = Fast LODs).

Light buffer: `upsample` (`_` = Bilinear, `_FULUMA_CHECKERBOARD` = Depth Aware), `lightBufferDepth` (0.2.0 and newer:
`_` = the depth texture Fuluma hands over, `_FULUMA_CAMERA_DEPTH_TEXTURE` = URP's depth texture, used in Compatibility
Mode). For `depthSource`, `_` is the depth texture path. Ids can differ in other package versions: the package's
`Editor/Scripts/Build/FulumaShaderKeywords.cs` is the source.
