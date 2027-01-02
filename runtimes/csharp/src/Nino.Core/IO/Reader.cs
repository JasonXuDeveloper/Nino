using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core.CompilerServices;
using Nino.Core.Internal;

namespace Nino.Core
{
    /// <summary>
    /// Reads Nino binary data. Every read is bounds checked, and lengths are validated against the remaining
    /// bytes before anything is allocated.
    /// </summary>
    public ref partial struct Reader
    {
        // A reader made by ReadSlice or ReadRegion continues its parent's state and shares its data: it ends at the
        // reader's end, and positions count from the start of the top-level data. So a region needs no origin of
        // its own (deferrals are keyed by position), and the section after it is found from the parent's position
        // and the region's end.
        //
        // The data is held two ways (the only code that differs per target, in the "Cursor" section below):
        // .NET 8+ keeps a cursor (ref fields: the next byte, the bytes left, and the start for positions), so a read is a
        // load at the cursor and an add to it, with one register fewer than a span and a position (no sign
        // extension and add per access). netstandard has no ref fields and keeps the span and a position. Every
        // other member uses the cursor primitives (Cur, Avail, Skip, Pos...), so the rest of the reader, the
        // formatters and generated code are the same for both.
#if NET8_0_OR_GREATER
        private ref byte _cur;
        private int _avail;
        private ref byte _origin; // not readonly: CopyTo
#else
        private ReadOnlySpan<byte> _data;
        private int _pos;
#endif

        // Open class bodies, and open regions (see NinoDepth).
        internal int Depth;
        private int _regions;

        // Back references and deferred bodies, created on first use and shared with the readers made from this
        // one: the hot struct stays four values (data, position, depth, regions) and one reference.
        private NinoReadContext _context;

        /// <exception cref="PlatformNotSupportedException">The host is big-endian.</exception>
        // AggressiveInlining, as everything a top-level call inlines: the JIT counts what it inlines into a method
        // without being told to against the method's inlining budget, together with everything that inlines into
        // it in turn, and with the budget spent leaves even the helpers marked AggressiveInlining as calls.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Reader(ReadOnlySpan<byte> data)
        {
            // A JIT-time constant on CoreCLR, NativeAOT and Mono: the check folds away.
            if (!BitConverter.IsLittleEndian)
                NinoThrow.BigEndianHost();
            // One block clear rather than a store per field: less IL, which the top-level calls inline together
            // with the body within the JIT's inlining budget.
            this = default;
#if NET8_0_OR_GREATER
            // Through a local: a reader in memory would store a field and load it back.
            ref byte origin = ref MemoryMarshal.GetReference(data);
            _origin = ref origin;
            _cur = ref origin;
            _avail = data.Length;
#else
            _data = data;
#endif
        }

        // ---- Cursor: the data and the position, per target. Nothing else reads the fields above.

        /// <summary>
        /// A part of a reader that already passed the endianness check: the bytes of <paramref name="data"/> (from the
        /// start of the top-level data) from <paramref name="pos"/> to its end.
        /// </summary>
        private Reader(ReadOnlySpan<byte> data, int pos, int depth, int regions, NinoReadContext context)
        {
#if NET8_0_OR_GREATER
            ref byte origin = ref MemoryMarshal.GetReference(data);
            _origin = ref origin;
            _cur = ref Unsafe.Add(ref origin, (nuint)(uint)pos);
            _avail = data.Length - pos;
#else
            _data = data;
            _pos = pos;
#endif
            Depth = depth;
            _regions = regions;
            _context = context;
        }

#if NET8_0_OR_GREATER
        /// <summary>A part of a reader: <paramref name="length"/> bytes from <paramref name="cur"/>.</summary>
        private Reader(ref byte origin, ref byte cur, int length, int depth, int regions, NinoReadContext context)
        {
            _origin = ref origin;
            _cur = ref cur;
            _avail = length;
            Depth = depth;
            _regions = regions;
            _context = context;
        }
#endif

        /// <summary>
        /// Copies this reader into <paramref name="target"/> one field at a time: a loop reads through a local copy
        /// (its position stays in registers) and copies it back. A struct assignment copies the reader as one 32-byte
        /// vector and one 8-byte value, loaded right after its fields were stored one at a time (the position and the
        /// depth, by the code before it): the CPU cannot forward a load from several smaller stores and waits for them
        /// to reach the cache, about 15 cycles for each copy. For generated code.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        [EditorBrowsable(EditorBrowsableState.Never)]
        public readonly void CopyTo(ref Reader target)
        {
            CopyCursorTo(ref target);
            target.Depth = Depth;
            target._regions = _regions;
            target._context = _context;
        }

        /// <summary>
        /// Copies only the data and the position into <paramref name="target"/>, for a positional body that opens no
        /// class body and tracks no reference (a local reader; <see cref="CopyPositionTo"/> is the way back): its reads
        /// touch nothing else (no region, so no deferred section either). The three other fields were loaded, held
        /// (spilled where registers ran out) and stored back per body, every element of a collection of such classes.
        /// For generated code.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        [EditorBrowsable(EditorBrowsableState.Never)]
        public readonly void CopyCursorTo(ref Reader target)
        {
#if NET8_0_OR_GREATER
            target._cur = ref _cur;
            target._avail = _avail;
            target._origin = ref _origin;
#else
            target._data = _data;
            target._pos = _pos;
#endif
        }

        /// <summary>
        /// Copies only the position into <paramref name="target"/>, the reader this local copy was taken from
        /// (<see cref="CopyCursorTo"/>). Nothing then uses the local's start of the data, which a body or a loop would
        /// otherwise hold until its end, in a register or on the stack. For generated code.
        /// </summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly void CopyPositionTo(ref Reader target)
        {
#if NET8_0_OR_GREATER
            target._cur = ref _cur;
            target._avail = _avail;
#else
            target._pos = _pos;
#endif
        }

        /// <summary>Generated code: takes the current data reference without taking the reader's address.</summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ref byte TakeCursor() => ref Cur;

        /// <summary>Generated code: advances the data reference after a bounds check.</summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ref byte AdvanceCursor(ref byte cursor, int size) =>
            ref Unsafe.Add(ref cursor, (nint)(uint)size);

        /// <summary>Generated code: commits a cursor advanced within this reader's current bounds.</summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void GiveCursor(ref byte cursor, int remaining)
        {
#if NET8_0_OR_GREATER
            // Rebase on the reader's own reference so the argument cannot escape into the reader.
            _cur = ref Unsafe.Add(ref _cur, Unsafe.ByteOffset(ref _cur, ref cursor));
            _avail = remaining;
#else
            _pos = _data.Length - remaining;
#endif
        }

        /// <summary>The next byte.</summary>
        private ref byte Cur
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
#if NET8_0_OR_GREATER
            get => ref _cur;
#else
            // Zero-extended: positions are never negative.
            get => ref Unsafe.Add(ref MemoryMarshal.GetReference(_data), (nint)(uint)_pos);
#endif
        }

