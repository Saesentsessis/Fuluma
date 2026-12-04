# Light profiles in the light store (design, user, 2026-12-04)

## The gap

Lights live in a `LightStore`, but until now their profiles lived in the render feature: `SpotLightData.Profile` /
`PointLightData.Profile` were indices into the feature's **Spot Light Profiles** / **Point Light Profiles** lists.

- Code couldn't say "this light uses this profile", only "entry 2", whose meaning depends on the feature drawing it.
- Reordering, inserting or removing a list entry silently restyled lights.
- A store could be drawn by several features (each with its own list) or none: a light's look wasn't part of the light.
- Runtime-created profiles needed the right feature found, its list edited and indices computed per light.

## Decisions (user, 2026-12-04)

1. **The store owns the profiles.** Lights take the `LightProfile` itself; the store keeps the profile table, reference
   counts and the 16-bit GPU index internally (0 = no profile). `SpotLightData.Profile` and `PointLightData.Profile` are
   removed.
2. **The feature's Spot / Point Light Profiles lists are removed.** Per-feature looks (two features drawing one light
   differently) may come back later as an optional override map on the feature (profile A drawn as B).
3. **Fidelity bits decide the profile variants**, per light type, all on by default for new features:
   Spot Light Lookup Table, Point Light Lookup Table (the former bools), Spot Light Profiles, Spot Light Profile Colors,
   Point Light Profiles, Point Light Profile Colors. Automatic stripping keeps a light type's profiled / two-color
   variants only with its bit on.
4. **A bit off degrades, never references a stripped variant:** Profiles off: profiled lights draw like unprofiled ones
   (the Scattering settings). Colors off: a two-color profile draws monochrome (its own chord integral, no gradient).
5. No migration (pre-release): features saved before get the new bits as their saved mask says (off), the dev
   renderer's mask is ticked by hand.

## API

- `LightStore.SetProfile(LightHandle light, LightProfile profile)` (null: none; routes by light type like
  `SetClipBoxes`), `bool TryGetProfile(LightHandle light, out LightProfile profile)`. Adding a light keeps its signature
  (no profile parameter: set it after adding; the struct-parameter rule for 4+ parameters stays untouched).
- The store's table: slots from an `UnsafeSlotAllocator` (1..65535), a managed `LightProfile[]` by slot, per-slot
  reference counts per light type (spot and point usage are separate: a profile only point lights use needs no spot
  rows), a `NativeHashMap<UnityObjectId, int>` from profile to slot. A slot whose count drops to 0 is freed at the next
  upload (like deferred light removals), so a slot is never reused within a frame. A destroyed profile object reads as
  none.
- Removing a light, `ClearSpotLights` / `ClearPointLights` / `Clear` release their references. Every change bumps the
  store's `Generation` (culling reuse).
- Components: `FakeSpotLight`, `FakePointLight` and `LinkedFakeLight` get a serialized `LightProfile profile` and a
  `Profile` property (setting it applies). `LinkedFakeLight`'s `ushort profile` index is replaced.
- Render feature: `spotLightProfiles` / `pointLightProfiles` fields and properties removed; `UseSpotLightLookupTable`,
  `UsePointLightLookupTable`, `UseSpotLightProfiles`, `UseSpotLightProfileColors`, `UsePointLightProfiles`,
  `UsePointLightProfileColors` wrap the bits (the serialized `spotLightLookupTable` / `pointLightLookupTable` bools go).
  `FidelityFeatures` values get `[InspectorName]`s (also "Spot Light LODs", "Point Light LODs").

## Rendering

- Passes map the store's profile slots (not list indices) to table slices: the remap texture is indexed by slot, slices
  are requested for the slots some light of that type uses, the culling flags (`LightClasses`) come from the slot's
  profile and the feature's bits.
- Profiles bit off: no profile slices requested, every light flag 0 (point: closed form or the Scattering slice per
  the Point Light Lookup Table bit). Colors bit off: a two-color profile is requested as monochrome (chord slice) and
  flagged monochrome profiled.

