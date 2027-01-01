using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core.CompilerServices;

namespace Nino.Core.Internal
{
    /// <summary>A destination that requires the complete decoded run before it can publish anything.</summary>
    internal interface INinoStagedTarget<T, out TResult>
    {
        TResult Commit(T[] items, int count);
    }

    /// <summary>
    /// The gather of what is neither a run nor written from its nodes (<see cref="NinoNodes"/>), as an enumerator's
    /// elements (#355): they are walked into a chunk of Nino's own per-thread buffer (<see cref="NinoGather{T}"/>, at
    /// most <see cref="ChunkBytes"/>), and each chunk is written by the same per-kind loop every contiguous collection
    /// writes through (<see cref="NinoRuns.Write{T,TFormatter}(ReadOnlySpan{T}, ref Writer)"/>): raw values and blocks
    /// as one block, slots through their kernels, strings through the cursor loop, a polymorphic base through its
    /// generated loop.
    /// Reads hand the collection each element, which it adds or links. A large collection never needs a buffer of its
    /// size, and nothing large is ever kept.
    /// </summary>
    internal static class NinoGather
    {
        /// <summary>
        /// The bytes of one chunk: a whole number of 64-byte vectors that stays in L1/L2 with the data around it.
        /// </summary>
        public const int ChunkBytes = 16 * 1024;

        /// <summary>
        /// The fewest values a step of an in-place write of an unknown count fills straight into the writer's free
        /// space before that is grown for a whole chunk: below it, a step's setup costs more than its copy saves.
        /// </summary>
        internal const int InPlaceFewest = 16;

        /// <summary>
        /// Whether a known count of <typeparamref name="T"/> is gathered straight into the writer's buffer: values
        /// whose memory is their wire form (raw without padding, or a block that is its memory,
        /// <see cref="NinoBlockPlan{T,TFormatter}.IsMemory"/>), so the walk's copy is the write, or slots, which one
        /// pass over their memory there makes it (<see cref="Settle{T,TFormatter}"/>). A JIT-time constant for values
        /// with references.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool InPlace<T, TFormatter>() where TFormatter : struct, INinoFormatter<T> =>
            !RuntimeHelpers.IsReferenceOrContainsReferences<T>() && Memory<T, TFormatter>.Is;

        /// <summary>How many bytes past their place the memory of <paramref name="count"/> slots is put until
        /// <see cref="Settle{T,TFormatter}"/> has their kernel write them there: a chunk at most, so that no call of it
        /// reads what it writes over. 0 where the kernel may run over its own bytes, and for what is no slot.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int Lead<T, TFormatter>(int count) where TFormatter : struct, INinoFormatter<T> =>
            NinoKind.Of<T, TFormatter>() != NinoElementKind.Slot || default(TFormatter).SlotsWriteInPlace
                ? 0
                : Math.Min(count, NinoGather<T>.Length) * Unsafe.SizeOf<T>();

        /// <summary>Writes the count and reserves its items, with <paramref name="lead"/> bytes free past them; returns
        /// where the first belongs.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ref byte Reserve(int count, int size, int lead, ref Writer writer)
        {
            if (lead != 0)
            {
                long room = NinoWire.LengthSize + (long)count * size + lead;
                if (room > int.MaxValue)
                    NinoThrow.TooLarge();
                writer.Ensure((int)room);
            }

            return ref writer.ReserveCounted(count, size);
        }

