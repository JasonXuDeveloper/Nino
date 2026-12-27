using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core.CompilerServices;

namespace Nino.Core.Internal
{
    /// <summary>
    /// The drivers of flat runs (#355, the generator seam). One loop writes the bodies whose parts move one position
    /// (<see cref="WriteRow{TSlot,TElement}"/>), one reads every flat body
    /// (<see cref="ReadRun{T,TFormatter,TItem,TEmpty}"/>), and sealed classes of one size are moved as blocks; a body that
    /// cannot move the position (a nested one, UTF-8 text) is written by <see cref="NinoStringRuns"/>. A loop stops at an
    /// element the items leave (a subtype, another type id, an element holding a subtype), which goes through the
    /// formatter out of line before the loop goes on. The loops over parts are generic over the element item only
    /// (structs): code specialized per type, never shared over a class.
    /// </summary>
    internal static class NinoFlatRuns
    {
        /// <summary>
        /// What an element item's MaxSize returns for an element the run leaves (ReadAt returns any negative): so far
        /// below zero that the sizes of the chain's other items, added to it, keep the sum negative, and so far above
        /// <see cref="long.MinValue"/> that a chain with several such members does too (twice that value is zero, which
        /// refused a class with two members of subtypes as modified during the write).
        /// </summary>
        public const long Leave = -(1L << 50);

        /// <summary>
        /// What ReadAt returns for an element the run leaves (a body with a subtype, another type id or key): so far
        /// below zero that the bytes of the items before it, added to it, keep the sum of a pair's or a tuple's chain
        /// negative, with no test per node.
        /// </summary>
        public const int Left = int.MinValue;

        /// <summary>
        /// The fewest elements a flat struct's run takes the kernels with (<c>NinoRuns.ShortFlatValues</c>).
        /// </summary>
        public const int MinRun = 16;

        /// <summary>The fewest elements a typed flat class run reads through its kernel.</summary>
        internal const int MinTypedReadRun = 4;

        /// <summary>
        /// Writes <paramref name="count"/> values in a row (at least one) of a sealed class whose bodies all take the
        /// same number of bytes, into room for the longest form of each. Returns the bytes written.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int WriteSealedBlocks<TBody>(scoped ref object element, int count, ref byte destination)
            where TBody : struct, INinoItem
        {
            int bodySize = default(TBody).RequiredWriteSpace;
            ref object end = ref Unsafe.Add(ref element, count);
            ref byte cursor = ref destination;
            do
            {
                object value = element;
                element = ref Unsafe.Add(ref element, 1);
                if (value != null)
                {
                    cursor = NinoWire.NotNull;
                    default(TBody).WriteAt(ref Unsafe.Add(ref cursor, 1), bodySize,
                        ref Unsafe.As<object, byte>(ref value));
                    cursor = ref Unsafe.Add(ref cursor, bodySize + 1);
                }
                else
                {
                    cursor = NinoWire.Null;
                    cursor = ref Unsafe.Add(ref cursor, 1);
                }
            } while (Unsafe.IsAddressLessThan(ref element, ref end));

            return (int)Unsafe.ByteOffset(ref destination, ref cursor);
        }

        /// <summary>
        /// <see cref="WriteSealedBlocks{TBody}(ref object, int, ref byte)"/> into <paramref name="buffer"/> from
        /// <paramref name="position"/>, growing it for the values it has no room for. Returns the position after them:
        /// the caller's writer stays in registers, which its address would keep in memory.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static int WriteSealedBlocks<TBody>(scoped ref object element, int count, NinoArrayBufferWriter buffer,
            int position)
            where TBody : struct, INinoItem
        {
            int size = default(TBody).RequiredWriteSpace + 1;
            var writer = new Writer(buffer);
            writer.UnsafeSetPosition(position);
            while (true)
            {
                object next = null;
                scoped ref object from = ref element;
                ref byte destination = ref writer.FreeSpace(out int available);
                int fits = Math.Min(count, available / size);
                if (fits == 0)
                {
                    // Room for the actual next value: a null takes one byte, even in a run of large bodies. The value
                    // the room was made for is the one written, whatever the storage holds by then.
                    next = element;
                    destination = ref writer.Ensure(next == null ? 1 : size);
                    from = ref next;
                    fits = 1;
                }

                writer.Commit(WriteSealedBlocks<TBody>(ref from, fits, ref destination));
                count -= fits;
                if (count == 0)
                    return writer.Position;
                element = ref Unsafe.Add(ref element, fits);
            }
        }

