using Bibui.Platform.Wayland.Protocol;

namespace Bibui.Platform.Wayland;

/// <summary>A buffer in the pool, and where it is in its life.</summary>
internal struct BufferSlot
{
    public ShmBuffer Buffer;

    /// <summary>Attached and committed: the compositor holds it until <c>wl_buffer.release</c>.</summary>
    public bool Busy;

    /// <summary>Of an old size: destroyed on its release rather than reused.</summary>
    public bool Retired;
}

/// <summary>
/// The buffers a surface is presented from, and which of them the compositor
/// still holds.
///
/// <para>A buffer is busy from the commit that attaches it until the
/// compositor's <c>wl_buffer.release</c>; only a free one may be drawn into.
/// Up to <see cref="Depth"/> buffers of the current size exist (double or
/// triple buffering). A resize retires the old ones: a free one is dead at
/// once, a busy one when the compositor releases it, since destroying a
/// buffer it may still be reading is undefined.</para>
///
/// <para>Bookkeeping only: the pool makes and destroys nothing. It answers
/// <see cref="Allocate"/> when a buffer should be made, which the caller makes
/// and <see cref="Add"/>s, and it hands the buffers that died to the caller
/// (<see cref="TakeDead"/>) to destroy. So it is tested without a compositor,
/// over buffers that are only handles. Not thread-safe: everything happens on
/// the loop thread.</para>
/// </summary>
internal sealed class BufferPool
{
    /// <summary>What <see cref="Acquire"/> returns when every buffer is busy.</summary>
    public const int None = -1;

    /// <summary>What <see cref="Acquire"/> returns when the caller should make a buffer of the size asked and <see cref="Add"/> it.</summary>
    public const int Allocate = -2;

    /// <summary>Buffers of the current size kept in rotation: 2 is double buffering, 3 triple.</summary>
    public readonly int Depth;

    /// <summary>How many more than <see cref="Depth"/> may exist when the compositor holds them all for too long.</summary>
    public readonly int MaxExtra;

    // Every buffer alive, in the order they were made; the first free one is
    // drawn into. Grows (rarely) when a resize retires more than it holds.
    private BufferSlot[] _slots = new BufferSlot[8];
    private int _count;
    private int _width, _height;

    // Buffers that died since the caller last took them.
    private ShmBuffer[] _dead = new ShmBuffer[8];
    private int _deadCount;

    public BufferPool(int depth, int maxExtra = 2)
    {
        Depth = depth >= 1 ? depth : throw new ArgumentOutOfRangeException(nameof(depth));
        MaxExtra = maxExtra;
    }

    /// <summary>Every buffer alive, including retired ones the compositor has yet to release.</summary>
    public int Count => _count;

    public int BusyCount
    {
        get
        {
            int n = 0;
            for (int i = 0; i < _count; i++) if (_slots[i].Busy) n++;
            return n;
        }
    }

    /// <summary>Retired buffers still waiting for their release.</summary>
    public int RetiredCount
    {
        get
        {
            int n = 0;
            for (int i = 0; i < _count; i++) if (_slots[i].Retired) n++;
            return n;
        }
    }

    /// <summary>
    /// A free buffer of <paramref name="width"/> × <paramref name="height"/>, as
    /// its slot (<see cref="BufferAt"/>); <see cref="Allocate"/> while fewer
    /// than <see cref="Depth"/> exist at that size (or, with
    /// <paramref name="allowExtra"/>, fewer than Depth + MaxExtra); else
    /// <see cref="None"/>. A new size retires the old one's buffers: take the
    /// dead ones afterwards.
    /// </summary>
    public int Acquire(int width, int height, bool allowExtra = false)
    {
        if (width != _width || height != _height) Resize(width, height);

        int current = 0;
        for (int i = 0; i < _count; i++)
        {
            ref var s = ref _slots[i];
            if (s.Retired) continue;
            if (!s.Busy) return i;
            current++;
        }
        return current < Depth || (allowExtra && current < Depth + MaxExtra) ? Allocate : None;
    }

    /// <summary>A buffer the caller made after <see cref="Allocate"/>, at the size asked; returns its slot.</summary>
    public int Add(ShmBuffer buffer)
    {
        if (_count == _slots.Length) Array.Resize(ref _slots, _slots.Length * 2);
        _slots[_count] = new BufferSlot { Buffer = buffer };
        return _count++;
    }

    public ShmBuffer BufferAt(int slot) => _slots[slot].Buffer;

    /// <summary>The buffer was attached and committed: the compositor holds it until it releases it.</summary>
    public void Submitted(WlBuffer wl)
    {
        int i = SlotOf(wl);
        if (i < 0) throw new InvalidOperationException("buffer is not in this pool");
        _slots[i].Busy = true;
    }

    /// <summary>
    /// The compositor released <paramref name="wl"/>. A retired buffer dies.
    /// Returns false for a buffer this pool does not hold (already destroyed),
    /// which is not an error: a release can race the destroy.
    /// </summary>
    public bool Released(WlBuffer wl)
    {
        int i = SlotOf(wl);
        if (i < 0) return false;
        _slots[i].Busy = false;
        if (_slots[i].Retired) Die(i);
        return true;
    }

    /// <summary>Every buffer dies, busy or not: the surface is going away.</summary>
    public void Clear()
    {
        while (_count > 0) Die(_count - 1);
        _width = _height = 0;
    }

    /// <summary>
    /// The buffers that died since the last call, for the caller to destroy.
    /// Valid until the pool is next changed.
    /// </summary>
    public ReadOnlySpan<ShmBuffer> TakeDead()
    {
        var dead = _dead.AsSpan(0, _deadCount);
        _deadCount = 0;
        return dead;
    }

    private void Resize(int width, int height)
    {
        _width = width;
        _height = height;
        for (int i = _count - 1; i >= 0; i--)
        {
            ref var s = ref _slots[i];
            if (s.Buffer.Width == width && s.Buffer.Height == height) { s.Retired = false; continue; }
            if (s.Busy) { s.Retired = true; continue; }
            Die(i);
        }
    }

    // Takes slot i out, keeping the others in order, and hands its buffer over as dead.
    private void Die(int i)
    {
        if (_deadCount == _dead.Length) Array.Resize(ref _dead, _dead.Length * 2);
        _dead[_deadCount++] = _slots[i].Buffer;
        Array.Copy(_slots, i + 1, _slots, i, _count - i - 1);
        _slots[--_count] = default;
    }

    private int SlotOf(WlBuffer wl)
    {
        for (int i = 0; i < _count; i++) if (_slots[i].Buffer.Wl == wl) return i;
        return -1;
    }
}
