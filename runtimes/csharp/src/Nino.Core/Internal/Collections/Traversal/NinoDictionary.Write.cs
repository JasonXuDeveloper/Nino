using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Nino.Core.CompilerServices;
using Nino.Core.Internal;

namespace Nino.Core
{
    internal static partial class NinoDictionary<TKey, TValue, TKeyFormatter, TValueFormatter>
        where TKeyFormatter : struct, INinoFormatter<TKey>
        where TValueFormatter : struct, INinoFormatter<TValue>
    {
        private readonly struct RawPairItem : NinoGather.IReservedItem<KeyValuePair<TKey, TValue>>
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Write(KeyValuePair<TKey, TValue> pair, ref byte destination)
            {
                NinoBlocks.WriteItem<TKey, TKeyFormatter>(pair.Key, ref destination);
                NinoBlocks.WriteItem<TValue, TValueFormatter>(pair.Value, ref Unsafe.Add(ref destination, Unsafe.SizeOf<TKey>()));
            }
        }

        /// <summary>
        /// Writes the count and the pairs of a dictionary (not null): its entries as a run of them
        /// (<see cref="NinoRuns.Write{T,TFormatter}(NinoRun, int, ref Writer)"/>), or through its enumerator where this runtime's
        /// layout of them is not known. Entries holding references out of line (<see cref="WriteEntries"/>).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write(Dictionary<TKey, TValue> value, ref Writer writer) =>
            Write(value, ref writer, RawPairs,
                !RuntimeHelpers.IsReferenceOrContainsReferences<CollectionFields.MapEntry<TKey, TValue>>() || CursorPairs);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write(Dictionary<TKey, TValue> value, ref Writer writer, bool rawPairs, bool useCursor)
        {
            int count = value.Count;
            if (rawPairs)
            {
                int stride = RawPairSize;
                ref byte pairs = ref writer.ReserveCounted(count, stride);
                if (count != 0)
                    WriteRaw(value, count, ref pairs, stride);
                return;
            }

            // An empty dictionary skips the entry run (as NinoRuns.Read).
            if (count == 0)
            {
                writer.WriteLength(0);
                return;
            }

            // Entries without references (raw or block items) and pairs holding strings: the free space to one call
            // and the bytes written back, in registers, as main's pair loops had it. With the full writer by reference,
            // each step of the cursor went through memory, the
            // caller's stores loaded back in the call and its stores loaded back here (a top-level
            // Dictionary<int, string> of one pair written in 1.4 times main's time). What that call does not take goes
            // through the writer.
            if (useCursor)
            {
                int end = WriteItems(value, count, writer.UnsafeBuffer, writer.Position);
                if (end >= 0)
                {
                    writer.UnsafeSetPosition(end);
                    return;
                }
            }

            // Keep the caller's writer promotable even when Tier1 folds the kind tests after inlining.
            // Only the fallback's temporary crosses the call.
            Writer fallback = default;
            if (useCursor)
            {
                writer.CopyCursorTo(ref fallback);
                WriteEntries(value, count, ref fallback);
                fallback.CopyCursorTo(ref writer);
            }
            else
            {
                writer.CopyTo(ref fallback);
                WriteEntries(value, count, ref fallback);
                fallback.CopyTo(ref writer);
            }
        }

