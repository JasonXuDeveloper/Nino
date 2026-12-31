using System.Runtime.CompilerServices;
#if NET8_0_OR_GREATER
using System.Runtime.Intrinsics.Arm;
#endif
using Nino.Core.CompilerServices;

namespace Nino.Core.Internal
{
    /// <summary>
    /// The loop of every long run of a <see cref="NinoVectorPass"/>: rounds whose tables stay in registers, and as the end
    /// one more that ends where the run does and may overlap the one before, or the last two vectors of that. Rounds that
    /// start with a vector under no flag (<see cref="StepTraits.PlainFirst"/>) have single vectors in front and behind. A
    /// run of up to four vectors, or of less than a round, goes by <typeparamref name="TFew"/>: the same step, or for one
    /// that needs more of a run than that has another that makes the same of it.
    /// </summary>
    // One object for both steps, whose class the caller knows: a pass that handed its long runs to a second one had them
    // wait for that one's fields and tables, 7 of the 49 cycles of 32 decimal? (llvm-mca, Zen 4).
    internal class NinoRoundPass<TStep, TTraits, TMode, TRound, TVector, TOps, TFew, TFewTraits>
        : NinoPairPass<TFew, TFewTraits, TMode, TVector, TOps>
        where TStep : struct, IVectorStep<TVector, TTraits>
        where TTraits : struct, IStepTraits
        where TMode : struct, IPassMode
        where TRound : struct, IPassRound
        where TVector : struct
        where TOps : struct, INinoVectors<TVector>
        where TFew : struct, IVectorStep<TVector, TFewTraits>
        where TFewTraits : struct, IStepTraits
    {
        private readonly TStep _step;
        private readonly byte[] _tables;

        public NinoRoundPass(TStep step, byte[] tables, byte[] tests, int round, TFew few, byte[] tablesOfFew, int least)
            : base(few, tablesOfFew, tests, round, least)
        {
            _step = step;
            _tables = tables;
        }

        /// <summary>
        /// The bytes from which a run has a round, behind its first vector where rounds start late, or wherever a vector
        /// under no flag is where they start with one.
        /// </summary>
        private static int LeastOfRounds
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
                if ((Unsafe.SizeOf<TTraits>() & StepTraits.PlainFirst) != 0)
                    return 2 * (Unsafe.SizeOf<TRound>() & PassRound.Vectors) * Unsafe.SizeOf<TVector>();
                return ((Unsafe.SizeOf<TRound>() & PassRound.Vectors) +
                    ((Unsafe.SizeOf<TTraits>() & StepTraits.StartsLate) != 0 ? 1 : 0)) * Unsafe.SizeOf<TVector>();
            }
        }

        /// <summary>
        /// Whether a round is loaded before its first lookup: for a step that looks up in all of it at once
        /// (<see cref="StepTraits.Joins"/>), and on Arm64, which looks up in two registers that are neighbors, as the
        /// JIT makes those of vectors loaded one after another; it copied those of one pair and the next together, up to
        /// six moves a round, and a Neoverse N2, whose two vector pipes take these too, needed 1.3 of the time. There also
        /// where rounds start with a vector under no flag: what lies behind the others is loaded in pairs then.
        /// </summary>
        private static bool Ahead
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
#if NET8_0_OR_GREATER
            get => (Unsafe.SizeOf<TTraits>() & StepTraits.Joins) != 0 || (AdvSimd.Arm64.IsSupported &&
                (Unsafe.SizeOf<TTraits>() & (StepTraits.Carries | StepTraits.PlainFirst)) != 0 &&
                (Unsafe.SizeOf<TRound>() & PassRound.Same) == 0);
#else
            get => false;
