# Backlog

Known issues and ideas not scheduled for a release yet. Newest first.

## Issues

### Per-device overrides of the render feature's enum settings (design idea, user, 2026-12-04)

- **Why:** phones differ in what they are bound by, so the best setting differs per device. Measured with profiled spot
  lights (`LookupTextures.md`, "Cutting the texture reads"): the trapezoid estimator costs +1% over unprofiled Accurate
  on the Xiaomi 15C (Mali-G52, ALU bound) but +21% on the 11T (Mali-G77); a texture fetch is worth ~2 ALU units on the
  11T, ~0.4 on the 15C. (Both phones still preferred texture reads over the ALU that replaced them.)
- **Vision (user):** every enum setting of the feature gets an **Auto** value; Auto resolves at runtime from a
  **device override list**, a ScriptableObject asset with entries (device filter -> values), falling back to the
  feature's default. Relates to ShaderWorks' per-platform stripping design and device filter list
  (`unity-shaderworks/docs/dev/PerPlatformStripping.md`: the list refines Auto only, custom wildcard matcher).
- **Stripping:** a build keeps the union of the feature's values and every override whose device filter can match the
  build's platform (not every variant): Automatic stripping stays possible, per platform.
- **Not decided:** which settings get Auto first (candidates: spot light quality / profiled estimator, light buffer
  scale and upsample, GPU buffer type already has Auto), where the list lives (feature field or project settings),
  how runtime switching rebuilds passes.

### Measure what each optional module costs when unused (before any compile-time opt-out defines)

- **Idea (user, 2026-12-04):** scripting defines that compile whole modules out for projects that never use them, e.g.
  `FULUMA_NO_CLIP_BOXES`. Technically viable: package runtime code compiles with the project's Scripting Define
  Symbols. Not decided: first measure what each module costs while unused, then add defines only where the gain is
  clear.
- **Candidates:** clip boxes; point lights (shader, pass, culling, chord table code); lookup tables; the constant-buffer
  (GLES) path; linked lights.
- **Measure per module, with the module present but unused** (store with lights, no boxes / no point lights / table off /
  structured buffers / no linked lights) against a build with its code removed (a throwaway branch with the code fenced
  is enough for the measurement):
  - native memory per light and fixed allocations (store, mirror, culler, registry);
  - fixed per-frame CPU, main thread and workers (profiler markers, `Fuluma.*`);
  - player code size (IL2CPP, `BuildReport`) and shader variants kept by Automatic stripping;
  - GPU memory (buffers allocated with the mirror).
