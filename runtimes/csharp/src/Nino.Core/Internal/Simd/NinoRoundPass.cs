using System.Runtime.CompilerServices;
using Nino.Core.CompilerServices;

namespace Nino.Core.Internal
{
    /// <summary>
    /// The loop of every long run of a <see cref="NinoVectorPass"/>: rounds whose tables stay in registers, and as the end
    /// one more that ends where the run does and may overlap the one before, or the last two vectors of that.
    /// </summary>
    internal sealed class NinoRoundPass<TStep, TTraits, TMode, TRound, TVector, TOps>
        : NinoPairPass<TStep, TTraits, TMode, TVector, TOps>
        where TStep : struct, IVectorStep<TVector, TTraits>
        where TTraits : struct, IStepTraits
        where TMode : struct, IPassMode
        where TRound : struct, IPassRound
        where TVector : struct
        where TOps : struct, INinoVectors<TVector>
    {
        public NinoRoundPass(TStep step, byte[] tables, byte[] tests, int round, int least, NinoVectorPass onBoundary)
            : base(step, tables, tests, round, least, onBoundary)
        {
        }

        /// <summary>The bytes from which a run has a round, behind its first vector where rounds start late.</summary>
        private static int LeastOfRounds
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => ((Unsafe.SizeOf<TRound>() & PassRound.Vectors) +
                ((Unsafe.SizeOf<TTraits>() & StepTraits.StartsLate) != 0 ? 1 : 0)) * Unsafe.SizeOf<TVector>();
        }

        [MethodImpl(Kernel)]
        internal override unsafe void CopyMany(ref byte destination, ref byte source, nuint total)
        {
            var step = Step;
            ref byte tests = ref NinoUnsafe.GetArrayDataReference(
                    (Unsafe.SizeOf<TMode>() & PassMode.Gathers) != 0 ? Tests : Tables),
                tables = ref (Unsafe.SizeOf<TTraits>() & StepTraits.Table) != 0
                    ? ref NinoUnsafe.GetArrayDataReference(Tables) : ref tests;
            nuint argument = total;
            nuint* outcome = Outcome(ref total);
            nuint width = (nuint)Unsafe.SizeOf<TVector>(),
                round = (nuint)((Unsafe.SizeOf<TRound>() & PassRound.Vectors) * Unsafe.SizeOf<TVector>());
            if (LeastOfRounds > 4 * Unsafe.SizeOf<TVector>() && total < (nuint)LeastOfRounds)
            {
                base.CopyMany(ref destination, ref source, argument);
                return;
            }

            // Before the first vector is loaded: a call preserves none, and the loops then had theirs on the stack.
            if (Unsafe.SizeOf<TVector>() == Line && (Unsafe.SizeOf<TMode>() & PassMode.Gathers) == 0 &&
                total >= round + (nuint)Aligned && OnBoundary is { } other)
            {
                nuint line = NinoUnsafe.BytesToAligned(ref destination, width);
                if (!step.StartsAt(line) && other.StartsAt(line) && total >= (nuint)other.Least)
                {
                    other.CopyMany(ref destination, ref source, total);
                    return;
                }
            }

            var ops = default(TOps);
            TVector before = default, bad = default;
            ref byte table = ref tables, test = ref tests;
            nuint reach = (Unsafe.SizeOf<TTraits>() & StepTraits.LooksBack) != 0 ? step.Reach : 0,
                start = Start(ref destination, ref source, total, round, ref tables, ref tests, ref step, ref before, ref bad);
            if (start != 0)
            {
                source = ref Unsafe.Add(ref source, start);
                destination = ref Unsafe.Add(ref destination, start);
                if ((Unsafe.SizeOf<TTraits>() & StepTraits.Table) != 0)
                    table = ref Unsafe.Add(ref tables, step.Phase(start));
                test = ref Unsafe.Add(ref tests, start);
                total -= start;
            }

            // Below zero behind the last round, so that the subtraction itself ends the loop.
            total -= round;
            for (;;)
            {
                TVector a0 = default, a1 = default, a2 = default, a3 = default, a4 = default, a5 = default, a6 = default,
                    b0 = default, b1 = default, b2 = default, b3 = default, b4 = default, b5 = default, b6 = default;
                if ((Unsafe.SizeOf<TTraits>() & StepTraits.Table) != 0)
                    LoadRound(ref table, ref a0, ref a1, ref a2, ref a3, ref a4, ref a5, ref a6);
                if ((Unsafe.SizeOf<TTraits>() & StepTraits.Second) != 0)
                    LoadRound(ref Unsafe.Add(ref table, round + 2 * width), ref b0, ref b1, ref b2, ref b3, ref b4, ref b5,
                        ref b6);

                // What each place of a round gathers: tested behind the loop, and no chain from one vector to the next.
                TVector g0 = default, g1 = default, g2 = default, g3 = default, g4 = default, g5 = default, g6 = default;
                do
                {
                    Two(ref destination, ref source, 0, ref before, a0, a1, b0, b1, reach, ref step, ref g0, ref g1, ref test,
                        0, false);
                    if ((Unsafe.SizeOf<TRound>() & PassRound.Vectors) > 3)
                        Two(ref destination, ref source, 2 * width, ref before, a2, a3, b2, b3, reach, ref step, ref g2,
                            ref g3, ref test, 2 * width, false);
                    if ((Unsafe.SizeOf<TRound>() & PassRound.Vectors) > 5)
                        Two(ref destination, ref source, 4 * width, ref before, a4, a5, b4, b5, reach, ref step, ref g4,
                            ref g5, ref test, 4 * width, false);
                    if ((Unsafe.SizeOf<TRound>() & 1) != 0)
                    {
                        if ((Unsafe.SizeOf<TTraits>() & StepTraits.LooksBack) != 0)
                            before = Behind(ref source, round - width, round - width, reach, ref step);
                        One(ref destination, ref source, round - width, ref before, a6, b6, ref step, ref g6, ref test, 0,
                            false);
                    }

                    source = ref Unsafe.Add(ref source, round);
                    if ((Unsafe.SizeOf<TMode>() & (PassMode.Stores | PassMode.Keeps)) != 0)
                        destination = ref Unsafe.Add(ref destination, round);
                    total -= round;
                } while ((nint)total >= 0);

                if ((Unsafe.SizeOf<TMode>() & PassMode.Gathers) != 0)
                {
                    TVector t0 = default, t1 = default, t2 = default, t3 = default, t4 = default, t5 = default,
                        t6 = default;
                    LoadRound(ref test, ref t0, ref t1, ref t2, ref t3, ref t4, ref t5, ref t6);
                    if ((Unsafe.SizeOf<TRound>() & PassRound.Same) != 0)
                    {
                        bad = ops.Or(bad, ops.And(ops.Or(ops.Or(g0, g1), ops.Or(g2, g3)), t0));
                    }
                    else
                    {
                        bad = ops.Or(bad, ops.Or(ops.And(g0, t0), ops.And(g1, t1)));
                        if ((Unsafe.SizeOf<TRound>() & PassRound.Vectors) > 3)
                            bad = ops.Or(bad, ops.Or(ops.And(g2, t2), ops.And(g3, t3)));
                        if ((Unsafe.SizeOf<TRound>() & PassRound.Vectors) > 5)
                            bad = ops.Or(bad, ops.Or(ops.And(g4, t4), ops.And(g5, t5)));
                        if ((Unsafe.SizeOf<TRound>() & 1) != 0)
                            bad = ops.Or(bad, ops.And(g6, t6));
                    }
                }

                nuint rest = total + round;
                if (rest == 0)
                    break;
                // What is left ends one more round. The run and a round are whole elements, so this one starts with an
                // element, as the tables do, and nothing before it counts. The bytes it copies again come out the same.
                source = ref Unsafe.Add(ref source, (nint)total);
                if ((Unsafe.SizeOf<TMode>() & (PassMode.Stores | PassMode.Keeps)) != 0)
                    destination = ref Unsafe.Add(ref destination, (nint)total);
                if (rest <= 2 * width)
                {
                    // The last two vectors of that round have it all.
                    nuint place = round - 2 * width;
                    if ((Unsafe.SizeOf<TTraits>() & StepTraits.Table) != 0)
                        a0 = Unsafe.As<byte, TVector>(ref Unsafe.Add(ref tables, place));
                    if ((Unsafe.SizeOf<TTraits>() & StepTraits.Table) != 0)
                        a1 = Unsafe.As<byte, TVector>(ref Unsafe.Add(ref tables, place + width));
                    if ((Unsafe.SizeOf<TTraits>() & StepTraits.Second) != 0)
                        b0 = Unsafe.As<byte, TVector>(ref Unsafe.Add(ref tables, place + round + 2 * width));
                    if ((Unsafe.SizeOf<TTraits>() & StepTraits.Second) != 0)
                        b1 = Unsafe.As<byte, TVector>(ref Unsafe.Add(ref tables, place + round + 3 * width));
                    if ((Unsafe.SizeOf<TTraits>() & StepTraits.Carries) != 0)
                        before = Unsafe.As<byte, TVector>(ref Unsafe.Add(ref source, place - width));
                    Two(ref destination, ref source, place, ref before, a0, a1, b0, b1, reach, ref step, ref bad, ref bad,
                        ref tests, place, true);
                    break;
                }

                table = ref tables;
                test = ref tests;
                total = 0;
            }

            if ((Unsafe.SizeOf<TMode>() & PassMode.Gathers) != 0)
                *outcome = ops.IsZero(bad, (nuint)Unsafe.SizeOf<TVector>()) ? (nuint)1 : 0;
        }