#endif
        }

        [MethodImpl(Kernel)]
        internal override unsafe void CopyMany(ref byte destination, ref byte source, nuint total)
        {
            var step = _step;
            ref byte tests = ref NinoUnsafe.GetArrayDataReference(
                    (Unsafe.SizeOf<TMode>() & PassMode.Gathers) != 0 ? Tests : _tables),
                tables = ref (Unsafe.SizeOf<TTraits>() & StepTraits.Table) != 0
                    ? ref NinoUnsafe.GetArrayDataReference(_tables) : ref tests;
            nuint argument = total;
            nuint* outcome = Outcome(ref total);
            nuint width = (nuint)Unsafe.SizeOf<TVector>(),
                round = (nuint)((Unsafe.SizeOf<TRound>() & PassRound.Vectors) * Unsafe.SizeOf<TVector>());
            if (LeastOfRounds > 4 * Unsafe.SizeOf<TVector>() && total < (nuint)LeastOfRounds)
            {
                base.CopyMany(ref destination, ref source, argument);
                return;
            }

            var ops = default(TOps);
            TVector before = default, bad = default;
            ref byte table = ref tables, test = ref tests;
            nuint reach = (Unsafe.SizeOf<TTraits>() & StepTraits.LooksBack) != 0 ? step.Reach : 0,
                start = NinoPairPass<TStep, TTraits, TMode, TVector, TOps>.Start(ref destination, ref source, total,
                    round, ref tables, ref tests, ref step, ref before, ref bad);
            if (start != 0)
            {
                source = ref Unsafe.Add(ref source, start);
                destination = ref Unsafe.Add(ref destination, start);
                if ((Unsafe.SizeOf<TTraits>() & StepTraits.Table) != 0)
                    table = ref Unsafe.Add(ref tables, step.Phase(start));
                test = ref Unsafe.Add(ref tests, start);
                total -= start;
            }

            if ((Unsafe.SizeOf<TTraits>() & StepTraits.PlainFirst) != 0)
                while (!NinoPairPass<TStep, TTraits, TMode, TVector, TOps>.IsPlain(ref table))
                {
                    Alone(ref destination, ref source, 0, ref table, round, reach, ref step);
                    source = ref Unsafe.Add(ref source, width);
                    destination = ref Unsafe.Add(ref destination, width);
                    table = ref Unsafe.Add(ref table, width);
                    total -= width;
                }

            // Below zero behind the last round, so that the subtraction itself ends the loop.
            total -= round;
            for (;;)
            {
                TVector a0 = default, a1 = default, a2 = default, a3 = default, a4 = default, a5 = default, a6 = default,
                    b0 = default, b1 = default, b2 = default, b3 = default, b4 = default, b5 = default, b6 = default;
                if ((Unsafe.SizeOf<TTraits>() & StepTraits.Table) != 0)
                {
                    a0 = Load(ref table, 0);
                    a1 = Load(ref table, 1);
                    a2 = Load(ref table, 2);
                    a3 = Load(ref table, 3);
                    a4 = Load(ref table, 4);
                    a5 = Load(ref table, 5);
                    a6 = Load(ref table, 6);
                }

                if ((Unsafe.SizeOf<TTraits>() & StepTraits.Second) != 0)
                {
                    ref byte second = ref Unsafe.Add(ref table,
                        NinoPairPass<TStep, TTraits, TMode, TVector, TOps>.Row(round));
                    b0 = Load(ref second, 0);
                    b1 = Load(ref second, 1);
                    b2 = Load(ref second, 2);
                    b3 = Load(ref second, 3);
                    b4 = Load(ref second, 4);
                    b5 = Load(ref second, 5);
                    b6 = Load(ref second, 6);
                }
                else if ((Unsafe.SizeOf<TTraits>() & StepTraits.First) != 0)
                {
                    a0 = Load(ref Unsafe.Add(ref table, round + 2 * width), 0);
                }

                // What each place of a round gathers: tested behind the loop, and no chain from one vector to the next.
                TVector g0 = default, g1 = default, g2 = default, g3 = default, g4 = default, g5 = default, g6 = default;
                do
                {
                    TVector v0 = default, v1 = default, v2 = default, v3 = default, v4 = default, v5 = default, v6 = default,
                        w1 = default, w2 = default, w3 = default, w4 = default, w5 = default, w6 = default;
                    if (Ahead)
                    {
                        v0 = Load(ref source, 0);
                        v1 = Load(ref source, 1);
                        v2 = Load(ref source, 2);
                        v3 = Load(ref source, 3);
                        v4 = Load(ref source, 4);
                        v5 = Load(ref source, 5);
                        v6 = Load(ref source, 6);
                    }

                    if ((Unsafe.SizeOf<TTraits>() & StepTraits.PlainFirst) != 0 && Ahead)
                    {
                        // From one address, which the JIT otherwise adds up again for each and loads one at a time.
                        ref byte behind = ref Unsafe.Add(ref source, width - step.ReachAt(width, reach));
                        w1 = Behind(ref behind, 1);
                        if ((Unsafe.SizeOf<TTraits>() & StepTraits.PlainThird) == 0)
                            w2 = Behind(ref behind, 2);
                        w3 = Behind(ref behind, 3);
                        w4 = Behind(ref behind, 4);
                        w5 = Behind(ref behind, 5);
                        w6 = Behind(ref behind, 6);
                    }

#if NET8_0_OR_GREATER
                    if ((Unsafe.SizeOf<TTraits>() & StepTraits.Joins) != 0)
                        before = ops.Join(v0, v1, v2, v3, v6, Unsafe.SizeOf<TRound>() & PassRound.Vectors);
                    if (AdvSimd.Arm64.IsSupported && (Unsafe.SizeOf<TRound>() & PassRound.Same) != 0 &&
                        (Unsafe.SizeOf<TTraits>() & (StepTraits.LooksBack | StepTraits.Carries)) == 0 &&
                        (Unsafe.SizeOf<TMode>() & PassMode.Gathers) == 0)
                    {
                        Four(ref destination, ref source, a0, b0, ref step);
                    }
                    else
#endif
                    {
                        NinoPairPass<TStep, TTraits, TMode, TVector, TOps>.Two(ref destination, ref source, 0, ref before,
                            a0, a1, b0, b1, reach, ref step, ref g0, ref g1, ref test, 0, false,
                            (Unsafe.SizeOf<TTraits>() & StepTraits.First) | (Unsafe.SizeOf<TTraits>() & StepTraits.Last) >>
                                ((Unsafe.SizeOf<TRound>() & PassRound.Vectors) - 2), Ahead, v0, v1, default, w1);
                        if ((Unsafe.SizeOf<TRound>() & PassRound.Vectors) > 3)
                            NinoPairPass<TStep, TTraits, TMode, TVector, TOps>.Two(ref destination, ref source,
                                2 * width, ref before, a2, a3, b2, b3, reach, ref step, ref g2, ref g3, ref test, 2 * width,
                                false, (Unsafe.SizeOf<TTraits>() & StepTraits.PlainThird) /
                                    (StepTraits.PlainThird / StepTraits.First) |
                                    (Unsafe.SizeOf<TTraits>() & StepTraits.Last) >>
                                    ((Unsafe.SizeOf<TRound>() & PassRound.Vectors) - 4), Ahead, v2, v3, w2, w3);
                        if ((Unsafe.SizeOf<TRound>() & PassRound.Vectors) > 5)
                            NinoPairPass<TStep, TTraits, TMode, TVector, TOps>.Two(ref destination, ref source,
                                4 * width, ref before, a4, a5, b4, b5, reach, ref step, ref g4, ref g5, ref test, 4 * width,
                                false, (Unsafe.SizeOf<TTraits>() & StepTraits.Last) >>
                                    ((Unsafe.SizeOf<TRound>() & PassRound.Vectors) - 6), Ahead, v4, v5, w4, w5);
                        if ((Unsafe.SizeOf<TRound>() & 1) != 0)
                        {
                            if ((Unsafe.SizeOf<TTraits>() & StepTraits.PlainFirst) != 0 && Ahead)
                                before = w6;
                            else if ((Unsafe.SizeOf<TTraits>() & StepTraits.LooksBack) != 0)
                                before = NinoPairPass<TStep, TTraits, TMode, TVector, TOps>.Behind(ref source,
                                    round - width, round - width, reach, ref step);
                            NinoPairPass<TStep, TTraits, TMode, TVector, TOps>.One(ref destination, ref source,
                                round - width, ref before, a6, b6, ref step, ref g6, ref test, 0, false,
                                Unsafe.SizeOf<TTraits>() & StepTraits.Last, Ahead, v6);
                        }
                    }

                    source = ref Unsafe.Add(ref source, round);
                    if ((Unsafe.SizeOf<TMode>() & (PassMode.Stores | PassMode.Keeps)) != 0)
                        destination = ref Unsafe.Add(ref destination, round);
                    total -= round;
                } while ((nint)total >= 0);

                if ((Unsafe.SizeOf<TMode>() & PassMode.Gathers) != 0)
                {
                    if ((Unsafe.SizeOf<TRound>() & PassRound.Same) != 0)
                    {
                        bad = ops.Or(bad, ops.And(ops.Or(ops.Or(g0, g1), ops.Or(g2, g3)), Load(ref test, 0)));
                    }
                    else
                    {
                        bad = ops.Or(bad, ops.Or(ops.And(g0, Load(ref test, 0)), ops.And(g1, Load(ref test, 1))));
                        if ((Unsafe.SizeOf<TRound>() & PassRound.Vectors) > 3)
                            bad = ops.Or(bad, ops.Or(ops.And(g2, Load(ref test, 2)), ops.And(g3, Load(ref test, 3))));
                        if ((Unsafe.SizeOf<TRound>() & PassRound.Vectors) > 5)
                            bad = ops.Or(bad, ops.Or(ops.And(g4, Load(ref test, 4)), ops.And(g5, Load(ref test, 5))));
                        if ((Unsafe.SizeOf<TRound>() & 1) != 0)
                            bad = ops.Or(bad, ops.And(g6, Load(ref test, 6)));
                    }
                }

                nuint rest = total + round;
                if (rest == 0)
                    break;
                if ((Unsafe.SizeOf<TTraits>() & StepTraits.PlainFirst) != 0)
                {
                    // One more round would start with an element, and that can be under a flag. The last vector ends where a
                    // round of the first tables does.
                    for (nuint at = 0; at + width < rest; at += width)
                        Alone(ref destination, ref source, at, ref Unsafe.Add(ref table, at), round, reach, ref step);
                    Alone(ref destination, ref source, rest - width, ref Unsafe.Add(ref tables, round - width), round, reach,
                        ref step);
                    break;
                }

                // What is left ends one more round. The run and a round are whole elements, so this one starts with an
                // element, as the tables do, and nothing before it counts. The bytes it copies again come out the same.
                source = ref Unsafe.Add(ref source, (nint)total);
                if ((Unsafe.SizeOf<TMode>() & (PassMode.Stores | PassMode.Keeps)) != 0)
                    destination = ref Unsafe.Add(ref destination, (nint)total);
                if ((Unsafe.SizeOf<TTraits>() & StepTraits.Joins) == 0 && rest <= 2 * width)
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
                    NinoPairPass<TStep, TTraits, TMode, TVector, TOps>.Two(ref destination, ref source, place, ref before,
                        a0, a1, b0, b1, reach, ref step, ref bad, ref bad, ref tests, place, true,
                        Unsafe.SizeOf<TTraits>() & StepTraits.Last);
                    break;
                }

                table = ref tables;
                test = ref tests;
                total = 0;
            }

            if ((Unsafe.SizeOf<TMode>() & PassMode.Gathers) != 0 && !ops.IsZero(bad, (nuint)Unsafe.SizeOf<TVector>()))
                *outcome = 0;
        }

        /// <summary>
        /// The vector <paramref name="at"/> bytes from <paramref name="source"/>, for a step that looks back, with the tables
        /// that start with its own. It is not the run's first.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Alone(ref byte destination, ref byte source, nuint at, ref byte table, nuint round, nuint reach,
            ref TStep step)
        {
            TVector before = Unsafe.As<byte, TVector>(ref Unsafe.Add(ref source, at - step.ReachAt(at, reach))),
                bad = default;
            NinoPairPass<TStep, TTraits, TMode, TVector, TOps>.One(ref destination, ref source, at, ref before,
                Unsafe.As<byte, TVector>(ref table), Unsafe.As<byte, TVector>(ref Unsafe.Add(ref table,
                    NinoPairPass<TStep, TTraits, TMode, TVector, TOps>.Row(round))), ref step, ref bad, ref table, 0, false);
        }

