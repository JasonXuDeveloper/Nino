#if NET8_0_OR_GREATER
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace Nino.Core.Internal
{
    /// <summary>
    /// The <see cref="NinoVectorPass"/> that checks fields every value of a run has, by the bits a valid one leaves 0:
    /// those of the bytes themselves, or of what is left of the field's bound without it. All fields of an element go in
    /// one pass, so their number costs nothing.
    /// </summary>
    internal static class NinoCheckPass
    {
        /// <summary>A flag's bits that are 0 in a valid one.</summary>
        public const byte Flag = 0xFE;

        /// <summary>The pass that checks a flag at the start of each <paramref name="stride"/> bytes: 0 or 1.</summary>
        public static NinoVectorPass ForFlags<TMode>(int stride, int widest) where TMode : struct, IPassMode
        {
            var tests = new byte[stride];
            tests[0] = Flag;
            return NinoVectorPass.Create(new Fields<TMode>(null, null, tests), widest);
        }

        /// <summary>Those bits in the first 16 bytes, for a <paramref name="stride"/> of 1, 2, 4, 8 or 16.</summary>
        public static Vector128<byte> FlagsOf(int stride)
        {
            var flags = default(Vector128<byte>);
            for (int at = 0; at < Vector128<byte>.Count; at += stride)
                flags = flags.WithElement(at, Flag);
            return flags;
        }

        /// <summary>
        /// The pass that checks elements of <paramref name="tests"/>' length: their bytes ANDed with
        /// <paramref name="mask"/>, and the same taken from <paramref name="bound"/> as 8-byte numbers, have none of the
        /// bits of <paramref name="tests"/>. Both are null where the bytes themselves tell. No pass for elements that do
        /// not repeat soon enough (<see cref="NinoRound.IsShort"/>).
        /// </summary>
        /// <remarks>
        /// A field that is at most its bound takes nothing from the ones above it in its 8 bytes, and one that is not has
        /// its own highest bit set, so several can share them, in either half.
        /// </remarks>
        public static NinoVectorPass ForFields<TMode>(byte[] mask, byte[] bound, byte[] tests, int widest)
            where TMode : struct, IPassMode =>
            NinoVectorPass.Create(new Fields<TMode>(mask, bound, tests), widest);

        private readonly struct Fields<TMode>(byte[] mask, byte[] bound, byte[] tests) : IPassShape
            where TMode : struct, IPassMode
        {
            public NinoVectorPass Create<TVector, TOps>()
                where TVector : struct
                where TOps : struct, INinoVectors<TVector>
            {
                var round = new NinoRound(tests.Length, Unsafe.SizeOf<TVector>());
                if (!round.IsShort)
                    return null;
                byte[] row = round.Repeat(tests);
                return bound == null
                    ? NinoVectorPass.Create<Plain<TVector>, NoTable, TMode, TVector, TOps>(default, row, row, round)
                    : WithBounds<TVector, TOps>(row, round);
            }

            private NinoVectorPass WithBounds<TVector, TOps>(byte[] row, NinoRound round)
                where TVector : struct
                where TOps : struct, INinoVectors<TVector>
            {
                var tables = new byte[2 * round.Row];
                round.Repeat(mask).CopyTo(tables, 0);
                round.Repeat(bound).CopyTo(tables, round.Row);
                return NinoVectorPass.Create<Bounded<TVector, TOps>, TwoTables, TMode, TVector, TOps>(default, tables, row,
                    round);
            }
        }
    }

    /// <summary>
    /// The bytes with their mask, and what is left of the bound without them: a field past its bound has its highest bit
    /// there.
    /// </summary>
    internal readonly struct Bounded<TVector, TOps> : IVectorStep<TVector, TwoTables>
        where TVector : struct
        where TOps : struct, INinoVectors<TVector>
    {
        public nuint Reach => 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public nuint ReachAt(nuint at, nuint reach) => 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool StartsAt(nuint at) => (at & 7) == 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public nuint Phase(nuint at) => at;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public TVector Apply(TVector value, TVector before, TVector table, TVector second, bool taken, int end)
        {
            var ops = default(TOps);
            TVector masked = ops.And(value, table);
            return ops.Or(ops.SubtractLongs(second, masked), masked);
        }
    }
}
#endif
