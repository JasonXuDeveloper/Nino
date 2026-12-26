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
    /// <summary>
    /// A byte mask (0xFF keeps a byte, 0 clears it) applied while copying values to the wire, in one pass:
    /// SIMD where it is fast (<see cref="NinoUnsafe.VectorMasks"/>), 8-byte words otherwise.
    /// </summary>
    internal sealed partial class NinoMask
    {
        private readonly byte[] _mask;
        private readonly ulong[] _words; // the mask repeated over lcm(length, 8) bytes
        // The bytes of a round at the widest vectors (Round), and the mask repeated over one and a vector more, which
        // the narrower vectors of a shorter run read too.
        private readonly int _round;
        private readonly byte[] _vectorMask;
        private readonly int[] _gaps; // (offset, length) of each run of cleared bytes in one element
        private readonly int[] _absent; // NinoLayout.Info.Absent: values cleared when their flag is 0
#if NET8_0_OR_GREATER
        // CopyCleared: whether it takes these elements (ClearedRows.Plan), and its tables, built by the first long run.
        private readonly bool _clears;
        private ClearedRows _rows;

        // CopyLanes: the distance from each absent value to its flag, which is also the value's size and alignment
        // (1, 2, 4 or 8: a Nullable of a primitive), 0 where the values differ or CopyCleared takes them; the mask and
        // the values' bytes repeated over their period at the lane width (32 bytes with AVX2, 16 else) and a vector more.
        private readonly int _laneDistance;
        private readonly byte[] _laneMask, _laneValues;
        private readonly int _lanePeriod;

        // For a mask of whole bytes, the tables of the shorter kernels: x64 (SSSE3) the pshufb indices that give
        // each value byte its flag from the vector loaded d bytes earlier (a row per phase of the vectors within a
        // 16-byte lane: the run's offset of the vectors modulo 16, over d) and 1 in every other byte kept; Arm64 the
        // flag byte of each value lane (cmtst) and the mask of the bytes outside the values.
        private readonly byte[][] _laneIndex;
        private readonly byte[] _laneOnes, _laneFlags, _laneOthers;
#endif
#if !NET8_0_OR_GREATER
        // For the registered kernels (NinoKernels.Permute): each byte from itself, padding cleared (0xFF). Zero for
        // elements above 64 bytes.
        private readonly IntPtr _kernelTable;
#endif

        /// <summary>(offset, length) of each run of cleared bytes in one element.</summary>
        public int[] Gaps => _gaps;

#if NET8_0_OR_GREATER
        /// <summary>
        /// Whether <see cref="Copy"/> clears those values in the copy's one pass, a vector at a time
        /// (<see cref="CopyCleared"/>: AVX-512 VBMI, with GFNI on .NET 10); elsewhere it clears them element by element after.
        /// </summary>
        public bool ClearsByVector => _clears;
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
#if NET8_0_OR_GREATER
            _clears = ClearedRows.Plan(mask, absent, out _, out _, out _);
            _laneDistance = _clears || !Vector128.IsHardwareAccelerated ? 0 : LaneDistance(absent, mask.Length);
            if (_laneDistance != 0)
            {
                int laneWidth = Vector256.IsHardwareAccelerated ? 32 : 16;
                var values = new byte[mask.Length];
                for (int i = 0; i < absent.Length; i += 3)
                    values.AsSpan(absent[i + 1], absent[i + 2]).Fill(0xFF);
                _laneMask = Repeat(mask, laneWidth, laneWidth, out _lanePeriod);
                _laneValues = Repeat(values, laneWidth, laneWidth, out _);
                bool whole = Array.TrueForAll(mask, b => b == 0 || b == 0xFF);
                if (whole && Ssse3.IsSupported)
                {
                    int d = _laneDistance;
                    _laneIndex = new byte[16 / d][];
                    for (int row = 0; row < _laneIndex.Length; row++)
                    {
                        var index = _laneIndex[row] = new byte[_laneValues.Length];
                        for (int s = 0; s < index.Length; s++)
                            index[s] = _laneValues[s] != 0 ? (byte)((s - s % d - row * d) & 15) : (byte)0x80;
                    }

                    _laneOnes = new byte[_laneValues.Length];
                    for (int s = 0; s < _laneOnes.Length; s++)
                        _laneOnes[s] = _laneMask[s] != 0 && _laneValues[s] == 0 ? (byte)1 : (byte)0;
                }
                else if (whole && AdvSimd.Arm64.IsSupported)
                {
                    _laneFlags = new byte[_laneValues.Length];
                    _laneOthers = new byte[_laneValues.Length];
                    for (int s = 0; s < _laneFlags.Length; s++)
                    {
                        _laneFlags[s] = _laneValues[s] != 0 && s % _laneDistance == 0 ? (byte)0xFF : (byte)0;
                        _laneOthers[s] = _laneValues[s] != 0 ? (byte)0 : _laneMask[s];
                    }
                }
            }
#endif
            var words = Repeat(mask, 8, 0, out _);
            _words = new ulong[words.Length / 8];
            for (int i = 0; i < _words.Length; i++)
                _words[i] = Unsafe.ReadUnaligned<ulong>(ref words[i * 8]);
#if NET8_0_OR_GREATER
            // Not on Ice Lake (NinoSimd.Prefer512): GitHub's Xeon Platinum 8370C wrote 1,000 8-byte structs with a
            // padding byte in 116 ns with 64-byte vectors, 83 with 32-byte ones (MemoryPack's copy 88).
            if (Vector128.IsHardwareAccelerated)
            {
                int width = NinoSimd.Prefer512 ? 64 : Vector256.IsHardwareAccelerated ? 32 : 16;
#else
            if (NinoUnsafe.VectorMasks)
            {
                int width = Vector<byte>.Count;
#endif
                _round = Round(mask.Length, width);
                _vectorMask = Repeat(mask, _round, width, out _);
            }
        }

        /// <summary>
        /// The bytes of a round of <see cref="CopyRounds{TVector, TOps, TRound}"/>: whole elements in whole vectors,
        /// four of these at least.
        /// </summary>
        private static int Round(int length, int width)
        {
            int period = Period(length, width), round = period;
            while (round < 4 * width)
                round += period;
            return round;
        }

        /// <summary>
        /// <paramref name="mask"/> repeated over its <paramref name="period"/>, the least multiple of its length that
        /// is a multiple of <paramref name="multiple"/>, and <paramref name="extra"/> bytes more.
        /// </summary>
        private static byte[] Repeat(byte[] mask, int multiple, int extra, out int period)
        {
            period = Period(mask.Length, multiple);
            var bytes = new byte[period + extra];
            mask.AsSpan().CopyTo(bytes);
            // Double the filled prefix until only a partial copy remains.
            for (int filled = mask.Length; filled < bytes.Length;)
            {
                int count = Math.Min(filled, bytes.Length - filled);
                bytes.AsSpan(0, count).CopyTo(bytes.AsSpan(filled));
                filled += count;
            }
            return bytes;
        }

        /// <summary>The first byte offset at which the element and vector phases both return to zero.</summary>
        internal static int Period(int length, int multiple)
        {
            int period = length;
            while (period % multiple != 0)
                period += length;
            return period;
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

            if (_laneDistance != 0 && count * _mask.Length >= 3 * Vector256<byte>.Count)
            {
                int total = count * _mask.Length;
                switch (_laneDistance)
                {
                    case 8:
                        CopyLanes<Lanes64>(ref destination, ref source, total);
                        break;
                    case 4:
                        CopyLanes<Lanes32>(ref destination, ref source, total);
                        break;
                    case 2:
                        CopyLanes<Lanes16>(ref destination, ref source, total);
                        break;
                    default:
                        CopyLanes<Lanes8>(ref destination, ref source, total);
                        break;
                }
                // The first vector, stored without its flags (they may lie before the run), cleared after.
                int first = Math.Min(count, (Unsafe.SizeOf<Vector256<byte>>() + _mask.Length - 1) / _mask.Length);
                ClearAbsent(ref destination, first);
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
