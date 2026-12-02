# Archived point light Fast table (a smaller lookup table for Fast LODs)

Not part of the package (`Assets/root`): kept for reference only. `PointLightFastTable.patch.txt` applies to commit
`85bdbec` (`git apply` from the repository root); `fast_matrix.sh.txt` is the phone script that measured it.

## What it was (prototype, 2026-12-02, the user's idea)

Point LODs regained their Quality: Accurate LODs read the full chord table, Fast LODs a second, smaller table array baked
alongside it with the same slices, at **Point Light Fast Table Scale** (feature slider, 0.0625 to 1, default 0.5) of the
rows and columns, never below 8 rows. No shader variant: Fast materials (copies per quality and clip class, as before the
table-only change) bound the other array and its addressing. The second table existed only while some LOD was Fast and
the scale rounded below the full size (else Fast LODs read the full table). Both GPU bake paths (RenderGraph and
Compatibility) baked both tables. Stress switch `-fulumaPointLutFastScale`.

## Why it was dropped

No measurable gain on either phone. 1024 point lights (465 drawn: 128 at LOD 0, 337 at LOD 1), 300 occluders,
Henyey-Greenstein g 0.8, compute bake, Vulkan, Mali GPU active cycles per frame, two rounds, thermal status 0:

| Configuration | Xiaomi 15C (Mali-G52) | Xiaomi 11T (Mali-G77) |
|---|---|---|
| Every LOD Accurate, 128 rows | 53.77 M (round 1 recorded no frames) | 17.33 / 17.28 M |
| Fast from LOD 1, half size (64 rows) | 54.05 / 54.04 M | 17.38 / 17.41 M |
| Every LOD Fast, half size | 53.27 / 54.28 M | 17.35 / 17.35 M |
| Every LOD Fast, quarter size (32 rows) | 53.85 / 53.25 M | 17.36 / 17.34 M |
| Every LOD Accurate, 64-row table | 54.06 / 54.00 M | 17.34 / 17.43 M |

A bilinear fetch costs the same whatever the texture's size; a smaller table helps only when fetches miss the cache, and
a 128 x 256 RG16F slice (128 KB) stays resident. Untested: many slices drawn at once, or 512-row tables (2 MB per slice).
The accuracy cost is real: g 0.8, camera inside a light, worst pixel 1.0% at half size and 4.0% at quarter size (0.2%
with the full table).

A Fast mode that saves something has to remove work instead: for example a 1D table of the whole-chord glow by the ray's
distance from the lamp, one fetch for rays that cross the sphere uncut (camera outside, no geometry, no clip boxes).
Not measured.
