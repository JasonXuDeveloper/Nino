using System;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Nino.Core;
using Nino.Core.CompilerServices;

namespace Nino.Immutable
{
    /// <summary><c>ImmutableList&lt;T&gt;</c>: count (-1 = null), then the elements.</summary>
    public struct ImmutableListFormatter<T, TFormatter> : INinoFormatter<ImmutableList<T>>
        where TFormatter : struct, INinoFormatter<T>
    {
        public void Serialize(ImmutableList<T> value, ref Writer writer)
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
        private static void Write(ImmutableList<T> value, ref Writer writer)
        {
            // Its tree walked in order a chunk at a time (SortedTrees), each chunk written by Nino.Core's run loops (raw
            // elements as one block): its enumerator rents a stack and checks it per element. Else that enumerator.
            if (SortedTrees.Usable)
                ListTree<T>.Write<TFormatter>(value, ref writer);
            else
                NinoGathered.Write<T, TFormatter, NinoGathered.Enumerated<T, ImmutableList<T>.Enumerator>>(
                    new(value.GetEnumerator()), value.Count, ref writer);
        }

        public void Deserialize(ref Reader reader, ref ImmutableList<T> value)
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
                value = SortedTrees.Usable
                    ? ListTree<T>.Create(new NinoTreeInput<T>(items.AsSpan(0, count)))
                    : ImmutableList.CreateRange(new ArraySegment<T>(items, 0, count));
            }
            finally
            {
                NinoTreeInput<T>.ReturnRented(items);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ImmutableList<T> ReadRaw(ref Reader reader)
        {
            var payload = ImmutableCollections.ReadWire(ref reader, Unsafe.SizeOf<T>(), out int count);
            if (count <= 0)
                return count == 0 ? ImmutableList<T>.Empty : null;
            if (ImmutableReadCache<ImmutableList<T>>.Find(payload) is { } cached)
                return cached;

            var input = NinoTreeInput<T>.FromWire<TFormatter>(payload);
            var built = SortedTrees.Usable ? ListTree<T>.Create(input) : BuildPublic(input);
            return ImmutableReadCache<ImmutableList<T>>.Remember(payload, built);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ImmutableList<T> BuildPublic(NinoTreeInput<T> input)
        {
            var items = ImmutableCollections.RentAligned(input);
            try
            {
                return ImmutableList.CreateRange(new ArraySegment<T>(items, 0, input.Count));
            }
            finally
            {
                NinoTreeInput<T>.ReturnRented(items);
            }
        }

    }
}
