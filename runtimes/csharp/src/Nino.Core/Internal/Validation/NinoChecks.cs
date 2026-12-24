using System;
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
    /// <summary>
    /// Checks of values read from the data that Nino never writes otherwise: a <c>bool</c> other than 0 or 1, in every
    /// mode. Where the check goes decides what it costs the other types, so: a single bool by its own read
    /// (<see cref="Reader.ReadBool"/> and <see cref="NinoUnsafe.ReadBool"/>, which generated code uses for bool members),
    /// or out of line (<see cref="NinoLayout{T}.Read"/>, the top-level APIs through the formatter); a block of them in
    /// the data, before it is copied (<see cref="Bools(ref byte, int)"/>), behind a JIT-time test of the type written
    /// in place (<c>typeof(T) == typeof(bool)</c>), not in a helper: in a large method the inliner gives up on a helper,
    /// even one that folds away.
    /// </summary>
    internal static class NinoChecks
    {
        /// <summary>Throws if a byte of the <paramref name="count"/> at <paramref name="first"/> is neither 0 nor 1.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void Bools(ref byte first, int count)
        {
#if NET8_0_OR_GREATER
            if (count == 1)
            {
                byte value = first;
                if (value > 1)
                    NinoThrow.InvalidBool(value);
                return;
            }

            // Vectorized by the runtime.
            int at = MemoryMarshal.CreateReadOnlySpan(ref first, count).IndexOfAnyExcept((byte)0, (byte)1);
            if (at >= 0)
                NinoThrow.InvalidBool(Unsafe.Add(ref first, at));
#else
            // Eight at a time: any bit other than each byte's lowest.
            const ulong high = 0xFEFE_FEFE_FEFE_FEFE;
            int i = 0;
            ulong any = 0;
            for (; i + 8 <= count; i += 8)
                any |= Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref first, i));
            for (; i < count; i++)
                any |= Unsafe.Add(ref first, i);
            if ((any & high) != 0)
                NinoThrow.InvalidBool(2);
