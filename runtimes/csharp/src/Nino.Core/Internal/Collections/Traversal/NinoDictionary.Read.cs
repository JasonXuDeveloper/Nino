using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core.CompilerServices;
using Nino.Core.Internal;

namespace Nino.Core
{
    internal static partial class NinoDictionary<TKey, TValue, TKeyFormatter, TValueFormatter>
        where TKeyFormatter : struct, INinoFormatter<TKey>
        where TValueFormatter : struct, INinoFormatter<TValue>
    {
        /// <summary>
        /// Reads <paramref name="length"/> pairs into <paramref name="dictionary"/>, new or emptied: its entries filled
        /// and linked, or each added (<see cref="NinoEntries{TEntry,TFormatter,TTable}"/>, as a set's).
        /// <paramref name="unpublished"/> requires a freshly allocated dictionary whose caller will expose it
        /// only after success.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Read(Dictionary<TKey, TValue> dictionary, int length, ref Reader reader,
            bool unpublished = false)
        {
            // Pairs holding strings: the string run kernels, the data and the bytes left to the call. Asked behind the
            // intrinsic: entries without references are blocks or values of their own, which read no field of the kind.
            if (CursorPairs)
            {
                if (length != 0)
                    reader.UnsafeAdvance(ReadCursor(dictionary, length, ref reader.Peek(), reader.Remaining,
                        unpublished));
                return;
            }

            if (NinoEntries<CollectionFields.MapEntry<TKey, TValue>, NinoMapEntryFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>, MapTable<TKey, TValue>>.Blocks)
                NinoEntries<CollectionFields.MapEntry<TKey, TValue>, NinoMapEntryFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>, MapTable<TKey, TValue>>
                    .ReadBlock(new MapTable<TKey, TValue>(dictionary), length, ref reader, unpublished);
            else if (length != 0)
                ReadFormattedEntries(dictionary, length, ref reader, unpublished);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ReadFormattedEntries(Dictionary<TKey, TValue> dictionary, int length, ref Reader reader,
            bool unpublished)
        {
            var table = new MapTable<TKey, TValue>(dictionary);
            bool guarded = HashTables.GuardsStringMaps && typeof(TKey) == typeof(string);
            bool insert = !guarded && table.CanInsert(length);
            if (NinoEntries<CollectionFields.MapEntry<TKey, TValue>, NinoMapEntryFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>, MapTable<TKey, TValue>>
                .TryFillEach(table, length, ref reader, insert, unpublished))
                return;

            ReadPairs(dictionary, length, ref reader, insert, !guarded && table.Walks);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ReadPairs(Dictionary<TKey, TValue> dictionary, int length, ref Reader reader, bool insert,
            bool walk)
        {
            bool guarded = HashTables.GuardsStringMaps && NinoKind<TKeyFormatter>.Strings;
            Reader local = reader;
            for (int i = 0; i < length; i++)
            {
                TKey key = default;
                TValue value = default;
                default(TKeyFormatter).Deserialize(ref local, ref key);
                default(TValueFormatter).Deserialize(ref local, ref value);
                if (!guarded && insert)
                    HashTables.Insert(dictionary, key, value);
                else
                    MapTable<TKey, TValue>.AddChecked(dictionary, key, value, !guarded && walk);
            }

            reader = local;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static Dictionary<TKey, TValue> Create(int length, int available) =>
            CreateWithCapacity(Capacity(length, available));

        /// <summary>New plain maps are filled privately. Other dictionaries keep their comparer and merge by key.</summary>
        internal readonly struct MergeDestination<TDictionary> : NinoMapDestination.IReader<TDictionary>
            where TDictionary : Dictionary<TKey, TValue>
        {
            private readonly bool _plain;

            internal MergeDestination(bool plain) => _plain = plain;

            public bool PublishBeforeFill => false;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public TDictionary Create(int length, ref Reader reader, out bool filled)
            {
                filled = false;
                return _plain
                    ? Unsafe.As<TDictionary>(NinoDictionary<TKey, TValue, TKeyFormatter, TValueFormatter>.Create(
                        length, reader.Remaining))
                    : NinoActivator<TDictionary>.Create();
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Fill(TDictionary map, int length, ref Reader reader, bool created)
            {
                if (created && _plain)
                {
                    Read(map, length, ref reader, unpublished: true);
                    return;
                }

                ReadRefill(map, length, ref reader);
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            private static void ReadRefill(TDictionary map, int length, ref Reader reader)
            {
                // A failed refill does not commit this cursor.
                Reader copy = reader;
                Refill(map, length, ref copy);
                reader = copy;
            }
        }

        /// <summary>Other mutable maps are cleared before filling, with each runtime keeping its own commit policy.</summary>
        internal readonly struct PublicDestination<TDictionary> : NinoMapDestination.IReader<TDictionary>
            where TDictionary : class, IDictionary<TKey, TValue>
        {
            public bool PublishBeforeFill => true;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public TDictionary Create(int length, ref Reader reader, out bool filled)
            {
                var map = BclDictionaries<TKey, TValue, TKeyFormatter, TValueFormatter>.TryCreate<TDictionary>(
                    length, ref reader);
                filled = map != null;
                return map ?? NinoActivator<TDictionary>.Create();
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Fill(TDictionary map, int length, ref Reader reader, bool created)
            {
                if (map.IsReadOnly)
                    NinoThrow.ReadOnlyCollection(map.GetType());
                // Factories may also return a populated map from a pool.
                if (map.Count != 0)
                {
                    if (NinoKind<TValueFormatter>.Strings && map is SortedList<TKey, TValue> list &&
                        BclDictionaries<TKey, TValue, TKeyFormatter, TValueFormatter>.TryRefillSortedList(list, length, ref reader))
                        return;

                    NinoRecycler.DiscardAll<KeyValuePair<TKey, TValue>,
                        KeyValuePairFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>>(map);
                    map.Clear();
                }

                if (BclDictionaries<TKey, TValue, TKeyFormatter, TValueFormatter>.TryRead(map, length, ref reader))
                    return;

                var adds = new NinoMapAdds<TKey, TValue, TDictionary>(map);
                NinoGather.ReadPairs<TKey, TValue, TKeyFormatter, TValueFormatter,
                    NinoMapAdds<TKey, TValue, TDictionary>>(ref adds, length, ref reader);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Dictionary<TKey, TValue> CreateWithCapacity(int capacity) =>
            NinoLimits.Untrusted
                ? NinoSeededHash.NewDictionary<TKey, TValue>(capacity)
                : new Dictionary<TKey, TValue>(capacity);
    }
}
