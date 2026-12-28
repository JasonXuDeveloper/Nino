#if NET8_0_OR_GREATER
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Nino.Core.Internal;

namespace Nino.Core
{
    internal static partial class NinoNullables<T> where T : unmanaged
    {
        /// <summary>
        /// Writes slots of more than 16 bytes one at a time, each vector multiplied by the flag spread over it: those
        /// <see cref="Flagged"/> does not take, or not so few of.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
        private static void CopyPieces(ref byte destination, ref byte source, int count)
        {
            if (PieceWidth == 64)
                CopyPieces<Vector512<byte>, NinoVectors512>(ref destination, ref source, count);
            else if (PieceWidth == 32)
                CopyPieces<Vector256<byte>, NinoVectors256>(ref destination, ref source, count);
            else
                CopyPieces<Vector128<byte>, NinoVectors128>(ref destination, ref source, count);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void CopyPieces<TVector, TOps>(ref byte destination, ref byte source, int count)
            where TVector : struct
            where TOps : struct, INinoVectors<TVector>
        {
            var ops = default(TOps);
            ref byte keep = ref MemoryMarshal.GetArrayDataReference(PieceKeeps);
            nuint width = (nuint)PieceWidth;
            TVector keep0 = PieceKeepEnd > 0 ? ops.Load(ref keep, 0) : default;
            TVector keep1 = PieceKeepEnd > PieceWidth ? ops.Load(ref keep, width) : default;
            TVector keep2 = PieceKeepEnd > 2 * PieceWidth ? ops.Load(ref keep, 2 * width) : default;
            TVector keep3 = PieceKeepEnd > 3 * PieceWidth ? ops.Load(ref keep, 3 * width) : default;
            // Values are read from the source, never from the slot before, whose last vector may reach into this one.
            ref byte last = ref Unsafe.Add(ref source, (nuint)(uint)(count - 1) * (nuint)Stride);
            while (Unsafe.IsAddressLessThan(ref source, ref last))
            {
                Piece<TVector, TOps>(ref destination, ref source, ref keep, keep0, keep1, keep2, keep3, PieceRunsAhead);
                source = ref Unsafe.Add(ref source, Stride);
                destination = ref Unsafe.Add(ref destination, Stride);
            }

            Piece<TVector, TOps>(ref destination, ref source, ref keep, keep0, keep1, keep2, keep3, false);
        }

        /// <summary>One slot, its last vector running into the next one when <paramref name="ahead"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Piece<TVector, TOps>(ref byte destination, ref byte source, ref byte keep,
            TVector keep0, TVector keep1, TVector keep2, TVector keep3, bool ahead)
            where TVector : struct
            where TOps : struct, INinoVectors<TVector>
        {
            var ops = default(TOps);
            nuint width = (nuint)PieceWidth;
            int vectors = PieceVectors + (ahead ? 1 : 0);
            TVector a = vectors > 0 ? ops.Load(ref source, 0) : default;
            var flag = ops.First(vectors > 0 ? ops.Lower(a) : Vector128.LoadUnsafe(ref source));
            TVector b = vectors > 1 ? ops.Load(ref source, width) : default;
            TVector c = vectors > 2 ? ops.Load(ref source, 2 * width) : default;
            TVector d = vectors > 3 ? ops.Load(ref source, 3 * width) : default;
            if (vectors > 0)
                ops.Store(ops.Times(a, PieceKeepEnd > 0 ? ops.And(flag, keep0) : flag), ref destination, 0);
            if (vectors > 1)
                ops.Store(ops.Times(b, PieceKeepEnd > PieceWidth ? ops.And(flag, keep1) : flag), ref destination, width);
            if (vectors > 2)
                ops.Store(ops.Times(c, PieceKeepEnd > 2 * PieceWidth ? ops.And(flag, keep2) : flag), ref destination,
                    2 * width);
            if (vectors > 3)
                ops.Store(ops.Times(d, PieceKeepEnd > 3 * PieceWidth ? ops.And(flag, keep3) : flag), ref destination,
                    3 * width);
            for (nuint at = 4 * width; at < (nuint)vectors * width; at += width)
                ops.Store(ops.Times(ops.Load(ref source, at), ops.And(flag, ops.Load(ref keep, at))), ref destination, at);
            if (ahead)
                return;
            // What is left of the slot in ever narrower parts, each at a multiple of twice its size.
            if (PieceWidth == 64 && (PieceTail & 32) != 0)
                Part<Vector256<byte>, NinoVectors256>(ref destination, ref source, ref keep, ops.Lower(flag));
            if (PieceWidth >= 32 && (PieceTail & 16) != 0)
                Part<Vector128<byte>, NinoVectors128>(ref destination, ref source, ref keep, ops.Lower(flag));
            ulong present = 0UL - source;
            if ((Stride & 8) != 0)
                Part(ref destination, ref source, ref keep, present);
            if ((Stride & 4) != 0)
                Part(ref destination, ref source, ref keep, (uint)present);
            if ((Stride & 2) != 0)
                Part(ref destination, ref source, ref keep, (ushort)present);
            if ((Stride & 1) != 0)
                Part(ref destination, ref source, ref keep, (byte)present);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Part<TVector, TOps>(ref byte destination, ref byte source, ref byte keep, Vector128<byte> flag)
            where TVector : struct
            where TOps : struct, INinoVectors<TVector>
        {
            var ops = default(TOps);
            nuint at = (nuint)(Stride & -2 * Unsafe.SizeOf<TVector>());
            ops.Store(ops.Times(ops.Load(ref source, at), ops.And(ops.First(flag), ops.Load(ref keep, at))),
                ref destination, at);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Part<TWord>(ref byte destination, ref byte source, ref byte keep, TWord present)
            where TWord : unmanaged, IBitwiseOperators<TWord, TWord, TWord>
        {
            nuint at = (nuint)(Stride & -2 * Unsafe.SizeOf<TWord>());
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref destination, at), present &
                Unsafe.ReadUnaligned<TWord>(ref Unsafe.Add(ref source, at)) &
                Unsafe.ReadUnaligned<TWord>(ref Unsafe.Add(ref keep, at)));
        }
    }
}
#endif
