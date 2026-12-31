using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Nino.Core.CompilerServices;
#if NET8_0_OR_GREATER
using System.Runtime.Intrinsics.X86;
#endif

namespace Nino.Core.Internal
{
    /// <summary>
    /// Hash flooding for <see cref="ConcurrentDictionary{TKey,TValue}"/>, as <see cref="HashTables"/> does it for
    /// <see cref="Dictionary{TKey,TValue}"/>: more than <see cref="NinoSettings.MaxHashCollisions"/> other keys in the
    /// bucket of a key read from the data are invalid data (keys built to collide, by hash code or by bucket, would make
    /// reading quadratic). The dictionary keeps its buckets in a private table, a linked list of nodes per bucket; where
    /// those are is found at startup, from mirror classes that declare the fields of each known implementation in its
    /// order (.NET 8 and later, Mono and Unity), checked against a dictionary with known contents (its int fields
    /// first, then its comparer as an address, then its chains read through the layout). The bucket is the
    /// hash code modulo the bucket count, masked to 31 bits or not (found at startup too). Where no layout matches,
    /// nothing is counted, and a new dictionary is built by its constructor from the pairs, as before.
    /// <para>
    /// A new dictionary is built here (<see cref="Builder{TKey,TValue}"/>), on every runtime where the layout and
    /// <see cref="ObjectTypes"/> are found and a dictionary built this way passes a check through the public API at
    /// startup: made empty by its constructor from a collection that only reports the pairs' count (sized and
    /// configured as before), then its nodes made as <see cref="ObjectTypes"/> makes objects and put at the heads of
    /// their buckets as the constructor puts them, without locks, each bucket's chain searched for the key and counted
    /// first. No public path gives a point between two of the constructor's adds to count at, and <c>TryAdd</c> takes
    /// a lock per pair (twice as slow on .NET 8). Built here, it is faster than the constructor on every runtime (no
    /// enumerator, lock or resize check per pair; Mono's constructor starts at 31 buckets and grows). Where the layout
    /// is found but the check fails, pairs are added through <c>TryAdd</c> and each bucket is walked after its add, as
    /// for a dictionary read into.
    /// </para>
    /// <para>
    /// String keys are left to the runtimes that protect the table themselves (<see cref="HashTables.GuardsStrings"/>).
    /// </para>
    /// </summary>
    [SuppressMessage("ReSharper", "InconsistentNaming")]
    [SuppressMessage("ReSharper", "UnusedMember.Local")]
    internal static partial class ConcurrentTables
    {
#pragma warning disable CS0649, CS0169 // laid out only
        // ConcurrentDictionary<TKey, TValue>: .NET 10 and later, .NET 8 and 9, Mono and Unity (corefx's). Its own fields
        // do not depend on TKey and TValue.
        private sealed class DictionaryCore10
        {
            public object _tables;
            public int _budget;
            public bool _growLockArray;
            public bool _comparerIsDefaultForClasses;
            public int _initialCapacity;
        }

        private sealed class DictionaryCore8
        {
            public object _tables;
            public int _budget;
            public bool _growLockArray;
            public bool _comparerIsDefaultForClasses;
        }

        private sealed class DictionaryMono
        {
            public object _tables;
            public object _comparer;
            public bool _growLockArray;
            public int _budget;
            public object _serializationArray;
            public int _serializationConcurrencyLevel;
            public int _serializationCapacity;
        }

        // Its table: buckets (an array of nodes, or of structs holding one), locks, a count per lock, and on .NET the
        // comparer.
        private sealed class TablesCore
        {
            public object _comparer;
            public object _buckets;
            public ulong _fastModBucketsMultiplier;
            public object _locks;
            public object _countPerLock;
        }

        private sealed class TablesMono
        {
            public object _buckets;
            public object _locks;
            public object _countPerLock;
        }
#pragma warning restore CS0649, CS0169

        /// <summary>
        /// A node of a bucket's chain, in the order of every known implementation (<c>_key</c>, <c>_value</c>,
        /// <c>_next</c>, <c>_hashcode</c>): laid out as the real one, for the same <typeparamref name="TKey"/> and
        /// <typeparamref name="TValue"/>.
        /// </summary>
        private sealed class Node<TKey, TValue>
        {
#pragma warning disable CS0649 // read through Unsafe.As
            public TKey _key;
            public TValue _value;
            public object _next;
            public int _hashcode;
#pragma warning restore CS0649
        }

