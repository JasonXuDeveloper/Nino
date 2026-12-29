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
    /// (<see cref="INinoReadItem.Leaves"/>) ends the read or the write there.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public readonly struct NinoGroup<T1, T2> : INinoItem
        where T1 : struct, INinoItem
        where T2 : struct, INinoItem
    {
        /// <inheritdoc/>
        public int FixedBytes
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(T1).FixedBytes + default(T2).FixedBytes;
        }

        /// <inheritdoc/>
        public NinoLeaves Leaves
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(T1).Leaves | default(T2).Leaves;
        }

        /// <inheritdoc/>
        public int WriteSpace
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(T1).WriteSpace + default(T2).WriteSpace;
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int UnsafeWrite(ref byte item, ref NinoWriteCursor cursor, int at, int space, int open,
            ref Writer writer)
        {
            at = default(T1).UnsafeWrite(ref item, ref cursor, at, space, open, ref writer);
            return default(T2).UnsafeWrite(ref item, ref cursor, at, space, open, ref writer);
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool UnsafeRead(ref NinoReadCursor cursor, ref byte item, bool fresh)
        {
            if (!default(T1).UnsafeRead(ref cursor, ref item, fresh) && (default(T1).Leaves & NinoLeaves.Read) != 0)
                return false;
            return default(T2).UnsafeRead(ref cursor, ref item, fresh);
        }
    }

    /// <summary>As <see cref="NinoGroup{T1,T2}"/>, 3 parts.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public readonly struct NinoGroup<T1, T2, T3> : INinoItem
        where T1 : struct, INinoItem
        where T2 : struct, INinoItem
        where T3 : struct, INinoItem
    {
        /// <inheritdoc/>
        public int FixedBytes
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(T1).FixedBytes + default(T2).FixedBytes + default(T3).FixedBytes;
        }

        /// <inheritdoc/>
        public NinoLeaves Leaves
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(T1).Leaves | default(T2).Leaves | default(T3).Leaves;
        }

        /// <inheritdoc/>
        public int WriteSpace
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(T1).WriteSpace + default(T2).WriteSpace + default(T3).WriteSpace;
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int UnsafeWrite(ref byte item, ref NinoWriteCursor cursor, int at, int space, int open,
            ref Writer writer)
        {
            at = default(T1).UnsafeWrite(ref item, ref cursor, at, space, open, ref writer);
            at = default(T2).UnsafeWrite(ref item, ref cursor, at, space, open, ref writer);
            return default(T3).UnsafeWrite(ref item, ref cursor, at, space, open, ref writer);
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool UnsafeRead(ref NinoReadCursor cursor, ref byte item, bool fresh)
        {
            if (!default(T1).UnsafeRead(ref cursor, ref item, fresh) && (default(T1).Leaves & NinoLeaves.Read) != 0)
                return false;
            if (!default(T2).UnsafeRead(ref cursor, ref item, fresh) && (default(T2).Leaves & NinoLeaves.Read) != 0)
                return false;
            return default(T3).UnsafeRead(ref cursor, ref item, fresh);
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
        /// <inheritdoc/>
        public int FixedBytes
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(T1).FixedBytes + default(T2).FixedBytes + default(T3).FixedBytes + default(T4).FixedBytes;
        }

        /// <inheritdoc/>
        public NinoLeaves Leaves
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(T1).Leaves | default(T2).Leaves | default(T3).Leaves | default(T4).Leaves;
        }

        /// <inheritdoc/>
        public int WriteSpace
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(T1).WriteSpace + default(T2).WriteSpace + default(T3).WriteSpace + default(T4).WriteSpace;
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int UnsafeWrite(ref byte item, ref NinoWriteCursor cursor, int at, int space, int open,
            ref Writer writer)
        {
            at = default(T1).UnsafeWrite(ref item, ref cursor, at, space, open, ref writer);
            at = default(T2).UnsafeWrite(ref item, ref cursor, at, space, open, ref writer);
            at = default(T3).UnsafeWrite(ref item, ref cursor, at, space, open, ref writer);
            return default(T4).UnsafeWrite(ref item, ref cursor, at, space, open, ref writer);
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool UnsafeRead(ref NinoReadCursor cursor, ref byte item, bool fresh)
        {
            if (!default(T1).UnsafeRead(ref cursor, ref item, fresh) && (default(T1).Leaves & NinoLeaves.Read) != 0)
                return false;
            if (!default(T2).UnsafeRead(ref cursor, ref item, fresh) && (default(T2).Leaves & NinoLeaves.Read) != 0)
                return false;
            if (!default(T3).UnsafeRead(ref cursor, ref item, fresh) && (default(T3).Leaves & NinoLeaves.Read) != 0)
                return false;
            return default(T4).UnsafeRead(ref cursor, ref item, fresh);
        }
    }
}