        /// <summary>Makes the wire's bytes at <paramref name="at"/> of <paramref name="count"/> values whose memory lies
        /// <paramref name="lead"/> bytes past it (<see cref="InPlace{T,TFormatter}"/>): the slots' kernel clears what an
        /// absent value and the padding hold (100 <c>int?</c> of an <c>ImmutableList</c>: 474 cycles from a chunk, 332
        /// so).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Settle<T, TFormatter>(ref byte at, int lead, int count) where TFormatter : struct, INinoFormatter<T>
        {
            if (NinoKind.Of<T, TFormatter>() != NinoElementKind.Slot || count == 0)
                return;
            if (lead == 0)
                default(TFormatter).WriteSlots(ref at,
                    MemoryMarshal.CreateReadOnlySpan(ref Unsafe.As<byte, T>(ref at), count));
            else
                SettleAhead<T, TFormatter>(ref at, lead, count);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SettleAhead<T, TFormatter>(ref byte at, int lead, int count)
            where TFormatter : struct, INinoFormatter<T>
        {
            int step = lead / Unsafe.SizeOf<T>();
            for (int left = count; left > 0; left -= step)
            {
                default(TFormatter).WriteSlots(ref at, MemoryMarshal.CreateReadOnlySpan(
                    ref Unsafe.As<byte, T>(ref Unsafe.Add(ref at, lead)), Math.Min(left, step)));
                at = ref Unsafe.Add(ref at, lead);
            }
        }

        /// <summary>The size of an item that is written on its own into a reservation (raw, a block, or in place), or zero
        /// for other items.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int FixedSize<T, TFormatter>() where TFormatter : struct, INinoFormatter<T>
        {
            var kind = NinoKind.Of<T, TFormatter>();
            return kind == NinoElementKind.Raw || kind == NinoElementKind.Block || InPlace<T, TFormatter>()
                ? NinoKind.Stride<T, TFormatter>()
                : 0;
        }

        /// <summary>Writes one item of a fixed size <paramref name="offset"/> bytes into a reservation, its memory where it
        /// is written in place (<see cref="Settle{T,TFormatter}"/> after the last).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteFixedItem<T, TFormatter>(in T item, ref byte destination, int offset = 0)
            where TFormatter : struct, INinoFormatter<T>
        {
            if (InPlace<T, TFormatter>())
                NinoUnsafe.WriteIn(ref destination, offset, in item);
            else
                NinoBlocks.WriteItem<T, TFormatter>(in item, ref Unsafe.Add(ref destination, offset));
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
            // A slot of two bytes is a flag and a byte (bool?), which its kernel reads a byte at a time, at any alignment.
            public static readonly bool Is = BitConverter.IsLittleEndian &&
                (NinoKind.Of<T, TFormatter>() == NinoElementKind.Raw && !NinoLayout<T>.HasPadding ||
                 NinoKind.Of<T, TFormatter>() == NinoElementKind.Slot && (default(TFormatter).SlotsAreMemory ||
                     Unsafe.SizeOf<T>() == 2 && default(TFormatter).SlotStride == 2) ||
                 NinoKind.Of<T, TFormatter>() == NinoElementKind.Block && NinoBlockPlan<T, TFormatter>.IsMemory);
        }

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
                WriteInPlace<T, TFormatter, TSource>(ref source, count, ref targetWriter);
                return;
            }

            int patch = NinoRuns.WriteLengthOrReserve(count, ref targetWriter);
            int total = WriteItems<T, TFormatter, TSource>(ref source, count, ref targetWriter);
            if (patch >= 0)
                targetWriter.PatchInt32(patch, total);
        }

        /// <summary>Fills the writer's reservation with values written in place (<see cref="InPlace{T,TFormatter}"/>).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void WriteInPlace<T, TFormatter, TSource>(scoped ref TSource source, int count, ref Writer writer)
            where TFormatter : struct, INinoFormatter<T>
            where TSource : struct, INinoGatherSource<T>
        {
            int lead = Lead<T, TFormatter>(count);
            ref byte at = ref Reserve(count, Unsafe.SizeOf<T>(), lead, ref writer);
            if (count != 0 && source.Fill(MemoryMarshal.CreateSpan(
                    ref Unsafe.As<byte, T>(ref Unsafe.Add(ref at, lead)), count)) != count)
                NinoThrow.ModifiedDuringWrite();
            source.Finish();
            Settle<T, TFormatter>(ref at, lead, count);
        }

