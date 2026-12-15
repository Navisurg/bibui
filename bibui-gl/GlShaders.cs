namespace Bibui.Gl;

/// <summary>
/// The rect program's source (#144): one vertex shader and one
/// fragment shader, a kind per instance. Compiled twice, the vertex stage
/// reading the shape stream's 48-byte instances or, with
/// <c>GLYPH_STREAM</c> defined, the glyph stream's 16-byte ones. The fragment
/// stage is one source for both; with <c>GLYPH_STREAM</c> only its glyph
/// branch is compiled, since a glyph batch holds nothing else, and a glyph's
/// cell then costs a texel fetch and the clip, not the registers of every
/// kind. A glyph batch samples one atlas page, so the colour page's glyphs
/// are a third compile, with <c>COLOR_PAGE</c> defined too: the coverage
/// glyphs' code is not made to branch on a page it never samples. GLSL ES
/// 3.00, and GLSL 3.30 core with the version line swapped
/// (<see cref="VersionFor"/>): the two differ in nothing else this uses.
///
/// <para><b>What the shader assumes</b> (the CPU makes it so, per instance):
/// a rect is sorted, radii are clamped to half its sides and not negative, a
/// stroke is at least the hairline's width, nothing is NaN, and an instance
/// with no area is not written. Clip, transform and palette rows index the
/// frame table, a uniform block of <c>TABLE_ROWS</c> rows (defined at compile
/// time from the context's limit), whose row 0 is "no clip" (a rect far past
/// any target); a transform row of 0 is the identity, read by no fetch.</para>
///
/// <para><b>Colour: linear light for text only</b> (#144's text policy;
/// #164). Every colour enters as sRGB values, straight alpha, and is
/// premultiplied here in sRGB values (instance colours in the vertex stage,
/// texels after filtering); the output is premultiplied sRGB colour times
/// coverage, blended ONE, ONE_MINUS_SRC_ALPHA into a framebuffer that stores
/// sRGB values, so alpha, fades, gradients and layers blend in sRGB values,
/// as browsers and Skia do. Text alone blends in linear light: a glyph's
/// coverage is corrected from its colour's luminance (<c>textCoverage</c>) so
/// that the sRGB blend gives what a linear blend over an opaque ground of the
/// opposite lightness (white under dark text, black under light) gives.
/// A colour glyph (an emoji, from the colour page) is not coverage: its
/// premultiplied texels are drawn as they are, at the text colour's alpha.</para>
/// </summary>
internal static class GlShaders
{
    // The kinds, the low byte of an instance's kind word; flags are the high byte.
    public const int KindRect = 0;      // a rounded rect, filled
    public const int KindBorder = 1;    // a rounded rect's stroke: the ring between it outset and inset by half the stroke
    public const int KindSegment = 2;   // a line from (x0, y0) to (x1, y1), stroke wide, with its caps
    public const int KindImage = 3;     // a texture slot, scaled into the rect
    public const int KindLookup = 4;    // a texture slot drawn through a table slot (TextureLookup)
    public const int KindShadow = 5;    // a rounded rect blurred by soft (a Gaussian's sigma), in closed form
    public const int KindGlyph = 6;     // a glyph stream instance: an atlas cell's coverage, or colour on the colour page
    public const int KindCell = 7;      // a coverage cell in a texture slot (a glyph too large for the atlas)
    public const int KindPath = 8;      // a path's coverage cell, in the texture slot named by Extra's bits 16..19, with the paint's colour or gradient

    public const int FlagAliased = 1;   // coverage is all or nothing, as an unantialiased paint draws
    public const int FlagLinear = 2;    // the colour is a linear gradient's ramp row
    public const int FlagRadial = 4;    // the colour is a radial gradient's ramp row
    public const int FlagRound = 8;     // a segment's caps are round
    public const int FlagSquare = 16;   // a segment's caps are square
    public const int FlagNearest = 32;  // the image is sampled nearest (the slot's sampler says so too)
    public const int FlagFiltered = 64; // a path's cell is read between texels: a blurred cell, drawn scaled up when halved

