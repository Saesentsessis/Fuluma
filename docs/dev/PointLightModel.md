# Point light model: integrating along the view ray

Study of 2026-11-30, before any point light shader exists. Scripts: `docs/dev/Scripts/PointLight/point_light_model.py`
(schemes against a brute-force reference) and `sphere_proxies.py` (proxy meshes, see the end).

## The integral

A point light uses the spot light's distance falloff and scattering settings without the angular falloff (decided with
the user: the feature's Scattering settings are shared for now). Along the part of the view ray inside the light's
sphere (range r = 1 below):

    I = integral of window(d)^2 / (d^2 + e^2) * phase(cos) ds,  window = 1 - d^2 / r^2,  e = 0.02 r (lamp size)

With h the line's distance from the lamp, H^2 = h^2 + e^2 and s = H tan(phi) (the airlight angle, as in the spot
shader), ds / (d^2 + e^2) = dphi / H exactly, so only the window and the phase stay in the integrand. Henyey-Greenstein
needs no light direction: its angle is between the lamp-to-sample direction and the reversed ray, cos = -s / d (the spot
shader computes it the same way and never uses the cone's axis).

## Isotropic: exact in closed form

With t = tan(phi), d^2 = h^2 + H^2 t^2 and window = A - B t^2 (A = 1 - h^2/r^2, B = H^2/r^2), so

    I = (1 / H) [ (A + B)^2 dphi - (2AB + B^2) dt + B^2 dt^3 / 3 ],  dt^3 = dt (t1^2 + t1 t0 + t0^2)

from the ray's two ends (t0, t1; dphi from one `atan2`, as the spot shader gets its segment widths). No samples, no
`tan` per sample. URP's falloff (`_FULUMA_FALLOFF_UNITY`, window (1 - (d^2/r^2)^2)^2) is a degree-8 polynomial in t and
integrates the same way (recurrence J_k = (t1^(2k-1) - t0^(2k-1)) / (2k-1) - J_(k-1), J_0 = dphi).

Float32 accuracy (the script evaluates both in float32 against float64): at most 0.0003% over 80,000 random rays, and
1e-7 relative for chords passing 1e-4 r from a point lamp (`_FULUMA_POINT_LAMP`, e = 0). Unlike the spot light's
penumbra antiderivative (catastrophic cancellation, rejected), the small terms here are ~H relative to the dominant one,
so their cancellation never matters.

So for the isotropic phase **Accurate and Fast are the same thing**: the exact value is cheaper than one Gauss-Legendre
segment.

## Henyey-Greenstein: quadrature

The phase peaks at the end of the chord nearer the camera when looking toward the lamp (c -> 1), with a height of
(1 + g) / (1 - g)^2 over isotropic. Mean / 99th-percentile relative error against the reference, over rays whose value
is at least 1% of the scene's largest (scenes: camera 4 r away, 1.2 r away, inside the sphere, and 4 r away with the
scene depth cutting each ray):

| g | scene | GL3, 1 segment | GL3, split at the closest point | GL5, 1 segment | exact + GL3 split deviation | exact + GL5 deviation |
|---|---|---|---|---|---|---|
| 0.3 | far | 3.7 / 7.8% | 0.9 / 3.1% | 0.7 / 2.5% | **0.3 / 1.0%** | **0.2 / 0.9%** |
| 0.3 | inside | 1.4 / 3.6% | 0.3 / 1.3% | 0.2 / 1.0% | 0.2 / 0.3% | 0.1 / 0.2% |
| 0.3 | depth | 2.6 / 7.6% | 0.8 / 2.9% | 0.5 / 2.2% | 0.5 / 1.7% | 0.3 / 1.1% |
| 0.6 | far | 21 / 23% | 6.1 / 10% | 2.6 / 6.7% | 5.5 / 8.6% | **2.4 / 5.6%** |
| 0.6 | inside | 3.6 / 9.3% | 1.5 / 4.0% | 0.9 / 2.5% | 1.1 / 3.0% | 0.8 / 1.8% |
| 0.6 | depth | 12 / 23% | 3.0 / 10% | 1.3 / 6.3% | 2.9 / 9.2% | 1.1 / 5.5% |
| 0.8 | far | 10 / 19% | 22 / 25% | 19 / 24% | 21 / 24% | 19 / 23% |
| 0.8 | inside | 17 / 25% | 1.7 / 8.4% | 2.9 / 8.6% | 0.9 / 8.1% | 2.5 / 8.3% |
| 0.9 | far | 49 / 57% | 4.4 / 11% | 15 / 20% | 3.9 / 11% | 15 / 19% |
| 0.9 | inside | 53 / 61% | 16 / 21% | 8.9 / 12% | 17 / 22% | 9.5 / 12% |

- "exact + deviation" is a control variate: the closed-form isotropic value plus the samples' estimate of
  window^2 (phase - 1). The samples then only carry the phase's deviation from isotropic, so at small g the error shrinks
  with it; at g >= 0.6 it barely helps.
- One 3-point segment over the chord (what the spot light does per penumbra segment) is not enough for a point light:
  its chord spans up to pi in phi when the ray passes the lamp, while a spot light's segments are shorter.
- Splitting at the closest point (6 samples, two `atan2`) and one 5-point segment (5 samples, one segment) cost about
  the same; 5 points is better at g = 0.6 and needs no branch for the split.
- From g = 0.8 every 3-6 sample rule stays ~20-25% off from outside: the peak is too narrow. Fixing that needs a
  substitution that flattens the phase (future work if users want strong forward scattering). The spot light has the
  same limit, milder (11-14% at g 0.8).

## Fast with Henyey-Greenstein

One phase sample at the chord's midpoint is 12-25% off at g = 0.3 and 50-77% at g = 0.6 (the closed-form window removes
the window's error, not the phase's). Schlick's phase averaged in closed form over the chord, times the closed-form
window (separable): 6.5% at g = 0.3 from far away but 25% mean / 84% p99 with depth cuts and from inside, 30% at g = 0.6.
Neither is usable; "exact + GL3 one-segment deviation" (3 samples) is the cheapest decent HG estimate: 2 / 3.3% at
g = 0.3, 18% at g = 0.6.

## Decision (user, 2026-11-30)

| Phase | Accurate | Fast |
|---|---|---|
| Isotropic (default) | closed form | the same closed form |
| Henyey-Greenstein | closed form + 5-point deviation (one segment) | closed form + 3-point deviation (one segment) |

Accepted as proposed. The open question from the user (one segment or a split at the closest point) is answered by the table: for the same
sample count, one 5-point segment is as good or better up to g = 0.6, and neither holds above 0.8.

## Proxy meshes (for reference)

`sphere_proxies.py` compares banded spheres (MeshGen 0.3.0's half sphere and its reflection) with octahedron spheres
by inflation (the scale for the flat faces to enclose the sphere) and screen coverage: the octahedron is tighter from 38
vertices on (resolution 2: 1.085 vs banded 12,8,4 1.119; resolution 3, 66 vertices: 1.048); banded spheres fill its
vertex-count gaps (8,6,4: 30 vertices, 1.146). Implemented as `PointLightProxyArrayDescriptor` (per-LOD mesh choice,
inflation baked into the mesh).
