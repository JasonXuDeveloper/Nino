using System;
using System.Runtime.CompilerServices;
using Nino.Core.CompilerServices;

namespace Nino.Core.Internal
{
    /// <summary>
    /// The cursor drivers for flat objects (#355, the generator seam). The shared kernels in
    /// <see cref="NinoStringRuns"/> stop at an element the
    /// items leave (a subtype, another type id, an element holding a subtype), which goes through the formatter out
    /// of line before the loop goes on. Generic over the element item only (structs): code specialized per type, never
    /// shared over a class; the drivers over <c>T</c> hold no loop.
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
        /// What an item's ReadAt returns for an element the run leaves (<see cref="NinoKeyItem{TKey,TItem}"/>,
        /// <see cref="NinoRegionItem{TBody}"/>, a nested class's element item): so far below zero that the bytes the
        /// items before it read, added to it, keep the chain's sum negative, with no test per node.
        /// </summary>
        public const int Left = int.MinValue;

        /// <summary>
        /// The fewest elements a flat struct's run takes the kernels with (<c>NinoRuns.ShortFlatValues</c>).
        /// </summary>
        public const int MinRun = 16;

        /// <summary>The fewest elements a typed flat class run reads through its kernel.</summary>
        internal const int MinTypedReadRun = 4;

        /// <summary>Writes a sealed class with a proven raw body, reserving space for a chunk's longest form once.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteSealedBlock<TBody>(scoped in NinoRun run, ref Writer writer)
            where TBody : struct, INinoItem
        {
            int bodySize = default(TBody).RequiredWriteSpace;
            int size = bodySize + 1;
            ref object element = ref NinoRun.Slot<object>(ref run.First);
            int remaining = run.Count;
            while (remaining > 0)
            {
                ref byte start = ref writer.FreeSpace(out int available);
                int count = Math.Min(remaining, available / size);
                if (count == 0)
                {
                    // Grow for the actual next value. Nulls need only one byte, even in a run of large bodies.
                    object value = element;
                    if (value == null)
                        writer.UnsafeWrite(NinoWire.Null);
                    else
                        WriteSealedBlockBody<TBody>(value, ref writer.Reserve(size), bodySize);
                    count = 1;
                }
                else
                    writer.Commit(WriteSealedBlockChunk<TBody>(ref element, count, ref start));

                element = ref Unsafe.Add(ref element, count);
                remaining -= count;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int WriteSealedBlockChunk<TBody>(scoped ref object element, int count, ref byte destination)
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
                    WriteSealedBlockBody<TBody>(value, ref cursor, bodySize);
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

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WriteSealedBlockBody<TBody>(object value, ref byte destination, int bodySize)
            where TBody : struct, INinoItem
        {
            destination = NinoWire.NotNull;
            default(TBody).WriteAt(ref Unsafe.Add(ref destination, 1), bodySize, ref Unsafe.As<object, byte>(ref value));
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
        /// (<see cref="WriteLeaving{T,TFormatter}"/>).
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
        /// of slot goes, so a list that is new, or whose elements are all kept, stays in one loop.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ReadRun<T, TFormatter, TItem, TEmpty>(in NinoRun run, ref Reader reader, int depth)
            where TFormatter : struct, INinoFormatter<T>
            where TItem : struct, INinoItem
            where TEmpty : struct, INinoItem
        {
            int count = run.Count, stride = run.Stride;
            if (reader.Depth + depth > NinoDepth.Inline)
            {
                ReadEach<T, TFormatter>(ref run.First, count, stride, ref reader);
                return;
            }

            int next = 0;
            // The class test first: in code shared over a class, a struct's one item would be looked up twice.
            bool twoItems = !typeof(T).IsValueType && typeof(TEmpty) != typeof(TItem);
            bool empty = twoItems && Unsafe.As<byte, object>(ref run.First) == null;
            while (true)
            {
                var (elementsLeft, bytesLeft) = empty
                    ? NinoStringRuns.ReadUntilLeave<TEmpty>(run, next, ref reader.Peek(), reader.Remaining)
                    : NinoStringRuns.ReadUntilLeave<TItem>(run, next, ref reader.Peek(), reader.Remaining);
                reader.UnsafeAdvance(reader.Remaining - bytesLeft);
                next = count - elementsLeft;
                if (next >= count)
                    return;
                ref byte element = ref Unsafe.Add(ref run.First, (nint)next * stride);
                if (twoItems && Unsafe.As<byte, object>(ref element) == null != empty)
                {
                    // The other loop's kind of slot.
                    empty = !empty;
                    continue;
                }

                ReadOne<T, TFormatter>(ref element, ref reader);
                if (++next == count)
                    return;
                empty = twoItems && Unsafe.As<byte, object>(ref Unsafe.Add(ref element, stride)) == null;
            }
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
