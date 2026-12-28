using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core.CompilerServices;

namespace Nino.Core.Internal
{
    /// <summary>Collections of values a formatter writes as blocks (<see cref="INinoFormatter{T}.BlockMap"/>).</summary>
    internal static partial class NinoBlockCollections
    {
        /// <summary>
        /// The <see cref="INinoFormatter{T}.FixedSize"/> of <typeparamref name="TFormatter"/> when its values are
        /// blocks, else -1. A JIT-time constant; -1 without a
        /// lookup for references (shared code).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int FixedSize<T, TFormatter>() where TFormatter : struct, INinoFormatter<T> =>
            !RuntimeHelpers.IsReferenceOrContainsReferences<T>() ? NinoBlockPlan<T, TFormatter>.Size : -1;

        /// <summary>
        /// <see cref="FixedSize{T, TFormatter}"/> for reads: -1 in <see cref="NinoSettings.Untrusted"/> mode for values
        /// with fields to check (<see cref="NinoLayout{T}.Checks"/>), which are then read one by one through their
        /// formatter, and checked there.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int ReadSize<T, TFormatter>() where TFormatter : struct, INinoFormatter<T> =>
            !RuntimeHelpers.IsReferenceOrContainsReferences<T>() ? NinoBlockPlan<T, TFormatter>.ReadSize : -1;

        /// <summary>Writes <paramref name="count"/> values at <paramref name="destination"/>, <paramref name="size"/>
        /// bytes apart. Use <paramref name="inlinePacked"/> from an outlined payload method, where the packed loop
        /// can share its frame without spending the collection caller's inline budget.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteAll<T, TFormatter>(ref byte destination, ref T first, int count, int size,
            bool inlinePacked = false)
            where TFormatter : struct, INinoFormatter<T>
        {
            // No blocks (FixedSize): NinoLayout.CopyToWire says why this is asked here.
            if (RuntimeHelpers.IsReferenceOrContainsReferences<T>())
                return;
            if (NinoBlockPlan<T, TFormatter>.IsMemory)
            {
                NinoUnsafe.Copy(ref destination, ref Unsafe.As<T, byte>(ref first), (uint)(count * size));
                return;
            }

#if NET8_0_OR_GREATER
            if (NinoBlockPlan<T, TFormatter>.SignedLane != null && (uint)(count - 1) < 4)
            {
                do
                {
                    default(TFormatter).WriteFixed(in first, ref destination);
                    first = ref Unsafe.Add(ref first, 1);
                    destination = ref Unsafe.Add(ref destination, size);
                } while (--count != 0);
                return;
            }

            // From here, not from WriteEach: a few groups take no longer than the frame of one more method. Asked before a
            // value alone, so that the plan's class is initialized however short the first runs are: the JIT makes
            // constants only of the fields of such a class.
            if (TryLanes<T, TFormatter, NinoWrites>(ref Unsafe.As<T, byte>(ref first), ref destination, count))
                return;
#endif
            // The field in the condition, not a local: the JIT then never imports the call for other values.
            if (NinoBlockPlan<T, TFormatter>.WritesWords && count == 1)
            {
                WriteWords<T, TFormatter>(ref Unsafe.As<T, byte>(ref first), ref destination);
                return;
            }

            if (inlinePacked)
                WritePacked<T, TFormatter>(ref first, ref destination, count);
            else
                WriteEach<T, TFormatter>(ref first, ref destination, count);
        }

