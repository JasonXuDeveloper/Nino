using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core.CompilerServices;
#if NET8_0_OR_GREATER
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
#endif

namespace Nino.Core.Internal
{
    /// <summary>Collections of values a formatter writes as blocks (<see cref="INinoFormatter{T}.BlockMap"/>).</summary>
    internal static partial class NinoBlockCollections
    {
#if NET8_0_OR_GREATER
        private const int MaxShortRun = 64;
        // Use the shorter x64 setup from three eight-value groups through 8 KiB of eight-byte values.
        private const int MinCompactRun = 24, MaxCompactRun = 1024;

        /// <summary>
        /// The bits of an Arm64 lookup plan (<see cref="NinoBlockPlan{T, TFormatter}.WireTables64"/>): from bit
        /// <see cref="TableBits"/> times q, quarter q's table (two bits its first quarter, two its quarters less one);
        /// bit <see cref="Written"/> + q, whether quarter q is stored; bit <see cref="Loaded"/> + k, whether quarter
        /// k is loaded.
        /// </summary>
        internal const int TableBits = 4, Written = 16, Loaded = 20;

#endif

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
            if (NinoBlockPlan<T, TFormatter>.IsMemory)
            {
                NinoUnsafe.Copy(ref destination, ref Unsafe.As<T, byte>(ref first), (uint)(count * size));
                return;
            }

#if NET8_0_OR_GREATER
            if (NinoBlockPlan<T, TFormatter>.WholeSignedLane && (uint)(count - 1) < 4)
            {
                WriteOneByOne<T, TFormatter>(ref destination, ref first, count, size);
                return;
            }

            if (Avx512F.IsSupported && NinoBlockPlan<T, TFormatter>.Groups)
            {
                int group = NinoBlockPlan<T, TFormatter>.Group;
                if (count == 2 * group && NinoBlockPlan<T, TFormatter>.LastGroup(count) == group)
                {
                    WriteTwoGroups<T, TFormatter>(ref Unsafe.As<T, byte>(ref first), ref destination, group, size);
                    return;
                }
            }

            if (NinoBlockPlan<T, TFormatter>.UsesTripletWords(count))
            {
                WriteTripletWords<T, TFormatter>(ref Unsafe.As<T, byte>(ref first), ref destination, count);
                return;
            }

            if (X86Base.X64.IsSupported && Avx2.IsSupported && Unsafe.SizeOf<T>() == 8 && size == 5 &&
                (uint)(count - MinCompactRun) <= MaxCompactRun - MinCompactRun && NinoBlockPlan<T, TFormatter>.Shuffles)
            {
                ref byte source = ref Unsafe.As<T, byte>(ref first);
                if (Avx512Vbmi.IsSupported)
                {
                    WriteCompactPermutes<T, TFormatter>(ref source, ref destination, count);
                    return;
                }
                if (NinoBlockPlan<T, TFormatter>.LanePlan<NinoWrites>.SixValuesPerStore)
                {
                    WriteCompactLanes<T, TFormatter>(ref source, ref destination, count);
                    return;
                }
            }

            if (NinoBlockPlan<T, TFormatter>.IsPrefix || NinoBlockPlan<T, TFormatter>.ShortPermutes)
            {
                if ((uint)(count - 1) < MaxShortRun)
                {
                    MoveShort<T, TFormatter, NinoWrites>(ref Unsafe.As<T, byte>(ref first), ref destination, count);
                    return;
                }
            }
            else
#endif
            if (NinoUnsafe.Is64Bit && count == 1)
            {
                int last = NinoBlockPlan<T, TFormatter>.SingleWriteLastByte;
                if (last >= 0)
                {
                    ref byte source = ref Unsafe.As<T, byte>(ref first);
                    NinoUnsafe.Write(ref destination, NinoUnsafe.Read<ulong>(ref source, 0));
                    // Both word stores stay inside the 8- to 16-byte prefix.
                    int tail = size - 1;
                    int second = tail - 8;
                    NinoUnsafe.Write(ref destination, second, NinoUnsafe.Read<ulong>(ref source, second));
                    Unsafe.Add(ref destination, tail) = Unsafe.Add(ref source, last);
                    return;
                }
            }

            if (inlinePacked)
                WritePacked<T, TFormatter>(ref first, ref destination, count);
            else
                WriteEach<T, TFormatter>(ref first, ref destination, count);
        }

