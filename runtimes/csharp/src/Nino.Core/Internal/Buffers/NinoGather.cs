using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core.CompilerServices;

namespace Nino.Core.Internal
{
    /// <summary>
    /// A collection that takes the elements read for it a chunk at a time (<see cref="NinoGather.Read{T,TFormatter,TTarget}"/>):
    /// added, linked, or copied into its storage. A struct, so the calls are direct.
    /// </summary>
    internal interface INinoGatherTarget<T>
    {
        /// <summary>Takes <paramref name="chunk"/>'s elements, the next in the order they were written.</summary>
        void Add(Span<T> chunk);
    }

    /// <summary>A destination that requires the complete decoded run before it can publish anything.</summary>
    internal interface INinoStagedTarget<T, out TResult>
    {
        TResult Commit(T[] items, int count);
    }

    /// <summary>
    /// The gather of the collections that are not one contiguous run (#355): their elements are walked into a chunk
    /// of Nino's own per-thread buffer (<see cref="NinoGather{T}"/>, at most <see cref="ChunkBytes"/>), and each
    /// chunk is written by the same per-kind loop every contiguous collection writes through
    /// (<see cref="NinoRuns.Write{T,TFormatter}(ReadOnlySpan{T}, ref Writer)"/>): raw values and blocks as one block,
    /// slots through their kernels, strings through the cursor loop, a polymorphic base through its generated loop.
    /// Reads fill a chunk through the read loop and hand it to the collection, which links or adopts it. A large
    /// collection never needs a buffer of its size, and nothing large is ever kept.
    /// </summary>
    internal static class NinoGather
    {
        /// <summary>
        /// The bytes of one chunk: a whole number of 64-byte vectors that stays in L1/L2 with the data around it. Not
        /// tuned yet (#355: set by an A/B on x64 and Arm64 when the storage layer lands).
        /// </summary>
        public const int ChunkBytes = 16 * 1024;

        /// <summary>
        /// The fewest values a step of an in-place write of an unknown count fills straight into the writer's free
        /// space before that is grown for a whole chunk: below it, a step's setup costs more than its copy saves.
        /// </summary>
        private const int InPlaceFewest = 16;

        /// <summary>
        /// Whether a known count of <typeparamref name="T"/> is gathered straight into the writer's buffer: values
        /// whose memory is their wire form (raw without padding, or a block that is its memory,
        /// <see cref="NinoBlockPlan{T,TFormatter}.IsMemory"/>), so the walk's copy is the write. A JIT-time constant
        /// for values with references.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool InPlace<T, TFormatter>() where TFormatter : struct, INinoFormatter<T> =>
            !RuntimeHelpers.IsReferenceOrContainsReferences<T>() && Memory<T, TFormatter>.Is;

        /// <summary>The size of a raw or fixed-width block item, or zero for other items.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int FixedSize<T, TFormatter>() where TFormatter : struct, INinoFormatter<T>
        {
            var kind = NinoKind.Of<T, TFormatter>();
            return kind == NinoElementKind.Raw || kind == NinoElementKind.Block
                ? NinoKind.Stride<T, TFormatter>()
                : 0;
        }

        /// <summary>Writes one raw or fixed-width block item to a previously reserved slot.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteFixedItem<T, TFormatter>(in T item, ref byte destination)
            where TFormatter : struct, INinoFormatter<T>
        {
            if (InPlace<T, TFormatter>())
                NinoUnsafe.WriteIn(ref destination, 0, in item);
            else
                NinoBlocks.WriteItem<T, TFormatter>(in item, ref destination);
        }

        /// <summary>Emits one item and advances within a reserved fixed-width run.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static ref byte WriteFixedNext<T, TFormatter>(scoped in T item, ref byte destination, int stride)
            where TFormatter : struct, INinoFormatter<T>
        {
            WriteFixedItem<T, TFormatter>(in item, ref destination);
            return ref Unsafe.Add(ref destination, stride);
        }

