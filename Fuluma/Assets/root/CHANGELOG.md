# Changelog

All notable changes to this project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [0.4.3] - 2026-12-10

### Fixed

- Metal (iOS, macOS): clipped lights in the general clip class (three clip boxes, or four) could make the GPU fault
  ("GPU Address Fault", `kIOGPUCommandBufferCallbackErrorPageFault`) or the frame be rejected, depending on what the app
  had allocated before. The shader compiler loaded the box of the light's unused reference slot without the check that
  skipped it, and that slot pointed far past the clip box buffer. Direct3D reads zeros there, so it never showed on
  Windows. Unused slots now point at an empty box every store keeps at index 0 (and the constant-buffer box table in
  its first entry), so every read stays inside the buffer. Clip variants' vertex programs are a few instructions
  shorter; nothing else changes in cost.

### Changed

- With constant buffers (OpenGL ES 3, WebGL, or GPU Buffer Type Constant), the lights a camera sees can use 340
  distinct clip boxes (1,364 with 64 KB constant buffers), one fewer than before: the table's first entry is the empty
  box.

## [0.4.2] - 2026-12-08

### Changed

- Requires `com.saesentsessis.unity-collections-specialized` **0.4.0** (was 0.3.1), which renamed its namespace and
  assembly from `Unity.Collections.Specialized` to `Saesentsessis.Collections`. Nothing changes in Fuluma's own API;
  projects that use that package directly follow its migration note.

### Fixed

- Lights could stop drawing after the lookup table changed a second time while the game runs (Lookup Table Rows or
  its other table settings): point lights, and spot lights with a light profile, stayed dark until some other change
  rebaked the table. The passes kept the previous table's texture bound when the new table happened to be at the
  version number the previous one was bound at.
- Every point light stopped drawing in the Editor after an asset was imported while the game ran (seen on Unity
  6000.3, for example a screenshot tool saving its image into `Assets`), until the render feature's passes were
  rebuilt. The import reset the light model and the two-color profile textures on the point lights' materials, which
  their shader didn't declare as properties. Editor only: players import no assets.

## [0.4.1] - 2026-12-05

### Added

- `FulumaRenderFeature.ReleaseUnusedProxyLods()`: frees every cached spot light proxy LOD no render pass draws with
  (the LODs of descriptors or LOD sets no longer assigned).

### Changed

- Inspector edits of the render feature rebuild its passes only for settings that shape them (see below), as the
  property setters do. Every other setting is applied to the existing passes: dragging such a field no longer
  rebuilds the passes every frame. Buffer sizes and the dynamic buffer count apply when the store's GPU copy is next
  created, as before.
- Light Buffer Lights, Light Buffer Upsample, Large Light Screen Size, Scene Depth, Spot Light LODs, Point Light LODs
  and the shaders (spot, point, light buffer, lookup table bakes) no longer rebuild the passes, from the Inspector or
  from their setters: they apply to the existing passes from the next frame (a shader swaps into the existing
  materials; the proxy meshes always hold every LOD, and the LOD flags pick all of them or LOD0). Only the store, the
  proxy descriptors, GPU Buffer Type and a light buffer scale moving to or from full resolution still rebuild them (and
  a shader assigned to a pass that had none).
- A pass rebuild reuses the replaced passes' proxy meshes when they come from the same source (the built-in LODs, or
  the same unchanged descriptor asset, at the same LOD count), skipping the spot proxy fit: most of a rebuild's time.
- Spot light proxy LODs are cached by their band resolutions: a LOD built once (built-in or from any descriptor) is
  copied instead of generated and fitted again (the built-in set: 0.3 ms to 8 µs).

## [0.4.0] - 2026-12-04

### Added

- **Spot light quality per proxy LOD** (`LightQuality`: Accurate, Fast; `SpotLightProxyDescriptor.Quality`). Fast
  shades a light with one sample per view ray (per clip box piece) and a closed-form average of the angular falloff, at
  about half the pixel cost of Accurate. It supports everything Accurate does: clip boxes, every light model, Wide Cone
  Precision, the near-plane fade, every depth source and GPU buffer type. Typical use: Fast on the coarse LODs, so far
  lights get cheaper while close ones keep the accurate path; Fast on LOD 0 makes every light Fast. Lights the camera
  is inside or near always use LOD 0's quality. The built-in LODs and new descriptor assets stay Accurate.
- Shader keyword `_FULUMA_ONE_SAMPLE` (the Fast variants). Automatic stripping keeps them only for features whose
  descriptor has a Fast LOD among the LODs it draws; Project Settings > Fuluma lists them as "Spot Light Quality".
