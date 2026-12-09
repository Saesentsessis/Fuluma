# Technical Deep Dive

How Fuluma works under the hood, explained conceptually, together with why it is built this way and what was tried
and rejected along the way. Formulas appear only where a lookup table's layout needs them (section 6); the costs
quoted come from the package's own measurements (see [Performance](Performance.md)).

## 1. The Light Model and the Integral

A fake spot light is a cone of light-scattering air. Looking through it, a pixel receives the light scattered toward
the camera at every point along its view ray inside the cone, up to where the ray hits scene geometry. Fuluma
computes that sum, the in-scattering integral, for every pixel the light covers.

The light at each point of the cone is shaped by two things:

- **Distance from the apex.** Brightness falls off with the inverse square of the distance, like a real light, and
  is smoothly forced to zero at the light's range, so the volume ends without a hard edge. Very close to the apex the
  falloff is softened slightly, so the glow doesn't become infinitely bright.
- **Angle from the axis.** Inside the inner angle the light is at full strength; between the inner and the outer
  angle it fades smoothly to zero (the penumbra); outside the outer angle there is none.

A fake point light is the same air around a lamp without the angle term: a sphere of the light's range. Its integral
comes from a pre-integrated lookup table rather than a quadrature, or optionally, without a profile, from a closed form
(section 6).

**Why analytical instead of raymarching.** A raymarcher samples the integral at many steps along every ray, per
light, so its cost grows with covered pixels, step count and overlapping lights, and it needs noise and denoising to
hide its banding. Fuluma instead finds exactly where each view ray enters and leaves the cone (and its rounded cap,
and the scene depth) and integrates the glow over that interval in closed steps: the ray is split where it crosses
the inner cone into at most three segments, and each segment is integrated with a three-point Gauss-Legendre
quadrature over the angle at which each point of the segment is seen from the light's apex. A handful of
evaluations per pixel replace dozens of raymarch steps, with no noise and nothing to blur. Rendered results match a
brute-force numerical integral within about 1-2%.

**What was tried and rejected.**

- *A closed-form answer for the penumbra.* The exact antiderivative exists, but evaluating it in 32-bit floats loses
  most of its digits to cancellation; the quadrature is both stable and cheap.
- *One angular sample per segment.* Cheaper, but it leaves visible seams where segments meet.
- *Trigonometry-free sample placement.* About 2% faster, but less accurate; archived in the development project.
- *Half precision* for the angular falloff, the intersections or depth: the angular falloff multiplies its input's
  error by up to thousands for narrow penumbras, so these stay in full precision.

**Very wide cones.** Past an outer half-angle of about 80 degrees, the standard way of intersecting a ray with a cone
subtracts two nearly equal large numbers and loses precision near the axis, which shows as holes and speckles. The
optional **Wide Cone Precision** fidelity feature switches to a rearranged form without that cancellation, for a few
percent of GPU time; it is off by default because most cones never need it.

## 2. Proxy Meshes, Passes and Culling

**Proxy meshes.** The GPU needs geometry to know which pixels a light may cover, so each light is drawn as a proxy:
a cone with a rounded cap, generated once per LOD. A proxy with few vertices is a polygon, not a circle, so the
vertex shader widens it just enough that it always encloses the true cone, and the pixel shader then computes the
exact glow, discarding the pixels that miss the volume. Coarser LODs therefore cost fewer vertices but cover more
pixels that do nothing; the LOD is picked per light from its size on screen, so large lights get tight proxies and
distant ones cheap proxies. Point lights are drawn as spheres (an octahedron-based or banded mesh per LOD). A sphere
has the same shape for every light, so each LOD's mesh is scaled once, when it is built, just enough that its flat
faces enclose the sphere; a cone's widening depends on its angle, so spot lights get theirs per light in the vertex
shader.

**Two passes.** When the camera is outside a light's proxy, the proxy's front faces are drawn with the depth test
on, so lights hidden behind geometry are rejected by the GPU before any shading (early depth rejection). When the
camera is inside or very near a proxy, its front faces may be behind the camera or cut by the near plane, so those
lights are drawn by their back faces with the depth test off, and the shader works out the visible part of the ray
itself. Which pass a light takes is decided per light by culling, against that light's own LOD shape: an early
version tested against a shape enclosing every LOD, and the coarsest LOD's inflation pushed nearly every light into
the slower inside pass. The **near-plane fade** belongs to the inside pass, which is why culling moves lights into it
slightly before any of their pixels could reach the fade zone; otherwise the fade would pop in at the switch.

