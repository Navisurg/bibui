using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Bibui.Stdlib;

/// <summary>
/// One large block of native memory, handed out from the front. Things that
/// live and die together are pushed on one arena and freed together:
/// <see cref="PopTo"/> frees everything pushed after a position, and
/// <see cref="Release"/> frees the block.
///
/// <para>The API is safe: a push returns a <see cref="Span{T}"/> to write into,
/// or an <see cref="ArenaSlice{T}"/> to keep in a field and turn back into a
/// span with <see cref="Span{T}(ArenaSlice{T})"/>. The memory is native and never
/// moves, and the GC never sees it. A native call takes it as a span or a
/// <c>ref T</c> through <c>LibraryImport</c>, which makes the pointer. Every push
/// is zeroed.</para>
///
/// <para><see cref="Arena"/> is a handle: a copy names the same block, so it can
/// be passed by value and kept in a field. Whoever calls <see cref="Create"/>
/// owns the block and releases it; after that no span or slice of it may be
/// used. An arena is used from one thread at a time.</para>
///
/// <para><c>default(Arena)</c> is a valid arena with no room: its
/// <see cref="Pos"/> and <see cref="Capacity"/> are 0, a push of nothing
/// succeeds and releasing it does nothing.</para>
/// </summary>
public readonly struct Arena
{
    // The block starts with this header; HeaderSize bytes after the block's
    // start comes the memory pushes hand out. Pos and every slice's Offset
    // count from there.
    private struct Header
    {
        public nuint Pos;
        public nuint Capacity;
    }

    // Room for the header, keeping the first push on a cache line of its own.
    // The block itself is allocated aligned to the same.
    private const int HeaderSize = 64;

    // null: the zero arena, which has no room. The only pointer in the type;
    // nothing public hands it out.
    private readonly unsafe Header* _header;

    private unsafe Arena(Header* header) => _header = header;

    /// <summary>
    /// Allocates an arena of <paramref name="capacity"/> bytes. The caller owns
    /// it and frees it with <see cref="Release"/>. On Linux the pages of a large
    /// block are committed by the OS only when a push first touches them, so a
    /// generous capacity costs address space, not memory.
    /// </summary>
    public static unsafe Arena Create(nuint capacity)
    {
        var header = (Header*)NativeMemory.AlignedAlloc(HeaderSize + capacity, HeaderSize);
        header->Pos = 0;
        header->Capacity = capacity;
        return new Arena(header);
    }

    /// <summary>Frees the block. No span or slice of it may be used afterwards. Does nothing for the zero arena.</summary>
    public unsafe void Release()
    {
        if (_header != null) NativeMemory.AlignedFree(_header);
    }

    /// <summary>How many bytes have been pushed, padding included: a position to <see cref="PopTo"/> later.</summary>
    public unsafe nuint Pos => _header == null ? 0 : _header->Pos;

    /// <summary>How many bytes the arena can hand out in all.</summary>
    public unsafe nuint Capacity => _header == null ? 0 : _header->Capacity;

    /// <summary>True when both handles name the same block (two zero arenas are the same).</summary>
    public unsafe bool Is(Arena other) => _header == other._header;

    /// <summary>
    /// Pushes <paramref name="count"/> zeroed <typeparamref name="T"/>s and
    /// returns them to write into: for memory used within the call. The first
    /// one's address is a multiple of <paramref name="align"/>, a power of two,
    /// or of <typeparamref name="T"/>'s own alignment when it is 0. Throws
    /// <see cref="OutOfMemoryException"/> when they do not fit: the capacity is
    /// the owner's choice, so running past it is a fault of the program, not a
    /// result to handle.
    /// </summary>
    public Span<T> Push<T>(int count, int align = 0) where T : unmanaged => Span(PushSlice<T>(count, align));

    /// <summary>
    /// Pushes as <see cref="Push{T}"/> does, and returns a slice to keep: in a
    /// field, a node, state that lasts across frames. <see cref="Span{T}(ArenaSlice{T})"/>
    /// gives the memory again.
    /// </summary>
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
    /// The memory of <paramref name="slice"/>, pushed on this arena. A slice
    /// that does not fit in the arena throws; one whose memory was popped is
    /// still in the block, but holds whatever was pushed there since.
    /// </summary>
    public unsafe Span<T> Span<T>(ArenaSlice<T> slice) where T : unmanaged
    {
        if (slice.Count == 0) return default;
        nuint end = slice.Offset + (nuint)slice.Count * (nuint)sizeof(T);
        if (end < slice.Offset || end > Capacity)
            throw new ArgumentOutOfRangeException(nameof(slice), "The slice is not in this arena.");
        return new Span<T>((byte*)_header + HeaderSize + slice.Offset, slice.Count);
    }

    /// <summary>
    /// The bytes pushed since <paramref name="pos"/>, a position read from
    /// <see cref="Pos"/>, as one slice: consecutive pushes of bytes are
    /// contiguous, so data pushed a piece at a time (as it arrives from a pipe,
    /// say) is kept as one run.
    /// </summary>
    public ArenaSlice<byte> BytesSince(nuint pos)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(pos, Pos);
        return new ArenaSlice<byte>(pos, checked((int)(Pos - pos)));
    }

    /// <summary>
    /// Frees everything pushed after <paramref name="pos"/>, a position read
    /// from <see cref="Pos"/>. Spans and slices of what was freed must no longer
    /// be used: the next push hands the same memory out again.
    /// </summary>
    public unsafe void PopTo(nuint pos)
    {
        Debug.Assert(pos <= Pos, "PopTo a position past the arena's position");
        if (_header != null && pos < _header->Pos) _header->Pos = pos;
    }

    // The alignment of T: where the runtime places it after a byte.
    internal static unsafe nuint AlignOf<T>() where T : unmanaged => (nuint)(sizeof(AlignProbe<T>) - sizeof(T));

    [StructLayout(LayoutKind.Sequential)]
    private struct AlignProbe<T> where T : unmanaged
    {
        public byte Byte;
        public T Value;
    }
}

