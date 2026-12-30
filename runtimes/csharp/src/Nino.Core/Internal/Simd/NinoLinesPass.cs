#if NET8_0_OR_GREATER
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using Nino.Core.CompilerServices;

namespace Nino.Core.Internal
{
    /// <summary>
    /// The rounds of <see cref="FlagLines"/>, which store whole cache lines wherever a run lies, for elements that tile a
    /// line. Their own step does less for each vector: a long run takes its rounds where these store whole lines too, where
    /// no line starts at a 32-bit lane, and where it is too short for the difference.
    /// </summary>
    internal sealed class NinoLinesPass<TStep, TTraits>
        : NinoRoundPass<FlagLines, TwoTablesCarried, Changed, SameRound, Vector512<byte>, NinoVectors512, TStep, TTraits>
        where TStep : struct, IVectorStep<Vector512<byte>, TTraits>
        where TTraits : struct, IStepTraits
    {
        private readonly NinoVectorPass _rounds;

        /// <param name="step">The elements' own step, with its <paramref name="rounds"/>.</param>
        public NinoLinesPass(FlagLines lines, byte[] tables, int round, TStep step, byte[] tablesOfStep, NinoVectorPass rounds)
            : base(lines, tables, null, round, step, tablesOfStep, Narrowest) => _rounds = rounds;

        // A method of its own for the choice, with one call and nothing to save for its caller: in front of a loop the
        // choice waited for the registers that loop saves, and the loop taken then saved them again.
        [MethodImpl(Kernel)]
        internal override void CopyMany(ref byte destination, ref byte source, nuint total)
        {
            if (TakesRounds(ref destination, total))
                _rounds.CopyMany(ref destination, ref source, total);
            else
                base.CopyMany(ref destination, ref source, total);
        }

        /// <summary>Whether a run of more than four vectors takes the rounds of the elements' own step.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TakesRounds(ref byte destination, nuint total)
        {
            nuint line = NinoUnsafe.BytesToAligned(ref destination, Line);
            return total < (nuint)(NinoRound.OfSame * Line + Aligned) || Step.StartsAt(line) || line % 4 != 0;
        }
    }
}
#endif
