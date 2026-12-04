# Suspendable modules: stopping Fuluma's per-frame CPU work (design proposal, 2026-12-04)

The user's request: a toggle a game flips while, for example, a pause menu is open, that stops almost every Fuluma
operation using CPU time; then (user, same day) not one bool but a flags enum that suspends whole modules. The camera may still move during the pause. Status: **proposal, nothing implemented**; the
open decisions are at the end.

## What runs every frame today

Fuluma has no `Update` / `LateUpdate`. All recurring work hangs off four hooks: the mirror's
`beginContextRendering` / `endContextRendering` (subscribed only while a `LightGpuMirror` exists), the feature's
`OnCameraPreCull` and `AddRenderPasses`, and pass recording / execution. File:line references are relative to
`Fuluma/Assets/root/Runtime/`.

### Once per render context (several per frame in the Editor)

| # | Work | Where | Thread | Depends on |
|---|---|---|---|---|
| 1 | **Linked light polling**: `PollAll` → `LinkedFakeLight.Refresh` per linked light (registration check, 6-8 `Light` property reads, a store call when a value changed) | `LinkedFakeLightSystem.cs:96-153` on `GpuUploadEvents.BeforeUpload` | main, O(linked lights) | Unity `Light` values |
| 2 | **Store frame start**: `BeginFrameUse` flushes deferred removals, marks the frame (later removals defer) | `LightStore.cs:344-353` | main | removals |
| 3 | **Static data uploads**: dirty-range checks, `SetData` only for changed ranges (spot, point, clip box references, static clip boxes) | `LightGpuSection.cs:209-244, 280-291`, `ClipBoxGpuSection.cs:149-163` | main, ~free when clean | store edits |
| 4 | **Dynamic transform sync**: lock the next ring buffer, `PackDynamic(Point)TransformsJob` (`IJobParallelForTransform`) + copy job into it; also refreshes the dynamic culling spheres. Waits for last frame's culling readers first | `LightGpuSection.cs:246-274`, `LightStore.Jobs.cs:67` | workers O(dynamic lights) + main schedule/wait | dynamic `Transform`s (runs whether they moved or not) |
| 5 | **Dynamic clip box sync** (stores with dynamic boxes): lock, re-pack every box, copy; main-thread dirty loop | `ClipBoxGpuSection.cs:171-194`, `LightStore.Jobs.cs:209, 236` | workers + main | dynamic box `Transform`s |
| 6 | **Constant-buffer path** (GLES): the dynamic sync jobs without a GPU copy | `LightGpuMirror.cs:466-485` | workers | as 4-5 |
| 7 | **Lookup table settle**: every consumer's requests (point: a loop over the store's profile range with key hashing), per table slice bookkeeping, release delay, CPU bakes when out of date, idle texture drop | `LookupTableRegistry.cs:141-202`, `LookupTable.cs:470-587` | main (+ bake jobs when dirty) | store profiles, settings, wall clock (`realtimeSinceStartup`) |
| 8 | **End of context**: `CompleteUploads` (wait + unlock rings) | `LightGpuMirror.cs:298-313, 429-449` | main, ~free when nothing locked | 4-5 |

### Per camera

| # | Work | Where | Thread | Depends on |
|---|---|---|---|---|
| 9 | `OnCameraPreCull` → `BeginCulling` per pass: culling camera (planes, LOD thresholds), region layout, schedule `Spot/PointLightCulling(Fast)Job` + clip class partition; point: table `BeforeCamera`, profile color flags | `FulumaRenderFeature.cs:1067-1081`, `FulumaSpotLightRenderPass.cs:1073, 1311`, `FulumaPointLightRenderPass.cs:883, 989, 1210`, `SpotLightCuller.cs:193-239`, `PointLightCuller.cs:212` | workers O(lights) + main O(buckets) | **camera**, light data, dynamic spheres |
| 10 | `AddRenderPasses`: draw filter, camera context reset, up to 4 `EnqueuePass`, depth source config (fixed cost, even with an empty store) | `FulumaRenderFeature.cs:1089-1124` | main | camera |
| 11 | **Camera preparation** (once per camera): depth keywords, table bindings (`BeforeCamera`), point `UploadProfileColors` (loops over profile texels every camera, `Apply` only on change), `BindMaterials` (every pool × quality × clip class: `SetBuffer` ×2-4, `SetInteger`) | spot `:1172, 1364, 1545`; point `:1022, 1039, 1261, 1667` | main | uploads (rebinding after a ring advance), profiles |
| 12 | Graph recording of the light, low-resolution and light buffer passes; registry `Import` (+ GPU bake passes when pending) | `*.RenderGraph.cs`, `LookupTableRegistry.cs:228` | main | camera |
| 13 | **Finish culling** (first pass executed): `CompleteUploads`, wait for the culling job, cap, stats, compact the visible indices and one `SetData` (constant buffers: record gather job + box table) | spot `:1455`, point `:1349`, `SpotLightCuller.cs:283-302` | main (+ gather job) | culling result |
| 14 | **Draw loop**: per instanced draw a property block (`SetVector`/`SetInteger`) + `DrawMeshInstancedProcedural` (~22 µs per draw on a Mali-G52 phone, measured 2026-11-19) | `FulumaSpotLightRenderPass.cs:245-380` and the point equivalent | main | culling result |

