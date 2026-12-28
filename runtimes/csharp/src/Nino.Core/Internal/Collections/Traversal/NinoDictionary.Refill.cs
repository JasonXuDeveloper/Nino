using System;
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
        /// Refills an existing dictionary with <paramref name="length"/> pairs. When the incoming keys are the
        /// existing ones in order, fixed-size values are read into their entries. Other raw pairs are cleared and
        /// rewritten. The general path merges by key and removes missing keys, recycling their values.
        /// </summary>
        public static void Refill(Dictionary<TKey, TValue> dictionary, int length, ref Reader reader)
        {
            int before = dictionary.Count;
            // Exclude impossible shapes before reading the generic statics in reference-type shared code.
            bool fixedValue = !RuntimeHelpers.IsReferenceOrContainsReferences<TValue>() &&
                              ValueKind != NinoElementKind.PerValue;
            bool rawKey = !RuntimeHelpers.IsReferenceOrContainsReferences<TKey>() && KeyKind == NinoElementKind.Raw;
            bool rawPair = fixedValue && rawKey && ValueKind == NinoElementKind.Raw;
            // Only built-in keys: a user-defined key may compute its hash from mutable state.
            if (fixedValue && length == before && length > 0 &&
                (NinoKind<TKeyFormatter>.IsString || rawKey && (typeof(TKey).IsPrimitive || typeof(TKey).IsEnum)) &&
                TryRefillOrdered(dictionary, length, rawPair || rawKey && NullableValueRun, ref reader))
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

        // Fixed-size values can be replayed by the ordinary path if a later key does not match.
        // A matching key comes from the existing table, so this path does not insert duplicates or change buckets.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool TryRefillOrdered(Dictionary<TKey, TValue> dictionary, int count, bool relinked,
            ref Reader reader)
        {
            // The count is tested against the data here too, though the header's read rejects it first:
            // OrderedMerge reads pairs of one size without a test of its own.
            if ((long)count * MinPairSize > reader.Remaining || PairsMayRecycle ||
                !ReferenceEquals(dictionary.Comparer, EqualityComparer<TKey>.Default) ||
                !CollectionFields.Run(dictionary, count, out var run) || run.InUse != NinoRun.AllInUse ||
                !OrderedMerge.EndsMatch(run, ref reader.Peek()))
                return false;

            // Keys in order never visit a bucket. Where the ordinary path links every pair anew, and so counts the keys
            // of each bucket, what it would reject must not be read here; a merge counts only the keys it adds.
            if (relinked && !HashTables.FewCollisions(dictionary, count))
                return false;

            // A loop here, not an item of NinoItemRuns: this class's code is shared over the classes its pairs hold,
            // and behind a type parameter an item of it is a call per pair, with the cursor in memory around it.
            ref byte entry = ref run.First;
            int stride = run.Stride;
            ref byte source = ref reader.Peek();
            int available = reader.Remaining;
            for (; count != 0; count--)
            {
                int size = OrderedMerge.ReadAt(ref source, available, ref entry);
                if (size < 0)
                    return false;
                source = ref Unsafe.Add(ref source, size);
                available -= size;
                entry = ref Unsafe.Add(ref entry, stride);
            }

            reader.UnsafeAdvance(reader.Remaining - available);
            return true;
        }

        private static class OrderedMerge
        {
            /// <summary>Reads the value of the pair at <paramref name="source"/> into <paramref name="item"/>, the
            /// entry whose key it has: the pair's size, or <see cref="NinoReadCursor.Left"/> for another key.</summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static int ReadAt(ref byte source, int available, scoped ref byte item)
            {
                ref var entry = ref Unsafe.As<byte, CollectionFields.MapEntry<TKey, TValue>>(ref item);
                int keySize = Unsafe.SizeOf<TKey>();
                if (NinoKind<TKeyFormatter>.IsString)
                {
                    // Compare without allocating a new key.
                    string key = Unsafe.As<TKey, string>(ref entry.Key);
                    if (!NinoStrings.TryReuseShortLatin1(ref source, available, ref key, out keySize))
                        return NinoReadCursor.Left;
                }
                // The count proves only pairs of one size to lie in the data (TryRefillOrdered).
                else if (ValueKind == NinoElementKind.Slot && available < MinPairSize ||
                         !IsNumber(ref entry.Key, ref source))
                    return NinoReadCursor.Left;
                else if (ValueKind != NinoElementKind.Slot)
                {
                    NinoEntryItem<TValue, TValueFormatter>.Read(ref entry.Value, ref Unsafe.Add(ref source, keySize));
                    return MinPairSize;
                }
                return keySize + NinoCursor.ReadAt<TValue, TValueFormatter>(
                    ref Unsafe.Add(ref source, keySize), available - keySize, ref entry.Value);
            }

            /// <summary>Whether the first and the last key of <paramref name="run"/> are the data's, where their
            /// places are known without reading the pairs: other data mostly differs there, seen before any work.
            /// </summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal static bool EndsMatch(scoped in NinoRun run, ref byte source)
            {
                if (NinoKind<TKeyFormatter>.IsString)
                    return true;
                nint last = ValueKind == NinoElementKind.Slot ? 0 : run.Count - 1;
                return IsNumber(ref KeyOf(ref run.First), ref source) &&
                       IsNumber(ref KeyOf(ref Unsafe.Add(ref run.First, last * run.Stride)),
                           ref Unsafe.Add(ref source, last * MinPairSize));
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static ref TKey KeyOf(ref byte entry) =>
                ref Unsafe.As<byte, CollectionFields.MapEntry<TKey, TValue>>(ref entry).Key;

            /// <summary>Whether <paramref name="key"/>, a built-in number, has the bits at <paramref name="source"/>:
            /// -0.0 is another key than 0.0 here, and a NaN the same.</summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static bool IsNumber(ref TKey key, ref byte source)
            {
                if (Unsafe.SizeOf<TKey>() == 1)
                    return Unsafe.As<TKey, byte>(ref key) == source;
                if (Unsafe.SizeOf<TKey>() == 2)
                    return Unsafe.As<TKey, ushort>(ref key) == NinoUnsafe.Read<ushort>(ref source);
                if (Unsafe.SizeOf<TKey>() == 4)
                    return Unsafe.As<TKey, uint>(ref key) == NinoUnsafe.Read<uint>(ref source);
                return Unsafe.As<TKey, ulong>(ref key) == NinoUnsafe.Read<ulong>(ref source);
            }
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
            var merge = new Merge(dictionary);
#if NET8_0_OR_GREATER
            if (typeof(TKey).IsValueType && NinoKind<TValueFormatter>.Strings &&
                length == dictionary.Count && (typeof(TKey).IsPrimitive || typeof(TKey).IsEnum) &&
                ReferenceEquals(dictionary.Comparer, EqualityComparer<TKey>.Default))
                merge.Ordered = CollectionFields.DenseEntries(dictionary, length);
#endif
            ref TKey keys = ref MemoryMarshal.GetReference(seen);
            ref byte source = ref reader.Peek();
            int available = reader.Remaining;
            for (int i = 0; i < length; i++)
            {
                int size = merge.ReadAt(ref source, available, ref Unsafe.Add(ref keys, i));
                source = ref Unsafe.Add(ref source, size);
                available -= size;
            }

            reader.UnsafeAdvance(reader.Remaining - available);
#if NET8_0_OR_GREATER
            return merge.Ordered != null;
#else
            return false;
#endif
        }

        // The destination of a merged value is only known after the key is read.
        private struct Merge
        {
            private readonly Dictionary<TKey, TValue> _dictionary;
#if NET8_0_OR_GREATER
            internal CollectionFields.MapEntry<TKey, TValue>[] Ordered;
            private int _next;
#endif

            public Merge(Dictionary<TKey, TValue> dictionary)
            {
                _dictionary = dictionary;
#if NET8_0_OR_GREATER
                Ordered = null;
                _next = 0;
#endif
            }

            /// <summary>Reads the pair at <paramref name="source"/> into the dictionary, and its key into
            /// <paramref name="seen"/>; returns its size.</summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public int ReadAt(ref byte source, int available, scoped ref TKey seen)
            {
                TKey key = default;
                int keySize = NinoCursor.ReadAt<TKey, TKeyFormatter>(ref source, available, ref key);
                if (NinoUnsafe.IsNull(key))
                    NinoThrow.NullKey(_dictionary);
                seen = key;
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
