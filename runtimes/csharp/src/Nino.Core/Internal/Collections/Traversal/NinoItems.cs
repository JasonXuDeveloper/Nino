using System;
using System.CodeDom.Compiler;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core.CompilerServices;

namespace Nino.Core.Internal
{
    /// <summary>
    /// What a composite of items (a <c>KeyValuePair</c>, a value tuple of two to seven items, a dictionary's entry) does
    /// on a run, composed from its items at their offsets in it (-1: not known on this runtime, and the composite goes
    /// value by value), never by a rule of the composite's own (#355):
    /// <list type="bullet">
    /// <item>the cursor form: every item a string or an item the run kernels move beside one
    /// (<see cref="NinoCursor.Item{T,TFormatter}"/>), a string among them: the composite is the one chain of items every composite
    /// is (<see cref="NinoItemAt{TMember,TItem,TNext}"/>, a generated flat type's too), each item at its offset
    /// (<see cref="NinoOffset"/>, data: an accessor generic over the composite would be code shared over a class item),
    /// moved by the run kernels (<see cref="NinoStringRuns"/>), one call per run. Each item's bottom item is picked once
    /// per run by JIT-time constants (a string by its formatter's type, a slot's value, a value read as one), outside the
    /// loop: a pair in static methods (<see cref="Write{TA,TB,TFormatterA,TFormatterB}"/>), which code shared over a
    /// class inlines whole, a composite of three items or more through a plan of its items
    /// (<see cref="NinoItemPlan{T,TFormatter,TNext}"/> ... <see cref="NinoItemPlanEnd"/>, <see cref="Write{T,TFormatter,TNext}(NinoRun, NinoItemPlan{T,TFormatter,TNext}, ref Writer)"/>),
    /// one call per node and run where code is shared over a class: the one place items are picked twice;</item>
    /// <item>the run loop of a polymorphic item (<see cref="RunLoop{TA,TB,TFormatterA,TFormatterB}"/>): a composite of
    /// two items whose second is a polymorphic base's with a run loop, the first written by that loop as a key
    /// (<see cref="NinoRun.Key"/>); the one place an item is written apart from the other.</item>
    /// </list>
    /// Recycling is composed item by item through <see cref="NinoRecycler"/> by each composite.
    /// </summary>
    internal static class NinoItems
    {
        /// <summary>
        /// Whether pairs of the items are moved by the run kernels: one item a string, the other a string or a
        /// <see cref="NinoCursor.Item{T,TFormatter}"/> (pairs of raw values and blocks are blocks). A JIT-time
        /// constant, each item asked once on the path a constant takes: every inlinee counts against the budget of the
        /// generated body a dictionary's write is inlined into.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool Pair<TA, TB, TFormatterA, TFormatterB>()
            where TFormatterA : struct, INinoFormatter<TA>
            where TFormatterB : struct, INinoFormatter<TB> =>
            NinoCursor.FormatterItem<TFormatterA>()
                ? NinoCursor.Item<TB, TFormatterB>()
                : NinoCursor.FormatterItem<TFormatterB>() && NinoCursor.Item<TA, TFormatterA>();

        /// <summary><see cref="Pair{TA,TB,TFormatterA,TFormatterB}"/> of items whose offsets are known: a pair's
        /// <see cref="INinoFormatter.HasCursorRun"/>.</summary>
        public static bool Cursor<TA, TB, TFormatterA, TFormatterB>(int a, int b)
            where TFormatterA : struct, INinoFormatter<TA>
            where TFormatterB : struct, INinoFormatter<TB> =>
            Pair<TA, TB, TFormatterA, TFormatterB>() && a >= 0 && b >= 0;