**Culling.** Each camera's culling runs on worker threads as a Burst job, scheduled right when URP starts culling the
camera so the two overlap. Every light's bounding sphere is tested against the six frustum planes; only spheres that
straddle a plane get the exact test of the cone with its cap (a point light's sphere is its exact bound, so for point
lights the plane test is the whole test). Surviving lights are sorted into buckets by pass and
LOD (and, with Large Only, by whether they go through the light buffer), and each bucket becomes one instanced draw:
one draw per pool, pass and LOD, however many lights. With 65,536 static lights this takes well under a tenth of a
millisecond with worker threads on a desktop CPU. GPU culling is planned; until then every light is culled on the
CPU.

## 3. The Light Store and the GPU Mirror

**Pools.** A light store keeps each light type in two pools: static lights (placed from code, moved only on request)
and dynamic lights (re-read from their Transforms every frame). Each pool stores its lights densely, as parallel
arrays (packed transforms, packed light data, culling data, clip box references) at the same index, so the GPU reads
them without indirection. Removing a light moves the last light into its place, which keeps the arrays dense; the
light's handle stays valid through all of this, because it refers to a stable slot rather than to the dense index.

**Handles and epochs.** Every allocation of a store's memory gets a new, globally unique epoch, and every handle
records the epoch it was issued under. When the store is released (on a play-mode switch in the Editor, on a code
reload, or when the store goes away), the epoch changes and every old handle simply stops validating, instead of
pointing at a reused slot.

**The GPU mirror.** Each store has one GPU copy, shared by every render pass that draws it. Static data is uploaded
only where it changed: the store records, per pool, the range of indices modified since the last upload. Dynamic
transforms change every frame, so a job copies the Transforms into the store and a second job copies them straight
into a GPU buffer locked for writing, off the main thread. Those per-frame buffers rotate (three by default, see
**Dynamic Buffer Count**), so the CPU never writes a buffer the GPU may still be reading from an earlier frame.

**Jobs and safety.** Culling jobs read the pools while the main thread may want to change them, so the store tracks
every job reading it and waits for them before any change. That is why the store's API is main-thread only.

**Per-draw cost.** On phones, the CPU cost of each instanced draw was dominated by the size of its per-draw property
block, so everything that is the same for a whole camera (the buffers, the sample count) is bound on the materials
once per camera, and each draw carries only its offset and proxy shape.

## 4. The Light Buffer and Clip Boxes

**The light buffer.** The glow is smooth, so it can be shaded at a fraction of the screen resolution and upscaled
with little visible loss, except where it meets geometry. Shading into a smaller buffer needs a matching depth
buffer, so the scene depth is first reduced to the buffer's size: each low-resolution texel keeps the farthest depth
of the pixels it covers, or, for depth-aware upscaling, alternates farthest and nearest in a checkerboard so both
sides of an edge are represented. The lights are drawn into the buffer with early depth rejection against that
reduced depth, then composited onto the camera: bilinearly, or depth-aware, where texels whose depth differs from
the pixel's are weighted down so glow doesn't bleed over nearer geometry. Where all four neighbours agree in depth,
the depth-aware composite falls back to a single bilinear read.

**Tile-based GPUs.** Mobile GPUs keep the frame in on-chip tiles and lose time whenever a render pass must store
color and depth to memory and load them back. A buffer shaded after the opaques splits URP's single opaque-plus-
transparent pass. Shading it *before* the opaques, from URP's depth prepass, leaves only the composite after them,
so URP's passes stay merged; that saves 2-7% of the frame on Mali, but only when a depth prepass exists anyway. Auto
timing uses it only when the renderer's own settings already produce a prepass. It can't see prepasses that other
features add, because detecting them would need reflection into URP's internals, which the package avoids.

**Rejected: variable-rate shading.** Shading the lights at a coarser rate instead of into a buffer was measured and
was slower (22.5 ms against 16.8 ms for a half-resolution buffer in a 4K stress frame): the cost was in blending,
which coarser shading doesn't reduce.

**Clip boxes.** A clip box cuts the view ray rather than the light: transformed into the box's own space, the ray
crosses the box in one interval, found with the standard slab test. A light's Keep boxes give intervals where it may
glow, its Subtract boxes intervals where it may not; combining them leaves up to a few separate pieces of the ray
inside the cone, and each piece is integrated with the same quadrature as an unclipped ray. Boxes therefore never
darken anything behind them: they limit where light exists, they don't cast shadows.

