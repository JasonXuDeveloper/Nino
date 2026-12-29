using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core.Internal;

namespace Nino.Core.CompilerServices
{
    /// <summary>A keyed member's key (generated code): a constant, the generated accessor's literal (#436).</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public interface INinoKey
    {
        /// <summary>The member's key (a constant): the hash of its name, as the layout publishes it.</summary>
        int Key { get; }
    }

    /// <summary>
    /// A body in a length-prefixed region (a version-tolerant or keyed body, #355): an <c>int32</c> length, then
    /// <typeparamref name="TBody"/>'s bytes, the length written after them. A read gives <typeparamref name="TBody"/>
    /// the region's bytes only and skips those after its last item (members a newer version appended); a region longer
    /// than the bytes left, or one holding a section of deferred bodies (the sign bit of its length, which no flat body
    /// writes), leaves the element to its formatter, which reads or rejects it.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public readonly struct NinoRegionItem<TBody> : INinoItem where TBody : struct, INinoItem
    {
        /// <inheritdoc/>
        public int FixedBytes => 0;

        /// <inheritdoc/>
        public NinoLeaves Leaves
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => NinoLeaves.Read | default(TBody).Leaves;
        }

        /// <inheritdoc/>
        public int WriteSpace
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => NinoWire.LengthSize + default(TBody).WriteSpace;
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int UnsafeWrite(ref byte item, ref NinoWriteCursor cursor, int at, int space, int open,
            ref Writer writer)
        {
            if (default(TBody).FixedBytes == default(TBody).WriteSpace)
                NinoUnsafe.Write(ref Unsafe.Add(ref cursor.Peek(out _), at), default(TBody).FixedBytes);
            return WriteBody(ref item, ref cursor, at + NinoWire.LengthSize, space, open, ref writer);
        }

