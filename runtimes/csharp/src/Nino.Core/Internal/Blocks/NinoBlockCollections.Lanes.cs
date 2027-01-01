#if NET8_0_OR_GREATER
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace Nino.Core.Internal
{
    // Groups of values moved by vectors of every width, as LanePlan describes.
    internal static partial class NinoBlockCollections
    {
        /// <summary>
        /// Reads a run of values with signed fields by vectors, or only checks it, as <typeparamref name="TMode"/> says:
        /// false, for the exact scalar reader to take the whole run, where a field is out of the range they know, and
        /// where they do not pay, as for a single value.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryMoveSigned<T, TFormatter, TMode>(ref byte source, ref T first, int count)
            where TFormatter : struct, INinoFormatter<T>
            where TMode : struct
        {
            if (!NinoBlockPlan<T, TFormatter>.SignedLanes)
                return false;
            ref byte target = ref Unsafe.As<T, byte>(ref first);
            if (NinoBlockPlan<T, TFormatter>.SignedLane != null)
                return count >= 2 && NinoBlockPlan<T, TFormatter>.SignedLane.Read<TMode>(ref source, ref target, count);
            // Single values are read alone, but ask the plan first, which initializes its class: LanePlan.FewAlone says why.
            if (NinoBlockPlan<T, TFormatter>.ReadSize <= 0 || NinoBlockPlan<T, TFormatter>.LanePlan<NinoReads>.Group == 0 ||
                count < 2 || count < NinoBlockPlan<T, TFormatter>.LanePlan<NinoReads>.Least)
                return false;
            if (typeof(TMode) != typeof(NinoUncheckedCopy) && NinoBlockPlan<T, TFormatter>.Bools != null)
                CheckBools<T, TFormatter>(ref source, count);
            return Avx2.IsSupported
                ? Lanes<T, TFormatter, NinoReads, NinoSignedStore<TMode, Vector256<byte>, NinoVectors256>,
                    Vector256<byte>, NinoVectors256, NinoMany>(ref source, ref target, count)
                : Lanes<T, TFormatter, NinoReads, NinoSignedStore<TMode, Vector128<byte>, NinoVectors128>,
                    Vector128<byte>, NinoVectors128, NinoMany>(ref source, ref target, count);
        }

        /// <summary>
        /// Moves a run of values without signed fields by the widest of this CPU's vectors that have groups for it, its
        /// bools checked as it goes: false, nothing moved, where it is too short for any. Writes move what the groups do
        /// not by the values' map with <paramref name="mapped"/>, not through their formatter.
        /// </summary>
        // Constants and calls only, and no other helper: this is inlined into every method that moves a collection, and
        // the JIT takes all it inlines there from one budget, on .NET 8 with the IL of the branches it drops. With two
        // helpers more, Writer.Flush was left a call in the methods that write a value.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryLanes<T, TFormatter, TDirection>(ref byte source, ref byte destination, int count,
            bool mapped = false)
            where TFormatter : struct, INinoFormatter<T>
            where TDirection : struct, INinoDirection
        {
            if (Avx512F.IsSupported && NinoBlockPlan<T, TFormatter>.LanePlan<TDirection>.HasWide &&
                count >= NinoBlockPlan<T, TFormatter>.LanePlan<TDirection>.WideLeast)
            {
                WideLanes<T, TFormatter, TDirection>(ref source, ref destination, count, mapped);
                return true;
            }

            if (NinoBlockPlan<T, TFormatter>.LanePlan<TDirection>.Group != 0 &&
                count >= NinoBlockPlan<T, TFormatter>.LanePlan<TDirection>.Least)
            {
                if (Avx2.IsSupported)
                    Lanes<T, TFormatter, TDirection,
                        NinoBlockPlan<T, TFormatter>.LanePlan<TDirection, Vector256<byte>, NinoMany>.Copied<NinoVectors256>,
                        Vector256<byte>, NinoVectors256, NinoMany>(ref source, ref destination, count, mapped);
                else
                    Lanes<T, TFormatter, TDirection,
                        NinoBlockPlan<T, TFormatter>.LanePlan<TDirection, Vector128<byte>, NinoMany>.Copied<NinoVectors128>,
                        Vector128<byte>, NinoVectors128, NinoMany>(ref source, ref destination, count, mapped);
                return true;
            }

            if (Avx512Vbmi.IsSupported && NinoBlockPlan<T, TFormatter>.LanePlan<TDirection>.HasWideFew &&
                count >= NinoBlockPlan<T, TFormatter>.LanePlan<TDirection>.WideFewLeast)
            {
                Lanes<T, TFormatter, TDirection,
                    NinoBlockPlan<T, TFormatter>.LanePlan<TDirection, Vector512<byte>, NinoFew>.Copied<NinoVectors512>,
                    Vector512<byte>, NinoVectors512, NinoFew>(ref source, ref destination, count, mapped);
                return true;
            }

            if (!NinoBlockPlan<T, TFormatter>.LanePlan<TDirection>.HasFew ||
                count < NinoBlockPlan<T, TFormatter>.LanePlan<TDirection>.FewLeast)
                return false;
            Lanes<T, TFormatter, TDirection,
                NinoBlockPlan<T, TFormatter>.LanePlan<TDirection, Vector128<byte>, NinoFew>.Copied<NinoVectors128>,
                Vector128<byte>, NinoVectors128, NinoFew>(ref source, ref destination, count, mapped);
            return true;
        }

        /// <summary>
        /// A long run by 64-byte vectors. Arrays are only 8-byte aligned, so 16-byte values start on a 64-byte boundary in
        /// half of them and 8 bytes past one in the other half, where stores from a value on would each straddle two cache
        /// lines (1,000 12-byte blocks into a list of 16-byte values on an AVX-512 Xeon: 260 to 275 ns, 175 to 180
        /// aligned): there the vectors of a read start 8 bytes into the first value.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static unsafe bool WideLanes<T, TFormatter, TDirection>(ref byte source, ref byte destination, int count,
            bool mapped)
            where TFormatter : struct, INinoFormatter<T>
            where TDirection : struct, INinoDirection
        {
            if (NinoBlockPlan<T, TFormatter>.LanePlan<TDirection, Vector512<byte>, NinoPhase8>.Group != 0 &&
                count >= NinoBlockPlan<T, TFormatter>.LanePlan<TDirection, Vector512<byte>, NinoPhase8>.Least &&
                (nuint)Unsafe.AsPointer(ref destination) % 16 == 8)
                return Lanes<T, TFormatter, TDirection,
                    NinoBlockPlan<T, TFormatter>.LanePlan<TDirection, Vector512<byte>, NinoPhase8>.Copied<NinoVectors512>,
                    Vector512<byte>, NinoVectors512, NinoPhase8>(ref source, ref destination, count, mapped);
            return Lanes<T, TFormatter, TDirection,
                NinoBlockPlan<T, TFormatter>.LanePlan<TDirection, Vector512<byte>, NinoMany>.Copied<NinoVectors512>,
                Vector512<byte>, NinoVectors512, NinoMany>(ref source, ref destination, count, mapped);
        }

        /// <summary>
        /// Moves values a group at a time as
        /// <see cref="NinoBlockPlan{T, TFormatter}.LanePlan{TDirection, TVector, TRun}"/> describes, from their memory to
        /// their blocks (<see cref="NinoWrites"/>) or back, each vector stored as <typeparamref name="TStore"/> does, for
        /// a run of its <see cref="NinoBlockPlan{T, TFormatter}.LanePlan{TDirection, TVector, TRun}.Least"/> values or
        /// more: all of it, so that its caller keeps nothing across the call. A bool that is neither 0 nor 1 throws; false,
        /// part of the run stored, where a signed field is out of the range the lanes know. Not inlined, so its dynamic PGO
        /// profile is that of long runs only: compiled inside <see cref="WriteAll{T, TFormatter}"/> after short ones, a loop
        /// of 64-byte vectors took 3.5 times as long (1,000 12-byte blocks: 577 ns instead of 160).
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static bool Lanes<T, TFormatter, TDirection, TStore, TVector, TOps, TRun>(ref byte source,
            ref byte destination, int count, bool mapped = false)
            where TFormatter : struct, INinoFormatter<T>
            where TDirection : struct, INinoDirection
            where TStore : struct, INinoStore<TStore, TVector>
            where TVector : struct
            where TOps : struct, INinoVectors<TVector>
            where TRun : struct, INinoRun
        {
#if NET10_0_OR_GREATER
            // Asked here, out of line, for the few values that have them. IsDynamicCodeSupported, part of PrefixVectors,
            // again: a constant to NativeAOT, which then leaves them out.
            if (typeof(TDirection) == typeof(NinoWrites) && typeof(TRun) == typeof(NinoMany) &&
                typeof(TVector) == typeof(Vector128<byte>) && AdvSimd.Arm64.IsSupported &&
                NinoBlockPlan<T, TFormatter>.PrefixVectors && RuntimeFeature.IsDynamicCodeSupported &&
                count >= NinoWireVectors<T, TFormatter>.Least)
                return NinoWireVectors<T, TFormatter>.Write(ref source, ref destination, count);
#endif
            int size = NinoBlockPlan<T, TFormatter>.Size;
            int from = typeof(TDirection) == typeof(NinoWrites) ? Unsafe.SizeOf<T>() : size;
            int to = !TStore.Stores ? 0 : typeof(TDirection) == typeof(NinoWrites) ? size : Unsafe.SizeOf<T>();
            // The values whose windows would start before the source; before the masks are loaded, as their reads may be
            // calls.
            if (NinoBlockPlan<T, TFormatter>.LanePlan<TDirection, TVector, TRun>.Start > 0)
            {
                MoveEach<T, TFormatter, TDirection>(ref source, ref destination,
                    NinoBlockPlan<T, TFormatter>.LanePlan<TDirection, TVector, TRun>.Start, from, to, mapped);
                source = ref Unsafe.Add(ref source, NinoBlockPlan<T, TFormatter>.LanePlan<TDirection, TVector, TRun>.Start * from);
                destination = ref Unsafe.Add(ref destination,
                    NinoBlockPlan<T, TFormatter>.LanePlan<TDirection, TVector, TRun>.Start * to);
            }

            // Vectors from inside the first value on: it is moved whole before them, and each group's last one writes the
            // first bytes of the next group's.
            if (NinoBlockPlan<T, TFormatter>.LanePlan<TDirection, TVector, TRun>.Phase > 0)
            {
                Move<T, TFormatter, TDirection>(ref source, ref destination);
                destination = ref Unsafe.Add(ref destination,
                    NinoBlockPlan<T, TFormatter>.LanePlan<TDirection, TVector, TRun>.Phase);
            }

            int last = count - NinoBlockPlan<T, TFormatter>.LanePlan<TDirection, TVector, TRun>.Start -
                       NinoBlockPlan<T, TFormatter>.LanePlan<TDirection, TVector, TRun>.Reach;
            var signed = NinoBlockPlan<T, TFormatter>.LanePlan<TDirection, TVector, TRun>.Signed;
            NinoSeen<TVector> seen = default;
            var group = new NinoBlockPlan<T, TFormatter>.LanePlan<TDirection, TVector, TRun>.Mover<TStore, TOps>(
                TStore.Create(signed));
            var end = NinoBlockPlan<T, TFormatter>.LanePlan<TDirection, TVector, TRun>.Twice
                ? NinoGroupPass.Run(
                    new NinoTwoGroups<NinoBlockPlan<T, TFormatter>.LanePlan<TDirection, TVector, TRun>.Mover<TStore, TOps>,
                        TVector>(group), ref source, ref destination, last, ref seen)
                : NinoGroupPass.Run(group, ref source, ref destination, last, ref seen,
                    NinoBlockPlan<T, TFormatter>.LanePlan<TDirection, TVector, TRun>.LeavesRest);
            // Before the values after the groups: no accumulator lives across a call.
            if (!TStore.Valid(seen, signed, NinoBlockPlan<T, TFormatter>.LanePlan<TDirection, TVector, TRun>.Vectors))
            {
                // The check again, for the exception that names the bad bool.
                if (NinoBlockPlan<T, TFormatter>.Check == NinoReadCheck.Separate)
                    CheckBools<T, TFormatter>(ref source,
                        count - NinoBlockPlan<T, TFormatter>.LanePlan<TDirection, TVector, TRun>.Start);
                return false;
            }

            ref byte next = ref end.Source, target = ref end.Destination;
            if (NinoBlockPlan<T, TFormatter>.LanePlan<TDirection, TVector, TRun>.LeavesRest)
                for (int left = end.Left; left != 0; left--)
                {
                    Move<T, TFormatter, TDirection>(ref next, ref target);
                    next = ref Unsafe.Add(ref next, from);
                    target = ref Unsafe.Add(ref target, to);
                }

            // What the last round only reaches over. The test folds, so that no value is moved here for nothing.
            if (NinoBlockPlan<T, TFormatter>.LanePlan<TDirection, TVector, TRun>.Reach >
                NinoBlockPlan<T, TFormatter>.LanePlan<TDirection, TVector, TRun>.Round)
                MoveEach<T, TFormatter, TDirection>(ref next, ref Unsafe.Subtract(ref target,
                        NinoBlockPlan<T, TFormatter>.LanePlan<TDirection, TVector, TRun>.Phase),
                    NinoBlockPlan<T, TFormatter>.LanePlan<TDirection, TVector, TRun>.Reach -
                    NinoBlockPlan<T, TFormatter>.LanePlan<TDirection, TVector, TRun>.Round, from, to, mapped);
            return true;
        }

        /// <summary><paramref name="count"/> values (a constant) moved alone, their bytes <paramref name="from"/> and
        /// <paramref name="to"/> apart; writes by vectors, by words or by their map with <paramref name="mapped"/>, not
        /// through their formatter.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void MoveEach<T, TFormatter, TDirection>(ref byte source, ref byte destination, int count,
            int from, int to, bool mapped)
            where TFormatter : struct, INinoFormatter<T>
            where TDirection : struct, INinoDirection
        {
            if (typeof(TDirection) == typeof(NinoWrites) && !NinoBlockPlan<T, TFormatter>.LanePlan<TDirection>.HasOne &&
                !NinoBlockPlan<T, TFormatter>.WritesWords && mapped)
                NinoBlockPlan<T, TFormatter>.WriteMapped(ref destination, ref source, count);
            else
            {
                // One value is what most plans leave: beside the loop, which would keep its counter for it.
                Move<T, TFormatter, TDirection>(ref source, ref destination);
                for (int i = 1; i < count; i++)
                    Move<T, TFormatter, TDirection>(ref Unsafe.Add(ref source, i * from),
                        ref Unsafe.Add(ref destination, i * to));
            }
        }

        /// <summary>One value moved alone, in the direction of <typeparamref name="TDirection"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Move<T, TFormatter, TDirection>(ref byte source, ref byte destination)
            where TFormatter : struct, INinoFormatter<T>
            where TDirection : struct, INinoDirection
        {
            if (NinoBlockPlan<T, TFormatter>.LanePlan<TDirection>.HasOne)
            {
                NinoSeen<Vector128<byte>> seen = default;
                new NinoBlockPlan<T, TFormatter>.LanePlan<TDirection, Vector128<byte>, NinoFew>.Mover<
                    NinoBlockPlan<T, TFormatter>.LanePlan<TDirection, Vector128<byte>, NinoFew>.Copied<NinoVectors128>,
                    NinoVectors128>(default).Move(ref source, ref destination, 0, ref seen);
            }
            else if (typeof(TDirection) == typeof(NinoWrites) && NinoBlockPlan<T, TFormatter>.WritesWords)
                WriteWords<T, TFormatter>(ref source, ref destination);
            else if (typeof(TDirection) == typeof(NinoWrites))
                default(TFormatter).WriteFixed(in Unsafe.As<byte, T>(ref source), ref destination);
            else
                ReadOne<T, TFormatter>(ref source, ref Unsafe.As<byte, T>(ref destination));
        }
    }
}
#endif