        // The writer can reserve a raw dictionary's exact size before seeing its storage. Keep layout discovery
        // and the sparse/unknown-layout case outside the caller's writer frame.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteRaw(Dictionary<TKey, TValue> value, int count, ref byte pairs, int stride)
        {
            if (CollectionFields.DenseEntries(value, count) is { } entries)
            {
                NinoBlockCollections.WriteAll<CollectionFields.MapEntry<TKey, TValue>, NinoMapEntryFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>>(
                    ref pairs, ref NinoUnsafe.GetArrayDataReference(entries), count, stride);
                return;
            }

            WriteRawEnumerated(value, count, ref pairs, stride);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteRawEnumerated(Dictionary<TKey, TValue> value, int count, ref byte pairs, int stride) =>
            NinoGather.WriteReserved<KeyValuePair<TKey, TValue>,
                RawPairItem, Dictionary<TKey, TValue>.Enumerator>(value.GetEnumerator(), count, ref pairs, stride);

        /// <summary>
        /// Writes the count and the pairs of a dictionary's entries, out of line:
        /// entries without references as one run of blocks or values (<see cref="NinoRuns.Write{T,TFormatter}(NinoRun,
        /// int, ref Writer)"/>); entries holding references by the loop chosen from what the key and value formatters
        /// say, with the offsets of the key and value read from the entry itself; pairs holding strings through the
        /// string run kernels (<see cref="NinoItems.Write{TA,TB,TFormatterA,TFormatterB}"/>), one call not generic over
        /// the pair, where through an element formatter each pair was indirect calls in code shared over a class (each
        /// of the entry formatter's answers there is a lookup and each call of its field accessors a call: asm.py, a
        /// <c>Dictionary&lt;string, int&gt;</c>'s 889 to 1,670 bytes, 23 to 54 stack accesses). One call per
        /// dictionary: inlined, its tests and the run's used up the budget of a generated body holding two dictionaries
        /// (asm.py: a Lookup's top-level write, 107 to 189 stack accesses).
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteEntries(Dictionary<TKey, TValue> value, int count, ref Writer writer)
        {
            if (!CollectionFields.Run(value, count, out var run))
                WriteEnumerated(value, count, ref writer);
            else if (!RuntimeHelpers.IsReferenceOrContainsReferences<CollectionFields.MapEntry<TKey, TValue>>() &&
                     !CursorPairs)
                NinoRuns.Write<CollectionFields.MapEntry<TKey, TValue>, NinoMapEntryFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>>(run,
                    count, ref writer);
            else
            {
                writer.WriteLength(count);
                // Keyed dispatch decides at its generated entry, including whether any case can benefit.
                if (NinoMapEntryFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>.KeyedWrite ||
                    typeof(TValue).IsValueType || count <= NinoKind<TValueFormatter>.PrefetchThreshold ||
                    ValueOffset < 0 || !WritePrefetched(run, ref writer))
                    WritePairs(run, ref writer);
            }
        }

        /// <summary>
        /// Prefetches the values of many entries, by chunks, but passes complete entries to the existing key and value
        /// writers. Nothing is written when the values are not worth it. Out of line: its chunks' frame was cleared for
        /// every dictionary of class values, however small. The run by value: its address would keep the caller's in
        /// memory.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool WritePrefetched(NinoRun run, ref Writer writer)
        {
            if (!NinoPrefetch.Start<TValueFormatter>(run.Items(ValueOffset), read: false))
                return false;
            var chunks = new NinoPrefetch.Chunks<TValueFormatter>(in run, ValueOffset);
            while (chunks.Next(out var chunk))
                WritePairs(NinoRun.Unscoped(chunk), ref writer);
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WritePairs(NinoRun run, ref Writer writer)
        {
            // A call that takes the run by reference gets a copy made for it: given the run's own address, one of them
            // kept it in memory for all.
            if (NinoMapEntryFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>.KeyedWrite ||
                NinoMapEntryFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>.Mixed)
                NinoMapEntryFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>.WriteRun(run, ref writer);
            else if (!CursorPairs)
                NinoItems.WriteEach<TKey, TValue, TKeyFormatter, TValueFormatter>(run, KeyOffset, ValueOffset, ref writer);
            else
            {
                var pairs = run;
                NinoItems.Write<TKey, TValue, TKeyFormatter, TValueFormatter>(in pairs, KeyOffset, ValueOffset, ref writer);
            }
        }

        /// <summary>
        /// Writes the count and the pairs of a dictionary's entries into <paramref name="buffer"/> from
        /// <paramref name="position"/>, by the kernels <see cref="WriteEntries"/> takes, or entries without references as
        /// one block; returns the position after them, or -1 with nothing written. Out of line: see its caller.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int WriteItems(Dictionary<TKey, TValue> value, int count, NinoArrayBufferWriter buffer,
            int position)
        {
            int available = buffer.Buffer.Length - position;
            if (available < sizeof(int) || !CollectionFields.Run(value, count, out var run) || run.Count == 0)
                return -1;

            ref byte destination = ref Unsafe.Add(ref NinoUnsafe.GetArrayDataReference(buffer.Buffer), position);
            if (!RuntimeHelpers.IsReferenceOrContainsReferences<CollectionFields.MapEntry<TKey, TValue>>() &&
                !CursorPairs)
            {
                // NinoRuns.Write's block, its one capacity check against the free space.
                int block = NinoKind.Stride<CollectionFields.MapEntry<TKey, TValue>, NinoMapEntryFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>>();
                if (block <= 0 || run.InUse != NinoRun.AllInUse || (long)count * block > available - sizeof(int))
                    return -1;
                NinoUnsafe.Write(ref destination, count);
                NinoElements.WriteBlock<CollectionFields.MapEntry<TKey, TValue>, NinoMapEntryFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>>(
                    ref Unsafe.Add(ref destination, sizeof(int)),
                    ref Unsafe.As<byte, CollectionFields.MapEntry<TKey, TValue>>(ref run.First), count);
                return position + sizeof(int) + count * block;
            }

            NinoUnsafe.Write(ref destination, count);
            var writer = new Writer(buffer);
            writer.UnsafeSetPosition(position + sizeof(int));
            NinoItems.WriteEntries<TKey, TValue, TKeyFormatter, TValueFormatter>(run, KeyOffset, ValueOffset, ref writer);
            return writer.Position;
        }

        /// <summary>The count and standalone pairs through the enumerator, out of line.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void WriteEnumerated(Dictionary<TKey, TValue> value, int count, ref Writer writer)
        {
            writer.WriteLength(count);
            // A key or value formatter may mutate the dictionary. Write each pair before taking the next one.
            int written = 0;
            foreach (var pair in value)
            {
                if (++written > count)
                    NinoThrow.ModifiedDuringWrite();
                default(KeyValuePairFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>).Serialize(pair, ref writer);
            }
        }
    }
}
