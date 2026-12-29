using System;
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
        private readonly struct FixedPair : NinoGather.IReservedItem<KeyValuePair<TKey, TValue>>
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Write(KeyValuePair<TKey, TValue> pair, ref byte destination)
            {
                NinoBlocks.WriteItem<TKey, TKeyFormatter>(pair.Key, ref destination);
                NinoBlocks.WriteItem<TValue, TValueFormatter>(pair.Value,
                    ref Unsafe.Add(ref destination, NinoBlocks.ItemSize<TKey, TKeyFormatter>()));
            }
        }

        /// <summary>
        /// Writes the count and the pairs of a dictionary (not null): pairs of one size (<see cref="PairSize"/>) as a
        /// block, pairs of items (<see cref="CursorPairs"/>) by the item loop, others through their formatters.
        /// </summary>
        /// <remarks>
        /// The first two take and return bytes, the third the writer, whose address keeps a top-level write's in memory
        /// (a <c>Dictionary&lt;int, string&gt;</c> of one pair: 1.4 times the time). So the arms are chosen by tests
        /// the JIT folds while it imports them, types and fields of exact classes: an arm it removes later has taken
        /// the address by then.
        /// </remarks>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write(Dictionary<TKey, TValue> value, ref Writer writer)
        {
            int count = value.Count;
            if (!RuntimeHelpers.IsReferenceOrContainsReferences<TKey>() &&
                !RuntimeHelpers.IsReferenceOrContainsReferences<TValue>() && PairSize > 0)
            {
                ref byte pairs = ref writer.ReserveCounted(count, PairSize);
                if (count != 0)
                    WriteBlock(value, count, ref pairs);
            }
            else if (count == 0)
                writer.WriteLength(0);
            else if ((typeof(TKeyFormatter) == typeof(StringFormatter) ||
                      typeof(TKeyFormatter) == typeof(Utf8StringFormatter) ||
                      typeof(TKey).IsValueType && NinoKind<TKey, TKeyFormatter>.Item) &&
                     (typeof(TValueFormatter) == typeof(StringFormatter) ||
                      typeof(TValueFormatter) == typeof(Utf8StringFormatter) ||
                      typeof(TValue).IsValueType && NinoKind<TValue, TValueFormatter>.Item))
                writer.UnsafeSetFree(WriteItems(value, count, writer.UnsafeFree, writer.UnsafeBuffer));
            else
                WriteEntries(value, count, ref writer);
        }

        // The size is known before the storage is seen: layout discovery and the sparse or unknown one stay out of the
        // caller's frame.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteBlock(Dictionary<TKey, TValue> value, int count, ref byte pairs)
        {
            if (CollectionFields.DenseEntries(value, count) is { } entries)
            {
                NinoBlockCollections.WriteAll<CollectionFields.MapEntry<TKey, TValue>, NinoMapEntryFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>>(
                    ref pairs, ref NinoUnsafe.GetArrayDataReference(entries), count, PairSize);
                return;
            }

            WriteBlockEnumerated(value, count, ref pairs);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteBlockEnumerated(Dictionary<TKey, TValue> value, int count, ref byte pairs) =>
            NinoGather.WriteReserved<KeyValuePair<TKey, TValue>, FixedPair, Dictionary<TKey, TValue>.Enumerator>(
                value.GetEnumerator(), count, ref pairs, PairSize);

        /// <summary>
        /// Writes the count and pairs of items into <paramref name="free"/>, all that is free in the buffer of
        /// <paramref name="owner"/>; returns what is left. One call per dictionary: inlined, its tests and the run's
        /// used up the budget of a generated body holding two dictionaries (asm.py: a Lookup's top-level write, 107 to
        /// 189 stack accesses).
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static Span<byte> WriteItems(Dictionary<TKey, TValue> value, int count, Span<byte> free,
            NinoArrayBufferWriter owner) =>
            CursorPairs && CollectionFields.Run(value, count, out var run)
                ? NinoItems.WriteEntries<TKey, TValue, TKeyFormatter, TValueFormatter>(run, KeyOffset, ValueOffset,
                    NinoItemRuns.WriteLength(count, free, owner), owner,
                    inline: IsPlain<TKey, TKeyFormatter>() && IsPlain<TValue, TValueFormatter>())
                : WriteOwn(value, count, owner, owner.Buffer.Length - free.Length);

        // A string or a scalar: with both of them the pairs' loop is part of WriteItems. A call of its own took 3 to
        // 4 ns for each small dictionary (SimpleClass and TolerantClass on EPYC 7763, #587). The items of a tuple or a
        // struct would use up what the JIT inlines there.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsPlain<T, TFormatter>() where TFormatter : struct, INinoFormatter<T> =>
#if NET8_0_OR_GREATER
            typeof(TFormatter) == typeof(StringFormatter) || typeof(TFormatter) == typeof(Utf8StringFormatter) ||
            typeof(T).IsPrimitive;
#else
            // Not a constant on Mono and IL2CPP.
            false;
#endif

        // With a writer of its own, which the pairs' items only move: pairs with a slot, or an unknown layout. Out of
        // line, so that the others clear none.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static Span<byte> WriteOwn(Dictionary<TKey, TValue> value, int count, NinoArrayBufferWriter owner,
            int position)
        {
            var writer = new Writer(owner, position);
            WriteEntries(value, count, ref writer);
            return writer.UnsafeFree;
        }

        /// <summary>
        /// Writes the count and the pairs of a dictionary through the formatters of its keys and values, bound in the
        /// loop chosen from what they say, at the offsets of the key and value in the entry: not through a formatter of
        /// the entry, whose every answer in code shared over a class is a lookup and each call of its field accessors a
        /// call. Out of line, one call per dictionary (<see cref="WriteItems"/>).
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteEntries(Dictionary<TKey, TValue> value, int count, ref Writer writer)
        {
            if (!CollectionFields.Run(value, count, out var run))
            {
                WriteEnumerated(value, count, ref writer);
                return;
            }

            writer.WriteLength(count);
            // Keyed dispatch decides at its generated entry, including whether any case can benefit.
            if (NinoMapEntryFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>.KeyedWrite ||
                typeof(TValue).IsValueType || count <= NinoKind<TValueFormatter>.PrefetchThreshold ||
                ValueOffset < 0 || !WritePrefetched(run, ref writer))
                WritePairs(run, ref writer);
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
            else
                NinoItems.WriteEach<TKey, TValue, TKeyFormatter, TValueFormatter>(run, KeyOffset, ValueOffset,
                    ref writer);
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
