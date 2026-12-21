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
            bool direct = false;
#if NET8_0_OR_GREATER
            direct = NinoGathered.WritesNodes<TKeyFormatter, TValueFormatter>();
            int key = NinoGathered.NodeKey<TKey, TKeyFormatter>();
            if (SortedTrees.Usable && NinoGathered.WritesNodes<TValueFormatter>() && key != NinoRun.NoKey)
            {
                var walk = SortedDictionaryTree<TKey, TValue>.NodeWalk(value, ref key);
                NinoGathered.WriteNodes<TValueFormatter, NinoNodeTree>(walk, value.Count, key, ref writer);
                return;
            }
#endif
            if (SortedTrees.Usable && !direct)
                SortedDictionaryTree<TKey, TValue>.PairsOf(value)
                    .Write<KeyValuePairFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>>(value.Count, ref writer);
            else
                NinoGathered.Enumerated<KeyValuePair<TKey, TValue>, ImmutableSortedDictionary<TKey, TValue>.Enumerator>
                    .Write<KeyValuePairFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>>(
                        value.GetEnumerator(), value.Count, ref writer, direct);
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
