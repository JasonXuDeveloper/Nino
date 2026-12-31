using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core.CompilerServices;
using Nino.Core.Internal;

namespace Nino.Core
{
    /// <summary>
    /// Writes Nino binary data into a <see cref="NinoArrayBufferWriter"/>.
    /// <para>
    /// The writer caches the destination buffer; call <see cref="Flush"/> (or <see cref="Dispose"/>) when done so
    /// the buffer's <see cref="NinoArrayBufferWriter.WrittenCount"/> is updated. The top-level
    /// <see cref="NinoSerializer"/> APIs do this for you.
    /// </para>
    /// </summary>
    public ref partial struct Writer
    {
        private NinoArrayBufferWriter _owner; // not readonly: CopyTo

        // The buffer and the position, per target (see Reader): .NET 8+ keeps a cursor (the next byte, a ref field,
        // and the free bytes from it on), netstandard the buffer and a position. Only the "Cursor" section below reads
        // them, and what hands them to a loop and takes them back (FreeSpace to UnsafeSetCursor).
#if NET8_0_OR_GREATER
        private ref byte _cur;
        private int _avail;
#else
        private Span<byte> _buffer;
        private int _pos;
#endif

        // Open class bodies and regions (see NinoDepth).
        internal int Depth;
        private int _regions;

        // Back references and the bodies deferred below NinoDepth.Inline, created on first use: one reference in
        // the writer rather than two (fewer fields to copy, clear and keep in registers), as in Reader.
        private NinoWriteContext _context;

        /// <exception cref="PlatformNotSupportedException">The host is big-endian.</exception>
        // AggressiveInlining, as everything a top-level call inlines: the JIT counts what it inlines into a method
        // without being told to against the method's inlining budget, together with everything that inlines into
        // it in turn, and with the budget spent leaves even the helpers marked AggressiveInlining as calls.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Writer(NinoArrayBufferWriter buffer)
        {
            // A JIT-time constant on CoreCLR, NativeAOT and Mono: the check folds away.
            if (!BitConverter.IsLittleEndian)
                NinoThrow.BigEndianHost();
            if (buffer == null)
                throw new ArgumentNullException(nameof(buffer));
            // One block clear rather than a store per field (see Reader's constructor).
            this = default;
            _owner = buffer;
            SetBuffer(buffer.Buffer, buffer.Index);
        }

        /// <summary>
        /// Writes into <paramref name="buffer"/> from <paramref name="position"/>: the writer of a call that got its
        /// caller's as these two values, so that the caller's stays in registers.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal Writer(NinoArrayBufferWriter buffer, int position)
        {
            this = default;
            _owner = buffer;
            SetBuffer(buffer.Buffer, position);
        }

        // ---- Cursor: the buffer and the position, per target.

        /// <summary>Writes into <paramref name="buffer"/> from <paramref name="pos"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void SetBuffer(byte[] buffer, int pos)
        {
#if NET8_0_OR_GREATER
            // Through a local: a writer in memory would store a field and load it back. The array's data directly, not
            // through a Span (its conversion and GetReference were two inline levels under every Grow, which the JIT
            // gave up as "too deep" in collections' writes: AppData Lookups, Events).
            _cur = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(buffer), (nuint)(uint)pos);
            _avail = buffer.Length - pos;
#else
            _buffer = buffer;
            _pos = pos;
#endif
        }

        /// <summary>
        /// Copies this writer into <paramref name="target"/> one field at a time, for a local copy in a loop and back
        /// (see <see cref="Reader.CopyTo"/>: a struct assignment loads it as one vector right after its fields were
        /// stored one at a time, which the CPU cannot forward). For generated code.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        [EditorBrowsable(EditorBrowsableState.Never)]
        public readonly void CopyTo(ref Writer target)
        {
            CopyCursorTo(ref target);
            target.Depth = Depth;
            target._regions = _regions;
            target._context = _context;
        }

        /// <summary>
        /// Copies only the buffer and the position into <paramref name="target"/>, for a body that opens no class
        /// body, defers nothing and tracks no reference (generated code's local copy of a flat body, and back): its
        /// writes touch nothing else, and a region it opens and closes ends as it would with the other fields copied
        /// (none was deferred inside it). The three other fields were loaded, held (spilled where registers ran out)
        /// and stored back per body, every element of a collection of such classes. For generated code.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        [EditorBrowsable(EditorBrowsableState.Never)]
        public readonly void CopyCursorTo(ref Writer target)
        {
            target._owner = _owner;
#if NET8_0_OR_GREATER
            target._cur = ref _cur;
            target._avail = _avail;
#else
            target._buffer = _buffer;
            target._pos = _pos;
#endif
        }

        /// <summary>
        /// Gives <paramref name="source"/>, which <see cref="CopyTo"/> made this copy of, what writing whole values
        /// changes: the position and the context. As many bodies and regions are open after them as before, and the two
        /// counts, held in registers for the way back, left a loop none for its own values.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal readonly void ReturnTo(ref Writer source)
        {
            source.UnsafeSetFree(UnsafeFree);
            source._context = _context;
        }

