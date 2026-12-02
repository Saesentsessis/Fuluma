# Fake Point Light

Component: `FakePointLight` (**GameObject > Light > Volumetric > Fake Point Light**, or **Add Component > Light > Volumetric > Fake Point Light**)

A standalone fake volumetric point light: a glowing sphere around the GameObject's position, drawn by the Fuluma
render feature. It needs no Unity `Light`.

<!-- Image: a selected Fake Point Light: its three-circle gizmo with the six range handles, and its inspector with the status box. -->

## Overview

The light registers in its store while the component is enabled and the render feature drawing that store draws
it. In the Scene view a point light shows its sphere as three circles (one per axis plane), in the light's color; the
selected light adds six dots on the axes to drag its range. The inspector starts with a status box saying where the
light is registered and which renderers draw it.

> [!NOTE]
> **Only the position matters.** A point light has no orientation, and scaling the GameObject doesn't resize the
> sphere (use Range). Clip boxes, by contrast, follow their Transform's scale.

> [!NOTE]
> **Prefab assets** don't register; their instances do, once enabled in a scene.

The glow's brightness is the product of **Intensity**, the color's alpha and the render feature's **Light
Intensity**; all three scale it linearly. The glow fades with distance from the light and is zero at **Range**. Point
lights share the render feature's Scattering settings with spot lights.

For a fake light that follows an existing Unity point `Light`, use [Fake Light (Linked)](LinkedFakeLight.md).

## Properties

| Property                   | Description                                                                                                                                                                                                                                         | Default        | Range           | Runtime change                    |
|----------------------------|-----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|----------------|-----------------|-----------------------------------|
| Data > Color               | Light color. Its alpha is an extra brightness multiplier (0 = off, 1 = full), for example to fade a light without touching its intensity; the line under the field shows the resulting brightness.                                                  | White, alpha 1 | RGBA8           | Immediate                         |
| Data > Intensity           | Brightness multiplier (HDR). Stored as a half on the GPU: up to about 65504, with about three significant digits.                                                                                                                                   | 1              | ≥ 0             | Immediate                         |
| Data > Range               | Distance from the light at which the glow fades to zero and the volume ends.                                                                                                                                                                        | 5              | ≥ 0             | Immediate                         |
| Data > Profile             | The [Light Profile](LightProfile.md) the light draws with: 0 is the render feature's own Scattering settings, 1 and up its Point Light Profiles. Picked from a searchable list of the profiles of the feature drawing the light's store, with each one's lookup table as a preview; the line under it says what the light draws with (or why it is unused). Only drawn with the feature's Point Light Lookup Table; an index past the list draws as 0. | 0 | 0-65535 | Immediate |
| Override Store             | Light store to register the light in. Empty: the default store (`LightStore.Default`).                                                                                                                                                              | None           | Any Light Store | Re-registers the light            |
| Sync Transform             | On: the light follows its Transform every frame (dynamic). Off: it is static and moves only when `ApplyTransform()` is called. See [Static vs Dynamic Lights](../README.md#static-vs-dynamic-lights).                                               | Off            |                 | Re-registers the light (new pool) |
| Clip Boxes                 | Four slots, each a clip box and its role (Keep or Subtract), as on [Fake Spot Light](FakeSpotLight.md). See [Clip Boxes](../README.md#clip-boxes).                                                                                                  | All unused     | 4 slots         | Immediate                         |

> [!IMPORTANT]
> **Static by default.** With Sync Transform off, moving the GameObject from code doesn't move the light until
> `ApplyTransform()` is called. In the Editor outside play mode, moves made with the Scene view tools, the Inspector or
> undo apply by themselves, like Unity's static objects can still be moved while editing.

## Scripting

| Member                           | Description                                                                                  |
|----------------------------------|----------------------------------------------------------------------------------------------|
| `Data`                           | The light settings (`PointLightData`); setting it pushes them to the store at once.          |
| `OverrideStore`, `SyncTransform` | As in the Inspector.                                                                         |
| `ClipBoxes`                      | The four clip box slots (`ClipBoxSlots`, a struct); assign a changed copy to apply it.       |
| `ApplyTransform()`               | Copies the current position into the store (static lights only).                             |
| `ApplyData()`                    | Pushes the serialized settings to the store, after changing them by other means than `Data`. |

Growing a light's range:

```C#
using Saesentsessis.Fuluma.Rendering.Components;

public static void SetRange(FakePointLight light, float range)
{
    var data = light.Data;
    data.Range = range;
    light.Data = data; // Pushed to the store immediately.
}
```