        /// <summary>
        /// <see cref="WriteAll{T, TFormatter}"/> of values whose blocks are not laid out as in memory. Out of line: its
        /// vector paths take many locals, and inlined into a collection formatter (also where the elements are copied
        /// whole and it is never reached) they left the reader or writer of the method around it on the stack.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteEach<T, TFormatter>(ref T first, ref byte destination, int count)
            where TFormatter : struct, INinoFormatter<T>
        {
#if NET8_0_OR_GREATER
            if (X86Base.X64.IsSupported && Avx2.IsSupported && count >= MaxShortRun &&
                NinoBlockPlan<T, TFormatter>.IsPrefix &&
                !NinoBlockPlan<T, TFormatter>.Groups && NinoBlockPlan<T, TFormatter>.PerPair == 0)
            {
                WriteAvx2Prefix<T, TFormatter>(ref Unsafe.As<T, byte>(ref first), ref destination, count);
                return;
            }
#endif
            WritePacked<T, TFormatter>(ref first, ref destination, count);
        }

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
            // JIT-time constant, so the divisions by it (LastVector) and the multiplications are shifts and adds.
            int size = NinoBlockPlan<T, TFormatter>.Size;
            int i = 0;
#if NET8_0_OR_GREATER
            // A group of values at a time, as full vectors of blocks: one two-source permute and one store each, none
            // overlapping (Groups).
            if (NinoBlockPlan<T, TFormatter>.Groups && NinoBlockPlan<T, TFormatter>.LastGroup(count) >= NinoBlockPlan<T, TFormatter>.Group)
            {
                WriteGroups<T, TFormatter>(ref Unsafe.As<T, byte>(ref first), ref destination, count);
                i = NinoBlockPlan<T, TFormatter>.LastGroup(count) + NinoBlockPlan<T, TFormatter>.Group;
                if (i == count)
                    return;
            }
#if NET10_0_OR_GREATER
            // Long runs of prefixes as the whole vectors of their packed bytes. IsDynamicCodeSupported, part of
            // PrefixVectors, again: a constant to NativeAOT, which then leaves the writer out.
            else if (AdvSimd.Arm64.IsSupported && NinoBlockPlan<T, TFormatter>.PrefixVectors &&
                     RuntimeFeature.IsDynamicCodeSupported && count >= MinPrefixVectorRun)
            {
                WritePrefixVectors<T, TFormatter>(ref Unsafe.As<T, byte>(ref first), ref destination, count);
                return;
            }
#endif
            // Without AVX-512, a group of values at a time, each 16-byte lane shuffled from one or two loads (Lanes).
            else if (NinoBlockPlan<T, TFormatter>.LanePlan<NinoWrites>.Worth(count))
            {
                if (Avx2.IsSupported)
                    Lanes<T, TFormatter, NinoWrites, Vector256<byte>>(ref Unsafe.As<T, byte>(ref first), ref destination,
                        count, mappedTail);
                else
                    Lanes<T, TFormatter, NinoWrites, Vector128<byte>>(ref Unsafe.As<T, byte>(ref first), ref destination,
                        count, mappedTail);
                return;
            }

            // Several values as 64 bytes, their bytes moved to their places in the block by one 64-byte byte permute.
            if (NinoBlockPlan<T, TFormatter>.Permutes)
                i += PermuteRun<T, TFormatter, NinoWrites>(ref Unsafe.As<T, byte>(ref Unsafe.Add(ref first, i)),
                    ref Unsafe.Add(ref destination, (nint)i * size),
                    NinoBlockPlan<T, TFormatter>.LastVector(count, size, 64) - i);

            // Values of more than 16 bytes with AVX-512 VBMI: several at a time from 128 bytes of their memory by one
            // two-source permute; the tail written is overwritten by the next one, as with Permute64.
            if (Avx512Vbmi.IsSupported && NinoBlockPlan<T, TFormatter>.PerPair > 0)
                i = WritePairs<T, TFormatter>(ref Unsafe.As<T, byte>(ref first), ref destination, i, count);

