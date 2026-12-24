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
        public int ReadAt(ref byte source, int available, ref byte item, bool fresh)
        {
            if (available < NinoWire.LengthSize)
                NinoThrow.EndOfData();
            int length = NinoUnsafe.Read<int>(ref source);
            if ((uint)length > (uint)(available - NinoWire.LengthSize))
                return NinoFlatRuns.Left;
            int read = default(TBody).ReadAt(ref Unsafe.Add(ref source, NinoWire.LengthSize), length, ref item,
                fresh);
            return read < 0 ? read : NinoWire.LengthSize + length;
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
        public int ReadAt(ref byte source, int available, ref byte item, bool fresh)
        {
            int read = default(TBody).ReadAt(ref source, available, ref item, fresh);
            return read == available ? read : NinoFlatRuns.Left;
        }
    }

    /// <summary>
    /// A keyed member (#355): its key (<typeparamref name="TKey"/>'s constant), the length of its value, then
    /// <typeparamref name="TItem"/>, the length written after the value. A read takes the entry only where its key is
    /// the member's and its value fills it exactly; any other entry leaves the element to its formatter (a former name's
    /// key, entries in another order, a value that does not fill its entry, which the formatter rejects).
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public readonly struct NinoKeyItem<TKey, TItem> : INinoItem
        where TKey : struct, INinoKey
        where TItem : struct, INinoItem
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
        public int ReadAt(ref byte source, int available, ref byte item, bool fresh)
        {
            if (available < Header || NinoUnsafe.Read<int>(ref source) != default(TKey).Key)
                return NinoFlatRuns.Left;
            int length = NinoUnsafe.Read<int>(ref Unsafe.Add(ref source, NinoWire.KeySize));
            if ((uint)length > (uint)(available - Header))
                return NinoFlatRuns.Left;
            int read = ReadMember(ref Unsafe.Add(ref source, Header), length, ref item, fresh);
            return read == length ? Header + length : NinoFlatRuns.Left;
        }

        /// <summary>Reads a member whose key and region were already read by the keyed dispatcher.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int ReadMember(ref byte source, int available, ref byte item, bool fresh) =>
            default(TItem).ReadAt(ref source, available, ref item, fresh);
    }

    /// <summary>
    /// A member of a version-tolerant body (#355), in a <see cref="NinoRegionItem{TBody}"/>: a read where the region
    /// has ended reads nothing, and the member keeps its value (written by an older version, which lacked it).
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public readonly struct NinoTolerantItem<TItem> : INinoItem where TItem : struct, INinoItem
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
            available == 0 ? 0 : default(TItem).ReadAt(ref source, available, ref item, fresh);
    }
}