**Clip classes.** A single shader handling any four boxes made every clipped light pay for the most general case: in
the first measurement, lights with two boxes cost over five times as much as lights without boxes on a Mali-G52 at
full resolution. Instead, culling sorts the visible lights
by what their boxes need (no boxes, one box, a room with a cut-out, two rooms, two cut-outs, three or four boxes) and
each class is drawn with a shader variant specialized for it. Box transforms are moved out of the pixel shader into
the vertex shader, packed tightly enough to fit the 15 interpolator rows that OpenGL ES devices guarantee. Lights
without boxes keep using the plain shader, so boxes cost only on the lights that use them.

## 5. Constant Buffers (OpenGL ES)

**Why.** Many OpenGL ES drivers, Mali's among them, give vertex shaders no structured buffers, and WebGL 2 has none.
Devices with GPU instancing can bind constant buffers, so there the light data goes through them instead (**GPU Buffer
Type**). Auto picks them on OpenGL ES 3, OpenGL Core and Switch, as URP does for its own lights, because they are
usually faster there; each type falls back to the other where a device lacks it.

**Records per camera.** After culling, a job gathers each visible light's packed transform and data, and for lights
with clip boxes their box references, into records in draw order (two or three 16-byte rows per light), and uploads
them with one call.

**Windows.** A constant buffer binding is limited (16 KB is the OpenGL ES 3.0 minimum; 64 KB is common), so each draw
binds a window of the records at an aligned offset and draws as many lights as fit; more lights take more draws. The
64 KB window is a shader variant, picked at runtime when the device binds that much.

**Clip boxes.** Per camera, the boxes the visible lights reference are copied into a table of one window's size (341
or 1,365 boxes, the first of them an empty box that unused reference slots point at) and the lights' references
rewritten to table indices. A light whose boxes don't fit is skipped,
never drawn without them.

**OpenGL ES 3.0.** The light buffer's shader has a second SubShader that reads texels one by one instead of with
texture gathers. Rendering to float formats is optional on OpenGL ES 3.0, so the low-resolution depth is a 32-bit
integer target holding the float's bits on every device (measured: no cost), and a device that can't blend into float
formats gets the glow in the camera's color format.

**Stripping.** Builds keep, per graphics API, only the buffer types its devices can pick: structured buffers alone on
Direct3D 12 and Metal, constant buffers alone on WebGL and OpenGL Core, all of them where devices differ.

**Rejected: tighter records.** Packing the clip box references of several lights into one row fits more lights in a
window. On both phones it changed neither the GPU cost nor the draw loop, and the gather got slightly slower: the extra
lights per window only save draws on 16 KB devices with many clipped lights.

## 6. Lookup Tables and Light Profiles

**Why a table for point lights.** Along a view ray, a point light's glow depends on the ray only through `h`, the ray
line's distance from the lamp, and where the visible piece of the ray starts and ends. Measured by the airlight angle
`φ` at which the lamp sees each point (`s = H tan φ`, `s` the distance from the ray's point closest to the lamp), the
inverse-square falloff becomes a constant factor: `ds / (s² + H²) = dφ / H`. What is left to integrate over `φ` is the
radial weight (the falloff's window, or a profile's curve) times the phase function, which depends on `h` and `φ`
alone. Fuluma bakes that integral cumulatively into a 2D table `Q(h, x)`, one row per `h` and one column per position
`x` along the ray, so the glow of any piece of a ray is `(Q(h, x_far) − Q(h, x_near)) / H`, times the light's color,
intensity and scale. That is two bilinear fetches per light and piece whatever the phase or radial profile: a strong
Henyey-Greenstein forward lobe, which left a handful of quadrature samples 20% or more off at an anisotropy of 0.8,
costs nothing extra, and the error no longer depends on the anisotropy. The scene depth only moves a piece's far end;
each piece a clip box leaves is two fetches of its own.

**Range units and the lamp.** The table is baked for a light of range 1, so one table serves every range; the
light's scale (`range / 4π`, or 1 with Unity's falloff) multiplies outside it. The lamp is a small soft source:
`H² = h² + (0.02 · range)²`, which keeps rays through the lamp finite. With **Lamp Glare** set to Point,
`H = max(h, 10⁻⁴ · range)` instead. Both paddings, the falloff and the anisotropy are part of what a table slice is
baked from.

