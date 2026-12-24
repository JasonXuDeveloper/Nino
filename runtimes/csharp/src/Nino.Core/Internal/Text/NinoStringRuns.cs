using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Nino.Core.CompilerServices;

namespace Nino.Core.Internal
{
    /// <summary>What a read loop of <see cref="NinoStringRuns"/> does with each element it read.</summary>
    internal interface INinoRunStore
    {
        /// <summary>
        /// Whether every element is read into a scratch slot (a constant): the store hands each
        /// on (a set's or a dictionary's adds), so the loop keeps no stride and reads over nothing. Otherwise each is
        /// read in place, the run's elements one after another.
        /// </summary>
        bool OneSlot { get; }

        /// <summary>Takes the element read at <paramref name="element"/>.</summary>
        void Stored(ref byte element);
    }

    /// <summary>Shared cursor kernels for strings and composed items in a <see cref="NinoRun"/>.</summary>
    internal static class NinoStringRuns
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void WriteOne<TItem>(TItem item, ref byte value, ref Writer writer)
            where TItem : struct, INinoItem
        {
            int size = ReservationSize(item.MaxSize(ref value));
            ref byte destination = ref writer.Ensure(size);
            writer.Commit(item.WriteAt(ref destination, size, ref value));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static ref byte ReadDense<T, TItem>(scoped in NinoRun run, TItem item, ref byte data, int available,
            out int bytesLeft, bool fresh = false)
            where TItem : struct, INinoItem =>
            ref (fresh
                ? ref ReadCore(run, ref item, ref data, available, default(FreshEntries), default(byte), 0, false,
                    out _, out bytesLeft, Unsafe.SizeOf<T>())
                : ref ReadCore(run, ref item, ref data, available, default(InPlace), default(byte), 0, false,
                    out _, out bytesLeft, Unsafe.SizeOf<T>()));

        /// <summary>Writes the run into the current buffer, growing only for the unwritten range.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void Write<TItem>(scoped in NinoRun run, TItem item, ref Writer writer)
            where TItem : struct, INinoItem =>
            Write(ref run.First, run.Count, run.Stride, run.InUse, item, ref writer);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void Write<TItem>(ref byte first, int count, int stride, int inUse, TItem item,
            ref Writer writer)
            where TItem : struct, INinoItem
        {
            ref byte last = ref Unsafe.Add(ref first, (nint)count * stride);
            ref byte stopped = ref WriteToBuffer(ref first, ref last, stride, inUse, item, ref writer);
            if (Unsafe.IsAddressLessThan(ref stopped, ref last))
                Grow(ref stopped, ref last, stride, inUse, item, allowLeave: false, ref writer);
        }

        /// <summary>Writes a cursor run until its item needs the full formatter or the run ends.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static int WriteUntilLeave<TItem>(scoped in NinoRun run, int next, ref Writer writer)
            where TItem : struct, INinoItem
        {
            int stride = run.Stride;
            ref byte first = ref Unsafe.Add(ref run.First, (nint)next * stride);
            ref byte last = ref Unsafe.Add(ref run.First, (nint)run.Count * stride);
            if (default(TItem).SupportsCursorWrite)
            {
                WriteUntilFull(ref first, ref last, stride, run.InUse, default(TItem), ref Unsafe.NullRef<byte>(),
                    ref Unsafe.NullRef<byte>(), ref writer, streaming: true, commit: false, out _);
                return run.Count;
            }

            ref byte stopped = ref WriteToBuffer(ref first, ref last, stride, run.InUse, default(TItem), ref writer);
            if (Unsafe.AreSame(ref stopped, ref last))
                return run.Count;

            ref byte end = ref Grow(ref stopped, ref last, stride, run.InUse, default(TItem), allowLeave: true,
                ref writer);
            return run.Count - (int)((nint)Unsafe.ByteOffset(ref end, ref last) / (nint)stride);
        }

        /// <summary>Writes into the caller's free space. Returns the bytes left in the low half and the
        /// entries left in the high half.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static ulong WriteFree<TItem>(scoped in NinoRun run, TItem item, ref byte destination, int available,
            int entryStride = 0)
            where TItem : struct, INinoItem
        {
            ref byte first = ref run.First;
            nint stride = entryStride == 0 ? run.Stride : entryStride;
            ref byte last = ref Unsafe.Add(ref first, run.Count * stride);
            ref byte end = ref Unsafe.Add(ref destination, (nint)(uint)available);
            Writer unused = default;
            ref byte stopped = ref WriteBounded(ref first, ref last, stride, run.InUse, item,
                ref destination, ref end, ref unused, commit: false, out int left);
            return Unsafe.AreSame(ref stopped, ref last)
                ? (uint)left
                : Stopped(Unsafe.ByteOffset(ref stopped, ref last), stride, left);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ref byte WriteToBuffer<TItem>(ref byte first, scoped ref byte last, nint stride, int inUse,
            TItem item, scoped ref Writer writer) where TItem : struct, INinoItem
        {
            ref byte cursor = ref writer.FreeSpace(out int available);
            ref byte end = ref Unsafe.Add(ref cursor, (nint)(uint)available);
            return ref WriteBounded(ref first, ref last, stride, inUse, item, ref cursor, ref end, ref writer,
                commit: true, out _);
        }

        // Fold the occupancy check out of the dense instantiation of the shared loop.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ref byte WriteBounded<TItem>(ref byte first, scoped ref byte last, nint stride, int inUse,
            TItem item, scoped ref byte cursor, scoped ref byte end, scoped ref Writer writer, bool commit,
            out int bytesLeft) where TItem : struct, INinoItem =>
            ref (inUse == NinoRun.AllInUse
                ? ref WriteUntilFull(ref first, ref last, stride, NinoRun.AllInUse, item, ref cursor, ref end,
                    ref writer, streaming: false, commit, out bytesLeft)
                : ref WriteUntilFull(ref first, ref last, stride, inUse, item, ref cursor, ref end,
                    ref writer, streaming: false, commit, out bytesLeft));

