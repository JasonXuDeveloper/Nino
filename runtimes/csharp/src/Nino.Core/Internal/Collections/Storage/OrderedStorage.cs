#if NET10_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Nino.Core.CompilerServices;

namespace Nino.Core.Internal
{
    /// <summary>
    /// An <see cref="OrderedDictionary{TKey,TValue}"/>'s entries: a dense array in insertion order, with a hash table's
    /// buckets and chains. Written as one run of pairs, and filled and then linked as a dictionary's
    /// (<see cref="NinoEntries{TEntry,TFormatter,TTable}"/> over <see cref="Table{TKey,TValue}"/>).
    /// </summary>
    internal static class OrderedStorage
    {
        /// <summary>
        /// Whether entries filled and linked here are, field for field, those the runtime makes, for keys it hashes
        /// itself and for strings, which it hashes with a comparer of its own.
        /// </summary>
        internal static readonly bool Usable = ObjectTypes.Passes(() => ObjectTypes.CanProbeCoreClr(10) &&
            LinksAsTheRuntime(new[] { 7, 10, 13, -2 }) && LinksAsTheRuntime(new[] { "a", "b", "", "nino" }));

        /// <summary><see cref="Usable"/>, and this closed type's entries are laid out as their mirror.</summary>
        internal static class Plan<TKey, TValue>
        {
            internal static readonly bool Usable =
                OrderedStorage.Usable && ObjectTypes.Passes(Fields<TKey, TValue>.Check);
        }

        private static bool LinksAsTheRuntime<TKey>(TKey[] keys)
        {
            var expected = new OrderedDictionary<TKey, int>(keys.Length);
            for (int i = 0; i < keys.Length; i++)
                expected.Add(keys[i], i + 100);
            if (!Fields<TKey, int>.Check())
                return false;

            var map = new OrderedDictionary<TKey, int>();
            var table = new Table<TKey, int>(map, keys.Length);
            var entries = Fields<TKey, int>.Entries(map);
            for (int i = 0; i < keys.Length; i++)
                (entries[i].Key, entries[i].Value) = (keys[i], i + 100);
            table.Link(keys.Length);

            var known = Fields<TKey, int>.Entries(expected);
            for (int i = 0; i < keys.Length; i++)
                if (!EqualityComparer<TKey>.Default.Equals(known[i].Key, keys[i]) || known[i].Value != i + 100 ||
                    known[i].HashCode != entries[i].HashCode || known[i].Next != entries[i].Next ||
                    map.IndexOf(keys[i]) != i || !map.GetAt(i).Equals(expected.GetAt(i)))
                    return false;
            return map.Count == keys.Length &&
                   Fields<TKey, int>.Buckets(map).AsSpan().SequenceEqual(Fields<TKey, int>.Buckets(expected));
        }

        /// <summary>
        /// The fields of the map, by name and exact type where they can be named. The runtime's entry holds its link
        /// before its hash code: in the <see cref="CollectionFields.MapEntry{TKey,TValue}"/> it is read through, only
        /// the key and the value are what their names say, and the two integers are each other's
        /// (<see cref="Table{TKey,TValue}.Link"/>).
        /// </summary>
        private static class Fields<TKey, TValue>
        {
            private const BindingFlags Instance =
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

            // The entry is a private type, which no accessor names.
            private static readonly FieldInfo EntriesField =
                typeof(OrderedDictionary<TKey, TValue>).GetField("_entries", Instance);

            private static readonly int EntriesAt =
                ObjectFields.OffsetOfField<object>(new OrderedDictionary<TKey, TValue>(), EntriesField);

