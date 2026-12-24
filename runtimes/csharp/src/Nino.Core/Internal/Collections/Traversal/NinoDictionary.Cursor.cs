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
            if (NinoKind<TKeyFormatter>.IsString && NinoKind<TValueFormatter>.IsString && HashTables.GuardsStringMaps)
                return NinoDictionary.ReadNewGuardedStrings(ref Unsafe.As<Dictionary<TKey, TValue>, Dictionary<string, string>>(
                    ref dictionary), length, ref data, available);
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
                return AddCursorEntries(table, length, ref data, end, insert: false, walk: false);
            bool insert = table.CanInsert(length);
            return NinoEntries.ShouldFill(insert, length)
                ? FillExistingCursorEntries(table, length, ref data, end)
                : AddCursorEntries(table, length, ref data, end, insert, table.Walks);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int ReadFreshCursorEntries(Dictionary<TKey, TValue> dictionary, int length, ref byte data,
            int end, bool sizedForAll)
        {
            var table = new MapTable<TKey, TValue>(dictionary);
            if (NinoKind<TKeyFormatter>.Strings && HashTables.GuardsStringMaps)
                return AddCursorEntries(table, length, ref data, end, insert: false, walk: false);

            // Create gave the new table the default comparer and reserved every entry on this path.
            // A seeded comparer or clamped capacity still needs the instance check.
            bool insert = sizedForAll && !NinoLimits.Untrusted
                ? FreshCursorTableInserts
                : table.CanInsert(length);
            if (NinoEntries.ShouldFill(insert, length))
                return FillAndLinkCursorEntries(table, length, ref data, end);

            return AddFreshCursorEntries(table, length, ref data, end, insert);
        }

        private static bool FreshCursorTableInserts
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => NinoKind<TValueFormatter>.Strings
                ? HashTables.Plan<TKey, string>.Inserts
                : HashTables.Plan<TKey, TValue>.Inserts;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int AddFreshCursorEntries(MapTable<TKey, TValue> table, int length, ref byte data, int end,
            bool insert) =>
            AddCursorEntries(table, length, ref data, end, insert, table.Walks);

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

            var run = table.Run(length);
            int read = NinoItems.Read<TKey, TValue, TKeyFormatter, TValueFormatter, NinoStringRuns.FreshEntries>(
                in run, KeyOffset, ValueOffset, ref data, end, default);
            table.Link(length);
            return read;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int FillAndLinkStringValues(Dictionary<TKey, TValue> dictionary, int length, ref byte data,
            int end, bool utf8)
        {
            var table = new MapTable<TKey, string>(Unsafe.As<Dictionary<TKey, string>>(dictionary));
            var run = table.Run(length);
            int keyOffset = CollectionFields.MapEntry<TKey, string>.KeyOffset;
            int valueOffset = CollectionFields.MapEntry<TKey, string>.ValueOffset;
            int read = utf8
                ? NinoItems.Read<TKey, string, TKeyFormatter, Utf8StringFormatter, NinoStringRuns.FreshEntries>(
                    in run, keyOffset, valueOffset, ref data, end, default)
                : NinoItems.Read<TKey, string, TKeyFormatter, StringFormatter, NinoStringRuns.FreshEntries>(
                    in run, keyOffset, valueOffset, ref data, end, default);
            table.Link(length);
            return read;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int AddCursorEntries(MapTable<TKey, TValue> table, int length, ref byte data, int end,
            bool insert, bool walk)
        {
            var dictionary = table.Dictionary;
            if (!insert && !walk && NinoKind<TKeyFormatter>.IsString && NinoKind<TValueFormatter>.IsString)
                return NinoItems.ReadGuardedStrings(Unsafe.As<Dictionary<string, string>>(dictionary), length,
                    ref data, end);

            // Cursor pairs already read from this bounded, context-free window.
            var reader = new Reader(MemoryMarshal.CreateReadOnlySpan(ref data, end));
            ReadPairs(dictionary, length, ref reader, insert, walk);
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
