# Bibui.Gl

Bibui's GL layer: `EglContext`, an EGL display, config and context (desktop
OpenGL 3.3 core, or OpenGL ES 3.0 with an sRGB window surface:
`GlContextKind`), which a platform's window presents with and a test draws
with when it has no window; `GlTarget`, the GL framebuffer a platform presents;
`GlTextures`, the GL texture calls a renderer on that context makes its
textures with; and `GlCpuFramebuffer`, CPU memory a renderer draws into, shown
on the framebuffer as one texture. It has its own GL and EGL bindings, written from
Khronos' `GL/glcorearb.h`, `GLES3/gl3.h` and `EGL/egl.h` for only the functions
bibui calls, and loads GL's through the loader the platform gives
(`eglGetProcAddress`, `glfwGetProcAddress`). No window, no renderer, and no
third-party package of its own.

`Bibui.Platform.Wayland` (`window.Gl`) and `Bibui.Platform.Silk`
(`SilkGl.Target(window)`) make a `GlTarget`; `Bibui.Raster.Gl`'s `GlRenderer`
and `Bibui.Raster.Skia`'s `SkiaGlRenderer` draw into it, and a CPU renderer
draws into a `GlCpuFramebuffer` on it. An app references the window and the renderer; this
comes with them.

Part of bibui, a code-first native UI library for .NET:
<https://github.com/Navisurg/bibui>. Licensed under Apache-2.0.
