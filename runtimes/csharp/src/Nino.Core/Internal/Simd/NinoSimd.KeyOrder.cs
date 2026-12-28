#if NET8_0_OR_GREATER
using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using Nino.Core.CompilerServices;

namespace Nino.Core.Internal
{
    // Whether keys ascend: checked while pairs are split, or over an array of them.
    internal static partial class NinoSimd
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool CanSplitOrderedPairs(int count) => AdvSimd.Arm64.IsSupported && count >= 32;

        // The destination arrays belong to an empty list. Publish its count only after the whole split succeeds.
        // Optimize from the first call so the Arm64 loop keeps the preceding group out of the OSR spill slot.
        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
        internal static bool SplitOrderedPairs<T>(ref byte source, ref T first, ref T second, int count)
            where T : unmanaged, IComparable<T>
        {
            // The caller selects a signed or unsigned integer lane, including for an enum's underlying type.
            T previous = NinoUnsafe.Read<T>(ref source);
            first = previous;
            second = NinoUnsafe.Read<T>(ref Unsafe.Add(ref source, Unsafe.SizeOf<T>()));
            var precedingGroup = Vector128.Create(previous).AsByte();
            int i = 1;
            // Keep the size and lane count intrinsic in the loop. OSR otherwise imports them as live locals.
            for (; i <= count - Vector128<T>.Count; i += Vector128<T>.Count)
            {
                nuint offset = (nuint)i * (uint)(2 * Unsafe.SizeOf<T>());
                default(NinoVectors128).Unzip<T>(Vector128.LoadUnsafe(ref source, offset),
                    Vector128.LoadUnsafe(ref source, offset + 16), out var keys, out var values);
                // The distance is part of the instruction: written out per size.
                var preceding = Unsafe.SizeOf<T>() switch
                {
                    1 => AdvSimd.ExtractVector128(precedingGroup, keys, 15),
                    2 => AdvSimd.ExtractVector128(precedingGroup, keys, 14),
                    4 => AdvSimd.ExtractVector128(precedingGroup, keys, 12),
                    _ => AdvSimd.ExtractVector128(precedingGroup, keys, 8),
                };
                if (!Vector128.GreaterThanAll(keys.As<byte, T>(), preceding.As<byte, T>()))
                    return false;

                keys.As<byte, T>().StoreUnsafe(ref first, (nuint)i);
                values.As<byte, T>().StoreUnsafe(ref second, (nuint)i);
                precedingGroup = keys;
            }

            previous = precedingGroup.As<byte, T>().GetElement(Vector128<T>.Count - 1);
            for (; i < count; i++)
            {
                ref byte pair = ref Unsafe.Add(ref source, i * (2 * Unsafe.SizeOf<T>()));
                T key = NinoUnsafe.Read<T>(ref pair);
                if (key.CompareTo(previous) <= 0)
                    return false;

                Unsafe.Add(ref first, i) = previous = key;
                Unsafe.Add(ref second, i) = NinoUnsafe.Read<T>(ref Unsafe.Add(ref pair, Unsafe.SizeOf<T>()));
            }

            return true;
        }

        /// <summary>Checks adjacent keys under the numeric default comparer. NaNs compare less than numbers.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static bool IncreasingKeys<T>(ref T first, int count)
            where T : unmanaged, IComparable<T>
        {
            int i = 1;
            bool floating = typeof(T) == typeof(float) || typeof(T) == typeof(double);
            if (Vector.IsHardwareAccelerated)
            {
                int lanes = Vector<T>.Count;
                for (; i <= count - lanes; i += lanes)
                {
                    var previous = Unsafe.ReadUnaligned<Vector<T>>(ref Unsafe.As<T, byte>(ref Unsafe.Add(ref first, i - 1)));
                    var next = Unsafe.ReadUnaligned<Vector<T>>(ref Unsafe.As<T, byte>(ref Unsafe.Add(ref first, i)));
                    var ordered = Vector.GreaterThan(next, previous);
                    if (floating)
                        ordered |= Vector.Equals(next, next) & ~Vector.Equals(previous, previous);
                    if (Vector.AsVectorByte(ordered) != new Vector<byte>(byte.MaxValue))
                        return false;
                }
            }

            for (; i < count; i++)
                if (Unsafe.Add(ref first, i).CompareTo(Unsafe.Add(ref first, i - 1)) <= 0)
                    return false;
            return true;
        }

        /// <summary>Compares two adjacent 128-bit keys per step, using an unsigned low word.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static bool? IncreasingWideKeys<T>(ref T first, int count, bool signed)
            where T : unmanaged, IComparable<T>
        {
            if ((!AdvSimd.Arm64.IsSupported && !Sse42.IsSupported) ||
                !(signed ? WideIntegerLayout.Signed : WideIntegerLayout.Unsigned))
                return null;

            ref byte keys = ref Unsafe.As<T, byte>(ref first);
            int i = 1;
            for (; i < count - 1; i += 2)
            {
                var middle = Vector128.LoadUnsafe(ref keys, (nuint)i * 16);
                default(NinoVectors128).Unzip<ulong>(Vector128.LoadUnsafe(ref keys, (nuint)(i - 1) * 16), middle,
                    out var beforeLow, out var beforeHigh);
                default(NinoVectors128).Unzip<ulong>(middle, Vector128.LoadUnsafe(ref keys, (nuint)(i + 1) * 16),
                    out var afterLow, out var afterHigh);
                var greater = signed
                    ? Vector128.GreaterThan(afterHigh.AsInt64(), beforeHigh.AsInt64()).AsUInt64()
                    : Vector128.GreaterThan(afterHigh.AsUInt64(), beforeHigh.AsUInt64());
                greater |= Vector128.Equals(afterHigh.AsUInt64(), beforeHigh.AsUInt64()) &
                           Vector128.GreaterThan(afterLow.AsUInt64(), beforeLow.AsUInt64());
                if (greater != Vector128.Create(ulong.MaxValue))
                    return false;
            }

            return i >= count || Unsafe.Add(ref first, i).CompareTo(Unsafe.Add(ref first, i - 1)) > 0;
        }

        private static class WideIntegerLayout
        {
            internal static readonly bool Signed = LowFirst(-((Int128)3 << 64) + 7, ulong.MaxValue - 2);
            internal static readonly bool Unsigned = LowFirst(((UInt128)3 << 64) + 7, 3);

            private static bool LowFirst<T>(T value, ulong high) where T : unmanaged
            {
                if (Unsafe.SizeOf<T>() != 16)
                    return false;
                ref ulong first = ref Unsafe.As<T, ulong>(ref value);
                return first == 7 && Unsafe.Add(ref first, 1) == high;
            }
        }
    }
}
#endif
