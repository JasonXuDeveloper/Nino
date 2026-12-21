using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Nino.Core;
using Nino.Core.CompilerServices;

namespace Nino.Immutable
{
    /// <summary>
    /// <c>ImmutableDictionary&lt;TKey, TValue&gt;</c>: count (-1 = null), then each key and value, as a
    /// <c>Dictionary&lt;TKey, TValue&gt;</c> writes them. Read with the default comparers.
    /// </summary>
    public struct ImmutableDictionaryFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>
        : INinoFormatter<ImmutableDictionary<TKey, TValue>>
        where TKeyFormatter : struct, INinoFormatter<TKey>
        where TValueFormatter : struct, INinoFormatter<TValue>
    {
        public void Serialize(ImmutableDictionary<TKey, TValue> value, ref Writer writer)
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
        private static void Write(ImmutableDictionary<TKey, TValue> value, ref Writer writer)
        {
            bool direct = false;
#if NET8_0_OR_GREATER
            direct = NinoGathered.WritesNodes<TKeyFormatter, TValueFormatter>();
            if (HashTrees.Usable && NinoGathered.WritesNodes<TValueFormatter>() &&
                NinoGathered.NodePair<TKey, TValue, TKeyFormatter>(out int key, out int valueOffset))
            {
                var walk = DictionaryTree<TKey, TValue>.NodeWalk(value, valueOffset);
                NinoGathered.WriteNodes<TValueFormatter, NinoHashNodeTree>(walk, value.Count, key, ref writer);
                return;
            }
#endif
            if (HashTrees.Usable && !direct)
                DictionaryTree<TKey, TValue>.Write<KeyValuePairFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>>(
                    value, ref writer);
            else
                NinoGathered.Enumerated<KeyValuePair<TKey, TValue>, ImmutableDictionary<TKey, TValue>.Enumerator>
                    .Write<KeyValuePairFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>>(
                        value.GetEnumerator(), value.Count, ref writer, direct);
        }

        public void Deserialize(ref Reader reader, ref ImmutableDictionary<TKey, TValue> value)
        {
            if (NinoTreeInput<TKey>.ReadsRaw<TKeyFormatter>() && NinoTreeInput<TValue>.ReadsRaw<TValueFormatter>())
            {
                var original = reader;
                int stride = Unsafe.SizeOf<TKey>() + Unsafe.SizeOf<TValue>();
                var payload = ImmutableCollections.ReadWire(ref reader, stride, out int count);
                if (count <= 0)
                {
                    value = count == 0 ? ImmutableDictionary<TKey, TValue>.Empty : null;
                    return;
                }

                if (ImmutableReadCache<ImmutableDictionary<TKey, TValue>>.Find(payload) is { } cached)
                {
                    value = cached;
                    return;
                }

                // A pair is a block of its key and value, with no CLR padding between them on the wire.
                // Decode a miss through the existing pair kernel.
                var built = Read(ref original);
                value = ImmutableReadCache<ImmutableDictionary<TKey, TValue>>.Remember(payload, built);
                return;
            }

            value = Read(ref reader);
        }

        private static ImmutableDictionary<TKey, TValue> Read(ref Reader reader)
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
        // As ImmutableHashSet<T>'s, out of line.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ImmutableDictionary<TKey, TValue> Build(KeyValuePair<TKey, TValue>[] pairs, int count)
        {
            if (count == 0)
                return ImmutableDictionary<TKey, TValue>.Empty;
            bool checkedCollisions = false;
            if (HashTrees.Usable && DictionaryTree<TKey, TValue>.Create(pairs, count, out checkedCollisions) is { } dictionary)
                return dictionary;

            if (!checkedCollisions)
                HashTrees.CheckCollisions<TKey, TValue>(pairs.AsSpan(0, count), typeof(ImmutableDictionary<TKey, TValue>));
            var builder = ImmutableDictionary.CreateBuilder<TKey, TValue>();
            ImmutableCollections.AddAll(builder, pairs.AsSpan(0, count), typeof(ImmutableDictionary<TKey, TValue>));
            return builder.ToImmutable();
        }
    }
}
