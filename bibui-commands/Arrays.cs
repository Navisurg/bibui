using System.Runtime.InteropServices;

namespace Bibui.Commands;

// Arrays over a space, as the evaluator knows them: a value says where its data is (a space and a
// byte offset into it) and its type says what the bytes there are. A number type has a size and reads its bytes as a
// number; an array is a count of an element, a number type or an array, so a shape is the nesting (f16 678 × 520 ×
// 960 is Array(678, Array(520, Array(960, F16)))), interned. Indexing steps the offset
// and gives the element's type: the type alone says a part's shape and size, so a value's bytes are its offset and
// its type's size (Eval.RangeOf). A number is read when it is reached (an array's element,
// or a number placed in a space), through the one read the app installs (EvalContext.ReadSpace).
//
// A value in a space keeps it in Id by one convention, read only here: [0] the space's kind, [1] and [2] which one of
// it (128 bits, low then high), [3] the byte offset. Id stays four numbers any other type uses as it likes.

/// <summary>Where data is: a space, the app's (its kind, 0 none; which one of that kind, 128 bits).</summary>
public readonly record struct EvalSpace(long Kind, UInt128 Id)
{
    public bool IsNone => Kind == 0;
}

/// <summary>A value's bytes: a range of its space.</summary>
public readonly record struct SpaceRange(EvalSpace Space, long Offset, long Length);

/// <summary>Fills <paramref name="into"/> with the bytes of <paramref name="space"/> from <paramref name="offset"/>: false when they are not there (yet, or at all).</summary>
public delegate bool SpaceRead(in EvalSpace space, long offset, Span<byte> into);

public static class Arrays
{
    public const string TypeName = "array";   // every array type's name: what a rule about arrays is keyed by
    public static readonly string Elem = "elem", Shape = "shape", Length = "length";

    //- number types (EvalTypes: u8 … f64, bool): each its size, how its bytes read as a number, and an array's members
    //  of its own (a number in a space, read, is one: its elem its own name, its shape scalar, its length its size)

    enum Number : byte { Bool, U8, I8, U16, I16, U32, I32, U64, I64, F16, F32, F64 }

    static readonly Dictionary<EvalType, (Number Number, int Size)> Numbers = new()
    {
        [EvalTypes.Bool] = (Number.Bool, 1), [EvalTypes.U8] = (Number.U8, 1), [EvalTypes.I8] = (Number.I8, 1),
        [EvalTypes.U16] = (Number.U16, 2), [EvalTypes.I16] = (Number.I16, 2), [EvalTypes.U32] = (Number.U32, 4),
        [EvalTypes.I32] = (Number.I32, 4), [EvalTypes.U64] = (Number.U64, 8), [EvalTypes.I64] = (Number.I64, 8),
        [EvalTypes.F16] = (Number.F16, 2), [EvalTypes.F32] = (Number.F32, 4), [EvalTypes.F64] = (Number.F64, 8),
    };

    static Arrays()
    {
        foreach (var (type, (_, size)) in Numbers)
        {
            var t = type;
            t.Member = (in Value _, string name) =>
                name == Elem ? Value.Of(t.Name) : name == Shape ? new Value(ShapeType, 0, default(ValueId), 0, t) : name == Length ? Value.Of((long)size) : Value.None;
        }
    }

    /// <summary>Whether <paramref name="type"/> is one of the sized number types (u8 … f64).</summary>
    public static bool IsNumber(EvalType? type) => type is not null && Numbers.ContainsKey(type);

    //- array types: a count of an element, interned

    static readonly Dictionary<(long Count, EvalType Element), EvalType> Interned = new();
    static readonly Dictionary<EvalType, (long Count, EvalType Element, long Size)> Of = new();

    /// <summary>
    /// The array of <paramref name="count"/> of <paramref name="element"/> (a number type, an array, or either seen
    /// through a lens: an array of bitmaps): made the first time it is asked for, the same type after. A set of its
    /// parts (drawn as one, a row each), printed in a line as its element and its shape.
    /// </summary>
    public static EvalType Array(long count, EvalType element)
    {
        if (Interned.TryGetValue((count, element), out var found)) return found;
        long elementSize = SizeOf(element);
        EvalType t = null!;
        t = new EvalType
        {
            Name = TypeName, Kind = EvalKind.Parts,
            Members = [(Elem, EvalTypes.Text), (Shape, ShapeType), (Length, EvalTypes.Int)],
            Fields = [Elem, Shape, Length],
            Member = (in Value v, string name) =>
                name == Elem ? Value.Of(NumberOf(t)?.Name ?? "none")
                : name == Shape ? new Value(ShapeType, 0, default(ValueId), 0, t)
                : name == Length ? Value.Of(count * elementSize)
                : Value.None,
            Count = (in Value _) => count,
            Index = (in Value v, in Value at) =>
                Eval.Load(at) is { Kind: EvalKind.Int } i && i.At >= 0 && i.At < count
                    ? Eval.InSpace(element, Eval.SpaceOf(v), Eval.OffsetOf(v) + i.At * elementSize)
                    : Value.None,
            Text = (in Value _) => $"{NumberOf(t)?.Name ?? "none"} {ShapeText(t)}",
        };
        Interned.Add((count, element), t);
        Of.Add(t, (count, element, count * elementSize));
        return t;
    }

    /// <summary>Any array, as a set of arrays' parts are: its members, and no hooks (a table's columns over them: elem, shape, length).</summary>
    public static readonly EvalType Listing = new()
    {
        Name = TypeName, Kind = EvalKind.Opaque,
        Members = [(Elem, EvalTypes.Text), (Shape, EvalTypes.Text), (Length, EvalTypes.Int)],
        Fields = [Elem, Shape, Length],
    };