#if NET8_0_OR_GREATER
        /// <summary>
        /// A round that is written through tables its vectors share, looking at nothing else: all loaded first, stored last.
        /// </summary>
        // By pairs a Neoverse N2 took 1.03 to 1.04 of the time to write 1,000 int? and long?; it reads them level that way.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Four(ref byte destination, ref byte source, TVector a, TVector b, ref TStep step)
        {
            nuint width = (nuint)Unsafe.SizeOf<TVector>();
            TVector v0 = Unsafe.As<byte, TVector>(ref source),
                v1 = Unsafe.As<byte, TVector>(ref Unsafe.Add(ref source, width)),
                v2 = Unsafe.As<byte, TVector>(ref Unsafe.Add(ref source, 2 * width)),
                v3 = Unsafe.As<byte, TVector>(ref Unsafe.Add(ref source, 3 * width));
            v0 = step.Apply(v0, default, a, b, false, 0);
            v1 = step.Apply(v1, default, a, b, false, 0);
            v2 = step.Apply(v2, default, a, b, false, 0);
            v3 = step.Apply(v3, default, a, b, false, 0);
            Unsafe.As<byte, TVector>(ref destination) = v0;
            Unsafe.As<byte, TVector>(ref Unsafe.Add(ref destination, width)) = v1;
            Unsafe.As<byte, TVector>(ref Unsafe.Add(ref destination, 2 * width)) = v2;
            Unsafe.As<byte, TVector>(ref Unsafe.Add(ref destination, 3 * width)) = v3;
        }
