using System.Runtime.CompilerServices;
#if NET8_0_OR_GREATER
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
#endif
using Nino.Core.CompilerServices;

namespace Nino.Core.Internal
{
    /// <summary>
    /// A <see cref="NinoVectorPass"/> without rounds: a run of up to four vectors straight through, a longer one by pairs that
    /// load their tables each time. The end of a run is a vector, or two, that end where it does and may overlap the ones
    /// before.
    /// </summary>
    // The step, its traits, the mode and the width are types, not branches: the JIT expands every branch it cannot fold at
    // once, and what it inlines into one method at most is a multiple of that method's own size. Two widths in one, or the
    // loop itself inlined into a small one, left calls and the stack in between the vectors.
    internal class NinoPairPass<TStep, TTraits, TMode, TVector, TOps> : NinoVectorPass
        where TStep : struct, IVectorStep<TVector, TTraits>
        where TTraits : struct, IStepTraits
        where TMode : struct, IPassMode
        where TVector : struct
        where TOps : struct, INinoVectors<TVector>
    {
        private protected readonly TStep Step;
        private protected readonly byte[] Tests;
        private readonly int _round;

        public NinoPairPass(TStep step, byte[] tables, byte[] tests, int round, int least)
            : base(Unsafe.SizeOf<TVector>(), least, (Unsafe.SizeOf<TTraits>() & ~1) == StepTraits.Table, tables)
        {
            Step = step;
            Tests = tests;
            _round = round;
        }

        // Calls: inlined, their vectors made the callers around them keep their own state on the stack (one nullable int
        // written took 1.7 times as long). Optimized from the first call: before, each vector is a dozen calls.
#if NET8_0_OR_GREATER
        private protected const MethodImplOptions Kernel =
            MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization;
#else
        private protected const MethodImplOptions Kernel = MethodImplOptions.NoInlining;
#endif

        /// <summary>
        /// Where a pass that checks writes 0 for a run that is not valid: the address it gets in place of the run's size,
        /// which stays there otherwise (<see cref="NinoVectorPass.TryCopy"/>).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private protected static unsafe nuint* Outcome(ref nuint total)
        {
            if ((Unsafe.SizeOf<TMode>() & PassMode.Gathers) == 0)
                return null;
            var outcome = (nuint*)total;
            total = *outcome;
            return outcome;
        }

        [MethodImpl(Kernel)]
        internal override void CopyShort(ref byte destination, ref byte source, nuint total) =>
            CopyEnds((nuint)Narrowest, false, ref destination, ref source, total);

        [MethodImpl(Kernel)]
        internal override unsafe void CopyFew(ref byte destination, ref byte source, nuint total)
        {
#if NET8_0_OR_GREATER
            nuint bytes = total;
            Outcome(ref bytes);
            if (Unsafe.SizeOf<TVector>() > 32 && bytes <= 64)
                CopyEnds(32, false, ref destination, ref source, total);
            else if (Unsafe.SizeOf<TVector>() > 16 && bytes <= 2 * (nuint)Unsafe.SizeOf<TVector>())
                CopyEnds((nuint)Unsafe.SizeOf<TVector>(), false, ref destination, ref source, total);
            else
#endif
                CopyEnds((nuint)Unsafe.SizeOf<TVector>(), true, ref destination, ref source, total);
        }

        [MethodImpl(Kernel)]
        internal override unsafe void CopyMany(ref byte destination, ref byte source, nuint total)
        {
            var step = Step;
            ref byte tests = ref NinoUnsafe.GetArrayDataReference(
                    (Unsafe.SizeOf<TMode>() & PassMode.Gathers) != 0 ? Tests : Tables),
                tables = ref (Unsafe.SizeOf<TTraits>() & StepTraits.Table) != 0
                    ? ref NinoUnsafe.GetArrayDataReference(Tables) : ref tests;
            nuint* outcome = Outcome(ref total);
            nuint width = (nuint)Unsafe.SizeOf<TVector>(), round = (nuint)_round, row = round + 2 * width;
            var ops = default(TOps);
            TVector before = default, beforeLast = default, bad = default, badToo = default, a0 = default, a1 = default,
                b0 = default, b1 = default;
            ref byte table = ref tables, test = ref tests;
            nuint reach = (Unsafe.SizeOf<TTraits>() & StepTraits.LooksBack) != 0 ? step.Reach : 0, place = 0,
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

            // Counted, never compared with an address: the one behind the run can lie in the next object, which moves.
            // Below zero behind the last pair, so that the subtraction itself ends the loop.
            total -= 2 * width + 1;
            while ((nint)total >= 0)
            {
                if ((Unsafe.SizeOf<TTraits>() & StepTraits.Table) != 0)
                {
                    a0 = Unsafe.As<byte, TVector>(ref Unsafe.Add(ref table, place));
                    a1 = Unsafe.As<byte, TVector>(ref Unsafe.Add(ref table, place + width));
                }

                if ((Unsafe.SizeOf<TTraits>() & StepTraits.Second) != 0)
                {
                    b0 = Unsafe.As<byte, TVector>(ref Unsafe.Add(ref table, place + row));
                    b1 = Unsafe.As<byte, TVector>(ref Unsafe.Add(ref table, place + row + width));
                }

                Two(ref destination, ref source, 0, ref before, a0, a1, b0, b1, reach, ref step, ref bad, ref badToo, ref test,
                    place, true);
                source = ref Unsafe.Add(ref source, 2 * width);
                if ((Unsafe.SizeOf<TMode>() & (PassMode.Stores | PassMode.Keeps)) != 0)
                    destination = ref Unsafe.Add(ref destination, 2 * width);
                // A pair can end one round and start the next, whose first tables a row has again.
                place += 2 * width;
                if (place >= round)
                    place -= round;
                total -= 2 * width;
            }

            // At most one vector, and the last, whose tables end a round. It starts before what is left where that is less
            // than a vector.
            total += 2 * width + 1;
            nuint last = total - width, end = round - width;
            if ((Unsafe.SizeOf<TTraits>() & (StepTraits.LooksBack | StepTraits.Carries)) != 0)
                beforeLast = Unsafe.As<byte, TVector>(ref Unsafe.Add(ref source, last - step.ReachAt(end, reach)));
            if (total > width)
            {
                if ((Unsafe.SizeOf<TTraits>() & StepTraits.Table) != 0)
                    a0 = Unsafe.As<byte, TVector>(ref Unsafe.Add(ref table, place));
                if ((Unsafe.SizeOf<TTraits>() & StepTraits.Second) != 0)
                    b0 = Unsafe.As<byte, TVector>(ref Unsafe.Add(ref table, place + row));
                if ((Unsafe.SizeOf<TTraits>() & StepTraits.LooksBack) != 0)
                    before = Behind(ref source, 0, place, reach, ref step);
                One(ref destination, ref source, 0, ref before, a0, b0, ref step, ref bad, ref test, place, true);
            }

            if ((Unsafe.SizeOf<TTraits>() & StepTraits.Table) != 0)
                a0 = Unsafe.As<byte, TVector>(ref Unsafe.Add(ref tables, end));
            if ((Unsafe.SizeOf<TTraits>() & StepTraits.Second) != 0)
                b0 = Unsafe.As<byte, TVector>(ref Unsafe.Add(ref tables, end + row));
            One(ref destination, ref source, last, ref beforeLast, a0, b0, ref step, ref badToo, ref tests, end, true);
            if ((Unsafe.SizeOf<TMode>() & PassMode.Gathers) != 0 &&
                !ops.IsZero(ops.Or(bad, badToo), (nuint)Unsafe.SizeOf<TVector>()))
                *outcome = 0;
        }

        /// <summary>
        /// Copies the vector a run starts with where the rounds or pairs do not start with it, and returns their first byte:
        /// where a long run has one side on vector boundaries, if the step can start there. A vector across a cache line
        /// costs two.
        /// </summary>
        /// <remarks>
        /// Stores cost x64 more. Arm64 aligns the array's side, the source of a write and the destination of a read, which is
        /// what checks as it copies: its data is at most 8 bytes off, and the other side's vectors then lie no worse than
        /// before. For 8,000 bytes from an array a Neoverse N2 took 0.76 to 1.00 of memcpy's time with aligned loads and up
        /// to 1.31 with aligned stores; an Apple M4 read 150 <c>decimal?</c> with aligned stores in 0.71 of the time of
        /// aligned loads.
        /// </remarks>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private protected static nuint Start(ref byte destination, ref byte source, nuint total, nuint round,
            ref byte tables, ref byte tests, ref TStep step, ref TVector before, ref TVector bad)
        {
            nuint width = (nuint)Unsafe.SizeOf<TVector>(),
                start = (Unsafe.SizeOf<TTraits>() & StepTraits.StartsLate) != 0 ? width : 0,
                least = round + (nuint)Aligned;
            // Carried lines take every long run (NinoMaskPass), not only those that need them for their boundary: in less
            // than 24 the one more costs what the stores across two lines do.
            if (Unsafe.SizeOf<TVector>() == Line && (Unsafe.SizeOf<TTraits>() & StepTraits.Carries) != 0)
                least = 24 * Line;
            // Joined rounds that start with a run of whole rounds end with it. Behind a first vector they need one more,
            // which in less than ten costs what the stores across two lines do.
            if ((Unsafe.SizeOf<TTraits>() & StepTraits.Joins) != 0)
                least = 10 * round;
            if (total >= least)
            {
                ref byte first = ref destination, other = ref source;
#if NET8_0_OR_GREATER
                if (AdvSimd.Arm64.IsSupported && (Unsafe.SizeOf<TMode>() & PassMode.Gathers) == 0)
                {
                    first = ref source;
                    other = ref destination;
                }
#endif
                nuint head = NinoUnsafe.BytesToAligned(ref first, width);
                if ((Unsafe.SizeOf<TTraits>() & StepTraits.Table) != 0 && !step.StartsAt(head))
                {
                    head = NinoUnsafe.BytesToAligned(ref other, width);
                    if (!step.StartsAt(head))
                        head = width;
                }

                start = (Unsafe.SizeOf<TTraits>() & StepTraits.StartsLate) != 0 ? head : head & (width - 1);
            }

            // Rounds that start with a vector under no flag start with the run where that is one.
            if ((Unsafe.SizeOf<TTraits>() & StepTraits.PlainFirst) != 0 && start == width && IsPlain(ref tables))
                start = 0;
            if (start == 0)
                return 0;
            TVector table = default, second = default, back = default;
            if ((Unsafe.SizeOf<TTraits>() & StepTraits.Table) != 0)
                table = Unsafe.As<byte, TVector>(ref tables);
            if ((Unsafe.SizeOf<TTraits>() & StepTraits.Second) != 0)
                second = Unsafe.As<byte, TVector>(ref Unsafe.Add(ref tables, Row(round)));
#if NET8_0_OR_GREATER
            var ops = default(TOps);
            if ((Unsafe.SizeOf<TTraits>() & StepTraits.Joins) != 0)
                back = ops.Join(Unsafe.As<byte, TVector>(ref source), default, default, default, default, 1);
            else if ((Unsafe.SizeOf<TTraits>() & StepTraits.StartsLate) != 0)
                back = ops.LoadBefore(ref source, 0, step.Reach, (nuint)Unsafe.SizeOf<TVector>());
            else if ((Unsafe.SizeOf<TTraits>() & StepTraits.LooksBack) != 0)
                back = Behind(ref source, 0, 0, step.Reach, ref step);
            if ((Unsafe.SizeOf<TTraits>() & StepTraits.Carries) != 0)
                before = ops.LoadBefore(ref source, start, (nuint)Unsafe.SizeOf<TVector>(),
                    (nuint)Unsafe.SizeOf<TVector>());
#endif
            One(ref destination, ref source, 0, ref back, table, second, ref step, ref bad, ref tests, 0, true);
            return start;
        }