        /// <summary>Copies a packed segment into a reserved payload and returns the next write position.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static ref byte WritePackedBytes(ref byte destination, ref byte source, int bytes)
        {
            NinoUnsafe.Copy(ref destination, ref source, (uint)bytes);
            return ref Unsafe.Add(ref destination, bytes);
        }

        private static class Memory<T, TFormatter> where TFormatter : struct, INinoFormatter<T>
        {
            public static readonly bool Is = BitConverter.IsLittleEndian &&
                (NinoKind.Of<T, TFormatter>() == NinoElementKind.Raw && !NinoLayout<T>.HasPadding ||
                 NinoKind.Of<T, TFormatter>() == NinoElementKind.Block && NinoBlockPlan<T, TFormatter>.IsMemory);
        }

        /// <summary>
        /// Whether reading <typeparamref name="T"/> a chunk at a time pays: the read loop moves several at once (raw
        /// values, slots, blocks, the cursor form). A value read through its formatter alone gains nothing from a
        /// chunk but a copy, and is handed over one at a time. A JIT-time constant.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool ReadsChunks<T, TFormatter>() where TFormatter : struct, INinoFormatter<T> =>
            NinoKind.Of<T, TFormatter>() != NinoElementKind.PerValue || NinoCursor.Own<T, TFormatter>();

        /// <summary>
        /// Writes the count (<paramref name="count"/>, or the elements the source gave where it is -1, patched
        /// after) and the elements of <paramref name="source"/>, a chunk at a time through the run loops.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void Write<T, TFormatter, TSource>(TSource source, int count, ref Writer targetWriter)
            where TFormatter : struct, INinoFormatter<T>
            where TSource : struct, INinoGatherSource<T>
        {
            if (count >= 0 && InPlace<T, TFormatter>())
            {
                WriteInPlace<T, TSource>(ref source, count, ref targetWriter);
                return;
            }

#if NET8_0_OR_GREATER
            if (SmallReferenceRun<T>(count) && NinoKind<TFormatter>.Runs)
            {
                WriteSmallRun<T, TFormatter, TSource>(ref source, count, ref targetWriter);
                return;
            }
#endif

            int patch = NinoRuns.WriteLengthOrReserve(count, ref targetWriter);
            bool prefetch = !typeof(T).IsValueType && NinoPrefetch.Long<TFormatter>(count) && NinoKind<TFormatter>.Runs;
            int total = WriteItems<T, TFormatter, TSource>(ref source, count, ref targetWriter, prefetch);
            if (patch >= 0)
                targetWriter.PatchInt32(patch, total);
        }

#if NET8_0_OR_GREATER
        private const int SmallRunCount = 8;

        [InlineArray(SmallRunCount)]
        private struct SmallRun<T>
        {
            private T _first;
        }

        // One fill and one generated run. Short reference runs need neither the thread's chunk nor its cleanup.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteSmallRun<T, TFormatter, TSource>(scoped ref TSource source, int count, ref Writer writer)
            where TFormatter : struct, INinoFormatter<T>
            where TSource : struct, INinoGatherSource<T>
        {
            SmallRun<T> buffer = default;
            var items = ((Span<T>)buffer).Slice(0, count);
            if (source.Fill(items) != count)
            {
                source.Finish();
                NinoThrow.ModifiedDuringWrite();
            }
            NinoRuns.Write<T, TFormatter>(NinoRun.Unscoped(NinoRun.Of<T>(items)), count, ref writer);
            source.Finish();
        }
#endif

        /// <summary>Fills the writer's reservation where the elements' native layout is their wire layout.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void WriteInPlace<T, TSource>(scoped ref TSource source, int count, ref Writer writer)
            where TSource : struct, INinoGatherSource<T>
        {
            ref byte at = ref writer.ReserveCounted(count, Unsafe.SizeOf<T>());
            if (count != 0 && source.Fill(MemoryMarshal.CreateSpan(ref Unsafe.As<byte, T>(ref at), count)) != count)
                NinoThrow.ModifiedDuringWrite();
            source.Finish();
        }

