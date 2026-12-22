using System.Runtime.CompilerServices;
using Nino.Core.CompilerServices;
#if NET8_0_OR_GREATER
using System.Numerics;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
#endif

namespace Nino.Core.Internal
{
    internal static partial class NinoSimd
    {
#if NET8_0_OR_GREATER
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool CanInterleave<T>(int count) where T : unmanaged =>
            count >= Vector128<T>.Count && (AdvSimd.Arm64.IsSupported || Sse2.IsSupported);

        /// <summary>Interleaves two checked raw arrays into one little-endian block of pairs.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void InterleaveBest<T, TZip>(ref T first, ref T second, ref byte target, int count)
            where T : unmanaged where TZip : struct, IZip<T>
        {
            if (Avx2.IsSupported && count >= Vector256<T>.Count * 2)
                InterleaveWide<T, TZip>(ref first, ref second, ref target, count);
            else
                Interleave<T, TZip>(ref first, ref second, ref target, count);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Interleave<T, TZip>(ref T first, ref T second, ref byte target, int count)
            where T : unmanaged where TZip : struct, IZip<T>
        {
            int lanes = Vector128<T>.Count;
            int pairSize = 2 * Unsafe.SizeOf<T>();
            int complete = count & -lanes;
            InterleaveVectors<T, TZip, ZipWidth128>(ref first, ref second, ref target, complete);

            if (complete == count)
                return;

            if (Unsafe.SizeOf<T>() == sizeof(long))
            {
                // A 128-bit vector holds two 64-bit lanes, so at most one pair remains.
                ref byte tailTarget = ref Unsafe.Add(ref target, complete * pairSize);
                Unsafe.WriteUnaligned(ref tailTarget, Unsafe.Add(ref first, complete));
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref tailTarget, sizeof(long)), Unsafe.Add(ref second, complete));
                return;
            }

