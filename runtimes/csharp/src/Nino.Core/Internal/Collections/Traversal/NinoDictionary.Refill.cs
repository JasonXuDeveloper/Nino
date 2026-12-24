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
        /// <summary>Recycles and clears an existing dictionary before it is refilled with <paramref name="length"/>
        /// pairs.</summary>
        public static void Reset(Dictionary<TKey, TValue> dictionary, int length, int remaining)
        {
            if (dictionary.Count != 0 && PairsMayRecycle)
                NinoRecycler.DiscardAll<KeyValuePair<TKey, TValue>, KeyValuePairFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>>(dictionary);
            dictionary.Clear();
            dictionary.EnsureCapacity(Capacity(length, remaining));
        }

        /// <summary>
        /// Refills an existing dictionary with <paramref name="length"/> pairs. When the incoming keys match the
        /// existing slots in order, eligible raw values can be updated in place. Other raw pairs are cleared and
        /// rewritten. The general path merges by key and removes missing keys, recycling their values.
        /// </summary>
        public static void Refill(Dictionary<TKey, TValue> dictionary, int length, ref Reader reader)
        {
            int before = dictionary.Count;
            // Exclude impossible shapes before reading the generic statics in reference-type shared code.
            bool rawValue = !RuntimeHelpers.IsReferenceOrContainsReferences<TValue>() && ValueKind == NinoElementKind.Raw;
            bool rawPair = rawValue && !RuntimeHelpers.IsReferenceOrContainsReferences<TKey>() && KeyKind == NinoElementKind.Raw;
            if (rawPair && length == before &&
                length > 0 && length <= RawOverwriteBytes / RawPairSize && TryOverwriteRawValues(dictionary, length, ref reader))
                return;

            if (rawValue && NinoKind<TKeyFormatter>.IsString &&
                length == before && length > 0 && TryRefillOrderedStringKeys(dictionary, length, ref reader))
                return;

            // The capacity check keeps a heavy key run from renting too much memory.
            if (before == 0 || rawPair ||
                Unsafe.SizeOf<TKey>() > 2 * NinoElements.Amplification && HeavyKeys &&
                !NinoElements.Fits(length, Unsafe.SizeOf<TKey>(), reader.Remaining))
            {
                TryResetAndRead(dictionary, length, ref reader, checkComparer: false);
                return;
            }

            if (typeof(TValue).IsValueType && !RuntimeHelpers.IsReferenceOrContainsReferences<TKey>() &&
                KeyKind == NinoElementKind.Raw && NullableValueRun &&
                TryResetAndRead(dictionary, length, ref reader, checkComparer: true))
                return;

#if NET8_0_OR_GREATER
            // Small merges use a bounded, GC-tracked local for their keys. Larger keys or runs rent as before.
            if (length <= ShortKeyCount && Unsafe.SizeOf<TKey>() <= 16)
            {
                ShortKeys keys = default;
                RefillEntries(dictionary, before, length, keys, ref reader);
                return;
            }
#endif
            var seen = System.Buffers.ArrayPool<TKey>.Shared.Rent(length);
            try
            {
                RefillEntries(dictionary, before, length, seen, ref reader);
            }
            finally
            {
                NinoCollections.ReturnRented(seen);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool TryResetAndRead(Dictionary<TKey, TValue> dictionary, int length, ref Reader reader,
            bool checkComparer)
        {
            if (checkComparer && (!ReferenceEquals(dictionary.Comparer, EqualityComparer<TKey>.Default) || PairsMayRecycle))
                return false;

            Reset(dictionary, length, reader.Remaining);
            Read(dictionary, length, ref reader);
            return true;
        }

        // Fixed-size raw values can be replayed by the normal merge if a later key does not match.
        // A matching key comes from the existing table, so this path does not insert duplicates or change buckets.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool TryRefillOrderedStringKeys(Dictionary<TKey, TValue> dictionary, int count, ref Reader reader)
        {
            // Matching keys never visit or extend a bucket. A mismatch goes through the ordinary
            // merge, which checks the bucket when it inserts a key.
            if (PairsMayRecycle ||
                !ReferenceEquals(dictionary.Comparer, EqualityComparer<TKey>.Default) ||
                !CollectionFields.Run(dictionary, count, out var run) || run.InUse != NinoRun.AllInUse)
                return false;

            if (!NinoStringRuns.TryReadInPlace(run, default(OrderedMergeCursor), ref reader.Peek(),
                    reader.Remaining, out int read))
                return false;

            reader.UnsafeAdvance(read);
            return true;
        }

        private readonly struct OrderedMergeCursor : INinoItem
        {
            public bool Leaves => true;
            public int RequiredWriteSpace => throw new NotSupportedException();
            public long MaxSize(ref byte item) => throw new NotSupportedException();
            public int WriteAt(ref byte destination, int available, ref byte item) => throw new NotSupportedException();

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public int ReadAt(ref byte source, int available, ref byte item, bool fresh)
            {
                ref var entry = ref Unsafe.As<byte, CollectionFields.MapEntry<TKey, TValue>>(ref item);
                // The formatter gate proves this is a string. Compare without allocating a new key.
                string key = Unsafe.As<TKey, string>(ref entry.Key);
                if (!NinoStrings.TryReuseShortLatin1(ref source, available, ref key, out int keySize))
                    return NinoFlatRuns.Left;
                return keySize + NinoCursor.ReadAt<TValue, TValueFormatter>(
                    ref Unsafe.Add(ref source, keySize), available - keySize, ref entry.Value);
            }
        }

        private const int RawOverwriteBytes = 1024;

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool TryOverwriteRawValues(Dictionary<TKey, TValue> dictionary, int count, ref Reader reader)
        {
            // Only built-in scalar equality: a user-defined key may compute its hash from mutable state.
            if ((!typeof(TKey).IsPrimitive && !typeof(TKey).IsEnum) || count - 1 > NinoLimits.MaxHashCollisions)
                return false;
            int keySize = Unsafe.SizeOf<TKey>();
            long bytes = (long)count * ((long)keySize + Unsafe.SizeOf<TValue>());
            if (!NinoLayout<TKey>.CopiesAsIs || !NinoLayout<TValue>.CopiesAsIs ||
                bytes > reader.Remaining || PairsMayRecycle ||
                !ReferenceEquals(dictionary.Comparer, EqualityComparer<TKey>.Default) ||
                !CollectionFields.Run(dictionary, count, out var run) || run.InUse != NinoRun.AllInUse)
                return false;

            int size = keySize + Unsafe.SizeOf<TValue>();
            ref byte source = ref reader.Peek();
            ref var entries = ref Unsafe.As<byte, CollectionFields.MapEntry<TKey, TValue>>(ref run.First);
            ref byte cursor = ref source;
            // Prove that every incoming key is already in its final slot before changing any value.
            for (int i = 0; i < count; i++, cursor = ref Unsafe.Add(ref cursor, size))
            {
                ref TKey key = ref Unsafe.Add(ref entries, i).Key;
                if (!MemoryMarshal.CreateReadOnlySpan(ref cursor, keySize).SequenceEqual(
                        MemoryMarshal.CreateReadOnlySpan(ref Unsafe.As<TKey, byte>(ref key), keySize)))
                    return false;
            }

            NinoEntries.ReadRawColumn<TValue>(ref Unsafe.Add(ref source, keySize), size,
                ref Unsafe.As<TValue, byte>(ref entries.Value), Unsafe.SizeOf<CollectionFields.MapEntry<TKey, TValue>>(),
                count);
            reader.UnsafeAdvance((int)bytes);
            return true;
        }

#if NET8_0_OR_GREATER
        private const int ShortKeyCount = 16;

        [InlineArray(ShortKeyCount)]
        private struct ShortKeys
        {
            private TKey _first;
        }
#endif

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void RefillEntries(Dictionary<TKey, TValue> dictionary, int before, int length,
            scoped Span<TKey> seen, ref Reader reader)
        {
            if (CursorPairs)
            {
                if (RefillCursor(dictionary, length, seen, ref reader) || SameKeys(dictionary, seen, length))
                    return;
            }
            else
            {
                int matched = RefillFormatted(dictionary, length, seen, ref reader);
                // A repeated key counts twice. Equal counts alone do not prove that every old key was read.
                if (matched == before && SameKeys(dictionary, seen, length))
                    return;
            }
            RemoveStale(dictionary, seen, length);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool RefillCursor(Dictionary<TKey, TValue> dictionary, int length, scoped Span<TKey> seen,
            ref Reader reader)
        {
            var run = new NinoRun(ref Unsafe.As<TKey, byte>(ref MemoryMarshal.GetReference(seen)), length,
                Unsafe.SizeOf<TKey>(), NinoRun.NoKey, NinoRun.AllInUse);
            var cursor = new MergeCursor(dictionary);
#if NET8_0_OR_GREATER
            if (typeof(TKey).IsValueType && NinoKind<TValueFormatter>.Strings &&
                length == dictionary.Count && (typeof(TKey).IsPrimitive || typeof(TKey).IsEnum) &&
                ReferenceEquals(dictionary.Comparer, EqualityComparer<TKey>.Default))
                cursor.Ordered = CollectionFields.DenseEntries(dictionary, length);
#endif
            reader.UnsafeAdvance(NinoStringRuns.ReadInPlace(run, ref cursor, ref reader.Peek(),
                reader.Remaining));
#if NET8_0_OR_GREATER
            return cursor.Ordered != null;
#else
            return false;
#endif
        }

        // The destination of a merged value is only known after the key is read.
        private struct MergeCursor : INinoItem
        {
            private readonly Dictionary<TKey, TValue> _dictionary;
#if NET8_0_OR_GREATER
            internal CollectionFields.MapEntry<TKey, TValue>[] Ordered;
            private int _next;
#endif

            public MergeCursor(Dictionary<TKey, TValue> dictionary)
            {
                _dictionary = dictionary;
#if NET8_0_OR_GREATER
                Ordered = null;
                _next = 0;
#endif
            }

            public bool Leaves => false;
            public int RequiredWriteSpace => throw new NotSupportedException();
            public long MaxSize(ref byte item) => throw new NotSupportedException();
            public int WriteAt(ref byte destination, int available, ref byte item) => throw new NotSupportedException();

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public int ReadAt(ref byte source, int available, ref byte item, bool fresh)
            {
                TKey key = default;
                int keySize = NinoCursor.ReadAt<TKey, TKeyFormatter>(ref source, available, ref key);
                if (NinoUnsafe.IsNull(key))
                    NinoThrow.NullKey(_dictionary);
                Unsafe.As<byte, TKey>(ref item) = key;
#if NET8_0_OR_GREATER
                ref TValue value = ref Unsafe.NullRef<TValue>();
                if (Ordered != null)
                {
                    ref var entry = ref Ordered[_next];
                    if (EqualityComparer<TKey>.Default.Equals(key, entry.Key))
                    {
                        _next++;
                        value = ref entry.Value;
                    }
                    else
                    {
                        // Insertions can replace the entry array. Keep the regular merge from here on.
                        Ordered = null;
                    }
                }
                if (Unsafe.IsNullRef(ref value))
                {
                    value = ref CollectionsMarshal.GetValueRefOrAddDefault(_dictionary, key, out bool exists);
                    if (!exists)
                        Walked(_dictionary, key);
                }
#else
                bool exists = _dictionary.TryGetValue(key, out TValue value);
#endif
                int valueSize = NinoCursor.ReadAt<TValue, TValueFormatter>(
                    ref Unsafe.Add(ref source, (nint)(uint)keySize), available - keySize, ref value);
#if !NET8_0_OR_GREATER
                _dictionary[key] = value;
                if (!exists)
                    Walked(_dictionary, key);
#endif
                return keySize + valueSize;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int RefillFormatted(Dictionary<TKey, TValue> dictionary, int length, scoped Span<TKey> seen,
            ref Reader reader)
        {
            ref TKey keys = ref MemoryMarshal.GetReference(seen);
            int matched = 0;
            for (int i = 0; i < length; i++)
            {
                TKey key = default;
                default(TKeyFormatter).Deserialize(ref reader, ref key);
                if (NinoUnsafe.IsNull(key))
                    NinoThrow.NullKey(dictionary);
                Unsafe.Add(ref keys, i) = key;
#if NET8_0_OR_GREATER
                // Reading the value never touches this dictionary, so the reference stays valid.
                ref TValue value = ref CollectionsMarshal.GetValueRefOrAddDefault(dictionary, key, out bool exists);
                if (!exists)
                    Walked(dictionary, key);
#else
                bool exists = dictionary.TryGetValue(key, out TValue value);
#endif
                if (exists)
                    matched++;
                default(TValueFormatter).Deserialize(ref reader, ref value);
#if !NET8_0_OR_GREATER
                dictionary[key] = value;
                if (!exists)
                    Walked(dictionary, key);
#endif
            }
            return matched;
        }

        // A key Refill added (not in the dictionary before): its bucket walked (HashTables.Plan). Out of line, with the
        // plan's lookup (a run-time lookup in shared code): read once per Refill, it cost every read into an existing
        // dictionary, where keys are rarely new.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Walked(Dictionary<TKey, TValue> dictionary, TKey key)
        {
            if (HashTables.Plan<TKey, TValue>.Walks)
                HashTables.Walk(dictionary, key);
        }

        /// <summary>
        /// Whether the dictionary holds exactly the <paramref name="count"/> keys read, in that order: true when it
        /// was filled from data of the same shape, without hashing anything.
        /// </summary>
        private static bool SameKeys(Dictionary<TKey, TValue> dictionary, ReadOnlySpan<TKey> keys, int count)
        {
            if (dictionary.Count != count)
                return false;
            var comparer = dictionary.Comparer;
            ref TKey first = ref MemoryMarshal.GetReference(keys);
            int i = 0;
            foreach (var pair in dictionary)
            {
                if (!comparer.Equals(pair.Key, Unsafe.Add(ref first, i++)))
                    return false;
            }

            return true;
        }

        /// <summary>Removes (and recycles) the entries whose key is not among the <paramref name="count"/>
        /// read.</summary>
        private static void RemoveStale(Dictionary<TKey, TValue> dictionary, ReadOnlySpan<TKey> keys, int count)
        {
            if (count == 0)
            {
                RemoveUnread(dictionary, null);
                return;
            }

            ref TKey first = ref MemoryMarshal.GetReference(keys);
#if NET8_0_OR_GREATER
            if (count <= 2 && dictionary.Count <= (count == 1 ? 16 : 4) &&
                !PairsMayRecycle)
            {
                if (count == 1)
                    RemoveSmallExcept<KeepOne>(dictionary, ref first);
                else
                    RemoveSmallExcept<KeepPair>(dictionary, ref first);
                return;
            }
            if (count is 3 or 4 && dictionary.Count <= 4 &&
                !PairsMayRecycle)
            {
                RemoveExcept(dictionary, keys, count);
                return;
            }
#endif

            // A key read twice is one key (the last value won).
            // Every distinct key read is now in the dictionary, and there can be at most one per pair.
            var read = new HashSet<TKey>(Math.Min(count, dictionary.Count), dictionary.Comparer);
            for (int i = 0; i < count; i++)
                read.Add(Unsafe.Add(ref first, i));

            if (dictionary.Count == read.Count)
                return;

            RemoveUnread(dictionary, read);
        }

#if NET8_0_OR_GREATER
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void RemoveSmallExcept<TFilter>(Dictionary<TKey, TValue> dictionary, ref TKey keys)
            where TFilter : struct, IRetainedKeys
        {
            var comparer = dictionary.Comparer;
            foreach (var entry in dictionary)
            {
                TKey key = entry.Key;
                if (!default(TFilter).Contains(comparer, ref keys, key))
                    dictionary.Remove(key);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void RemoveExcept(Dictionary<TKey, TValue> dictionary, ReadOnlySpan<TKey> keys, int count)
        {
            var comparer = dictionary.Comparer;
            ref TKey first = ref MemoryMarshal.GetReference(keys);
            KeyHashes hashes = default;
            bool distinct = dictionary.Count == count;
            for (int i = 0; i < count; i++)
            {
                TKey key = Unsafe.Add(ref first, i);
                int hash = comparer.GetHashCode(key);
                if (distinct)
                    for (int j = 0; j < i; j++)
                        if (hash == hashes[j] && comparer.Equals(key, Unsafe.Add(ref first, j)))
                        {
                            distinct = false;
                            break;
                        }
                hashes[i] = hash;
            }

            // Every read key is already present, so distinct keys can cover the whole dictionary.
            if (distinct)
                return;
            foreach (var pair in dictionary)
            {
                int hash = comparer.GetHashCode(pair.Key);
                int i = 0;
                for (; i < count; i++)
                    if (hash == hashes[i] && comparer.Equals(Unsafe.Add(ref first, i), pair.Key))
                        break;
                if (i == count)
                    dictionary.Remove(pair.Key);
            }
        }

        [InlineArray(4)]
        private struct KeyHashes
        {
            private int _element;
        }

#endif

        private static void RemoveUnread(Dictionary<TKey, TValue> dictionary, HashSet<TKey> read)
        {
#if NET8_0_OR_GREATER
            // Remove keeps a .NET Core dictionary enumerator valid. Only keep the dropped pairs when they
            // must be recycled, after every stale entry has been removed.
            if (!PairsMayRecycle)
            {
                NinoEntries.SweepStale(dictionary, read, staged: null, stage: false);
                return;
            }
#endif

            RemoveAndRecycleStale(dictionary, read);
        }

#if NET8_0_OR_GREATER
        // Keep the list and recycling walk out of the method that usually removes keys directly.
        [MethodImpl(MethodImplOptions.NoInlining)]
#else
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
#endif
        private static void RemoveAndRecycleStale(Dictionary<TKey, TValue> dictionary, HashSet<TKey> read)
        {
            var stale = new List<KeyValuePair<TKey, TValue>>(dictionary.Count - (read?.Count ?? 0));
            NinoEntries.SweepStale(dictionary, read, stale, stage: true);

            foreach (var pair in stale)
                dictionary.Remove(pair.Key);
            NinoRecycler.DiscardAll<KeyValuePair<TKey, TValue>, KeyValuePairFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>>(stale);
        }
    }
}
