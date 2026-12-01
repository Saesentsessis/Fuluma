---
type: llm
focus: trace
weight: 1
---

Explains why only the older phones are affected: they run OpenGL ES (from the logcat), where GPU Buffer Type Auto uses constant buffers, while the newer phones run Vulkan with structured buffers, whose variants were kept