        /// <summary>
        /// The tables of a round's vectors, of the last one of an odd number in <paramref name="v6"/>.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void LoadRound(ref byte table, ref TVector v0, ref TVector v1, ref TVector v2, ref TVector v3,
            ref TVector v4, ref TVector v5, ref TVector v6)
        {
            nuint width = (nuint)Unsafe.SizeOf<TVector>();
            v0 = Unsafe.As<byte, TVector>(ref table);
            if ((Unsafe.SizeOf<TRound>() & PassRound.Same) != 0)
            {
                v1 = v2 = v3 = v0;
                return;
            }

            v1 = Unsafe.As<byte, TVector>(ref Unsafe.Add(ref table, width));
            if ((Unsafe.SizeOf<TRound>() & PassRound.Vectors) > 3)
            {
                v2 = Unsafe.As<byte, TVector>(ref Unsafe.Add(ref table, 2 * width));
                v3 = Unsafe.As<byte, TVector>(ref Unsafe.Add(ref table, 3 * width));
            }

            if ((Unsafe.SizeOf<TRound>() & PassRound.Vectors) > 5)
            {
                v4 = Unsafe.As<byte, TVector>(ref Unsafe.Add(ref table, 4 * width));
                v5 = Unsafe.As<byte, TVector>(ref Unsafe.Add(ref table, 5 * width));
            }

            if ((Unsafe.SizeOf<TRound>() & 1) != 0)
                v6 = Unsafe.As<byte, TVector>(ref Unsafe.Add(ref table,
                    (nuint)((Unsafe.SizeOf<TRound>() & PassRound.Vectors) - 1) * width));
        }
    }
}
