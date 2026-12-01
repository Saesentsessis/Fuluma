---
tags: [fuluma]
max_turns: 40
timeout_seconds: 900
allowed_tools: [Read, Glob, Grep, Bash]
---

Since we updated Fuluma to 0.3.0 for its OpenGL ES support, our Android build shows the fake spot lights fine on the newer test phones, but on our two older ones the Depot scene has no beams at all. No Fuluma errors in logcat on them. Everything else in the scene renders. Last sprint someone trimmed the Android build to cut shader variants. I copied ProjectSettings, Assets/Settings, the scene, the Fuluma lines of the build log and the start of logcat from one of the older phones into the current folder. Why are the lights gone there?

Input files: ProjectSettings/QualitySettings.asset, ProjectSettings/GraphicsSettings.asset, ProjectSettings/FulumaSettings.asset, Assets/Settings/URP.asset, Assets/Settings/URP-Renderer.asset, Assets/Scenes/Depot.unity, build-log-fuluma.txt, logcat-older-phone.txt, plus .meta files
