using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core.Internal;
#if NET8_0_OR_GREATER
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using Bytes16 = System.Runtime.Intrinsics.Vector128<byte>;
using Bytes32 = System.Runtime.Intrinsics.Vector256<byte>;
#endif

namespace Nino.Core.CompilerServices
{
    // Block copies (Copy and its parts by size); the memory access is in NinoUnsafe.cs.
    public static partial class NinoUnsafe
    {
        /// <summary>
        /// Whether two runs share a byte: what stores into the one before it has read all of the other must not take them.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool Overlap(ref byte source, nuint sourceSize, ref byte destination, nuint destinationSize)
        {
            nuint distance = (nuint)(nint)Unsafe.ByteOffset(ref source, ref destination);
            return distance < sourceSize || 0 - distance < destinationSize;
        }

        /// <summary>
        /// <see cref="Overlap(ref byte, nuint, ref byte, nuint)"/> of two runs of one size, at least a byte, in one
        /// comparison.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool Overlap(ref byte source, ref byte destination, nuint size) =>
            // The destination starts at most size - 1 bytes before the source and at most as many behind it.
            (nuint)(nint)Unsafe.ByteOffset(ref source, ref destination) + size - 1 < 2 * size - 1;

        /// <summary>
        /// Copies <paramref name="size"/> bytes. Up to 64 (most strings) inline (<see cref="CopyUpTo64"/>), more out of
        /// line (<see cref="CopyOver64"/>, as every size in a 32-bit process): a block copy of a size that is not a
        /// constant calls Memmove. Measured on an AVX-512 Xeon (.NET 10, source and destination of different alignments),
        /// with AVX-512 on or off: 33 to 64 bytes in 4.0 to 4.5 ns instead of 4.7 to 5.4 (Memmove), 65 to 128 in about
        /// 4.2 ns instead of 5.4 to 6.6.
        /// </summary>
        // In parts, each AggressiveInlining: the JIT checks an inline against the caller's inlining budget by the
        // callee's whole IL, before the branches the sizes and the CPU decide fold away. Copy in one method (662 bytes
        // of IL) was over the budget of every caller of less than 30 bytes (a generated body that forwards to its
        // members' writes) and stayed a call there; inline, its parts for more than 64 bytes took a large share of the
        // budget of every method that copies (a collection of an Immutable or polymorphic element, ...) for the sizes
        // where a call costs least.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Copy(ref byte destination, ref byte source, uint size)
        {
            if (Is64Bit && size <= 64)
                CopyUpTo64(ref destination, ref source, size);
            else
                CopyOver64(ref destination, ref source, size);
        }

        /// <summary>
        /// 0 to 64 bytes, in a process that moves 8 bytes or more to any address: two moves of the largest width that
        /// fits.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void CopyUpTo64(ref byte destination, ref byte source, uint size)
        {
            if (size > 32)
                CopyTwo<Bytes32>(ref destination, ref source, size);
            else if (size >= 16)
            {
                // One move for a block of 16 bytes (a decimal, two longs): its size is a constant, so the test folds.
                if (size == 16)
                    Unsafe.WriteUnaligned(ref destination, Unsafe.ReadUnaligned<Bytes16>(ref source));
                else
                    CopyTwo<Bytes16>(ref destination, ref source, size);
            }
            else if (size >= 8)
                CopyTwo<ulong>(ref destination, ref source, size);
            else if (size >= 4)
                CopyTwo<uint>(ref destination, ref source, size);
            else if (size >= 2)
                CopyTwo<ushort>(ref destination, ref source, size);
            else if (size != 0)
                destination = source;
        }

