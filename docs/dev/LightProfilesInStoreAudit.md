# Light profiles in the light store: audit (2026-12-04)

Audit of the uncommitted change described in `LightProfilesInStore.md` (store-owned profile table, `SetProfile` /
`TryGetProfile`, component profile fields, six fidelity bits, slot-indexed remaps), against HEAD `7e09014`.

How it was done: every code path was read end to end (store, pools, components, both passes, culling partition,
stripping source, build check, editor, tests). Nothing was run: no Unity, no tests, no build. Shader files were left
out (another change is editing them). Paths are relative to `Fuluma/Assets/root/`. Where a finding depends on Unity
behaviour that was not run here, it says so.

Counts: 1 bug, 7 risks, 4 perf, 3 design, 1 style, 1 test gap. No finding breaks the main path (set a profile before
rendering, draw it, remove the light): that path holds, see "Looks right" at the end.

## Findings

### 1. Bug (edge case): a profile object that comes back under the same identity stays "none"

`Runtime/Core/LightStore.Profiles.cs:167-171` (`TryGetProfileSlot`), `:115-122` (`ProfileOfSlot`).

The table maps `UnityObjectId` to a slot and keeps the managed object in `_profiles[slot]`. A destroyed profile keeps
its slot and its map entry while lights still name the slot (by design: it reads as none). If Unity later hands the
same identity to a new managed object, `TryGetProfileSlot` finds the old slot and returns it without touching
`_profiles[slot]`, which still holds the dead wrapper.

Failure: a light uses profile P. P is destroyed with `Undo.DestroyObjectImmediate` and the destroy is undone (or the
asset file is deleted and restored from version control in the same Editor session). The component's serialized
reference resolves to the new object, `OnValidate` calls `SetProfile(handle, P')`, which returns true, but
`ProfileOfSlot` keeps returning null: the light draws unprofiled and `TryGetProfile` reads null until every light
leaves the slot and an upload frees it. Not run in Unity: that the identity is reused with a new wrapper is the
documented Undo behaviour for instance IDs, but it was not reproduced here.

