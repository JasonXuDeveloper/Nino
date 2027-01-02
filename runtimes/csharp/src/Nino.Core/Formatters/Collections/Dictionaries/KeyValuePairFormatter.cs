using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Nino.Core.CompilerServices;
using Nino.Core.Internal;

namespace Nino.Core
{
    /// <summary>
    /// <c>KeyValuePair&lt;TKey, TValue&gt;</c>: key, then value. A block where both items are raw or blocks
    /// (<see cref="NinoBlocks.ItemSize{TItem, TFormatter}"/>), as a value tuple of them.
    /// </summary>
    [NinoFormatterTraits(FormatterTraits.Flat | FormatterTraits.PreservesReadContext, argumentCount: 4,
        last: FormatterTraits.Raw, previous: FormatterTraits.Raw)]
    [NinoFormatterTraits(FormatterTraits.PreservesReadContext, argumentCount: 4,
        last: FormatterTraits.Raw | FormatterTraits.PreservesReadContext,
        previous: FormatterTraits.Raw | FormatterTraits.PreservesReadContext)]
    public struct KeyValuePairFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>
        : INinoFormatter<KeyValuePair<TKey, TValue>>
        where TKeyFormatter : struct, INinoFormatter<TKey>
        where TValueFormatter : struct, INinoFormatter<TValue>
    {
        // The items' wire bytes (-1: of no fixed size), and the pair's: their sum, or -1.
        private static readonly int KeySize = NinoItemPlan<TKey, TKeyFormatter>.FixedSize;
        private static readonly int Size = NinoBlocks.NextOffset(KeySize, NinoItemPlan<TValue, TValueFormatter>.FixedSize);

        // Where the pair keeps its key and value (-1: not known on this runtime).
        private static int KeyAt => CollectionFields.PairLayout<TKey, TValue>.Key;
        private static int ValueAt => CollectionFields.PairLayout<TKey, TValue>.Value;

        /// <summary>
        /// Whether every pair is a block of <see cref="Size"/> bytes: a JIT-time constant, false without reading the
        /// fields where an item holds references (code shared over a class, where each read would be a lookup).
        /// </summary>
        private static bool Fixed
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => !RuntimeHelpers.IsReferenceOrContainsReferences<KeyValuePair<TKey, TValue>>() && Size > 0;
        }

        // A pair whose key or value dispatches subtypes dispatches them too (its items' bits).
        int INinoFormatter.BodyTraits =>
            NinoBodyTraits.Nests | NinoBlocks.Dispatches<TKeyFormatter>() | NinoBlocks.Dispatches<TValueFormatter>();