        /// <summary>
        /// One to two <typeparamref name="TChunk"/>s: the first and the last, which may overlap, both loaded before
        /// either is stored.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void CopyTwo<TChunk>(ref byte destination, ref byte source, uint size)
        {
            nint last = (nint)size - Unsafe.SizeOf<TChunk>();
            var a = Unsafe.ReadUnaligned<TChunk>(ref source);
            var b = Unsafe.ReadUnaligned<TChunk>(ref Unsafe.Add(ref source, last));
            Unsafe.WriteUnaligned(ref destination, a);
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref destination, last), b);
        }

        /// <summary>
        /// Two to four <typeparamref name="TChunk"/>s: the first two and the last two, which may overlap, all loaded
        /// before any is stored.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void CopyFour<TChunk>(ref byte destination, ref byte source, nuint size)
        {
            // The last chunk is behind (start + last), not behind start + (last + a chunk): one address for a pair of both.
            nint last = (nint)size - 2 * Unsafe.SizeOf<TChunk>();
            var a = Unsafe.ReadUnaligned<TChunk>(ref source);
            var b = Unsafe.ReadUnaligned<TChunk>(ref Unsafe.Add(ref source, Unsafe.SizeOf<TChunk>()));
            var c = Unsafe.ReadUnaligned<TChunk>(ref Unsafe.Add(ref source, last));
            var d = Unsafe.ReadUnaligned<TChunk>(ref Unsafe.Add(ref Unsafe.Add(ref source, last), Unsafe.SizeOf<TChunk>()));
            Unsafe.WriteUnaligned(ref destination, a);
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref destination, Unsafe.SizeOf<TChunk>()), b);
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref destination, last), c);
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref Unsafe.Add(ref destination, last), Unsafe.SizeOf<TChunk>()), d);
        }

        /// <summary>8 to 16 bytes.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void Copy8To16(ref byte destination, ref byte source, uint size) =>
            CopyTwo<ulong>(ref destination, ref source, size);

        /// <summary>
        /// More than 64 bytes, or any size in a 32-bit process. Out of line (see <see cref="Copy"/>), with the loops
        /// inlined: as calls of their own, a copy of 129 bytes to 32 KB made two calls (rc.7 made one, from the inlined
        /// Copy), and 100 12-byte structs serialized in up to 1.27 times rc.7's time.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void CopyOver64(ref byte destination, ref byte source, uint size) =>
            CopyOver64Inline(ref destination, ref source, size, uint.MaxValue);

        /// <summary>
        /// <see cref="CopyOver64"/>'s body, inlined there and into <see cref="CopyToNew"/>. More than
        /// <paramref name="most"/> bytes are Memmove's.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void CopyOver64Inline(ref byte destination, ref byte source, nuint size, nuint most)
        {
            // The 32-bit processes that move 8 bytes to any address: asked here, so that Copy's IL, which callers'
            // inlining budgets count, is the same in every process (written in Copy, this test changed what the JIT
            // inlined into an ImmutableSortedDictionary write on x64).
            if (!Is64Bit && (IsX86 || UnalignedWide32) && size <= 64)
            {
                CopyUpTo64(ref destination, ref source, (uint)size);
                return;
            }

#if NET8_0_OR_GREATER
            if (size <= 128 && (Vector256.IsHardwareAccelerated || AdvSimd.Arm64.IsSupported))
            {
                CopyFour<Bytes32>(ref destination, ref source, size);
                return;
            }

#endif
            // What follows stores before it has read everything.
            if (Overlap(ref source, ref destination, size))
            {
                CopyOverlapping(ref destination, ref source, (int)size);
                return;
            }

#if NET8_0_OR_GREATER
            // Each limit with most, a constant, in its test: CopyToNew has one loop.
            if (AdvSimd.Arm64.IsSupported && size <= (most < MaxArm64VectorCopy ? most : MaxArm64VectorCopy))
            {
                CopyVectors<Vector128<byte>>(ref destination, ref source, size);
                return;
            }

            if (Vector512.IsHardwareAccelerated &&
                (size < MinAliasing || size <= (most < MaxVectorCopy ? most : MaxVectorCopy)))
            {
                if (size >= MinAliasing && Aliases(ref destination, ref source))
                    CopyVectorsDown(ref destination, ref source, (uint)size);
                else
                    CopyVectors<Vector512<byte>>(ref destination, ref source, size);
                return;
            }

            if (Vector256.IsHardwareAccelerated &&
                (Vector512.IsHardwareAccelerated ? most > MaxVectorCopy : size >= 256) &&
                size <= (most < MaxVector256Copy ? most : MaxVector256Copy))
            {
                CopyVectors<Vector256<byte>>(ref destination, ref source, size);
                return;
            }
#endif
            Unsafe.CopyBlockUnaligned(ref destination, ref source, (uint)size);
        }

        /// <summary>A copy of runs that share bytes: a value may be read into storage over its own input.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void CopyOverlapping(ref byte destination, ref byte source, int size) =>
            MemoryMarshal.CreateReadOnlySpan(ref source, size).CopyTo(MemoryMarshal.CreateSpan(ref destination, size));

        /// <summary>
        /// <see cref="Copy"/> into memory that may have just been allocated (a read into a new array): Memmove from
        /// <see cref="MinUninitializedArrayBytes"/>, where a new array is uninitialized and vector stores read each of
        /// its lines from memory first (Memmove's rep movsb writes whole lines without reading them). Below, where a
        /// new array was zeroed into the cache, as <see cref="Copy"/>. Measured on an AVX-512 Xeon (.NET 10): 1,000
        /// ints read into a new uninitialized array in 470 to 710 ns with Memmove, 760 to 830 with vector stores; into
        /// an existing array of 250, 14 ns instead of 23 with vector stores. Out of line: a size that is not a constant
        /// takes every branch of Copy, and inlined into each raw list and array read that code slowed the reads around
        /// it (a list of 8 classes holding a List&lt;int&gt; each, read in place: 680 to 710 ns inline, 570 to 610 out
        /// of line).
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void CopyToNew(ref byte destination, ref byte source, uint size)
        {
            // CopyOver64 inline: a call of its own made two calls of a 65 to 128 byte read into a list (10 DateTimes)
            // where rc.7 made one.
            if (Is64Bit && size <= 64)
                CopyUpTo64(ref destination, ref source, size);
            else
                CopyOver64Inline(ref destination, ref source, size, MinUninitializedArrayBytes - 1);
        }

        /// <summary>
        /// Bytes from <paramref name="at"/> to the first multiple of <paramref name="width"/> (a power of two) behind it,
        /// <paramref name="width"/> itself from one: where a loop that moved its first vector as it lies goes on with one
        /// side aligned. A compacting collection may change the address: slower then, never wrong.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static nuint BytesToAligned(ref byte at, nuint width) => (nuint)(-BackFromAligned(ref at, (nint)width));

        /// <summary>
        /// Minus <see cref="BytesToAligned"/>, which the bits of an address give at once: every one above the width set.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe nint BackFromAligned(ref byte at, nint width) => (nint)Unsafe.AsPointer(ref at) | -width;

