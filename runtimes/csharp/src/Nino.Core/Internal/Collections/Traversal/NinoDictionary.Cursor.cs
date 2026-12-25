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
        // One outlined entry for allocation and fill. A rejected read leaves the caller's slot untouched.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int ReadNewCursor(ref Dictionary<TKey, TValue> dictionary, int length, ref byte data,
            int available)
        {
            if (HashTables.GuardsStringMaps && NinoKind<TKeyFormatter>.Strings)
            {
                ref var map = ref Unsafe.As<Dictionary<TKey, TValue>, Dictionary<string, TValue>>(ref dictionary);
                return NinoKind<TKeyFormatter>.IsString
                    ? NinoDictionary.ReadNewGuardedPairs<TValue, StringFormatter, TValueFormatter>(
                        ref map, length, ref data, available)
                    : NinoDictionary.ReadNewGuardedPairs<TValue, Utf8StringFormatter, TValueFormatter>(
                        ref map, length, ref data, available);
            }
            return ReadNewCursorEntries(ref dictionary, length, ref data, available);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int ReadNewCursorEntries(ref Dictionary<TKey, TValue> dictionary, int length, ref byte data,
            int available)
        {
            int capacity = Capacity(length, available);
            var created = CreateWithCapacity(capacity);
            int read = length == 0 ? 0 : ReadFreshCursorEntries(created, length, ref data, available, capacity == length);
            dictionary = created;
            return read;
        }

        /// <summary>
        /// Reads <paramref name="length"/> pairs holding strings (not 0, <see cref="CursorPairs"/>) into
        /// <paramref name="dictionary"/>, new or emptied, from the data at <paramref name="data"/>
        /// (<paramref name="end"/> bytes). Returns the bytes read. Keep the fill and add dispatch on this closed
        /// dictionary type so a reference-type argument does not require a generic method lookup for each step.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int ReadCursor(Dictionary<TKey, TValue> dictionary, int length, ref byte data, int end,
            bool unpublished) =>
            unpublished
                ? ReadFreshCursorEntries(dictionary, length, ref data, end, Capacity(length, end) == length)
                : ReadExistingCursorEntries(dictionary, length, ref data, end);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int ReadExistingCursorEntries(Dictionary<TKey, TValue> dictionary, int length, ref byte data,
            int end)
        {
            var table = new MapTable<TKey, TValue>(dictionary);
            if (NinoKind<TKeyFormatter>.Strings && HashTables.GuardsStringMaps)
            {
                var map = Unsafe.As<Dictionary<string, TValue>>(dictionary);
                if (HashTables.CanRefillStringMap(map, length))
                    return NinoKind<TKeyFormatter>.IsString
                        ? NinoDictionary.RefillGuardedPairs<TValue, StringFormatter, TValueFormatter>(
                            map, length, ref data, end)
                        : NinoDictionary.RefillGuardedPairs<TValue, Utf8StringFormatter, TValueFormatter>(
                            map, length, ref data, end);
                return AddCursorEntries(table, length, ref data, end, walk: false);
            }
            return table.CanInsert(length)
                ? FillExistingCursorEntries(table, length, ref data, end)
                : AddCursorEntries(table, length, ref data, end, table.Walks);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int ReadFreshCursorEntries(Dictionary<TKey, TValue> dictionary, int length, ref byte data,
            int end, bool sizedForAll)
        {
            var table = new MapTable<TKey, TValue>(dictionary);
            if (NinoKind<TKeyFormatter>.Strings && HashTables.GuardsStringMaps)
                return AddCursorEntries(table, length, ref data, end, walk: false);

            // Create gave the new table the default comparer and reserved every entry on this path.
            // A seeded comparer or clamped capacity still needs the instance check.
            return CanFill(table, length, sizedForAll)
                ? FillAndLinkCursorEntries(table, length, ref data, end)
                : AddCursorEntries(table, length, ref data, end, table.Walks);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool CanFill(MapTable<TKey, TValue> table, int length, bool sizedForAll)
        {
            if (!sizedForAll || NinoLimits.Untrusted)
                return table.CanInsert(length);

            // The plan only needs to know whether the value holds references. A closed plan
            // saves a generic static lookup for every map of a reference type.
            return typeof(TValue).IsValueType
                ? HashTables.Plan<TKey, TValue>.Inserts
                : HashTables.Plan<TKey, object>.Inserts;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int FillExistingCursorEntries(MapTable<TKey, TValue> table, int length, ref byte data, int end)
        {
            try
            {
                return FillAndLinkCursorEntries(table, length, ref data, end);
            }
            catch
            {
                table.Unlink();
                throw;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int FillAndLinkCursorEntries(MapTable<TKey, TValue> table, int length, ref byte data, int end)
        {
            // The formatter binding proves the value type. A value-type key then has no shared-class argument in
            // the run or link kernel either.
            if (typeof(TValueFormatter) == typeof(StringFormatter))
                return FillAndLinkStringValues(table.Dictionary, length, ref data, end, utf8: false);
            if (typeof(TValueFormatter) == typeof(Utf8StringFormatter))
                return FillAndLinkStringValues(table.Dictionary, length, ref data, end, utf8: true);

            int read = ReadCursorEntries(table.Dictionary, length, ref data, end);
            table.Link(length);
            return read;
        }

        // Build the run here so the decoder sees a constant stride and offsets, without the
        // allocation, link or refill cleanup sharing registers with the cursor.
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static int ReadCursorEntries(Dictionary<TKey, TValue> dictionary, int length, ref byte data, int end)
        {
            var run = CollectionFields.Run(HashTables.Entries(dictionary), length);
            return NinoItems.Read<TKey, TValue, TKeyFormatter, TValueFormatter, NinoStringRuns.FreshEntries>(
                in run, KeyOffset, ValueOffset, ref data, end, default);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int FillAndLinkStringValues(Dictionary<TKey, TValue> dictionary, int length, ref byte data,
            int end, bool utf8)
        {
            var map = Unsafe.As<Dictionary<TKey, string>>(dictionary);
            int read = utf8
                ? NinoDictionary<TKey, string, TKeyFormatter, Utf8StringFormatter>.ReadCursorEntries(
                    map, length, ref data, end)
                : NinoDictionary<TKey, string, TKeyFormatter, StringFormatter>.ReadCursorEntries(
                    map, length, ref data, end);
            HashTables.Link(map, length);
            return read;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int AddCursorEntries(MapTable<TKey, TValue> table, int length, ref byte data, int end,
            bool walk)
        {
            var dictionary = table.Dictionary;
            if (!walk && NinoKind<TKeyFormatter>.IsString && NinoKind<TValueFormatter>.IsString)
                return NinoItems.ReadGuardedStrings(Unsafe.As<Dictionary<string, string>>(dictionary), length,
                    ref data, end);

            // Cursor pairs already read from this bounded, context-free window.
            var reader = new Reader(MemoryMarshal.CreateReadOnlySpan(ref data, end));
            ReadPairs(dictionary, length, ref reader, walk);
            return end - reader.Remaining;
        }

        private static int KeyOffset
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => CollectionFields.MapEntry<TKey, TValue>.KeyOffset;
        }

        private static int ValueOffset
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => CollectionFields.MapEntry<TKey, TValue>.ValueOffset;
        }
    }
}
