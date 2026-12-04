# Spot Light Profile

Asset (`ScriptableObject`): `SpotLightProfile`, created from **Assets > Create > Saesentsessis > Fuluma > Spot Light
Profile**

A [Light Profile](LightProfile.md) plus the shape of a spot light's penumbra. Everything a Light Profile has (source,
anisotropy, radial profile, raw table, color) applies to spot lights the same way; this page covers what is specific to
spot lights.

![A Spot Light Profile with a Model source (anisotropy 0.333), a cyan-to-red two-color gradient with a wavy Blend curve and a wavy Angular Profile, and its preview: the lookup table slice tinted by the gradient](https://raw.githubusercontent.com/Saesentsessis/Fuluma/main/resources/images/SpotLightProfileInspector.png)

## Using spot light profiles

1. Set the profile as the **Profile** of a Fake Spot Light or Fake Light (Linked), or with
   `LightStore.SetProfile(light, profile)` from code, as for any [Light Profile](LightProfile.md#using-profiles). A
   plain Light Profile works on spot lights too: it draws with the default penumbra below.
2. **None** (the default) draws the light unprofiled, with the feature's **Scattering** settings. On a point light, a
   Spot Light Profile draws as a plain Light Profile (its Angular Profile has no effect there).
3. The render feature draws profiled spot lights while its **Spot Light Profiles** fidelity feature is on, and their
   two-color gradients while **Spot Light Profile Colors** is on too (both on by default). Off, the lights draw
   unprofiled, or monochrome.

## Angular Profile

The penumbra's brightness from the inner cone (0) to the outer cone (1). Values are clamped to 0..1; the inner cone is
always full brightness, so the curve should start at 1. The default, `(1 − x)²`, is the penumbra of spot lights without a
profile.

- A curve that drops straight to 0 gives a hard-edged beam; one that stays at 1 and falls late, a wide bright core with
  a thin soft rim; a dip and rise, a ring.
- Editing the curve rebakes nothing: it only refits the profile's rows of the small per-profile textures, on the next
  frame. A curve edited in place (not through `AngularProfile`'s setter) needs `MarkChanged()`.

## How profiled spot lights draw

A profiled spot light draws through the [lookup table](LookupTables.md) with its profile's slice, whatever the feature's
**Spot Light Lookup Table** says:

- **Accurate** LODs: the part of each view ray inside the inner cone exactly (a table difference), the penumbra from
  table differences times Simpson's mean of the angular profile: within about 3.5% per pixel of the exact integral, 1%
  on average.
- **Fast** LODs: one table difference over the whole ray times a weighted mean of the angular profile along it (about
  3-9% on average).
- **Color**: a Two-Color Gradient colors profiled spot lights as it does point lights: the colored table read in place
  of the chord table (one fetch, both integrals), the same accuracy per channel.

## Cost

- Culling draws profiled lights apart from the others, with their own shader variants (keywords `_FULUMA_SPOT_PROFILE`,
  `_FULUMA_SPOT_PROFILE_2COLOR`); unprofiled lights draw exactly as without profiles.
- Per pixel up to six table and nine angular profile fetches (fewer on rays that miss the inner cone). Measured on two
  Mali phones with every light profiled: 5-25% more GPU time than unprofiled Accurate.
- Memory: each profile in use takes a lookup table slice (128 KB at the default 128 rows; a colored one a colored-table
  slice, 256 KB), plus a row of two small textures per profile (the angular profile and its fit).

> [!NOTE]
> Player builds with Automatic stripping keep the profiled spot light variants while the render feature has **Spot
> Light Profiles** on, and the two-color ones while **Spot Light Profile Colors** is on too, whatever profiles the
> lights use, so profiles set at runtime draw in players. A feature that never draws spot light profiles can turn
> them off to build fewer variants.
