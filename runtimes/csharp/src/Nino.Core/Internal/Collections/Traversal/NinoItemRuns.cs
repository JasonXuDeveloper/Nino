using System.Runtime.CompilerServices;
using Nino.Core.CompilerServices;

namespace Nino.Core.Internal
{
    /// <summary>What the read loop of <see cref="NinoItemRuns"/> does with each element it read (constants, and a
    /// call).</summary>
    internal interface INinoRunStore
    {
        /// <summary>Whether the elements are new memory: nothing they hold is read or kept.</summary>
        bool Fresh { get; }

        /// <summary>Takes the element read at <paramref name="element"/>.</summary>
        void Stored(ref byte element);
    }

    /// <summary>What the write loop of <see cref="NinoItemRuns"/> knows of a run of entries (constants).</summary>
    internal interface INinoRunShape
    {
        /// <summary>The bytes from one entry to the next, or 0: the run's own (<see cref="NinoRun.Stride"/>).</summary>
        int Stride { get; }

        /// <summary>Whether every entry is in use: no test for a free one.</summary>
        bool AllInUse { get; }
    }

    /// <summary>
    /// The loops over a run whose elements are items (<see cref="INinoItem"/>): strings, pairs and tuples, flat structs
    /// and classes, whatever collection holds them. One loop writes (<see cref="WriteItems{TShape,TItem}"/>), one reads
    /// (<see cref="ReadItems{TItem,TStore,TSlot}"/>): each keeps one position, in a cursor the parts of an element move
    /// themselves. A write takes every element; a read stops at one the item leaves (a subtype, another type id), which
    /// goes through its formatter before the loop goes on. They are generic over structs only: code of their own for
    /// each item, never shared over a class.
    /// </summary>
    internal static class NinoItemRuns
    {
        /// <summary>The fewest elements a flat struct's run takes the loops with (<c>NinoRuns.ShortFlatValues</c>).</summary>
        public const int MinRun = 16;

        /// <summary>The fewest elements a run of a flat class with a type id is read with through its items.</summary>
        internal const int MinTypedReadRun = 4;

        /// <summary>
        /// A run whose elements leave once in more than <see cref="MixedRun"/> (after the first
        /// <see cref="MixedGrace"/> / <see cref="MixedRun"/> leaves) takes the rest element by element: entering the loop
        /// again after each one, a run of a flat base, every other element a subtype, wrote in 1.6 to 2.3 times the time
        /// of the base's run loop at 4 to 1,000 elements, where one in 13 took 0.67 to 0.83 (local, alternated, #440).
        /// </summary>
        private const int MixedRun = 8, MixedGrace = 8;

        /// <summary>
        /// Writes <paramref name="count"/> elements (at least one) through <paramref name="writer"/>: the room of each is
        /// checked once (<see cref="INinoWriteItem.WriteSpace"/>), free entries are skipped. It counts its elements: the
        /// address one entry after a set's last value may be the next object's, and moves with that.
        /// </summary>
        /// <remarks>
        /// Never inlined, and never behind a method that only calls it: the JIT inlines items until ten times (.NET 8;
        /// twenty from .NET 10) the time it estimates for the method it compiles, which follows that method's size, and
        /// past that only what this method calls itself. Behind a call of its own a base's chain of 32 types (16 on
        /// .NET 8) stayed a call for each element, with the cursor in memory. And each shape and item has a profile of
        /// its own: in one method for all kinds of keys, a set's loop was cold code after a dictionary with int keys
        /// (850 values of 8 subtypes: 5,500 to 12,100 cycles, Apple M4).
        /// </remarks>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void WriteItems<TShape, TItem>(TItem item, scoped ref byte element, int count, nint stride,
            int inUse, ref Writer writer)
            where TShape : struct, INinoRunShape
            where TItem : struct, INinoWriteItem
        {
            // Registers for the element, the count, the cursor, its free bytes and the writer: x64 keeps five across a
            // call, so a row's stride is a constant.
            if (default(TShape).Stride != 0)
                stride = default(TShape).Stride;
            if (default(TShape).AllInUse)
                inUse = NinoRun.AllInUse;
            int space = item.WriteSpace;
            var cursor = new NinoWriteCursor(ref writer);
            do
            {
                if (!NinoRun.Skips(ref element, inUse))
                {
                    cursor.Room(space, ref writer);
                    cursor.Advance(item.UnsafeWrite(ref element, ref cursor, 0, space, 0, ref writer));
                }

                element = ref Unsafe.Add(ref element, stride);
            } while (--count != 0);

            cursor.Back(ref writer);
        }

