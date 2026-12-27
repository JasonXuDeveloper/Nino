using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core.Internal;

namespace Nino.Core.CompilerServices
{
    /// <summary>
    /// The position of a run's read, which the parts of a generated chain move themselves (<see cref="INinoPart"/>), as
    /// <see cref="NinoWriteCursor"/> is a write's: the next byte and the bytes left, in a local the JIT keeps in two
    /// registers. x64 has five registers that outlive a call, and each string of an element is a call: with a position
    /// of its own for the element, its groups and the run, a class with two strings stored and loaded the difference
    /// around every one of them.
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
        }

        /// <summary>The bytes left.</summary>
        internal readonly int Available
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => _avail;
        }

        /// <summary>
        /// <see cref="INinoItem.ReadAt"/> of a part or a chain, by its <see cref="INinoPart.UnsafeRead"/>. As
        /// <see cref="Read"/> and <see cref="ReadBody"/> it calls the chain itself: the JIT inlines at most 20 levels, and
        /// a string in a struct in a pair takes them all (a level more left ten calls an element).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int ReadAt<TPart>(TPart part, ref byte source, int available, scoped ref byte item, bool fresh)
            where TPart : struct, INinoPart
        {
            int bytes = part.FixedBytes;
            var cursor = new NinoReadCursor(ref source, available);
            cursor.Hold(bytes);
            bool read = part.UnsafeRead(ref cursor, ref item, fresh) || !part.Leaves;
            // Raw parts only: a constant, which the difference would hide from the JIT.
            if (bytes != 0 && bytes == part.RequiredWriteSpace)
                return bytes;
            return read ? available - cursor._avail : NinoFlatRuns.Left;
        }

        /// <summary>
        /// Reads a part or a chain, with the bytes of its raw parts checked and set aside at once
        /// (<see cref="INinoPart.FixedBytes"/>); false for an element its run leaves.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool Read<TPart>(TPart part, scoped ref byte item, bool fresh) where TPart : struct, INinoPart
        {
            Hold(part.FixedBytes);
            return part.UnsafeRead(ref this, ref item, fresh) || !part.Leaves;
        }

        /// <summary>
        /// <see cref="Read"/> of the body of a run's element: one it leaves puts the position back to
        /// <paramref name="start"/>, where the element began, for the formatter that reads it instead. Every element of
        /// a run reads its body so (NinoFlat's Typed has these lines written out): its raw parts are set aside by then, and
        /// a run that went on would be past them.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool ReadBody<TBody>(TBody body, scoped ref byte item, bool fresh, NinoReadCursor start)
            where TBody : struct, INinoPart
        {
            Hold(body.FixedBytes);
            if (body.UnsafeRead(ref this, ref item, fresh) || !body.Leaves)
                return true;
            this = start;
            return false;
        }

        /// <summary>Checks and sets aside the bytes of a chain's raw parts (<see cref="INinoPart.FixedBytes"/>).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void Hold(int bytes)
        {
            if (bytes == 0)
                return;
            _avail -= bytes;
            if (_avail < 0)
                NinoThrow.EndOfData();
        }

        /// <summary>The next byte, and the bytes left from it.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal readonly ref byte Peek(out int available)
        {
            available = _avail;
#if NET8_0_OR_GREATER
            return ref _cur;
#else
            return ref MemoryMarshal.GetReference(_cur);
#endif
        }

        /// <summary>Moves past <paramref name="size"/> bytes, which the caller found to be there, and sets the
        /// <paramref name="aside"/> after them aside for a raw part (<see cref="Take"/>).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void Advance(int size, int aside = 0)
        {
            Take(size);
            _avail -= size + aside;
        }

        /// <summary>
        /// Moves past <paramref name="header"/> bytes into the region of <paramref name="length"/> behind them, which the
        /// caller found to be there: its bytes are the only ones left, until <see cref="Leave"/> gets the bytes after it,
        /// returned here.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal int Enter(int header, int length)
        {
            int after = _avail - header - length;
            Take(header);
            _avail = length;
            return after;
        }

        /// <summary>Moves past what a region has left, to the <paramref name="after"/> bytes behind it.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void Leave(int after)
        {
            Take(_avail);
            _avail = after;
        }

        /// <summary>The next <paramref name="size"/> bytes, already set aside (<see cref="Read"/>), and moves past
        /// them.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal ref byte Take(int size)
        {
            // Moves first: the bytes are then at a displacement, with no second register for where they began.
#if NET8_0_OR_GREATER
            _cur = ref Unsafe.Add(ref _cur, (nuint)(uint)size);
            return ref Unsafe.Subtract(ref _cur, (nuint)(uint)size);
#else
            ref byte source = ref MemoryMarshal.GetReference(_cur);
            _cur = MemoryMarshal.CreateSpan(ref Unsafe.Add(ref source, (nuint)(uint)size), 0);
            return ref source;
#endif
        }
    }
}
