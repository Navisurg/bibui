# Bibui.Gl

Bibui's GL layer: `GlTarget`, the GL framebuffer a platform presents;
`GlTextures`, the GL texture calls a renderer on that context makes its
textures with; and `GlCpuFramebuffer`, CPU memory a renderer draws into, shown
on the framebuffer as one texture. It has its own GL bindings, written from
Khronos' `GL/glcorearb.h` for only the functions it calls, and loads them through the
loader the platform gives (`eglGetProcAddress`, `glfwGetProcAddress`). No
window, no renderer, and no third-party package of its own.

`Bibui.Platform.Wayland` (`window.Gl`) and `Bibui.Platform.Silk`
(`SilkGl.Target(window)`) make a `GlTarget`; `Bibui.Raster.Skia`'s
`SkiaGlRenderer` draws into it, and a CPU renderer draws into a
`GlCpuFramebuffer` on it. An app references the window and the renderer; this
comes with them.

Part of bibui, a code-first native UI library for .NET:
<https://github.com/Navisurg/bibui>. Licensed under Apache-2.0.
