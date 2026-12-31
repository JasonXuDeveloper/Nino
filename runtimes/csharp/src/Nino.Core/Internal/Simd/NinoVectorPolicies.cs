using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Nino.Core.Internal
{
    /// <summary>
    /// What <see cref="NinoVectorPass"/> does with each vector on its way: a small struct, so its calls are inlined and
    /// its constants fold. A step knows bytes and tables, never the elements or the collection behind them; it is
    /// written once for every width over <see cref="INinoVectors{TVector}"/>. What the loops around it load and keep for it
    /// is in its <see cref="StepTraits"/>.
    /// </summary>
    // The vector is the step's type parameter, not the method's: .NET 8's JIT inlines no method that calls a generic one
    // of an interface, so every vector went through a call and the stack there.
    internal interface IVectorStep<TVector, TTraits>
        where TVector : struct
        where TTraits : struct, IStepTraits
    {
        /// <summary>
        /// How far the step looks back from a round's first vector, or the run's: 16 bytes at most, or a whole vector.
        /// </summary>
        nuint Reach { get; }

        /// <summary>
        /// The same from the vector <paramref name="at"/> bytes into it, for the step's <see cref="Reach"/>, which a loop
        /// has in a register: a constant, or that.
        /// </summary>
        nuint ReachAt(nuint at, nuint reach);

        /// <summary>
        /// Whether rounds can start <paramref name="at"/> bytes into the run, up to a vector: whether the tables have that
        /// phase, and the step looks back no further.
        /// </summary>
        bool StartsAt(nuint at);

        /// <summary>Bytes from the tables' start to those of a round <paramref name="at"/> bytes into the run.</summary>
        nuint Phase(nuint at);

        /// <summary>
        /// The bytes to store for <paramref name="value"/>, or those of its bytes the step clears
        /// (<paramref name="taken"/>, <see cref="PassMode.Compares"/>). <paramref name="before"/>: the vector the step looks
        /// back at, any bytes where that lies before the run. <paramref name="end"/>: <see cref="StepTraits.First"/> or
        /// <see cref="StepTraits.Last"/> where the step has that trait and the vector is that one of its round.
        /// </summary>
        TVector Apply(TVector value, TVector before, TVector table, TVector second, bool taken, int end);
    }

    /// <summary>
    /// What a step takes beside the vector itself. As with <see cref="PassMode"/> a traits struct has as many bytes as
    /// these bits say (an empty one has 1).
    /// </summary>
    // Sizes, not properties of the step: the JIT folds a size while it reads the loop, but knows what a property returns
    // only when it has inlined it, and by then it has read both sides of the branch behind it and inlines all their calls.
    // The first use of a pass took three times as long.
    internal static class StepTraits
    {
        /// <summary>A table.</summary>
        public const int Table = 2;

        /// <summary>And a second one, a row of tables behind the first.</summary>
        public const int Second = 4;

        /// <summary>A vector that starts some bytes before this one, loaded for each.</summary>
        public const int LooksBack = 8;

        /// <summary>The whole vector before this one, which a loop keeps in a register.</summary>
        public const int Carries = 16;

        /// <summary>
        /// The run's first vector needs bytes from before the run for that, whatever they hold: rounds start behind it.
        /// </summary>
        public const int StartsLate = 32;

        /// <summary>
        /// A round's last vector needs nothing of itself, only of the one before it: one lookup serves it. Shifted right
        /// it says nothing: for a pair with more of its round behind it.
        /// </summary>
        public const int Last = 64;

        /// <summary>
        /// A round's first vector needs nothing of the one before it, as every round starts with an element. With one
        /// table its own is in a second row.
        /// </summary>
        public const int First = 128;

        /// <summary>
        /// And that last vector is all under one flag, which what the step makes of the vector before has in a 32-bit lane
        /// of its own, 0 or 1: the loops give the step that as the one before. For steps whose result is stored.
        /// </summary>
        public const int OneFlag = 256;

        /// <summary>That lane, 2 or 3, times this.</summary>
        public const int Lane = 512;

        /// <summary>
        /// The flags of a whole round, which the step looks up in one vector (<see cref="INinoVectors{TVector}.Join"/>): the
        /// round is loaded first, and what is left of a run takes a whole one once more.
        /// </summary>
        public const int Joins = 2048;

        /// <summary>
        /// Rounds start with a vector under no flag, one whose bytes in the first table name none, wherever that is in an
        /// element: it takes its second table alone (<see cref="First"/>), and nothing is loaded for it from before it.
        /// What lies in front of the first round and behind the last goes a vector at a time. A row of tables is two
        /// rounds long. For steps that look back, in 16-byte vectors, whose result is stored.
        /// </summary>
        public const int PlainFirst = 4096;

        /// <summary>And a round's third vector is under none either: elements of two vectors, in a round of four.</summary>
        public const int PlainThird = 8192;
    }

    /// <summary>Traits of <see cref="StepTraits"/>.</summary>
    internal interface IStepTraits
    {
    }

    /// <summary>Nothing but the vector.</summary>
    internal readonly struct NoTable : IStepTraits
    {
    }

    [StructLayout(LayoutKind.Sequential, Size = StepTraits.Table)]
    internal readonly struct OneTable : IStepTraits
    {
    }

    [StructLayout(LayoutKind.Sequential, Size = StepTraits.Table | StepTraits.Joins)]
    internal readonly struct OneTableJoined : IStepTraits
    {
    }

    [StructLayout(LayoutKind.Sequential, Size = StepTraits.Table | StepTraits.Second)]
    internal readonly struct TwoTables : IStepTraits
    {
    }

    [StructLayout(LayoutKind.Sequential, Size = StepTraits.Table | StepTraits.LooksBack)]
    internal readonly struct OneTableBehind : IStepTraits
    {
    }

    [StructLayout(LayoutKind.Sequential,
        Size = StepTraits.Table | StepTraits.Second | StepTraits.LooksBack | StepTraits.StartsLate)]
    internal readonly struct TwoTablesBehind : IStepTraits
    {
    }

    [StructLayout(LayoutKind.Sequential, Size = StepTraits.Table | StepTraits.Second | StepTraits.LooksBack |
        StepTraits.StartsLate | StepTraits.First | StepTraits.PlainFirst)]
    internal readonly struct TwoTablesBehindPlainFirst : IStepTraits
    {
    }

    [StructLayout(LayoutKind.Sequential, Size = StepTraits.Table | StepTraits.Second | StepTraits.LooksBack |
        StepTraits.StartsLate | StepTraits.First | StepTraits.PlainFirst | StepTraits.PlainThird)]
    internal readonly struct TwoTablesBehindPlainThird : IStepTraits
    {
    }

    [StructLayout(LayoutKind.Sequential, Size = StepTraits.Table | StepTraits.Carries)]
    internal readonly struct OneTableCarried : IStepTraits
    {
    }

    [StructLayout(LayoutKind.Sequential, Size = StepTraits.Table | StepTraits.Second | StepTraits.Carries)]
    internal readonly struct TwoTablesCarried : IStepTraits
    {
    }

    [StructLayout(LayoutKind.Sequential,
        Size = StepTraits.Table | StepTraits.Carries | StepTraits.First | StepTraits.Last)]
    internal readonly struct OneTableCarriedEnds : IStepTraits
    {
    }

    /// <summary>Of a <c>decimal?</c>, and of what ends with one.</summary>
    [StructLayout(LayoutKind.Sequential, Size = StepTraits.Table | StepTraits.Carries | StepTraits.First |
        StepTraits.Last | StepTraits.OneFlag | 2 * StepTraits.Lane)]
    internal readonly struct OneTableCarriedLane2 : IStepTraits
    {
    }

    /// <summary>Of a <c>Guid?</c>.</summary>
    [StructLayout(LayoutKind.Sequential, Size = StepTraits.Table | StepTraits.Carries | StepTraits.First |
        StepTraits.Last | StepTraits.OneFlag | 3 * StepTraits.Lane)]
    internal readonly struct OneTableCarriedLane3 : IStepTraits
    {
    }

    [StructLayout(LayoutKind.Sequential,
        Size = StepTraits.Table | StepTraits.Second | StepTraits.Carries | StepTraits.First | StepTraits.Last)]
    internal readonly struct TwoTablesCarriedEnds : IStepTraits
    {
    }

    /// <summary>A vector as it is: a copy, or a check of bits alone.</summary>
    internal readonly struct Plain<TVector> : IVectorStep<TVector, NoTable> where TVector : struct
    {
        public nuint Reach => 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public nuint ReachAt(nuint at, nuint reach) => 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool StartsAt(nuint at) => true;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public nuint Phase(nuint at) => 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public TVector Apply(TVector value, TVector before, TVector table, TVector second, bool taken, int end) => value;
    }

    /// <summary>
    /// What becomes of a vector and of what the step makes of it. A mode is a struct of as many bytes as these bits say.
    /// </summary>
    internal static class PassMode
    {
        /// <summary>What the step makes of a vector is stored.</summary>
        public const int Stores = 1;

        /// <summary>The vector is stored as it was read.</summary>
        public const int Keeps = 2;

        /// <summary>
        /// What the step makes of it is gathered: the run is valid if none of the bits the pass tests is set in it.
        /// </summary>
        public const int Gathers = 4;

        /// <summary>What the step takes from the vector is gathered instead: for steps that clear bytes by their flags.</summary>
        public const int Compares = 8;
    }

    /// <summary>A mode of <see cref="PassMode"/>.</summary>
    internal interface IPassMode
    {
    }

    /// <summary>A copy of what the step makes of the run.</summary>
    [StructLayout(LayoutKind.Sequential, Size = PassMode.Stores)]
    internal readonly struct Changed : IPassMode
    {
    }

    /// <summary>A check of what the step makes of the run.</summary>
    [StructLayout(LayoutKind.Sequential, Size = PassMode.Gathers)]
    internal readonly struct Checked : IPassMode
    {
    }

    /// <summary>The same, and a copy of the run.</summary>
    [StructLayout(LayoutKind.Sequential, Size = PassMode.Keeps | PassMode.Gathers)]
    internal readonly struct CheckedCopy : IPassMode
    {
    }

    /// <summary>A copy of what the step makes of the run, checked.</summary>
    [StructLayout(LayoutKind.Sequential, Size = PassMode.Stores | PassMode.Gathers)]
    internal readonly struct CheckedChange : IPassMode
    {
    }

    /// <summary>A check that the step changes nothing.</summary>
    [StructLayout(LayoutKind.Sequential, Size = PassMode.Gathers | PassMode.Compares)]
    internal readonly struct Compared : IPassMode
    {
    }

    /// <summary>The same, and a copy of the run.</summary>
    [StructLayout(LayoutKind.Sequential, Size = PassMode.Keeps | PassMode.Gathers | PassMode.Compares)]
    internal readonly struct ComparedCopy : IPassMode
    {
    }

    /// <summary>
    /// The vectors of a round whose tables stay in registers: a struct of as many bytes as these bits say. Those a round
    /// does not have take nothing of what the JIT inlines into one method at most; past that the helpers stay calls, and
    /// every vector goes through the stack.
    /// </summary>
    internal static class PassRound
    {
        /// <summary>Their number.</summary>
        public const int Vectors = 7;

        /// <summary>All of them take the tables of the first: elements that tile a vector.</summary>
        public const int Same = 8;
    }

    /// <summary>A round of <see cref="PassRound"/>.</summary>
    internal interface IPassRound
    {
    }

    [StructLayout(LayoutKind.Sequential, Size = PassRound.Same | NinoRound.OfSame)]
    internal readonly struct SameRound : IPassRound
    {
    }

    [StructLayout(LayoutKind.Sequential, Size = 3)]
    internal readonly struct Round3 : IPassRound
    {
    }

    [StructLayout(LayoutKind.Sequential, Size = 4)]
    internal readonly struct Round4 : IPassRound
    {
    }

    [StructLayout(LayoutKind.Sequential, Size = 5)]
    internal readonly struct Round5 : IPassRound
    {
    }

    [StructLayout(LayoutKind.Sequential, Size = 6)]
    internal readonly struct Round6 : IPassRound
    {
    }

    [StructLayout(LayoutKind.Sequential, Size = 7)]
    internal readonly struct Round7 : IPassRound
    {
    }

    /// <summary>
    /// The round of elements in vectors: whole ones in whole vectors, after which the tables repeat. Three vectors or more,
    /// so that the loop around them costs little.
    /// </summary>
    internal readonly struct NinoRound
    {
        /// <summary>The vectors of a round that all take the same tables.</summary>
        internal const int OfSame = 4;

        private const int Least = 3;

        /// <summary>Bytes of a vector, and of a round.</summary>
        public readonly int Width, Bytes;

        /// <summary>
        /// The bytes of a row of tables, which repeat past the round: a run starts up to a vector into it, and a pair of
        /// vectors may lie across its end.
        /// </summary>
        public readonly int Row;

        /// <summary>Whether every vector takes the same tables.</summary>
        public readonly bool Same;

        /// <summary>
        /// Whether the elements repeat soon enough for tables of more than their bytes: longer ones leave no room in the
        /// first cache for the run.
        /// </summary>
        public readonly bool IsShort;

        public NinoRound(int length, int width)
        {
            int period = Period(length, width);
            Width = width;
            Same = period == width;
            IsShort = period <= 4096;
            while (Bytes < (Same ? OfSame : Least) * width)
                Bytes += period;
            Row = Bytes + 2 * width;
        }

        /// <summary>A row of the bytes of one <paramref name="element"/> over and over, null for none.</summary>
        public byte[] Repeat(byte[] element)
        {
            if (element == null)
                return null;
            var row = new byte[Row];
            for (int at = 0; at < row.Length; at++)
                row[at] = element[at % element.Length];
            return row;
        }

        /// <summary>
        /// The first multiple of <paramref name="length"/> that is one of <paramref name="power"/>, a power of 2, too.
        /// </summary>
        internal static int Period(int length, int power) => length * (power / Math.Min(length & -length, power));
    }

    /// <summary>What a pass is made for: it has the step, the tables and the round for vectors of each width.</summary>
    internal interface IPassShape
    {
        /// <summary>The pass, or null where no step serves the shape.</summary>
        NinoVectorPass Create<TVector, TOps>()
            where TVector : struct
            where TOps : struct, INinoVectors<TVector>;
    }
}
