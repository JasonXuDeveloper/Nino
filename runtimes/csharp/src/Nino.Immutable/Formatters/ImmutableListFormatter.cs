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

        // Keep the walk's setup off the caller's frame.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Write(ImmutableList<T> value, ref Writer writer)
        {
            // Its tree walked in order a chunk at a time (SortedTrees), each chunk written by Nino.Core's run loops (raw
            // elements as one block): its enumerator rents a stack and checks it per element. Else that enumerator.
            if (SortedTrees.Usable)
                ListTree<T>.Write<TFormatter>(ListTree<T>.ViewOf(value)._root, value.Count, ref writer);
            else
                NinoGathered.Enumerated<T, ImmutableList<T>.Enumerator>.Write<TFormatter>(
                    value.GetEnumerator(), value.Count, ref writer);
        }

        public void Deserialize(ref Reader reader, ref ImmutableList<T> value) =>
            value = NinoTreeInput<T>.ReadsRaw<TFormatter>()
                ? ReadRaw(ref reader)
                : ImmutableCollections.ReadItems<T, TFormatter, ImmutableList<T>, Builder>(ref reader);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ImmutableList<T> ReadRaw(ref Reader reader)
        {
            if (ImmutableCollections.TryReadCached<T, ImmutableList<T>, Builder>(ref reader, Unsafe.SizeOf<T>(),
                    out var payload, out var value))
                return value;

            var input = NinoTreeInput<T>.FromWire<TFormatter>(payload);
            var built = SortedTrees.Usable ? ListTree<T>.Create(input) : BuildPublic(input);
            return ImmutableReadCache<ImmutableList<T>>.Remember(payload, built);
        }

        private readonly struct Builder : IImmutableBuilder<T, ImmutableList<T>>
        {
            public ImmutableList<T> Empty => ImmutableList<T>.Empty;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public ImmutableList<T> Build(T[] items, int count) =>
                SortedTrees.Usable
                    ? ListTree<T>.Create(new NinoTreeInput<T>(items.AsSpan(0, count)))
                    : ImmutableList.CreateRange(new ArraySegment<T>(items, 0, count));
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
