---
name: fuluma-render-debug
description: Diagnoses Fuluma fake volumetric lights (FakeSpotLight, FakePointLight, LinkedFakeLight, FakeLightClipBox, LightStore, LightProfile, SpotLightProfile, FulumaRenderFeature in Unity URP) that don't show up, show up only somewhere, look wrong, behave differently in builds or on phones, or cost too much. Use it whenever a Unity project uses Fuluma (package com.saesentsessis.fuluma) and someone reports invisible or missing fake lights, volumetric beams or glowing spheres, glow leaking through walls or cut off by the sky, lights too bright or too dim, light profiles or two-color gradients that do nothing, clip boxes that do nothing, linked lights not following their Unity Light, "[Fuluma]" errors or warnings in the console, build log or logcat, lights missing only in a player build or on Android/OpenGL ES, a hitch when changing a setting, or a frame-rate drop after enabling MSAA or the light buffer, even if they don't name the component.
---

# Debugging Fuluma fake lights

Fuluma draws analytical fake volumetric lights through a URP renderer feature: spot lights (cones) and, from 0.4.0,
point lights (spheres). Lights and clip boxes register in a **light store**; each `FulumaRenderFeature` draws exactly
one store, for the cameras and quality levels whose renderer carries it. Almost every "my lights are missing" report
is a break somewhere in that chain:

```
component (enabled, right type) → light store → render feature on the active renderer → camera filter → GPU/shader
```

Your job: find where the chain breaks, show the evidence, and propose the fix. **Diagnose first, then ask before
changing anything** (scenes, prefabs, render pipeline assets, project settings): these are the user's assets, a
"fix" to a shared renderer asset can change every scene, and the user may have reasons you can't see.

## Where things are

- **The package version decides what applies.** Read it from `Packages/manifest.json` or `Packages/packages-lock.json`
  (`com.saesentsessis.fuluma`), or the package's `package.json`. Version notes below say "0.4.0+" or "up to 0.3.x"
  where behavior differs; when you can't find the version, say which reading you assume.
- **The package** in the user's project: `Packages/com.saesentsessis.fuluma/` when embedded, otherwise
  `Library/PackageCache/com.saesentsessis.fuluma@*/`. Its `README.md`, `CHANGELOG.md` and `Documentation~/` (one page per
  component and asset, `FulumaRenderFeature.md`, `LookupTables.md`, `LightProfile.md`, `Performance.md`) are the
  authority on settings and limits; read the relevant page before claiming how a setting behaves. Online:
  https://github.com/Saesentsessis/Fuluma
- **Project files are YAML text** you can read: scenes (`*.unity`), prefabs, the URP asset and its renderer assets
  (`*.asset`), light profile assets, `ProjectSettings/QualitySettings.asset`, `ProjectSettings/GraphicsSettings.asset`.
  Field names, enum and flag values, script GUIDs and how to follow references:
  [references/unity-yaml.md](references/unity-yaml.md).
- **The Editor shows the answer for most setup problems.** Every light and clip box inspector has a status box at the
  top ("Registered in ... Drawn by: ...", or why not; from 0.4.0 also which drawing features have the light type's
  Profiles or Profile Colors fidelity feature off), and a clip box slot warns about boxes it ignores. When the user has
  the Editor open, ask them to read you that box: it checks the whole chain, including every quality level.
- **Logs:** Fuluma prefixes its messages with `[Fuluma]`. Editor: the Console or `Editor.log`. Android player:
  `adb logcat -s Unity`. Windows player: `Player.log`. Builds: the build log (stripping warnings and summaries).

## Step 1: pin down the symptom

Ask (or infer from what the user said) before digging:

1. **Where** is it wrong: Scene view, Game view, a player build, a specific platform or device, a specific camera?
2. **What** is wrong: no fake lights at all, one light type missing (spot or point), some lights missing, wrong look
   (where, how; a profile not taking effect), or slow (steadily, or a hitch when something changes)?
3. **Since when**: after upgrading the package, adding MSAA, changing quality level, switching platform, editing a
   setting, entering play mode, a domain reload?