        /// <summary>The number of bytes left.</summary>
        private int Avail
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
#if NET8_0_OR_GREATER
            get => _avail;
#else
            get => _data.Length - _pos;
#endif
        }

        /// <summary>Moves past <paramref name="count"/> bytes (checked by the caller).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void Skip(int count)
        {
#if NET8_0_OR_GREATER
            // Counts are never negative: zero-extended (free) rather than sign-extended.
            _cur = ref Unsafe.Add(ref _cur, (nuint)(uint)count);
            _avail -= count;
#else
            _pos += count;
#endif
        }

        /// <summary>
        /// Moves past <paramref name="count"/> bytes (checked by the caller), a size computed in the width of an
        /// address from a count in the data. The next count is read where these bytes end, so a row of short arrays is
        /// read no faster than these steps follow each other, and a size that is an <c>int</c> on the way adds two
        /// moves to each.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void Skip(nuint count)
        {
#if NET8_0_OR_GREATER
            _cur = ref Unsafe.Add(ref _cur, count);
            _avail -= (int)count;
#else
            _pos += (int)count;
#endif
        }

        /// <summary>The position: bytes from the start of the top-level data.</summary>
        private int Pos
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
#if NET8_0_OR_GREATER
            get => (int)(nint)Unsafe.ByteOffset(ref _origin, ref _cur);
#else
            get => _pos;
#endif
        }

        /// <summary>The top-level data up to this reader's end.</summary>
        private ReadOnlySpan<byte> Data
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
#if NET8_0_OR_GREATER
            get => MemoryMarshal.CreateReadOnlySpan(ref _origin, Pos + _avail);
#else
            get => _data;
#endif
        }

        /// <summary>A reader over the next <paramref name="length"/> bytes (checked by the caller), in this one's state.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private Reader Sub(int length, int regions)
        {
#if NET8_0_OR_GREATER
            return new Reader(ref _origin, ref _cur, length, Depth, regions, _context);
#else
            return new Reader(Prefix(_data, _pos + length), _pos, Depth, regions, _context);
#endif
        }

        /// <summary>The data up to <paramref name="end"/> (at most its length, checked by the caller).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ReadOnlySpan<byte> Prefix(ReadOnlySpan<byte> data, int end)
        {
            // No second bounds check: the caller compared the end with the data.
            return MemoryMarshal.CreateReadOnlySpan(ref MemoryMarshal.GetReference(data), end);
        }
    }
}
