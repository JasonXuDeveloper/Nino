using System.Runtime.CompilerServices;
#if NET8_0_OR_GREATER
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
#endif
using Nino.Core.CompilerServices;

namespace Nino.Core.Internal
{
    /// <summary>
    /// The way over a run of bytes a whole vector at a time that copies it, changes it on the way (padding cleared, values
    /// cleared where their flag is 0), checks it, or does two of these at once: the mode (<see cref="PassMode"/>). What it
    /// makes of a vector is the step (<see cref="IVectorStep{TVector,TTraits}"/>) with its tables, which repeat every
    /// round: whole elements in whole vectors, so that each vector of a round has the same ones every time.
    /// </summary>
    internal abstract class NinoVectorPass
    {
        /// <summary>The bytes from which a run takes this pass.</summary>
        public readonly int Least;

        /// <summary>Whether a vector takes one table and nothing else.</summary>
        public readonly bool TakesOneTable;

        /// <summary>The step's tables: the first row's are those of a run from its start on.</summary>
        internal readonly byte[] Tables;

        // Up to four of its vectors, which need no loop.
        private readonly nuint _mostOfFew;

        /// <summary>Bytes of a cache line.</summary>
        internal const int Line = 64;

        private protected NinoVectorPass(int width, int least, bool takesOneTable, byte[] tables)
        {
            _mostOfFew = 4 * (nuint)width;
            Least = least;
            TakesOneTable = takesOneTable;
            Tables = tables;
        }

        /// <summary>
        /// Copies <paramref name="total"/> bytes, whole elements and <see cref="Least"/> or more. A run may be copied over
        /// itself where the step gives the same bytes again for bytes it has already changed: each load comes before the
        /// store over it. A pass that checks is called by <see cref="TryCopy"/> and <see cref="Valid"/>.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Copy(ref byte destination, ref byte source, nuint total) =>
            Run(ref destination, ref source, total, total);

        /// <summary>
        /// The same for a pass that checks: whether the run is valid, which is known when all of it has been copied.
        /// </summary>
        // The outcome comes back in the run's size, whose address the pass gets in its place: one more argument would go
        // over the stack on Windows, and the writes' last call would be no jump there. The pass writes it only for a run
        // that is not valid: the test below reads what is stored here, not a store that waits for the run's last vector.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public unsafe bool TryCopy(ref byte destination, ref byte source, nuint total)
        {
            nuint outcome = total;
            Run(ref destination, ref source, total, (nuint)(&outcome));
            return outcome != 0;
        }

        /// <summary>Whether a run is valid, for a pass that checks and stores nothing.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Valid(ref byte source, nuint total) => TryCopy(ref source, ref source, total);

        // The caller chooses between the three, so that none costs a second call, and each compiles by itself: the first
        // use of a pass waits for the one its run takes, not for all.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void Run(ref byte destination, ref byte source, nuint total, nuint argument)
        {
            if (total <= 2 * (nuint)Narrowest)
                CopyShort(ref destination, ref source, argument);
            else if (total <= _mostOfFew)
                CopyFew(ref destination, ref source, argument);
            else
                CopyMany(ref destination, ref source, argument);
        }

        /// <summary>Bytes of the shortest vectors a pass takes.</summary>
#if NET8_0_OR_GREATER
        internal const int Narrowest = 16;
#else
        internal static int Narrowest => System.Numerics.Vector<byte>.Count;
#endif

        /// <summary>
        /// A run of two of these at most: a method of its own, for it needs few of the registers that the loops do and a
        /// method saves for its caller (xmm6 to xmm15 on Windows).
        /// </summary>
        internal abstract void CopyShort(ref byte destination, ref byte source, nuint total);

        /// <summary>A longer run of four of the pass's vectors at most.</summary>
        internal abstract void CopyFew(ref byte destination, ref byte source, nuint total);

        /// <summary>A longer run.</summary>
        internal abstract void CopyMany(ref byte destination, ref byte source, nuint total);

        /// <summary>
        /// The bytes more than a round from which a run has its rounds on vector boundaries: fewer save less than finding
        /// one costs, 2 to 4 % of 512 to 768 bytes on an Apple M4. x64 pays more for a store across two lines, one in
        /// every 64 bytes whatever the vectors.
        /// </summary>
        internal static int Aligned
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
#if NET8_0_OR_GREATER
                if (AdvSimd.IsSupported)
                    return 1024;
#endif
                return 256;
            }
        }

        /// <summary>Bytes of the widest vectors a pass takes, 0 where there are none or they are slower than words.</summary>
        internal static int Widest
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
#if NET8_0_OR_GREATER
                return NinoSimd.Prefer512 ? Vector512<byte>.Count
                    : Vector256.IsHardwareAccelerated ? Vector256<byte>.Count
                    : Vector128.IsHardwareAccelerated ? Vector128<byte>.Count : 0;
#else
                return NinoUnsafe.VectorMasks ? System.Numerics.Vector<byte>.Count : 0;