        /// <summary>The next byte.</summary>
        private ref byte Cur
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
#if NET8_0_OR_GREATER
            get => ref _cur;
#else
            // Zero-extended: positions are never negative.
            get => ref Unsafe.Add(ref MemoryMarshal.GetReference(_buffer), (nint)(uint)_pos);
#endif
        }

        /// <summary>The number of free bytes.</summary>
        private int Avail
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
#if NET8_0_OR_GREATER
            get => _avail;
#else
            get => _buffer.Length - _pos;
#endif
        }

        /// <summary>Moves past <paramref name="count"/> bytes (checked by the caller).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void Skip(int count)
        {
#if NET8_0_OR_GREATER
            // Counts are never negative: zero-extended rather than sign-extended.
            _cur = ref Unsafe.Add(ref _cur, (nuint)(uint)count);
            _avail -= count;
#else
            _pos += count;
#endif
        }

        /// <summary>The position in the buffer.</summary>
        private int Pos
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
#if NET8_0_OR_GREATER
            // Not from the free bytes: the buffer's length is a second load that waits for the first.
            get => (int)(nint)Unsafe.ByteOffset(ref MemoryMarshal.GetArrayDataReference(_owner.Buffer), ref _cur);
#else
            get => _pos;
#endif
        }

        /// <summary>The byte at <paramref name="position"/> (already written).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private ref byte At(int position)
        {
#if NET8_0_OR_GREATER
            return ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_owner.Buffer), (nuint)(uint)position);
#else
            return ref Unsafe.Add(ref MemoryMarshal.GetReference(_buffer), (nint)(uint)position);
#endif
        }

        // ---- End of the cursor.

        /// <summary>Absolute position in the underlying buffer.</summary>
        public int Position
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => Pos;
        }

        /// <summary>Commits the written bytes to the underlying buffer.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Flush() => _owner.Index = Pos;

        /// <summary>Same as <see cref="Flush"/>; enables <c>using var writer = ...</c>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Dispose() => Flush();

        // Static, taking and returning values: an instance method would take the writer's address, and a writer
        // whose address escapes keeps every field in memory (and is zeroed in the prolog) in all inlined callers.
        // The array, not a Span: a returned Span is a struct temp holding a reference at every call site, and
        // generated dispatch inlines dozens of them, past the locals the JIT tracks: untracked GC temps are zeroed
        // in the prolog on every call.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static byte[] Grow(NinoArrayBufferWriter owner, int pos, int size)
        {
            // A negative size is one that overflowed an int (a string builder or UTF-8 text past 2 GB): rejected
            // here, on the cold path, rather than taken as room for it.
            if (size < 0)
                NinoThrow.TooLarge();
            owner.Index = pos;
            return owner.Grow(size);
        }

        /// <summary>
        /// Reserves <paramref name="size"/> bytes and returns a reference to the first one, for a custom formatter that
        /// encodes them itself, little-endian as all of Nino's data (with <c>BinaryPrimitives</c>, for instance). The
        /// bytes are not cleared: write every one. The reference is valid only until the next write to this writer,
        /// which may move the output to a larger buffer.
        /// </summary>
        /// <exception cref="OverflowException"><paramref name="size"/> is negative.</exception>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ref byte Reserve(int size)
        {
            ref byte block = ref Ensure(size);
            Skip(size);
            return ref block;
        }

#if !NET10_0_OR_GREATER
        // Some BCL copy APIs take an array and offset instead of a span.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal byte[] ReserveArray(int size, out int offset)
        {
            Ensure(size);
            offset = Pos;
            Skip(size);
            return _owner.Buffer;
        }
