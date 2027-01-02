using System;
using System.Collections.Generic;
#if !NET8_0_OR_GREATER
using System.Numerics;
#endif
using System.Runtime.CompilerServices;
using Nino.Core.CompilerServices;
#if NET8_0_OR_GREATER
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
#endif

namespace Nino.Core.Internal
{
    internal sealed partial class NinoMask
    {
        /// <summary>
        /// Zeroes the <c>Nullable</c> values without one in <paramref name="count"/> elements, after their bytes are in
        /// place: data-dependent, so not part of the mask. Only types that hold a <c>Nullable</c> pay for it.
        /// </summary>
        private void ClearAbsent(ref byte destination, int count)
        {
            for (int e = 0; e < count; e++)
                NinoLayout.ClearAbsent(_absent, ref Unsafe.Add(ref destination, e * _mask.Length));
        }

#if !NET8_0_OR_GREATER
        /// <summary>Whether the <paramref name="total"/> bytes from each of the two do not overlap.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool Apart(ref byte source, ref byte destination, long total)
        {
            long distance = (long)Unsafe.ByteOffset(ref source, ref destination);
            return distance >= total || distance <= -total;
        }

#endif
        /// <summary>The copy of <paramref name="count"/> elements, their padding cleared.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void CopyMasked(ref byte destination, ref byte source, int count)
        {
            // The size of a run that lies in memory: it cannot overflow.
            nuint total = (nuint)(uint)count * (nuint)(uint)_mask.Length;
#if !NET8_0_OR_GREATER
            // The netstandard2.1 build (Unity, Mono): the registered kernels, for runs long enough whose two ranges are
            // apart, as NinoKernels.Permute requires. A copy over its own bytes (a set's slots cleared where they were
            // written, SlotsWriteInPlace) takes the vectors or words below, which load each before storing it: Burst's
            // 16-byte path stores whole vectors past a value and wrote zeros over the values after it (#378).
            if (count >= NinoKernelHook.MinCopies && _kernelTable != IntPtr.Zero &&
                Apart(ref source, ref destination, (long)total) &&
                NinoKernelHook.TryPermute(ref source, _mask.Length, ref destination, _mask.Length, _kernelTable, count))
                return;
#endif
            byte[] masks = _vectorMask;
            if (masks != null && total >= sizeof(ulong))
            {
                ref byte mask = ref NinoUnsafe.GetArrayDataReference(masks);
                if (total <= 2 * sizeof(ulong))
                {
                    nuint tail = total - sizeof(ulong);
                    ulong head = Unsafe.ReadUnaligned<ulong>(ref source) & Unsafe.ReadUnaligned<ulong>(ref mask);
                    ulong rest = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref source, tail)) &
                        Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref mask, tail));
                    Unsafe.WriteUnaligned(ref destination, head);
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref destination, tail), rest);
                    return;
                }
#if NET8_0_OR_GREATER
                if (total <= 2 * (nuint)Vector128<byte>.Count)
                    CopyEnds<Vector128<byte>, NinoVectors128>(ref mask, ref destination, ref source, total);
                else if (total >= (nuint)_round)
                {
                    if (NinoSimd.Prefer512)
                        CopyVectors<Vector512<byte>, NinoVectors512>(ref mask, ref destination, ref source, total);
                    else if (Vector256.IsHardwareAccelerated)
                        CopyVectors<Vector256<byte>, NinoVectors256>(ref mask, ref destination, ref source, total);
                    else
                        CopyVectors<Vector128<byte>, NinoVectors128>(ref mask, ref destination, ref source, total);
                }
                else if (NinoSimd.Prefer512 && total >= (nuint)Vector512<byte>.Count)
                    CopyPartRound<Vector512<byte>, NinoVectors512>(ref mask, ref destination, ref source, total);
                else if (Vector256.IsHardwareAccelerated)
                    CopyPartRound<Vector256<byte>, NinoVectors256>(ref mask, ref destination, ref source, total);
                else
                    CopyPartRound<Vector128<byte>, NinoVectors128>(ref mask, ref destination, ref source, total);
                return;
#else
                if (total >= (nuint)Vector<byte>.Count)
                {
                    if (total >= (nuint)_round)
                        CopyVectors<Vector<byte>, NinoVectors>(ref mask, ref destination, ref source, total);
                    else
                        CopyPartRound<Vector<byte>, NinoVectors>(ref mask, ref destination, ref source, total);
                    return;
                }
