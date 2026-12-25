using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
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
    /// order (.NET 8 and later, Mono and Unity, .NET Framework), checked against a dictionary with known contents (its
    /// int fields first, then its comparer as an address, then its chains read through the layout). The bucket is the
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
    /// String keys are left to the runtimes that protect the table themselves (.NET and .NET Framework switch to a
    /// randomized comparer after 100 collisions), as <see cref="HashTables"/> leaves them.
    /// </para>
    /// </summary>
    [SuppressMessage("ReSharper", "InconsistentNaming")]
    [SuppressMessage("ReSharper", "UnusedMember.Local")]
    internal static partial class ConcurrentTables
    {
#pragma warning disable CS0649, CS0169 // laid out only
        // ConcurrentDictionary<TKey, TValue>: .NET 10 and later, .NET 8 and 9, Mono and Unity (corefx's), .NET
        // Framework (the reference source's). Its own fields do not depend on TKey and TValue.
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

        private sealed class DictionaryFramework
        {
            public object m_tables;
            public object m_comparer;
            public bool m_growLockArray;
            public int m_keyRehashCount;
            public int m_budget;
            public object m_serializationArray;
            public int m_serializationConcurrencyLevel;
            public int m_serializationCapacity;
        }

        // Its table: buckets (an array of nodes, or of structs holding one), locks, a count per lock, and on .NET and
        // .NET Framework the comparer.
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

        private sealed class TablesFramework
        {
            public object m_buckets;
            public object m_locks;
            public object m_countPerLock;
            public object m_comparer;
        }
#pragma warning restore CS0649, CS0169

        /// <summary>
        /// A node of a bucket's chain, in the order of every known implementation (<c>_key</c>, <c>_value</c>,
        /// <c>_next</c>, <c>_hashcode</c>; .NET Framework's <c>m_</c> names): laid out as the real one, for the same
        /// <typeparamref name="TKey"/> and <typeparamref name="TValue"/>.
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

        // Hash codes as they are (.NET, -1) or masked to 31 bits (Mono, .NET Framework); 0: not found.
        private static readonly int Mask = Layout == null ? 0 : FindMask();

        /// <summary>Whether the chains of value-type nodes can be walked on this runtime.</summary>
        private static readonly bool Chains = Mask != 0;

        /// <summary>Whether the chains of nodes with references can be walked (checked separately, as their layout is).</summary>
        private static readonly bool ReferenceChains = Chains && ObjectTypes.Passes(CheckReferenceChains);

        // String keys of tables the runtime protects itself: .NET's and .NET Framework's ConcurrentDictionary switch to
        // a randomized comparer after 100 collisions. Mono and IL2CPP are not counted on.
#if NET8_0_OR_GREATER
        private const bool GuardsStrings = true;
#else
        private static readonly bool GuardsStrings =
            RuntimeInformation.FrameworkDescription.StartsWith(".NET", StringComparison.Ordinal);
#endif

        /// <summary>Where an array's first element is (as <see cref="ObjectFields.At{TField}"/> counts).</summary>
        private static readonly int ElementsAt = FindElements();

        // How the constructor from a collection configures a new dictionary: its lock count, whether it adds locks as
        // the table grows, and whether it sizes the buckets for the collection's count (.NET) or starts at 31 and
        // grows as it adds (Mono and Unity, .NET Framework).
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
            /// its buckets (<see cref="Pairs{TKey,TValue}"/>).
            /// </summary>
            public static readonly bool Chained = ElementsAt != 0 &&
                (RuntimeHelpers.IsReferenceOrContainsReferences<TKey>() ||
                 RuntimeHelpers.IsReferenceOrContainsReferences<TValue>()
                    ? ReferenceChains
                    : Chains);

            /// <summary>Whether a key the dictionary added has its bucket walked (<see cref="Walk{TKey,TValue}"/>).</summary>
            public static readonly bool Walks = !(typeof(TKey) == typeof(string) && GuardsStrings) && Chained;

            /// <summary>Whether a new dictionary is built here (<see cref="Builder{TKey,TValue}"/>).</summary>
            public static readonly bool Builds = Walks && ConcurrentTables.Builds;

            /// <summary>The type word of the nodes, taken from the first node a dictionary added itself.</summary>
            internal static IntPtr NodeType;
        }

        /// <summary>
        /// A new, empty dictionary configured as its constructor from <paramref name="count"/> pairs configures it,
        /// sized for them: where that constructor starts at 31 buckets and grows as it adds (Mono, .NET Framework),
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
        /// Reads pairs straight into the nodes of a new table. Staged first, a pair with references is stored once
        /// more, with a write barrier, and loaded back after the whole run: polymorphic values read 12% slower.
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
            if (NinoKind<TKeyFormatter>.ReadRuns || NinoKind<TValueFormatter>.ReadRuns)
            {
                Reader local = default;
                reader.CopyTo(ref local);
                NinoGather.ReadPairs<TKey, TValue, TKeyFormatter, TValueFormatter, Builder<TKey, TValue>>(
                    ref builder, count, ref local);
                local.CopyTo(ref reader);
            }
            else
                NinoGather.ReadAll<KeyValuePair<TKey, TValue>, KeyValuePairFormatter<TKey, TValue, TKeyFormatter,
                    TValueFormatter>, Builder<TKey, TValue>>(ref builder, count, ref reader);
            return dictionary;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Link<TKey, TValue, TStorage>(ConcurrentDictionary<TKey, TValue> dictionary, IntPtr nodeType,
            ref KeyValuePair<TKey, TValue> first, int count) where TStorage : struct
        {
            var builder = new Builder<TKey, TValue>(dictionary, nodeType);
            NinoGather.DeliverItems<KeyValuePair<TKey, TValue>, Builder<TKey, TValue>, TStorage>(
                ref builder, ref first, count, reverse: false);
        }

        /// <summary>
        /// Fills a new dictionary (<see cref="Create{TKey,TValue}"/>), not seen by any other thread, as its constructor
        /// from a collection fills it, without locks: each pair's node put at the head of its bucket and counted for its
        /// lock, after the bucket's chain is searched for the key and counted (more than
        /// <see cref="NinoSettings.MaxHashCollisions"/> other keys: <see cref="NinoDataException"/>). The table is not
        /// grown: it has a bucket per pair; a lock over its budget makes the next add grow it, as after the constructor.
        /// </summary>
        private readonly struct Builder<TKey, TValue> : NinoGather.INativeTarget<KeyValuePair<TKey, TValue>>,
            INinoGatherTarget<KeyValuePair<TKey, TValue>>, NinoGather.IPairTarget<TKey, TValue>
        {
            private readonly object _buckets;
            private readonly int[] _counts;
            private readonly IEqualityComparer<TKey> _comparer;
            private readonly IntPtr _nodeType;
            private readonly uint _length;
            private readonly ulong _lengthMultiplier;
            private readonly ulong _countsMultiplier;

            public Builder(ConcurrentDictionary<TKey, TValue> dictionary, IntPtr nodeType)
            {
                object tables = TablesOf(dictionary);
                _buckets = ObjectFields.At<object>(tables, BucketsAt);
                _counts = Unsafe.As<int[]>(ObjectFields.At<object>(tables, CountPerLockAt));
                _comparer = Comparer<TKey>(dictionary);
                _nodeType = nodeType;
                _length = (uint)Unsafe.As<Array>(_buckets).Length;
                if (FastMod)
                {
                    _lengthMultiplier = HashTables.FastModMultiplier(_length);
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

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Add(KeyValuePair<TKey, TValue> pair) => Add(pair.Key, pair.Value);

            public void Add(Span<KeyValuePair<TKey, TValue>> chunk)
            {
                var builder = this;
                NinoGather.Deliver<KeyValuePair<TKey, TValue>, Builder<TKey, TValue>>(ref builder, chunk);
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Add(TKey key, TValue value)
            {
                if (NinoUnsafe.IsNull(key))
                    NinoThrow.NullKey(typeof(ConcurrentDictionary<TKey, TValue>));
                if (!TryAdd(key, value))
                    NinoThrow.DuplicateKey(typeof(ConcurrentDictionary<TKey, TValue>));
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public bool TryAdd(TKey key, TValue value)
            {
                var comparer = _comparer;
                int hash = comparer == null ? EqualityComparer<TKey>.Default.GetHashCode(key) : comparer.GetHashCode(key);
                uint bucket = FastMod
                    ? HashTables.Bucket((uint)(hash & Mask), _length, _lengthMultiplier)
                    : (uint)(hash & Mask) % _length;
                ref object head = ref Unsafe.Add(ref ObjectFields.At<object>(_buckets, ElementsAt), (int)bucket);
                object next = head;
                if (next != null && !Unique(next, key, hash, comparer))
                    return false;

                var made = new Node<TKey, TValue> { _key = key, _value = value, _hashcode = hash };
                // A new node already ends the chain. Only collisions need a write barrier for _next.
                if (next != null)
                    made._next = next;

                if (FastMod)
                    Unsafe.Add(ref NinoUnsafe.GetArrayDataReference(_counts),
                        (int)HashTables.Bucket(bucket, (uint)_counts.Length, _countsMultiplier))++;
                else
                    _counts[(int)(bucket % (uint)_counts.Length)]++;

                ObjectTypes.Retype(made, _nodeType);
                head = made;
                return true;
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            private static bool Unique(object node, TKey key, int hash, IEqualityComparer<TKey> comparer)
            {
                int count = 0;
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

        /// <summary>Walks one table's live bucket heads in enumerator order, a chunk at a time.</summary>
        public struct Pairs<TKey, TValue> : INinoGatherSource<KeyValuePair<TKey, TValue>>
        {
            private readonly object _buckets;
            private readonly int _length;
            private int _next;
            private object _node;

            public Pairs(ConcurrentDictionary<TKey, TValue> dictionary)
            {
                _buckets = ObjectFields.At<object>(TablesOf(dictionary), BucketsAt);
                _length = Unsafe.As<Array>(_buckets).Length;
                _next = 0;
                _node = null;
            }

            // Keep the bucket cursor out of the writer's register allocation for this bounded step.
            [MethodImpl(MethodImplOptions.NoInlining)]
            public int Fill(Span<KeyValuePair<TKey, TValue>> chunk)
            {
                // An array of nodes, or of structs holding one (VolatileNode): either way one reference per bucket.
                ref object heads = ref ObjectFields.At<object>(_buckets, ElementsAt);
                int next = _next, length = _length;
                object node = _node;
                ref var at = ref System.Runtime.InteropServices.MemoryMarshal.GetReference(chunk);
                ref var first = ref at;
                ref var limit = ref Unsafe.Add(ref at, chunk.Length);
                bool referenceFree = !RuntimeHelpers.IsReferenceOrContainsReferences<KeyValuePair<TKey, TValue>>();
                int keyOffset = referenceFree ? CollectionFields.PairLayout<TKey, TValue>.Key : -1;
                int valueOffset = referenceFree ? CollectionFields.PairLayout<TKey, TValue>.Value : -1;
                while (!Unsafe.AreSame(ref at, ref limit))
                {
                    while (node == null && next < length)
                        node = Volatile.Read(ref Unsafe.Add(ref heads, next++));
                    if (node == null)
                        break;

                    var pair = Unsafe.As<Node<TKey, TValue>>(node);
                    if (referenceFree && keyOffset >= 0 && valueOffset >= 0)
                    {
                        ref byte entry = ref Unsafe.As<KeyValuePair<TKey, TValue>, byte>(ref at);
                        Unsafe.As<byte, TKey>(ref Unsafe.Add(ref entry, keyOffset)) = pair._key;
                        Unsafe.As<byte, TValue>(ref Unsafe.Add(ref entry, valueOffset)) = pair._value;
                    }
                    else
                        at = new KeyValuePair<TKey, TValue>(pair._key, pair._value);

                    at = ref Unsafe.Add(ref at, 1);
                    node = pair._next;
                }

                _next = next;
                _node = node;
                return (int)(Unsafe.ByteOffset(ref first, ref at).ToInt64() / Unsafe.SizeOf<KeyValuePair<TKey, TValue>>());
            }

            public void Finish()
            {
            }
        }

#if NET8_0_OR_GREATER
        internal struct BucketNodeWalk : INinoNodeWalk
        {
            private readonly object _buckets;
            private readonly int _length, _nextOffset, _valueOffset;
            private object _node;
            private int _bucket;

            public BucketNodeWalk(object buckets, int nextOffset, int valueOffset)
            {
                _buckets = buckets;
                _length = Unsafe.As<Array>(buckets).Length;
                _nextOffset = nextOffset;
                _valueOffset = valueOffset;
                _node = null;
                _bucket = 0;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public ref byte TakeValue()
            {
                object node = _node;
                if (node == null)
                {
                    ref object heads = ref ObjectFields.At<object>(_buckets, ElementsAt);
                    int next = _bucket;
                    while (node == null && next < _length)
                        node = Volatile.Read(ref Unsafe.Add(ref heads, next++));
                    _bucket = next;
                    if (node == null)
                        return ref Unsafe.NullRef<byte>();
                }

                _node = ObjectFields.At<object>(node, _nextOffset);
                return ref ObjectFields.At<byte>(node, _valueOffset);
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public ref byte Key(ref byte value, nint offset) => ref Unsafe.AddByteOffset(ref value, offset);

            public void Dispose() { }
        }

        internal static BucketNodeWalk NodeWalk<TKey, TValue>(ConcurrentDictionary<TKey, TValue> dictionary, out int offset)
        {
            offset = WordOffsets<TKey, TValue>.Key - WordOffsets<TKey, TValue>.Value;
            var buckets = ObjectFields.At<object>(TablesOf(dictionary), BucketsAt);
            return new BucketNodeWalk(buckets, WordOffsets<TKey, TValue>.Next, WordOffsets<TKey, TValue>.Value);
        }

        private static class WordOffsets<TKey, TValue>
        {
            private static readonly Node<TKey, TValue> Sample = new();
            internal static readonly int Key = ObjectFields.OffsetOf(Sample, ref Sample._key);
            internal static readonly int Value = ObjectFields.OffsetOf(Sample, ref Sample._value);
            internal static readonly int Next = ObjectFields.OffsetOf(Sample, ref Sample._next);
        }
#endif

        /// <summary>
        /// Learn the closed node type from one public insertion, outside the linking loop.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static IntPtr AddFirst<TKey, TValue, TStorage>(ConcurrentDictionary<TKey, TValue> dictionary,
            ref KeyValuePair<TKey, TValue> source) where TStorage : struct
        {
            KeyValuePair<TKey, TValue> first;
            if (typeof(TStorage) == typeof(NinoGather.Wire))
                first = NinoUnsafe.Read<KeyValuePair<TKey, TValue>>(ref Unsafe.As<KeyValuePair<TKey, TValue>, byte>(ref source));
            else
                first = source;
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