4. **Any `[Fuluma]` message** in the console or logs? Messages are the fastest route: check the table below first.

## Step 2: known messages

| Message (abridged) | Meaning | Fix to propose |
|---|---|---|
| "FulumaSpotLightRenderPass could not be initialized: it needs GPU instancing, which Unity doesn't support on this device (SystemInfo.supportsInstancing)." | The device or graphics API has no GPU instancing (rare: some emulators, virtual machines and software renderers). Fuluma draws nothing there. | Nothing to set in Fuluma: use another graphics API on that device (Vulkan on Android), or accept that it shows no fake lights. |
| "FulumaSpotLightRenderPass could not be initialized: this device supports no GPU buffer type that GPU Buffer Type X allows (structured buffers need N in vertex shaders, it has M; constant buffers: ...)." | With GPU Buffer Type (`gpuBufferType`) **Constant**: the device can't bind constant buffers at an offset with a 16 KB window. With Auto or Prefer Structured (both fall back to the other type): the device has neither enough vertex structured buffers (5) nor such constant buffers. The numbers in the message say which. | Constant: set GPU Buffer Type to **Auto** (the default). Auto already: the device can't run Fuluma; try another graphics API on it. |
| "N fake spot lights were not drawn: with constant buffers, a camera's visible lights can use X distinct clip boxes at most, and they used Y. ..." (0.4.0+: also "N fake point lights ...") | Constant-buffer path only (GPU Buffer Type Constant, or Auto on OpenGL ES 3, OpenGL Core, WebGL, Switch): per camera, the boxes the visible lights reference must fit one table (341 boxes with 16 KB windows, 1,365 with 64 KB). Lights whose boxes don't fit are skipped, never drawn without their boxes. | Share boxes between lights (one keep box per room for all its lights), use fewer boxes per light, or structured buffers where the device has them. Limits: `FakeLightClipBox.md`. |
| "A camera rendered without the intermediate depth texture the light buffer expected (Compatibility Mode); from now on URP's depth texture is requested for every camera. Please report the camera's settings." | URP Compatibility Mode only, with a downsampled light buffer: a camera rendered straight to the backbuffer although Fuluma expected an intermediate depth texture. Fuluma recovers by itself: that camera skips its light-buffer lights for that one frame, and every camera pays for URP's depth copy from then on. | No fix needed to see lights. Ask for the camera's settings (HDR, MSAA, render scale, post-processing, camera stack) and suggest reporting them on the package's GitHub issues: it is a case Fuluma doesn't predict yet. |
| "The fake spot lights need a spot light shader (Hidden/Fuluma/Analytical/SpotLight); no lights are drawn." / 0.4.0+: "The fake point lights need a point light shader (Hidden/Fuluma/Analytical/PointLight); no point lights are drawn." | The feature's Spot Light Shader or Point Light Shader field is empty (a build flow or script cleared it). The other light type still draws. | Assign the shader; the Editor refills empty fields when the feature is created, so re-adding the feature also works. |
| "The downsampled light buffer needs the shader 'Hidden/Fuluma/LightBuffer'; drawing at full resolution." | Light Buffer Shader field empty. | Assign it; until then lights draw at full resolution (slower, not missing). |
| "Fake spot lights need URP's depth texture here (...); enable 'Depth Texture' in the URP asset." (0.4.0+: also "Fake point lights ...") | No depth input attachment on this platform, or MSAA with a light buffer: the lights need `_CameraDepthTexture`. | Enable Depth Texture on the URP asset, or turn MSAA off. |
| "More fake spot lights are visible than the render feature's maximum; the rest are skipped." / 0.4.0+: "More fake point lights ..." | Max Spot Lights / Max Point Lights per camera exceeded (logged once). | Raise the maximum, or reduce visible lights. |
| "The spot light proxy descriptor is invalid (...); using the built-in proxy LODs." / 0.4.0+: "The point light proxy descriptor is invalid (...)" | The assigned Spot / Point Light Proxy Array has invalid LODs. | Fix the asset (`SpotLightProxyArrayDescriptor.md`, `PointLightProxyArrayDescriptor.md`). |
| "'<light>' uses clip box '<box>' from another light store; it is ignored." | Light and box are in different stores. | Give both the same Override Store. |
| 0.4.0+: "Light store '<store>' holds 65535 light profiles, the most it can: lights given another profile keep their own (LightStore.SetProfile returned false)." | Code gives lights more distinct profiles than a store holds at once (usually a script creating a new `LightProfile` per light). | Share profile assets between lights; `ReplaceProfile` restyles many lights without new profiles. |
| 0.4.0+: "Light profile '<profile>': its raw table's format (...) can't be read on the CPU ..." / "... its raw table texture isn't readable ..." | Lookup Table Baking is CPU (or the device fell back to it) and the profile's Raw Table texture has an unsupported format or Read/Write off: that slice uses the profile's model instead of the table. | Read/Write on in the texture's import settings, a float format (R32F, RG16F...), or GPU baking. Format rules: `LightProfile.md`. |
| 0.4.0+, build log: "Custom shader variant stripping removes <value> (<group>) from the <shader> shader for <target> (...), but <feature> draws with it ..." / "... removes every <light> variant ..." / "The excluded combination ... strips N variants that <feature> draws with ..." | A Custom stripping selection or an exclusion (Project Settings > Fuluma) removes variants a feature in the build uses: those lights draw wrong (another variant) or not at all in the player. | Keep the named value, remove the exclusion, or use Automatic (Step 7). |
| 0.4.0+, build log (info): "<feature> has light profile fidelity features on (...) and the project has no Light Profile asset: Automatic shader variant stripping still keeps their profiled variants ..." | Not an error: the build keeps profiled variants no light may use (memory, compile time). | Untick the profile fidelity features if no light uses a profile, including from code. |