**Rows and columns.** Rows are uniform in `√(h / range)`, dense near the lamp where `Q` changes fastest (rows uniform
in `h` were 10-30 times less accurate). Each row's columns span exactly that row's chord through the light's sphere,
so the sphere's edge falls on the last column in every row. An earlier layout shared one angle axis (`tan(φ / 2)`)
across rows: it squeezed the outer half of a ray passing near the lamp into two or three of 256 columns, around a kink
that moved from column to column between rows. A camera inside a light looking away from the lamp, or a surface inside
a light, sees only such pieces, and they showed as rings (up to 90% off at 128 rows). **Lookup Table Accuracy** picks
one of two per-row layouts:

- **Sqrt Chord Columns** (default): `x = sign(s) · √(|s| / √(range² − h²))`, more columns toward the chord's ends;
  one square root per fetch and one per ray, cheaper than the shared angle axis was. Looking away from the lamp at
  128 rows: 0.5% off.
- **Accurate Chord Columns**: `x = asinh(4u) / asinh(4u_edge)`, with `u = s / H` and `u_edge` where the ray leaves the
  sphere: denser at the ray's closest point to the lamp, where a Point lamp glare peaks (0.1% of the brightest ray off
  there instead of 0.7%), for about a fifth more point light shading on Mali.

**Two-sided precision.** The table is RG16F: red accumulates from the chord's start, green from its end, and the
shader subtracts in the channel with the smaller values (`qFar.r < qNear.g ? qFar.r − qNear.r : qNear.g − qFar.g`).
A camera inside a forward-scattering light looking away from the lamp sees only the dim back-scatter end of each row;
accumulated from one side, its glow was a small difference of two large 16-bit values, 20% to over ten times off, with
rings and black pixels. With two sides it matches a float64 table. A single R32F channel would have done it too, but
filtering 32-bit floats is optional on OpenGL ES 3 and WebGL 2.

**Light profiles.** A slice is baked from a description, so the description can be authored: a
[Light Profile](LightProfile.md) is a Model (an anisotropy, with the feature's falloff and glare), a Curve (a radial
curve in place of the falloff's window) or a Raw Table (a texture holding `Q` itself, resampled to the table's size,
its second channel derived). Tables are texture arrays, one slice per profile in use (the feature's own Scattering
settings count as one). Profiles are set on lights and kept by their light store: the store gives each profile its
lights use a 16-bit slot (0 is none), counts the slot's users per light type and frees it at the upload after its last
light goes, so a slot is never reused within a frame. A light's GPU data holds its slot; each light pass maps the
store's slots to slices through a small remap texture (one texel per slot), which the vertex shader reads and passes
on as a flat value, so the pixel shader's fetches need no per-draw state. With the light type's Profiles fidelity
feature off, every slot draws like slot 0 (the Scattering settings); with Profile Colors off, a two-color profile maps
to a plain slice of its own integral. A light whose profile has no slice yet (a setting changed between the frame's
layout and a camera) maps to −1 and is moved out of view for that frame. A remap kept in a material array measured the
same on two Mali phones; the texture has no cap on the number of profiles.

**Lazy slices.** Only profiles some light of the store uses get a slice, keyed by the profile itself, so stores and
features drawing the same profile share it. A slice no light uses stays for **Lookup Table Release Delay** (15 s), so
a light that comes back reuses it without a rebake, then goes. **Lookup Table Strategy** sets how the slice count follows:
Fewer Rebuilds doubles it when full and shrinks at a quarter use, Least Memory keeps exactly the slices in use. Slices
kept through a resize are copied on the GPU, not rebaked. A slice takes `8 · rows²` bytes (128 KB at 128 rows).

**One registry.** Every render feature, and both light passes in each, draws from the same tables: tables are keyed
by kind (the chord table, the colored table below), rows and column layout, and slices by profile, anisotropy,
falloff and glare, so two features with the same Scattering settings share a slice. Once per frame, after the stores'
uploads and before any camera, every pass lists the slices it needs; the registry counts the requests, frees and
assigns slices and changes layouts only there, so every pass and camera of a frame sees the same slices. A slice
whose askers all move to one new key (an anisotropy being dragged) is rebaked in place instead of taking a new one.
Until a changed table or slice exists, lights keep drawing the previous one. A table's texture is created, and its
bakes started, by the first camera that reads it (a feature no camera draws holds no texture), and dropped when no
camera has read it for the release delay; its slices stay and rebake on the next read.