        /// <summary>Where the fields are: offsets in the dictionary and its table; -1 for a comparer not there.</summary>
        private readonly struct Offsets
        {
            public readonly int Tables, DictionaryComparer, GrowLockArray, Buckets, Locks, CountPerLock, TablesComparer;

            public Offsets(int tables, int dictionaryComparer, int growLockArray, int buckets, int locks,
                int countPerLock, int tablesComparer)
            {
                Tables = tables;
                GrowLockArray = growLockArray;
                DictionaryComparer = dictionaryComparer;
                Buckets = buckets;
                Locks = locks;
                CountPerLock = countPerLock;
                TablesComparer = tablesComparer;
            }
        }

        // First, in textual order: the checks below use it.
        /// <summary>The comparer of every probe dictionary, found in the layouts by its address.</summary>
        private static readonly ProbeComparer Probe = new();

        private static readonly Offsets? Layout = Find();
        private static readonly int TablesAt = Layout?.Tables ?? 0;
        private static readonly int DictionaryComparerAt = Layout?.DictionaryComparer ?? -1;
        private static readonly int BucketsAt = Layout?.Buckets ?? 0;
        private static readonly int LocksAt = Layout?.Locks ?? 0;
        private static readonly int CountPerLockAt = Layout?.CountPerLock ?? 0;
        private static readonly int TablesComparerAt = Layout?.TablesComparer ?? -1;

        // Hash codes as they are (.NET, -1) or masked to 31 bits (Mono); 0: not found.
        private static readonly int Mask = Layout == null ? 0 : FindMask();

        /// <summary>Whether the chains of value-type nodes can be walked on this runtime.</summary>
        private static readonly bool Chains = Mask != 0;

        /// <summary>Whether the chains of nodes with references can be walked (checked separately, as their layout is).</summary>
        private static readonly bool ReferenceChains = Chains && ObjectTypes.Passes(CheckReferenceChains);

        /// <summary>Where an array's first element is (as <see cref="ObjectFields.At{TField}"/> counts).</summary>
        private static readonly int ElementsAt = FindElements();

        // How the constructor from a collection configures a new dictionary: its lock count, whether it adds locks as
        // the table grows, and whether it sizes the buckets for the collection's count (.NET) or starts at 31 and
        // grows as it adds (Mono and Unity).
        private static readonly ConcurrentDictionary<long, long> Configured =
            Layout == null ? null : new ConcurrentDictionary<long, long>(new Empty<long, long>(1000));
        private static readonly int DefaultLocks = Configured == null ? 0 : LocksOf(Configured);
        private static readonly bool GrowsLocks =
            Configured != null && ObjectFields.At<bool>(Configured, Layout.Value.GrowLockArray);
        private static readonly bool SizedByCount = Configured != null && BucketsOf(Configured).Length >= 1000;

        /// <summary>
        /// Whether a new dictionary is built here (<see cref="Builder{TKey,TValue}"/>): its nodes made as
        /// <see cref="ObjectTypes"/> makes objects, checked at startup through the public API.
        /// </summary>
        private static readonly bool Builds = Mask != 0 && ElementsAt != 0 && ObjectTypes.Usable &&
            ObjectTypes.Passes(CheckBuilt);

        /// <summary>What is decided from the key and value types alone, once per pair of types.</summary>
        public static class Plan<TKey, TValue>
        {
            /// <summary>
            /// Whether the chains of these nodes can be read on this runtime: a dictionary is then written by walking
            /// its buckets (<see cref="BucketNodeWalk{TLink}"/>).
            /// </summary>
            public static readonly bool Chained = ElementsAt != 0 &&
                (RuntimeHelpers.IsReferenceOrContainsReferences<TKey>() ||
                 RuntimeHelpers.IsReferenceOrContainsReferences<TValue>()
                    ? ReferenceChains
                    : Chains);

            /// <summary>Whether a key the dictionary added has its bucket walked (<see cref="Walk{TKey,TValue}"/>).</summary>
            public static readonly bool Walks = !(typeof(TKey) == typeof(string) && HashTables.GuardsStrings) && Chained;

            /// <summary>Whether a new dictionary is built here (<see cref="Builder{TKey,TValue}"/>).</summary>
            public static readonly bool Builds = Walks && ConcurrentTables.Builds;

            /// <summary>The type word of the nodes, taken from the first node a dictionary added itself.</summary>
            internal static IntPtr NodeType;
        }