            [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_count")]
            internal static extern ref int Count(OrderedDictionary<TKey, TValue> map);

            [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_version")]
            internal static extern ref int Version(OrderedDictionary<TKey, TValue> map);

            [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_buckets")]
            internal static extern ref int[] Buckets(OrderedDictionary<TKey, TValue> map);

            [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_comparer")]
            internal static extern ref IEqualityComparer<TKey> Comparer(OrderedDictionary<TKey, TValue> map);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal static CollectionFields.MapEntry<TKey, TValue>[] Entries(OrderedDictionary<TKey, TValue> map) =>
                Unsafe.As<CollectionFields.MapEntry<TKey, TValue>[]>(ObjectFields.At<object>(map, EntriesAt));

            [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "Missing metadata declines the probe.")]
            internal static bool Check()
            {
                var map = new OrderedDictionary<TKey, TValue>(3);
                if (EntriesField.GetValue(map) is not Array array || array.Length != map.EnsureCapacity(0) ||
                    !ObjectFields.Holds(map, EntriesAt, array) || Count(map) != 0 ||
                    Buckets(map).Length != array.Length)
                    return false;

                object entry = array.GetValue(0);
                var type = entry.GetType();
                CollectionFields.MapEntry<TKey, TValue> mirror = default;
                int first = CollectionFields.Distance(
                    ref Unsafe.As<CollectionFields.MapEntry<TKey, TValue>, byte>(ref mirror),
                    ref Unsafe.As<int, byte>(ref mirror.HashCode));
                int start = ObjectFields.OffsetOfField<int>(entry, type.GetField("Next", Instance)) - first;
                return type.GetFields(Instance).Length == 4 &&
                       SizeOf(type) == Unsafe.SizeOf<CollectionFields.MapEntry<TKey, TValue>>() &&
                       ObjectFields.OffsetOfField<uint>(entry, type.GetField("HashCode", Instance)) ==
                       start + first + sizeof(int) &&
                       ObjectFields.OffsetOfField<TKey>(entry, type.GetField("Key", Instance)) ==
                       start + CollectionFields.MapEntry<TKey, TValue>.KeyOffset &&
                       ObjectFields.OffsetOfField<TValue>(entry, type.GetField("Value", Instance)) ==
                       start + CollectionFields.MapEntry<TKey, TValue>.ValueOffset;
            }

            private static int SizeOf(Type type)
            {
                if (!RuntimeFeature.IsDynamicCodeSupported)
                    return 0;
                var size = new DynamicMethod(nameof(SizeOf), typeof(int), Type.EmptyTypes, typeof(ObjectFields).Module,
                    skipVisibility: true);
                var il = size.GetILGenerator();
                il.Emit(OpCodes.Sizeof, type);
                il.Emit(OpCodes.Ret);
                return ((Func<int>)size.CreateDelegate(typeof(Func<int>)))();
            }
        }

        /// <summary>Writes the count and the pairs of a map (not empty) as one run of its entries.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void Write<TKey, TValue, TKeyFormatter, TValueFormatter>(OrderedDictionary<TKey, TValue> map,
            ref Writer writer)
            where TKeyFormatter : struct, INinoFormatter<TKey>
            where TValueFormatter : struct, INinoFormatter<TValue>
        {
            int version = Fields<TKey, TValue>.Version(map);
            int count = Fields<TKey, TValue>.Count(map);
            var entries = Fields<TKey, TValue>.Entries(map);
            if ((uint)count > (uint)entries.Length)
                NinoThrow.ModifiedDuringWrite();
            var run = CollectionFields.Run(entries, count);
            if (NinoItems.Pair<TKey, TValue, TKeyFormatter, TValueFormatter>())
            {
                writer.WriteLength(count);
                NinoItems.Write<TKey, TValue, TKeyFormatter, TValueFormatter>(run,
                    CollectionFields.MapEntry<TKey, TValue>.KeyOffset,
                    CollectionFields.MapEntry<TKey, TValue>.ValueOffset, ref writer);
            }
            else
                NinoRuns.Write<CollectionFields.MapEntry<TKey, TValue>,
                    NinoMapEntryFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>>(run, count, ref writer);
            // A key's or a value's formatter can change the map.
            if (Fields<TKey, TValue>.Version(map) != version)
                NinoThrow.ModifiedDuringWrite();
        }

        /// <summary>
        /// Whether <paramref name="map"/>, empty, takes <paramref name="count"/> pairs (not 0) in its entries: with the
        /// default comparer, and entries in proportion to the data left. In Untrusted mode string keys are added one by
        /// one, as a dictionary's are, so that the runtime randomizes their hashing as soon as they collide.
        /// </summary>
        internal static bool CanFill<TKey, TValue>(OrderedDictionary<TKey, TValue> map, int count, int remaining) =>
            Plan<TKey, TValue>.Usable && ReferenceEquals(map.Comparer, EqualityComparer<TKey>.Default) &&
            !(typeof(TKey) == typeof(string) && NinoLimits.Untrusted) &&
            NinoElements.Fits(count, Unsafe.SizeOf<CollectionFields.MapEntry<TKey, TValue>>(), remaining);

        /// <summary>
        /// Reads <paramref name="count"/> pairs into a map <see cref="CanFill{TKey,TValue}"/> accepted. It counts none
        /// of them before every one is read and linked; a rejected read leaves it empty.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void Read<TKey, TValue, TKeyFormatter, TValueFormatter>(OrderedDictionary<TKey, TValue> map,
            int count, ref Reader reader)
            where TKeyFormatter : struct, INinoFormatter<TKey>
            where TValueFormatter : struct, INinoFormatter<TValue>
        {
            var table = new Table<TKey, TValue>(map, count);
            if (NinoItems.Pair<TKey, TValue, TKeyFormatter, TValueFormatter>())
                reader.UnsafeAdvance(ReadCursor<TKey, TValue, TKeyFormatter, TValueFormatter>(table, count,
                    ref reader.Peek(), reader.Remaining));
            else
                NinoEntries<CollectionFields.MapEntry<TKey, TValue>, NinoMapEntryFormatter<TKey, TValue, TKeyFormatter,
                    TValueFormatter>, Table<TKey, TValue>>.Read(table, count, ref reader);
        }