Fix: on a map hit, refresh the object: `if (ReferenceEquals(_profiles[existing], profile) == false) _profiles[existing] = profile;`
(the caller already bumped `Generation`; the passes hash the profile's versions, so they pick the new object up).
Add a test that fakes it through the internal table.

**Fixed (2026-12-04).** `TryGetProfileSlot` re-points the slot at the live object on a map hit (`RefreshProfileObject`, bumps the store's `ProfileTableVersion`). Test `LightProfileStoreTests.SameIdentityAsANewObject_SetProfile_PointsTheSlotAtIt` (through the internal `SetProfileObjectForTests`).

### 2. Perf: the spot pass hashes and refits rows for profiles no spot light uses, and refits every row on any change

`Runtime/Rendering/URP/FulumaSpotLightRenderPass.cs:1963-1977` (`ProfileDataHash`), `:1985-2009` (`UpdateRemap`),
`:2042-2097` (`UploadProfileData`).

All three walk every slot of the store's table (`RemapLength` = `ProfileSlotRange`) and take `ProfileEntry(slot)`
whatever light type uses it. Before the change they walked the feature's Spot Light Profiles list.

- A profile only point lights use is in `ProfileDataHash`, so editing it (even its color) rebuilds the spot remap and
  rows.
- With the default settings both passes share one chord table (same rows, sqrt columns) and one colored table, so
  `UpdateRemap` finds the point pass's slice for that profile and `UploadProfileData` fits a spot row for it:
  `SpotLightProfileFit.WriteRows` plus `SampleAngularMean`, which is 256 x 256 table reads per profile
  (`Runtime/Rendering/Lookup/SpotLightProfileFit.cs:72-100`).
- Any hash change refits every row, not the changed one. `ColorVersion` is in the hash, so animating one profile's
  color from a script refits all profiles every frame. That part predates this change (the CHANGELOG's "recoloring
  rebakes nothing" holds for the table slices, not for these rows); the store-wide table makes it larger.

Cost not measured. It only applies once some spot light of the store had a profile (`_hasProfiles`).

Fix: (a) restrict the hash, the remap entries that get fitted and the fit itself to slots with spot users
(`store.IsSpotLightProfileUsed(slot)`), keeping the previous remap entry for a slot that lost its users since the
upload; (b) keep a version per row (profile identity, `TableVersion`, `AngularVersion`, falloff) and refit only rows
whose version changed; write only the two color texels when `ColorVersion` alone changed.

**Fixed (2026-12-04).** The spot pass's classes, remap and rows cover only slots spot lights use (`UpdateProfileClasses`; other slots keep their remap entry); `ProfileDataHash` is gone: each data row keeps what it was written from (`ProfileRow`: profile identity, `TableVersion`, `AngularVersion`, `ColorVersion`, colored) and is refitted only when that changes, with only its two color texels rewritten when the colors alone changed (falloff or color space change rewrites every row). Test `LightProfileRenderTests.Render_ProfilesOfOneLightType_DontCostTheOther` (counters `ProfileRowFits`, `ProfileRowColorWrites`).

### 3. Perf (regression): the point pass draws extra classes because of profiles only spot lights use

`Runtime/Rendering/URP/FulumaPointLightRenderPass.cs:1885-1895` (`UpdateRemap`), `:897` (`FlagCount`),
`:1480-1500` (`BindPool`).

`UpdateRemap` sets `_drawsGradients` (and with the closed form `_drawsProfiled`) for any slot of the store whose slice
exists, including slots no point light uses. `FlagCount`'s own comment says other consumers' colored profiles must not
count. With the defaults (one shared colored table, Point Light Profile Colors on), a store whose spot lights use a
two-color profile and whose point lights are unprofiled gets `_drawsGradients` true in the point pass: `FlagCount`
becomes 2, so `BindPool` creates and binds a colored material per clip class, pool and resolution for every camera,
for classes that hold no lights. With clip boxes active that is 12 extra material bindings per pool and resolution
per camera on top of 6. Per-camera binding is a measured CPU cost on the phones (`PixelShaderIdeas.md`).

Fix: count a slot only when point lights use it: `&& store.IsPointLightProfileUsed(profile)` on both flags (flagged
lights can only exist for used slots, so nothing is lost).

**Fixed (2026-12-04).** The point pass's `_drawsGradients` / `_drawsProfiled` (and its classes and remap) count only slots point lights use (slot 0 always). Test `Render_ProfilesOfOneLightType_DontCostTheOther` (`DrawnProfileFlags` stays 1).

### 4. Risk: `SetProfile` after the frame's upload draws that light with a mismatched class for the rest of the frame

`Runtime/Core/LightStore.Profiles.cs:64-91`, `Runtime/Rendering/Culling/LightClassJob.cs:66-77` (`KeyOf`),
`Runtime/Rendering/URP/FulumaSpotLightRenderPass.cs:1595`.

`Remove` is deferred once the frame's upload has read the store, because culling and the GPU copy must agree.
`SetProfile` is not: it rewrites the pool's slot at once. A camera culled later in the same frame partitions by the
new slot's flag (CPU data), while the structured GPU copy still names the old slot until the next upload. Outcomes
for that light, one camera, one frame: unprofiled to profiled: flagged profiled, GPU slot 0, remap -1, skipped;
monochrome to two-color: colored variant with a chord row index (wrong read). The constant-buffer path is consistent
(records are gathered from the CPU data per camera).

It needs code that runs between the upload and a camera (`beginCameraRendering`, a second camera's callbacks); `Update`,
`LateUpdate`, the Inspector and `LinkedFakeLightSystem` all run before the upload. The same mismatch existed before for
`SetSpotLight` with `Data.Profile`.

Fix: cheapest is a sentence in `SetProfile`'s remarks ("call before the frame renders; later calls apply from the next
frame and may skip the light for one frame"). The exact fix is to queue the change while `DefersRemovals` and apply it
in `BeginFrameUse`, like removals.

**Fixed (2026-12-04).** Exact fix: once the frame's upload has read the store (`DefersRemovals`), `SetProfile` (single and batched) and `ReplaceProfile`'s moves are queued (`_pendingProfiles`, light to slot; the slot is taken at once) and applied in `BeginFrameUse` after the deferred removals and before freeing slots (`FlushProfileChanges`; lights removed since are skipped). `TryGetProfile` reads a queued change. The full-table path applies the queue before freeing. Documented on `SetProfile` and in `LightStore.md`. Tests `SetProfile_AfterTheUpload_AppliesAtTheNextUpload`, `SetProfile_AfterTheUpload_OnALightRemovedSince_IsDropped`.

### 5. Risk: `MaxProfiles` (65535) is more than the remap textures can address

`Runtime/Core/LightStore.cs:67`, `Runtime/Rendering/URP/FulumaSpotLightRenderPass.cs:2016-2028`,
`Runtime/Rendering/URP/FulumaPointLightRenderPass.cs:1217-1229`, `:1933-1946`.

Both remaps are textures one texel high and `ceilpow2(ProfileSlotRange)` wide (the point pass adds a colors texture of
the same width). Past `SystemInfo.maxTextureSize` slots (2048 is the OpenGL ES 3.0 minimum; 4096 to 16384 on phones)
`new Texture2D` fails and every profiled light of the pass breaks, long before `SetProfile` returns false. The per-camera
loops over the slot range (finding 14) grow with it too.

Fix: pick one: lower `MaxProfiles` to what every target can address (for example 2047) and document it; lay the remap
out in two dimensions (256 wide, `slot >> 8` rows); or clamp `RemapLength` to `maxTextureSize` and warn once.

**Fixed (2026-12-04).** `MaxProfiles` stays 65535: the remap textures (spot, point) and the point colors texture are laid out in rows of 256 slots (`ProfileRemapLayout`; one row up to 256 slots, as wide as needed; slot s at (s & 255, s >> 8); the colors in two rows per row of slots), so 256 rows hold every slot. Shaders read through `FulumaProfileRemapTexel` (`FulumaLightCommon.hlsl`), R16_SFloat kept. Tests: `Render_SpotProfile_OnAHighSlot_DrawsAsOnALowOne` now uses a slot past 256, `LightProfileRenderTests.Render_PointProfile_PastTheRemapsFirstRow_DrawsAsOnALowSlot`.

### 6. Risk: unused slots are only freed by a GPU mirror's upload; a full table never reclaims them

`Runtime/Core/LightStore.Profiles.cs:173-174`, `:198-227`, `Runtime/Core/LightStore.cs:427-436`.

`ReleaseUnusedProfileSlots` runs only from `BeginFrameUse`, which only `LightGpuMirror.Upload` calls, once per
`Time.frameCount`.

- A store no feature draws (no mirror: a headless run, a store filled before its renderer exists, edit-time tools)
  never frees a slot. Code that creates a profile per light and drops them fills the table for good.
- `TryGetProfileSlot` returns false at `MaxProfiles` slots even when most are unused and waiting for the next upload.
- While `Time.frameCount` stands still (the Editor paused in play mode still repaints its views) nothing is freed.
  Harmless for profiles; noted because the deferred light removals share the same guard.

Fix: when the table is full and `DefersRemovals` is false, call `ReleaseUnusedProfileSlots()` and retry (freeing
before the frame's upload is safe: every changed light is uploaded before anything draws). Optionally also free
when `_profileSlots.Length` passes a threshold and no upload has read the store this frame.

**Fixed (2026-12-04).** With the table full and the store not deferring, `TryReleaseForFullTable` applies the pending changes, frees every unused slot and retries. Test `FullTable_BeforeTheUpload_FreesUnusedSlots_AndTakesOne` (internal `ProfileCapacity` lowers the cap).

### 7. Design: the six bits are on by default, so Automatic stripping now keeps every profile variant in every build

`Editor/Scripts/Build/FulumaShaderStrippingSource.cs:175-186` (`SpotProfileValues`), `:192-193`
(`UsesTwoColorGradient`), `Runtime/Rendering/URP/FulumaRenderFeature.cs:29-31`.

Before, Automatic kept the profiled spot variants only when the feature's list had a set entry, and the two-color
ones only when an entry was two-color. Now a new feature keeps unprofiled + profiled + two-color spot variants (three
times the spot variants of a project that uses no profiles) and both point color variants (twice). This follows
decision 3, but its cost is not written anywhere: `VariantStripping.md` measures about 24 KB resident per spot variant
and 14 KB per point variant, plus compile time per variant.

Fix (pick): say it in `Documentation~/Performance.md` and the stripping page ("untick Spot / Point Light Profiles and
Profile Colors when the project uses none"); and/or have `FulumaStrippingBuildCheck` log one info line in Automatic
mode when a feature has the bits on and no `LightProfile` asset is in the build (`AssetDatabase.FindAssets`), since
runtime-created profiles are the only other source.

**Fixed (2026-12-04).** Documented in `Documentation~/Performance.md` (Memory, "Shader variants"), `FulumaRenderFeature.md` (a note next to the stripping warning) and README's Shader Variant Stripping section (copied to the package README). `FulumaStrippingBuildCheck.CheckProfileVariants` logs one info line per feature in Automatic mode when it has profile bits on and the project has no `LightProfile` asset (`AssetDatabase.FindAssets`). Test `GpuBufferStrippingTests.BuildCheck_NotesProfileVariantsWithoutProfileAssets`.

### 8. Design: the profile field is copied into three components instead of living in `FakeLightComponent`

`Runtime/Rendering/Components/FakeSpotLight.cs:24-25,44-52,61-62,71`, `FakePointLight.cs:25-26,45-53,62-63,72`,
`LinkedFakeLight.cs:63-64,104-113,216-217,236`, `Editor/Scripts/Components/FakeLightComponentEditor.cs:40,109`.

Clip boxes live in the base class: one serialized field, one property, applied by `RefreshRegistration` after
`Register` (`ApplyClipBoxes(freshRegistration: true)`). Profiles are the same kind of thing for every light type
(`SetProfile` routes by type) but are declared three times, applied in three `Register`s and three `UpdateData`s, and
the editor finds them by the string `"profile"`. A user's own `FakeLightComponent` subclass gets no profile at all.

Fix: move `[SerializeField] private LightProfile profile` and `Profile` to `FakeLightComponent`, apply it in
`RefreshRegistration` after `Register` and in `OnValidate`, and drop the per-type copies (no migration needed: the
field name and type stay). Ask the user first: it changes the public surface of the base class.

**Fixed (2026-12-04).** The serialized `profile` field and `Profile` property live in `FakeLightComponent` (same name and type, so saved data keeps working), applied by `RefreshRegistration` after `Register` and in `OnValidate`; the per-type copies are gone. The Inspector matches the field by `FakeLightComponent.ProfileFieldName` (`nameof`) and its type, and the status box reads `Profile`.

### 9. Perf: the components' setters push more than what changed

`Runtime/Rendering/Components/FakeSpotLight.cs:30-38,44-52,68-72`, `FakePointLight.cs:31-39,45-53,69-73`.

`Data = value` calls `ApplyData`, whose `UpdateData` calls `SetSpotLight` and then `SetProfile`: a second handle
lookup, a Unity null check and identity read (`UnityObjectId.Of`), a hash map lookup and a second job completion per
call, for a script that animates the data of many lights every frame. `Profile = value` re-packs and re-uploads the
light's data. Neither setter returns early when the value is unchanged (`OverrideStore`, `SyncTransform` and
`ClipBoxes` do), so setting the same profile every frame bumps `Generation` and defeats culling reuse.

Fix: `Profile` pushes only the profile (`store.SetProfile`), `Data` only the data; `OnValidate` pushes both. Return
early from `Profile` when `ReferenceEquals(profile, value)`.

**Fixed (2026-12-04).** `Profile` pushes only the profile (`SetProfile`) and returns early for the same object; `Data` (through `UpdateData`) pushes only the data; `OnValidate` pushes both. Test `ComponentSetters_PushOnlyWhatChanged`.

### 10. Risk (low): a full profile table fails silently

`Runtime/Rendering/Components/FakeSpotLight.cs:61-62,71`, `FakePointLight.cs:62-63,72`, `LinkedFakeLight.cs:111,217,236`.

Every component ignores `SetProfile`'s result. With the table full the light draws unprofiled with no message. The
passes warn once for dropped lights and box table overflow.

Fix: warn once per store from `SetProfile` when the table is full (through `StringUtils.PrependFulumaPrefix`).

**Fixed (2026-12-04).** A really full table warns once per store (`StringUtils.PrependFulumaPrefix`). Test `FullTable_ReturnsFalse_ChangesNothing_AndWarnsOnce`.

### 11. Risk (low): turning a profile bit on or off at runtime hides the affected lights until their slices exist

`Runtime/Rendering/URP/FulumaSpotLightRenderPass.cs:1077-1086`, `:1379-1400`;
`Runtime/Rendering/URP/FulumaPointLightRenderPass.cs:984-993`, `:1905-1923`.

`SetLightProfiles` changes the class flags from the next camera, but the slices follow at the next settle and bake.
Profiles on: lights flagged profiled, no slice yet, remap -1, skipped. Colors off: the two-color profile's monochrome
slice lives in the other table (same key), so `_boundKeys` can't stand in, and the lights are skipped until it is
baked. Colors on: the same the other way. A toggle before the frame's settle with a bake that finishes in the settle
shows nothing; a toggle between cameras, or a CPU bake that takes frames, blinks. This matches what the user picked for
a new profile without a slice (skip), so it may be acceptable: decide and write it down. The bits' docs say "applies
from the next frame".

Fix if unwanted: let a slot's flag follow what the remap can draw (keep the previous class until the wanted slice
exists).

**Fixed (2026-12-04).** Unwanted, fixed: each pass remembers per slot the class it drew and for which profile identity; when the wanted class has no slice yet and the slot's profile is the same, it keeps the previous class (and its slice) while that one can draw, else the light is skipped as before (a new profile without a slice). Spot: in `UpdateProfileClasses`; point: per draw class (unprofiled, profiled, two-color), so Point Light Profiles turned on keeps the Scattering slice too. Tests `LightProfileRenderTests.Render_ProfileBitToggledBetweenSettleAndCamera_NoBlink` and the rewritten `Render_ProfileWithoutASliceYet_IsSkippedForTheFrame` (toggle: no blink; `ReplaceProfile` to a new profile mid-frame: skipped).

### 12. Design: API gaps next to `SetProfile`

`Runtime/Core/LightStore.Profiles.cs:48-108`.

- No batched assignment and no profile at add (decision: `Add*` keeps its signature). Spawning N profiled lights is N
  x (`Add`, then `SetProfile` with its own lookup, job completion and two count updates); `Assets/Profiling/SpotLightStressTest.cs:835-836,938-939,960-962`
  already loops this way. Proposal: `SetProfile(NativeArray<LightHandle> lights, LightProfile profile)` returning the
  count, like `SetSpotLightPlacements`.
- No way to restyle every light of a profile at once, which swapping a list entry used to do. Proposal:
  `ReplaceProfile(LightProfile from, LightProfile to)`: O(1) when `to` has no slot (re-point the slot and the map
  entry), one pass over the pools otherwise. The later per-feature override map would not cover a store-wide swap.
- Nothing public reads how many profiles a store holds (`ProfileSlotCount` is internal, "tests"), though `MaxProfiles`
  is public; `LightStoreEditor` shows counts for lights and boxes only.
- `SetProfile`'s docs don't say that a `SpotLightProfile` on a point light is accepted (only the type's docs do), nor
  when a change made during a frame shows (finding 4).

Names and shape are consistent with `SetClipBoxes` / `TryGetClipBoxes` (`in LightHandle light`, bool result, dead
handle false).

**Fixed (2026-12-04).** Added `int SetProfile(NativeArray<LightHandle>, LightProfile)`, `bool ReplaceProfile(LightProfile from, LightProfile to)` (O(1) when `to` has no slot: the slot and the map entry are re-pointed; else one pass over the four pools, queued after the upload) and the public `ProfileCount` (also in the store's Inspector). `SetProfile`'s docs say when a change shows and that a `SpotLightProfile` on a point light is accepted. `LightStore.md`, CHANGELOG updated. Tests `SetProfile_Batch_SetsEveryLiveLight`, `ReplaceProfile_WithANewProfile_TakesItsSlot`, `ReplaceProfile_WithAProfileInTheStore_MovesTheLights`.

### 13. Risk (low, build check): excluded combinations are checked against the union of both point paths

`Editor/Scripts/Build/FulumaStrippingBuildCheck.cs:92-93`, `Editor/Scripts/Build/FulumaShaderStrippingSource.cs:70-80`.

For a feature that draws with both point paths (Point Light Lookup Table off, Point Light Profiles on),
`PointLightPattern` is the group-by-group union of the table and closed-form patterns, which its own comment says
keeps combinations neither path draws with. `CheckExclusions` then warns for an exclusion such as "Closed Form +
Two-Color", which strips nothing the feature draws. No missed warnings, only false ones.

Fix: run `CheckExclusions` once per pattern of `PointLightPatterns` and warn when any covers.

**Fixed (2026-12-04).** `CheckExclusions` runs per pattern of `PointLightPatterns` and warns when any covers (the stripped-values check keeps the union). Test `GpuBufferStrippingTests.BuildCheck_PointExclusions_AreCheckedPerPath`.

### 14. Perf (low): per-camera loops over the store's whole slot range; the usage keys are unused

`Runtime/Rendering/URP/FulumaSpotLightRenderPass.cs:1379-1400`, `:1963-1977`;
`Runtime/Rendering/URP/FulumaPointLightRenderPass.cs:1905-1923`, `:1930-1982`; `Runtime/Core/LightStore.Rendering.cs:30,38`.

Each camera runs `UpdateProfiledFlags` / `UpdateProfileFlags`, the spot `ProfileDataHash` and the point
`UploadProfileColors` (which walks the texture's width, a power of two, with two half conversions and compares per
texel) over every slot, each with Unity null checks. Free without profiles (range 1, checked), microseconds for tens of
profiles, linear after that. `SpotLightProfileUsageKey` / `PointLightProfileUsageKey` (and the pools'
`ProfileUsageVersion`) are now read only by tests.

Fix: skip the flag loops when the type's usage key, the bits and a sum of the used profiles' `ColorVersion` are
unchanged; or remove the usage keys if they stay unused.

**Fixed (2026-12-04).** Both passes skip their per-slot loops (classes, remap, and with them the spot rows and point colors) while a `ProfileFlagsKey` is unchanged: the type's usage key, the store's `ProfileTableVersion` and slot range, `LightProfile.ChangeCount` (a static bumped by every version change and destroy: O(1) instead of summing the used profiles' color versions), the table layouts and the pass's bits. The point colors loop only over the remap's slots.

### 15. Risk (low, editor): the profile row matches any object field named "profile"; the search callback keeps the serialized object

`Editor/Scripts/Components/FakeLightComponentEditor.cs:109`, `Editor/Scripts/Data/LightProfileField.cs:161-166`.

- `DrawFields` draws `LightProfileField` for any `ObjectReference` property whose path is `profile`. A user subclass
  of `FakeLightComponent` with a `profile` field of another type gets a `LightProfile` picker that can't assign.
  Fix: also check `property.type` (or resolve the field's type once), or move the field to the base (finding 8).
- The search window's pick callback captures `serializedObject`; if the Inspector is rebuilt before the pick, the
  write throws on a disposed object. Fix: capture `targetObjects` and build a `SerializedObject` in the callback.

**Fixed (2026-12-04).** The profile row also checks `SerializedProperty.type` (`PPtr<$LightProfile>`); the search window's pick builds a `SerializedObject` from the captured `targetObjects` (live ones only).

### 16. Style

- `Runtime/Core/LightStore.Profiles.cs:17,24,180,181,184,226`: `Unity.Mathematics.math.max` and `System.Array.*`
  spelled out; add the `using`s. `:178` `var taken`, `:214` `var slot`: indices want `int` (code style, section 5).
- `LightStore.Profiles.cs:69`: `if (spot ? A(...) == false : B(...) == false)` is hard to read, and any non-spot type
  falls through to the point pool. `Contains` / `Remove` / `SetClipBoxes` switch on the type with `_ => false`; a shared
  `TryGetLightIndex(in LightHandle, out int)` would serve `SetProfile`, `TryGetProfile` and `Contains`.
- `LightStore.Profiles.cs:13-46`: the internal members the passes read (`*ProfileRange`, `Has*Profiles`,
  `ProfileSlotRange`, `ProfileOfSlot`, `*ProfileUsers`) moved out of `LightStore.Rendering.cs`, while the usage keys
  stayed there. By the partial split ("Rendering: what the GPU mirror and the culler read") they belong together.
- `LightStore.Profiles.cs:76,82`: `SetProfile` completes the dynamic transform sync (`Complete*LightJobs(mode)`); only
  the readers touch `Lights` (`CompleteLightReaders()` is enough).
- Names left from the index design: `PointLightCuller.PartitionedByColor`, `_profileColored`, the `profileColored`
  parameter (`Runtime/Rendering/Culling/PointLightCuller.cs:89,165,211`) now carry general flags; "profile index" in
  many pass comments and in `SliceOfProfile(int profile)` means slot. `SetLightProfiles(bool enabled, bool colors)`
  sets no profiles (`SetProfileDrawing`?). `_hasProfiles` now means "the table is held for profiles" (latched).
- `FakeSpotLight.Profile` / `FakePointLight.Profile` / `LinkedFakeLight.Profile`: three setters, three behaviours
  (two go through `ApplyData`, one through `UpdateRegistration`); see findings 8 and 9.
- The managed `LightProfile[] _profiles` is justified in its comment (it holds the objects): fine under "native
  memory first".

**Fixed (2026-12-04).** `LightStore.Profiles.cs`: `using`s for `math` / `Array`, `int` indices, a shared `TryGetLightIndex` (used by `SetProfile`, `TryGetProfile`, `Contains`), `CompleteLightReaders()` only; the internal members the passes read moved to `LightStore.Rendering.cs` with the usage keys. Renamed `PointLightCuller.PartitionedByColor` / `_profileColored` / `profileColored` to `PartitionedByProfile` / `_profileFlags` / `profileFlags` (pass: `LastCullingPartitionedByProfile`), the passes' `SetLightProfiles` to `SetProfileDrawing`, `_hasProfiles` to `_holdsProfileTable`; "profile index" reads "profile slot" in the passes. The components' setters are one (finding 8).

### 17. Test gaps

Covered well: slots per type, dead handles, `Set*Light` keeps the slot, destroyed profiles, free at the next upload,
clears, deferred removals, components, the linked light's type change, profiles off / colors off / destroyed in
renders, a high slot, the closed form with profiled lights, stripping per bit. Missing:

1. The table-full path (`SetProfile` false, nothing changed): needs an internal capacity override, since 65535
   profiles is too slow to create.
2. Store release with profiles (`OnDisable`, `ReleaseAll`, a play mode switch): table empty, range 1, old handles
   dead, the same profile gets a slot again, components re-apply it.
3. A dynamic-pool light with a profile removed from the middle (swap-back keeps the moved light's slot and the
   counts); a deferred `Clear` with profiles.
4. Slot reuse in a render: free a slot, give it to another profile, draw: the light shows the new profile, never the
   old slice (`_boundKeys` must not carry over). Same after the store was released and refilled.
5. Culling reuse (`CullingReuseTests`): `SetProfile` on a light of an unmoved camera culls again; recoloring a profile
   from monochrome to two-color (class change without a store change) culls again.
6. One store with profiles on both light types: the point pass's `FlagCount` stays 1 with only spot lights profiled
   (finding 3); the spot pass fits no rows for point-only profiles (finding 2).
7. Two features drawing one store with different bits (one with Profiles, one without): each draws its own classes.
8. Toggling each bit between frames (findings 11): what is drawn in the frame after.
9. `SetProfile` between a frame's upload and a later camera (finding 4), once its behaviour is decided.
10. Finding 1's case (same identity, new object).
11. Editor: the Inspector / Undo path (`OnValidate` pushes a changed profile); a prefab asset; multi-object edit.
12. Build check: an exclusion that only the union pattern covers (finding 13).

**Fixed (2026-12-04).** Added (store) `LightProfileStoreTests`: full table (1), release with profiles (2, `LightStore.ReleaseAll`), dynamic swap-back and deferred `Clear` (3), deferred `SetProfile` (9), finding 1's case (10), Inspector edits of one and several objects and a prefab asset (11); (render) `LightProfileRenderTests`: slot reuse (4, both light types), culling reuse after `SetProfile` and a recolor (5), one store with both types (6), two features with different bits (7), bit toggles (8); build check per point path (12). The store release + refill render case of 4 is covered at store level only.

## Looks right

Checked and found to hold:

- **Slots.** One slot per profile whatever the light type; users counted per pool, pending removals included; a
  slot whose count drops to 0 is freed only in `BeginFrameUse` after the deferred removals are flushed, in the same
  `Upload` call that then uploads every changed light, so no GPU copy names a freed or reused slot. A second context
  in the same frame uploads lights but frees nothing. A profile set again before the free keeps its slot. The backward
  loop over the allocator's dense order is correct for swap-back releases; `_profileSlotRange` is recomputed
  correctly; IDs stay below 65535, so slots fit 16 bits.
- **Handles.** A dead, pending-removal, foreign-store or null handle returns false from `SetProfile` and
  `TryGetProfile`; `SetSpotLight` / `SetPointLight` keep the slot (`Pack` writes 0, the pool restores it).
- **Release.** `ReleaseNative` (store disabled, `ReleaseAll`, play mode switch, code unload) disposes the table,
  clears the managed array and resets the range; every reader guards on `_allocated`; the epoch kills old handles;
  the passes' per-slot state (`_boundKeys`) can't serve a new profile in a reused slot (`CanDrawInstead` compares the
  profile identity).
- **Destroyed profiles.** Set: none (slot 0). Read: null. The map entry is removed by the stored identity when the
  slot is freed. The passes flag such lights 0 at once and request the Scattering slice (point) or nothing (spot) at
  the next settle.
- **One profile on both types.** One slot, counts per type, each pass requests only slots its type uses, the slice is
  shared when both passes use the same table.
- **Generation and culling reuse.** `SetProfile`, the flush and a slot free bump `Generation`; both passes put their
  flag version in the reuse key, and it changes for a bit toggle, a color mode change, a destroyed profile and the
  closed form switch. The culler copies the flags, and `SetProfile` completes the readers before writing `Lights`.
- **Degrade rules.** Profiles off: no profile slices, every flag 0 (point: closed form or the Scattering slice).
  Colors off: chord slice, monochrome class, white color texels. The four combinations of Point Light Lookup Table and
  Point Light Profiles each draw only variants their stripping pattern keeps; the spot profile values follow the two
  spot bits. `SanitizeSettings` keeps the new bits; the dev renderer's mask (33357831) has all six.
- **Cost without profiles.** Slot range 1: one-iteration loops, no class partition job, no remap rebuild, no managed
  allocation on any per-camera path read.
- **Components.** Profile set while disabled is applied on registration; a re-registration (pool or store change,
  Light type change) applies it again; an Inspector edit or Undo goes through `OnValidate` to `UpdateData`; prefab
  assets never register; a linked light with its Light off applies the profile when it registers.
- **Editor.** `BeginProperty` / mixed values / multi-object writes are right; the status box warns per bit and per
  renderer, Colors only where Profiles is on.
- **Style.** Member order in `LightStore.Profiles.cs`, every field in `LightStore.cs`, `in` handles, bool results
  instead of exceptions, `== false`, `math` (no `Mathf`), `UnityObjectId` instead of instance IDs.

## Seen nearby, older than this change

- `FulumaPointLightRenderPass.cs:1233` pads the remap texture with slice 0, the spot pass (`:2032`) with -1 (the
  sentinel the shaders skip on).
- The spot pass's `_drawsGradients` comes from the flags, not from an existing colored slice, so the colored class
  can be drawn (every light skipped by the sentinel) before the colored table has a texture bound
  (`FulumaSpotLightRenderPass.cs:1399`, `:2115-2116`). The point pass guards this case.
