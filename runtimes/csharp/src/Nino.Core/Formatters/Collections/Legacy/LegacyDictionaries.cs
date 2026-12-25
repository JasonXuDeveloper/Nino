using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Runtime.CompilerServices;
using Nino.Core.Internal;
using ObjectEntry = System.Collections.Generic.KeyValuePair<object, object>;

namespace Nino.Core
{
    /// <summary>Maps with object keys and values, in the collection's enumeration order.</summary>
    public struct LegacyDictionaryFormatter<T> : INinoFormatter<T> where T : class, IDictionary
    {
        public void Serialize(T value, ref Writer writer) => LegacyPairs.Write(value, ref writer);

        public void Deserialize(ref Reader reader, ref T value)
        {
            if (!reader.TryReadLengthOrDiscard(ref value, 2 * sizeof(int), out int count))
                return;

            IDictionary destination = value;
            bool readOnly = destination?.IsReadOnly == true;
            if (readOnly || destination?.IsFixedSize == true)
            {
                // OrderedDictionary.AsReadOnly is a view. Replace it with a read-only view of the decoded entries.
                if (destination is System.Collections.Specialized.OrderedDictionary ordered)
                    destination = new System.Collections.Specialized.OrderedDictionary(LegacyHashGuard.OrderedComparer(ordered));
                else
                    destination = null;
            }
            if (destination == null)
            {
                if (typeof(T) == typeof(SortedList))
                    destination = new SortedList();
                else if (typeof(T) == typeof(HybridDictionary))
                    destination = new HybridDictionary();
                else if (typeof(T) == typeof(ListDictionary))
                    destination = new ListDictionary();
                else if (typeof(T) == typeof(System.Collections.Specialized.OrderedDictionary) ||
                         typeof(T) == typeof(IOrderedDictionary))
                    destination = new System.Collections.Specialized.OrderedDictionary();
                else
                    destination = new Hashtable();
            }

            var decoded = LegacyPairs.Read(destination, count, ref reader);
            if (readOnly && decoded is System.Collections.Specialized.OrderedDictionary result)
                decoded = result.AsReadOnly();
            NinoRecycler.Replace(ref value, (T)decoded);
        }
    }

    /// <summary>A concrete DictionaryBase that commits ordinary object pairs through its public dictionary hooks.</summary>
    public struct LegacyDictionaryBaseFormatter<[NinoCreated] T> : INinoFormatter<T> where T : DictionaryBase
    {
        public void Serialize(T value, ref Writer writer) => LegacyPairs.Write(value, ref writer);

        public void Deserialize(ref Reader reader, ref T value)
        {
            if (!reader.TryReadLengthOrDiscard(ref value, 2 * sizeof(int), out int count))
                return;

            var destination = value ?? NinoActivator<T>.Create();
            LegacyPairs.Read(destination, count, ref reader);
            NinoRecycler.Replace(ref value, destination);
        }
    }

    /// <summary>A standalone DictionaryEntry uses the same two object items as an entry in a legacy map.</summary>
    public struct DictionaryEntryFormatter : INinoFormatter<DictionaryEntry>
    {
        public void Serialize(DictionaryEntry value, ref Writer writer) =>
            default(KeyValuePairFormatter<object, object, ObjectFormatter, ObjectFormatter>)
                .Serialize(new KeyValuePair<object, object>(value.Key, value.Value), ref writer);

        public void Deserialize(ref Reader reader, ref DictionaryEntry value)
        {
            var pair = new KeyValuePair<object, object>(value.Key, value.Value);
            default(KeyValuePairFormatter<object, object, ObjectFormatter, ObjectFormatter>)
                .Deserialize(ref reader, ref pair);
            value = new DictionaryEntry(pair.Key, pair.Value);
        }
    }

    internal static class LegacyPairs
    {
        public static void Write(IDictionary value, ref Writer writer)
        {
            if (!writer.TryWriteNullLength(value))
                NinoGather.Write<KeyValuePair<object, object>,
                    KeyValuePairFormatter<object, object, ObjectFormatter, ObjectFormatter>,
                    LegacyItems.Enumerated<KeyValuePair<object, object>, ObjectPair, LegacyItems.ProjectUntilEnd>>(new(value.GetEnumerator()),
                    value.Count, ref writer);
        }

        public static IDictionary Read(IDictionary destination, int count, ref Reader reader) =>
            NinoGather.ReadStaged<KeyValuePair<object, object>,
                KeyValuePairFormatter<object, object, ObjectFormatter, ObjectFormatter>, Destination, IDictionary>(
                new(destination), count, ref reader);

        private readonly struct Destination : INinoStagedTarget<KeyValuePair<object, object>, IDictionary>
        {
            private readonly IDictionary _map;

            public Destination(IDictionary map) => _map = map;

            public IDictionary Commit(KeyValuePair<object, object>[] items, int count)
            {
                try
                {
                    return Fill(items, count);
                }
                catch (ArgumentException) when (!(_map is DictionaryBase))
                {
                    NinoThrow.InvalidLegacyKey(_map.GetType());
                    throw;
                }
                catch (InvalidOperationException error) when (_map is SortedList && error.InnerException is ArgumentException)
                {
                    NinoThrow.InvalidLegacyKey(_map.GetType());
                    throw;
                }
            }

            private IDictionary Fill(KeyValuePair<object, object>[] items, int count)
            {
                var entries = items.AsSpan(0, count);
                new NinoGather.Adds<IDictionary, ObjectEntry, CheckKey>(_map).Add(entries);

                if (LegacyOrderedStorage.TryFill(_map, items, count))
                    return _map;

                var guard = LegacyHashGuard.ForDictionary(_map, count);
                if (guard != null)
                    new NinoGather.Adds<LegacyHashGuard, ObjectEntry, CountHash>(guard).Add(entries);

                LegacyItems.Publish(entries, new InsertEntry(_map, guard), guard);
                return _map;
            }
        }

        private readonly struct CheckKey : INinoAdder<IDictionary, ObjectEntry>
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Add(IDictionary map, ObjectEntry item)
            {
                if (item.Key == null)
                    NinoThrow.NullKey(map);
            }
        }

        private readonly struct CountHash : INinoAdder<LegacyHashGuard, ObjectEntry>
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Add(LegacyHashGuard guard, ObjectEntry item) => guard.Add(item.Key);
        }

        private readonly struct InsertEntry : LegacyItems.ITarget<ObjectEntry>
        {
            private readonly IDictionary _map;
            private readonly LegacyHashGuard _guard;

            public InsertEntry(IDictionary map, LegacyHashGuard guard) => (_map, _guard) = (map, guard);
            public void Clear() => _map.Clear();

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Add(ObjectEntry item)
            {
                _guard?.AddBucket(item.Key);
                if (_map.Contains(item.Key))
                    NinoThrow.DuplicateKey(_map.GetType());
                _map.Add(item.Key, item.Value);
            }
        }

        private readonly struct ObjectPair : LegacyItems.IProjection<KeyValuePair<object, object>>
        {
            public KeyValuePair<object, object> Get(IEnumerator items)
            {
                var pairs = (IDictionaryEnumerator)items;
                return new KeyValuePair<object, object>(pairs.Key, pairs.Value);
            }
        }
    }
}