- **Fake point lights**: glowing spheres drawn next to spot lights by the same render feature, with every spot light
  feature except cone-specific ones (wide cone precision). What they have:
  - Component `FakePointLight` (GameObject > Light > Volumetric > Fake Point Light): color, intensity and range around
    its Transform's position, static or following the Transform (Sync Transform), clip box slots like Fake Spot Light.
    Its Scene view gizmo is three circles at the range, in the light's color, with six handles on the axes to drag
    the range.
  - `LinkedFakeLight` follows Unity point Lights too (color with color temperature, intensity times the multiplier,
    range); changing the Light's type between Spot and Point replaces the fake light. New menu item GameObject > Light >
    Volumetric > Fake Point Light (Linked) (a point `Light` with `LinkedFakeLight`).
  - `FakeLightType.Point` and `PointLightData` (color, intensity, range). `LightStore`: `AddPointLight` (a position, or a
    `Transform` to follow), `SetPointLight`, `SetPointLightPosition`, batched `SetPointLightPositions`,
    `ClearPointLights`, `PointLightCount` / `StaticPointLightCount` / `DynamicPointLightCount`; `Contains`, `Remove`,
    `SetClipBoxes`, `TryGetClipBoxes` and `Clear` accept point light handles.
  - `UnionLightData`: the data of a light of any type in one struct as large as the largest (`Spot`, `Point` at the
    same offset; no type tag, the caller knows the type). `LinkedFakeLight` keeps the values it pushed in one.
  - `PointLightProxyArrayDescriptor` (Create > Saesentsessis > Fuluma > Point Light Proxy Array Descriptor): up to 8
    LODs, each a sphere mesh (`PointLightProxyMesh`: Octahedron with a resolution and mapping, or Banded with ring
    resolutions), with a screen size and a `LightQuality` (read only by the closed form, below: its Henyey-Greenstein
    samples). Defaults: octahedron resolutions 3, 2, 1 and 0; without an
    asset a built-in set of three. Each LOD's mesh is scaled exactly as far as its flat faces need to enclose the
    light's sphere. The Inspector has the spot descriptor's LOD bar and shows only the chosen mesh's fields. Documented
    on its own page (`PointLightProxyArrayDescriptor.md`).
  - Renderer feature settings under **Point Lights**: **Point Light Descriptor** (proxy LODs, built-in set when
    empty), **Max Point Lights** (per camera, default 65536, extra lights skipped with a warning), **Point Light Buffer
    Size** (initial GPU capacity, with its memory readout) and the point light shader (filled in by the Editor). Fidelity
    flag **Point Light LODs** (`FidelityFeatures.PointLightLods`; off draws every point light with LOD0): on for new
    render features, while features saved before this release keep their fidelity flags as they were, so tick Point
    Light LODs on existing features.
  - A render pass for point lights next to the spot light one: both draw at the feature's event, share the store's GPU
    copy, the Scattering settings, Light Intensity, Scene Depth and the near-plane fade, and draw into the same
    downsampled light buffer (All or Large Only, either Light Buffer Timing).
  - CPU culling of point lights (frustum, LOD by screen size, inside/outside pass, the light buffer's large-light split):
    about 0.06-0.08 ms for 65536 lights with worker threads on a desktop CPU, 10-25% below spot lights.
  - Shader `Hidden/Fuluma/Analytical/PointLight`: point lights draw through the point light lookup table (next
    section), whatever their phase or profile, or, without a profile and with the fidelity feature Point Light Lookup
    Table off, in closed form. Shares the feature's Scattering settings, depth sources and near-plane fade
    with spot lights, and their clip boxes: each clipped piece of a view ray is read from the table, with the spot
    lights' six clip classes (no boxes, one box, keep minus subtract, two keeps, two subtracts, general) and piece limit.
  - OpenGL ES 3 (and every device where Fuluma uses constant buffers): point lights draw through constant buffers like
    spot lights, two 16 B rows per visible light, clip boxes through the camera's box table.
  - Automatic shader stripping covers the point light shader (Project Settings > Fuluma: "Point Light Shader").
- Profiler markers `Fuluma.PointLights.CullingJob`, `CullingSchedule`, `MaterialBinding`, `CullingWait` and
  `CullingUpload`; samplers "Fuluma Draw PointLightPass (Instanced)" and its Low Resolution twin
  (`FulumaProfiling.PointDrawName`, `PointDrawLowResolutionName`); last-camera statistics `LastVisiblePointLights`,
  `LastPointLightTriangles`, `LastPointLightsPerLod`.
- Scripting define `ENABLE_FULUMA_ROTATION_NORMALIZATION` (on by default; the first load in a project adds it to the
  active build target's defines, Tools > Saesentsessis > Fuluma > Normalize Rotations toggles it): the store normalizes
  every `Placement` rotation. Projects built or tested in batch mode declare it in their Player settings.
- **Point light lookup table**: point lights draw through a pre-integrated chord table, two texture fetches per
  light and ray, whatever the phase, the falloff's window or the light's profile. It holds the phase and the window, so
  its accuracy doesn't depend on the anisotropy: within 1% of a brute-force integral where few phase samples are 20% or
  more off (g 0.8 and above). The table path has no phase, quality, falloff or lamp keyword (the light's scale and
  the ray's padding are material values).
  - The table has two 16-bit channels (RG16F), accumulated from either end of the view ray's angle; the shader
    subtracts in the one with the smaller values, so dim rays keep their precision (a camera inside a
    forward-scattering light, looking away from the lamp).
  - Renderer feature settings under **Lookup Table**, for every table the feature asks for: Rows, Baking, Accuracy,
    Release Delay, Strategy and the bake shaders (below).
  - **Lookup Table Rows** (`LookupTableRows`, 8 to 512, default 128): the table is always twice as wide, 8 bytes per row squared
    and slice (128 KB at 128 rows).
  - **Lookup Table Baking** (`LookupTableBaking`): PreferGpuCompute (default), GpuRaster (a full-screen triangle)
    or CPU (Burst jobs); a type the device can't do falls back to the next one (OpenGL ES and WebGL have no compute
    bake). Bakes are deferred to the first camera that draws and redo only the slices that changed; a GPU table that
    loses its content is rebaked. The CPU bake keeps no CPU copy of the table where the device copies textures on the
    GPU.
  - **Lookup Table Accuracy** (`LookupTableAccuracy`, enum `PointLightLookupAccuracy`): every row of the table spans
    its own chord through the light, so a camera inside a light looking away from the lamp, or a surface inside a
    light, shows no rings. **Sqrt Chord Columns** (default: uniform in `sqrt(|u| / u_edge)`, `u = s / H`; the
    cheapest, 0.5% off there) or **Accurate Chord Columns** (uniform in `asinh(4u)`, keyword
    `_FULUMA_ACCURATE_CHORD_COLUMNS`, stripping group Point Light Lookup Accuracy: denser at the ray's closest point,
    so rays passing very close to a Point lamp glare are 0.1% of the brightest ray off instead of 0.7%, for about a
    fifth more point light shading). Raw tables must be authored for the feature's layout (Light Profile manual page).
  - The bake shaders (`FulumaPointChordTableBake` compute shader, `Hidden/Fuluma/PointChordTableBake`) are filled in
    by the Editor, like the light shaders.
  - Verified on D3D12, Vulkan and OpenGL ES 3.2 (Mali-G77, Mali-G52) and WebGL 2 (Chromium). Henyey-Greenstein g 0.8,
    1024 point lights over 300 occluders at full resolution, Vulkan, Mali GPU cycles per frame: 16.4 M on a Mali-G77,
    51.7 M on a Mali-G52.
- **Light profiles** (`LightProfile`, Create > Saesentsessis > Fuluma > Light Profile): how a light's haze scatters
  and fades, shared by every light type (point and spot lights use them through the lookup table). Sources: Model (an
  anisotropy), Curve (an anisotropy and a radial profile that replaces the falloff's window) and Raw Table (a texture
  holding the table itself; format in the manual's Light Profile page). Editing a profile rebakes only what the edit
  changed: its slice for the source, anisotropy, radial profile or raw table; its colored slice for the Blend curve or
  raw gradient table; nothing for its colors or color mode.
- **Profiles are set on lights and kept by their store**, so a light looks the same whichever render feature draws
  it: `LightStore.SetProfile(light, profile)` (any light type; null: the feature's Scattering settings; false for a
  dead handle or a full table, warned once per store), `SetProfile(lights, profile)` for a `NativeArray<LightHandle>`
  (returns how many were set), `ReplaceProfile(from, to)` (restyles every light of a profile; cheap when `to` isn't
  in the store yet), `TryGetProfile(light, out profile)` and `ProfileCount`; `FakeLightComponent.Profile` on every
  component (a serialized `LightProfile`; setting it pushes only the profile, applied whenever the light registers;
  the linked light keeps it when the Light's type changes). The store gives each profile its lights use a 16-bit slot
  (up to `LightStore.MaxProfiles`, 65535, at once, every one addressable on every graphics API) in the light's GPU
  data, counts its users per light type, and frees it at the upload after its last light is removed or cleared (or at
  once, before the frame's upload, when the table is full); a destroyed profile reads as none. A profile change made
  after the frame's lights were sent to the GPU applies from the next frame, like a removal. `SetSpotLight` /
  `SetPointLight` keep the light's profile. Adding a light takes no profile: set it after adding.
- Fake Point Light, Fake Spot Light and Fake Light (Linked) Inspectors: a **Profile** object field with a **…** button
  listing the project's profile assets (Spot Light Profiles for spot lights only), each with a preview of its table,
  the chosen one's preview next to the field and a line saying what the light draws with. An **E** button opens the
  chosen profile (or, without one, the render feature drawing the store) in a Properties window. The registration
  status box warns when a render feature drawing the store has the light type's Profiles (or, for a two-color profile,
  Profile Colors) fidelity feature off.
- **Fidelity features for the lookup tables and light profiles**, all on for new render features and applied from
  the next frame without rebuilding the passes: **Spot Light Lookup Table**, **Point Light Lookup Table** (below),
  **Spot Light Profiles**, **Spot Light Profile Colors**, **Point Light Profiles**, **Point Light Profile Colors**
  (`FidelityFeatures.SpotLightLookupTable` ... `PointLightProfileColors`; properties `UseSpotLightLookupTable`,
  `UsePointLightLookupTable`, `UseSpotLightProfiles`, `UseSpotLightProfileColors`, `UsePointLightProfiles`,
  `UsePointLightProfileColors`). A feature off degrades and never draws with a variant it lets builds strip: Profiles
  off, a type's profiled lights draw like unprofiled ones; Profile Colors off, two-color profiles draw monochrome (the
  profile's own integral, in the light's color). Toggled at runtime, lights keep drawing as they did until the slice
  they now need exists (no blink). Automatic stripping keeps a light type's profiled and two-color variants only with
  its features on, whatever profiles the lights use: untick the features a project doesn't use (each keeps up to three
  times the spot light variants and twice the point light variants); a build with Automatic stripping notes a feature
  with them on when the project has no Light Profile asset. Features saved before this release keep their
  saved flags, so these are off on them: tick them.
- **Point light closed form** (fidelity feature **Point Light Lookup Table** off): point lights without a profile draw
  in closed form instead of through the table, and take no slice. Exact with isotropic scattering, at about the table's
  cost; Henyey-Greenstein adds three samples of the phase per ray (`PointLightProxyDescriptor.Quality`): on Accurate
  LODs in a variable that flattens the phase's forward peak (within about 1% on average at any anisotropy, about 2.2
  times the table's GPU time on Mali phones), on Fast LODs Gauss-Legendre in the airlight angle (about 10% off on
  average from an anisotropy of 0.8, 1.75-1.85 times the table). Profiled point lights always draw through the table.
  Shader keywords `_FULUMA_POINT_CLOSED_FORM`, `_FULUMA_PHASE_HG` and `_FULUMA_ONE_SAMPLE` on the point shader
  (stripping groups Point Light Lookup Table, Scattering Phase, Point Light Quality: kept only for features with the
  table off, with their phase and the qualities their point LODs use).
- Light Profile's Inspector previews the profile's table slice (Model and Curve sources: a 96-row CPU bake, cached
  until the profile changes, tinted by a two-color gradient's colors).
- Light Profile's Inspector shows only the chosen source's fields, and warns about raw tables that draw wrong: smaller
  than 8 x 16 texels, 8 bits per channel or block-compressed, normalized (0 to 1 only) or sRGB.
- **Lazy profile slices:** the table holds one slice per profile some light of the store uses (the Scattering settings
  count as one while unprofiled lights read the table; no lights reading it, no table), keyed by the profile itself; a
  light's profile slot reaches its slice through a remap texture (R16_SFloat, one texel per profile slot of the store,
  read once per vertex). A slice no light uses stays for **Lookup Table Release Delay** (`LookupTableReleaseDelay`,
  15 s) and is then freed; `ReleaseUnusedLookupSlices()` frees them at once. **Lookup Table Strategy** (`LookupTableStrategy`):
  FewerRebuilds (default: doubles when full, reuses freed slices, shrinks at a quarter use) or LeastMemory (exactly the
  slices in use). When the slice count changes, kept slices are copied on the GPU instead of rebaked. Measured on a
  Mali-G52 and G77: the remap costs nothing measurable (a material-array remap measured the same and is archived).
- **Colored light profiles:** a profile's **Color Mode** Two-Color Gradient mixes a **Core Color** into an **Edge
  Color** by a **Blend** curve over the distance from the lamp (`LightProfileColorMode`, `LightProfile.CoreColor`,
  `EdgeColor`, `ColorBlend`, `RawGradientTable`). Exact along every ray: an RGBA16F lookup table array holds the chord
  integral and its Blend-weighted part together (one slice per colored profile in use, instead of a chord slice;
  baked by every baking type; Raw Table profiles provide the Blend-weighted part as a second texture), so a colored
  light reads both in one fetch. Culling orders each region monochrome before colored, so colored lights draw with their own variant (`_FULUMA_2COLOR_GRADIENT_PROFILE`,
  stripping group Point Light Profile Color: kept only with the feature's Point Light Profiles and Point Light Profile
  Colors on) and every other light draws as before. Within 0.31% of a per-channel brute force on every baking type.
- **Spot light profiles:** spot lights take light profiles too (`LightStore.SetProfile`, `FakeSpotLight.Profile`;
  without one, the Scattering settings as before). A profiled spot light draws through the lookup table with its
  profile's scattering and falloff (any source: Model, Curve, Raw Table), whatever Spot Light Lookup Table says: the
  inner cone exactly, the
  penumbra from table differences times Simpson's mean of the angular profile. New asset **Spot Light Profile** (Create > Saesentsessis >
  Fuluma > Spot Light Profile, `SpotLightProfile`): a light profile plus an **Angular Profile** curve, the penumbra's
  brightness from the inner cone (0) to the outer cone (1), default `(1 - x)^2` (the penumbra of spot lights without a
  profile); a plain Light Profile on a spot light draws with that default. Fast LODs of profiled lights take one table
  difference times a weighted mean of the angular profile. A profile's two-color gradient colors spot lights as it does
  point lights (the colored table's two integrals at every read, same estimate per channel). Editing the angular
  curve rebakes nothing (it only refits the profile's rows).
  Culling orders each region unprofiled, profiled, then profiled two-color, so unprofiled lights draw as before; shader
  keywords `_FULUMA_SPOT_PROFILE`, `_FULUMA_SPOT_PROFILE_2COLOR` (stripping group Spot Light Profile: profiled kept only
  with the feature's Spot Light Profiles on, two-color only with Spot Light Profile Colors too).
- `PackedSpotLightData` stores `1 - cos(outer half-angle)` as a half (rounded toward zero, within 0.016 degrees), which
  frees the 16 bits the light's profile slot uses.
- **One lookup table registry for every feature** (`LookupTableRegistry`, internal): tables are shared by kind, rows and
  column layout, across passes and render features (like the light stores), with one slice per scattering model or
  light profile some consumer asks for, counted per request: two features with the same Scattering settings bake one
  slice. Lazy: no texture until a slice is asked for. Layouts change only once per frame, before any camera (after
  the store-change callbacks and the stores' uploads), so every pass of a frame sees the same slices; a camera only uploads finished CPU
  bakes and records pending GPU bakes, once per camera whatever the number of passes. A slice whose askers all change
  to one new key (an anisotropy being dragged, by one feature or several sharing it) is rebaked in place instead of
  taking a new slice. Tables live across play mode
  switches and go on code reload. Features sharing a table: the best baking type and Fewer Rebuilds win. A deactivated
  feature asks for no slices (they go after the release delay and come back when it is active again). A table's texture
  is created, and its bakes started, by the first camera that reads it (a feature no camera draws never gets one), and
  goes when no camera read it for its slices' release delay (the slices stay and rebake on the next read). Changing the
  table's rows or columns, the Scattering settings or a profile keeps the lights drawing what they drew until the next
  frame has the new slices; a light whose profile has no slice at all yet (a setting changed between cameras) is skipped
  for that frame. With the spot table on, spot lights draw only through it (no quadrature fallback, which players
  don't keep), and they always use sqrt columns (their shader reads no other layout).
- **Spot lights' inner cone from the lookup table** (fidelity feature **Spot Light Lookup Table**,
  `UseSpotLightLookupTable`, **on by default**): Accurate spot lights integrate the part of each ray inside the inner cone
  from the shared table's Scattering slice (two fetches, shader keyword `_FULUMA_SPOT_INNER_TABLE`, fragment only,
  stripping group Spot Light Lookup Table) instead of their quadrature; the penumbra keeps its quadrature and Fast its
  one sample. Cheaper (Mali-G52 -4.3% isotropic, -7.9% at g 0.8; Mali-G77 -2.6% / -5.8%) and more accurate facing the
  lamp at high anisotropy (g 0.9: 3.9% -> 0.2% worst pixel).
- Profiler marker `Fuluma.PointLights.LookupBake`; samplers "Fuluma Bake PointLight Chord Table" and "Fuluma Bake
  PointLight Chord Segments" (`FulumaProfiling.PointLookupTableName`, `PointLookupSegmentsName`).

### Changed

- **The render feature's Inspector folds:** each settings group (Lights, Scattering, Fidelity, Memory, Spot Lights, Point
  Lights, Lookup Table, Clip Boxes, Light Buffer) is a foldable header. Lights starts open and the others folded; each
  header remembers its state per user, across features and projects.
- **Culling is reused while nothing it reads changed:** a light pass skips its culling job and visible-light upload
  for a camera whose position, rotation and projection are exactly those of the last camera it culled, while no light
  or clip box changed (every store call counts, and stores with dynamic lights or boxes sync every frame) and its
  culling settings are the same. A still camera over static lights costs almost no culling time.
- **Near Plane Fade and Lamp Glare are material values, no longer shader keywords:** the spot shader's
  `_FULUMA_NEAR_FADE` and `_FULUMA_POINT_LAMP` are gone (the point shader never had them). Off, the inside pass's fade
  scale is huge, so the glow stays whole; the lamp's padding is a constant on the materials. The stripping group Lamp
  Glare is gone.
- **The build's stripping check covers every keyword group:** before a player build, a Custom selection that strips any
  value a render feature draws with (a lookup table switch, a profile kind, a quality, the phase, a depth source...)
  logs a warning naming the value, the group, the shader and the feature, as GPU buffer types already did; a selection
  that strips a whole shader warns once. Excluded combinations that cover a feature's variants warn too, in both modes.
- `LightStore.SetClipBoxes(light, boxes)` returns false, and changes nothing, for a list that names the same box twice
  (with either role). A component's clip box slots still count a repeated box once (the first slot's role).
- Shader keywords `_DEPTH_AS_INPUT_ATTACHMENT` and `_DEPTH_AS_INPUT_ATTACHMENT_MSAA` are renamed
  `_FULUMA_DEPTH_INPUT_ATTACHMENT` and `_FULUMA_DEPTH_INPUT_ATTACHMENT_MSAA`; the shader declares the depth input
  attachment itself. Stripping settings saved with the old names still apply. Shader variant collections that list the
  old names need updating.
- The menu item GameObject > Light > Volumetric > Fake Light (Linked) is now **Fake Spot Light (Linked)** (next to
  Fake Point Light (Linked)); the component's Add Component name stays Fake Light (Linked).
- The fidelity flag `SpotLightLods` shows as **Spot Light LODs** in the Inspector (was "Spot Light Lods"), next to
  **Point Light LODs**.
- Spot light pixels without any glow (the ray misses the light's volume, or the scene hides it) are discarded
  instead of blending zero. No visual change; GPU cost unchanged within measurement noise on desktop and Mali.
- Requires `com.saesentsessis.unity-meshgen` 0.3.0 (was 0.2.0): its sphere meshes build the point light proxies.
- The store's GPU copy holds every light type (spot lights, point lights, clip boxes). Spot lights draw, upload and
  cost the same as before.
- Spot lights with clip boxes compute the view ray's length once per pixel instead of twice (one `rsqrt` less on
  perspective cameras); unclipped spot lights compile to the same code as before.
- Renderer feature setters that recreate the passes (descriptors, shaders, buffer sizes, Scene Depth, the LOD flags,
  the light buffer's settings, the store, the GPU buffer type) no longer rebuild them on the spot: the rebuild runs once
  at the start of the next frame's rendering, so a script changing several such settings in a row pays for one
  rebuild. Values are corrected at once, and reading state that depends on the passes (`ActiveGpuBufferType`) rebuilds
  them first.
- Shader keywords only one stage reads are declared for that stage (`multi_compile_local_fragment`): depth sources,
  the spot light model, wide cones, the spot inner table, the point lights' chord columns, the light buffer's
  checkerboard and depth texture. On Direct3D and Metal the vertex stage then compiles once for all of their values;
  Vulkan and OpenGL ES 3 declare fragment-only keywords for the vertex stage too (Unity 2022.3 and 6000.7), so nothing
  drops there. The GPU buffer type keeps both stages (it selects the shader target). Requires
  `com.saesentsessis.unity-shaderworks` **0.2.1**, whose stripping preview (Project Settings > Fuluma) counts each
  shader stage on its own.
- The CPU bake reads a raw table straight from its pixel data in a Burst job: one, two or four channels in 32 or 16-bit
  float or 8 or 16-bit normalized formats; other formats (or an unreadable texture) bake the profile's model, with one
  warning.
- Proxy meshes (spot and point LODs) are generated straight into the mesh's own buffers (16-bit indices) and finished
  by Burst jobs, with no managed vertex or index arrays.
- Fake light components follow their clip boxes through per-box user lists (no events): each box rents a segment of
  one shared native `UnsafeSegmentAllocator<int>` (Collections.Specialized 0.3.1, now the minimum) holding its users' IDs,
  4 B per user and no allocation per box. The lifecycle and linked light registries add and remove in constant time.
- Enabling a fake light is ~35% cheaper (4000 lights in the Editor: 1.36 → 0.87 µs each without boxes, 1.76 → 1.09 µs
  with one): its clip box slots are checked once (they were read three times, through Unity's null check), a new light
  without boxes skips setting its (already empty) references, and the pools' add and remove run as Burst direct calls
  (`PoolKernels`).
- The spot proxy cap fit maps each band once per probed angle and ranks faces without square roots or arctangents:
  built-in LODs build in 0.34 ms instead of 3.0 ms, with identical shapes.
- **Spot light profile fits in Burst:** a spot light profile's angular mean (256 x 256 interpolations, refitted at every
  Angular Profile edit and, for every spot light profile in use, when the passes are rebuilt) ran as plain C# on the
  main thread, 4.8 ms per profile; now 0.046 ms (a Burst kernel, eight points at a time), with the same values.
  `UsePointLightLods` and `PointLightDescriptor` changes cost 4.3 ms on the next frame instead of 8.7 and 3.8 ms plus
  4.8 ms per spot light profile.
- The class partition after culling (lights ordered by clip class and profile flag, so each class draws with its own
  variant) computes each light's class once and copies the indices in order: 65536 point lights, a third profiled,
  culling plus partition 0.32 ms instead of 0.81 ms with all lights in front (11 workers on a desktop CPU), 0.15 instead
  of 0.32 ms with them all around.
- Spot and point light culling read each LOD's proxy values with one load (they went through the stack on x64): spot
  light culling with LODs about 4% faster on x64.
- The Claude Code skill (`plugins/fuluma`, `fuluma-render-debug`) covers 0.4.0: point lights, light profiles (the
  fidelity flags a feature saved before 0.4.0 keeps off), the lookup table, LOD quality, the new messages and stripping
  groups, and what changing settings costs; it reads the package version first and keeps the notes for older versions.
  Its YAML reference lists the clip box slots as they are saved (`box0`-`box3`, `role0`-`role3`).

### Fixed

- **Players on Unity 6.6 and newer ignored scene depth** wherever the depth input attachment is used (full-resolution
  drawing, Forward and Deferred, with or without MSAA; seen on Vulkan and D3D12): glow showed through walls and floors,
  and hard seams appeared where light volumes met geometry. URP's build stripper removed the depth input attachment
  shader variants, because Fuluma used URP's own keyword names, and players fell back to a variant without scene depth.
  The Editor was not affected.
- Players for OpenGL Core (Linux) didn't build on Unity 6.6 and newer: the depth input attachment variants, Fuluma's own
  since the fix above, used an unsized multisampled texture there. OpenGL Core compiles them as the depth texture path
  (no device there reads depth as an input attachment).
- Batch-mode and CI builds of a renderer saved by an older version shipped without the shaders its feature had no
  field for (point lights missing, lookup tables baked on the CPU): the feature fills empty shader fields only when
  its renderer is created in the Editor. A pre-build step now fills them for every Fuluma feature the build carries
  (only empty fields; an assigned shader is never replaced) and logs which features it filled.
- Light removal (`Remove`, `ClearSpotLights`, `Clear`) while a frame is being drawn: the light was
  removed from the store at once, so the frame's culling results (light indices) and GPU copy pointed past the end or at
  other lights: on OpenGL ES 3 (constant buffers) the record upload read past the light list, elsewhere later cameras
  of that frame drew some lights with another's data or a dynamic light at another's position. Once the frame's upload
  has read the store, a removal now waits for the next frame's upload (the handle is dead and the counts drop at once;
  the light stays drawn until then, as a dynamic light added mid-frame appears from the next frame at the latest).
- `Placement` rotations that aren't unit length (built by hand, interpolated without normalizing, read from saved data)
  turned the light's axis and culling sphere (and a clip box placed with one) the wrong way; they are normalized when
  written to the store (see the define above).
- Culling with off-centre projections (a VR eye, lens shift): the near-plane padding assumed a centred frustum, so a
  light near the camera could stay in the outside pass while the near plane cut its proxy.
- Static fake lights and clip boxes created from GameObject > Light > Volumetric stayed at the world origin until
  re-registered; static ones now also follow Scene view, Inspector and undo moves in the Editor outside play mode.
- Intensities above 65504 packed to an infinite half and made NaN pixels; they are clamped (NaN packs as dark).
- Zero-range (or NaN-range) lights counted as visible: they cost an instance and drew nothing. Culling now skips them.
- A spot light proxy descriptor with an empty LOD entry threw from the render pass instead of falling back to the
  built-in LODs.
- Values set from code on the render feature weren't checked: an infinite intensity or fade distance, an undefined
  enum value or an unknown fidelity bit was kept until the feature was next created. The setters now clamp or drop
  them as creating the feature does.
- Spot light proxy LODs with a 3-segment rim (like the last LOD of a new Spot Light Proxy Array Descriptor asset):
  cones wider than about 176° (full angle) got a negative cap inflation, so the proxy turned inside out, and with an
  orthographic camera such lights never switched to the inside pass, so their glow was cut where the near plane crossed
  the proxy. The cap inflation is now bounded by each LOD's largest cap face angle (one more vertex shader
  instruction), and orthographic cameras use each light's own inflation.