#endif
            }
        }

        /// <summary>
        /// The pass of <paramref name="shape"/> in vectors of <paramref name="widest"/> bytes; null for 0.
        /// </summary>
        internal static NinoVectorPass Create<TShape>(TShape shape, int widest) where TShape : struct, IPassShape
        {
            if (widest == 0)
                return null;
#if NET8_0_OR_GREATER
            if (widest == Vector512<byte>.Count && NinoSimd.Compiles512)
                return shape.Create<Vector512<byte>, NinoVectors512>();
            if (widest == Vector256<byte>.Count && NinoSimd.Compiles256)
                return shape.Create<Vector256<byte>, NinoVectors256>();
            return shape.Create<Vector128<byte>, NinoVectors128>();
#else
            return shape.Create<System.Numerics.Vector<byte>, NinoVectors>();
#endif
        }

        /// <summary>
        /// The pass of <paramref name="step"/>, whose <paramref name="tables"/> have <see cref="NinoRound.Row"/> bytes to a
        /// row. <paramref name="tests"/>, a row for a pass that checks: the bits that are 0 in what it gathers from a valid
        /// run. It takes runs from <paramref name="least"/> bytes on, by default from one vector of the narrowest it has.
        /// </summary>
        internal static NinoVectorPass Create<TStep, TTraits, TMode, TVector, TOps>(TStep step, byte[] tables, byte[] tests,
            NinoRound round, int least = 0)
            where TStep : struct, IVectorStep<TVector, TTraits>
            where TTraits : struct, IStepTraits
            where TMode : struct, IPassMode
            where TVector : struct
            where TOps : struct, INinoVectors<TVector> =>
            Create<TStep, TTraits, TMode, TVector, TOps, TStep, TTraits>(step, tables, tests, round, step, tables, least);

        /// <summary>
        /// The same with <paramref name="few"/> and its <paramref name="tablesOfFew"/>, for the same round, for the runs of
        /// up to four vectors or less than a round.
        /// </summary>
        internal static NinoVectorPass Create<TStep, TTraits, TMode, TVector, TOps, TFew, TFewTraits>(TStep step,
            byte[] tables, byte[] tests, NinoRound round, TFew few, byte[] tablesOfFew, int least = 0)
            where TStep : struct, IVectorStep<TVector, TTraits>
            where TTraits : struct, IStepTraits
            where TMode : struct, IPassMode
            where TVector : struct
            where TOps : struct, INinoVectors<TVector>
            where TFew : struct, IVectorStep<TVector, TFewTraits>
            where TFewTraits : struct, IStepTraits
        {
            if (least == 0)
                least = Narrowest;
            return round.Same
                ? new NinoRoundPass<TStep, TTraits, TMode, SameRound, TVector, TOps, TFew, TFewTraits>(step, tables, tests,
                    round.Bytes, few, tablesOfFew, least)
                : CreateRounds<TStep, TTraits, TMode, TVector, TOps, TFew, TFewTraits>(step, tables, tests, round.Bytes, few,
                    tablesOfFew, least);
        }

        // Apart: compiling this loads all of these classes.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static NinoPairPass<TFew, TFewTraits, TMode, TVector, TOps>
            CreateRounds<TStep, TTraits, TMode, TVector, TOps, TFew, TFewTraits>(TStep step, byte[] tables, byte[] tests,
                int round, TFew few, byte[] tablesOfFew, int least)
            where TStep : struct, IVectorStep<TVector, TTraits>
            where TTraits : struct, IStepTraits
            where TMode : struct, IPassMode
            where TVector : struct
            where TOps : struct, INinoVectors<TVector>
            where TFew : struct, IVectorStep<TVector, TFewTraits>
            where TFewTraits : struct, IStepTraits
        {
            // Registers for the tables of a round and for what each of its places gathers: not for both in a long one.
            bool gathers = (Unsafe.SizeOf<TMode>() & PassMode.Gathers) != 0,
                fits = !gathers || (Unsafe.SizeOf<TTraits>() & StepTraits.Table) == 0;
            return (round / Unsafe.SizeOf<TVector>()) switch
            {
                3 => new NinoRoundPass<TStep, TTraits, TMode, Round3, TVector, TOps, TFew, TFewTraits>(step, tables, tests,
                    round, few, tablesOfFew, least),
                4 => new NinoRoundPass<TStep, TTraits, TMode, Round4, TVector, TOps, TFew, TFewTraits>(step, tables, tests,
                    round, few, tablesOfFew, least),
                5 when fits => new NinoRoundPass<TStep, TTraits, TMode, Round5, TVector, TOps, TFew, TFewTraits>(step, tables,
                    tests, round, few, tablesOfFew, least),
                6 when fits => new NinoRoundPass<TStep, TTraits, TMode, Round6, TVector, TOps, TFew, TFewTraits>(step, tables,
                    tests, round, few, tablesOfFew, least),
                7 when fits && (Unsafe.SizeOf<TTraits>() & StepTraits.Second) == 0 =>
                    new NinoRoundPass<TStep, TTraits, TMode, Round7, TVector, TOps, TFew, TFewTraits>(step, tables, tests,
                        round, few, tablesOfFew, least),
                _ => new NinoPairPass<TFew, TFewTraits, TMode, TVector, TOps>(few, tablesOfFew, tests, round, least),
            };
        }
    }
}
