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

        // Keep the walk's setup off the caller's frame.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Write(ImmutableDictionary<TKey, TValue> value, ref Writer writer)
        {
            if (!HashTrees.Usable ||
                !TryWriteTree(DictionaryTree<TKey, TValue>.ViewOf(value)._root, value.Count, ref writer))
                NinoGathered.Enumerated<KeyValuePair<TKey, TValue>, ImmutableDictionary<TKey, TValue>.Enumerator>
                    .Write<KeyValuePairFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>>(
                        value.GetEnumerator(), value.Count, ref writer,
                        NinoGathered.WritesNodes<TKeyFormatter, TValueFormatter>());
        }

        /// <summary>
        /// Writes the <paramref name="count"/> pairs under <paramref name="root"/>, a dictionary's or its builder's
        /// (<see cref="HashTrees.Usable"/>); false for pairs its enumerator gives one at a time.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool TryWriteTree(HashTree<KeyValuePair<TKey, TValue>>.Node root, int count, ref Writer writer)
        {
#if NET8_0_OR_GREATER
            if (NinoGathered.WritesNodes<TValueFormatter>() &&
                NinoGathered.NodePair<TKey, TValue, TKeyFormatter>(out int key, out int valueOffset))
            {
                NinoGathered.WriteNodes<TValueFormatter, NinoHashNodeTree>(
                    DictionaryTree<TKey, TValue>.NodeWalk(root, valueOffset), count, key, ref writer);
                return true;
            }

            if (NinoGathered.WritesNodes<TKeyFormatter, TValueFormatter>())
                return false;
#endif
            DictionaryTree<TKey, TValue>.Write<KeyValuePairFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>>(
                root, count, ref writer);
            return true;
        }

        public void Deserialize(ref Reader reader, ref ImmutableDictionary<TKey, TValue> value) =>
            ImmutableCollections.ReadMap<TKey, TValue, TKeyFormatter, TValueFormatter, ImmutableDictionary<TKey, TValue>, Builder>(
                ref reader, ref value);

        private readonly struct Builder : IImmutableBuilder<KeyValuePair<TKey, TValue>, ImmutableDictionary<TKey, TValue>>
        {
            public ImmutableDictionary<TKey, TValue> Empty => ImmutableDictionary<TKey, TValue>.Empty;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public ImmutableDictionary<TKey, TValue> Build(KeyValuePair<TKey, TValue>[] pairs, int count) => BuildTree(pairs, count);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ImmutableDictionary<TKey, TValue> BuildTree(KeyValuePair<TKey, TValue>[] pairs, int count)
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