## Step 3: no fake lights at all

Walk the chain in this order; stop at the first break and report it.

1. **URP.** Fuluma draws only in URP. Check that the active quality level uses a URP asset (`QualitySettings.asset`
   per level, else `GraphicsSettings.asset`). Both URP paths work: RenderGraph and, where Unity still has it,
   Compatibility Mode (render graph disabled; Unity 2022.3 always, 6000.0 to 6000.3 when enabled). Check the package
   version against the Unity version first: the minimum is Unity 2022.3.20f1 since Fuluma 0.2.0 (0.1.x needed 6000.3
   and drew nothing in Compatibility Mode); `README.md` has the table of verified versions and platforms.
2. **The feature is on the renderer that is actually used.** The camera renders with its URP asset's renderer at the
   camera's renderer index (`m_RendererIndex`, -1 = the asset's default). That renderer must list a
   `FulumaRenderFeature` with `m_Active: 1`. **Each quality level** can use a different URP asset: a feature added to
   one renderer is invisible on the others. This is the most common cause when lights work on one machine or quality
   level and not another.
3. **Same store.** A component registers in its `overrideStore`, or the default store when that is empty. The feature
   draws its own `overrideStore`, or the default store when empty. Both empty, or both the same asset: fine. One set
   and the other empty, or two different assets: the lights exist but nobody draws them. Lights added from code go to
   the store the code passed.
4. **Camera filter.** The feature draws for a camera only if `camera.cullingMask & cameraLayers != 0` (Camera Layers
   on the feature; Everything by default). Preview cameras (inspector previews) never draw fake lights.
5. **GPU and shaders.** See the "could not be initialized" and missing-shader rows of the message table. OpenGL ES 3,
   WebGL 2 and OpenGL Core work since Fuluma 0.3.0 through constant buffers; on older versions Fuluma drew nothing on
   OpenGL ES drivers without vertex storage buffers (most Mali phones). On 0.3.0 or newer, nothing on such a device
   means no GPU instancing or a GPU Buffer Type that rules out its only buffer type (both logged), or a build that
   stripped the variants that device needs (Step 7). `ActiveGpuBufferType` on the feature (from code) tells which type
   a device ended up with: `None` means the pass wasn't created.
6. **Intensity.** Light Intensity on the feature, the light's Intensity and its color alpha (an extra 0–1 multiplier)
   all multiply; any of them at 0 makes lights invisible.

## Step 4: some lights missing

