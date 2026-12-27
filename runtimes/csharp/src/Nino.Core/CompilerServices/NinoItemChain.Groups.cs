using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core.Internal;

namespace Nino.Core.CompilerServices
{
    /// <summary>
    /// Parts of a generated chain over the same composite, run in order (#452): a generated chain is a tree of groups
    /// of at most four parts over its items (<see cref="NinoItemAt{TMember,TItem}"/>,
    /// <see cref="NinoBlockAt{TMember,TCheck}"/>, <see cref="NinoPropertyAt{TProperty,TValue,TItem}"/>), so the levels
    /// of inlining it takes grow with the logarithm of its items, not with their count (the JIT inlines at most 20
    /// deep: a right-nested chain of a class nesting two classes went past it). A part that may leave the element
    /// (<see cref="INinoItem.Leaves"/>) ends the read there, as <see cref="NinoItemAt{TMember,TItem,TNext}"/> does.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public readonly struct NinoGroup<T1, T2> : INinoPart
        where T1 : struct, INinoPart
        where T2 : struct, INinoPart
    {
        /// <inheritdoc/>
        public bool SupportsCursorWrite => false;

        /// <inheritdoc/>
        public bool SupportsUnsafeWrite =>
            default(T1).SupportsUnsafeWrite && default(T2).SupportsUnsafeWrite;

        /// <inheritdoc/>
        public int WriteSpace
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(T1).WriteSpace + default(T2).WriteSpace;
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int UnsafeWrite(scoped ref byte item, scoped ref NinoWriteCursor cursor, int at, int space,
            NinoArrayBufferWriter buffer)
        {
            at = default(T1).UnsafeWrite(ref item, ref cursor, at, space, buffer);
            return default(T2).UnsafeWrite(ref item, ref cursor, at, space, buffer);
        }

        /// <inheritdoc/>
        public bool Leaves
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(T1).Leaves || default(T2).Leaves;
        }

        /// <inheritdoc/>
        public int RequiredWriteSpace
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(T1).RequiredWriteSpace + default(T2).RequiredWriteSpace;
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public long MaxSize(ref byte item) => default(T1).MaxSize(ref item) + default(T2).MaxSize(ref item);

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int WriteAt(ref byte destination, int available, ref byte item)
        {
            int size = default(T1).WriteAt(ref destination,
                available - default(T2).RequiredWriteSpace, ref item);
            return size + default(T2).WriteAt(ref Unsafe.Add(ref destination, (nint)(uint)size),
                available - size, ref item);
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int ReadAt(ref byte source, int available, ref byte item, bool fresh) =>
            NinoReadCursor.ReadAt(this, ref source, available, ref item, fresh);

        /// <inheritdoc/>
        public int FixedBytes
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(T1).FixedBytes + default(T2).FixedBytes;
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool UnsafeRead(scoped ref NinoReadCursor cursor, scoped ref byte item, bool fresh)
        {
            if (!default(T1).UnsafeRead(ref cursor, ref item, fresh) && default(T1).Leaves)
                return false;
            return default(T2).UnsafeRead(ref cursor, ref item, fresh);
        }
    }

    /// <summary>As <see cref="NinoGroup{T1,T2}"/>, 3 parts.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public readonly struct NinoGroup<T1, T2, T3> : INinoPart
        where T1 : struct, INinoPart
        where T2 : struct, INinoPart
        where T3 : struct, INinoPart
    {
        /// <inheritdoc/>
        public bool SupportsCursorWrite => false;

        /// <inheritdoc/>
        public bool SupportsUnsafeWrite =>
            default(T1).SupportsUnsafeWrite && default(T2).SupportsUnsafeWrite && default(T3).SupportsUnsafeWrite;

        /// <inheritdoc/>
        public int WriteSpace
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(T1).WriteSpace + default(T2).WriteSpace + default(T3).WriteSpace;
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int UnsafeWrite(scoped ref byte item, scoped ref NinoWriteCursor cursor, int at, int space,
            NinoArrayBufferWriter buffer)
        {
            at = default(T1).UnsafeWrite(ref item, ref cursor, at, space, buffer);
            at = default(T2).UnsafeWrite(ref item, ref cursor, at, space, buffer);
            return default(T3).UnsafeWrite(ref item, ref cursor, at, space, buffer);
        }

        /// <inheritdoc/>
        public bool Leaves
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(T1).Leaves || default(T2).Leaves || default(T3).Leaves;
        }

