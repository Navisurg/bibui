using System.Numerics;
using static Bibui.Gl.GlFunctions;

namespace Bibui.Gl;

// The submit's part of layers and blur (#144, section 10): the blur program,
// made and deleted beside each other, and the commands that are not draws of
// batches: a pass of the blur, a copy between targets, the blend state. What
// they do is decided by the build (GpuFrameLayers.cs); this carries it out.
public sealed unsafe partial class GlRenderer
{
    // The blur program and the vertex array its quad is drawn with (it reads no attribute): made by Make, deleted by Dispose.
    private uint _blurProgram, _blurArray;
    private int _blurPass, _blurTaps;               // u_pass and u_taps

    private void MakeBlur(string version)
    {
        uint vs = Shader(GL_VERTEX_SHADER, version + GlShaders.Blur + "\n" + GlShaders.BlurVertex);
        uint fs = Shader(GL_FRAGMENT_SHADER, version + GlShaders.Blur + "\n" + GlShaders.BlurFragment);
        uint p = _gl.glCreateProgram();
        _gl.glAttachShader(p, vs);
        _gl.glAttachShader(p, fs);
        _gl.glLinkProgram(p);
        _gl.glDeleteShader(vs);
        _gl.glDeleteShader(fs);
        int ok;
        _gl.glGetProgramiv(p, GL_LINK_STATUS, &ok);
        if (ok == 0)
        {
            string log = Log(p, program: true);
            _gl.glDeleteProgram(p);
            throw new InvalidOperationException($"The GL renderer's blur program did not link: {log}");
        }
        _blurProgram = p;
        _gl.glUseProgram(p);
        _gl.glUniform1i(Uniform(p, "u_source\0"u8), 1);
        fixed (byte* block = "FrameTable\0"u8)
        {
            uint index = _gl.glGetUniformBlockIndex(p, block);
            if (index != GL_INVALID_INDEX) _gl.glUniformBlockBinding(p, index, 0);
        }
        _blurPass = Uniform(p, "u_pass\0"u8);
        _blurTaps = Uniform(p, "u_taps\0"u8);
        _gl.glUseProgram(0);
        uint a;
        _gl.glGenVertexArrays(1, &a);
        _blurArray = a;
    }

    private void DisposeBlur()
    {
        if (_blurProgram != 0) _gl.glDeleteProgram(_blurProgram);
        uint array = _blurArray;
        if (array != 0) _gl.glDeleteVertexArrays(1, &array);
        (_blurProgram, _blurArray) = (0, 0);
    }

    // One pass of the blur program: from layer c.Layer's extent (c.W × c.H
    // texels) into layer c.To's, of that extent over the pass's texels per
    // texel. Unblended: a pass writes every texel of its extent. Binds no
    // target again; the frame's next command is a Target.
    private void BlurPass(in GpuCommand c)
    {
        var from = _layerTargets[c.Layer - 1]!;
        var to = _layerTargets[c.To - 1]!;
        int step = (int)c.Pass.Z;
        _gl.glDisable(GL_BLEND);
        _gl.glUseProgram(_blurProgram);
        _gl.glBindVertexArray(_blurArray);
        _gl.glBindBufferBase(GL_UNIFORM_BUFFER, 0, _tableBuffer);
        _gl.glActiveTexture(GL_TEXTURE0 + 1);
        _gl.glBindTexture(GL_TEXTURE_2D, from.Texture);
        _gl.glBindSampler(1, _linear);
        _gl.glBindFramebuffer(GL_FRAMEBUFFER, to.Framebuffer);
        _gl.glViewport(0, 0, c.W / step, c.H / step);
        _gl.glUniform4f(_blurPass, c.Pass.X, c.Pass.Y, c.Pass.Z, c.Pass.W);
        _gl.glUniform4f(_blurTaps, c.First, c.Count, c.W, c.H);
        _gl.glDrawArraysInstanced(GL_TRIANGLE_STRIP, 0, 4, 1);
        _gl.glEnable(GL_BLEND);
        Draws++;
    }

    // A rect of a layer (or the window) into the target drawn into now. Both
    // rects are px from their framebuffer's top-left; GL's rows are bottom up.
    private void Copy(in GpuCommand c, ReadOnlySpan<GpuLayer> layers)
    {
        uint read = c.Layer == 0 ? _target.Framebuffer : _layerTargets[c.Layer - 1]!.Framebuffer;
        int readHeight = c.Layer == 0 ? _target.Height : layers[c.Layer - 1].H;
        int gy = readHeight - (c.Y + c.H), ty = _targetHeight - (c.ToY + c.H);
        _gl.glBindFramebuffer(GL_READ_FRAMEBUFFER, read);
        _gl.glBindFramebuffer(GL_DRAW_FRAMEBUFFER, _targetFramebuffer);
        _gl.glBlitFramebuffer(c.X, gy, c.X + c.W, gy + c.H, c.ToX, ty, c.ToX + c.W, ty + c.H, GL_COLOR_BUFFER_BIT, GL_NEAREST);
        _gl.glBindFramebuffer(GL_FRAMEBUFFER, _targetFramebuffer);
    }

    // The blend the draws that follow use: premultiplied over (the frame's
    // state); Screen, s + d·(1 − s) on every channel; Plus, clamped by the
    // target; or the shader's result as it is, for a mode it computed.
    private void Blend(GpuBlend blend)
    {
        switch (blend)
        {
            case GpuBlend.Screen: _gl.glBlendFunc(GL_ONE, GL_ONE_MINUS_SRC_COLOR); break;
            case GpuBlend.Plus: _gl.glBlendFunc(GL_ONE, GL_ONE); break;
            case GpuBlend.Replace: _gl.glBlendFunc(GL_ONE, GL_ZERO); break;
            default: _gl.glBlendFunc(GL_ONE, GL_ONE_MINUS_SRC_ALPHA); break;
        }
    }
}