- **Not registered.** Component or GameObject disabled; a prefab asset (only instances in a scene register); a
  `LinkedFakeLight` whose Light is disabled, or whose Light type has no fake equivalent (Spot only up to 0.3.x; Spot
  and Point from 0.4.0; Directional and Area never); a `LinkedFakeLight` on a GameObject without a Light. The
  inspector status box names the reason.
- **Point lights on a version without them:** `FakePointLight` and point light support in `LinkedFakeLight` arrived in
  0.4.0. On 0.3.x a linked point Light gets no fake light, by design: updating the package is the fix.
- **In another store** than the feature draws (Step 3.3), for example a prefab with its own Override Store.
- **Static light moved from code.** With Sync Transform off, a light keeps its registered placement until
  `ApplyTransform()` (or, from code, `SetSpotLightPlacement` / 0.4.0+ `SetPointLightPosition`) is called; moving the
  Transform alone does nothing in play mode or a player. Inspector and Scene view edits apply automatically.
- **Linked light set to Editor Only** (`syncMode: 1`): in play mode and players it ignores changes to its Light,
  including switching it on or off, until `Refresh()` is called.
- **Added from code after the frame's first render:** a dynamic light appears from the next frame at the latest
  (one frame late with structured buffers; with constant buffers, on OpenGL ES and WebGL, already in that frame).
  0.4.0+: a removal (or `ClearSpotLights` / `ClearPointLights` / `Clear`) made after the frame's lights were uploaded
  (from a camera callback, for example) also waits for the next frame: the handle dies at once, the light stays drawn
  for the rest of that frame. Expected.
- **Lights added from code vanished after entering or leaving play mode, or a script reload:** stores release their
  memory then, and every handle issued before dies (`Contains` returns false). Components re-register by themselves; lights added
  through the `LightStore` API must be added again. With Enter Play Mode Options (domain reload off), static fields in
  the user's own scripts survive these switches: code that adds lights once behind a static flag, or keeps old
  handles in a static list, won't add them again. Add them on every entry into play mode (or check
  `store.Contains(handle)` and re-add).
- **Too many visible lights:** the Max Spot Lights / Max Point Lights warning in Step 2.
- **Clipped away by a clip box** (next section).
- 0.4.0+: **a profiled light gone for a single frame** right after its profile or a lookup table setting changed
  between two cameras of that frame: a light whose profile has no table slice yet is skipped until the next frame.

## Step 5: clip boxes don't behave

- **Clip Boxes fidelity feature off** on the feature (`fidelityFeatures` without the flag 2): boxes are ignored, lights glow
  everywhere. The light's inspector status warns about this per renderer.
- **Box in another store, or disabled** (or on an inactive GameObject): ignored; the slot shows a help box.
- **Keep vs Subtract.** A light with Keep boxes exists only inside the union of its Keep boxes: a Keep box that
  misses the light makes it disappear. A Subtract box removes the glow inside itself only. Point lights (0.4.0+) take
  boxes exactly like spot lights.
- **No shadows.** Boxes don't cast shadows: subtracting a pillar removes the glow inside it, not behind it. Glow
  through a wall is expected without a box (fake lights don't know about geometry beyond the depth buffer); the fix
  is a Keep box around the room, which is what boxes are for.
- **Box placement.** A static box (Sync Transform off) also needs `ApplyTransform()` after moving it from code. Boxes
  follow their Transform's full matrix (scale and shear included), unlike lights.
- **Clip Box Piece Limit** (3 to 5): past the limit, further pieces of a ray merge into the last one and the gaps
  between them glow. Raise it for lights with several Subtract boxes.
- 0.4.0+: `LightStore.SetClipBoxes` returns false and changes nothing for a list naming the same box twice.

## Step 6: light profiles don't take effect (0.4.0+)

A **Light Profile** (`LightProfile` asset) sets how a light's haze scatters and fades (Model: an anisotropy; Curve: an
anisotropy and a radial curve; Raw Table: a texture), optionally with a Two-Color Gradient (Core Color into Edge Color
by a Blend curve). A **Spot Light Profile** adds an Angular Profile curve for the penumbra. Lights draw profiles through
the lookup table (`LookupTables.md`). Walk this list:

