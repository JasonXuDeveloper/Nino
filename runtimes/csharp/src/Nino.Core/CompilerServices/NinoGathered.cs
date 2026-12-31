using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core.Internal;

namespace Nino.Core.CompilerServices
{
    /// <summary>
    /// For Nino's own collections and packages (Nino.Immutable): elements that only a walk gives (an enumerator, a
    /// chain's values from its end), taken a chunk at a time by <see cref="NinoGathered"/>. Implemented by a struct, so
    /// every call is direct.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public interface INinoGatherSource<T>
    {
        /// <summary>
        /// Copies the next elements into <paramref name="chunk"/>, as many as it holds, fewer only at the end; returns
        /// how many.
        /// </summary>
        int Fill(Span<T> chunk);

        /// <summary>
        /// After the last element the writer takes: throws <see cref="InvalidOperationException"/> where the
        /// collection holds more than it said or changed during the walk, and gives back what the walk took.
        /// </summary>
        void Finish();
    }

    /// <summary>A checked walk of the nodes that hold a collection's elements, for the duration of a single write.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public interface INinoNodeWalk
    {
        /// <summary>Goes on to the next element: <paramref name="node"/> is the object it lies in, a node or the array
        /// of its slot. False after the last. The object rather than a reference to the element: a write then loads the
        /// element at an offset from it, with no address to form first and to test against null.</summary>
        bool TryTake(out object node);

        /// <summary>The value of the element taken last, in the <paramref name="node"/> it gave.</summary>
        ref byte Value(object node);

        /// <summary>Its key: <paramref name="offset"/> bytes from the value, or where the walk has it.</summary>
        ref byte Key(object node, nint offset);
    }

    /// <summary>
    /// Adapts non-contiguous storage in Nino's packages to the shared gather and node writers; trees: <see cref="NinoTreeWalk"/>.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static class NinoGathered
    {
        /// <summary>
        /// Writes the count and the elements of <paramref name="source"/>: <paramref name="count"/> of them, or, for
        /// -1, as many as it gives (the count patched after them).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write<T, TFormatter, TSource>(TSource source, int count, ref Writer writer)
            where TFormatter : struct, INinoFormatter<T>
            where TSource : struct, INinoGatherSource<T> =>
            NinoGather.Write<T, TFormatter, TSource>(source, count, ref writer);

        /// <summary>The byte offset of <paramref name="field"/>, a field of <paramref name="node"/>.</summary>
        public static int OffsetOf<TField>(object node, ref TField field) => ObjectFields.OffsetOf(node, ref field);

        /// <summary>Whether a chain of nodes (<see cref="WriteChain{T,TFormatter}"/>) gives <paramref name="items"/>,
        /// <paramref name="count"/> of them: for the startup check of their layout.</summary>
        public static bool GivesChain<T>(object node, object then, object end, IEnumerable<T> items, int count)
            where T : class =>
            NinoNodes.GivesChain(node, then, end, items, count);

        /// <summary>Writes the count and the elements of a checked chain of nodes (<see cref="NinoChainNode{T}"/>): from
        /// <paramref name="node"/> on, then from <paramref name="then"/> on, each up to <paramref name="end"/> (the empty
        /// node, or null).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteChain<T, TFormatter>(object node, object then, object end, ref Writer writer)
            where TFormatter : struct, INinoFormatter<T> =>
            NinoNodes.WriteChain<T, TFormatter>(node, then, end, ref writer);

        /// <summary>As <see cref="WriteChain{T,TFormatter}"/>, the elements of one chain from the last to the
        /// first.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteChainReversed<T, TFormatter>(object node, object end, ref Writer writer)
            where TFormatter : struct, INinoFormatter<T> =>
            NinoNodes.WriteChainReversed<T, TFormatter>(node, end, ref writer);

        /// <summary>
        /// Reads a count and its elements into a new chain of nodes laid out as <see cref="NinoChainNode{T}"/>, in the
        /// order of the data. <paramref name="end"/>, the empty node, ends it and is of the nodes' type; null for a null
        /// count.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static object ReadChain<T, TFormatter>(object end, ref Reader reader)
            where TFormatter : struct, INinoFormatter<T> =>
            reader.TryReadLength(NinoElements.MinWireSize<T, TFormatter>(), out int count)
                ? NinoNodes.ReadChain<T, TFormatter>(count, end, ObjectTypes.TypeOf(end), reversed: false, ref reader)
                : null;

        /// <summary>As <see cref="ReadChain{T,TFormatter}"/>, the last element first.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static object ReadChainReversed<T, TFormatter>(object end, ref Reader reader)
            where TFormatter : struct, INinoFormatter<T> =>
            reader.TryReadLength(NinoElements.MinWireSize<T, TFormatter>(), out int count)
                ? NinoNodes.ReadChain<T, TFormatter>(count, end, ObjectTypes.TypeOf(end), reversed: true, ref reader)
                : null;

        /// <summary>
        /// Writes the count and the elements of <paramref name="source"/> in the reverse of the order it gives them
        /// (a stack walked from its top, written bottom to top so that pushing them in order rebuilds it).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteReversed<T, TFormatter, TSource>(TSource source, ref Writer writer)
            where TFormatter : struct, INinoFormatter<T>
            where TSource : struct, INinoGatherSource<T> =>
            NinoGather.WriteReversed<T, TFormatter, TSource>(source, ref writer);

        /// <summary>
        /// The elements of an enumerator, the collection's own struct one where it has one (direct calls; through
        /// <see cref="IEnumerable{T}"/> each step is two interface calls).
        /// </summary>
        public struct Enumerated<T, TEnumerator> : INinoGatherSource<T> where TEnumerator : IEnumerator<T>
        {
            private TEnumerator _items;

            /// <summary>The elements <paramref name="items"/> has yet to give.</summary>
            public Enumerated(TEnumerator items) => _items = items;

            /// <summary>Writes the collection through its public enumerator.</summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void Write<TFormatter>(TEnumerator items, int count, ref Writer writer)
                where TFormatter : struct, INinoFormatter<T>
            {
#if NET8_0_OR_GREATER
                if (NinoKind<TFormatter>.NodeWrite)
                {
                    NinoRuns.WriteEnumerated<T, TFormatter, TEnumerator>(items, count, ref writer);
                    return;
                }
#endif
                NinoGather.Write<T, TFormatter, Enumerated<T, TEnumerator>>(new(items), count, ref writer);
            }

            /// <inheritdoc/>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public int Fill(Span<T> chunk)
            {
                // By reference: the chunk's length is not known to the JIT to bound what the enumerator gives. The
                // enumerator in a local for the loop, written back once: a field of the source, reached through it,
                // is read and written in memory each step.
                ref T first = ref MemoryMarshal.GetReference(chunk);
                nuint length = (uint)chunk.Length;
                var items = _items;
                // The nonnegative native index lets the store use a scaled address without widening each time.
                nuint filled = 0;
                while (filled < length && items.MoveNext())
                {
                    Unsafe.Add(ref first, (nint)filled) = items.Current;
                    filled++;
                }

                _items = items;
                return (int)filled;
            }

            /// <inheritdoc/>
            public void Finish()
            {
                bool more = _items.MoveNext();
                _items.Dispose();
                if (more)
                    NinoThrow.ModifiedDuringWrite();
            }
        }
    }
}
