using System.Numerics;
using Bibui.Core.TextEdit;

namespace Bibui.Core.Runtime;

public sealed partial class BibuiRuntime
{
    // A dropdown's root, and the build it was last built in.
    private sealed class DropDown
    {
        public required Box Root;
        public ulong Build;
        // Whether its caller linked the root into the tree itself, read when
        // the build returns: then the tree orders it, and its rect covers
        // nothing (IsUnderDropDown).
        public bool InPlace;
        public DropDown? NextDrawn; // _drawnDropDowns
        public DropDown? NextBuilt; // _builtDropDowns
    }

    // A list of dropdowns, by NextDrawn or by NextBuilt: whichever the list is.
    private struct DropDownList
    {
        public DropDown? First, Last;
    }

    // The dropdowns on screen: drawn last frame, bottom first. While a build
    // runs their rects are what they occupy, and their order is which is over
    // which. One built for the first time goes on the end, with no rect yet.
    private DropDownList _drawnDropDowns;

    // The dropdowns built this frame, in the order built: the order they are
    // linked in, so drawn in. When the build returns they are the drawn ones,
    // and a dropdown not built is pruned.
    private DropDownList _builtDropDowns;
    private ulong _dropDownBuild;

    // The dropdowns open, each with its anchor or none, and those opened
    // during this frame's build. Opening and closing change it at once, so
    // what is said last in a frame stands.
    private readonly Dictionary<string, UiNode?> _openDropDowns = new();
    private readonly HashSet<string> _openedThisFrame = new();

    /// <summary>
    /// Opens the dropdown named <paramref name="id"/> until
    /// <see cref="CloseDropDown"/> closes it or a press dismisses it: a press
    /// that a box not under its root or under <paramref name="anchor"/> (its
    /// trigger, typically) takes, or one that nothing takes. A box dismisses as
    /// it takes the press, before its caller reads it, so a caller that opens
    /// the dropdown on that press opens it again; and one opened every frame it
    /// is built, as <see cref="Dialog"/> is, is never dismissed. A frame that
    /// neither opens nor begins it closes it. Opening one that was not open,
    /// or closing one that was, asks for a frame: the change may come after
    /// the dropdown was begun this frame.
    /// </summary>
    public void OpenDropDown(string id, UiNode? anchor = null)
    {
        ArgumentNullException.ThrowIfNull(id);
        bool opened;
        opened = _openDropDowns.TryAdd(id, anchor);
        if (!opened) _openDropDowns[id] = anchor;
        _openedThisFrame.Add(id);
        if (opened) RequestFrame();
    }

    /// <summary>Closes the dropdown named <paramref name="id"/>: an item in it was chosen, say.</summary>
    public void CloseDropDown(string id)
    {
        ArgumentNullException.ThrowIfNull(id);
        bool closed;
        closed = _openDropDowns.Remove(id);
        if (closed) RequestFrame();
    }

    /// <summary>Whether the dropdown named <paramref name="id"/> is open.</summary>
    public bool IsDropDownOpen(string id)
    {
        ArgumentNullException.ThrowIfNull(id);
        return _openDropDowns.ContainsKey(id);
    }

