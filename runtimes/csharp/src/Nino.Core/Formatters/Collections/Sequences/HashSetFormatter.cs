using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core.CompilerServices;
using Nino.Core.Internal;

namespace Nino.Core
{
    /// <summary>
    /// <c>HashSet&lt;T&gt;</c> (or a type derived from it): count (-1 = null), then the elements. The set's thin layer:
    /// its entries are a run whose elements are the entries themselves (<see cref="CollectionFields.SetEntry{T}"/>, its
    /// value composed at its offset by <see cref="NinoSetEntryFormatter{T,TFormatter}"/>), written by
    /// <see cref="NinoRuns.Write{T,TFormatter}(NinoRun, int, ref Writer)"/> and read by <see cref="NinoEntries{TEntry,TFormatter,
    /// TTable}"/>, as a dictionary's are; what is the set's own is reaching the entries, its slots, and the add of one
    /// value (<see cref="SetTable{T}"/>).
    /// </summary>
    [NinoFormatterTraits(FormatterTraits.PreservesReadContext,
        argumentCount: 3, last: FormatterTraits.Raw | FormatterTraits.PreservesReadContext)]
    public struct HashSetFormatter<[NinoCreated] TSet, T, TFormatter> : INinoFormatter<TSet>
        where TSet : HashSet<T>
        where TFormatter : struct, INinoFormatter<T>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Serialize(TSet value, ref Writer writer)
        {
            if (writer.TryWriteNullLength(value))
                return;

            // An empty set skips the run (as NinoRuns.Read).
            int count = value.Count;
            if (count == 0)
            {
                writer.WriteLength(0);
                return;
            }

            if (RawFormatter.Is<T, TFormatter>())
            {
                int size = Unsafe.SizeOf<T>();
                ref byte destination = ref writer.ReserveCounted(count, size);
#if NET8_0_OR_GREATER
                // These kernels already run out of line. Avoid a second frame between the reservation and the copy.
                if (NinoBlockPlan<CollectionFields.SetEntry<T>, NinoSetEntryFormatter<T, TFormatter>>.Groups ||
                    NinoBlockPlan<CollectionFields.SetEntry<T>, NinoSetEntryFormatter<T, TFormatter>>.UsesTripletWords(count))
                {
                    WriteRawEntries(value, count, ref destination, size, inlinePacked: false);
                    return;
                }
#endif
                WriteRaw(value, count, ref destination, size);
                return;
            }

            // Only fixed-width entries can use the shared block kernels without a storage run.
            if (!RuntimeHelpers.IsReferenceOrContainsReferences<T>())
            {
                // Read the block plan directly. The entry formatter only advertises blocks, so resolving all
                // collection kinds here adds a static initialization dependency to the dense write.
                int stride = NinoBlockPlan<CollectionFields.SetEntry<T>, NinoSetEntryFormatter<T, TFormatter>>.Size;
                if (stride > 0)
                {
                    if (CollectionFields.DenseEntries(value, count) is { } entries)
                    {
                        ref var first = ref NinoUnsafe.GetArrayDataReference(entries);
                        NinoBlockCollections.WriteAll<CollectionFields.SetEntry<T>, NinoSetEntryFormatter<T, TFormatter>>(
                            ref writer.ReserveCounted(count, stride), ref first, count, stride);
                        return;
                    }
                }
                else if (NinoKind<T, TFormatter>.Kind == NinoElementKind.Slot && default(TFormatter).SlotsWriteInPlace)
                {
                    WriteSlots(value, count, ref writer);
                    return;
                }
            }

            WriteSet(value, count, ref writer);
        }