#endif
        }

        /// <summary>
        /// Throws if a presence byte of the <paramref name="count"/> raw nullables at <paramref name="first"/>,
        /// <paramref name="stride"/> bytes apart, is neither 0 nor 1.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void Flags(ref byte first, int count, int stride)
        {
            if (!ValidFlags(ref first, count, stride))
                NinoThrow.InvalidPresence(Strided(ref first, count, stride));
        }

        /// <summary>Whether every presence byte <see cref="Flags"/> checks is 0 or 1.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static bool ValidFlags(ref byte first, int count, int stride)
        {
#if NET8_0_OR_GREATER
            if (count >= 128 && TryValidateStrided(ref first, count * stride, stride))
                return true;
#endif
            int any;
            if (count is 2 or 3)
            {
                any = first | Unsafe.Add(ref first, stride);
                if (count == 3)
                    any |= Unsafe.Add(ref first, 2 * stride);
            }
            else
            {
                any = Strided(ref first, count, stride);
            }
            return (any & 0xFE) == 0;
        }

        /// <summary>Checks presence, padding and absent values of complete fixed-stride nullable slots.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void Slots(ref byte first, int count, int stride, int offset)
        {
            if (!ValidSlots(ref first, count, stride, offset, stride - offset))
                InvalidSlot(ref first, count, stride);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void InvalidSlot(ref byte first, int count, int stride)
        {
            Flags(ref first, count, stride);
            NinoThrow.InvalidSlot();
        }

        // The offset and size are independent for T?, and equal for NinoNullable<T>.
        internal static bool ValidSlots(ref byte first, int count, int stride, int offset, int size)
        {
#if NET8_0_OR_GREATER
            if ((AdvSimd.Arm64.IsSupported || Sse2.IsSupported) && BitConverter.IsLittleEndian && count >= 8 &&
                stride == offset + size)
            {
                if (stride == 16 && offset is 1 or 2 or 4 or 8)
                    return WideSlots16<CheckSlots16>(ref first, ref first, count * 16, offset);
                if (stride == 24 && offset == 8)
                    return ValidSlots24(ref first, count);
            }
#endif
            uint bad = 0;
            for (int n = count; n > 0; n--, first = ref Unsafe.Add(ref first, stride))
            {
                uint absent = (uint)first - 1;
                bad |= (uint)first & 0xFE;
                for (int b = 1; b < offset; b++)
                    bad |= Unsafe.Add(ref first, b);
                for (int b = offset; b < offset + size; b++)
                    bad |= Unsafe.Add(ref first, b) & absent;
            }

            return bad == 0;
        }

#if NET8_0_OR_GREATER
        private readonly struct CheckVectorFlags { }
        private readonly struct CheckVectorSlots { }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool CopyVectorSlots(ref byte source, ref byte target, int count, int offset, bool strict) =>
            strict ? MoveVectorSlots<CheckVectorSlots>(ref source, ref target, count, offset)
                   : MoveVectorSlots<CheckVectorFlags>(ref source, ref target, count, offset);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool MoveVectorSlots<TMode>(ref byte source, ref byte target, int count, int offset)
            where TMode : struct =>
            offset switch
            {
                1 => MoveVectorSlots<TMode, byte>(ref source, ref target, count),
                2 => MoveVectorSlots<TMode, ushort>(ref source, ref target, count),
                4 => MoveVectorSlots<TMode, uint>(ref source, ref target, count),
                8 => MoveVectorSlots<TMode, ulong>(ref source, ref target, count),
                _ => MoveVectorSlots<TMode, Vector128<byte>>(ref source, ref target, count),
            };

        // A flag word followed by a complete vector. No load or store reaches into the next slot,
        // so the last slot uses exactly the same path. The caller publishes a read only on success.
        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
        private static bool MoveVectorSlots<TMode, THeader>(ref byte source, ref byte target, int count)
            where TMode : struct where THeader : unmanaged
        {
            int offset = Unsafe.SizeOf<THeader>();
            int stride = offset + 16;
            ulong bad = 0;
            var absent = Vector128<ulong>.Zero;
            for (; count > 0; count--)
            {
                ulong header = offset == 1 ? source : offset == 2 ? Unsafe.ReadUnaligned<ushort>(ref source)
                    : offset == 4 ? Unsafe.ReadUnaligned<uint>(ref source) : Unsafe.ReadUnaligned<ulong>(ref source);
                ulong upper = offset == 16 ? Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref source, 8)) : 0;
                byte flag = (byte)header;
                var payload = Vector128.LoadUnsafe(ref source, (nuint)offset);
                if (typeof(TMode) == typeof(CheckVectorSlots))
                {
                    bad |= (header & ~1UL) | upper;
                    absent |= payload.AsUInt64() & Vector128.Create((ulong)(flag & 1) - 1);
                }
                else
                    bad |= (uint)flag & 0xFE;

                if (offset == 1)
                    target = (byte)header;
                else if (offset == 2)
                    Unsafe.WriteUnaligned(ref target, (ushort)header);
                else if (offset == 4)
                    Unsafe.WriteUnaligned(ref target, (uint)header);
                else
                    Unsafe.WriteUnaligned(ref target, header);
                if (offset == 16)
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref target, 8), upper);
                payload.StoreUnsafe(ref target, (nuint)offset);
                source = ref Unsafe.Add(ref source, stride);
                target = ref Unsafe.Add(ref target, stride);
            }

            return bad == 0 && absent == Vector128<ulong>.Zero;
        }

        private readonly struct CheckSlots16;
        private readonly struct MoveSlots16;

        private readonly struct Header8;
        private readonly struct NarrowHeader;

        // One 64-byte row for each header width (1, 2, 4, 8), then comparison constants.
        private static ReadOnlySpan<ulong> SlotMasks16 =>
        [
            0xFE, 0, 0xFE, 0, 0xFE, 0, 0xFE, 0,
            0xFFFE, 0, 0xFFFE, 0, 0xFFFE, 0, 0xFFFE, 0,
            0xFFFFFFFE, 0, 0xFFFFFFFE, 0, 0xFFFFFFFE, 0, 0xFFFFFFFE, 0,
            ~1UL, 0, ~1UL, 0, ~1UL, 0, ~1UL, 0,
            0, 0, 0, 0, 0, 0, 0, 0,
            1, 1, 1, 1, 1, 1, 1, 1,
        ];

        // The source and destination are disjoint. The caller clears destination if validation fails.
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static bool CopySlots16(ref byte first, ref byte destination, int count, int offset) =>
            WideSlots16<MoveSlots16>(ref destination, ref first, count * 16, offset);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool WideSlots16<TMode>(ref byte target, ref byte source, int bytes, int offset) =>
            offset == 8
                ? WideSlots16<TMode, Header8>(ref target, ref source, bytes, 192)
                : WideSlots16<TMode, NarrowHeader>(ref target, ref source, bytes,
                    (nuint)System.Numerics.BitOperations.TrailingZeroCount((uint)offset) * 64);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool WideSlots16<TMode, THeader>(ref byte target, ref byte source, int bytes, nuint maskOffset)
        {
            if (AdvSimd.Arm64.IsSupported && typeof(TMode) == typeof(MoveSlots16) &&
                typeof(THeader) == typeof(Header8) && bytes >= 64)
                return CopyArm64Slots16(ref target, ref source, bytes);
            if (bytes >= 64 && NinoSimd.Prefer512 && Avx512BW.IsSupported)
                return WideSlots16<Vector512<byte>, NinoVectors512, TMode, THeader>(ref target, ref source, bytes, maskOffset);
            if (bytes >= 32 && Avx2.IsSupported)
                return WideSlots16<Vector256<byte>, NinoVectors256, TMode, THeader>(ref target, ref source, bytes, maskOffset);
            return WideSlots16<Vector128<byte>, NinoVectors128, TMode, THeader>(ref target, ref source, bytes, maskOffset);
        }

        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
        private static bool WideSlots16<TVector, TOps, TMode, THeader>(ref byte target, ref byte source, int bytes,
            nuint maskOffset)
            where TVector : struct
            where TOps : struct, INinoVectors<TVector>
        {
            var ops = default(TOps);
            int width = Unsafe.SizeOf<TVector>();
            int group = 4 * width;
            ref byte masks = ref Unsafe.As<ulong, byte>(ref MemoryMarshal.GetReference(SlotMasks16));
            var header = ops.Load(ref masks, maskOffset);
            var zero = ops.Load(ref masks, 256);
            bool narrow = typeof(THeader) == typeof(NarrowHeader);
            var one = narrow ? ops.Load(ref masks, 320) : default;
            TVector bad = default;
            for (; bytes >= group; bytes -= group)
            {
                var a = ops.Load(ref source, 0);
                var b = ops.Load(ref source, (nuint)width);
                var c = ops.Load(ref source, (nuint)(2 * width));
                var d = ops.Load(ref source, (nuint)(3 * width));
                if (typeof(TMode) == typeof(MoveSlots16))
                {
                    ops.Store(a, ref target, 0);
                    ops.Store(b, ref target, (nuint)width);
                    ops.Store(c, ref target, (nuint)(2 * width));
                    ops.Store(d, ref target, (nuint)(3 * width));
                    target = ref Unsafe.Add(ref target, group);
                }
                bad = ops.Or(bad, ops.Or(
                    ops.Or(ops.InvalidSlots16(a, header, zero, one, narrow), ops.InvalidSlots16(b, header, zero, one, narrow)),
                    ops.Or(ops.InvalidSlots16(c, header, zero, one, narrow), ops.InvalidSlots16(d, header, zero, one, narrow))));
                source = ref Unsafe.Add(ref source, group);
            }

            for (; bytes >= width; bytes -= width)
            {
                var slots = ops.Load(ref source, 0);
                if (typeof(TMode) == typeof(MoveSlots16))
                {
                    ops.Store(slots, ref target, 0);
                    target = ref Unsafe.Add(ref target, width);
                }
                bad = ops.Or(bad, ops.InvalidSlots16(slots, header, zero, one, narrow));
                source = ref Unsafe.Add(ref source, width);
            }

            // The overlapping final vector still starts at a complete slot and ends inside the run.
            if (bytes != 0)
            {
                var tail = ops.Load(ref Unsafe.Add(ref source, bytes - width), 0);
                if (typeof(TMode) == typeof(MoveSlots16))
                    ops.Store(tail, ref Unsafe.Add(ref target, bytes - width), 0);
                bad = ops.Or(bad, ops.InvalidSlots16(tail, header, zero, one, narrow));
            }

            return !ops.HasMaskedBits(bad, Vector128.Create(ulong.MaxValue));
        }

        // The caller has checked that the runs are disjoint. Keep headers and absent payload bits
        // in separate accumulators so the header mask is applied just once.
        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
        private static bool CopyArm64Slots16(ref byte target, ref byte source, int bytes)
        {
            int whole = bytes & -64;
            var flags = Vector128<ulong>.Zero;
            var absent = Vector128<ulong>.Zero;
            for (int remaining = whole; remaining != 0; remaining -= 64)
            {
                var a = Vector128.LoadUnsafe(ref source, 0).AsUInt64();
                var b = Vector128.LoadUnsafe(ref source, 16).AsUInt64();
                var c = Vector128.LoadUnsafe(ref source, 32).AsUInt64();
                var d = Vector128.LoadUnsafe(ref source, 48).AsUInt64();
                a.AsByte().StoreUnsafe(ref target, 0);
                b.AsByte().StoreUnsafe(ref target, 16);
                c.AsByte().StoreUnsafe(ref target, 32);
                d.AsByte().StoreUnsafe(ref target, 48);

                var firstFlags = AdvSimd.Arm64.UnzipEven(a, b);
                var secondFlags = AdvSimd.Arm64.UnzipEven(c, d);
                var firstValues = AdvSimd.Arm64.UnzipOdd(a, b);
                var secondValues = AdvSimd.Arm64.UnzipOdd(c, d);
                flags |= firstFlags | secondFlags;
                absent |= (firstValues & Vector128.Equals(firstFlags, Vector128<ulong>.Zero)) |
                          (secondValues & Vector128.Equals(secondFlags, Vector128<ulong>.Zero));
                source = ref Unsafe.Add(ref source, 64);
                target = ref Unsafe.Add(ref target, 64);
            }

            int tail = bytes - whole;
            return ((flags & Vector128.Create(~1UL)) | absent) == Vector128<ulong>.Zero && (tail == 0 ||
                WideSlots16<Vector128<byte>, NinoVectors128, MoveSlots16, Header8>(
                    ref target, ref source, tail, 192));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool ValidSlots24(ref byte first, int count)
        {
            var flag = Vector128.Create(1UL);
            var bad = Vector128<ulong>.Zero;
            int pairs = count / 2;
            for (int i = 0; i < pairs; i++, first = ref Unsafe.Add(ref first, 48))
            {
                // Two 24-byte slots span three vectors: [flag, value], [value, flag], [value, value].
                var low = Unsafe.ReadUnaligned<Vector128<ulong>>(ref first);
                var middle = Unsafe.ReadUnaligned<Vector128<ulong>>(ref Unsafe.Add(ref first, 16));
                var high = Unsafe.ReadUnaligned<Vector128<ulong>>(ref Unsafe.Add(ref first, 32));
                var absent = (Vector128.Shuffle(low, Vector128<ulong>.Zero) & flag) - flag;
                bad |= low & (Vector128.Create(~1UL, 0UL) | (absent & Vector128.Create(0UL, ulong.MaxValue)));
                bad |= middle & (Vector128.Create(0UL, ~1UL) | (absent & Vector128.Create(ulong.MaxValue, 0UL)));
                bad |= high & ((Vector128.Shuffle(middle, flag) & flag) - flag);
            }

            if ((count & 1) != 0)
            {
                ulong presence = Unsafe.ReadUnaligned<ulong>(ref first);
                bad |= Vector128.CreateScalar(presence & ~1UL);
                if ((presence & 1) == 0)
                    bad |= Unsafe.ReadUnaligned<Vector128<ulong>>(ref Unsafe.Add(ref first, 8));
            }

            return bad == Vector128<ulong>.Zero;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryValidateStrided(ref byte first, int bytes, int stride)
        {
            if (NinoSimd.Prefer512)
                return ValidFlagBlocks<Vector512<byte>, NinoVectors512>(ref first, bytes, stride);
            if (Vector256.IsHardwareAccelerated)
                return ValidFlagBlocks<Vector256<byte>, NinoVectors256>(ref first, bytes, stride);
            return Vector128.IsHardwareAccelerated &&
                   ValidFlagBlocks<Vector128<byte>, NinoVectors128>(ref first, bytes, stride);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool CopyBoolVectors(ref byte target, ref byte source, int bytes)
        {
            var mask = Vector128.Create(0xFEFE_FEFE_FEFE_FEFEUL);
            if (NinoSimd.Prefer512 && bytes >= 64)
                return CopyFlags<Vector512<byte>, NinoVectors512>(ref target, ref source, bytes, mask);
            if (Vector256.IsHardwareAccelerated && bytes >= 32)
                return CopyFlags<Vector256<byte>, NinoVectors256>(ref target, ref source, bytes, mask);
            return CopyFlags<Vector128<byte>, NinoVectors128>(ref target, ref source, bytes, mask);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool CopyFlagWindow<TVector, TOps>(ref byte target, ref byte source, int bytes, Vector128<ulong> mask)
            where TVector : struct where TOps : struct, INinoVectors<TVector>
        {
            // Both loads precede validation and the stores, so this works even for an overlapping reused slot.
            var ops = default(TOps);
            nuint end = (nuint)(bytes - Unsafe.SizeOf<TVector>());
            var first = ops.Load(ref source, 0);
            var last = ops.Load(ref source, end);
            if (ops.HasMaskedBits(ops.Or(first, last), mask))
                return false;
            ops.Store(first, ref target, 0);
            ops.Store(last, ref target, end);
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool CopyFlagsBest(ref byte target, ref byte source, int bytes, Vector128<ulong> mask)
        {
            if (NinoSimd.Prefer512)
                return CopyFlags<Vector512<byte>, NinoVectors512>(ref target, ref source, bytes, mask);
            if (Vector256.IsHardwareAccelerated)
                return CopyFlags<Vector256<byte>, NinoVectors256>(ref target, ref source, bytes, mask);
            return Vector128.IsHardwareAccelerated &&
                   CopyFlags<Vector128<byte>, NinoVectors128>(ref target, ref source, bytes, mask);
        }

        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
        internal static bool CopyFlags<TVector, TOps>(ref byte target, ref byte source, int bytes, Vector128<ulong> mask)
            where TVector : struct
            where TOps : struct, INinoVectors<TVector>
        {
            var ops = default(TOps);
            int width = Unsafe.SizeOf<TVector>();
            int group = 4 * width;
            TVector any = default;
            for (; bytes >= group; bytes -= group)
            {
                var a = ops.Load(ref source, 0);
                var b = ops.Load(ref source, (nuint)width);
                var c = ops.Load(ref source, (nuint)(2 * width));
                var d = ops.Load(ref source, (nuint)(3 * width));
                ops.Store(a, ref target, 0);
                ops.Store(b, ref target, (nuint)width);
                ops.Store(c, ref target, (nuint)(2 * width));
                ops.Store(d, ref target, (nuint)(3 * width));
                any = ops.Or(any, ops.Or(ops.Or(a, b), ops.Or(c, d)));
                source = ref Unsafe.Add(ref source, group);
                target = ref Unsafe.Add(ref target, group);
            }

            for (; bytes >= width; bytes -= width)
            {
                var bits = ops.Load(ref source, 0);
                ops.Store(bits, ref target, 0);
                any = ops.Or(any, bits);
                source = ref Unsafe.Add(ref source, width);
                target = ref Unsafe.Add(ref target, width);
            }

            // A partial final vector overlaps the previous one at the same mask phase.
            if (bytes != 0)
            {
                var tail = ops.Load(ref Unsafe.Add(ref source, bytes - width), 0);
                ops.Store(tail, ref Unsafe.Add(ref target, bytes - width), 0);
                any = ops.Or(any, tail);
            }

            return !ops.HasMaskedBits(any, mask);
        }

        /// <summary>
        /// <see cref="CopyFlagsBest"/> on x64 with every store but the first and the last on a whole vector of the
        /// target: the loads follow the source at any phase (a split load costs less than a split store), and the
        /// presence mask is rotated once to the phase of the target's vectors in the run. Copying T? slots from the
        /// wire changes no byte, so nothing is realigned in registers: one OR a vector beside the copy.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool CopyFlagsLinedBest(ref byte target, ref byte source, int bytes, Vector128<ulong> mask)
        {
            if (NinoSimd.Prefer512)
                return CopyFlagsLined<Vector512<byte>, NinoVectors512>(ref target, ref source, bytes, mask);
            if (Vector256.IsHardwareAccelerated)
                return CopyFlagsLined<Vector256<byte>, NinoVectors256>(ref target, ref source, bytes, mask);
            return CopyFlagsLined<Vector128<byte>, NinoVectors128>(ref target, ref source, bytes, mask);
        }

        /// <summary>
        /// <see cref="CopyFlagsLinedBest"/> at one width: <paramref name="bytes"/> is at least two vectors and a whole
        /// number of strides, and the stride divides 16, so the last vector, at <c>bytes - width</c>, starts an element.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
        internal static bool CopyFlagsLined<TVector, TOps>(ref byte target, ref byte source, int bytes, Vector128<ulong> mask)
            where TVector : struct
            where TOps : struct, INinoVectors<TVector>
        {
            var ops = default(TOps);
            nuint width = (nuint)Unsafe.SizeOf<TVector>();
            nuint end = (nuint)bytes - width;
            var first = ops.Load(ref source, 0);
            var last = ops.Load(ref source, end);
            ops.Store(first, ref target, 0);
            nuint at = NinoUnsafe.BytesToAligned(ref target, width);
            // A body vector at offset `at` (+ a multiple of 16) sees the flags `at % 16` bytes further on.
            var lined = Vector128.Shuffle(mask.AsByte(),
                (Vector128.Create((byte)0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15) +
                 Vector128.Create((byte)at)) & Vector128.Create((byte)15)).AsUInt64();
            TVector any = default;
            for (; at + 3 * width < end; at += 4 * width)
            {
                var a = ops.Load(ref source, at);
                var b = ops.Load(ref source, at + width);
                var c = ops.Load(ref source, at + 2 * width);
                var d = ops.Load(ref source, at + 3 * width);
                ops.Store(a, ref target, at);
                ops.Store(b, ref target, at + width);
                ops.Store(c, ref target, at + 2 * width);
                ops.Store(d, ref target, at + 3 * width);
                any = ops.Or(any, ops.Or(ops.Or(a, b), ops.Or(c, d)));
            }

            for (; at < end; at += width)
            {
                var a = ops.Load(ref source, at);
                ops.Store(a, ref target, at);
                any = ops.Or(any, a);
            }

            ops.Store(last, ref target, end);
            return !ops.HasMaskedBits(ops.Or(first, last), mask) && !ops.HasMaskedBits(any, lined);
        }

        // Three vector phases fit in 192 bytes. The extra 24 bytes let the first mask start at any byte phase.
        private static ReadOnlySpan<ulong> FlagMasks24 =>
        [
            0xFE, 0, 0, 0xFE, 0, 0, 0xFE, 0, 0,
            0xFE, 0, 0, 0xFE, 0, 0, 0xFE, 0, 0,
            0xFE, 0, 0, 0xFE, 0, 0, 0xFE, 0, 0,
        ];

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool CopyFlagsLined24Best(ref byte target, ref byte source, int bytes)
        {
            // Fused stores could overwrite unread source bytes or change the eventual diagnostic.
            // Leave aliased buffers to the shared check and Memmove.
            nint distance = Unsafe.ByteOffset(ref source, ref target);
            if (distance > -bytes && distance < bytes)
                return false;
            if (NinoSimd.Prefer512)
                return CopyFlagsLined24<Vector512<byte>, NinoVectors512>(ref target, ref source, bytes);
            if (Vector256.IsHardwareAccelerated)
                return CopyFlagsLined24<Vector256<byte>, NinoVectors256>(ref target, ref source, bytes);
            return CopyFlagsLined24<Vector128<byte>, NinoVectors128>(ref target, ref source, bytes);
        }

        /// <summary>
        /// Copies disjoint runs of at least three vectors of whole 24-byte slots. Body stores start on the
        /// destination's vector boundaries. Three vectors return to the same flag phase at every width.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
        internal static bool CopyFlagsLined24<TVector, TOps>(ref byte target, ref byte source, int bytes)
            where TVector : struct
            where TOps : struct, INinoVectors<TVector>
        {
            var ops = default(TOps);
            nuint width = (nuint)Unsafe.SizeOf<TVector>();
            nuint end = (nuint)bytes - width;
            nuint at = NinoUnsafe.BytesToAligned(ref target, width);
            nuint phase = at % 24;
            ref byte masks = ref Unsafe.As<ulong, byte>(ref MemoryMarshal.GetReference(FlagMasks24));

            var first = ops.Load(ref source, 0);
            ops.Store(first, ref target, 0);
            TVector a = default, b = default, c = default;
            for (; at + 2 * width < end; at += 3 * width)
            {
                var x = ops.Load(ref source, at);
                var y = ops.Load(ref source, at + width);
                var z = ops.Load(ref source, at + 2 * width);
                ops.Store(x, ref target, at);
                ops.Store(y, ref target, at + width);
                ops.Store(z, ref target, at + 2 * width);
                a = ops.Or(a, x);
                b = ops.Or(b, y);
                c = ops.Or(c, z);
            }

            if (at < end)
            {
                var x = ops.Load(ref source, at);
                ops.Store(x, ref target, at);
                a = ops.Or(a, x);
                at += width;
                if (at < end)
                {
                    var y = ops.Load(ref source, at);
                    ops.Store(y, ref target, at);
                    b = ops.Or(b, y);
                }
            }

            var last = ops.Load(ref source, end);
            ops.Store(last, ref target, end);
            var body = ops.Or(ops.And(a, ops.Load(ref masks, phase)),
                ops.Or(ops.And(b, ops.Load(ref masks, phase + width)),
                    ops.And(c, ops.Load(ref masks, phase + 2 * width))));
            // The end is at a whole slot, so the last vector's mask starts width bytes before phase zero.
            var edges = ops.Or(ops.And(first, ops.Load(ref masks, 0)),
                ops.And(last, ops.Load(ref masks, 2 * width)));
            return !ops.HasMaskedBits(ops.Or(body, edges), Vector128.Create(ulong.MaxValue));
        }

        // Tier 0 leaves calls inside the scan, so compile this validator with its helpers inlined from the start.
        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
        internal static bool ValidFlagBlocks<TVector, TOps>(ref byte first, int bytes, int stride)
            where TVector : struct
            where TOps : struct, INinoVectors<TVector>
        {
            if (!TryFlagMask(stride, out var mask))
                return false;

            int width = Unsafe.SizeOf<TVector>();
            int end = bytes & -width;
            TVector bits = default;
            int remaining = end;
            ref byte at = ref ScanFlagGroups<TVector, TOps>(ref first, ref remaining, ref bits, 128);
            at = ref ScanFlagGroups<TVector, TOps>(ref at, ref remaining, ref bits, 64);
            if (width < 64)
                ScanFlagGroups<TVector, TOps>(ref at, ref remaining, ref bits, width);

            if (default(TOps).HasMaskedBits(bits, mask))
                return false;
            for (int offset = end; offset < bytes; offset += stride)
            {
                if ((Unsafe.Add(ref first, offset) & 0xFE) != 0)
                    return false;
            }

            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool TryFlagMask(int stride, out Vector128<ulong> mask)
        {
            switch (stride)
            {
                case 2: mask = Vector128.Create(0x00FE_00FE_00FE_00FEUL); return true;
                case 4: mask = Vector128.Create(0x0000_00FE_0000_00FEUL); return true;
                case 8: mask = Vector128.Create(0xFEUL); return true;
                case 16: mask = Vector128.Create(0xFEUL, 0UL); return true;
                default: mask = default; return false;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ref byte ScanFlagGroups<TVector, TOps>(ref byte at, scoped ref int remaining,
            scoped ref TVector any, int groupBytes)
            where TVector : struct
            where TOps : struct, INinoVectors<TVector>
        {
            var ops = default(TOps);
            int width = Unsafe.SizeOf<TVector>();
            for (; remaining >= groupBytes; remaining -= groupBytes, at = ref Unsafe.Add(ref at, groupBytes))
            {
                var bits = ReadFlagGroup<TVector, TOps>(ref at, 0, Math.Min(groupBytes, 64) / width);
                if (groupBytes == 128)
                    bits = ops.Or(bits, ReadFlagGroup<TVector, TOps>(ref at, 64, 64 / width));
                any = ops.Or(any, bits);
            }

            return ref at;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static TVector ReadFlagGroup<TVector, TOps>(ref byte at, int offset, int vectors)
            where TVector : struct
            where TOps : struct, INinoVectors<TVector>
        {
            var ops = default(TOps);
            int width = Unsafe.SizeOf<TVector>();
            var first = ops.Load(ref at, (nuint)offset);
            if (vectors == 1)
                return first;
            var second = ops.Load(ref at, (nuint)(offset + width));
            var low = ops.Or(first, second);
            if (vectors == 2)
                return low;
            var third = ops.Load(ref at, (nuint)(offset + 2 * width));
            var fourth = ops.Load(ref at, (nuint)(offset + 3 * width));
            var high = ops.Or(third, fourth);
            return ops.Or(low, high);
        }
#endif

        /// <summary>
        /// Throws if a bool of the <paramref name="count"/> at <paramref name="first"/>, <paramref name="stride"/>
        /// bytes apart (the keys or values of raw pairs), is neither 0 nor 1.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void Bools(ref byte first, int count, int stride)
        {
#if NET8_0_OR_GREATER
            // The first bool can be inside a block. End at the last flag, not at the end of its stride.
            if (count >= 128 && TryValidateStrided(ref first, (count - 1) * stride + 1, stride))
                return;
#endif
            int any = Strided(ref first, count, stride);
            if ((any & 0xFE) != 0)
                NinoThrow.InvalidBool(any);
        }

        /// <summary>
        /// Checks <paramref name="count"/> raw values of <typeparamref name="T"/> at <paramref name="first"/>,
        /// <paramref name="stride"/> bytes apart, laid out as in memory: a <c>bool</c> other than 0 or 1, and in
        /// <see cref="NinoSettings.Untrusted"/> mode the fields of <see cref="NinoLayout{T}.Checks"/>. For the raw
        /// paths that copy values (<see cref="NinoLayout{T}.CopiesAsIs"/> false: call only then).
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void Values<T>(ref byte first, int count, int stride)
        {
            if (typeof(T) == typeof(bool))
            {
                if (stride == 1)
                    Bools(ref first, count);
                else
                    Bools(ref first, count, stride);
            }
            else if (NinoLayout<T>.Checks is { } checks)
            {
                NinoLayout.Check(checks, ref first, count, stride, typeof(T));
            }
        }

#if NET8_0_OR_GREATER
        /// <summary>
        /// The fewest bytes of a run of new storage that <see cref="CopyValues{T}"/> checks while it copies: below, a
        /// check pass and a copy cost no more than building and dispatching the vector loop.
        /// </summary>
        internal const int MinFusedBytes = 4096;
#endif

        /// <summary>Copies contiguous Boolean bytes, validating in registers when the destination is unpublished.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void CopyBools(ref byte destination, ref byte source, int count, bool fresh)
        {
            if (count == 1)
            {
                byte bits = source;
                if (bits > 1)
                    NinoThrow.InvalidBool(bits);
                destination = bits;
                return;
            }
            if (count == sizeof(uint))
            {
                uint bits = Unsafe.ReadUnaligned<uint>(ref source);
                if ((bits & 0xFEFE_FEFEu) != 0)
                {
                    Bools(ref source, count);
                    NinoThrow.InvalidBool(2);
                }
                Unsafe.WriteUnaligned(ref destination, bits);
                return;
            }
#if NET8_0_OR_GREATER
            if (Vector128.IsHardwareAccelerated && count >= 16 && (fresh || count <= 32))
            {
                bool valid = count <= 32
                    ? Vector256.IsHardwareAccelerated && count == 32
                        ? CopyFlagWindow<Vector256<byte>, NinoVectors256>(ref destination, ref source, 32,
                            Vector128.Create(0xFEFE_FEFE_FEFE_FEFEUL))
                        : CopyFlagWindow<Vector128<byte>, NinoVectors128>(ref destination, ref source, count,
                            Vector128.Create(0xFEFE_FEFE_FEFE_FEFEUL))
                    : CopyBoolVectors(ref destination, ref source, count);
                if (!valid)
                    RejectBooleanCopy(ref source, count);
                return;
            }
#endif
            Bools(ref source, count);
            if (!fresh)
            {
                MemoryMarshal.CreateReadOnlySpan(ref source, count)
                    .CopyTo(MemoryMarshal.CreateSpan(ref destination, count));
                return;
            }
#if NET8_0_OR_GREATER
            if (NinoUnsafe.IsArm64Short((uint)count))
                NinoUnsafe.CopyArm64Short(ref destination, ref source, (uint)count);
            else
#endif
                NinoUnsafe.CopyToNew(ref destination, ref source, (uint)count);
        }

#if NET8_0_OR_GREATER
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void RejectBooleanCopy(ref byte source, int count)
        {
            Bools(ref source, count);
            // Reject the bytes we already observed even if the caller changed the source during the check.
            NinoThrow.InvalidBool(2);
        }
#endif

        /// <summary>
        /// The raw-run kernel of values Nino checks (<see cref="NinoLayout{T}.CopiesAsIs"/> false, a canonical layout:
        /// bools, and Untrusted mode's fields): copies the <paramref name="count"/> values (not 0) at
        /// <paramref name="source"/> to <paramref name="destination"/>, and throws <see cref="NinoDataException"/> where
        /// one is invalid. Every collection that reads raw values reads them here (<see cref="NinoRuns"/>' raw branch,
        /// <see cref="Reader.ReadUnmanagedRaw{T}(Span{T})"/>, the raw array and list formatters).
        /// Into <paramref name="fresh"/> storage (new, and published by the caller only once the read returns), bools
        /// take <see cref="CopyBools"/>. Other runs of at least <see cref="MinFusedBytes"/> are checked while copied
        /// where they have a vector form (<see cref="NinoValueChecks.TryCopy"/>).
        /// Into storage that holds values (a reused array or list), the data is checked first and then copied, so a
        /// rejected read leaves those values as they were. Out of line: rare, and the checks are large.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void CopyValues<T>(ref byte destination, ref byte source, int count, bool fresh)
        {
            if (typeof(T) == typeof(bool))
            {
                CopyBools(ref destination, ref source, count, fresh);
                return;
            }

            uint bytes = (uint)count * (uint)Unsafe.SizeOf<T>();
#if NET8_0_OR_GREATER
            // A failed fused copy (invalid data, or a layout without one vector pass) falls through: the check below
            // finds and names the invalid value.
            if (fresh && NinoLayout<T>.Checks is { } checks &&
                (checks.TryCopyVectorPresence(ref source, ref destination, count, Unsafe.SizeOf<T>()) ||
                 bytes >= MinFusedBytes && checks.TryCopy(ref source, ref destination, (int)bytes, Unsafe.SizeOf<T>())))
                return;
#endif
            Values<T>(ref source, count, Unsafe.SizeOf<T>());
#if NET8_0_OR_GREATER
            if (Unsafe.SizeOf<T>() == 1 && NinoUnsafe.IsArm64Short(bytes))
                NinoUnsafe.CopyArm64ShortMayOverlap(ref destination, ref source, bytes);
            else
#endif
                NinoUnsafe.CopyToNew(ref destination, ref source, bytes);
        }

        /// <summary>
        /// <paramref name="value"/>, after its fields of <see cref="NinoLayout{T}.Checks"/> are checked (generated code,
        /// in <see cref="NinoSettings.Untrusted"/> mode). By value: the caller's copy never has its address taken.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static T Checked<T>(T value)
        {
            NinoLayout.Check(NinoLayout<T>.Checks, ref Unsafe.As<T, byte>(ref value), 1, 0, typeof(T));
            return value;
        }

        // Branch-free: the bytes are or-ed together, eight a step into four accumulators, so that the loads issue
        // together instead of one a cycle behind each or (1,000 bytes 15 apart: 155 ns instead of 535 on a 2.1 GHz
        // AVX-512 Xeon; four a step, 195 ns).
        private static int Strided(ref byte first, int count, int stride)
        {
            int a = 0, b = 0, c = 0, d = 0;
            nint s = stride, s3 = 3 * s, s4 = 4 * s, s5 = 5 * s, s6 = 6 * s, s7 = 7 * s, s8 = 8 * s;
            ref byte at = ref first;
            int left = count;
            for (; left >= 8; left -= 8)
            {
                a |= at | Unsafe.Add(ref at, s4);
                b |= Unsafe.Add(ref at, s) | Unsafe.Add(ref at, s5);
                c |= Unsafe.Add(ref at, 2 * s) | Unsafe.Add(ref at, s6);
                d |= Unsafe.Add(ref at, s3) | Unsafe.Add(ref at, s7);
                at = ref Unsafe.Add(ref at, s8);
            }

            for (; left > 0; left--)
            {
                a |= at;
                at = ref Unsafe.Add(ref at, s);
            }

            return a | b | c | d;
        }
    }
}
