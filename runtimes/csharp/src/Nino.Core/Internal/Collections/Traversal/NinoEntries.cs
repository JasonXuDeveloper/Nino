using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

using Nino.Core.CompilerServices;
#if NET10_0_OR_GREATER
using System.Runtime.Intrinsics.Arm;
#endif

namespace Nino.Core.Internal
{
    /// <summary>
    /// What a hashed collection (a <see cref="HashSet{T}"/>, a <see cref="Dictionary{TKey,TValue}"/>) does of its own
    /// when <see cref="NinoEntries{TEntry,TFormatter,TTable}"/> reads into it: whether its new entries are filled then
    /// linked (<see cref="HashTables"/>), and how it adds one entry and walks its bucket on fallback.
    /// The collection's thin layer; its key is the one thing it reads out of an entry. The cursor kernels
    /// for entries holding strings use their own stores to avoid indirect calls per element in shared generic code.
    /// </summary>
    internal interface INinoHashTable<TEntry>
    {
        /// <summary>Whether it can fill and link <paramref name="count"/> entries directly.</summary>
        bool CanInsert(int count);

        /// <summary>Whether a key it added has its bucket walked (<see cref="HashTables.Plan{T}"/>).</summary>
        bool Walks { get; }

        /// <summary>
        /// The run of its first <paramref name="count"/> new entries, each the element (in use, for a fill
        /// <see cref="CanInsert"/> accepted): its entries, or the items of a one-item entry, a run of them with the
        /// entry's stride.
        /// </summary>
        NinoRun Run(int count);

        /// <summary>Links the first <paramref name="count"/> entries a fill wrote (<see cref="HashTables"/>).</summary>
        void Link(int count);

        /// <summary>Links entries decoded one at a time.</summary>
        void LinkEach(int count);

        /// <summary>Decodes a short wire block into the empty entries as their buckets are linked.</summary>
        void LinkBlock<TFormatter>(int count, scoped ref byte source, int size)
            where TFormatter : struct, INinoFormatter<TEntry>;

        /// <summary>Empties it after a fill the data rejected part way.</summary>
        void Unlink();

        /// <summary>Adds one entry through the collection and walks its bucket where required.</summary>
        void Add(ref TEntry entry, bool walk);
    }

    internal static class NinoEntries
    {
        /// <summary>Delivers stale entries in enumeration order. A target can remove them or stage them for recycling.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void SweepStale<TKey, TValue>(Dictionary<TKey, TValue> table, HashSet<TKey> read,
            List<KeyValuePair<TKey, TValue>> staged, bool stage)
        {
            foreach (var entry in table)
            {
                if (read != null && read.Contains(entry.Key))
                    continue;
                if (stage)
                    staged.Add(entry);
                else
                    table.Remove(entry.Key);
            }
        }