        /// <summary>
        /// A new, empty dictionary configured as its constructor from <paramref name="count"/> pairs configures it,
        /// sized for them: where that constructor starts at 31 buckets and grows as it adds (Mono and Unity),
        /// made with as many buckets as pairs, as many locks as it takes and its lock growth set as it sets it.
        /// </summary>
        public static ConcurrentDictionary<TKey, TValue> Create<TKey, TValue>(int count)
        {
            if (SizedByCount || count <= 31)
                return new ConcurrentDictionary<TKey, TValue>(new Empty<TKey, TValue>(count));
            var dictionary = new ConcurrentDictionary<TKey, TValue>(DefaultLocks, count | 1);
            ObjectFields.At<bool>(dictionary, Layout.GetValueOrDefault().GrowLockArray) = GrowsLocks;
            return dictionary;
        }

        /// <summary>A collection that reports a count but holds nothing (<see cref="Create{TKey,TValue}"/>).</summary>
        private sealed class Empty<TKey, TValue> : ICollection<KeyValuePair<TKey, TValue>>
        {
            public Empty(int count) => Count = count;
            public int Count { get; }
            public bool IsReadOnly => true;

            public IEnumerator<KeyValuePair<TKey, TValue>> GetEnumerator() =>
                ((IEnumerable<KeyValuePair<TKey, TValue>>)Array.Empty<KeyValuePair<TKey, TValue>>()).GetEnumerator();

            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
            public void CopyTo(KeyValuePair<TKey, TValue>[] array, int arrayIndex) { }
            public void Add(KeyValuePair<TKey, TValue> item) => throw new NotSupportedException();
            public void Clear() => throw new NotSupportedException();
            public bool Contains(KeyValuePair<TKey, TValue> item) => false;
            public bool Remove(KeyValuePair<TKey, TValue> item) => throw new NotSupportedException();
        }

        private static object TablesOf(object dictionary) => ObjectFields.At<object>(dictionary, TablesAt);

        internal static Array BucketsOf(object dictionary) =>
            Unsafe.As<Array>(ObjectFields.At<object>(TablesOf(dictionary), BucketsAt));

        private static int LocksOf(object dictionary) =>
            Unsafe.As<object[]>(ObjectFields.At<object>(TablesOf(dictionary), LocksAt)).Length;

        /// <summary>Links a complete run into an unpublished table, in wire order.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ConcurrentDictionary<TKey, TValue> Build<TKey, TValue, TStorage>(
            ref KeyValuePair<TKey, TValue> first, int count) where TStorage : struct =>
            Build<TKey, TValue, TStorage>(ref first, count, ref Plan<TKey, TValue>.NodeType);

        // The startup probe must not initialize Plan while its Builds flag is still being decided.
        private static ConcurrentDictionary<TKey, TValue> Build<TKey, TValue, TStorage>(
            ref KeyValuePair<TKey, TValue> first, int count, ref IntPtr cachedType) where TStorage : struct
        {
            var dictionary = Create<TKey, TValue>(count);
            if (count == 0)
                return dictionary;

            var nodeType = cachedType;
            if (nodeType == IntPtr.Zero)
            {
                nodeType = AddFirst<TKey, TValue, TStorage>(dictionary, ref first);
                cachedType = nodeType;
                first = ref Unsafe.Add(ref first, 1);
                count--;
            }

            Link<TKey, TValue, TStorage>(dictionary, nodeType, ref first, count);
            return dictionary;
        }

