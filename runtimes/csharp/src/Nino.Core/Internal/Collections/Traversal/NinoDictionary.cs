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
    internal static class NinoDictionary<TKey, TValue, TKeyFormatter, TValueFormatter>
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

        private readonly struct RawPairItem : NinoGather.IReservedItem<KeyValuePair<TKey, TValue>>
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Write(KeyValuePair<TKey, TValue> pair, ref byte destination)
            {
                NinoBlocks.WriteItem<TKey, TKeyFormatter>(pair.Key, ref destination);
                NinoBlocks.WriteItem<TValue, TValueFormatter>(pair.Value, ref Unsafe.Add(ref destination, Unsafe.SizeOf<TKey>()));
            }
        }

        /// <summary>
        /// Writes the count and the pairs of a dictionary (not null): its entries as a run of them
        /// (<see cref="NinoRuns.Write{T,TFormatter}(NinoRun, int, ref Writer)"/>), or through its enumerator where this runtime's
        /// layout of them is not known. Entries holding references out of line (<see cref="WriteEntries"/>).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write(Dictionary<TKey, TValue> value, ref Writer writer) =>
            Write(value, ref writer, RawPairs,
                !RuntimeHelpers.IsReferenceOrContainsReferences<CollectionFields.MapEntry<TKey, TValue>>() || CursorPairs);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write(Dictionary<TKey, TValue> value, ref Writer writer, bool rawPairs, bool useCursor)
        {
            int count = value.Count;
            if (rawPairs)
            {
                int stride = RawPairSize;
                ref byte pairs = ref writer.ReserveCounted(count, stride);
                if (count != 0)
                    WriteRaw(value, count, ref pairs, stride);
                return;
            }

            // An empty dictionary skips the entry run (as NinoRuns.Read).
            if (count == 0)
            {
                writer.WriteLength(0);
                return;
            }

            // Entries without references (raw or block items) and pairs holding strings: the free space to one call
            // and the bytes written back, in registers, as main's pair loops had it. With the full writer by reference,
            // each step of the cursor went through memory, the
            // caller's stores loaded back in the call and its stores loaded back here (a top-level
            // Dictionary<int, string> of one pair written in 1.4 times main's time). What does not fit there takes the
            // writer's path, which grows the buffer.
            if (useCursor)
            {
                int written = WriteFree(value, count, ref writer.FreeSpace(out int available), available);
                if (written >= 0)
                {
                    writer.Commit(written);
                    return;
                }
            }

            // Keep the caller's writer promotable even when Tier1 folds the kind tests after inlining.
            // Only the fallback's temporary crosses the call.
            Writer fallback = default;
            if (useCursor)
            {
                writer.CopyCursorTo(ref fallback);
                WriteEntries(value, count, ref fallback);
                fallback.CopyCursorTo(ref writer);
            }
            else
            {
                writer.CopyTo(ref fallback);
                WriteEntries(value, count, ref fallback);
                fallback.CopyTo(ref writer);
            }
        }

        // The writer can reserve a raw dictionary's exact size before seeing its storage. Keep layout discovery
        // and the sparse/unknown-layout case outside the caller's writer frame.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteRaw(Dictionary<TKey, TValue> value, int count, ref byte pairs, int stride)
        {
            if (CollectionFields.DenseEntries(value, count) is { } entries)
            {
                NinoBlockCollections.WriteAll<CollectionFields.MapEntry<TKey, TValue>, NinoMapEntryFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>>(
                    ref pairs, ref NinoUnsafe.GetArrayDataReference(entries), count, stride);
                return;
            }

            WriteRawEnumerated(value, count, ref pairs, stride);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteRawEnumerated(Dictionary<TKey, TValue> value, int count, ref byte pairs, int stride) =>
            NinoGather.WriteReserved<KeyValuePair<TKey, TValue>,
                RawPairItem, Dictionary<TKey, TValue>.Enumerator>(value.GetEnumerator(), count, ref pairs, stride);

        /// <summary>
        /// Writes the count and the pairs of a dictionary's entries, out of line:
        /// entries without references as one run of blocks or values (<see cref="NinoRuns.Write{T,TFormatter}(NinoRun,
        /// int, ref Writer)"/>); entries holding references by the loop chosen from what the key and value formatters
        /// say, with the offsets of the key and value read from the entry itself; pairs holding strings through the
        /// string run kernels (<see cref="NinoItems.Write{TA,TB,TFormatterA,TFormatterB}"/>), one call not generic over
        /// the pair, where through an element formatter each pair was indirect calls in code shared over a class (each
        /// of the entry formatter's answers there is a lookup and each call of its field accessors a call: asm.py, a
        /// <c>Dictionary&lt;string, int&gt;</c>'s 889 to 1,670 bytes, 23 to 54 stack accesses). One call per
        /// dictionary: inlined, its tests and the run's used up the budget of a generated body holding two dictionaries
        /// (asm.py: a Lookup's top-level write, 107 to 189 stack accesses).
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteEntries(Dictionary<TKey, TValue> value, int count, ref Writer writer)
        {
            if (!CollectionFields.Run(value, count, out var run))
                WriteEnumerated(value, count, ref writer);
            else if (!RuntimeHelpers.IsReferenceOrContainsReferences<CollectionFields.MapEntry<TKey, TValue>>() &&
                     !CursorPairs)
                NinoRuns.Write<CollectionFields.MapEntry<TKey, TValue>, NinoMapEntryFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>>(run,
                    count, ref writer);
            else if (NinoItems.RunLoop<TKey, TValue, TKeyFormatter, TValueFormatter>(KeyOffset, ValueOffset))
            {
                writer.WriteLength(count);
                NinoItems.WriteRun<TKey, TValue, TKeyFormatter, TValueFormatter>(run, KeyOffset, ValueOffset, ref writer);
            }
            else if (NinoMapEntryFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>.Mixed)
            {
                writer.WriteLength(count);
                NinoMapEntryFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>.WriteRun(run, ref writer);
            }
            else if (!CursorPairs)
                NinoRuns.WriteEach<CollectionFields.MapEntry<TKey, TValue>, NinoMapEntryFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>>(run,
                    count, ref writer);
            else
            {
                writer.WriteLength(count);
                NinoItems.Write<TKey, TValue, TKeyFormatter, TValueFormatter>(run, KeyOffset, ValueOffset, ref writer);
            }
        }

        /// <summary>
        /// Writes the count and the pairs of a dictionary's entries into the <paramref name="available"/> bytes at
        /// <paramref name="destination"/>, the kernels <see cref="WriteEntries"/> takes: entries without references as
        /// one block (none free), pairs holding strings (<see cref="CursorPairs"/>) through the string run kernels.
        /// Returns the bytes written, or -1 when they did not fit, an entry is free in a block or the entries are not
        /// known (nothing then counts as written: the writer's path writes them all, <see cref="WriteEntries"/>). Out
        /// of line, one call per dictionary.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int WriteFree(Dictionary<TKey, TValue> value, int count, ref byte destination, int available)
        {
            if (available < sizeof(int) || !CollectionFields.Run(value, count, out var run))
                return -1;
            if (!RuntimeHelpers.IsReferenceOrContainsReferences<CollectionFields.MapEntry<TKey, TValue>>() &&
                !CursorPairs)
            {
                // NinoRuns.Write's block, its one capacity check against the free space.
                int block = NinoKind.Stride<CollectionFields.MapEntry<TKey, TValue>, NinoMapEntryFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>>();
                if (block <= 0 || run.InUse != NinoRun.AllInUse || (long)count * block > available - sizeof(int))
                    return -1;
                NinoUnsafe.Write(ref destination, count);
                NinoElements.WriteBlock<CollectionFields.MapEntry<TKey, TValue>, NinoMapEntryFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>>(
                    ref Unsafe.Add(ref destination, sizeof(int)),
                    ref Unsafe.As<byte, CollectionFields.MapEntry<TKey, TValue>>(ref run.First), count);
                return sizeof(int) + count * block;
            }

            NinoUnsafe.Write(ref destination, count);
            ulong left = NinoItems.WriteFree<TKey, TValue, TKeyFormatter, TValueFormatter>(run, KeyOffset, ValueOffset,
                ref Unsafe.Add(ref destination, sizeof(int)), available - sizeof(int));
            return left >> 32 != 0 ? -1 : available - (int)left;
        }

        /// <summary>The count and standalone pairs through the enumerator, out of line.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void WriteEnumerated(Dictionary<TKey, TValue> value, int count, ref Writer writer)
        {
            writer.WriteLength(count);
            // A key or value formatter may mutate the dictionary. Write each pair before taking the next one.
            int written = 0;
            foreach (var pair in value)
            {
                if (++written > count)
                    NinoThrow.ModifiedDuringWrite();
                default(KeyValuePairFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>).Serialize(pair, ref writer);
            }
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

        private static readonly bool NullableValueRun = ValueKind == NinoElementKind.Slot ||
            NinoKind<TValueFormatter>.CursorItem && Nullable.GetUnderlyingType(typeof(TValue)) != null;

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
                if (_plain && !CursorPairs && NinoKind<TKeyFormatter>.Strings && HashTables.GuardsStringMaps)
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
