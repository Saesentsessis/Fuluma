---
tags: [fuluma]
max_turns: 40
timeout_seconds: 900
allowed_tools: [Read, Glob, Grep, Bash]
---

We updated Fuluma to 0.4.0 for the light profiles and made a Light Profile, "Lantern Haze": a two-color gradient (orange core into a blue edge) with anisotropy 0.6. It's assigned to the three Fake Point Lights over the market stalls and to the stall's Fake Spot Light. In the Game view nothing changed at all: the lanterns are still plain white blobs, and dragging the profile's anisotropy or colors does nothing. Deleting and re-adding the profile didn't help. I put the project files (packages manifest, settings, render pipeline assets, the profile, the Market scene) into the current folder. Is the profile broken?

Input files: Packages/manifest.json, ProjectSettings/QualitySettings.asset, ProjectSettings/GraphicsSettings.asset, Assets/Rendering/Market URP.asset, Assets/Rendering/Market URP Renderer.asset, Assets/Lighting/Lantern Haze.asset, Assets/Scenes/Market.unity, plus .meta files
