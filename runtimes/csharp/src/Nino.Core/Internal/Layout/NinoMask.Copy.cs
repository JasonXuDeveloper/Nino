using System;
using System.Runtime.CompilerServices;
#if NET8_0_OR_GREATER
using System.Runtime.Intrinsics;
#endif
using Nino.Core.CompilerServices;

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
                !NinoUnsafe.Overlap(ref source, ref destination, total) &&
                NinoKernelHook.TryPermute(ref source, _mask.Length, ref destination, _mask.Length, _kernelTable, count))
                return;
#endif
            byte[] row = _row;
            if (row != null && total >= sizeof(ulong))
            {
                // The ends of a run, which may overlap, where they hold it: a copy this short waits for the loads in front
                // of it, and a call of the pass adds a dozen.
                ref byte mask = ref NinoUnsafe.GetArrayDataReference(row);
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
                {
                    var ops = default(NinoVectors128);
                    nuint tail = total - (nuint)Vector128<byte>.Count;
                    var head = ops.And(ops.Load(ref source, 0), ops.Load(ref mask, 0));
                    var rest = ops.And(ops.Load(ref source, tail), ops.Load(ref mask, tail));
                    ops.Store(head, ref destination, 0);
                    ops.Store(rest, ref destination, tail);
                    return;
                }

                if (total <= 4 * (nuint)Vector128<byte>.Count)
                {
                    CopyPairs(ref destination, ref source, ref mask, total);
                    return;
                }

                _padding.Copy(ref destination, ref source, total);
                return;
#else
                if (total >= (nuint)_padding.Least)
                {
                    _padding.Copy(ref destination, ref source, total);
                    return;
                }
#endif
            }

            CopyWords(ref destination, ref source, checked((int)total));
        }
#if NET8_0_OR_GREATER

        /// <summary>
        /// 32 to 64 bytes, <paramref name="total"/>, as their first two and their last two vectors, which may overlap.
        /// </summary>
        // Not one of 32 bytes at each end where the CPU has them: Copy would end in vzeroupper, for shorter runs too.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void CopyPairs(ref byte destination, ref byte source, ref byte mask, nuint total)
        {
            var ops = default(NinoVectors128);
            nuint last = total - 32;
            ref byte lastSource = ref Unsafe.Add(ref source, last), lastMask = ref Unsafe.Add(ref mask, last),
                lastDestination = ref Unsafe.Add(ref destination, last);
            Vector128<byte> v0 = ops.And(ops.Load(ref source, 0), ops.Load(ref mask, 0)),
                v1 = ops.And(ops.Load(ref source, 16), ops.Load(ref mask, 16)),
                v2 = ops.And(ops.Load(ref lastSource, 0), ops.Load(ref lastMask, 0)),
                v3 = ops.And(ops.Load(ref lastSource, 16), ops.Load(ref lastMask, 16));
            ops.Store(v0, ref destination, 0);
            ops.Store(v1, ref destination, 16);
            ops.Store(v2, ref lastDestination, 0);
            ops.Store(v3, ref lastDestination, 16);
        }
#endif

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
            // and in the netstandard2.1 build those of 17 bytes to less than a Vector<byte>. Periods of two or three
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
            else if (words == 2 && total >= 16)
            {
                ulong mask0 = word, mask1 = Unsafe.Add(ref word, 1);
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
    }
}
