#if NET8_0_OR_GREATER
using System.Runtime.CompilerServices;
using Nino.Core.CompilerServices;

namespace Nino.Core.Internal
{
    /// <summary>
    /// What a run's stored vectors have in common, one accumulator for each vector of a group: a check ORs or compares
    /// them once behind the loop, and no group waits for another vector's.
    /// </summary>
    internal struct NinoSeen<TVector> where TVector : struct
    {
        public TVector A, B, C, D;
    }

    /// <summary>
    /// A few values moved at once, the bytes of one of them <see cref="From"/> apart at the source and
    /// <see cref="To"/> at the destination: loads at fixed offsets from the first value, whole vectors stored from it on.
    /// </summary>
    internal interface INinoGroup<TVector> where TVector : struct
    {
        /// <summary>The values of a group. This and the two strides are JIT-time constants.</summary>
        int Values { get; }

        /// <summary>Bytes from one value to the next at the source.</summary>
        int From { get; }

        /// <summary>Bytes from one value to the next at the destination.</summary>
        int To { get; }

        /// <summary>
        /// Moves the group that starts <paramref name="skip"/> values (a constant) after <paramref name="source"/>. Every
        /// load comes before the first store, so that one that two vectors draw on is one instruction.
        /// </summary>
        void Move(ref byte source, ref byte destination, int skip, ref NinoSeen<TVector> seen);
    }

    /// <summary>
    /// Two groups a round, for one that stores a vector or two: the loop's own instructions are paid once for both.
    /// </summary>
    [method: MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal readonly struct NinoTwoGroups<TGroup, TVector>(TGroup group) : INinoGroup<TVector>
        where TGroup : struct, INinoGroup<TVector>
        where TVector : struct
    {
        private readonly TGroup _group = group;

        public int Values
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => 2 * _group.Values;
        }

        public int From
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => _group.From;
        }

