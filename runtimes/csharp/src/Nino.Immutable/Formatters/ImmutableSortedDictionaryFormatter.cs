using System.Collections.Generic;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System;
using Nino.Core;
using Nino.Core.CompilerServices;

namespace Nino.Immutable
{
    /// <summary>
    /// <c>ImmutableSortedDictionary&lt;TKey, TValue&gt;</c>: count (-1 = null), then each key and value in key order, as
    /// a <c>SortedDictionary&lt;TKey, TValue&gt;</c> writes them. Read with the default comparers.
    /// </summary>
    public struct ImmutableSortedDictionaryFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>
        : INinoFormatter<ImmutableSortedDictionary<TKey, TValue>>
        where TKeyFormatter : struct, INinoFormatter<TKey>
        where TValueFormatter : struct, INinoFormatter<TValue>
    {
        public void Serialize(ImmutableSortedDictionary<TKey, TValue> value, ref Writer writer)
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
        private static void Write(ImmutableSortedDictionary<TKey, TValue> value, ref Writer writer)
        {
            // As ImmutableSortedSet<T>'s: its tree walked in order, a node's key and value made into its pair, each
            // chunk of pairs written by Nino.Core's run loops (pairs of raw items as one block, the string kernels, a
            // polymorphic value's run loop).
            if (SortedTrees.Usable)
                NinoGathered.Write<KeyValuePair<TKey, TValue>,
                    KeyValuePairFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>,
                    SortedDictionaryTree<TKey, TValue>.Pairs>(SortedDictionaryTree<TKey, TValue>.PairsOf(value),
                    value.Count, ref writer);
            else
                NinoGathered.Write<KeyValuePair<TKey, TValue>,
                    KeyValuePairFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>,
                    NinoGathered.Enumerated<KeyValuePair<TKey, TValue>, ImmutableSortedDictionary<TKey, TValue>.Enumerator>>(
                    new(value.GetEnumerator()), value.Count, ref writer);
        }

        public void Deserialize(ref Reader reader, ref ImmutableSortedDictionary<TKey, TValue> value)
        {
            if (NinoTreeInput<TKey>.ReadsRaw<TKeyFormatter>() && NinoTreeInput<TValue>.ReadsRaw<TValueFormatter>())
            {
                var original = reader;
                int stride = Unsafe.SizeOf<TKey>() + Unsafe.SizeOf<TValue>();
                var payload = ImmutableCollections.ReadWire(ref reader, stride, out int count);
                if (count <= 0)
                {
                    value = count == 0 ? ImmutableSortedDictionary<TKey, TValue>.Empty : null;
                    return;
                }

                if (ImmutableReadCache<ImmutableSortedDictionary<TKey, TValue>>.Find(payload) is { } cached)
                {
                    value = cached;
                    return;
                }

                // A pair is a block of its key and value, with no CLR padding between them on the wire.
                // Decode a miss through the existing pair kernel.
                var built = Read(ref original);
                value = ImmutableReadCache<ImmutableSortedDictionary<TKey, TValue>>.Remember(payload, built);
                return;
            }

            value = Read(ref reader);
        }

        private static ImmutableSortedDictionary<TKey, TValue> Read(ref Reader reader)
        {
            var pairs = NinoTreeInput<KeyValuePair<TKey, TValue>>.ReadRented<
                KeyValuePairFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>>(ref reader, out int count);
            if (pairs == null)
                return null;
            try
            {
                return Build(pairs, count);
            }
            finally
            {
                NinoTreeInput<KeyValuePair<TKey, TValue>>.ReturnRented(pairs);
            }
        }

        // Built as its tree where it can be (SortedTrees), else added one by one to a builder.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ImmutableSortedDictionary<TKey, TValue> Build(KeyValuePair<TKey, TValue>[] pairs, int count)
        {
            if (count == 0)
                return ImmutableSortedDictionary<TKey, TValue>.Empty;
            if (SortedTrees.Usable && SortedDictionaryTree<TKey, TValue>.Create(pairs.AsSpan(0, count)) is { } dictionary)
                return dictionary;

            var builder = ImmutableSortedDictionary.CreateBuilder<TKey, TValue>();
            ImmutableCollections.AddAll(builder, pairs.AsSpan(0, count), typeof(ImmutableSortedDictionary<TKey, TValue>));
            return builder.ToImmutable();
        }
    }
}