#endif
            }

            CopyWords(ref destination, ref source, checked((int)total));
        }

        /// <summary>
        /// The copy of <paramref name="total"/> bytes without vectors: a run under one, or a host without them.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void CopyWords(ref byte destination, ref byte source, int total)
        {
            int i = 0;
            int words = _words.Length;
            int maskWord = 0;
            ref ulong word = ref NinoUnsafe.GetArrayDataReference(_words);
            // The platform fast path of hosts without vector masks. In the netstandard2.1 build, runs of
            // NinoKernelHook.MinCopies elements or more (CopyFloor, 16, at least) went to the registered Permute kernel
            // first (Burst on Unity, a native or wasm kernel elsewhere), so on Unity with Burst these unrolls copy only
            // the shorter runs; they copy every run on hosts without a registered kernel (Mono, Armv7, Unity
            // with Burst off). IL2CPP does not accelerate Vector<T>, so no vector path above runs there either. On
            // .NET 8+ they serve hosts without SIMD. Where vectors run, only totals under 8 bytes get here on .NET 8+,
            // and in the netstandard2.1 build those of 17 bytes to less than a Vector<byte>. Periods of one to three
            // words, unrolled with every mask word in a register, all loads before the stores (Arm64 pairs them as
            // ldp / stp); the shared word loop below wraps the mask index per word. Measured with SIMD disabled on an
            // Apple M4 (.NET 10, not on Mono or IL2CPP): 12-byte elements 38-56% faster, 24-byte 44-55%, 16-byte 37-67%
            // around 64 KiB, one-word periods 39-48% (7a3cf2c6, f3d6bd81, 4c8a1e11; vectors-copies.md, "Masked copy").
            // Keep them until a Unity or Mono measurement says otherwise.
            if (words == 3 && total >= 24)
            {
                ulong mask0 = word, mask1 = Unsafe.Add(ref word, 1), mask2 = Unsafe.Add(ref word, 2);
                for (; i <= total - 24; i += 24)
                {
                    ref byte src = ref Unsafe.Add(ref source, i);
                    ref byte dst = ref Unsafe.Add(ref destination, i);
                    ulong a = Unsafe.ReadUnaligned<ulong>(ref src);
                    ulong b = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref src, 8));
                    ulong c = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref src, 16));
                    Unsafe.WriteUnaligned(ref dst, a & mask0);
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, 8), b & mask1);
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, 16), c & mask2);
                }
            }
            else if (words <= 2 && total >= 16)
            {
                ulong mask0 = word, mask1 = words == 1 ? mask0 : Unsafe.Add(ref word, 1);
                for (; i <= total - 16; i += 16)
                {
                    ref byte src = ref Unsafe.Add(ref source, i);
                    ref byte dst = ref Unsafe.Add(ref destination, i);
                    ulong a = Unsafe.ReadUnaligned<ulong>(ref src);
                    ulong b = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref src, 8));
                    Unsafe.WriteUnaligned(ref dst, a & mask0);
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, 8), b & mask1);
                }
            }

            for (; i <= total - 8; i += 8)
            {
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref destination, i),
                    Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref source, i)) & Unsafe.Add(ref word, maskWord));
                if (++maskWord == words)
                    maskWord = 0;
            }

            ref byte mask = ref Unsafe.As<ulong, byte>(ref word);
            for (int k = maskWord * 8; i < total; i++, k++)
                Unsafe.Add(ref destination, i) = (byte)(Unsafe.Add(ref source, i) & Unsafe.Add(ref mask, k));
        }

        /// <summary>The copy of a round (<see cref="_round"/>) or more.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void CopyVectors<TVector, TOps>(ref byte mask, ref byte destination, ref byte source, nuint total)
            where TVector : struct
            where TOps : struct, INinoVectors<TVector>
        {
            nuint round = (nuint)_round, vectors = round / (nuint)Unsafe.SizeOf<TVector>();
            if (vectors == 4)
                CopyRounds<TVector, TOps, Round4>(ref mask, ref destination, ref source, total, round);
            else if (vectors == 5)
                CopyRounds<TVector, TOps, Round5>(ref mask, ref destination, ref source, total, round);
            else if (vectors == 6)
                CopyRounds<TVector, TOps, Round6>(ref mask, ref destination, ref source, total, round);
            else if (vectors == 7)
                CopyRounds<TVector, TOps, Round7>(ref mask, ref destination, ref source, total, round);
            else
                CopyRounds<TVector, TOps, LongRound>(ref mask, ref destination, ref source, total, round);
        }

        /// <summary>
        /// One vector to less than a round: pairs from the start, the last one ending where the run does.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void CopyPartRound<TVector, TOps>(ref byte mask, ref byte destination, ref byte source, nuint total)
            where TVector : struct
            where TOps : struct, INinoVectors<TVector>
        {
            var ops = default(TOps);
            nuint width = (nuint)Unsafe.SizeOf<TVector>();
            if (total <= 2 * width)
            {
                CopyEnds<TVector, TOps>(ref mask, ref destination, ref source, total);
                return;
            }

            nuint last = total - 2 * width, i = 0;
            do
            {
                CopyPair<TVector, TOps>(ref destination, ref source, i, ops.Load(ref mask, i),
                    ops.Load(ref mask, i + width));
                i += 2 * width;
            } while (i < last);
            CopyPair<TVector, TOps>(ref destination, ref source, last, ops.Load(ref mask, last),
                ops.Load(ref mask, last + width));
        }

        /// <summary>
        /// One or two vectors: the first and the last of <paramref name="total"/> bytes, which may overlap.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void CopyEnds<TVector, TOps>(ref byte mask, ref byte destination, ref byte source, nuint total)
            where TVector : struct
            where TOps : struct, INinoVectors<TVector>
        {
            var ops = default(TOps);
            nuint end = total - (nuint)Unsafe.SizeOf<TVector>();
            var first = ops.And(ops.Load(ref source, 0), ops.Load(ref mask, 0));
            var last = ops.And(ops.Load(ref source, end), ops.Load(ref mask, end));
            ops.Store(first, ref destination, 0);
            ops.Store(last, ref destination, end);
        }

        /// <summary>
        /// Vector copy with aligned stores (usually aligned loads on Arm64, <see cref="AlignedSide"/>): the destination
        /// follows a 4-byte length, and unaligned vector stores can straddle cache lines. The first vector and the last
        /// round are unaligned and overlap the aligned rounds between them. A round is a whole number of elements, so
        /// its vectors have the same masks in every round, which <typeparamref name="TRound"/> keeps in registers: with
        /// the mask loaded and its offset wrapped per vector, 1,000 structs of 40 bytes took 26,100 instructions
        /// against 7,600 (Arm64). The run is a whole number of elements too, so the last round starts where an element
        /// does: at the first byte of <paramref name="mask"/>, which is repeated over a round and one vector.
        /// Each round is loaded before it is stored, and on x64 the rounds run from the end down where
        /// <c>NinoUnsafe.Aliases</c> holds: no load then waits for a store that only looks like its own. Not on Arm64:
        /// an Apple M4 took two to three times as long for 1,000 structs of 72 bytes from the end.
        /// <typeparamref name="TVector"/> is <see cref="Vector{T}"/> of bytes, or a 64-byte vector where those are
        /// accelerated (not on CPUs that slow down for them): measured on an AVX-512 Xeon, structs of 8 bytes with a
        /// padding byte, source and destination of different alignments, 8,000 bytes in 66 ns (97 ns with 32-byte
        /// vectors, 57 ns for a plain copy, 75 ns Memmove), 1,200 bytes in 14 ns (19.5 ns, and 18.6 ns).
        /// </summary>
        // Fully optimized from the first call: a profile taken on short copies (lists of a few elements) would lay
        // out the rounds as cold code for the long ones.
