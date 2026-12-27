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
    public readonly struct NinoRegionItem<TBody> : INinoPart where TBody : struct, INinoPart
    {
        /// <inheritdoc/>
        public bool Leaves
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => true;
        }

        /// <inheritdoc/>
        public int RequiredWriteSpace
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => NinoWire.LengthSize + default(TBody).RequiredWriteSpace;
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public long MaxSize(ref byte item) => NinoWire.LengthSize + default(TBody).MaxSize(ref item);

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int WriteAt(ref byte destination, int available, ref byte item)
        {
            int size = default(TBody).WriteAt(ref Unsafe.Add(ref destination, NinoWire.LengthSize),
                available - NinoWire.LengthSize, ref item);
            NinoUnsafe.Write(ref destination, size);
            return NinoWire.LengthSize + size;
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int ReadAt(ref byte source, int available, ref byte item, bool fresh) =>
            NinoReadCursor.ReadAt(this, ref source, available, ref item, fresh);

        /// <inheritdoc/>
        public int FixedBytes
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => 0;
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool UnsafeRead(scoped ref NinoReadCursor cursor, scoped ref byte item, bool fresh)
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
    public readonly struct NinoEntriesItem<TBody> : INinoPart where TBody : struct, INinoPart
    {
        /// <inheritdoc/>
        public bool Leaves
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => true;
        }

        /// <inheritdoc/>
        public int RequiredWriteSpace
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(TBody).RequiredWriteSpace;
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public long MaxSize(ref byte item) => default(TBody).MaxSize(ref item);

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int WriteAt(ref byte destination, int available, ref byte item) =>
            default(TBody).WriteAt(ref destination, available, ref item);

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int ReadAt(ref byte source, int available, ref byte item, bool fresh) =>
            NinoReadCursor.ReadAt(this, ref source, available, ref item, fresh);

        /// <inheritdoc/>
        public int FixedBytes
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => 0;
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool UnsafeRead(scoped ref NinoReadCursor cursor, scoped ref byte item, bool fresh) =>
            cursor.Read(default(TBody), ref item, fresh) && cursor.Available == 0;
    }

    /// <summary>
    /// A keyed member (#355): its key (<typeparamref name="TKey"/>'s constant), the length of its value, then
    /// <typeparamref name="TItem"/>, the length written after the value. A read takes the entry only where its key is
    /// the member's, and a raw value's length its own; any other entry leaves the element, with the position before it, to
    /// a read by key (a former name's key, entries in another order, a length the value cannot have, which is rejected
    /// there). A value that does not fill its entry is invalid data.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public readonly struct NinoKeyItem<TKey, TItem> : INinoPart
        where TKey : struct, INinoKey
        where TItem : struct, INinoPart
    {
        /// <inheritdoc/>
        public bool Leaves
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => true;
        }

        private const int Header = NinoWire.KeySize + NinoWire.LengthSize;

        /// <inheritdoc/>
        public int RequiredWriteSpace
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => Header + default(TItem).RequiredWriteSpace;
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public long MaxSize(ref byte item) => Header + default(TItem).MaxSize(ref item);

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int WriteAt(ref byte destination, int available, ref byte item)
        {
            NinoUnsafe.Write(ref destination, default(TKey).Key);
            int size = default(TItem).WriteAt(ref Unsafe.Add(ref destination, Header), available - Header, ref item);
            NinoUnsafe.Write(ref Unsafe.Add(ref destination, NinoWire.KeySize), size);
            return Header + size;
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int ReadAt(ref byte source, int available, ref byte item, bool fresh) =>
            NinoReadCursor.ReadAt(this, ref source, available, ref item, fresh);

        /// <inheritdoc/>
        public int FixedBytes
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => 0;
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool UnsafeRead(scoped ref NinoReadCursor cursor, scoped ref byte item, bool fresh)
        {
            ref byte source = ref cursor.Peek(out int available);
            int size = default(TItem).FixedBytes;
            // A raw value: its length is a constant, compared with the key at once.
            bool raw = size != 0 && size == default(TItem).RequiredWriteSpace;
            int after = 0;
            if (raw)
            {
                if (available < Header + size ||
                    NinoUnsafe.Read<long>(ref source) != ((long)size << 32 | (uint)default(TKey).Key))
                    return false;
                cursor.Advance(Header, aside: size);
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
            if (!default(TItem).UnsafeRead(ref cursor, ref item, fresh) && default(TItem).Leaves)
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
    public readonly struct NinoTolerantItem<TItem> : INinoPart where TItem : struct, INinoPart
    {
        /// <inheritdoc/>
        public bool Leaves
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(TItem).Leaves;
        }

        /// <inheritdoc/>
        public int RequiredWriteSpace
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(TItem).RequiredWriteSpace;
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public long MaxSize(ref byte item) => default(TItem).MaxSize(ref item);

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int WriteAt(ref byte destination, int available, ref byte item) =>
            default(TItem).WriteAt(ref destination, available, ref item);

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int ReadAt(ref byte source, int available, ref byte item, bool fresh) =>
            NinoReadCursor.ReadAt(this, ref source, available, ref item, fresh);

        /// <inheritdoc/>
        public int FixedBytes
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => 0;
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool UnsafeRead(scoped ref NinoReadCursor cursor, scoped ref byte item, bool fresh) =>
            cursor.Available == 0 || cursor.Read(default(TItem), ref item, fresh);
    }
}
