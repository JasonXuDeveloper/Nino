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
            if (SortedTrees.Usable)
                SortedDictionaryTree<TKey, TValue>.Write<TKeyFormatter, TValueFormatter>(
                    SortedDictionaryTree<TKey, TValue>.ViewOf(value)._root, value.Count, ref writer);
            else
                NinoGathered.Enumerated<KeyValuePair<TKey, TValue>, ImmutableSortedDictionary<TKey, TValue>.Enumerator>
                    .Write<KeyValuePairFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>>(
                        value.GetEnumerator(), value.Count, ref writer);
        }

        public void Deserialize(ref Reader reader, ref ImmutableSortedDictionary<TKey, TValue> value) => value = Read(ref reader);

        // As Write.
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static ImmutableSortedDictionary<TKey, TValue> Read(ref Reader reader) =>
            ImmutableCollections.ReadTree<KeyValuePair<TKey, TValue>,
                KeyValuePairFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>, ImmutableSortedDictionary<TKey, TValue>, Builder>(
                ref reader, ImmutableCollections.RawSize<TKey, TValue, TKeyFormatter, TValueFormatter>());

        private readonly struct Builder : IImmutableBuilder<KeyValuePair<TKey, TValue>, ImmutableSortedDictionary<TKey, TValue>>
        {
            public ImmutableSortedDictionary<TKey, TValue> Empty => ImmutableSortedDictionary<TKey, TValue>.Empty;

            public ImmutableSortedDictionary<TKey, TValue> Build(NinoTreeInput<KeyValuePair<TKey, TValue>> pairs)
            {
                if (SortedTrees.Usable)
                    return SortedDictionaryTree<TKey, TValue>.Create(pairs);
                var builder = ImmutableSortedDictionary.CreateBuilder<TKey, TValue>();
                ImmutableCollections.AddAll(builder, pairs.ToArray(), typeof(ImmutableSortedDictionary<TKey, TValue>));
                return builder.ToImmutable();
            }
        }
    }
}
