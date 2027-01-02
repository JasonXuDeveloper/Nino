using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core.CompilerServices;

namespace Nino.Core.Internal
{
    // The one read of values in a row, by the kind of its elements, and its loops.
    internal static partial class NinoRuns
    {
        /// <summary>Reads into the elements of <paramref name="values"/>, reusing the existing values.</summary>
        /// <param name="prechecked">The collection length already proved its entire fixed-stride payload fits.</param>
        /// <param name="fresh">
        /// The elements are new storage that nobody sees before the read returns (a rented chunk, the slots past an
        /// empty ring's count): raw values Nino checks are then checked while they are copied
        /// (<see cref="NinoChecks.CopyValues{T}"/>), and a string's slot is stored without a look at what it holds.
        /// </param>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Read<T, TFormatter>(scoped Span<T> values, ref Reader reader, bool prechecked = false,
            bool fresh = false)
            where TFormatter : struct, INinoFormatter<T> =>
            Read<T, TFormatter>(ref MemoryMarshal.GetReference(values), values.Length, ref reader, prechecked, fresh);

        /// <summary>
        /// The one read of values in a row (#355), every entry point's: an array's, a list's backing array, a ring's
        /// from its start, a chunk, reusing the existing values; the caller publishes what it filled (a list's count,
        /// a ring's head and tail). By kind, as <see cref="Write{T,TFormatter}(NinoRun, bool, bool, int, ref Writer)"/>:
        /// raw values, slots and blocks as one block, strings and pairs holding them through the item loops,
        /// others one by one (<see cref="ReadLoop{T,TFormatter}"/>, which a set's and a dictionary's entries, a run of
        /// any stride, take from <see cref="NinoEntries{TEntry,TFormatter,TTable}"/>).
        /// </summary>
        /// <param name="prechecked">The collection length already proved its entire fixed-stride payload fits.</param>
        /// <param name="fresh">See <see cref="Read{T,TFormatter}(Span{T}, ref Reader, bool, bool)"/>.</param>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Read<T, TFormatter>(ref T first, int count, ref Reader reader, bool prechecked = false,
            bool fresh = false)
            where TFormatter : struct, INinoFormatter<T>
        {
            // Test each fixed kind's readonly field directly. Through a local kind, the JIT can import
            // the other branches before folding the kind and keep the caller's reader in memory.
            // Raw elements: one bounds check and one block copy (see Write). Values Nino checks (bools, Untrusted
            // mode's fields: NinoLayout<T>.CopiesAsIs false) take the checked copy, out of line
            // (NinoChecks.CopyValues): it never leaves a value the check rejects where anyone sees it, so every
            // collection reading raw values block-checks them (an ArraySegment, a Queue or an ImmutableArray of bools
            // read one by one before).
            if (!RuntimeHelpers.IsReferenceOrContainsReferences<T>() &&
                NinoKind<T, TFormatter>.Kind == NinoElementKind.Raw)
            {
                ref byte destination = ref Unsafe.As<T, byte>(ref first);
                ref byte source = ref TakeElements(ref reader, count, Unsafe.SizeOf<T>(), prechecked);
                if (NinoKind<T, TFormatter>.Check != NinoReadCheck.None)
                {
                    if (count != 0)
                        NinoChecks.CopyValues<T>(ref destination, ref source, count, fresh);
                    return;
                }

                // NinoUnsafe.CopyElements' steps for these lists and rings, written out (#295): called, or with its
                // Arm64 copy of 65 to 128 bytes for any T, it left NinoRuns.Read out of line in IList<int?>'s read
                // (asm.py --inline: "inline exceeds budget", 16 to 24 stack accesses); the JIT prices every IL byte.
                uint bytes = (uint)count * (uint)Unsafe.SizeOf<T>();
#if NET8_0_OR_GREATER
                if (Unsafe.SizeOf<T>() == 1 && NinoUnsafe.IsArm64Short(bytes))
                    NinoUnsafe.CopyArm64ShortMayOverlap(ref destination, ref source, bytes);
                else
#endif
                    NinoUnsafe.CopyToNew(ref destination, ref source, bytes);
                return;
            }

            if (!RuntimeHelpers.IsReferenceOrContainsReferences<T>() &&
                NinoKind<T, TFormatter>.Kind == NinoElementKind.Slot)
            {
                // The kernels check the presence bytes and take the slots in one pass over the block.
                if (count != 0)
                    ReadSlots<T, TFormatter>(ref first, count, ref reader, prechecked);
                return;
            }

            // Blocks as one run, except in Untrusted mode where their fields need checks (ReadSize -1): one by one.
            if (!RuntimeHelpers.IsReferenceOrContainsReferences<T>() &&
                NinoKind<T, TFormatter>.Kind == NinoElementKind.Block)
            {
                int block = NinoBlockCollections.ReadSize<T, TFormatter>();
                if (block > 0)
                {
                    NinoBlockCollections.ReadReachable<T, TFormatter>(
                        ref TakeElements(ref reader, count, block, prechecked), ref first, count, block);
                    return;
                }
            }

            // Empty collections (the leaves of a tree) skip the call and the copies of the reader in and out.
            if (count == 0)
                return;

            if (NinoKind<TFormatter>.ItemRows)
            {
                ReadItems<T, TFormatter>(ref first, count, ref reader, fresh);
                return;
            }

            // Pairs holding strings and flat values: the item loops, as above. Raw values and blocks that reach here
            // are read one by one with their checks, as before.
            if (typeof(T).IsValueType && RuntimeHelpers.IsReferenceOrContainsReferences<T>() &&
                NinoCursor.Own<T, TFormatter>() && !ShortFlatValues<T, TFormatter>(count))
            {
                var run = new NinoRun(ref Unsafe.As<T, byte>(ref first), count, Unsafe.SizeOf<T>(),
                    NinoRun.NoKey, NinoRun.AllInUse);
                ReadCursorRun<T, TFormatter>(run, ref reader);
                return;
            }

            if (typeof(T).IsValueType)
                reader = ReadEachValue<T, TFormatter>(ref first, count, reader);
            else
                ReadClassElements<T, TFormatter>(ref first, count, ref reader);
        }

        /// <summary>
        /// Reads a row of items (<see cref="NinoKind{TFormatter}.ItemRows"/>): one loop for every such row, with the
        /// data and the bytes left, not the reader, which stays in the caller's registers.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ReadItems<T, TFormatter>(scoped ref T first, int count, ref Reader reader, bool fresh)
            where TFormatter : struct, INinoFormatter<T>
        {
            int available = reader.Remaining;
            reader.UnsafeAdvance(available - NinoItemRuns.ReadValues<T, TFormatter>(
                ref Unsafe.As<T, byte>(ref first), count, ref reader.Peek(), available, fresh));
        }

        /// <summary>
        /// Whether a run of <paramref name="count"/> values is a flat struct's (#355) too short for the item loops
        /// (under <see cref="NinoItemRuns.MinRun"/>): it is read by the loop of values one at a time. The count first:
        /// the static after it only for short runs.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool ShortFlatValues<T, TFormatter>(int count) where TFormatter : struct, INinoFormatter<T> =>
            typeof(T).IsValueType && count < NinoItemRuns.MinRun && NinoKind<TFormatter>.Flat;

        /// <summary>
        /// Reads a run of flat values or of pairs holding strings in place. The data and the bytes left go to the call,
        /// not the reader, which stays in the caller's registers.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ReadCursorRun<T, TFormatter>(scoped NinoRun run, ref Reader reader)
            where TFormatter : struct, INinoFormatter<T>
        {
            // A generated struct whose body is flat (#355): its chain of items, in place.
            if (typeof(T).IsValueType && NinoKind<TFormatter>.Flat)
            {
                var flatRun = NinoRun.Unscoped(run);
                reader = ReadFlatValues<T, TFormatter>(in flatRun, reader);
            }
            else
                reader.UnsafeAdvance(ReadCursorRun<T, TFormatter>(run, ref reader.Peek(), reader.Remaining));
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static Reader ReadFlatValues<T, TFormatter>(scoped in NinoRun run, Reader reader)
            where TFormatter : struct, INinoFormatter<T>
        {
            var destination = NinoRun.Unscoped(run);
            default(TFormatter).ReadRun(in destination, ref reader);
            return reader;
        }

        /// <summary>The read of <see cref="ReadCursorRun{T,TFormatter}(NinoRun, ref Reader)"/> from the data at
        /// <paramref name="data"/> (<paramref name="end"/> bytes); returns the bytes read.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int ReadCursorRun<T, TFormatter>(scoped in NinoRun run, ref byte data, int end)
            where TFormatter : struct, INinoFormatter<T> =>
            default(TFormatter).ReadCursorRun(run, ref data, end);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ref byte TakeElements(ref Reader reader, int count, int stride, bool prechecked) =>
            ref (prechecked ? ref reader.UnsafeAdvance(count * stride) : ref reader.ReadElements(count, stride));

        /// <summary>
        /// Copies <paramref name="count"/> raw values after the adapter has bounded their bytes and checked their
        /// layout.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void CopyPrecheckedRaw<T>(ref T destination, ref Reader reader, int count, bool mayOverlap)
        {
            nuint bytes = (nuint)(uint)count * (uint)Unsafe.SizeOf<T>();
            ref byte source = ref reader.Peek();
            reader.Skip(bytes);
            NinoUnsafe.CopyElements(ref Unsafe.As<T, byte>(ref destination), ref source, (uint)bytes, mayOverlap);
        }

        // The caller has selected a readable raw or block stride. Only private storage can use
        // a fused copy without first validating the entire payload.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static T[] ReadNewArray<T, TFormatter>(ReadOnlySpan<byte> data, int stride)
            where TFormatter : struct, INinoFormatter<T>
        {
            if (!Reader.TryReadFixedCount(data, stride, out int count))
                return null;
            if (count == 0)
                return Array.Empty<T>();
            bool raw = NinoKind<T, TFormatter>.Kind == NinoElementKind.Raw;
            var value = NinoUnsafe.NewArray<T>(count, raw || NinoBlockPlan<T, TFormatter>.Mapped);
            ref byte source = ref Unsafe.Add(ref MemoryMarshal.GetReference(data), NinoWire.LengthSize);
            ref T first = ref NinoUnsafe.GetArrayDataReference(value);
            if (raw)
                NinoPayload.ReadRaw<T>(ref Unsafe.As<T, byte>(ref first), ref source, count, fresh: true, mayOverlap: false);
            else
                NinoBlockCollections.ReadAll<T, TFormatter>(ref source, ref first, count, stride);
            return value;
        }

        /// <summary>Fills a fixed-width list and publishes it after the selected payload read succeeds.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void ReadFixedList<TList, T, TPayload>(ref TList value, int length, ref Reader reader,
            bool plain) where TList : List<T> where TPayload : struct, IFixedListPayload<T>
        {
            TPayload payload = default;
            var list = value ?? (plain
                ? ListAccess.CreateOverwritten<TList, T>(length, payload.Uninitialized, plain: true)
                : ListAccess.CreateOverwritten<TList, T>(length, payload.Uninitialized));
            var span = ListAccess.Open(list, length, overwritten: true, out var buffer);
            // A derived type can obtain its backing storage from an externally supplied factory.
            payload.Read(span, ref reader, reused: value != null || typeof(TList) != typeof(List<T>));
            ListAccess.Close(list, length, buffer);
            value = list;
        }

        internal interface IFixedListPayload<T>
        {
            bool Uninitialized { get; }
            void Read(Span<T> destination, ref Reader reader, bool reused);
        }

        internal readonly struct RawListPayload<T> : IFixedListPayload<T> where T : unmanaged
        {
            public bool Uninitialized => true;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Read(Span<T> destination, ref Reader reader, bool reused) =>
                reader.ReadUnmanagedRaw(destination, fresh: !reused);
        }

        internal readonly struct SlotListPayload<T> : IFixedListPayload<T?> where T : unmanaged
        {
            public bool Uninitialized => NinoNullables<T>.Raw;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Read(Span<T?> destination, ref Reader reader, bool reused) =>
                NinoNullables<T>.ReadPrechecked(destination, ref reader,
                    reused ? NinoNullables<T>.Storage.Reused : NinoNullables<T>.Storage.Fresh);
        }

        // Preflight an existing list (including storage supplied by a derived-type factory) before
        // changing its count. A new plain list publishes the backing array only after the fused copy.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void ReadCheckedList<TList, T, TFormatter>(ref TList value, int length, ref Reader reader, bool plain)
            where TList : List<T>
            where TFormatter : struct, INinoFormatter<T>
        {
            bool raw = NinoKind<T, TFormatter>.Kind == NinoElementKind.Raw;
            int stride = NinoKind<T, TFormatter>.Stride;
            ref byte source = ref reader.UnsafeAdvance(length * stride);
            bool exact = typeof(TList) == typeof(List<T>);
            bool reused = value != null || !exact;
            if (reused && length != 0)
            {
                if (raw)
                    NinoChecks.Bools(ref source, length);
                else
                    NinoBlockCollections.Validate<T, TFormatter>(ref source, length, stride);
            }

            if (exact && CollectionViews.List)
            {
                if (value == null)
                {
                    bool uninitialized = raw;
#if NET8_0_OR_GREATER
                    uninitialized |= length > (NinoUnsafe.MinUninitializedArrayBytes - 1) / Unsafe.SizeOf<T>();
#endif
                    var created = ListAccess.CreateOverwritten<TList, T>(length, uninitialized, plain: true);
                    ref T first = ref NinoUnsafe.GetArrayDataReference(CollectionFields.Items<T>(created));
                    ReadChecked<T, TFormatter>(ref source, ref first, length, stride, false);
                    value = created;
                }
                else
                {
                    ref T first = ref ListAccess.SetCountOverwritten(value, length);
                    ReadChecked<T, TFormatter>(ref source, ref first, length, stride, true);
                }
                return;
            }

            var list = value ?? ListAccess.CreateOverwritten<TList, T>(length, uninitialized: true, plain);
            var span = ListAccess.Open(list, length, overwritten: true, out var buffer);
            ReadChecked<T, TFormatter>(ref source, ref MemoryMarshal.GetReference(span), length, stride, reused);
            ListAccess.Close(list, length, buffer);
            value = list;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void ReadChecked<T, TFormatter>(ref byte source, ref T first, int count, int stride, bool reused)
            where TFormatter : struct, INinoFormatter<T>
        {
            if (count == 0)
                return;
            if (NinoKind<T, TFormatter>.Kind == NinoElementKind.Raw)
            {
                ref byte destination = ref Unsafe.As<T, byte>(ref first);
                if (reused)
                    MemoryMarshal.CreateReadOnlySpan(ref source, count).CopyTo(MemoryMarshal.CreateSpan(ref destination, count));
                else
                    NinoChecks.CopyBools(ref destination, ref source, count, fresh: true);
            }
            else if (reused)
                NinoBlockCollections.ReadValidated<T, TFormatter>(ref source, ref first, count, stride);
            else
                NinoBlockCollections.ReadPrivate<T, TFormatter>(ref source, ref first, count, stride);
        }

        /// <summary>Reads fixed nullable slots after the length check, preserving the array's publication policy.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void ReadNullableArray<T>(ref T?[] value, int length, ref Reader reader) where T : unmanaged
        {
            if (NinoNullables<T>.Raw)
            {
                var current = value;
                var array = NinoElements.NewOrSame(current, length);
                NinoNullables<T>.ReadPrechecked(array, ref reader,
                    array == current ? NinoNullables<T>.Storage.Reused : NinoNullables<T>.Storage.Fresh);
                NinoElements.Publish(ref value, current, array);
                return;
            }

            NinoNullables<T>.ReadPrechecked(
                NinoElements.EnsureLength<T?, UnmanagedNullableFormatter<T>>(ref value, length, overwritten: true),
                ref reader);
        }

        /// <summary>Reads <paramref name="count"/> slots (not 0), their bytes checked first unless
        /// <paramref name="prechecked"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void ReadSlots<T, TFormatter>(ref T first, int count, ref Reader reader, bool prechecked)
            where TFormatter : struct, INinoFormatter<T>
        {
            if (!prechecked && (ulong)(uint)count * (uint)NinoKind.Stride<T, TFormatter>() > (uint)reader.Remaining)
                NinoThrow.EndOfData();
            default(TFormatter).ReadSlots(MemoryMarshal.CreateSpan(ref first, count), ref reader);
        }

        // The outlined value fallback cannot take the address of a caller's reader on the block fast path.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static Reader ReadEachValue<T, TFormatter>(scoped ref T item, int count, Reader reader)
            where TFormatter : struct, INinoFormatter<T>
        {
            var run = NinoRun.Unscoped(new NinoRun(ref Unsafe.As<T, byte>(ref item), count, Unsafe.SizeOf<T>(),
                NinoRun.NoKey, NinoRun.AllInUse));
            if (!RuntimeHelpers.IsReferenceOrContainsReferences<T>() &&
                NinoKind.Of<T, TFormatter>() == NinoElementKind.PerValue && NinoKind<TFormatter>.CursorItem)
                reader.UnsafeAdvance(NinoItemRuns.Read(run, default(TFormatter), ref reader.Peek(),
                    reader.Remaining, default(NinoItemRuns.InPlace)));
            // One value takes the loop: its formatter's own costs more calls than the read.
            else if (count > 1 && (RuntimeHelpers.IsReferenceOrContainsReferences<T>() ||
                      NinoKind.Of<T, TFormatter>() == NinoElementKind.PerValue) && NinoKind<TFormatter>.ReadRuns &&
                     !ShortFlatValues<T, TFormatter>(count))
                default(TFormatter).ReadRun(in run, ref reader);
            else
                ReadLoop<T, TFormatter>(ref run.First, count, Unsafe.SizeOf<T>(), ref reader);
            return reader;
        }

        /// <summary>
        /// Whether a class run takes its formatter's loop (<see cref="INinoFormatter.ReadRun"/>). A flat class's short
        /// run does not: one value, unless the loop is inlined into the run (a body of one size), or fewer than
        /// <see cref="NinoItemRuns.MinTypedReadRun"/> with a type id each, unless a dispatch has a loop for them. The
        /// set-up, or a forwarded run's virtual call, costs more than the formatter's own read.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool UseReadRun<TFormatter>(int count) where TFormatter : struct, INinoFormatter =>
            NinoKind<TFormatter>.ReadRuns &&
            (!NinoKind<TFormatter>.Flat || count >= NinoItemRuns.MinTypedReadRun ||
             NinoKind<TFormatter>.IntKeyedReadRuns ||
             (NinoKind<TFormatter>.Traits & NinoBodyTraits.Dispatches) == 0 &&
#if NET8_0_OR_GREATER
             (count > 1 || typeof(INinoFixedBody).IsAssignableFrom(typeof(TFormatter))));
#else
             (count > 1 || FixedBody<TFormatter>.Is));
