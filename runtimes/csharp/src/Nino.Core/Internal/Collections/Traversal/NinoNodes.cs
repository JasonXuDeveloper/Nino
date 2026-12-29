using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Nino.Core.CompilerServices;

#pragma warning disable CS8500 // The address of a struct that holds references: of a local on the stack only.

namespace Nino.Core.Internal
{
    /// <summary>
    /// The one write of a collection that keeps each element in a node or a slot of its own (linked nodes, a tree, hash
    /// buckets, keys and values in two arrays): the walk (<see cref="INinoNodeWalk"/>) says where the next element lies,
    /// and it is written from there: at its place in one reservation where all take as many bytes
    /// (<see cref="INinoFixedItem"/>), else through its formatter. Not gathered first: a reference stored in a chunk costs
    /// a write barrier and its clearing (100 small classes in a <c>LinkedList</c>: 1,057 cycles through the gather's
    /// chunk, 413 so), a value that is copied and then converted waits for its own store (100 <c>long</c> of an
    /// <c>ImmutableDictionary</c>: 666 cycles through a local, 484 so), and the wait for the next node overlaps the write
    /// of this one.
    /// </summary>
    internal static unsafe partial class NinoNodes
    {
        /// <summary>The key of an element that has none.</summary>
        internal readonly struct NoKey { }

        internal readonly struct NoKeyFormatter : INinoFormatter<NoKey>
        {
            public void Serialize(NoKey value, ref Writer writer) { }
            public void Deserialize(ref Reader reader, ref NoKey value) { }
        }

        /// <summary>What <c>Write</c> takes as the count of elements whose count is written already.</summary>
        private static int CountWritten(int count) => ~count;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int Begin(ref int count, ref Writer writer)
        {
            if (count >= -1)
                return NinoRuns.WriteLengthOrReserve(count, ref writer);
            count = ~count;
            return -1;
        }

        /// <summary>Writes the count (<paramref name="count"/>, or for -1 as many as the walk gives, patched after them;
        /// <see cref="CountWritten"/>) and the elements. Throws where the walk gives another count.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write<T, TFormatter, TWalk>(TWalk walk, int count, ref Writer writer)
            where TFormatter : struct, INinoFormatter<T>
            where TWalk : struct, INinoNodeWalk
        {
            if (!RuntimeHelpers.IsReferenceOrContainsReferences<T>() && default(NinoFixedItem<T, TFormatter>).Size > 0)
                WriteFixed<NinoFixedItem<T, TFormatter>, TWalk>(walk, count, 0, ref writer);
            else if (TakesRows<T, TFormatter>(count))
                WriteRows<NoKey, T, T, TFormatter, TWalk>(walk, count, 0, ref writer);
            else if (!TryWriteNodes<NoKey, NoKeyFormatter, TFormatter, TWalk>(walk, count, 0, ref writer))
                WriteEach<NoKey, T, NoKeyFormatter, TFormatter, TWalk>(walk, count, 0, ref writer);
        }

        /// <summary><see cref="Write{T,TFormatter,TWalk}"/> for pairs, each key <paramref name="keyOffset"/> bytes from
        /// its value as the walk takes it.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write<TKey, TValue, TKeyFormatter, TValueFormatter, TWalk>(TWalk walk, int count,
            nint keyOffset, ref Writer writer)
            where TKeyFormatter : struct, INinoFormatter<TKey>
            where TValueFormatter : struct, INinoFormatter<TValue>
            where TWalk : struct, INinoNodeWalk
        {
            if (!RuntimeHelpers.IsReferenceOrContainsReferences<KeyValuePair<TKey, TValue>>() &&
                default(NinoFixedPair<TKey, TValue, TKeyFormatter, TValueFormatter>).Size > 0)
                WriteFixed<NinoFixedPair<TKey, TValue, TKeyFormatter, TValueFormatter>, TWalk>(walk, count, keyOffset,
                    ref writer);
            else if ((TakesRows<TKey, TKeyFormatter>(count) || TakesRows<TValue, TValueFormatter>(count)) &&
                     Unsafe.SizeOf<KeyValuePair<TKey, TValue>>() <= WidestRowItem &&
                     NinoKind<KeyValuePairFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>>.Runs)
                WriteRows<TKey, TValue, KeyValuePair<TKey, TValue>,
                    KeyValuePairFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>, TWalk>(walk, count, keyOffset,
                    ref writer);
            else if (!TryWriteNodes<TKey, TKeyFormatter, TValueFormatter, TWalk>(walk, count, keyOffset, ref writer))
                WriteEach<TKey, TValue, TKeyFormatter, TValueFormatter, TWalk>(walk, count, keyOffset, ref writer);
        }

