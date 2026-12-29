using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core.Internal;

namespace Nino.Core.CompilerServices
{
    /// <summary>
    /// The position of a run's read, which the parts of a generated chain move themselves
    /// (<see cref="INinoReadItem"/>), as <see cref="NinoWriteCursor"/> is a write's: the next byte and the bytes left,
    /// in a local the JIT keeps in two registers. x64 has five registers that outlive a call, and each string of an
    /// element is a call: with a position of its own for the element, its groups and the run, a class with two strings
    /// stored and loaded the difference around every one of them.
    /// </summary>
    /// <remarks>Every member is inlined, and the cursor's address never reaches a call that is not: it would stay in
    /// memory (<see cref="NinoWriteCursor"/>).</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public ref struct NinoReadCursor
    {
        // As NinoWriteCursor keeps it per target.
#if NET8_0_OR_GREATER
        private ref byte _cur;
#else
        private Span<byte> _cur;
#endif
        private int _avail;

        // From _cur to the next byte: what the raw parts took since the last step by a size from the data. The JIT sees
        // a constant (a part whose paths meet settles it before), so the loads are at a displacement and the position
        // moves once for all of them. With a step per part the next element of a run waited for each: objects of four
        // parts were read into in 1.7 times the cycles.
        private int _at;

        /// <summary>The cursor at <paramref name="source"/>, with <paramref name="available"/> bytes.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NinoReadCursor(ref byte source, int available)
        {
#if NET8_0_OR_GREATER
            _cur = ref source;
#else
            _cur = MemoryMarshal.CreateSpan(ref source, 0);
#endif
            _avail = available;
            _at = 0;
        }

        /// <summary>The bytes left.</summary>
        internal readonly int Available
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => _avail;
        }

        /// <summary>
        /// Reads an item or a chain at <paramref name="source"/>; returns the bytes it took, or <see cref="Left"/> for
        /// an element its run leaves. As <see cref="Read"/> it calls the chain itself: the JIT inlines at most 20
        /// levels, and a string in a struct in a pair takes them all (a level more left ten calls an element).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int ReadAt<TItem>(ref byte source, int available, scoped ref byte item, bool fresh)
            where TItem : struct, INinoItem
        {
            var cursor = new NinoReadCursor(ref source, available);
            cursor.Hold(default(TItem).FixedBytes);
            bool read = default(TItem).UnsafeRead(ref cursor, ref item, fresh) ||
                (default(TItem).Leaves & NinoLeaves.Read) == 0;
            // Raw parts only: a constant, which the difference would hide from the JIT.
            if (default(TItem).FixedBytes != 0 && default(TItem).FixedBytes == default(TItem).WriteSpace)
                return default(TItem).FixedBytes;
            return read ? available - cursor._avail : Left;
        }

        /// <summary>What <see cref="ReadAt{TItem}"/> returns for an element its run leaves.</summary>
        internal const int Left = int.MinValue;

        /// <summary>
        /// Reads an item or a chain, with the bytes of its raw parts checked and set aside at once
        /// (<see cref="INinoReadItem.FixedBytes"/>); false for an element its run leaves, with the position anywhere in
        /// it.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool Read<TItem>(TItem item, scoped ref byte element, bool fresh) where TItem : struct, INinoReadItem
        {
            Hold(item.FixedBytes);
            return item.UnsafeRead(ref this, ref element, fresh) || (item.Leaves & NinoLeaves.Read) == 0;
        }

        /// <summary>Checks the bytes of a chain's raw parts (<see cref="INinoReadItem.FixedBytes"/>) and sets them
        /// aside.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void Hold(int bytes)
        {
            _avail -= bytes;
            if (bytes != 0 && _avail < 0)
                NinoThrow.EndOfData();
        }

        /// <summary>The next byte, and the bytes left from it.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal readonly ref byte Peek(out int available)
        {
            available = _avail;
            return ref At(_at);
        }

        /// <summary>The next <paramref name="size"/> bytes (a constant), already set aside (<see cref="Hold"/>), and
        /// moves past them.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal ref byte Take(int size)
        {
            _at += size;
            return ref At(_at - size);
        }

        /// <summary>Moves past <paramref name="size"/> bytes (a constant), which the caller found to be there with the
        /// <paramref name="aside"/> after them, set aside for a raw part.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void Skip(int size, int aside)
        {
            _at += size;
            _avail -= size + aside;
        }

        /// <summary>Moves past <paramref name="size"/> bytes, which the caller found to be there.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void Advance(int size)
        {
            Move(size);
            _avail -= size;
        }

        /// <summary>Moves to the next byte: before a part's paths meet, where they took different sizes.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void Settle() => Move(0);

        /// <summary>The next element of a loop begins, settled (<see cref="Settle"/>): the JIT carries no constant
        /// around a loop.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void Begin() => _at = 0;

        /// <summary>
        /// Moves past <paramref name="header"/> bytes into the region of <paramref name="length"/> behind them, which the
        /// caller found to be there: its bytes are the only ones left, until <see cref="Leave"/> gets the bytes after it,
        /// returned here.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal int Enter(int header, int length)
        {
            int after = _avail - header - length;
            _at += header;
            _avail = length;
            return after;
        }

        /// <summary>Moves past what a region has left, to the <paramref name="after"/> bytes behind it.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void Leave(int after)
        {
            Move(_avail);
            _avail = after;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void Move(int size)
        {
#if NET8_0_OR_GREATER
            _cur = ref At(_at + size);
#else
            _cur = MemoryMarshal.CreateSpan(ref At(_at + size), 0);
#endif
            _at = 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private readonly ref byte At(int offset) =>
#if NET8_0_OR_GREATER
            ref Unsafe.Add(ref _cur, (nuint)(uint)offset);
#else
            ref Unsafe.Add(ref MemoryMarshal.GetReference(_cur), (nuint)(uint)offset);
#endif
    }
}