        /// <summary>
        /// Writes the elements of <paramref name="source"/>, without their count: <paramref name="count"/> of them, or,
        /// for -1, as many as it gives (at most <see cref="int.MaxValue"/>); returns how many. Values whose memory is
        /// their wire form are walked straight into the writer's free space a step at a time, the free space grown
        /// only when it holds fewer than <see cref="InPlaceFewest"/> of them (a small collection never grows the
        /// buffer for a whole chunk); the others into a chunk, each written by the run loops. Inlined into the
        /// gather's out-of-line writes, where the writer is a local.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int WriteItems<T, TFormatter, TSource>(ref TSource source, int count, ref Writer writer,
            bool prefetch = false)
            where TFormatter : struct, INinoFormatter<T>
            where TSource : struct, INinoGatherSource<T>
        {
            bool inPlace = InPlace<T, TFormatter>();
            long limit = count >= 0 ? count : int.MaxValue;
            long total = 0;
            int size = Unsafe.SizeOf<T>();
            NinoGather<T>.Chunk chunk = default;
            Span<T> staging = default;
            int used = 0;
            if (!inPlace)
            {
                chunk = NinoGather<T>.Take();
                staging = chunk.Span;
            }

            while (true)
            {
                // Construct the writer-backed span at the call. Merging span locals spilled its address on amd64.
                int filled, room;
                if (inPlace)
                {
                    ref byte free = ref writer.FreeSpace(out int available);
                    room = Math.Min(available / size, NinoGather<T>.Length);
                    if (room < InPlaceFewest)
                    {
                        room = NinoGather<T>.Length;
                        free = ref writer.Ensure(room * size);
                    }
                    filled = source.Fill(MemoryMarshal.CreateSpan(ref Unsafe.As<byte, T>(ref free), room));
                }
                else
                {
                    room = staging.Length;
                    filled = source.Fill(staging);
                }

                if (!inPlace)
                {
                    if (filled == 0)
                        break;
                    if (filled > used)
                        used = filled;
                }
                total += filled;
                if (total > limit)
                    NinoThrow.ModifiedDuringWrite();
                if (inPlace)
                    writer.Commit(filled * size);
                else
                {
                    var items = (ReadOnlySpan<T>)staging.Slice(0, filled);
                    if (!prefetch || !NinoPrefetch.TryWriteGathered<T, TFormatter>(items, ref writer))
                        NinoRuns.Write<T, TFormatter>(items, ref writer);
                }

                if (filled < room)
                    break;
            }

            if (!inPlace)
                NinoGather<T>.Return(chunk, used);
            source.Finish();
            if (count >= 0 && total != count)
                NinoThrow.ModifiedDuringWrite();
            return (int)total;
        }