        /// <summary>
        /// Writes the pairs of <paramref name="run"/> (not empty; the count is the caller's), <typeparamref name="TA"/>
        /// at <paramref name="a"/> bytes into each element and <typeparamref name="TB"/> at <paramref name="b"/>
        /// (<see cref="Pair{TA,TB,TFormatterA,TFormatterB}"/>): the chain of the two items, each picked here by JIT-time
        /// constants in static methods, which code shared over a class item inlines whole.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write<TA, TB, TFormatterA, TFormatterB>(scoped in NinoRun run, int a, int b, ref Writer writer)
            where TFormatterA : struct, INinoFormatter<TA>
            where TFormatterB : struct, INinoFormatter<TB>
        {
            if (NinoCursor.FormatterItem<TFormatterA>())
                WriteSecond<TFormatterA, TB, TFormatterB>(run, a, b, ref writer);
            else
                WriteSecond<NinoScalarCursor<TA, TFormatterA>, TB, TFormatterB>(run, a, b, ref writer);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WriteSecond<TItemA, TB, TFormatterB>(scoped in NinoRun run, int a, int b, ref Writer writer)
            where TItemA : struct, INinoItem
            where TFormatterB : struct, INinoFormatter<TB>
        {
            NinoRun items = run.Items(a);
            if (NinoCursor.FormatterItem<TFormatterB>())
                NinoStringRuns.Write(items, From<TItemA, TFormatterB>(b - a), ref writer);
            else
                NinoStringRuns.Write(items, From<TItemA, NinoScalarCursor<TB, TFormatterB>>(b - a), ref writer);
        }

        /// <summary>
        /// As <see cref="Write{TA,TB,TFormatterA,TFormatterB}"/>, into the <paramref name="available"/> bytes at
        /// <paramref name="destination"/> alone (<see cref="NinoStringRuns.WriteFree{TItem}"/>): the bytes left (low
        /// half) and the pairs left (high half, 0 when every one fit). For a top layer out of line that takes the free
        /// space and gives back the bytes written in registers, never a writer through memory (a dictionary's entries).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ulong WriteFree<TA, TB, TFormatterA, TFormatterB>(scoped in NinoRun run, int a, int b,
            ref byte destination, int available)
            where TFormatterA : struct, INinoFormatter<TA>
            where TFormatterB : struct, INinoFormatter<TB>
        {
            return NinoCursor.FormatterItem<TFormatterA>()
                ? FreeSecond<TFormatterA, TB, TFormatterB>(run, a, b, ref destination, available)
                : FreeSecond<NinoScalarCursor<TA, TFormatterA>, TB, TFormatterB>(
                    run, a, b, ref destination, available);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ulong FreeSecond<TItemA, TB, TFormatterB>(scoped in NinoRun run, int a, int b,
            ref byte destination, int available)
            where TItemA : struct, INinoItem
            where TFormatterB : struct, INinoFormatter<TB>
        {
            NinoRun items = run.Items(a);
            return NinoCursor.FormatterItem<TFormatterB>()
                ? NinoStringRuns.WriteFree(items, From<TItemA, TFormatterB>(b - a), ref destination, available)
                : NinoStringRuns.WriteFree(items, From<TItemA, NinoScalarCursor<TB, TFormatterB>>(b - a),
                    ref destination, available);
        }

        /// <summary>
        /// As <see cref="Write{TA,TB,TFormatterA,TFormatterB}"/>, the read: the pairs of <paramref name="run"/> from
        /// the data at <paramref name="data"/> (<paramref name="end"/> bytes), each handed to <paramref name="store"/>
        /// (in place, or a set's or a dictionary's adds); returns the bytes read.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int Read<TA, TB, TFormatterA, TFormatterB, TStore>(scoped in NinoRun run, int a, int b,
            ref byte data, int end, TStore store)
            where TFormatterA : struct, INinoFormatter<TA>
            where TFormatterB : struct, INinoFormatter<TB>
            where TStore : struct, INinoRunStore
        {
            return NinoCursor.FormatterItem<TFormatterA>()
                ? ReadSecond<TFormatterA, TB, TFormatterB, TStore>(run, a, b, ref data, end, store)
                : ReadSecond<NinoScalarCursor<TA, TFormatterA>, TB, TFormatterB, TStore>(
                    run, a, b, ref data, end, store);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int ReadSecond<TItemA, TB, TFormatterB, TStore>(scoped in NinoRun run, int a, int b, ref byte data,
            int end, TStore store)
            where TItemA : struct, INinoItem
            where TFormatterB : struct, INinoFormatter<TB>
            where TStore : struct, INinoRunStore
        {
            return NinoCursor.FormatterItem<TFormatterB>()
                ? ReadPair<TB, TItemA, TFormatterB, TStore>(run, a, b, ref data, end, store)
                : ReadPair<TB, TItemA, NinoScalarCursor<TB, TFormatterB>, TStore>(run, a, b, ref data, end, store);
        }

        /// <summary>
        /// The read of a pair's run, <typeparamref name="TItemA"/> at <paramref name="a"/> and
        /// <typeparamref name="TItemB"/> at <paramref name="b"/>: in place over the run rebased to the first item, as
        /// the write's (<see cref="WriteSecond{TItemA,TB,TFormatterB}"/>), one offset fewer in a register; into one
        /// slot handed to a store (<see cref="INinoRunStore.OneSlot"/>) at both offsets, the store taking the element
        /// as it is.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int ReadPair<TB, TItemA, TItemB, TStore>(scoped in NinoRun run, int a, int b, ref byte data, int end,
            TStore store)
            where TItemA : struct, INinoItem
            where TItemB : struct, INinoItem
            where TStore : struct, INinoRunStore
        {
            if (store.OneSlot)
            {
                if ((typeof(TItemA) == typeof(StringFormatter) || typeof(TItemA) == typeof(Utf8StringFormatter)) &&
                    (typeof(TItemB) == typeof(StringFormatter) || typeof(TItemB) == typeof(Utf8StringFormatter)))
                {
                    return ReadStringSlot<TItemA, TItemB, TStore>(run, ref data, end, store);
                }

                if (typeof(TItemA) == typeof(StringFormatter) || typeof(TItemA) == typeof(Utf8StringFormatter))
                {
                    var pair = default(NinoItemAt<NinoStringRuns.StringKey<TB>.KeyMember, TItemA,
                        NinoItemAt<NinoStringRuns.StringKey<TB>.ValueMember, TItemB>>);
                    return NinoStringRuns.Read(run, pair, ref data, end, store, default(NinoStringRuns.StringKey<TB>));
                }

                return NinoStringRuns.Read(run, Of<TItemA, TItemB>(a, b), ref data, end, store);
            }
            var items = run.Items(a);
            var pairItems = From<TItemA, TItemB>(b - a);
            return typeof(TStore) == typeof(NinoStringRuns.InPlace)
                ? NinoStringRuns.ReadInPlace(items, ref pairItems, ref data, end)
                : NinoStringRuns.Read(items, pairItems, ref data, end, store);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int ReadGuardedStrings(Dictionary<string, string> dictionary,
            int count, ref byte data, int end)
        {
            // The cursor loop uses its own typed scratch pair. This run only supplies the count.
            var run = new NinoRun(ref data, count, 0, NinoRun.NoKey, NinoRun.AllInUse);
            return ReadStringSlot<StringFormatter, StringFormatter, NinoStringRuns.GuardedPairAdds>(run,
                ref data, end, new NinoStringRuns.GuardedPairAdds(dictionary));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int ReadStringSlot<TItemA, TItemB, TStore>(scoped in NinoRun run, ref byte data, int end,
            TStore store)
            where TItemA : struct, INinoItem
            where TItemB : struct, INinoItem
            where TStore : struct, INinoRunStore
        {
            var pair = default(NinoItemAt<NinoStringRuns.StringPair.KeyMember, TItemA,
                NinoItemAt<NinoStringRuns.StringPair.ValueMember, TItemB>>);
            return NinoStringRuns.Read(run, pair, ref data, end, store, default(NinoStringRuns.StringPair));
        }

        /// <summary>The chain of a pair: <typeparamref name="TItemA"/> at <paramref name="a"/>, then
        /// <typeparamref name="TItemB"/> at <paramref name="b"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static NinoItemAt<NinoOffset, TItemA, NinoItemAt<NinoOffset, TItemB>> Of<TItemA, TItemB>(int a, int b)
            where TItemA : struct, INinoItem
            where TItemB : struct, INinoItem =>
            new(new NinoOffset(a), new(new NinoOffset(b)));

        /// <summary>The chain of a pair over a run rebased to its first item: <typeparamref name="TItemA"/> at the
        /// element's start, then <typeparamref name="TItemB"/> <paramref name="b"/> bytes from it.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static NinoItemFirst<TItemA, NinoItemAt<NinoOffset, TItemB>> From<TItemA, TItemB>(int b)
            where TItemA : struct, INinoItem
            where TItemB : struct, INinoItem =>
            new(new(new NinoOffset(b)));

        /// <summary>As <see cref="Read{TA,TB,TFormatterA,TFormatterB,TStore}"/>, each pair read in place.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int Read<TA, TB, TFormatterA, TFormatterB>(scoped in NinoRun run, int a, int b, ref byte data,
            int end)
            where TFormatterA : struct, INinoFormatter<TA>
            where TFormatterB : struct, INinoFormatter<TB> =>
            Read<TA, TB, TFormatterA, TFormatterB, NinoStringRuns.InPlace>(run, a, b, ref data, end, default);

        /// <summary>
        /// Writes the composites of <paramref name="run"/> (not empty; the count is the caller's), each the chain its
        /// <paramref name="plan"/> picks (<see cref="NinoItemPlan{T,TFormatter,TNext}"/>, its last item first):
        /// <see cref="INinoFormatter.WriteCursorRun"/> of a value tuple of three items or more.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write<T, TFormatter, TNext>(scoped in NinoRun run, NinoItemPlan<T, TFormatter, TNext> plan,
            ref Writer writer)
            where TFormatter : struct, INinoFormatter<T>
            where TNext : struct, INinoItemPlan =>
            plan.WriteLast(run, ref writer);

