#if NET8_0_OR_GREATER
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace Nino.Core.Internal
{
    // The lane plan; the plan's static fields stay in NinoBlockPlan.cs, in initialization order.
    internal static partial class NinoBlockPlan<T, TFormatter> where TFormatter : struct, INinoFormatter<T>
    {
        /// <summary>
        /// Values moved a group at a time in the direction of <typeparamref name="TDirection"/> by the vectors of this CPU
        /// (<see cref="LanePlan{TDirection, TVector, TRun}"/>): 64 bytes with AVX-512 for the blocks it has a plan for, else
        /// 32 with AVX2, else 16; a run too short for those, by the values one 64-byte vector holds or the fewest that make
        /// a group of 16-byte ones.
        /// </summary>
        internal static class LanePlan<TDirection> where TDirection : struct, INinoDirection
        {
            /// <summary>The values a group of 32-byte vectors, or of 16-byte ones without AVX2, and its vectors (1 to 4); 0
            /// where values are not moved that way.</summary>
            public static readonly int Group = Avx2.IsSupported ? LanePlan<TDirection, Vector256<byte>, NinoMany>.Group
                    : NinoLanes.IsSupported ? LanePlan<TDirection, Vector128<byte>, NinoMany>.Group : 0,
                Vectors = Avx2.IsSupported ? LanePlan<TDirection, Vector256<byte>, NinoMany>.Vectors
                    : NinoLanes.IsSupported ? LanePlan<TDirection, Vector128<byte>, NinoMany>.Vectors : 0;

            /// <summary>The fewest values its groups move (<see cref="int.MaxValue"/> for none), and the fewest that the
            /// smallest groups do, which leave one value to its words.</summary>
            public static readonly int Least = Group == 0 ? int.MaxValue
                    : Avx2.IsSupported ? LanePlan<TDirection, Vector256<byte>, NinoMany>.Least
                    : LanePlan<TDirection, Vector128<byte>, NinoMany>.Least,
                FewLeast = !NinoLanes.IsSupported ? int.MaxValue
                    : Math.Max(typeof(TDirection) == typeof(NinoWrites) && WritesWords ? 2 : 1,
                        LanePlan<TDirection, Vector128<byte>, NinoFew>.Least);

            /// <summary>The same for groups of 64-byte vectors.</summary>
            // Reads that 32-byte vectors make without a shuffle: only long ones, and where 64-byte vectors cost no clock.
            public static readonly int WideLeast = !Avx512F.IsSupported ? int.MaxValue
                    : typeof(TDirection) != typeof(NinoReads) || !LanePlan<TDirection, Vector256<byte>, NinoMany>.IsApart
                        ? LanePlan<TDirection, Vector512<byte>, NinoMany>.Least
                    : Avx512Vbmi.IsSupported && NinoSimd.Prefer512
                        ? Math.Max(64, LanePlan<TDirection, Vector512<byte>, NinoMany>.Least)
                    : int.MaxValue,
                WideFewLeast =
                    Avx512Vbmi.IsSupported ? LanePlan<TDirection, Vector512<byte>, NinoFew>.Least : int.MaxValue;

            // Fields: the JIT folds a test of one, not a comparison of a count with int.MaxValue.

            /// <summary>Whether 64-byte vectors move a long run.</summary>
            public static readonly bool HasWide = WideLeast != int.MaxValue;

            /// <summary>Whether the smallest groups, of 64-byte or of 16-byte vectors, move values too few for the others:
            /// fewer still are moved one at a time.</summary>
            public static readonly bool HasWideFew = WideFewLeast < Math.Min(Least, WideLeast),
                HasFew = FewLeast < Math.Min(Least, WideLeast);

            /// <summary>Whether a value beside the groups is moved by the vectors of the smallest group, not by its
            /// fields.</summary>
            public static readonly bool HasOne = NinoLanes.IsSupported &&
                                                 LanePlan<TDirection, Vector128<byte>, NinoFew>.MovesOne;

            /// <summary>Whether one to four values are written one at a time, before any group is asked for: those that
            /// are one signed lane.</summary>
            // In this class, though it only repeats SignedLane, so that asking it initializes the class: a method the JIT
            // compiles before that keeps a call and a load for each of the class's fields, for good.
            public static readonly bool FewAlone = typeof(TDirection) == typeof(NinoWrites) && SignedLane != null;
        }

        /// <summary>
        /// The groups of <see cref="LanePlan{TDirection}"/> in vectors of <typeparamref name="TVector"/>: each is made of
        /// 16-byte lanes, each the bytes of at most two 16-byte windows of the source shuffled within the lane (vpshufb
        /// issues twice a cycle on Zen 3 and Intel since Ice Lake, where cross-lane permutes issue once), or of one 64-byte
        /// lane (<see cref="NinoLanes.Wide"/>). The windows are at fixed offsets from the group's first value, so a load can
        /// start before it or reach past it.
        /// </summary>
        internal static class LanePlan<TDirection, TVector, TRun>
            where TDirection : struct, INinoDirection
            where TVector : struct
            where TRun : struct, INinoRun
        {
            /// <summary>Where in the first value the vectors start.</summary>
            public static int Phase
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => typeof(TRun) == typeof(NinoPhase8) ? 8 : 0;
            }

            // Before the constants read from it (static fields initialize in order).
            private static readonly NinoLanes Plan = Solve();

            /// <summary>The values a group, and its vectors (1 to 4).</summary>
            public static readonly int Group = Plan?.Group ?? 0, Vectors = Plan?.Vectors ?? 0;

            /// <summary>Whether each value has vectors of its own (<see cref="NinoLanes.IsApart"/>).</summary>
            public static readonly bool IsApart = Plan is { IsApart: true };

            /// <summary>Whether a round moves two groups (<see cref="NinoTwoGroups{TGroup, TVector}"/>): of one load and one
            /// store each, in a long run.</summary>
            public static readonly bool Twice = Plan is { Width: 32, Vectors: 1 } ||
                typeof(TRun) == typeof(NinoMany) && Plan is { Width: 64, Vectors: 1 } && Plan.Windows[2] == NinoLanes.None;

            /// <summary>The values a round.</summary>
            public static readonly int Round = Twice ? 2 * Group : Group;

            /// <summary>The first value a group may start at: its windows start inside the source.</summary>
            public static readonly int Start = Plan?.Start ?? 0;

            /// <summary>
            /// The values from the last one a round may start at to the end of a run: its loads and its stores reach
            /// over that many, those after its own <see cref="Round"/> to be moved one at a time.
            /// </summary>
            public static readonly int Reach = Plan == null ? 0
                : Round - Group + Math.Max(Values(Plan.End, From),
                    Values(Phase + Plan.Stores[Vectors - 1] + Unsafe.SizeOf<TVector>(), To));

            /// <summary>
            /// Whether values no whole group takes are moved alone, in place of one more group that steps back and stores
            /// some of them twice: where values are moved alone anyway, each by as many stores as it has in a group.
            /// </summary>
            // The plan of one value itself: LanePlan<TDirection> may be initializing, from this class.
            public static readonly bool LeavesRest = typeof(TRun) == typeof(NinoMany) && !Twice && Reach > Round &&
                LanePlan<TDirection, Vector128<byte>, NinoFew>.MovesOne &&
                Group * LanePlan<TDirection, Vector128<byte>, NinoFew>.Vectors <= Vectors;

            /// <summary>
            /// The fewest values groups move: one group where it reaches over no other value, or shuffles none. Values beside
            /// the groups are moved alone, so a run of little more than one 16-byte group does; 32-byte ones were only
            /// measured from three groups on, and those of several 64-byte vectors from two.
            /// </summary>
            public static readonly int Least = Plan == null ? int.MaxValue
                : Plan.Width == 64 ? Math.Max(Vectors == 1 ? 0 : 2 * Group, Reach)
                : Start == 0 && Reach == Round || IsApart || typeof(TRun) == typeof(NinoFew) ? Reach
                : Start + Math.Max(Plan.Width == 16 ? Group + 5 : 3 * Group + 2, Reach);

            // 64-byte vectors: whether their masks name 32-bit words, and what the second ones do (NinoLanes).
            private static readonly bool Words = Plan is { Words: true }, Pads = Plan is { Pads: true },
                Third = Plan is { Width: 64 } && Plan.Windows[1] != NinoLanes.None;

            // Arm64 and 64-byte vectors: where the windows every lookup takes one or two of start (NinoLanes.Shared).
            private static readonly int G0 = Shared(0), G1 = Shared(1), G2 = Shared(2), G3 = Shared(3);

            private static int Shared(int index) => Plan?.Shared?[index] ?? NinoLanes.None;

            // Where the vectors after the first are stored, from the group's first value.
            private static readonly int O1 = Plan?.Stores[1] ?? 0, O2 = Plan?.Stores[2] ?? 0, O3 = Plan?.Stores[3] ?? 0;

            // What becomes of each vector's load where it has one: NinoLanes.Shuffled, Cleared or Whole.
            private static readonly int K0 = Kind(0), K1 = Kind(1), K2 = Kind(2), K3 = Kind(3);

            private static int Kind(int vector) => Plan?.Moves[vector] ?? NinoLanes.Shuffled;

            // Where the lanes of each vector's first and second load start, from the group's first value;
            // NinoLanes.None for a second load not taken.
            private static readonly int W0 = Get(0), W1 = Get(1), W2 = Get(2), W3 = Get(3), W4 = Get(4), W5 = Get(5),
                W6 = Get(6), W7 = Get(7), W8 = Get(8), W9 = Get(9), W10 = Get(10), W11 = Get(11), W12 = Get(12),
                W13 = Get(13), W14 = Get(14), W15 = Get(15);

            // The masks of each vector's first and second load (Arm64 and 64-byte vectors: of both, in the first). Fields,
            // of which the JIT makes constants: elements of an array were two loads more, one after the other, in every run.
            private static readonly TVector[] Masks = Plan?.Masks<TVector>() ?? new TVector[8];

            private static readonly TVector A0 = Masks[0], B0 = Masks[1], A1 = Masks[2], B1 = Masks[3], A2 = Masks[4],
                B2 = Masks[5], A3 = Masks[6], B3 = Masks[7];

            /// <summary>What each vector's lanes add to and may hold where the values have signed fields.</summary>
            public static readonly NinoSignedMasks<TVector>[] Signed = SignedMasks();

            private static NinoSignedMasks<TVector>[] SignedMasks()
            {
                if (Plan == null || typeof(TDirection) == typeof(NinoWrites) || Check != NinoReadCheck.Fused)
                    return null;
                var masks = new NinoSignedMasks<TVector>[4];
                for (int vector = 0; vector < masks.Length; vector++)
                    masks[vector] = NinoSignedMasks<TVector>.Of(Description.SignedFields, Plan.Stores[vector],
                        Unsafe.SizeOf<T>());
                return masks;
            }

            /// <summary>
            /// Whether the groups check the bools of the blocks they read (<see cref="Bools"/>), in place of a strided
            /// pass before them: they OR the vectors they store.
            /// </summary>
            private static readonly bool Checks = typeof(TDirection) == typeof(NinoReads) && Bools != null;

            /// <summary>Whether a group is one value, moved within its own bytes, with nothing in it to check.</summary>
            public static readonly bool MovesOne = Group == 1 && Reach == 1 && !Checks;

            // For each vector of a group that checks, 0xFE at the bools of the values in it.
            private static readonly TVector BoolsA = BoolMask(0), BoolsB = BoolMask(1), BoolsC = BoolMask(2), BoolsD = BoolMask(3);

            private static TVector BoolMask(int vector) => Checks && vector < Vectors
                ? MemoryMarshal.Read<TVector>(Plan.Bools(vector, Bools, Size))
                : default;

            private static int Get(int index) => Plan == null ? 0 : Plan.Windows[index];

            private static int From => typeof(TDirection) == typeof(NinoWrites) ? Unsafe.SizeOf<T>() : Size;

            private static int To => typeof(TDirection) == typeof(NinoWrites) ? Size : Unsafe.SizeOf<T>();

            // The values that many bytes reach over.
            private static int Values(int bytes, int stride) => (bytes + stride - 1) / stride;

            private static NinoLanes Solve()
            {
                if (Map == null || IsMemory || Size > Unsafe.SizeOf<T>())
                    return null;
                bool writes = typeof(TDirection) == typeof(NinoWrites);
                // Signed fields are widened within 16-byte lanes, and have their exact scalar reader for a few values.
                bool plain = writes || Check != NinoReadCheck.Fused;
                if (typeof(TVector) == typeof(Vector512<byte>))
                    return plain ? NinoLanes.Wide(Bytes, writes, typeof(TRun) == typeof(NinoFew), Phase) : null;
                bool tables = AdvSimd.Arm64.IsSupported && typeof(TVector) == typeof(Vector128<byte>);
                if (typeof(TRun) == typeof(NinoFew))
                {
                    var few = plain && (Shuffles || NinoLanes.IsSupported && Size >= 16 && Unsafe.SizeOf<T>() <= 32)
                        ? NinoLanes.Few(Bytes, writes, tables)
                        : null;
                    return few == null && writes && tables ? NinoLanes.Closed(Bytes) : few;
                }

                // Partial groups where nothing else moves several values at a time: without AVX-512 VBMI, and with it for
                // values its 64-byte vectors do not take (more than 16 bytes in memory: 1,000 values of 24 bytes, 15-byte
                // blocks, took 1.7 us written one at a time on an AVX-512 Xeon, 0.43 us in groups).
                var plan = NinoLanes.Solve(Unsafe.SizeOf<TVector>(), Bytes, writes, tables,
                    !Avx512Vbmi.IsSupported || LanePlan<TDirection, Vector512<byte>, NinoMany>.Group == 0);
                // One value by one shuffle is what Few chooses where that costs least.
                return plan is { Group: 1 } && Shuffles ? null : plan;
            }

            /// <summary>
            /// A vector stored as it is, and ORed into what its place in the groups has held where they check bools.
            /// </summary>
            internal readonly struct Copied<TOps> : INinoStore<Copied<TOps>, TVector> where TOps : struct, INinoVectors<TVector>
            {
                public static bool Stores => true;

                public static Copied<TOps> Create(NinoSignedMasks<TVector>[] signed) => default;

                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                public void Store(TVector value, int vector, ref byte destination, nuint offset, ref TVector seen)
                {
                    default(TOps).Store(value, ref destination, offset);
                    if (Checks)
                        seen = default(TOps).Or(seen, value);
                }

                /// <summary>Whether every value the groups moved is valid: no bool but 0 and 1.</summary>
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                public static bool Valid(in NinoSeen<TVector> seen, NinoSignedMasks<TVector>[] signed, int vectors)
                {
                    if (!Checks)
                        return true;
                    var ops = default(TOps);
                    var bad = ops.And(seen.A, BoolsA);
                    if (Vectors > 1)
                        bad = ops.Or(bad, ops.And(seen.B, BoolsB));
                    if (Vectors > 2)
                        bad = ops.Or(bad, ops.And(seen.C, BoolsC));
                    if (Vectors > 3)
                        bad = ops.Or(bad, ops.And(seen.D, BoolsD));
                    return ops.IsZero(bad, (nuint)Unsafe.SizeOf<TVector>());
                }
            }

            /// <summary>
            /// One group, moved: its vectors gathered, then stored as <typeparamref name="TStore"/> does. The masks are
            /// fields, which the loop around it keeps in registers.
            /// </summary>
            internal readonly struct Mover<TStore, TOps> : INinoGroup<TVector>
                where TStore : struct, INinoStore<TStore, TVector>
                where TOps : struct, INinoVectors<TVector>
            {
                private readonly TVector _a0, _b0, _a1, _b1, _a2, _b2, _a3, _b3;
                private readonly TStore _store;

                // Inlined: a call would leave the masks on the stack.
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                public Mover(TStore store)
                {
                    _a0 = A0;
                    _b0 = B0;
                    _a1 = A1;
                    _b1 = B1;
                    _a2 = A2;
                    _b2 = B2;
                    _a3 = A3;
                    _b3 = B3;
                    _store = store;
                }

                public int Values
                {
                    [MethodImpl(MethodImplOptions.AggressiveInlining)]
                    get => Group;
                }

                public int From
                {
                    [MethodImpl(MethodImplOptions.AggressiveInlining)]
                    get => typeof(TDirection) == typeof(NinoWrites) ? Unsafe.SizeOf<T>() : Size;
                }

                public int To
                {
                    [MethodImpl(MethodImplOptions.AggressiveInlining)]
                    get => !TStore.Stores ? 0 : typeof(TDirection) == typeof(NinoWrites) ? Size : Unsafe.SizeOf<T>();
                }

                // Each condition reads its field, not a local: the JIT then leaves the code behind it out before it
                // counts what it has inlined.
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                public void Move(ref byte source, ref byte destination, int skip, ref NinoSeen<TVector> seen)
                {
                    int from = skip * From, to = skip * To;
                    TVector v0, v1, v2, v3;
                    if ((AdvSimd.Arm64.IsSupported || typeof(TVector) == typeof(Vector512<byte>)) && G0 != NinoLanes.None)
                    {
                        // The group's windows once each, before any lookup: Arm64's JIT then gives them consecutive
                        // registers, and each lookup takes two of them as they are (loaded for each lookup, the loads it
                        // repeats take register copies).
                        var w0 = default(TOps).Load(ref source, (nuint)(from + G0));
                        var w1 = G1 != NinoLanes.None ? default(TOps).Load(ref source, (nuint)(from + G1)) : default;
                        var w2 = G2 != NinoLanes.None ? default(TOps).Load(ref source, (nuint)(from + G2)) : default;
                        var w3 = G3 != NinoLanes.None ? default(TOps).Load(ref source, (nuint)(from + G3)) : default;
                        v0 = Lookup(W0, W2, w0, w1, w2, w3, _a0, _b0, K0);
                        v1 = Vectors > 1 ? Lookup(W4, W6, w0, w1, w2, w3, _a1, _b1, K1) : default;
                        v2 = Vectors > 2 ? Lookup(W8, W10, w0, w1, w2, w3, _a2, _b2, K2) : default;
                        v3 = Vectors > 3 ? Lookup(W12, W14, w0, w1, w2, w3, _a3, _b3, K3) : default;
                    }
                    else
                    {
                        v0 = NinoLanes.Gather<TVector, TOps>(ref source, from, W0, W1, W2, W3, _a0, _b0, K0);
                        v1 = Vectors > 1 ? NinoLanes.Gather<TVector, TOps>(ref source, from, W4, W5, W6, W7, _a1, _b1, K1) : default;
                        v2 = Vectors > 2 ? NinoLanes.Gather<TVector, TOps>(ref source, from, W8, W9, W10, W11, _a2, _b2, K2) : default;
                        v3 = Vectors > 3 ? NinoLanes.Gather<TVector, TOps>(ref source, from, W12, W13, W14, W15, _a3, _b3, K3) : default;
                    }

                    _store.Store(v0, 0, ref destination, (nuint)to, ref seen.A);
                    if (Vectors > 1)
                        _store.Store(v1, 1, ref destination, (nuint)(to + O1), ref seen.B);
                    if (Vectors > 2)
                        _store.Store(v2, 2, ref destination, (nuint)(to + O2), ref seen.C);
                    if (Vectors > 3)
                        _store.Store(v3, 3, ref destination, (nuint)(to + O3), ref seen.D);
                }

                /// <summary>A vector of a group whose windows are shared: a lookup in its one, or its two consecutive
                /// ones.</summary>
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                private static TVector Lookup(int first, int second, TVector w0, TVector w1, TVector w2, TVector w3, TVector a,
                    TVector b, int move)
                {
                    if (typeof(TVector) == typeof(Vector512<byte>))
                        return Permuted(second, first == G0 ? w0 : first == G1 ? w1 : first == G2 ? w2 : w3,
                            first == G0 ? w1 : first == G1 ? w2 : w3, w2, a, b);
                    var ops = default(TOps);
                    if (second == NinoLanes.None)
                        return NinoLanes.Apply<TVector, TOps>(first == G0 ? w0 : first == G1 ? w1 : first == G2 ? w2 : w3, a,
                            move);
                    return first == G0 ? ops.ShuffleTwo(w0, w1, a)
                        : first == G1 ? ops.ShuffleTwo(w1, w2, a)
                        : ops.ShuffleTwo(w2, w3, a);
                }

                /// <summary>
                /// A 64-byte vector: a permute of the load at <paramref name="low"/>, and with a <paramref name="second"/>
                /// one of it and <paramref name="next"/>; then the bytes of a <paramref name="third"/> put in, or its
                /// padding cleared, by <paramref name="b"/>.
                /// </summary>
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                private static TVector Permuted(int second, TVector low, TVector next, TVector third, TVector a, TVector b)
                {
                    var found = second == NinoLanes.None
                        ? NinoVectors512.Permute(Of(low), Of(a), Words)
                        : NinoVectors512.PermuteTwo(Of(low), Of(next), Of(a), Words);
                    if (Third)
                        found = NinoVectors512.PermuteTwo(found, Of(third), Of(b), words: true);
                    else if (Pads)
                        found &= Of(b);
                    return Unsafe.BitCast<Vector512<byte>, TVector>(found);

                    static Vector512<byte> Of(TVector vector) => Unsafe.BitCast<TVector, Vector512<byte>>(vector);
                }
            }
        }
    }
}
#endif