        /// <summary>
        /// Writes the elements of <paramref name="source"/>, without their count: <paramref name="count"/> of them, or,
        /// for -1, as many as it gives (at most <see cref="int.MaxValue"/>); returns how many. Values written in place
        /// are walked straight into the writer's free space a step at a time, the free space grown
        /// only when it holds fewer than <see cref="InPlaceFewest"/> of them (a small collection never grows the
        /// buffer for a whole chunk); the others into a chunk, each written by the run loops. Inlined into the
        /// gather's out-of-line writes, where the writer is a local.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int WriteItems<T, TFormatter, TSource>(ref TSource source, int count, ref Writer writer)
            where TFormatter : struct, INinoFormatter<T>
            where TSource : struct, INinoGatherSource<T>
        {
            bool inPlace = InPlace<T, TFormatter>();
            // A gathered chunk is short even when the collection is long. Use the source's
            // count for the cache budget and the actual number filled for all lookahead.
            bool prefetch = !typeof(T).IsValueType &&
                (!NinoKind<TFormatter>.Runs || NinoKind<TFormatter>.Flat) &&
                count > NinoKind<TFormatter>.PrefetchThreshold;
            long limit = count >= 0 ? count : int.MaxValue;
            long total = 0;
            int size = Unsafe.SizeOf<T>();
            NinoGather<T>.Chunk chunk = null;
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
                    int unit = size + Lead<T, TFormatter>(1);
                    ref byte free = ref writer.FreeSpace(out int available);
                    room = Math.Min(available / unit, NinoGather<T>.Length);
                    if (room < InPlaceFewest)
                    {
                        room = NinoGather<T>.Length;
                        free = ref writer.Ensure(room * unit);
                    }

                    int lead = Lead<T, TFormatter>(room);
                    filled = source.Fill(MemoryMarshal.CreateSpan(
                        ref Unsafe.As<byte, T>(ref Unsafe.Add(ref free, lead)), room));
                    Settle<T, TFormatter>(ref free, lead, filled);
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
                    if (!prefetch ||
                        !NinoPrefetch.TryWrite<T, TFormatter>(NinoRun.Of(items), ref writer))
                        NinoRuns.Write<T, TFormatter>(items, ref writer);
                }

                if (filled < room || total == limit)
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

