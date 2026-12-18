using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using Nino.Core.CompilerServices;
using Nino.Core.Internal;

namespace Nino.Core
{
    /// <summary>A dictionary's keys in enumeration order, read into a new dictionary with default values.</summary>
    public struct DictionaryKeysFormatter<TKey, TValue, TKeyFormatter>
        : INinoFormatter<Dictionary<TKey, TValue>.KeyCollection>
        where TKeyFormatter : struct, INinoFormatter<TKey>
    {
        public void Serialize(Dictionary<TKey, TValue>.KeyCollection value, ref Writer writer) =>
            DictionaryViewKeys<TKey, TValue, TKeyFormatter>.Write(value, ref writer);

        public void Deserialize(ref Reader reader, ref Dictionary<TKey, TValue>.KeyCollection value)
        {
            var owner = DictionaryViewKeys<TKey, TValue, TKeyFormatter>.ReadDictionary(ref reader);
            NinoRecycler.Replace(ref value, owner?.Keys);
        }
    }

    /// <summary>A sorted dictionary's keys, read into a new sorted dictionary with default values.</summary>
    public struct SortedDictionaryKeysFormatter<TKey, TValue, TKeyFormatter>
        : INinoFormatter<SortedDictionary<TKey, TValue>.KeyCollection>
        where TKeyFormatter : struct, INinoFormatter<TKey>
    {
        public void Serialize(SortedDictionary<TKey, TValue>.KeyCollection value, ref Writer writer) =>
            DictionaryViewKeys<TKey, TValue, TKeyFormatter>.Write(value, ref writer);

        public void Deserialize(ref Reader reader, ref SortedDictionary<TKey, TValue>.KeyCollection value)
        {
            var owner = DictionaryViewKeys<TKey, TValue, TKeyFormatter>.Read(ref reader,
                static () => new SortedDictionary<TKey, TValue>());
            NinoRecycler.Replace(ref value, owner?.Keys);
        }
    }

    /// <summary>A read-only dictionary's keys, read into a new read-only dictionary with default values.</summary>
    public struct ReadOnlyDictionaryKeysFormatter<TKey, TValue, TKeyFormatter>
        : INinoFormatter<ReadOnlyDictionary<TKey, TValue>.KeyCollection>
        where TKeyFormatter : struct, INinoFormatter<TKey>
    {
        public void Serialize(ReadOnlyDictionary<TKey, TValue>.KeyCollection value, ref Writer writer) =>
            DictionaryViewKeys<TKey, TValue, TKeyFormatter>.Write(value, ref writer);

        public void Deserialize(ref Reader reader, ref ReadOnlyDictionary<TKey, TValue>.KeyCollection value)
        {
            var owner = DictionaryViewKeys<TKey, TValue, TKeyFormatter>.ReadDictionary(ref reader);
            NinoRecycler.Replace(ref value, owner == null ? null : new ReadOnlyDictionary<TKey, TValue>(owner).Keys);
        }
    }

#if NET10_0_OR_GREATER
    /// <summary>An ordered dictionary's keys, read into a new ordered dictionary with default values.</summary>
    public struct OrderedDictionaryKeysFormatter<TKey, TValue, TKeyFormatter>
        : INinoFormatter<OrderedDictionary<TKey, TValue>.KeyCollection>
        where TKeyFormatter : struct, INinoFormatter<TKey>
    {
        public void Serialize(OrderedDictionary<TKey, TValue>.KeyCollection value, ref Writer writer) =>
            DictionaryViewKeys<TKey, TValue, TKeyFormatter>.Write(value, ref writer);

        public void Deserialize(ref Reader reader, ref OrderedDictionary<TKey, TValue>.KeyCollection value)
        {
            var owner = DictionaryViewKeys<TKey, TValue, TKeyFormatter>.Read(ref reader,
                static () => new OrderedDictionary<TKey, TValue>(NinoSeededHash.Keys<TKey>.Comparer));
            NinoRecycler.Replace(ref value, owner?.Keys);
        }
    }
#endif

    /// <summary>Writes a dictionary's values in enumeration order. A value sequence cannot restore its keys.</summary>
    public struct DictionaryValuesFormatter<TView, TValue, TValueFormatter> : INinoFormatter<TView>
        where TView : class, ICollection<TValue>
        where TValueFormatter : struct, INinoFormatter<TValue>
    {
        public void Serialize(TView value, ref Writer writer)
        {
            if (!writer.TryWriteNullLength(value))
                NinoCollections.WriteEnumerable<TValue, TValueFormatter>(value, ref writer);
        }

        /// <summary>Always throws because the value sequence carries no keys.</summary>
        public void Deserialize(ref Reader reader, ref TView value) =>
            throw new NotSupportedException(
                $"Cannot deserialize {typeof(TView)}. Use List<TValue> or serialize the dictionary itself.");
    }

    internal static class DictionaryViewKeys<TKey, TValue, TKeyFormatter>
        where TKeyFormatter : struct, INinoFormatter<TKey>
    {
        internal static void Write(IEnumerable<TKey> keys, ref Writer writer)
        {
            if (!writer.TryWriteNullLength(keys))
                NinoCollections.WriteEnumerable<TKey, TKeyFormatter>(keys, ref writer);
        }

        internal static Dictionary<TKey, TValue> ReadDictionary(ref Reader reader) =>
            Read(ref reader, static () => new Dictionary<TKey, TValue>(NinoSeededHash.Keys<TKey>.Comparer));

        internal static TMap Read<TMap>(ref Reader reader, Func<TMap> create)
            where TMap : class, IDictionary<TKey, TValue>
        {
            if (!reader.TryReadLength(NinoElements.MinWireSize<TKey, TKeyFormatter>(), out int length))
                return null;

            var owner = create();
            NinoCollections.AddAll<TMap, TKey, TKeyFormatter, AddKey<TMap>>(owner, length, ref reader);
            return owner;
        }

        private struct AddKey<TMap> : INinoAdder<TMap, TKey> where TMap : class, IDictionary<TKey, TValue>
        {
            public void Add(TMap target, TKey key)
            {
                if (NinoUnsafe.IsNull(key))
                    NinoThrow.NullKey(target);

                if (target is Dictionary<TKey, TValue> dictionary)
                {
                    NinoCollections.AddUnique(dictionary, key, default);
                    HashTables.Added(dictionary, key);
                }
                else
                {
                    NinoCollections.AddUnique(target, key, default, target.Count);
                }
            }
        }
    }
}