            // Then each value as one 16-byte vector, by one shuffle. The last values, whose vector would reach past
            // the end of either side, one item at a time.
            if (NinoBlockPlan<T, TFormatter>.Shuffles)
            {
                var toWire = NinoBlockPlan<T, TFormatter>.ToWire;
                int last = NinoBlockPlan<T, TFormatter>.LastVector(count, size, 16);
                if (i <= last)
                {
                    // Cursors bumped by the sizes, and a count down to zero: no multiplications per value.
                    ref byte from = ref Unsafe.As<T, byte>(ref Unsafe.Add(ref first, i));
                    ref byte to = ref Unsafe.Add(ref destination, (nint)i * size);
                    int n = last - i + 1;
                    do
                    {
                        NinoBlockPlan<T, TFormatter>.Shuffle(Vector128.LoadUnsafe(ref from), toWire).StoreUnsafe(ref to);
                        from = ref Unsafe.Add(ref from, Unsafe.SizeOf<T>());
                        to = ref Unsafe.Add(ref to, size);
                    } while (--n != 0);

                    i = last + 1;
                }
            }
#else
            // The netstandard2.1 build (Unity, Mono): the registered kernels (NinoKernels), for runs long
            // enough to pay for the call; without any, one load and a compare that fails.
            if (NinoBlockPlan<T, TFormatter>.Kernel && count >= NinoKernelHook.MinBlocks &&
                NinoKernelHook.TryPermute(ref Unsafe.As<T, byte>(ref first), Unsafe.SizeOf<T>(), ref destination, size,
                    NinoBlockPlan<T, TFormatter>.KernelTables.ToWire, count))
                return;
#endif
            if (i < count)
            {
                ref T from = ref Unsafe.Add(ref first, i);
                ref byte to = ref Unsafe.Add(ref destination, (nint)i * size);
                if (mappedTail)
                    NinoBlockPlan<T, TFormatter>.WriteMapped(ref to, ref Unsafe.As<T, byte>(ref from), count - i);
                else
                    WriteOneByOne<T, TFormatter>(ref to, ref from, count - i, size);
            }
        }

        /// <summary>
        /// Writes <paramref name="count"/> blocks no kernel takes, one by one through their formatter: the end of a
        /// run. <see cref="CachedFormatter{T}"/> hands them all to the formatter it stands for, in one virtual call
        /// where that is one (#638).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void WriteOneByOne<T, TFormatter>(ref byte destination, ref T first, int count, int size)
            where TFormatter : struct, INinoFormatter<T>
        {
            if (count <= 0)
                return;
            // A test of types: nothing is left of it for any other formatter.
            if (typeof(TFormatter) == typeof(CachedFormatter<T>))
            {
                NinoTopFormatter<T>.Formatter.WriteBlocks(ref first, count, ref destination);
                return;
            }

            // Cursors bumped by the sizes and a count down: an index scaled twice per value took 1.75 times as long
            // as the cursors (1,000 dictionary entries without hardware intrinsics).
            do
            {
                default(TFormatter).WriteFixed(in first, ref destination);
                first = ref Unsafe.Add(ref first, 1);
                destination = ref Unsafe.Add(ref destination, size);
            } while (--count != 0);
        }

        /// <summary>
        /// <see cref="WriteOneByOne{T, TFormatter}"/> for objects of a fixed size, none of them null. It asks nothing
        /// about their type, <see cref="NinoUnsafe.IsNull{T}"/> neither: .NET 8 does not inline a method that does into
        /// code shared over classes, where every object then took a call and a lookup (1.8 times the instructions of 32
        /// of them). So the caller, which is compiled for the type, asks for <see cref="CachedFormatter{T}"/>.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void WriteObjects<T, TFormatter>(ref byte destination, ref T first, int count, int size)
            where TFormatter : struct, INinoFormatter<T>
        {
            if (count <= 0)
                return;
            // The cursor moves right behind its load and the count goes down to zero: Arm64 does the one in the load
            // and the other in the branch. Moved at the loop's end, with a test for more than zero, they took two
            // instructions more per object.
            do
            {
                // Read once: another thread may take it out meanwhile.
                var value = first;
                first = ref Unsafe.Add(ref first, 1);
                if (value == null)
                    NinoThrow.ModifiedDuringWrite();
                default(TFormatter).WriteFixed(in value, ref destination);
                destination = ref Unsafe.Add(ref destination, size);
            } while (--count != 0);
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
#if NET8_0_OR_GREATER
            if (NinoBlockPlan<T, TFormatter>.PairedBoolShuffle && count >= 8)
            {
                ReadPairedShuffles<T, TFormatter>(ref source, ref first, count, size);
                return;
            }
#endif
            // The bools of the blocks first: the copy and the vector paths move their bytes without a look, where
            // ReadBlock checks them (null for values without bools, and the test folds away).
            if (NinoBlockPlan<T, TFormatter>.Bools != null && NeedsBoolPrepass<T, TFormatter>(count))
                CheckBools<T, TFormatter>(ref source, count);
            if (NinoBlockPlan<T, TFormatter>.IsMemory)
            {
                NinoUnsafe.CopyToNew(ref Unsafe.As<T, byte>(ref first), ref source, (uint)(count * size));
                return;
            }

#if NET8_0_OR_GREATER
            if (Avx2.IsSupported && count >= 8 && NinoBlockPlan<T, TFormatter>.IsPrefix &&
                (count < MaxShortRun || !(Avx512Vbmi.IsSupported && NinoSimd.Prefer512)))
            {
                ReadAvx2Prefix<T, TFormatter>(ref source, ref Unsafe.As<T, byte>(ref first), count);
                return;
            }
            if ((NinoBlockPlan<T, TFormatter>.IsPrefix || NinoBlockPlan<T, TFormatter>.ShortPermutes) &&
                (uint)(count - 1) < MaxShortRun)
            {
                MoveShort<T, TFormatter, NinoReads>(ref source, ref Unsafe.As<T, byte>(ref first), count);
                return;
            }
#endif
            ReadEach<T, TFormatter>(ref source, ref first, count);
        }