        /// <summary>
        /// Writes the count and the elements of <paramref name="source"/> in the reverse of the order it gives them
        /// (a stack walked from its top, written bottom to top): all of them walked into chunks first, then written
        /// from the last by the run loops, since a count taken first walks the nodes twice, which is what costs (#305).
        /// With <paramref name="fillsBackwards"/> the source fills each chunk from its end, in wire order; otherwise each
        /// is reversed in place. The count includes <paramref name="after"/>, elements the caller writes after these.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void WriteReversed<T, TFormatter, TSource>(TSource source, ref Writer writer,
            bool fillsBackwards = false, int after = 0)
            where TFormatter : struct, INinoFormatter<T>
            where TSource : struct, INinoGatherSource<T>
        {
            // In a local: written back through the parameter's address, each reference a source holds takes a barrier.
            var walk = source;
            NinoGather<T>.Chunk[] full = null;
            int fullCount = 0;
            NinoGather<T>.Chunk chunk;
            int last;
            while (true)
            {
                chunk = NinoGather<T>.Take();
                last = walk.Fill(chunk.Span);
                if (last != NinoGather<T>.Length)
                    break;
                if (full == null || fullCount == full.Length)
                    Array.Resize(ref full, full == null ? 4 : full.Length * 2);
                full[fullCount++] = chunk;
                if ((long)(fullCount + 1) * NinoGather<T>.Length > int.MaxValue - after)
                    NinoThrow.ModifiedDuringWrite();
            }

            walk.Finish();
            writer.WriteLength(fullCount * NinoGather<T>.Length + last + after);
            while (true)
            {
                WriteReversedChunk<T, TFormatter>(chunk, last, fillsBackwards, ref writer);
                if (fullCount == 0)
                    return;
                chunk = full[--fullCount];
                last = NinoGather<T>.Length;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteReversedChunk<T, TFormatter>(NinoGather<T>.Chunk chunk, int count, bool fillsBackwards,
            ref Writer writer)
            where TFormatter : struct, INinoFormatter<T>
        {
            int from = fillsBackwards ? NinoGather<T>.Length - count : 0;
            var items = chunk.Span.Slice(from, count);
            if (!fillsBackwards)
                items.Reverse();
            NinoRuns.Write<T, TFormatter>((ReadOnlySpan<T>)items, ref writer);
            NinoGather<T>.Return(chunk, count, from);
        }

        /// <summary>
        /// The elements of a collection copied out by its <c>CopyTo</c>, one call where an enumerator makes two interface
        /// calls per element (4 strings: 98 cycles against 154). False where there is no such collection or one chunk does
        /// not hold it, and where its count changed meanwhile, as a concurrent collection's may: it is to be enumerated,
        /// its count then unknown (-1), and the chunk, which may hold more than was counted, is not given back.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryCopyOut<T>(ICollection<T> collection, ref int count, out NinoGather<T>.Chunk chunk)
        {
            chunk = default;
            if (collection == null || (uint)count > (uint)NinoGather<T>.Length)
                return false;
            chunk = NinoGather<T>.Take();
            collection.CopyTo(chunk.Array, chunk.Start);
            if (collection.Count == count)
                return true;
            count = -1;
            return false;
        }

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
    }

    /// <summary>
    /// The elements of a read, one after another, for a collection that adds or links each: those of a fixed size straight
    /// from the data, checked once to hold all of them; slots from a chunk, as their kernel reads several at once (1,000
    /// <c>int?</c> into a <c>Collection</c>: 4,552 ns, 10,486 one at a time); pairs and tuples with strings from a chunk
    /// too where there are <see cref="ManyStrings"/>; all others as they are read, since a reference that passes through
    /// a chunk takes a write barrier and a clear more (100 small objects into a <c>LinkedList</c>: 3,418 cycles, 4,401
    /// through a chunk). The loop is the collection's own: in code shared over reference types a method of the
    /// collection's, called through a type parameter, is never inlined (100 strings: 5,220 cycles, 3,915 so). It passes
    /// its index: a position of this struct's own would go through the stack for each element.
    /// </summary>
    internal ref struct NinoReads<T, TFormatter>
        where TFormatter : struct, INinoFormatter<T>
    {
        // So many pairs or tuples with strings pay for a chunk: their run loop keeps its position in a register, and its
        // branches on the strings do not lie between the nodes made here. (int, string) into a ConcurrentStack, other
        // data each time, one at a time and from a chunk: 5,517 and 4,899 cycles for 100, 1,713 and 1,514 for 32; 16 are
        // level, 4 take up to 40 % more from a chunk.
        private const int ManyStrings = 32;

        private Reader _reader;
        private NinoGather<T>.Chunk _chunk;
#if NET8_0_OR_GREATER
        // The first element: of the chunk, or in the data where all have a fixed size.
        private ref T _first;
#endif
        private readonly int _length;
        // Whether these are so many pairs or tuples: a field, as shared code looks the formatter's own up each time.
        private readonly bool _manyStrings;

        // The elements read into the chunk at a time, a power of two, less one: so the index alone says an element's
        // place and where the next part begins. A constant; what this struct keeps is loaded from the stack.
        private static int PartMask
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
                int part = NinoGather<T>.Length;
                part |= part >> 1;
                part |= part >> 2;
                part |= part >> 4;
                part |= part >> 8;
                return part >> 1;
            }
        }

        // The wire bytes of an element read on its own, or 0: a JIT-time constant.
        private static int Size
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => RuntimeHelpers.IsReferenceOrContainsReferences<T>() || NinoKind.Of<T, TFormatter>() == NinoElementKind.Slot
                ? 0
                : Math.Max(NinoBlocks.ItemSize<T, TFormatter>(), 0);
        }

        /// <summary>Whether <see cref="Next(int, ref T)"/> gives any element at any time, not only the one that
        /// follows: a JIT-time constant.</summary>
        public static bool AnyOrder
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => Size != 0;
        }

        /// <summary>Whether an element is its bytes as they lie, which any CPU loads from any address: a JIT-time
        /// constant.</summary>
        public static bool Loads
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => NinoTreeInput<T>.ReadsRaw<TFormatter>() && (NinoUnsafe.Is64Bit || Unsafe.SizeOf<T>() <= 4);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NinoReads(int length, scoped ref Reader reader)
        {
            _reader = default;
            reader.CopyTo(ref _reader);
            _chunk = null;
            _length = length;
            _manyStrings = typeof(T).IsValueType && RuntimeHelpers.IsReferenceOrContainsReferences<T>() &&
                length >= ManyStrings && NinoKind<TFormatter>.Cursor;
            ref byte first = ref Unsafe.NullRef<byte>();
            if (Size != 0)
                first = ref reader.ReadElements(length, Size);
#if NET8_0_OR_GREATER
            _first = ref Unsafe.As<byte, T>(ref first);
#endif
            if (!RuntimeHelpers.IsReferenceOrContainsReferences<T>() && NinoKind<T, TFormatter>.Kind == NinoElementKind.Slot ||
                RuntimeHelpers.IsReferenceOrContainsReferences<T>() && typeof(T).IsValueType && _manyStrings &&
                NinoKind<TFormatter>.Cursor)
                ReadChunk(0);
        }

        /// <summary>The number of elements.</summary>
        public readonly int Length
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => _length;
        }

        /// <summary>Element <paramref name="i"/>: called once for each, in order (<see cref="AnyOrder"/>).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public T Next(int i)
        {
            T item = default;
            Next(i, ref item);
            return item;
        }

        // One expression with no call in it: the JIT evaluates it where the caller uses it, a call's part before the
        // caller's statement (as an argument of new: the value or its address then lives over the allocation).
        /// <summary>Element <paramref name="i"/> where <see cref="Loads"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public T Load(int i) =>