        public int To
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => _group.To;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Move(ref byte source, ref byte destination, int skip, ref NinoSeen<TVector> seen)
        {
            // The same two references for both: the JIT would keep those of the second group in registers of their own.
            _group.Move(ref source, ref destination, skip, ref seen);
            _group.Move(ref source, ref destination, skip + _group.Values, ref seen);
        }
    }

    /// <summary>What becomes of a vector once its bytes are in their places.</summary>
    internal interface INinoStore<TSelf, TVector>
        where TSelf : struct, INinoStore<TSelf, TVector>
        where TVector : struct
    {
        /// <summary>Whether anything is stored (a constant): else the destination stays where it is.</summary>
        static abstract bool Stores { get; }

        /// <summary>The store, with what it needs of the <paramref name="signed"/> fields' constants.</summary>
        static abstract TSelf Create(NinoSignedMasks<TVector>[] signed);

        /// <summary>
        /// Stores <paramref name="value"/>, vector <paramref name="vector"/> of its group (a constant, 0 to 3), at
        /// <paramref name="offset"/>, and adds to <paramref name="seen"/> what the check behind the loop needs of it.
        /// </summary>
        void Store(TVector value, int vector, ref byte destination, nuint offset, ref TVector seen);

        /// <summary>Whether what the run's groups of <paramref name="vectors"/> vectors held is valid.</summary>
        static abstract bool Valid(in NinoSeen<TVector> seen, NinoSignedMasks<TVector>[] signed, int vectors);
    }

    /// <summary>Where a run goes on after its groups: the first value none of them moved, if there is one, and how many
    /// they were to move and did not.</summary>
    internal readonly ref struct NinoGroupEnd
    {
        public readonly ref byte Source, Destination;
        public readonly int Left;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NinoGroupEnd(ref byte source, ref byte destination, int left)
        {
            Source = ref source;
            Destination = ref destination;
            Left = left;
        }
    }

    /// <summary>The loop over a run of values moved by groups, whatever a group makes of its bytes.</summary>
    internal static class NinoGroupPass
    {
        /// <summary>
        /// The bytes written from which the groups of a run start on a boundary (<see cref="PastBoundary"/>). A store
        /// across two cache lines costs about a cycle, the way to the boundary as much as twenty of them or one
        /// mispredicted branch: (int, long) writes at another address each call took, unaligned and aligned, 31 and 40
        /// cycles for 32 values, 51 and 60 for 64, 72 and 77 for 100, 133 and 128 for 200 (Apple M4).
        /// </summary>
        internal const int AlignedRun = 1024;

        /// <summary>
        /// Moves the values up to the end of the group that starts at <paramref name="last"/>, 0 or more: whole groups from
        /// the first value on while more than one is ahead, then that last one, which may move values a second time, the
        /// same bytes. With <paramref name="leavesRest"/> (a constant) as many whole groups as there are, and no other: the
        /// caller moves the values left. A store may reach into the next value, which is moved after it.
        /// </summary>
        // The last group always moves, wherever the ones before it ended: whether they reached the end is a branch that
        // runs of changing lengths mispredict (eight reads of one to eight 29-byte blocks, 354 cycles with it, 301
        // without). A group beside the loop has store instructions of its own, and those cost a run into memory outside
        // the first cache over a hundred cycles (200 such blocks into a new array, 7,170 and 5,940 cycles of eight reads):
        // so a run of that length goes back into the loop for its last group, and an aligned one, which makes one round
        // and goes on from the last value whose stores start on a boundary, for its first (Apple M4). Rounds are counted,
        // and a place is used after them only while values are left: a reference one past an array belongs to the object
        // behind it (audit-core).
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static NinoGroupEnd Run<TGroup, TVector>(TGroup group, ref byte source, ref byte destination, int last,
            ref NinoSeen<TVector> seen, bool leavesRest = false)
            where TGroup : struct, INinoGroup<TVector>
            where TVector : struct
        {
            // One value a group leaves none.
            leavesRest |= group.Values == 1;
            ref byte lastSource = ref source, lastDestination = ref destination;
            int left = 0;
            if (leavesRest || last != 0)
            {
                lastSource = ref Unsafe.Add(ref source, (nint)last * group.From);
                lastDestination = ref Unsafe.Add(ref destination, (nint)last * group.To);
                bool aligns = Aligns(group.Values, group.To, Unsafe.SizeOf<TVector>()) && last >= AlignedRun / group.To;
                int rounds = aligns ? 1 : Rounds(last, group.Values, leavesRest);
                while (true)
                {
                    do
                    {
                        group.Move(ref source, ref destination, 0, ref seen);
                        source = ref Unsafe.Add(ref source, (nint)group.Values * group.From);
                        destination = ref Unsafe.Add(ref destination, (nint)group.Values * group.To);
                    } while (--rounds != 0);

                    // The first half folds where no group is ever aligned.
                    if (Aligns(group.Values, group.To, Unsafe.SizeOf<TVector>()) && aligns)
                    {
                        aligns = false;
                        int back = PastBoundary(ref destination, group.To, Unsafe.SizeOf<TVector>());
                        source = ref Unsafe.Subtract(ref source, (nint)back * group.From);
                        destination = ref Unsafe.Subtract(ref destination, (nint)back * group.To);
                        left = back - group.Values;
                        rounds = Rounds(last + left, group.Values, leavesRest);
                        continue;
                    }

                    // A new array this large is memory nobody has written. A check writes nothing.
                    if (leavesRest || group.To == 0 || last < NinoUnsafe.MinUninitializedArrayBytes / group.To)
                        break;
                    if (last == Moved)
                        return new(ref source, ref destination, 0);
                    source = ref lastSource;
                    destination = ref lastDestination;
                    rounds = 1;
                    last = Moved;
                }
            }

            if (leavesRest)
                return new(ref source, ref destination, (int)((uint)(last + left) % (uint)group.Values));
            group.Move(ref lastSource, ref lastDestination, 0, ref seen);
            return new(ref Unsafe.Add(ref lastSource, (nint)group.Values * group.From),
                ref Unsafe.Add(ref lastDestination, (nint)group.Values * group.To), 0);
        }

        /// <summary>In place of the last group's first value once the loop has moved that group: more than an array
        /// has.</summary>
        private const int Moved = int.MaxValue;

        /// <summary>The groups of <paramref name="values"/> that start before the value <paramref name="last"/>, with
        /// <paramref name="upTo"/> also one that starts there.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int Rounds(int last, int values, bool upTo) =>
            (int)((uint)(last + (upTo ? values : values - 1)) / (uint)values);

        /// <summary>
        /// Moves one to two groups of values: the first one, and the one that starts at <paramref name="last"/> and ends
        /// the run. Without a loop to set up, two to four <see cref="System.DateTimeOffset"/> are read a cycle and a half
        /// faster than by <see cref="Run"/> (Apple M4).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Ends<TGroup, TVector>(TGroup group, ref byte source, ref byte destination, int last,
            ref NinoSeen<TVector> seen)
            where TGroup : struct, INinoGroup<TVector>
            where TVector : struct
        {
            group.Move(ref source, ref destination, 0, ref seen);
            if (last != 0)
                group.Move(ref Unsafe.Add(ref source, (nint)last * group.From),
                    ref Unsafe.Add(ref destination, (nint)last * group.To), 0, ref seen);
        }

        /// <summary>
        /// Whether groups of <paramref name="values"/> values, <paramref name="to"/> bytes each, start on a boundary of
        /// <paramref name="width"/> bytes once one of them does, and only some values do.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool Aligns(int values, int to, int width) => values * to % width == 0 && to % width != 0;

        /// <summary>
        /// The values of <paramref name="to"/> bytes from the last one before <paramref name="at"/> whose stores start on
        /// a boundary of <paramref name="width"/> bytes, or as near to one as values reach. Searched for, not solved from
        /// the address: the branches are predicted, where every load and store of the groups after it would wait for the
        /// solution (110 (int, long) writes at one address: 61 cycles searched for, 79 solved; at another one each call
        /// 83 and 82).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe int PastBoundary(ref byte at, int to, int width)
        {
            // In units of the stride's and the boundary's greatest common divisor, the boundaries are a power of two
            // apart, and each value back brings the address its odd stride nearer to one, or past it to the next.
            int unit = (to | width) & -(to | width), odd = to / unit;
            uint mask = (uint)(width / unit) - 1;
            int values = 0;
            for (uint past = (uint)((nuint)Unsafe.AsPointer(ref at) / (uint)unit) & mask; past != 0;
                 past = (past - (uint)odd) & mask)
                values++;
            return values;
        }
    }
}
#endif