        /// <summary>As <see cref="Write{T,TFormatter,TNext}(NinoRun, NinoItemPlan{T,TFormatter,TNext}, ref Writer)"/>, the read in place: <see cref="INinoFormatter.ReadCursorRun"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int Read<T, TFormatter, TNext>(scoped in NinoRun run, NinoItemPlan<T, TFormatter, TNext> plan,
            ref byte data, int end)
            where TFormatter : struct, INinoFormatter<T>
            where TNext : struct, INinoItemPlan =>
            plan.ReadLast(run, ref data, end);

        /// <summary>
        /// Whether a run of composites of two items is written in one loop (<see cref="INinoFormatter.HasRunLoop"/>):
        /// the second item supports a keyed run loop, and the first is written by that loop
        /// (<see cref="NinoRuns.KeyOf{TKey,TKeyFormatter}"/>). A JIT-time constant where the offsets are.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool RunLoop<TA, TB, TFormatterA, TFormatterB>(int a, int b)
            where TFormatterA : struct, INinoFormatter<TA>
            where TFormatterB : struct, INinoFormatter<TB> =>
            !typeof(TB).IsValueType && NinoKind<TFormatterB>.KeyedRuns &&
            NinoRuns.KeyOf<TA, TFormatterA>() != NinoRun.NoKey && a >= 0 && b >= 0;

