# Archived composite merge experiment (RenderGraph light buffer)

Not part of the package (`Assets/root`): kept for reference only. It was branch
`dev/urp_compatibility_mode_composite_merge`, commit `5ba5116` on top of `f791826`; the branch was deleted on 2026-11-30.

`CompositeMerge.patch.txt` is that commit (`git format-patch`, message included). It re-applies on `dev/main` as of
`6a3a85c`: `git apply Fuluma/Assets/Archive/CompositeMerge/CompositeMerge.patch.txt` (or `git am` to keep the message).
It changes four files in `Runtime/Rendering/URP/`, all RenderGraph only:

| File | Change |
|---|---|
| `FulumaSpotLightRenderPass.RenderGraph.cs` | `LightBufferDepthSource` reads URP's `_CameraDepthTexture` whenever URP makes it anyway (`NeedsCameraDepthTexture`: MSAA, or LargeOnly without a depth input attachment), else the camera's depth attachment. The depth-aware composite then keeps the camera's depth attached read-only, like the bilinear one. |
| `DownsampledLightBuffer.RenderGraph.cs`, `FulumaSpotLightRenderPass.cs`, `LightBufferLights.cs` | Doc comments only. |

## What it did

RenderGraph can't merge a pass into one that sampled its target (`PassBreakReason.NextPassTargetsTexture` in Core
17.0). Reading URP's copy instead of the attachment leaves the attachment free, so the composite merges with the next
pass rendering into the camera's color and depth. RenderDoc (6000.0 Vulkan): URP's transparents followed the composite
as `vkCmdNextSubpass` instead of a new render pass reloading color and depth. Suite 268/0 on 2022.3, 6000.0 (both
modes) and 6000.7.

## Why it wasn't merged (user, 2026-11-25)

- Phones, LargeOnly: the extra screen of pixels was gone (11T 19.62 M → 17.02 M, 15C 8.89 M → 7.72 M, matching the
  Compatibility path), but GPU cycles didn't change (11T 10.40 M → 10.39 M, 15C 47.72 M → 47.84 M). The reload only
  moved, and it is cheap on Mali.
- Trade-off: depth written after URP's copy (another feature's geometry between the copy and Fuluma's pass) no longer
  reaches the light buffer.

Details: `docs/dev/CompatibilityPath.md`, "Cost on phones".
