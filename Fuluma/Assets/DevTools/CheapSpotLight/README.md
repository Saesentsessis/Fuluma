# Cheap spot light prototypes (dev project only)

Investigation of a one-sample spot light shader, written up in `docs/dev/CheapSpotLight.md`. Nothing here ships.

- `FulumaSpotLightCheap.shader` (`Hidden/Fuluma/Dev/SpotLightCheap`): the package's spot light shader with its fragment
  program replaced. A global keyword picks the prototype (none = the package's own fragment program):
  `FULUMA_CHEAP_ONE_SEGMENT`, `FULUMA_CHEAP_ONE_SAMPLE`, `FULUMA_CHEAP_ONE_SAMPLE_ENDS`, `FULUMA_CHEAP_PROXY_ENDS`,
  `FULUMA_CHEAP_LEAN`, `FULUMA_CHEAP_MIXED`, `FULUMA_CHEAP_FLOOR`. Descriptions at the top of
  `FulumaSpotLightCheapForwardPass.hlsl`. Every prototype discards pixels whose glow is exactly 0 (the
  exact discard the user kept, 2026-11-30); the threshold and early-bound discards were measured and removed.
- `Editor/CheapSpotLightDump.cs`: Tools > Fuluma > Dev > Dump Cheap Spot Light Prototypes, or batch mode
  `-executeMethod Saesentsessis.Fuluma.Editor.Tools.CheapSpotLightDump.DumpFromCommandLine -fulumaShaderDumpDir <dir>`.
  Then `fxc -dumpbin` and `docs/dev/Scripts/dxbc_cost.py` as in `docs/dev/ShaderInspection.md`.
- `CheapSpotLightPrototypeTests.cs.txt`: the render test used for the accuracy and GPU numbers (brute force per pixel,
  contact sheet, 1024² benchmarks). It needs the package test assembly's internals (`RenderScene`): to rerun it, copy
  it to `Assets/root/Tests/Editor/CheapSpotLightPrototypeTests.cs`, run
  `-runTests -testPlatform EditMode -assemblyNames Saesentsessis.Fuluma.Editor.Tests -testFilter CheapSpotLightPrototypeTests`
  (with a GPU; `FULUMA_BENCHMARK=1` for the timings, `FULUMA_TEST_IMAGE_DIR` for the sheet), then delete the copy.
  The test swaps the feature's spot light shader and restores it.
- `Resources/FulumaCheapSpotLightPrototype.mat`: references the prototype shader so player builds of the dev project
  include it (only the `shader_feature` "off" variants of clip boxes, wide cones and the light model). **Every player
  build of the dev project carries it while it exists**; delete it (or this folder) when the investigation ends.
- Phones: the stress test's `-fulumaCheapPrototype <keyword>` switch (`Assets/Profiling/SpotLightStressTest.cs`) swaps the
  feature's spot light shader for the prototype at start. `Builds/Profiling/cheap_matrix.sh <rounds> [label]` (git-ignored)
  runs base / lean / mixed / floor at full resolution and through the 0.5 light buffer; summarize with
  `feature_summary.py <model> <label>`.