Editor only: polling outside play mode every context (1), Scene + Game views doubling 1-7, gizmos and handles,
`LightStoreEditor` constant repaint while inspected, registration status every 0.5 s. No recurring managed allocations
were found.

## Proposal: suspendable modules (flags)

Not one pause bool but a `[Flags]` enum of **modules**, each a piece of the per-frame work above that can be suspended
on its own, plus named combinations for common cases. One global property holds the suspended set (most of the work is
global: mirrors, the lookup registry, linked lights). Names are placeholders:

```csharp
[Flags]
public enum FulumaModules
{
    None = 0,
    LinkedLights = 1 << 0,      // 1: polling Unity Lights for LinkedFakeLight
    DynamicLights = 1 << 1,     // 4, 6: every light type's dynamic transform sync (one flag for all lights)
    DynamicClipBoxes = 1 << 2,  // 5, 6: dynamic clip box syncs
    // 1 << 3 .. 1 << 10: free for more "dynamic"-like modules
    LookupTables = 1 << 11,     // 7 + the per-camera table work in 9, 11: settle, bakes, profile colors
    // 1 << 12 .. 1 << 14: free
    Rendering = 1 << 15,        // 9-14: culling, recording and drawing; the lights disappear

    // Camera may move: everything that assumes the scene is still.
    Pause = LinkedLights | DynamicLights | DynamicClipBoxes | LookupTables,
    All = Pause | Rendering
}

public static class FulumaRuntime
{
    // Default None. Takes effect at the next frame's first render context, so a frame never mixes two states.
    public static FulumaModules SuspendedModules { get; set; }
}
```

The latch matters: the property may be set from anywhere (UI events, a coroutine), but the mirror reads it once, in
its first `beginContextRendering` of a frame, and every module uses that frame's value.

### The modules

| Module | Suspended: what stops | Still runs | Edits made while suspended | On resume |
|---|---|---|---|---|
| **LinkedLights** | `LinkedFakeLightSystem.PollAll` (1) | `ApplyData()` / `ApplyTransform()` called by code | Changes to a Unity `Light` wait | the next poll picks every change up (it compares with the pushed values) |
| **DynamicLights** | the dynamic spot / point transform syncs and ring writes (4, 6). The rings keep their last written buffer, which the shader reads (`LightGpuSection.DynamicTransforms => _ring.Current`; the ring only advances on a write); the culling spheres come from the same job, so culling matches the GPU | one sync whenever the dynamic pool changed (count or epoch) since the last one, so a dynamic light added during the suspension gets its pose | Moving a dynamic light's Transform has no effect | the next frame syncs |
| **DynamicClipBoxes** | the dynamic clip box sync, re-pack and ring write (5, 6) | as above, when the dynamic boxes changed | Moving a dynamic box has no effect | the next frame syncs |
| **LookupTables** | `LookupTableRegistry.Settle` (7), CPU and GPU bakes, point profile color uploads, the idle texture timer | the per-camera bindings of what already exists | A new profile, a changed profile or a changed table setting waits; lights that need a slice that doesn't exist yet keep their previous one (bound keys) or skip, as today while a table is pending | every table's last-read time is reset to now (paused time must not count toward the 15 s release delay), then one settle |
| **Rendering** | culling, recording and drawing for every feature (9-14): no light pass is enqueued | the store, uploads (if not suspended) | everything applies, just not drawn | the next frame draws (culling runs fresh) |

**Always running**, whatever the flags: the store's frame start (2, it keeps removals deferred: without it they become
immediate and shift the arrays under the GPU copy and the culling indices), the static uploads (3, near free when
nothing changed, and keeps edits during a pause visible) and the end-of-context unlock (8). They are not modules.