        /// <summary>The <see cref="INinoPart.WriteSpace"/> of a part that is one <typeparamref name="TItem"/>, or 0 where
        /// it has none.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int WriteSpace<TItem>() where TItem : struct, INinoItem =>
            typeof(TItem) == typeof(NinoUtf16Item) || typeof(TItem) == typeof(NinoUtf16Item.Bounded)
                ? NinoUtf16Item.ShortSpace
                : default(TItem).MaxCursorSize;

        /// <summary>
        /// <see cref="INinoPart.UnsafeWrite"/> of a part that is one <typeparamref name="TItem"/>, of the value at
        /// <paramref name="value"/>: a member's memory or a property's local. <paramref name="bytes"/>: what every value
        /// takes, where the cursor stays, or 0.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int WriteItem<TItem>(scoped ref byte value, int bytes, scoped ref NinoWriteCursor cursor,
            int at, int space, NinoArrayBufferWriter buffer)
            where TItem : struct, INinoItem
        {
            if (typeof(TItem) == typeof(NinoUtf16Item) || typeof(TItem) == typeof(NinoUtf16Item.Bounded))
            {
                NinoUtf16Item.WriteText(Unsafe.As<byte, string>(ref value), ref cursor, at, space, buffer);
                return 0;
            }

            int size = default(TItem).WriteAt(ref Unsafe.Add(ref cursor.Peek(out _), at), default(TItem).MaxCursorSize,
                ref value);
            if (bytes != 0)
                return at + bytes;
            cursor.Advance(at + size);
            return 0;
        }

        /// <summary>The cursor at <paramref name="position"/> of <paramref name="buffer"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static NinoWriteCursor CursorAt(NinoArrayBufferWriter buffer, int position)
        {
            var writer = new Writer(buffer);
            writer.UnsafeSetPosition(position);
            return new NinoWriteCursor(ref writer);
        }

        /// <summary>
        /// Grows <paramref name="buffer"/> to <paramref name="size"/> free bytes from <paramref name="at"/> bytes after
        /// <paramref name="position"/>, and returns the position. The bytes between are written but not the buffer's
        /// yet, and a growth keeps only its own. It takes no cursor: one whose address reaches a call stays in memory.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static int GrowAt(NinoArrayBufferWriter buffer, int position, int at, int size)
        {
            // A text's size and what follows it, past an int's range.
            if (size < 0)
                NinoThrow.TooLarge();
            buffer.Index = position + at;
            buffer.Grow(size);
            return position;
        }

        /// <summary>Writes one part at <paramref name="position"/>, where its caller found <paramref name="space"/> bytes
        /// free for the element it is in; returns the position after it.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int WritePart<TPart>(scoped ref byte item, NinoArrayBufferWriter buffer, int position, int space)
            where TPart : struct, INinoPart
        {
            NinoWriteCursor cursor = CursorAt(buffer, position);
            int size = default(TPart).UnsafeWrite(ref item, ref cursor, 0, space, buffer);
            if (size != 0)
                cursor.Advance(size);
            cursor.Peek(out int left);
            return buffer.Buffer.Length - left;
        }

        /// <summary>
        /// The one write loop of a run whose parts move one position: each element's room is checked once
        /// (<see cref="INinoPart.WriteSpace"/>), free entries are skipped. Returns the position after them. It counts
        /// its elements: the address one entry after a set's last value may be the next object's, and moves with that.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int WriteParts<TElement>(scoped ref byte element, int count, nint stride, int inUse,
            NinoArrayBufferWriter buffer, int position)
            where TElement : struct, INinoPart
        {
            int space = default(TElement).WriteSpace;
            NinoWriteCursor cursor = CursorAt(buffer, position);
            do
            {
                if (!NinoRun.Skips(ref element, inUse))
                {
                    cursor.Peek(out int available);
                    if (available < space)
                        cursor = CursorAt(buffer, GrowAt(buffer, buffer.Buffer.Length - available, 0, space));
                    int size = default(TElement).UnsafeWrite(ref element, ref cursor, 0, space, buffer);
                    if (size != 0)
                        cursor.Advance(size);
                }

                element = ref Unsafe.Add(ref element, stride);
            } while (--count != 0);

            cursor.Peek(out int left);
            return buffer.Buffer.Length - left;
        }

        /// <summary>
        /// Writes <paramref name="count"/> elements in a row (at least one) whose parts move one position
        /// (<see cref="INinoPart.UnsafeWrite"/>) into <paramref name="buffer"/> from <paramref name="position"/>; returns
        /// the position after them, so that the caller's writer stays in registers. <typeparamref name="TSlot"/>: what
        /// an element takes in the row, a struct itself or <c>nint</c> for a reference (a class would make the method
        /// shared code).
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static int WriteRow<TSlot, TElement>(scoped ref TSlot first, int count, NinoArrayBufferWriter buffer,
            int position)
            where TSlot : struct
            where TElement : struct, INinoPart =>
            WriteParts<TElement>(ref Unsafe.As<TSlot, byte>(ref first), count, Unsafe.SizeOf<TSlot>(), NinoRun.AllInUse,
                buffer, position);

        /// <summary>As <see cref="WriteRow{TSlot,TElement}"/>, a run of any stride (a set's or a dictionary's
        /// entries).</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static int WriteEntries<TElement>(scoped in NinoRun run, NinoArrayBufferWriter buffer, int position)
            where TElement : struct, INinoPart =>
            WriteParts<TElement>(ref run.First, run.Count, run.Stride, run.InUse, buffer, position);

        // Read once: calling an interface's default member on a struct boxes it.
        private static class Fixed<T, TFormatter> where TFormatter : struct, INinoFormatter<T>
        {
            /// <summary>The bytes every value of a sealed class but null takes, or -1 where they vary.</summary>
            public static readonly int Size = default(TFormatter).FixedSize;
        }

        /// <summary>
        /// The bytes of an array of a sealed class whose values all take the same number of bytes, or -1 where they do
        /// not, one is null (a byte alone) or the array is too large: a writer then finds the size.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int SizedBytes<T, TFormatter>(T[] values) where TFormatter : struct, INinoFormatter<T> =>
            Fixed<T, TFormatter>.Size > 0 && !Prefetches<T, TFormatter>(values)
                ? SizedBytes(Unsafe.As<nint[]>(values), Fixed<T, TFormatter>.Size)
                : -1;

        // A long array of scattered objects is written by the run that warms them ahead.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool Prefetches<T, TFormatter>(T[] values) where TFormatter : struct, INinoFormatter<T> =>
            values != null && values.Length > NinoKind<TFormatter>.PrefetchThreshold &&
            NinoPrefetch.Takes<T, TFormatter>(values);

        // The references as numbers, of which only null is 0: the search compares several at once, and netstandard2.1's
        // span refuses a T[] as an object[].
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int SizedBytes(nint[] references, int size)
        {
            if (references == null)
                return NinoWire.LengthSize;
            if (references.AsSpan().IndexOf((nint)0) >= 0)
                return -1;
            long bytes = NinoWire.LengthSize + (long)references.Length * size;
            return bytes <= int.MaxValue ? (int)bytes : -1;
        }

        /// <summary>
        /// Writes <paramref name="values"/> into the <see cref="SizedBytes{T,TFormatter}"/> at
        /// <paramref name="destination"/>. An array keeps its length and no value takes more than its share, so one
        /// changed meanwhile cannot be written past them.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void WriteSized<T, TFormatter>(T[] values, ref byte destination)
            where TFormatter : struct, INinoFormatter<T>
        {
            NinoUnsafe.Write(ref destination, values == null ? NinoWire.NullLength : values.Length);
            if (values == null)
                return;
            ref byte cursor = ref Unsafe.Add(ref destination, NinoWire.LengthSize);
            foreach (var value in values)
            {
                if (value == null)
                    NinoThrow.ModifiedDuringWrite();
                default(TFormatter).WriteFixed(in value, ref cursor);
                cursor = ref Unsafe.Add(ref cursor, default(TFormatter).FixedSize);
            }
        }

        /// <summary>
        /// Reads a run of a sealed class whose bodies all take the same number of bytes: the data is checked once for
        /// as many elements as it holds in their longest form.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ReadSealedBlocks<T, TFormatter, TLayout, TBody>(scoped in NinoRun run, ref Reader reader)
            where T : class
            where TFormatter : struct, INinoFormatter<T>
            where TLayout : struct, INinoFlatLayout
            where TBody : struct, INinoItem
        {
            int size = default(TBody).RequiredWriteSpace + 1;
            int left = run.Count;
            ref object end = ref Unsafe.Add(ref NinoRun.Slot<object>(ref run.First), left);
            do
            {
                ref object element = ref Unsafe.Subtract(ref end, left);
                int count = Math.Min(left, reader.Remaining / size);
                if (count != 0)
                {
                    int rest = ReadSealedBlocks<TLayout, TBody>(ref element, ref Unsafe.Add(ref element, count),
                        ref reader);
                    left -= count - rest;
                    if (rest == 0)
                        continue; // nulls may have left bytes for more elements
                    element = ref Unsafe.Subtract(ref end, left);
                }

                // The data may end within this element, or it is null over an object, which the formatter drops.
                ReadOne<T, TFormatter>(ref Unsafe.As<object, byte>(ref element), ref reader);
                left--;
            } while (left != 0);
        }

        /// <summary>
        /// Reads the elements up to <paramref name="end"/> (at least one), whose longest form the data holds, and stops
        /// at null data over an object. Returns how many it left. Two addresses and no count: with the cursor and the
        /// reader they are what x64's registers keep across the allocation, and one value more went to the stack for
        /// every element.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int ReadSealedBlocks<TLayout, TBody>(scoped ref object element, scoped ref object end,
            ref Reader reader)
            where TLayout : struct, INinoFlatLayout
            where TBody : struct, INinoItem
        {
            int bodySize = default(TBody).RequiredWriteSpace;
            ref byte source = ref reader.Peek();
            ref byte cursor = ref source;
            do
            {
                byte flag = cursor;
                object value = element;
                if (flag == NinoWire.NotNull)
                {
                    if (value == null)
                        value = default(TLayout).Create();
                    // Asked of the slot again: a flag across the allocation went to the stack too.
                    default(TBody).ReadAt(ref Unsafe.Add(ref cursor, 1), bodySize, ref Unsafe.As<object, byte>(ref value),
                        fresh: element == null);
                    if (element != value)
                        element = value;
                    cursor = ref Unsafe.Add(ref cursor, bodySize + 1);
                }
                else
                {
                    if (flag != NinoWire.Null)
                        NinoThrow.InvalidPresence(flag);
                    if (value != null)
                        break;
                    cursor = ref Unsafe.Add(ref cursor, 1);
                }

                element = ref Unsafe.Add(ref element, 1);
            } while (Unsafe.IsAddressLessThan(ref element, ref end));

            reader.UnsafeAdvance((int)Unsafe.ByteOffset(ref source, ref cursor));
            return (int)((nuint)(nint)Unsafe.ByteOffset(ref element, ref end) / (uint)IntPtr.Size);
        }

        /// <summary>
        /// The write of a run of <typeparamref name="T"/> (not empty; a class's every element in use, a struct's free
        /// entries skipped) through <typeparamref name="TItem"/>; an element it leaves through
        /// <typeparamref name="TFormatter"/>. Inlined into the hook, on its writer: the run by <c>in</c> and the writer
        /// by reference, never by value (a copy right after the stores that built it waits for them, a fixed cost
        /// per run).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteRun<T, TFormatter, TItem>(in NinoRun run, ref Writer writer, int depth)
            where TFormatter : struct, INinoFormatter<T>
            where TItem : struct, INinoItem
        {
            // Bodies too deep are deferred by the formatter: the whole run goes that way. Depth: the class bodies an
            // element opens (its own and its nested members', a generator literal), the last at Depth + depth - 1.
            if (writer.Depth + depth > NinoDepth.Inline)
            {
                NinoRuns.WriteEach<T, TFormatter>(in run, NinoRuns.NoLength, ref writer);
                return;
            }

            int next = 0, count = run.Count, left = 0;
            while (true)
            {
                next = NinoStringRuns.WriteUntilLeave<TItem>(run, next, ref writer);
                if (next >= count)
                    return;
                long state = WriteLeaving<T, TFormatter>(in run, next, left, ref writer);
                next = (int)state;
                left = (int)(state >> 32);
                if (next >= count)
                    return;
            }
        }

        /// <summary>
        /// A run whose elements leave once in more than <see cref="MixedRun"/> (after the first
        /// <see cref="MixedGrace"/> / <see cref="MixedRun"/> leaves) takes the rest element by element
        /// (<see cref="WriteLeaving{T,TFormatter}"/>, <see cref="ReadLeaving{T,TFormatter}"/>).
        /// </summary>
        private const int MixedRun = 8, MixedGrace = 8;

        /// <summary>
        /// Writes the element at <paramref name="next"/>, which the items leave, through its formatter; where elements
        /// leave often (a base's run mixed with its subtypes, <paramref name="left"/> of them so far), the rest of the run
        /// too, element by element. Returns the next element (the count when the run is done) and, in the upper half, the
        /// leaves counted. Entering the kernels again after each one, a run of a flat base, every other element a
        /// subtype, wrote in 1.6 to 2.3 times the time of the base's run loop at 4 to 1,000 elements, where one in 13
        /// took 0.67 to 0.83 (local, alternated, #440). Out of line, its state returned in one value: the test inline in
        /// <see cref="WriteRun{T,TFormatter,TItem}"/> grew the driver of every flat class's runs by 220 bytes and 10
        /// stack accesses, and the counts passed by reference kept them in memory (6 more, asm.py).
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static long WriteLeaving<T, TFormatter>(scoped in NinoRun run, int next, int left, ref Writer writer)
            where TFormatter : struct, INinoFormatter<T>
        {
            int stride = run.Stride, count = run.Count;
            ref byte element = ref Unsafe.Add(ref run.First, (nint)next * stride);
            default(TFormatter).Serialize(Unsafe.As<byte, T>(ref element), ref writer);
            if (++next < count && ++left * MixedRun > next + MixedGrace)
            {
                WriteRest<T, TFormatter>(ref Unsafe.Add(ref element, stride), count - next, stride, run.InUse,
                    ref writer);
                next = count;
            }

            return ((long)left << 32) | (uint)next;
        }

        /// <summary>
        /// The rest of a run whose elements leave often (<see cref="WriteLeaving{T,TFormatter}"/>), element by element.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteRest<T, TFormatter>(scoped ref byte first, int count, int stride, int inUse,
            ref Writer writer)
            where TFormatter : struct, INinoFormatter<T>
        {
            NinoRuns.WriteLoop<T, TFormatter>(ref first, count, stride, NinoRun.NoKey, inUse, ref writer);
        }

        /// <summary>
        /// As <see cref="WriteRun{T,TFormatter,TItem}"/>, the read in place (values in a row). A run of objects may name
        /// a second item, <typeparamref name="TEmpty"/>, for its empty slots: each of the two reads as far as its kind
        /// of slot goes, so a list that is new, or whose elements are all kept, stays in one loop. The items are
        /// elements, not bare chains: one that leaves has put the position back (<see cref="NinoReadCursor.ReadBody"/>).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ReadRun<T, TFormatter, TItem, TEmpty>(in NinoRun run, ref Reader reader, int depth)
            where TFormatter : struct, INinoFormatter<T>
            where TItem : struct, INinoPart
            where TEmpty : struct, INinoPart
        {
            int count = run.Count, stride = run.Stride;
            if (reader.Depth + depth > NinoDepth.Inline)
            {
                ReadEach<T, TFormatter>(ref run.First, count, stride, ref reader);
                return;
            }

            int next = 0, left = 0;
            // The class test first: in code shared over a class, a struct's one item would be looked up twice.
            bool twoItems = !typeof(T).IsValueType && typeof(TEmpty) != typeof(TItem);
            bool empty = twoItems && Unsafe.As<byte, object>(ref run.First) == null;
            while (true)
            {
                var (elementsLeft, bytesLeft) = empty
                    ? ReadUntilLeft<TEmpty>(run, next, ref reader.Peek(), reader.Remaining)
                    : ReadUntilLeft<TItem>(run, next, ref reader.Peek(), reader.Remaining);
                reader.UnsafeAdvance(reader.Remaining - bytesLeft);
                next = count - elementsLeft;
                if (next >= count)
                    return;
                if (twoItems && Unsafe.As<byte, object>(ref Unsafe.Add(ref run.First, (nint)next * stride)) == null
                    != empty)
                {
                    // The other loop's kind of slot.
                    empty = !empty;
                    continue;
                }

                long state = ReadLeaving<T, TFormatter>(in run, next, left, ref reader);
                next = (int)state;
                left = (int)(state >> 32);
                if (next >= count)
                    return;
                empty = twoItems && Unsafe.As<byte, object>(ref Unsafe.Add(ref run.First, (nint)next * stride)) == null;
            }
        }

        /// <summary>
        /// The one read loop of a run whose items move its position (<see cref="NinoReadCursor"/>): from the element at
        /// <paramref name="next"/> up to the first one they leave; returns the elements and the bytes left.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static (int ElementsLeft, int BytesLeft) ReadUntilLeft<TItem>(scoped in NinoRun run, int next,
            ref byte data, int available)
            where TItem : struct, INinoPart
        {
            var cursor = new NinoReadCursor(ref data, available);
            nint stride = run.Stride;
            ref byte element = ref Unsafe.Add(ref run.First, (nint)next * stride);
            int left = run.Count - next;
            for (; left != 0; left--)
            {
                if (!cursor.Read(default(TItem), ref element, fresh: false))
                    break;
                element = ref Unsafe.AddByteOffset(ref element, stride);
            }

            return (left, cursor.Available);
        }

        /// <summary>
        /// As <see cref="WriteLeaving{T,TFormatter}"/>, the read of the element at <paramref name="next"/>, and of the rest
        /// of a run whose elements leave often: a base's run mixed with its subtypes, keyed bodies whose writer had
        /// another order or members this version lacks.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static long ReadLeaving<T, TFormatter>(scoped in NinoRun run, int next, int left, ref Reader reader)
            where TFormatter : struct, INinoFormatter<T>
        {
            int stride = run.Stride, count = run.Count;
            ref byte element = ref Unsafe.Add(ref run.First, (nint)next * stride);
            ReadOne<T, TFormatter>(ref element, ref reader);
            if (++next < count && ++left * MixedRun > next + MixedGrace)
            {
                ReadEach<T, TFormatter>(ref Unsafe.Add(ref element, stride), count - next, stride, ref reader);
                next = count;
            }

            return ((long)left << 32) | (uint)next;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ReadOne<T, TFormatter>(scoped ref byte element, ref Reader reader)
            where TFormatter : struct, INinoFormatter<T>
        {
            Reader copy = reader;
            default(TFormatter).Deserialize(ref copy, ref Unsafe.As<byte, T>(ref element));
            reader = copy;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void ReadEach<T, TFormatter>(scoped ref byte first, int count, int stride, ref Reader reader)
            where TFormatter : struct, INinoFormatter<T>
        {
            Reader copy = reader;
            NinoRuns.ReadLoop<T, TFormatter>(ref first, count, stride, ref copy);
            reader = copy;
        }
    }
}
