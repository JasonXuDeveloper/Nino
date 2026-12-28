#if NET10_0_OR_GREATER
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;

namespace Nino.Core.Internal
{
    /// <summary>
    /// A group of 32-byte values whose blocks are their first <see cref="To"/> bytes, written as the whole vectors of its
    /// packed bytes (<see cref="NinoBlockPlan{T, TFormatter}.PrefixVectors"/>): sixteen blocks are as many as a block has
    /// bytes, each of them bytes of one value or the end of one and the start of the next. A store per vector, none
    /// overlapping, where a group of at most four vectors leaves the end of its last one to the next group.
    /// </summary>
    internal readonly struct NinoWireVectors<T, TFormatter> : INinoGroup<Vector128<byte>>
        where TFormatter : struct, INinoFormatter<T>
    {
        /// <summary>
        /// The values from which they write a run. Its first and last groups overlap others: at another address each call,
        /// 29-byte blocks took 121 cycles in groups of four vectors and 127 so for 80 values, 194 and 187 for 128, 330 and
        /// 272 for 200 (Apple M4).
        /// </summary>
        public const int Least = 128;

        private const int Count = 16;

        // The byte of a group's memory its loads are addressed from: each of them reaches it with an immediate offset.
        private const int Middle = Count * 32 / 2;

        public int Values
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => Count;
        }

        public int From
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => 32;
        }

        public int To
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => NinoBlockPlan<T, TFormatter>.Size;
        }

        /// <summary>Writes a run of <see cref="Least"/> values or more: true.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static bool Write(ref byte source, ref byte destination, int count)
        {
            NinoSeen<Vector128<byte>> seen = default;
            NinoGroupPass.Run(default(NinoWireVectors<T, TFormatter>), ref source, ref destination, count - Count, ref seen);
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Move(ref byte source, ref byte destination, int skip, ref NinoSeen<Vector128<byte>> seen)
        {
            ref byte middle = ref Unsafe.Add(ref source, skip * 32 + Middle);
            destination = ref Unsafe.Add(ref destination, skip * NinoBlockPlan<T, TFormatter>.Size);
            Store(ref middle, ref destination, 0);
            Store(ref middle, ref destination, 2);
            Store(ref middle, ref destination, 4);
            Store(ref middle, ref destination, 6);
            Store(ref middle, ref destination, 8);
            Store(ref middle, ref destination, 10);
            Store(ref middle, ref destination, 12);
            Store(ref middle, ref destination, 14);
            Store(ref middle, ref destination, 16);
            Store(ref middle, ref destination, 18);
            Store(ref middle, ref destination, 20);
            Store(ref middle, ref destination, 22);
            Store(ref middle, ref destination, 24);
            Store(ref middle, ref destination, 26);
            Store(ref middle, ref destination, 28);
            Store(ref middle, ref destination, 30);
        }

        // Vectors k and k + 1 of a group, those of the two it has.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Store(ref byte middle, ref byte destination, int k)
        {
            if (k >= NinoBlockPlan<T, TFormatter>.Size)
                return;
            var first = Load(ref middle, k);
            if (k + 1 < NinoBlockPlan<T, TFormatter>.Size)
            {
                // Before the first store, so that the two are one instruction.
                var second = Load(ref middle, k + 1);
                first.StoreUnsafe(ref destination, (nuint)(16 * k));
                second.StoreUnsafe(ref destination, (nuint)(16 * k + 16));
            }
            else
                first.StoreUnsafe(ref destination, (nuint)(16 * k));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<byte> Load(ref byte middle, int k)
        {
            int size = NinoBlockPlan<T, TFormatter>.Size;
            int value = 16 * k / size * 32 - Middle, start = 16 * k % size, fromNext = start + 16 - size;
            if (fromNext <= 0)
                return Vector128.LoadUnsafe(ref Unsafe.Add(ref middle, value + start));
#pragma warning disable CA1857 // The count is a constant to the JITs PrefixVectors asks for, not to C#.
            return AdvSimd.ExtractVector128(Vector128.LoadUnsafe(ref Unsafe.Add(ref middle, value + size - 16)),
                Vector128.LoadUnsafe(ref Unsafe.Add(ref middle, value + 32)), (byte)fromNext);
#pragma warning restore CA1857
        }
    }
}
#endif
