using System.Threading;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core.CompilerServices;
using Nino.Core.Internal;

namespace Nino.Core
{
    /// <summary>Keys in one array, their values in another (<see cref="SortedList{TKey,TValue}"/>). The sizes and places
    /// are scalars, no type arguments, as <see cref="LinkedNodeWalk"/>'s.</summary>
    internal struct SplitNodeWalk : INinoNodeWalk
    {
        private readonly object _keys, _values;
        private readonly nint _keySize, _valueSize, _end;
        private nint _key, _value;

        private SplitNodeWalk(object keys, nint key, int keySize, object values, nint value, int valueSize, int count)
        {
            _keys = keys;
            _values = values;
            _keySize = keySize;
            _valueSize = valueSize;
            _key = key - keySize;
            _value = value;
            _end = value + (nint)count * valueSize;
        }

        public static SplitNodeWalk Of<TKey, TValue>(TKey[] keys, TValue[] values, int count) =>
            new(keys, ObjectFields.OffsetOf(keys, ref NinoUnsafe.GetArrayDataReference(keys)), Unsafe.SizeOf<TKey>(),
                values, ObjectFields.OffsetOf(values, ref NinoUnsafe.GetArrayDataReference(values)), Unsafe.SizeOf<TValue>(), count);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ref byte TakeValue()
        {
            nint value = _value;
            if (value == _end)
                return ref Unsafe.NullRef<byte>();
            _value = value + _valueSize;
            _key += _keySize;
            return ref ObjectFields.At<byte>(_values, value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ref byte Key(ref byte value, nint offset) => ref ObjectFields.At<byte>(_keys, _key);
    }

    /// <summary>
    /// <see cref="DictionaryLikeFormatter{TDictionary,TKey,TValue,TKeyFormatter,TValueFormatter}"/> for the runtime's
    /// own dictionaries (and types derived from them), as <see cref="BclCollections{T,TFormatter}"/> for collections.
    /// </summary>
    internal static class BclDictionaries<TKey, TValue, TKeyFormatter, TValueFormatter>
        where TKeyFormatter : struct, INinoFormatter<TKey>
        where TValueFormatter : struct, INinoFormatter<TValue>
    {
        /// <summary>Writes <paramref name="value"/> (not null) if it is one of these dictionaries.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryWrite(IDictionary<TKey, TValue> value, ref Writer writer)
        {
            switch (value)
            {
                case SortedDictionary<TKey, TValue> sorted:
                    WriteSorted(sorted, ref writer);
                    return true;
                case SortedList<TKey, TValue> list when CollectionViews.SortedList:
                    return TryWriteSortedList(list, ref writer);
                case ConcurrentDictionary<TKey, TValue> concurrent:
                    WriteConcurrent(concurrent, ref writer);
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>The tree of the dictionary's set, or its enumerator on unknown layouts; out of line as a set's.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteSorted(SortedDictionary<TKey, TValue> sorted, ref Writer writer)
        {
            if (SortedSetNodes.Layout == 0 || !CollectionViews.SortedDictionary)
            {
                NinoGathered.Enumerated<KeyValuePair<TKey, TValue>, SortedDictionary<TKey, TValue>.Enumerator>
                    .Write<KeyValuePairFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>>(sorted.GetEnumerator(),
                        sorted.Count, ref writer);
                return;
            }

            var set = CollectionFields.Set(sorted);
            ref int version = ref CollectionFields.Version(set);
            int before = Volatile.Read(ref version);
            NinoTreeWalk.WritePairs<TKey, TValue, TKeyFormatter, TValueFormatter, SortedSetNodes<KeyValuePair<TKey, TValue>>,
                NinoTreeWalk.NoMore>(CollectionFields.Root(set), set.Count, ref writer);
            if (Volatile.Read(ref version) != before)
                NinoThrow.ModifiedDuringWrite();
        }

        /// <summary>
        /// Reads <paramref name="length"/> pairs into <paramref name="dictionary"/> (empty) if it is one of these
        /// dictionaries. A key that is null or there twice is reported as the general path reports it.
        /// </summary>
        public static bool TryRead(IDictionary<TKey, TValue> dictionary, int length, ref Reader reader)
        {
            switch (dictionary)
            {
                case SortedDictionary<TKey, TValue> sorted:
                    ReadSorted(sorted, length, ref reader);
                    return true;
                case SortedList<TKey, TValue> list:
                    ReadSortedList(list, length, ref reader);
                    return true;
                case ConcurrentDictionary<TKey, TValue> concurrent:
                    ReadConcurrent(concurrent, length, ref reader);
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// A new <typeparamref name="TDictionary"/> of the <paramref name="length"/> pairs that follow, if it is one the
        /// runtime builds faster from a collection than pair by pair; otherwise null, and nothing is read.
        /// </summary>
        public static TDictionary TryCreate<TDictionary>(int length, ref Reader reader) where TDictionary : class =>
            typeof(TDictionary) == typeof(ConcurrentDictionary<TKey, TValue>)
                ? (TDictionary)(object)ReadConcurrent(null, length, ref reader)
                : null;

        /// <summary>
        /// A new dictionary's nodes are made as the pairs are read, from the wire itself where the pairs are its bytes
        /// and the keys primitive or enums; an existing one, whose comparer can run user code, takes the decoded run.
        /// </summary>
        private static ConcurrentDictionary<TKey, TValue> ReadConcurrent(ConcurrentDictionary<TKey, TValue> concurrent,
            int length, ref Reader reader)
        {
            if (concurrent == null && ConcurrentTables.Plan<TKey, TValue>.Builds && ReadsConcurrentInPlace())
            {
                ref byte data = ref reader.ReadElements(length, Unsafe.SizeOf<KeyValuePair<TKey, TValue>>());
                return ConcurrentTables.Build<TKey, TValue, ConcurrentTables.Wire>(
                    ref Unsafe.As<byte, KeyValuePair<TKey, TValue>>(ref data), length);
            }
            return ReadConcurrentStaged(concurrent, length, ref reader);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ConcurrentDictionary<TKey, TValue> ReadConcurrentStaged(
            ConcurrentDictionary<TKey, TValue> concurrent, int length, ref Reader reader)
        {
            // DictionaryLikeFormatter checked one byte per pair. Bound the rent by the run's actual width.
            int width = NinoElements.MinWireSize<KeyValuePair<TKey, TValue>,
                KeyValuePairFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>>();
            if (width > 1 && (ulong)(uint)length * (uint)width > (uint)reader.Remaining)
                NinoThrow.InvalidLength(length);
            // The first read of these types learns the node type from a staged run.
            if (concurrent == null && ConcurrentTables.Plan<TKey, TValue>.Builds &&
                ConcurrentTables.Plan<TKey, TValue>.NodeType != IntPtr.Zero)
                return ConcurrentTables.Read<TKey, TValue, TKeyFormatter, TValueFormatter>(length, ref reader);
            return NinoGather.ReadStaged<KeyValuePair<TKey, TValue>,
                KeyValuePairFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>, ConcurrentDestination,
                ConcurrentDictionary<TKey, TValue>>(new(concurrent), length, ref reader);
        }

        private readonly struct ConcurrentDestination :
            INinoStagedTarget<KeyValuePair<TKey, TValue>, ConcurrentDictionary<TKey, TValue>>
        {
            private readonly ConcurrentDictionary<TKey, TValue> _current;

            public ConcurrentDestination(ConcurrentDictionary<TKey, TValue> current) => _current = current;

            public ConcurrentDictionary<TKey, TValue> Commit(KeyValuePair<TKey, TValue>[] pairs, int count)
            {
                if (_current == null)
                {
                    if (ConcurrentTables.Plan<TKey, TValue>.Builds)
                        return ConcurrentTables.Build<TKey, TValue, ConcurrentTables.Decoded>(
                            ref NinoUnsafe.GetArrayDataReference(pairs), count);
                    if (!ConcurrentTables.Plan<TKey, TValue>.Walks)
                        return Construct(pairs, count);
                }

                // Existing tables and layouts we can walk but not build need the public TryAdd and bucket check.
                var map = _current ?? ConcurrentTables.Create<TKey, TValue>(count);
                bool filled = false;
                try
                {
                    foreach (var pair in pairs.AsSpan(0, count))
                        TryAdd(map, pair.Key, pair.Value);
                    filled = true;
                    return map;
                }
                finally
                {
                    if (!filled)
                        map.Clear();
                }
            }

            private static ConcurrentDictionary<TKey, TValue> Construct(KeyValuePair<TKey, TValue>[] pairs, int count)
            {
                try
                {
                    return new ConcurrentDictionary<TKey, TValue>(
                        new RentedItems<KeyValuePair<TKey, TValue>>(pairs, count));
                }
                catch (ArgumentNullException)
                {
                    NinoThrow.NullKey(typeof(ConcurrentDictionary<TKey, TValue>));
                    throw;
                }
                catch (ArgumentException)
                {
                    NinoThrow.DuplicateKey(typeof(ConcurrentDictionary<TKey, TValue>));
                    throw;
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool ReadsConcurrentInPlace() =>
            (typeof(TKey).IsPrimitive || typeof(TKey).IsEnum) &&
            RawFormatter.Is<TKey, TKeyFormatter>() && RawFormatter.Is<TValue, TValueFormatter>() &&
            NinoLayout<TKey>.CopiesAsIs && NinoLayout<TValue>.CopiesAsIs &&
            NinoGather.InPlace<KeyValuePair<TKey, TValue>, KeyValuePairFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>>() &&
            NinoBlockCollections.ReadSize<KeyValuePair<TKey, TValue>, KeyValuePairFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>>() > 0 &&
            NinoBlockPlan<KeyValuePair<TKey, TValue>, KeyValuePairFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>>.Bools == null;

        /// <summary>
        /// Raw pairs are interleaved from the two arrays straight into the writer's buffer, others written from where their
        /// keys and values lie (<see cref="NinoNodes"/>). Out of line with the caller's writer by reference: that is a reference
        /// already (DictionaryLikeFormatter's), and by value its copies in and out cost the caller 5 stack accesses
        /// (asm.py: SortedList&lt;int, int&gt;).
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool TryWriteSortedList(SortedList<TKey, TValue> list, ref Writer writer)
        {
#if NET9_0_OR_GREATER
            if (!CollectionViews.CanUseSortedList<TKey, TValue>())
                return false;
#endif
            int count = CollectionFields.Size(list);
            TKey[] keys = CollectionFields.Keys(list);
            TValue[] values = CollectionFields.Values(list);
            if ((uint)count > (uint)keys.Length || (uint)count > (uint)values.Length)
                NinoThrow.ModifiedDuringWrite();
            // The packed wire pair need not have the CLR pair's padding or field order.
            int keySize = Unsafe.SizeOf<TKey>(), valueSize = Unsafe.SizeOf<TValue>();
            int stride = keySize + valueSize;
            if (CanonicalRawItems && !NinoLayout<TKey>.HasPadding && !NinoLayout<TValue>.HasPadding &&
                (long)count * stride <= int.MaxValue - NinoWire.LengthSize)
            {
                ref byte target = ref writer.ReserveCounted(count, stride);
                NinoSimd.MovePairs<TKey, TValue, NinoSimd.PackPairs>(ref NinoUnsafe.GetArrayDataReference(keys), ref NinoUnsafe.GetArrayDataReference(values),
                    ref target, count);
                return true;
            }

            ref int version = ref CollectionFields.Version(list);
            int before = Volatile.Read(ref version);
            NinoNodes.Write<TKey, TValue, TKeyFormatter, TValueFormatter, SplitNodeWalk>(
                SplitNodeWalk.Of(keys, values, count), count, 0, ref writer);
            if (Volatile.Read(ref version) != before)
                NinoThrow.ModifiedDuringWrite();
            return true;
        }

        // This proof is about each field's bytes, independent of the CLR pair's layout.
        private static bool CanonicalRawItems
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => BitConverter.IsLittleEndian && RawFormatter.Is<TKey, TKeyFormatter>() &&
                   RawFormatter.Is<TValue, TValueFormatter>();
        }

        // A bucket walk avoids taking every lock for Count before capturing the enumeration.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteConcurrent(ConcurrentDictionary<TKey, TValue> concurrent, ref Writer writer)
        {
            if (!ConcurrentTables.Plan<TKey, TValue>.Chained)
                NinoGathered.Enumerated<KeyValuePair<TKey, TValue>, IEnumerator<KeyValuePair<TKey, TValue>>>
                    .Write<KeyValuePairFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>>(concurrent.GetEnumerator(),
                        -1, ref writer);
            else
                ConcurrentTables.Write<TKey, TValue, TKeyFormatter, TValueFormatter>(concurrent, ref writer);
        }

        /// <summary>A pair added through TryAdd, its key's bucket walked after (hash flooding).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void TryAdd(ConcurrentDictionary<TKey, TValue> target, TKey key, TValue value)
        {
            if (NinoUnsafe.IsNull(key))
                NinoThrow.NullKey(target);
            if (!target.TryAdd(key, value))
                NinoThrow.DuplicateKey(target.GetType());
            ConcurrentTables.Added(target, key);
        }

        /// <summary>
        /// Read as an array of pairs, then built in one pass where the tree can be moved in and the keys are not null
        /// or repeated, otherwise added one by one.
        /// </summary>
        private static void ReadSorted(SortedDictionary<TKey, TValue> dictionary, int length, ref Reader reader) =>
            NinoGather.ReadStaged<KeyValuePair<TKey, TValue>,
                KeyValuePairFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>, SortedDictionaryTarget,
                SortedDictionary<TKey, TValue>>(new(dictionary), length, ref reader);

        private readonly struct SortedDictionaryTarget :
            INinoStagedTarget<KeyValuePair<TKey, TValue>, SortedDictionary<TKey, TValue>>
        {
            private readonly SortedDictionary<TKey, TValue> _dictionary;

            public SortedDictionaryTarget(SortedDictionary<TKey, TValue> dictionary) => _dictionary = dictionary;

            public SortedDictionary<TKey, TValue> Commit(KeyValuePair<TKey, TValue>[] pairs, int count)
            {
                if (!CollectionViews.SortedDictionary || HasNullKey(pairs, count) ||
                    !TryFillSorted(_dictionary, pairs, count))
                    AddEach(_dictionary, pairs, count);
                return _dictionary;
            }
        }

        // Keep the tree builder and its shared generic lookups out of the pair reader and its callers.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool TryFillSorted(SortedDictionary<TKey, TValue> dictionary,
            KeyValuePair<TKey, TValue>[] pairs, int length)
        {
            var set = CollectionFields.Set(dictionary);
            ref var first = ref Unsafe.As<KeyValuePair<TKey, TValue>, CollectionFields.PairMirror<TKey, TValue>>(
                ref NinoUnsafe.GetArrayDataReference(pairs));
            // The tree's comparer wraps the keys. The default comparison for value keys can inline directly.
            bool? ordered = typeof(TKey).IsValueType && SortedSetNodes.Layout != 0 && CollectionFields.PairLayout.Mirrors &&
                            ReferenceEquals(dictionary.Comparer, Comparer<TKey>.Default)
                ? SortedSetTrees.InOrder<TKey, DefaultOrder>(ref first.Key, Unsafe.SizeOf<KeyValuePair<TKey, TValue>>(),
                    length, null)
                : null;
            if (SortedSetTrees.Fill(set, pairs, length, ordered) == length)
                return true;
            set.Clear();
            return false;
        }

        /// <summary>
        /// Refills a sorted list's columns, reusing a string only when its raw key still occupies the same slot.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static bool TryRefillSortedList(SortedList<TKey, TValue> list, int length, ref Reader reader)
        {
            if (length != list.Count || !CollectionViews.CanUseSortedList<TKey, TValue>() ||
                list.GetType() != typeof(SortedList<TKey, TValue>) ||
                (!typeof(TKey).IsPrimitive && !typeof(TKey).IsEnum) ||
                NinoKind.Of<TKey, TKeyFormatter>() != NinoElementKind.Raw || !NinoLayout<TKey>.CopiesAsIs ||
                !ReferenceEquals(list.Comparer, Comparer<TKey>.Default) ||
                NinoRecycler.MayRecycle<TKey, TKeyFormatter>() || NinoRecycler.MayRecycle<TValue, TValueFormatter>())
                return false;

            var keys = CollectionFields.Keys(list);
            var values = CollectionFields.Values(list);
            var run = NinoRun.Of<TValue>(values.AsSpan(0, length));
            var cursor = new SortedValueCursor(keys);
            // Invalidate enumerators and hide partially refilled entries. Retain the old slots for comparison.
            CollectionFields.Size(list) = 0;
            CollectionFields.Version(list)++;
            // A finally, not a catch that rethrows: see NinoFill.
            bool read = false;
            try
            {
                reader.UnsafeAdvance(NinoStringRuns.ReadInPlace(run, ref cursor, ref reader.Peek(), reader.Remaining));
                read = true;
            }
            finally
            {
                if (!read)
                    Array.Clear(values, 0, length);
            }

            FinishSortedList(list, keys, values, length,
                !cursor.KeysChanged || InOrder(keys, length, CollectionFields.Comparer(list)));
            return true;
        }

        private struct SortedValueCursor : INinoItem
        {
            private readonly TKey[] _keys;
            private int _index;
            public bool KeysChanged;

            public SortedValueCursor(TKey[] keys)
            {
                _keys = keys;
                _index = 0;
                KeysChanged = false;
            }

            public bool Leaves => false;
            public int RequiredWriteSpace => throw new NotSupportedException();
            public long MaxSize(ref byte item) => throw new NotSupportedException();
            public int WriteAt(ref byte destination, int available, ref byte item) => throw new NotSupportedException();

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public int ReadAt(ref byte source, int available, ref byte item, bool fresh)
            {
                int size = Unsafe.SizeOf<TKey>();
                if (available < size)
                    NinoThrow.EndOfData();
                ref TKey key = ref Unsafe.Add(ref NinoUnsafe.GetArrayDataReference(_keys), _index++);
                ref TValue value = ref Unsafe.As<byte, TValue>(ref item);
                if (!MemoryMarshal.CreateReadOnlySpan(ref source, size).SequenceEqual(
                        MemoryMarshal.CreateReadOnlySpan(ref Unsafe.As<TKey, byte>(ref key), size)))
                {
                    key = NinoUnsafe.Read<TKey>(ref source);
                    value = default;
                    KeysChanged = true;
                }
                return size + NinoCursor.ReadAt<TValue, TValueFormatter>(ref Unsafe.Add(ref source, size),
                    available - size, ref value);
            }
        }

        /// <summary>
        /// The one read of a <see cref="SortedList{TKey,TValue}"/> (#350): its pairs split into its two arrays
        /// as they are read, or straight out of the data where their memory is their wire form
        /// (<see cref="SplitInPlace"/>), then published when the keys come in order under its comparer (as Nino writes
        /// them), whatever the keys and values are; otherwise, or where its layout is not known or the arrays would take
        /// far more memory than the data, added one by one.
        /// </summary>
        /// <remarks>Out of line: inlined into a top-level read, its paths
        /// doubled the caller (asm.py: SortedList&lt;int, int&gt;'s 598 to 1,166 bytes, 17 to 34 stack accesses).</remarks>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ReadSortedList(SortedList<TKey, TValue> list, int length, ref Reader reader)
        {
            if (!CollectionViews.CanUseSortedList<TKey, TValue>() || length == 0 ||
                !NinoElements.Fits(length, Unsafe.SizeOf<TKey>() + Unsafe.SizeOf<TValue>(), reader.Remaining))
            {
                ReadPublicSortedList(list, length, ref reader);
                return;
            }

            bool split = (CanonicalRawItems && NinoLayout<TKey>.CopiesAsIs && NinoLayout<TValue>.CopiesAsIs) || SplitsInPlace;
            // Its own arrays when they are large enough, otherwise new ones; the list stays empty until its size is
            // published, so a read rejected half way leaves it empty.
            TKey[] keys = Room(ref CollectionFields.Keys(list), length, overwritten: split);
            TValue[] values = Room(ref CollectionFields.Values(list), length, overwritten: split);
            var comparer = CollectionFields.Comparer(list);
            bool ordered;
            if (split)
                ordered = SplitInPlace(keys, values,
                    ref reader.ReadElements(length, Unsafe.SizeOf<TKey>() + Unsafe.SizeOf<TValue>()), length, comparer);
            else
            {
                var pairs = new NinoPairReads<TKey, TValue, TKeyFormatter, TValueFormatter>(length, ref reader);
                for (int i = 0; i < length; i++)
                    pairs.Next(i, ref Unsafe.Add(ref NinoUnsafe.GetArrayDataReference(keys), i),
                        ref Unsafe.Add(ref NinoUnsafe.GetArrayDataReference(values), i));
                pairs.Close(ref reader);
                ordered = InOrder(keys, length, comparer);
            }
            FinishSortedList(list, keys, values, length, ordered);
        }

        // An array of an empty list, with room for the elements. One the list has may hold values that were removed and the
        // objects of a read that was rejected half way: unless all are overwritten, cleared, or an element would keep
        // of them what the data does not have.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static T[] Room<T>(ref T[] array, int length, bool overwritten)
        {
            if (array.Length < length)
                array = new T[length];
            else if (!overwritten)
                Array.Clear(array, 0, length);
            return array;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void FinishSortedList(SortedList<TKey, TValue> list, TKey[] keys, TValue[] values,
            int length, bool ordered)
        {
            if (ordered)
            {
                CollectionFields.Size(list) = length;
                CollectionFields.Version(list)++;
                return;
            }

            // Out of order under this comparer (or a null key): moved out of the arrays and added one by one.
            var pairs = new KeyValuePair<TKey, TValue>[length];
            for (int i = 0; i < pairs.Length; i++)
                pairs[i] = new KeyValuePair<TKey, TValue>(keys[i], values[i]);
            Array.Clear(keys, 0, length);
            Array.Clear(values, 0, length);
            AddEach(list, pairs, length);
        }

        // Its comparer sees a key only after the whole input has been decoded, as a SortedSet's does.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void ReadPublicSortedList(SortedList<TKey, TValue> list, int length, ref Reader reader)
        {
            var pairs = NinoCollections.ReadRented<KeyValuePair<TKey, TValue>,
                KeyValuePairFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>>(length, ref reader);
            try
            {
                AddEach(list, pairs, length);
            }
            finally
            {
                NinoCollections.ReturnRented(pairs);
            }
        }

        /// <summary>
        /// Whether a read splits the pairs straight out of the data (<see cref="SplitInPlace"/>): pairs whose memory is
        /// their wire form (<see cref="NinoGather.InPlace{T,TFormatter}"/>: raw, or a block that is its memory, as a
        /// <c>KeyValuePair</c> of raw items is), read as they lie (no bool to check, no Untrusted check of their
        /// fields). A JIT-time constant.
        /// </summary>
        private static bool SplitsInPlace
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => NinoGather.InPlace<KeyValuePair<TKey, TValue>, KeyValuePairFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>>() &&
                   (NinoKind.Of<KeyValuePair<TKey, TValue>, KeyValuePairFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>>() == NinoElementKind.Raw
                       ? NinoLayout<KeyValuePair<TKey, TValue>>.CopiesAsIs
                       : NinoBlockPlan<KeyValuePair<TKey, TValue>, KeyValuePairFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>>.ReadSize > 0 &&
                         !NinoBlockPlan<KeyValuePair<TKey, TValue>, KeyValuePairFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>>.Rejects);
        }

        /// <summary>Splits a checked block of packed pairs and validates the resulting keys.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool SplitInPlace(TKey[] keys, TValue[] values, ref byte source, int length,
            IComparer<TKey> comparer)
        {
            int ordered = -1;
#if NET8_0_OR_GREATER
            bool byDefault = typeof(TKey).IsValueType && ReferenceEquals(comparer, Comparer<TKey>.Default);
            if (byDefault && Unsafe.SizeOf<TKey>() == Unsafe.SizeOf<TValue>() && NinoSimd.CanSplitOrderedPairs(length))
            {
                ordered = SplitOrdered(keys, values, ref source, length);
                if (ordered > 0)
                    return true;
            }
#endif
            // Also refills both arrays when the fused kernel stopped partway because of an inversion.
            NinoSimd.MovePairs<TKey, TValue, NinoSimd.UnpackPairs>(ref NinoUnsafe.GetArrayDataReference(keys), ref NinoUnsafe.GetArrayDataReference(values),
                ref source, length);
            return ordered != 0 && InOrder(keys, length, comparer);
        }

#if NET8_0_OR_GREATER
        private static class PairKey
        {
            // Type.GetTypeCode also reports the underlying integer type of an enum.
            internal static readonly TypeCode Code = typeof(TKey) == typeof(IntPtr)
                ? (IntPtr.Size == 8 ? TypeCode.Int64 : TypeCode.Int32)
                : typeof(TKey) == typeof(UIntPtr)
                    ? (UIntPtr.Size == 8 ? TypeCode.UInt64 : TypeCode.UInt32)
                    : Type.GetTypeCode(typeof(TKey));
        }

        /// <summary>
        /// <see cref="NinoSimd.SplitOrderedPairs{T}"/> of integer keys and values of one type: 1 when the keys are
        /// strictly ascending, 0 when not (the arrays then hold part of the pairs), -1 for keys of another type.
        /// </summary>
        private static int SplitOrdered(TKey[] keys, TValue[] values, ref byte source, int length) =>
            PairKey.Code switch
            {
                TypeCode.SByte => SplitOrdered<sbyte>(keys, values, ref source, length),
                TypeCode.Byte => SplitOrdered<byte>(keys, values, ref source, length),
                TypeCode.Int16 => SplitOrdered<short>(keys, values, ref source, length),
                TypeCode.UInt16 => SplitOrdered<ushort>(keys, values, ref source, length),
                TypeCode.Int32 => SplitOrdered<int>(keys, values, ref source, length),
                TypeCode.UInt32 => SplitOrdered<uint>(keys, values, ref source, length),
                TypeCode.Int64 => SplitOrdered<long>(keys, values, ref source, length),
                TypeCode.UInt64 => SplitOrdered<ulong>(keys, values, ref source, length),
                _ => -1,
            };

        private static int SplitOrdered<T>(TKey[] keys, TValue[] values, ref byte source, int length)
            where T : unmanaged, IComparable<T> =>
            NinoSimd.SplitOrderedPairs(ref source, ref Unsafe.As<TKey, T>(ref NinoUnsafe.GetArrayDataReference(keys)),
                ref Unsafe.As<TValue, T>(ref NinoUnsafe.GetArrayDataReference(values)), length) ? 1 : 0;

        // Choose an ordering lane by numeric semantics, not by the value size. Enum keys use their underlying kind.
        private static bool? NumericOrder(ref TKey first, int count) =>
            PairKey.Code switch
            {
                TypeCode.SByte => NumericOrder<sbyte>(ref first, count),
                TypeCode.Byte => NumericOrder<byte>(ref first, count),
                TypeCode.Int16 => NumericOrder<short>(ref first, count),
                TypeCode.UInt16 or TypeCode.Char => NumericOrder<ushort>(ref first, count),
                TypeCode.Int32 => NumericOrder<int>(ref first, count),
                TypeCode.UInt32 => NumericOrder<uint>(ref first, count),
                TypeCode.Int64 => NumericOrder<long>(ref first, count),
                TypeCode.UInt64 => NumericOrder<ulong>(ref first, count),
                TypeCode.Single => NumericOrder<float>(ref first, count),
                TypeCode.Double => NumericOrder<double>(ref first, count),
                _ when typeof(TKey) == typeof(Int128) =>
                    NinoSimd.IncreasingWideKeys(ref Unsafe.As<TKey, Int128>(ref first), count, signed: true),
                _ when typeof(TKey) == typeof(UInt128) =>
                    NinoSimd.IncreasingWideKeys(ref Unsafe.As<TKey, UInt128>(ref first), count, signed: false),
                _ => null
            };

        private static bool NumericOrder<T>(ref TKey first, int count) where T : unmanaged, IComparable<T> =>
            NinoSimd.IncreasingKeys(ref Unsafe.As<TKey, T>(ref first), count);
#endif

        /// <summary>Whether the keys are not null and strictly ascending under <paramref name="comparer"/>.</summary>
        /// <remarks><paramref name="count"/> is not 0 and at most the array's length.</remarks>
        private static bool InOrder(TKey[] keys, int count, IComparer<TKey> comparer)
        {
            ref TKey first = ref NinoUnsafe.GetArrayDataReference(keys);
            if (!typeof(TKey).IsValueType)
            {
                for (int i = 0; i < count; i++)
                    if (Unsafe.Add(ref first, i) == null)
                        return false;
            }

            if (typeof(TKey).IsValueType && ReferenceEquals(comparer, Comparer<TKey>.Default))
            {
#if NET8_0_OR_GREATER
                if (count >= 16 && System.Runtime.Intrinsics.Vector128.IsHardwareAccelerated &&
                    NumericOrder(ref first, count) is { } ordered)
                    return ordered;
#endif
                return SortedSetTrees.InOrder<TKey, DefaultOrder>(ref first, Unsafe.SizeOf<TKey>(), count, comparer);
            }

            return SortedSetTrees.InOrder<TKey, CustomOrder>(ref first, Unsafe.SizeOf<TKey>(), count, comparer);
        }

        private static bool HasNullKey(KeyValuePair<TKey, TValue>[] pairs, int count)
        {
            if (typeof(TKey).IsValueType)
                return false;
            // count is at most the array's length (it is rented for them).
            ref var at = ref NinoUnsafe.GetArrayDataReference(pairs);
            for (int n = count; n > 0; n--)
            {
                if (at.Key == null)
                    return true;
                at = ref Unsafe.Add(ref at, 1);
            }

            return false;
        }

        /// <summary>
        /// Pair by pair through the indexer, which throws for a null key; a repeated key is reported.
        /// </summary>
        private static void AddEach(IDictionary<TKey, TValue> dictionary, KeyValuePair<TKey, TValue>[] pairs,
            int length)
        {
            for (int i = 0; i < length; i++)
                NinoCollections.AddUnique(dictionary, pairs[i].Key, pairs[i].Value, i);
        }
    }
}
