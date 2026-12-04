# Fake Light (Linked)

Component: `LinkedFakeLight` (**GameObject > Light > Volumetric > Fake Spot Light (Linked)** or **Fake Point Light (Linked)**, which create a spot or point `Light` with it, or **Add Component > Light > Volumetric > Fake Light (Linked)** on a GameObject with a `Light`)

A fake volumetric light that follows a Unity `Light` on the same GameObject: its type, color, color temperature,
intensity, range and spot angles. Spot and point lights.

<!-- Image: a Unity spot Light with Fake Light (Linked), its glow in the Scene view, and both inspectors. -->

## Overview

The component reads the `Light` on its GameObject and keeps a matching fake light in its store: a fake spot light
for a spot Light, a fake point light for a point Light. It copies:

- **Color** from the Light's color, with its color temperature applied when the project and the Light use color
  temperature.
- **Intensity** is the Light's intensity times **Intensity Multiplier**, so a beam's brightness isn't tied to how
  brightly the Light lights surfaces.
- **Range** from the Light, and for spot lights the **spot angle** and **inner spot angle**.

> [!NOTE]
> **Scale is ignored**, as for every light: position and rotation only.

The fake light exists only while the `Light` component is enabled and of type Spot or Point: switching the Light
off, or to a directional or area type, removes it, and switching it back adds it again. Switching between Spot and
Point replaces the fake light with one of the new type.

> [!NOTE]
> **Spot and point lights only, and only while the Light is on.** Directional and area Lights have no fake light.

> [!NOTE]
> **Prefab assets** don't register; their instances do, once enabled in a scene.

The Unity Light keeps lighting surfaces, and costing, as usual. For glow without surface lighting, use
[Fake Spot Light](FakeSpotLight.md) or [Fake Point Light](FakePointLight.md) instead.

## Properties

| Property             | Description                                                                                                                                                                                                                                                                                                                           | Default     | Range                    | Runtime change                    |
|----------------------|---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|-------------|--------------------------|-----------------------------------|
| Sync Mode            | Every Frame: the Light's values are checked every frame, right before the upload, and only changes are pushed (a few native property reads per light and frame). Editor Only: checked every frame in the Editor outside play mode; in play mode and in players only on enable and when `Refresh()` is called, with no per-frame cost. | Every Frame | Every Frame, Editor Only | Immediate                         |
| Profile              | The fake light's profile index (`SpotLightData.Profile` or `PointLightData.Profile`): 1 is the first entry of the render feature's Spot or Point Light Profiles, 0 its Scattering settings. Kept when the Light's type changes. | 0 | 0 to 65535 | Immediate |
| Intensity Multiplier | The fake light's intensity is the Light's intensity times this.                                                                                                                                                                                                                                                                       | 1           | ≥ 0                      | Immediate                         |
| Override Store       | Light store to register the light in. Empty: the default store (`LightStore.Default`).                                                                                                                                                                                                                                                | None        | Any Light Store          | Re-registers the light            |
| Sync Transform       | On: the light follows its Transform every frame (dynamic). Off: it is static and moves only when `ApplyTransform()` is called.                                                                                                                                                                                                        | Off         |                          | Re-registers the light (new pool) |
| Clip Boxes           | Four slots, each a clip box and its role (Keep or Subtract), as on [Fake Spot Light](FakeSpotLight.md).                                                                                                                                                                                                                               | All unused  | 4 slots                  | Immediate                         |

> [!IMPORTANT]
> **Editor Only and runtime changes.** In play mode and in players, an Editor Only light ignores changes to its
> Light, including switching it on or off, until `Refresh()` is called.

> [!IMPORTANT]
> **Static by default.** With Sync Transform off, moving the GameObject from code needs `ApplyTransform()`. In the
> Editor outside play mode, moves made with the Scene view tools, the Inspector or undo apply by themselves.

## Scripting

| Member                                                                           | Description                                                                                                                                                                            |
|----------------------------------------------------------------------------------|----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| `Light`                                                                          | The Unity `Light` this component follows.                                                                                                                                              |
| `HasFakeLight`                                                                   | Whether the Light currently has a fake light (enabled, and a spot or point light).                                                                                                     |
| `Refresh()`                                                                      | Copies the Light's current values now; adds or removes the fake light if the Light was switched on or off or changed type. Needed with Editor Only after changing the Light from code. |
| `SyncMode`, `IntensityMultiplier`, `Profile`                                              | As in the Inspector.                                                                                                                                                                   |
| `OverrideStore`, `SyncTransform`, `ClipBoxes`, `ApplyTransform()`, `ApplyData()` | As on [Fake Spot Light](FakeSpotLight.md).                                                                                                                                             |

Changing a linked Light from code in Editor Only mode:

```C#
using Saesentsessis.Fuluma.Rendering.Components;
using UnityEngine;

public static void SetLampColor(LinkedFakeLight linked, Color color)
{
    linked.Light.color = color;
    linked.Refresh(); // Editor Only doesn't poll in play mode; Every Frame would pick this up by itself.
}
```