    // An image's format, in the paint word's bits 8..11: how its texels become colour.
    public const int FormatRgba8 = 0, FormatR8 = 1, FormatRg8 = 2, FormatA8 = 3, FormatBgra8 = 4, FormatLayer = 5;

    /// <summary>The version line: GLSL ES 3.00 on an OpenGL ES context (<see cref="GlFunctions.Es"/>), or 3.30 core on a desktop one.</summary>
    public static string VersionFor(bool es) => es ? "#version 300 es\n" : "#version 330 core\n";

    /// <summary>
    /// The blur program (#144): one pass of a separable Gaussian,
    /// drawn as one quad over a layer's extent, from another layer. Each texel
    /// drawn is the centre tap times its weight, plus pairs of taps either
    /// side along the pass's direction, each pair one linear fetch between two
    /// texels (an offset and weight a row of the frame table). With two source
    /// texels a texel drawn and only the centre tap, the same pass halves its
    /// source with a 2×2 box. Taps beyond the source's extent read nothing:
    /// what the target held before is not the source's. A tap inside the
    /// extent reads at most its edge texel (its coordinate clamped half a
    /// texel in), since a linear fetch within half a texel of the edge would
    /// blend in the texel past it: a pooled target holds other data there,
    /// and after a halving, the full-resolution source. The edge texels are
    /// the pad, transparent, so the Gaussian's tail is unchanged. A layer holds
    /// premultiplied sRGB values, so a pass sums them, as Skia's blur does
    /// (#164: linear light for text only). The frame table is the rect
    /// program's.
    /// </summary>
    public const string Blur = """
        precision highp float;
        precision highp int;
        precision highp sampler2D;

        layout(std140) uniform FrameTable { vec4 u_rows[TABLE_ROWS]; };
        uniform sampler2D u_source;
        uniform vec4 u_pass;    // the direction (x, y); source texels per texel drawn (1, or 2 to halve); the centre tap's weight
        uniform vec4 u_taps;    // the pairs' first row and count; the source's extent in texels (w, h)
        """;

    public const string BlurVertex = """
        void main()
        {
            vec2 corner = vec2(float(gl_VertexID & 1), float(gl_VertexID >> 1));
            gl_Position = vec4(corner * 2.0 - 1.0, 0.0, 1.0);
        }
        """;

    public const string BlurFragment = """
        out vec4 o_color;

        vec4 tap(vec2 t, vec2 size)
        {
            return all(greaterThanEqual(t, vec2(0.0))) && all(lessThanEqual(t, u_taps.zw)) ? texture(u_source, clamp(t, vec2(0.5), u_taps.zw - 0.5) / size) : vec4(0.0);
        }

        void main()
        {
            vec2 size = vec2(textureSize(u_source, 0));
            vec2 t = gl_FragCoord.xy * u_pass.z;
            vec4 sum = tap(t, size) * u_pass.w;
            int first = int(u_taps.x), count = int(u_taps.y);
            for (int i = 0; i < count; i++)
            {
                vec4 pair = u_rows[first + i];
                vec2 d = u_pass.xy * pair.x;
                sum += (tap(t + d, size) + tap(t - d, size)) * pair.y;
            }
            o_color = sum;
        }
        """;

