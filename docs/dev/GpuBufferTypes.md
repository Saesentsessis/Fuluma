# GPU buffer types: structured buffers, constant buffers (data textures later)

Branch `dev/gles_3_x_support` (from `dev/main` at `38dd256`, with `dev/main` merged in at `0827860`). Status:
**implemented** except the step listed as remaining (the Vulkan comparison); the
sections below started as the proposal and now describe the code. Background: `docs/dev/Backlog.md`, "OpenGL ES 3.x: light
data through constant buffers".

**Target: OpenGL ES 3.0** is the minimum, on devices where Unity supports instancing (spike results below). Originally
planned as the floor device: the Galaxy S4 (`RV1DB5DTJ8V`): Adreno 320, Android 10,
ARMv7, no storage buffers in any stage, no `textureGather`. S4 test players are built with **both** 2022.3.62f3
(`Fuluma2022`) and 6000.0.85f2 (`Fuluma6000`): Unity 6000.6 dropped GLES 3.0, so the dev project (6000.7) can't target
it.

## Decisions (user, 2026-11-27)

| Topic | Decision |
|---|---|
| Setting | `GpuBufferType` enum: `Auto` (**default**), `PreferStructured`, `Constant`; data textures later as another value. Resolved value: `ActiveGpuBufferType` |
| `Auto` | URP's per-platform rule: constant buffers on GLES3 / OpenGLCore, structured elsewhere, each falling back to the other. Explicit per-GPU control later through a targeting asset (`Backlog.md`, "Per-GPU targeting asset") |
| Fallback | `PreferStructured` → `Constant`; `Constant` has nothing below it until data textures exist |
| No instancing | `SystemInfo.supportsInstancing == false`: the pass logs an error and draws nothing (no non-instanced fallback) |
| Keywords | `_FULUMA_STRUCTURED_BUFFERS` / `_FULUMA_CONSTANT_BUFFERS` (+ `_FULUMA_CONSTANT_BUFFERS_LARGE`, section 5; `_FULUMA_DATA_TEXTURES` later) |
| Shader layout | `FulumaSpotLightStorage.hlsl` owns every data declaration and the loaders |
| Light records | Start with **L1**, then switch to **L3** and measure the difference (section 4a). Measured 2026-11-30: no gain, **L1 kept**, L3 archived (user) |
| Clip boxes | **B2**: per-camera table of the boxes the visible lights reference (section 4b). Expected content: mostly shared room boxes |
| Box overflow | **O1**: lights whose boxes don't fit the table are skipped, with a warning naming the limit; the limits are documented for users (section 9). Paging (O4) later only if needed |
| Light buffer on GLES 3.0 | A second SubShader at target 3.5 with per-texel loads instead of `GATHER_RED` (section 7) |
| Large windows | **W1**: a keyword for 64 KB windows, chosen at runtime (section 5) |
| Index upload | Compacted on the structured path too, sharing the layout code: branch `dev/compact_visible_indices` from `dev/main` → merged into `dev/main` → `dev/main` merged into this branch (section 6) |
| Stripping | ShaderWorks gets per-platform rules (section 7) |
| Minimum | GLES 3.0, **only on devices where Unity supports instancing** (user, 2026-11-27, after the spikes). The S4 (Adreno 320) is not one: Unity 2022.3 and 6000.0 report no instancing and no constant buffers there, so it is unsupported and no longer the floor device. No other GLES 3.0 device is available for now; the 15C (GLES 3.2) is the reference |
| WebGL 2 | Checked in a browser, lowest priority |
| Release | 0.3.0, after everything else (even after WebGL 2); CHANGELOG / README may be filled on the fly |
| Vulkan comparison (spike 4) | Constant vs structured buffers in one Vulkan player (a `-fulumaGpuBufferType` stress test switch), on the 15C and the 11T: the very last step, after the release (user, 2026-11-28) |
| `Fuluma6000` | Keeps its embedded URP 17.0.4 experiment for the S4 builds |
| Light buffer formats | Glow: B10G11R11 → RGBA16F → the camera's color format; linear depth: R32_UInt (float bits) everywhere, measured against R32F; no refusal, no forced full resolution (section 7) |