#if NET8_0_OR_GREATER
            Unsafe.ReadUnaligned<T>(ref Unsafe.As<T, byte>(ref Unsafe.Add(ref _first, (nint)(uint)i)));
#else
            Unsafe.ReadUnaligned<T>(ref Unsafe.Add(ref _reader.Peek(), (nint)(uint)i * Unsafe.SizeOf<T>()));
#endif

        /// <summary>Element <paramref name="i"/>, into its place. Where the elements come from a chunk, the last one of
        /// a part reads the next part as well, so it throws where one of those is rejected.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Next(int i, ref T item)
        {
            // The tests of T and its formatter are written out: the JIT folds them as it imports the method, NinoKind.Of
            // only once it has inlined it, and by then ReadChunk's call has put this struct on the stack for every type.
            if (!RuntimeHelpers.IsReferenceOrContainsReferences<T>() && NinoKind<T, TFormatter>.Kind == NinoElementKind.Slot ||
                RuntimeHelpers.IsReferenceOrContainsReferences<T>() && typeof(T).IsValueType && _manyStrings)
            {
#if NET8_0_OR_GREATER
                item = Unsafe.Add(ref _first, i & PartMask);
#else
                item = Unsafe.Add(ref NinoUnsafe.GetArrayDataReference(_chunk.Array), _chunk.Start + (i & PartMask));
#endif
                // The next part ahead of its first element: the element's place is done with by now, and the loop
                // keeps nothing over the call that it does not keep anyway.
                if (((i + 1) & PartMask) == 0 &&
                    (!RuntimeHelpers.IsReferenceOrContainsReferences<T>() || NinoKind<TFormatter>.Cursor))
                    ReadChunk(i + 1);
            }
            else if (Loads)
                item = Load(i);
            else if (Size != 0)
                // Unsigned: x64 widens an index in place then, a signed one in an instruction for each element.
                NinoBlocks.ReadItem<T, TFormatter>(ref item, ref Unsafe.Add(ref _reader.Peek(), (nint)(uint)i * Size));
            else
                default(TFormatter).Deserialize(ref _reader, ref item);
        }

        // A read rejected half way leaves its chunk to the collector.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void ReadChunk(int from)
        {
            if (from == _length)
                return;
            _chunk ??= NinoGather<T>.Take();
            var part = _chunk.Span.Slice(0, Math.Min(_length - from, PartMask + 1));
            // The previous part's strings belong to the collection.
            if (RuntimeHelpers.IsReferenceOrContainsReferences<T>() && from != 0)
                part.Clear();
            NinoRuns.Read<T, TFormatter>(part, ref _reader, fresh: true);
#if NET8_0_OR_GREATER
            _first = ref MemoryMarshal.GetReference(part);
#endif
        }

        /// <summary>Moves <paramref name="reader"/> past the elements.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Close(ref Reader reader)
        {
            if (typeof(T).IsValueType && _chunk != null)
                NinoGather<T>.Return(_chunk, _length);
            // Past elements of a fixed size already.
            if (Size == 0)
                _reader.CopyTo(ref reader);
        }
    }

    /// <summary>
    /// The pairs of a read, one after another, their keys and values each into a place of its own: those of a fixed size
    /// straight from the data, checked once to hold all of them (100 of <c>int</c> and <c>DateTimeOffset</c> into a
    /// <c>SortedList</c>: 541 cycles, 677 with a check for each), all others as they are read. The loop is the
    /// collection's own, as for <see cref="NinoReads{T,TFormatter}"/>.
    /// </summary>
    internal ref struct NinoPairReads<TKey, TValue, TKeyFormatter, TValueFormatter>
        where TKeyFormatter : struct, INinoFormatter<TKey>
        where TValueFormatter : struct, INinoFormatter<TValue>
    {
        private Reader _reader;

        // The wire bytes of a pair, or 0: a JIT-time constant.
        private static int Size
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => RuntimeHelpers.IsReferenceOrContainsReferences<KeyValuePair<TKey, TValue>>()
                ? 0
                : default(NinoFixedPair<TKey, TValue, TKeyFormatter, TValueFormatter>).Size;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NinoPairReads(int length, scoped ref Reader reader)
        {
            _reader = default;
            reader.CopyTo(ref _reader);
            if (Size != 0)
                reader.ReadElements(length, Size);
        }

        /// <summary>Pair <paramref name="i"/>: called once for each, in order.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Next(int i, ref TKey key, ref TValue value)
        {
            if (Size != 0)
            {
                NinoFixedPair<TKey, TValue, TKeyFormatter, TValueFormatter>.Read(
                    ref Unsafe.Add(ref _reader.Peek(), (nint)(uint)i * Size), ref key, ref value);
                return;
            }

            default(TKeyFormatter).Deserialize(ref _reader, ref key);
            default(TValueFormatter).Deserialize(ref _reader, ref value);
        }

        /// <summary>Moves <paramref name="reader"/> past the pairs.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Close(ref Reader reader)
        {
            if (Size == 0)
                _reader.CopyTo(ref reader);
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
        // Not a field: code shared over references looks a static up each time, and keeps it over a loop's calls.
        public static int Length
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => Unsafe.SizeOf<T>() < NinoGather.ChunkBytes ? NinoGather.ChunkBytes / Unsafe.SizeOf<T>() : 1;
        }

        // Room to move the start to a 64-byte boundary.
        private static readonly int Spare = RuntimeHelpers.IsReferenceOrContainsReferences<T>() || Unsafe.SizeOf<T>() > 64
            ? 0
            : 64 / Unsafe.SizeOf<T>();

        [ThreadStatic] private static Kept t_kept;

        /// <summary>A thread's chunks that nothing uses now.</summary>
        internal sealed class Kept
        {
            public readonly Chunk[] Chunks = new Chunk[4];
            public int Count;
        }

        /// <summary>A chunk: <see cref="Length"/> elements of <see cref="Array"/> from <see cref="Start"/>.</summary>
        public sealed class Chunk
        {
            public readonly T[] Array;
            public readonly int Start;

            // Its thread's, so that giving it back looks up no thread static.
            internal readonly Kept Home;

            internal Chunk(T[] array, int start, Kept home) => (Array, Start, Home) = (array, start, home);

            public Span<T> Span
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => new(Array, Start, Length);
            }
        }

        /// <summary>A chunk of this thread's, or a new one. Its slots hold no references. Out of line, as
        /// <see cref="Return"/>: a call, as renting is, where inlined the thread-static lookup and the allocation took
        /// registers and stack from the write around them (asm.py: ReadOnlyCollection&lt;int&gt;'s write).</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Chunk Take()
        {
            var kept = t_kept;
            if (kept == null || kept.Count == 0)
                return Allocate(kept);
            return kept.Chunks[--kept.Count];
        }

        /// <summary>
        /// Gives <paramref name="chunk"/> back, its <paramref name="used"/> elements (all, where more passed through it)
        /// cleared where they may hold references. A chunk not given back (a write or read that threw) is left to the
        /// collector.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void Return(Chunk chunk, int used, int from = 0)
        {
            if (RuntimeHelpers.IsReferenceOrContainsReferences<T>())
                System.Array.Clear(chunk.Array, chunk.Start + from, Math.Min(used, Length));
            var kept = chunk.Home;
            var chunks = kept.Chunks;
            int count = kept.Count;
            if (count == chunks.Length)
                return;
            // Given back in the order they were taken, each finds itself in its place: no store, no barrier.
            if (chunks[count] != chunk)
                chunks[count] = chunk;
            kept.Count = count + 1;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static Chunk Allocate(Kept kept)
        {
            kept ??= t_kept = new Kept();
#if NET8_0_OR_GREATER
            if (Spare != 0)
            {
                var pinned = GC.AllocateUninitializedArray<T>(Length + Spare, pinned: true);
                return new Chunk(pinned, AlignedStart(pinned), kept);
            }
#endif
            return new Chunk(new T[Length + Spare], 0, kept);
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