        /// <summary>
        /// Reads keys and values straight into the nodes of a new table. Staged first, a pair with references is stored
        /// once more, with a write barrier, and loaded back after the whole run: polymorphic values read 12% slower.
        /// The table's node type is known (<see cref="Plan{TKey,TValue}.NodeType"/>).
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static ConcurrentDictionary<TKey, TValue> Read<TKey, TValue, TKeyFormatter, TValueFormatter>(
            int count, ref Reader reader)
            where TKeyFormatter : struct, INinoFormatter<TKey>
            where TValueFormatter : struct, INinoFormatter<TValue>
        {
            var dictionary = Create<TKey, TValue>(count);
            var builder = new Builder<TKey, TValue>(dictionary, Plan<TKey, TValue>.NodeType);
            var pairs = new NinoPairReads<TKey, TValue, TKeyFormatter, TValueFormatter>(count, ref reader);
            for (int i = 0; i < count; i++)
            {
                var node = new Node<TKey, TValue>();
                pairs.Next(i, ref node._key, ref node._value);
                builder.Add(node);
            }
            pairs.Close(ref reader);
            return dictionary;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Link<TKey, TValue, TStorage>(ConcurrentDictionary<TKey, TValue> dictionary, IntPtr nodeType,
            ref KeyValuePair<TKey, TValue> first, int count) where TStorage : struct
        {
            var builder = new Builder<TKey, TValue>(dictionary, nodeType);
            for (; count > 0; count--)
            {
                // Before the pair is loaded: over the allocation it would live in the stack.
                var node = new Node<TKey, TValue>();
                var pair = Load<TKey, TValue, TStorage>(ref first);
                node._key = pair.Key;
                node._value = pair.Value;
                builder.Add(node);
                first = ref Unsafe.Add(ref first, 1);
            }
        }

        /// <summary>Pairs in an array, whose items are aligned, or in the data, where they are at any address.</summary>
        internal readonly struct Decoded { }
        internal readonly struct Wire { }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static KeyValuePair<TKey, TValue> Load<TKey, TValue, TStorage>(ref KeyValuePair<TKey, TValue> pair)
            where TStorage : struct
        {
            if (typeof(TStorage) == typeof(Wire))
                return NinoUnsafe.Read<KeyValuePair<TKey, TValue>>(ref Unsafe.As<KeyValuePair<TKey, TValue>, byte>(ref pair));
            return pair;
        }

        /// <summary>
        /// Fills a new dictionary (<see cref="Create{TKey,TValue}"/>), not seen by any other thread, as its constructor
        /// from a collection fills it, without locks: each pair's node put at the head of its bucket and counted for its
        /// lock, after the bucket's chain is searched for the key and counted (more than
        /// <see cref="NinoSettings.MaxHashCollisions"/> other keys: <see cref="NinoDataException"/>). The table is not
        /// grown: it has a bucket per pair; a lock over its budget makes the next add grow it, as after the constructor.
        /// </summary>
        private readonly struct Builder<TKey, TValue>
        {
            private readonly object _buckets;
            private readonly int[] _counts;
            private readonly IEqualityComparer<TKey> _comparer;
            private readonly IntPtr _nodeType;
            private readonly ulong _lengthMultiplier;
            private readonly ulong _countsMultiplier;

            // Inlined, so that the fields can stay in registers over the loop that adds.
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public Builder(ConcurrentDictionary<TKey, TValue> dictionary, IntPtr nodeType)
            {
                object tables = TablesOf(dictionary);
                _buckets = ObjectFields.At<object>(tables, BucketsAt);
                _counts = Unsafe.As<int[]>(ObjectFields.At<object>(tables, CountPerLockAt));
                _comparer = Comparer<TKey>(dictionary);
                _nodeType = nodeType;
                if (FastMod)
                {
                    _lengthMultiplier = HashTables.FastModMultiplier((uint)Unsafe.As<object[]>(_buckets).Length);
                    _countsMultiplier = HashTables.FastModMultiplier((uint)_counts.Length);
                }
            }

            /// <summary>
            /// Whether the bucket and its lock are found by fast modulo (two divisions per key otherwise), as
            /// HashTables fills HashSet and Dictionary, with the same remainders as the dictionary's own: on x64 only.
            /// Constant-folded by the JIT. On Arm64 it made reads 1.1% slower (Neoverse-N2), its divisions being cheap.
            /// </summary>
            private static bool FastMod
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
#if NET8_0_OR_GREATER
                get => X86Base.X64.IsSupported;
#else
                get => false;
#endif
            }

            /// <summary>
            /// The first node of a bucket. Found again for the store: from an address in a local the JIT takes the write
            /// barrier that first checks whether the address is in the heap.
            /// </summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private ref object Head(uint bucket) =>
                ref Unsafe.Add(ref ObjectFields.At<object>(_buckets, ElementsAt), (int)bucket);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static uint Remainder(uint value, uint length, ulong multiplier) =>
                FastMod ? (uint)HashTables.FastBucket(value, length, multiplier) : value % length;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Add(Node<TKey, TValue> node)
            {
                if (NinoUnsafe.IsNull(node._key))
                    NinoThrow.NullKey(typeof(ConcurrentDictionary<TKey, TValue>));
                if (!TryAdd(node))
                    NinoThrow.DuplicateKey(typeof(ConcurrentDictionary<TKey, TValue>));
            }

            /// <summary>
            /// Links a new node that holds its key and value, unless its bucket has the key. The search takes all it
            /// needs from the node: over its call, which most keys do not make, every other value would be stored to
            /// the stack and loaded again for each pair.
            /// </summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public bool TryAdd(Node<TKey, TValue> node)
            {
                TKey key = node._key;
                int hash = _comparer == null ? EqualityComparer<TKey>.Default.GetHashCode(key) : _comparer.GetHashCode(key);
                node._hashcode = hash;
                uint bucket = Remainder((uint)(hash & Mask), (uint)Unsafe.As<object[]>(_buckets).Length, _lengthMultiplier);
                object next = Head(bucket);
                // A new node already ends the chain. Only collisions need a write barrier for _next.
                if (next != null)
                {
                    node._next = next;
                    if (!Unique(node, _comparer))
                        return false;
                }

                uint counted = Remainder(bucket, (uint)_counts.Length, _countsMultiplier);
                Unsafe.Add(ref NinoUnsafe.GetArrayDataReference(_counts), (int)counted)++;
                ObjectTypes.Retype(node, _nodeType);
                Head(bucket) = node;
                return true;
            }

            /// <summary>Whether no node after <paramref name="added"/> has its key; counts them.</summary>
            [MethodImpl(MethodImplOptions.NoInlining)]
            private static bool Unique(Node<TKey, TValue> added, IEqualityComparer<TKey> comparer)
            {
                TKey key = added._key;
                int hash = added._hashcode, count = 0;
                object node = added._next;
                do
                {
                    var other = Unsafe.As<Node<TKey, TValue>>(node);
                    if (other._hashcode == hash && (comparer == null
                            ? EqualityComparer<TKey>.Default.Equals(other._key, key)
                            : comparer.Equals(other._key, key)))
                        return false;
                    count++;
                    node = other._next;
                } while (node != null);

                if (count > NinoLimits.MaxHashCollisions)
                    NinoThrow.HashFlood(typeof(ConcurrentDictionary<TKey, TValue>));
                return true;
            }
        }