        /// <summary>Fills one column of validated fixed-width entries.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void ReadRawColumn<T>(ref byte source, int sourceStride, ref byte destination,
            int destinationStride, int count)
        {
            for (int i = 0; i < count; i++)
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref destination, i * destinationStride),
                    Unsafe.ReadUnaligned<T>(ref Unsafe.Add(ref source, i * sourceStride)));
        }

    }

    /// <summary>
    /// The one read of a hashed collection's entries, a set's and a dictionary's alike (#355): its elements are its
    /// entries (<typeparamref name="TEntry"/>, written by <typeparamref name="TFormatter"/>, a storage element of the
    /// set's value or the dictionary's key and value), and the collection (<typeparamref name="TTable"/>) says only what
    /// it does with them. Into a new collection sized for them, the entries are filled through
    /// <see cref="NinoRuns"/>' loops and the block kernels and linked after (<see cref="HashTables.Link{T}"/>, the
    /// collection left empty when the data is rejected part way). Every nonempty run fills from the first entry.
    /// A table that cannot take a direct fill adds each entry through its own comparer.
    /// </summary>
    internal static class NinoEntries<TEntry, TFormatter, TTable>
        where TFormatter : struct, INinoFormatter<TEntry>
        where TTable : struct, INinoHashTable<TEntry>
    {
        /// <summary>Whether the entries are read as one block (<see cref="NinoRuns.ScattersItems{T,TFormatter}"/>):
        /// a JIT-time constant.</summary>
        public static bool Blocks
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => NinoRuns.ScattersItems<TEntry, TFormatter>();
        }

        /// <summary>
        /// Reads <paramref name="length"/> entries into <paramref name="table"/>: as one block (taken here, so the
        /// reader's address never leaves the caller), else value by value, out of line.
        /// The destination is reachable and must be unlinked on failure.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Read(TTable table, int length, ref Reader reader)
        {
            if (Blocks)
                ReadBlock(table, length, ref reader, unpublished: false);
            else if (length != 0)
                ReadEach(table, length, ref reader);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void ReadBlock(TTable table, int length, ref Reader reader, bool unpublished)
        {
            ref byte source = ref reader.ReadElements(length, NinoKind.Stride<TEntry, TFormatter>());
            if (length == 0)
                return;
            if (unpublished)
                AddNewBlock(table, ref source, length);
            else
                AddBlock(table, ref source, length);
        }

        /// <summary>
        /// The <paramref name="length"/> entries of the block at <paramref name="source"/> (its checks the caller's):
        /// scattered into the entries of a collection that takes them and linked, else each read from the block and
        /// added.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void AddBlock(TTable table, ref byte source, int length)
        {
            if (table.CanInsert(length))
                FillBlock(table, ref source, length);
            else
                AddBlockEntries(table, ref source, length);
        }

        // Keep the eligibility check and both fill paths out of the caller of a fresh block read.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void AddNewBlock(TTable table, ref byte source, int length)
        {
            if (table.CanInsert(length))
                FillAndLinkBlock(table, ref source, length);
            else
                AddBlockEntries(table, ref source, length);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void AddBlockEntries(TTable table, ref byte source, int length)
        {
            // The one loop of the adds that does not read from the reader: the caller took the block.
            bool walk = table.Walks;
            int size = NinoKind.Stride<TEntry, TFormatter>();
            for (int i = 0; i < length; i++, source = ref Unsafe.Add(ref source, size))
            {
                TEntry entry = default;
                default(TFormatter).ReadBlock(ref entry, ref source);
                table.Add(ref entry, walk);
            }
        }

        /// <summary>
        /// <see cref="AddBlock"/>'s fill. The collection is left empty when the data is rejected.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void FillBlock(TTable table, ref byte source, int length)
        {
            try
            {
                FillAndLinkBlock(table, ref source, length);
            }
            catch
            {
                table.Unlink();
                throw;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void FillAndLinkBlock(TTable table, ref byte source, int length)
        {
            int size = NinoKind.Stride<TEntry, TFormatter>();
            // A short block is decoded during linking. Larger blocks keep the vector scatter.
            if ((long)length * size <= 128)
                table.LinkBlock<TFormatter>(length, ref source, size);
            else
                ScatterAndLink(table, ref source, length, size);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ScatterAndLink(TTable table, ref byte source, int length, int size)
        {
            ref byte first = ref table.Run(length).First;
#if NET10_0_OR_GREATER
            if (AdvSimd.Arm64.IsSupported && Unsafe.SizeOf<TEntry>() == 12 &&
                !NinoBlockPlan<TEntry, TFormatter>.Rejects && NinoBlockPlan<TEntry, TFormatter>.TripletWord >= 0)
            {
                ref byte value = ref Unsafe.Add(ref first, NinoBlockPlan<TEntry, TFormatter>.TripletWord * sizeof(uint));
                ScatterWords(ref source, ref value, length);
            }
            else
#endif
                NinoBlockCollections.ReadAll<TEntry, TFormatter>(ref source, ref Unsafe.As<byte, TEntry>(ref first),
                    length, size);
            table.Link(length);
        }

#if NET10_0_OR_GREATER
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ScatterWords(ref byte source, ref byte value, int count)
        {
            // Link initializes the other two words before exposing an entry.
            while (count >= 4)
            {
                NinoUnsafe.Write(ref value, NinoUnsafe.Read<uint>(ref source));
                NinoUnsafe.Write(ref value, 12, NinoUnsafe.Read<uint>(ref source, 4));
                NinoUnsafe.Write(ref value, 24, NinoUnsafe.Read<uint>(ref source, 8));
                NinoUnsafe.Write(ref value, 36, NinoUnsafe.Read<uint>(ref source, 12));
                source = ref Unsafe.Add(ref source, 16);
                value = ref Unsafe.Add(ref value, 48);
                count -= 4;
            }
            NinoEntries.ReadRawColumn<uint>(ref source, sizeof(uint), ref value, 12, count);
        }
#endif

        /// <summary>
        /// Reads <paramref name="length"/> entries (not 0) value by value: in place into the entries of a collection
        /// that takes them and linked, else each read into one entry and added. The outlined fill
        /// owns its working copy so the caller commits the cursor only if the fill succeeds.
        /// </summary>
        /// <summary>
        /// Reads each entry into its slot, then links them. A rejected read empties the table in a finally, not a
        /// catch that rethrows: levels of tables inside tables would each start a new dispatch on top of the last one,
        /// and 512 of them ended the process on a 512 KB stack (HashedLevelsOfSeveralEntriesThrowPastTheLimit).
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void ReadEach(TTable table, int length, ref Reader reader, bool canFill = false)
        {
            if (!canFill && !table.CanInsert(length))
            {
                AddEach(table, length, ref reader);
                return;
            }

            Reader local = reader;
            bool linked = false;
            try
            {
                if (typeof(TEntry).IsValueType || NinoKind<TFormatter>.ReadRuns || NinoKind<TFormatter>.StridedFlat)
                    ReadRun(table, length, ref local);
                else
                {
                    // Keep recursive reference reads in this frame. A small stack must reach
                    // the depth check even if every level descends into another set.
                    var run = table.Run(length);
                    ref byte next = ref run.First;
                    for (int i = 0; i < length; i++, next = ref Unsafe.Add(ref next, run.Stride))
                        default(TFormatter).Deserialize(ref local, ref Unsafe.As<byte, TEntry>(ref next));
                }

                table.LinkEach(length);
                linked = true;
            }
            finally
            {
                if (!linked)
                    table.Unlink();
            }

            reader = local;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void AddEach(TTable table, int length, ref Reader reader)
        {
            bool walk = table.Walks;
            Reader local = reader;
            for (int i = 0; i < length; i++)
            {
                TEntry entry = default;
                default(TFormatter).Deserialize(ref local, ref entry);
                table.Add(ref entry, walk);
            }
            reader = local;
        }

        // A guarded string map uses the same run, but must be able to replay it through Add on a flood.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void ReadRun(TTable table, int length, ref Reader reader)
        {
            var run = table.Run(length);
            if (NinoKind<TFormatter>.ReadRuns)
                NinoRuns.ReadFormattedRun<TFormatter>(in run, ref reader, flat: false);
            else if (NinoKind<TFormatter>.StridedFlat)
                NinoRuns.ReadFormattedRun<TFormatter>(in run, ref reader, flat: true);
            else
                NinoRuns.ReadLoop<TEntry, TFormatter>(ref run.First, run.Count, run.Stride, ref reader);
        }
    }

    /// <summary>
    /// A <see cref="HashSet{T}"/>'s own layer under <see cref="NinoEntries{TEntry,TFormatter,TTable}"/>: its key is the
    /// entry's value, and a null value is one. Two views of its entries: the entries themselves (values without
    /// references: the storage element, a block where the value is), or the values at their offset in them, a run with
    /// the entry's stride (values with references: in code shared over a class the element's accessor was an indirect
    /// call per value, asm.py: <c>HashSet&lt;string&gt;</c>'s write loop 382 to 812 bytes; strings are read through
    /// the string run kernels).
    /// </summary>
    internal readonly struct SetTable<T> : INinoHashTable<CollectionFields.SetEntry<T>>, INinoHashTable<T>
    {
        private readonly HashSet<T> _set;

        public SetTable(HashSet<T> set) => _set = set;

        internal HashSet<T> Set
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => _set;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool CanInsert(int count) => HashTables.CanInsert(_set, count);

        public bool Walks
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => HashTables.Plan<T>.Walks;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        NinoRun INinoHashTable<CollectionFields.SetEntry<T>>.Run(int count) =>
            CollectionFields.Run(HashTables.Entries(_set), count);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        NinoRun INinoHashTable<T>.Run(int count) =>
            CollectionFields.Run(HashTables.Entries(_set), count).Items(CollectionFields.SetEntry<T>.ValueOffset);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Link(int count) => HashTables.Link(_set, count);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void LinkEach(int count) => HashTables.LinkSetValues(_set, count);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        void INinoHashTable<CollectionFields.SetEntry<T>>.LinkBlock<TFormatter>(int count,
            scoped ref byte source, int size) =>
            HashTables.LinkBlock<T, CollectionFields.SetEntry<T>, TFormatter>(_set, count, ref source, size, 0);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        void INinoHashTable<T>.LinkBlock<TFormatter>(int count, scoped ref byte source, int size) =>
            HashTables.LinkBlock<T, T, TFormatter>(_set, count, ref source, size, CollectionFields.SetEntry<T>.ValueOffset);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Unlink() => HashTables.Unlink(_set);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Add(ref CollectionFields.SetEntry<T> entry, bool walk) =>
            Add(_set, entry.Value, walk);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Add(ref T value, bool walk) => Add(_set, value, walk);

        /// <summary>Adds <paramref name="value"/> as <see cref="INinoHashTable{TEntry}.Add"/> does.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Add(HashSet<T> set, T value, bool walk)
        {
            if (!set.Add(value))
                NinoThrow.DuplicateKey(set.GetType());
            if (walk)
                HashTables.Walk(set, value);
        }
    }

    /// <summary>A <see cref="Dictionary{TKey,TValue}"/>'s own layer under <see cref="NinoEntries{TEntry,TFormatter,
    /// TTable}"/>: its key is the entry's key, and a null key is invalid data.</summary>
    internal readonly struct MapTable<TKey, TValue>
        : INinoHashTable<CollectionFields.MapEntry<TKey, TValue>>
    {
        private readonly Dictionary<TKey, TValue> _dictionary;

        public MapTable(Dictionary<TKey, TValue> dictionary) => _dictionary = dictionary;

        internal Dictionary<TKey, TValue> Dictionary
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => _dictionary;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool CanInsert(int count) => HashTables.CanInsert(_dictionary, count);

        public bool Walks
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => HashTables.Plan<TKey, TValue>.Walks;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NinoRun Run(int count) => CollectionFields.Run(HashTables.Entries(_dictionary), count);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Link(int count) => HashTables.Link(_dictionary, count);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void LinkEach(int count) => Link(count);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void LinkBlock<TFormatter>(int count, scoped ref byte source, int size)
            where TFormatter : struct, INinoFormatter<CollectionFields.MapEntry<TKey, TValue>> =>
            HashTables.LinkBlock<TKey, TValue, TFormatter>(_dictionary, count, ref source, size);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Unlink() => HashTables.Unlink(_dictionary);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Add(ref CollectionFields.MapEntry<TKey, TValue> entry, bool walk) =>
            AddChecked(_dictionary, entry.Key, entry.Value, walk);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void AddChecked(Dictionary<TKey, TValue> dictionary, TKey key, TValue value, bool walk)
        {
            if (NinoUnsafe.IsNull(key))
                NinoThrow.NullKey(dictionary);
            NinoCollections.AddUnique(dictionary, key, value);
            if (walk)
                HashTables.Walk(dictionary, key);
        }
    }
}
