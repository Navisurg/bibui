using System.Diagnostics;

namespace Bibui.Core.Runtime;

public sealed partial class BibuiRuntime
{
    // Keyless leaves are reused by position: the n-th call of a kind in a build
    // gets the n-th instance, and the pools rewind when the frame ends. A leaf
    // has no identity, so nothing about it needs to be the same instance as
    // last frame's — only to not be allocated again.
    private readonly NodePool<Text> _texts = new(static () => new Text());
    private readonly NodePool<Icon> _icons = new(static () => new Icon());
    private readonly NodePool<Spinner> _spinners = new(static () => new Spinner());
    private readonly NodePool<Box> _boxes = new(static () => new Box());

    private readonly ResourceCache<string, Text> _retainedTexts = new(keepFrames: 60);

    /// <summary>
    /// A text showing <paramref name="text"/>, linked under the parent
    /// in scope and sized by the size stacks — on an axis with nothing pushed,
    /// by its own text. Set in <paramref name="fontSize"/>, or the size in
    /// scope, in <paramref name="family"/>, or the family in scope, and at
    /// <paramref name="weight"/>, or the weight in scope (<see cref="BeginFontSize"/>,
    /// <see cref="BeginFontFace"/>); <paramref name="textColor"/>, or the primary
    /// text colour. <c>runtime.Text(title, weight: FontWeight.Bold)</c> is one
    /// bold text; a face begun is for everything built inside it.
    ///
    /// <para>The text is copied into the node, so a string, a slice of a
    /// <see cref="BibuiStr"/> or a buffer on the stack may all be passed, and
    /// changed as soon as the call returns.</para>
    ///
    /// <para>It has no identity: a keyless text is one of a pool reused frame
    /// to frame. Use <see cref="TextFromId"/> for one that needs to be found
    /// again.</para>
    /// </summary>
    public Text Text(ReadOnlySpan<char> text, FontSize? fontSize = null, UiColor? textColor = null,
        FontSlot? family = null, FontWeight? weight = null)
    {
        return DescribeText(_texts.Next(), text, fontSize, textColor, family, weight);
    }

    /// <summary>
    /// What this runtime measures and draws text with: its own
    /// <see cref="Bibui.Core.Fonts"/>, so a string measured here is the width layout
    /// gives a text with that content, from the same cache.
    /// </summary>
    public Fonts Fonts => _fonts;

    /// <summary>
    /// The font a <see cref="Text"/> built at this point would be set
    /// in: <paramref name="size"/>, or the size pushed with <see cref="FontSize"/>,
    /// or <see cref="ComponentSize.Md"/>; in <paramref name="family"/>, or the
    /// family pushed with <see cref="FontFace"/>; at the weight pushed with
    /// it; at the surface's scale. Hand it to <see cref="Fonts"/> to measure
    /// what such a text would show.
    /// </summary>
    public Font FontInScope(FontSize? size = null, FontSlot? family = null)
    {
        var face = FaceInScope();
        return FontResolution.FontFromSize(_fonts, _slotFaces, size ?? SizeInScope(), family ?? face.Family, face.Weight, _theme, ScaleFactor);
    }

    /// <summary>
    /// The font <paramref name="text"/> is set in: its size, slot and weight in
    /// the theme, at the surface's scale. The font layout measured it in, so the
    /// width of its content in it is the width it asked for.
    /// </summary>
    public Font FontOf(Text text) => FontResolution.FontFromText(_fonts, _slotFaces, text, _frameTheme, Window.Scale);

    /// <summary>
    /// The same as <see cref="Text"/>, retained under <paramref name="id"/>
    /// like <see cref="BoxFromId"/>, for a text that needs identity: something
    /// to find it by, or to animate.
    /// </summary>
    public Text TextFromId(string id, ReadOnlySpan<char> text, FontSize? fontSize = null,
        UiColor? textColor = null, FontSlot? family = null, FontWeight? weight = null)
    {
        ArgumentNullException.ThrowIfNull(id);
        return DescribeText(_retainedTexts.FromKey(id, id, static key => new Text { Id = key }),
            text, fontSize, textColor, family, weight);
    }

    /// <summary>
    /// The icon named <paramref name="name"/>, linked under the parent in
    /// scope: a square <paramref name="size"/> px on a side, or the size pushed
    /// with <see cref="FontSize"/>, or Md — so an icon beside a label is the
    /// label's size. It is as large as its <see cref="Icon.Size"/>, which may be
    /// changed on the icon that came back; the size stacks do not reach it.
    /// The name is one of bibui's icons or one the app registered with
    /// <see cref="Bibui.Core.Icons.Register"/>. A name neither has
    /// (<see cref="Bibui.Core.Icon.IsKnown"/>) throws in a debug build; a release
    /// build draws its first letter.
    /// </summary>
    public Icon Icon(string name, float? size = null)
    {
        ArgumentNullException.ThrowIfNull(name);
#if DEBUG
        if (!Bibui.Core.Icon.IsKnown(name))
            throw new ArgumentException($"There is no icon called '{name}' (see Icon.IsKnown; an app adds its own with Icons.Register at start-up).", nameof(name));
#endif
        var icon = _icons.Next();
        ResetNode(icon);
        icon.SizeX = icon.SizeY = SemanticSize.Text();
        LinkUnder(icon, parent: null);
        icon.ResetIcon();
        icon.Name = name;
        icon.Size = size is { } pixels ? Bibui.Core.FontSize.Px(pixels) : SizeInScope();
        return icon;
    }

