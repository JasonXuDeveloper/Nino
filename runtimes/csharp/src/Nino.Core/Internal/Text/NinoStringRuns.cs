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

    /// <summary>
    /// The run kernels of strings, the bottom layer of every collection of strings as the block kernels are of raw
    /// values (#355): a run (<see cref="NinoRun"/>: its first element, count, stride and in-use test) of strings in
    /// the default encoding or UTF-8, or of pairs holding one (a dictionary's entries, a list's pairs), each item at
    /// its offset in the element. Writes transcode each string with the SIMD kernels into the free part of the
    /// buffer, one check of its longest form against the bytes left; reads check each string's lengths against the
    /// bytes left, then allocate and transcode it, storing each element in place or handing it to a store (a set's
    /// or a dictionary's adds). The string items are not generic, and a pair's other item is a value without references,
    /// so these loops are never compiled as code shared over a class: a collection of strings, which is shared code
    /// over its element, calls them once and pays no indirect call and no generic lookup per string. The writer and
    /// the reader stay in their drivers: the kernels take the data and the available byte count.
    /// </summary>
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
        internal static int ReadInline<T, TFormatter>(scoped in NinoRun run, ref byte data, int end)
            where TFormatter : struct, INinoFormatter
        {
            return ReadDense<T, TFormatter>(run, default, ref data, end);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int ReadDense<T, TItem>(scoped in NinoRun run, TItem item, ref byte data, int end)
            where TItem : struct, INinoItem =>
            ReadCore(run, ref item, ref data, end, default(InPlace), default(byte), 0, false, out _, Unsafe.SizeOf<T>());

        /// <summary>
        /// The write: <paramref name="run"/>'s elements in use (not none), each <paramref name="item"/>, written into
        /// the free part of the buffer by the write loop until one's longest form does not fit, then the buffer grown
        /// for it and the loop gone on from it (<see cref="WriteGrown{TItem}"/>). Inline, the loop too: every caller is
        /// one call out of line already (a dictionary's entries, a collection's strings, a pair's formatter), so a loop
        /// of its own was a second call per run, its prolog and the run's fields loaded again (a top-level
        /// Dictionary&lt;int, string&gt; of one pair written in 1.5 times main's time). Only the free space reaches
        /// the loop, never the writer.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void Write<TItem>(scoped in NinoRun run, TItem item, ref Writer writer)
            where TItem : struct, INinoItem
        {
            ulong left = WriteFree(run, item, ref writer.FreeSpace(out int available), available);
            writer.Commit(available - (int)left);
            int entries = (int)(left >> 32);
            if (entries != 0)
                WriteGrown(ref run.First, run.Count, run.Stride, run.InUse, item, run.Count - entries, ref writer);
        }

        /// <summary>Writes a cursor run until its item needs the full formatter or the run ends.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static int WriteUntilLeave<TItem>(scoped in NinoRun run, int next, ref Writer writer)
            where TItem : struct, INinoItem
        {
            if (default(TItem).SupportsCursorWrite)
            {
                WriteUntilFull(ref run.First, run.Count, run.Stride, run.InUse, default(TItem), next,
                    ref Unsafe.NullRef<byte>(), 0, out _, ref writer, streaming: true);
                return run.Count;
            }

            ulong left = WriteFree(ref run.First, run.Count, run.Stride, run.InUse, default(TItem), next,
                ref writer.FreeSpace(out int available), available);
            writer.Commit(available - (int)left);
            int entries = (int)(left >> 32);
            return entries == 0 ? run.Count : GrowLeaving<TItem>(ref run.First, run.Count, run.Stride, run.InUse,
                run.Count - entries, ref writer);
        }

        /// <summary>
        /// <see cref="Write{TItem}"/>'s first pass, the writer's free space alone: <paramref name="run"/>'s elements
        /// in use (not none) written into the <paramref name="available"/> bytes at <paramref name="destination"/>
        /// until one's longest form does not fit. Returns the bytes left (low half) and the elements left (high half,
        /// 0 when every one fit), as the write loop does. What a top layer calls that hands the run kernels the free
        /// space in registers and takes the result back in one (a dictionary's entries,
        /// <see cref="NinoItems.WriteFree{TA,TB,TFormatterA,TFormatterB}"/>), falling back to its writer's path when
        /// the run did not fit.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static ulong WriteFree<TItem>(scoped in NinoRun run, TItem item, ref byte destination, int available)
            where TItem : struct, INinoItem
        {
            // The run's fields as values from here on: a run whose address reached a call (the rare growth) stayed in
            // memory, built field by field and loaded back in the caller (a dictionary's entries).
            return WriteFree(ref run.First, run.Count, run.Stride, run.InUse, item, 0, ref destination, available);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ulong WriteFree<TItem>(ref byte first, int count, nint stride, int inUse, TItem item,
            int next, ref byte destination, int available) where TItem : struct, INinoItem
        {
            // Twice from one body: runs without free entries (arrays, lists, most sets and dictionaries) with the
            // in-use test folded away, which leaves the loop's values the registers that hold them through the string
            // kernels' calls; with the test's rule too, the bytes left went to the stack (asm.py).
            Writer unused = default;
            int left = inUse == NinoRun.AllInUse
                ? WriteUntilFull(ref first, count, stride, NinoRun.AllInUse, item, next, ref destination, available,
                    out nint remaining, ref unused, streaming: false)
                : WriteUntilFull(ref first, count, stride, inUse, item, next, ref destination, available, out remaining,
                    ref unused, streaming: false);
            return remaining == 0 ? (uint)left : Stopped(remaining, stride, left);
        }

        /// <summary>
        /// <see cref="Write{TItem}"/> from the element at <paramref name="next"/>, which did not fit: the buffer grown
        /// for each element that does not fit and the loop gone on from it. Out of line: the rare path. The writer by
        /// reference and the run as its fields: a struct passed by value is copied with loads wider than the stores
        /// that just built it, which the CPU cannot forward (a store-forwarding stall per copy). As one out-of-line call
        /// taking and returning the writer by value, over a run passed by value, a top-level Dictionary&lt;int,
        /// string&gt; of one pair was written in 68 ns against main's 37 (perf: the copies of the writer and the run
        /// held most of its samples).
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteGrown<TItem>(ref byte first, int count, int stride, int inUse, TItem item, int next,
            ref Writer writer)
            where TItem : struct, INinoItem =>
            Grow(ref first, count, stride, inUse, item, next, false, ref writer);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int GrowLeaving<TItem>(ref byte first, int count, int stride, int inUse, int next,
            ref Writer writer)
            where TItem : struct, INinoItem =>
            Grow(ref first, count, stride, inUse, default(TItem), next, true, ref writer);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int Grow<TItem>(ref byte first, int count, int stride, int inUse, TItem item, int next,
            bool allowLeave, ref Writer writer)
            where TItem : struct, INinoItem
        {
            while (true)
            {
                int room = RoomFor(item, ref Unsafe.Add(ref first, (nint)next * stride));
                if (allowLeave && room == int.MinValue)
                    return next;
                writer.Ensure(room);
                ref byte destination = ref writer.FreeSpace(out int available);
                ulong left = WriteFree(ref first, count, stride, inUse, item, next, ref destination, available);
                writer.Commit(available - (int)left);
                int entries = (int)(left >> 32);
                if (entries == 0)
                    return count;
                next = count - entries;
            }
        }

        /// <summary>
        /// The write loop: from the element at <paramref name="next"/> on, each element of the run of
        /// <paramref name="count"/> at <paramref name="first"/> (<paramref name="stride"/> bytes apart) in use (the
        /// test <paramref name="inUse"/>, <see cref="NinoRun.InUse"/>), its <paramref name="item"/> written into the
        /// <paramref name="available"/> bytes at <paramref name="destination"/> once its longest form fits, or
        /// member by member through a growable cursor for items that can finish without a fallback. Returns the
        /// bytes left (low half) and the elements left (high half): 0 when every one was written, else from the first
        /// that did not fit. One check per element against the bytes left, in registers: a first pass summing the run's
        /// longest forms to reserve them once took longer (1,000 strings written 1.3 to 1.4 times as long, local quick
        /// runs).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int WriteUntilFull<TItem>(ref byte first, int count, nint stride, int inUse, TItem item,
            int next, ref byte destination, int available, out nint remaining, ref Writer writer, bool streaming)
            where TItem : struct, INinoItem
        {
            // Few values across the string kernels' calls, where x64 has five callee-saved registers for them: the
            // element and the destination move, the rest (the run's end, its stride, the destination's end) only read,
            // so whichever goes to the stack is a load, never a store and a reload carried from one element to the
            // next. The bytes left are the distance to the destination's end, not a count of their own: as a count the
            // bytes left and the destination were both carried through the stack (Dictionary<int, string>'s loop: a
            // store and a reload of each per pair, SimpleClass written in 1.18 times main's time).
            ref byte value = ref Unsafe.Add(ref first, next * stride);
            ref byte last = ref Unsafe.Add(ref first, count * stride);
            ref byte cursor = ref destination;
            ref byte end = ref Unsafe.Add(ref destination, (nint)(uint)available);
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

            if (streaming)
                growable.Back(ref writer);
            remaining = Unsafe.ByteOffset(ref value, ref last);
            return (int)Unsafe.ByteOffset(ref cursor, ref end);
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
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static int Read<TItem, TStore, TSlot>(scoped in NinoRun run, TItem item, ref byte data, int end,
            TStore store, TSlot slot)
            where TItem : struct, INinoItem
            where TStore : struct, INinoRunStore =>
            ReadCore(run, ref item, ref data, end, store, slot, 0, false, out _);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int ReadInPlace<TItem>(scoped in NinoRun run, scoped ref TItem item, ref byte data, int end)
            where TItem : struct, INinoItem =>
            ReadCore(run, ref item, ref data, end, default(InPlace), default(byte), 0, false, out _);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool TryReadInPlace<TItem>(scoped in NinoRun run, TItem item, ref byte data, int end, out int read)
            where TItem : struct, INinoItem
        {
            read = ReadCore(run, ref item, ref data, end, default(InPlace), default(byte), 0, true, out int left);
            return left == 0;
        }

        /// <summary>Reads a cursor run in place, stopping before the element that needs the full reader.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static int ReadUntilLeave<TItem>(scoped in NinoRun run, scoped ref int next, ref byte data, int end)
            where TItem : struct, INinoItem
        {
            TItem item = default;
            int read = run.Stride == Unsafe.SizeOf<nint>()
                ? ReadCore(run, ref item, ref data, end, default(InPlace), default(byte), next, true,
                    out int left, denseStride: Unsafe.SizeOf<nint>(), byEnd: true)
                : ReadCore(run, ref item, ref data, end, default(InPlace), default(byte), next, true, out left);
            next = run.Count - left;
            return read;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int ReadCore<TItem, TStore, TSlot>(scoped in NinoRun run, scoped ref TItem item, ref byte data, int end,
            TStore store, TSlot slot, int next, bool allowLeave, out int left, int denseStride = 0, bool byEnd = false)
            where TItem : struct, INinoItem
            where TStore : struct, INinoRunStore
        {
            ref byte source = ref data;
            // A store that adds each element uses this method's typed local. When the item and store inline, the
            // JIT can promote its fields and knows their assignments do not need heap write barriers.
            int stride = store.OneSlot ? 0 : denseStride == 0 ? run.Stride : denseStride;
            int available = end;
            ref byte element = ref (typeof(TSlot) != typeof(byte)
                ? ref Unsafe.As<TSlot, byte>(ref slot)
                : ref Unsafe.Add(ref run.First, (nint)next * stride));
            bool fresh = store.OneSlot || typeof(TStore) == typeof(FreshEntries);
            int remaining = run.Count - next;
            // A dense run can keep its end references across member reads and derive the count and available bytes.
            ref byte last = ref (byEnd ? ref Unsafe.Add(ref element, (nint)remaining * stride) : ref element);
            ref byte limit = ref (byEnd ? ref Unsafe.Add(ref data, (nint)(uint)end) : ref data);
            while (byEnd ? Unsafe.IsAddressLessThan(ref element, ref last) : remaining > 0)
            {
                int room = byEnd ? (int)Unsafe.ByteOffset(ref source, ref limit) : available;
                int read = item.ReadAt(ref source, room, ref element, fresh);
                if (item.Leaves && read < 0)
                {
                    if (allowLeave)
                        break;
                    NinoThrow.InvalidData("a cursor item left a run that requires a complete read.");
                }
                source = ref Unsafe.Add(ref source, (nint)(uint)read);
                store.Stored(ref element);
                if (!store.OneSlot)
                    element = ref NinoRun.Next(ref element, stride);
                if (!byEnd)
                {
                    available -= read;
                    remaining--;
                }
            }

            left = byEnd ? (Unsafe.AreSame(ref element, ref last) ? 0 : (int)((nint)Unsafe.ByteOffset(ref element, ref last) / stride))
                : remaining;
            return end - (byEnd ? (int)Unsafe.ByteOffset(ref source, ref limit) : available);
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
            public int Fill(scoped in NinoRun run, ref byte data, int end) => _utf8
                ? Read(run, default(Utf8StringFormatter), ref data, end, default(InPlace))
                : Read(run, default(StringFormatter), ref data, end, default(InPlace));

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
        /// The pairs of a <see cref="Dictionary{TKey,TValue}"/> keyed by strings added one at a time as each is read
        /// into the one entry (<see cref="MapTable{TKey,TValue}.Add(Dictionary{TKey,TValue}, TKey, TValue, bool,
        /// bool)"/>): generic over the value only, a value without references or a string
        /// (<see cref="PairAdds"/>), so never shared code.
        /// </summary>
        internal readonly struct KeyAdds<TValue> : INinoRunStore
        {
            private readonly Dictionary<string, TValue> _dictionary;
            private readonly bool _insert, _walk;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public KeyAdds(Dictionary<string, TValue> dictionary, bool insert, bool walk)
            {
                _dictionary = dictionary;
                _insert = insert;
                _walk = walk;
            }

            public bool OneSlot
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => true;
            }

            // A call on the store's home, as <see cref="SetAdds"/>'s.
            [MethodImpl(MethodImplOptions.NoInlining)]
            public void Stored(ref byte element)
            {
                ref var entry = ref Unsafe.As<byte, StringKey<TValue>>(ref element);
                MapTable<string, TValue>.Add(_dictionary, entry.Key, entry.Value, _insert, _walk);
            }
        }

        /// <summary>As <see cref="KeyAdds{TValue}"/>, a dictionary whose values are strings and keys are not.</summary>
        internal readonly struct ValueAdds<TKey> : INinoRunStore
        {
            private readonly Dictionary<TKey, string> _dictionary;
            private readonly bool _insert, _walk;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public ValueAdds(Dictionary<TKey, string> dictionary, bool insert, bool walk)
            {
                _dictionary = dictionary;
                _insert = insert;
                _walk = walk;
            }

            public bool OneSlot
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => true;
            }

            // A call on the store's home, as <see cref="SetAdds"/>'s.
            [MethodImpl(MethodImplOptions.NoInlining)]
            public void Stored(ref byte element)
            {
                ref var entry = ref Unsafe.As<byte, CollectionFields.MapEntry<TKey, string>>(ref element);
                MapTable<TKey, string>.Add(_dictionary, entry.Key, entry.Value, _insert, _walk);
            }
        }

        /// <summary>
        /// A read slot for two strings in either encoding. Its concrete members keep the item chain out of
        /// shared generic code, where invoking its read required an indirect call per pair.
        /// </summary>
        internal struct StringPair
        {
            public string Key, Value;

            internal readonly struct KeyMember : INinoMember
            {
                public int Size => Unsafe.SizeOf<string>();

                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                public ref byte Ref(ref byte item) => ref Unsafe.As<string, byte>(ref Unsafe.As<byte, StringPair>(ref item).Key);
            }

            internal readonly struct ValueMember : INinoMember
            {
                public int Size => Unsafe.SizeOf<string>();

                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                public ref byte Ref(ref byte item) => ref Unsafe.As<string, byte>(ref Unsafe.As<byte, StringPair>(ref item).Value);
            }
        }

        /// <summary>A scratch pair with one string key and a value of the other item type.</summary>
        internal struct StringKey<T>
        {
            public string Key;
            public T Value;

            internal readonly struct KeyMember : INinoMember
            {
                public int Size => Unsafe.SizeOf<string>();

                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                public ref byte Ref(ref byte item) =>
                    ref Unsafe.As<string, byte>(ref Unsafe.As<byte, StringKey<T>>(ref item).Key);
            }

            internal readonly struct ValueMember : INinoMember
            {
                public int Size => Unsafe.SizeOf<T>();

                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                public ref byte Ref(ref byte item) =>
                    ref Unsafe.As<T, byte>(ref Unsafe.As<byte, StringKey<T>>(ref item).Value);
            }
        }

        /// <summary>As <see cref="KeyAdds{TValue}"/>, a dictionary of strings to strings: not generic.</summary>
        internal readonly struct PairAdds : INinoRunStore
        {
            private readonly Dictionary<string, string> _dictionary;
            private readonly bool _insert, _walk;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public PairAdds(Dictionary<string, string> dictionary, bool insert, bool walk)
            {
                _dictionary = dictionary;
                _insert = insert;
                _walk = walk;
            }

            public bool OneSlot
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => true;
            }

            // A call on the store's home, as <see cref="SetAdds"/>'s.
            [MethodImpl(MethodImplOptions.NoInlining)]
            public void Stored(ref byte element)
            {
                ref var entry = ref Unsafe.As<byte, StringPair>(ref element);
                MapTable<string, string>.Add(_dictionary, entry.Key, entry.Value, _insert, _walk);
            }
        }

        /// <summary>
        /// As <see cref="PairAdds"/>, into a dictionary that guards its own buckets (strings on .NET: neither inserted
        /// nor walked, <see cref="HashTables.Plan{TKey,TValue}"/>): each pair added through the dictionary, a repeated
        /// key invalid data, inline in the read loop. Its one field, the dictionary, leaves the loop its source, bytes
        /// left, count and slot in the callee-saved registers; through <see cref="PairAdds"/>' call on its home each
        /// pair took a call more and its key and value back from memory (CommonTypesTest's StringDictionary: 1,000
        /// pairs read in 1.16 to 1.50 times main's time on runners, run 46116965014).
        /// </summary>
        internal readonly struct GuardedPairAdds : INinoRunStore
        {
            private readonly Dictionary<string, string> _dictionary;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public GuardedPairAdds(Dictionary<string, string> dictionary) => _dictionary = dictionary;

            public bool OneSlot
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => true;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Stored(ref byte element)
            {
                ref var entry = ref Unsafe.As<byte, StringPair>(ref element);
                if (entry.Key == null)
                    NinoThrow.NullKey(_dictionary);
                NinoCollections.AddUnique(_dictionary, entry.Key, entry.Value);
            }
        }

        /// <summary>As <see cref="GuardedPairAdds"/>, a dictionary keyed by strings whose values are not strings
        /// (<see cref="KeyAdds{TValue}"/>).</summary>
        internal readonly struct GuardedKeyAdds<TValue> : INinoRunStore
        {
            private readonly Dictionary<string, TValue> _dictionary;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public GuardedKeyAdds(Dictionary<string, TValue> dictionary) => _dictionary = dictionary;

            public bool OneSlot
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => true;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Stored(ref byte element)
            {
                ref var entry = ref Unsafe.As<byte, StringKey<TValue>>(ref element);
                if (entry.Key == null)
                    NinoThrow.NullKey(_dictionary);
                NinoCollections.AddUnique(_dictionary, entry.Key, entry.Value);
            }
        }
    }
}