        // Only the reserved payload crosses the call. Keep layout discovery and the packed loop in one frame.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteRaw(TSet value, int count, ref byte destination, int size) =>
            WriteRawEntries(value, count, ref destination, size, inlinePacked: true);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WriteRawEntries(TSet value, int count, ref byte destination, int size, bool inlinePacked)
        {
            if (CollectionFields.DenseEntries(value, count) is { } entries)
            {
                NinoBlockCollections.WriteAll<CollectionFields.SetEntry<T>, NinoSetEntryFormatter<T, TFormatter>>(
                    ref destination, ref NinoUnsafe.GetArrayDataReference(entries), count, size, inlinePacked);
                return;
            }

            WriteRawEnumerated(value, count, ref destination, size);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void WriteRawEnumerated(TSet value, int count, ref byte destination, int size)
        {
            int written = 0;
            foreach (var item in value)
            {
                if (++written > count)
                    NinoThrow.ModifiedDuringWrite();
                NinoBlocks.WriteItem<T, TFormatter>(item, ref destination);
                destination = ref Unsafe.Add(ref destination, size);
            }
            if (written != count)
                NinoThrow.ModifiedDuringWrite();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteSet(TSet value, int count, ref Writer writer)
        {
            if (!CollectionFields.Run(value, count, out var run))
            {
                NinoGather.Write<T, TFormatter, NinoGathered.Enumerated<T, HashSet<T>.Enumerator>>(
                new(((HashSet<T>)value).GetEnumerator()), count, ref writer);
                return;
            }

            // The one write of a run, the count first. Values with references are moved as the values at their offset
            // in the entries (SetTable's item view): in code shared over a class the entry formatter's accessor is a
            // call. The intrinsic itself, as in NinoRuns.Write.
            if (RuntimeHelpers.IsReferenceOrContainsReferences<T>())
                NinoRuns.Write<T, TFormatter>(run.Items(CollectionFields.SetEntry<T>.ValueOffset), count, ref writer);
            else
                NinoRuns.Write<CollectionFields.SetEntry<T>, NinoSetEntryFormatter<T, TFormatter>>(run, count, ref writer);
        }

        /// <summary>
        /// The count and the slots: the values packed out of the entries by the block kernels as their
        /// memory (<see cref="NinoMemoryItem{T}"/>), then written over themselves as slots
        /// (<see cref="INinoFormatter{T}.SlotsWriteInPlace"/>), which clears their padding and absent values (1,000
        /// <c>int?</c>: 227 ns against 1,140 from a rented copy, local).
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteSlots(TSet value, int count, ref Writer writer)
        {
            if (CollectionFields.DenseEntries(value, count) is not { } entries)
            {
                WriteSet(value, count, ref writer);
                return;
            }

            int size = Unsafe.SizeOf<T>();
            ref byte elements = ref writer.ReserveCounted(count, size);
            NinoBlockCollections.WriteAll<CollectionFields.SetEntry<T>, NinoSetEntryFormatter<T, NinoMemoryItem<T>>>(
                ref elements, ref NinoUnsafe.GetArrayDataReference(entries), count, size);
            default(TFormatter).WriteSlots(ref elements,
                MemoryMarshal.CreateReadOnlySpan(ref Unsafe.As<byte, T>(ref elements), count));
        }

        public void Deserialize(ref Reader reader, ref TSet value)
        {
            if (!reader.TryReadLengthOrDiscard(ref value, NinoElements.MinHashedSize<T, TFormatter>(), out int length))
                return;

            TSet set;
#if NETSTANDARD2_1 || NET8_0_OR_GREATER
            // Only presize here for the staged path. The raw path prepares its set as before.
            if (!RawFormatter.Is<T, TFormatter>() && value == null && typeof(TSet) == typeof(HashSet<T>) &&
                !NinoLimits.Untrusted)
            {
                set = value = (TSet)new HashSet<T>(Capacity(length, reader.Remaining));
                if (length == 0)
                    return;
            }
            else
#endif
            {
                set = GetEmptySet(ref value);
                if (length == 0)
                    return;

#if NETSTANDARD2_1 || NET8_0_OR_GREATER
                set.EnsureCapacity(Capacity(length, reader.Remaining));
#endif
            }

            if (RawFormatter.Is<T, TFormatter>() && NinoLayout<T>.CopiesAsIs &&
                NinoEntries<CollectionFields.SetEntry<T>, NinoSetEntryFormatter<T, TFormatter>, SetTable<T>>.Blocks)
            {
                ref byte source = ref reader.ReadElements(length, Unsafe.SizeOf<T>());
                if (!HashTables.TryLinkRawSet(set, length, ref source))
                    NinoEntries<CollectionFields.SetEntry<T>, NinoSetEntryFormatter<T, TFormatter>, SetTable<T>>
                        .AddBlock(new SetTable<T>(set), ref source, length);
                return;
            }

            if (NinoKind.Of<T, TFormatter>() == NinoElementKind.Slot)
            {
                // Slots that are not their memory: read as one run into a rented array, then added, out of line.
                if (!default(TFormatter).SlotsAreMemory)
                {
                    var table = new SetTable<T>(set);
                    var adds = new NinoTableAdds<T, SetTable<T>>(table, table.CanInsert(length), table.Walks);
                    NinoGather.ReadAll<T, TFormatter, NinoTableAdds<T, SetTable<T>>>(ref adds, length, ref reader);
                    return;
                }

                // Slots that are: their presence bytes checked on the block, then moved as their memory.
                ref byte slots = ref reader.ReadElements(length, NinoKind.Stride<T, TFormatter>());
                default(TFormatter).CheckSlots(ref slots, length);
                NinoEntries<CollectionFields.SetEntry<T>, NinoSetEntryFormatter<T, NinoMemoryItem<T>>, SetTable<T>>.AddBlock(new SetTable<T>(set),
                    ref slots, length);
                return;
            }

            // As in Serialize: the entries of values without references, the values of those with.
            if (RuntimeHelpers.IsReferenceOrContainsReferences<T>())
            {
                // Strings: the string run kernels, one call not generic over the element (in code shared over a class,
                // each call of a struct generic over it is an indirect one), the data and the bytes left to it.
                if (NinoKind<TFormatter>.Strings)
                {
                    reader.UnsafeAdvance(NinoStringRuns.ReadSet(Unsafe.As<HashSet<string>>(set), length,
                        ref reader.Peek(), reader.Remaining, typeof(TFormatter) == typeof(Utf8StringFormatter)));
                    return;
                }

                ReadValues(set, length, ref reader);
            }
            else
                NinoEntries<CollectionFields.SetEntry<T>, NinoSetEntryFormatter<T, TFormatter>, SetTable<T>>.Read(
                    new SetTable<T>(set), length, ref reader);
        }

        // Large elements can have a short wire representation. Size their hashed storage against the bytes left.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int Capacity(int length, int remaining) =>
            Unsafe.SizeOf<T>() + NinoElements.HashSlot > NinoElements.Amplification &&
            NinoKind<T, TFormatter>.HeavyHashed
                ? NinoElements.Capacity(length, Unsafe.SizeOf<T>() + NinoElements.HashSlot, remaining)
                : length;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static TSet GetEmptySet(ref TSet value)
        {
            // InterfaceSetFormatter reads into a plain HashSet<T>, which no generated code registers a creator for.
            var set = value ??= typeof(TSet) == typeof(HashSet<T>)
                ? (TSet)(NinoLimits.Untrusted ? NinoSeededHash.NewSet<T>() : new HashSet<T>())
                : NinoActivator<TSet>.Create();
            if (NinoRecycler.DiscardAll<T, TFormatter>(set, set.Count))
                set.Clear();
            return set;
        }

        /// <summary>
        /// The values of a set of values with references other than strings,
        /// through <see cref="NinoEntries{TEntry,TFormatter,TTable}"/>: out of line,
        /// so that the caller keeps its reader in registers (asm.py: HashSet&lt;string&gt;'s read in code shared over
        /// a class 44 to 81 stack accesses with it inlined).
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ReadValues(TSet set, int length, ref Reader reader)
        {
            NinoEntries<T, TFormatter, SetTable<T>>.Read(new SetTable<T>(set), length, ref reader);
        }
    }
}