        /// <summary>One value whose block (<see cref="NinoBlockPlan{T, TFormatter}.WritesWords"/>) is its first 8 to 16
        /// bytes, or those and one byte more: two words that overlap, and that byte.</summary>
        // Unsafe's own loads and stores: the process is 64-bit, and NinoUnsafe's take inlining budget from every method
        // that writes a collection.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WriteWords<T, TFormatter>(ref byte source, ref byte destination)
            where TFormatter : struct, INinoFormatter<T>
        {
            int size = NinoBlockPlan<T, TFormatter>.Size, last = NinoBlockPlan<T, TFormatter>.SingleWriteLastByte;
            int words = last == size - 1 && size <= 16 ? size : size - 1;
            Unsafe.WriteUnaligned(ref destination, Unsafe.ReadUnaligned<ulong>(ref source));
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref destination, words - 8),
                Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref source, words - 8)));
            if (words < size)
                Unsafe.Add(ref destination, words) = Unsafe.Add(ref source, last);
        }

        /// <summary>
        /// <see cref="WriteAll{T, TFormatter}"/> of values whose blocks are not laid out as in memory. Out of line: its
        /// vector paths take many locals, and inlined into a collection formatter (also where the elements are copied
        /// whole and it is never reached) they left the reader or writer of the method around it on the stack.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteEach<T, TFormatter>(ref T first, ref byte destination, int count)
            where TFormatter : struct, INinoFormatter<T> =>
            WritePacked<T, TFormatter>(ref first, ref destination, count);

        /// <summary>Writes a run whose map covers all wire bytes, including its scalar tail.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void WriteMapped<T, TFormatter>(ref byte destination, ref T first, int count)
            where TFormatter : struct, INinoFormatter<T> =>
            WritePacked<T, TFormatter>(ref first, ref destination, count, mappedTail: true);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WritePacked<T, TFormatter>(ref T first, ref byte destination, int count,
            bool mappedTail = false)
            where TFormatter : struct, INinoFormatter<T>
        {
            // The block size from its field rather than a parameter (here and in the other methods out of line): a
            // JIT-time constant.
            int size = NinoBlockPlan<T, TFormatter>.Size;
#if NET8_0_OR_GREATER
            // WriteAll has asked the lanes.
            if (mappedTail && TryLanes<T, TFormatter, NinoWrites>(ref Unsafe.As<T, byte>(ref first), ref destination, count,
                    mapped: true))
                return;
#else
            // The netstandard2.1 build (Unity, Mono): the registered kernels (NinoKernels), for runs long
            // enough to pay for the call; without any, one load and a compare that fails.
            if (NinoBlockPlan<T, TFormatter>.Kernel && count >= NinoKernelHook.MinBlocks &&
                NinoKernelHook.TryPermute(ref Unsafe.As<T, byte>(ref first), Unsafe.SizeOf<T>(), ref destination, size,
                    NinoBlockPlan<T, TFormatter>.KernelTables.ToWire, count))
                return;
#endif
            if (mappedTail)
            {
                NinoBlockPlan<T, TFormatter>.WriteMapped(ref destination, ref Unsafe.As<T, byte>(ref first), count);
                return;
            }

            // Cursors bumped by the sizes and a count down: an index scaled twice per value took 1.75 times as long
            // as the cursors (1,000 dictionary entries without hardware intrinsics).
            for (; count > 0; count--)
            {
                default(TFormatter).WriteFixed(in first, ref destination);
                first = ref Unsafe.Add(ref first, 1);
                destination = ref Unsafe.Add(ref destination, size);
            }
        }

        /// <summary>
        /// <see cref="ReadAll{T, TFormatter}"/> into storage the caller of the read can reach: values whose checks are
        /// part of the copy are checked first, so that rejected data changes nothing.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ReadReachable<T, TFormatter>(ref byte source, ref T first, int count, int size)
            where TFormatter : struct, INinoFormatter<T>
        {
            if (NinoBlockPlan<T, TFormatter>.Check == NinoReadCheck.Fused)
            {
                Validate<T, TFormatter>(ref source, count, size);
                ReadValidated<T, TFormatter>(ref source, ref first, count, size);
                return;
            }

            ReadAll<T, TFormatter>(ref source, ref first, count, size);
        }

        /// <summary>Reads <paramref name="count"/> values from <paramref name="source"/>, <paramref name="size"/> bytes
        /// apart, into storage that is dropped or emptied when the data is rejected part way.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ReadAll<T, TFormatter>(ref byte source, ref T first, int count, int size)
            where TFormatter : struct, INinoFormatter<T>
        {
            if (NinoBlockPlan<T, TFormatter>.Check == NinoReadCheck.Fused)
            {
                ReadPrivate<T, TFormatter>(ref source, ref first, count, size);
                return;
            }

            if (NinoBlockPlan<T, TFormatter>.Rejects)
            {
                ReadRejecting<T, TFormatter>(ref source, ref first, count, size);
                return;
            }

            ReadUnchecked<T, TFormatter>(ref source, ref first, count, size);
        }

        /// <summary><see cref="ReadAll{T, TFormatter}"/> itself.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ReadUnchecked<T, TFormatter>(ref byte source, ref T first, int count, int size)
            where TFormatter : struct, INinoFormatter<T>
        {
            if (NinoBlockPlan<T, TFormatter>.IsMemory)
            {
                // The bools of the blocks first: the copy moves their bytes without a look, where the lanes and ReadBlock
                // check what they read (null for values without bools, and the test folds away).
                if (NinoBlockPlan<T, TFormatter>.Bools != null)
                    CheckBools<T, TFormatter>(ref source, count);
                NinoUnsafe.CopyToNew(ref Unsafe.As<T, byte>(ref first), ref source, (uint)(count * size));
                return;
            }

#if NET8_0_OR_GREATER
            // As WriteAll. Every byte of the values is written, padding as 0, here and in ReadOne, so that an array of them
            // can be allocated uninitialized.
            if (TryLanes<T, TFormatter, NinoReads>(ref source, ref Unsafe.As<T, byte>(ref first), count))
                return;
#endif
            ReadEach<T, TFormatter>(ref source, ref first, count);
        }

        /// <summary>
        /// <see cref="ReadAll{T, TFormatter}"/> of values whose read can reject the data after it has written some
        /// (<see cref="NinoBlockPlan{T, TFormatter}.Rejects"/>: a bool other than 0 or 1, found by the strided pass, by
        /// the groups that check them as they go, or by ReadBlock): the values are cleared when it does. New arrays of
        /// blocks are allocated uninitialized (<see cref="NinoElements.CopiedWhole{T, TFormatter}"/>), and one already
        /// in the caller's object (read into an existing value) must not keep stale heap memory. Here, out of line,
        /// rather than in the formatters, which recurse through nested collections (their Debug frames grew past a
        /// 1 MB stack). A finally, not a catch that rethrows (see NinoCollections.ReadRented).
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ReadRejecting<T, TFormatter>(ref byte source, ref T first, int count, int size)
            where TFormatter : struct, INinoFormatter<T>
        {
            bool read = false;
            try
            {
                ReadUnchecked<T, TFormatter>(ref source, ref first, count, size);
                read = true;
            }
            finally
            {
                if (!read)
                    Unsafe.InitBlockUnaligned(ref Unsafe.As<T, byte>(ref first), 0,
                        (uint)count * (uint)Unsafe.SizeOf<T>());
            }
        }

        /// <summary>
        /// Throws if a bool of the <paramref name="count"/> blocks at <paramref name="source"/>
        /// (<see cref="NinoBlockPlan{T, TFormatter}.Bools"/>) is neither 0 nor 1.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void CheckBools<T, TFormatter>(ref byte source, int count)
            where TFormatter : struct, INinoFormatter<T>
        {
            int size = NinoBlockPlan<T, TFormatter>.Size;
            foreach (int at in NinoBlockPlan<T, TFormatter>.Bools)
                NinoChecks.Bools(ref Unsafe.Add(ref source, at), count, size);
        }

        /// <summary>
        /// <see cref="ReadAll{T, TFormatter}"/> of values whose blocks are not laid out as in memory, out of line as
        /// <see cref="WriteEach{T, TFormatter}"/>.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ReadEach<T, TFormatter>(ref byte source, ref T first, int count)
            where TFormatter : struct, INinoFormatter<T>
        {
#if !NET8_0_OR_GREATER
            // As in WritePacked.
            if (NinoBlockPlan<T, TFormatter>.Kernel && count >= NinoKernelHook.MinBlocks && ReadKernel<T, TFormatter>(
                    ref source, ref first, count))
                return;
#endif
            ReadTail<T, TFormatter>(ref source, ref first, count, NinoBlockPlan<T, TFormatter>.Size);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ReadTail<T, TFormatter>(ref byte source, ref T first, int count, int size)
            where TFormatter : struct, INinoFormatter<T>
        {
            // By references, not by an index: 11 instructions a (byte, int) instead of 17.
            for (; count > 0; count--)
            {
                ReadOne<T, TFormatter>(ref source, ref first);
                source = ref Unsafe.Add(ref source, size);
                first = ref Unsafe.Add(ref first, 1);
            }
        }

        /// <summary>
        /// One value read through its formatter, which writes its fields: a padded value is cleared first, so that
        /// every byte of the destination is written, as the vector paths write it (padding as zero). New arrays read
        /// as blocks are allocated uninitialized (<see cref="NinoElements.CopiedWhole{T, TFormatter}"/>), and no stale
        /// byte of the heap may show through their padding.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ReadOne<T, TFormatter>(ref byte source, ref T value)
            where TFormatter : struct, INinoFormatter<T>
        {
            if (NinoBlockPlan<T, TFormatter>.Size < Unsafe.SizeOf<T>() || NinoBlockPlan<T, TFormatter>.Check == NinoReadCheck.Fused)
                Unsafe.InitBlockUnaligned(ref Unsafe.As<T, byte>(ref value), 0, (uint)Unsafe.SizeOf<T>());
            default(TFormatter).ReadBlock(ref value, ref source);
        }

#if !NET8_0_OR_GREATER
        /// <summary>
        /// <see cref="ReadEach{T, TFormatter}"/> by the registered kernels: false (nothing read) without any. The
        /// kernel moves bytes without a look, where ReadBlock checks the bools, so they are checked first (as the
        /// vector paths of the .NET 8 builds do).
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool ReadKernel<T, TFormatter>(ref byte source, ref T first, int count)
            where TFormatter : struct, INinoFormatter<T>
        {
            if (!NinoKernelHook.HasPermute)
                return false;
            int size = NinoBlockPlan<T, TFormatter>.Size;
            var bools = NinoBlockPlan<T, TFormatter>.KernelTables.Bools;
            if (bools != null)
                foreach (int at in bools)
                    NinoChecks.Bools(ref Unsafe.Add(ref source, at), count, size);
            return NinoKernelHook.TryPermute(ref source, size, ref Unsafe.As<T, byte>(ref first), Unsafe.SizeOf<T>(),
                NinoBlockPlan<T, TFormatter>.KernelTables.ToMemory, count);
        }

#endif

        /// <summary>Fills a checked run whose storage is private and whose length has been validated.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void ReadPrivate<T, TFormatter>(ref byte source, ref T first, int count, int size)
            where TFormatter : struct, INinoFormatter<T>
        {
#if NET8_0_OR_GREATER
            if (count >= 2 && TryMoveSigned<T, TFormatter, NinoCheckedCopy>(ref source, ref first, count))
                return;
#endif
            ReadSignedTail<T, TFormatter>(ref source, ref first, count, size);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ReadSignedTail<T, TFormatter>(ref byte source, ref T first, int count, int size)
            where TFormatter : struct, INinoFormatter<T> =>
            ReadTail<T, TFormatter>(ref source, ref first, count, size);

        /// <summary>Fills caller storage after <see cref="Validate{T, TFormatter}"/> accepted the whole run.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void ReadValidated<T, TFormatter>(ref byte source, ref T first, int count, int size)
            where TFormatter : struct, INinoFormatter<T>
        {
            ref byte target = ref Unsafe.As<T, byte>(ref first);
            if (NinoUnsafe.Overlap(ref source, (nuint)(uint)count * (uint)size, ref target,
                    (nuint)(uint)count * (uint)Unsafe.SizeOf<T>()))
            {
                // The widening stores could otherwise clobber wire bytes not yet read.
                var copy = MemoryMarshal.CreateReadOnlySpan(ref source, count * size).ToArray();
                source = ref NinoUnsafe.GetArrayDataReference(copy);
            }
#if NET8_0_OR_GREATER
            if (count >= 2 && TryMoveSigned<T, TFormatter, NinoUncheckedCopy>(ref source, ref first, count))
                return;
#endif
            ReadTail<T, TFormatter>(ref source, ref first, count, size);
        }

        /// <summary>Checks a complete block run before a read can change caller-owned storage.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void Validate<T, TFormatter>(ref byte source, int count, int stride)
            where TFormatter : struct, INinoFormatter<T>
        {
            // Nothing is stored but the values read alone, one over the other.
            T value = default;
#if NET8_0_OR_GREATER
            if (count >= 2 && TryMoveSigned<T, TFormatter, NinoCheckOnly>(ref source, ref value, count))
                return;
#endif
            for (int i = 0; i < count; i++)
                default(TFormatter).ReadBlock(ref value, ref Unsafe.Add(ref source, (nint)i * stride));
        }
    }
}