        /// <summary>
        /// Writes a run of composites of two items (<see cref="RunLoop{TA,TB,TFormatterA,TFormatterB}"/>; the count is
        /// the caller's): the second item's loop over the run of the second items (<see cref="NinoRun.Items"/>),
        /// each written after its first.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteRun<TA, TB, TFormatterA, TFormatterB>(NinoRun run, int a, int b, ref Writer writer)
            where TFormatterA : struct, INinoFormatter<TA>
            where TFormatterB : struct, INinoFormatter<TB> =>
            default(TFormatterB).WriteRun(run.Items(b, NinoRuns.KeyOf<TA, TFormatterA>() + ((a - b) << 8)), ref writer);

        /// <summary>Whether a pair needs the reader or writer while composing its two items.</summary>
        internal static class Mixed<TA, TB, TFormatterA, TFormatterB>
            where TFormatterA : struct, INinoFormatter<TA>
            where TFormatterB : struct, INinoFormatter<TB>
        {
            public static readonly bool Supported = !Pair<TA, TB, TFormatterA, TFormatterB>() &&
                (NinoKind<TFormatterA>.Flat || NinoKind<TFormatterB>.Flat ||
                 !typeof(TA).IsValueType && (NinoKind<TFormatterA>.ReadRuns || NinoKind<TFormatterA>.Runs) ||
                 Nullable.GetUnderlyingType(typeof(TA)) != null || Nullable.GetUnderlyingType(typeof(TB)) != null);

            public static readonly bool InlineSealedValue =
                NinoKind<TFormatterB>.SealedRunItem && NinoCursor.Item<TA, TFormatterA>();
        }

