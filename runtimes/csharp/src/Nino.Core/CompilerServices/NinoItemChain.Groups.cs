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
    public readonly struct NinoGroup<T1, T2> : INinoItem
        where T1 : struct, INinoItem
        where T2 : struct, INinoItem
    {
        public bool SupportsCursorWrite
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(T1).SupportsCursorWrite && default(T2).SupportsCursorWrite;
        }

        public int MaxCursorSize
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
                int s1 = default(T1).MaxCursorSize;
                int s2 = default(T2).MaxCursorSize;
                return s1 == 0 || s2 == 0 ? 0 : s1 + s2;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void WriteCursor(scoped ref byte item, scoped ref NinoWriteCursor cursor, ref Writer writer)
        {
            int size = MaxCursorSize;
            if (size != 0)
            {
                ref byte destination = ref cursor.Room(size, ref writer);
                cursor.Advance(WriteAt(ref destination, size, ref item));
                return;
            }

            default(T1).WriteCursor(ref item, ref cursor, ref writer);
            default(T2).WriteCursor(ref item, ref cursor, ref writer);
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
        public int ReadAt(ref byte source, int available, ref byte item, bool fresh)
        {
            int size = default(T1).ReadAt(ref source, available, ref item, fresh);
            if (size < 0 && default(T1).Leaves)
                return size;
            return size + default(T2).ReadAt(ref Unsafe.Add(ref source, (nint)(uint)size), available - size, ref item,
                fresh);
        }
    }

    /// <summary>As <see cref="NinoGroup{T1,T2}"/>, 3 parts.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public readonly struct NinoGroup<T1, T2, T3> : INinoItem
        where T1 : struct, INinoItem
        where T2 : struct, INinoItem
        where T3 : struct, INinoItem
    {
        public bool SupportsCursorWrite
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(T1).SupportsCursorWrite && default(T2).SupportsCursorWrite && default(T3).SupportsCursorWrite;
        }

        public int MaxCursorSize
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
                int s1 = default(T1).MaxCursorSize;
                int s2 = default(T2).MaxCursorSize;
                int s3 = default(T3).MaxCursorSize;
                return s1 == 0 || s2 == 0 || s3 == 0 ? 0 : s1 + s2 + s3;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void WriteCursor(scoped ref byte item, scoped ref NinoWriteCursor cursor, ref Writer writer)
        {
            int size = MaxCursorSize;
            if (size != 0)
            {
                ref byte destination = ref cursor.Room(size, ref writer);
                cursor.Advance(WriteAt(ref destination, size, ref item));
                return;
            }

            default(T1).WriteCursor(ref item, ref cursor, ref writer);
            default(T2).WriteCursor(ref item, ref cursor, ref writer);
            default(T3).WriteCursor(ref item, ref cursor, ref writer);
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
        public int ReadAt(ref byte source, int available, ref byte item, bool fresh)
        {
            // The position moves in place, so no part adds up its start again. The second part of a group of two keeps
            // only the size across its calls and would keep two values this way: that group adds the sizes.
            int left = available;
            int size = default(T1).ReadAt(ref source, left, ref item, fresh);
            if (size < 0 && default(T1).Leaves)
                return size;
            source = ref Unsafe.Add(ref source, (nint)(uint)size);
            left -= size;
            size = default(T2).ReadAt(ref source, left, ref item, fresh);
            if (size < 0 && default(T2).Leaves)
                return size;
            source = ref Unsafe.Add(ref source, (nint)(uint)size);
            left -= size;
            size = default(T3).ReadAt(ref source, left, ref item, fresh);
            return available - left + size;
        }
    }

    /// <summary>As <see cref="NinoGroup{T1,T2}"/>, 4 parts.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public readonly struct NinoGroup<T1, T2, T3, T4> : INinoItem
        where T1 : struct, INinoItem
        where T2 : struct, INinoItem
        where T3 : struct, INinoItem
        where T4 : struct, INinoItem
    {
        public bool SupportsCursorWrite
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(T1).SupportsCursorWrite && default(T2).SupportsCursorWrite && default(T3).SupportsCursorWrite && default(T4).SupportsCursorWrite;
        }

        public int MaxCursorSize
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
                int s1 = default(T1).MaxCursorSize;
                int s2 = default(T2).MaxCursorSize;
                int s3 = default(T3).MaxCursorSize;
                int s4 = default(T4).MaxCursorSize;
                return s1 == 0 || s2 == 0 || s3 == 0 || s4 == 0 ? 0 : s1 + s2 + s3 + s4;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void WriteCursor(scoped ref byte item, scoped ref NinoWriteCursor cursor, ref Writer writer)
        {
            int size = MaxCursorSize;
            if (size != 0)
            {
                ref byte destination = ref cursor.Room(size, ref writer);
                cursor.Advance(WriteAt(ref destination, size, ref item));
                return;
            }

            default(T1).WriteCursor(ref item, ref cursor, ref writer);
            default(T2).WriteCursor(ref item, ref cursor, ref writer);
            default(T3).WriteCursor(ref item, ref cursor, ref writer);
            default(T4).WriteCursor(ref item, ref cursor, ref writer);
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
        public int ReadAt(ref byte source, int available, ref byte item, bool fresh)
        {
            // As the group of three.
            int left = available;
            int size = default(T1).ReadAt(ref source, left, ref item, fresh);
            if (size < 0 && default(T1).Leaves)
                return size;
            source = ref Unsafe.Add(ref source, (nint)(uint)size);
            left -= size;
            size = default(T2).ReadAt(ref source, left, ref item, fresh);
            if (size < 0 && default(T2).Leaves)
                return size;
            source = ref Unsafe.Add(ref source, (nint)(uint)size);
            left -= size;
            size = default(T3).ReadAt(ref source, left, ref item, fresh);
            if (size < 0 && default(T3).Leaves)
                return size;
            source = ref Unsafe.Add(ref source, (nint)(uint)size);
            left -= size;
            size = default(T4).ReadAt(ref source, left, ref item, fresh);
            return available - left + size;
        }
    }
}