/// <summary>
/// Memory pushed on an <see cref="Arena"/>, to keep: where it starts in the
/// arena and how many <typeparamref name="T"/>s it holds. <c>arena.Span(slice)</c>
/// gives the memory. <c>default</c> is an empty slice.
/// </summary>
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
/// A scope on a thread's scratch arena, for temporary memory: what is pushed
/// on <see cref="Arena"/> inside the scope is freed when it ends.
///
/// <code>
/// using var scratch = Scratch.Begin();
/// Span&lt;byte&gt; bytes = scratch.Arena.Push&lt;byte&gt;(n);
/// </code>
///
/// <para>Each thread has two scratch arenas, made the first time it asks and
/// kept as long as the process runs. A function that pushes its result on an
/// arena it was given, and also wants scratch memory, passes that arena to
/// <see cref="Begin(Arena)"/>: it then gets the other scratch arena, so popping
/// its scratch never frees its result, even when the caller's arena is itself
/// a scratch arena.</para>
///
/// <para>Scopes on one arena end in the reverse order they began, which
/// <c>using</c> gives. A <see cref="Scratch"/> is a <c>ref struct</c>, so it cannot
/// outlive the scope that began it.</para>
/// </summary>
public ref struct Scratch
{
    /// <summary>
    /// How large each scratch arena is. On Linux the pages are committed only
    /// when touched, so this bounds a scope's temporary memory (a clipboard
    /// payload, a picture being decoded) rather than costing memory up front.
    /// </summary>
    public const int ArenaCapacity = 64 << 20;

    [ThreadStatic] private static Arena s_first;
    [ThreadStatic] private static Arena s_second;

    /// <summary>The arena to push temporary memory on.</summary>
    public readonly Arena Arena;

    // Where the arena was when the scope began; Dispose pops back to it.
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
