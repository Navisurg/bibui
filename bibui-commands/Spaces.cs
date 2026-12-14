using System.Runtime.InteropServices;

namespace Bibui.Commands;

// Spaces: where data is. A value in a space names a place in it, as numbers, never the data: its space (a kind, and
// which one of that kind) and a byte offset into it; its type says what is there (an array's elements, a model node's
// fields). bibui owns some kinds (the model's); an app numbers its own from SpaceKinds.FirstApp up and reads them
// itself (EvalContext.ReadSpace).
//
// A value in a space keeps it in Id by one convention, read only here: [0] the space's kind, [1] and [2] which one of
// it (128 bits, low then high), [3] the byte offset. Id stays four numbers any other type uses as it likes.

/// <summary>
/// The space kinds bibui owns, and where an app's begin: 0 none; 1 to 15 bibui's (the model's); an app numbers its
/// own from FirstApp up (enum SpaceKind : long { Node = SpaceKinds.FirstApp, Video, ... }).
/// </summary>
public static class SpaceKinds
{
    public const long None = 0;
    public const long Model = 1;      // a model node (Id: its id; which field of its row, 1 up, 0 the node itself; which element of a list field, 1 up)
    public const long FirstApp = 16;
}

/// <summary>Where data is: a space (its kind, 0 none: SpaceKinds; which one of that kind, 128 bits).</summary>
public readonly record struct EvalSpace(long Kind, UInt128 Id)
{
    public bool IsNone => Kind == 0;
}

/// <summary>A value's bytes: a range of its space.</summary>
public readonly record struct SpaceRange(EvalSpace Space, long Offset, long Length);

/// <summary>Fills <paramref name="into"/> with the bytes of <paramref name="space"/> from <paramref name="offset"/>: false when they are not there (yet, or at all).</summary>
public delegate bool SpaceRead(in EvalSpace space, long offset, Span<byte> into);

/// <summary>
/// Sets <paramref name="of"/>'s <paramref name="key"/> to <paramref name="to"/>: what of.key reads, written. Of says
/// where by its Id (a model node: ValueId.FromModelField); to is a value as any (a number, a text, a node). False, nothing
/// written, for what it writes none of.
/// </summary>
public delegate bool SpaceWrite(in Value of, string key, in Value to);

/// <summary>A value's Id, as a place in the model space.</summary>
public partial struct ValueId
{
    /// <summary>
    /// A place in the model space (SpaceKinds.Model): node <paramref name="node"/>; its row's field
    /// <paramref name="field"/> (1 up; 0, the node itself); of a list field, its element <paramref name="element"/> (1 up).
    /// The one place the model's layout is written.
    /// </summary>
    public static ValueId FromModelField(long node, long field = 0, long element = 0)
    {
        var id = default(ValueId);
        (id[0], id[1], id[2], id[3]) = (SpaceKinds.Model, node, field, element);
        return id;
    }
}

public static partial class Eval
{
    /// <summary>
    /// A value of <paramref name="type"/> at <paramref name="offset"/> in <paramref name="space"/>: an array (or any
    /// type a layer gives its items), where its data is; a number type, its number, read now (pending while it is not
    /// there).
    /// </summary>
    public static Value ValueFromSpace(EvalType type, in EvalSpace space, long offset)
    {
        if (Arrays.IsNumber(type)) return Arrays.Read(type, space, offset);
        ValueId id = default;
        (id[0], id[1], id[2], id[3]) = (space.Kind, (long)(ulong)space.Id, (long)(ulong)(space.Id >> 64), offset);
        return new Value(type, 0, id, 0, null);
    }

    /// <summary>The space a value in one is in (ValueFromSpace); none for any other.</summary>
    public static EvalSpace SpaceOf(in Value v) => new(v.Id[0], new UInt128((ulong)v.Id[2], (ulong)v.Id[1]));

    /// <summary>The byte offset into its space of a value in one (ValueFromSpace).</summary>
    public static long OffsetOf(in Value v) => v.Id[3];

    /// <summary>
    /// Where <paramref name="v"/>'s bytes are, through its lenses: its space, its offset, and
    /// its type's size. False for a value of no sized type, or in no space.
    /// </summary>
    public static bool RangeOf(in Value v, out SpaceRange range)
    {
        long size = Arrays.SizeOf(EvalTypes.Bare(v.Type));
        var space = SpaceOf(v);
        range = size > 0 && !space.IsNone ? new SpaceRange(space, OffsetOf(v), size) : default;
        return size > 0 && !space.IsNone;
    }
}
