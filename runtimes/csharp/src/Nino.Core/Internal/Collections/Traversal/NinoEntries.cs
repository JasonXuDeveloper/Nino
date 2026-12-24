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
    /// linked (<see cref="HashTables"/>), and how it takes one entry read apart (inserted, or added and its bucket
    /// walked). The collection's thin layer; its key is the one thing it reads out of an entry. The cursor kernels
    /// for entries holding strings use their own stores to avoid indirect calls per element in shared generic code.
    /// </summary>
    internal interface INinoHashTable<TEntry, TTable>
        where TTable : struct, INinoHashTable<TEntry, TTable>
    {
        /// <summary>Whether its entries take <paramref name="count"/> new ones, filled in place then linked, or each
        /// inserted (<see cref="HashTables.CanInsert{T}"/>).</summary>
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

        /// <summary>Takes one entry read apart: inserted where <paramref name="insert"/>, else added by the collection
        /// (a null or repeated key is invalid data) and its bucket walked where <paramref name="walk"/>.</summary>
        void Add(ref TEntry entry, bool insert, bool walk);
    }

    /// <summary>The cursor kernels for a hashed collection, chosen once per run.</summary>
    internal interface INinoEntryCursor<TTable>
    {
        int Fill(scoped in NinoRun run, ref byte data, int end);
        int Add(TTable table, int length, ref byte data, int end, bool insert, bool walk);
    }

    internal static class NinoEntries
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool ShouldFill(bool insert, int length) => insert && length >= HashTables.FillFrom;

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

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int FillAndLinkCursor<TEntry, TTable, TCursor>(TTable table, int length, ref byte data,
            int end, TCursor cursor)
            where TTable : struct, INinoHashTable<TEntry, TTable>
            where TCursor : struct, INinoEntryCursor<TTable>
        {
            var run = table.Run(length);
            int read = cursor.Fill(in run, ref data, end);
            table.Link(length);
            return read;
        }

        /// <summary>
        /// Reads <paramref name="length"/> entries (not 0) through <paramref name="cursor"/>'s string run kernels into
        /// <paramref name="table"/>, new or emptied: filled then linked where the table takes them (from
        /// <see cref="HashTables.FillFrom"/> on, the table left empty if the data is rejected part way), else each
        /// added. Returns the bytes read. Inlined into its callers' one out-of-line entry (NinoStringRuns.ReadSet, not
        /// generic; NinoDictionary's ReadCursor): called from code shared over a class, a generic method of its own
        /// took a runtime handle lookup there (asm.py: NinoDictionary.Read of string pairs 92 to 176 bytes).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int ReadCursor<TEntry, TTable, TCursor>(TTable table, int length, ref byte data, int end,
            TCursor cursor)
            where TTable : struct, INinoHashTable<TEntry, TTable>
            where TCursor : struct, INinoEntryCursor<TTable>
        {
            bool insert = table.CanInsert(length);
            // #347: Fill and link eligible runs above the threshold; otherwise add each entry as it is read.
            if (ShouldFill(insert, length))
                return FillCursor<TEntry, TTable, TCursor>(table, length, ref data, end, cursor);

            return cursor.Add(table, length, ref data, end, insert, table.Walks);
        }

        // Keep the exception region out of the add path.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int FillCursor<TEntry, TTable, TCursor>(TTable table, int length, ref byte data, int end,
            TCursor cursor)
            where TTable : struct, INinoHashTable<TEntry, TTable>
            where TCursor : struct, INinoEntryCursor<TTable>
        {
            try
            {
                return FillAndLinkCursor<TEntry, TTable, TCursor>(table, length, ref data, end, cursor);
            }
            catch
            {
                table.Unlink();
                throw;
            }
        }
    }

    /// <summary>
    /// The one read of a hashed collection's entries, a set's and a dictionary's alike (#355): its elements are its
    /// entries (<typeparamref name="TEntry"/>, written by <typeparamref name="TFormatter"/>, a storage element of the
    /// set's value or the dictionary's key and value), and the collection (<typeparamref name="TTable"/>) says only what
    /// it does with them. Into a new collection sized for them, the entries are filled through
    /// <see cref="NinoRuns"/>' loops and the block kernels and linked after (<see cref="HashTables.Link{T}"/>, the
    /// collection left empty when the data is rejected part way); else each is read apart and added. Blocks from one
    /// entry on, the others from <see cref="HashTables.FillFrom"/> on. Strings and pairs holding them take the same
    /// steps through <see cref="NinoEntries.ReadCursor{TEntry,TTable,TCursor}"/>.
    /// </summary>
    internal static class NinoEntries<TEntry, TFormatter, TTable>
        where TFormatter : struct, INinoFormatter<TEntry>
        where TTable : struct, INinoHashTable<TEntry, TTable>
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
        /// An <paramref name="unpublished"/> table can be discarded on failure. A reachable table must be unlinked.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Read(TTable table, int length, ref Reader reader, bool unpublished = false)
        {
            if (Blocks)
                ReadBlock(table, length, ref reader, unpublished);
            else if (length != 0)
                ReadEach(table, length, ref reader, unpublished);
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

        // Keep the insertion check and both fill paths out of the caller of a fresh block read.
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
                table.Add(ref entry, insert: false, walk);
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
        /// that takes them and linked (from <see cref="HashTables.FillFrom"/> on: below it the read loop and the link
        /// cost more than the inserts they save), else each read into one entry and added. The outlined fill
        /// owns its working copy so the caller commits the cursor only if the fill succeeds.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ReadEach(TTable table, int length, ref Reader reader, bool unpublished)
        {
            bool insert = table.CanInsert(length);
            if (TryFillEach(table, length, ref reader, insert, unpublished))
                return;

            bool walk = table.Walks;
            Reader local = reader;
            for (int i = 0; i < length; i++)
            {
                TEntry entry = default;
                default(TFormatter).Deserialize(ref local, ref entry);
                table.Add(ref entry, insert, walk);
            }

            reader = local;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool TryFillEach(TTable table, int length, ref Reader reader, bool insert, bool unpublished)
        {
            if (!NinoEntries.ShouldFill(insert, length))
                return false;

            Reader local = reader;
            if (unpublished)
                FillAndLinkEach(table, length, ref local);
            else
                FillEach(table, length, ref local);
            reader = local;
            return true;
        }

        /// <summary>
        /// <see cref="ReadEach"/>'s fill: the new entries read in place by the one loop of values one by one
        /// (<see cref="NinoRuns.ReadLoop{T,TFormatter}"/>; the kinds the kernels move are <see cref="AddBlock"/>'s and
        /// the string run kernels', and the kind tests of <see cref="NinoRuns"/>' read are lookups in code shared over
        /// a class), then linked. A method of its own, as an exception region in the loop above slowed it for a few
        /// entries too (one int-keyed pair 5 to 7 % slower on Neoverse-N2, #320, run 44246428900).
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void FillEach(TTable table, int length, ref Reader reader)
        {
            try
            {
                FillAndLinkEach(table, length, ref reader);
            }
            catch
            {
                table.Unlink();
                throw;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void FillAndLinkEach(TTable table, int length, ref Reader reader)
        {
            ReadRun(table, length, ref reader);
            table.LinkEach(length);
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
    /// The adds of a hashed collection's entries read apart, one store for a set's and a dictionary's: each entry
    /// inserted (<see cref="HashTables.Insert{T}"/>) where the table takes it, else added by the collection and its
    /// bucket walked as <see cref="HashTables.Plan{T}"/> says. Receives chunks from the slot kernels.
    /// </summary>
    internal readonly struct NinoTableAdds<TEntry, TTable> : INinoGatherTarget<TEntry>
        where TTable : struct, INinoHashTable<TEntry, TTable>
    {
        private readonly TTable _table;
        private readonly bool _insert, _walk;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NinoTableAdds(TTable table, bool insert, bool walk)
        {
            _table = table;
            _insert = insert;
            _walk = walk;
        }

        /// <summary>Adds <paramref name="entry"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Add(ref TEntry entry) => _table.Add(ref entry, _insert, _walk);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Add(Span<TEntry> chunk)
        {
            foreach (ref var entry in chunk)
                Add(ref entry);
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
    internal readonly struct SetTable<T> : INinoHashTable<CollectionFields.SetEntry<T>, SetTable<T>>,
        INinoHashTable<T, SetTable<T>>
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
        NinoRun INinoHashTable<CollectionFields.SetEntry<T>, SetTable<T>>.Run(int count) =>
            CollectionFields.Run(HashTables.Entries(_set), count);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        NinoRun INinoHashTable<T, SetTable<T>>.Run(int count) =>
            CollectionFields.Run(HashTables.Entries(_set), count).Items(CollectionFields.SetEntry<T>.ValueOffset);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Link(int count) => HashTables.Link(_set, count);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void LinkEach(int count) => HashTables.LinkSetValues(_set, count);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        void INinoHashTable<CollectionFields.SetEntry<T>, SetTable<T>>.LinkBlock<TFormatter>(int count,
            scoped ref byte source, int size) =>
            HashTables.LinkBlock<T, CollectionFields.SetEntry<T>, TFormatter>(_set, count, ref source, size, 0);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        void INinoHashTable<T, SetTable<T>>.LinkBlock<TFormatter>(int count, scoped ref byte source, int size) =>
            HashTables.LinkBlock<T, T, TFormatter>(_set, count, ref source, size, CollectionFields.SetEntry<T>.ValueOffset);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Unlink() => HashTables.Unlink(_set);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Add(ref CollectionFields.SetEntry<T> entry, bool insert, bool walk) =>
            Add(_set, entry.Value, insert, walk);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Add(ref T value, bool insert, bool walk) => Add(_set, value, insert, walk);

        /// <summary>Adds <paramref name="value"/> as <see cref="INinoHashTable{TEntry,TTable}.Add"/> does.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Add(HashSet<T> set, T value, bool insert, bool walk)
        {
            if (insert)
            {
                HashTables.Insert(set, value);
                return;
            }

            if (!set.Add(value))
                NinoThrow.DuplicateKey(set.GetType());
            if (walk)
                HashTables.Walk(set, value);
        }
    }

    /// <summary>A <see cref="Dictionary{TKey,TValue}"/>'s own layer under <see cref="NinoEntries{TEntry,TFormatter,
    /// TTable}"/>: its key is the entry's key, and a null key is invalid data.</summary>
    internal readonly struct MapTable<TKey, TValue>
        : INinoHashTable<CollectionFields.MapEntry<TKey, TValue>, MapTable<TKey, TValue>>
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
        public void Add(ref CollectionFields.MapEntry<TKey, TValue> entry, bool insert, bool walk) =>
            Add(_dictionary, entry.Key, entry.Value, insert, walk);

        /// <summary>Adds a pair as <see cref="INinoHashTable{TEntry,TTable}.Add"/> does.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Add(Dictionary<TKey, TValue> dictionary, TKey key, TValue value, bool insert, bool walk)
        {
            if (insert)
                HashTables.Insert(dictionary, key, value);
            else
                AddChecked(dictionary, key, value, walk);
        }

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
