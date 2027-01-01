using System.Collections.Generic;
using System.Runtime.CompilerServices;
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
        /// only after success. A new one of <see cref="CursorPairs"/> is <see cref="ReadNewCursor"/>'s.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Read(Dictionary<TKey, TValue> dictionary, int length, ref Reader reader,
            bool unpublished = false)
        {
            // Pairs holding strings: the item loops, the data and the bytes left to the call. Asked behind the
            // intrinsic: entries without references are blocks or values of their own, which read no field of the kind.
            if (CursorPairs)
            {
                if (length != 0)
                    reader.UnsafeAdvance(ReadCursor(dictionary, length, ref reader.Peek(), reader.Remaining));
                return;
            }

            if (NinoEntries<CollectionFields.MapEntry<TKey, TValue>, NinoMapEntryFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>, MapTable<TKey, TValue>>.Blocks)
                NinoEntries<CollectionFields.MapEntry<TKey, TValue>, NinoMapEntryFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>, MapTable<TKey, TValue>>
                    .ReadBlock(new MapTable<TKey, TValue>(dictionary), length, ref reader, unpublished);
            else if (length != 0)
            {
#if NET8_0_OR_GREATER
                // Pairs of raw values and strings hand on a copy: their caller reads them through a local reader, which
                // any call that takes its address keeps on the stack, even one that never runs (CursorPairs returned
                // above). Raw keys, which a flat body reads (FormatterTraits.Flat), have their tests written out: .NET 8
                // folds a property's only after it has looked for such calls. String keys ask the property: in code
                // shared over a class each test written out adds to the unoptimized frame of every nested map.
                if (typeof(INinoRawFormatter).IsAssignableFrom(typeof(TKeyFormatter)) &&
                        (typeof(INinoRawFormatter).IsAssignableFrom(typeof(TValueFormatter)) ||
                         typeof(TValueFormatter) == typeof(StringFormatter) ||
                         typeof(TValueFormatter) == typeof(Utf8StringFormatter)) ||
                    !typeof(TKey).IsValueType &&
                        NinoKind<TKeyFormatter>.RawOrStrings && NinoKind<TValueFormatter>.RawOrStrings)
                {
                    Reader copy = default;
                    reader.CopyTo(ref copy);
                    ReadFormattedEntries(dictionary, length, ref copy, unpublished);
                    copy.CopyTo(ref reader);
                    return;
                }
#endif
                if (unpublished && (RuntimeHelpers.IsReferenceOrContainsReferences<TValue>() &&
                    NinoItems.ReadLoop<TKey, TKeyFormatter, TValueFormatter>(KeyOffset, ValueOffset) ||
                    RuntimeHelpers.IsReferenceOrContainsReferences<TKey>() && length >= NinoItems.MinShiftedRead &&
                    NinoItems.ReadLoop<TValue, TValueFormatter, TKeyFormatter>(ValueOffset, KeyOffset)))
                    ReadKeyedEntries(dictionary, length, ref reader);
                else
                    ReadFormattedEntries(dictionary, length, ref reader, unpublished);
            }
        }

        // A new map's entries by the values' own loop, called from here: the entry formatter and the runs between look
        // that loop up again in code shared over a class, four calls in front of a map of one pair.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ReadKeyedEntries(Dictionary<TKey, TValue> dictionary, int length, ref Reader reader)
        {
            if (!CanFill(dictionary, length, Capacity(length, reader.Remaining) == length))
            {
                ReadPairs(dictionary, length, ref reader);
                return;
            }

            var run = CollectionFields.Run(HashTables.Entries(dictionary), length);
            if (NinoItems.ReadLoop<TKey, TKeyFormatter, TValueFormatter>(KeyOffset, ValueOffset))
                NinoItems.ReadRunLoop<TKey, TKeyFormatter, TValueFormatter>(run, KeyOffset, ValueOffset, ref reader);
            else
                NinoItems.ReadShifted<TKey, TValue, TKeyFormatter, TValueFormatter>(run, KeyOffset, ValueOffset, ref reader);
            HashTables.Link(dictionary, length);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ReadFormattedEntries(Dictionary<TKey, TValue> dictionary, int length, ref Reader reader,
            bool unpublished)
        {
            if (!CanFill(dictionary, length, unpublished && Capacity(length, reader.Remaining) == length))
            {
                ReadPairs(dictionary, length, ref reader);
                return;
            }

            var table = new MapTable<TKey, TValue>(dictionary);
            if (!unpublished)
            {
                NinoEntries<CollectionFields.MapEntry<TKey, TValue>, NinoMapEntryFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>, MapTable<TKey, TValue>>
                    .ReadEach(table, length, ref reader, canFill: true);
                return;
            }

            var run = table.Run(length);
            // A sealed item can use the cursor directly. Commit it only after linking succeeds.
            if (NinoKind<TValueFormatter>.SealedRunItem && NinoCursor.Item<TKey, TKeyFormatter>() &&
                reader.Depth < NinoDepth.Inline)
            {
                int read = NinoItems.ReadFreshSealedValue<TKey, TKeyFormatter, TValueFormatter>(
                    in run, KeyOffset, ValueOffset, ref reader.Peek(), reader.Remaining);
                table.Link(length);
                reader.UnsafeAdvance(read);
                return;
            }

            // Pairs whose entry formatter has no loop of its own can bind both formatters here. Going through that
            // formatter costs a generic method lookup and indirect call for every pair holding a class.
            if (typeof(TKey).IsValueType && !typeof(TValue).IsValueType &&
                !NinoMapEntryFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>.KeyedRead &&
                !NinoMapEntryFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>.Mixed)
            {
                // Its own local, whose position stays in registers: the other branch passes its reader's address.
                Reader items = reader;
                NinoItems.ReadMixedItems<TKey, TValue, TKeyFormatter, TValueFormatter>(
                    in run, KeyOffset, ValueOffset, ref items);
                table.Link(length);
                reader = items;
                return;
            }

            Reader local = reader;
            NinoEntries<CollectionFields.MapEntry<TKey, TValue>, NinoMapEntryFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>, MapTable<TKey, TValue>>
                .ReadRun(in run, ref local);
            table.Link(length);
            reader = local;
        }

        // Adds the pairs one at a time. A loop beside NinoEntries' AddEach because it binds both formatters: the shared
        // entry formatter took a lookup and a call per pair where the key or value is a class (untrusted reads: 3 to
        // 10 % more instructions on .NET 8, 8 to 16 % on .NET 10, Arm64).
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ReadPairs(Dictionary<TKey, TValue> dictionary, int length, ref Reader reader)
        {
            bool walk = HashTables.Plan<TKey, TValue>.Walks;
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
                // The kinds of the key and the value first: other maps drop the call before it can keep a local reader
                // on the stack (Read). Raw values and strings beside a string are CursorPairs.
                if (!typeof(TKey).IsValueType &&
#if NET8_0_OR_GREATER
                    !NinoKind<TValueFormatter>.RawOrStrings &&
#endif
                    _plain && !CursorPairs && NinoKind<TKeyFormatter>.Strings && HashTables.GuardsStrings)
                {
                    filled = true;
                    return Unsafe.As<TDictionary>(ReadNewStringValues(length, ref reader));
                }

                filled = false;
                return _plain
                    ? Unsafe.As<TDictionary>(CreateWithCapacity(Capacity(length, reader.Remaining)))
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
                ReadPairs(map, length, ref reader);
                return map;
            }

            Reader local = reader;
            NinoEntries<CollectionFields.MapEntry<TKey, TValue>, NinoMapEntryFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>, MapTable<TKey, TValue>>
                .ReadRun(CollectionFields.Run(HashTables.Entries(map), length), ref local);
            HashTables.LinkStringMap(Unsafe.As<Dictionary<string, TValue>>(map), length);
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

                NinoCollections.AddPairs<TKey, TValue, KeyValuePairFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>>(
                    map, length, ref reader);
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