#if NET8_0_OR_GREATER
        /// <summary>
        /// Largest copy done with 64-byte vectors, larger ones take 32-byte vectors. Measured on an AVX-512 Xeon (.NET
        /// 10, the destination 4 bytes past a 64-byte boundary): 16,000 bytes in 111 ns instead of 145, 32,000 in 249
        /// instead of 283, on par at 64,000, slower beyond (160,000: 3.2 µs instead of 2.9).
        /// </summary>
        private const uint MaxVectorCopy = 32 * 1024;

        /// <summary>
        /// The range copied with 32-byte vectors where 64-byte ones are not accelerated (AVX2 without AVX-512, most
        /// desktop CPUs). Measured on a Xeon with AVX-512 turned off (.NET 10, source and destination of different
        /// alignments) against Memmove: 256 bytes 3.9 ns instead of 6.3, 1,200 bytes 12.4 instead of 15.7, 8,000 bytes
        /// 68 instead of 85; on par from 129 to 255 bytes. On GitHub's AMD EPYC runners (7763 and 9V74), whose C
        /// library copies with rep movsb, it is 2 to 30 times as fast up to 16,000 bytes (8,000: 83 to 85 ns instead of
        /// 236 to 2,775). Larger blocks written into a serializer's buffer keep a gain, even against the C library's
        /// AVX-512 copy on that Xeon: 32,000 bytes in 745 ns instead of 837, 160,000 in 2.9 µs instead of 3.2, 480,000
        /// in 8.8 µs instead of 10.0. Beyond 1 MB, Memmove, whose stores bypass the cache for blocks larger than it.
        /// </summary>
        private const uint MaxVector256Copy = 1024 * 1024;

        /// <summary>
        /// Largest copy done with 16-byte vectors on Arm64 instead of Memmove; above it the two take the same time. x64
        /// without AVX2 and WebAssembly call Memmove: a loop of 16-byte vectors is slower there from 2 KB.
        /// </summary>
        private const uint MaxArm64VectorCopy = 64 * 1024;

        /// <summary>
        /// The loop of every width (<typeparamref name="TVector"/>) for more than two vectors, on Arm64 four, of runs that
        /// share no byte: the first one as it lies, then four at a time from the next vector boundary, then what is left
        /// and the last one (64-byte vectors: the last two; Arm64: the last four), which may overlap.
        /// </summary>
        /// <remarks>
        /// x64 aligns the stores: one across two cache lines costs it more. Measured on an AVX-512 Xeon against Memmove
        /// (.NET 10), source and destination of different alignments, with 64-byte vectors: 256 bytes 5.9 ns instead of
        /// 7.9 ns, 1,200 bytes 11.9 ns instead of 18.6 ns, 4,000 bytes 34 ns instead of 48 ns. Arm64 aligns the loads,
        /// and the JIT pairs the four into two ldp and two stp of q registers. Measured on GitHub's Arm64 runners
        /// (Neoverse N2, .NET 10, the destination 4 bytes past a 64-byte boundary, the source 0, 4 or 8 bytes past one)
        /// against the C library's memcpy: 128 bytes in 0.80 to 0.84 of its time, 1,024 in 0.73 to 0.91, 8,000 in 0.76
        /// to 1.00, 64,000 and more the same. Without aligning the loads the loop was faster than memcpy from an aligned
        /// source but up to 1.31 times slower from one 4 bytes past it.
        /// </remarks>
        // Inlined into CopyOver64 and CopyToNew (Tier1, so their static readonly tests fold): one call per copy. What is
        // outside the loop counts: 512 bytes are one round of 64-byte vectors.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void CopyVectors<TVector>(ref byte destination, ref byte source, nuint size) where TVector : struct
        {
            nint width = Unsafe.SizeOf<TVector>(), step = 4 * width;
            Unsafe.WriteUnaligned(ref destination, Unsafe.ReadUnaligned<TVector>(ref source));
            // Two forms, each with its own end, that no model tells apart; the runners do, against the loop before #587: 1,000
            // bytes in 32-byte vectors took an EPYC 7763 1.13 times as long in this one (A/B 52863386257), 512 in 64-byte
            // vectors an EPYC 9V74 1.07 times in the other (A/B 52979455155).
            if (AdvSimd.Arm64.IsSupported || width == 64)
            {
                nint back = BackFromAligned(ref AdvSimd.Arm64.IsSupported ? ref source : ref destination, width);
                ref byte from = ref Unsafe.Subtract(ref source, back), to = ref Unsafe.Subtract(ref destination, back);
                // The bytes behind the next round, less the last one, which the last vector moves. Counted, never compared
                // with an address: the one behind the run can lie in the next object, which moves.
                nint left = (nint)size + back - step - 1;
                for (; left >= 0; left -= step)
                {
                    CopyFour<TVector>(ref to, ref from, (nuint)step);
                    from = ref Unsafe.Add(ref from, step);
                    to = ref Unsafe.Add(ref to, step);
                }

                nint last = (nint)size - (AdvSimd.Arm64.IsSupported ? step : 2 * width);
                source = ref Unsafe.Add(ref source, last);
                destination = ref Unsafe.Add(ref destination, last);
                if (AdvSimd.Arm64.IsSupported)
                {
                    // Four, whatever is left: no test to guess wrong.
                    CopyFour<TVector>(ref destination, ref source, (nuint)step);
                    return;
                }

                if (left >= -2 * width)
                    CopyTwo<TVector>(ref to, ref from, (uint)(2 * width));
                CopyTwo<TVector>(ref destination, ref source, (uint)(2 * width));
                return;
            }

            nint at = -BackFromAligned(ref destination, width), end = (nint)size - width;
            for (; at + 3 * width <= end; at += step)
            {
                // Four loads, then four stores: two and two took x64 code on an Apple M4 7 to 36 % more cycles.
                var a = Unsafe.ReadUnaligned<TVector>(ref Unsafe.Add(ref source, at));
                var b = Unsafe.ReadUnaligned<TVector>(ref Unsafe.Add(ref source, at + width));
                var c = Unsafe.ReadUnaligned<TVector>(ref Unsafe.Add(ref source, at + 2 * width));
                var d = Unsafe.ReadUnaligned<TVector>(ref Unsafe.Add(ref source, at + 3 * width));
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref destination, at), a);
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref destination, at + width), b);
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref destination, at + 2 * width), c);
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref destination, at + 3 * width), d);
            }

            // Up to three vectors, no more than the bytes left take, without a loop whose end is guessed.
            if (at + width < end)
            {
                CopyTwo<TVector>(ref Unsafe.Add(ref destination, at), ref Unsafe.Add(ref source, at), (uint)(2 * width));
                at += 2 * width;
            }

            if (at < end)
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref destination, at),
                    Unsafe.ReadUnaligned<TVector>(ref Unsafe.Add(ref source, at)));
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref destination, end),
                Unsafe.ReadUnaligned<TVector>(ref Unsafe.Add(ref source, end)));
        }

        /// <summary>
        /// Whether a forward copy from <paramref name="source"/> to <paramref name="destination"/> runs into 4K
        /// aliasing: the destination fewer than <see cref="AliasWindow"/> bytes past the source modulo 4 KB, so loads
        /// match the low 12 bits of stores still pending ahead of them and wait for them (glibc's memmove copies
        /// backward then too). Only a hint: a moving collection may change the distance, which makes a copy slower,
        /// never wrong.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe bool Aliases(ref byte destination, ref byte source) =>
            (((nuint)Unsafe.AsPointer(ref destination) - (nuint)Unsafe.AsPointer(ref source)) & 4095) < AliasWindow;

        /// <summary>
        /// The distances modulo 4 KB at which <see cref="Aliases"/> holds. Measured on GitHub's AMD runners (.NET 10,
        /// 8,000 bytes with 64-byte vectors, CopyGapProbe, run 43823366011): on the EPYC 9V45 (Zen 5) a forward copy
        /// took 46 to 52 ns at distances of 132 to 1,028 bytes against 32 to 38 elsewhere, and the downward copy 32 to
        /// 36 at every distance below 4 KB but the last (4,036: 40 against 33 forward); on the 9V74 (Zen 4) the
        /// downward copy took 70 to 79 ns at every distance, the forward one 76 to 81. NinoNullable writes of 8 and
        /// 24 KB moved by 17 to 31 % between builds on the 9V45 with where the arrays fell.
        /// </summary>
        private const nuint AliasWindow = 2048;

        /// <summary>
        /// The smallest copy tested for <see cref="Aliases"/>. The gain was measured at 8,000 bytes; a copy of a few
        /// hundred is over before its stores hold up many loads, and paid for the test and the second call.
        /// </summary>
        private const uint MinAliasing = 1024;

        /// <summary>
        /// <see cref="CopyVectors{TVector}"/> with 64-byte vectors from the end down, where a forward copy
        /// <see cref="Aliases"/>: the last vector as it lies, then four aligned stores a step downward, then what is left
        /// and the first vector. Out of line, so the forward path's code stays as it was.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void CopyVectorsDown(ref byte destination, ref byte source, uint size)
        {
            const uint width = 64, step = 4 * width;
            nuint i = size - width;
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref destination, i),
                Unsafe.ReadUnaligned<Vector512<byte>>(ref Unsafe.Add(ref source, i)));
            // The aligned stores end at i: the 64-byte boundary at or before the last vector's end.
            for (i += BytesToAligned(ref Unsafe.Add(ref destination, size), width); i >= step; i -= step)
                CopyFour<Vector512<byte>>(ref Unsafe.Add(ref destination, i - step), ref Unsafe.Add(ref source, i - step),
                    step);
            for (; i >= width; i -= width)
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref destination, i - width),
                    Unsafe.ReadUnaligned<Vector512<byte>>(ref Unsafe.Add(ref source, i - width)));
            Unsafe.WriteUnaligned(ref destination, Unsafe.ReadUnaligned<Vector512<byte>>(ref source));
        }

        /// <summary>
        /// Whether a copy of <paramref name="size"/> bytes is <see cref="CopyArm64Short"/>'s: for callers that ask before
        /// they call, <see cref="Copy"/> and <see cref="CopyToNew"/> find it themselves.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool IsArm64Short(nuint size) =>
            NinoSimd.HasArm64 && size - MinArm64Short <= MaxArm64Short - MinArm64Short;

        internal const uint MinArm64Short = 65, MaxArm64Short = 128;

        /// <summary>65 to 128 bytes on Arm64, as <see cref="CopyOver64"/> copies them, without its other tests.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void CopyArm64Short(ref byte destination, ref byte source, uint size) =>
            CopyFour<Bytes32>(ref destination, ref source, size);

        /// <summary>The same: it stores nothing before it has loaded everything.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void CopyArm64ShortMayOverlap(ref byte destination, ref byte source, uint size) =>
            CopyArm64Short(ref destination, ref source, size);
#endif

        /// <summary>
        /// The one copy of a run of raw values into their storage (#295), for the raw array and list formatters and
        /// Reader.ReadUnmanagedRaw, each of which only bounds and takes its storage: <see cref="CopyToNew"/>. Storage
        /// the caller does not own may lie over the input (<paramref name="mayOverlap"/>: a reused byte list, or Memory
        /// over it), which every copy here allows. Raw lists pass <paramref name="preferShortCopy"/> and copy up to 64
        /// bytes inline: most lists inside objects are that short, and a call for each costs more than the copy.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void CopyElements(ref byte destination, ref byte source, uint size, bool mayOverlap,
            bool preferShortCopy = false)
        {
            if (preferShortCopy && size <= 64)
                Copy(ref destination, ref source, size);
            else
                CopyToNew(ref destination, ref source, size);
        }

#if !NET8_0_OR_GREATER
        // The vectors where there are some: the JIT moves a struct of two longs as two longs.
#pragma warning disable CS0649
        private struct Bytes16
        {
            public ulong A, B;
        }

        private struct Bytes32
        {
            public ulong A, B, C, D;
        }
#pragma warning restore CS0649
#endif
    }
}