        /// <summary>A polymorphic value's generated loop takes the walk itself, with the keys it knows
        /// (<see cref="NinoRun.Key"/>). Inlined, so that the collection's own write calls it: behind a method of ours the
        /// few elements of a small <c>LinkedList</c> took 71 cycles for 64.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryWriteNodes<TKey, TKeyFormatter, TValueFormatter, TWalk>(TWalk walk, int count,
            nint keyOffset, ref Writer writer)
            where TKeyFormatter : struct, INinoFormatter<TKey>
            where TValueFormatter : struct, INinoFormatter
            where TWalk : struct, INinoNodeWalk
        {
#if NET8_0_OR_GREATER
            if (NinoKind<TValueFormatter>.NodeWrite && TryKey<TKey, TKeyFormatter>(keyOffset, out int key))
            {
                int patch = Begin(ref count, ref writer);
                int written = default(TValueFormatter).WriteNodes(walk, count, key, ref writer);
                if (patch >= 0)
                    writer.PatchInt32(patch, written);
                return true;
            }
#endif
            return false;
        }

        /// <summary>Whether <paramref name="walk"/> gives <paramref name="items"/>, <paramref name="count"/> of them: for
        /// the startup check of the layout it reads.</summary>
        public static bool Gives<T, TWalk>(TWalk walk, IEnumerable<T> items, int count, bool byReference = false)
            where TWalk : struct, INinoNodeWalk
        {
            var walked = new T[count];
            for (int i = 0; i < count; i++)
            {
                ref byte value = ref walk.TakeValue();
                if (Unsafe.IsNullRef(ref value))
                    return false;
                walked[i] = Unsafe.As<byte, T>(ref value);
            }

            return Unsafe.IsNullRef(ref walk.TakeValue()) && ObjectTypes.MatchesOrder(items, walked, byReference);
        }

        /// <summary>Each element at its place: into one reservation, or, for a count only the walk knows, into the
        /// writer's free space, as many as it holds at a time (<see cref="NinoGather.InPlaceFewest"/>).</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteFixed<TItem, TWalk>(TWalk walk, int count, nint keyOffset, ref Writer writer)
            where TItem : struct, INinoFixedItem
            where TWalk : struct, INinoNodeWalk
        {
            int size = default(TItem).Size;
            if (count >= 0)
            {
                int lead = default(TItem).Lead(count);
                ref byte first = ref NinoGather.Reserve(count, size, lead, ref writer);
                if (Fill<TItem, TWalk>(ref walk, keyOffset, ref Unsafe.Add(ref first, lead), count) != count ||
                    !Unsafe.IsNullRef(ref walk.TakeValue()))
                    NinoThrow.ModifiedDuringWrite();
                default(TItem).Settle(ref first, lead, count);
                return;
            }

            int patch = NinoRuns.WriteLengthOrReserve(-1, ref writer);
            int unit = size + default(TItem).Lead(1), most = Math.Max(NinoGather.ChunkBytes / size, NinoGather.InPlaceFewest);
            for (long total = 0;;)
            {
                ref byte free = ref writer.FreeSpace(out int available);
                int room = Math.Min(available / unit, most);
                if (room < NinoGather.InPlaceFewest)
                {
                    room = most;
                    free = ref writer.Ensure(room * unit);
                }

                int lead = default(TItem).Lead(room);
                int filled = Fill<TItem, TWalk>(ref walk, keyOffset, ref Unsafe.Add(ref free, lead), room);
                default(TItem).Settle(ref free, lead, filled);
                writer.Commit(filled * size);
                if ((total += filled) > int.MaxValue)
                    NinoThrow.TooLarge();
                if (filled != room)
                {
                    writer.PatchInt32(patch, (int)total);
                    return;
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int Fill<TItem, TWalk>(scoped ref TWalk walk, nint keyOffset, ref byte at, int count)
            where TItem : struct, INinoFixedItem
            where TWalk : struct, INinoNodeWalk
        {
            int left = count;
            for (; left != 0; left--)
            {
                ref byte value = ref walk.TakeValue();
                if (Unsafe.IsNullRef(ref value))
                    break;
                default(TItem).Write(ref walk.Key(ref value, keyOffset), ref value, ref at);
                at = ref Unsafe.Add(ref at, default(TItem).Size);
            }

            return count - left;
        }

        /// <summary>Whether a run of these, written at the writer's cursor, pays for the copy into one: tuples that hold
        /// references, whose formatter alone would load and store the writer's position for each item in turn (100
        /// <c>(int, string)</c> of a <c>LinkedList</c>: 1,483 cycles, 1,026 through rows). Not a generated struct, whose
        /// formatter does not (786, 913 through rows), nor a string or a class (661, 768). Fewer than the least, where
        /// their number is known, are as fast one by one.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TakesRows<T, TFormatter>(int count) where TFormatter : struct, INinoFormatter<T> =>
            typeof(T).IsValueType && Unsafe.SizeOf<T>() <= WidestRowItem && (uint)count >= RowsFewest &&
            NinoCursor.Own<T, TFormatter>() && !NinoKind<TFormatter>.Flat;

        // A row takes at most 1 KB of stack.
        private const int WidestRowItem = 64, RowsFewest = 8;

        /// <summary>
        /// Elements, or the nodes a walk keeps (a tree's ancestors, a chain to be written from its end), on the stack of the
        /// method that runs the walk: a local of that method, given to the walk by its address, which the walk must not
        /// outlive. A field of a ref struct lies on the stack whatever holds it, so the JIT stores a reference there
        /// without the write barrier an array or a plain struct's field behind an address takes (1,000 strings through
        /// such a row: 11,808 cycles for 13,993).
        /// </summary>
        internal ref struct Row<T>
        {
            public const int Length = 16;
#pragma warning disable CS0169 // Reached by the first one's address.
            private Slot _0, _1, _2, _3, _4, _5, _6, _7, _8, _9, _10, _11, _12, _13, _14, _15;
#pragma warning restore CS0169

            public ref struct Slot
            {
                public T Value;
            }
        }

        /// <summary>Elements, or pairs, copied into a row on the stack and written by the run kernels, a row at a time.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteRows<TKey, TValue, TItem, TItemFormatter, TWalk>(TWalk walk, int count, nint keyOffset,
            ref Writer writer)
            where TItemFormatter : struct, INinoFormatter<TItem>
            where TWalk : struct, INinoNodeWalk
        {
            int patch = Begin(ref count, ref writer);
            int left = count;
            if (patch >= 0)
                left = int.MaxValue;
            Row<TItem> row;
            var slots = (Row<TItem>.Slot*)&row;
            int filled;
            do
            {
                int most = Math.Min(left, Row<TItem>.Length);
                for (filled = 0; filled < most; filled++)
                {
                    ref byte value = ref walk.TakeValue();
                    if (Unsafe.IsNullRef(ref value))
                        break;
                    if (typeof(TKey) == typeof(NoKey))
                        slots[filled].Value = Unsafe.As<byte, TItem>(ref value);
                    else
                        ((Row<KeyValuePair<TKey, TValue>>.Slot*)slots)[filled].Value = new KeyValuePair<TKey, TValue>(
                            Unsafe.As<byte, TKey>(ref walk.Key(ref value, keyOffset)), Unsafe.As<byte, TValue>(ref value));
                }

                if (filled != 0)
                    NinoRuns.Write<TItem, TItemFormatter>(ref slots->Value, filled, ref writer);
                left -= filled;
            } while (filled == Row<TItem>.Length);

            if (left == 0 ? !Unsafe.IsNullRef(ref walk.TakeValue()) : patch < 0)
                NinoThrow.ModifiedDuringWrite();
            if (patch >= 0)
                writer.PatchInt32(patch, int.MaxValue - left);
        }

        /// <summary>
        /// Each key and value from where it lies, each as its own formatter writes it, which are the bytes of their pair:
        /// over a class, code for a <c>KeyValuePair</c> is shared and looks its types up. At the writer's cursor where
        /// that can write them (100 strings of a <c>LinkedList</c>: 656 cycles for 709); a class's formatter would need
        /// it given back around each call (100 small classes: 491 for 423).
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteEach<TKey, TValue, TKeyFormatter, TValueFormatter, TWalk>(TWalk walk, int count,
            nint keyOffset, ref Writer writer)
            where TKeyFormatter : struct, INinoFormatter<TKey>
            where TValueFormatter : struct, INinoFormatter<TValue>
            where TWalk : struct, INinoNodeWalk
        {
            int patch = Begin(ref count, ref writer);
            // JIT-time constants. A slot that is an element has another form than a slot in a pair.
            bool keyed = typeof(TKeyFormatter) != typeof(NoKeyFormatter);
            bool atCursor = NinoCursor.Writes<TValue, TValueFormatter>() &&
                (keyed ? NinoCursor.Writes<TKey, TKeyFormatter>()
                    : NinoKind.Of<TValue, TValueFormatter>() != NinoElementKind.Slot);
            NinoWriteCursor cursor = default;
            Writer local = default;
            if (atCursor)
                cursor = new NinoWriteCursor(ref writer);
            else if (!RuntimeHelpers.IsReferenceOrContainsReferences<KeyValuePair<TKey, TValue>>())
                writer.CopyTo(ref local);
            // Whether the count was known is asked of patch alone: each local kept over the loop takes a register from it.
            int left = count;
            if (patch >= 0)
                left = int.MaxValue;
            for (; left != 0; left--)
            {
                ref byte value = ref walk.TakeValue();
                if (Unsafe.IsNullRef(ref value))
                    break;
                if (atCursor)
                {
                    if (keyed)
                        NinoCursor.Write<TKey, TKeyFormatter>(ref walk.Key(ref value, keyOffset), ref cursor, ref writer);
                    NinoCursor.Write<TValue, TValueFormatter>(ref value, ref cursor, ref writer);
                }
                // A copy of the writer stays in registers only where the formatters are inlined whole, as those of values
                // are (100 (int, int?) of a LinkedList: 499 cycles through the caller's writer, 425 so); others take its
                // address, and the copy costs its two moves (4 small classes: 55 for 39).
                else if (RuntimeHelpers.IsReferenceOrContainsReferences<KeyValuePair<TKey, TValue>>())
                {
                    WriteItem<TKey, TValue, TKeyFormatter, TValueFormatter, TWalk>(ref walk, ref value, keyOffset, ref writer);
                }
                else
                {
                    WriteItem<TKey, TValue, TKeyFormatter, TValueFormatter, TWalk>(ref walk, ref value, keyOffset, ref local);
                }
            }

            if (atCursor)
                cursor.Back(ref writer);
            else if (!RuntimeHelpers.IsReferenceOrContainsReferences<KeyValuePair<TKey, TValue>>())
                local.CopyTo(ref writer);
            if (left == 0 ? !Unsafe.IsNullRef(ref walk.TakeValue()) : patch < 0)
                NinoThrow.ModifiedDuringWrite();
            if (patch >= 0)
                writer.PatchInt32(patch, int.MaxValue - left);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WriteItem<TKey, TValue, TKeyFormatter, TValueFormatter, TWalk>(scoped ref TWalk walk,
            ref byte value, nint keyOffset, ref Writer writer)
            where TKeyFormatter : struct, INinoFormatter<TKey>
            where TValueFormatter : struct, INinoFormatter<TValue>
            where TWalk : struct, INinoNodeWalk
        {
            if (typeof(TKeyFormatter) == typeof(NoKeyFormatter))
            {
                NinoElements.WriteOne<TValue, TValueFormatter>(in Unsafe.As<byte, TValue>(ref value), ref writer);
                return;
            }

            default(TKeyFormatter).Serialize(Unsafe.As<byte, TKey>(ref walk.Key(ref value, keyOffset)), ref writer);
            default(TValueFormatter).Serialize(Unsafe.As<byte, TValue>(ref value), ref writer);
        }

#if NET8_0_OR_GREATER
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryKey<TKey, TKeyFormatter>(nint offset, out int key)
            where TKeyFormatter : struct, INinoFormatter<TKey>
        {
            key = NinoRun.NoKey;
            if (typeof(TKeyFormatter) == typeof(NoKeyFormatter))
                return true;
            key = NinoRuns.KeyOf<TKey, TKeyFormatter>();
            if (key == NinoRun.NoKey)
                return false;
            key += (int)offset << 8;
            return true;
        }
#endif
    }
}
