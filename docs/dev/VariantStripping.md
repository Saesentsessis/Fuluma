# Shader variant stripping

Status: implemented 2026-11-23 (design agreed with the user the same day, reviewed by a second model; its findings are
folded in below). Verified with an Android player build of the dev project: the spot light shader kept 48 of the 1728
variants that reached the stripper (12 per pass and graphics API), the light buffer 6 of 8.

## What the user gets

A **Project Settings > Fuluma** page with a **Shader Variant Stripping** section, modelled on Unity's Graphics > Fog
Modes. Settings live in `ProjectSettings/FulumaSettings.asset` (Editor only, versioned with the project).

- **Automatic** (default): keep what the build's Fuluma render features use, plus every variant listed in the shader
  variant collections on the page. Option **Count Inactive Features** (default off).
- **Custom**: one checkbox per value of every keyword group; a variant is kept if all its values are ticked. **Import
  from Automatic** ticks what Automatic would keep for the active build target.
- **Excluded combinations** (both modes, applied last): each entry picks a value or *Any* per group; every variant with
  all picked values is stripped. An entry only applies to passes and stages that declare every group it picks (so an
  entry picking a vertex-only group doesn't strip fragment programs). An entry naming a
  value that no longer exists, or picking nothing, strips nothing.
- **Preview**: per shader, "keeps N of M variants" for the active build target, without building.
- **Log Summary** (one line per shader per build) and **Write Report** (`Logs/ShaderStripping/<source id>.json`, sorted,
  diffable).
- A runtime switch from a script to a stripped variant gets Unity's own behaviour. Play mode doesn't warn.

Stripping only affects player builds (and asset bundle builds, see Limits); the Editor always has every variant.

## Fuluma's Automatic rules (per feature, exact: a variant is kept if one feature allows all its keywords)

| Group | Kept |
|---|---|
| Depth source | Scene Depth off: `_DEPTH_NONE`. On: the depth texture and `_DEPTH_LOW_RES` (both paths, so Light Buffer Scale can change at runtime; user's choice), plus both input attachment variants on 6000.6+ (device support and the camera target's MSAA are only known at runtime). |
| Clip class | Clip Boxes on: all six; off: none |
| Wide cones, phase, falloff (spot only) | the feature's settings |
| GPU buffer type | Per compiler platform (since 2026-11-29): what `GpuBufferTypes.Reachable` gives for the feature's setting on each of the platform's graphics APIs (union; D3D11 and D3D12 share `D3D` before 6000.7), from the spec-only table `GpuBufferApiSupport` (design: ShaderWorks' `docs/dev/PerPlatformStripping.md`, section 4). No platform or no mapped API: everything the setting can pick anywhere. |
| Light buffer `_FULUMA_CHECKERBOARD` | Depth Aware with scene depth: on; else off. Kept even at scale 1 (user's choice). |

Inactive features count only with Count Inactive Features. Features are those of every renderer of the URP assets the
build uses: the Quality levels active for the target, and Graphics settings' default when a level has none.

## Architecture

The framework moved to its own package on 2026-11-24, before 0.1.0 shipped:

- ShaderWorks (`com.saesentsessis.unity-shaderworks`, repository `Saesentsessis/unity-shaderworks`):
  `Editor/Stripping/` = `Saesentsessis.Shaders.Stripping.Editor` (namespace `Saesentsessis.Shaders.Stripping`),
  depends on UnityEditor, Burst, Collections and Mathematics only (no SRP). Tests in `Tests/Editor/Stripping/`
  (`Saesentsessis.Shaders.Stripping.Editor.Tests`), run in that repository's test projects.
- `Editor/Scripts/Build/`: Fuluma's side. `FulumaShaderKeywords` (schemas), `FulumaShaderStrippingSource`
  (Automatic rules, URP lookups), `FulumaProjectSettings` (`ScriptableSingleton`), `FulumaSettingsProvider` (the page).

Framework pieces:

- **Schema**: `ShaderKeywordSchema` (id, shader name, groups; former ids), `KeywordGroup` (one `multi_compile` line, up
  to 64 values, at most one without a keyword; former ids), `KeywordValue` (keyword or none; former keywords). Each value
  gets one bit of a 256-bit `VariantBits`; a group never crosses a 64-bit word.
- **Patterns**: a keep or exclusion pattern is a set of allowed bits; a variant matches when it is a subset. Groups a
  pass or stage doesn't declare contribute no bits (keep patterns accept them; exclusions listing them are dropped for
  that pass). `VariantMatching.IsKept` is the single test.
- **Decoding**: `PassLayout` per (subshader, pass, stage) from `ShaderUtil.GetPassKeywords(shader, pass, stage)`
  (documented on 6000.3 and 6000.7; no platform overload there), queried through `IKeywordQuery` structs
  (`KeywordSetQuery` for builds, `KeywordNameQuery` for tests). A variant with two values of a group on, or none on in a
  group without a no-keyword value, is kept and counted as unrecognized.
- **Rules**: `StrippingRules` per schema per build. Fails open (keeps everything, one warning) when the shader lacks a
  schema keyword, the source throws, a shader variant collection can't be read, or Automatic finds no pattern.
- **Build hook**: `ShaderVariantStripper` owns `IPreprocessShaders` (callback order 1000, after URP's) plus pre/post
  build callbacks. `StrippingSession` is created by the first processed shader and ended by the post-build callback or
  the Editor's next update (asset bundle and failed builds call no post-build callback); a new build first ends any
  leftover session. Kept entries are compacted forward and the tail cut once (back-to-front `RemoveAt` is quadratic).
- **Sources**: `IShaderStrippingSource` (stable id, display name, schemas, settings, `CollectAutomaticPatterns`), found
  through `TypeCache`, sorted by type name, one instance per build.
- **Settings**: `ShaderStrippingSettings` (serializable, `version`), stores values by keyword id, Custom as *denied*
  values (a value a package adds is kept by default), exclusions as group/value ids. Unknown ids are kept untouched.
  Drawn by `ShaderStrippingSettingsGui` (IMGUI, Undo on the owner object).
- **Shader variant collections**: read through `SerializedObject` (`m_Shaders` / `second.variants` / `keywords`; no
  public API enumerates them), pass types ignored, guarded (failure = keep everything).
- **Burst**: only `CountVariantsJob`, the preview's enumeration of every combination of a pass's groups, which grows
  with the product of group sizes. The build path is plain C#: its cost is Unity's per-variant `IsEnabled` queries,
  which Burst can't reach, and a synchronous Burst compile would cost more than every evaluation of a build.

## Tests

Framework (`Saesentsessis.Shaders.Stripping.Editor.Tests`, in ShaderWorks): bit layout and validation, `FromKeywords`, decoding and
unrecognized variants, keep and exclusion semantics including groups a pass lacks, settings surviving value reordering,
renames through former ids, JSON round trip, the Burst count against a managed enumeration.

Fuluma (`FulumaShaderStrippingTests`): each schema equals its shader's local keywords both ways (catches a keyword added
to a shader but not the schema), per-pass counts (4320 / 14 variants, one per pass with one value per group), and the
patterns a feature keeps. `GpuBufferStrippingTests`: the reachable variants per API and setting (the design's table),
this machine's pick against the table, the source's pattern per platform (Direct3D 11 / 12 and their union, OpenGL ES,
WebGL), the feature walk, and the Custom-mode build check (`FulumaStrippingBuildCheck`: warnings per API, per-API
overrides, nothing in Automatic).

## The build check covers every group (user, 2026-12-04)

`FulumaStrippingBuildCheck` (was `FulumaBufferTypeBuildCheck`) warns before a player build about anything the settings
strip that a feature of the build draws with. A feature's needs are its Automatic pattern (`SpotLightPattern`,
`PointLightPattern`, `LightBufferPattern` of `FulumaShaderStrippingSource`), so the check costs no second description
of the settings:

- **Custom mode**, per compiler platform (the selection can differ per platform override): every group but the GPU
  buffer type (still checked per graphics API with `GpuBufferTypes.Reachable`), warning per feature, shader and group
  with the stripped values' names. A selection that keeps no value of some group strips the whole shader: one warning
  per shader instead of one per group.
- **Excluded combinations**, in both modes: an exclusion warns when every group it constrains holds a value the feature
  draws with (in Custom mode: and the selection keeps), naming the combination.

Why: a stripped value isn't detectable at runtime. Unity draws with the closest variant left, which can be another
path reading unbound data (a feature with Spot Light Lookup Table off and every quadrature variant stripped draws the
table variant with no table: wrong glow), or the error shader with strict variant matching. Tests:
`GpuBufferStrippingTests.BuildCheck_*`.

## What a variant costs in a player (measured 2026-12-04)

Vulkan development players of the stress scene (1024 spot + 256 point lights) on a Xiaomi 15C (Mali-G52). Packed: the
shaders' size in the build (`BuildReport.packedAssets`, `FulumaProfilingBuild.LogShaderSizes`). Runtime:
`Profiler.GetRuntimeMemorySizeLong` of each shader object (the stress test's "Fuluma shader memory" line), checked
against `dumpsys meminfo` (app PSS).

| Player | Spot variants | Point variants | Packed | Runtime | App PSS |
|---|---|---|---|---|---|
| Trimmed (`BuildAndroidFastTablePlayer`) | 24 | 2 | 152 KB | 608 KB | |
| Automatic stripping (the dev renderer's features) | 144 | 144 | 1.7 MB | 6.5 MB | 381 MB |
| One eighth of every variant (`BuildAndroidVulkanEighthPlayer`) | 2160 | 540 | 6.1 MB | 59.5 MB | 443 MB |
| Every variant (extrapolated from the eighth) | 17280 | 4320 | ~48 MB | ~475 MB | |

- **Every variant in the build stays resident, decompressed:** runtime memory grows linearly with the variant count
  (spot ~24 KB per variant at runtime, ~2.5 KB packed; point ~14 KB / ~0.9 KB; the Automatic set's spot variants ~29 KB,
  more of them clip variants). The PSS difference (+62 MB, almost all "Unknown" native) confirms it. Unity's Shader
  Variant Loading Settings were at their defaults (chunk count 0 = unlimited).
- So Automatic stripping is what keeps a game's shader memory small; each extra variant costs 14-30 KB. Not measured
  yet: fewer multipliers in the Automatic set (GPU buffer types 3x on Android, clip classes, `dynamic_branch` for cheap
  keywords).
- **Shader Variant Loading settings** (a game's Player setting, per platform; Fuluma can only document them), the
  one-eighth player rebuilt with Android overrides (`BuildAndroidVulkanEighthChunkedFromCommandLine`):

  | Chunk size x count | Packed | Runtime | App PSS |
  |---|---|---|---|
  | 16 MB x unlimited (Unity's default) | 6.1 MB | 59.5 MB | 443 MB |
  | 16 MB x 1 | 6.1 MB | 34.2 MB | 425 MB |
  | 1 MB x 1 | 6.5 MB | 14.1 MB | 385 MB |

  With 1 MB x 1 the 2700-variant player is about as large as the 288-variant Automatic one (381 MB PSS); smaller
  chunks compress 6% worse. The stress scene's frame times didn't change (CPU 60-67 ms, GPU 48-59 ms in every player,
  within the run-to-run noise), but it draws few distinct variants: a scene switching between many variants that live in
  different chunks may decompress chunks every frame. Not measured.
- **Compile cost** (same day, i5-11400F, 6 cores / 12 threads): the full builds reported ~4.2-4.8 s CPU per point
  variant and ~5.7-5.9 s per spot variant on Vulkan (12 compiler processes; every variant ~2.5 hours). Not the build
  pipeline: the trimmed build's 24 plain spot variants compiled fresh cost 0.44-0.49 s each (Development or not) against
  0.20 s one at a time in the Editor (`ShaderCompileTimer`, a throwaway define in `FulumaLightCommon.hlsl` for fresh
  compiles). It's the variant mix: clip boxes multiply with the constant-buffer layouts. Spot outside pass, single fresh
  compile:

  | | No clip | One box | General clip |
  |---|---|---|---|
  | Structured buffers | 0.28 s | 0.35 s | 0.46 s |
  | Constant buffers 16 KB | 0.37 s | 0.79 s | 1.21 s |
  | Constant buffers 64 KB | 0.89 s | 2.71 s | 4.41 s |

  Every fragment feature on top adds 5-20%. **The slow stage is FXC on the vertex stage** (general clip, vertex: D3D11
  0.10 / 0.95 / 4.31 s for structured / 16 KB / 64 KB; GLES 3 and Vulkan, which go through FXC first, 0.39-0.42 / 1.03-1.10
  / 3.70-3.75 s; fragment stages flat): its time grows with the dynamically indexed constant array's size times the
  dynamic reads (four boxes x three rows of `_FulumaClipBoxRecords`). The output doesn't: the 16 KB and 64 KB variants
  are identical but for the two array declarations (DXBC, GLSL and SPIR-V; fragment stages byte-identical). The 64 KB x
  clip variants, ~28% of all, dominate a full build.
- **Fewer dynamic read sites (user, 2026-12-04, implemented):** FXC's cost is per dynamically indexed read site, the
  first being the most expensive. The general variant loads its four boxes in a `[loop]` (one site instead of four), the
  pair / union / exclude variants their two, and the constant-buffer box loaders read the three rows in a `[loop]`
  (`ClipBoxVaryings.hlsl`, `Fuluma{Spot,Point}LightStorage.hlsl`). FXC alone, spot outside vertex: 64 KB general 4.46 ->
  2.00 s, one box 2.74 -> 2.11 s, 16 KB general 0.91 -> 0.38 s (row-loading the light's records too, or a `float3x4`
  box layout, gained nothing). About 2 s per 64 KB clip variant is left: ~1 s per remaining read site (the box and the
  light's records). One-eighth build: spot passes 8203 -> 6106 s and 4180 -> 3016 s CPU (-26%, -28%), point outside
  759 -> 604 s (-20%). Programs (every clip class x buffer type x pass, both lights, D3D11 / Vulkan / GLES 3): all 216
  fragment stages byte-identical; 48 of 216 vertex stages identical (no clip boxes, structured one box); the others are
  smaller statically (spot general constant buffers DXBC 364 -> 285, SPIR-V 2511 -> 1784) except one box with constant
  buffers (232 -> 245), but execute more (the loop body per slot plus selects; GLSL keeps a real `for`).
  **On the phones it costs nothing measurable** (`cliploop_matrix.sh`, `BuildAndroidClipLoopPlayer`: 24 spot variants,
  before / after players, 1024 lights in `-fulumaClipRooms 12` rooms, 2 rounds, new stress switch
  `-fulumaGpuBufferType`): total GPU Mcycles within the ~0.5% noise everywhere (15C one box 38.24 -> 37.83 structured,
  37.74 -> 37.77 constant; general 62.91 -> 62.12 / 62.40 -> 62.61; 11T general 17.18 -> 17.16 / 17.09 -> 17.24, the
  last one round). Mali's non-fragment queue (vertex + tiling) shows it only in the 15C's constant-buffer general scene:
  1.32 -> 1.47 Mcycles (+11%, 0.2% of the frame); the 11T 0.61 -> 0.62.

## Limits and follow-ups

- Asset bundles / Addressables: changing stripping settings doesn't change a bundle's hash; rebuild bundles cleanly
  after changing them.
- Two packages embedding this framework would compile the same assembly name twice: extract it to its own package before
  a second consumer.
- Compute shaders (`IPreprocessComputeShaders`, kernels instead of passes) aren't covered yet; Fuluma's planned GPU
  culling shader will need it.
