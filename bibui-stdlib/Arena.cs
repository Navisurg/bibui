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
/// <para>The memory is native, so it never moves: a pointer or a span into it
/// can be handed to native code without pinning, and the GC never sees it.
/// Every push is zeroed.</para>
///
/// <para><see cref="Arena"/> is a handle: a copy names the same block, so it can
/// be passed by value and kept in a field. The block's position and capacity
/// live in the block itself. Whoever calls <see cref="Create"/> owns the block
/// and releases it; after that every copy of the handle dangles. An arena is
/// used from one thread at a time.</para>
///
/// <para><c>default(Arena)</c> is a valid arena with no room: its
/// <see cref="Pos"/> and <see cref="Capacity"/> are 0, a push of nothing
/// succeeds and releasing it does nothing.</para>
/// </summary>
public readonly unsafe struct Arena
{
    // The block starts with this header, then HeaderSize bytes after the
    // block's start comes the memory pushes hand out. Pos counts from there.
    private struct Header
    {
        public nuint Pos;
        public nuint Capacity;
    }

    // Room for the header, keeping the first push on a cache line of its own.
    // The block itself is allocated aligned to the same.
    private const int HeaderSize = 64;

    // null: the zero arena, which has no room.
    private readonly Header* _header;

    private Arena(Header* header) => _header = header;

    /// <summary>
    /// Allocates an arena of <paramref name="capacity"/> bytes. The caller owns
    /// it and frees it with <see cref="Release"/>. On Linux the pages of a large
    /// block are committed by the OS only when a push first touches them, so a
    /// generous capacity costs address space, not memory.
    /// </summary>
    public static Arena Create(nuint capacity)
    {
        var header = (Header*)NativeMemory.AlignedAlloc(HeaderSize + capacity, HeaderSize);
        header->Pos = 0;
        header->Capacity = capacity;
        return new Arena(header);
    }

    /// <summary>Frees the block. Every copy of this handle dangles afterwards. Does nothing for the zero arena.</summary>
    public void Release()
    {
        if (_header != null) NativeMemory.AlignedFree(_header);
    }

    /// <summary>How many bytes have been pushed, padding included: a position to <see cref="PopTo"/> later.</summary>
    public nuint Pos => _header == null ? 0 : _header->Pos;

    /// <summary>How many bytes the arena can hand out in all.</summary>
    public nuint Capacity => _header == null ? 0 : _header->Capacity;

    /// <summary>True when both handles name the same block (two zero arenas are the same).</summary>
    public bool Is(Arena other) => _header == other._header;

    /// <summary>
    /// Pushes <paramref name="size"/> zeroed bytes whose address is a multiple
    /// of <paramref name="align"/>, a power of two. Throws
    /// <see cref="OutOfMemoryException"/> when they do not fit: the capacity is
    /// the owner's choice, so running past it is a fault of the program, not a
    /// result to handle.
    /// </summary>
    public byte* Push(nuint size, nuint align)
    {
        Debug.Assert(align != 0 && BitOperations.IsPow2(align), "align must be a power of two");
        if (_header == null)
        {
            if (size == 0) return null;
            throw new OutOfMemoryException($"Arena: a push of {size} bytes on the zero arena, which has no room.");
        }
        byte* data = (byte*)_header + HeaderSize;
        nuint address = (nuint)(data + _header->Pos);
        nuint start = ((address + align - 1) & ~(align - 1)) - (nuint)data;
        if (start > _header->Capacity || size > _header->Capacity - start)
            throw new OutOfMemoryException($"Arena: a push of {size} bytes at {_header->Pos} past its capacity of {_header->Capacity}.");
        _header->Pos = start + size;
        byte* result = data + start;
        NativeMemory.Clear(result, size);
        return result;
    }

    /// <summary>Pushes <paramref name="count"/> zeroed <typeparamref name="T"/>s, aligned as <typeparamref name="T"/> is.</summary>
    public T* Push<T>(int count) where T : unmanaged
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        return (T*)Push(checked((nuint)count * (nuint)sizeof(T)), AlignOf<T>());
    }

    /// <summary>Pushes <paramref name="count"/> zeroed <typeparamref name="T"/>s and returns them as a span.</summary>
    public Span<T> PushSpan<T>(int count) where T : unmanaged => new(Push<T>(count), count);

    /// <summary>
    /// Frees everything pushed after <paramref name="pos"/>, a position read
    /// from <see cref="Pos"/>. Pointers and spans into what was freed must no
    /// longer be used: the next push hands the same memory out again.
    /// </summary>
    public void PopTo(nuint pos)
    {
        Debug.Assert(pos <= Pos, "PopTo a position past the arena's position");
        if (_header != null && pos < _header->Pos) _header->Pos = pos;
    }

    /// <summary>The alignment of <typeparamref name="T"/>: where the runtime places it after a byte.</summary>
    public static nuint AlignOf<T>() where T : unmanaged => (nuint)(sizeof(AlignProbe<T>) - sizeof(T));

    [StructLayout(LayoutKind.Sequential)]
    private struct AlignProbe<T> where T : unmanaged
    {
        public byte Byte;
        public T Value;
    }
}

/// <summary>
/// A scope on a thread's scratch arena, for temporary memory: what is pushed
/// on <see cref="Arena"/> inside the scope is freed when it ends.
///
/// <code>
/// using var scratch = Scratch.Begin();
/// Span&lt;byte&gt; bytes = scratch.Arena.PushSpan&lt;byte&gt;(n);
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
