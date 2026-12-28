using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core.Internal;

namespace Nino.Core.CompilerServices
{
    /// <summary>
    /// The writer's next byte and its free bytes, taken from the writer once
    /// (<see cref="NinoWriteCursor(ref Writer)"/>) and kept in a local while the items of a run (<see cref="INinoWriteItem"/>)
    /// write there: the JIT holds it in two registers. A part that a formatter writes gives it back to the writer around
    /// that call (<see cref="Back"/>, <see cref="Take"/>).
    /// </summary>
    /// <remarks>
    /// Its address never reaches a method that is not inlined: one that did kept the cursor in memory, each element
    /// storing and loading it (#460, #305's lead step). Such a method takes the cursor's values
    /// (<see cref="Writer.UnsafeGrowAt"/>), or writes at a cursor of its own (<see cref="End"/>).
    /// </remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public ref struct NinoWriteCursor
    {
        // The next byte, as Writer keeps it per target: a reference field on .NET 8+, an empty span over it on
        // netstandard2.1 (no reference fields before .NET 7).
#if NET8_0_OR_GREATER
        private ref byte _cur;
#else
        private Span<byte> _cur;
#endif
        private int _avail;

        /// <summary>The cursor of <paramref name="writer"/>, which the caller gives back with <see cref="Back"/>
        /// before anything else writes to it.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NinoWriteCursor(scoped ref Writer writer)
        {
#if NET8_0_OR_GREATER
            _cur = ref writer.UnsafeCursor(out _avail);
#else
            _cur = MemoryMarshal.CreateSpan(ref writer.UnsafeCursor(out _avail), 0);
#endif
        }

        /// <summary>The cursor at <paramref name="destination"/>, with <paramref name="available"/> free bytes.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NinoWriteCursor(scoped ref byte destination, int available)
        {
            // In a buffer, as the writer's own (Writer.UnsafeSetCursor).
#if NET8_0_OR_GREATER
            _cur = ref Unsafe.AsRef(in destination);
#else
            _cur = MemoryMarshal.CreateSpan(ref Unsafe.AsRef(in destination), 0);
#endif
            _avail = available;
        }

        /// <summary>Its position in the buffer of <paramref name="writer"/>, whose end its window reaches: the same after
        /// a growth.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal readonly int PositionIn(ref Writer writer) => writer.UnsafeBuffer.Buffer.Length - _avail;

        /// <summary>
        /// Writes one item through <paramref name="writer"/>, where its caller found <paramref name="space"/> bytes free
        /// for the element it is in; <paramref name="open"/> as in <see cref="INinoWriteItem.UnsafeWrite"/>.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void Write<TItem>(scoped ref byte item, int space, int open, ref Writer writer)
            where TItem : struct, INinoWriteItem
        {
            var cursor = new NinoWriteCursor(ref writer);
            cursor.Advance(default(TItem).UnsafeWrite(ref item, ref cursor, 0, space, open, ref writer));
            cursor.Back(ref writer);
        }

        private ref byte Cur
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
#if NET8_0_OR_GREATER
            get => ref _cur;
#else
            get => ref MemoryMarshal.GetReference(_cur);
#endif
        }

        /// <summary>The free bytes from the cursor on.</summary>
        public readonly int Available
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => _avail;
        }

        /// <summary>The byte <paramref name="at"/> bytes after the cursor.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ref byte At(int at) => ref Unsafe.Add(ref Cur, at);

        /// <summary>The cursor and the free bytes from it on.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ref byte Peek(out int available)
        {
            available = _avail;
            return ref Cur;
        }

        /// <summary>
        /// In a method that writes an item at a cursor of its own, made of its caller's
        /// (<paramref name="destination"/>, <paramref name="available"/>): moves past the last <paramref name="size"/>
        /// bytes and returns the bytes written since. Negative where the buffer grew meanwhile: then
        /// <paramref name="writer"/> has the cursor. The caller hands that to <see cref="Pass"/>.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int End(int size, scoped ref byte destination, int available, ref Writer writer)
        {
            Advance(size);
            // The window's end is the buffer's: where it was unless the buffer is another.
            if (Unsafe.AreSame(ref At(_avail), ref Unsafe.Add(ref destination, available)))
                return available - _avail;
            Back(ref writer);
            return -1;
        }

        /// <summary>
        /// What <see cref="INinoWriteItem.UnsafeWrite"/> returns for an item that another method wrote
        /// <paramref name="at"/> bytes after the cursor: <paramref name="written"/> is what <see cref="End"/> returned there.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Pass(int written, int at, ref Writer writer)
        {
            if (written >= 0)
                return at + written;
            Take(ref writer);
            return 0;
        }

        /// <summary>Gives the cursor back to <paramref name="writer"/>, the writer it was taken from.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Back(ref Writer writer) => writer.UnsafeSetCursor(ref Cur, _avail);

        /// <summary>Takes the cursor again from <paramref name="writer"/>, after a write through it.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void Take(ref Writer writer)
        {
#if NET8_0_OR_GREATER
            _cur = ref writer.UnsafeCursor(out _avail);
#else
            _cur = MemoryMarshal.CreateSpan(ref writer.UnsafeCursor(out _avail), 0);
#endif
        }

        /// <summary>Room for <paramref name="size"/> bytes at the cursor, the buffer grown out of line where they do
        /// not fit; returns the cursor.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal ref byte Room(int size, ref Writer writer)
        {
            if ((uint)size > (uint)_avail)
                Grow(0, size, ref writer);
            return ref Cur;
        }

        /// <summary>Grows the buffer to <paramref name="size"/> free bytes from <paramref name="at"/> bytes after the
        /// cursor, which stays where it is.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void Grow(int at, int size, ref Writer writer)
        {
            writer.UnsafeGrowAt(_avail, at, size);
            Take(ref writer);
        }

        /// <summary>Moves the cursor past <paramref name="size"/> bytes written at it (<see cref="Room"/>).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void Advance(int size)
        {
#if NET8_0_OR_GREATER
            _cur = ref Unsafe.Add(ref _cur, (nuint)(uint)size);
#else
            _cur = MemoryMarshal.CreateSpan(ref Unsafe.Add(ref Cur, (nuint)(uint)size), 0);
#endif
            _avail -= size;
        }
    }
}