## How Unity does it (reference)

- **BatchRendererGroup on GL/GLES** (`core/ShaderLibrary/UnityInstancing.hlsl`, `UnityDOTSInstancing.hlsl`):
  - `UNITY_DOTS_INSTANCING_UNIFORM_BUFFER` on `SHADER_API_GLCORE` / `SHADER_API_GLES3`.
  - `CBUFFER_START(unity_DOTSInstanceData) float4 unity_DOTSInstanceDataRaw[1024]; CBUFFER_END` is a fixed 16 KB window,
    matching the C++ `BatchRendererGroup.GetConstantBufferMaxWindowSize()`, bound per draw at an offset aligned to
    `GetConstantBufferOffsetAlignment()`.
  - Scalars come out of `float4` rows through `Select4` masks ("rewritten … to avoid codegen correctness issues on
    GLES").
  - `#pragma target 3.5 DOTS_INSTANCING_ON` on GL, 4.5 elsewhere.
- **URP Forward+** (`universal/ShaderLibrary/Input.hlsl`, `Runtime/ForwardLights.cs`, `RenderingUtils.useStructuredBuffer`):
  - Under `API_PREFERS_UBO_OVER_SSBO` (GLES3, GLCore, Switch): `float4[1024]` cbuffers, or `float4[4096]` (64 KB) for
    the tile masks with more than 32 lights.
  - `GraphicsBuffer(Target.Constant, n, 16)` filled with `SetData` while the camera renders, and bound with
    `SetGlobalConstantBuffer`.
  - The choice is by `graphicsDeviceType`, because "SSBOs can be slower than UBOs" on GLES3.
  - Arrays are `float4`: "the Unity API does not support uint[]", and std140 vs Metal padding.
- **Gather:** core's `API/GLES3.hlsl` defines `PLATFORM_SUPPORT_GATHER` and a working `GATHER_RED_TEXTURE2D` only from
  `SHADER_TARGET >= 45`; below that it's a compile error.
- **Per-keyword target:** `#pragma target 4.5 _WRITE_RENDERING_LAYERS` in URP: only variants with the keyword need 4.5.
- **APIs from 2022.3 on** (checked in 2022.3.62f3's `UnityEngine.CoreModule.xml`):
  - `SystemInfo.supportsSetConstantBuffer`, `maxConstantBufferSize`, `constantBufferOffsetAlignment`.
  - `GraphicsBuffer.Target.Constant`.
  - `MaterialPropertyBlock` / `Material.SetConstantBuffer(id, GraphicsBuffer, offset, size)`.
- **API limits:**
  - GLES 3.0 guarantees a 16 KB uniform block, 12 vertex uniform blocks, and an offset alignment of at most 256 B.
  - Vulkan guarantees `maxUniformBufferRange` ≥ 16 KB; D3D11/12 give 64 KB.
  - Mali and Adreno are expected to report 64 KB, not measured yet (spike 2).

## 1. Setting and resolution

- **The enum:** `Rendering/URP/GpuBufferType.cs` defines `{ Auto, PreferStructured, Constant }`, with `Auto` the
  default.
- **On the feature:** the serialized `gpuBufferType` (Memory header), the property `GpuBufferType` (its setter
  recreates the pass), and the read-only `ActiveGpuBufferType`.
- **Capabilities** (`GpuBufferTypes.Resolve`, static, internal, fakeable in tests):
  - Structured: `supportsComputeShaders && maxComputeBufferInputsVertex >= 5` (visible list, transforms, lights,
    references, boxes). The 15C's driver refused 5 with a limit of 0; today's `>= 1` is too weak.
  - Constant: `supportsSetConstantBuffer && maxConstantBufferSize >= 16384`. The large variant needs `>= 65536`.
  - Both need `supportsInstancing`; without it, an error and no pass.
- **`Auto` (the default):** the fastest supported type per platform. This is URP's rule
  (`RenderingUtils.useStructuredBuffer`): constant buffers on GLES3 and OpenGLCore even where storage buffers exist,
  structured buffers elsewhere. Each falls back to the other when unsupported.
  - `PreferStructured` means "structured whenever supported", for a user who knows better or wants to measure.
  - Spike 4 checks the rule for this shader on the 15C. If constant buffers turn out slower there, raise it with the
    user before changing the rule.
  - Later, a per-GPU targeting asset lets users override what `Auto` picks on specific devices (`Backlog.md`).
    `Resolve` takes the platform rule as one input, so the asset can slot in ahead of it.
- **The pass** takes the resolved type in its constructor (`_bufferType`, readonly), like `_compatibilityPath`.

## 2. Shader

- **Keyword set** in both passes:
  - `#pragma multi_compile_local _FULUMA_STRUCTURED_BUFFERS _FULUMA_CONSTANT_BUFFERS _FULUMA_CONSTANT_BUFFERS_LARGE`.
  - Targets: `#pragma target 3.5`, plus `#pragma target 4.5 _FULUMA_STRUCTURED_BUFFERS`.
- **`FulumaSpotLightStorage.hlsl`** owns every data declaration. The vertex program only calls
  `FulumaLoadDrawLight(instanceID, out transform, out data, out uint2 boxReferences)` and `FulumaLoadClipBox(index)`.
  - The `StructuredBuffer`s move there from `FulumaSpotLightInput.hlsl`, under `_FULUMA_STRUCTURED_BUFFERS`.
  - `FULUMA_CONSTANT_WINDOW_ROWS` is 1024, or 4096 with the large keyword. It sizes both cbuffers: the records window
    and the box table.
  - The record layout (L1) lives behind two functions: the first row of a light, and its references.
  - `_FulumaVisibleOffset` stays the per-draw integer: the first record row inside the bound window.
  - The fragment stage is unchanged.

## 3. CPU: records gathered after culling

- **`SpotLightRecordGatherJob`** (Burst) writes each kept visible light's packed transform, data and (clip classes only)
  references into one `NativeArray<float4>`.
  - It writes in draw order (slot, then clip class), using the compact layout of section 6.
  - `SpotLightCuller.UploadRecords` runs it from `FinishCulling`, after culling completes and the mirror's
    `CompleteUploads`, together with the clip box table job; at most `SpotLightRecordGatherJob.BatchSize` (256)
    visible lights run inline on the main thread, more are scheduled and completed at once.
  - It reads dynamic transforms after `PackDynamicTransformsJob`, which culling already depends on.
- **Upload:** a per-culler `GraphicsBuffer(Target.Constant, rows + window rows, 16)` with one `SetData` in
  `SpotLightCuller.UploadRecords()`. The extra window of rows means every bound window is fully backed (GL leaves an
  under-sized UBO binding undefined).
- **Windows:** a draw of `count` lights from row `r` binds:
  - offset `o = alignDown(r × 16, constantBufferOffsetAlignment)`;
  - `_FulumaVisibleOffset = (r × 16 − o) / 16`;
  - and draws as many lights as fit before the window's end, then loops.
  - Records stay dense. Alignment costs at most 15 rows of a window.
  - Each extra draw costs ~22 µs of CPU on the G52 phone.
- **Draw loop:** `DrawLights` keeps its signature. The constant path loops the windows:
  - `properties.SetConstantBuffer(RecordsId, culler.Records, offset, windowBytes)`;
  - the box table binding (section 4b);
  - then `SetInteger`, then draw.
- **Mirror on this path:**
  - No light or transform structured buffers and no transform ring.
  - It still raises `BeforeUpload` and runs the dynamic syncs, because the gathers read the store's packed arrays;
    it consumes no dirty ranges (nothing to upload them to). When a structured mirror of the same store exists (two
    renderers with different types), the constant mirror skips its syncs and completes through that sibling, so a
    store syncs once per frame.
  - `Acquire` keys mirrors by (store, buffer type).

## 4. Packing

Per light: transform 16 B, light data 16 B, references 8 B (four 16-bit slots). Per box: 48 B (3 rows). A row is 16 B;
a window has 1024 rows (16 KB) or 4096 (64 KB).

### 4a. Light records: L1 first, then L3

| | Layout | Lights per 16 KB / 64 KB |
|---|---|---|
| **L1** | Interleaved; stride fixed by the clip keyword: 2 rows plain, 3 rows for clip variants (references + 8 B padding) | 512 / 2048 plain, 341 / 1365 clip |
| L2 | Like L1, two clip lights share one references row: `[T0 D0 T1 D1 R01]` | 409 / 1638 clip |
| **L3** | References packed per clip class: single 16 bits (8 lights per row), pair/union/exclude 32 bits (4 per row), general 64 bits (2 per row) | 481 single, 455 pair, 409 general (16 KB) |
| L4 | Structure of arrays per window | like L2, with N fixed per variant |
| L5 | Store-resident data, indices per draw | only stores ≤ 512 lights |

L3's layout is compile-time per clip keyword, and each class is its own draw, so the switch from L1 touches only the
two layout functions (shader) and the gather's per-class writer (C#). Measure L1 vs L3 on both phones: draws per frame,
CPU of the draw loop, GPU cycles.

**Result (2026-11-30): L1 kept, L3 archived** (user's decision) in the dev project's
`Fuluma/Assets/Archive/RecordLayoutL3/` (README with the numbers, the changed files, a patch that re-applies it).
Measured with OpenGL ES players of the same commit on the 15C and the 11T (1024 lights / 433 drawn and 4096 / 1759
drawn, clip-class configurations, 3 rounds): GPU cycles equal within noise; draw loop CPU equal; record gather + upload
slightly slower with L3 (+0.01–0.03 ms on the 11T, up to +0.1 ms on the 15C at 1759 lights). Its only gain, more lights
per window, means fewer draws only on 16 KB devices or past 1365 visible clip lights per window; both phones bind 64 KB.

### 4b. Clip boxes: B2

- **The table:** per camera, the gather finds the boxes the kept visible clip lights reference.
  - It uses a bitset over the store's box indices, then a prefix sum to a compact index.
  - It copies those boxes into a box table (3 rows each) and rewrites each record's references to table indices.
  - The table has the same window size as the records: 341 boxes, or 1365 with the large keyword.
- **Binding:** the table is a second cbuffer, `FulumaClipBoxRecords`, **bound per draw**, though it's the same binding
  for the whole camera while the table fits. Binding it per draw from the start leaves room for paging (4c) without a
  shader change.
- **Upload:** static and dynamic boxes are copied into the table every camera. That's at most 1365 × 48 B = 64 KB,
  usually a few KB.
- **Rejected options:**
  - B1, a store-wide table: a cap per store.
  - B3, per-window tables: the most complex, though it survives as 4c's paging.
  - B4, inline boxes: 3 rows per box per light.

### 4c. Box overflow (under discussion)

**When it happens:** more distinct boxes referenced by the visible clip lights of one camera than the table holds (341 at
16 KB, 1365 at 64 KB). The record count doesn't matter, only distinct boxes.

How likely is that? It depends on how boxes are authored:

| Authoring pattern | Boxes vs lights | Example | Overflow |
|---|---|---|---|
| Shared room boxes: a keep box per room, cut-outs for pillars or doors, many lights per room | boxes ≪ lights | Garage prefab: 8 lights, 2 boxes; ClipBox Demo: 3 lights, 4 boxes; `-fulumaClipRooms` | practically never: 341 visible rooms or pillars at once |
| Per-fixture boxes: every lamp gets its own keep or subtract box | 1–4 boxes per light | a street with a box per lamp | at 16 KB from ~100–340 visible clip lights, at 64 KB from ~340–1365. Within the target of 2–3k lights per scene |
| Mixed | in between | | depends on the share of per-fixture lights |

Options when it does happen:

| | Behaviour | Picture | Cost |
|---|---|---|---|
| O1 | Skip the lights whose boxes didn't fit, warn once | lights pop out | none (the first proposal) |
| O2 | Draw them without the missing boxes | glow leaks through walls, or no cut-out | none |
| O3 | **Paging:** when the next light's boxes don't fit the current table page, close the draw and start a new page (a new box window), bound per draw | always correct | only when overflowing: a sequential pass over the clip lights, more draws (each page ≥ 85 lights at 16 KB in the worst case of 4 distinct boxes per light) |
| O4 | O3, but pages only for the lights past the first table | same as O3 | same, with the common case untouched |

**Decision (user, 2026-11-27):** O1. The user expects mostly shared room boxes.
- When a camera's table overflows, the lights whose boxes didn't fit are skipped. Fill the table in draw order, so the
  skipped lights are the last ones gathered.
- A warning, once per pass instance, names the limit (341 or 1365 visible boxes per camera), the boxes needed
  and the lights skipped.
- Profiling stats count the skipped lights next to `Dropped`.
- The limit is documented for users (section 9).
- Paging (O4) comes later only if real content hits the limit. The table is bound per draw from the start, so it needs
  no shader change.

## 5. Windows larger than 16 KB: W1

- **Why one size per compiled program:** on GL, a block larger than `GL_MAX_UNIFORM_BLOCK_SIZE` fails to link, and
  binding less than the declared block is undefined. So the size is compile-time per variant.
- **`_FULUMA_CONSTANT_BUFFERS_LARGE`** declares 4096-row windows for the records and the box table.
- **`Resolve`** picks it when `maxConstantBufferSize >= 65536`, else the 16 KB `_FULUMA_CONSTANT_BUFFERS`.
- **The C# side** takes everything from the resolved window size: row capacity, lights per draw, table capacity,
  padding, and the overflow threshold.
- **Stripping** keeps per platform only the sizes it can use (section 7).

## 6. Compact index upload (separate change, shared by both paths)

**Today:**
- **Layout:** every bucket of a pool gets an index region sized for the whole pool (`LayOutRegions`), because the
  parallel culling jobs append without knowing the counts.
  - That's 4 buckets per pool with the built-in LODs, 7 with `LargeOnly`, up to 17.
  - So the index array is `buckets × (static + dynamic)` entries: 1.75 MB on the CPU for 65,536 lights with `LargeOnly`.
  - The GPU buffer grows to the end of the last used region, next power of two: up to 2 MB.
- **Upload:** `Upload()` makes one `SetData` per non-empty slot with only the kept indices. The bytes are already
  minimal; the waste is 4–34 calls per camera and the oversized GPU buffer.

**Change:**
- After `Complete`, the culler computes each slot's compact start (a prefix sum over the kept counts).
- It copies the kept indices densely (Burst) and uploads them with one `SetData` into a buffer sized for the visible
  lights.
- The draw ranges (`InsideDraw` / `OutsideDraw` / `LargeDraw`) return compact starts.
- The constant path's record gather reuses the same slot starts and per-class offsets.

**Where:** a global change, made on its own branch from `dev/main` (proposed `dev/compact_visible_indices`), then merged
into `dev/main` and from there into `dev/gles_3_x_support` (decided). Measure before and after: culling and upload
markers, frame time on the phones.

## 7. OpenGL ES 3.0 beyond the spot light shader

- **Light buffer shader** (`FulumaLightBuffer.shader`):
  - Its depth downsample and depth-aware composite passes are `#pragma target 4.5` for `GATHER_RED`, which
    `API/GLES3.hlsl` only provides from 4.5.
  - Done (2026-11-28): a second SubShader at target 3.5 with per-texel loads (4 `LOAD`s per gather), LOD 100 under
    the gather SubShader's 200; both compile `FulumaLightBuffer.hlsl`. GLES dumps: `#version 300 es` without
    `textureGather` vs `#version 310 es` with it; on desktop the forced load SubShader draws the same pictures.
    Unity picks the first SubShader the device supports, so GLES 3.0 devices get the loads with no keyword and no
    runtime choice.
  - **Render target formats (researched 2026-11-27):**
    - GLES 3.0 core renders to no float format: R11F_G11F_B10F, RGBA16F and R32F need `EXT_color_buffer_float` /
      `_half_float`.
    - GLES 3.2 made float rendering core, so only GLES 3.0/3.1 devices can lack it. gpuinfo has the extensions in
      ~66% / ~63% of **all** reports, and ~27% of the reports are GLES 2-only, so roughly 90% of GLES 3 devices have
      them.
    - Core GLES 3.0 does render to RGBA8, sRGB8_A8, RGB10_A2 and the integer formats, R32UI included.
  - **What URP does** (14.0.12 and 17.7, `MakeRenderTextureGraphicsFormat`):
    - HDR on means B10G11R11, else RGBA16F (checked with `IsFormatSupported`), else
      `SystemInfo.GetGraphicsFormat(DefaultFormat.HDR)`, "which might actually be a LDR format on old devices".
    - URP never refuses HDR: on such a device the camera silently renders LDR.
    - That's why full-resolution draws always work: they blend into URP's camera target, in whatever format URP got.
  - **Today's light buffer** picks B10G11R11 else RGBA16F for the glow, and R32F else R16F for the linear depth,
    without checking that the fallback is renderable (`DownsampledLightBuffer.cs`). A device without the extensions
    would fail to create them.
  - **Decided (user, 2026-11-27):** make the light buffer work wherever the camera works, without the extensions.
    - **Glow:** B10G11R11 → RGBA16F → the **camera color target's format** (LDR on such a device). Blending into a
      UNORM buffer clamps at 1, the same clamp the full-resolution draws get on that camera, so the picture matches.
    - **Linear depth:** R32F → **R32_UInt** holding the float's bits (`asuint` on write, `asfloat` on read). It's
      core-renderable on GLES 3.0, exact, the same 4 bytes, and only ever point-loaded or gathered, never filtered.
      R16F goes, since it needs the same extension family and loses depth precision.
    - R32_UInt **everywhere**: one shader path, no new variant. Done 2026-11-28 (`FulumaLowResDepth.hlsl`; declared as
      plain `Texture2D<uint>` since core 14 has no `TYPED_TEXTURE2D`). Measured against R32F, GLES players, feature
      matrix base scene (433 lights drawn), GPU cycles, 3 rounds each: 15C 18.21 -> 18.27 M (+0.3 %) at scale 0.5,
      12.06 -> 12.07 M (+0.1 %) at 0.25; 11T 4.86 -> 4.87 M (+0.2 %) and 3.54 -> 3.55 M (+0.2 %); desktop
      (`Benchmark_ManyOverlappingLights`, RTX 3060) within its noise. No cost.
    - The glow falls back to the camera color's format when neither B10G11R11 nor RGBA16F can be blended into (done
      2026-11-28; test with the fallback forced on desktop).
- **Scene depth:** no depth input attachment or framebuffer fetch, so URP's depth texture copy is used
  (`NeedsCameraDepthTexture`).
- **Spot light shader:**
  - Everything it uses exists in GLSL ES 3.00: integers, bit operations, `unpackHalf2x16`, `floatBitsToUint`, highp
    fragments, `gl_InstanceID`.
  - The general clip variant uses 13 of the 15 guaranteed fragment input rows.
- **Instancing:** `supportsInstancing` false → an error, no pass. Unity reports false on some GLES 3.0 GPUs whose drivers
  have instancing (the S4's Adreno 320), so GLES 3.0 support is limited to devices where Unity enables it; the error
  message and the docs say so.
- **Per-platform stripping (done 2026-11-29, with ShaderWorks 0.2.0; design in ShaderWorks' repository,
  `docs/dev/PerPlatformStripping.md`):** `FulumaShaderStrippingSource` keeps per compiler platform what
  `GpuBufferTypes.Reachable` gives on its graphics APIs (table `GpuBufferApiSupport`), and `FulumaBufferTypeBuildCheck`
  warns when a Custom selection strips a reachable type. The plan was:
  - an explicit `Constant` strips the structured variants;
  - `PreferStructured` / `Auto` keep the constant variants only for GLES3x, OpenGLCore and WebGL;
  - each platform keeps only the window sizes it can use.
- **S4 builds:** ARMv7 players from `Fuluma2022` (2022.3.62f3) and `Fuluma6000` (6000.0.85f2). `Fuluma6000` keeps its
  embedded URP 17.0.4 from the backbuffer experiment (user's choice); its two switches are off unless passed on the
  command line.

## 8. Tests

- **Render suite:** runs on both buffer types (`RenderScene` pins the type; D3D12 forced to `Constant`) and both window
  sizes.
- **Windows:** regions past one window, mixed clip classes in a slot, unaligned starts, alignment 16 / 256.
- **B2:** remapped references, static and dynamic boxes, overflow (skipped lights plus the warning).
- **`Resolve`:** including `Auto`, with faked capabilities; and the instancing error.
- **Compaction (section 6):** its own tests on its own branch: compact starts, one upload, unchanged pictures.
- **Phones:** render and the feature matrix on the 15C (GLES 3.2) and the S4 (GLES 3.0) from both Unity versions.

## Spike results (2026-11-27)

The spike lives outside the repo, in `Assets/Spikes/ConstantBuffers/` of `Fuluma6000` and `Fuluma2022`. It is a
standalone shader with the planned declarations and records, plus a renderer feature drawing three windowed instanced
draws through `MaterialPropertyBlock.SetConstantBuffer`, with a screen readback check.

1. **GLES compile: pass.**
   - The constant variants compile to `#version 300 es`, with `layout(std140) uniform FulumaSpotLightRecords { vec4
     _FulumaSpotLightRecords[1024]; }` (4096 for the large variant) and the box table likewise.
   - The record row is indexed as `gl_InstanceID * 3 + _FulumaVisibleOffset`. `_FulumaVisibleOffset` stays a plain
     uniform.
   - Only the structured variant compiles to `#version 310 es` (std430 SSBOs), so the per-keyword `#pragma target 4.5`
     works.
   - Vulkan, D3D11 and Metal compile all three variants too.
2. **Limits:**

   | | 15C (Mali-G52, GLES 3.2) | S4 (Adreno 320, GLES 3.0 V@127.0) |
   |---|---|---|
   | `supportsSetConstantBuffer` | True | **False** |
   | `maxConstantBufferSize` / alignment | 65536 / 16 | **0** / 16 |
   | `supportsInstancing` | True | **False** |
   | `maxComputeBufferInputsVertex` | 0 | 0 |
   | Shader level | 50 | 35 |
   | B10G11R11 / RGBA16F / R32F / R32_UInt render | y / y / y / y | y / y / y / y |

   - Same values from Unity 2022.3.62f3 and 6000.0.85f2.
   - The S4's driver lists `GL_EXT_color_buffer_float` / `_half_float`. Instancing and uniform buffer binding are core
     GLES 3.0, so Unity disables them for this GPU or driver; that looks like a device workaround.
   - Unity's API for overriding such workarounds per device (`UnityEditor.HardwareProfiles`) exists only in 6000.7,
     which can't build for GLES 3.0.
   - Both devices report `IsFormatSupported(B10G11R11, Sample)` false on GLES. To check before the light buffer work: the
     light buffer samples it in the composite.
3. **Windowed draws:**
   - 15C: **pass** in RenderGraph (6000.0) and Compatibility Mode (2022.3), for 16 KB and 64 KB windows. That covers
     non-zero aligned window offsets, an unaligned first row inside a window, a window ending at the buffer's padding,
     and the box table bound at an offset.
   - S4: not run. Without instancing, `DrawMeshInstancedProcedural` can't run, and the spike shader reports unsupported.
4. **Vertex cost:** not run yet; it needs the real constant path.

## Constant path on devices (2026-11-28, commit b759ef0)

Profiling players from the dev project (6000.7.0b4), the feature matrix's base scene (1024 lights, 300 occluders, 433
drawn, frozen, MSAA off): the GLES player resolves Auto to constant buffers (64 KB windows on both phones), the Vulkan
player to structured buffers. GPU active cycles per frame (Mali counters), median of the last three samples:

| Scenario | 15C GLES (constant) | 15C Vulkan (structured) | 11T GLES (constant) | 11T Vulkan (structured) |
|---|---|---|---|---|
| Full resolution | 40.0 M | 41.3 M | 9.5 M | 8.95 M |
| Clip box rooms + cut-outs | 41.1 M | 40.6 M | 9.6 M | 9.05 M |
| Light buffer 0.25 | 12.1 M | 11.1 M | 3.55 M | 3.50 M |

- Within -3 % to +9 % of each other; these compare whole APIs and drivers, not only the buffer type (spike 4 would
  force Constant on Vulkan in one player: needs a stress test switch).
- No errors, link failures or skipped-light warnings; pictures match the Vulkan captures.
- 16 KB windows weren't measured on phones (both bind 64 KB); the suite covers them on desktop
  (FULUMA_GPU_BUFFER_TYPE=ConstantSmall).

## Spikes before the refactor

1. **GLES compile:** compile the constant variants (16 and 64 KB) for GLES3x. Check `layout(std140) uniform` with a
   dynamically indexed `vec4` array, and that non-structured variants stay at `#version 300 es`.
2. **Limits on both phones** (the S4 must accept USB debugging first): log `maxConstantBufferSize`,
   `constantBufferOffsetAlignment`, `supportsSetConstantBuffer`, `supportsInstancing` and the light buffer formats.
3. **One windowed draw on the S4 and the 15C:** `MaterialPropertyBlock.SetConstantBuffer` with a non-zero offset through
   `DrawMeshInstancedProcedural`, in RenderGraph (6000.0) and Compatibility Mode (2022.3). Adreno 3xx has a history of
   UBO driver bugs, so this one could sink the plan on the floor device.
4. **Vertex cost:** UBO vs SSBO on the 15C under Vulkan and GLES where both run. This decides what `Auto` picks.

## 9. User documentation (written with the code)

- **`Documentation~/FulumaRenderFeature.md`:**
  - The GPU Buffer Type setting, what `Auto` picks per platform, and `ActiveGpuBufferType`.
  - A limits table for the constant path:
    - lights per draw (512 / 341 at 16 KB, 2048 / 1365 at 64 KB);
    - visible clip boxes per camera (341 or 1365) and what happens past it (lights skipped, a warning);
    - the window size chosen from `maxConstantBufferSize`.
  - The instancing requirement and its error.
  - The light buffer's float render target requirement on GLES 3.0.
- **Clip box docs:** the per-camera box limit on constant buffers, with advice to share room boxes between lights.
- **README** Platform Support: OpenGL ES 3.0+ "on devices with GPU instancing (`SystemInfo.supportsInstancing`); Unity
  disables it on some older GPUs, e.g. Adreno 3xx", and WebGL 2 once checked; Requirements (instancing).
- **CHANGELOG 0.3.0:** filled as each piece lands.

## Open questions

1. **Per-GPU targeting asset:** its shape, and whether it lives in ShaderWorks (`Backlog.md`).