#endif

        /// <summary>Makes room for <paramref name="size"/> bytes and returns a reference to the first one.</summary>
        // Nothing but the owner lives across the call, which leaves the position there: a cursor or a position in a local
        // takes a register that every write then saves and restores, though few grow (a push and a pop each, and on x64
        // one more pair to align the stack: System.Version's four ints 1.09 to 1.3 of the time, #587).
        // The two statements of UnsafeGrowAt, not a call of it: one level more under a null collection's length, a
        // formatter's deepest write, and the JIT leaves SetBuffer a call, whose writer's address keeps the caller's
        // writer in memory for every other write too.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal ref byte Ensure(int size)
        {
            if ((uint)size > (uint)Avail)
            {
                GrowAt(_owner, Avail, 0, size);
                SetBuffer(_owner.Buffer, _owner.Index);
            }

            return ref Cur;
        }

        /// <summary>
        /// The free part of the buffer (<paramref name="available"/> bytes from the position), for a loop out of line
        /// that writes into it by value (the writer's address reaching it would keep the caller's writer in memory)
        /// and then <see cref="Commit"/>s what it wrote, or takes another path when it does not fit.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal ref byte FreeSpace(out int available)
        {
#if NET8_0_OR_GREATER
            // The fields, here and in UnsafeSetFree: a list of lists writes its inner rows as deep as the JIT inlines,
            // where each property left was a call for every row.
            available = _avail;
            return ref _cur;
#else
            available = Avail;
            return ref Cur;
#endif
        }

        /// <summary>Advances past <paramref name="count"/> bytes written into <see cref="FreeSpace"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void Commit(int count) => Skip(count);

        /// <summary>
        /// Generated run loops: the next byte and the free bytes from it (<paramref name="available"/>), which the loop
        /// keeps in locals, writes through and advances itself, and gives back with <see cref="UnsafeSetCursor"/>
        /// before anything else writes to this writer. Why: a writer copied into a loop's local stays in memory once
        /// its address reaches a call (the registry's fallback), and every element then stored the cursor and the free
        /// bytes and loaded them back; two locals whose address never escapes stay in registers.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        [EditorBrowsable(EditorBrowsableState.Never)]
        public ref byte UnsafeCursor(out int available) => ref FreeSpace(out available);

        /// <summary>
        /// The free part of the buffer, from the position on, for a loop out of line that takes it by value and returns
        /// what it left (<see cref="UnsafeSetFree"/>): the caller's writer stays in registers.
        /// </summary>
        internal readonly Span<byte> UnsafeFree
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
#if NET8_0_OR_GREATER
            get => MemoryMarshal.CreateSpan(ref _cur, _avail);
#else
            get => _buffer.Slice(_pos);
#endif
        }

        /// <summary>Moves to the start of <paramref name="free"/>, all that is free in the buffer, which may have
        /// become another.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void UnsafeSetFree(ReadOnlySpan<byte> free)
        {
#if NET8_0_OR_GREATER
            _cur = ref MemoryMarshal.GetReference(free);
            _avail = free.Length;
#else
            UnsafeSetCursor(ref MemoryMarshal.GetReference(free), free.Length);
#endif
        }

        /// <summary>A writer at the start of <paramref name="free"/>, all that is free in the buffer of
        /// <paramref name="owner"/>, for bodies that open no class body.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static Writer At(ReadOnlySpan<byte> free, NinoArrayBufferWriter owner)
        {
            Writer writer = default;
            writer._owner = owner;
            writer.UnsafeSetFree(free);
            return writer;
        }

        /// <summary>No writer: the argument of an item that calls no formatter.</summary>
        internal static unsafe ref Writer None
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
#pragma warning disable CS8500 // never read
            get => ref *(Writer*)null;
#pragma warning restore CS8500
        }

        /// <summary>The buffer owner for generated code that hands a cold write its absolute position.</summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public readonly NinoArrayBufferWriter UnsafeBuffer => _owner;

        /// <summary>Reopens the current buffer after a generated write that may have grown it.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        [EditorBrowsable(EditorBrowsableState.Never)]
        public void UnsafeSetPosition(int position) => SetBuffer(_owner.Buffer, position);

        /// <summary>
        /// Generated run loops: moves this writer to <paramref name="cursor"/>, a reference <see cref="UnsafeCursor"/>
        /// gave moved past what the loop wrote, with <paramref name="available"/> bytes free from it: in its buffer, or
        /// in the one that took its place (<see cref="GrowAt"/>).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        [EditorBrowsable(EditorBrowsableState.Never)]
        public void UnsafeSetCursor(ref byte cursor, int available)
        {
#if NET8_0_OR_GREATER
            // The cursor came from this writer's buffer; the reference stays valid with the buffer.
            _cur = ref Unsafe.AsRef(in cursor);
            _avail = available;
#else
            _buffer = _owner.Buffer;
            _pos = _buffer.Length - available;
#endif
        }

        /// <summary>
        /// For a cursor kept in locals with <paramref name="available"/> free bytes (<see cref="UnsafeCursor"/>): a
        /// buffer with <paramref name="size"/> free bytes from <paramref name="at"/> bytes after it, with what lies
        /// between. This writer is then where the cursor was, to be taken again.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        [EditorBrowsable(EditorBrowsableState.Never)]
        public void UnsafeGrowAt(int available, int at, int size)
        {
            GrowAt(_owner, available, at, size);
            SetBuffer(_owner.Buffer, _owner.Index);
        }

        /// <summary>
        /// Makes room for <paramref name="size"/> bytes from <paramref name="at"/> bytes after a cursor with
        /// <paramref name="available"/> free bytes in the buffer of <paramref name="owner"/>; returns the cursor in the
        /// buffer that has it, where the owner's position then is.
        /// </summary>
        // By value, as Grow.
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static ref byte GrowAt(NinoArrayBufferWriter owner, int available, int at, int size)
        {
            int position = owner.Buffer.Length - available;
            // A growth copies the bytes in front of the position it is given.
            byte[] buffer = Grow(owner, position + at, size);
            owner.Index = position;
            return ref Unsafe.Add(ref NinoUnsafe.GetArrayDataReference(buffer), (nuint)(uint)position);
        }
    }
}