    /// <summary>Whether <paramref name="type"/> is an array type (a lensed one is not: its bare type may be).</summary>
    public static bool IsArray(EvalType? type) => type is not null && Of.ContainsKey(type);

    /// <summary>The bytes a value of <paramref name="type"/> takes in its space: a number's size, an array's count × its element's; 0 for any other.</summary>
    public static long SizeOf(EvalType? type) =>
        EvalTypes.Bare(type) is not { } t ? 0 : Numbers.TryGetValue(t, out var n) ? n.Size : Of.TryGetValue(t, out var a) ? a.Size : 0;

    /// <summary>The number type at the bottom of <paramref name="type"/>'s nesting (itself, for a number type); null for none.</summary>
    public static EvalType? NumberOf(EvalType? type)
    {
        for (var t = EvalTypes.Bare(type); t is not null; t = Of.TryGetValue(t, out var a) ? EvalTypes.Bare(a.Element) : null)
            if (Numbers.ContainsKey(t)) return t;
        return null;
    }

    /// <summary>The counts down <paramref name="type"/>'s nesting, into <paramref name="dims"/>: how many it has (its rank; 0 for a number, or none).</summary>
    public static int DimsOf(EvalType? type, Span<long> dims)
    {
        int rank = 0;
        for (var t = EvalTypes.Bare(type); t is not null && Of.TryGetValue(t, out var a); t = EvalTypes.Bare(a.Element))
        {
            if (rank < dims.Length) dims[rank] = a.Count;
            rank++;
        }
        return rank;
    }

    //- a shape: an array's counts, as a value (a.shape): count, [i], printed 678 × 520 × 960

    public static readonly EvalType ShapeType = new()
    {
        Name = "shape", Kind = EvalKind.Opaque,
        Count = (in Value v) => DimsOf(v.Holder as EvalType, default),
        Index = (in Value v, in Value at) =>
        {
            Span<long> dims = stackalloc long[16];
            int rank = DimsOf(v.Holder as EvalType, dims);
            return Eval.Load(at) is { Kind: EvalKind.Int } i && i.At >= 0 && i.At < Math.Min(rank, dims.Length) ? Value.Of(dims[(int)i.At]) : Value.None;
        },
        Text = (in Value v) => ShapeText(v.Holder as EvalType),
    };

    static string ShapeText(EvalType? type)
    {
        Span<long> dims = stackalloc long[16];
        int rank = Math.Min(DimsOf(type, dims), dims.Length);
        if (rank == 0) return "scalar";
        var text = new System.Text.StringBuilder();
        for (int d = 0; d < rank; d++) text.Append(d == 0 ? "" : " × ").Append(dims[d]);
        return text.ToString();
    }

    //- reading a number

    // The number of type at offset in space, read now; pending while its bytes are not there.
    internal static Value Read(EvalType type, in EvalSpace space, long offset)
    {
        var (number, size) = Numbers[type];
        Span<byte> b = stackalloc byte[8];
        b = b[..size];
        if (Eval.Current?.ReadSpace is not { } read || !read(space, offset, b)) return Value.None with { Status = Status.Pending };
        return number switch   // of its own type: a u16 read is a u16
        {
            Number.Bool => new Value(type, b[0] != 0 ? 1 : 0, default(ValueId), 0, null),
            Number.U8 => new Value(type, b[0], default(ValueId), 0, null),
            Number.I8 => new Value(type, (sbyte)b[0], default(ValueId), 0, null),
            Number.U16 => new Value(type, MemoryMarshal.Read<ushort>(b), default(ValueId), 0, null),
            Number.I16 => new Value(type, MemoryMarshal.Read<short>(b), default(ValueId), 0, null),
            Number.U32 => new Value(type, MemoryMarshal.Read<uint>(b), default(ValueId), 0, null),
            Number.I32 => new Value(type, MemoryMarshal.Read<int>(b), default(ValueId), 0, null),
            Number.U64 => new Value(type, (long)MemoryMarshal.Read<ulong>(b), default(ValueId), 0, null),
            Number.I64 => new Value(type, MemoryMarshal.Read<long>(b), default(ValueId), 0, null),
            Number.F16 => new Value(type, 0, default(ValueId), (double)MemoryMarshal.Read<Half>(b), null),
            Number.F32 => new Value(type, 0, default(ValueId), MemoryMarshal.Read<float>(b), null),
            _ => new Value(type, 0, default(ValueId), MemoryMarshal.Read<double>(b), null),
        };
    }
}

public static partial class Eval
{
    /// <summary>
    /// A value of <paramref name="type"/> at <paramref name="offset"/> in <paramref name="space"/>: an array (or any
    /// type a layer gives its items), where its data is; a number type, its number, read now (pending while it is not
    /// there).
    /// </summary>
    public static Value InSpace(EvalType type, in EvalSpace space, long offset)
    {
        if (Arrays.IsNumber(type)) return Arrays.Read(type, space, offset);
        ValueId id = default;
        (id[0], id[1], id[2], id[3]) = (space.Kind, (long)(ulong)space.Id, (long)(ulong)(space.Id >> 64), offset);
        return new Value(type, 0, id, 0, null);
    }

    /// <summary>The space a value in one is in (InSpace); none for any other.</summary>
    public static EvalSpace SpaceOf(in Value v) => new(v.Id[0], new UInt128((ulong)v.Id[2], (ulong)v.Id[1]));

    /// <summary>The byte offset into its space of a value in one (InSpace).</summary>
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
