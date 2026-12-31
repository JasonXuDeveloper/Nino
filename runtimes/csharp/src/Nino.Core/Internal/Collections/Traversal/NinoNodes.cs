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
    /// (<see cref="INinoFixedItem"/>), else at the writer's cursor or through its formatter. Not gathered first: a
    /// reference stored in a chunk costs a write barrier and its clearing (100 small classes in a <c>LinkedList</c>: 1,057
    /// cycles through the gather's chunk, 413 so), a value that is copied and then converted waits for its own store (100
    /// <c>long</c> of an <c>ImmutableDictionary</c>: 666 cycles through a local, 484 so), and the wait for the next node
    /// overlaps the write of this one.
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

        /// <summary>Writes the count (<paramref name="count"/>, or for -1 as many as the walk gives, patched after
        /// them) and the elements. Throws where the walk gives another count.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write<T, TFormatter, TWalk>(TWalk walk, int count, ref Writer writer)
            where TFormatter : struct, INinoFormatter<T>
            where TWalk : struct, INinoNodeWalk
        {
            if (!RuntimeHelpers.IsReferenceOrContainsReferences<T>() && default(NinoFixedItem<T, TFormatter>).Size > 0)
                WriteFixed<NinoFixedItem<T, TFormatter>, TWalk>(walk, count, 0, ref writer);
            else if (TakesRows<T, TFormatter>(count))
                WriteRows<NoKey, T, T, TFormatter, TWalk>(walk, count, 0, ref writer);
            else if (AtCursor<NoKey, T, NoKeyFormatter, TFormatter>())
                WriteAtCursor<NoKey, T, NoKeyFormatter, TFormatter, TWalk>(walk, count, 0, ref writer);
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
            else if (AtCursor<TKey, TValue, TKeyFormatter, TValueFormatter>())
                WriteAtCursor<TKey, TValue, TKeyFormatter, TValueFormatter, TWalk>(walk, count, keyOffset, ref writer);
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
                int patch = NinoRuns.WriteLengthOrReserve(count, ref writer);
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
                if (!walk.TryTake(out object node))
                    return false;
                walked[i] = Unsafe.As<byte, T>(ref walk.Value(node));
            }

            return !walk.TryTake(out _) && ObjectTypes.MatchesOrder(items, walked, byReference);
        }

        /// <summary>Each element at its place: into one reservation, or, for a count only the walk knows, into the
        /// writer's free space, as many as it holds at a time (<see cref="NinoGather.InPlaceFewest"/>). One loop for both,
        /// and not in a method of its own: the item's write is generic over the walk, and .NET 8 inlines no method that
        /// calls a generic interface method. It left that loop a call with the walk in memory (1,000 pairs of two
        /// <c>int</c>s of a <c>ConcurrentDictionary</c>: 5,162 cycles, 2,178 so).</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteFixed<TItem, TWalk>(TWalk walk, int count, nint keyOffset, ref Writer writer)
            where TItem : struct, INinoFixedItem
            where TWalk : struct, INinoNodeWalk
        {
            int size = default(TItem).Size;
            int patch = count < 0 ? NinoRuns.WriteLengthOrReserve(-1, ref writer) : -1;
            long total = 0;
            int left;
            do
            {
                int room = count, lead;
                scoped ref byte first = ref Unsafe.NullRef<byte>();
                if (count >= 0)
                {
                    lead = default(TItem).Lead(count);
                    first = ref NinoGather.Reserve(count, size, lead, ref writer);
                }
                else
                {
                    int unit = size + default(TItem).Lead(1);
                    int most = Math.Max(NinoGather.ChunkBytes / size, NinoGather.InPlaceFewest);
                    first = ref writer.FreeSpace(out int available);
                    room = Math.Min(available / unit, most);
                    if (room < NinoGather.InPlaceFewest)
                    {
                        room = most;
                        first = ref writer.Ensure(room * unit);
                    }

                    lead = default(TItem).Lead(room);
                }

                ref byte at = ref Unsafe.Add(ref first, lead);
                for (left = room; left != 0; left--)
                {
                    if (!walk.TryTake(out object node))
                        break;
                    default(TItem).Write(ref walk, node, keyOffset, ref at);
                    at = ref Unsafe.Add(ref at, default(TItem).Size);
                }

                default(TItem).Settle(ref first, lead, room - left);
                if (count >= 0)
                {
                    if (left != 0 || walk.TryTake(out _))
                        NinoThrow.ModifiedDuringWrite();
                    return;
                }

                writer.Commit((room - left) * size);
                if ((total += room - left) > int.MaxValue)
                    NinoThrow.TooLarge();
            } while (left == 0);

            writer.PatchInt32(patch, (int)total);
        }

        /// <summary>Starts a loop that counts <paramref name="left"/> down: writes a known count and returns -1, or returns
        /// the place of one only the walk knows. Whether it was known is asked of that place alone: each local a loop
        /// keeps takes a register from it.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int Begin(int count, out int left, ref Writer writer)
        {
            int patch = NinoRuns.WriteLengthOrReserve(count, ref writer);
            left = count;
            if (patch >= 0)
                left = int.MaxValue;
            return patch;
        }

        /// <summary>Throws where the walk gave another count than the one written, and writes the one only it knew.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void End<TWalk>(scoped ref TWalk walk, int left, int patch, ref Writer writer)
            where TWalk : struct, INinoNodeWalk
        {
            if (left == 0 ? walk.TryTake(out _) : patch < 0)
                NinoThrow.ModifiedDuringWrite();
            if (patch >= 0)
                writer.PatchInt32(patch, int.MaxValue - left);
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
            int patch = Begin(count, out int left, ref writer);
            Row<TItem> row;
            var slots = (Row<TItem>.Slot*)&row;
            int filled;
            do
            {
                int most = Math.Min(left, Row<TItem>.Length);
                for (filled = 0; filled < most; filled++)
                {
                    if (!walk.TryTake(out object node))
                        break;
                    if (typeof(TKey) == typeof(NoKey))
                        slots[filled].Value = Unsafe.As<byte, TItem>(ref walk.Value(node));
                    else
                        ((Row<KeyValuePair<TKey, TValue>>.Slot*)slots)[filled].Value = new KeyValuePair<TKey, TValue>(
                            Unsafe.As<byte, TKey>(ref walk.Key(node, keyOffset)),
                            Unsafe.As<byte, TValue>(ref walk.Value(node)));
                }

                if (filled != 0)
                    NinoRuns.Write<TItem, TItemFormatter>(ref slots->Value, filled, ref writer);
                left -= filled;
            } while (filled == Row<TItem>.Length);

            End(ref walk, left, patch, ref writer);
        }

        /// <summary>Whether <see cref="WriteItems{TKeyItem,TValueItem,TWalk}"/> takes the elements: strings, and values
        /// without references (<see cref="NinoCursor.Writes{T,TFormatter}"/>). A JIT-time constant. A slot that is an
        /// element has another form than a slot in a pair.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool AtCursor<TKey, TValue, TKeyFormatter, TValueFormatter>()
            where TKeyFormatter : struct, INinoFormatter<TKey>
            where TValueFormatter : struct, INinoFormatter<TValue> =>
            NinoCursor.Writes<TValue, TValueFormatter>() &&
            (typeof(TKeyFormatter) != typeof(NoKeyFormatter)
                ? NinoCursor.Writes<TKey, TKeyFormatter>()
                : NinoKind.Of<TValue, TValueFormatter>() != NinoElementKind.Slot);

        /// <summary>
        /// <see cref="WriteItems{TKeyItem,TValueItem,TWalk}"/>, the value's item and then the key's picked here, outside its
        /// loop, so that no class is among its type arguments: in code shared over one, .NET 8 looked two calls an element
        /// up and made them through a pointer, the cursor in memory (1,000 pairs of an <c>int</c> and a string of a
        /// <c>ConcurrentDictionary</c>: 16,100 cycles, 6,840 so). A raw value's item by its own name: what
        /// <see cref="NinoScalarCursor{T,TFormatter}"/> calls for the other kinds takes the cursor's address, and though the
        /// JIT drops those calls later, the loop kept the cursor in memory (8,590 cycles, 5,900 so).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WriteAtCursor<TKey, TValue, TKeyFormatter, TValueFormatter, TWalk>(TWalk walk, int count,
            nint keyOffset, ref Writer writer)
            where TKeyFormatter : struct, INinoFormatter<TKey>
            where TValueFormatter : struct, INinoFormatter<TValue>
            where TWalk : struct, INinoNodeWalk
        {
            if (!typeof(TValue).IsValueType || NinoCursor.FormatterItem<TValue, TValueFormatter>())
                WriteAtCursor<TKey, TKeyFormatter, TValueFormatter, TWalk>(walk, count, keyOffset, ref writer);
            else if (NinoKind.Of<TValue, TValueFormatter>() == NinoElementKind.Raw && typeof(TValue) != typeof(bool))
                WriteAtCursor<TKey, TKeyFormatter, NinoStructItem<TValue>, TWalk>(walk, count, keyOffset, ref writer);
            else
                WriteAtCursor<TKey, TKeyFormatter, NinoScalarCursor<TValue, TValueFormatter>, TWalk>(walk, count,
                    keyOffset, ref writer);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WriteAtCursor<TKey, TKeyFormatter, TValueItem, TWalk>(TWalk walk, int count, nint keyOffset,
            ref Writer writer)
            where TKeyFormatter : struct, INinoFormatter<TKey>
            where TValueItem : struct, INinoWriteItem
            where TWalk : struct, INinoNodeWalk
        {
            if (typeof(TKeyFormatter) == typeof(NoKeyFormatter) || !typeof(TKey).IsValueType ||
                NinoCursor.FormatterItem<TKey, TKeyFormatter>())
                WriteItems<TKeyFormatter, TValueItem, TWalk>(walk, count, keyOffset, ref writer);
            else if (NinoKind.Of<TKey, TKeyFormatter>() == NinoElementKind.Raw && typeof(TKey) != typeof(bool))
                WriteItems<NinoStructItem<TKey>, TValueItem, TWalk>(walk, count, keyOffset, ref writer);
            else
                WriteItems<NinoScalarCursor<TKey, TKeyFormatter>, TValueItem, TWalk>(walk, count, keyOffset, ref writer);
        }

        /// <summary>
        /// Each key and value from where it lies at the writer's cursor, as <see cref="NinoItemRuns"/> writes the items of
        /// a run: one check of the room for the element, its items at their places, one step (100 strings of a
        /// <c>LinkedList</c>: 656 cycles for 709 through their formatter).
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteItems<TKeyItem, TValueItem, TWalk>(TWalk walk, int count, nint keyOffset,
            ref Writer writer)
            where TKeyItem : struct, INinoWriteItem
            where TValueItem : struct, INinoWriteItem
            where TWalk : struct, INinoNodeWalk
        {
            int patch = Begin(count, out int left, ref writer);
            bool keyed = typeof(TKeyItem) != typeof(NoKeyFormatter);
            var cursor = new NinoWriteCursor(ref writer);
            for (; left != 0; left--)
            {
                if (!walk.TryTake(out object node))
                    break;
                int space = (keyed ? default(TKeyItem).WriteSpace : 0) + default(TValueItem).WriteSpace;
                cursor.Room(space, ref writer);
                int at = 0;
                if (keyed)
                    at = default(TKeyItem).UnsafeWrite(ref walk.Key(node, keyOffset), ref cursor, at, space, 0,
                        ref writer);
                at = default(TValueItem).UnsafeWrite(ref walk.Value(node), ref cursor, at, space, 0, ref writer);
#if NET8_0_OR_GREATER
                // As in NinoItemRuns.WriteItemsInline: NinoWriteCursor.Advance around the item's call kept the cursor in
                // memory (with a check and a step for each item, 1,000 pairs of an int and a string of a
                // ConcurrentDictionary: 11,280 cycles, 5,900 so).
                cursor.Cur = ref Unsafe.Add(ref cursor.Cur, (nuint)(uint)at);
                cursor.Avail -= at;
#else
                cursor.Advance(at);
#endif
            }

            cursor.Back(ref writer);
            End(ref walk, left, patch, ref writer);
        }

        /// <summary>
        /// Each key and value from where it lies, each through its own formatter, which writes the bytes of their pair:
        /// over a class, code for a <c>KeyValuePair</c> is shared and looks its types up. Not at the cursor: a class's
        /// formatter would need it given back around each call (100 small classes: 491 cycles for 423).
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteEach<TKey, TValue, TKeyFormatter, TValueFormatter, TWalk>(TWalk walk, int count,
            nint keyOffset, ref Writer writer)
            where TKeyFormatter : struct, INinoFormatter<TKey>
            where TValueFormatter : struct, INinoFormatter<TValue>
            where TWalk : struct, INinoNodeWalk
        {
            int patch = Begin(count, out int left, ref writer);
            // A copy of the writer stays in registers only where the formatters are inlined whole, as those of values are
            // (100 (int, int?) of a LinkedList: 499 cycles through the caller's writer, 425 so); others take its address,
            // and the copy costs its two moves (4 small classes: 55 for 39).
            Writer local = default;
            if (!RuntimeHelpers.IsReferenceOrContainsReferences<KeyValuePair<TKey, TValue>>())
                writer.CopyTo(ref local);
            for (; left != 0; left--)
            {
                if (!walk.TryTake(out object node))
                    break;
                if (RuntimeHelpers.IsReferenceOrContainsReferences<KeyValuePair<TKey, TValue>>())
                    WriteItem<TKey, TValue, TKeyFormatter, TValueFormatter, TWalk>(ref walk, node, keyOffset, ref writer);
                else
                    WriteItem<TKey, TValue, TKeyFormatter, TValueFormatter, TWalk>(ref walk, node, keyOffset, ref local);
            }

            if (!RuntimeHelpers.IsReferenceOrContainsReferences<KeyValuePair<TKey, TValue>>())
                local.ReturnTo(ref writer);
            End(ref walk, left, patch, ref writer);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WriteItem<TKey, TValue, TKeyFormatter, TValueFormatter, TWalk>(scoped ref TWalk walk,
            object node, nint keyOffset, ref Writer writer)
            where TKeyFormatter : struct, INinoFormatter<TKey>
            where TValueFormatter : struct, INinoFormatter<TValue>
            where TWalk : struct, INinoNodeWalk
        {
            if (typeof(TKeyFormatter) == typeof(NoKeyFormatter))
            {
                NinoElements.WriteOne<TValue, TValueFormatter>(in Unsafe.As<byte, TValue>(ref walk.Value(node)), ref writer);
                return;
            }

            default(TKeyFormatter).Serialize(Unsafe.As<byte, TKey>(ref walk.Key(node, keyOffset)), ref writer);
            default(TValueFormatter).Serialize(Unsafe.As<byte, TValue>(ref walk.Value(node)), ref writer);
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