        private static int ReadCursor<TKey, TValue, TKeyFormatter, TValueFormatter>(Table<TKey, TValue> table, int count,
            ref byte data, int available)
            where TKeyFormatter : struct, INinoFormatter<TKey>
            where TValueFormatter : struct, INinoFormatter<TValue>
        {
            bool linked = false;
            try
            {
                var run = table.Run(count);
                int read = NinoKind<TKeyFormatter>.IsString && NinoKind<TValueFormatter>.IsString
                    ? NinoItems.ReadStringEntries(in run, ref data, available)
                    : NinoItems.Read<TKey, TValue, TKeyFormatter, TValueFormatter, NinoStringRuns.FreshEntries>(in run,
                        CollectionFields.MapEntry<TKey, TValue>.KeyOffset,
                        CollectionFields.MapEntry<TKey, TValue>.ValueOffset, ref data, available, default);
                table.Link(count);
                linked = true;
                return read;
            }
            finally
            {
                if (!linked)
                    table.Unlink();
            }
        }

        /// <summary>The map's own layer under <see cref="NinoEntries{TEntry,TFormatter,TTable}"/>: an empty map with
        /// room for the pairs about to be read.</summary>
        private readonly struct Table<TKey, TValue> : INinoHashTable<CollectionFields.MapEntry<TKey, TValue>>
        {
            private readonly OrderedDictionary<TKey, TValue> _map;
            private readonly CollectionFields.MapEntry<TKey, TValue>[] _entries;
            private readonly int _version;

            internal Table(OrderedDictionary<TKey, TValue> map, int count)
            {
                map.EnsureCapacity(count);
                _map = map;
                _entries = Fields<TKey, TValue>.Entries(map);
                _version = Fields<TKey, TValue>.Version(map);
            }

            public bool CanInsert(int count) => true;

            public bool Walks => false;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public NinoRun Run(int count) => CollectionFields.Run(_entries, count);

            /// <summary>
            /// Hashes and links the entries, then counts them. A key twice is invalid data, and so is a map that a
            /// nested read reached and added to, which the count of pairs added one by one took for one. So are too
            /// many keys in a bucket, but for strings: the runtime randomizes their hashing instead.
            /// </summary>
            public void Link(int count)
            {
                if (Fields<TKey, TValue>.Version(_map) != _version)
                    NinoThrow.DuplicateKey(_map.GetType());
                if (!TryLink(_entries.AsSpan(0, count)))
                {
                    if (typeof(TKey) != typeof(string))
                        NinoThrow.HashFlood(_map.GetType());
                    AddEach(count);
                    return;
                }

                Fields<TKey, TValue>.Count(_map) = count;
                Fields<TKey, TValue>.Version(_map) += count;
            }

            private bool TryLink(Span<CollectionFields.MapEntry<TKey, TValue>> entries)
            {
                var buckets = Fields<TKey, TValue>.Buckets(_map);
                // Null for a value type's default comparer; for strings the runtime's own, which hashes as no public
                // comparer does.
                var comparer = Fields<TKey, TValue>.Comparer(_map);
                ulong multiplier = HashTables.FastModMultiplier((uint)buckets.Length);
                // As HashTables does: the runtime gives up on a string's hashing after 100 collisions.
                int limit = typeof(TKey) == typeof(string)
                    ? Math.Min(NinoLimits.MaxHashCollisions, 100)
                    : NinoLimits.MaxHashCollisions;
                for (int i = 0; i < entries.Length; i++)
                {
                    ref var entry = ref entries[i];
                    TKey key = entry.Key;
                    if (NinoUnsafe.IsNull(key))
                        NinoThrow.NullKey(_map);
                    int hash = comparer == null
                        ? EqualityComparer<TKey>.Default.GetHashCode(key)
                        : comparer.GetHashCode(key);
                    // A bucket holds its first entry's index + 1; -1 ends a chain.
                    ref int bucket = ref buckets[HashTables.Bucket((uint)hash, (uint)buckets.Length, multiplier)];
                    int head = bucket - 1;
                    int left = limit;
                    for (int other = head; other >= 0; other = entries[other].HashCode)
                    {
                        if (--left < 0)
                            return false;
                        ref var linked = ref entries[other];
                        if (linked.Next == hash && (comparer == null
                                ? EqualityComparer<TKey>.Default.Equals(linked.Key, key)
                                : comparer.Equals(linked.Key, key)))
                            NinoThrow.DuplicateKey(_map.GetType());
                    }

                    // The mirror's names, the other way round (Fields).
                    entry.HashCode = head;
                    entry.Next = hash;
                    bucket = i + 1;
                }

                return true;
            }

            // The entries are complete, their buckets are not: replayed in order through the map.
            [MethodImpl(MethodImplOptions.NoInlining)]
            private void AddEach(int count)
            {
                var entries = _entries.AsSpan(0, count).ToArray();
                Unlink();
                foreach (ref var entry in entries.AsSpan())
                    Add(ref entry, walk: false);
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void LinkEach(int count) => Link(count);

            public void LinkBlock<TFormatter>(int count, scoped ref byte source, int size)
                where TFormatter : struct, INinoFormatter<CollectionFields.MapEntry<TKey, TValue>>
            {
                NinoBlockCollections.ReadAll<CollectionFields.MapEntry<TKey, TValue>, TFormatter>(ref source,
                    ref _entries[0], count, size);
                Link(count);
            }

            /// <summary>Leaves the map empty, whatever a nested read or a replay added to it.</summary>
            public void Unlink()
            {
                Array.Clear(_entries);
                _map.Clear();
                // The map clears its buckets only when it counts entries.
                Array.Clear(Fields<TKey, TValue>.Buckets(_map));
            }

            public void Add(ref CollectionFields.MapEntry<TKey, TValue> entry, bool walk) =>
                NinoCollections.AddUnique(_map, entry.Key, entry.Value, _map.Count);
        }
    }
}
#endif
