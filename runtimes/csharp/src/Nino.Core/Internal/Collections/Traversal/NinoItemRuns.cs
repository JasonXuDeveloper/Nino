using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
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

    /// <summary>How the elements that left the read loop of <see cref="NinoItemRuns"/> are read: through
    /// formatters.</summary>
    internal interface INinoRunRest
    {
        /// <summary>Reads <paramref name="count"/> elements in place: one that left, or the rest of a run of which many
        /// did.</summary>
        void Read(scoped ref byte first, int count, int stride, ref Reader reader);
    }

    /// <summary>Where a write loop (<see cref="NinoItemRuns"/>, <see cref="NinoRuns"/>) finds the elements of a run:
    /// what it knows as a constant takes no register.</summary>
    internal interface INinoRunShape
    {
        /// <summary>The bytes from one element to the next.</summary>
        nint Stride { get; }

        /// <summary>Which entries are in use, as <see cref="NinoRun.InUse"/> says it.</summary>
        int InUse { get; }
    }

    /// <summary>
    /// The loops over a run whose elements are items (<see cref="INinoItem"/>): strings, pairs and tuples, flat structs
    /// and classes, whatever collection holds them. One loop writes (<see cref="WriteItemsInline{TShape,TItem}"/>), one reads
    /// (<see cref="ReadItems{TItem,TStore,TSlot}"/>): each keeps one position, in a cursor the parts of an element move
    /// themselves. A write takes every element; a read stops at one the item leaves (a subtype, another type id), which
    /// goes through its formatter before the loop goes on. They are generic over structs only: code of their own for
    /// each item, never shared over a class.
    /// </summary>
    internal static class NinoItemRuns
    {
        /// <summary>The fewest elements a flat struct's run is read with through its items
        /// (<c>NinoRuns.ShortFlatValues</c>).</summary>
        public const int MinRun = 16;

        /// <summary>The fewest elements a run of a flat class with a type id is read with through its items.</summary>
        internal const int MinTypedReadRun = 4;

        /// <summary>
        /// A run whose elements leave once in more than <see cref="MixedRun"/> (after the first
        /// <see cref="MixedGrace"/> / <see cref="MixedRun"/> leaves) takes the rest element by element: entering the
        /// loop again after each one, a run of a flat base, every other element a subtype, wrote in 1.6 to 2.3 times
        /// the time of the base's run loop at 4 to 1,000 elements, where one in 13 took 0.67 to 0.83 (local,
        /// alternated, #440).
        /// </summary>
        private const int MixedRun = 8, MixedGrace = 8;

        /// <summary>
        /// Writes <paramref name="count"/> elements (at least one) into <paramref name="free"/>, all that is free in
        /// the buffer of <paramref name="owner"/>; returns what is left. <paramref name="writer"/> is the caller's
        /// where the item hands it to formatters, else none. The room of each element is checked once
        /// (<see cref="INinoWriteItem.WriteSpace"/>), free entries are skipped. It counts its elements: the address one
        /// entry after a set's last value may be the next object's, and moves with that.
        /// </summary>
        /// <remarks>
        /// A method of its own (<see cref="Outlined{TShape,TItem}"/>) but for a small base's row, whose lists are often of
        /// one or two values and whose cases are a few instructions (<see cref="INinoWriteCases.IsSmall"/>): that one is
        /// inlined into the collection's write. Never behind a method that only calls it: the JIT inlines items until ten
        /// times (.NET 8; twenty from .NET 10) the time it estimates for the method it compiles, which follows that
        /// method's size, and past that only what this method calls itself. Behind a call of its own a base's chain of
        /// 32 types (16 on .NET 8) stayed a call for each element, with the cursor in memory; raw members, a few
        /// instructions each, fit even so (<see cref="WriteFixedRow{TItem}"/>; 64 of them, on .NET 8 too). And each
        /// shape and item has a profile of its own: in one method for all kinds of keys, a set's loop was cold code
        /// after a dictionary with int keys (850 values of 8 subtypes: 5,500 to 12,100 cycles, Apple M4).
        /// </remarks>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Span<byte> WriteItemsInline<TShape, TItem>(scoped ref byte element, int count, Span<byte> free,
            NinoArrayBufferWriter owner, scoped ref Writer writer, TItem item, TShape shape)
            where TShape : struct, INinoRunShape
            where TItem : struct, INinoWriteItem
        {
            int space = item.WriteSpace;
            nint stride = shape.Stride;
            // Not null from here on: the cursor never asks the writer for the buffer.
            _ = owner.Index;
            var cursor = new NinoWriteCursor(free, owner);
            do
            {
                if (shape.InUse == NinoRun.AllInUse || !NinoRun.Skips(ref element, shape.InUse))
                {
                    cursor.Room(space, ref writer);
                    int written = item.UnsafeWrite(ref element, ref cursor, 0, space, 0, ref writer);
#if NET8_0_OR_GREATER
                    // NinoWriteCursor.Advance and Free by hand: the JIT inlines in the order of the code, and where a
                    // base's cases use up what it gives one method, a call on the cursor after them kept it in memory
                    // (20 raw subtypes on .NET 8: 1.4 times as long). The step before the item, with the next element,
                    // took 1.06 to 1.19 times as long for strings.
                    cursor.Cur = ref Unsafe.Add(ref cursor.Cur, (nuint)(uint)written);
                    cursor.Avail -= written;
#else
                    cursor.Advance(written);
#endif
                }

                element = ref Unsafe.Add(ref element, stride);
            } while (--count != 0);

            return MemoryMarshal.CreateSpan(ref cursor.Cur, cursor.Avail);
        }

        // The loop as a method of its own: through its address, the one call the JIT does not inline it at. A method
        // marked NoInlining that forwards to it is what the JIT then compiles, and it gives a method inlining in
        // proportion to its own IL: the cases of 16 and 32 types stayed calls (1.4 times as long on .NET 8). Called where
        // the loop is needed, not through a helper: code that is not optimized has a frame for each, and a tree of lists
        // ran out of a 512 KB stack before the depth at which its bodies are deferred.
        private static unsafe class Outlined<TShape, TItem>
            where TShape : struct, INinoRunShape
            where TItem : struct, INinoWriteItem
        {
#if NET8_0_OR_GREATER
            public static readonly delegate*<ref byte, int, Span<byte>, NinoArrayBufferWriter, ref Writer, TItem, TShape,
                Span<byte>> Loop = &WriteItemsInline<TShape, TItem>;
#else
            [MethodImpl(MethodImplOptions.NoInlining)]
            public static Span<byte> Loop(scoped ref byte element, int count, Span<byte> free,
                NinoArrayBufferWriter owner, scoped ref Writer writer, TItem item, TShape shape) =>
                WriteItemsInline(ref element, count, free, owner, ref writer, item, shape);
#endif
        }

        /// <summary>
        /// Writes <paramref name="count"/> elements (at least one) from <paramref name="first"/> on, after that count
        /// where <paramref name="counted"/> (a constant). The count goes under the cursor the loop takes: through the
        /// writer, the loop's first load waited for the store of the position after it.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe void Write<TShape, TItem>(TShape shape, TItem item, scoped ref byte first, int count,
            bool counted, ref Writer writer)
            where TShape : struct, INinoRunShape
            where TItem : struct, INinoWriteItem
        {
            var owner = writer.UnsafeBuffer;
            var free = writer.UnsafeFree;
            if (counted)
                free = WriteLength(count, free, owner);
            // The writer itself only for an item that hands it to a formatter: its address in a call keeps a top-level
            // write's in memory. Locals and one call: code that is not optimized keeps a copy of every argument that
            // waits for a call among the others, for each level of a tree.
            ref Writer target = ref Calls<TItem>.Formatters ? ref writer : ref Writer.None;
#pragma warning disable CS9082, CS9088, CS9094 // what the loop returns is in the buffer: it declares its references scoped
            free = Outlined<TShape, TItem>.Loop(ref first, count, free, owner, ref target, item, shape);
            writer.UnsafeSetFree(free);
#pragma warning restore CS9082, CS9088, CS9094
        }

        /// <summary>As <see cref="Write{TShape,TItem}(TShape, TItem, ref byte, int, bool, ref Writer)"/>, the loop part of
        /// the caller: for a small base's row (<see cref="INinoWriteCases.IsSmall"/>).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteInline<TShape, TItem>(TShape shape, TItem item, scoped ref byte first, int count,
            bool counted, ref Writer writer)
            where TShape : struct, INinoRunShape
            where TItem : struct, INinoWriteItem
        {
            var free = writer.UnsafeFree;
            if (counted)
                free = WriteLength(count, free, writer.UnsafeBuffer);
            writer.UnsafeSetFree(WriteItemsInline(ref first, count, free, writer.UnsafeBuffer, ref writer, item, shape));
        }

        /// <summary>
        /// Writes <paramref name="count"/> elements (at least one) of an item that calls no formatter into
        /// <paramref name="free"/>, all that is free in the buffer of <paramref name="owner"/>; returns what is left of
        /// it, or of the buffer that took its place.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe Span<byte> Write<TShape, TItem>(TShape shape, TItem item, scoped ref byte first, int count,
            Span<byte> free, NinoArrayBufferWriter owner)
            where TShape : struct, INinoRunShape
            where TItem : struct, INinoWriteItem =>
