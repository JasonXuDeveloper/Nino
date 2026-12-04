// Fixed-stride nullable runs: normalize writes and check reads without a second pass.
#if NINO_BURST
using System.Runtime.InteropServices;
using AOT;
using Nino.Core;
using Unity.Burst;
using Unity.Burst.Intrinsics;

namespace Nino.Burst
{
    public static unsafe partial class NinoBurst
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int NullableSlotsFunction(byte* source, byte* target, byte* keep, int stride, int offset, int count);

        [BurstCompile(CompileSynchronously = true)]
        [MonoPInvokeCallback(typeof(NullableSlotsFunction))]
        private static int NullableSlots(byte* source, byte* target, byte* keep, int stride, int offset, int count) =>
            NullableSlotsAll(source, target, keep, stride, offset, count, true);

        [BurstCompile(CompileSynchronously = true)]
        [MonoPInvokeCallback(typeof(NullableSlotsFunction))]
        private static int NullableSlots128(byte* source, byte* target, byte* keep, int stride, int offset, int count) =>
            NullableSlotsAll(source, target, keep, stride, offset, count, false);

        private static int NullableSlotsAll(byte* source, byte* target, byte* keep, int stride, int offset, int count,
            bool wide)
        {
            if (stride != 2 && stride != 4 && stride != 8 && stride != 16 && stride != 24)
                return NinoKernels.NullableSlotsScalar(source, target, keep, stride, offset, count);
            if (wide && X86.Avx2.IsAvx2Supported)
                return NullableSlotsWide(source, target, keep, stride, offset, count);
            if (Arm.Neon.IsNeonSupported)
                return NullableSlotsNarrow(source, target, keep, stride, offset, count);
            if (X86.Ssse3.IsSsse3Supported)
                return NullableSlotsNarrow(source, target, keep, stride, offset, count);
            return NinoKernels.NullableSlotsScalar(source, target, keep, stride, offset, count);
        }

        private static void NullableMasks(byte* keep, int stride, int offset, int length, byte* normalized,
            byte* flagBits)
        {
            int b = 0;
            for (int i = 0; i < length; i++)
            {
                normalized[i] = keep != null ? keep[b] : (byte)(b == 0 || b >= offset ? 0xFF : 0);
                flagBits[i] = (byte)(b == 0 ? 0xFE : 0);
                if (++b == stride)
                    b = 0;
            }
        }

        private static ulong NullableFlag(byte* source) => *source == 0 ? 0UL : ulong.MaxValue;

        private static int NullableSlotsWide(byte* source, byte* target, byte* keep, int stride, int offset, int count)
        {
            if (X86.Avx2.IsAvx2Supported)
            {
                bool write = keep != null, strict = !write && offset != 0;
                int step = stride == 24 ? 4 : 32 / stride;
                int length = step * stride;
                if (count < step)
                    return NullableSlotsNarrow(source, target, keep, stride, offset, count);

                byte* kept = stackalloc byte[96];
                byte* flags = stackalloc byte[96];
                NullableMasks(keep, stride, offset, length, kept, flags);
                var mask0 = X86.Avx.mm256_loadu_si256(kept);
                var flags0 = X86.Avx.mm256_loadu_si256(flags);
                if (stride == 24)
                {
                    var mask1 = X86.Avx.mm256_loadu_si256(kept + 32);
                    var mask2 = X86.Avx.mm256_loadu_si256(kept + 64);
                    var flags1 = X86.Avx.mm256_loadu_si256(flags + 32);
                    var flags2 = X86.Avx.mm256_loadu_si256(flags + 64);
                    // Four slots tile three vectors. Each vector's four words take the flags of
                    // the slots they belong to. The entire group is bounded before any load or store.
                    for (; count >= step; count -= step, source += length, target += length)
                    {
                        ulong a = 0, b = 0, c = 0, d = 0;
                        if (write || strict)
                        {
                            a = NullableFlag(source);
                            b = NullableFlag(source + 24);
                            c = NullableFlag(source + 48);
                            d = NullableFlag(source + 72);
                        }
                        if (!NullableGroup256(source, target, mask0, flags0, new v256(a, a, a, b), write, strict) ||
                            !NullableGroup256(source + 32, target + 32, mask1, flags1, new v256(b, b, c, c), write, strict) ||
                            !NullableGroup256(source + 64, target + 64, mask2, flags2, new v256(c, d, d, d), write, strict))
                            return 0;
                    }
                }
                else
                {
                    byte* indexes = stackalloc byte[32];
                    for (int b = 0; b < 32; b++)
                        indexes[b] = (byte)((b & 15) & ~(stride - 1));
                    var shuffle = X86.Avx.mm256_loadu_si256(indexes);
                    for (; count >= step; count -= step, source += length, target += length)
                    {
                        var value = X86.Avx.mm256_loadu_si256(source);
                        v256 active = default;
                        if (write || strict)
                            active = X86.Avx2.mm256_xor_si256(
                                X86.Avx2.mm256_cmpeq_epi8(X86.Avx2.mm256_shuffle_epi8(value, shuffle), default),
                                new v256(ulong.MaxValue, ulong.MaxValue, ulong.MaxValue, ulong.MaxValue));
                        if (!NullableValue256(value, target, mask0, flags0, active, write, strict))
                            return 0;
                    }
                }
            }

            return NullableSlotsNarrow(source, target, keep, stride, offset, count);
        }