        /// <summary>Writes a checked enumeration to an already reserved fixed-width payload.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void WriteReserved<T, TItem, TEnumerator>(TEnumerator items, int count,
            ref byte destination, int size)
            where TItem : struct, IReservedItem<T>
            where TEnumerator : struct, IEnumerator<T>
        {
            int written = 0;
            try
            {
                while (items.MoveNext())
                {
                    if (++written > count)
                        NinoThrow.ModifiedDuringWrite();
                    default(TItem).Write(items.Current, ref destination);
                    destination = ref Unsafe.Add(ref destination, size);
                }
            }
            finally
            {
                items.Dispose();
            }

            if (written != count)
                NinoThrow.ModifiedDuringWrite();
        }

        internal interface IReservedItem<T>
        {
            void Write(T item, ref byte destination);
        }

        internal readonly struct RawItem<T, TFormatter> : IReservedItem<T>
            where TFormatter : struct, INinoFormatter<T>
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Write(T item, ref byte destination) =>
                NinoBlocks.WriteItem<T, TFormatter>(item, ref destination);
        }

        /// <summary>Writes a counted fixed-width run in reverse with one reusable chunk.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void WriteReversedFixed<T, TFormatter, TSource>(TSource source, int count, int stride,
            ref Writer writer)
            where TFormatter : struct, INinoFormatter<T>
            where TSource : struct, INinoGatherSource<T>
        {
            ref byte output = ref writer.ReserveCounted(count, stride);
            var chunk = NinoGather<T>.Take();
            var span = chunk.Span;
            for (int left = count; left > 0;)
            {
                var part = span.Slice(0, Math.Min(left, span.Length));
                if (source.Fill(part) != part.Length)
                    NinoThrow.ModifiedDuringWrite();

                part.Reverse();
                left -= part.Length;
                NinoElements.WriteBlockRange<T, TFormatter>(ref Unsafe.Add(ref output, left * stride),
                    ref MemoryMarshal.GetReference(part), part.Length, stride);
            }

            source.Finish();
            NinoGather<T>.Return(chunk, Math.Min(count, span.Length));
        }

        /// <summary>
        /// Writes the count and the elements of <paramref name="source"/> in the reverse of the order it gives them
        /// (a stack walked from its top, written bottom to top): walked into chunks first, as many as it holds (the
        /// first in a local, any more in an array of them), then written from the last chunk by the run loops.
        /// With <paramref name="fillsBackwards"/> each fill uses the end of its chunk in wire order. Otherwise
        /// each used range is reversed in place. A walk per chunk from the far end would walk the collection once per chunk, and
        /// a count taken first walks its nodes twice, which is what costs (#305). Out of line, as <see cref="Write{T,TFormatter,TSource}"/>.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void WriteReversed<T, TFormatter, TSource>(TSource source, ref Writer writer,
            bool fillsBackwards = false)
            where TFormatter : struct, INinoFormatter<T>
            where TSource : struct, INinoGatherSource<T>
        {
            var first = NinoGather<T>.Take();
            int last = source.Fill(first.Span);
            NinoGather<T>.Chunk[] full = null;
            int fullCount = 0;
            var chunk = first;
            while (last == NinoGather<T>.Length)
            {
                // Every chunk but the last is full: kept in order, the last one taken next.
                if (full == null || fullCount == full.Length)
                    Array.Resize(ref full, full == null ? 4 : full.Length * 2);
                full[fullCount++] = chunk;
                if ((long)(fullCount + 1) * NinoGather<T>.Length > int.MaxValue)
                    NinoThrow.ModifiedDuringWrite();
                chunk = NinoGather<T>.Take();
                last = source.Fill(chunk.Span);
            }

            source.Finish();
            writer.WriteLength(fullCount * NinoGather<T>.Length + last);
            WriteReversedChunk<T, TFormatter>(chunk, last, fillsBackwards, ref writer);
            for (int i = fullCount - 1; i >= 0; i--)
                WriteReversedChunk<T, TFormatter>(full[i], NinoGather<T>.Length, fillsBackwards, ref writer);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteReversedChunk<T, TFormatter>(NinoGather<T>.Chunk chunk, int count, bool fillsBackwards,
            ref Writer writer)
            where TFormatter : struct, INinoFormatter<T>
        {
            int offset = fillsBackwards ? NinoGather<T>.Length - count : 0;
            var span = chunk.Span.Slice(offset, count);
            if (!fillsBackwards)
                span.Reverse();
            NinoRuns.Write<T, TFormatter>((ReadOnlySpan<T>)span, ref writer);
            NinoGather<T>.Return(chunk, count, offset);
        }

        /// <summary>
        /// Writes the count and the <paramref name="count"/> elements of <paramref name="collection"/> (at most a
        /// chunk of them) copied out by its <c>CopyTo</c>, one call where an enumerator makes two interface calls per
        /// element (a list-backed collection copies its array in one). Inlined, the writer in the caller's registers:
        /// nothing here takes it but the run's write, as an array's.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteCopied<T, TFormatter>(ICollection<T> collection, int count, ref Writer writer)
            where TFormatter : struct, INinoFormatter<T>
        {
            var chunk = NinoGather<T>.Take();
            collection.CopyTo(chunk.Array, chunk.Start);
            NinoCollections.WriteSpan<T, TFormatter>(chunk.Span.Slice(0, count), ref writer);
            NinoGather<T>.Return(chunk, count);
        }

        /// <summary>
        /// Reads <paramref name="length"/> elements (not 0) and hands them to <paramref name="target"/> a chunk at a
        /// time, each chunk filled by the run's read loop
        /// (<see cref="NinoRuns.Read{T,TFormatter}(Span{T}, ref Reader, bool, bool)"/>), whose checks bound what each takes
        /// from the data. Inlined into <see cref="ReadAll{T,TFormatter,TTarget}"/>, the reader a local there. A read
        /// rejected half way leaves its chunk to the collector, never back in the buffer. Use
        /// <paramref name="overwrites"/> only when the decoder replaces each slot without reading its previous value.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Read<T, TFormatter, TTarget>(scoped ref TTarget target, int length, ref Reader reader,
            scoped Span<T> span = default, bool overwrites = false)
            where TFormatter : struct, INinoFormatter<T>
            where TTarget : struct, INinoGatherTarget<T>
        {
            bool rented = span.IsEmpty;
            NinoGather<T>.Chunk chunk = default;
            if (rented)
            {
                chunk = NinoGather<T>.Take();
                span = chunk.Span;
            }

            int used = Math.Min(length, span.Length);
            for (int left = length; left > 0;)
            {
                int count = Math.Min(left, span.Length);
                var part = span.Slice(0, count);
                // The previous chunk's values belong to the collection.
                if (!overwrites && !NinoElements.ReadOverwrites<T, TFormatter>())
                    part.Clear();
                NinoRuns.ReadFresh<T, TFormatter>(part, ref reader);
                target.Add(part);
                left -= count;
            }

            if (rented)
                NinoGather<T>.Return(chunk, used);
        }

        /// <summary>
        /// Reads <paramref name="length"/> elements and hands them to <paramref name="target"/>: a chunk at a time
        /// where that pays (<see cref="ReadsChunks{T,TFormatter}"/>), else one at a time. Inlining both loops and their
        /// setup took registers and stack from every caller (asm.py: a LinkedList&lt;int&gt;'s read 29 to 62 stack accesses).
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void ReadAll<T, TFormatter, TTarget>(scoped ref TTarget target, int length, ref Reader reader)
            where TFormatter : struct, INinoFormatter<T>
            where TTarget : struct, INinoGatherTarget<T>
        {
            if (length != 0)
                ReadDelivery<T, TFormatter, TTarget>(ref target, length, ref reader, ReadsChunks<T, TFormatter>());
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool SmallReferenceRun<T>(int count) =>
#if NET8_0_OR_GREATER
            !typeof(T).IsValueType && (uint)(count - 1) < SmallRunCount;
#else
            false;
#endif

        /// <summary>Decodes the entire run before the destination can compare, link or publish its items.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static TResult ReadStaged<T, TFormatter, TTarget, TResult>(TTarget target, int length, ref Reader reader)
            where TFormatter : struct, INinoFormatter<T>
            where TTarget : struct, INinoStagedTarget<T, TResult>
        {
            var items = NinoCollections.ReadRented<T, TFormatter>(length, ref reader);
            try
            {
                return target.Commit(items, length);
            }
            finally
            {
                NinoCollections.ReturnRented(items);
            }
        }

        /// <summary>Delivers decoded items at the commit granularity permitted by the target.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void ReadDelivery<T, TFormatter, TTarget>(scoped ref TTarget target, int length,
            ref Reader reader, bool chunks) where TFormatter : struct, INinoFormatter<T>
            where TTarget : struct, INinoGatherTarget<T>
        {
            if (chunks)
                Read<T, TFormatter, TTarget>(ref target, length, ref reader);
            else
                ReadEach<T, Formatted<T, TFormatter>, TTarget>(ref target, length, ref reader);
        }

        // Native delivery takes a value directly, so a scalar need not be spilled into a one-element span.
        internal interface INativeTarget<T>
        {
            void Add(T item);
        }

        /// <summary>Delivers a decoded run without resetting the destination's state between items.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void Deliver<T, TTarget>(scoped ref TTarget target, ReadOnlySpan<T> items,
            bool reverse = false)
            where TTarget : struct, INativeTarget<T> =>
            DeliverItems<T, TTarget, Decoded>(ref target, ref MemoryMarshal.GetReference(items), items.Length, reverse);

        /// <summary>Delivers an already bounded native wire run directly to a collection.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void ReadNative<T, TTarget>(scoped ref TTarget target, int count, scoped ref byte source)
            where TTarget : struct, INativeTarget<T> =>
            DeliverItems<T, TTarget, Wire>(ref target, ref Unsafe.As<byte, T>(ref source), count, reverse: false);

        internal readonly struct Decoded { }
        internal readonly struct Wire { }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void DeliverItems<T, TTarget, TStorage>(scoped ref TTarget target, scoped ref T first,
            int count, bool reverse)
            where TTarget : struct, INativeTarget<T>
            where TStorage : struct
        {
            if (count == 0)
                return;

            ref T item = ref (reverse ? ref Unsafe.Add(ref first, count - 1) : ref first);
            ref T end = ref (reverse ? ref first : ref Unsafe.Add(ref first, count));
            int step = reverse ? -1 : 1;
            // The end byref replaces a count that otherwise spills across node allocation.
            for (; !Unsafe.AreSame(ref item, ref end); item = ref Unsafe.Add(ref item, step))
            {
                T value;
                if (typeof(TStorage) == typeof(Wire))
                    value = NinoUnsafe.Read<T>(ref Unsafe.As<T, byte>(ref item));
                else
                    value = item;
                target.Add(value);
            }

            if (reverse)
            {
                if (typeof(TStorage) == typeof(Wire))
                    target.Add(NinoUnsafe.Read<T>(ref Unsafe.As<T, byte>(ref first)));
                else
                    target.Add(first);
            }
        }

        // A split destination can adopt checked packed bytes directly or take the same values in decoded chunks.
        internal interface IProjectedTarget<T> : INinoGatherTarget<T>
        {
            bool ReadPacked(ref byte source, int count);
            bool Validate(int count);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool ReadProjected<T, TFormatter, TTarget>(scoped ref TTarget target, int count,
            int packedStride, ref Reader reader)
            where TFormatter : struct, INinoFormatter<T>
            where TTarget : struct, IProjectedTarget<T>
        {
            if (packedStride > 0)
                return target.ReadPacked(ref reader.ReadElements(count, packedStride), count);

            ReadAll<T, TFormatter, TTarget>(ref target, count, ref reader);
            return target.Validate(count);
        }

        /// <summary>
        /// Reads <paramref name="length"/> elements one at a time, each handed to <paramref name="target"/> as it is
        /// read: the one loop of reads one by one into a store (a collection's adds, a hashed collection's entries read
        /// apart, NinoEntries' adds).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void ReadEach<T, TReader, TTarget>(scoped ref TTarget target, int length, ref Reader reader)
            where TReader : struct, IElementReader<T>
            where TTarget : struct, INinoGatherTarget<T> =>
            ReadEach<T, CachedFormatter<T>, TReader, TTarget, byte, SpanDelivery<T, TTarget>>(
                ref target, length, 0, ref reader);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void ReadEachNative<T, TReader, TTarget>(scoped ref TTarget target, int length, ref Reader reader)
            where TReader : struct, IElementReader<T>
            where TTarget : struct, INinoGatherTarget<T>, INativeTarget<T> =>
            ReadEach<T, CachedFormatter<T>, TReader, TTarget, byte, ElementDelivery<T, TTarget>>(
                ref target, length, 0, ref reader);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static LinkedListNode<T> ReadLinked<T, TFormatter>(scoped ref LinkedListReadTarget<T> target, int length,
            LinkedListNode<T> last, ref Reader reader)
            where TFormatter : struct, INinoFormatter<T>
        {
            Reader local = default;
            reader.CopyTo(ref local);
            last = ReadEach<T, TFormatter, Formatted<T, TFormatter>, LinkedListReadTarget<T>, LinkedListNode<T>,
                LinkedDelivery<T>>(ref target, length, last, ref local);
            local.CopyTo(ref reader);
            return last;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static TState ReadEach<T, TFormatter, TReader, TTarget, TState, TDelivery>(
            scoped ref TTarget target, int length, TState state, ref Reader reader)
            where TFormatter : struct, INinoFormatter<T>
            where TReader : struct, IElementReader<T>
            where TTarget : struct, INinoGatherTarget<T>
            where TDelivery : struct, IElementDelivery<T, TTarget>
        {
            bool links = typeof(TDelivery) == typeof(LinkedDelivery<T>);
            for (int i = 0; i < length; i++)
            {
                if (links)
                {
                    T value = default;
                    default(TFormatter).Deserialize(ref reader, ref value);
                    // ReadLinked binds this mode to the typed target and its node tail.
                    ref var linked = ref Unsafe.As<TTarget, LinkedListReadTarget<T>>(ref target);
                    var node = new LinkedListNode<T>(value);
                    CollectionFields.Append(linked.List, node, Unsafe.As<TState, LinkedListNode<T>>(ref state),
                        ref linked.First);
                    state = Unsafe.As<LinkedListNode<T>, TState>(ref node);
                }
                else
                {
                    T item = default;
                    default(TReader).Read(ref reader, ref item);
                    default(TDelivery).Add(ref target, ref item);
                }
            }
            return state;
        }

        private interface IElementDelivery<T, TTarget>
        {
            void Add(ref TTarget target, ref T item);
        }

        private readonly struct SpanDelivery<T, TTarget> : IElementDelivery<T, TTarget>
            where TTarget : struct, INinoGatherTarget<T>
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Add(ref TTarget target, ref T item) => target.Add(MemoryMarshal.CreateSpan(ref item, 1));
        }

        private readonly struct ElementDelivery<T, TTarget> : IElementDelivery<T, TTarget>
            where TTarget : struct, INativeTarget<T>
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Add(ref TTarget target, ref T item) => target.Add(item);
        }

        private readonly struct LinkedDelivery<T> : IElementDelivery<T, LinkedListReadTarget<T>>
        {
            public void Add(ref LinkedListReadTarget<T> target, ref T item) =>
                target.Add(MemoryMarshal.CreateSpan(ref item, 1));
        }

        internal interface IElementReader<T>
        {
            void Read(ref Reader reader, ref T item);
        }

        internal struct Formatted<T, TFormatter> : IElementReader<T> where TFormatter : struct, INinoFormatter<T>
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Read(ref Reader reader, ref T item) => default(TFormatter).Deserialize(ref reader, ref item);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void ReadPairs<TKey, TValue, TKeyFormatter, TValueFormatter, TTarget>(
            scoped ref TTarget target, int length, ref Reader reader)
            where TKeyFormatter : struct, INinoFormatter<TKey>
            where TValueFormatter : struct, INinoFormatter<TValue>
            where TTarget : struct, IPairTarget<TKey, TValue>
        {
            for (int i = 0; i < length; i++)
            {
                // A standalone block pair would check both widths before reading the key.
                TKey key = default;
                TValue value = default;
                default(TKeyFormatter).Deserialize(ref reader, ref key);
                default(TValueFormatter).Deserialize(ref reader, ref value);
                target.Add(key, value);
            }
        }

        internal interface IPairTarget<TKey, TValue>
        {
            void Add(TKey key, TValue value);
        }

        /// <summary>A collection that takes each element through <typeparamref name="TAdder"/>'s <c>Add</c>.</summary>
        internal struct Adds<TCollection, T, TAdder> : INinoGatherTarget<T>, INativeTarget<T>
            where TAdder : struct, INinoAdder<TCollection, T>
        {
            private readonly TCollection _collection;

            public Adds(TCollection collection) => _collection = collection;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Add(T item) => default(TAdder).Add(_collection, item);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Add(Span<T> chunk) => Deliver<T, Adds<TCollection, T, TAdder>>(ref this, chunk);
        }
    }

    /// <summary>
    /// The chunks of <see cref="NinoGather"/> for <typeparamref name="T"/>: arrays of <see cref="NinoGather.ChunkBytes"/>
    /// (at least one element), per thread, taken and put back so a nested gather of the same type gets one of its own
    /// (a few are kept for nesting). A chunk of values without references is allocated pinned on .NET 8+ and starts at a
    /// 64-byte boundary where the element size allows, so the kernels' stores into it are aligned; one with references
    /// is cleared when it comes back, so it never keeps an object alive. An array per type rather than one byte buffer
    /// for every unmanaged type: <see cref="ICollection{T}.CopyTo"/> copies only into a <c>T[]</c>.
    /// </summary>
    internal static class NinoGather<T>
    {
        /// <summary>The elements of a chunk.</summary>
        public static readonly int Length = Math.Max(1, NinoGather.ChunkBytes / Unsafe.SizeOf<T>());

        // Room to move the start to a 64-byte boundary.
        private static readonly int Spare = RuntimeHelpers.IsReferenceOrContainsReferences<T>() || Unsafe.SizeOf<T>() > 64
            ? 0
            : 64 / Unsafe.SizeOf<T>();

        private const int Kept = 4;

        [ThreadStatic] private static Chunk[] t_kept;
        [ThreadStatic] private static int t_count;

        /// <summary>A chunk: <see cref="Length"/> elements of <see cref="Array"/> from <see cref="Start"/>.</summary>
        public readonly struct Chunk
        {
            public readonly T[] Array;
            public readonly int Start;

            public Chunk(T[] array, int start)
            {
                Array = array;
                Start = start;
            }

            public Span<T> Span
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => new(Array, Start, Length);
            }
        }

        /// <summary>A chunk of this thread's, or a new one. Its slots hold no references. Out of line, as
        /// <see cref="Return"/>: a call, as renting is, where inlined the thread-static lookups and the allocation took
        /// registers and stack from the write around them (asm.py: ReadOnlyCollection&lt;int&gt;'s write).</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Chunk Take()
        {
            int count = t_count;
            if (count == 0)
                return Allocate();
            t_count = --count;
            return t_kept[count];
        }

        /// <summary>
        /// Gives <paramref name="chunk"/> back, its used range cleared where it may hold
        /// references. A chunk not given back (a write or read that threw) is left to the collector.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void Return(Chunk chunk, int used, int offset = 0)
        {
            if (RuntimeHelpers.IsReferenceOrContainsReferences<T>())
                System.Array.Clear(chunk.Array, chunk.Start + offset, used);
            int count = t_count;
            if (count == Kept)
                return;
            (t_kept ??= new Chunk[Kept])[count] = chunk;
            t_count = count + 1;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static Chunk Allocate()
        {
#if NET8_0_OR_GREATER
            if (Spare != 0)
            {
                var pinned = GC.AllocateUninitializedArray<T>(Length + Spare, pinned: true);
                return new Chunk(pinned, AlignedStart(pinned));
            }
#endif
            return new Chunk(new T[Length + Spare], 0);
        }

#if NET8_0_OR_GREATER
        // The first element at a 64-byte boundary, where the element size divides the distance to it.
        private static unsafe int AlignedStart(T[] array)
        {
            nuint address = (nuint)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(array));
            int distance = (int)((64 - (address & 63)) & 63);
            return distance % Unsafe.SizeOf<T>() == 0 ? distance / Unsafe.SizeOf<T>() : 0;
        }
#endif
    }
}