#endif

#if !NET8_0_OR_GREATER
        // Asked once: Mono and IL2CPP do not fold the type test, so every run of one value would ask reflection.
        internal static class FixedBody<TFormatter>
        {
            internal static readonly bool Is = typeof(INinoFixedBody).IsAssignableFrom(typeof(TFormatter));
        }
#endif

        /// <summary>
        /// Reads a nonempty run of references for an array or list that opened its slots itself
        /// (<paramref name="fresh"/>: they are all empty, which a string's read need not look at). A short run of a
        /// base's values is one call, the hierarchy's own loop; every other run of objects takes
        /// <see cref="ReadClassElements{T,TFormatter}"/>.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void ReadReferences<T, TFormatter>(scoped ref T first, int count, ref Reader reader, bool fresh)
            where TFormatter : struct, INinoFormatter<T>
        {
            if (NinoKind<TFormatter>.ItemRows)
            {
                ReadItems<T, TFormatter>(ref first, count, ref reader, fresh);
                return;
            }

            if (UseReadRun<TFormatter>(count) && (NinoKind<TFormatter>.Traits & NinoBodyTraits.Dispatches) != 0 &&
                count <= NinoKind<TFormatter>.PrefetchThreshold)
            {
                var run = NinoRun.Unscoped(new NinoRun(ref Unsafe.As<T, byte>(ref first), count, Unsafe.SizeOf<T>(),
                    NinoRun.NoKey, NinoRun.AllInUse));
                default(TFormatter).ReadRun(in run, ref reader);
                return;
            }

            ReadClassElements<T, TFormatter>(ref first, count, ref reader);
        }

        /// <summary>
        /// Reads a nonempty class run, using the same loop or generated run hook for each collection. The loops are
        /// written out: .NET 8 inlines no helper that is generic over the class, so a run paid for a lookup and a call.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void ReadClassElements<T, TFormatter>(scoped ref T item, int count, ref Reader reader)
            where TFormatter : struct, INinoFormatter<T>
        {
            if (count > NinoKind<TFormatter>.PrefetchThreshold &&
                NinoPrefetch.TryReadRow<T, TFormatter>(ref Unsafe.As<T, byte>(ref item), count, Unsafe.SizeOf<T>(), ref reader))
                return;
            ref byte first = ref Unsafe.As<T, byte>(ref item);
            if (UseReadRun<TFormatter>(count))
            {
                var run = NinoRun.Unscoped(new NinoRun(ref first, count, Unsafe.SizeOf<T>(), NinoRun.NoKey,
                    NinoRun.AllInUse));
                default(TFormatter).ReadRun(in run, ref reader);
                return;
            }

#if NET8_0_OR_GREATER
            // Bodies that read only the data and the position share a local reader of those two: through the caller's,
            // every member loads and stores both. The rest of the reader stays behind, as x64 has no registers for it.
            // Written out here: AOT compiles a helper generic over the class once more for each type.
            if (typeof(INinoCursorBody).IsAssignableFrom(typeof(TFormatter)) && reader.Depth < NinoDepth.Inline)
            {
                Reader local = default;
                reader.CopyCursorTo(ref local);
                for (; count > 0; count--, item = ref Unsafe.Add(ref item, 1))
                    default(TFormatter).Deserialize(ref local, ref item);
                local.CopyPositionTo(ref reader);
                return;
            }
#endif
            for (; count > 0; count--, item = ref Unsafe.Add(ref item, 1))
                default(TFormatter).Deserialize(ref reader, ref item);
        }

        /// <summary>
        /// The one loop that reads a run's values one by one (the other kinds are kernels): <paramref name="count"/>
        /// entries <paramref name="stride"/> bytes apart from <paramref name="value"/>, each read in place as a run of
        /// its kind reads it (a slot as a slot). Inlined into each entry point, a run in a row stepping by a constant.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void ReadLoop<T, TFormatter>(scoped ref byte value, int count, int stride, ref Reader reader)
            where TFormatter : struct, INinoFormatter<T>
        {
            for (int left = count; left > 0; left--, value = ref Unsafe.Add(ref value, stride))
            {
                if (RuntimeHelpers.IsReferenceOrContainsReferences<T>())
                    default(TFormatter).Deserialize(ref reader, ref Unsafe.As<byte, T>(ref value));
                else
                    NinoElements.ReadOne<T, TFormatter>(ref reader, ref Unsafe.As<byte, T>(ref value));
            }
        }

        /// <summary>
        /// Whether a run of <typeparamref name="T"/>'s values is read as one block: raw values and blocks read as one
        /// (<see cref="NinoBlockCollections.ReadSize{T,TFormatter}"/>; not in Untrusted mode where their fields need
        /// checks). Their bytes are <see cref="NinoKind.Stride{T,TFormatter}"/>. A JIT-time constant.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool ScattersItems<T, TFormatter>() where TFormatter : struct, INinoFormatter<T> =>
            NinoKind.Of<T, TFormatter>() == NinoElementKind.Raw ||
            NinoKind.Of<T, TFormatter>() == NinoElementKind.Block && NinoBlockCollections.ReadSize<T, TFormatter>() > 0;
    }

    /// <summary>
    /// Copies an already bounded raw payload (#295). The checked copy never publishes a rejected value.
    /// <see cref="NinoRuns"/> spells these steps out: the additional inline level exhausted the JIT's budget
    /// for the queue read (508 to 600 bytes).
    /// </summary>
    internal static class NinoPayload
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void ReadRaw<T>(scoped ref byte destination, scoped ref byte source, int count, bool fresh,
            bool mayOverlap)
        {
            if (NinoLayout<T>.Check == NinoReadCheck.Fused)
            {
                if (count != 0)
                    NinoChecks.CopyBools(ref destination, ref source, count, fresh);
            }
            else if (NinoLayout<T>.CopiesAsIs)
                NinoUnsafe.CopyElements(ref destination, ref source, (uint)count * (uint)Unsafe.SizeOf<T>(), mayOverlap);
            else if (count != 0)
                NinoChecks.CopyValues<T>(ref destination, ref source, count, fresh);
        }
    }
}