- **Expected for clip boxes** (from reading the code, 2026-12-04): near zero per-frame CPU (the clip class partition
  runs only when a store has boxes; reference uploads touch dirty ranges only), 8 B of references per light on the CPU
  and on the GPU, the box array and its buffers allocated with the store (user's choice of 2026-11-20). They touch 39
  runtime files (835 lines), 10 editor files, 13 shader files and 35 test files.
- **Constraints if defines are added:** opt-out names (`FULUMA_NO_*`); keep serialized types and fields compiled
  (`FakeLightClipBox`, the slots on every light: removing them loses data and leaves missing scripts when the define is
  toggled), remove only behavior and memory; wire each define into the variant stripping (shaders don't see C# defines);
  shared GPU layouts stay (the point light constant-buffer record keeps its clip box references); a compile-only CI job
  per define, test runs for the risky ones (every define doubles the configurations).

### One-off: Constant_DrawsClipClassesLikeStructured(False) on 6000.0 RenderGraph

- **Seen:** 2026-12-03, once, in the 6000.0.85f2 RenderGraph suite of the scratch project `s60`: the constant-buffer
  render differed from the structured one by 0.469 (limit 0.002). That run overlapped two Android builds compiling
  shaders in the worktree and their processes being killed. Two reruns of the test alone right after: every case passes.
- **Not investigated.** If it comes back, compare which clip class differs (the test's per-class images) and whether the
  mirror or the constant-buffer windows were rebuilt between the two renders.

### Point light lookup table: a disc at the lamp with the camera inside the lamp's core

- **Seen:** 2026-12-02, by the user, WebGL 2 player (lookup table, Henyey-Greenstein g 0.8, CPU bake), with the camera
  millimeters from a point light's center: a bright spot toward the lamp, like a small copy of the light, invisible from
  farther away; the near-plane fade hides it.
- **What is physical:** the model has a bright spot in the lamp's direction at every distance. With forward scattering
  the glow peaks sharply toward the lamp (a cone-shaped peak the display saturates into a dot); up close, the little haze
  left between the camera and the lamp scatters forward into the camera thousands of times more than the haze behind it
  scatters back (g 0.8: phase 45 forward vs 0.012 back). Measured against the brute force (temporary Editor test, camera
  at the lamp looking at it, every pixel of 128 x 128): down to 5% of the range from the lamp the table is within 0.8% at
  every pixel; the closed form (+ 5 phase samples) draws the peak 20-26% too dim.
- **What is wrong:** with the camera inside the lamp's core (closer than `FULUMA_SOURCE_RADIUS`, 2% of the range, to the
  lamp), the table draws the spot as a wider disc with a visible edge:

  | Camera from the lamp (of the range) | Table, worst pixel (60° / 10° field of view) | Closed form |
  |---|---|---|
  | 0.002 | 19% / 6% off | 100% off (twice too bright at the center) |
  | 0.0005 | 49% / 12% off | 93% off (flat: no spot at all) |

  Cause: those rays pass within a few thousandths of the range from the lamp (table rows 0-6, rows are uniform in
  sqrt(h / range)), and the chord's near end sits within ~0.1 rad of the closest point (phi = 0), where the phase changes
  from forward to backward over a width of h / H in phi. Bilinear interpolation between those rows and columns doesn't
  follow it. The closed form's 5 phase samples fail there too.
- **Proposed fixes:**
  1. Fade the glow while the camera is inside a light's core, like the near-plane fade but by the camera's distance to
     the lamp (per light, in the vertex stage: cheap). Hides the case rather than fixing it, as the near-plane fade does.
  2. More table resolution near the lamp: more rows, or a row mapping denser near h = 0 relative to the lamp size (and
     columns denser around phi = 0). Costs memory or a different addressing; measure the accuracy per mapping first
     (the Python model in the scratch `inside_rings.py` / `anchor_compare.py` style, then the Editor comparison).

### Vulkan: one early frame draws without the visible light buffer

- **Seen:** 2026-11-27, Xiaomi 15C (Vulkan), every run of the Android profiling player, with the old and the compact
  index upload alike: once, early in the run, "Vulkan: Shader requires a compute buffer `_FulumaVisibleSpotLights`, but
  none provided. Skipping draw calls to avoid crashing."
- **Effect:** that frame's light draws are skipped (no crash). Likely a draw recorded before the culler's buffer
  exists (it is created on the first upload with visible lights). Not investigated.

### Per-GPU targeting asset (device filter list) for `GpuBufferType.Auto`

- **Asked:** 2026-11-27, by the user, while designing constant buffers (`docs/dev/GpuBufferTypes.md`).
- **Idea (user):** a generic, optional asset in the spirit of Unity's `VulkanDeviceFilterLists` /
  `D3D12DeviceFilterLists`: rules that match devices and pick a value, for explicit control over what `Auto` resolves to.
  Without the asset, `Auto` keeps URP's per-platform rule. Stripping reads it to keep the variants its rules can pick.
- **Unity's lists (reference):**
  - They are ScriptableObjects in Player Settings (`PlayerSettings.Android.androidVulkanDeviceFilterListAsset`,
    `d3D12DeviceFilterListAsset`, `webGPUDeviceFilterListAsset`), with allow, deny and graphics-jobs-mode lists.
  - Vulkan entries: vendor, device (GPU) name, brand, product, Android OS version, Vulkan API version, driver version
    strings.
  - D3D12 entries: vendor, device name, device type, and driver version / feature level / graphics memory / processor
    count, each with a comparator.
  - They exist from Unity 6000.x only (not in 6000.0 or 2022.3) and drive engine choices only, so Fuluma needs its
    own.
- **Matching inputs (what `SystemInfo` gives, examples from the test devices):**
  - Graphics API (`graphicsDeviceType`): an enum mask.
  - Vendor (`graphicsDeviceVendor`: "ARM", "Qualcomm", "NVIDIA"): regex. `graphicsDeviceVendorID` is reliable on
    desktop only, often 0 on mobile GLES.
  - GPU name (`graphicsDeviceName`: "Mali-G52 MC2", "Adreno (TM) 320", "NVIDIA GeForce RTX 3060"): regex. The main key.
  - API and driver string (`graphicsDeviceVersion`: "OpenGL ES 3.0 V@127.0 AU@ (GIT@…)", "OpenGL ES 3.2
    v1.r49p1-03bet0…"): regex. This covers API versions and crude driver matches. A numeric driver comparator needs a
    parser per vendor (Adreno `V@N`, Mali `rNpN`, Vulkan's packed version): later, only if needed.
  - Device (`deviceModel`: "samsung SGH-M919"): regex for brand and model.
  - OS (`operatingSystem`: "Android OS 10 / API-29 …"): Android API level with a comparator.
  - Shader level (`graphicsShaderLevel` 35/45/50), graphics and system memory (MB): comparators. Mainly for tiering
    low-end devices.
  - All set fields of a rule must match (AND); rules are ordered; the first match wins. No match: the platform rule.
- **Shape:**
  - A generic runtime core: device description (captured from `SystemInfo`, or built in tests), filter, matching, an
    ordered `DeviceFilterList<TValue>` base, and an inspector showing which rule the Editor's own GPU matches.
  - Fuluma's concrete list: `GpuBufferType` per rule. Later maybe a window size cap (a device with a buggy 64 KB path)
    or other settings.
  - Stripping, per compiler platform: a rule whose API mask excludes that platform's API can't apply there; a rule
    without an API mask applies everywhere. Variants of values no rule can reach on a platform are stripped.
- **Referenced per feature (user, 2026-11-27):** a field on `FulumaRenderFeature`, next to `gpuBufferType`. It ships
  with the renderer asset, and Automatic stripping already visits every feature. Null means URP's platform rule.
- **Easing per-renderer assignment** (the cost of the per-feature choice: a project with several renderers or quality
  levels assigns it several times):
  1. **An overview in Project Settings > Fuluma:** a table of every `FulumaRenderFeature` on every renderer of every
     quality level's pipeline (and the default one), with its list field editable in place, plus "Assign to all". The
     data stays per feature (it ships); only the editing is central. Built on `StoreFeatureLookup`'s scan. Stripping
     moves to a sub-page beside it.
  2. **A consistency hint in the feature inspector:** "2 of 3 Fuluma features in this project use another device filter
     list", with buttons "Use this list on all" and "Show all" (opens 1).
  3. **Offer on assignment:** setting the field when other features have a different value (or none) asks once whether
     to apply it to all of them.
  4. **A build check:** a preprocess-build warning when the features of the pipelines in the build disagree. Not an
     error: different lists per renderer may be intended.
  5. Not relied on: Unity's Preset Manager default presets and script default references. They may not apply to
     features URP creates with `ScriptableObject.CreateInstance` (unverified).
  - Decided (user, 2026-11-27): 1 and 2, **low priority**, built only after the device filtering itself is done (the
    overview also fits the light store and other per-feature settings later). 3 and 4 only if needed.
- **Open:**
  - Where the generic core lives: a runtime assembly in ShaderWorks (it has Editor assemblies only), or its own
    package.
  - Whether a rule can also deny a device (the feature then disables itself).

### OpenGL ES 3.x: light data through constant buffers (after 0.1.0)

- **Found:** 2026-11-23, on both Mali phones (G52, G77; OpenGL ES 3.2): the drivers report no structured buffers for
  vertex shaders (`SystemInfo.maxComputeBufferInputsVertex` 0), so the pass logs "could not be initialized" and draws
  nothing. README Platform Support says Not supported (planned). The user's decision: constant buffers, after 0.1.0.
- **Confirmed at the driver (2026-11-23, 15C, OpenGL ES 3.2 r49p1):** with the check removed, every spot light variant
  fails to link: "GLSL link error: The number of vertex shader storage blocks (5) is greater than the maximum number
  allowed (0)" (3 for variants without clip boxes), 71 failures in a run; the player stalled (2 frames in 12 s) and
  showed a blank screen. Unity reported `supportsComputeShaders` true, `maxComputeBufferInputsVertex` 0 (compute 24),
  shader level 50: the values are the driver's, so the check is right.
- **Today:** only the vertex stage reads buffers. Per instance: `_FulumaVisibleSpotLights` → light index →
  `_FulumaSpotTransforms`, `_FulumaSpotLights` (16 B each), `_FulumaSpotClipBoxReferences` (8 B); clip box variants
  read up to 4 `_FulumaClipBoxes` (48 B each). The fragment stage reads varyings only.
- **Design sketch:** after culling, a Burst job gathers each visible light into a 48 B record (three `uint4`: transform,
  data, box references) in draw order, into a frame ring of constant buffers. Each draw binds a 16 KB window (GLES
  3.0's guaranteed block size: 341 records) with `SetConstantBuffer(…, offset, size)`; regions split into chunks of
  341; window starts aligned to `SystemInfo.constantBufferOffsetAlignment`, the buffer padded so every window is fully
  backed. Clip boxes in a store-wide constant buffer (341 boxes per store on this path; or boxes copied per record:
  240 B, 68 lights per draw).
- **Work:** gather job + chunked draw loop (pass, culler regions, clip-class counts); shader declarations under a
  local keyword (e.g. `_FULUMA_CONSTANT_BUFFERS`) in `FulumaSpotLightInput.hlsl`, `FulumaSpotLightVertex`,
  `FulumaClipBoxVaryings` (`#pragma target 4.5` only exists for structured buffers); mirror without structured
  buffers and dynamic ring on this path (box constant buffer only); path choice instead of the hard error; keyword in
  `FulumaShaderKeywords`; stripping per graphics API (the framework can't decide per API yet); light buffer depth
  downsample uses `GATHER_RED` (GLES 3.1; GLES 3.0 / WebGL 2 need the per-texel fallback); tests: force the path on
  D3D12 and run the render suite + brute-force comparisons on both paths, plus chunking past 341, alignment, box
  limit; phones: render + feature matrix on GLES; docs (Platform Support, box limit, CHANGELOG).
- **Alternative or addition (2026-11-24): data textures.** The mirror's structured buffers become RGBA32UI textures
  (rows of up to 4096 texels; transforms, light data, box references, boxes) read with `texelFetch` in the vertex
  stage (guaranteed in GLES 3.0: 16 vertex texture units); the per-camera visible-light index list becomes a small
  R32UI texture. Keeps today's structure: global mirror, index indirection, the same draws and draw loop, no
  341-record chunks or box limit. Changes: mirror uploads (Unity has no partial `Texture2D` upload: dirty rows through
  a small staging texture and `CopyTexture`, or whole-texture `SetPixelData` + `Apply` for small stores), a texture
  ring for dynamic lights and boxes, fetch functions behind the same keyword. Risk to measure first: upload cost per
  frame (index texture per camera, dynamic rings). Could also be the only non-SSBO path, or sit next to the constant
  buffers. Leaning: less restructuring than the gather + chunked draws.
- **OpenGL ES 3.0 devices (2026-11-24, Galaxy S4 SGH-M919, Adreno 320, Android 10, ARMv7, serial `RV1DB5DTJ8V`):** no
  storage buffers in any stage, no `textureGather` (light buffer depth downsample and depth-aware composite need the
  per-texel fallback), 32-bit only (the profiling build needs ARMv7 next to ARM64). It has `GL_EXT_color_buffer_float`
  and `_half_float`, so the light buffer's B10G11R11 / RGBA16F / R32F targets render; no depth framebuffer fetch (scene
  depth through URP's depth texture copy). Targeting GLES 3.0 also covers WebGL 2. Expect it to be slow (2013 GPU,
  1080p): useful as the GLES 3.0 floor device.
- **To decide with the user:** keyword (testable on desktop) vs `SHADER_API_GLES3` (no variants, phone-only tests);
  GLES 3.1 minimum vs 3.0 / WebGL 2; constant buffers vs data textures (or both); store-wide box buffer vs per-record
  boxes. Size: like the clip-class work.

### Reflection probe bakes ignore the probe's Culling Mask

- **Reported:** 2026-11-23, by the user.
- **Symptom:** baking a Reflection Probe captures the fake lights whatever the probe's **Cubemap Capture Settings >
  Culling Mask** is set to. `FulumaRenderFeature` does not respect the mask.
- **Likely cause (from the code, not verified):** the camera filter (`FulumaRenderFeature.cs`, the
  `camera.cullingMask & cameraLayers` test) only skips a camera whose mask shares no layer with **Camera Layers**. With
  Camera Layers on Everything (the default), any probe mask with at least one layer passes, so the lights are baked.
  Fake lights live on no layer of their own, so there is nothing for the probe's mask to exclude.
- **To decide with the user:** how a probe's mask should select fake lights (per feature through Camera Layers, per
  light or store layer, or a separate setting for reflection cameras), and whether baked and realtime probes behave
  the same.