        /// <summary>Writes the elements of <paramref name="run"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write<TItem>(scoped in NinoRun run, TItem item, ref Writer writer)
            where TItem : struct, INinoWriteItem
        {
            if (run.Count == 0)
                return;
            if (run.InUse == NinoRun.AllInUse)
                Write<Spaced, TItem>(in run, item, ref writer);
            else
                Write<Entries, TItem>(in run, item, ref writer);
        }

        /// <summary>Writes the entries of <paramref name="run"/> (not empty), of the shape its caller knows.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write<TShape, TItem>(scoped in NinoRun run, TItem item, ref Writer writer)
            where TShape : struct, INinoRunShape
            where TItem : struct, INinoWriteItem =>
            WriteItems<TShape, TItem>(item, ref run.First, run.Count, run.Stride, run.InUse, ref writer);

        /// <summary>Writes <paramref name="count"/> values in a row (at least one) of an array or a list.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteRow<T, TItem>(scoped ref byte first, int count, ref Writer writer)
            where TItem : struct, INinoWriteItem
        {
            // A class's slots by the size of a reference: over T the method would be code shared by every class.
            if (typeof(T).IsValueType)
                WriteItems<Packed<T>, TItem>(default, ref first, count, 0, NinoRun.AllInUse, ref writer);
            else
                WriteItems<Packed<nint>, TItem>(default, ref first, count, 0, NinoRun.AllInUse, ref writer);
        }

        /// <summary>
        /// Writes the elements of <paramref name="run"/> (a class's every element in use) through
        /// <typeparamref name="TItem"/>. The run by <c>in</c> and the writer by reference, never by value (a copy right
        /// after the stores that built it waits for them, a fixed cost per run). <paramref name="depth"/>: the class
        /// bodies an element opens (its own and its nested members', a generator literal), the last at
        /// <c>Depth + depth - 1</c>. Bodies too deep are deferred by <typeparamref name="TFormatter"/>: the whole run goes
        /// that way.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteRun<T, TFormatter, TItem>(in NinoRun run, ref Writer writer, int depth)
            where TFormatter : struct, INinoFormatter<T>
            where TItem : struct, INinoWriteItem
        {
            if (depth != 0 && writer.Depth + depth > NinoDepth.Inline)
                NinoRuns.WriteEach<T, TFormatter>(in run, NinoRuns.NoLength, ref writer);
            else
                Write(in run, default(TItem), ref writer);
        }