        /// <summary>
        /// The body <paramref name="at"/> bytes from the cursor, and its length in the four bytes before it, which the
        /// caller wrote for one whose every value takes the same bytes. Bodies a formatter called in it deferred are
        /// written at its end where it is the outermost region, as <see cref="Writer.EndRegion"/>.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int WriteBody(ref byte item, ref NinoWriteCursor cursor, int at, int space, int open,
            ref Writer writer)
        {
            // The body in one place, as NinoFlat's: the JIT inlines both arms of a test of the chain's properties.
            int start = 0;
            if (default(TBody).FixedBytes != default(TBody).WriteSpace)
                start = cursor.PositionIn(ref writer) + at;
            at = default(TBody).UnsafeWrite(ref item, ref cursor, at, space, open + Writer.Region, ref writer);
            if (default(TBody).FixedBytes == default(TBody).WriteSpace)
                return at;
            if (open < Writer.Region && (default(TBody).Leaves & NinoLeaves.Write) != 0 && writer.HasContext)
            {
                writer.UnsafeEndRegionAt(ref cursor.Peek(out int available), available, at, start - NinoWire.LengthSize,
                    space, open);
                cursor.Take(ref writer);
                return 0;
            }

            // Found from its end: a growth inside the body moved its start.
            int length = cursor.PositionIn(ref writer) + at - start;
            // Before the cursor where a part moved it: as an nint, since Mono adds a negative int without its sign.
            NinoUnsafe.Write(ref Unsafe.AddByteOffset(ref cursor.Peek(out _), (nint)at - length - NinoWire.LengthSize),
                length);
            return at;
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool UnsafeRead(ref NinoReadCursor cursor, ref byte item, bool fresh)
        {
            ref byte source = ref cursor.Peek(out int available);
            if (available < NinoWire.LengthSize)
                NinoThrow.EndOfData();
            int length = NinoUnsafe.Read<int>(ref source);
            if ((uint)length > (uint)(available - NinoWire.LengthSize))
                return false;
            int after = cursor.Enter(NinoWire.LengthSize, length);
            if (!cursor.Read(default(TBody), ref item, fresh))
                return false;
            cursor.Leave(after);
            return true;
        }
    }

    /// <summary>
    /// The entries of a keyed body (#355), in a <see cref="NinoRegionItem{TBody}"/>: a read that leaves bytes of the
    /// region unread (entries of members it does not know, a member repeated, entries in another order) leaves the
    /// element to its formatter, which reads entries in any order.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public readonly struct NinoEntriesItem<TBody> : INinoItem where TBody : struct, INinoItem
    {
        /// <inheritdoc/>
        public int FixedBytes => 0;

        /// <inheritdoc/>
        public NinoLeaves Leaves
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => NinoLeaves.Read | default(TBody).Leaves;
        }

        /// <inheritdoc/>
        public int WriteSpace
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(TBody).WriteSpace;
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int UnsafeWrite(ref byte item, ref NinoWriteCursor cursor, int at, int space, int open,
            ref Writer writer) =>
            default(TBody).UnsafeWrite(ref item, ref cursor, at, space, open, ref writer);

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool UnsafeRead(ref NinoReadCursor cursor, ref byte item, bool fresh) =>
            cursor.Read(default(TBody), ref item, fresh) && cursor.Available == 0;
    }

    /// <summary>
    /// A keyed member (#355): its key (<typeparamref name="TKey"/>'s constant), the length of its value, then
    /// <typeparamref name="TItem"/>, the length written after the value. A read takes the entry only where its key is
    /// the member's, and a raw value's length its own; any other entry leaves the element to a read by key (a former
    /// name's key, entries in another order, a length the value cannot have, which is rejected there). A value that
    /// does not fill its entry is invalid data.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public readonly struct NinoKeyItem<TKey, TItem> : INinoItem
        where TKey : struct, INinoKey
        where TItem : struct, INinoItem
    {
        private const int Header = NinoWire.KeySize + NinoWire.LengthSize;

        /// <inheritdoc/>
        public int FixedBytes => 0;

        /// <inheritdoc/>
        public NinoLeaves Leaves
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => NinoLeaves.Read | default(TItem).Leaves;
        }

        /// <inheritdoc/>
        public int WriteSpace
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => Header + default(TItem).WriteSpace;
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int UnsafeWrite(ref byte item, ref NinoWriteCursor cursor, int at, int space, int open,
            ref Writer writer)
        {
            ref byte header = ref Unsafe.Add(ref cursor.Peek(out _), at);
            if (default(TItem).FixedBytes == default(TItem).WriteSpace)
                NinoUnsafe.Write(ref header, (long)default(TItem).FixedBytes << 32 | (uint)default(TKey).Key);
            else
                NinoUnsafe.Write(ref header, default(TKey).Key);
            return NinoRegionItem<TItem>.WriteBody(ref item, ref cursor, at + Header, space, open, ref writer);
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool UnsafeRead(ref NinoReadCursor cursor, ref byte item, bool fresh)
        {
            ref byte source = ref cursor.Peek(out int available);
            int size = default(TItem).FixedBytes;
            // A raw value: its length is a constant, compared with the key at once.
            bool raw = size != 0 && size == default(TItem).WriteSpace;
            int after = 0;
            if (raw)
            {
                if (available < Header + size ||
                    NinoUnsafe.Read<long>(ref source) != ((long)size << 32 | (uint)default(TKey).Key))
                    return false;
                cursor.Skip(Header, aside: size);
            }
            else
            {
                if (available < Header || NinoUnsafe.Read<int>(ref source) != default(TKey).Key)
                    return false;
                int length = NinoUnsafe.Read<int>(ref Unsafe.Add(ref source, NinoWire.KeySize));
                if ((uint)length > (uint)(available - Header))
                    return false;
                after = cursor.Enter(Header, length);
                cursor.Hold(size);
            }

            // One read for both: `raw` folds only after the JIT has inlined both arms, so a read in each is in the
            // locals of the run's loop twice (NinoPropertyAt.UnsafeRead).
            if (!default(TItem).UnsafeRead(ref cursor, ref item, fresh) &&
                (default(TItem).Leaves & NinoLeaves.Read) != 0)
                return false;
            if (!raw)
            {
                if (cursor.Available != 0)
                    NinoThrow.InvalidData("bytes left over at the end of a keyed member.");
                cursor.Leave(after);
            }

            return true;
        }
    }

    /// <summary>What the generated read of a keyed body checks of an entry whose key it looked up.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static class NinoKeyedEntry
    {
        /// <summary>
        /// Moves past the length of a raw member's entry, which must be its value's <paramref name="size"/>: the value is
        /// then read from <paramref name="reader"/> itself, by the read an entry in order takes.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ReadLength(ref Reader reader, int size)
        {
            if (!reader.TryReadInt32(size))
                InvalidLength(ref reader.Peek(), reader.Remaining, size);
        }

        // By value: the reader's address in a call would keep it in memory for every member of the body.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void InvalidLength(ref byte source, int available, int size)
        {
            if (available < NinoWire.LengthSize)
                NinoThrow.EndOfData();
            int length = NinoUnsafe.Read<int>(ref source);
            if ((uint)length > (uint)(available - NinoWire.LengthSize))
                NinoThrow.InvalidLength(length);
            if (length < size)
                NinoThrow.EndOfData();
            NinoThrow.InvalidData("bytes left over at the end of a keyed member.");
        }
    }

    /// <summary>
    /// A member of a version-tolerant body (#355), in a <see cref="NinoRegionItem{TBody}"/>: a read where the region
    /// has ended reads nothing, and the member keeps its value (written by an older version, which lacked it).
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public readonly struct NinoTolerantItem<TItem> : INinoItem where TItem : struct, INinoItem
    {
        /// <inheritdoc/>
        public int FixedBytes => 0;

        /// <inheritdoc/>
        public NinoLeaves Leaves
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(TItem).Leaves;
        }

        /// <inheritdoc/>
        public int WriteSpace
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(TItem).WriteSpace;
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int UnsafeWrite(ref byte item, ref NinoWriteCursor cursor, int at, int space, int open,
            ref Writer writer) =>
            default(TItem).UnsafeWrite(ref item, ref cursor, at, space, open, ref writer);

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool UnsafeRead(ref NinoReadCursor cursor, ref byte item, bool fresh)
        {
            bool read = cursor.Available == 0 || cursor.Read(default(TItem), ref item, fresh);
            cursor.Settle();
            return read;
        }
    }
}