    public const string Common = """
        precision highp float;
        precision highp int;
        precision highp sampler2D;

        #define K_RECT 0
        #define K_BORDER 1
        #define K_SEGMENT 2
        #define K_IMAGE 3
        #define K_LOOKUP 4
        #define K_SHADOW 5
        #define K_GLYPH 6
        #define K_CELL 7
        #define K_PATH 8
        #define F_ALIASED 1
        #define F_LINEAR 2
        #define F_RADIAL 4
        #define F_ROUND 8
        #define F_SQUARE 16
        #define F_FILTERED 64
        #define F_GENERAL 128
        #define M_MULTIPLY 1
        #define M_OVERLAY 4
        #define M_SRC 5

        uniform vec4 u_view;            // the framebuffer's device rect: origin (x, y), size (z, w)
        layout(std140) uniform FrameTable { vec4 u_rows[TABLE_ROWS]; };   // the frame table: clips, transforms, palette, gradients
        uniform sampler2D u_atlas;      // the glyph page a batch samples: R8 coverage (page 0) or RGBA8 premultiplied colour (page 1)
        uniform sampler2D u_ramp;       // the frame's gradient ramps: RGBA8 sRGB values, 256 wide, a row each
        uniform sampler2D u_tex0, u_tex1, u_tex2, u_tex3, u_tex4, u_tex5, u_tex6, u_tex7;

        vec4 tableAt(uint i) { return u_rows[i]; }

        vec3 toLinear(vec3 c)
        {
            return mix(c / 12.92, pow((max(c, 0.0) + 0.055) / 1.055, vec3(2.4)), step(vec3(0.04045), c));
        }

        float fromLinear(float l)
        {
            return l <= 0.0031308 ? l * 12.92 : 1.055 * pow(l, 1.0 / 2.4) - 0.055;
        }

        // Straight sRGB colour to premultiplied, in sRGB values.
        vec4 premul(vec4 c) { return vec4(c.rgb * c.a, c.a); }

        // A layer's blend mode that the shader computes from a copy of what is
        // under the layer, writing the result over it (blending ONE, ZERO).
        bool replaces(int mode) { return mode == M_MULTIPLY || mode == M_OVERLAY || mode == M_SRC; }

        // What text's coverage is corrected from (#144's text policy, item 3):
        // the colour's luminance in linear light (x), the ground assumed under
        // it, white under dark text and black under light (y, the same in
        // linear light and sRGB values), and the luminance in sRGB values (z).
        vec4 textGround(vec3 srgb)
        {
            float lum = dot(toLinear(srgb), vec3(0.2126, 0.7152, 0.0722));
            float value = fromLinear(lum);
            return vec4(lum, value <= 0.5 ? 1.0 : 0.0, value, 0.0);
        }
        """;