1. **Fidelity features on the drawing feature.** Spot Light Profiles / Point Light Profiles must be on for that light
   type's profiles to draw (off: profiled lights look like unprofiled ones), and Spot / Point Light Profile Colors for
   two-color gradients (off: monochrome in the light's color). **Features saved before 0.4.0 keep their old flags, so
   all six new flags (and Point Light LODs) are off after an upgrade:** `fidelityFeatures: 65543` is a 0.3.x value; a
   new feature has `33357831`. This is the first thing to check when "profiles do nothing" or "two-color profiles are
   white". The light's inspector status box names the features with the flag off. Flag values: the YAML reference.
2. **The profile is on the light.** Components: the `profile` field (Fake Spot Light, Fake Point Light, Fake Light
   (Linked); a linked light keeps it when the Light's type changes). Code: `LightStore.SetProfile(handle, profile)`;
   adding a light (`AddSpotLight` / `AddPointLight`) takes no profile, and `SetProfile` returns false for a dead
   handle or a full store (message table). `TryGetProfile` reads what a light has.
3. **Profile type vs light type.** Any profile works on any light. A Spot Light Profile on a point light draws its light
   profile part (the Angular Profile is ignored); a plain Light Profile on a spot light draws the default penumbra
   `(1 - x)^2`.
4. **Edits from code to a curve in place** (`profile.RadialProfile.MoveKey(...)`) aren't seen: assign the curve through
   the property or call `MarkChanged()`. Colors need nothing (they apply at once, no rebake).
5. **When it shows.** Changes made before the frame renders draw that frame; a change made after the frame's upload
   applies from the next frame. A changed slice keeps drawing the old look until its rebake lands (the next frame).
6. **Raw Table profiles:** a table authored for the other Lookup Table Accuracy column layout draws wrong (spot lights
   always read Sqrt Chord Columns); 8-bit, normalized, sRGB or tiny textures are warned about in the profile's
   inspector; CPU baking needs Read/Write (message table). Format: `LightProfile.md`.
7. **Builds:** Automatic stripping keeps profiled and two-color variants only for features with those flags on at build
   time. Turning the flags on from a script in a player draws with a stripped variant (Step 7).

## Step 7: wrong look

| Symptom | Likely cause | Check / fix |
|---|---|---|
| Glow disappears where the sky is behind it | Event set to After Rendering Opaques (`event: 300`): URP draws the skybox afterwards, over the glow | Event After Rendering Skybox (`400`, the default for new features) |
| Glow drawn over transparent objects in front of it, or transparents not covering it | Pass event relative to transparents | After Rendering Skybox: transparents blend over the glow; After Rendering Transparents: glow over them |
| Glow passes through all geometry | Scene Depth fidelity feature off (`fidelityFeatures` without the flag 1) | Turn Scene Depth on |
| Glow passes through geometry in Unity 6.6+ players only, Editor fine | Fuluma up to 0.3.x: URP's build stripper removed the depth input attachment variants | Update to 0.4.0 (renamed keywords `_FULUMA_DEPTH_INPUT_ATTACHMENT*`) |
| Glow leaks through walls but stops at visible surfaces | Expected: no shadows | Keep box around the room |
| Hard cut through a light when the camera is inside or close to it | Near Plane Fade off, or its distance too small | Near Plane Fade on; Near Plane Fade Distance |
| Specks or holes near the axis of very wide cones (beyond about 160° full angle) | float precision | Wide Cone Precision fidelity feature on |
| Soft, blocky or haloed edges against geometry | Light Buffer Scale below 1; Bilinear upsample bleeds over silhouettes | Raise the scale, or Depth Aware upsample |
| Far too bright near the lamp, a glaring point | Lamp Glare = Point (`lampGlare: 1`) | None keeps the glow near the lamp finite |
| Beams faint from the side, very bright looking toward the lamp | Scattering Phase = Henyey-Greenstein (`scatteringPhase: 1`), or a profile's anisotropy | Expected for forward scattering; lower the anisotropy, or Isotropic. Spot penumbrae above 0.8 are less accurate toward the lamp |
| 0.4.0+: point lights brighter or blotchier than profiled ones at high anisotropy | Point Light Lookup Table off (unprofiled point lights in closed form) with Fast point LODs: about 10% off from an anisotropy of 0.8 | Point Light Lookup Table on (the default), or Accurate point LODs |
| 0.4.0+: far lights look a little different from near ones | A LOD with Quality Fast in the Spot / Point Light Proxy Array (one sample per ray: a few % off, more inside the cone and with clip boxes) | Accurate on that LOD, accepting the cost |
| 0.4.0+: glow near the lamp soft or slightly off | Lookup Table Rows low (below the default 128); rays grazing a Point lamp glare with Sqrt Chord Columns (0.7%) | More rows; Accurate Chord Columns |
| Linked lights much brighter or dimmer than expected | Distance Falloff and Intensity Multiplier | Range Scaled (default) is relative to the light's size; Unity falloff matches Unity Light units. Tune `intensityMultiplier` on `LinkedFakeLight` |
| Every light brighter or dimmer | Feature's Light Intensity | Global multiplier |
| Scaling a light's GameObject does nothing | Lights ignore scale | Use Range and the angles |
| Edits to a Spot / Point Light Proxy Array asset don't show | The feature builds its proxy meshes when its passes are created | Clear and reassign the feature's descriptor |
| 0.4.0+: lights rotated wrong from code, only in builds made in batch mode | `ENABLE_FULUMA_ROTATION_NORMALIZATION` not in the Player's scripting defines there, and non-unit rotations passed in a `Placement` | Declare the define for that build target (the Editor adds it on first load; Tools > Saesentsessis > Fuluma > Normalize Rotations) or pass unit quaternions |

## Step 8: different in a build or on a device

- **Shader variant stripping** (Project Settings > Fuluma, stored in `ProjectSettings/FulumaSettings.asset`) is the
  first suspect whenever a build looks different from the Editor (the Editor always has every variant). When a
  build lacks the variant a feature needs, Unity draws with the closest variant it kept (or, with Strict Shader
  Variant Matching in Player Settings, an error shader and a log line), so the lights can look wrong in a way that
  matches another setting (for example glaring like Lamp Glare = Point) rather than disappear. Three ways to get there:
  - **Custom mode** (`mode: 1`) keeps only the values ticked per keyword group: a `denied` entry with a value the
    project's features use (`_` is the "none" value of a group, i.e. the default for most of them) strips exactly the
    variants those features need. Compare every `denied` value and every `exclusions` entry with the features'
    settings (fidelity flags, scattering options, LOD qualities). See [references/unity-yaml.md](references/unity-yaml.md).
  - **Exclusions** (both modes) strip every variant with all the picked values, even ones the features use.
  - **Settings changed from a script at runtime** (Scattering options, most fidelity features including the 0.4.0
    lookup table and profile flags, LOD qualities, GPU Buffer Type): Automatic mode keeps only what the features use
    at build time. Keep the runtime setups through a shader variant collection on that page, or Custom mode. Light
    Buffer Scale and Light Profile edits (any profile asset, made at any time) are safe at runtime once the feature's
    profile flags were on at build time.

  Which groups exist depends on the version. Up to 0.3.x the spot shader had `lampGlare` and `nearPlaneFade` groups;
  0.4.0 made both material values (`denied` entries for them no longer strip anything) and added the point light shader's
  groups and the profile, lookup table and quality groups (the YAML reference lists them).

  The GPU buffer type variants (structured / constant buffers, 16 or 64 KB windows) are stripped **per graphics API**
  (0.3.0 and newer): each API keeps only the types its devices can pick under the feature's GPU Buffer Type
  (structured alone on Direct3D 12 and Metal, constant alone on WebGL and OpenGL Core, both where devices differ, such
  as OpenGL ES and Vulkan). A Custom selection that strips a type some device of an API can pick makes the build warn:
  "Custom shader variant stripping removes the ... spot light variants for ... on ..., but ... can draw with them on
  some ... devices". Treat that warning as the cause when only some devices of one API draw wrong or nothing. From
  0.4.0 the build checks every group the same way (message table), and exclusions in both modes.

  Evidence: each build logs `[Shader Stripping] ... kept N of M variants of <shader> (<mode>)` per shader and writes
  `Logs/ShaderStripping/<id>.json` listing what was kept and why.
- **Lookup table bake** (0.4.0+): baking falls back per device: compute where the device runs the kernel (seen on
  Direct3D 12 and Vulkan), else a full-screen raster bake (seen on OpenGL ES 3.2 Mali and WebGL 2 with float targets),
  else CPU jobs. A build whose feature lost its
  Lookup Table Compute/Raster Shader fields bakes on the CPU (slower bakes, Raw Tables need Read/Write). Looks are the
  same on every path.
- **OpenGL ES / WebGL** (0.3.0 and newer): draws through constant buffers. Differences from Vulkan or Direct3D worth
  knowing: the clip box limit per camera (Step 2), and URP's own limits on OpenGL ES 3.0 devices (no float render
  targets: Fuluma falls back by itself). On Fuluma 0.2.x and older, OpenGL ES drivers without vertex storage buffers
  draw nothing: update the package, or use Vulkan.
- **Different quality level** in the build than in the Editor: Step 3.2.
- **Linked lights frozen in the build:** Editor Only sync mode (Step 4).

## Step 9: slow

Numbers for comparison: `Documentation~/Performance.md` and `LookupTables.md`.

- **MSAA with a downsampled light buffer** is the biggest trap on mobile: the buffer must read URP's depth copy, and
  on measured Mali phones a 0.5 buffer then costs about as much as, or more than, full resolution. It's also the usual
  answer to "the same scene got much slower after a settings change": check the URP asset's MSAA (`m_MSAA`) of every
  quality level the platform uses. Options: MSAA off for mobile levels, Light Buffer Timing Before Opaques, or full
  resolution. Measure.
- **Large Only** costs more than All on tile-based mobile GPUs (+16–25% measured): prefer All there.
- **Scene Depth off** usually costs a lot (occlusion savings are lost); it only pays off with a very small buffer.
- **Clip boxes** cost per light that uses them: one Keep box is nearly free, three boxes can add 50–80%.
- **Henyey-Greenstein** costs about +7–14% on spot penumbrae; Wide Cone Precision a few percent.
- **Light Buffer Scale** below about 0.25 saves little more: the buffer's fixed cost dominates.
- 0.4.0+, GPU: **Fast** LODs (Spot / Point Light Proxy Array Quality) roughly halve a spot light's pixel cost; point
  lights in closed form with Henyey-Greenstein cost about 2.2x the lookup table on Accurate LODs (keep Point Light
  Lookup Table on); profiled spot lights cost 5–25% more than unprofiled ones on phones, two-color profiles a little
  more again.
- 0.4.0+, a **hitch when changing something**: setters that rebuild the passes (descriptors, shaders, buffer sizes,
  Scene Depth, the LOD flags, light buffer settings, the store, GPU Buffer Type) cost a few ms on the next frame; a
  profile edit rebakes its slice (GPU: fractions of a ms; CPU baking: more). Avoid changing them every frame.
- 0.4.0+, **memory**: each lookup table slice is Lookup Table Rows² × 8 bytes (128 KB at 128 rows; twice that for
  two-color profiles), one per profile and Scattering model in use, kept for Lookup Table Release Delay (15 s) after its
  last light; `ReleaseUnusedLookupSlices()` frees them at once. Each shader variant a build keeps stays resident (about
  24 KB per spot and 14 KB per point light variant): untick fidelity features a project doesn't use, or Automatic
  stripping keeps their variants.

## Report

Answer in this shape, so the user can act on it:

```
Cause: <the break in the chain, in one sentence>
Evidence: <what you read: file and field, inspector status text, log line, package version>
Fix: <the change, where, and what else it affects (e.g. "this renderer is used by quality levels Low and Medium")>
Other findings: <anything else suspicious, or "none">
```

Then ask whether to apply the fix. If the evidence is not conclusive, say what would settle it (a field to check, a
screenshot of the inspector status, a log) instead of guessing.