        /// <inheritdoc/>
        public int RequiredWriteSpace
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(T1).RequiredWriteSpace + default(T2).RequiredWriteSpace + default(T3).RequiredWriteSpace;
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public long MaxSize(ref byte item) =>
            default(T1).MaxSize(ref item) + default(T2).MaxSize(ref item) +
            default(T3).MaxSize(ref item);

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int WriteAt(ref byte destination, int available, ref byte item)
        {
            int size = default(T1).WriteAt(ref destination,
                available - default(T2).RequiredWriteSpace - default(T3).RequiredWriteSpace, ref item);
            size += default(T2).WriteAt(ref Unsafe.Add(ref destination, (nint)(uint)size),
                available - size - default(T3).RequiredWriteSpace, ref item);
            return size + default(T3).WriteAt(ref Unsafe.Add(ref destination, (nint)(uint)size),
                available - size, ref item);
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int ReadAt(ref byte source, int available, ref byte item, bool fresh) =>
            NinoReadCursor.ReadAt(this, ref source, available, ref item, fresh);

        /// <inheritdoc/>
        public int FixedBytes
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(T1).FixedBytes + default(T2).FixedBytes + default(T3).FixedBytes;
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool UnsafeRead(scoped ref NinoReadCursor cursor, scoped ref byte item, bool fresh)
        {
            if (!default(T1).UnsafeRead(ref cursor, ref item, fresh) && default(T1).Leaves)
                return false;
            if (!default(T2).UnsafeRead(ref cursor, ref item, fresh) && default(T2).Leaves)
                return false;
            return default(T3).UnsafeRead(ref cursor, ref item, fresh);
        }
    }

    /// <summary>As <see cref="NinoGroup{T1,T2}"/>, 4 parts.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public readonly struct NinoGroup<T1, T2, T3, T4> : INinoPart
        where T1 : struct, INinoPart
        where T2 : struct, INinoPart
        where T3 : struct, INinoPart
        where T4 : struct, INinoPart
    {
        /// <inheritdoc/>
        public bool SupportsCursorWrite => false;

        /// <inheritdoc/>
        public bool SupportsUnsafeWrite =>
            default(T1).SupportsUnsafeWrite && default(T2).SupportsUnsafeWrite &&
            default(T3).SupportsUnsafeWrite && default(T4).SupportsUnsafeWrite;

        /// <inheritdoc/>
        public int WriteSpace
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(T1).WriteSpace + default(T2).WriteSpace + default(T3).WriteSpace + default(T4).WriteSpace;
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int UnsafeWrite(scoped ref byte item, scoped ref NinoWriteCursor cursor, int at, int space,
            NinoArrayBufferWriter buffer)
        {
            at = default(T1).UnsafeWrite(ref item, ref cursor, at, space, buffer);
            at = default(T2).UnsafeWrite(ref item, ref cursor, at, space, buffer);
            at = default(T3).UnsafeWrite(ref item, ref cursor, at, space, buffer);
            return default(T4).UnsafeWrite(ref item, ref cursor, at, space, buffer);
        }

        /// <inheritdoc/>
        public bool Leaves
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(T1).Leaves || default(T2).Leaves || default(T3).Leaves || default(T4).Leaves;
        }

        /// <inheritdoc/>
        public int RequiredWriteSpace
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(T1).RequiredWriteSpace + default(T2).RequiredWriteSpace +
                   default(T3).RequiredWriteSpace + default(T4).RequiredWriteSpace;
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public long MaxSize(ref byte item) =>
            default(T1).MaxSize(ref item) + default(T2).MaxSize(ref item) +
            default(T3).MaxSize(ref item) + default(T4).MaxSize(ref item);

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int WriteAt(ref byte destination, int available, ref byte item)
        {
            int size = default(T1).WriteAt(ref destination,
                available - default(T2).RequiredWriteSpace - default(T3).RequiredWriteSpace - default(T4).RequiredWriteSpace, ref item);
            size += default(T2).WriteAt(ref Unsafe.Add(ref destination, (nint)(uint)size),
                available - size - default(T3).RequiredWriteSpace - default(T4).RequiredWriteSpace, ref item);
            size += default(T3).WriteAt(ref Unsafe.Add(ref destination, (nint)(uint)size),
                available - size - default(T4).RequiredWriteSpace, ref item);
            return size + default(T4).WriteAt(ref Unsafe.Add(ref destination, (nint)(uint)size),
                available - size, ref item);
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int ReadAt(ref byte source, int available, ref byte item, bool fresh) =>
            NinoReadCursor.ReadAt(this, ref source, available, ref item, fresh);

        /// <inheritdoc/>
        public int FixedBytes
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(T1).FixedBytes + default(T2).FixedBytes + default(T3).FixedBytes + default(T4).FixedBytes;
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool UnsafeRead(scoped ref NinoReadCursor cursor, scoped ref byte item, bool fresh)
        {
            if (!default(T1).UnsafeRead(ref cursor, ref item, fresh) && default(T1).Leaves)
                return false;
            if (!default(T2).UnsafeRead(ref cursor, ref item, fresh) && default(T2).Leaves)
                return false;
            if (!default(T3).UnsafeRead(ref cursor, ref item, fresh) && default(T3).Leaves)
                return false;
            return default(T4).UnsafeRead(ref cursor, ref item, fresh);
        }
    }
}
