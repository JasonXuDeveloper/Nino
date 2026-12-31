#if NET8_0_OR_GREATER
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using Nino.Core.CompilerServices;

namespace Nino.Core.Internal
{
    /// <summary>
    /// Elements that tile a cache line, stored a whole line at a time wherever the run lies: each vector goes through the
    /// step as it lies in the run, and the 32-bit lanes of two results that share a line are joined (vpermt2d). A run takes
    /// its step's rounds where these store whole lines too, where no line starts at such a lane, and where it is too short
    /// for the difference.
    /// </summary>
    internal sealed class NinoLinesPass<TStep>
        : NinoRoundPass<TStep, OneTable, Changed, SameRound, Vector512<byte>, NinoVectors512, TStep, OneTable>
        where TStep : struct, IVectorStep<Vector512<byte>, OneTable>
    {
        public NinoLinesPass(TStep step, byte[] tables, int round)
            : base(step, tables, null, round, step, tables, Narrowest) { }

        // A method of its own for the choice, with one call and nothing to save for its caller: in front of a loop the
        // choice waited for the registers that loop saves, and the loop taken then saved them again.
        [MethodImpl(Kernel)]
        internal override void CopyMany(ref byte destination, ref byte source, nuint total)
        {
            if (TakesRounds(ref destination, total))
                base.CopyMany(ref destination, ref source, total);
            else
                CopyLines(ref destination, ref source, total);
        }

        /// <summary>Whether a run of more than four vectors takes the rounds of its step.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TakesRounds(ref byte destination, nuint total)
        {
            nuint line = NinoUnsafe.BytesToAligned(ref destination, Line);
            return total < (nuint)(NinoRound.OfSame * Line + Aligned) || Step.StartsAt(line) || line % 4 != 0;
        }

        // Four results, then their four lines. The operations for a line take every cycle of the three pipes a Zen 4 has for
        // 512 bits, so their order decides: flags looked up across two vectors (FlagLines), the same operations in another
        // order, took 1.10 to 1.13 of the time there and up to 1.06 on Xeons (A/B 52863386257).
        [MethodImpl(Kernel)]
        private void CopyLines(ref byte destination, ref byte source, nuint total)
        {
            var step = Step;
            var table = Unsafe.As<byte, Vector512<byte>>(ref NinoUnsafe.GetArrayDataReference(Tables));
            nuint line = NinoUnsafe.BytesToAligned(ref destination, Line), at = 0;
            var lanes = (Vector512.Create(0u, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15) +
                Vector512.Create((uint)line / 4)).AsByte();
            ref byte lines = ref Unsafe.Add(ref destination, line);
            // The result at 'at', of which the line before the first of a round took what it could.
            var last = Apply(ref source, 0, table, ref step);
            last.StoreUnsafe(ref destination);
            for (; at + 5 * Line <= total; at += 4 * Line)
            {
                var a = Apply(ref source, at + Line, table, ref step);
                var b = Apply(ref source, at + 2 * Line, table, ref step);
                var c = Apply(ref source, at + 3 * Line, table, ref step);
                var d = Apply(ref source, at + 4 * Line, table, ref step);
                NinoVectors512.PermuteTwo(last, a, lanes, words: true).StoreUnsafe(ref lines, at);
                NinoVectors512.PermuteTwo(a, b, lanes, words: true).StoreUnsafe(ref lines, at + Line);
                NinoVectors512.PermuteTwo(b, c, lanes, words: true).StoreUnsafe(ref lines, at + 2 * Line);
                NinoVectors512.PermuteTwo(c, d, lanes, words: true).StoreUnsafe(ref lines, at + 3 * Line);
                last = d;
            }

            for (; at + 2 * Line <= total; at += Line)
            {
                var next = Apply(ref source, at + Line, table, ref step);
                NinoVectors512.PermuteTwo(last, next, lanes, words: true).StoreUnsafe(ref lines, at);
                last = next;
            }

            // What no line has: the rest of that result, and less than a vector more, whose last one starts with an element.
            last.StoreUnsafe(ref destination, at);
            if (at + Line < total)
                Apply(ref source, total - Line, table, ref step).StoreUnsafe(ref destination, total - Line);
        }

        /// <summary>What the step makes of the vector <paramref name="at"/> bytes into the run.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector512<byte> Apply(ref byte source, nuint at, Vector512<byte> table, ref TStep step) =>
            step.Apply(Vector512.LoadUnsafe(ref source, at), default, table, default, false, 0);
    }
}
#endif
