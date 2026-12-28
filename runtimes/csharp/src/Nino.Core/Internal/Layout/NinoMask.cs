using System;
using System.Collections.Generic;
#if !NET8_0_OR_GREATER
using System.Numerics;
#endif
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core.CompilerServices;
#if NET8_0_OR_GREATER
using System.Runtime.Intrinsics;
#endif

namespace Nino.Core.Internal
{
    /// <summary>
    /// A byte mask (0xFF keeps a byte, 0 clears it) applied while copying values to the wire, in one pass:
    /// SIMD where it is fast (<see cref="NinoUnsafe.VectorMasks"/>), 8-byte words otherwise.
    /// </summary>
    internal sealed partial class NinoMask
    {
        private readonly byte[] _mask;
        private readonly ulong[] _words; // the mask repeated over lcm(length, 8) bytes, two words at least
        private readonly NinoVectorPass _padding; // null without vectors
        private readonly byte[] _row; // its tables: the mask repeated over five vectors or more
        private readonly int[] _gaps; // (offset, length) of each run of cleared bytes in one element
        private readonly int[] _absent; // NinoLayout.Info.Absent: values cleared when their flag is 0
#if NET8_0_OR_GREATER
        // CopyCleared: whether it takes these elements (ClearedRows.Plan), and its tables, built by the first long run.
        private readonly bool _clears;
        private ClearedRows _rows;

        private readonly NinoVectorPass _flagged;
#endif
#if !NET8_0_OR_GREATER
        // For the registered kernels (NinoKernels.Permute): each byte from itself, padding cleared (0xFF). Zero for
        // elements above 64 bytes.
        private readonly IntPtr _kernelTable;
#endif

        /// <summary>The mask of one element.</summary>
        public byte[] Bytes => _mask;

        /// <summary>(offset, length) of each run of cleared bytes in one element.</summary>
        public int[] Gaps => _gaps;

#if NET8_0_OR_GREATER
        /// <summary>
        /// Whether <see cref="CopyCleared"/> clears those values, a vector of any elements at a time (AVX-512 VBMI, with
        /// GFNI on .NET 10).
        /// </summary>
        public bool ClearsByVector => _clears;

        /// <summary>The pass that clears them elsewhere; null where they are cleared one by one after the copy.</summary>
        public NinoVectorPass Flagged => _flagged;
#endif

        /// <summary>
        /// Returns a mask, or null when <paramref name="mask"/> keeps every byte and there are no
        /// <paramref name="absent"/> values (<see cref="NinoLayout.Info.Absent"/>) to clear.
        /// </summary>
        public static NinoMask Create(byte[] mask, int[] absent = null) =>
            Array.IndexOf(mask, (byte)0) < 0 && absent == null ? null : new NinoMask(mask, absent);

        /// <summary>A mask of <paramref name="size"/> bytes that keeps every byte.</summary>
        public static byte[] Whole(int size)
        {
            var mask = new byte[size];
            mask.AsSpan().Fill(0xFF);
            return mask;
        }

        private NinoMask(byte[] mask, int[] absent)
        {
            _mask = mask;
            _absent = absent;
            var gaps = new List<int>();
            for (int i = 0; i < mask.Length; i++)
            {
                if (mask[i] != 0)
                    continue;
                int start = i;
                while (i + 1 < mask.Length && mask[i + 1] == 0)
                    i++;
                gaps.Add(start);
                gaps.Add(i + 1 - start);
            }

            _gaps = gaps.ToArray();
#if !NET8_0_OR_GREATER
            if (mask.Length <= 64)
            {
                _kernelTable = NinoKernelHook.Table(mask.Length);
                unsafe
                {
                    for (int j = 0; j < mask.Length; j++)
                        if (mask[j] != 0)
                            ((byte*)_kernelTable)[j] = (byte)j;
                }
            }
#endif
            _words = new ulong[Math.Max(2, NinoRound.Period(mask.Length, sizeof(ulong)) / sizeof(ulong))];
            var bytes = MemoryMarshal.AsBytes(_words.AsSpan());
            for (int i = 0; i < bytes.Length; i++)
                bytes[i] = mask[i % mask.Length];
            int widest = NinoVectorPass.Widest;
#if NET8_0_OR_GREATER
            _flagged = NinoMaskPass.ForAbsent(mask, absent, widest);
            // 24-byte elements, and those that tile a vector, take fewer steps than CopyCleared: 1,000 of 24 bytes 482 to
            // 532 ns against 584 to 715 (local, AVX-512 Xeon).
            _clears = _flagged is not { TakesOneTable: true } &&
                      !(_flagged != null && mask.Length == FlagsPermuted.Length) &&
                      ClearedRows.Plan(mask, absent, out _, out _, out _);
#endif
            _padding = NinoMaskPass.ForPadding(mask, widest);
            _row = _padding?.Tables;
        }