        private static bool NullableGroup256(byte* source, byte* target, v256 keep, v256 flags, v256 active,
            bool write, bool strict)
        {
            if (X86.Avx2.IsAvx2Supported)
                return NullableValue256(X86.Avx.mm256_loadu_si256(source), target, keep, flags, active, write, strict);
            return false;
        }

        private static bool NullableValue256(v256 value, byte* target, v256 keep, v256 flags, v256 active,
            bool write, bool strict)
        {
            if (X86.Avx2.IsAvx2Supported)
            {
                if (write)
                    value = X86.Avx2.mm256_and_si256(value, X86.Avx2.mm256_and_si256(keep, active));
                else
                {
                    var invalid = X86.Avx2.mm256_and_si256(value, flags);
                    if (strict)
                        invalid = X86.Avx2.mm256_or_si256(invalid,
                            X86.Avx2.mm256_andnot_si256(X86.Avx2.mm256_and_si256(keep, active), value));
                    if (X86.Avx2.mm256_movemask_epi8(X86.Avx2.mm256_cmpeq_epi8(invalid, default)) != -1)
                        return false;
                }

                X86.Avx.mm256_storeu_si256(target, value);
                return true;
            }

            return false;
        }

        private static int NullableSlotsNarrow(byte* source, byte* target, byte* keep, int stride, int offset, int count)
        {
            bool write = keep != null, strict = !write && offset != 0;
            int step = stride == 24 ? 2 : 16 / stride;
            int length = step * stride;
            if (count < step)
                return NinoKernels.NullableSlotsScalar(source, target, keep, stride, offset, count);

            byte* kept = stackalloc byte[48];
            byte* flags = stackalloc byte[48];
            NullableMasks(keep, stride, offset, length, kept, flags);
            var mask0 = Load(kept);
            var flags0 = Load(flags);
            if (stride == 24)
            {
                var mask1 = Load(kept + 16);
                var mask2 = Load(kept + 32);
                var flags1 = Load(flags + 16);
                var flags2 = Load(flags + 32);
                for (; count >= step; count -= step, source += length, target += length)
                {
                    ulong a = 0, b = 0;
                    if (write || strict)
                    {
                        a = NullableFlag(source);
                        b = NullableFlag(source + 24);
                    }
                    if (!NullableValue128(Load(source), target, mask0, flags0, new v128(a, a), write, strict) ||
                        !NullableValue128(Load(source + 16), target + 16, mask1, flags1, new v128(a, b), write, strict) ||
                        !NullableValue128(Load(source + 32), target + 32, mask2, flags2, new v128(b, b), write, strict))
                        return 0;
                }
            }
            else
            {
                byte* indexes = stackalloc byte[16];
                for (int b = 0; b < 16; b++)
                    indexes[b] = (byte)(b & ~(stride - 1));
                var shuffle = Load(indexes);
                for (; count >= step; count -= step, source += length, target += length)
                {
                    var value = Load(source);
                    var active = write || strict ? NullableActive128(Shuffle(value, shuffle)) : default;
                    if (!NullableValue128(value, target, mask0, flags0, active, write, strict))
                        return 0;
                }
            }

            return NinoKernels.NullableSlotsScalar(source, target, keep, stride, offset, count);
        }

        private static v128 NullableActive128(v128 flags)
        {
            if (Arm.Neon.IsNeonSupported)
                return Arm.Neon.vmvnq_u8(Arm.Neon.vceqq_u8(flags, default));
            if (X86.Sse2.IsSse2Supported)
                return X86.Sse2.xor_si128(X86.Sse2.cmpeq_epi8(flags, default), new v128(ulong.MaxValue, ulong.MaxValue));
            return default;
        }

        private static bool NullableValue128(v128 value, byte* target, v128 keep, v128 flags, v128 active,
            bool write, bool strict)
        {
            if (Arm.Neon.IsNeonSupported)
                return NullableValueNeon(value, target, keep, flags, active, write, strict);
            if (X86.Sse2.IsSse2Supported)
                return NullableValueSse(value, target, keep, flags, active, write, strict);
            return false;
        }

        private static bool NullableValueNeon(v128 value, byte* target, v128 keep, v128 flags, v128 active,
            bool write, bool strict)
        {
            if (Arm.Neon.IsNeonSupported)
            {
                if (write)
                    value = Arm.Neon.vandq_u8(value, Arm.Neon.vandq_u8(keep, active));
                else
                {
                    var invalid = Arm.Neon.vandq_u8(value, flags);
                    if (strict)
                        invalid = Arm.Neon.vorrq_u8(invalid,
                            Arm.Neon.vbicq_u8(value, Arm.Neon.vandq_u8(keep, active)));
                    if (Arm.Neon.vmaxvq_u8(invalid) != 0)
                        return false;
                }

                Arm.Neon.vst1q_u8(target, value);
                return true;
            }

            return false;
        }

        private static bool NullableValueSse(v128 value, byte* target, v128 keep, v128 flags, v128 active,
            bool write, bool strict)
        {
            if (X86.Sse2.IsSse2Supported)
            {
                if (write)
                    value = X86.Sse2.and_si128(value, X86.Sse2.and_si128(keep, active));
                else
                {
                    var invalid = X86.Sse2.and_si128(value, flags);
                    if (strict)
                        invalid = X86.Sse2.or_si128(invalid,
                            X86.Sse2.andnot_si128(X86.Sse2.and_si128(keep, active), value));
                    if (X86.Sse2.movemask_epi8(X86.Sse2.cmpeq_epi8(invalid, default)) != 0xFFFF)
                        return false;
                }

                X86.Sse2.storeu_si128(target, value);
                return true;
            }

            return false;
        }
    }
}
#endif