    public const string Vertex = """
        flat out int v_kind;
        flat out int v_flags;
        flat out vec4 v_rect;
        flat out vec4 v_shape;
        flat out vec4 v_color;
        flat out vec4 v_clip;
        flat out ivec4 v_paint;
        flat out vec4 v_grad;
        flat out float v_scale;
        flat out vec4 v_text;
        out vec2 v_local;
        out vec2 v_device;
        out vec2 v_uv;

        vec4 toClip(vec2 device)
        {
            return vec4((device.x - u_view.x) / u_view.z * 2.0 - 1.0, 1.0 - (device.y - u_view.y) / u_view.w * 2.0, 0.0, 1.0);
        }

        #ifdef GLYPH_STREAM
        layout(location = 0) in ivec2 a_pos;    // the cell's top-left, whole device px
        layout(location = 1) in uvec2 a_cell;   // its top-left in the page
        layout(location = 2) in uvec2 a_size;   // its size
        layout(location = 3) in uvec2 a_ids;    // palette row, clip row
        layout(location = 4) in uvec2 a_flags;  // flags, page

        void main()
        {
            vec2 corner = vec2(float(gl_VertexID & 1), float(gl_VertexID >> 1));
            vec2 size = vec2(a_size);
            vec2 device = vec2(a_pos) + corner * size;
            gl_Position = toClip(device);
            vec4 c = tableAt(a_ids.x);
            v_kind = K_GLYPH;
            v_flags = int(a_flags.x);
            v_color = c;                    // straight: text is blended through textCoverage
            v_text = textGround(c.rgb);
            v_clip = tableAt(a_ids.y);
            v_uv = vec2(a_cell) + corner * size;
            v_device = device;
            v_local = device;
            v_scale = 1.0;
            v_rect = vec4(0.0);
            v_shape = vec4(0.0);
            v_paint = ivec4(0);
            v_grad = vec4(0.0);
        }
        #else
        layout(location = 0) in vec4 a_rect;    // the rect, or a segment's ends, in local px
        layout(location = 1) in vec4 a_shape;   // rx, ry, stroke, soft (halves)
        layout(location = 2) in vec4 a_color;   // sRGB, straight alpha
        layout(location = 3) in uvec4 a_ids;    // kind | flags << 8, clip row, paint, transform row
        layout(location = 4) in uvec4 a_uv;     // texels of the slot's texture: u0, v0, u1, v1
        layout(location = 5) in uint a_extra;   // the gradient's row of the frame table (low half); a lookup's channels; a path cell's texture slot (bits 16..19)

        void main()
        {
            vec2 corner = vec2(float(gl_VertexID & 1), float(gl_VertexID >> 1));
            int kind = int(a_ids.x & 255u);
            int flags = int(a_ids.x >> 8);
            vec4 m0 = vec4(1.0, 0.0, 0.0, 1.0);
            vec4 m1 = vec4(0.0, 0.0, 1.0, 0.0);
            if (a_ids.w != 0u)
            {
                m0 = tableAt(a_ids.w);
                m1 = tableAt(a_ids.w + 1u);
                flags |= F_GENERAL;
            }
            float scale = m1.z;
            // Grown by a device pixel for the antialiased edge, and by three sigmas of a soft edge.
            // A layer whose mode replaces what is under it is on whole pixels, untransformed, and
            // writes every pixel of its quad: it is not grown, so it writes nothing outside itself.
            float margin = 1.0 / scale + 3.0 * a_shape.w;
            if (kind == K_IMAGE && ((a_ids.z >> 8) & 15u) == 5u && replaces(int(a_extra & 255u))) margin = 0.0;
            vec2 local;
            if (kind == K_SEGMENT)
            {
                vec2 a = a_rect.xy, b = a_rect.zw, d = b - a;
                float len = length(d);
                vec2 u = len > 0.0 ? d / len : vec2(1.0, 0.0);
                vec2 n = vec2(-u.y, u.x);
                float h = a_shape.z * 0.5 + margin;
                local = a + u * mix(-h, len + h, corner.x) + n * mix(-h, h, corner.y);
            }
            else
            {
                float grow = margin + (kind == K_BORDER ? a_shape.z * 0.5 : 0.0);
                local = mix(a_rect.xy - grow, a_rect.zw + grow, corner);
            }
            vec2 device = vec2(m0.x * local.x + m0.z * local.y + m1.x, m0.y * local.x + m0.w * local.y + m1.y);
            gl_Position = toClip(device);
            v_kind = kind;
            v_flags = flags;
            v_rect = a_rect;
            v_shape = a_shape;
            v_scale = scale;
            // A coverage cell is text: straight, blended through textCoverage. Anything else premultiplied in sRGB values.
            v_color = kind == K_CELL ? a_color : premul(a_color);
            v_text = kind == K_CELL ? textGround(a_color.rgb) : vec4(0.0);
            v_clip = tableAt(a_ids.y);
            v_local = local;
            v_device = device;
            v_uv = vec2(0.0);
            if (kind == K_IMAGE || kind == K_LOOKUP || kind == K_CELL || kind == K_PATH)
                v_uv = mix(vec2(a_uv.xy), vec2(a_uv.zw), (local - a_rect.xy) / max(a_rect.zw - a_rect.xy, vec2(1e-6)));
            v_paint = ivec4(int(a_ids.z), int(a_extra), 0, 0);
            v_grad = (flags & (F_LINEAR | F_RADIAL)) != 0 ? tableAt(a_extra & 0xFFFFu) : vec4(0.0);
        }
        #endif
        """;