        /// <summary>
        /// The nodes of one table's buckets in enumerator order. Nothing more than this is alive over the loop of a
        /// write: with one value more (the key's offset, an address or an end for the buckets kept here) x64 kept the
        /// walk's place in the stack, 2 to 5 loads and stores a pair. The place is a byte offset of the native size:
        /// one addition a bucket, and Apple's CPUs take a cycle to copy a 32-bit register.
        /// </summary>
        private struct BucketNodeWalk<TLink> : INinoNodeWalk where TLink : struct, NinoNodes.IPairLink
        {
            private readonly object _buckets;
            private readonly TLink _link;
            private object _node;
            private nint _at;

            public BucketNodeWalk(object buckets, TLink link)
            {
                _buckets = buckets;
                _link = link;
                _node = null;
                _at = ElementsAt;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public bool TryTake(out object node)
            {
                // Asked for on every way through a loop, so that the JIT takes it out of it.
                nint end = ElementsAt + (nint)Unsafe.As<object[]>(_buckets).Length * IntPtr.Size;
                if (_node != null)
                {
                    node = _node;
                }
                else
                {
                    // A local of the scan's own: where the loop has no register for the walk's place, x64 stored and
                    // loaded it for each empty bucket, 30 of them in a small dictionary (one pair of an int and a
                    // string: 248 cycles, 99 so). A for, not a do: once most tables had been full, the JIT moved a do's
                    // test of the end out of the loop, a second taken jump for each empty bucket (one polymorphic value
                    // on Arm64: 1.4 times the cycles).
                    nint at = _at;
                    node = null;
                    for (; node == null; at += IntPtr.Size)
                    {
                        if (at == end)
                            return false;
                        // Published with a release: what is read through it needs no acquire.
                        node = ObjectFields.At<object>(_buckets, at);
                    }

                    _at = at;
                }

                _node = _link.Next(node);
                return true;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public ref byte Value(object node) => ref _link.Value(node);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public ref byte Key(object node, nint offset) => ref _link.Key(node, offset);
        }

        /// <summary>A node of values without references, over which no code is shared: the JIT folds its offsets.</summary>
        private readonly struct ValueLink<TKey, TValue> : NinoNodes.IPairLink
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public object Next(object node) => Unsafe.As<Node<TKey, TValue>>(node)._next;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public ref byte Value(object node) =>
                ref Unsafe.As<TValue, byte>(ref Unsafe.As<Node<TKey, TValue>>(node)._value);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public ref byte Key(object node, nint offset) =>
                ref Unsafe.As<TKey, byte>(ref Unsafe.As<Node<TKey, TValue>>(node)._key);
        }

