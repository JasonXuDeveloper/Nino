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
            if (HashTrees.Usable)
                DictionaryTree<TKey, TValue>.Write<TKeyFormatter, TValueFormatter>(
                    DictionaryTree<TKey, TValue>.ViewOf(value)._root, value.Count, ref writer);
            else
                NinoGathered.Enumerated<KeyValuePair<TKey, TValue>, ImmutableDictionary<TKey, TValue>.Enumerator>
                    .Write<KeyValuePairFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>>(
                        value.GetEnumerator(), value.Count, ref writer);
        }

        public void Deserialize(ref Reader reader, ref ImmutableDictionary<TKey, TValue> value) => value = Read(ref reader);

        // As Write.
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static ImmutableDictionary<TKey, TValue> Read(ref Reader reader) =>
            ImmutableCollections.ReadTree<KeyValuePair<TKey, TValue>,
                KeyValuePairFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>, ImmutableDictionary<TKey, TValue>, Builder>(
                ref reader, ImmutableCollections.RawSize<TKey, TValue, TKeyFormatter, TValueFormatter>());

        private readonly struct Builder : IImmutableBuilder<KeyValuePair<TKey, TValue>, ImmutableDictionary<TKey, TValue>>
        {
            public ImmutableDictionary<TKey, TValue> Empty => ImmutableDictionary<TKey, TValue>.Empty;

            public ImmutableDictionary<TKey, TValue> Build(NinoTreeInput<KeyValuePair<TKey, TValue>> pairs)
            {
                if (HashTrees.Usable)
                    return DictionaryTree<TKey, TValue>.Create(pairs);
                HashTrees.CheckCollisions<KeyValuePair<TKey, TValue>, TKey, TValue>(pairs);
                var builder = ImmutableDictionary.CreateBuilder<TKey, TValue>();
                ImmutableCollections.AddAll(builder, pairs.ToArray(), typeof(ImmutableDictionary<TKey, TValue>));
                return builder.ToImmutable();
            }
        }
    }
}