        /// <summary>Copies <paramref name="count"/> masked elements (the mask's length each).</summary>
        // Out of line: one call per collection, around loops for any count. Inlined (the JIT did, on its profile
        // data), its loops took the inlining budget of the generated body writing the collection, which then left
        // helpers such as Writer.SetBuffer as calls.
        [MethodImpl(MethodImplOptions.NoInlining)]
        public void Copy(ref byte destination, ref byte source, int count)
        {
            if (_absent == null)
                CopyMasked(ref destination, ref source, count);
            else
                CopyCleaned(ref destination, ref source, count);
        }

        /// <summary><see cref="Copy"/> for elements with values cleared where their flag is 0.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void CopyCleaned(ref byte destination, ref byte source, int count)
        {
#if NET8_0_OR_GREATER
            if (_clears && count * _mask.Length >= 64)
            {
                // The elements whole vectors hold; the last few of a run under two vectors take the path below.
                int done = CopyCleared(ref destination, ref source, (nuint)(count * _mask.Length));
                count -= done;
                if (count == 0)
                    return;
                destination = ref Unsafe.Add(ref destination, done * _mask.Length);
                source = ref Unsafe.Add(ref source, done * _mask.Length);
            }

            if (_flagged != null && count * _mask.Length >= _flagged.Least)
            {
                _flagged.Copy(ref destination, ref source, (nuint)(count * _mask.Length));
                return;
            }
#endif
            CopyMasked(ref destination, ref source, count);
            ClearAbsent(ref destination, count);
        }

        /// <summary>
        /// Zeroes the padding of <paramref name="count"/> elements in place. Only stores: reading back bytes just
        /// written by narrower field stores would stall on store forwarding (the absent values of types holding a
        /// <c>Nullable</c>, cleared after, read their flags).
        /// </summary>
        public void Clear(ref byte destination, int count)
        {
            int[] gaps = _gaps;
            for (int e = 0; e < count; e++)
            {
                ref byte element = ref Unsafe.Add(ref destination, e * _mask.Length);
                for (int g = 0; g < gaps.Length; g += 2)
                    Zero(ref Unsafe.Add(ref element, gaps[g]), gaps[g + 1]);
            }

            if (_absent != null)
                ClearAbsent(ref destination, count);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void Zero(ref byte destination, int length)
        {
            switch (length)
            {
                case 1:
                    destination = 0;
                    return;
                case 2:
                    Unsafe.WriteUnaligned(ref destination, (ushort)0);
                    return;
                case 3:
                    Unsafe.WriteUnaligned(ref destination, (ushort)0);
                    Unsafe.Add(ref destination, 2) = 0;
                    return;
                case 4:
                    Unsafe.WriteUnaligned(ref destination, 0u);
                    return;
                case 5:
                case 6:
                case 7:
                    // Two overlapping stores, both inside the gap.
                    Unsafe.WriteUnaligned(ref destination, 0u);
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref destination, length - 4), 0u);
                    return;
                case 8:
                    Unsafe.WriteUnaligned(ref destination, 0ul);
                    return;
                default:
                    Unsafe.InitBlockUnaligned(ref destination, 0, (uint)length);
                    return;
            }
        }
    }
}
