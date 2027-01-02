using System.Collections.Generic;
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
        // String keys of a table that protects itself: a JIT-time constant.
        private static bool GuardsKeys
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => HashTables.GuardsStrings && NinoKind<TKeyFormatter>.Strings;
        }

        // One outlined entry for allocation and fill, and a short one for no pairs, which would enter the fill's frame
        // for nothing. Each returns the map instead of taking the slot's address: a rejected read leaves the caller's
        // slot untouched, and a local slot stays in a register.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int ReadNewCursor(ref Dictionary<TKey, TValue> dictionary, int length, ref byte data,
            int available)
        {
            if (length == 0)
            {
                dictionary = GuardsKeys
                    ? Unsafe.As<Dictionary<TKey, TValue>>(NinoDictionary.CreateEmptyGuarded<TValue, TValueFormatter>())
                    : CreateEmpty();
                return 0;
            }
            int read;
            if (!GuardsKeys)
                dictionary = ReadNewCursorEntries(length, ref data, available, out read);
            else
                dictionary = Unsafe.As<Dictionary<TKey, TValue>>(NinoKind<TKeyFormatter>.IsString
                    ? NinoDictionary.ReadNewGuardedPairs<TValue, StringFormatter, TValueFormatter>(
                        length, ref data, available, out read)
                    : NinoDictionary.ReadNewGuardedPairs<TValue, Utf8StringFormatter, TValueFormatter>(
                        length, ref data, available, out read));
            return read;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static Dictionary<TKey, TValue> CreateEmpty() => CreateWithCapacity(0);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static Dictionary<TKey, TValue> ReadNewCursorEntries(int length, ref byte data, int available,
            out int read)
        {
            int capacity = Capacity(length, available);
            var created = CreateWithCapacity(capacity);
            // Create gave the new table the default comparer and reserved every entry on this path.
            // A seeded comparer or clamped capacity still needs the instance check.
            read = CanFill(created, length, capacity == length)
                ? FillAndLinkCursorEntries(created, length, ref data, available)
                : AddCursorEntries(created, length, ref data, available);
            return created;
        }

        /// <summary>
        /// Reads <paramref name="length"/> pairs holding strings (not 0, <see cref="CursorPairs"/>) into
        /// <paramref name="dictionary"/>, emptied, from the data at <paramref name="data"/>
        /// (<paramref name="end"/> bytes). Returns the bytes read. Keep the fill and add dispatch on this closed
        /// dictionary type so a reference-type argument does not require a generic method lookup for each step.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int ReadCursor(Dictionary<TKey, TValue> dictionary, int length, ref byte data, int end)
        {
            if (GuardsKeys)
            {
                var map = Unsafe.As<Dictionary<string, TValue>>(dictionary);
                if (HashTables.CanRefillStringMap(map, length))
                    return NinoKind<TKeyFormatter>.IsString
                        ? NinoDictionary.RefillGuardedPairs<TValue, StringFormatter, TValueFormatter>(
                            map, length, ref data, end)
                        : NinoDictionary.RefillGuardedPairs<TValue, Utf8StringFormatter, TValueFormatter>(
                            map, length, ref data, end);
            }
            else if (HashTables.CanInsert(dictionary, length))
                return FillExistingCursorEntries(dictionary, length, ref data, end);
            return AddCursorEntries(dictionary, length, ref data, end);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool CanFill(Dictionary<TKey, TValue> dictionary, int length, bool sizedForAll)
        {
            if (!sizedForAll || NinoLimits.Untrusted)
                return HashTables.CanInsert(dictionary, length);

            // The plan only needs to know whether the value holds references. A closed plan
            // saves a generic static lookup for every map of a reference type.
            return typeof(TValue).IsValueType
                ? HashTables.Plan<TKey, TValue>.Inserts
                : HashTables.Plan<TKey, object>.Inserts;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int FillExistingCursorEntries(Dictionary<TKey, TValue> dictionary, int length, ref byte data,
            int end)
        {
            using var fill = new NinoFill<MapTable<TKey, TValue>>(new MapTable<TKey, TValue>(dictionary));
            int read = FillAndLinkCursorEntries(dictionary, length, ref data, end);
            fill.Keep();
            return read;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int FillAndLinkCursorEntries(Dictionary<TKey, TValue> dictionary, int length, ref byte data,
            int end)
        {
            int read;
            if (NinoKind<TValueFormatter>.Strings)
            {
                // The formatter binding proves the value type. A value-type key then has no shared-class argument in
                // the run or link kernel either.
                var map = Unsafe.As<Dictionary<TKey, string>>(dictionary);
                read = NinoKind<TValueFormatter>.IsString
                    ? NinoDictionary<TKey, string, TKeyFormatter, StringFormatter>.ReadCursorEntries(
                        map, length, ref data, end)
                    : NinoDictionary<TKey, string, TKeyFormatter, Utf8StringFormatter>.ReadCursorEntries(
                        map, length, ref data, end);
                HashTables.Link(map, length);
                return read;
            }

            read = ReadCursorEntries(dictionary, length, ref data, end);
            HashTables.Link(dictionary, length);
            return read;
        }

        // Build the run here so the decoder sees a constant stride and offsets, without the
        // allocation, link or refill cleanup sharing registers with the cursor.
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static int ReadCursorEntries(Dictionary<TKey, TValue> dictionary, int length, ref byte data, int end)
        {
            var run = CollectionFields.Run(HashTables.Entries(dictionary), length);
            return NinoItems.Read<TKey, TValue, TKeyFormatter, TValueFormatter, NinoItemRuns.FreshEntries>(
                in run, KeyOffset, ValueOffset, ref data, end, default);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static int AddCursorEntries(Dictionary<TKey, TValue> dictionary, int length, ref byte data, int end)
        {
            // Keys the dictionary guards itself, beside a string or a raw value, stay in the cursor.
            if (HashTables.GuardsStrings && NinoKind<TKeyFormatter>.IsString)
            {
                if (NinoKind<TValueFormatter>.IsString)
                    return NinoItems.ReadGuardedPairs<string, StringFormatter>(
                        Unsafe.As<Dictionary<string, string>>(dictionary), length, ref data, end);
                if (ValueKind == NinoElementKind.Raw && NinoLayout<TValue>.CopiesAsIs)
                    return NinoItems.ReadGuardedPairs<TValue, NinoStructItem<TValue>>(
                        Unsafe.As<Dictionary<string, TValue>>(dictionary), length, ref data, end);
            }

            // Cursor pairs already read from this bounded, context-free window.
            var reader = new Reader(MemoryMarshal.CreateReadOnlySpan(ref data, end));
            ReadPairs(dictionary, length, ref reader);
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
