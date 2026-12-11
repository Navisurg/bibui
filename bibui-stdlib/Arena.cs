using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Bibui.Stdlib;

/// <summary>
/// One large block of native memory, handed out from the front, for things that
/// live and die together. Pushes are zeroed and return a span, or a slice to
/// keep in a field; the memory never moves and the GC never sees it.
///
/// <para>A handle: a copy names the same block. Whoever calls
/// <see cref="Create"/> owns and releases it. Used from one thread at a time.
/// <c>default(Arena)</c> has no room: a push of nothing succeeds.</para>
/// </summary>
public readonly struct Arena
{
    // Pos and every slice's Offset count from HeaderSize past the block's start.
    private struct Header
    {
        public nuint Pos;
        public nuint Capacity;
    }

    // Keeps the first push on a cache line of its own.
    private const int HeaderSize = 64;

    // null: the zero arena. Nothing public hands the pointer out.
    private readonly unsafe Header* _header;

    private unsafe Arena(Header* header) => _header = header;

    /// <summary>
    /// Allocates an arena of <paramref name="capacity"/> bytes, owned by the
    /// caller. Pages commit on first touch, so a generous capacity costs address space.
    /// </summary>
    public static unsafe Arena Create(nuint capacity)
    {
        var header = (Header*)NativeMemory.AlignedAlloc(HeaderSize + capacity, HeaderSize);
        header->Pos = 0;
        header->Capacity = capacity;
        return new Arena(header);
    }

    /// <summary>Frees the block; no span or slice of it may be used afterwards.</summary>
    public unsafe void Release()
    {
        if (_header != null) NativeMemory.AlignedFree(_header);
    }

    /// <summary>Bytes pushed, padding included: a position to <see cref="PopTo"/> later.</summary>
    public unsafe nuint Pos => _header == null ? 0 : _header->Pos;

    /// <summary>How many bytes the arena can hand out in all.</summary>
    public unsafe nuint Capacity => _header == null ? 0 : _header->Capacity;

    /// <summary>True when both handles name the same block (two zero arenas are the same).</summary>
    public unsafe bool Is(Arena other) => _header == other._header;

    /// <summary>
    /// Pushes <paramref name="count"/> zeroed <typeparamref name="T"/>s aligned to
    /// <paramref name="align"/> (0: T's own). Running past the capacity throws: it
    /// is the owner's choice, so a fault of the program, not a result.
    /// </summary>
    public Span<T> Push<T>(int count, int align = 0) where T : unmanaged => Span(PushSlice<T>(count, align));

    /// <summary>Pushes as <see cref="Push{T}"/> does, and returns a slice to keep across calls.</summary>
    public unsafe ArenaSlice<T> PushSlice<T>(int count, int align = 0) where T : unmanaged
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        ArgumentOutOfRangeException.ThrowIfNegative(align);
        Debug.Assert(align == 0 || BitOperations.IsPow2(align), "align must be 0 or a power of two");
        nuint a = align == 0 ? AlignOf<T>() : (nuint)align;
        nuint size = checked((nuint)count * (nuint)sizeof(T));
        if (_header == null)
        {
            if (size == 0) return default;
            throw new OutOfMemoryException($"Arena: a push of {size} bytes on the zero arena, which has no room.");
        }
        byte* data = (byte*)_header + HeaderSize;
        nuint address = (nuint)(data + _header->Pos);
        nuint start = ((address + a - 1) & ~(a - 1)) - (nuint)data;
        if (start > _header->Capacity || size > _header->Capacity - start)
            throw new OutOfMemoryException($"Arena: a push of {size} bytes at {_header->Pos} past its capacity of {_header->Capacity}.");
        _header->Pos = start + size;
        NativeMemory.Clear(data + start, size);
        return new ArenaSlice<T>(start, count);
    }

    /// <summary>
    /// The memory of <paramref name="slice"/>. A popped slice's memory holds
    /// whatever was pushed there since.
    /// </summary>
    public unsafe Span<T> Span<T>(ArenaSlice<T> slice) where T : unmanaged
    {
        if (slice.Count == 0) return default;
        nuint end = slice.Offset + (nuint)slice.Count * (nuint)sizeof(T);
        if (end < slice.Offset || end > Capacity)
            throw new ArgumentOutOfRangeException(nameof(slice), "The slice is not in this arena.");
        return new Span<T>((byte*)_header + HeaderSize + slice.Offset, slice.Count);
    }

    /// <summary>The bytes pushed since <paramref name="pos"/> as one slice: byte pushes are contiguous.</summary>
    public ArenaSlice<byte> BytesSince(nuint pos)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(pos, Pos);
        return new ArenaSlice<byte>(pos, checked((int)(Pos - pos)));
    }

    /// <summary>Frees everything pushed after <paramref name="pos"/>; the next push hands it out again.</summary>
    public unsafe void PopTo(nuint pos)
    {
        Debug.Assert(pos <= Pos, "PopTo a position past the arena's position");
        if (_header != null && pos < _header->Pos) _header->Pos = pos;
    }

    // Where the runtime places T after a byte.
    internal static unsafe nuint AlignOf<T>() where T : unmanaged => (nuint)(sizeof(AlignProbe<T>) - sizeof(T));

    [StructLayout(LayoutKind.Sequential)]
    private struct AlignProbe<T> where T : unmanaged
    {
        public byte Byte;
        public T Value;
    }
}

/// <summary>Memory pushed on an <see cref="Arena"/>, to keep; <c>arena.Span(slice)</c> gives it. <c>default</c> is empty.</summary>
public readonly struct ArenaSlice<T> where T : unmanaged
{
    /// <summary>Bytes from the start of the arena's memory.</summary>
    public readonly nuint Offset;

    /// <summary>How many <typeparamref name="T"/>s.</summary>
    public readonly int Count;

    internal ArenaSlice(nuint offset, int count)
    {
        Offset = offset;
        Count = count;
    }
}

/// <summary>
/// A scope on a thread's scratch arena: what is pushed inside it is freed when
/// it ends (<c>using var scratch = Scratch.Begin();</c>).
///
/// <para>Each thread has two scratch arenas. A function whose result goes on an
/// arena it was given passes that arena to <see cref="Begin(Arena)"/> and gets
/// the other, so popping its scratch never frees its result.</para>
/// </summary>
public ref struct Scratch
{
    /// <summary>Each scratch arena's size: a bound on a scope's temporary memory, committed only when touched.</summary>
    public const int ArenaCapacity = 64 << 20;

    [ThreadStatic] private static Arena s_first;
    [ThreadStatic] private static Arena s_second;

    /// <summary>The arena to push temporary memory on.</summary>
    public readonly Arena Arena;

    private readonly nuint _pos;

    private Scratch(Arena arena)
    {
        Arena = arena;
        _pos = arena.Pos;
    }

    /// <summary>Begins a scope on this thread's first scratch arena.</summary>
    public static Scratch Begin() => Begin(default);

    /// <summary>Begins a scope on a scratch arena of this thread that is not <paramref name="conflict"/>.</summary>
    public static Scratch Begin(Arena conflict)
    {
        if (s_first.Capacity == 0)
        {
            s_first = Arena.Create(ArenaCapacity);
            s_second = Arena.Create(ArenaCapacity);
        }
        return new Scratch(s_first.Is(conflict) ? s_second : s_first);
    }

    /// <summary>Ends the scope: frees everything pushed on <see cref="Arena"/> since it began.</summary>
    public readonly void Dispose() => Arena.PopTo(_pos);
}