        /// <summary>Bytes of a row of the tables for a <paramref name="round"/>, behind which a second one lies.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private protected static nuint Row(nuint round)
        {
            if ((Unsafe.SizeOf<TTraits>() & StepTraits.PlainFirst) != 0)
                return 2 * round;
            return round + 2 * (nuint)Unsafe.SizeOf<TVector>();
        }

        /// <summary>
        /// Whether a vector of 16 bytes is under no flag: its bytes, here, all name none, 0 in a table of flags and 0x80 in
        /// one of their places, where 0 is the place of one.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private protected static bool IsPlain(ref byte table)
        {
            ulong low = Unsafe.ReadUnaligned<ulong>(ref table), high = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref table, 8));
            return low == high && (low is 0 or 0x8080808080808080);
        }

        /// <summary>
        /// A run of <paramref name="size"/> bytes to twice as many: its first and its last <paramref name="size"/>, which
        /// may overlap, each in the low bytes of a vector. With <paramref name="pairs"/> one of up to twice that: its first
        /// two vectors and its last two.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private unsafe void CopyEnds(nuint size, bool pairs, ref byte destination, ref byte source, nuint total)
        {
            var ops = default(TOps);
            var step = Step;
            ref byte tests = ref NinoUnsafe.GetArrayDataReference(
                    (Unsafe.SizeOf<TMode>() & PassMode.Gathers) != 0 ? Tests : Tables),
                tables = ref (Unsafe.SizeOf<TTraits>() & StepTraits.Table) != 0
                    ? ref NinoUnsafe.GetArrayDataReference(Tables) : ref tests;
            nuint* outcome = Outcome(ref total);
            nuint last = total - size, end = (nuint)_round - size, row = (nuint)_round + 2 * (nuint)Unsafe.SizeOf<TVector>();
            // All loaded before the first is stored: Arm64 pairs them.
            TVector v0 = ops.LoadPart(ref source, 0, size), v1 = v0, v2 = v0;
            if (pairs)
            {
                v1 = ops.LoadPart(ref source, size, size);
                v2 = ops.LoadPart(ref source, last - size, size);
            }

            TVector v3 = ops.LoadPart(ref source, last, size), r0 = v0, r1 = v1, r2 = v2, r3 = v3;
            if ((Unsafe.SizeOf<TTraits>() & StepTraits.Table) != 0)
            {
                TVector before0 = v0, before1 = v0, before2 = v2, before3 = v2;
#if NET8_0_OR_GREATER
                if ((Unsafe.SizeOf<TTraits>() & (StepTraits.LooksBack | StepTraits.Carries)) != 0)
                {
                    nuint reach = step.Reach;
                    if ((Unsafe.SizeOf<TTraits>() & StepTraits.StartsLate) != 0 && reach < size)
                        before0 = ops.LoadBefore(ref source, 0, reach, size);
                    if (!pairs)
                    {
                        before3 = Before(ref source, last, step.ReachAt(end, reach), size);
                    }
                    else
                    {
                        before2 = Before(ref source, last - size, step.ReachAt(end - size, reach), size);
                        if ((Unsafe.SizeOf<TTraits>() & StepTraits.LooksBack) != 0)
                        {
                            before1 = ops.LoadPart(ref source, size - step.ReachAt(size, reach), size);
                            before3 = ops.LoadPart(ref source, last - step.ReachAt(end, reach), size);
                        }
                    }
                }
#endif
                r0 = Apply(v0, before0, ref tables, 0, row, ref step);
                if (pairs)
                {
                    r1 = Apply(v1, before1, ref tables, size, row, ref step);
                    r2 = Apply(v2, before2, ref tables, end - size, row, ref step);
                }

                r3 = Apply(v3, before3, ref tables, end, row, ref step);
            }

            if ((Unsafe.SizeOf<TMode>() & (PassMode.Stores | PassMode.Keeps)) != 0)
            {
                bool keeps = (Unsafe.SizeOf<TMode>() & PassMode.Keeps) != 0;
                ops.StorePart(keeps ? v0 : r0, ref destination, 0, size);
                if (pairs)
                {
                    ops.StorePart(keeps ? v1 : r1, ref destination, size, size);
                    ops.StorePart(keeps ? v2 : r2, ref destination, last - size, size);
                }

                ops.StorePart(keeps ? v3 : r3, ref destination, last, size);
            }

            if ((Unsafe.SizeOf<TMode>() & PassMode.Gathers) == 0)
                return;
            TVector bad = default, badToo = default;
            Gather(ref bad, r0, ref tests, 0, true);
            Gather(ref badToo, r3, ref tests, end, true);
            if (pairs)
            {
                Gather(ref bad, r1, ref tests, size, true);
                Gather(ref badToo, r2, ref tests, end - size, true);
            }

            if (!ops.IsZero(ops.Or(bad, badToo), size))
                *outcome = 0;
        }

        /// <summary>The step with the tables <paramref name="place"/> bytes into a round.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static TVector Apply(TVector value, TVector before, ref byte tables, nuint place, nuint row, ref TStep step) =>
            step.Apply(value, before, Unsafe.As<byte, TVector>(ref Unsafe.Add(ref tables, place)),
                (Unsafe.SizeOf<TTraits>() & StepTraits.Second) != 0
                    ? Unsafe.As<byte, TVector>(ref Unsafe.Add(ref tables, place + row)) : default,
                (Unsafe.SizeOf<TMode>() & PassMode.Compares) != 0, 0);