        /// <summary>Writes pairs in wire order with each formatter bound once for the run.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void WriteMixed<TA, TB, TFormatterA, TFormatterB, TOffsets>(in NinoRun run, ref Writer writer)
            where TFormatterA : struct, INinoFormatter<TA>
            where TFormatterB : struct, INinoFormatter<TB>
            where TOffsets : struct, INinoPairOffsets
        {
            int first = default(TOffsets).First, second = default(TOffsets).Second;
            if (!RuntimeHelpers.IsReferenceOrContainsReferences<TA>() &&
                !RuntimeHelpers.IsReferenceOrContainsReferences<TB>() &&
                NinoCursor.Item<TA, TFormatterA>() && NinoCursor.Item<TB, TFormatterB>())
            {
                Write<TA, TB, TFormatterA, TFormatterB>(run, first, second, ref writer);
                return;
            }

            int valueOffset = second - first;
            if (Mixed<TA, TB, TFormatterA, TFormatterB>.InlineSealedValue && writer.Depth < NinoDepth.Inline)
            {
                var items = run.Items(first);
                if (NinoCursor.FormatterItem<TFormatterA>())
                    NinoStringRuns.Write(items, From<TFormatterA, TFormatterB>(valueOffset), ref writer);
                else
                    NinoStringRuns.Write(items, From<NinoScalarCursor<TA, TFormatterA>, TFormatterB>(valueOffset),
                        ref writer);
                return;
            }

            nint stride = run.Stride;
            ref byte key = ref Unsafe.Add(ref run.First, first);
            if (run.InUse == NinoRun.AllInUse)
                WriteMixedValues<TA, TB, TFormatterA, TFormatterB, Dense>(ref key, run.Count, stride, valueOffset,
                    NinoRun.AllInUse, ref writer);
            else
                WriteMixedValues<TA, TB, TFormatterA, TFormatterB, Sparse>(ref key, run.Count, stride, valueOffset,
                    NinoRun.Rebase(run.InUse, first), ref writer);
        }

        private struct Dense { }
        private struct Sparse { }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteMixedValues<TA, TB, TFormatterA, TFormatterB, TStorage>(scoped ref byte key,
            int count, nint stride, nint valueOffset, int inUse, ref Writer writer)
            where TFormatterA : struct, INinoFormatter<TA>
            where TFormatterB : struct, INinoFormatter<TB>
            where TStorage : struct
        {
            ref byte limit = ref Unsafe.Add(ref key, stride * count);
            for (; !Unsafe.AreSame(ref key, ref limit); key = ref Unsafe.Add(ref key, stride))
            {
                if (typeof(TStorage) == typeof(Sparse) && NinoRun.Skips(ref key, inUse))
                    continue;

                default(TFormatterA).Serialize(Unsafe.As<byte, TA>(ref key), ref writer);
                if (RawFormatter.Is<TB, TFormatterB>())
                {
                    int size = Unsafe.SizeOf<TB>();
                    // Retain the free-byte count across the raw write so advancing cannot reload it.
                    ref byte destination = ref writer.FreeSpace(out int available);
                    if ((uint)available < (uint)size)
                    {
                        writer.UnsafeGrowAt(ref destination, available, size);
                        destination = ref writer.FreeSpace(out available);
                    }
                    NinoBlocks.WriteItem<TB, TFormatterB>(
                        in Unsafe.As<byte, TB>(ref Unsafe.Add(ref key, valueOffset)), ref destination);
                    writer.UnsafeSetCursor(ref Unsafe.Add(ref destination, size), available - size);
                }
                else
                    default(TFormatterB).Serialize(Unsafe.As<byte, TB>(ref Unsafe.Add(ref key, valueOffset)),
                        ref writer);
            }
        }

        internal readonly struct OwnedReader { }
        internal readonly struct BorrowedReader { }