#if NET8_0_OR_GREATER
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void MoveShort<T, TFormatter, TDirection>(ref byte source, ref byte destination, int count)
            where TFormatter : struct, INinoFormatter<T>
            where TDirection : struct, INinoDirection
        {
            if (NinoBlockPlan<T, TFormatter>.IsPrefix)
                CopyPrefix<T, TFormatter, TDirection>(ref source, ref destination, count);
            else
                PermuteShort<T, TFormatter, TDirection>(ref source, ref destination, count);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ReadAvx2Prefix<T, TFormatter>(ref byte source, ref byte destination, int count)
            where TFormatter : struct, INinoFormatter<T>
        {
            int size = NinoBlockPlan<T, TFormatter>.Size;
            var keep = NinoBlockPlan<T, TFormatter>.Avx2PrefixKeep;
            // Leave at least one more value after the pair so both loads stay inside the input.
            while (count > 2)
            {
                var first = Vector256.LoadUnsafe(ref source) & keep;
                var second = Vector256.LoadUnsafe(ref source, (nuint)size) & keep;
                first.StoreUnsafe(ref destination);
                second.StoreUnsafe(ref destination, 32);
                source = ref Unsafe.Add(ref source, 2 * size);
                destination = ref Unsafe.Add(ref destination, 64);
                count -= 2;
            }
            if (count == 2)
            {
                // The final value still makes one full-width load safe.
                (Vector256.LoadUnsafe(ref source) & keep).StoreUnsafe(ref destination);
                source = ref Unsafe.Add(ref source, size);
                destination = ref Unsafe.Add(ref destination, 32);
            }

            // The last value has no readable bytes beyond its prefix.
            var low = Vector128.LoadUnsafe(ref source);
            var high = Vector128.LoadUnsafe(ref source, (nuint)(size - 16));
            var tail = NinoBlockPlan<T, TFormatter>.PrefixTail;
            low.StoreUnsafe(ref destination);
            (Ssse3.IsSupported ? Ssse3.Shuffle(high, tail) : Vector128.Shuffle(high, tail)).StoreUnsafe(ref destination, 16);
        }

        /// <summary>Copies a 32-byte value's wire prefix, with the last block bounded by the reservation.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteAvx2Prefix<T, TFormatter>(ref byte source, ref byte destination, int count)
            where TFormatter : struct, INinoFormatter<T>
        {
            int size = NinoBlockPlan<T, TFormatter>.Size;
            // Read a batch before its overlapping stores. The following block covers each extra byte.
            while (count > 8)
            {
                var a = Vector256.LoadUnsafe(ref source);
                var b = Vector256.LoadUnsafe(ref source, 32);
                var c = Vector256.LoadUnsafe(ref source, 64);
                var d = Vector256.LoadUnsafe(ref source, 96);
                var e = Vector256.LoadUnsafe(ref source, 128);
                var f = Vector256.LoadUnsafe(ref source, 160);
                var g = Vector256.LoadUnsafe(ref source, 192);
                var h = Vector256.LoadUnsafe(ref source, 224);
                a.StoreUnsafe(ref destination);
                b.StoreUnsafe(ref destination, (nuint)size);
                c.StoreUnsafe(ref destination, (nuint)(2 * size));
                d.StoreUnsafe(ref destination, (nuint)(3 * size));
                e.StoreUnsafe(ref destination, (nuint)(4 * size));
                f.StoreUnsafe(ref destination, (nuint)(5 * size));
                g.StoreUnsafe(ref destination, (nuint)(6 * size));
                h.StoreUnsafe(ref destination, (nuint)(7 * size));
                source = ref Unsafe.Add(ref source, 256);
                destination = ref Unsafe.Add(ref destination, 8 * size);
                count -= 8;
            }
            CopyPrefix<T, TFormatter, NinoWrites>(ref source, ref destination, count);
        }

#if NET10_0_OR_GREATER
        /// <summary>
        /// The values from which <see cref="WritePrefixVectors{T, TFormatter}"/> writes a run. Its first and last rounds
        /// overlap others: at another address each call, 29-byte blocks took 121 cycles in groups and 127 as whole
        /// vectors for 80 values, 194 and 187 for 128, 330 and 272 for 200 (Apple M4).
        /// </summary>
        private const int MinPrefixVectorRun = 128;

        // The values of a round, and the byte of their memory its loads are addressed from: the middle, which each of
        // them reaches with an immediate offset.
        private const int VectorRound = 16, VectorMiddle = VectorRound * 32 / 2;

        /// <summary>
        /// Writes 32-byte values whose blocks are their first <see cref="NinoBlockPlan{T, TFormatter}.Size"/> bytes:
        /// sixteen blocks are as many whole vectors as a block has bytes, each of them bytes of one value or the end of
        /// one and the start of the next. A store per vector, none overlapping, where a group of at most four vectors
        /// leaves the end of its last one to the next group.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WritePrefixVectors<T, TFormatter>(ref byte source, ref byte destination, int count)
            where TFormatter : struct, INinoFormatter<T>
        {
            int size = NinoBlockPlan<T, TFormatter>.Size;
            // The first round, those whose stores start on a boundary, the one that ends the run. What two rounds share
            // is written twice, the same bytes.
            ref byte lastSource = ref Unsafe.Add(ref source, (nint)(count - VectorRound) * 32);
            ref byte last = ref Unsafe.Add(ref destination, (nint)(count - VectorRound) * size);
            nint step = VectorRound - PastBoundary(ref destination, size, 16);
            nint sourceStep = step * 32, destinationStep = step * size;
            while (true)
            {
                ref byte middle = ref Unsafe.Add(ref source, VectorMiddle);
                StoreWireVectors<T, TFormatter>(ref middle, ref destination, 0);
                StoreWireVectors<T, TFormatter>(ref middle, ref destination, 2);
                StoreWireVectors<T, TFormatter>(ref middle, ref destination, 4);
                StoreWireVectors<T, TFormatter>(ref middle, ref destination, 6);
                StoreWireVectors<T, TFormatter>(ref middle, ref destination, 8);
                StoreWireVectors<T, TFormatter>(ref middle, ref destination, 10);
                StoreWireVectors<T, TFormatter>(ref middle, ref destination, 12);
                StoreWireVectors<T, TFormatter>(ref middle, ref destination, 14);
                StoreWireVectors<T, TFormatter>(ref middle, ref destination, 16);
                StoreWireVectors<T, TFormatter>(ref middle, ref destination, 18);
                StoreWireVectors<T, TFormatter>(ref middle, ref destination, 20);
                StoreWireVectors<T, TFormatter>(ref middle, ref destination, 22);
                StoreWireVectors<T, TFormatter>(ref middle, ref destination, 24);
                StoreWireVectors<T, TFormatter>(ref middle, ref destination, 26);
                StoreWireVectors<T, TFormatter>(ref middle, ref destination, 28);
                StoreWireVectors<T, TFormatter>(ref middle, ref destination, 30);
                if (!Unsafe.IsAddressLessThan(ref destination, ref last))
                    return;
                source = ref Unsafe.Add(ref source, sourceStep);
                destination = ref Unsafe.Add(ref destination, destinationStep);
                sourceStep = VectorRound * 32;
                destinationStep = VectorRound * size;
                if (Unsafe.IsAddressGreaterThan(ref destination, ref last))
                {
                    source = ref lastSource;
                    destination = ref last;
                }
            }
        }

        /// <summary>Stores vectors <paramref name="k"/> and k + 1 of a round, those of the two it has.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void StoreWireVectors<T, TFormatter>(ref byte middle, ref byte destination, int k)
            where TFormatter : struct, INinoFormatter<T>
        {
            if (k >= NinoBlockPlan<T, TFormatter>.Size)
                return;
            var first = WireVector<T, TFormatter>(ref middle, k);
            if (k + 1 < NinoBlockPlan<T, TFormatter>.Size)
            {
                // Before the first store, so that the two are one instruction.
                var second = WireVector<T, TFormatter>(ref middle, k + 1);
                first.StoreUnsafe(ref destination, (nuint)(16 * k));
                second.StoreUnsafe(ref destination, (nuint)(16 * k + 16));
            }
            else
                first.StoreUnsafe(ref destination, (nuint)(16 * k));
        }

        /// <summary>Vector <paramref name="k"/> of the packed blocks of a round.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<byte> WireVector<T, TFormatter>(ref byte middle, int k)
            where TFormatter : struct, INinoFormatter<T>
        {
            int size = NinoBlockPlan<T, TFormatter>.Size;
            int value = 16 * k / size * 32 - VectorMiddle, start = 16 * k % size;
            int fromNext = start + 16 - size;
            if (fromNext <= 0)
                return Vector128.LoadUnsafe(ref Unsafe.Add(ref middle, value + start));
#pragma warning disable CA1857 // The count is a constant to the JITs PrefixVectors asks for, not to C#.
            return AdvSimd.ExtractVector128(Vector128.LoadUnsafe(ref Unsafe.Add(ref middle, value + size - 16)),
                Vector128.LoadUnsafe(ref Unsafe.Add(ref middle, value + 32)), (byte)fromNext);
#pragma warning restore CA1857
        }
#endif

        // A short run can copy each contiguous prefix directly. On read the omitted tail is initialized too,
        // including in a new uninitialized array. The caller has already bounded both ranges.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void CopyPrefix<T, TFormatter, TDirection>(ref byte source, ref byte destination, int count)
            where TFormatter : struct, INinoFormatter<T>
            where TDirection : struct, INinoDirection
        {
            int size = NinoBlockPlan<T, TFormatter>.Size;
            bool write = typeof(TDirection) == typeof(NinoWrites);
            bool wide = write && X86Base.X64.IsSupported && Avx2.IsSupported;
            if (!write && NinoSimd.HasArm64 && count > 1)
            {
                var lanes = Vector128.Create((byte)0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15);
                var keep = Vector128.LessThan(lanes, Vector128.Create((byte)(size - 16)));
                // The next value makes a full second load safe. Mask off its bytes before storing.
                while (count > 2)
                {
                    var first = Vector128.LoadUnsafe(ref source);
                    var last = Vector128.LoadUnsafe(ref source, 16) & keep;
                    var nextFirst = Vector128.LoadUnsafe(ref source, (nuint)size);
                    var nextLast = Vector128.LoadUnsafe(ref source, (nuint)(size + 16)) & keep;
                    first.StoreUnsafe(ref destination);
                    last.StoreUnsafe(ref destination, 16);
                    nextFirst.StoreUnsafe(ref destination, 32);
                    nextLast.StoreUnsafe(ref destination, 48);
                    source = ref Unsafe.Add(ref source, 2 * size);
                    destination = ref Unsafe.Add(ref destination, 64);
                    count -= 2;
                }
            }
            if (wide)
            {
                // A full 32-byte store overlaps the following block by less than 16 bytes. That block
                // overwrites the overlap. The last block still takes the two bounded 16-byte stores.
                while (--count != 0)
                {
                    Vector256.LoadUnsafe(ref source).StoreUnsafe(ref destination);
                    source = ref Unsafe.Add(ref source, 32);
                    destination = ref Unsafe.Add(ref destination, size);
                }
            }
            else if (write && AdvSimd.Arm64.IsSupported)
            {
                // A pair of loads and stores copies a whole value. Keep the final store within the reservation.
                while (count > 2)
                {
                    CopyArmPrefixBlock(ref source, ref destination);
                    CopyArmPrefixBlock(ref Unsafe.Add(ref source, 32), ref Unsafe.Add(ref destination, size));
                    source = ref Unsafe.Add(ref source, 64);
                    destination = ref Unsafe.Add(ref destination, 2 * size);
                    count -= 2;
                }
                if (count > 1)
                {
                    CopyArmPrefixBlock(ref source, ref destination);
                    source = ref Unsafe.Add(ref source, 32);
                    destination = ref Unsafe.Add(ref destination, size);
                    count--;
                }
            }
            var mask = NinoBlockPlan<T, TFormatter>.PrefixTail;
            do
            {
                var first = Vector128.LoadUnsafe(ref source);
                var last = Vector128.LoadUnsafe(ref source, (nuint)(size - 16));
                first.StoreUnsafe(ref destination);
                if (write)
                    last.StoreUnsafe(ref destination, (nuint)(size - 16));
                else
                    NinoBlockPlan<T, TFormatter>.Shuffle(last, mask).StoreUnsafe(ref destination, 16);
                source = ref Unsafe.Add(ref source, write ? 32 : size);
                destination = ref Unsafe.Add(ref destination, write ? size : 32);
            } while (!wide && --count != 0);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void CopyArmPrefixBlock(ref byte source, ref byte destination)
        {
            var first = Vector128.LoadUnsafe(ref source);
            var second = Vector128.LoadUnsafe(ref source, 16);
            first.StoreUnsafe(ref destination);
            second.StoreUnsafe(ref destination, 16);
        }
#endif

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

        /// <summary>Whether the selected block read can move bytes without checking their bools.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool NeedsBoolPrepass<T, TFormatter>(int count) where TFormatter : struct, INinoFormatter<T>
        {
#if NET8_0_OR_GREATER
            if (NinoBlockPlan<T, TFormatter>.IsMemory || NinoBlockPlan<T, TFormatter>.Shuffles)
                return true;

            if (NinoBlockPlan<T, TFormatter>.ReadPlan<NinoPhase0>.Enabled &&
                NinoBlockPlan<T, TFormatter>.ReadPlan<NinoPhase0>.Last(count) >=
                NinoBlockPlan<T, TFormatter>.ReadPlan<NinoPhase0>.Group)
                return !NinoBlockPlan<T, TFormatter>.ReadPlan<NinoPhase0>.Checks;

            return NinoBlockPlan<T, TFormatter>.LanePlan<NinoReads>.Worth(count) &&
                   !NinoBlockPlan<T, TFormatter>.LanePlan<NinoReads>.Checks;
#else
            return true;
#endif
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
            int size = NinoBlockPlan<T, TFormatter>.Size;
            int i = 0;
#if NET8_0_OR_GREATER
            // As WriteAll, the other way. Every byte of the values is written, padding as 0 (ReadOne, Keeps), so that
            // an array of them can be allocated uninitialized.
            ref byte destination = ref Unsafe.As<T, byte>(ref first);
            if (NinoBlockPlan<T, TFormatter>.ReadPlan<NinoPhase0>.Enabled &&
                NinoBlockPlan<T, TFormatter>.ReadPlan<NinoPhase0>.Last(count) >=
                NinoBlockPlan<T, TFormatter>.ReadPlan<NinoPhase0>.Group)
                i = ReadGroups<T, TFormatter>(ref source, ref first, count);
            else if (NinoBlockPlan<T, TFormatter>.LanePlan<NinoReads>.Worth(count))
            {
                if (NinoBlockPlan<T, TFormatter>.LanePlan<NinoReads>.Checks)
                    LanesChecked<T, TFormatter>(ref source, ref destination, count);
                else if (Avx2.IsSupported)
                    Lanes<T, TFormatter, NinoReads, Vector256<byte>>(ref source, ref destination, count);
                else
                    Lanes<T, TFormatter, NinoReads, Vector128<byte>>(ref source, ref destination, count);
                return;
            }

            // Values that fill whole vectors (64 bytes a multiple of their size) are stored without overlap, so from the
            // destination's first boundary on: no store straddles two cache lines.
            if (NinoBlockPlan<T, TFormatter>.Permutes)
                i += PermuteRun<T, TFormatter, NinoReads>(ref Unsafe.Add(ref source, (nint)i * size),
                    ref Unsafe.Add(ref destination, (nint)i * Unsafe.SizeOf<T>()),
                    NinoBlockPlan<T, TFormatter>.LastVector(count, size, 64) - i, align: 64 % Unsafe.SizeOf<T>() == 0);

            if (NinoBlockPlan<T, TFormatter>.Shuffles)
            {
                var toMemory = NinoBlockPlan<T, TFormatter>.ToMemory;
                int last = NinoBlockPlan<T, TFormatter>.LastVector(count, size, 16);
                if (i <= last)
                {
                    // As in WriteEach.
                    ref byte from = ref Unsafe.Add(ref source, (nint)i * size);
                    ref byte to = ref Unsafe.As<T, byte>(ref Unsafe.Add(ref first, i));
                    int n = last - i + 1;
                    do
                    {
                        NinoBlockPlan<T, TFormatter>.Shuffle(Vector128.LoadUnsafe(ref from), toMemory).StoreUnsafe(ref to);
                        from = ref Unsafe.Add(ref from, size);
                        to = ref Unsafe.Add(ref to, Unsafe.SizeOf<T>());
                    } while (--n != 0);

                    i = last + 1;
                }
            }
#else
            // As in WriteEach.
            if (NinoBlockPlan<T, TFormatter>.Kernel && count >= NinoKernelHook.MinBlocks && ReadKernel<T, TFormatter>(
                    ref source, ref first, count))
                return;
#endif
            ReadTail<T, TFormatter>(ref source, ref first, i, count, size);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ReadTail<T, TFormatter>(ref byte source, ref T first, int i, int count, int size)
            where TFormatter : struct, INinoFormatter<T> =>
            ReadOneByOne<T, TFormatter>(ref Unsafe.Add(ref source, (nint)i * size), ref Unsafe.Add(ref first, i),
                count - i, size, 1, NinoBlockPlan<T, TFormatter>.ClearsFirst);

        /// <summary>
        /// <see cref="WriteOneByOne{T, TFormatter}"/> the other way, into values <paramref name="step"/> apart (0: all
        /// into one, which only checks them), each cleared before it is read with <paramref name="clear"/>
        /// (<see cref="NinoBlockPlan{T, TFormatter}.ClearsFirst"/>).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void ReadOneByOne<T, TFormatter>(ref byte source, ref T first, int count, int size, int step,
            bool clear)
            where TFormatter : struct, INinoFormatter<T>
        {
            if (count <= 0)
                return;
            if (typeof(TFormatter) == typeof(CachedFormatter<T>))
            {
                NinoTopFormatter<T>.Formatter.ReadBlocks(ref first, count, ref source, step, clear);
                return;
            }

            do
            {
                ReadOne<T, TFormatter>(ref source, ref first, clear);
                first = ref Unsafe.Add(ref first, step);
                source = ref Unsafe.Add(ref source, size);
            } while (--count != 0);
        }

        /// <summary>One value read through its formatter, which writes its fields, cleared first with
        /// <paramref name="clear"/> (<see cref="NinoBlockPlan{T, TFormatter}.ClearsFirst"/>).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ReadOne<T, TFormatter>(ref byte source, ref T value, bool clear)
            where TFormatter : struct, INinoFormatter<T>
        {
            if (clear)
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
            if (count >= 2 && TryMoveSigned<T, TFormatter, NinoSignedLanePlan.CheckedCopy>(ref source, ref first, count, size))
                return;
#endif
            ReadSignedTail<T, TFormatter>(ref source, ref first, count, size);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ReadSignedTail<T, TFormatter>(ref byte source, ref T first, int count, int size)
            where TFormatter : struct, INinoFormatter<T> =>
            ReadTail<T, TFormatter>(ref source, ref first, 0, count, size);

        /// <summary>Fills caller storage after <see cref="Validate{T, TFormatter}"/> accepted the whole run.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void ReadValidated<T, TFormatter>(ref byte source, ref T first, int count, int size)
            where TFormatter : struct, INinoFormatter<T>
        {
            ref byte target = ref Unsafe.As<T, byte>(ref first);
            if (Overlaps(ref source, ref target, count, size, Unsafe.SizeOf<T>()))
            {
                // The widening stores could otherwise clobber wire bytes not yet read.
                var copy = MemoryMarshal.CreateReadOnlySpan(ref source, count * size).ToArray();
                source = ref NinoUnsafe.GetArrayDataReference(copy);
            }
#if NET8_0_OR_GREATER
            if (count >= 2 && TryMoveSigned<T, TFormatter, NinoSignedLanePlan.UncheckedCopy>(ref source, ref first, count, size))
                return;
#endif
            ReadTail<T, TFormatter>(ref source, ref first, 0, count, size);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool Overlaps(ref byte source, ref byte target, int count, int stride, int memoryStride)
        {
            nint distance = Unsafe.ByteOffset(ref source, ref target);
            return (nuint)distance < (nuint)count * (uint)stride || (nuint)(-distance) < (nuint)count * (uint)memoryStride;
        }

        /// <summary>Checks a complete block run before a read can change caller-owned storage.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void Validate<T, TFormatter>(ref byte source, int count, int stride)
            where TFormatter : struct, INinoFormatter<T>
        {
#if NET8_0_OR_GREATER
            if (count >= 2 && TryMoveSigned<T, TFormatter, NinoSignedLanePlan.CheckOnly>(
                    ref source, ref Unsafe.As<byte, T>(ref source), count, stride))
                return;
#endif
            T value = default;
            ReadOneByOne<T, TFormatter>(ref source, ref value, count, stride, 0, false);
        }

#if NET8_0_OR_GREATER
        /// <summary>
        /// The bytes written from which the groups of a run start on a boundary (<see cref="PastBoundary"/>). A store
        /// across two cache lines costs about a cycle, the way to the boundary as much as twenty of them or one
        /// mispredicted branch: (int, long) writes at another address each call took, unaligned and aligned, 31 and 40
        /// cycles for 32 values, 51 and 60 for 64, 72 and 77 for 100, 133 and 128 for 200 (Apple M4).
        /// </summary>
        private const int AlignedRun = 1024;

        /// <summary>
        /// Whether groups of <paramref name="group"/> values, <paramref name="to"/> bytes each, start on a boundary of
        /// <paramref name="width"/> bytes once one of them does, and only some values do.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool Aligns(int group, int to, int width) => group * to % width == 0 && to % width != 0;

        /// <summary>
        /// The values of <paramref name="to"/> bytes from the last one before <paramref name="at"/> whose stores start on
        /// a boundary of <paramref name="width"/> bytes, or as near to one as values reach. Searched for, not solved from
        /// the address: the branches are predicted, where every load and store of the groups after it would wait for the
        /// solution (110 (int, long) writes at one address: 61 cycles searched for, 79 solved; at another one each call
        /// 83 and 82).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe nint PastBoundary(ref byte at, int to, int width)
        {
            // In units of the stride's and the boundary's greatest common divisor, the boundaries are a power of two
            // apart, and each value back brings the address its odd stride nearer to one, or past it to the next.
            int unit = (to | width) & -(to | width), odd = to / unit;
            uint mask = (uint)(width / unit) - 1;
            nint values = 0;
            for (uint past = (uint)((nuint)Unsafe.AsPointer(ref at) / (uint)unit) & mask; past != 0;
                 past = (past - (uint)odd) & mask)
                values++;
            return values;
        }
#endif
    }
}