        /// <summary>
        /// Reads <paramref name="count"/> elements from the <paramref name="available"/> bytes at
        /// <paramref name="data"/>, each handed to <typeparamref name="TStore"/>: in place, <paramref name="stride"/>
        /// bytes apart, or all of them into one local where <typeparamref name="TSlot"/> is its type and not
        /// <c>byte</c>. When the item and the store inline, the JIT promotes that local's fields and knows that they need
        /// no write barrier. Returns the bytes left, or the bytes left where the first element the item leaves begins with
        /// the elements from it on in the upper half: in a register, since the address of an <c>out</c> parameter stayed
        /// in one of the five registers x64 keeps across a string's allocation, so its length went through the stack.
        /// </summary>
        /// <remarks>
        /// Each item checks its lengths against the bytes left before it allocates, and the caller sized the run by the
        /// data (a count of at least a byte each), so a rejected read has allocated in proportion to the bytes it read. A
        /// first pass that measured every length of the run before reading any took longer (a chain of dependent loads,
        /// one per string: 1,000 strings read 1.1 to 1.3 times as long, local quick runs). Few values across the calls
        /// of the items and the store: with the data, the position and the end, and the store's fields in registers, a
        /// set's read kept its position, count and element on the stack and read 1,000 strings 1.3 to 1.5 times as long
        /// (asm.py, local quick runs).
        /// </remarks>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static long ReadItems<TItem, TStore, TSlot>(scoped ref TItem item, scoped ref byte element, int count,
            nint stride, ref byte data, int available, TStore store)
            where TItem : struct, INinoReadItem
            where TStore : struct, INinoRunStore
        {
            var cursor = new NinoReadCursor(ref data, available);
            TSlot slot = default;
            for (; count > 0; count--)
            {
                ref byte target = ref (typeof(TSlot) == typeof(byte)
                    ? ref element
                    : ref Unsafe.As<TSlot, byte>(ref slot));
                int before = cursor.Available;
                cursor.Hold(item.FixedBytes);
                // The store's constant itself: it folds while the JIT imports, a local set from one does not.
                if (!item.UnsafeRead(ref cursor, ref target, store.Fresh) && (item.Leaves & NinoLeaves.Read) != 0)
                    return ((long)count << 32) | (uint)before;
                store.Stored(ref target);
                if (typeof(TSlot) == typeof(byte))
                    element = ref Unsafe.AddByteOffset(ref element, stride);
            }

            return (uint)cursor.Available;
        }

        /// <summary>Reads <paramref name="count"/> elements of a row of <typeparamref name="T"/>, of which
        /// <paramref name="item"/> leaves none; returns the bytes left.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static int ReadRow<T, TItem, TStore>(TItem item, scoped ref byte first, int count, ref byte data,
            int available)
            where TItem : struct, INinoReadItem
            where TStore : struct, INinoRunStore =>
            BytesLeft<TItem>(ReadItems<TItem, TStore, byte>(ref item, ref first, count, Unsafe.SizeOf<T>(), ref data,
                available, default));

        /// <summary>
        /// Reads values in a row of an array or a list, none of which <typeparamref name="TItem"/> leaves, into new
        /// memory where <paramref name="fresh"/>; returns the bytes left.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int ReadValues<T, TItem>(scoped ref byte first, int count, ref byte data, int available,
            bool fresh)
            where TItem : struct, INinoReadItem
        {
            if (fresh)
                return typeof(T).IsValueType
                    ? ReadRow<T, TItem, FreshEntries>(default, ref first, count, ref data, available)
                    : ReadRow<nint, TItem, FreshEntries>(default, ref first, count, ref data, available);
            return typeof(T).IsValueType
                ? ReadRow<T, TItem, InPlace>(default, ref first, count, ref data, available)
                : ReadRow<nint, TItem, InPlace>(default, ref first, count, ref data, available);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static long ReadEntries<TItem, TStore>(TItem item, scoped in NinoRun run, int left, ref byte data,
            int available)
            where TItem : struct, INinoReadItem
            where TStore : struct, INinoRunStore
        {
            nint stride = run.Stride;
            return ReadItems<TItem, TStore, byte>(ref item, ref Unsafe.Add(ref run.First, (run.Count - left) * stride),
                left, stride, ref data, available, default);
        }

        /// <summary>
        /// Reads the elements of <paramref name="run"/> (every one in use) in place from the data at
        /// <paramref name="data"/> (<paramref name="end"/> bytes), none of which <paramref name="item"/> leaves; returns
        /// the bytes read.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int Read<TItem, TStore>(scoped in NinoRun run, TItem item, ref byte data, int end, TStore store)
            where TItem : struct, INinoReadItem
            where TStore : struct, INinoRunStore =>
            end - BytesLeft<TItem>(ReadEntries<TItem, TStore>(item, in run, run.Count, ref data, end));

        /// <summary>As <see cref="Read{TItem,TStore}"/>, the loop in the caller, which keeps what
        /// <paramref name="item"/> has counted.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int ReadInPlace<TItem, TStore>(scoped in NinoRun run, scoped ref TItem item, ref byte data,
            int end, TStore store)
            where TItem : struct, INinoReadItem
            where TStore : struct, INinoRunStore =>
            end - BytesLeft<TItem>(ReadItems<TItem, TStore, byte>(ref item, ref run.First, run.Count, run.Stride,
                ref data, end, store));

        /// <summary>As <see cref="ReadInPlace{TItem,TStore}"/>, up to the first element <paramref name="item"/> leaves:
        /// whether there was none.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryReadInPlace<TItem>(scoped in NinoRun run, TItem item, ref byte data, int end, out int read)
            where TItem : struct, INinoReadItem
        {
            long state = ReadItems<TItem, InPlace, byte>(ref item, ref run.First, run.Count, run.Stride, ref data,
                end, default);
            read = end - (int)state;
            return state >> 32 == 0;
        }

        /// <summary>
        /// Reads <paramref name="count"/> elements one after another into one local, as <paramref name="slot"/>'s type,
        /// which <paramref name="store"/> hands on (a set's or a dictionary's adds); returns the bytes read.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int ReadEach<TItem, TStore, TSlot>(TItem item, int count, ref byte data, int end, TStore store,
            TSlot slot)
            where TItem : struct, INinoReadItem
            where TStore : struct, INinoRunStore =>
            end - ReadSlots<TItem, TStore, TSlot>(item, count, ref data, end, store);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int ReadSlots<TItem, TStore, TSlot>(TItem item, int count, ref byte data, int available,
            TStore store)
            where TItem : struct, INinoReadItem
            where TStore : struct, INinoRunStore =>
            BytesLeft<TItem>(ReadItems<TItem, TStore, TSlot>(ref item, ref data, count, 0, ref data, available, store));

        // An item that may leave, where its run has nobody to read what it left.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int BytesLeft<TItem>(long state) where TItem : struct, INinoReadItem
        {
            if ((default(TItem).Leaves & NinoLeaves.Read) != 0 && state >> 32 != 0)
                NinoThrow.InvalidData("a cursor item left a run that requires a complete read.");
            return (int)state;
        }

        /// <summary>
        /// As <see cref="WriteRun{T,TFormatter,TItem}"/>, the read in place. A run of objects may name a second item,
        /// <typeparamref name="TEmpty"/>, for its empty slots: each of the two reads as far as its kind of slot goes, so a
        /// list that is new, or whose elements are all kept, stays in one loop.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ReadRun<T, TFormatter, TItem, TEmpty>(in NinoRun run, ref Reader reader, int depth)
            where TFormatter : struct, INinoFormatter<T>
            where TItem : struct, INinoReadItem
            where TEmpty : struct, INinoReadItem
        {
            if (depth != 0 && reader.Depth + depth > NinoDepth.Inline)
            {
                ReadRest<T, TFormatter>(ref run.First, run.Count, run.Stride, ref reader);
                return;
            }

            bool empty = IsEmpty<T, TItem, TEmpty>(ref run.First);
            int left = ReadFrom<TItem, TEmpty>(in run, run.Count, empty, ref reader);
            if (((default(TItem).Leaves | default(TEmpty).Leaves) & NinoLeaves.Read) != 0 && left != 0)
                ReadLeft<T, TFormatter, TItem, TEmpty>(in run, left, empty, ref reader);
        }

        // Whether the element is one for the second item. The class test first: in code shared over a class, a struct's
        // one item would be looked up twice.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsEmpty<T, TItem, TEmpty>(scoped ref byte element) =>
            !typeof(T).IsValueType && typeof(TEmpty) != typeof(TItem) && Unsafe.As<byte, object>(ref element) == null;

        // The elements left: the first is one the item leaves.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int ReadFrom<TItem, TEmpty>(scoped in NinoRun run, int left, bool empty, ref Reader reader)
            where TItem : struct, INinoReadItem
            where TEmpty : struct, INinoReadItem
        {
            long state = empty
                ? ReadEntries<TEmpty, InPlace>(default, in run, left, ref reader.Peek(), reader.Remaining)
                : ReadEntries<TItem, InPlace>(default, in run, left, ref reader.Peek(), reader.Remaining);
            reader.UnsafeAdvance(reader.Remaining - (int)state);
            return (int)(state >> 32);
        }

        /// <summary>
        /// The elements from the first one the loop left: one of the other item's kind of slot goes to that one's loop,
        /// any other (a base's subtype, a keyed body whose writer had another order or members this version lacks)
        /// through the formatter.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ReadLeft<T, TFormatter, TItem, TEmpty>(scoped in NinoRun run, int left, bool empty,
            ref Reader reader)
            where TFormatter : struct, INinoFormatter<T>
            where TItem : struct, INinoReadItem
            where TEmpty : struct, INinoReadItem
        {
            int stride = run.Stride;
            int leaves = 0;
            do
            {
                ref byte element = ref Unsafe.Add(ref run.First, (nint)(run.Count - left) * stride);
                if (IsEmpty<T, TItem, TEmpty>(ref element) == empty)
                {
                    ReadOne<T, TFormatter>(ref element, ref reader);
                    if (--left == 0)
                        return;
                    element = ref Unsafe.Add(ref element, stride);
                    if (++leaves * MixedRun > run.Count - left + MixedGrace)
                    {
                        ReadRest<T, TFormatter>(ref element, left, stride, ref reader);
                        return;
                    }
                }

                empty = IsEmpty<T, TItem, TEmpty>(ref element);
                left = ReadFrom<TItem, TEmpty>(in run, left, empty, ref reader);
            } while (left != 0);
        }

        // On a copy of the reader, whose address the formatter's code takes: the caller's stays in registers.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ReadOne<T, TFormatter>(scoped ref byte element, ref Reader reader)
            where TFormatter : struct, INinoFormatter<T>
        {
            Reader copy = reader;
            default(TFormatter).Deserialize(ref copy, ref Unsafe.As<byte, T>(ref element));
            reader = copy;
        }

        /// <summary>Reads elements one by one through their formatter.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void ReadRest<T, TFormatter>(scoped ref byte first, int count, int stride, ref Reader reader)
            where TFormatter : struct, INinoFormatter<T>
        {
            Reader copy = reader;
            NinoRuns.ReadLoop<T, TFormatter>(ref first, count, stride, ref copy);
            reader = copy;
        }

        /// <summary>Elements in a row: the stride is what one takes, a constant.</summary>
        internal readonly struct Packed<TSlot> : INinoRunShape
        {
            public int Stride
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => Unsafe.SizeOf<TSlot>();
            }

            public bool AllInUse
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => true;
            }
        }

        /// <summary>Entries the run's stride apart, all in use.</summary>
        internal readonly struct Spaced : INinoRunShape
        {
            public int Stride
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => 0;
            }

            public bool AllInUse
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => true;
            }
        }

        /// <summary>Entries of a set or a dictionary, some of them free.</summary>
        internal readonly struct Entries : INinoRunShape
        {
            public int Stride
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => 0;
            }

            public bool AllInUse
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => false;
            }
        }

        /// <summary>The elements read over what they hold.</summary>
        internal readonly struct InPlace : INinoRunStore
        {
            public bool Fresh
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => false;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Stored(ref byte element)
            {
            }
        }

        /// <summary>Elements in new memory: a new array's, or a hash table's entries, linked once every one has been
        /// read.</summary>
        internal readonly struct FreshEntries : INinoRunStore
        {
            public bool Fresh
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => true;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Stored(ref byte element)
            {
            }
        }
    }
}
