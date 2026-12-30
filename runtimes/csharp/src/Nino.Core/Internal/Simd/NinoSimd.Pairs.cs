using System.Runtime.CompilerServices;
#if NET8_0_OR_GREATER
using System;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
#endif

namespace Nino.Core.Internal
{
    // Keys and values between an array of each and their tightly packed pairs.
    internal static partial class NinoSimd
    {
        internal readonly struct PackPairs { }
        internal readonly struct UnpackPairs { }

        /// <summary>
        /// Combines two arrays into packed pairs, or separates the pairs into the arrays: by groups
        /// (<see cref="MoveGroups{TKey,TValue,TGroup,TDirection}"/>) where the sizes have one and the run fills it, else
        /// pair by pair. The caller proves the element layouts, and that the pairs lie apart from the arrays.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void MovePairs<TKey, TValue, TDirection>(ref TKey keys, ref TValue values, ref byte pairs, int count)
            where TDirection : struct
        {
            ref byte key = ref Unsafe.As<TKey, byte>(ref keys);
            ref byte value = ref Unsafe.As<TValue, byte>(ref values);
#if NET8_0_OR_GREATER
            if (Unsafe.SizeOf<TKey>() == Unsafe.SizeOf<TValue>() && Unsafe.SizeOf<TKey>() switch
                {
                    1 => TryZip<byte, TDirection>(ref key, ref value, ref pairs, count),
                    2 => TryZip<short, TDirection>(ref key, ref value, ref pairs, count),
                    4 => TryZip<int, TDirection>(ref key, ref value, ref pairs, count),
                    8 => TryZip<long, TDirection>(ref key, ref value, ref pairs, count),
                    _ => false,
                })
                return;

            if (PairTable<TKey, TValue>.Fits && count >= PairTable<TKey, TValue>.Count)
            {
                MoveGroups<TKey, TValue, PairTable<TKey, TValue>, TDirection>(ref key, ref value, ref pairs, count);
                return;
            }

            if (PairLines<TKey, TValue>.Fits && count >= PairLines<TKey, TValue>.Count)
            {
                MoveGroups<TKey, TValue, PairLines<TKey, TValue>, TDirection>(ref key, ref value, ref pairs, count);
                return;
            }
#else
            if (typeof(TDirection) == typeof(PackPairs) && Unsafe.SizeOf<TKey>() == sizeof(int) &&
                Unsafe.SizeOf<TValue>() == sizeof(int) && count >= NinoKernelHook.MinInterleave)
            {
                int moved = NinoKernelHook.TryInterleave32(ref Unsafe.As<byte, int>(ref key),
                    ref Unsafe.As<byte, int>(ref value), ref pairs, count);
                key = ref Unsafe.Add(ref key, moved * sizeof(int));
                value = ref Unsafe.Add(ref value, moved * sizeof(int));
                pairs = ref Unsafe.Add(ref pairs, moved * 2 * sizeof(int));
                count -= moved;
            }
#endif
            for (; count >= 4; count -= 4)
            {
                MovePair<TKey, TValue, TDirection>(ref key, ref value, ref pairs, 0);
                MovePair<TKey, TValue, TDirection>(ref key, ref value, ref pairs, 1);
                MovePair<TKey, TValue, TDirection>(ref key, ref value, ref pairs, 2);
                MovePair<TKey, TValue, TDirection>(ref key, ref value, ref pairs, 3);
                key = ref Unsafe.Add(ref key, 4 * Unsafe.SizeOf<TKey>());
                value = ref Unsafe.Add(ref value, 4 * Unsafe.SizeOf<TValue>());
                pairs = ref Unsafe.Add(ref pairs, 4 * (Unsafe.SizeOf<TKey>() + Unsafe.SizeOf<TValue>()));
            }

            for (; count > 0; count--)
            {
                MovePair<TKey, TValue, TDirection>(ref key, ref value, ref pairs, 0);
                key = ref Unsafe.Add(ref key, Unsafe.SizeOf<TKey>());
                value = ref Unsafe.Add(ref value, Unsafe.SizeOf<TValue>());
                pairs = ref Unsafe.Add(ref pairs, Unsafe.SizeOf<TKey>() + Unsafe.SizeOf<TValue>());
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void MovePair<TKey, TValue, TDirection>(ref byte keys, ref byte values, ref byte pairs, int at)
            where TDirection : struct
        {
            ref byte key = ref Unsafe.Add(ref keys, at * Unsafe.SizeOf<TKey>());
            ref byte value = ref Unsafe.Add(ref values, at * Unsafe.SizeOf<TValue>());
            ref byte first = ref Unsafe.Add(ref pairs, at * (Unsafe.SizeOf<TKey>() + Unsafe.SizeOf<TValue>()));
            ref byte second = ref Unsafe.Add(ref first, Unsafe.SizeOf<TKey>());
            if (typeof(TDirection) == typeof(UnpackPairs))
            {
                Unsafe.CopyBlockUnaligned(ref key, ref first, (uint)Unsafe.SizeOf<TKey>());
                Unsafe.CopyBlockUnaligned(ref value, ref second, (uint)Unsafe.SizeOf<TValue>());
            }
            else
            {
                Unsafe.CopyBlockUnaligned(ref first, ref key, (uint)Unsafe.SizeOf<TKey>());
                Unsafe.CopyBlockUnaligned(ref second, ref value, (uint)Unsafe.SizeOf<TValue>());
            }
        }
#if NET8_0_OR_GREATER

        /// <summary>Pairs that move at once between their two arrays and their packed form.</summary>
        internal interface IPairGroup
        {
            /// <summary>The pairs of a group.</summary>
            static abstract int Count { get; }

            static abstract void Pack(ref byte keys, ref byte values, ref byte pairs);

            static abstract void Split(ref byte keys, ref byte values, ref byte pairs);
        }

        /// <summary>
        /// The <paramref name="count"/> pairs, a group at least, group by group. The last one ends with the run and may
        /// move pairs again.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void MoveGroups<TKey, TValue, TGroup, TDirection>(ref byte keys, ref byte values, ref byte pairs,
            int count) where TGroup : struct, IPairGroup where TDirection : struct
        {
            // Places in bytes of the smaller side: those of the other and of the pairs are two or three times as far, which
            // an address computes.
            nuint group = (uint)(TGroup.Count * Smaller<TKey, TValue>());
            nuint last = (nuint)(uint)count * (uint)Smaller<TKey, TValue>() - group;
            for (nuint at = 0; at < last; at += group)
                MoveGroup<TKey, TValue, TGroup, TDirection>(ref keys, ref values, ref pairs, at);
            MoveGroup<TKey, TValue, TGroup, TDirection>(ref keys, ref values, ref pairs, last);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void MoveGroup<TKey, TValue, TGroup, TDirection>(ref byte keys, ref byte values, ref byte pairs,
            nuint at) where TGroup : struct, IPairGroup where TDirection : struct
        {
            uint key = (uint)(Unsafe.SizeOf<TKey>() / Smaller<TKey, TValue>());
            uint value = (uint)(Unsafe.SizeOf<TValue>() / Smaller<TKey, TValue>());
            if (typeof(TDirection) == typeof(UnpackPairs))
                TGroup.Split(ref Unsafe.Add(ref keys, at * key), ref Unsafe.Add(ref values, at * value),
                    ref Unsafe.Add(ref pairs, at * (key + value)));
            else
                TGroup.Pack(ref Unsafe.Add(ref keys, at * key), ref Unsafe.Add(ref values, at * value),
                    ref Unsafe.Add(ref pairs, at * (key + value)));
        }

        /// <summary>The bytes of a key or of a value, whichever has fewer.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int Smaller<TKey, TValue>() => Math.Min(Unsafe.SizeOf<TKey>(), Unsafe.SizeOf<TValue>());

        /// <summary>Whether one side is twice as long as the other, of which 16 bytes hold a whole number.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool Doubles<TKey, TValue>() => 16 % Smaller<TKey, TValue>() == 0 &&
            Unsafe.SizeOf<TKey>() + Unsafe.SizeOf<TValue>() == 3 * Smaller<TKey, TValue>();

        /// <summary>
        /// Where each byte of a group of <paramref name="bytes"/> bytes comes from: of its pairs in the keys and the values
        /// behind them, or with <paramref name="split"/> of those in the pairs.
        /// </summary>
        internal static byte[] PairMap(int key, int value, int bytes, bool split)
        {
            var map = new byte[bytes];
            int keys = bytes / (key + value) * key;
            for (int at = 0; at < bytes; at++)
            {
                int pair = at / (key + value), within = at % (key + value);
                int apart = within < key ? pair * key + within : keys + pair * value + within - key;
                map[split ? apart : at] = (byte)(split ? at : apart);
            }

            return map;
        }

        /// <summary>Keys and values of one size in the widest vectors the run fills twice, or once with the narrowest.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryZip<T, TDirection>(ref byte keys, ref byte values, ref byte pairs, int count)
            where T : unmanaged where TDirection : struct
        {
            if (Prefer512 && NinoVectors512.Zips<T>() && count >= 2 * Vector512<T>.Count)
                MoveGroups<T, T, PairZip<T, Vector512<byte>, NinoVectors512>, TDirection>(ref keys, ref values, ref pairs, count);
            else if (Avx2.IsSupported && count >= 2 * Vector256<T>.Count)
                MoveGroups<T, T, PairZip<T, Vector256<byte>, NinoVectors256>, TDirection>(ref keys, ref values, ref pairs, count);
            else if ((HasArm64 || Ssse3.IsSupported) && count >= Vector128<T>.Count)
                MoveGroups<T, T, PairZip<T, Vector128<byte>, NinoVectors128>, TDirection>(ref keys, ref values, ref pairs, count);
            else
                return false;
            return true;
        }

        /// <summary>A vector of keys and one of values, both of <typeparamref name="T"/>'s size, as two of pairs.</summary>
        internal readonly struct PairZip<T, TVector, TVectors> : IPairGroup
            where T : unmanaged where TVector : struct where TVectors : struct, INinoVectors<TVector>
        {
            public static int Count => Unsafe.SizeOf<TVector>() / Unsafe.SizeOf<T>();

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void Pack(ref byte keys, ref byte values, ref byte pairs)
            {
                var vectors = default(TVectors);
                var key = vectors.Load(ref keys, 0);
                var value = vectors.Load(ref values, 0);
                vectors.Zip<T>(key, value, out var low, out var high);
                vectors.Store(low, ref pairs, 0);
                vectors.Store(high, ref pairs, (uint)Unsafe.SizeOf<TVector>());
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void Split(ref byte keys, ref byte values, ref byte pairs)
            {
                var vectors = default(TVectors);
                var low = vectors.Load(ref pairs, 0);
                var high = vectors.Load(ref pairs, (uint)Unsafe.SizeOf<TVector>());
                vectors.Unzip<T>(low, high, out var key, out var value);
                vectors.Store(key, ref keys, 0);
                vectors.Store(value, ref values, 0);
            }
        }

        /// <summary>
        /// The 2 to 16 pairs of three vectors, one side twice as long as the other, by Arm64's table of three registers.
        /// x64 has none: two loads and stores a pair are faster there than what its shuffles need below AVX-512
        /// (<see cref="PairLines{TKey,TValue}"/>).
        /// </summary>
        private readonly struct PairTable<TKey, TValue> : IPairGroup
        {
            private static readonly Vector128<byte> Pack0 = Map(false, 0), Pack1 = Map(false, 16), Pack2 = Map(false, 32);
            private static readonly Vector128<byte> Split0 = Map(true, 0), Split1 = Map(true, 16), Split2 = Map(true, 32);

            internal static bool Fits
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => HasArm64 && Doubles<TKey, TValue>();
            }

            public static int Count => 16 / Smaller<TKey, TValue>();

            private static int KeyBytes => Count * Unsafe.SizeOf<TKey>();

            private static Vector128<byte> Map(bool split, int from) => Vector128.Create<byte>(
                PairMap(Unsafe.SizeOf<TKey>(), Unsafe.SizeOf<TValue>(), 48, split).AsSpan(from));

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static ref byte Middle(ref byte keys, ref byte values) =>
                ref KeyBytes == 16 ? ref values : ref Unsafe.Add(ref keys, 16);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void Pack(ref byte keys, ref byte values, ref byte pairs)
            {
                var apart = (Vector128.LoadUnsafe(ref keys), Vector128.LoadUnsafe(ref Middle(ref keys, ref values)),
                    Vector128.LoadUnsafe(ref values, KeyBytes == 16 ? 16u : 0u));
                var first = AdvSimd.Arm64.VectorTableLookup(apart, Pack0);
                var second = AdvSimd.Arm64.VectorTableLookup(apart, Pack1);
                var third = AdvSimd.Arm64.VectorTableLookup(apart, Pack2);
                first.StoreUnsafe(ref pairs);
                second.StoreUnsafe(ref pairs, 16);
                third.StoreUnsafe(ref pairs, 32);
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void Split(ref byte keys, ref byte values, ref byte pairs)
            {
                var packed = (Vector128.LoadUnsafe(ref pairs), Vector128.LoadUnsafe(ref pairs, 16),
                    Vector128.LoadUnsafe(ref pairs, 32));
                var first = AdvSimd.Arm64.VectorTableLookup(packed, Split0);
                var second = AdvSimd.Arm64.VectorTableLookup(packed, Split1);
                var third = AdvSimd.Arm64.VectorTableLookup(packed, Split2);
                first.StoreUnsafe(ref keys);
                second.StoreUnsafe(ref Middle(ref keys, ref values));
                third.StoreUnsafe(ref values, KeyBytes == 16 ? 16u : 0u);
            }
        }

        /// <summary>
        /// The 4 to 16 pairs of three 64-byte vectors, one side twice as long as the other, by AVX-512's permutes of two
        /// vectors. Of the arrays' three vectors 0 and 1 are the longer side's, 2 is the shorter's.
        /// </summary>
        // For AVX-512 alone, where it gains much: 16 pairs of 4 and 8 bytes take four permutes and three stores, pair by
        // pair 32 stores, two a cycle at best. AVX2 has no permute of two vectors.
        internal readonly struct PairLines<TKey, TValue> : IPairGroup
        {
            private static readonly Vector512<byte> Pack0 = Lanes(false, 0, 2), PackBoth = Lanes(false, 1, 1),
                Pack1 = Lanes(false, 1, 2, onto: true), Pack2 = Lanes(false, 2, 2);
            private static readonly Vector512<byte> Split0 = Lanes(true, 0, 1), Split1 = Lanes(true, 1, 2),
                SplitBoth = Lanes(true, 2, 1), Split2 = Lanes(true, 2, 2, onto: true);

            internal static bool Fits
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => Prefer512 && Smaller<TKey, TValue>() >= sizeof(uint) && Doubles<TKey, TValue>();
            }

            public static int Count => 64 / Smaller<TKey, TValue>();

            private static bool KeysAreLonger => Unsafe.SizeOf<TKey>() > Unsafe.SizeOf<TValue>();

            /// <summary>
            /// The indices by which a permute of two makes vector <paramref name="to"/>: the 32-bit lanes that lie in
            /// vector <paramref name="second"/> come from its second operand, the others from its first, where they lie as
            /// in their own vector or, with <paramref name="onto"/>, in their places already. A vector with lanes of all
            /// three takes two permutes.
            /// </summary>
            private static Vector512<byte> Lanes(bool split, int to, int second, bool onto = false)
            {
                // PairMap has the keys before the values, a group its longer side before the shorter.
                int turn = KeysAreLonger ? 0 : 1;
                byte[] map = PairMap(Unsafe.SizeOf<TKey>(), Unsafe.SizeOf<TValue>(), 3 * 64, split);
                var lanes = new uint[16];
                for (int i = 0; i < lanes.Length; i++)
                {
                    int from = map[(split ? (to + turn) % 3 : to) * 64 + i * 4] / 4, vector = from / 16;
                    if (!split)
                        vector = (vector + 3 - turn) % 3;
                    lanes[i] = (uint)(vector == second ? 16 + from % 16 : onto ? i : from % 16);
                }

                return Vector512.Create<uint>(lanes).AsByte();
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static Vector512<byte> PermuteTwo(Vector512<byte> first, Vector512<byte> second,
                Vector512<byte> lanes) => NinoVectors512.PermuteTwo(first, second, lanes, words: true);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void Pack(ref byte keys, ref byte values, ref byte pairs)
            {
                ref byte longer = ref KeysAreLonger ? ref keys : ref values;
                ref byte shorter = ref KeysAreLonger ? ref values : ref keys;
                var first = Vector512.LoadUnsafe(ref longer);
                var second = Vector512.LoadUnsafe(ref longer, 64);
                var third = Vector512.LoadUnsafe(ref shorter);
                var low = PermuteTwo(first, third, Pack0);
                var middle = PermuteTwo(PermuteTwo(first, second, PackBoth), third, Pack1);
                var high = PermuteTwo(second, third, Pack2);
                low.StoreUnsafe(ref pairs);
                middle.StoreUnsafe(ref pairs, 64);
                high.StoreUnsafe(ref pairs, 128);
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void Split(ref byte keys, ref byte values, ref byte pairs)
            {
                ref byte longer = ref KeysAreLonger ? ref keys : ref values;
                ref byte shorter = ref KeysAreLonger ? ref values : ref keys;
                var first = Vector512.LoadUnsafe(ref pairs);
                var second = Vector512.LoadUnsafe(ref pairs, 64);
                var third = Vector512.LoadUnsafe(ref pairs, 128);
                var low = PermuteTwo(first, second, Split0);
                var high = PermuteTwo(second, third, Split1);
                var other = PermuteTwo(PermuteTwo(first, second, SplitBoth), third, Split2);
                low.StoreUnsafe(ref longer);
                high.StoreUnsafe(ref longer, 64);
                other.StoreUnsafe(ref shorter);
            }
        }
#endif
    }
}
