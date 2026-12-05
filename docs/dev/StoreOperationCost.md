# Cost of single store calls

Measured 2026-11-24 with `Tests/Editor/LightStoreBenchmarks.cs` (`FULUMA_BENCHMARK=1`): 4096 calls per round, 9 rounds,
`Stopwatch.GetTimestamp()` around whole rounds (mean) and around each call (p50/p99/max, 100 ns timer resolution).
Editor 6000.7.0b4, i5-11400F, `-releaseCodeOptimization` (what players compile with; Debug code optimization costs
1.5-2.5x more), collections safety checks on (Editor only; players don't have them). No jobs running, so no call waits
for culling or upload readers. Run it with:

```
FULUMA_BENCHMARK=1 Unity.exe -batchmode -releaseCodeOptimization -projectPath Fuluma -runTests -testPlatform EditMode
  -assemblyNames Saesentsessis.Fuluma.Editor.Tests -testFilter LightStoreBenchmarks -testResults <xml> -logFile <log>
```

`Benchmark_StoreOperations` times the public calls; `Benchmark_StoreOperationSteps` times their parts alone.

## Where the time went

The store's own bookkeeping is cheap: handle checks 14-25 ns, job `Complete()` 3-8 ns, a `NativeList` write 7 ns,
a dirty-range mark 4 ns, `Transform.GetPositionAndRotation` 34 ns. Nearly all of it was `Unity.Mathematics` code run as
plain C# on the main thread (Mono, no SIMD; every `float4` operation a call on a struct copy):

| Step (managed C#) | ns | Paid by |
|---|---:|---|
| `ClipBoxData.Pack` (2 TRS, multiply, determinant, 4x4 inverse) | 1 800-2 300 | every clip box add / set |
| `Placement.ToMatrix` | 340 | clip box placements |
| `SpotLightData.Pack` (cos, half conversions) | 215 | spot light add / set |
| `Placement.Pack` (polar direction) | 200 | spot light add / move |
| `SpotLightCullingData.Place` | 180 | spot light add / move |

The second cost is Unity's `TransformAccessArray`, in native code (step benchmark): `Add` 150 ns,
`RemoveAtSwapBack` of a random element 440-510 ns (of the last element 150 ns), and the indexer write costs the same
as the remove, so overwriting the removed slot with the last transform doesn't help. Rebuilding with `SetTransforms`
costs 250-400 ns per transform, more than the single calls: queueing the changes and rebuilding once per frame would
not save anything.

## Done, without public API changes

1. **Burst kernels for the main-thread packing** (`Runtime/Data/PackingKernels.cs`): `[BurstCompile]` static methods
   called directly from managed code (structs by `in`/`ref`/`out`, `CompileSynchronously`), wrapping the same
   `DataExtensions` math the store's jobs already run under Burst; 25-53 ns per call including the transition.
   `SpotLightPool.Add/SetTransform/SetLight` and the clip box add/set paths call them. Results now match the jobs'
   (Burst) bit for bit; they can differ from the managed `Pack()` in the last bit (`LinkedFakeLightTests` compare
   through the kernel). Without Burst the kernels run as C# with the old cost.
2. **Clip box placements in one kernel call** (`PlaceClipBox`: matrix and packed box) instead of two.
3. **Clip box add appends** when the box takes a new index, instead of growing four lists with `Resize` and then
   overwriting the defaults.

| Call (Release, mean ns) | Before | Burst kernels | Now |
|---|---:|---:|---:|
| `AddSpotLight` (static) | 759 | 204 | 137 |
| `SetSpotLight` (static / dynamic) | 331 / 320 | 79 / 79 | 84 / 85 |
| `SetSpotLightPlacement` | 467 | 157 (best 90) | 90 |
| `SetSpotLightPlacements` (batched, per light) | 8 | 8 | 7 |
| `Remove` (static spot light) | 87 | 80 | 71 |
| `AddSpotLight` (dynamic) | 1 134 | 382 | 352 |
| `Remove` (dynamic spot light) | 942 | 980-1 336 | 830 |
| `AddClipBox` (static / dynamic) | 2 445 / 2 997 | 326-556 / 776 | 126 / 434 |
| `SetClipBoxShape` | 2 352 | 189 | 177 |
| `SetClipBoxPlacement` | 2 438 | 178 | 146 |
| `SetClipBoxes` (1 / 4 boxes) | 54 / 123 | 54-98 / 124-186 | 58 / 135 |
| `Remove` (clip box) | 115-138 | 117-238 | 119-131 |

(Ranges: run-to-run spread; the maximum column has rare 0.1-3 ms spikes from list growth and Editor noise. Same
picture on 6000.3.0f1.)

## What is left per call

- **~70-90 ns floor** for a set: handle check (~15 ns), a job `Complete()` (~5 ns), one kernel call (25-50 ns),
  `NativeList` reads/writes with Editor safety checks (~7 ns each), dirty marks (~4 ns).
- **Adds: ~130 ns** for a static light or box (slot allocator, parallel lists, dirty marks, occasional growth).
- **Dynamic lights and boxes: +0.15-0.75 µs** of `TransformAccessArray` add / swap-back remove, which needs the API or
  the architecture to change (see below).
- Players: no safety checks; IL2CPP compiles the remaining C# natively. Not measured in a player yet (the profiling
  build could run the same calls behind a switch).

## The API added after 0.3.1 (measured 2026-12-04)

Same machine, Editor and method as above (`-releaseCodeOptimization`, collections safety checks on), batch mode with
the GPU (D3D12, RTX 3060). Store calls: `LightStoreBenchmarks.Benchmark_PointLightAndProfileOperations` (4096 calls per
round, 9 rounds). Setters and what they cost the next frame: `SettingChangeBenchmarks.Benchmark_SettersAndTheirNextFrame`
(1024 point + 1024 spot lights, a third of the point lights with a Model profile, a third with a two-color one, half the
spot lights with a Spot Light Profile; 256 x 256 camera). Run them with `-testFilter LightStoreBenchmarks` /
`SettingChangeBenchmarks` and `FULUMA_BENCHMARK=1` (no `-nographics`).

### Store calls

| Call (mean ns) | Point lights | Spot lights (same run) |
|---|---:|---:|
| `AddPointLight` / `AddSpotLight` (static) | 80 | 130 |
| `SetPointLight` / `SetSpotLight` (static / dynamic) | 63 / 61 | 89-130 / 90 |
| `SetPointLightPosition` / `SetSpotLightPlacement` | 53 | 102 |
| `SetPointLightPositions` / `SetSpotLightPlacements` (batched, per light) | 10 | 12 |
| `Remove` (static, random order) | 91 | 82 |
| `Remove` after the frame's upload (queued) + its flush at the next upload, per light | 83 + 49 | 84 + 51 |
| `AddPointLight` / `AddSpotLight` (dynamic) | 259 | 331 |
| `Remove` (dynamic, random order) | 845 | 781 |
| `ClearPointLights`, per light (static / dynamic) | ~0 / 98 | |
| `SetClipBoxes` (1 / 4 boxes) | 56 / 125 | 57 / 130 |

Point lights cost less than spot lights everywhere a spot light packs a direction or reshapes its culling data (no
kernel for the cone); dynamic removal is the `TransformAccessArray` swap-back as for spot lights. Queued removals (new
in this release) cost what immediate ones do, plus ~50 ns per light at the next upload.

| Profile call | ns |
|---|---:|
| `SetProfile`, a profile the store holds (spot / point) | 95 / 102 |
| `SetProfile`, the light's own profile again | 65 |
| `SetProfile(null)` | 76 |
| `SetProfile`, a profile new to the store (takes a slot, map insert) | 238 |
| `SetProfile` after the frame's upload (queued) + its flush at the next upload, per light | 232 + 103 |
| `SetProfile(NativeArray<LightHandle>, profile)`, per light (4096) | 63 |
| `ReplaceProfile` to a profile not in the store (per call, whatever the light count) | 300 |
| `ReplaceProfile` to a profile the store holds, 4096 lights (per call) | 237 600 (58 per light) |
| `TryGetProfile` | 37 |
| `Remove` of a profiled static spot light | 82 (as unprofiled) |

### Setters and the next frame

Call: the setter alone (component rows: per component). Extra: the frame right after the change (`Camera.Render` plus a
1-pixel readback, so GPU work counts) minus a frame without a change just before it, median of 15 runs; "first" is the
very first change, before any table, slice or variant it needs exists. Three runs agreed within ~0.3 ms except where
noted; the component rows carry 1024 Unity `Light`s, so their frames are noisy (p10 / p90 about ±1 ms).

| Setter | Call µs | Extra ms | First ms |
|---|---:|---:|---:|
| `FakePointLight.Data` (1024 components) | 0.10 | 0.05-0.25 | 0.2 |
| `FakeLightComponent.Profile`, point / spot (1024, between held profiles) | 0.20 | 0.2-0.3 | 1.5-2.4 |
| Linked point `Light.range` (1024) + `PollAll` | 0.67 | 0.06-0.13 | 0.5 |
| `LinkedFakeLight` on a point `Light` enabled / disabled (1024) | 0.84-0.98 | ~0 | 0.8 |
| `FakePointLight` enabled / disabled (1024) | 0.56-0.61 | 0.05-0.3 | 0.5 |
| `LightProfile.Anisotropy` (a new value: rebake) | 0.5 | 0.2-0.3 | 1.1 |
| `LightProfile.Source`, `RadialProfile`, `MarkChanged` (rebake) | 0.4-0.5 | 0.2-0.3 | 0.3-0.5 |
| `LightProfile.ColorBlend` (colored slice rebake) | 0.5 | 0.33-0.39 | 0.6 |
| `LightProfile.ColorMode` | 0.4 | 0.0-0.12 | 0.4 |
| `LightProfile.CoreColor` / `EdgeColor` (no rebake) | 0.4-0.5 | ~0.05 | ~0 |
| `SpotLightProfile.AngularProfile` (refits the profile's rows) | 0.5-0.8 | 0.29 (was 4.9) | 0.34 (was 5.0) |
| `UsePointLightLookupTable` | 5.8-6.5 | 0.05-0.14 | 1.4 |
| `UsePointLightProfiles` / `UseSpotLightProfiles` | 2-6 | 0.1-0.4 | 0.3 / 2.6 |
| `UsePointLightProfileColors`, `UseSpotLightLookupTable`, `UseSpotLightProfileColors` | 1.6-1.8 | ~0 | ~0.2 |
| `UsePointLightLods` (rebuilds the passes; without test holder tracing, 2026-12-05) | 4.5 | 1.16 (was 4.3, 8.6-8.9) | 6.9 |
| `PointLightDescriptor` (rebuilds the passes; likewise) | 4.3 | 0.86 (was 4.3) | 1.5 |
| `LookupTableRows`, `LookupTableAccuracy` (switching back: the other table is kept) | 6-8 | ~0 | 0.02-0.07 |
| `LookupTableBaking`, `LookupTableReleaseDelay`, `LookupTableStrategy` | 5.5-7.5 | ~0 | 0.01-0.18 |
| `MaxPointLights` | 0.4-0.7 | ~0 | 0.07 |
| `ReleaseUnusedLookupSlices` | 0.3 | ~0 | ~0 |
| Inspector edit: Light Intensity (applied in place; measured 2026-12-05) | 88 | 0.03 | 0.10 |
| Inspector edit: Large Light Screen Size (applied in place since 2026-12-05) | 87 | 0.01 | 0.10 |
| Inspector edit: GPU Buffer Type (rebuilds the passes; without test holder tracing) | 653 | 0.31 | 0.43 |

- Every call is cheap (feature setters 1-8 µs: they re-describe the table to both passes; components under 1 µs). The
  work lands in the next frame.
- Rebakes on the RTX 3060 (GPU compute) cost 0.2-0.4 ms per changed slice, 1.1 ms the first time; colors rebake nothing.
- **Fixed: three setters cost milliseconds every time** (`UsePointLightLods` 8.7 ms, `PointLightDescriptor` 3.8 ms,
  `SpotLightProfile.AngularProfile` 4.9 ms). One cause: `SpotLightProfileFit.SampleAngularMean` (256 x 256
  interpolations) ran as plain C# on the main thread, 4.8 ms per spot light profile, at every angular profile edit
  (every frame while its curve is dragged) and for every spot profile in use when a spot pass is new (any pass rebuild:
  10 profiles would have cost ~50 ms). Now a Burst kernel (`SampleAngularMeanKernel`, direct call): 0.046 ms, the
  scalar Burst loop's values bit for bit (within 4.5e-7 of the managed loop; the texture stores halves). Details in
  `CullingAssembly.md`, "Burst review, December 2026".
- **What a pass rebuild costs** (any setter that rebuilds the passes; `RebuildCostBenchmarks`, 2026-12-05, i5-11400F,
  RTX 3060): `Create()` **0.43 ms** at full resolution, 0.51 ms with a light buffer, then 0.3-0.8 ms more on the next
  frame (material copies, first culling, profile rows). Of the call: spot pass constructor 0.34 ms, of which the spot
  proxy LODs 0.28 ms (`SpotLightProxyMeshBuilder.CreateLods`, the shape fit of up to 8 LODs); point pass 0.06-0.08 ms
  (its LODs 0.013 ms); light buffer pass 0.007-0.014 ms; materials 15-20 µs each; cullers, keywords, capabilities,
  `FindRendererData`, `ApplyScattering` a few µs; disposing a pass 12-18 µs.
  **The 2.1-2.7 ms measured before were the test assembly's own cost:** `MirrorHolderTracing` turns on
  `LightGpuMirror.TraceHoldersForTests` for every test, and each pass then records its creation stack
  (`new StackTrace(2, false).ToString()`, ~0.72 ms per pass) for leak reports. Benchmarks now turn it off
  (`SettingChangeBenchmarks`, `RebuildCostBenchmarks`); the setter rows above measured with it said "rebuilds" at
  2-4 ms extra too. **Proxy mesh reuse (2026-12-05):** a rebuild takes the replaced pass's proxy mesh when it comes
  from the same source (`ProxyLodsKey`: the descriptor's `UnityObjectId` (EntityId, instance ID before 6000.3), a hash
  of its LODs, the LOD count), so `Create()` is now **0.11 ms** at full resolution and 0.17 ms with a light buffer; an
  Inspector edit that rebuilds 0.31 ms (was 0.65).
- **Where a spot proxy build goes** (`RebuildCostBenchmarks.Benchmark_SpotProxyMeshBreakdown`, built-in LODs: 3 LODs,
  107 vertices, 164 cap faces): `CreateLods` 296-301 µs = MeshGen cone + cap generation 1 µs, the Mesh object 4-7 µs,
  and `SpotLightProxyLodJob` (proxy space + the shape fit: 181 probed outer angles, every cap vertex mapped and every
  cap face tested per probe, in double) 276 µs. The job is performance-tuned (marked), so instead
  `SpotLightProxyLodCache` (2026-12-05; static native pools, entries matched by their exact band resolutions, at most 64
  band sets, released on code reload) keeps every LOD built: proxy-space vertices, local indices, fitted shape. A LOD
  seen before is copied: `CreateLods` **7.8 µs** cached. It covers what the mesh handover doesn't: a descriptor or LOD
  flag change back to bands built before, an asset edit that keeps some LODs, the first build after a rebuild cleared
  nothing. Point proxies (13 µs, no fit) aren't cached.
- **Inspector edit applied in place** (`OnValidate` timed with `Stopwatch.GetTimestamp`, 2026-12-05): 4-25 µs
  (sanitize, capture, MemCmp compare, apply); the rest of the ~87 µs per edit is Unity's SerializedObject round trip.
- The first use of a variant or a profile's slices shows in "first" (1.4-2.6 ms for a new variant, a first slice).
- **Inspector edits (2026-12-05):** `OnValidate` used to call `Create()` for every Inspector edit, so any field cost a
  pass rebuild (0.65 ms per edit plus 0.3 ms on the next frame, every frame while a field is dragged; 2.7 ms in the
  tests, see the holder tracing above). It now diffs the edit against the settings the passes were built with
  (`FulumaRenderFeatureSettings`) and rebuilds only for the settings whose setters rebuild; the rest are applied in
  place: 87 µs per edit (mostly Unity's SerializedObject round trip), nothing measurable on the next frame. Tests:
  `Feature_InspectorEdit_RebuildsOnlyForSettingsThatShapeThePasses`. Light Buffer Lights, Upsample and Large Light
  Screen Size apply in place too (setters and Inspector): the size is a culling threshold, the upsample the
  composite's pass plus the downsample's `_FULUMA_CHECKERBOARD` keyword, and the lights make both light passes
  recompute their full-resolution depth source (`ILightBufferClient.OnLightBufferLightsChanged`); each draws what a
  rebuild draws (`Feature_LightBufferSetters_KeepThePasses_AndDrawLikeARebuild`). Scene Depth and the shaders apply
  in place too (2026-12-05): Scene Depth sets the materials' `_DEPTH_NONE` / `_DEPTH_LOW_RES` and outside ZTest, the
  full-resolution depth source, the light buffer's upsample and early pass; a shader swaps into the holder materials
  and their copies (`Material.shader`: properties and keyword states kept by name; nothing destroyed, as this runs in
  `OnValidate` too), then the feature applies every material setting again
  (`Feature_SceneDepthAndShaderSetters_KeepThePasses_AndDrawLikeARebuild`: identical to a rebuild). The LOD flags too
  (2026-12-05): the passes always build every LOD of the descriptor into the mesh and fixed 8-slot per-LOD arrays
  (`_builtLodCount`), and `SetLods` picks all of them or LOD0 for culling, drawing and the quality mask. Still
  rebuilding: store, descriptors, GPU Buffer Type, a scale crossing 1, a shader given to a pass built without one
  (Culling Backend and Culling Shader no longer: only CPU culling exists).

## Plan

### Needs public API changes

1. **Batched calls** next to the single ones (like `SetSpotLightPlacements`, 7 ns per light): `AddSpotLights`,
   `RemoveSpotLights`, `SetSpotLights`, `AddClipBoxes`, `SetClipBoxPlacements`, one Burst job each. For dynamic items, a
   batch also lets the `TransformAccessArray` be rebuilt once when most of it changes.
2. **Fewer parallel lists per light** (transforms, lights, culling spheres, culling data, clip box references, plus
   their dirty ranges) is internal, but saves only tens of ns; worth it as part of the deferred design, not alone.

### Later: deferred changes (the direction for the architecture)

Calls record a command instead of changing the pools, and one Burst pass applies all of them at the latest point
(the mirror's upload in `beginContextRendering`, before culling):

- **Record** (main thread, tens of ns): allocate the handle at once (slot + epoch, so the caller gets a usable handle),
  append `{ op, handle, payload }` to a per-store command list. No packing, no job `Complete()`, no list growth per call.
- **Apply** (once per frame): validate (dead or foreign handles, removed-then-set, add-then-remove in the same frame),
  pack, write the pools and dirty ranges, rebuild the `TransformAccessArray` once. Errors go out as error codes
  (Burst can't throw with messages) and are logged after the job.
- **Reads** (`Contains`, `TryGetClipBoxes`, counts) must see pending commands, or be documented as reflecting the last
  applied state; `Contains` can stay exact through the slot allocator.
- **Validation moves**: today every call checks and throws immediately (capacity, null `Transform`, dead handles).
  Deferred, only the cheap checks stay at the call; the rest becomes apply-time reporting. This is the refactor to plan
  with tests for each ordering case.
- Opens the way to recording from other threads (one command list per thread, merged at apply), which the docs
  currently rule out.