#if NET8_0_OR_GREATER
        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
#else
        [MethodImpl(MethodImplOptions.NoInlining)]
#endif
        private static unsafe void CopyRounds<TVector, TOps, TRound>(ref byte mask, ref byte destination,
            ref byte source, nuint total, nuint round)
            where TVector : struct
            where TOps : struct, INinoVectors<TVector>
            where TRound : struct, IMaskRound
        {
            var ops = default(TOps);
            nuint width = (nuint)Unsafe.SizeOf<TVector>(), vectors = (nuint)default(TRound).Vectors;
            if (vectors != 0)
                round = vectors * width;

            nuint last = total - round;
            if (last > round)
            {
                ops.Store(ops.And(ops.Load(ref source, 0), ops.Load(ref mask, 0)), ref destination, 0);
                ref byte aligned = ref AlignedSide(ref destination, ref source);
                nuint i = width - ((nuint)Unsafe.AsPointer(ref aligned) & (width - 1));
                nint left = (nint)(last - i), step = (nint)round;
                ref byte masks = ref Unsafe.Add(ref mask, i);
#if NET8_0_OR_GREATER
                bool down = Sse2.IsSupported && NinoUnsafe.Aliases(ref destination, ref source, total);
#else
                bool down = false;
#endif
                if (down)
                {
                    i += ((nuint)left - 1) / round * round;
                    step = -step;
                }

                ref byte from = ref Unsafe.Add(ref source, i);
                ref byte to = ref Unsafe.Add(ref destination, i);
                if (vectors == 0)
                {
                    do
                    {
                        CopyLongRound<TVector, TOps>(ref to, ref from, ref masks, round, down);
                        from = ref Unsafe.Add(ref from, step);
                        to = ref Unsafe.Add(ref to, step);
                        left -= (nint)round;
                    } while (left > 0);
                }
                else
                {
                    TVector a = ops.Load(ref masks, 0), b = ops.Load(ref masks, width),
                        c = ops.Load(ref masks, 2 * width), d = ops.Load(ref masks, 3 * width),
                        e = vectors > 4 ? ops.Load(ref masks, 4 * width) : default,
                        f = vectors > 5 ? ops.Load(ref masks, 5 * width) : default,
                        g = vectors > 6 ? ops.Load(ref masks, 6 * width) : default;
                    do
                    {
                        CopyRound<TVector, TOps, TRound>(ref to, ref from, a, b, c, d, e, f, g);
                        from = ref Unsafe.Add(ref from, step);
                        to = ref Unsafe.Add(ref to, step);
                        left -= (nint)round;
                    } while (left > 0);
                }
            }
            else if (last != 0)
            {
                CopyRound<TVector, TOps, TRound>(ref destination, ref source, ref mask, vectors == 0 ? last : round);
            }

            CopyRound<TVector, TOps, TRound>(ref Unsafe.Add(ref destination, last), ref Unsafe.Add(ref source, last),
                ref mask, round);
        }

        /// <summary>
        /// One round, each mask loaded where it is used. A <see cref="LongRound"/> covers <paramref name="round"/> bytes,
        /// rounded up to whole vectors.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void CopyRound<TVector, TOps, TRound>(ref byte destination, ref byte source, ref byte mask,
            nuint round)
            where TVector : struct
            where TOps : struct, INinoVectors<TVector>
            where TRound : struct, IMaskRound
        {
            var ops = default(TOps);
            nuint width = (nuint)Unsafe.SizeOf<TVector>(), vectors = (nuint)default(TRound).Vectors;
            if (vectors == 0)
            {
                CopyLongRound<TVector, TOps>(ref destination, ref source, ref mask, round, down: false);
                return;
            }

            CopyRound<TVector, TOps, TRound>(ref destination, ref source, ops.Load(ref mask, 0),
                ops.Load(ref mask, width), ops.Load(ref mask, 2 * width), ops.Load(ref mask, 3 * width),
                vectors > 4 ? ops.Load(ref mask, 4 * width) : default,
                vectors > 5 ? ops.Load(ref mask, 5 * width) : default,
                vectors > 6 ? ops.Load(ref mask, 6 * width) : default);
        }

        /// <summary>
        /// One round of four to seven vectors under the masks <paramref name="a"/> to <paramref name="g"/>, all of them
        /// loaded before the first is stored. Storing each before the next load makes every load of a run wait for the
        /// store before it where the destination lies less than a vector past the source modulo 4 KB, which is so for
        /// the life of a process: 1,000 structs of 8 bytes took 83 or 215 ns on an EPYC 9V74.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void CopyRound<TVector, TOps, TRound>(ref byte destination, ref byte source, TVector a, TVector b,
            TVector c, TVector d, TVector e, TVector f, TVector g)
            where TVector : struct
            where TOps : struct, INinoVectors<TVector>
            where TRound : struct, IMaskRound
        {
            var ops = default(TOps);
            nuint width = (nuint)Unsafe.SizeOf<TVector>();
            int vectors = default(TRound).Vectors;
            LoadPair<TVector, TOps>(ref source, 0, ref a, ref b);
            LoadPair<TVector, TOps>(ref source, 2 * width, ref c, ref d);
            if (vectors > 5)
                LoadPair<TVector, TOps>(ref source, 4 * width, ref e, ref f);
            if (vectors == 5)
                e = ops.And(ops.Load(ref source, 4 * width), e);
            if (vectors == 7)
                g = ops.And(ops.Load(ref source, 6 * width), g);
            ops.Store(a, ref destination, 0);
            ops.Store(b, ref destination, width);
            ops.Store(c, ref destination, 2 * width);
            ops.Store(d, ref destination, 3 * width);
            if (vectors > 4)
                ops.Store(e, ref destination, 4 * width);
            if (vectors > 5)
                ops.Store(f, ref destination, 5 * width);
            if (vectors > 6)
                ops.Store(g, ref destination, 6 * width);
        }

        /// <summary>
        /// A round of more vectors than the registers hold masks for, in pairs and a single one where their number is
        /// odd. From its end <paramref name="down"/> where the run is copied so; <paramref name="round"/> is then a
        /// whole number of vectors.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void CopyLongRound<TVector, TOps>(ref byte destination, ref byte source, ref byte mask,
            nuint round, bool down)
            where TVector : struct
            where TOps : struct, INinoVectors<TVector>
        {
            var ops = default(TOps);
            nuint width = (nuint)Unsafe.SizeOf<TVector>(), i = down ? round & (0 - 2 * width) : 0;
            if (!down)
            {
                for (; i + width < round; i += 2 * width)
                    CopyPair<TVector, TOps>(ref destination, ref source, i, ops.Load(ref mask, i),
                        ops.Load(ref mask, i + width));
            }

            if (i < round)
                ops.Store(ops.And(ops.Load(ref source, i), ops.Load(ref mask, i)), ref destination, i);

            while (down && i != 0)
            {
                i -= 2 * width;
                CopyPair<TVector, TOps>(ref destination, ref source, i, ops.Load(ref mask, i),
                    ops.Load(ref mask, i + width));
            }
        }

        /// <summary>Two masked vectors, both loaded before either is stored.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void CopyPair<TVector, TOps>(ref byte destination, ref byte source, nuint offset, TVector first,
            TVector second)
            where TVector : struct
            where TOps : struct, INinoVectors<TVector>
        {
            var ops = default(TOps);
            LoadPair<TVector, TOps>(ref source, offset, ref first, ref second);
            ops.Store(first, ref destination, offset);
            ops.Store(second, ref destination, offset + (nuint)Unsafe.SizeOf<TVector>());
        }

        /// <summary>
        /// Loads two vectors into their masks. Arm64 loads both before it masks either (ldp of q registers, as the C
        /// library's memcpy copies); elsewhere each mask takes its vector from memory (one instruction on x64).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void LoadPair<TVector, TOps>(ref byte source, nuint offset, ref TVector first, ref TVector second)
            where TVector : struct
            where TOps : struct, INinoVectors<TVector>
        {
            var ops = default(TOps);
            nuint next = offset + (nuint)Unsafe.SizeOf<TVector>();
#if NET8_0_OR_GREATER
            if (AdvSimd.Arm64.IsSupported)
            {
                var low = ops.Load(ref source, offset);
                var high = ops.Load(ref source, next);
                first = ops.And(low, first);
                second = ops.And(high, second);
                return;
            }
#endif
            first = ops.And(ops.Load(ref source, offset), first);
            second = ops.And(ops.Load(ref source, next), second);
        }

        /// <summary>
        /// The vectors of a round whose masks <see cref="CopyRounds{TVector, TOps, TRound}"/> keeps in registers; 0 for a
        /// longer round, its masks loaded per vector.
        /// </summary>
        private interface IMaskRound
        {
            int Vectors { get; }
        }

        private readonly struct LongRound : IMaskRound
        {
            public int Vectors => 0;
        }

        private readonly struct Round4 : IMaskRound
        {
            public int Vectors => 4;
        }

        private readonly struct Round5 : IMaskRound
        {
            public int Vectors => 5;
        }

        private readonly struct Round6 : IMaskRound
        {
            public int Vectors => 6;
        }

        private readonly struct Round7 : IMaskRound
        {
            public int Vectors => 7;
        }

        /// <summary>
        /// The side <see cref="CopyRounds{TVector, TOps, TRound}"/> aligns: the destination (unaligned vector stores
        /// straddle cache lines), but the source on Arm64, where aligned loads beat aligned stores: on GitHub's Arm64
        /// runners (Neoverse N2, .NET 10) a 16-byte vector copy took 0.76 to 1.00 of memcpy's time for 8,000 bytes with
        /// its loads aligned, and up to 1.31 times with its stores aligned.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ref byte AlignedSide(ref byte destination, ref byte source)
        {
#if NET8_0_OR_GREATER
            if (AdvSimd.Arm64.IsSupported)
                return ref source;
#endif
            return ref destination;
        }
    }
}