#endif

        /// <summary>
        /// A vector of a <paramref name="round"/> of the run, or of a row of its tables, of which the round may have one for
        /// all: 0 to 5 are those of its pairs, 6 is the last one of an odd number. None where it has fewer.
        /// </summary>
        // Its value, not a local to fill by reference: of one whose address it has seen .NET 8's JIT makes a copy for each
        // call it inlines, two register moves a round where all vectors share a table.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static TVector Load(ref byte round, int at)
        {
            if (at == 6 ? (Unsafe.SizeOf<TRound>() & 1) == 0 : (at | 1) >= (Unsafe.SizeOf<TRound>() & PassRound.Vectors))
                return default;
            return Unsafe.As<byte, TVector>(ref Unsafe.Add(ref round, (nuint)Unsafe.SizeOf<TVector>() *
                (nuint)((Unsafe.SizeOf<TRound>() & PassRound.Same) != 0 ? 0
                    : at == 6 ? (Unsafe.SizeOf<TRound>() & PassRound.Vectors) - 1 : at)));
        }

        /// <summary>
        /// What the step looks back at from that vector of a round, but the first; from the second at
        /// <paramref name="second"/>.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static TVector Behind(ref byte second, int at)
        {
            if (at == 6 ? (Unsafe.SizeOf<TRound>() & 1) == 0 : (at | 1) >= (Unsafe.SizeOf<TRound>() & PassRound.Vectors))
                return default;
            return Unsafe.As<byte, TVector>(ref Unsafe.Add(ref second, (nuint)Unsafe.SizeOf<TVector>() *
                (nuint)((at == 6 ? (Unsafe.SizeOf<TRound>() & PassRound.Vectors) - 1 : at) - 1)));
        }
    }
}