        /// <summary>Writes the pairs of a dictionary whose chains can be read (<see cref="Plan{TKey,TValue}.Chained"/>).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write<TKey, TValue, TKeyFormatter, TValueFormatter>(
            ConcurrentDictionary<TKey, TValue> dictionary, ref Writer writer)
            where TKeyFormatter : struct, INinoFormatter<TKey>
            where TValueFormatter : struct, INinoFormatter<TValue>
        {
            var buckets = ObjectFields.At<object>(TablesOf(dictionary), BucketsAt);
            int key = WordOffsets<TKey, TValue>.Key - WordOffsets<TKey, TValue>.Value;
            if (!RuntimeHelpers.IsReferenceOrContainsReferences<KeyValuePair<TKey, TValue>>())
                NinoNodes.Write<TKey, TValue, TKeyFormatter, TValueFormatter, BucketNodeWalk<ValueLink<TKey, TValue>>>(
                    new BucketNodeWalk<ValueLink<TKey, TValue>>(buckets, default), -1, key, ref writer);
            else
                NinoNodes.Write<TKey, TValue, TKeyFormatter, TValueFormatter, BucketNodeWalk<NinoNodes.OffsetLink>>(
                    new BucketNodeWalk<NinoNodes.OffsetLink>(buckets, new NinoNodes.OffsetLink(
                        WordOffsets<TKey, TValue>.Next, WordOffsets<TKey, TValue>.Value)), -1, key, ref writer);
        }

        private static class WordOffsets<TKey, TValue>
        {
            private static readonly Node<TKey, TValue> Sample = new();
            internal static readonly int Key = ObjectFields.OffsetOf(Sample, ref Sample._key);
            internal static readonly int Value = ObjectFields.OffsetOf(Sample, ref Sample._value);
            internal static readonly int Next = ObjectFields.OffsetOf(Sample, ref Sample._next);
        }

        /// <summary>
        /// Learn the closed node type from one public insertion, outside the linking loop.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static IntPtr AddFirst<TKey, TValue, TStorage>(ConcurrentDictionary<TKey, TValue> dictionary,
            ref KeyValuePair<TKey, TValue> source) where TStorage : struct
        {
            var first = Load<TKey, TValue, TStorage>(ref source);
            if (NinoUnsafe.IsNull(first.Key))
                NinoThrow.NullKey(dictionary);
            dictionary.TryAdd(first.Key, first.Value);
            return ObjectTypes.TypeOf(Head(dictionary, first.Key));
        }

        /// <summary>
        /// After <paramref name="dictionary"/> added <paramref name="key"/>, read from the data: throws when more than
        /// <see cref="NinoSettings.MaxHashCollisions"/> other keys share its bucket (<see cref="Plan{TKey,TValue}.Walks"/>).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Added<TKey, TValue>(ConcurrentDictionary<TKey, TValue> dictionary, TKey key)
        {
            if (Plan<TKey, TValue>.Walks)
                Walk(dictionary, key);
        }

        /// <summary>Walks the bucket of <paramref name="key"/>, which the dictionary added.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void Walk<TKey, TValue>(ConcurrentDictionary<TKey, TValue> dictionary, TKey key)
        {
            object node = Head(dictionary, key);
            // The key's own node included.
            int left = NinoLimits.MaxHashCollisions + 1;
            for (; node != null; node = Unsafe.As<Node<TKey, TValue>>(node)._next)
                if (--left < 0)
                    NinoThrow.HashFlood(dictionary.GetType());
        }

        /// <summary>The dictionary's comparer (null: <see cref="EqualityComparer{T}.Default"/>).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static IEqualityComparer<TKey> Comparer<TKey>(object dictionary) =>
            TablesComparerAt >= 0
                ? ObjectFields.At<IEqualityComparer<TKey>>(TablesOf(dictionary), TablesComparerAt)
                : ObjectFields.At<IEqualityComparer<TKey>>(dictionary, DictionaryComparerAt);

        /// <summary>The first node of the bucket <paramref name="key"/> is in.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static object Head<TKey, TValue>(ConcurrentDictionary<TKey, TValue> dictionary, TKey key)
        {
            var comparer = Comparer<TKey>(dictionary);
            int hash = comparer == null ? EqualityComparer<TKey>.Default.GetHashCode(key) : comparer.GetHashCode(key);
            // An array of nodes, or of structs holding one (VolatileNode): either way one reference per bucket.
            var buckets = Unsafe.As<object[]>(ObjectFields.At<object>(TablesOf(dictionary), BucketsAt));
            return buckets[(int)((uint)(hash & Mask) % (uint)buckets.Length)];
        }
    }
}