#pragma warning disable CS9088 // as above
            Outlined<TShape, TItem>.Loop(ref first, count, free, owner, ref Writer.None, item, shape);
#pragma warning restore CS9088

        /// <summary>Writes the count of a run in front of it, into <paramref name="free"/> as
        /// <see cref="Write{TShape,TItem}(TShape, TItem, ref byte, int, Span{byte}, NinoArrayBufferWriter)"/> takes
        /// it; returns what is left.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Span<byte> WriteLength(int length, Span<byte> free, NinoArrayBufferWriter owner)
        {
            if (free.Length < sizeof(int))
                free = Grow(owner, free.Length, sizeof(int));
            NinoUnsafe.Write(ref MemoryMarshal.GetReference(free), length);
            return MemoryMarshal.CreateSpan(ref Unsafe.Add(ref MemoryMarshal.GetReference(free), sizeof(int)),
                free.Length - sizeof(int));
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static Span<byte> Grow(NinoArrayBufferWriter owner, int available, int size)
        {
            ref byte free = ref Writer.GrowAt(owner, available, 0, size);
            return MemoryMarshal.CreateSpan(ref free, owner.FreeCapacity);
        }

        /// <summary>Whether an item hands the writer to formatters. A field: the JIT folds it while it imports the
        /// test, before the arm not taken has the writer's address.</summary>
        private static class Calls<TItem> where TItem : struct, INinoWriteItem
        {
#if NET8_0_OR_GREATER
            public static readonly bool Formatters = (default(TItem).Leaves & NinoLeaves.Write) != 0;
#else
            public static bool Formatters
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => (default(TItem).Leaves & NinoLeaves.Write) != 0;
            }
#endif
        }

        /// <summary>Writes the elements of <paramref name="run"/> (not empty) as <see cref="Write{TShape,TItem}(TShape,
        /// TItem, ref byte, int, Span{byte}, NinoArrayBufferWriter)"/> does. With <paramref name="inline"/> (a constant) the loop without free entries is
        /// part of the caller: a method called once per collection, and items that take little of what the JIT inlines
        /// into it (<see cref="Outlined{TShape,TItem}"/>).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Span<byte> Write<TItem>(scoped in NinoRun run, TItem item, Span<byte> free,
            NinoArrayBufferWriter owner, bool inline) where TItem : struct, INinoWriteItem
        {
            // A loop without the test for a free entry where there is none: 10 cycles against 12 for an entry of two
            // short strings (Apple M4).
            if (run.InUse != NinoRun.AllInUse)
                return Write(new Entries(run.Stride, run.InUse), item, ref run.First, run.Count, free, owner);
            return inline
                ? WriteItemsInline(ref run.First, run.Count, free, owner, ref Writer.None, item, new Spaced(run.Stride))
                : Write(new Spaced(run.Stride), item, ref run.First, run.Count, free, owner);
        }

        /// <summary>Writes the elements of <paramref name="run"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write<TItem>(scoped in NinoRun run, TItem item, ref Writer writer)
            where TItem : struct, INinoWriteItem
        {
            if (run.Count == 0)
                return;
            if (run.InUse == NinoRun.AllInUse)
                Write(new Spaced(run.Stride), item, ref run.First, run.Count, counted: false, ref writer);
            else
                Write(new Entries(run.Stride, run.InUse), item, ref run.First, run.Count, counted: false, ref writer);
        }

        /// <summary>Writes <paramref name="count"/> values in a row (at least one) of an array or a list, after that
        /// count where <paramref name="counted"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteRow<T, TItem>(scoped ref byte first, int count, bool counted, ref Writer writer)
            where TItem : struct, INinoWriteItem
        {
            // A class's slots by the size of a reference: over T the method would be code shared by every class.
            if (typeof(T).IsValueType)
                Write(default(Packed<T>), default(TItem), ref first, count, counted, ref writer);
            else
                Write(default(Packed<nint>), default(TItem), ref first, count, counted, ref writer);
        }

        /// <summary>
        /// As <see cref="WriteRow{T,TItem}"/>, a class whose bodies all have one size: the room of the row is checked
        /// once, with the bytes of a count whether it writes one or not. Writes to <paramref name="destination"/>, the
        /// first of <paramref name="available"/> free bytes in the buffer of <paramref name="owner"/>; returns what is
        /// left of them, or of the buffer that took its place.
        /// </summary>
        // The count is written here, and the cursor comes as the writer has it: in a list of lists the caller stands
        // as deep as the JIT inlines, where each helper more is a call for every inner list and a span goes through
        // memory.
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static ReadOnlySpan<byte> WriteFixedRow<TItem>(scoped ref byte first, int count, bool counted,
            ref byte destination, int available, NinoArrayBufferWriter owner) where TItem : struct, INinoWriteItem
        {
            int space = default(TItem).WriteSpace;
            // 64 bits: the product of a count and a size cannot overflow.
            if ((ulong)(uint)count * (uint)space + NinoWire.LengthSize > (uint)available)
                return WriteGrowingRow<TItem>(ref first, count, counted, ref destination, available, owner);
            if (counted)
            {
                NinoUnsafe.Write(ref destination, count);
                destination = ref Unsafe.Add(ref destination, NinoWire.LengthSize);
                available -= NinoWire.LengthSize;
            }

            ref byte end = ref MemoryMarshal.GetReference(WriteItemsInline(ref first, count,
                MemoryMarshal.CreateSpan(ref destination, available), owner, ref Writer.None, new Fitting<TItem>(space),
                default(Packed<nint>)));
            return MemoryMarshal.CreateReadOnlySpan(ref end,
                available - (int)Unsafe.ByteOffset(ref destination, ref end));
        }

        // A row that may not fit, whose elements then ask for their room one by one: where many are null, room for
        // the longest form of each would grow the buffer for nothing. Out of line: the first use of the other loop's
        // address initializes the type that holds it, a call every row saved five registers for.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ReadOnlySpan<byte> WriteGrowingRow<TItem>(scoped ref byte first, int count, bool counted,
            ref byte destination, int available, NinoArrayBufferWriter owner) where TItem : struct, INinoWriteItem
        {
            var free = MemoryMarshal.CreateSpan(ref destination, available);
            if (counted)
                free = WriteLength(count, free, owner);
            return Write(default(Packed<nint>), default(TItem), ref first, count, free, owner);
        }

        // An element of a row that fits as a whole: it asks for no room, and the cursor knows that of this element
        // alone. What is left is found behind the loop, one instruction less for each element than counting it.
        private readonly struct Fitting<TItem> : INinoWriteItem where TItem : struct, INinoWriteItem
        {
            private readonly int _space;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public Fitting(int space) => _space = space;

            public NinoLeaves Leaves
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => default(TItem).Leaves;
            }

            public int WriteSpace
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => 0;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public int UnsafeWrite(ref byte item, ref NinoWriteCursor cursor, int at, int space, int open,
                ref Writer writer)
            {
                cursor.Avail = _space;
                return default(TItem).UnsafeWrite(ref item, ref cursor, at, _space, open, ref writer);
            }
        }

        /// <summary>
        /// Writes the elements of <paramref name="run"/> (a class's every element in use) through
        /// <typeparamref name="TItem"/>. The run by <c>in</c> and the writer by reference, never by value (a copy right
        /// after the stores that built it waits for them, a fixed cost per run). <paramref name="depth"/>: the class
        /// bodies an element opens (its own and its nested members', a generator literal), the last at
        /// <c>Depth + depth - 1</c>. Bodies too deep are deferred by <typeparamref name="TFormatter"/>: the whole run
        /// goes that way.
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
        /// <c>byte</c>. When the item and the store inline, the JIT promotes that local's fields and knows that they
        /// need no write barrier. Returns the bytes left, or the bytes left where the first element the item leaves
        /// begins with the elements from it on in the upper half: in a register, since the address of an <c>out</c>
        /// parameter stayed in one of the five registers x64 keeps across a string's allocation, so its length went
        /// through the stack.
        /// </summary>
        /// <remarks>
        /// Each item checks its lengths against the bytes left before it allocates, and the caller sized the run by the
        /// data (a count of at least a byte each), so a rejected read has allocated in proportion to the bytes it read.
        /// A first pass that measured every length of the run before reading any took longer (a chain of dependent
        /// loads, one per string: 1,000 strings read 1.1 to 1.3 times as long, local quick runs). Few values across the
        /// calls of the items and the store: with the data, the position and the end, and the store's fields in
        /// registers, a set's read kept its position, count and element on the stack and read 1,000 strings 1.3 to 1.5
        /// times as long (asm.py, local quick runs).
        /// </remarks>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static long ReadItems<TItem, TStore, TSlot>(scoped ref TItem item, scoped ref byte element, int count,
            nint stride, ref byte data, int available, TStore store)
            where TItem : struct, INinoReadItem
            where TStore : struct, INinoRunStore
        {
            TSlot slot = default;
            var cursor = new NinoReadCursor(ref data, available);
            for (; count != 0; count--)
            {
                ref byte target = ref (typeof(TSlot) == typeof(byte)
                    ? ref element
                    : ref Unsafe.As<TSlot, byte>(ref slot));
                cursor.Begin();
                // Widened: an int the JIT merges with the cursor's own and moves twice an element, and each step of the
                // bytes left waits for the moves.
                long left = cursor.Available;
                cursor.Hold(item.FixedBytes);
                // The store's constant itself: it folds while the JIT imports, a local set from one does not.
                if (!item.UnsafeRead(ref cursor, ref target, store.Fresh) && (item.Leaves & NinoLeaves.Read) != 0)
                    return ((long)count << 32) | (uint)left;
                cursor.Settle();
                store.Stored(ref target);
                if (typeof(TSlot) == typeof(byte))
                    element = ref Unsafe.AddByteOffset(ref element, stride);
            }

            return (uint)cursor.Available;
        }

        /// <summary>Reads <paramref name="count"/> elements of a row of <typeparamref name="T"/>, of which
        /// <typeparamref name="TItem"/> leaves none; returns the bytes left.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static int ReadRow<T, TItem, TStore>(scoped ref byte first, int count, ref byte data, int available)
            where TItem : struct, INinoReadItem
            where TStore : struct, INinoRunStore
        {
            TItem item = default;
            return BytesLeft<TItem>(ReadItems<TItem, TStore, byte>(ref item, ref first, count, Unsafe.SizeOf<T>(),
                ref data, available, default));
        }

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
                    ? ReadRow<T, TItem, FreshEntries>(ref first, count, ref data, available)
                    : ReadRow<nint, TItem, FreshEntries>(ref first, count, ref data, available);
            return typeof(T).IsValueType
                ? ReadRow<T, TItem, InPlace>(ref first, count, ref data, available)
                : ReadRow<nint, TItem, InPlace>(ref first, count, ref data, available);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static long ReadEntries<TItem, TStore>(scoped in NinoRun run, int left, ref byte data, int available,
            TItem item)
            where TItem : struct, INinoReadItem
            where TStore : struct, INinoRunStore
        {
            nint stride = run.Stride;
            return ReadItems<TItem, TStore, byte>(ref item, ref Unsafe.Add(ref run.First, (run.Count - left) * stride),
                left, stride, ref data, available, default);
        }

        /// <summary>
        /// Reads the elements of <paramref name="run"/> (every one in use) in place from the data at
        /// <paramref name="data"/> (<paramref name="end"/> bytes), none of which <paramref name="item"/> leaves;
        /// returns the bytes read.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int Read<TItem, TStore>(scoped in NinoRun run, TItem item, ref byte data, int end, TStore store)
            where TItem : struct, INinoReadItem
            where TStore : struct, INinoRunStore =>
            end - BytesLeft<TItem>(ReadEntries<TItem, TStore>(in run, run.Count, ref data, end, item));

        /// <summary>As <see cref="Read{TItem,TStore}"/>, the loop in the caller, which keeps what
        /// <paramref name="item"/> has counted.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int ReadInPlace<TItem, TStore>(scoped in NinoRun run, scoped ref TItem item, ref byte data,
            int end, TStore store)
            where TItem : struct, INinoReadItem
            where TStore : struct, INinoRunStore =>
            end - BytesLeft<TItem>(ReadItems<TItem, TStore, byte>(ref item, ref run.First, run.Count, run.Stride,
                ref data, end, store));

        /// <summary>
        /// Reads <paramref name="count"/> elements one after another into one local, as <paramref name="slot"/>'s type,
        /// which <paramref name="store"/> hands on (a set's or a dictionary's adds); returns the bytes read.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int ReadEach<TItem, TStore, TSlot>(TItem item, int count, ref byte data, int end, TStore store,
            TSlot slot)
            where TItem : struct, INinoReadItem
            where TStore : struct, INinoRunStore =>
            end - ReadSlots<TItem, TStore, TSlot>(count, ref data, end, item, store);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int ReadSlots<TItem, TStore, TSlot>(int count, ref byte data, int available, TItem item,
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
        /// <typeparamref name="TEmpty"/>, for its empty slots: each of the two reads as far as its kind of slot goes,
        /// so a list that is new, or whose elements are all kept, stays in one loop.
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
            int left = ReadFrom<TItem, TEmpty>(in run, run.Count, empty, default, ref reader);
            if (((default(TItem).Leaves | default(TEmpty).Leaves) & NinoLeaves.Read) != 0 && left != 0)
                ReadLeft<T, TFormatter, TItem, TEmpty>(in run, left, empty, ref reader);
        }

        /// <summary>As <see cref="ReadRun{T,TFormatter,TItem,TEmpty}"/>, each element one <paramref name="item"/>, which
        /// may hold what it needs (a pair's offset); <paramref name="rest"/> reads those it leaves.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ReadRun<TItem, TRest>(in NinoRun run, TItem item, TRest rest, ref Reader reader)
            where TItem : struct, INinoReadItem
            where TRest : struct, INinoRunRest
        {
            int left = ReadFrom<TItem, TItem>(in run, run.Count, false, item, ref reader);
            if ((default(TItem).Leaves & NinoLeaves.Read) != 0 && left != 0)
                ReadLeft(in run, left, item, rest, ref reader);
        }

        // Whether the element is one for the second item. The class test first: in code shared over a class, a struct's
        // one item would be looked up twice.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsEmpty<T, TItem, TEmpty>(scoped ref byte element) =>
            !typeof(T).IsValueType && typeof(TEmpty) != typeof(TItem) && Unsafe.As<byte, object>(ref element) == null;

        // The elements left: the first is one the item leaves.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int ReadFrom<TItem, TEmpty>(scoped in NinoRun run, int left, bool empty, TItem item,
            ref Reader reader)
            where TItem : struct, INinoReadItem
            where TEmpty : struct, INinoReadItem
        {
            long state = empty
                ? ReadEntries<TEmpty, InPlace>(in run, left, ref reader.Peek(), reader.Remaining, default)
                : ReadEntries<TItem, InPlace>(in run, left, ref reader.Peek(), reader.Remaining, item);
            reader.UnsafeAdvance(reader.Remaining - (int)state);
            return (int)(state >> 32);
        }

        // The elements from the first one the loop left. Out of the loop's caller: inline it grew every flat class's.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ReadLeft<T, TFormatter, TItem, TEmpty>(scoped in NinoRun run, int left, bool empty,
            ref Reader reader)
            where TFormatter : struct, INinoFormatter<T>
            where TItem : struct, INinoReadItem
            where TEmpty : struct, INinoReadItem =>
            ReadLeftInline<T, TItem, TEmpty, ByFormatter<T, TFormatter>>(in run, left, empty, default, default, ref reader);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ReadLeft<TItem, TRest>(scoped in NinoRun run, int left, TItem item, TRest rest,
            ref Reader reader)
            where TItem : struct, INinoReadItem
            where TRest : struct, INinoRunRest =>
            ReadLeftInline<TItem, TItem, TItem, TRest>(in run, left, false, item, rest, ref reader);

        /// <summary>
        /// The elements from the first one the loop left: one of the other item's kind of slot goes to that one's loop,
        /// any other (a base's subtype, a keyed body whose writer had another order or members this version lacks, null
        /// over an object a pair holds) to <paramref name="rest"/>.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ReadLeftInline<T, TItem, TEmpty, TRest>(scoped in NinoRun run, int left, bool empty, TItem item,
            TRest rest, ref Reader reader)
            where TItem : struct, INinoReadItem
            where TEmpty : struct, INinoReadItem
            where TRest : struct, INinoRunRest
        {
            int stride = run.Stride;
            int leaves = 0;
            do
            {
                ref byte element = ref Unsafe.Add(ref run.First, (nint)(run.Count - left) * stride);
                if (IsEmpty<T, TItem, TEmpty>(ref element) == empty)
                {
                    rest.Read(ref element, 1, stride, ref reader);
                    if (--left == 0)
                        return;
                    element = ref Unsafe.Add(ref element, stride);
                    if (++leaves * MixedRun > run.Count - left + MixedGrace)
                    {
                        rest.Read(ref element, left, stride, ref reader);
                        return;
                    }
                }

                empty = IsEmpty<T, TItem, TEmpty>(ref element);
                left = ReadFrom<TItem, TEmpty>(in run, left, empty, item, ref reader);
            } while (left != 0);
        }

        private readonly struct ByFormatter<T, TFormatter> : INinoRunRest where TFormatter : struct, INinoFormatter<T>
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Read(scoped ref byte first, int count, int stride, ref Reader reader)
            {
                if (count == 1)
                    ReadOne<T, TFormatter>(ref first, ref reader);
                else
                    ReadRest<T, TFormatter>(ref first, count, stride, ref reader);
            }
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
            public nint Stride
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => Unsafe.SizeOf<TSlot>();
            }

            public int InUse
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => NinoRun.AllInUse;
            }
        }

        /// <summary>Entries a stride apart, all in use.</summary>
        internal readonly struct Spaced : INinoRunShape
        {
            private readonly nint _stride;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public Spaced(nint stride) => _stride = stride;

            public nint Stride
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => _stride;
            }

            public int InUse
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => NinoRun.AllInUse;
            }
        }

        /// <summary>Entries of a set or a dictionary, some of them free. Eight bytes: one register.</summary>
        internal readonly struct Entries : INinoRunShape
        {
            private readonly int _stride;
            private readonly int _inUse;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public Entries(int stride, int inUse)
            {
                _stride = stride;
                _inUse = inUse;
            }

            public nint Stride
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => _stride;
            }

            public int InUse
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => _inUse;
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