    /// <summary>
    /// The root of the open dropdown named <paramref name="id"/> to build into
    /// this frame, or null when it is not open: a floating box, placed and
    /// sized by the caller. It is linked nowhere while the build runs, whatever
    /// parent is pushed. Where it goes is the caller's to say:
    ///
    /// <list type="bullet">
    /// <item><b>In place:</b> pushed into a node of the tree
    /// (<see cref="UiNode.PushIntoParent"/>), typically its trigger, and placed
    /// from that node's corner. It is then a box like any other: drawn and asked
    /// in the tree's order, so it is over what is built after it there, and cut
    /// by the clips it is built in. <see cref="Select"/>,
    /// <see cref="Popover"/> and <see cref="Menu.BeginBelow"/> do this.</item>
    /// <item><b>A root of its own:</b> pushed nowhere. When the build returns
    /// the runtime links it as the tree's first child, so it is drawn over
    /// everything, and placed in window coordinates. The rect it was drawn at
    /// last frame is then its own over what is drawn under it: a box not built
    /// in it or in a root drawn over it gets no pointer event and no hover
    /// there, whenever it asks. <see cref="Dialog"/> does this, and a menu at
    /// the pointer (<see cref="Menu.Begin"/>).</item>
    /// </list>
    ///
    /// <para>Its rows ask as usual; the root asks after them, with
    /// <see cref="InteractionKinds.Press"/>, so a press on its padding is the
    /// dropdown's. A root placed from its trigger's rect as drawn last frame
    /// follows a moving trigger a frame late, and nothing keeps a dropdown
    /// inside the window.</para>
    /// </summary>
    // TODO: place a root by its anchor — after layout, move the root to the
    // anchor's freshly solved rect plus an offset, shift it back inside the
    // window, and lay its subtree out again. No lag, and contained.
    public Box? BeginDropDown(string id)
    {
        ArgumentNullException.ThrowIfNull(id);
        if (!_openDropDowns.ContainsKey(id)) return null;
        var dropDown = DropDownFromId(id);
        if (dropDown is null)
        {
            dropDown = new DropDown { Root = new Box { Id = id } };
            if (_drawnDropDowns.Last is null) _drawnDropDowns.First = dropDown; else _drawnDropDowns.Last.NextDrawn = dropDown;
            _drawnDropDowns.Last = dropDown;
        }
        // A build counts from 1, so a new dropdown is not yet built in it.
        if (dropDown.Build != _dropDownBuild)
        {
            dropDown.Build = _dropDownBuild;
            dropDown.NextBuilt = null;
            if (_builtDropDowns.Last is null) _builtDropDowns.First = dropDown; else _builtDropDowns.Last.NextBuilt = dropDown;
            _builtDropDowns.Last = dropDown;
        }
        var root = dropDown.Root;
        ResetForBuild(root);
        root.Claims = InteractionKinds.None;
        root.ChildLayoutAxis = LayoutAxis.Y;
        root.FloatingX = root.FloatingY = true;
        return root;
    }

    // A box took a press: every open dropdown it is not under, by the
    // dropdown's root or its anchor, is dismissed.
    private void PressTaken(Box box)
    {
        List<string>? dismissed = null;
        foreach (var (id, anchor) in _openDropDowns)
        {
            Box? root = DropDownFromId(id)?.Root;
            bool under = false;
            for (UiNode? n = box; n is not null && !under; n = n.Parent == n ? null : n.Parent)
                under = n == root || n == anchor;
            if (!under) (dismissed ??= new()).Add(id);
        }
        if (dismissed is null) return;
        foreach (var id in dismissed) _openDropDowns.Remove(id);
        RequestFrame();
    }

    // The one tooltip root. Cleared as each build begins, so a build starts
    // with an empty one and the frame it built stays as it was; linked only
    // if something was built into it. Emptied first in the constructor.
    private readonly Box _toolTip = new() { Id = "bibui-tooltip" };

    /// <summary>
    /// The tooltip: one floating column, sized by what is built into it. Every
    /// call in a frame returns the same box, so two tooltips in a frame stack
    /// in it. It claims nothing, so it never takes the pointer. The caller
    /// places it — <see cref="DefaultToolTipOffset"/> by the mouse, or
    /// <c>.At(x, y)</c>. Like a dropdown root it is linked nowhere while the
    /// build runs and first when the build returns, before the dropdown roots,
    /// so it is drawn over them too; with nothing built into it, it is not
    /// linked.
    /// </summary>
    public Box OpenToolTip()
    {
        return _toolTip;
    }