## Editor and tools

- The light inspectors show an object field for the profile (Spot Light Profile or Light Profile for spot lights,
  Light Profile for point lights), with the existing preview; the status box warns when a feature drawing the store has
  the light type's Profiles (or Profile Colors) bit off.
- Stress test switches, README captures and the profiling builds assign profiles per light.

## Implemented (2026-12-04)

What shipped, read from the code:

- `LightStore.Profiles.cs`: `SetProfile(in LightHandle, LightProfile)` (false for a dead handle or a full table, which
  then changes nothing), `TryGetProfile(in LightHandle, out LightProfile)`, `LightStore.MaxProfiles` (65535). Slots
  1..MaxProfiles from an `UnsafeSlotAllocator`, `LightProfile[]` and `NativeList<UnityObjectId>` by slot,
  `NativeHashMap<UnityObjectId, int>` profile to slot, users counted per pool (`ProfileUsers`); freed in
  `ReleaseUnusedProfileSlots` at the first upload after the last user goes. `SetSpotLight` / `SetPointLight` keep the
  slot; `Pack` writes slot 0 and the store sets it.
- Components: serialized `LightProfile profile` + `Profile` property on `FakeSpotLight`, `FakePointLight` and
  `LinkedFakeLight` (re-applied on registration, kept across a Light type change).
- Editor: `LightProfileField` (object field, "…" search over the project's profile assets, Spot Light Profiles only for
  spot lights, "E" opens the profile or the feature, preview, note line), drawn by `FakeLightComponentEditor`;
  `RegistrationStatus` warns when a feature drawing the store has the type's Profiles / Profile Colors bit off
  (`StoreFeatureLookup` lists those renderers).
- `FidelityFeatures`: `SpotLightLookupTable` (1 << 19), `PointLightLookupTable` (1 << 20), `SpotLightProfiles`
  (1 << 21), `SpotLightProfileColors` (1 << 22), `PointLightProfiles` (1 << 23), `PointLightProfileColors` (1 << 24),
  all in `DefaultFidelityFeatures`, applied from the next frame without a pass rebuild; `[InspectorName]`s, also
  "Spot Light LODs" / "Point Light LODs". Properties `UseSpotLightLookupTable`, `UsePointLightLookupTable`,
  `UseSpotLightProfiles`, `UseSpotLightProfileColors`, `UsePointLightProfiles`, `UsePointLightProfileColors`.
- Passes: remap indexed by store slot (`ProfileSlotRange`), slices requested for slots used by the pass's light type
  (`SpotLightProfileRange` / `PointLightProfileRange`), profile entries from `ProfileOfSlot` only with the Profiles bit.
- Point Light Lookup Table off: unprofiled point lights draw in closed form (`_FULUMA_POINT_CLOSED_FORM`, with
  `_FULUMA_PHASE_HG` and `_FULUMA_ONE_SAMPLE` on the point shader; `PointLightProxyDescriptor.Quality` picks 5 or 3
  Gauss-Legendre nodes), no Scattering slice requested for them.
- Stripping (`FulumaShaderStrippingSource`): spot profile values from the bits (`SpotProfileValues`), point table and
  closed-form patterns kept apart (`PointLightPatterns`), closed-form qualities from the point LODs (`PointQualities`).
- Tests: `LightProfileStoreTests` (10: slots per type, dead handles, `SetSpotLight` keeps the profile, destroyed
  profiles, release at the next upload, clears, deferred removals, components), `FulumaPointLightRenderPassTests`
  `Render_ClosedForm_*` and `Render_TogglingTheLookupTable_*`, `FulumaShaderStrippingTests`
  (`Feature_KeepsTheSpotProfileVariantsOfItsBits`, `Feature_KeepsThePointVariantsItCanDrawWith`).
- Not done: the per-feature override map (decision 2) stays a possible later addition.
