# Archived record layout L3 (constant-buffer path)

Not part of the package (`Assets/root`): kept for reference only. The C# files carry a `.txt` extension so they don't
compile, and nothing includes the `.hlsl`.

`RecordLayoutL3.patch.txt` re-applies the whole change on top of commit `d6adcd0` (branch `dev/gles_3_x_support`):
`git apply Fuluma/Assets/Archive/RecordLayoutL3/RecordLayoutL3.patch.txt`. The other files are the changed files as they
were with L3:

| File | Role in L3 |
|---|---|
| `SpotLightRecords.cs.txt` | The layout: rows per clip class, blocks, light and block rows, reading and writing a light's references in a block's row. |
| `SpotLightCuller.cs.txt` | `LayOutRecords` per slot and clip class (`_classLayout`, compact start, count, first row, class); `RecordRow` returns a block's row. |
| `SpotLightRecordGatherJob.cs.txt` | Writes each light's two rows; the batch holding a block's first light writes the block's references row. |
| `SpotLightClipBoxTableJob.cs.txt` | Rewrites references to table indices block by block. |
| `FulumaSpotLightRenderPass.cs.txt` | `DrawLightWindows` counts whole blocks per window. |
| `FulumaSpotLightStorage_L3.hlsl` | `FulumaLoadDrawLight` finds a light's rows from its instance index and block; `FulumaBlockReferences`. |

## What L3 was

Design: `docs/dev/GpuBufferTypes.md`, section 4a. L1 (kept) gives each light 2 rows without clip boxes and 3 with them
(transform, light data, references + 8 B padding). L3 kept 2 rows per light and packed the box references per clip
class into a shared row per block of lights: 16 bits for one box (8 lights per block), 32 for the two-box classes (4),
64 for the general class (2). A block is its references row, then its lights; draws start at a block, so the shader
needs only the instance index. More lights per window: 64 KB holds 1820 two-box lights instead of 1365, 16 KB 481 /
455 / 409 (one box / two boxes / general) instead of 341.

## Why it was dropped (user, 2026-11-30)

Measured on 2026-11-30 against L1, OpenGL ES players of the same commit, frozen lights, 1024 lights (433 drawn) or 4096
(1759 drawn), full resolution, MSAA off, 3 interleaved rounds, medians:

| Configuration | 15C cycles L1 → L3 | 11T cycles L1 → L3 | 11T gather + upload L1 → L3 | 15C gather + upload L1 → L3 |
|---|---|---|---|---|
| no boxes | 40.0 → 40.0 M | 9.45 → 9.46 M | 0.077 → 0.080 ms | 0.13 → 0.13 ms |
| one box (rooms) | 40.5 → 40.4 M | 9.37 → 9.32 M | 0.101 → 0.114 ms | 0.18 → 0.24 ms |
| keep − subtract | 43.2 → 43.4 M | 9.64 → 9.67 M | 0.094 → 0.115 ms | 0.19 → 0.20 ms |
| two keeps | 48.9 → 48.9 M | 10.7 → 10.7 M | 0.105 → 0.125 ms | 0.20 → 0.18 ms |
| two subtracts | 54.6 → 54.8 M | 11.5 → 11.5 M | 0.108 → 0.112 ms | 0.18 → 0.20 ms |
| general (three boxes) | 67.3 → 67.3 M | 13.5 → 13.5 M | 0.117 → 0.107 ms | 0.16 → 0.14 ms |
| keep − subtract, 1759 drawn | 217 → 201 M | 41.1 → 41.1 M | 0.187 → 0.215 ms | 0.28 → 0.38 ms |
| general, 1759 drawn | 347 → 348 M | 60.7 → 60.7 M | 0.171 → 0.204 ms | 0.24 → 0.35 ms |

- GPU: no difference (the 11T within 0.5 % everywhere; the 15C's one −7 % is within that configuration's spread between
  rounds on both layouts).
- Draw loop CPU: no difference beyond noise.
- Record gather and upload: L3 slightly slower (+0.01–0.03 ms on the 11T, up to +0.1 ms on the 15C at 1759 lights):
  assembling each block's references row costs more than uploading fewer bytes saves.
- The capacity gain only means fewer draws on devices limited to 16 KB windows, or with more visible clip lights than
  a window holds; both phones bind 64 KB. Not worth the extra layout complexity.

Fuluma's suite passed with L3 on 6000.7 (325 tests, the constant-path render tests with both window sizes included).
Scripts (outside the repository): `l3_matrix.sh` / `l3_summary.py` in the session scratchpad; logs in
`Builds/Profiling/Captures/Android/<model>/l3_*`.
