using System;
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
#if NET8_0_OR_GREATER
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
#endif
using Nino.Core.CompilerServices;
using Nino.Core.Internal;

namespace Nino.Core
{
    internal static partial class NinoNullables<T> where T : unmanaged
    {
#if !NET8_0_OR_GREATER
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool TryReadNativeSlots(ref byte source, ref byte destination, int count, int bytes, bool strict)
        {
            int result = NinoKernelHook.TryNullableSlots(ref source, ref destination, null, Stride,
                strict ? Offset : 0, count);
            if (result == 0)
            {
                Unsafe.InitBlockUnaligned(ref destination, 0, (uint)bytes);
                if (strict)
                    NinoChecks.InvalidSlot(ref source, count, Stride);
                else
                    NinoChecks.Flags(ref source, count, Stride);
            }

            return result == 1;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool TryWriteNativeBoolSlots(ref T? item, ref byte destination, int count)
        {
            if (!NativeBoolSlots)
                return false;

            ref byte source = ref Unsafe.As<T?, byte>(ref item);
            int bytes = count * Stride;
            nint distance = Unsafe.ByteOffset(ref source, ref destination);
            if (distance > -bytes && distance < bytes)
                return false;

            int completed = NinoKernelHook.TryNormalizeBoolSlots(ref source, ref destination, count);
            WriteBoolValues(ref Unsafe.Add(ref item, completed),
                ref Unsafe.Add(ref destination, completed * Stride), count - completed);
            return true;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool TryReadNativeBoolSlots(ref byte source, ref bool? destination, int count, int bytes)
        {
            if (!NativeBoolSlots)
                return false;

            ref byte target = ref Unsafe.As<bool?, byte>(ref destination);
            nint distance = Unsafe.ByteOffset(ref source, ref target);
            if (distance > -bytes && distance < bytes)
                return false;

            int completed = NinoKernelHook.TryNormalizeBoolSlots(ref source, ref target, count);
            if (completed != count)
                ReadBoolValues(ref Unsafe.Add(ref source, completed * Stride),
                    ref Unsafe.Add(ref destination, completed), count - completed);
            return true;
        }
#endif

#if NET8_0_OR_GREATER
        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
        internal static void WriteBoolSlots<TVector, TSlots>(ref ushort source, ref ushort target, int count)
            where TVector : struct where TSlots : struct, IBoolSlots<TVector>
        {
            nuint lanes = (uint)(Unsafe.SizeOf<TVector>() / sizeof(ushort));
            nuint last = (uint)count - lanes;
            for (nuint i = 0; i < last; i += lanes)
                WriteBoolGroup<TVector, TSlots>(ref source, ref target, i);
            // End the final vector at the last slot, overlapping only bytes already written.
            WriteBoolGroup<TVector, TSlots>(ref source, ref target, last);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WriteBoolGroup<TVector, TSlots>(ref ushort source, ref ushort target, nuint offset)
            where TVector : struct where TSlots : struct, IBoolSlots<TVector>
        {
            TVector pairs = Unsafe.ReadUnaligned<TVector>(ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref source, offset)));
            Unsafe.WriteUnaligned(ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref target, offset)), TSlots.Normalize(pairs));
        }

        private const ushort InvalidBoolSlotBits = 0xFE00;

        // Extend the low-byte 0/1 flag to mask each slot. Readers check presence bytes separately.
        internal interface IBoolSlots<TVector> where TVector : struct
        {
            static abstract TVector Normalize(TVector pairs);
            static abstract bool HasInvalidValues(TVector pairs);
        }

        private readonly struct BoolSlots64 : IBoolSlots<Vector64<ushort>>
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static bool HasInvalidValues(Vector64<ushort> pairs) =>
                (pairs & Vector64.Create(InvalidBoolSlotBits)) != Vector64<ushort>.Zero;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static Vector64<ushort> Normalize(Vector64<ushort> pairs)
            {
                var active = (pairs << 15).AsInt16() >> 15;
                return pairs & active.AsUInt16();
            }
        }

        /// <summary>
        /// Four slots in a 64-bit word, where no vector of four slots is (x64 and x86 below one 128-bit vector, hosts
        /// without vectors): the presence bit spread over its 16 bits masks the slot, as <see cref="BoolSlots64"/>'s shifts
        /// do.
        /// </summary>
        private readonly struct BoolSlotsWord : IBoolSlots<ulong>
        {
            private const ulong Presence = 0x0001_0001_0001_0001UL;
            private const ulong Invalid = InvalidBoolSlotBits * Presence;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static bool HasInvalidValues(ulong pairs) => (pairs & Invalid) != 0;

            // (bits << 16) - bits is bits * 0xFFFF without a 64-bit multiplication, which 32-bit x86 calls a helper for.
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static ulong Normalize(ulong pairs)
            {
                ulong bits = pairs & Presence;
                return pairs & ((bits << 16) - bits);
            }
        }

        private readonly struct BoolSlots128 : IBoolSlots<Vector128<ushort>>
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static bool HasInvalidValues(Vector128<ushort> pairs) =>
                (pairs & Vector128.Create(InvalidBoolSlotBits)) != Vector128<ushort>.Zero;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static Vector128<ushort> Normalize(Vector128<ushort> pairs)
            {
                var active = (pairs << 15).AsInt16() >> 15;
                return pairs & active.AsUInt16();
            }
        }

        private readonly struct BoolSlots256 : IBoolSlots<Vector256<ushort>>
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static bool HasInvalidValues(Vector256<ushort> pairs) =>
                (pairs & Vector256.Create(InvalidBoolSlotBits)) != Vector256<ushort>.Zero;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static Vector256<ushort> Normalize(Vector256<ushort> pairs)
            {
                var active = (pairs << 15).AsInt16() >> 15;
                return pairs & active.AsUInt16();
            }
        }

        internal readonly struct BoolSlots512 : IBoolSlots<Vector512<ushort>>
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static bool HasInvalidValues(Vector512<ushort> pairs) =>
                (pairs & Vector512.Create(InvalidBoolSlotBits)) != Vector512<ushort>.Zero;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static Vector512<ushort> Normalize(Vector512<ushort> pairs)
            {
                var active = (pairs << 15).AsInt16() >> 15;
                return pairs & active.AsUInt16();
            }
        }
#endif
    }
}