            // At least one whole vector has already been written, possibly by InterleaveWide.
            // Rewrite its overlapping suffix so the final stores end at the last pair.
            int tail = count - lanes;
            Zip128<T, TZip>(ref Unsafe.Add(ref first, tail), ref Unsafe.Add(ref second, tail),
                ref Unsafe.Add(ref target, tail * pairSize));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Zip128<T, TZip>(ref T first, ref T second, ref byte target)
            where T : unmanaged where TZip : struct, IZip<T>
        {
            var a = Vector128.LoadUnsafe(ref first);
            var b = Vector128.LoadUnsafe(ref second);
            TZip.Low(a, b).AsByte().StoreUnsafe(ref target);
            TZip.High(a, b).AsByte().StoreUnsafe(ref target, 16);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void InterleaveWide<T, TZip>(ref T first, ref T second, ref byte target, int count)
            where T : unmanaged where TZip : struct, IZip<T>
        {
            int pairSize = 2 * Unsafe.SizeOf<T>();
            if (Avx512F.IsSupported && (Unsafe.SizeOf<T>() != 2 || Avx512BW.IsSupported) &&
                count >= Vector512<T>.Count * 2 && Prefer512)
            {
                int widePairs = count & -Vector512<T>.Count;
                Interleave512<T, TZip>(ref first, ref second, ref target, widePairs);
                if (widePairs != count)
                    Interleave<T, TZip>(ref Unsafe.Add(ref first, widePairs), ref Unsafe.Add(ref second, widePairs),
                        ref Unsafe.Add(ref target, widePairs * pairSize), count - widePairs);
                return;
            }

            int pairs = count & -Vector256<T>.Count;
            Interleave256<T, TZip>(ref first, ref second, ref target, pairs);
            if (pairs != count)
            {
                int lanes = Vector128<T>.Count;
                // At most two narrow vectors can cover the tail. End the last one at the final pair.
                if (count - pairs > lanes)
                    Zip128<T, TZip>(ref Unsafe.Add(ref first, pairs), ref Unsafe.Add(ref second, pairs),
                        ref Unsafe.Add(ref target, pairs * pairSize));

                int last = count - lanes;
                Zip128<T, TZip>(ref Unsafe.Add(ref first, last), ref Unsafe.Add(ref second, last),
                    ref Unsafe.Add(ref target, last * pairSize));
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void Interleave512<T, TZip>(ref T first, ref T second, ref byte target, int count)
            where T : unmanaged where TZip : struct, IZip<T> =>
            InterleaveVectors<T, TZip, ZipWidth512>(ref first, ref second, ref target, count);

        private readonly struct ZipWidth512 : IZipWidth
        {
            public static int Lanes<T>() where T : unmanaged => Vector512<T>.Count;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void Store<T, TZip>(ref T first, ref T second, ref byte target)
                where T : unmanaged where TZip : struct, IZip<T>
            {
                var lower = TZip.PairIndices;
                var upper = lower + Vector512.Create(TZip.HalfLanes);
                var a = Vector512.LoadUnsafe(ref first);
                var b = Vector512.LoadUnsafe(ref second);
                TZip.Permute(a, lower, b).AsByte().StoreUnsafe(ref target);
                TZip.Permute(a, upper, b).AsByte().StoreUnsafe(ref target, 64);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Interleave256<T, TZip>(ref T first, ref T second, ref byte target, int count)
            where T : unmanaged where TZip : struct, IZip<T> =>
            InterleaveVectors<T, TZip, ZipWidth256>(ref first, ref second, ref target, count);

        private interface IZipWidth
        {
            static abstract int Lanes<T>() where T : unmanaged;
            static abstract void Store<T, TZip>(ref T first, ref T second, ref byte target)
                where T : unmanaged where TZip : struct, IZip<T>;
        }

        private readonly struct ZipWidth128 : IZipWidth
        {
            public static int Lanes<T>() where T : unmanaged => Vector128<T>.Count;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void Store<T, TZip>(ref T first, ref T second, ref byte target)
                where T : unmanaged where TZip : struct, IZip<T> =>
                Zip128<T, TZip>(ref first, ref second, ref target);
        }

        private readonly struct ZipWidth256 : IZipWidth
        {
            public static int Lanes<T>() where T : unmanaged => Vector256<T>.Count;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void Store<T, TZip>(ref T first, ref T second, ref byte target)
                where T : unmanaged where TZip : struct, IZip<T>
            {
                var a = Vector256.LoadUnsafe(ref first);
                var b = Vector256.LoadUnsafe(ref second);
                var low = TZip.Low(a, b).AsByte();
                var high = TZip.High(a, b).AsByte();
                // Unpack interleaves within each 128-bit lane. Join the lanes in pair order.
                Avx2.Permute2x128(low, high, 0x20).StoreUnsafe(ref target);
                Avx2.Permute2x128(low, high, 0x31).StoreUnsafe(ref target, 32);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void InterleaveVectors<T, TZip, TWidth>(ref T first, ref T second, ref byte target, int count)
            where T : unmanaged where TZip : struct, IZip<T> where TWidth : struct, IZipWidth
        {
            int lanes = TWidth.Lanes<T>();
            uint pairSize = 2 * (uint)Unsafe.SizeOf<T>();
            for (nuint offset = 0; offset < (uint)count; offset += (uint)lanes)
            {
                TWidth.Store<T, TZip>(ref Unsafe.Add(ref first, offset), ref Unsafe.Add(ref second, offset),
                    ref Unsafe.Add(ref target, offset * pairSize));
            }
        }

        internal interface IZip<T> where T : unmanaged
        {
            static abstract Vector128<T> Low(Vector128<T> a, Vector128<T> b);
            static abstract Vector128<T> High(Vector128<T> a, Vector128<T> b);
            static abstract Vector256<T> Low(Vector256<T> a, Vector256<T> b);
            static abstract Vector256<T> High(Vector256<T> a, Vector256<T> b);
            static abstract Vector512<T> PairIndices { get; }
            static abstract T HalfLanes { get; }
            static abstract Vector512<T> Permute(Vector512<T> a, Vector512<T> indices, Vector512<T> b);
        }

        internal readonly struct Zip16 : IZip<short>
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static Vector128<short> Low(Vector128<short> a, Vector128<short> b) =>
                AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.ZipLow(a, b) : Sse2.UnpackLow(a, b);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static Vector128<short> High(Vector128<short> a, Vector128<short> b) =>
                AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.ZipHigh(a, b) : Sse2.UnpackHigh(a, b);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static Vector256<short> Low(Vector256<short> a, Vector256<short> b) => Avx2.UnpackLow(a, b);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static Vector256<short> High(Vector256<short> a, Vector256<short> b) => Avx2.UnpackHigh(a, b);

            public static Vector512<short> PairIndices
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => Vector512.Create((short)0, 32, 1, 33, 2, 34, 3, 35, 4, 36, 5, 37, 6, 38, 7, 39,
                    8, 40, 9, 41, 10, 42, 11, 43, 12, 44, 13, 45, 14, 46, 15, 47);
            }

            public static short HalfLanes => 16;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static Vector512<short> Permute(Vector512<short> a, Vector512<short> indices, Vector512<short> b) =>
                Avx512BW.PermuteVar32x16x2(a, indices, b);
        }

        internal readonly struct Zip32 : IZip<int>
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static Vector128<int> Low(Vector128<int> a, Vector128<int> b) =>
                AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.ZipLow(a, b) : Sse2.UnpackLow(a, b);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static Vector128<int> High(Vector128<int> a, Vector128<int> b) =>
                AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.ZipHigh(a, b) : Sse2.UnpackHigh(a, b);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static Vector256<int> Low(Vector256<int> a, Vector256<int> b) => Avx2.UnpackLow(a, b);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static Vector256<int> High(Vector256<int> a, Vector256<int> b) => Avx2.UnpackHigh(a, b);

            public static Vector512<int> PairIndices
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => Vector512.Create(0, 16, 1, 17, 2, 18, 3, 19, 4, 20, 5, 21, 6, 22, 7, 23);
            }

            public static int HalfLanes => 8;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static Vector512<int> Permute(Vector512<int> a, Vector512<int> indices, Vector512<int> b) =>
                Avx512F.PermuteVar16x32x2(a, indices, b);
        }

        internal readonly struct Zip64 : IZip<long>
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static Vector128<long> Low(Vector128<long> a, Vector128<long> b) =>
                AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.ZipLow(a, b) : Sse2.UnpackLow(a, b);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static Vector128<long> High(Vector128<long> a, Vector128<long> b) =>
                AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.ZipHigh(a, b) : Sse2.UnpackHigh(a, b);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static Vector256<long> Low(Vector256<long> a, Vector256<long> b) => Avx2.UnpackLow(a, b);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static Vector256<long> High(Vector256<long> a, Vector256<long> b) => Avx2.UnpackHigh(a, b);

            public static Vector512<long> PairIndices
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => Vector512.Create(0L, 8, 1, 9, 2, 10, 3, 11);
            }

            public static long HalfLanes => 4;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static Vector512<long> Permute(Vector512<long> a, Vector512<long> indices, Vector512<long> b) =>
                Avx512F.PermuteVar8x64x2(a, indices, b);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool CanSplitOrderedPairs(int count) => AdvSimd.Arm64.IsSupported && count >= 32;

        // The destination arrays belong to an empty list. Publish its count only after the whole split succeeds.
        // Optimize from the first call so the Arm64 loop keeps the preceding group out of the OSR spill slot.
        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
        internal static bool SplitOrderedPairs<T>(ref byte source, ref T first, ref T second, int count)
            where T : unmanaged, System.IComparable<T>
        {
            // The caller selects a signed or unsigned integer lane, including for an enum's underlying type.
            T previous = NinoUnsafe.Read<T>(ref source);
            first = previous;
            second = NinoUnsafe.Read<T>(ref Unsafe.Add(ref source, Unsafe.SizeOf<T>()));
            var precedingGroup = Vector128.Create(previous);
            int i = 1;
            // Keep the size and lane count intrinsic in the loop. OSR otherwise imports them as live locals.
            for (; i <= count - Vector128<T>.Count; i += Vector128<T>.Count)
            {
                nuint offset = (nuint)i * (uint)(2 * Unsafe.SizeOf<T>());
                var a = Vector128.LoadUnsafe(ref source, offset);
                var b = Vector128.LoadUnsafe(ref source, offset + 16);
                var keys = Unsafe.SizeOf<T>() switch
                {
                    1 => AdvSimd.Arm64.UnzipEven(a, b).As<byte, T>(),
                    2 => AdvSimd.Arm64.UnzipEven(a.AsInt16(), b.AsInt16()).As<short, T>(),
                    4 => AdvSimd.Arm64.UnzipEven(a.AsInt32(), b.AsInt32()).As<int, T>(),
                    _ => AdvSimd.Arm64.UnzipEven(a.AsInt64(), b.AsInt64()).As<long, T>(),
                };
                var previousBytes = precedingGroup.AsByte();
                var keyBytes = keys.AsByte();
                var preceding = (Unsafe.SizeOf<T>() switch
                {
                    1 => AdvSimd.ExtractVector128(previousBytes, keyBytes, 15),
                    2 => AdvSimd.ExtractVector128(previousBytes, keyBytes, 14),
                    4 => AdvSimd.ExtractVector128(previousBytes, keyBytes, 12),
                    _ => AdvSimd.ExtractVector128(previousBytes, keyBytes, 8),
                }).As<byte, T>();
                if (!Vector128.GreaterThanAll(keys, preceding))
                    return false;

                keys.StoreUnsafe(ref first, (nuint)i);
                var values = Unsafe.SizeOf<T>() switch
                {
                    1 => AdvSimd.Arm64.UnzipOdd(a, b).As<byte, T>(),
                    2 => AdvSimd.Arm64.UnzipOdd(a.AsInt16(), b.AsInt16()).As<short, T>(),
                    4 => AdvSimd.Arm64.UnzipOdd(a.AsInt32(), b.AsInt32()).As<int, T>(),
                    _ => AdvSimd.Arm64.UnzipOdd(a.AsInt64(), b.AsInt64()).As<long, T>(),
                };
                values.StoreUnsafe(ref second, (nuint)i);
                precedingGroup = keys;
            }

            previous = precedingGroup.GetElement(Vector128<T>.Count - 1);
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

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<int> EvenInt32(Vector128<int> a, Vector128<int> b) =>
            AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.UnzipEven(a, b)
                : Sse.Shuffle(a.AsSingle(), b.AsSingle(), 0x88).AsInt32();

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void DeinterleaveInt32Wide(ref byte source, ref int first, ref int second, int count)
        {
            int pairs;
            if (Avx512F.IsSupported && count >= 2 * Vector512<int>.Count && Prefer512)
            {
                pairs = count & -Vector512<int>.Count;
                DeinterleaveInt32_512(ref source, ref first, ref second, pairs);
            }
            else
            {
                pairs = count & -Vector256<int>.Count;
                DeinterleaveInt32_256(ref source, ref first, ref second, pairs);
            }

            // The remainder is below the wide dispatch threshold.
            if (pairs != count)
                DeinterleaveInt32(ref Unsafe.Add(ref source, pairs * 8), ref Unsafe.Add(ref first, pairs),
                    ref Unsafe.Add(ref second, pairs), count - pairs);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void DeinterleaveInt32_512(ref byte source, ref int first, ref int second, int count) =>
            DeinterleaveInt32Vectors<UnzipInt32Width512>(ref source, ref first, ref second, count);

        private readonly struct UnzipInt32Width512 : IUnzipInt32Width
        {
            public static int Lanes => Vector512<int>.Count;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void Move(ref byte source, ref int first, ref int second)
            {
                var even = Vector512.Create(0, 2, 4, 6, 8, 10, 12, 14, 16, 18, 20, 22, 24, 26, 28, 30);
                var odd = even + Vector512.Create(1);
                var a = Vector512.LoadUnsafe(ref source).AsInt32();
                var b = Vector512.LoadUnsafe(ref source, 64).AsInt32();
                Avx512F.PermuteVar16x32x2(a, even, b).StoreUnsafe(ref first);
                Avx512F.PermuteVar16x32x2(a, odd, b).StoreUnsafe(ref second);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void DeinterleaveInt32_256(ref byte source, ref int first, ref int second, int count) =>
            DeinterleaveInt32Vectors<UnzipInt32Width256>(ref source, ref first, ref second, count);

        private interface IUnzipInt32Width
        {
            static abstract int Lanes { get; }
            static abstract void Move(ref byte source, ref int first, ref int second);
        }

        private readonly struct UnzipInt32Width128 : IUnzipInt32Width
        {
            public static int Lanes => Vector128<int>.Count;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void Move(ref byte source, ref int first, ref int second)
            {
                var a = Vector128.LoadUnsafe(ref source).AsInt32();
                var b = Vector128.LoadUnsafe(ref source, 16).AsInt32();
                EvenInt32(a, b).StoreUnsafe(ref first);
                OddInt32(a, b).StoreUnsafe(ref second);
            }
        }

        private readonly struct UnzipInt32Width256 : IUnzipInt32Width
        {
            public static int Lanes => Vector256<int>.Count;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void Move(ref byte source, ref int first, ref int second)
            {
                var a = Vector256.LoadUnsafe(ref source).AsSingle();
                var b = Vector256.LoadUnsafe(ref source, 32).AsSingle();
                // Shuffle selects alternating values per 128-bit lane. Reorder the resulting 64-bit groups.
                var keys = Avx.Shuffle(a, b, 0x88).AsInt64();
                var values = Avx.Shuffle(a, b, 0xDD).AsInt64();
                Avx2.Permute4x64(keys, 0xD8).AsInt32().StoreUnsafe(ref first);
                Avx2.Permute4x64(values, 0xD8).AsInt32().StoreUnsafe(ref second);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void DeinterleaveInt32Vectors<TWidth>(ref byte source, ref int first, ref int second, int count)
            where TWidth : struct, IUnzipInt32Width
        {
            for (int i = 0; i < count; i += TWidth.Lanes)
                TWidth.Move(ref Unsafe.Add(ref source, (nuint)i * 8), ref Unsafe.Add(ref first, (uint)i),
                    ref Unsafe.Add(ref second, (uint)i));
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void DeinterleaveInt32(ref byte source, ref int first, ref int second, int count)
        {
            if (Avx2.IsSupported && count >= 2 * Vector256<int>.Count)
            {
                DeinterleaveInt32Wide(ref source, ref first, ref second, count);
                return;
            }

            int pairs = 0;
            if (AdvSimd.Arm64.IsSupported || Sse2.IsSupported)
            {
                pairs = count & -Vector128<int>.Count;
                DeinterleaveInt32Vectors<UnzipInt32Width128>(ref source, ref first, ref second, pairs);
            }

            for (int i = pairs; i < count; i++)
            {
                Unsafe.Add(ref first, i) = NinoUnsafe.Read<int>(ref Unsafe.Add(ref source, i * 8));
                Unsafe.Add(ref second, i) = NinoUnsafe.Read<int>(ref Unsafe.Add(ref source, i * 8 + 4));
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static Vector128<int> OddInt32(Vector128<int> a, Vector128<int> b) =>
            AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.UnzipOdd(a, b)
                : Sse.Shuffle(a.AsSingle(), b.AsSingle(), 0xDD).AsInt32();

#endif

        internal readonly struct PackPairs { }
        internal readonly struct UnpackPairs { }

        /// <summary>Combines or separates two tightly packed arrays. The caller proves the element layouts.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void MovePairs<TKey, TValue, TDirection>(ref TKey keys, ref TValue values, ref byte pairs, int count)
            where TDirection : struct
        {
            bool split = typeof(TDirection) == typeof(UnpackPairs);
            if (count == 0)
                return;

            int keySize = Unsafe.SizeOf<TKey>();
            int valueSize = Unsafe.SizeOf<TValue>();
            ref byte key = ref Unsafe.As<TKey, byte>(ref keys);
            ref byte value = ref Unsafe.As<TValue, byte>(ref values);
#if NET8_0_OR_GREATER
            if (keySize == valueSize)
            {
                if (split && keySize == 4 && CanInterleave<int>(count))
                {
                    DeinterleaveInt32(ref pairs, ref Unsafe.As<byte, int>(ref key), ref Unsafe.As<byte, int>(ref value), count);
                    return;
                }

                if (!split && TryZipEqual(ref key, ref value, ref pairs, count, keySize))
                    return;
            }

            // Outside the fixed split kernel, x64 uses scalar copies. Batch mixed 4+8 packs too,
            // where both fields fit integer loads and the Arm64 table is unavailable.
            bool mixedWords = keySize == 4 && valueSize == 8 || keySize == 8 && valueSize == 4;
            if (split && !AdvSimd.Arm64.IsSupported || !split && X86Base.IsSupported && mixedWords)
            {
                MovePairsScalar<TKey, TValue, TDirection>(ref key, ref value, ref pairs, count, batch: true);
                return;
            }

            int smaller = System.Math.Min(keySize, valueSize);
            // An asymmetric pack wins with one multi-register lookup. Use the same scalar stores below
            // when the packed group would require multiple table walks (notably pshufb on x64).
            bool table = split || keySize == valueSize || ((smaller & (smaller - 1)) == 0 &&
                keySize + valueSize == 3 * smaller && AdvSimd.Arm64.IsSupported);
            if (table && keySize <= 16 && valueSize <= 16 && (AdvSimd.Arm64.IsSupported || Ssse3.IsSupported))
            {
                var plan = PairLayout<TKey, TValue>.Plan;
                if (count >= plan.Count)
                {
                    int moved = MovePairBlocks(ref key, ref value, ref pairs, count, plan, split);
                    key = ref Unsafe.Add(ref key, moved * keySize);
                    value = ref Unsafe.Add(ref value, moved * valueSize);
                    pairs = ref Unsafe.Add(ref pairs, moved * (keySize + valueSize));
                    count -= moved;
                }
            }
#else
            if (!split && keySize == 4 && valueSize == 4 && count >= NinoKernelHook.MinInterleave)
            {
                int moved = NinoKernelHook.TryInterleave32(ref Unsafe.As<byte, int>(ref key),
                    ref Unsafe.As<byte, int>(ref value), ref pairs, count);
                key = ref Unsafe.Add(ref key, moved * 4);
                value = ref Unsafe.Add(ref value, moved * 4);
                pairs = ref Unsafe.Add(ref pairs, moved * 8);
                count -= moved;
            }
#endif
            MovePairsScalar<TKey, TValue, TDirection>(ref key, ref value, ref pairs, count, batch: false);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void MovePairScalar<TValue, TDirection>(ref byte key, ref byte value, ref byte pair,
            int keySize, int valueSize) where TDirection : struct
        {
            if (typeof(TDirection) == typeof(UnpackPairs))
            {
                Unsafe.CopyBlockUnaligned(ref key, ref pair, (uint)keySize);
                Unsafe.CopyBlockUnaligned(ref value, ref Unsafe.Add(ref pair, keySize), (uint)valueSize);
                return;
            }

            Unsafe.CopyBlockUnaligned(ref pair, ref key, (uint)keySize);
            if (valueSize <= sizeof(long))
                NinoUnsafe.Write(ref pair, keySize, NinoUnsafe.Read<TValue>(ref value));
            else
                Unsafe.CopyBlockUnaligned(ref Unsafe.Add(ref pair, keySize), ref value, (uint)valueSize);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void MovePairsScalar<TKey, TValue, TDirection>(ref byte key, ref byte value, ref byte pairs,
            int count, bool batch) where TDirection : struct
        {
            int keySize = Unsafe.SizeOf<TKey>(), valueSize = Unsafe.SizeOf<TValue>();
            int stride = keySize + valueSize;
            if (batch)
            {
                while (count >= 4)
                {
                    MovePairScalar<TValue, TDirection>(ref key, ref value, ref pairs, keySize, valueSize);
                    MovePairScalar<TValue, TDirection>(ref Unsafe.Add(ref key, keySize),
                        ref Unsafe.Add(ref value, valueSize), ref Unsafe.Add(ref pairs, stride), keySize, valueSize);
                    MovePairScalar<TValue, TDirection>(ref Unsafe.Add(ref key, 2 * keySize),
                        ref Unsafe.Add(ref value, 2 * valueSize), ref Unsafe.Add(ref pairs, 2 * stride), keySize, valueSize);
                    MovePairScalar<TValue, TDirection>(ref Unsafe.Add(ref key, 3 * keySize),
                        ref Unsafe.Add(ref value, 3 * valueSize), ref Unsafe.Add(ref pairs, 3 * stride), keySize, valueSize);
                    key = ref Unsafe.Add(ref key, 4 * keySize);
                    value = ref Unsafe.Add(ref value, 4 * valueSize);
                    pairs = ref Unsafe.Add(ref pairs, 4 * stride);
                    count -= 4;
                }
            }

            for (int i = 0; i < count; i++)
            {
                MovePairScalar<TValue, TDirection>(ref key, ref value, ref pairs, keySize, valueSize);
                key = ref Unsafe.Add(ref key, keySize);
                value = ref Unsafe.Add(ref value, valueSize);
                pairs = ref Unsafe.Add(ref pairs, stride);
            }
        }

#if NET8_0_OR_GREATER
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryZipEqual(ref byte key, ref byte value, ref byte pairs, int count, int size)
        {
            if (size == 4 && CanInterleave<int>(count))
                InterleaveBest<int, Zip32>(ref Unsafe.As<byte, int>(ref key), ref Unsafe.As<byte, int>(ref value),
                    ref pairs, count);
            else if (size == 2 && CanInterleave<short>(count))
                InterleaveBest<short, Zip16>(ref Unsafe.As<byte, short>(ref key), ref Unsafe.As<byte, short>(ref value),
                    ref pairs, count);
            else if (size == 8 && CanInterleave<long>(count))
                InterleaveBest<long, Zip64>(ref Unsafe.As<byte, long>(ref key), ref Unsafe.As<byte, long>(ref value),
                    ref pairs, count);
            else
                return false;

            return true;
        }

        private static class PairLayout<TKey, TValue>
        {
            internal static readonly PairPlan Plan = PairPlan.For(Unsafe.SizeOf<TKey>(), Unsafe.SizeOf<TValue>());
        }

        private sealed class PairPlan
        {
            private static readonly PairPlan[] BySize = new PairPlan[16 * 16];

            internal readonly int Count, KeyBytes, ValueBytes;
            internal readonly ShuffleVector[] Zip, Keys, Values;
            internal readonly Vector128<byte>[] ZipThree, SplitThree;

            internal static PairPlan For(int keySize, int valueSize)
            {
                ref PairPlan slot = ref BySize[(keySize - 1) * 16 + valueSize - 1];
                var plan = System.Threading.Volatile.Read(ref slot);
                if (plan != null)
                    return plan;

                plan = new PairPlan(keySize, valueSize);
                return System.Threading.Interlocked.CompareExchange(ref slot, plan, null) ?? plan;
            }

            private PairPlan(int keySize, int valueSize)
            {
                int stride = keySize + valueSize;
                // Both source streams and the output end on vector boundaries, so no load or store needs padding.
                Count = 16 / NinoLanes.Gcd(16, NinoLanes.Gcd(keySize, valueSize));
                KeyBytes = Count * keySize;
                ValueBytes = Count * valueSize;
                if (AdvSimd.Arm64.IsSupported && KeyBytes + ValueBytes == 48)
                {
                    ZipThree = Three(PackedSource);
                    SplitThree = Three(i => i < KeyBytes ? KeySource(i) : ValueSource(i - KeyBytes));
                    return;
                }

                Zip = Map(KeyBytes + ValueBytes, KeyBytes, ValueBytes, PackedSource);
                Keys = Map(KeyBytes, KeyBytes + ValueBytes, 0, KeySource);
                Values = Map(ValueBytes, KeyBytes + ValueBytes, 0, ValueSource);

                int PackedSource(int i)
                {
                    int item = i / stride;
                    int within = i % stride;
                    return within < keySize ? item * keySize + within
                        : KeyBytes + item * valueSize + within - keySize;
                }

                int KeySource(int i) => i / keySize * stride + i % keySize;
                int ValueSource(int i) => i / valueSize * stride + keySize + i % valueSize;
            }

            private static Vector128<byte>[] Three(System.Func<int, int> from)
            {
                var result = new Vector128<byte>[3];
                for (int i = 0; i < 48; i++)
                    result[i / 16] = result[i / 16].WithElement(i % 16, (byte)from(i));
                return result;
            }

            private static ShuffleVector[] Map(int bytes, int firstBytes, int secondBytes, System.Func<int, int> from)
            {
                var vectors = new ShuffleVector[bytes / 16];
                for (int i = 0; i < vectors.Length; i++)
                {
                    var parts = new System.Collections.Generic.List<ShufflePart>();
                    for (int lane = 0; lane < 16; lane++)
                    {
                        int source = from(i * 16 + lane);
                        bool second = source >= firstBytes;
                        int offset = second ? source - firstBytes : source;
                        int at = 0;
                        for (; at < parts.Count; at++)
                        {
                            var candidate = parts[at];
                            if (candidate.Second == second && (uint)(offset - candidate.Offset) < 16)
                                break;
                        }

                        if (at == parts.Count)
                        {
                            int end = second ? secondBytes : firstBytes;
                            // Anchor the final window inside the block even if only its last byte is needed.
                            parts.Add(new ShufflePart(System.Math.Min(offset, end - 16), second,
                                Vector128.Create(byte.MaxValue)));
                        }

                        var part = parts[at];
                        parts[at] = new ShufflePart(part.Offset, second,
                            part.Mask.WithElement(lane, (byte)(offset - part.Offset)));
                    }

                    vectors[i] = new ShuffleVector(parts.ToArray());
                }

                return vectors;
            }
        }

        private readonly struct ShufflePart(int offset, bool second, Vector128<byte> mask)
        {
            internal readonly int Offset = offset;
            internal readonly bool Second = second;
            internal readonly Vector128<byte> Mask = mask;
        }

        private readonly struct ShuffleVector
        {
            internal readonly ShufflePart[] Parts;
            internal readonly Vector128<byte> Table;

            internal ShuffleVector(ShufflePart[] parts)
            {
                Parts = parts;
                Table = parts.Length == 2
                    ? Vector128.ConditionalSelect(Vector128.Equals(parts[0].Mask, Vector128.Create(byte.MaxValue)),
                        parts[1].Mask + Vector128.Create((byte)16), parts[0].Mask)
                    : default;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int MovePairBlocks(ref byte key, ref byte value, ref byte pairs, int count, PairPlan plan,
            bool split)
        {
            if (AdvSimd.Arm64.IsSupported && plan.ZipThree != null)
                return MoveThreePairVectors(ref key, ref value, ref pairs, count, plan, split);

            int moved = 0;
            int blockCount = plan.Count;
            for (; count - moved >= blockCount; moved += blockCount)
            {
                if (split)
                {
                    ShufflePairs(ref pairs, ref pairs, ref key, plan.Keys);
                    ShufflePairs(ref pairs, ref pairs, ref value, plan.Values);
                }
                else
                    ShufflePairs(ref key, ref value, ref pairs, plan.Zip);

                key = ref Unsafe.Add(ref key, plan.KeyBytes);
                value = ref Unsafe.Add(ref value, plan.ValueBytes);
                pairs = ref Unsafe.Add(ref pairs, plan.KeyBytes + plan.ValueBytes);
            }

            return moved;
        }

        /// <summary>A 48-byte block fits one Arm64 table. Select the three source and destination lanes once.</summary>
        private static int MoveThreePairVectors(ref byte key, ref byte value, ref byte pairs, int count,
            PairPlan plan, bool split)
        {
            bool oneKeyVector = plan.KeyBytes == 16;
            ref byte middle = ref (oneKeyVector ? ref value : ref Unsafe.Add(ref key, 16));
            ref byte last = ref (oneKeyVector ? ref Unsafe.Add(ref value, 16) : ref value);
            ref byte input0 = ref (split ? ref pairs : ref key);
            ref byte input1 = ref (split ? ref Unsafe.Add(ref pairs, 16) : ref middle);
            ref byte input2 = ref (split ? ref Unsafe.Add(ref pairs, 32) : ref last);
            ref byte output0 = ref (split ? ref key : ref pairs);
            ref byte output1 = ref (split ? ref middle : ref Unsafe.Add(ref pairs, 16));
            ref byte output2 = ref (split ? ref last : ref Unsafe.Add(ref pairs, 32));
            int middleStride = oneKeyVector ? plan.ValueBytes : plan.KeyBytes;
            int inputStride0 = split ? 48 : plan.KeyBytes;
            int inputStride1 = split ? 48 : middleStride;
            int inputStride2 = split ? 48 : plan.ValueBytes;
            int outputStride0 = split ? plan.KeyBytes : 48;
            int outputStride1 = split ? middleStride : 48;
            int outputStride2 = split ? plan.ValueBytes : 48;
            var masks = split ? plan.SplitThree : plan.ZipThree;
            var mask0 = masks[0];
            var mask1 = masks[1];
            var mask2 = masks[2];
            int moved = 0;
            int blockCount = plan.Count;
            for (; count - moved >= blockCount; moved += blockCount)
            {
                var table = (Vector128.LoadUnsafe(ref input0), Vector128.LoadUnsafe(ref input1),
                    Vector128.LoadUnsafe(ref input2));
                AdvSimd.Arm64.VectorTableLookup(table, mask0).StoreUnsafe(ref output0);
                AdvSimd.Arm64.VectorTableLookup(table, mask1).StoreUnsafe(ref output1);
                AdvSimd.Arm64.VectorTableLookup(table, mask2).StoreUnsafe(ref output2);
                input0 = ref Unsafe.Add(ref input0, inputStride0);
                input1 = ref Unsafe.Add(ref input1, inputStride1);
                input2 = ref Unsafe.Add(ref input2, inputStride2);
                output0 = ref Unsafe.Add(ref output0, outputStride0);
                output1 = ref Unsafe.Add(ref output1, outputStride1);
                output2 = ref Unsafe.Add(ref output2, outputStride2);
            }

            return moved;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ShufflePairs(ref byte first, ref byte second, ref byte target, ShuffleVector[] vectors)
        {
            foreach (var vector in vectors)
            {
                var parts = vector.Parts;
                var firstPart = LoadPart(ref first, ref second, parts[0]);
                Vector128<byte> packed;
                if (AdvSimd.Arm64.IsSupported && parts.Length == 2)
                    packed = AdvSimd.Arm64.VectorTableLookup(
                        (firstPart, LoadPart(ref first, ref second, parts[1])), vector.Table);
                else
                {
                    packed = NinoBlockPlan<byte, UnmanagedFormatter<byte>>.Shuffle(firstPart, parts[0].Mask);
                    for (int i = 1; i < parts.Length; i++)
                        packed |= NinoBlockPlan<byte, UnmanagedFormatter<byte>>.Shuffle(
                            LoadPart(ref first, ref second, parts[i]), parts[i].Mask);
                }

                packed.StoreUnsafe(ref target);
                target = ref Unsafe.Add(ref target, 16);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<byte> LoadPart(ref byte first, ref byte second, in ShufflePart part) =>
            Vector128.LoadUnsafe(ref (part.Second ? ref second : ref first), (nuint)part.Offset);

        /// <summary>Checks adjacent keys under the numeric default comparer. NaNs compare less than numbers.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static bool IncreasingKeys<T>(ref T first, int count)
            where T : unmanaged, System.IComparable<T>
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
            where T : unmanaged, System.IComparable<T>
        {
            if ((!AdvSimd.Arm64.IsSupported && !Sse42.IsSupported) ||
                !(signed ? WideIntegerLayout.Signed : WideIntegerLayout.Unsigned))
                return null;

            ref ulong words = ref Unsafe.As<T, ulong>(ref first);
            int i = 1;
            for (; i < count - 1; i += 2)
            {
                var a = Vector128.LoadUnsafe(ref words, (nuint)(i - 1) * 2);
                var b = Vector128.LoadUnsafe(ref words, (nuint)i * 2);
                var c = Vector128.LoadUnsafe(ref words, (nuint)(i + 1) * 2);
                var beforeHigh = HighWords(a, b);
                var afterHigh = HighWords(b, c);
                var greater = signed
                    ? Vector128.GreaterThan(afterHigh.AsInt64(), beforeHigh.AsInt64()).AsUInt64()
                    : Vector128.GreaterThan(afterHigh, beforeHigh);
                greater |= Vector128.Equals(afterHigh, beforeHigh) & Vector128.GreaterThan(LowWords(b, c), LowWords(a, b));
                if (greater != Vector128.Create(ulong.MaxValue))
                    return false;
            }

            return i >= count || Unsafe.Add(ref first, i).CompareTo(Unsafe.Add(ref first, i - 1)) > 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<ulong> HighWords(Vector128<ulong> a, Vector128<ulong> b) =>
            AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.UnzipOdd(a, b) : Sse2.UnpackHigh(a, b);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<ulong> LowWords(Vector128<ulong> a, Vector128<ulong> b) =>
            AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.UnzipEven(a, b) : Sse2.UnpackLow(a, b);

        private static class WideIntegerLayout
        {
            internal static readonly bool Signed = LowFirst(-((System.Int128)3 << 64) + 7, ulong.MaxValue - 2);
            internal static readonly bool Unsigned = LowFirst(((System.UInt128)3 << 64) + 7, 3);

            private static bool LowFirst<T>(T value, ulong high) where T : unmanaged
            {
                if (Unsafe.SizeOf<T>() != 16)
                    return false;
                ref ulong first = ref Unsafe.As<T, ulong>(ref value);
                return first == 7 && Unsafe.Add(ref first, 1) == high;
            }
        }
#endif

    }
}
