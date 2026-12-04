# Archived point light table column layouts (angle and log)

Not part of the package (`Assets/root`): kept for reference only. `PointLightColumnLayouts.patch.txt` brings both
layouts back on top of the commit that archived them (`git apply` from the repository root): the enum values
(`FastAngleColumns`, `LogChordColumns`, `SqrtChordColumns` as before, at 0, 2 and 3), their bake jobs
(`PointLightAngleColumnsBakeJob`, `PointLightLogColumnsBakeJob`), shader paths and keywords
(`_FULUMA_LOG_CHORD_COLUMNS`, `_FULUMA_SQRT_CHORD_COLUMNS`), GPU bake branches, the stripping group's four values and
their tests. The commit before the archive (`dc326c7`) has all four layouts in place.

## What they were

The point light lookup table's columns, x from -1 to 1, with u = s / H the position along the ray in lamp-padded units
and u_b the sphere's edge along it:

- **Fast Angle Columns** (the first layout, the default until 2026-12-02): x = tan(phi / 2), the same for every row; the
  shader needed no transcendental per ray (`sinPhi / (1 + cosPhi)`).
- **Log Chord Columns** (prototype, 2026-12-02): each row along its own chord, x = sign(u) log(1 + |u| / k) /
  log(1 + u_b / k), k = 0.25: the asinh layout's shape without its square root.

## Why they were dropped

The user (2026-12-02), after seeing Sqrt Chord Columns in the Editor: "sqrt looks spectacular, no artifacts
whatsoever"; keep sqrt (the default) and asinh (Accurate).

- The angle columns crowd the outer half of rays passing near the lamp into 2-3 columns: rings with a camera inside a
  light looking away from the lamp (128 rows, camera at 0.8 of the range: 90% off; 32 rows: 458%) and on surfaces inside
  a light between the camera and the lamp (91%). They also cost more than sqrt: point fragment 89 DXBC instructions vs
  84, phones 54.6 vs 53.9 M cycles (Mali-G52) and 17.33 vs 16.94 M (Mali-G77).
- The log columns are as accurate as asinh at 128 rows but worse at 32 (looking away 34.8% vs asinh 34.4% and sqrt 7.7%;
  surfaces inside a light 34.8% vs 11.2% and 9.0%), and cost more than sqrt (93 instructions; 57.8 and 17.93 M cycles).

Full numbers: `docs/dev/LookupTextures.md`, "Per-row chord columns without asinh".