        int INinoFormatter<KeyValuePair<TKey, TValue>>.FixedSize
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => Fixed ? Size : -1;
        }

        bool INinoFormatter.HasSizedWrite => Fixed;

        NinoBlockMap INinoFormatter<KeyValuePair<TKey, TValue>>.BlockMap() => Fixed
            ? new NinoBlockMap().Item<TKey, TKeyFormatter>(KeyAt).Item<TValue, TValueFormatter>(ValueAt)
            : null;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        void INinoFormatter<KeyValuePair<TKey, TValue>>.WriteFixed(in KeyValuePair<TKey, TValue> value,
            ref byte destination) => WriteFixed(ref destination, in value);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        void INinoFormatter<KeyValuePair<TKey, TValue>>.ReadBlock(ref KeyValuePair<TKey, TValue> value,
            ref byte source) => ReadBlock(ref source, ref value);

        /// <summary>The key and the value at their offsets in a block, at <paramref name="destination"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WriteFixed(ref byte destination, in KeyValuePair<TKey, TValue> value)
        {
            default(TKeyFormatter).WriteFixed(value.Key, ref destination);
            default(TValueFormatter).WriteFixed(value.Value, ref Unsafe.Add(ref destination, KeySize));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ReadBlock(ref byte source, ref KeyValuePair<TKey, TValue> value)
        {
            // Every byte of both items is read: nothing of the old pair is kept.
            TKey key = default;
            TValue item = default;
            default(TKeyFormatter).ReadBlock(ref key, ref source);
            default(TValueFormatter).ReadBlock(ref item, ref Unsafe.Add(ref source, KeySize));
            value = new KeyValuePair<TKey, TValue>(key, item);
        }

        // What the pair does on a run, composed from its items (NinoItems), each at its offset in the pair where this
        // runtime's pair is known (CollectionFields.PairLayout): a run with a string among the items through the item
        // loops (a list's, an array's, a sorted or concurrent dictionary's gathered), one call per run; a polymorphic
        // item's run loop, the other item moved by it; a dropped pair's items recycled.
        bool INinoFormatter.HasCursorRun =>
            NinoItems.Cursor<TKey, TValue, TKeyFormatter, TValueFormatter>(KeyAt, ValueAt);

        int INinoFormatter.ReadCursorRun(scoped NinoRun run, ref byte data, int end) =>
            NinoItems.Read<TKey, TValue, TKeyFormatter, TValueFormatter>(run, KeyAt, ValueAt, ref data, end);

        private readonly struct Offsets : INinoPairOffsets
        {
            public int First => KeyAt;
            public int Second => ValueAt;
        }

        bool INinoFormatter.HasRunLoop =>
            NinoItems.HasRunLoop<TKey, TValue, TKeyFormatter, TValueFormatter>(KeyAt, ValueAt);

        bool INinoFormatter.HasReadRun =>
            NinoItems.HasReadRun<TKey, TValue, TKeyFormatter, TValueFormatter>(KeyAt, ValueAt);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        void INinoFormatter.ReadRun(in NinoRun run, ref Reader reader)
        {
            if (!NinoItems.TryReadRun<TKey, TValue, TKeyFormatter, TValueFormatter>(in run, KeyAt, ValueAt, ref reader))
                NinoItems.ReadMixed<TKey, TValue, TKeyFormatter, TValueFormatter, NinoItems.BorrowedReader>(
                    in run, KeyAt, ValueAt, ref reader);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        void INinoFormatter.WriteRun(in NinoRun run, ref Writer writer)
        {
            if (!NinoItems.TryWriteRun<TKey, TValue, TKeyFormatter, TValueFormatter, NinoItems.Sparse>(ref run.First,
                    run.Count, run.Stride, run.Key, run.InUse, KeyAt, ValueAt, ref writer))
                NinoItems.WriteMixed<TKey, TValue, TKeyFormatter, TValueFormatter, Offsets>(ref run.First, run.Count,
                    run.Stride, run.InUse, ref writer);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        void INinoFormatter.WriteRow(ref byte first, int count, bool counted, ref Writer writer)
        {
            int stride = Unsafe.SizeOf<KeyValuePair<TKey, TValue>>();
            if (counted)
                writer.WriteLength(count);
            if (!NinoItems.TryWriteRun<TKey, TValue, TKeyFormatter, TValueFormatter, NinoItems.Dense>(ref first, count,
                    stride, NinoRun.NoKey, NinoRun.AllInUse, KeyAt, ValueAt, ref writer))
                NinoItems.WriteMixed<TKey, TValue, TKeyFormatter, TValueFormatter, Offsets>(ref first, count, stride,
                    NinoRun.AllInUse, ref writer);
        }

        bool INinoFormatter.RecyclesItems => true;

        bool INinoFormatter<KeyValuePair<TKey, TValue>>.ItemsMayRecycle => 
            NinoRecycler.MayRecycle<TKey, TKeyFormatter>() || NinoRecycler.MayRecycle<TValue, TValueFormatter>();

        void INinoFormatter<KeyValuePair<TKey, TValue>>.RecycleItems(in KeyValuePair<TKey, TValue> value)
        {
            NinoRecycler.Recycle<TKey, TKeyFormatter>(value.Key);
            NinoRecycler.Recycle<TValue, TValueFormatter>(value.Value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Serialize(KeyValuePair<TKey, TValue> value, ref Writer writer)
        {
            // A block: one capacity check for the pair. Fixed's own test, written here so that it folds while the JIT
            // imports this method: behind the property the arm of a pair with a string was imported, and its calls
            // came out of the caller's inlining budget before the string's did.
            if (!RuntimeHelpers.IsReferenceOrContainsReferences<KeyValuePair<TKey, TValue>>() && Size > 0)
            {
                WriteFixed(ref writer.Reserve(Size), in value);
                return;
            }

            default(TKeyFormatter).Serialize(value.Key, ref writer);
            default(TValueFormatter).Serialize(value.Value, ref writer);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Deserialize(ref Reader reader, ref KeyValuePair<TKey, TValue> value)
        {
            if (!RuntimeHelpers.IsReferenceOrContainsReferences<KeyValuePair<TKey, TValue>>() && Size > 0)
            {
                ReadBlock(ref reader.ReadBlock(Size), ref value);
                return;
            }

            TKey key = value.Key;
            TValue item = value.Value;
            default(TKeyFormatter).Deserialize(ref reader, ref key);
            default(TValueFormatter).Deserialize(ref reader, ref item);
            value = new KeyValuePair<TKey, TValue>(key, item);
        }
    }
}
