using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System;
using Nino.Core;
using Nino.Core.CompilerServices;

namespace Nino.Immutable
{
    /// <summary>
    /// <c>ImmutableSortedSet&lt;T&gt;</c>: count (-1 = null), then the elements in order, as a <c>SortedSet&lt;T&gt;</c>
    /// writes them. Read with the default comparer.
    /// </summary>
    public struct ImmutableSortedSetFormatter<T, TFormatter> : INinoFormatter<ImmutableSortedSet<T>>
        where TFormatter : struct, INinoFormatter<T>
    {
        public void Serialize(ImmutableSortedSet<T> value, ref Writer writer)
        {
            if (value == null)
            {
                writer.WriteNullLength();
                return;
            }

            Write(value, ref writer);
        }

        // Keep the walk's setup off the caller's frame.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Write(ImmutableSortedSet<T> value, ref Writer writer)
        {
            // Its tree walked in order a chunk at a time (SortedTrees), as ImmutableList<T>'s, else its enumerator.
            if (SortedTrees.Usable)
                SortedSetTree<T>.Write<TFormatter>(SortedSetTree<T>.ViewOf(value)._root, value.Count, ref writer);
            else
                NinoGathered.Enumerated<T, ImmutableSortedSet<T>.Enumerator>.Write<TFormatter>(
                    value.GetEnumerator(), value.Count, ref writer);
        }

        public void Deserialize(ref Reader reader, ref ImmutableSortedSet<T> value) =>
            value = NinoTreeInput<T>.ReadsRaw<TFormatter>()
                ? ReadRaw(ref reader)
                : ImmutableCollections.ReadItems<T, TFormatter, ImmutableSortedSet<T>, Builder>(ref reader);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ImmutableSortedSet<T> ReadRaw(ref Reader reader)
        {
            if (ImmutableCollections.TryReadCached<T, ImmutableSortedSet<T>, Builder>(ref reader, Unsafe.SizeOf<T>(),
                    out var payload, out var value))
                return value;

            var input = NinoTreeInput<T>.FromWire<TFormatter>(payload);
            var built = SortedTrees.Usable && input.Increasing()
                ? SortedSetTree<T>.CreateOrdered(input)
                : BuildAligned(input);
            return ImmutableReadCache<ImmutableSortedSet<T>>.Remember(payload, built);
        }

        private readonly struct Builder : IImmutableBuilder<T, ImmutableSortedSet<T>>
        {
            public ImmutableSortedSet<T> Empty => ImmutableSortedSet<T>.Empty;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public ImmutableSortedSet<T> Build(T[] items, int count) =>
                BuildTree(new ArraySegment<T>(items, 0, count));
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ImmutableSortedSet<T> BuildAligned(NinoTreeInput<T> input)
        {
            var items = ImmutableCollections.RentAligned(input);
            try
            {
                if (!SortedTrees.Usable)
                    return BuildTree(new ArraySegment<T>(items, 0, input.Count));

                // Sort the rented workspace in place. The public builder would copy it before sorting.
                var values = items.AsSpan(0, input.Count);
                var sorted = new NinoTreeInput<T>(values);
                if (sorted.Decreasing())
                    values.Reverse();
                else
                {
                    Array.Sort(items, 0, input.Count);
                    if (!sorted.Increasing())
                        ImmutableCollections.DuplicateKey(typeof(ImmutableSortedSet<T>));
                }
                return SortedSetTree<T>.CreateOrdered(sorted);
            }
            finally
            {
                NinoTreeInput<T>.ReturnRented(items);
            }
        }

        // Built as its tree where it can be (SortedTrees), else by CreateRange, which sorts the elements.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ImmutableSortedSet<T> BuildTree(ArraySegment<T> items) =>
            items.Count == 0 ? ImmutableSortedSet<T>.Empty
            : SortedTrees.Usable && SortedSetTree<T>.Create(items.AsSpan()) is { } set
                ? set
                : ImmutableCollections.Distinct(ImmutableSortedSet.CreateRange(items), items.Count);
    }
}
