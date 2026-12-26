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
            {
#if NET8_0_OR_GREATER
                // Flat pairs (FormatterTraits.Flat) hand on a copy: a body reads them through a local reader, which any
                // call that takes its address keeps on the stack, even one that never runs. Written out, as the JIT
                // folds a property's test only after it has looked for such calls.
                if (typeof(INinoRawFormatter).IsAssignableFrom(typeof(TKeyFormatter)) &&
                    (typeof(INinoRawFormatter).IsAssignableFrom(typeof(TValueFormatter)) ||
                     typeof(TValueFormatter) == typeof(StringFormatter) ||
                     typeof(TValueFormatter) == typeof(Utf8StringFormatter)))
                {
                    Reader copy = default;
                    reader.CopyTo(ref copy);
                    ReadFormattedEntries(dictionary, length, ref copy, unpublished);
                    copy.CopyTo(ref reader);
                    return;
                }
#endif
                ReadFormattedEntries(dictionary, length, ref reader, unpublished);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ReadFormattedEntries(Dictionary<TKey, TValue> dictionary, int length, ref Reader reader,
            bool unpublished)
        {
            var table = new MapTable<TKey, TValue>(dictionary);
            bool guarded = HashTables.GuardsStringMaps && typeof(TKey) == typeof(string);
            if (!guarded && CanFill(table, length, unpublished && Capacity(length, reader.Remaining) == length))
            {
                if (unpublished)
                {
                    // A sealed item can use the cursor directly. Commit it only after linking succeeds.
                    if (NinoKind<TValueFormatter>.SealedRunItem && NinoCursor.Item<TKey, TKeyFormatter>() &&
                        reader.Depth < NinoDepth.Inline)
                    {
                        var run = CollectionFields.Run(HashTables.Entries(dictionary), length);
                        int read = NinoItems.ReadFreshSealedValue<TKey, TKeyFormatter, TValueFormatter>(
                            in run, KeyOffset, ValueOffset, ref reader.Peek(), reader.Remaining);
                        table.Link(length);
                        reader.UnsafeAdvance(read);
                        return;
                    }

                    Reader local = reader;
                    ReadEntries(table, length, ref local);
                    table.Link(length);
                    reader = local;
                }
                else
                    NinoEntries<CollectionFields.MapEntry<TKey, TValue>, NinoMapEntryFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>, MapTable<TKey, TValue>>
                        .ReadEach(table, length, ref reader, canFill: true);
                return;
            }

            ReadPairs(dictionary, length, ref reader, !guarded && table.Walks);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ReadEntries(MapTable<TKey, TValue> table, int length, ref Reader reader)
        {
            // Plain pairs can bind both formatters here. Going through the shared entry formatter
            // costs a generic method lookup and indirect call for every pair holding a class.
            if (typeof(TKey).IsValueType && !typeof(TValue).IsValueType &&
                !NinoKind<TKeyFormatter>.Flat && !NinoKind<TValueFormatter>.Flat &&
                !NinoKind<TValueFormatter>.ReadRuns && default(TKey) is not null)
            {
                var run = table.Run(length);
                NinoItems.ReadMixedItems<TKey, TValue, TKeyFormatter, TValueFormatter>(
                    in run, KeyOffset, ValueOffset, ref reader);
                return;
            }

            NinoEntries<CollectionFields.MapEntry<TKey, TValue>, NinoMapEntryFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>, MapTable<TKey, TValue>>
                .ReadRun(table, length, ref reader);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void ReadPairs(Dictionary<TKey, TValue> dictionary, int length, ref Reader reader, bool walk)
        {
            Reader local = reader;
            for (int i = 0; i < length; i++)
            {
                TKey key = default;
                TValue value = default;
                default(TKeyFormatter).Deserialize(ref local, ref key);
                default(TValueFormatter).Deserialize(ref local, ref value);
                MapTable<TKey, TValue>.AddChecked(dictionary, key, value, walk);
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
                // The key's kind first: other maps drop the call before it can keep a local reader on the stack (Read).
                if (!typeof(TKey).IsValueType && _plain && !CursorPairs && NinoKind<TKeyFormatter>.Strings &&
                    HashTables.GuardsStringMaps)
                {
                    filled = true;
                    return Unsafe.As<TDictionary>(ReadNewStringValues(length, ref reader));
                }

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

                // A failed refill does not commit its cursor, and the caller's reader keeps its address (Read).
                Reader copy = default;
                reader.CopyTo(ref copy);
                ReadRefill(map, length, ref copy);
                copy.CopyTo(ref reader);
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            private static void ReadRefill(TDictionary map, int length, ref Reader reader) =>
                Refill(map, length, ref reader);
        }

        // A value that needs the reader (including nested objects) must retain the caller's context.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static Dictionary<TKey, TValue> ReadNewStringValues(int length, ref Reader reader)
        {
            int capacity = Capacity(length, reader.Remaining);
            var map = CreateWithCapacity(capacity);
            if (!HashTables.CanFillNewStringMap(length, capacity))
            {
                Read(map, length, ref reader, unpublished: true);
                return map;
            }

            Reader local = reader;
            NinoEntries<CollectionFields.MapEntry<TKey, TValue>, NinoMapEntryFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>, MapTable<TKey, TValue>>
                .ReadRun(new MapTable<TKey, TValue>(map), length, ref local);
            var strings = Unsafe.As<Dictionary<string, TValue>>(map);
            if (!HashTables.TryLinkStringMap(strings, length))
                map = Unsafe.As<Dictionary<TKey, TValue>>(NinoDictionary.RetryStringMap(strings, length));
            reader = local;
            return map;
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
        internal static Dictionary<TKey, TValue> CreateWithCapacity(int capacity)
        {
            if (NinoLimits.Untrusted)
                return NinoSeededHash.NewDictionary<TKey, TValue>(capacity);
            if (NinoKind<TKeyFormatter>.Strings)
                return new Dictionary<TKey, TValue>(capacity, Unsafe.As<IEqualityComparer<TKey>>(HashTables.GuardedMapComparer));
            return new Dictionary<TKey, TValue>(capacity);
        }
    }
}