        /// <summary>Reads pairs directly into fresh or guarded entries in wire order.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void ReadMixed<TA, TB, TFormatterA, TFormatterB, TOwnership>(in NinoRun run, int a, int b,
            ref Reader reader)
            where TFormatterA : struct, INinoFormatter<TA>
            where TFormatterB : struct, INinoFormatter<TB>
            where TOwnership : struct
        {
            bool ownsReader = typeof(TOwnership) == typeof(OwnedReader);
            if (Mixed<TA, TB, TFormatterA, TFormatterB>.InlineSealedValue && reader.Depth < NinoDepth.Inline)
            {
                // Fresh pairs hold no object that a null value could leave for the recycler.
                var items = run.Items(a);
                int read = NinoCursor.FormatterItem<TFormatterA>()
                    ? NinoStringRuns.Read(items, From<TFormatterA, TFormatterB>(b - a), ref reader.Peek(),
                        reader.Remaining, default(NinoStringRuns.InPlace))
                    : NinoStringRuns.Read(items, From<NinoScalarCursor<TA, TFormatterA>, TFormatterB>(b - a),
                        ref reader.Peek(), reader.Remaining, default(NinoStringRuns.InPlace));
                reader.UnsafeAdvance(read);
                return;
            }

            // The raw and nullable-slot formatters only advance the cursor. Do not keep the context live in their loop.
            bool cursorOnly = !RuntimeHelpers.IsReferenceOrContainsReferences<TA>() &&
                !RuntimeHelpers.IsReferenceOrContainsReferences<TB>() &&
                (NinoKind<TA, TFormatterA>.Kind is NinoElementKind.Raw or NinoElementKind.Slot) &&
                (NinoKind<TB, TFormatterB>.Kind is NinoElementKind.Raw or NinoElementKind.Slot);
            if (cursorOnly && NinoCursor.Item<TA, TFormatterA>() && NinoCursor.Item<TB, TFormatterB>())
            {
                reader.UnsafeAdvance(Read<TA, TB, TFormatterA, TFormatterB, NinoStringRuns.InPlace>(
                    in run, a, b, ref reader.Peek(), reader.Remaining, default));
                return;
            }

            // The table fill already owns a reader that it discards on failure.
            if (ownsReader && !cursorOnly)
            {
                ReadMixedItems<TA, TB, TFormatterA, TFormatterB>(in run, a, b, ref reader);
                return;
            }

            Reader local = default;
            if (cursorOnly)
                reader.CopyCursorTo(ref local);
            else
                reader.CopyTo(ref local);
            ReadMixedItems<TA, TB, TFormatterA, TFormatterB>(in run, a, b, ref local);
            if (cursorOnly)
                local.CopyCursorTo(ref reader);
            else
                local.CopyTo(ref reader);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ReadMixedItems<TA, TB, TFormatterA, TFormatterB>(in NinoRun run, int a, int b,
            ref Reader reader)
            where TFormatterA : struct, INinoFormatter<TA>
            where TFormatterB : struct, INinoFormatter<TB>
        {
            int stride = run.Stride;
            int valueOffset = b - a;
            ref byte key = ref Unsafe.Add(ref run.First, a);
            for (int left = run.Count; left > 0; left--, key = ref Unsafe.Add(ref key, stride))
            {
                default(TFormatterA).Deserialize(ref reader, ref Unsafe.As<byte, TA>(ref key));
                default(TFormatterB).Deserialize(ref reader, ref Unsafe.As<byte, TB>(ref Unsafe.Add(ref key, valueOffset)));
            }
        }

        private const int SealedMapChunkCount = 16; // 256 bytes on a 64-bit runtime.

#if NET8_0_OR_GREATER
        [InlineArray(SealedMapChunkCount)]
        private struct SealedMapChunk<TValue>
        {
            private NinoStringRuns.StringKey<TValue> _first;
        }
#endif

        // Bind the concrete string formatter before entering a run shared over the value's class.
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void ReadSealedMap<TValue, TKeyFormatter, TValueFormatter>(
            Dictionary<string, TValue> dictionary, int length, ref Reader reader)
            where TKeyFormatter : struct, INinoFormatter<string>
            where TValueFormatter : struct, INinoFormatter<TValue>
        {
#if NET8_0_OR_GREATER
            SealedMapChunk<TValue> buffer = default;
            Span<NinoStringRuns.StringKey<TValue>> entries = buffer;
#else
            var buffer = NinoGather<NinoStringRuns.StringKey<TValue>>.Take();
            var entries = buffer.Span.Slice(0, SealedMapChunkCount);
#endif
            var target = new GuardedMapTarget<TValue>(dictionary);
            NinoGather.Read<NinoStringRuns.StringKey<TValue>, SealedMapPair<TValue, TKeyFormatter, TValueFormatter>,
                GuardedMapTarget<TValue>>(ref target, length, ref reader, entries, overwrites: true);
#if !NET8_0_OR_GREATER
            NinoGather<NinoStringRuns.StringKey<TValue>>.Return(buffer, Math.Min(length, entries.Length));
#endif
        }

        private readonly struct GuardedMapTarget<TValue> : INinoGatherTarget<NinoStringRuns.StringKey<TValue>>
        {
            private readonly NinoStringRuns.GuardedKeyAdds<TValue> _store;

            public GuardedMapTarget(Dictionary<string, TValue> dictionary) => _store = new(dictionary);

            [MethodImpl(MethodImplOptions.NoInlining)]
            public void Add(Span<NinoStringRuns.StringKey<TValue>> chunk)
            {
                ref var pair = ref MemoryMarshal.GetReference(chunk);
                ref var end = ref Unsafe.Add(ref pair, chunk.Length);
                for (; !Unsafe.AreSame(ref pair, ref end); pair = ref Unsafe.Add(ref pair, 1))
                    _store.Stored(ref Unsafe.As<NinoStringRuns.StringKey<TValue>, byte>(ref pair));
            }
        }

        private readonly struct SealedMapPair<TValue, TKeyFormatter, TValueFormatter> :
            INinoFormatter<NinoStringRuns.StringKey<TValue>>
            where TKeyFormatter : struct, INinoFormatter<string>
            where TValueFormatter : struct, INinoFormatter<TValue>
        {
            bool INinoFormatter.HasReadRun => true;

            public void Serialize(NinoStringRuns.StringKey<TValue> value, ref Writer writer) =>
                throw new NotSupportedException();

            public void Deserialize(ref Reader reader, ref NinoStringRuns.StringKey<TValue> value)
            {
                value = default;
                default(TKeyFormatter).Deserialize(ref reader, ref value.Key);
                default(TValueFormatter).Deserialize(ref reader, ref value.Value);
            }

            public void ReadRun(in NinoRun run, ref Reader reader)
            {
                ref var first = ref Unsafe.As<byte, NinoStringRuns.StringKey<TValue>>(ref run.First);
                ref byte key = ref Unsafe.As<string, byte>(ref first.Key);
                int keyOffset = (int)Unsafe.ByteOffset(ref run.First, ref key);
                int valueOffset = (int)Unsafe.ByteOffset(ref key, ref Unsafe.As<TValue, byte>(ref first.Value));
                var keys = run.Items(keyOffset);
                reader.UnsafeAdvance(NinoStringRuns.ReadDense<NinoStringRuns.StringKey<TValue>,
                    NinoItemFirst<TKeyFormatter, NinoItemAt<NinoOffset, TValueFormatter>>>(
                    in keys, From<TKeyFormatter, TValueFormatter>(valueOffset), ref reader.Peek(), reader.Remaining, fresh: true));
            }
        }

        /// <summary>The first item can be decoded together with the second item's type id.</summary>
        internal static class KeyedRead<TA, TFormatterA, TFormatterB>
            where TFormatterA : struct, INinoFormatter<TA>
            where TFormatterB : struct, INinoFormatter
        {
            public static readonly bool Supported = BitConverter.IsLittleEndian &&
                RawFormatter.Is<TA, TFormatterA>() && Unsafe.SizeOf<TA>() == sizeof(int) &&
                NinoLayout<TA>.CopiesAsIs && NinoKind<TFormatterB>.ReadRuns &&
                typeof(TFormatterB).GetCustomAttribute<GeneratedCodeAttribute>(inherit: false) is
                    { Tool: "Nino.Generator.KeyedReadRun", Version: "1" };
        }

        /// <summary>Reads a dense run of pairs through the value's keyed polymorphic loop.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ReadKeyedRun<TFormatterB>(in NinoRun run, int key, int value, ref Reader reader)
            where TFormatterB : struct, INinoFormatter
        {
            var values = run.Items(value, NinoRun.KeyAt(key - value, sizeof(int)));
            default(TFormatterB).ReadRun(in values, ref reader);
        }
    }

    internal interface INinoPairOffsets
    {
        int First { get; }
        int Second { get; }
    }

    /// <summary>
    /// The rest of a composite's plan (<see cref="NinoItems"/>): the items before <c>tail</c> in wire order, each wrapping
    /// the chain after it, the composite's chain handed to the run kernels at the plan's end.
    /// </summary>
    internal interface INinoItemPlan
    {
        /// <summary>Writes the run, each element this plan's items then <paramref name="tail"/>.</summary>
        void Write<TTail>(scoped in NinoRun run, TTail tail, ref Writer writer) where TTail : struct, INinoItem;

        /// <summary>Reads the run in place, each element this plan's items then <paramref name="tail"/>; returns the
        /// bytes read. Not generic over a store: a second type parameter of a node's method cost an instantiating stub
        /// per node over a class item (asm.py, List&lt;(string, int, string)&gt;).</summary>
        int Read<TTail>(scoped in NinoRun run, TTail tail, ref byte data, int end) where TTail : struct, INinoItem;
    }

    /// <summary>
    /// The end of a plan: the chain composed, the run moved by the run kernels. Not generic, so code shared over a class
    /// calls it directly and inlines it.
    /// </summary>
    internal readonly struct NinoItemPlanEnd : INinoItemPlan
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Write<TTail>(scoped in NinoRun run, TTail tail, ref Writer writer) where TTail : struct, INinoItem =>
            NinoStringRuns.Write(run, tail, ref writer);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Read<TTail>(scoped in NinoRun run, TTail tail, ref byte data, int end)
            where TTail : struct, INinoItem =>
            NinoStringRuns.Read(run, tail, ref data, end, default(NinoStringRuns.InPlace));
    }

    /// <summary>
    /// An item of a plan (<see cref="NinoItems"/>), declared from the composite's last item to its first (that one starts the chain, <see cref="WriteLast"/>):
    /// <typeparamref name="T"/> through <typeparamref name="TFormatter"/> at its offset, its bottom item picked in its
    /// own methods and put in front of the chain it is given, then <typeparamref name="TNext"/>, the items before it.
    /// </summary>
    internal readonly struct NinoItemPlan<T, TFormatter, TNext> : INinoItemPlan
        where TFormatter : struct, INinoFormatter<T>
        where TNext : struct, INinoItemPlan
    {
        private readonly int _at;
        private readonly TNext _next;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NinoItemPlan(int at, TNext next)
        {
            _at = at;
            _next = next;
        }

        // The pick written out here, as Write's of a pair: in a node over a class item (code shared over it) a call to a
        // static generic method instantiated over that item takes a lookup and is never inlined, which cost a second
        // call per node and run (asm.py: List<(string, int, string)>'s first node 225 to 371 bytes, an instantiating
        // stub).
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Write<TTail>(scoped in NinoRun run, TTail tail, ref Writer writer) where TTail : struct, INinoItem
        {
            var at = new NinoOffset(_at);
            if (NinoCursor.FormatterItem<TFormatter>())
                _next.Write(run, new NinoItemAt<NinoOffset, TFormatter, TTail>(at, tail), ref writer);
            else
                _next.Write(run, new NinoItemAt<NinoOffset, NinoScalarCursor<T, TFormatter>, TTail>(at, tail),
                    ref writer);
        }

        /// <summary>The composite's last item (the plan's first node): the chain's last item, which has no next.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void WriteLast(scoped in NinoRun run, ref Writer writer)
        {
            var at = new NinoOffset(_at);
            if (NinoCursor.FormatterItem<TFormatter>())
                _next.Write(run, new NinoItemAt<NinoOffset, TFormatter>(at), ref writer);
            else
                _next.Write(run, new NinoItemAt<NinoOffset, NinoScalarCursor<T, TFormatter>>(at), ref writer);
        }

        /// <summary>As <see cref="WriteLast"/>, the read in place.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int ReadLast(scoped in NinoRun run, ref byte data, int end)
        {
            var at = new NinoOffset(_at);
            return NinoCursor.FormatterItem<TFormatter>()
                ? _next.Read(run, new NinoItemAt<NinoOffset, TFormatter>(at), ref data, end)
                : _next.Read(run, new NinoItemAt<NinoOffset, NinoScalarCursor<T, TFormatter>>(at), ref data, end);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Read<TTail>(scoped in NinoRun run, TTail tail, ref byte data, int end)
            where TTail : struct, INinoItem
        {
            var at = new NinoOffset(_at);
            return NinoCursor.FormatterItem<TFormatter>()
                ? _next.Read(run, new NinoItemAt<NinoOffset, TFormatter, TTail>(at, tail), ref data, end)
                : _next.Read(run, new NinoItemAt<NinoOffset, NinoScalarCursor<T, TFormatter>, TTail>(at, tail),
                    ref data, end);
        }
    }
}
