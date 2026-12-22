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
#if NET8_0_OR_GREATER
    internal struct NinoSplitNodes : INinoNodeWalk
    {
        private readonly Array _keys;
        private readonly object[] _values;
        private readonly int _count, _keyStride;
        private int _next;

        public NinoSplitNodes(Array keys, object[] values, int count, int keyStride) =>
            (_keys, _values, _count, _keyStride) = (keys, values, count, keyStride);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ref byte TakeValue()
        {
            if (_next == _count)
                return ref Unsafe.NullRef<byte>();
            return ref Unsafe.As<object, byte>(ref Unsafe.Add(ref NinoUnsafe.GetArrayDataReference(_values), _next++));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ref byte Key(ref byte value, nint offset) =>
            ref Unsafe.AddByteOffset(ref MemoryMarshal.GetArrayDataReference(_keys), (nint)(_next - 1) * _keyStride);

        public void Dispose() { }
    }
#endif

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


        /// <summary>
        /// Walks the dictionary's backing red-black tree as for a set, or uses its enumerator on unknown layouts.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteSorted(SortedDictionary<TKey, TValue> sorted, ref Writer writer)
        {
            bool checkedLayout = SortedSetNodes.Layout != 0 && CollectionViews.SortedDictionary;
            bool direct = false;
#if NET8_0_OR_GREATER
            direct = NinoGathered.WritesNodes<TKeyFormatter, TValueFormatter>();
            if (checkedLayout && NinoGathered.WritesNodes<TValueFormatter>() &&
                NinoGathered.NodePair<TKey, TValue, TKeyFormatter>(out int key, out int valueOffset))
            {
                var set = CollectionFields.Set(sorted);
                ref int version = ref CollectionFields.Version(set);
                int before = Volatile.Read(ref version);
                nint item = SortedSetWriteOffsets<KeyValuePair<TKey, TValue>>.Item;
                var walk = new NinoNodeTree(CollectionFields.Root(set), null,
                    (int)SortedSetWriteOffsets<KeyValuePair<TKey, TValue>>.Left,
                    (int)SortedSetWriteOffsets<KeyValuePair<TKey, TValue>>.Right, item + valueOffset);
                NinoGathered.WriteNodes<TValueFormatter, NinoNodeTree>(walk, set.Count, key, ref writer);
                if (before != Volatile.Read(ref version))
                    NinoThrow.ModifiedDuringWrite();
                return;
            }
#endif
            if (checkedLayout && !direct)
                BclCollections<KeyValuePair<TKey, TValue>, KeyValuePairFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>>
                    .WriteTree(CollectionFields.Set(sorted), ref writer);
            else
                NinoGathered.Enumerated<KeyValuePair<TKey, TValue>, SortedDictionary<TKey, TValue>.Enumerator>
                    .Write<KeyValuePairFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>>(
                        sorted.GetEnumerator(), sorted.Count, ref writer, direct);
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
                ? (TDictionary)(object)CreateConcurrent(length, ref reader)
                : null;

        /// <summary>
        /// From the pairs read as an array: its constructor sizes the table for them and adds them without the locks,
        /// where TryAdd takes a lock per pair and grows the table as it fills.
        /// </summary>
        private static ConcurrentDictionary<TKey, TValue> CreateConcurrent(int length, ref Reader reader)
        {
            // Where its table is known, built here instead, each key's bucket counted as it is filled
            // (ConcurrentTables): the constructor gives no point between two pairs to count the keys in a bucket at.
            if (ConcurrentTables.Plan<TKey, TValue>.Builds)
                return CreateConcurrentBuilt(length, ref reader);
            if (ConcurrentTables.Plan<TKey, TValue>.Walks)
            {
                // Where the table can be read but not built: a pair at a time through TryAdd (a lock per pair), each
                // key's bucket walked after it is added.
                var walked = ConcurrentTables.Create<TKey, TValue>(length);
                ReadConcurrent(walked, length, ref reader);
                return walked;
            }

            return NinoGather.ReadStaged<KeyValuePair<TKey, TValue>,
                KeyValuePairFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>, ConcurrentConstructor,
                ConcurrentDictionary<TKey, TValue>>(default, length, ref reader);
        }

        private readonly struct ConcurrentConstructor :
            INinoStagedTarget<KeyValuePair<TKey, TValue>, ConcurrentDictionary<TKey, TValue>>
        {
            public ConcurrentDictionary<TKey, TValue> Commit(KeyValuePair<TKey, TValue>[] pairs, int count)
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

        /// <summary>
        /// A new dictionary sized and configured as its constructor from the pairs makes it, its table filled as that
        /// constructor fills it, without locks (<see cref="ConcurrentTables.Builder{TKey,TValue}"/>), each key's
        /// bucket counted (hash flooding, <see cref="NinoSettings.MaxHashCollisions"/>). The first pair of the first
        /// dictionary of these types is added through its public API, to learn the type of its nodes.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ConcurrentDictionary<TKey, TValue> CreateConcurrentBuilt(int length, ref Reader reader)
        {
            var builds = new Builds(ConcurrentTables.Create<TKey, TValue>(length));
#if NET8_0_OR_GREATER
            if (length != 0 && IntPtr.Size == 8 &&
                ReadsConcurrentInPlace())
            {
                ref byte data = ref reader.ReadElements(length, Unsafe.SizeOf<KeyValuePair<TKey, TValue>>());
                builds.Add(MemoryMarshal.CreateReadOnlySpan(
                    ref Unsafe.As<byte, KeyValuePair<TKey, TValue>>(ref data), length));
                return builds.Concurrent;
            }
#endif
            if (NinoKind<TKeyFormatter>.ReadRuns || NinoKind<TValueFormatter>.ReadRuns)
            {
                Reader local = default;
                reader.CopyTo(ref local);
                NinoGather.ReadPairs<TKey, TValue, TKeyFormatter, TValueFormatter, Builds>(ref builds, length, ref local);
                local.CopyTo(ref reader);
            }
            else
                NinoGather.ReadAll<KeyValuePair<TKey, TValue>,
                    KeyValuePairFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>, Builds>(ref builds, length, ref reader);
            return builds.Concurrent;
        }

#if NET8_0_OR_GREATER
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool ReadsConcurrentInPlace() =>
            (typeof(TKey).IsPrimitive || typeof(TKey).IsEnum) &&
            RawFormatter.Is<TKey, TKeyFormatter>() && RawFormatter.Is<TValue, TValueFormatter>() &&
            NinoLayout<TKey>.CopiesAsIs && NinoLayout<TValue>.CopiesAsIs &&
            NinoGather.InPlace<KeyValuePair<TKey, TValue>, KeyValuePairFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>>() &&
            NinoBlockCollections.ReadSize<KeyValuePair<TKey, TValue>, KeyValuePairFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>>() > 0 &&
            NinoBlockPlan<KeyValuePair<TKey, TValue>, KeyValuePairFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>>.Bools == null;
#endif

        /// <summary>
        /// Its two arrays zipped into its pairs (<see cref="Zip"/>) and written through the gather, the one write of a
        /// run of pairs whatever the keys and values are (#350): pairs whose memory is their wire form zipped straight
        /// into the writer's buffer by the interleave kernels (the gather's in-place step, here on the caller's writer),
        /// the others a chunk at a time through the run loops. Out of line with the caller's writer by reference: that is
        /// a reference already (DictionaryLikeFormatter's), and by value its copies in and out cost the caller 5 stack
        /// accesses (asm.py: SortedList&lt;int, int&gt;).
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

            WriteSortedListItems(list, keys, values, count, ref writer);
            return true;
        }

        // Keep the split state and its outgoing arguments off the packed writer's frame.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteSortedListItems(SortedList<TKey, TValue> list, TKey[] keys, TValue[] values, int count,
            ref Writer writer)
        {
#if NET8_0_OR_GREATER
            if (NinoGathered.WritesNodes<TKeyFormatter, TValueFormatter>())
            {
                int key = NinoGathered.NodeKey<TKey, TKeyFormatter>();
                if (!typeof(TValue).IsValueType && NinoGathered.WritesNodes<TValueFormatter>() && key != NinoRun.NoKey)
                {
                    ref int version = ref CollectionFields.Version(list);
                    int before = Volatile.Read(ref version);
                    NinoGathered.WriteNodes<TValueFormatter, NinoSplitNodes>(
                        new(keys, Unsafe.As<object[]>(values), count, Unsafe.SizeOf<TKey>()), count, key, ref writer);
                    if (before != Volatile.Read(ref version))
                        NinoThrow.ModifiedDuringWrite();
                }
                else
                    NinoGathered.Enumerated<KeyValuePair<TKey, TValue>, IEnumerator<KeyValuePair<TKey, TValue>>>
                        .Write<KeyValuePairFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>>(
                            list.GetEnumerator(), count, ref writer, direct: true);
                return;
            }
#endif
            NinoGather.Write<KeyValuePair<TKey, TValue>,
                KeyValuePairFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>, Zip>(
                    new Zip(keys, values, count), count, ref writer);
        }

        /// <summary>
        /// A <see cref="SortedList{TKey,TValue}"/>'s keys and values where the formatter needs typed pairs.
        /// </summary>
        private struct Zip : INinoGatherSource<KeyValuePair<TKey, TValue>>
        {
            private readonly TKey[] _keys;
            private readonly TValue[] _values;
            private readonly int _count;
            private int _at;

            public Zip(TKey[] keys, TValue[] values, int count)
            {
                _keys = keys;
                _values = values;
                _count = count;
                _at = 0;
            }

            public int Fill(Span<KeyValuePair<TKey, TValue>> chunk)
            {
                int count = Math.Min(_count - _at, chunk.Length);
                // count is at most the arrays' lengths (checked by the caller).
                ref TKey key = ref Unsafe.Add(ref NinoUnsafe.GetArrayDataReference(_keys), _at);
                ref TValue value = ref Unsafe.Add(ref NinoUnsafe.GetArrayDataReference(_values), _at);
                ref var pair = ref System.Runtime.InteropServices.MemoryMarshal.GetReference(chunk);
                _at += count;
                for (int i = 0; i < count; i++)
                    Unsafe.Add(ref pair, i) = new KeyValuePair<TKey, TValue>(Unsafe.Add(ref key, i), Unsafe.Add(ref value, i));
                return count;
            }

            public void Finish()
            {
            }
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
            bool checkedLayout = ConcurrentTables.Plan<TKey, TValue>.Chained;
            bool direct = false;
#if NET8_0_OR_GREATER
            direct = NinoGathered.WritesNodes<TKeyFormatter, TValueFormatter>();
            if (checkedLayout && NinoGathered.WritesNodes<TValueFormatter>())
            {
                int key = NinoGathered.NodeKey<TKey, TKeyFormatter>();
                if (key != NinoRun.NoKey)
                {
                    var walk = ConcurrentTables.NodeWalk(concurrent, out int offset);
                    NinoGathered.WriteNodes<TValueFormatter, ConcurrentTables.BucketNodeWalk>(walk, -1,
                        key + (offset << 8), ref writer);
                    return;
                }
            }
#endif
            if (checkedLayout && !direct)
                NinoGather.Write<KeyValuePair<TKey, TValue>, KeyValuePairFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>,
                    ConcurrentTables.Pairs<TKey, TValue>>(new(concurrent), -1, ref writer);
            else
                NinoGathered.Enumerated<KeyValuePair<TKey, TValue>, IEnumerator<KeyValuePair<TKey, TValue>>>
                    .Write<KeyValuePairFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>>(
                        concurrent.GetEnumerator(), -1, ref writer, direct);
        }

        /// <summary>
        /// The pairs of a new dictionary filled as its constructor from the pairs fills it, without locks
        /// (<see cref="ConcurrentTables.Builder{TKey,TValue}"/>), each key's bucket counted. The first pair of the first
        /// dictionary of these types is added through its public API, to learn the type of its nodes.
        /// </summary>
        private struct Builds : INinoGatherTarget<KeyValuePair<TKey, TValue>>,
            NinoGather.INativeTarget<KeyValuePair<TKey, TValue>>, NinoGather.IPairTarget<TKey, TValue>
        {
            public readonly ConcurrentDictionary<TKey, TValue> Concurrent;
            private IntPtr _nodes;
            private ConcurrentTables.Builder<TKey, TValue> _builder;

            public Builds(ConcurrentDictionary<TKey, TValue> concurrent)
            {
                Concurrent = concurrent;
                _nodes = ConcurrentTables.Plan<TKey, TValue>.NodeType;
                _builder = _nodes != IntPtr.Zero ? new ConcurrentTables.Builder<TKey, TValue>(concurrent, _nodes) : default;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Add(Span<KeyValuePair<TKey, TValue>> chunk) => Add((ReadOnlySpan<KeyValuePair<TKey, TValue>>)chunk);

            public void Add(scoped ReadOnlySpan<KeyValuePair<TKey, TValue>> chunk) =>
                NinoGather.Deliver<KeyValuePair<TKey, TValue>, Builds>(ref this, chunk);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Add(KeyValuePair<TKey, TValue> pair) => Add(pair.Key, pair.Value);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Add(TKey key, TValue value)
            {
                if (NinoUnsafe.IsNull(key))
                    NinoThrow.NullKey(Concurrent);
                if (_nodes == IntPtr.Zero)
                    AddFirst(key, value);
                else if (!_builder.Add(key, value))
                    NinoThrow.DuplicateKey(Concurrent.GetType());
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            private void AddFirst(TKey key, TValue value)
            {
                // Empty, so it cannot hold the key yet.
                Concurrent.TryAdd(key, value);
                _nodes = ConcurrentTables.TypeOfNodes(Concurrent, key);
                ConcurrentTables.Plan<TKey, TValue>.NodeType = _nodes;
                _builder = new ConcurrentTables.Builder<TKey, TValue>(Concurrent, _nodes);
            }
        }

        /// <summary>A pair added through TryAdd, its key's bucket walked after (hash flooding).</summary>
        private struct TryAdd : INinoAdder<ConcurrentDictionary<TKey, TValue>, KeyValuePair<TKey, TValue>>
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Add(ConcurrentDictionary<TKey, TValue> target, KeyValuePair<TKey, TValue> pair)
            {
                if (NinoUnsafe.IsNull(pair.Key))
                    NinoThrow.NullKey(target);
                if (!target.TryAdd(pair.Key, pair.Value))
                    NinoThrow.DuplicateKey(target.GetType());
                ConcurrentTables.Added(target, pair.Key);
            }
        }

        /// <summary>
        /// Through TryAdd: its Count takes every lock, and the general path reads it per pair (27x slower).
        /// </summary>
        private static void ReadConcurrent(ConcurrentDictionary<TKey, TValue> concurrent, int length, ref Reader reader)
        {
            var adds = new NinoGather.Adds<ConcurrentDictionary<TKey, TValue>, KeyValuePair<TKey, TValue>, TryAdd>(
                concurrent);
            NinoGather.ReadAll<KeyValuePair<TKey, TValue>, KeyValuePairFormatter<TKey, TValue, TKeyFormatter,
                TValueFormatter>, NinoGather.Adds<ConcurrentDictionary<TKey, TValue>, KeyValuePair<TKey, TValue>,
                TryAdd>>(ref adds, length, ref reader);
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
            // The tree's comparer wraps the keys. The default comparison for value keys can inline directly.
            bool? ordered = typeof(TKey).IsValueType && SortedSetNodes.Layout != 0 &&
                            ReferenceEquals(dictionary.Comparer, Comparer<TKey>.Default)
                ? SortedSetTrees.IncreasingDefaultKeys(pairs, length)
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
            try
            {
                reader.UnsafeAdvance(NinoStringRuns.ReadInPlace(run, ref cursor, ref reader.Peek(), reader.Remaining));
            }
            catch
            {
                Array.Clear(values, 0, length);
                throw;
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
        /// (<see cref="Split"/>), a chunk at a time through the gather, or straight out of the data where their memory
        /// is their wire form (<see cref="SplitInPlace"/>), then published when the keys come in order under its
        /// comparer (as Nino writes them), whatever the keys and values are; otherwise, or where its layout is not
        /// known or the arrays would take far more memory than the data, added one by one.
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

            // Its own arrays when they are large enough (Clear cleared them), otherwise new ones; the list stays empty
            // until its size is published, so a read rejected half way leaves it empty.
            TKey[] keys = CollectionFields.Keys(list);
            TValue[] values = CollectionFields.Values(list);
            if (keys.Length < length)
                CollectionFields.Keys(list) = keys = new TKey[length];
            if (values.Length < length)
                CollectionFields.Values(list) = values = new TValue[length];
            int packedStride = (CanonicalRawItems && NinoLayout<TKey>.CopiesAsIs && NinoLayout<TValue>.CopiesAsIs) ||
                               SplitsInPlace
                ? Unsafe.SizeOf<TKey>() + Unsafe.SizeOf<TValue>()
                : 0;
            var split = new Split(list, keys, values);
            bool ordered = NinoGather.ReadProjected<KeyValuePair<TKey, TValue>,
                KeyValuePairFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>, Split>(ref split, length,
                packedStride, ref reader);
            FinishSortedList(list, keys, values, length, ordered);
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
            new Zip(keys, values, length).Fill(pairs);
            Array.Clear(keys, 0, length);
            Array.Clear(values, 0, length);
            AddEach(list, pairs, length);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void ReadPublicSortedList(SortedList<TKey, TValue> list, int length, ref Reader reader)
        {
            var adds = new NinoGather.Adds<SortedList<TKey, TValue>, KeyValuePair<TKey, TValue>, AddUnique>(list);
            NinoGather.ReadAll<KeyValuePair<TKey, TValue>,
                KeyValuePairFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>,
                NinoGather.Adds<SortedList<TKey, TValue>, KeyValuePair<TKey, TValue>, AddUnique>>(
                ref adds, length, ref reader);
        }

        /// <summary>The pairs of each chunk split into a <see cref="SortedList{TKey,TValue}"/>'s keys and values.</summary>
        private struct Split : NinoGather.IProjectedTarget<KeyValuePair<TKey, TValue>>
        {
            private readonly SortedList<TKey, TValue> _list;
            private readonly TKey[] _keys;
            private readonly TValue[] _values;
            private int _at;

            public Split(SortedList<TKey, TValue> list, TKey[] keys, TValue[] values)
            {
                _list = list;
                _keys = keys;
                _values = values;
                _at = 0;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public bool ReadPacked(ref byte source, int count) =>
                SplitInPlace(_keys, _values, ref source, count, CollectionFields.Comparer(_list));

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public bool Validate(int count) => InOrder(_keys, count, CollectionFields.Comparer(_list));

            public void Add(Span<KeyValuePair<TKey, TValue>> chunk)
            {
                // Every pair has its place: the arrays were sized for the count the reads stop at.
                ref TKey key = ref Unsafe.Add(ref NinoUnsafe.GetArrayDataReference(_keys), _at);
                ref TValue value = ref Unsafe.Add(ref NinoUnsafe.GetArrayDataReference(_values), _at);
                if ((uint)(_at + chunk.Length) > (uint)_keys.Length || (uint)(_at + chunk.Length) > (uint)_values.Length)
                    NinoThrow.EndOfData();
                _at += chunk.Length;
                ref var pair = ref System.Runtime.InteropServices.MemoryMarshal.GetReference(chunk);
                if (NinoGather.InPlace<KeyValuePair<TKey, TValue>,
                        KeyValuePairFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>>())
                {
                    NinoSimd.MovePairs<TKey, TValue, NinoSimd.UnpackPairs>(ref key, ref value, ref Unsafe.As<KeyValuePair<TKey, TValue>, byte>(ref pair),
                        chunk.Length);
                    return;
                }

                for (int n = chunk.Length; n > 0; n--)
                {
                    key = pair.Key;
                    value = pair.Value;
                    pair = ref Unsafe.Add(ref pair, 1);
                    key = ref Unsafe.Add(ref key, 1);
                    value = ref Unsafe.Add(ref value, 1);
                }
            }
        }

        private struct AddUnique : INinoAdder<SortedList<TKey, TValue>, KeyValuePair<TKey, TValue>>
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Add(SortedList<TKey, TValue> target, KeyValuePair<TKey, TValue> item) =>
                NinoCollections.AddUnique(target, item.Key, item.Value, target.Count);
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
            // Indexed from the first key, without a bounds check per key. An index, not a cursor: a cursor bumped
            // around the comparer's call was kept on the stack.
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
                return InOrder<DefaultOrder>(ref first, count, comparer);
            }

            return InOrder<CustomOrder>(ref first, count, comparer);
        }

        private readonly struct DefaultOrder { }
        private readonly struct CustomOrder { }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool InOrder<TOrder>(ref TKey first, int count, IComparer<TKey> comparer)
            where TOrder : struct
        {
            for (int i = 1; i < count; i++)
            {
                TKey previous = Unsafe.Add(ref first, i - 1);
                TKey current = Unsafe.Add(ref first, i);
                int order = typeof(TOrder) == typeof(DefaultOrder)
                    ? Comparer<TKey>.Default.Compare(previous, current)
                    : comparer.Compare(previous, current);
                if (order >= 0)
                    return false;
            }
            return true;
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
            => new NinoMapAdds<TKey, TValue, IDictionary<TKey, TValue>>(dictionary).Add(pairs.AsSpan(0, length));
    }
}