    public const string Fragment = """
        flat in int v_kind;
        flat in int v_flags;
        flat in vec4 v_rect;
        flat in vec4 v_shape;
        flat in vec4 v_color;
        flat in vec4 v_clip;
        flat in ivec4 v_paint;
        flat in vec4 v_grad;
        flat in float v_scale;
        flat in vec4 v_text;
        in vec2 v_local;
        in vec2 v_device;
        in vec2 v_uv;
        out vec4 o_color;

        // Text's coverage a (the glyph's, times its colour's alpha and the
        // clip's) corrected so that blending the colour in sRGB values gives
        // what a linear blend gives over the ground textGround assumed: the
        // sRGB value of that linear blend, as a share of the way from the
        // ground to the colour. A colour as light as its ground keeps a.
        float textCoverage(float a)
        {
            float span = v_text.z - v_text.y;
            if (abs(span) < 1.0 / 255.0) return a;
            return clamp((fromLinear(mix(v_text.y, v_text.x, a)) - v_text.y) / span, 0.0, 1.0);
        }

        // The share of the pixel around p inside an axis-aligned rect: exact, for edges at any fraction.
        float boxCov(vec2 p, vec4 r)
        {
            vec2 o = clamp(min(p + 0.5, r.zw) - max(p - 0.5, r.xy), 0.0, 1.0);
            return o.x * o.y;
        }

        float sdBox(vec2 p, vec2 c, vec2 h)
        {
            vec2 q = abs(p - c) - h;
            return length(max(q, 0.0)) + min(max(q.x, q.y), 0.0);
        }

        // The share of the pixel around p inside a rounded rect, in device px,
        // for a pixel near a corner: exact across x in each of 8 rows of the
        // pixel, each row's span of the rect taken at the middle of the part of
        // the row inside it, so straight edges stay exact. Rows where the arc
        // is steeper than 45 degrees, columns (the same, transposed) where it is
        // flatter, so an arc is off its area by less than 1/32 at any radius.
        float cornerRows(vec2 p, vec4 r, vec2 rad)
        {
            float sum = 0.0;
            for (int k = 0; k < 8; k++)
            {
                float lo = max(p.y - 0.5 + float(k) * 0.125, r.y), hi = min(p.y - 0.375 + float(k) * 0.125, r.w);
                if (hi <= lo) continue;
                float y = (lo + hi) * 0.5;
                float dy = max(max(r.y + rad.y - y, y - (r.w - rad.y)), 0.0) / rad.y;
                float inset = rad.x * (1.0 - sqrt(max(0.0, 1.0 - dy * dy)));
                sum += (hi - lo) * clamp(min(p.x + 0.5, r.z - inset) - max(p.x - 0.5, r.x + inset), 0.0, 1.0);
            }
            return sum;
        }

        // A rounded rect's coverage: exact along its straight edges and
        // sampled across its corners when the instance is in device px; a
        // one-pixel ramp of its distance where it is transformed. An
        // elliptical corner's distance is its implicit function over its
        // gradient's length.
        float rrectCov(vec2 p, vec4 r, vec2 rad)
        {
            if (r.z <= r.x || r.w <= r.y) return 0.0;
            vec2 c = (r.xy + r.zw) * 0.5, h = (r.zw - r.xy) * 0.5;
            bool round = rad.x > 0.0 && rad.y > 0.0;
            vec2 q = abs(p - c) - (h - rad);
            if ((v_flags & F_GENERAL) == 0)
                return !(round && q.x > -0.5 && q.y > -0.5) ? boxCov(p, r)
                    : q.x * rad.y >= q.y * rad.x ? cornerRows(p, r, rad) : cornerRows(p.yx, r.yxwz, rad.yx);
            float cov = clamp(0.5 - sdBox(p, c, h) * v_scale, 0.0, 1.0);
            if (round && q.x > 0.0 && q.y > 0.0)
            {
                vec2 e = q / rad;
                float le = length(e);
                float d = (le - 1.0) * le / max(length(q / (rad * rad)), 1e-6);
                cov = min(cov, clamp(0.5 - d * v_scale, 0.0, 1.0));
            }
            return cov;
        }

        float segCov(vec2 p)
        {
            vec2 a = v_rect.xy, b = v_rect.zw, d = b - a;
            float len = length(d);
            vec2 u = len > 0.0 ? d / len : vec2(1.0, 0.0);
            vec2 n = vec2(-u.y, u.x);
            float w = v_shape.z * 0.5;
            float along = dot(p - a, u), across = dot(p - a, n);
            float dist;
            if ((v_flags & F_ROUND) != 0) dist = length(vec2(along - clamp(along, 0.0, len), across)) - w;
            else
            {
                float ext = (v_flags & F_SQUARE) != 0 ? w : 0.0;
                dist = sdBox(vec2(along, across), vec2(len * 0.5, 0.0), vec2(len * 0.5 + ext, w));
            }
            return clamp(0.5 - dist * v_scale, 0.0, 1.0);
        }

        // A Gaussian blur of a rounded rect (corner r, sigma s): exact for a
        // plain rect (the product of two erfs); with corners, exact across x and
        // sampled four times across y, the usual approximation.
        vec2 erf2(vec2 x)
        {
            vec2 s = sign(x), a = abs(x);
            x = 1.0 + (0.278393 + (0.230389 + 0.078108 * (a * a)) * a) * a;
            x *= x;
            return s - s / (x * x);
        }

        float shadowX(float x, float y, float s, float r, vec2 h)
        {
            float delta = min(h.y - r - abs(y), 0.0);
            float curved = h.x - r + sqrt(max(0.0, r * r - delta * delta));
            vec2 i = 0.5 + 0.5 * erf2((x + vec2(-curved, curved)) * (0.70710678 / s));
            return i.y - i.x;
        }

        float shadowCov(vec2 p, vec4 rect, float r, float s)
        {
            vec2 c = (rect.xy + rect.zw) * 0.5, h = (rect.zw - rect.xy) * 0.5;
            p -= c;
            if (r <= 0.0)
            {
                vec4 i = 0.5 + 0.5 * vec4(erf2((p.x + vec2(-h.x, h.x)) * (0.70710678 / s)), erf2((p.y + vec2(-h.y, h.y)) * (0.70710678 / s)));
                return (i.y - i.x) * (i.w - i.z);
            }
            float lo = p.y - h.y, hi = p.y + h.y;
            float start = clamp(-3.0 * s, lo, hi), end = clamp(3.0 * s, lo, hi);
            float step = (end - start) / 4.0;
            float y = start + step * 0.5, value = 0.0;
            for (int k = 0; k < 4; k++)
            {
                value += shadowX(p.x, p.y - y, s, r, h) * exp(-(y * y) / (2.0 * s * s)) / (2.50662827 * s) * step;
                y += step;
            }
            return value;
        }

        vec4 slotSample(int slot, vec2 texel)
        {
            switch (slot)
            {
                case 0: return texture(u_tex0, texel / vec2(textureSize(u_tex0, 0)));
                case 1: return texture(u_tex1, texel / vec2(textureSize(u_tex1, 0)));
                case 2: return texture(u_tex2, texel / vec2(textureSize(u_tex2, 0)));
                case 3: return texture(u_tex3, texel / vec2(textureSize(u_tex3, 0)));
                case 4: return texture(u_tex4, texel / vec2(textureSize(u_tex4, 0)));
                case 5: return texture(u_tex5, texel / vec2(textureSize(u_tex5, 0)));
                case 6: return texture(u_tex6, texel / vec2(textureSize(u_tex6, 0)));
                default: return texture(u_tex7, texel / vec2(textureSize(u_tex7, 0)));
            }
        }

        vec4 slotFetch(int slot, ivec2 t)
        {
            switch (slot)
            {
                case 0: return texelFetch(u_tex0, clamp(t, ivec2(0), textureSize(u_tex0, 0) - 1), 0);
                case 1: return texelFetch(u_tex1, clamp(t, ivec2(0), textureSize(u_tex1, 0) - 1), 0);
                case 2: return texelFetch(u_tex2, clamp(t, ivec2(0), textureSize(u_tex2, 0) - 1), 0);
                case 3: return texelFetch(u_tex3, clamp(t, ivec2(0), textureSize(u_tex3, 0) - 1), 0);
                case 4: return texelFetch(u_tex4, clamp(t, ivec2(0), textureSize(u_tex4, 0) - 1), 0);
                case 5: return texelFetch(u_tex5, clamp(t, ivec2(0), textureSize(u_tex5, 0) - 1), 0);
                case 6: return texelFetch(u_tex6, clamp(t, ivec2(0), textureSize(u_tex6, 0) - 1), 0);
                default: return texelFetch(u_tex7, clamp(t, ivec2(0), textureSize(u_tex7, 0) - 1), 0);
            }
        }

        // A texel as its format stores it (a channel it lacks reads 0, A reads 1),
        // from the RGBA the texture returns: R8 and A8 are one red channel,
        // BGRA8 was uploaded as RGBA.
        vec4 rawOf(vec4 s, int format)
        {
            if (format == 1) return vec4(s.r, 0.0, 0.0, 1.0);
            if (format == 2) return vec4(s.r, s.g, 0.0, 1.0);
            if (format == 3) return vec4(0.0, 0.0, 0.0, s.r);
            if (format == 4) return s.bgra;
            return s;
        }

        // The format's default look: R8 grey, A8 white coverage, RG8 (r, g, 0, 1), RGBA as it is.
        vec4 lookOf(vec4 raw, int format)
        {
            if (format == 1) return vec4(raw.rrr, 1.0);
            if (format == 3) return vec4(1.0, 1.0, 1.0, raw.a);
            return raw;
        }

        // A layer's premultiplied colour through the 4×5 colour matrix at row
        // (four rows of r, g, b, a coefficients, then the translations), on
        // straight sRGB values in 0..1 as the draw list defines it, so a matrix
        // makes the colour it makes on every renderer; premultiplied again.
        vec4 throughMatrix(vec4 p, uint row)
        {
            vec4 c = p.a > 0.0 ? vec4(p.rgb / p.a, p.a) : vec4(0.0);
            vec4 o = clamp(vec4(dot(tableAt(row), c), dot(tableAt(row + 1u), c), dot(tableAt(row + 2u), c), dot(tableAt(row + 3u), c))
                + tableAt(row + 4u), 0.0, 1.0);
            return premul(o);
        }

        // Premultiplied s over d by a mode that reads d, in sRGB values: Skia's
        // formulas, as the managed renderer computes them on its bytes.
        vec4 blended(vec4 s, vec4 d, int mode)
        {
            if (mode == M_SRC) return s;
            float a = s.a + d.a - s.a * d.a;
            vec3 c = s.rgb * d.rgb;
            if (mode == M_OVERLAY)
                c = mix(2.0 * c, s.a * d.a - 2.0 * (d.a - d.rgb) * (s.a - s.rgb), step(d.a, 2.0 * d.rgb));
            c += s.rgb * (1.0 - d.a) + d.rgb * (1.0 - s.a);
            return vec4(clamp(c, 0.0, a), a);
        }

        vec4 pick(int channel)
        {
            if (channel == 0) return vec4(1.0, 0.0, 0.0, 0.0);
            if (channel == 1) return vec4(0.0, 1.0, 0.0, 0.0);
            if (channel == 2) return vec4(0.0, 0.0, 1.0, 0.0);
            if (channel == 3) return vec4(0.0, 0.0, 0.0, 1.0);
            return vec4(0.0);
        }

        void main()
        {
        #ifdef GLYPH_STREAM
            // The glyph stream draws only glyphs: the one branch of the stage below it needs, compiled alone.
            #ifdef COLOR_PAGE
            // A colour glyph, premultiplied: its own colours, at the text colour's alpha, not tinted or corrected.
            o_color = texelFetch(u_atlas, ivec2(v_uv), 0) * (v_color.a * boxCov(v_device, v_clip));
            #else
            float a = textCoverage(texelFetch(u_atlas, ivec2(v_uv), 0).r * v_color.a * boxCov(v_device, v_clip));
            o_color = vec4(v_color.rgb, 1.0) * a;
            #endif
        #else
            vec2 p = v_local;
            float cov = 1.0;
            vec4 color = v_color;
            vec4 under = vec4(0.0);     // what is under a layer whose mode replaces it, else unused
            bool replace = false;
            if (v_kind == K_GLYPH)
                cov = texelFetch(u_atlas, ivec2(v_uv), 0).r;
            else if (v_kind == K_RECT)
                cov = rrectCov(p, v_rect, v_shape.xy);
            else if (v_kind == K_BORDER)
            {
                float h = v_shape.z * 0.5;
                vec2 rad = v_shape.xy;
                bool round = rad.x > 0.0 && rad.y > 0.0;
                float outer = rrectCov(p, v_rect + vec4(-h, -h, h, h), round ? rad + h : vec2(0.0));
                float inner = rrectCov(p, v_rect + vec4(h, h, -h, -h), round ? max(rad - h, 0.0) : vec2(0.0));
                cov = clamp(outer - inner, 0.0, 1.0);
            }
            else if (v_kind == K_SEGMENT)
                cov = segCov(p);
            else if (v_kind == K_SHADOW)
                cov = shadowCov(p, v_rect, min(v_shape.x, v_shape.y), v_shape.w);
            else if (v_kind == K_PATH)
            {
                // Its slot in the extra word's high half (the paint word is a gradient's); nothing outside its rect.
                // A cell by whole texels; a blurred cell, a layer of white coverage, between them.
                int slot = (v_paint.y >> 16) & 15;
                float c = (v_flags & F_FILTERED) != 0 ? slotSample(slot, v_uv).r : slotFetch(slot, ivec2(floor(v_uv))).r;
                cov = c * boxCov(p, v_rect);
            }
            else if (v_kind == K_CELL)
            {
                // Text too large for the atlas: its coverage corrected as the glyph stream's is.
                float a = textCoverage(slotFetch(v_paint.x & 15, ivec2(floor(v_uv))).r * v_color.a * boxCov(v_device, v_clip));
                o_color = vec4(v_color.rgb, 1.0) * a;
                return;
            }
            else
            {
                // An image, plainly or through a table: its rect's coverage, and its texels as colour.
                cov = rrectCov(p, v_rect, vec2(0.0));
                int format = (v_paint.x >> 8) & 15;
                vec4 s = slotSample(v_paint.x & 15, v_uv);
                if (v_kind == K_LOOKUP)
                {
                    vec4 raw = rawOf(s, format);
                    float x = floor(dot(raw, pick(v_paint.y & 255)) * 255.0 + 0.5);
                    float y = floor(dot(raw, pick((v_paint.y >> 8) & 255)) * 255.0 + 0.5);
                    color = premul(slotFetch((v_paint.x >> 4) & 15, ivec2(int(x), int(y)))) * v_color.a;
                }
                else if (format == 5)
                {
                    // A layer or a blur's result: premultiplied already; through its
                    // colour matrix, if it has one; at its alpha; then by its mode,
                    // if that reads what is under it.
                    color = s;
                    uint matrix = uint(v_paint.y) >> 8;
                    if (matrix != 0u) color = throughMatrix(color, matrix);
                    color *= v_color.a;
                    int mode = v_paint.y & 255;
                    if (replaces(mode))
                    {
                        under = slotSample((v_paint.x >> 4) & 15, v_uv);
                        color = blended(color, under, mode);
                        replace = true;
                    }
                }
                else
                    color = premul(lookOf(rawOf(s, format), format)) * v_color.a;
            }

            if ((v_flags & (F_LINEAR | F_RADIAL)) != 0)
            {
                float t;
                if ((v_flags & F_LINEAR) != 0)
                {
                    vec2 d = v_grad.zw - v_grad.xy;
                    t = dot(p - v_grad.xy, d) / max(dot(d, d), 1e-12);
                }
                else t = length(p - v_grad.xy) / max(v_grad.z, 1e-6);
                t = clamp(t, 0.0, 1.0);
                float rows = float(textureSize(u_ramp, 0).y);
                vec4 g = texture(u_ramp, vec2((t * 255.0 + 0.5) / 256.0, (float(v_paint.x) + 0.5) / rows));
                color = premul(g) * v_color.a;
            }

            if ((v_flags & F_ALIASED) != 0) cov = cov >= 0.5 ? 1.0 : 0.0;
            cov *= boxCov(v_device, v_clip);
            // A mode that replaces what is under it keeps it where the clip does not cover.
            o_color = replace ? mix(under, color, cov) : color * cov;
        #endif
        }
        """;
}