- Spot light directions are packed to the nearest 16-bit step with a well-conditioned elevation: the axis was up to
  0.03° off for lights pointing nearly straight up or down (ceiling lamps), and up to 0.006° elsewhere; now at most
  0.0031° anywhere. The GPU layout and decoding are unchanged.
- Light Buffer Timing Auto (Unity 6.2+): a depth prepass whose Prepass Layer Mask differs from the Opaque Layer Mask
  (among the camera's layers) counted as a full prepass, so the buffer was drawn from a depth missing some opaques and
  the glow showed through them. Auto now draws the buffer after the opaques in that case.
- Light Buffer Timing Auto in the Editor with WebGL as the build target: URP turns depth priming off for every WebGL
  build target, Editor included, while Fuluma checked the running platform and expected priming, so the buffer was
  drawn from a depth URP never primed. Fuluma now uses URP's rule. WebGL players were not affected.

## [0.3.1] - 2026-12-01

### Changed

- The Claude Code skills (`plugins/fuluma`) are updated for 0.2.0 and 0.3.0: Compatibility Mode, OpenGL ES 3 and WebGL 2 are
  supported, the minimum Unity version is 2022.3.20f1, the new log messages (no GPU instancing, no usable GPU buffer type,
  skipped clip box lights, Compatibility Mode backbuffer depth) and the per-API stripping of the GPU buffer type variants
  with the build warning in Custom mode are diagnosed, and the Unity YAML reference covers `gpuBufferType`, `customOverrides`
  and the light buffer depth group. A new eval covers dark lights on older Android phones. No package code changes.

## [0.3.0] - 2026-11-30

### Added

- **GPU Buffer Type** setting (`GpuBufferType`: Auto, Prefer Structured, Constant) and `ActiveGpuBufferType`, the type in
  use on this device. Auto follows URP's rule for its own light data: constant buffers on OpenGL ES 3, OpenGL Core and Switch,
  structured buffers elsewhere. The feature now also needs GPU instancing and at least 5 structured buffers in vertex
  shaders for the structured type, and logs which one the device lacks.
- **OpenGL ES 3.0+ support** (on devices where Unity supports GPU instancing) through **constant buffers**: each camera
  copies its visible lights' data into constant buffers, drawn in 16 or 64 KB windows; a camera's clip boxes go into one
  table of 341 or 1,365 boxes, and lights past it are skipped with a warning
  (`FulumaProfiling.LastSkippedClipBoxSpotLights`).
- The downsampled light buffer's shader has a second SubShader for OpenGL ES 3.0 (no texture gathers): the same
  texels through loads, picked automatically where shader model 4.5 isn't available.
- The light buffer works without float render targets (OpenGL ES 3.0 devices without `EXT_color_buffer_float`): its
  low-resolution depth is an R32_UInt target holding the float's bits (no measurable cost on Mali-G52 and G77), and the
  glow falls back to the camera color's format when neither B10G11R11 nor RGBA16F can be blended into.

### Changed

- The visible light indices of a camera are uploaded with one `SetData`, packed back to back, into a GPU buffer sized
  for the visible lights. Before, each LOD and pass bucket made its own upload (4 to 14 per camera, up to 34) into a
  buffer sized for every bucket holding the whole store (up to 2 MB with 65,536 lights).
- Shader variant stripping keeps, per graphics API, only the GPU buffer types its devices can pick for each feature's
  GPU Buffer Type. With Auto: structured buffers on Direct3D 12 and Metal, structured and 64 KB constant buffers on
  Direct3D 11, constant buffers on WebGL and OpenGL Core, all three on Vulkan, OpenGL ES and consoles. Before, every API
  kept all three.
- Player builds in Custom stripping mode warn when the selection strips a GPU buffer type that a feature can pick on one
  of the build's graphics APIs, naming the buffer type, the API and the feature.
- Requires `com.saesentsessis.unity-shaderworks` **0.2.0**. Fuluma now uses its shared GPU buffer types (locked
  buffer writes, buffer rings, dirty ranges, constant buffer windows) and its GPU capability checks instead of its own
  copies; nothing changes for users.

### Fixed

- The light buffer's depth downsample no longer has RenderGraph clear its two low-resolution targets every frame
  before overwriting them: a wasted clear on every API, and on OpenGL ES and WebGL an invalid one (rejected whole,
  logged by browsers every frame), since a float clear of the integer depth target isn't allowed there.

## [0.2.0] - 2026-11-26

### Added

- **Unity 2022.3 support** (URP 14), from 2022.3.20f1. Every feature works there, the light buffer and its timings
  included; verified with the full test suite on 2022.3.62f3 and on Android Vulkan (Mali-G52, Mali-G77).
- **URP Compatibility Mode support**, wherever URP still has it: always on Unity 2022.3, through the Graphics settings'
  checkbox on Unity 6.0 to 6.2, and on Unity 6.3 with Unity's `URP_COMPATIBILITY_MODE` scripting define. Every
  feature works in both modes: full resolution, the downsampled light buffer (All and Large Only, both upsamplers) and
  Before Opaques / Auto timing (Auto follows URP's Compatibility Mode prepass rules). Unity 6.4 and newer have only
  RenderGraph. The pass reads the mode when it is created; switching it recreates URP's pipeline and with it the
  feature's pass. Without depth input attachments there, full-resolution draws read URP's depth texture (URP adds a
  depth copy); a downsampled light buffer skips that copy where the camera certainly renders into an intermediate
  depth texture (HDR, the default). On the measured Mali phones both modes cost within a few percent of each other in
  the same Unity version.
- **Unity 6.0 to 6.2 support** on RenderGraph (Deferred+ needs 6.1).
- A **Light Buffer Scene Depth** keyword group in shader variant stripping: the light buffer's Compatibility Mode
  variant (`_FULUMA_CAMERA_DEPTH_TEXTURE`), kept only when the build's project uses Compatibility Mode.

### Changed

- **Minimum Unity version: 2022.3.20f1** (was 6000.3); the URP dependency is now `com.unity.render-pipelines.universal`
  14.0.10 or newer. Unity 6 projects keep their own URP 17. Unity 2023.1 and 2023.2 are expected to work but are
  untested.
- **The light buffer skips its passes when a camera sees no lights.** Its depth downsample, clear and composite are
  whole-screen work. In Compatibility Mode the pass waits for the camera's culling and decides from the current frame:
  a camera looking away from every light measured 54-55% less GPU time on Mali phones. With RenderGraph, culling ends
  after the frame is recorded, so the previous frame decides; with every light in the buffer, only where the depth
  input attachment makes the full-resolution stand-in free (Unity 6.6 and newer).
- In Compatibility Mode, **Large Only** decides from the current frame's culling whether large lights go through the
  buffer (RenderGraph uses the previous frame's, as before).
- Cameras rendering into a depth-only texture no longer run the lights' culling or ask URP for its depth texture.
- **Light Intensity 0 skips the render feature** for every camera: no culling, no passes, no depth copy request.
- **Lights that emit nothing** (intensity 0, color alpha 0, or a black color) are skipped by culling at no extra cost
  per light.

## [0.1.0] - 2026-11-24

### Added

- Initial preview release of Fuluma: analytical (fake) volumetric spot lights for URP, mobile first. Point lights, GPU
  culling and OpenGL ES 3.x support are planned for later versions.
- **Fake volumetric spot lights**, drawn by `FulumaRenderFeature` in every URP rendering path (Forward, Forward+,
  Deferred, Deferred+), RenderGraph only.
  - Analytical in-scattering: inverse-square falloff with a smooth range cut-off, an inner/outer cone penumbra, and
    the glow integrated along the view ray inside the cone and up to the scene depth (per-segment Gauss-Legendre
    quadrature).
  - Static lights (placed from code) and dynamic lights (following a `Transform` every frame, synced and copied
    by jobs off the main thread).
- **Components**:
  - `FakeSpotLight` — a standalone fake spot light.
  - `LinkedFakeLight` — mirrors a Unity spot `Light` (color, color temperature, intensity, range, angles), every
    frame or in the Editor only.
  - `FakeLightClipBox` — an oriented box that limits where lights glow.
  - GameObject > Light > Volumetric menu items for all three.
- **`LightStore`** — a `ScriptableObject` holding lights and clip boxes in native memory, with a public API for
  adding, moving, changing and removing them from code (including a batched, Burst-jobified `SetSpotLightPlacements`).
  `LightStore.Default` is used when no store is assigned.
- **Clip boxes** — up to four per light, each Keep (the light exists only inside) or Subtract (removed inside),
  exact per pixel. Dedicated shader variants for the common cases (one box, keep + subtract, two keeps, two
  subtracts) and a general one for three or four boxes.
- **CPU culling** per camera (Burst, multithreaded): frustum culling with an exact cone test, proxy mesh LODs by
  screen size, and a split between lights the camera is inside of and the rest (which keep early-Z).
- **Downsampled light buffer**: lights shaded at a fraction of the camera resolution (0.01–1) and upscaled
  bilinearly or depth-aware; optionally only large lights; optionally shaded before the opaques from URP's depth
  prepass, which keeps URP's render passes merged on tile-based GPUs.
- **Fidelity features**, each trading quality against cost: scene depth, clip boxes, near-plane fade, wide cone
  precision (exact glow near the axis of cones wider than about 160°) and proxy LODs.
- **Render feature settings**: pass event (default After Rendering Skybox, so the sky doesn't cover glow in front of
  it), override store, camera layers, global light intensity, maximum lights per camera, initial GPU buffer capacities
  with memory readouts, and the number of buffers per-frame data rotates through.
- **Scattering settings** on the render feature, each option its own shader variant (the defaults keep the isotropic,
  range-scaled model): the phase function (Isotropic, or Henyey-Greenstein with a global anisotropy), the distance
  falloff (Range Scaled, or URP's own light attenuation, where intensity means what a Unity Light's does) and the lamp
  glare (None, or a point lamp whose glow grows without bound toward it).
- **Shader variant stripping** on Project Settings > Fuluma (`ProjectSettings/FulumaSettings.asset`): Automatic keeps
  the variants the build's Fuluma render features use (plus listed shader variant collections, and optionally inactive
  features), Custom keeps the ticked values per keyword group; excluded combinations apply in both modes. The page
  previews how many variants a build keeps, and each build logs a summary per shader and writes a JSON report to
  `Logs/ShaderStripping/`. The stripping itself comes from the ShaderWorks package
  (`com.saesentsessis.unity-shaderworks`).
- **Editor tooling**: Scene view gizmos and handles for lights (range, inner and outer angles) and clip boxes, a
  combined cone angle slider, an inspector status for every light and box (registered where, and which renderers
  draw its store), and warnings for clip box slots that have no effect.
- User manual in `Documentation~`: a page per component and asset, and a technical deep dive.
- Profiler markers and samplers for the upload, culling and draw passes.
- EditMode test suite, including comparisons of the rendered glow against a brute-force integral.
- Requires Unity 6000.3 or newer; dependencies on `com.unity.render-pipelines.universal` 17.3.0,
  `com.unity.burst` 1.8.25, `com.unity.collections` 2.6.2, `com.unity.mathematics` 1.3.3,
  `com.saesentsessis.unity-collections-specialized` 0.3.0, `com.saesentsessis.unity-meshgen` 0.2.0 and
  `com.saesentsessis.unity-shaderworks` 0.1.1. The GPU must
  support compute shaders and structured buffers in vertex shaders: verified on Direct3D 11 and 12 and on Vulkan
  (Mali-G52, Mali-G77); OpenGL ES 3.x isn't supported yet (Mali's drivers have no vertex-stage structured buffers).

[0.4.2]: https://github.com/Saesentsessis/Fuluma/releases/tag/0.4.2
[0.4.1]: https://github.com/Saesentsessis/Fuluma/releases/tag/0.4.1
[0.4.0]: https://github.com/Saesentsessis/Fuluma/releases/tag/0.4.0
[0.3.1]: https://github.com/Saesentsessis/Fuluma/releases/tag/0.3.1
[0.3.0]: https://github.com/Saesentsessis/Fuluma/releases/tag/0.3.0
[0.2.0]: https://github.com/Saesentsessis/Fuluma/releases/tag/0.2.0
[0.1.0]: https://github.com/Saesentsessis/Fuluma/releases/tag/0.1.0