#if NET8_0_OR_GREATER

        /// <summary>The bytes <paramref name="reach"/> before those <paramref name="at"/> bytes into a run.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static TVector Before(ref byte source, nuint at, nuint reach, nuint size) =>
            at >= reach ? default(TOps).LoadPart(ref source, at - reach, size)
                : default(TOps).LoadBefore(ref source, at, reach, size);
#endif

        /// <summary>
        /// The vector <paramref name="at"/> bytes from <paramref name="source"/>: loaded, given to the step with its tables,
        /// and what the mode does with both. It is the next one's <paramref name="before"/> if the step carries that.
        /// <paramref name="end"/>: as the step takes it. <paramref name="loaded"/>: it is in <paramref name="value"/>.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private protected static void One(ref byte destination, ref byte source, nuint at, ref TVector before, TVector a,
            TVector b, ref TStep step, ref TVector bad, ref byte test, nuint place, bool tested, int end = 0,
            bool loaded = false, TVector value = default)
        {
            // Right before its use: x64 folds the load into it if there is no other. Only for some steps a round is ever
            // loaded before, and their traits say so while the JIT imports this: behind a test it folds away later the
            // load stayed an instruction of its own, four more a round of a check.
            if ((Unsafe.SizeOf<TTraits>() & (StepTraits.Joins | StepTraits.Carries | StepTraits.PlainFirst)) == 0 || !loaded)
                value = Unsafe.As<byte, TVector>(ref Unsafe.Add(ref source, at));
            TVector result = value;
            if ((Unsafe.SizeOf<TMode>() & PassMode.Keeps) != 0)
                Unsafe.As<byte, TVector>(ref Unsafe.Add(ref destination, at)) = value;
            if ((Unsafe.SizeOf<TTraits>() & StepTraits.Table) != 0)
                result = step.Apply(value, before, a, b, (Unsafe.SizeOf<TMode>() & PassMode.Compares) != 0, end);
            if ((Unsafe.SizeOf<TMode>() & PassMode.Stores) != 0)
                Unsafe.As<byte, TVector>(ref Unsafe.Add(ref destination, at)) = result;
            if ((Unsafe.SizeOf<TMode>() & PassMode.Gathers) != 0)
                Gather(ref bad, result, ref test, place, tested);
            if ((Unsafe.SizeOf<TTraits>() & StepTraits.Carries) != 0)
                before = value;
        }

        /// <summary>
        /// Two vectors, <paramref name="place"/> bytes into a round: both loaded before either is stored on Arm64, which
        /// pairs them (ldp, stp), or already in <paramref name="left"/> and <paramref name="right"/>
        /// (<paramref name="loaded"/>), as is what the step looks back at from each where rounds start with a vector under
        /// no flag. <paramref name="end"/>: <see cref="StepTraits.First"/> if the first starts the round,
        /// <see cref="StepTraits.Last"/> if the second ends it, that shifted right by one if the vector behind it does,
        /// where the step has that trait.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private protected static void Two(ref byte destination, ref byte source, nuint at, ref TVector before, TVector a0,
            TVector a1, TVector b0, TVector b1, nuint reach, ref TStep step, ref TVector bad0, ref TVector bad1,
            ref byte test, nuint place, bool tested, int end = 0, bool loaded = false, TVector left = default,
            TVector right = default, TVector behindLeft = default, TVector behindRight = default)
        {
            nuint width = (nuint)Unsafe.SizeOf<TVector>(), next = at + width;
#if NET8_0_OR_GREATER
            if (AdvSimd.Arm64.IsSupported)
            {
                if (!loaded)
                {
                    left = Unsafe.As<byte, TVector>(ref Unsafe.Add(ref source, at));
                    right = Unsafe.As<byte, TVector>(ref Unsafe.Add(ref source, next));
                }

                TVector beforeRight = (Unsafe.SizeOf<TTraits>() & StepTraits.Joins) != 0 ? before : left;
                if ((Unsafe.SizeOf<TTraits>() & StepTraits.PlainFirst) != 0)
                {
                    beforeRight = behindRight;
                    before = behindLeft;
                }
                else if ((Unsafe.SizeOf<TTraits>() & StepTraits.LooksBack) != 0)
                {
                    beforeRight = Behind(ref source, next, place + width, reach, ref step);
                    before = Behind(ref source, at, place, reach, ref step);
                }

                if ((Unsafe.SizeOf<TMode>() & PassMode.Keeps) != 0)
                {
                    Unsafe.As<byte, TVector>(ref Unsafe.Add(ref destination, at)) = left;
                    Unsafe.As<byte, TVector>(ref Unsafe.Add(ref destination, next)) = right;
                }

                TVector first = left, second = right;
                if ((Unsafe.SizeOf<TTraits>() & StepTraits.Table) != 0)
                {
                    first = step.Apply(left, before, a0, b0, (Unsafe.SizeOf<TMode>() & PassMode.Compares) != 0,
                        end & StepTraits.First);
                    if ((Unsafe.SizeOf<TTraits>() & StepTraits.OneFlag) != 0 && (end & StepTraits.Last) != 0)
                        beforeRight = first;
                    second = step.Apply(right, beforeRight, a1, b1, (Unsafe.SizeOf<TMode>() & PassMode.Compares) != 0,
                        end & StepTraits.Last);
                }

                if ((Unsafe.SizeOf<TMode>() & PassMode.Stores) != 0)
                {
                    Unsafe.As<byte, TVector>(ref Unsafe.Add(ref destination, at)) = first;
                    Unsafe.As<byte, TVector>(ref Unsafe.Add(ref destination, next)) = second;
                }

                if ((Unsafe.SizeOf<TMode>() & PassMode.Gathers) != 0)
                {
                    Gather(ref bad0, first, ref test, place, tested);
                    Gather(ref bad1, second, ref test, place + width, tested);
                }

                if ((Unsafe.SizeOf<TTraits>() & StepTraits.Carries) != 0)
                    before = right;
                if ((Unsafe.SizeOf<TTraits>() & StepTraits.OneFlag) != 0 && (end & (StepTraits.Last >> 1)) != 0)
                    before = second;
            }
            else
#endif
            {
                if ((Unsafe.SizeOf<TTraits>() & StepTraits.LooksBack) != 0 && (end & StepTraits.First) == 0)
                    before = Behind(ref source, at, place, reach, ref step);
                One(ref destination, ref source, at, ref before, a0, b0, ref step, ref bad0, ref test, place, tested,
                    end & StepTraits.First, loaded, left);
                if ((Unsafe.SizeOf<TTraits>() & StepTraits.LooksBack) != 0)
                    before = Behind(ref source, next, place + width, reach, ref step);
                One(ref destination, ref source, next, ref before, a1, b1, ref step, ref bad1, ref test, place + width, tested,
                    end & StepTraits.Last, loaded, right);
            }
        }

        /// <summary>
        /// Adds what a pass that checks gathers from a vector to <paramref name="bad"/>: the bits the tests
        /// <paramref name="place"/> bytes into a round name, or all if these come later (<paramref name="tested"/>).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Gather(ref TVector bad, TVector result, ref byte test, nuint place, bool tested)
        {
            var ops = default(TOps);
            if (tested)
                result = ops.And(result, Unsafe.As<byte, TVector>(ref Unsafe.Add(ref test, place)));
            bad = ops.Or(bad, result);
        }

        /// <summary>
        /// What the step looks back at from the vector <paramref name="at"/> bytes from <paramref name="source"/> and
        /// <paramref name="place"/> bytes into a round.
        /// </summary>
        // The address it is taken from never lies before the run, where the GC would not move it with the run: a step
        // that starts with it has a constant reach, which the sum folds; one a vector into it shares the difference, and
        // one whose rounds start with a vector under no flag, for which nothing is loaded, that from a vector on.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private protected static TVector Behind(ref byte source, nuint at, nuint place, nuint reach, ref TStep step)
        {
            reach = step.ReachAt(place, reach);
            if ((Unsafe.SizeOf<TTraits>() & StepTraits.PlainFirst) != 0)
                return Unsafe.As<byte, TVector>(ref Unsafe.Add(
                    ref Unsafe.Add(ref source, (nuint)Unsafe.SizeOf<TVector>() - reach), at - (nuint)Unsafe.SizeOf<TVector>()));
            return (Unsafe.SizeOf<TTraits>() & StepTraits.StartsLate) != 0
                ? Unsafe.As<byte, TVector>(ref Unsafe.Add(ref Unsafe.Subtract(ref source, reach), at))
                : Unsafe.As<byte, TVector>(ref Unsafe.Add(ref source, at - reach));
        }
    }
}