### Culling reuse: automatic, always on (not a module)

**Implemented (2026-12-04):** `LightStore.Generation` (every public mutator, dynamic sync and removal flush),
`CullingReuseKey` (unmanaged, compared with one `MemCmp`: the camera's `EntityId`, view and projection (which carry
its position, projection type and near plane), store generation and epoch (which carry the light counts), large-light
size, near-fade padding, visible cap, window size, clip partition, buffer path, point colored profiles), checked in both
passes' `ScheduleCulling`; `FinishCulling` unlocks the mirror's uploads every camera. Tests `CullingReuseTests`.
Phones, still camera, 1024 static spot lights in clip rooms (`Builds/Profiling/reuse_check.sh`; before = the same
scene in the clip loop measurement): culling schedule (main) 0.136 -> 0.004 ms on the 15C, 0.061 -> 0.003 ms on the 11T;
the job (workers 0.153 / 0.051 ms), the wait (0.008 ms) and the index upload (0.015 / 0.023 ms) drop to 0. Material
binding and recording still run per camera.

Culling can't be suspended outright while the camera may move (visibility, LOD and the inside / outside pass all
depend on it; stale results draw a light the camera walked into with the outside pass and pop the near fade). But
once DynamicLights is suspended, nothing else changes culling's inputs unless the camera or the store does. So each
pass reuses its last result when, since its last culling, the same camera culled with the same view and projection
matrices and near-fade distance, the store had no structural or data change, and no dynamic sync ran: no culling job,
no index upload, no `BindMaterials`; recording and the draws themselves stay. One culler and index buffer per pass are
shared by every camera, so a second drawing camera invalidates it. It costs a matrix compare per camera and needs a
change counter on the store (the store has epochs and dirty ranges, no version counter: one would have to be added).
It helps a still pause screen with `Pause`, and any still camera in a scene without moving lights. The check is the
camera's full view and projection (position, rotation, field of view, aspect, near plane), not its position alone.

### What no module stops

- `AddRenderPasses` and the camera context (10): a fixed few microseconds per camera, unless Rendering is suspended.
- The draws' main-thread cost (14) while Rendering runs: it scales with the draw count, not with the other modules.
- Editor-only work (gizmos, inspectors).

### Lifecycle

`SuspendedModules` is a static: it resets to `None` on entering and leaving play mode (the project's statics pattern,
`[NoAutoStaticsCleanup]` plus an explicit reset), so the Editor is never left suspended by a stopped game.

### Expected savings (to measure; not measured yet)

- LinkedLights: main thread O(linked lights) × ~8 `Light` property reads every frame; likely the largest main-thread
  saving in scenes that follow many Unity Lights.
- DynamicLights / DynamicClipBoxes: worker time O(dynamic count), plus the main-thread schedule and the wait for the
  previous frame's culling readers.
- LookupTables: small per frame; mostly the point profile loops.
- Culling reuse (still camera): the culling job (0.06-0.1 ms with workers for 65,536 lights; far less at the 2-3k
  target), the index upload and material binding per camera.
- Rendering: everything per camera, GPU included.

A benchmark for the decision: the stress test with `-fulumaDynamicLights`, N linked lights, the profiler markers
`Fuluma.Mirror.*` / `Fuluma.*.Culling*`, each module suspended in turn, with a still and with a moving camera.

## Decisions (user, 2026-12-04)

1. **Names:** `FulumaModules` (the `[Flags]` enum), `FulumaRuntime.SuspendedModules`, the combination `Pause`.
2. **Values:** `LinkedLights = 1 << 0`, `DynamicLights = 1 << 1`, `DynamicClipBoxes = 1 << 2`; bits 3-10 left free
   for more "dynamic"-like modules; `LookupTables = 1 << 11`; bits 12-14 free; `Rendering = 1 << 15`.
3. **One `DynamicLights` flag** for every light type (spot and point, and future types).
4. **Fuluma-wide only:** no per-feature override. (Agreed: the one module that could be per feature is Rendering, and a
   single feature's drawing is already stopped by deactivating it, `ScriptableRendererFeature.SetActive(false)`; the
   other modules act on shared state, mirrors, the registry, linked lights, that a feature doesn't own.)
5. **Culling reuse on its own**, independent of the modules and always on: a camera check (view and projection) plus
   generation numbers is far cheaper than culling again. Needs a store change counter (a "generation") bumped on every
   structural or data change and on every dynamic sync.

Still open: edits while suspended (proposed above: apply what can be applied, structural dynamic changes trigger one
sync, queue the rest until resume).