    /// <summary>Places <paramref name="box"/> where a tooltip goes by default: 15 px right of and below the mouse.</summary>
    public void DefaultToolTipOffset(Box box)
    {
        ArgumentNullException.ThrowIfNull(box);
        float x, y;
        (x, y) = (_mouseX, _mouseY);
        // Before any pointer event the mouse is nowhere; the corner, then.
        box.At((float.IsNaN(x) ? 0f : x) + 15f, (float.IsNaN(y) ? 0f : y) + 15f);
    }

    // The frame's opening marker, before build() runs.
    private void BeginDropDowns()
    {
        EmptyToolTip(_toolTip);
        _openedThisFrame.Clear();
        _dropDownBuild++;
        _builtDropDowns = default;
    }

    private void EmptyToolTip(Box box)
    {
        ResetForBuild(box);
        box.Claims = InteractionKinds.None;
        box.ChildLayoutAxis = LayoutAxis.Y;
        box.SizeX = box.SizeY = SemanticSize.ChildrenSum();
        box.FloatingX = box.FloatingY = true;
    }

    // After the build. A press nobody took dismisses every open dropdown but
    // those opened since it came, and one neither begun nor opened this frame
    // closes: its caller stopped building it. Then every dropdown root built
    // this frame goes first, each in front of the one built before it, so it
    // is drawn over everything built before it; then the tooltip, in front of
    // them. A dropdown its caller linked in place stays where it is. The
    // built dropdowns are the drawn ones from here on.
    private void EndDropDowns(UiNode tree)
    {
        bool untaken = false;
        for (var ev = _firstEvent; ev is not null; ev = ev.Next)
            untaken |= !ev.Consumed && ev.Kind == BibUiEventKind.MouseDown;
        List<string>? closing = null;
        foreach (var id in _openDropDowns.Keys)
            if (!_openedThisFrame.Contains(id) && (untaken || DropDownFromId(id)?.Build != _dropDownBuild))
                (closing ??= new()).Add(id);
        if (closing is not null)
        {
            foreach (var id in closing) _openDropDowns.Remove(id);
            RequestFrame();
        }

        for (var d = _builtDropDowns.First; d is not null; d = d.NextBuilt)
        {
            d.InPlace = d.Root.Parent is not null || d.Root == tree;
            if (!d.InPlace) UiNode.PushIntoParentFirst(tree, d.Root);
            d.NextDrawn = d.NextBuilt;
        }
        _drawnDropDowns = _builtDropDowns;
        if (_toolTip.FirstChild is not null && _toolTip.Parent is null) UiNode.PushIntoParentFirst(tree, _toolTip);
    }

    /// <summary>
    /// Whether <paramref name="pos"/> lies in a rect a dropdown root drawn over
    /// <paramref name="box"/> was drawn at last frame. A box is drawn with the
    /// root it is built in, or under them all; boxes ask while the build
    /// runs, when a dropdown's root has no parent, so the top of a box's tree
    /// is the root it is in. A dropdown in place is ordered by the tree, and
    /// covers nothing here.
    /// </summary>
    private bool IsUnderDropDown(Box box, Vector2 pos)
    {
        // Bottom first: a rect that holds pos covers the box, until the
        // box's own dropdown comes, which is over what came before. Which
        // dropdown that is matters only once something covers, so the walk
        // to the top waits until then.
        UiNode? top = null;
        bool covered = false;
        for (var d = _drawnDropDowns.First; d is not null; d = d.NextDrawn)
        {
            var root = d.Root;
            if (d.InPlace) continue;
            if (!covered && !(pos.X >= root.Rect.X && pos.Y >= root.Rect.Y
                && pos.X < root.Rect.X + root.Extent.X && pos.Y < root.Rect.Y + root.Extent.Y)) continue;
            if (top is null)
            {
                top = box;
                while (top.Parent is not null) top = top.Parent;
            }
            covered = root != top;
        }
        return covered;
    }

    private DropDown? DropDownFromId(string id)
    {
        for (var d = _drawnDropDowns.First; d is not null; d = d.NextDrawn)
            if (d.Root.Id == id) return d;
        return null;
    }
}
