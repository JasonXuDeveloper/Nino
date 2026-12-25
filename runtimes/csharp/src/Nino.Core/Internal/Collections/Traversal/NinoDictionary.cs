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
#if NET8_0_OR_GREATER
    internal interface IRetainedKeys
    {
        bool Contains<T>(IEqualityComparer<T> comparer, ref T keys, T key);
    }

    internal readonly struct KeepOne : IRetainedKeys
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Contains<T>(IEqualityComparer<T> comparer, ref T keys, T key) => comparer.Equals(keys, key);
    }

    internal readonly struct KeepPair : IRetainedKeys
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Contains<T>(IEqualityComparer<T> comparer, ref T keys, T key) =>
            comparer.Equals(keys, key) || comparer.Equals(Unsafe.Add(ref keys, 1), key);
    }
#endif

    /// <summary>Acquires a map, fills it and publishes it at the point its adapter promises.</summary>
    internal static class NinoMapDestination
    {
        internal interface IReader<TMap> where TMap : class
        {
            bool PublishBeforeFill { get; }
            TMap Create(int length, ref Reader reader, out bool filled);
            void Fill(TMap map, int length, ref Reader reader, bool created);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void Read<TMap, TReader>(ref TMap value, int length, ref Reader reader, TReader target)
            where TMap : class
            where TReader : struct, IReader<TMap>
        {
            var map = value;
            if (map != null)
            {
                target.Fill(map, length, ref reader, created: false);
                return;
            }

            map = target.Create(length, ref reader, out bool filled);
            if (filled)
            {
                value = map;
                return;
            }

            if (target.PublishBeforeFill)
                value = map;
            target.Fill(map, length, ref reader, created: true);
            if (!target.PublishBeforeFill)
                value = map;
        }
    }

    /// <summary>Commits public map entries in wire order, using the destination's comparer.</summary>
    internal struct NinoMapAdds<TKey, TValue, TDictionary> : NinoGather.IPairTarget<TKey, TValue>
        where TDictionary : class, IDictionary<TKey, TValue>
    {
        private readonly TDictionary _map;
        private int _count;

        internal NinoMapAdds(TDictionary map)
        {
            _map = map;
            _count = 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Add(ReadOnlySpan<KeyValuePair<TKey, TValue>> chunk)
        {
            foreach (var pair in chunk)
                Add(pair.Key, pair.Value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Add(TKey key, TValue value)
        {
            NinoCollections.AddUnique(_map, key, value, _count);
            _count++;
        }
    }

    /// <summary>
    /// The top layer of <c>Dictionary&lt;TKey, TValue&gt;</c>, generic over the key and value types only: with value-type
    /// keys and values this is fully specialized code, whereas a dictionary type parameter (a reference type)
    /// would make every call shared generic code with run-time lookups. It reaches the entries, picks their element,
    /// then writes them, or fills them and links them, as a set's are (<see cref="NinoRuns.Write{T,TFormatter}(NinoRun,
    /// int, ref Writer)"/>, <see cref="NinoEntries{TEntry,TFormatter,TTable}"/>), or merges pairs one at a time into an
    /// existing dictionary, the only code that reads a pair's key and value apart. Its element is its entry for every
    /// key and value (#355): a storage element of the key and the value at their offsets in it
    /// (<see cref="NinoMapEntryFormatter{TKey,TValue,TKeyFormatter,TValueFormatter}"/>), a block where both are raw
    /// or blocks, which the block kernels move skipping the hash code and the link.
    /// </summary>
    internal static partial class NinoDictionary<TKey, TValue, TKeyFormatter, TValueFormatter>
        where TKeyFormatter : struct, INinoFormatter<TKey>
        where TValueFormatter : struct, INinoFormatter<TValue>
    {
        private static bool RawPairs
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => RawFormatter.Is<TKey, TKeyFormatter>() && RawFormatter.Is<TValue, TValueFormatter>();
        }

        /// <summary>The kind of the keys (<see cref="NinoKind"/>): a JIT-time constant.</summary>
        private static NinoElementKind KeyKind
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => NinoKind.Of<TKey, TKeyFormatter>();
        }

        /// <summary>The kind of the values (<see cref="NinoKind"/>): a JIT-time constant.</summary>
        private static NinoElementKind ValueKind
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => NinoKind.Of<TValue, TValueFormatter>();
        }

        /// <summary>
        /// The fewest bytes a pair takes, which the pair count is validated with: the key's and the value's
        /// (<see cref="NinoElements.MinWireSize{T,TFormatter}"/>; their sizes for raw ones). A JIT-time constant.
        /// </summary>
        public static int MinPairSize
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => NinoElements.MinSingleSize<TKey, TKeyFormatter>() +
                   NinoElements.MinSingleSize<TValue, TValueFormatter>();
        }

        private static int RawPairSize
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => Unsafe.SizeOf<TKey>() + Unsafe.SizeOf<TValue>();
        }

        /// <summary>
        /// The capacity to give a dictionary for <paramref name="length"/> pairs: the length, unless its entries would
        /// take far more memory than the data (<see cref="NinoElements.Heavy(int, int)"/>; large keys
        /// or values): then what fits the bound, and it grows as the pairs are added.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int Capacity(int length, int remaining) =>
            // A pair takes 2 bytes at least: entries of up to 32 bytes never are, without the field.
            Unsafe.SizeOf<KeyValuePair<TKey, TValue>>() + NinoElements.HashSlot > 2 * NinoElements.Amplification &&
            HeavyEntries
                ? NinoElements.Capacity(length, Unsafe.SizeOf<KeyValuePair<TKey, TValue>>() + NinoElements.HashSlot,
                    remaining)
                : length;

        /// <summary>
        /// Whether a dictionary's entries (<see cref="NinoElements.HashSlot"/> bytes beyond the pair), or the keys
        /// alone, are <see cref="NinoElements.Heavy(int, int)"/>: fields, which the JIT folds where it imports the
        /// test (a call's result it does not).
        /// </summary>
        private static readonly bool HeavyEntries = NinoElements.Heavy(
            Unsafe.SizeOf<KeyValuePair<TKey, TValue>>() + NinoElements.HashSlot, MinPairSize);

        private static readonly bool HeavyKeys = NinoElements.Heavy(Unsafe.SizeOf<TKey>(), MinPairSize);

        /// <summary>
        /// Whether a dropped pair has a key or a value to recycle (<see cref="NinoRecycler.MayRecycle{T,TFormatter}"/>
        /// of each, the items asked directly: in code shared over a class, the pair's formatter
        /// would be asked through lookups and an indirect call).
        /// </summary>
        private static bool PairsMayRecycle
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => (!typeof(TKey).IsValueType || !typeof(TValue).IsValueType ||
                    NinoKind<TKeyFormatter>.RecyclesItems || NinoKind<TValueFormatter>.RecyclesItems ||
                    NinoRecycler.ValueHandlersInUse) &&
                   (NinoRecycler.MayRecycle<TKey, TKeyFormatter>() || NinoRecycler.MayRecycle<TValue, TValueFormatter>());
        }

        private static readonly bool NullableValueRun = ValueKind == NinoElementKind.Slot ||
            NinoKind<TValueFormatter>.CursorItem && Nullable.GetUnderlyingType(typeof(TValue)) != null;

        /// <summary>
        /// Whether the pairs are moved by the string run kernels (<see cref="NinoItems.Pair{TA,TB,TFormatterA,
        /// TFormatterB}"/>): strings in either encoding with strings, raw values or blocks. A JIT-time constant.
        /// </summary>
        internal static bool CursorPairs
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => NinoItems.Pair<TKey, TValue, TKeyFormatter, TValueFormatter>();
        }
    }

    internal static class NinoDictionary
    {
        // A fresh string map can fill its private entries before linking the buckets.
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static int ReadNewGuardedPairs<TValue, TKeyFormatter, TValueFormatter>(ref Dictionary<string, TValue> value,
            int length, ref byte data, int available)
            where TKeyFormatter : struct, INinoFormatter<string>
            where TValueFormatter : struct, INinoFormatter<TValue>
        {
            int capacity = NinoDictionary<string, TValue, TKeyFormatter, TValueFormatter>.Capacity(length, available);
            var map = NinoDictionary<string, TValue, TKeyFormatter, TValueFormatter>.CreateWithCapacity(capacity);
            int read = 0;
            if (HashTables.CanFillNewStringMap(length, capacity))
            {
                read = ReadGuardedEntries<TValue, TKeyFormatter, TValueFormatter>(map, length, ref data, available);
                if (!HashTables.TryLinkStringMap(map, length))
                    map = RetryStringMap(map, length);
            }
            else if (length != 0)
            {
                if (NinoKind<TKeyFormatter>.IsString && NinoKind<TValueFormatter>.IsString)
                    read = NinoItems.ReadGuardedStrings(Unsafe.As<Dictionary<string, string>>(map), length,
                        ref data, available);
                else if (NinoKind<TKeyFormatter>.IsString &&
                         NinoKind.Of<TValue, TValueFormatter>() == NinoElementKind.Raw && NinoLayout<TValue>.CopiesAsIs)
                    read = NinoItems.ReadGuardedPairs<TValue, NinoStructItem<TValue>>(map, length, ref data, available);
                else
                {
                    var reader = new Reader(MemoryMarshal.CreateReadOnlySpan(ref data, available));
                    NinoDictionary<string, TValue, TKeyFormatter, TValueFormatter>.ReadPairs(map, length, ref reader,
                        walk: false);
                    read = available - reader.Remaining;
                }
            }
            value = map;
            return read;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int ReadGuardedEntries<TValue, TKeyFormatter, TValueFormatter>(Dictionary<string, TValue> map, int length,
            ref byte data, int available)
            where TKeyFormatter : struct, INinoFormatter<string>
            where TValueFormatter : struct, INinoFormatter<TValue>
        {
            var run = CollectionFields.Run(HashTables.Entries(map), length);
            if (NinoKind<TKeyFormatter>.IsString && NinoKind<TValueFormatter>.IsString && length > 16)
                return NinoItems.ReadStringEntries(in run, ref data, available);
            return NinoItems.Read<string, TValue, TKeyFormatter, TValueFormatter, NinoStringRuns.FreshEntries>(
                in run, CollectionFields.MapEntry<string, TValue>.KeyOffset,
                CollectionFields.MapEntry<string, TValue>.ValueOffset, ref data, available, default);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static int RefillGuardedPairs<TValue, TKeyFormatter, TValueFormatter>(Dictionary<string, TValue> map, int length,
            ref byte data, int available)
            where TKeyFormatter : struct, INinoFormatter<string>
            where TValueFormatter : struct, INinoFormatter<TValue>
        {
            try
            {
                int read = ReadGuardedEntries<TValue, TKeyFormatter, TValueFormatter>(map, length, ref data, available);
                if (!HashTables.TryLinkStringMap(map, length))
                    NinoThrow.HashFlood(map.GetType());
                return read;
            }
            catch
            {
                HashTables.Unlink(map);
                throw;
            }
        }

        // The entries are complete, but the buckets are only partially linked. Replay the pairs in
        // their original order into a new table so the runtime can randomize its string comparer.
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static Dictionary<string, TValue> RetryStringMap<TValue>(Dictionary<string, TValue> staged, int length)
        {
            var entries = HashTables.Entries(staged);
            var result = new Dictionary<string, TValue>(length);
            for (int i = 0; i < length; i++)
                MapTable<string, TValue>.AddChecked(result, entries[i].Key, entries[i].Value, walk: false);
            return result;
        }
    }
}
