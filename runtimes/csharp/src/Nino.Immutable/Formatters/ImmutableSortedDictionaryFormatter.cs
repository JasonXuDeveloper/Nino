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

        // Keep the walk's setup off the caller's frame.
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

        public void Deserialize(ref Reader reader, ref ImmutableSortedDictionary<TKey, TValue> value) =>
            ImmutableCollections.ReadMap<TKey, TValue, TKeyFormatter, TValueFormatter, ImmutableSortedDictionary<TKey, TValue>, Builder>(
                ref reader, ref value);

        private readonly struct Builder : IImmutableBuilder<KeyValuePair<TKey, TValue>, ImmutableSortedDictionary<TKey, TValue>>
        {
            public ImmutableSortedDictionary<TKey, TValue> Empty => ImmutableSortedDictionary<TKey, TValue>.Empty;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public ImmutableSortedDictionary<TKey, TValue> Build(KeyValuePair<TKey, TValue>[] pairs, int count) => BuildTree(pairs, count);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ImmutableSortedDictionary<TKey, TValue> BuildTree(KeyValuePair<TKey, TValue>[] pairs, int count)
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