    /// <summary>
    /// A spinner <paramref name="diameter"/> px across, linked under the parent
    /// in scope. Its size is said here, once, as an icon's is.
    /// </summary>
    public Spinner Spinner(float diameter = Bibui.Core.Draw.SpinnerPainter.DefaultDiameter)
    {
        var spinner = _spinners.Next();
        ResetNode(spinner);
        spinner.SizeX = spinner.SizeY = SemanticSize.Pixels(diameter);
        LinkUnder(spinner, parent: null);
        spinner.ResetSpinner();
        spinner.Diameter = diameter;
        return spinner;
    }

    /// <summary>
    /// A box with no identity, linked under the parent in scope and laid out
    /// along the axis in scope, sized by the size stacks or by the caller —
    /// a box has no size of its own, so one with none said throws. For what
    /// claims nothing and is found by nothing: a pill, a group, a gap.
    /// </summary>
    public Box Box()
    {
        var box = _boxes.Next();
        ResetForBuild(box);
        box.Claims = InteractionKinds.None;
        box.ChildLayoutAxis = _axisStack.Count > 0 ? _axisStack[^1] : LayoutAxis.X;
        if (_sizeXStack.Count > 0) box.SizeX = _sizeXStack[^1];
        if (_sizeYStack.Count > 0) box.SizeY = _sizeYStack[^1];
        LinkUnder(box, parent: null);
        return box;
    }

    /// <summary>
    /// The parent in scope: the node the last <see cref="Parent"/> pushed,
    /// which what is built now is linked under. For a builder that describes
    /// the contents of a box its caller acquired and pushed. Throws when
    /// nothing is pushed.
    /// </summary>
    public UiNode ParentInScope
    {
        get
        {
            return _parentStack.Count > 0 ? _parentStack[^1]
                : throw new InvalidOperationException("Nothing is pushed: there is no parent in scope.");
        }
    }

    /// <summary>
    /// A gap of <paramref name="pixels"/> along the axis of the parent in
    /// scope, and nothing across it: <see cref="Spacer"/> of <see cref="Size.Px"/>.
    /// </summary>
    public Box Gap(float pixels) => Spacer(Size.Px(pixels));

    // A text is the one node sized by what it holds: on an axis with nothing
    // pushed, it is as large as its text.
    private Text DescribeText(Text text, ReadOnlySpan<char> content, FontSize? fontSize, UiColor? textColor,
        FontSlot? family, FontWeight? weight)
    {
        ResetNode(text);
        text.SizeX = _sizeXStack.Count > 0 ? _sizeXStack[^1] : SemanticSize.Text();
        text.SizeY = _sizeYStack.Count > 0 ? _sizeYStack[^1] : SemanticSize.Text();
        LinkUnder(text, parent: null);
        text.ContentStr.ReplaceRange((0, (int)text.ContentStr.Length), content);
        text.Size = fontSize ?? SizeInScope();
        text.Color = textColor;
        var face = FaceInScope();
        text.Weight = weight ?? face.Weight;
        text.Family = family ?? face.Family;
        Debug.Assert((uint)text.Weight < (uint)FontWeight.Count && (uint)text.Family < (uint)FontSlot.Count,
            "FontWeight.Count and FontSlot.Count are counts, not a face or a family.");
        return text;
    }

    // The family and weight begun with BeginFontFace, or the body family at its
    // regular weight.
    private (FontSlot Family, FontWeight Weight) FaceInScope() =>
        _faceStack.Count > 0 ? _faceStack[^1] : (FontSlot.Body, FontWeight.Regular);

    // The size pushed with BeginFontSize, or Md.
    private FontSize SizeInScope() => _fontSizeStack.Count > 0 ? _fontSizeStack[^1] : ComponentSize.Md;

    private void RewindLeaves()
    {
        _texts.Rewind();
        _icons.Rewind();
        _spinners.Rewind();
        _boxes.Rewind();
        _retainedTexts.EndFrame();
    }

    /// <summary>Instances of one kind, handed out in order and taken back all at once.</summary>
    private sealed class NodePool<T>(Func<T> create) where T : UiNode
    {
        private readonly List<T> _items = [];
        private int _used;

        public T Next()
        {
            if (_used == _items.Count) _items.Add(create());
            return _items[_used++];
        }

        public void Rewind() => _used = 0;
    }
}