        // Growth only needs the unwritten range and the writer's committed cursor.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ref byte Grow<TItem>(ref byte value, scoped ref byte last, nint stride, int inUse, TItem item,
            bool allowLeave, scoped ref Writer writer) where TItem : struct, INinoItem
        {
            while (Unsafe.IsAddressLessThan(ref value, ref last))
            {
                int room = RoomFor(item, ref value);
                if (allowLeave && room == int.MinValue)
                    break;
                writer.Ensure(room);
                value = ref WriteToBuffer(ref value, ref last, stride, inUse, item, ref writer);
            }

            return ref value;
        }

        /// <summary>Writes until space runs out, or grows per member for items that cannot leave. Returns the
        /// first unwritten element, or the end of the run if every element fit.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ref byte WriteUntilFull<TItem>(ref byte value, scoped ref byte last, nint stride, int inUse,
            TItem item, scoped ref byte cursor, scoped ref byte end, scoped ref Writer writer, bool streaming,
            bool commit, out int bytesLeft)
            where TItem : struct, INinoItem
        {
            var growable = streaming ? new NinoWriteCursor(ref writer) : default;
            for (; Unsafe.IsAddressLessThan(ref value, ref last); value = ref Unsafe.Add(ref value, stride))
            {
                if (NinoRun.Skips(ref value, inUse))
                    continue;
                if (streaming)
                {
                    item.WriteCursor(ref value, ref growable, ref writer);
                    continue;
                }
                if (typeof(TItem) == typeof(StringFormatter) || typeof(TItem) == typeof(NinoUtf16Item))
                {
                    // Reuse the same string and length for the capacity check and the encoding.
                    string text = Unsafe.As<byte, string>(ref value);
                    if (text == null)
                    {
                        if (!Unsafe.IsAddressLessThan(ref cursor, ref end))
                            break;
                        cursor = NinoStrings.NullHeader;
                        cursor = ref Unsafe.Add(ref cursor, 1);
                        continue;
                    }

                    int length = text.Length;
                    if ((uint)NinoStrings.MaxSize(length) > (ulong)Unsafe.ByteOffset(ref cursor, ref end))
                        break;
                    cursor = ref Unsafe.Add(ref cursor, (nint)(uint)NinoStrings.WriteNonNull(ref cursor, text, length));
                    continue;
                }

                // Bound the write to this element's reservation, even if the buffer has spare capacity.
                long reserved = item.MaxSize(ref value);
                if ((ulong)reserved > (ulong)Unsafe.ByteOffset(ref cursor, ref end))
                    break;
                cursor = ref Unsafe.Add(ref cursor, (nint)(uint)item.WriteAt(ref cursor, (int)reserved, ref value));
            }

            bytesLeft = streaming ? 0 : (int)Unsafe.ByteOffset(ref cursor, ref end);
            if (streaming)
                growable.Back(ref writer);
            else if (commit)
                writer.UnsafeSetCursor(ref cursor, bytesLeft);
            return ref value;
        }

        /// <summary>
        /// Converts the unwritten run's byte distance to an element count at the shared stop of the two loops.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ulong Stopped(nint remaining, nint stride, int left)
        {
            int entries = (int)(remaining / stride);
            return ((ulong)(uint)entries << 32) | (uint)left;
        }

        /// <summary>
        /// The room the element at <paramref name="element"/> needs for its longest form (negative: more than an
        /// <c>int</c> holds, which the writer rejects), out of line: the write loop's rare stop.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int RoomFor<TItem>(TItem item, ref byte element) where TItem : struct, INinoItem =>
            ReservationSize(item.MaxSize(ref element));

        // Keep the sizing call out of the growth driver. The short run already uses it for every element.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int ReservationSize(long room) =>
            room < 0 ? int.MinValue : room > int.MaxValue ? -1 : (int)room;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int Read<TItem, TStore>(scoped in NinoRun run, TItem item, ref byte data, int end, TStore store)
            where TItem : struct, INinoItem
            where TStore : struct, INinoRunStore =>
            Read(run, item, ref data, end, store, default(byte));

        /// <summary>
        /// The read: <paramref name="run"/>'s count of elements (every one in use) from the data at
        /// <paramref name="data"/> (<paramref name="end"/> bytes), each read and handed to <paramref name="store"/>;
        /// returns the bytes read. Each item checks its lengths against the bytes left before it allocates
        /// (<see cref="INinoItem.ReadAt"/>), and the caller sized the run by the data (a count of at least a byte
        /// each), so a rejected read has allocated in proportion to the bytes it read. A first pass that measured every
        /// length of the run before reading any took longer (a chain of dependent loads, one per string: 1,000
        /// strings read 1.1 to 1.3 times as long, local quick runs). Few values across the string kernels' and the
        /// stores' calls, where x64 has five callee-saved registers for them: a moving source and the bytes left, the
        /// elements left, the element and its stride (none for a store of one slot, which keeps its fields in its home
        /// on the stack: its call takes their address, <see cref="SetAdds"/>). With the data, the position and the end,
        /// and the store's fields in registers, a set's read kept its position, count and element on the stack and
        /// read 1,000 strings 1.3 to 1.5 times as long (asm.py, local quick runs).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int Read<TItem, TStore, TSlot>(scoped in NinoRun run, TItem item, ref byte data, int end,
            TStore store, TSlot slot)
            where TItem : struct, INinoItem
            where TStore : struct, INinoRunStore =>
            end - ReadRemaining(run, item, ref data, end, store, slot);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int ReadRemaining<TItem, TStore, TSlot>(scoped in NinoRun run, TItem item, ref byte data,
            int available, TStore store, TSlot slot)
            where TItem : struct, INinoItem
            where TStore : struct, INinoRunStore
        {
            ReadCore(run, ref item, ref data, available, store, slot, 0, false, out _, out int bytesLeft);
            return bytesLeft;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int ReadInPlace<TItem>(scoped in NinoRun run, scoped ref TItem item, ref byte data, int end)
            where TItem : struct, INinoItem =>
            ReadInPlace(run, ref item, ref data, end, default(InPlace));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int ReadInPlace<TItem, TStore>(scoped in NinoRun run, scoped ref TItem item, ref byte data,
            int end, TStore store)
            where TItem : struct, INinoItem
            where TStore : struct, INinoRunStore
        {
            ReadCore(run, ref item, ref data, end, store, default(byte), 0, false, out _, out int bytesLeft);
            return end - bytesLeft;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static int ReadDenseRemaining<T, TItem>(scoped in NinoRun run, ref byte data, int available)
            where TItem : struct, INinoItem
        {
            TItem item = default;
            ReadCore(run, ref item, ref data, available, default(InPlace), default(byte), 0, false,
                out _, out int bytesLeft, Unsafe.SizeOf<T>());
            return bytesLeft;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool TryReadInPlace<TItem>(scoped in NinoRun run, TItem item, ref byte data, int end, out int read)
            where TItem : struct, INinoItem
        {
            ReadCore(run, ref item, ref data, end, default(InPlace), default(byte), 0, true,
                out int left, out int bytesLeft);
            read = end - bytesLeft;
            return left == 0;
        }

        /// <summary>Reads a cursor run in place, returning the elements and bytes left at the first element
        /// that needs the full reader.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static (int ElementsLeft, int BytesLeft) ReadUntilLeave<TItem>(scoped in NinoRun run, int next,
            ref byte data, int available)
            where TItem : struct, INinoItem
        {
            TItem item = default;
            ReadCore(run, ref item, ref data, available, default(InPlace), default(byte), next, true,
                out int left, out int bytesLeft);
            return (left, bytesLeft);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ref byte ReadCore<TItem, TStore, TSlot>(scoped in NinoRun run, scoped ref TItem item, ref byte data,
            int available, TStore store, TSlot slot, int next, bool allowLeave, out int left, out int bytesLeft,
            int denseStride = 0)
            where TItem : struct, INinoItem
            where TStore : struct, INinoRunStore
        {
            ref byte source = ref data;
            // A store that adds each element uses this method's typed local. When the item and store inline, the
            // JIT can promote its fields and knows their assignments do not need heap write barriers.
            bool oneSlot = store.OneSlot;
            nint stride = oneSlot ? 0 : denseStride == 0 ? run.Stride : denseStride;
            ref byte element = ref Unsafe.Add(ref run.First, (nint)next * stride);
            bool fresh = oneSlot || typeof(TStore) == typeof(FreshEntries);
            int remaining = run.Count - next;
            for (; remaining > 0; remaining--)
            {
                ref byte target = ref (typeof(TSlot) == typeof(byte)
                    ? ref element
                    : ref Unsafe.As<TSlot, byte>(ref slot));
                int read = item.ReadAt(ref source, available, ref target, fresh);
                if (read < 0 && item.Leaves)
                {
                    if (allowLeave)
                        break;
                    NinoThrow.InvalidData("a cursor item left a run that requires a complete read.");
                }
                source = ref Unsafe.Add(ref source, (nint)(uint)read);
                available -= read;
                store.Stored(ref target);
                if (!oneSlot)
                    element = ref Unsafe.Add(ref element, stride);
            }

            left = remaining;
            bytesLeft = available;
            return ref source;
        }

        /// <summary>
        /// Reads <paramref name="length"/> strings (not 0) into <paramref name="set"/>, new or emptied, from the data
        /// at <paramref name="data"/> (<paramref name="end"/> bytes), as UTF-8 where <paramref name="utf8"/>: the steps
        /// of <see cref="NinoEntries.ReadCursor{TEntry,TTable,TCursor}"/> through <see cref="SetCursor"/>. Returns the
        /// bytes read. Not generic: a set of strings is code shared over its element, and this is its one call.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static int ReadSet(HashSet<string> set, int length, ref byte data, int end, bool utf8)
        {
            var table = new SetTable<string>(set);
            var cursor = new SetCursor(utf8);
            return HashTables.CanFillStringSet(set, length)
                ? FillStringSet(table, length, ref data, end, cursor)
                : NinoEntries.ReadCursor<string, SetTable<string>, SetCursor>(table, length, ref data, end, cursor);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int FillStringSet(SetTable<string> table, int count, ref byte data, int end, SetCursor cursor)
        {
            var entries = CollectionFields.Run(HashTables.Entries(table.Set), count)
                .Items(CollectionFields.SetEntry<string>.ValueOffset);
            int read;
            bool unique;
            try
            {
                read = cursor.Fill(in entries, ref data, end);
                unique = HashTables.LinkStringSet(table.Set, count);
            }
            catch
            {
                table.Unlink();
                throw;
            }

            if (!unique)
                NinoThrow.DuplicateKey(table.Set.GetType());
            return read;
        }

        /// <summary>Routes both set insert policies through the cursor read.</summary>
        internal readonly struct SetCursor : INinoEntryCursor<SetTable<string>>
        {
            private readonly bool _utf8;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal SetCursor(bool utf8) => _utf8 = utf8;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public int Fill(scoped in NinoRun run, ref byte data, int end)
            {
                if (_utf8)
                {
                    Utf8StringFormatter item = default;
                    return ReadInPlace(run, ref item, ref data, end, default(FreshEntries));
                }

                StringFormatter text = default;
                return ReadInPlace(run, ref text, ref data, end, default(FreshEntries));
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public int Add(SetTable<string> table, int length, ref byte data, int end, bool insert, bool walk)
            {
                var set = table.Set;
                var run = new NinoRun(ref data, length, 0, NinoRun.NoKey, NinoRun.AllInUse);
                return _utf8
                    ? Add<Utf8StringFormatter>(set, run, ref data, end, insert, walk)
                    : Add<StringFormatter>(set, run, ref data, end, insert, walk);
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static int Add<TFormatter>(HashSet<string> set, scoped in NinoRun run, ref byte data, int end,
                bool insert, bool walk) where TFormatter : struct, INinoFormatter =>
                !insert && !walk
                    ? Read(run, default(TFormatter), ref data, end, new GuardedSetAdds(set), default(string))
                    : Read(run, default(TFormatter), ref data, end, new SetAdds(set, insert, walk), default(string));
        }

        private readonly struct GuardedSetAdds : INinoRunStore
        {
            private readonly HashSet<string> _set;

            public GuardedSetAdds(HashSet<string> set) => _set = set;
            public bool OneSlot => true;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Stored(ref byte element)
            {
                if (!_set.Add(Unsafe.As<byte, string>(ref element)))
                    NinoThrow.DuplicateKey(_set.GetType());
            }
        }

        /// <summary>The elements read in place (an array's, a list's, a new set's or dictionary's entries, filled then
        /// linked): nothing more.</summary>
        internal readonly struct InPlace : INinoRunStore
        {
            public bool OneSlot
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => false;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Stored(ref byte element)
            {
            }
        }

        /// <summary>Empty hash table entries that will be linked once every element has been read.</summary>
        internal readonly struct FreshEntries : INinoRunStore
        {
            public bool OneSlot
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => false;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Stored(ref byte element)
            {
            }
        }

        /// <summary>
        /// The strings of a <see cref="HashSet{T}"/> of strings added one at a time as each is read into the one
        /// element (<see cref="SetTable{T}.Add"/>: inserted, or added and its bucket walked).
        /// </summary>
        internal readonly struct SetAdds : INinoRunStore
        {
            private readonly HashSet<string> _set;
            private readonly bool _insert, _walk;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public SetAdds(HashSet<string> set, bool insert, bool walk)
            {
                _set = set;
                _insert = insert;
                _walk = walk;
            }

            public bool OneSlot
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => true;
            }

            // A call, as the set's Add was from the loop it replaces, on the store's home: inlined into the read loop
            // (the set's hashing and resize), or its fields passed from registers, the loop's state went to the
            // stack (local quick runs: 1,000 strings read 1.3 to 1.5 times as long).
            [MethodImpl(MethodImplOptions.NoInlining)]
            public void Stored(ref byte element) =>
                SetTable<string>.Add(_set, Unsafe.As<byte, string>(ref element), _insert, _walk);
        }

        /// <summary>
        /// A typed scratch pair for a guarded string key and its value. Its members are addressed
        /// directly, so the cursor can promote the fields without writing into a published table.
        /// </summary>
        internal struct StringPair<TValue>
        {
            public string Key;
            public TValue Value;

            internal readonly struct KeyMember : INinoMember
            {
                public int Size => Unsafe.SizeOf<string>();

                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                public ref byte Ref(ref byte item) =>
                    ref Unsafe.As<string, byte>(ref Unsafe.As<byte, StringPair<TValue>>(ref item).Key);
            }

            internal readonly struct ValueMember : INinoMember
            {
                public int Size => Unsafe.SizeOf<TValue>();

                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                public ref byte Ref(ref byte item) =>
                    ref Unsafe.As<TValue, byte>(ref Unsafe.As<byte, StringPair<TValue>>(ref item).Value);
            }
        }

        /// <summary>Adds a pair to a dictionary that guards its own string buckets.</summary>
        internal readonly struct GuardedPairAdds<TValue> : INinoRunStore
        {
            private readonly Dictionary<string, TValue> _dictionary;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public GuardedPairAdds(Dictionary<string, TValue> dictionary) => _dictionary = dictionary;

            public bool OneSlot
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => true;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Stored(ref byte element)
            {
                ref var entry = ref Unsafe.As<byte, StringPair<TValue>>(ref element);
                Add(_dictionary, entry.Key, entry.Value);
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            private static void Add(Dictionary<string, TValue> dictionary, string key, TValue value) =>
                MapTable<string, TValue>.AddChecked(dictionary, key, value, walk: false);
        }
    }
}
