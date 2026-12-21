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

        // Out of line, like Nino.Core's BclCollections.WriteSorted. Inlined,
        // the walk's setup (its source built and passed by value) took registers and stack from every caller (asm.py,
        // a top-level ImmutableSortedSet<int> write: 43 stack accesses, 33 out of line).
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Write(ImmutableSortedSet<T> value, ref Writer writer)
        {
            // Its tree walked in order a chunk at a time (SortedTrees), as ImmutableList<T>'s, else its enumerator.
            if (SortedTrees.Usable)
                SortedSetTree<T>.Write<TFormatter>(value, ref writer);
            else
                NinoGathered.Write<T, TFormatter, NinoGathered.Enumerated<T, ImmutableSortedSet<T>.Enumerator>>(
                    new(value.GetEnumerator()), value.Count, ref writer);
        }

        public void Deserialize(ref Reader reader, ref ImmutableSortedSet<T> value)
        {
            if (NinoTreeInput<T>.ReadsRaw<TFormatter>())
            {
                value = ReadRaw(ref reader);
                return;
            }

            var items = NinoTreeInput<T>.ReadRented<TFormatter>(ref reader, out int count);
            if (items == null)
            {
                value = null;
                return;
            }

            try
            {
                value = Build(new ArraySegment<T>(items, 0, count));
            }
            finally
            {
                NinoTreeInput<T>.ReturnRented(items);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ImmutableSortedSet<T> ReadRaw(ref Reader reader)
        {
            var payload = ImmutableCollections.ReadWire(ref reader, Unsafe.SizeOf<T>(), out int count);
            if (count <= 0)
                return count == 0 ? ImmutableSortedSet<T>.Empty : null;
            if (ImmutableReadCache<ImmutableSortedSet<T>>.Find(payload) is { } cached)
                return cached;

            var input = NinoTreeInput<T>.FromWire<TFormatter>(payload);
            var built = SortedTrees.Usable && input.Increasing()
                ? SortedSetTree<T>.CreateOrdered(input)
                : BuildAligned(input);
            return ImmutableReadCache<ImmutableSortedSet<T>>.Remember(payload, built);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ImmutableSortedSet<T> BuildAligned(NinoTreeInput<T> input)
        {
            var items = ImmutableCollections.RentAligned(input);
            try
            {
                if (!SortedTrees.Usable)
                    return Build(new ArraySegment<T>(items, 0, input.Count));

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
        private static ImmutableSortedSet<T> Build(ArraySegment<T> items) =>
            items.Count == 0 ? ImmutableSortedSet<T>.Empty
            : SortedTrees.Usable && SortedSetTree<T>.Create(items.AsSpan()) is { } set
                ? set
                : ImmutableCollections.Distinct(ImmutableSortedSet.CreateRange(items), items.Count);
    }
}