**Baking.** **Lookup Table Baking** picks one of three bakes, falling back to the next where the device can't run it;
every bake is deferred to the first camera that draws. Compute: one thread group per row, each thread integrating a
few columns with Simpson's rule, then a prefix sum over the threads. Raster: a full-screen triangle drawn twice, first
each texel's segment integral into an R32F target, then the sum along the row into the table. CPU: Burst jobs per row
in double precision, uploaded by the first camera. On OpenGL ES the compute kernels report themselves unsupported and
WebGL has no compute shaders, so both bake by raster; the CPU bake works everywhere, also without a graphics device. A
128-row slice bakes in about 0.07 ms of GPU time by compute on an RTX 3060, or 0.67 ms on eleven worker threads of a
desktop CPU. A GPU table that loses its content is rebaked.

**Colored profiles.** A two-color gradient colors the glow `core + (edge − core) · t(d)`, with `t` the Blend curve
over the distance from the lamp. That is linear in `t`, so the glow is
`core · ∫ weight · phase + (edge − core) · ∫ weight · phase · t`: two integrals of the same kind, both exact along every
ray. A colored profile's slice lives in an RGBA16F table instead, with the chord integral's two sides in RG and the
Blend-weighted ones in BA, so one fetch reads both. Culling sorts colored lights apart, and only they use the colored
variant. On a Mali-G52 and G77, one RGBA16F fetch measured 6-9% cheaper for colored point lights than reading two
RG16F tables (3-4% for spot lights); colored point lights cost 13-15% more than monochrome ones.

**Spot lights.** Inside the inner cone the angular falloff is 1, so there a spot light's integrand is exactly a point
light's, and with **Spot Light Lookup Table** (on by default) the inner cone's part of a ray is one table difference
from the Scattering settings' slice (always in sqrt columns). The penumbra keeps its quadrature: its falloff depends on
the ray against the cone, five or more parameters, too many for a table. On a Mali-G52 and G77 this is 2.6-7.9% cheaper
than the quadrature, and facing the lamp at an anisotropy of 0.9 the worst pixel goes from 3.9% to 0.2% off.

A profiled spot light draws through its profile's slice. The ray is split at the inner cone's ends, or, when it
misses the inner cone, where it comes closest to the axis (the falloff's peak), so the estimate stays continuous where
rays start touching the inner cone; the inner part comes from the table exactly. Each penumbra part is split again at
its middle in `φ`, and each half is its table difference times Simpson's mean of the angular profile `P` (at the
half's ends, quarter point and middle), read from a per-slice angular texture (RG16F, 256 texels: `P`, and a
precomputed mean `M` for an alternative Fast estimate). That is within about 3.5% per pixel of the exact integral, 1%
on average. Fast LODs take one table difference over the whole piece times a mean of `P` at three Gauss-Legendre points,
weighted by a polynomial fit of the table's own integrand (about 3-9% off on average).

**What it costs.** Through the whole pass, point lights stay within 0.1-0.3% of a brute-force integral at every
anisotropy, clip class and buffer type. With 1024 point lights at an anisotropy of 0.8, the table costs about 2.2 times
less GPU time than the closed form's Accurate Henyey-Greenstein on a Mali-G77 and G52, and about what the isotropic
closed form costs, so the table is the default. The closed form stays as the **Point Light Lookup Table** fidelity
feature's off state, for point lights without a profile: the range window is a polynomial in `tan φ` whose powers
integrate exactly (within 10⁻⁶ in 32-bit floats), and Henyey-Greenstein adds three samples: on Accurate LODs the phase's minimum
times that closed form plus Gauss-Legendre of the rest in a rational variable that flattens the forward peak (within
about 1% on average at any anisotropy), on Fast LODs Gauss-Legendre of the deviation in `φ` (about 10% off from an
anisotropy of 0.8; a 2-sample version of the Accurate rule cost more on the phones and is archived). Profiled spot lights cost 5-25% more than
unprofiled Accurate ones on the same phones. The once-per-frame slice bookkeeping takes 0.04-0.08 ms of main thread
there. Measurements follow the [methodology](Performance.md#methodology) of the Performance page.

**What was tried and rejected.**

- *A smaller table for far LODs.* Within noise of the full table on both phones, and less accurate: a 128 KB slice stays
  in the texture cache, and a fetch costs the same at any table size.
- *Evaluating the angular profile in arithmetic* (a polynomial per profile) to save the angular fetches of profiled
  spot lights. The arithmetic cost more than the fetches on both phones.
- *Separate tables for a colored profile's two integrals.* Two fetches per read; replaced by the RGBA16F table.

**What's next.** The analytical model is single-scattering for cones and spheres today; more light models and emitter
shapes, more shaping and clipping features, and GPU culling are on the [roadmap](../README.md#upcoming-changes).
