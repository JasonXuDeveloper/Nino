#if NET8_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace Nino.Core.Internal
{
    // Groups moved as 16-byte lanes (AVX2, SSSE3, Arm64, WebAssembly), as LanePlan describes.
    internal static partial class NinoBlockCollections
    {
        /// <summary>
        /// Reads the signed map through byte lanes, then checks and widens each signed field while its
        /// lane is still in a register. A failed interior check sends the entire run to its exact scalar reader.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryMoveSigned<T, TFormatter, TMode>(ref byte source, ref T first, int count, int size)
            where TFormatter : struct, INinoFormatter<T>
            where TMode : struct
        {
            var plan = NinoBlockPlan<T, TFormatter>.SignedLanes;
            if (plan == null)
                return false;
            if (NinoBlockPlan<T, TFormatter>.WholeSignedLane)
                return plan.Read<TMode>(ref source, ref Unsafe.As<T, byte>(ref first), count);
            return MoveMapped<T, TFormatter, TMode>(ref source, ref first, count, size);
        }

        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
        private static bool MoveMapped<T, TFormatter, TMode>(ref byte source, ref T first, int count, int size)
            where TFormatter : struct, INinoFormatter<T>
            where TMode : struct
        {
            if (NinoBlockPlan<T, TFormatter>.ReadSize <= 0 ||
                !NinoBlockPlan<T, TFormatter>.LanePlan<NinoReads>.Worth(count))
                return false;

            int start = NinoBlockPlan<T, TFormatter>.LanePlan<NinoReads>.Start;
            int last = count - NinoBlockPlan<T, TFormatter>.LanePlan<NinoReads>.Reach;
            if (start > last)
                return false;
            if (typeof(TMode) != typeof(NinoSignedLanePlan.UncheckedCopy) && NinoBlockPlan<T, TFormatter>.Bools != null)
                CheckBools<T, TFormatter>(ref source, count);
            int end = Avx2.IsSupported
                ? SignedGroups<T, TFormatter, TMode, Vector256<byte>, NinoVectors256>(
                    ref source, ref first, start, last, SignedChecks<T, TFormatter, Vector256<byte>>.Masks)
                : SignedGroups<T, TFormatter, TMode, Vector128<byte>, NinoVectors128>(
                    ref source, ref first, start, last, SignedChecks<T, TFormatter, Vector128<byte>>.Masks);
            if (end < 0)
                return false;

            // Only complete, in-bounds groups enter SIMD. The scalar ends also handle uncommon calendar edges.
            if (typeof(TMode) == typeof(NinoSignedLanePlan.CheckOnly))
            {
                T scratch = default;
                for (int i = 0; i < start; i++)
                    default(TFormatter).ReadBlock(ref scratch, ref Unsafe.Add(ref source, i * size));
                for (int i = end; i < count; i++)
                    default(TFormatter).ReadBlock(ref scratch, ref Unsafe.Add(ref source, i * size));
            }
            else
            {
                ReadTail<T, TFormatter>(ref source, ref first, 0, start, size);
                ReadTail<T, TFormatter>(ref source, ref first, end, count, size);
            }

            return true;
        }

        /// <summary>What a vector of a group adds to its 16-bit lanes, and the most its 32-bit lanes may then hold
        /// (<see cref="NinoSignedLanePlan"/>).</summary>
        internal readonly struct SignedMasks<TVector>(TVector bias, TVector limit) where TVector : struct
        {
            public readonly TVector Bias = bias, Limit = limit;
        }

        internal static class SignedChecks<T, TFormatter, TVector>
            where TFormatter : struct, INinoFormatter<T>
            where TVector : struct
        {
            internal static readonly SignedMasks<TVector>[] Masks = { Build(0), Build(1), Build(2), Build(3) };

            private static SignedMasks<TVector> Build(int vector)
            {
                int lanes = Unsafe.SizeOf<TVector>() / sizeof(ulong);
                Span<ulong> bias = stackalloc ulong[lanes];
                Span<ulong> limit = stackalloc ulong[lanes];
                for (int lane = 0; lane < lanes; lane++)
                    NinoSignedField.Check(NinoBlockPlan<T, TFormatter>.Description.SignedFields,
                        (vector * lanes + lane) * sizeof(ulong) % Unsafe.SizeOf<T>(), out bias[lane], out limit[lane]);
                return new(MemoryMarshal.Read<TVector>(MemoryMarshal.AsBytes(bias)),
                    MemoryMarshal.Read<TVector>(MemoryMarshal.AsBytes(limit)));
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
        private static int SignedGroups<T, TFormatter, TMode, TVector, TOps>(ref byte source, ref T first, int i, int last,
            SignedMasks<TVector>[] checks)
            where TFormatter : struct, INinoFormatter<T>
            where TMode : struct
            where TVector : struct
            where TOps : struct, INinoVectors<TVector>
        {
            int size = NinoBlockPlan<T, TFormatter>.Size;
            int group = NinoBlockPlan<T, TFormatter>.LanePlan<NinoReads>.Group;
            int count = ((last - i) / group + 1) * group;
            ref byte input = ref Unsafe.Add(ref source, (nint)i * size);
            ref byte output = ref typeof(TMode) == typeof(NinoSignedLanePlan.CheckOnly)
                ? ref source : ref Unsafe.As<T, byte>(ref Unsafe.Add(ref first, i));
            int memory = typeof(TMode) == typeof(NinoSignedLanePlan.CheckOnly) ? 0 : Unsafe.SizeOf<T>();
            return NinoSignedLanePlan.Move<MappedWindow<T, TFormatter, TMode, TVector, TOps>, TVector, TOps>(
                new(checks), ref input, ref output, count, group, size, memory) ? i + count : -1;
        }

        private readonly struct MappedWindow<T, TFormatter, TMode, TVector, TOps> : NinoSignedLanePlan.IWindow<TVector>
            where TFormatter : struct, INinoFormatter<T>
            where TMode : struct
            where TVector : struct
            where TOps : struct, INinoVectors<TVector>
        {
            private readonly SignedMasks<TVector> a, b, c, d;
            private readonly TVector a0, b0, a1, b1, a2, b2, a3, b3;

            // Keep the masks in registers. An outlined constructor materializes the entire
            // window on the stack even for a single narrow group.
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public MappedWindow(SignedMasks<TVector>[] checks)
            {
                var masks = Unsafe.SizeOf<TVector>() == 32
                    ? (TVector[])(object)NinoBlockPlan<T, TFormatter>.LanePlan<NinoReads>.Masks32
                    : (TVector[])(object)NinoBlockPlan<T, TFormatter>.LanePlan<NinoReads>.Masks16;
                a = checks[0]; b = checks[1]; c = checks[2]; d = checks[3];
                a0 = masks[0]; b0 = masks[1]; a1 = masks[2]; b1 = masks[3];
                a2 = masks[4]; b2 = masks[5]; a3 = masks[6]; b3 = masks[7];
            }

            public int Checked
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => typeof(TMode) == typeof(NinoSignedLanePlan.UncheckedCopy)
                    ? 0 : NinoBlockPlan<T, TFormatter>.LanePlan<NinoReads>.Vectors;
            }

            public NinoSignedLanePlan.Peaks<TVector> Limits
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => new() { A = a.Limit, B = b.Limit, C = c.Limit, D = d.Limit };
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public NinoSignedLanePlan.Peaks<TVector> Read(ref byte input, ref byte output)
            {
                nuint width = (nuint)Unsafe.SizeOf<TVector>();
                int vectors = NinoBlockPlan<T, TFormatter>.LanePlan<NinoReads>.Vectors;
                // Load the group's windows before any store, so shared input loads can stay in registers.
                var v0 = SignedWindow<T, TFormatter, TVector>(ref input, 0, a0, b0);
                var v1 = vectors > 1 ? SignedWindow<T, TFormatter, TVector>(ref input, 1, a1, b1) : default;
                var v2 = vectors > 2 ? SignedWindow<T, TFormatter, TVector>(ref input, 2, a2, b2) : default;
                var v3 = vectors > 3 ? SignedWindow<T, TFormatter, TVector>(ref input, 3, a3, b3) : default;
                NinoSignedLanePlan.Peaks<TVector> biased = default;
                biased.A = NinoSignedLanePlan.Widen<TMode, TVector, TOps>(v0, a.Bias, ref output, 0);
                if (vectors > 1)
                    biased.B = NinoSignedLanePlan.Widen<TMode, TVector, TOps>(v1, b.Bias, ref output, width);
                if (vectors > 2)
                    biased.C = NinoSignedLanePlan.Widen<TMode, TVector, TOps>(v2, c.Bias, ref output, 2 * width);
                if (vectors > 3)
                    biased.D = NinoSignedLanePlan.Widen<TMode, TVector, TOps>(v3, d.Bias, ref output, 3 * width);
                return biased;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static TVector SignedWindow<T, TFormatter, TVector>(ref byte source, int vector, TVector a, TVector b)
            where TFormatter : struct, INinoFormatter<T>
            where TVector : struct
        {
            if (typeof(TVector) == typeof(Vector256<byte>))
            {
                var value = Lane32<T, TFormatter, NinoReads>(ref source, vector,
                    Unsafe.As<TVector, Vector256<byte>>(ref a), Unsafe.As<TVector, Vector256<byte>>(ref b));
                return Unsafe.As<Vector256<byte>, TVector>(ref value);
            }

            var narrow = Lane16<T, TFormatter, NinoReads>(ref source, vector,
                Unsafe.As<TVector, Vector128<byte>>(ref a), Unsafe.As<TVector, Vector128<byte>>(ref b));
            return Unsafe.As<Vector128<byte>, TVector>(ref narrow);
        }

        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
        private static void ReadPairedShuffles<T, TFormatter>(ref byte source, ref T first, int count, int size)
            where TFormatter : struct, INinoFormatter<T>
        {
            ref byte input = ref source;
            ref byte output = ref Unsafe.As<T, byte>(ref first);
            var shuffle = Vector256.Create(NinoBlockPlan<T, TFormatter>.ToMemory, NinoBlockPlan<T, TFormatter>.ToMemory);
            Vector256<byte> even = default, odd = default;
            // The last load in each pair needs the next wire value to fill its 16-byte lane.
            int left = count;
            for (; left >= 5; left -= 4)
            {
                var a = Avx2.Shuffle(Vector256.Create(Vector128.LoadUnsafe(ref input),
                    Vector128.LoadUnsafe(ref input, (nuint)size)), shuffle);
                var b = Avx2.Shuffle(Vector256.Create(Vector128.LoadUnsafe(ref input, (nuint)(2 * size)),
                    Vector128.LoadUnsafe(ref input, (nuint)(3 * size))), shuffle);
                a.StoreUnsafe(ref output);
                b.StoreUnsafe(ref output, 32);
                even |= a;
                odd |= b;
                input = ref Unsafe.Add(ref input, 4 * size);
                output = ref Unsafe.Add(ref output, 64);
            }

            // Test all the bool bytes together. Report failures through the ordinary validator. This kernel
            // runs under ReadRejecting, which clears the destination if validation throws.
            if (((even | odd) & NinoBlockPlan<T, TFormatter>.PairedBoolMask) != Vector256<byte>.Zero)
                CheckBools<T, TFormatter>(ref source, count);

            for (int i = 0; i < left; i++)
                ReadOne<T, TFormatter>(ref Unsafe.Add(ref input, i * size),
                    ref Unsafe.Add(ref Unsafe.As<byte, T>(ref output), i));
        }

        // The same six-value lane plan, starting at zero. Skip alignment and run two groups per
        // iteration. A replay from the last safe start leaves just one scalar value.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteCompactLanes<T, TFormatter>(ref byte source, ref byte destination, int count)
            where TFormatter : struct, INinoFormatter<T>
        {
            var masks = NinoBlockPlan<T, TFormatter>.LanePlan<NinoWrites>.Masks32;
            var first = masks[0];
            var second = masks[1];
            while (count >= 13)
            {
                var low = Lane32<T, TFormatter, NinoWrites>(ref source, 0, first, second);
                var high = Lane32<T, TFormatter, NinoWrites>(ref Unsafe.Add(ref source, 48), 0, first, second);
                low.StoreUnsafe(ref destination);
                high.StoreUnsafe(ref destination, 30);
                source = ref Unsafe.Add(ref source, 96);
                destination = ref Unsafe.Add(ref destination, 60);
                count -= 12;
            }
            if (count >= 7)
            {
                Lane32<T, TFormatter, NinoWrites>(ref source, 0, first, second).StoreUnsafe(ref destination);
                source = ref Unsafe.Add(ref source, 48);
                destination = ref Unsafe.Add(ref destination, 30);
                count -= 6;
            }

            if (count > 1)
            {
                int back = count - 7;
                Lane32<T, TFormatter, NinoWrites>(ref Unsafe.Add(ref source, back * 8), 0, first, second)
                    .StoreUnsafe(ref Unsafe.Add(ref destination, back * 5));
                source = ref Unsafe.Add(ref source, (count - 1) * 8);
                destination = ref Unsafe.Add(ref destination, (count - 1) * 5);
            }

            default(TFormatter).WriteFixed(in Unsafe.As<byte, T>(ref source), ref destination);
        }

        /// <summary>
        /// Moves values a group at a time as <see cref="NinoBlockPlan{T, TFormatter}.LanePlan{TDirection}"/> describes,
        /// from their memory to their blocks (<see cref="NinoWrites"/>) or back, for a run that is
        /// <see cref="NinoBlockPlan{T, TFormatter}.LanePlan{TDirection}.Worth"/> it: all of it, so that its caller
        /// keeps nothing across the call. Not inlined, as <see cref="WriteGroups{T, TFormatter}"/>.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Lanes<T, TFormatter, TDirection, TMask>(ref byte source, ref byte destination, int count,
            bool mapped = false)
            where TFormatter : struct, INinoFormatter<T>
            where TDirection : struct, INinoDirection
            where TMask : struct
        {
            int size = NinoBlockPlan<T, TFormatter>.Size;
            int from = typeof(TDirection) == typeof(NinoWrites) ? Unsafe.SizeOf<T>() : size;
            int to = typeof(TDirection) == typeof(NinoWrites) ? size : Unsafe.SizeOf<T>();
            int group = NinoBlockPlan<T, TFormatter>.LanePlan<TDirection>.Group;
            // The first value whose loads start inside the source (a window may start before the group's values): the
            // values before it one at a time.
            int start = NinoBlockPlan<T, TFormatter>.LanePlan<TDirection>.Start;
            if (NinoBlockPlan<T, TFormatter>.LanePlan<TDirection>.Start > 0)
                MoveEach<T, TFormatter, TDirection>(ref source, ref destination, 0, start, size, mapped);

            // Specialize the whole driver by width. Keep the masks in locals and call
            // the ISA leaf directly at each site to give its inlining the original budget.
            TMask[] masks;
            if (typeof(TMask) == typeof(Vector256<byte>))
                masks = (TMask[])(object)NinoBlockPlan<T, TFormatter>.LanePlan<TDirection>.Masks32;
            else
                masks = (TMask[])(object)NinoBlockPlan<T, TFormatter>.LanePlan<TDirection>.Masks16;
            TMask a0 = masks[0], b0 = masks[1], a1 = masks[2], b1 = masks[3];
            TMask a2 = masks[4], b2 = masks[5], a3 = masks[6], b3 = masks[7];

            // Groups from the first value on, every whole one in the loop, and for values left one more at the last
            // value a group may start at. A long run (AlignedRun) makes one pass, then goes on from the last value whose
            // stores start on a boundary of the vectors, where values reach one: by the loop's own instructions, as one
            // group beside the loop, before it or after a last whole one, made it 12 to 40 % slower into memory outside
            // the L1 cache (Apple M4). Values written twice are written the same; a group's stores are its values, and
            // at most part of the next one's, which is moved after it (as WriteGroups).
            int end = count - NinoBlockPlan<T, TFormatter>.LanePlan<TDirection>.Reach;
            ref byte lastSource = ref Unsafe.Add(ref source, (nint)end * from);
            ref byte last = ref Unsafe.Add(ref destination, (nint)end * to);
            source = ref Unsafe.Add(ref source, start * from);
            destination = ref Unsafe.Add(ref destination, start * to);
            bool aligns = Aligns(group, to, Unsafe.SizeOf<TMask>());
            ref byte stop = ref aligns && count >= AlignedRun / to ? ref destination : ref last;
            while (true)
            {
                do
                {
                    if (typeof(TMask) == typeof(Vector256<byte>))
                        Lanes32<T, TFormatter, TDirection>(ref source, ref destination,
                            Unsafe.As<TMask, Vector256<byte>>(ref a0), Unsafe.As<TMask, Vector256<byte>>(ref b0),
                            Unsafe.As<TMask, Vector256<byte>>(ref a1), Unsafe.As<TMask, Vector256<byte>>(ref b1),
                            Unsafe.As<TMask, Vector256<byte>>(ref a2), Unsafe.As<TMask, Vector256<byte>>(ref b2),
                            Unsafe.As<TMask, Vector256<byte>>(ref a3), Unsafe.As<TMask, Vector256<byte>>(ref b3));
                    else
                        Lanes16<T, TFormatter, TDirection>(ref source, ref destination,
                            Unsafe.As<TMask, Vector128<byte>>(ref a0), Unsafe.As<TMask, Vector128<byte>>(ref b0),
                            Unsafe.As<TMask, Vector128<byte>>(ref a1), Unsafe.As<TMask, Vector128<byte>>(ref b1),
                            Unsafe.As<TMask, Vector128<byte>>(ref a2), Unsafe.As<TMask, Vector128<byte>>(ref b2),
                            Unsafe.As<TMask, Vector128<byte>>(ref a3), Unsafe.As<TMask, Vector128<byte>>(ref b3));
                    source = ref Unsafe.Add(ref source, (nint)group * from);
                    destination = ref Unsafe.Add(ref destination, (nint)group * to);
                } while (!Unsafe.IsAddressGreaterThan(ref destination, ref stop));

                if (!aligns || Unsafe.AreSame(ref stop, ref last))
                    break;
                stop = ref last;
                nint back = PastBoundary(ref destination, to, Unsafe.SizeOf<TMask>());
                source = ref Unsafe.Subtract(ref source, back * from);
                destination = ref Unsafe.Subtract(ref destination, back * to);
            }

            if (Unsafe.IsAddressLessThan(ref destination, ref Unsafe.Add(ref last, (nint)group * to)))
            {
                if (typeof(TMask) == typeof(Vector256<byte>))
                    Lanes32<T, TFormatter, TDirection>(ref lastSource, ref last,
                        Unsafe.As<TMask, Vector256<byte>>(ref a0), Unsafe.As<TMask, Vector256<byte>>(ref b0),
                        Unsafe.As<TMask, Vector256<byte>>(ref a1), Unsafe.As<TMask, Vector256<byte>>(ref b1),
                        Unsafe.As<TMask, Vector256<byte>>(ref a2), Unsafe.As<TMask, Vector256<byte>>(ref b2),
                        Unsafe.As<TMask, Vector256<byte>>(ref a3), Unsafe.As<TMask, Vector256<byte>>(ref b3));
                else
                    Lanes16<T, TFormatter, TDirection>(ref lastSource, ref last,
                        Unsafe.As<TMask, Vector128<byte>>(ref a0), Unsafe.As<TMask, Vector128<byte>>(ref b0),
                        Unsafe.As<TMask, Vector128<byte>>(ref a1), Unsafe.As<TMask, Vector128<byte>>(ref b1),
                        Unsafe.As<TMask, Vector128<byte>>(ref a2), Unsafe.As<TMask, Vector128<byte>>(ref b2),
                        Unsafe.As<TMask, Vector128<byte>>(ref a3), Unsafe.As<TMask, Vector128<byte>>(ref b3));
            }

            // What the last group only reaches over. The test folds, so that no value is moved here for nothing.
            if (NinoBlockPlan<T, TFormatter>.LanePlan<TDirection>.Reach > group)
                MoveEach<T, TFormatter, TDirection>(ref lastSource, ref last, group,
                    NinoBlockPlan<T, TFormatter>.LanePlan<TDirection>.Reach, size, mapped);
        }

        /// <summary>
        /// <see cref="Lanes{T, TFormatter, TDirection, TMask}"/> of reads that check their bools
        /// (<see cref="NinoBlockPlan{T, TFormatter}.LanePlan{TDirection}.Checks"/>, 32-byte groups): each group's
        /// vectors, read back once stored and ORed into one accumulator per vector, have their bools tested once after
        /// the last group, in place of the strided pass before the groups (<see cref="CheckBools{T, TFormatter}"/>,
        /// which then names the bad one). A method of its own, not a branch of Lanes: that code in Lanes, even where it
        /// is dead, put Lanes16 past the JIT's inlining budget on Arm64 (a call per group, every lane path 1.4 to 5
        /// times as slow on Neoverse-N2, .NET A/B run 41035440735).
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void LanesChecked<T, TFormatter>(ref byte source, ref byte destination, int count)
            where TFormatter : struct, INinoFormatter<T>
        {
            int size = NinoBlockPlan<T, TFormatter>.Size, to = Unsafe.SizeOf<T>();
            int group = NinoBlockPlan<T, TFormatter>.LanePlan<NinoReads>.Group;
            // As in Lanes.
            int start = NinoBlockPlan<T, TFormatter>.LanePlan<NinoReads>.Start;
            if (NinoBlockPlan<T, TFormatter>.LanePlan<NinoReads>.Start > 0)
                MoveEach<T, TFormatter, NinoReads>(ref source, ref destination, 0, start, size);

            var masks = NinoBlockPlan<T, TFormatter>.LanePlan<NinoReads>.Masks32;
            Vector256<byte> a0 = masks[0], b0 = masks[1], a1 = masks[2], b1 = masks[3], a2 = masks[4], b2 = masks[5],
                a3 = masks[6], b3 = masks[7];
            Vector256<byte> c0 = default, c1 = default, c2 = default, c3 = default;
            int end = count - NinoBlockPlan<T, TFormatter>.LanePlan<NinoReads>.Reach;
            ref byte last = ref Unsafe.Add(ref destination, (nint)end * to);
            ref byte input = ref Unsafe.Add(ref source, start * size);
            destination = ref Unsafe.Add(ref destination, start * to);
            bool aligns = Aligns(group, to, 32);
            ref byte stop = ref aligns && count >= AlignedRun / to ? ref destination : ref last;
            while (true)
            {
                do
                {
                    Lanes32<T, TFormatter, NinoReads>(ref input, ref destination, a0, b0, a1, b1, a2, b2, a3, b3);
                    Stored<T, TFormatter>(ref destination, ref c0, ref c1, ref c2, ref c3);
                    input = ref Unsafe.Add(ref input, (nint)group * size);
                    destination = ref Unsafe.Add(ref destination, (nint)group * to);
                } while (!Unsafe.IsAddressGreaterThan(ref destination, ref stop));

                if (!aligns || Unsafe.AreSame(ref stop, ref last))
                    break;
                stop = ref last;
                nint back = PastBoundary(ref destination, to, 32);
                input = ref Unsafe.Subtract(ref input, back * size);
                destination = ref Unsafe.Subtract(ref destination, back * to);
            }

            ref byte lastInput = ref Unsafe.Add(ref source, (nint)end * size);
            if (Unsafe.IsAddressLessThan(ref destination, ref Unsafe.Add(ref last, (nint)group * to)))
            {
                Lanes32<T, TFormatter, NinoReads>(ref lastInput, ref last, a0, b0, a1, b1, a2, b2, a3, b3);
                Stored<T, TFormatter>(ref last, ref c0, ref c1, ref c2, ref c3);
            }

            // Before the values after it, whose reads may be calls: no accumulator lives across one.
            if (((c0 & NinoBlockPlan<T, TFormatter>.LanePlan<NinoReads>.BoolsA) |
                 (c1 & NinoBlockPlan<T, TFormatter>.LanePlan<NinoReads>.BoolsB) |
                 (c2 & NinoBlockPlan<T, TFormatter>.LanePlan<NinoReads>.BoolsC) |
                 (c3 & NinoBlockPlan<T, TFormatter>.LanePlan<NinoReads>.BoolsD)) != Vector256<byte>.Zero)
                CheckBools<T, TFormatter>(ref source, count);
            if (NinoBlockPlan<T, TFormatter>.LanePlan<NinoReads>.Reach > group)
                MoveEach<T, TFormatter, NinoReads>(ref lastInput, ref last, group,
                    NinoBlockPlan<T, TFormatter>.LanePlan<NinoReads>.Reach, size);
        }

        /// <summary>
        /// The vectors a group of <see cref="LanesChecked{T, TFormatter}"/> just stored at <paramref name="into"/>,
        /// read back (from the store buffer) and ORed into one accumulator each: one load and one OR a vector.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Stored<T, TFormatter>(ref byte into, ref Vector256<byte> c0, ref Vector256<byte> c1,
            ref Vector256<byte> c2, ref Vector256<byte> c3)
            where TFormatter : struct, INinoFormatter<T>
        {
            int vectors = NinoBlockPlan<T, TFormatter>.LanePlan<NinoReads>.Vectors;
            c0 |= Vector256.LoadUnsafe(ref into);
            if (vectors > 1)
                c1 |= Vector256.LoadUnsafe(ref into, 32);
            if (vectors > 2)
                c2 |= Vector256.LoadUnsafe(ref into, 64);
            if (vectors > 3)
                c3 |= Vector256.LoadUnsafe(ref into, 96);
        }

        /// <summary>The values from <paramref name="i"/> to <paramref name="end"/> moved alone; writes by their map with
        /// <paramref name="mapped"/>, not through their formatter.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void MoveEach<T, TFormatter, TDirection>(ref byte source, ref byte destination, int i, int end,
            int size, bool mapped = false)
            where TFormatter : struct, INinoFormatter<T>
            where TDirection : struct, INinoDirection
        {
            int from = typeof(TDirection) == typeof(NinoWrites) ? Unsafe.SizeOf<T>() : size;
            int to = typeof(TDirection) == typeof(NinoWrites) ? size : Unsafe.SizeOf<T>();
            source = ref Unsafe.Add(ref source, (nint)i * from);
            destination = ref Unsafe.Add(ref destination, (nint)i * to);
            if (typeof(TDirection) == typeof(NinoWrites) && mapped)
                NinoBlockPlan<T, TFormatter>.WriteMapped(ref destination, ref source, end - i);
            else
                for (int at = i; at < end; at++)
                {
                    Move<T, TFormatter, TDirection>(ref source, ref destination);
                    source = ref Unsafe.Add(ref source, from);
                    destination = ref Unsafe.Add(ref destination, to);
                }
        }

        /// <summary>One value moved alone, in the direction of <typeparamref name="TDirection"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Move<T, TFormatter, TDirection>(ref byte source, ref byte destination)
            where TFormatter : struct, INinoFormatter<T>
            where TDirection : struct, INinoDirection
        {
            if (typeof(TDirection) == typeof(NinoWrites))
                default(TFormatter).WriteFixed(in Unsafe.As<byte, T>(ref source), ref destination);
            else
                ReadOne<T, TFormatter>(ref source, ref Unsafe.As<byte, T>(ref destination));
        }

        /// <summary>
        /// One group of 32-byte vectors (AVX2): each the bytes of two loads shuffled within their 16-byte lanes
        /// (vpshufb, which zeroes where an index has its high bit set) and ORed, or of one load alone. All are worked
        /// out before any is stored, so that a load repeated across them is one (no store in between).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Lanes32<T, TFormatter, TDirection>(ref byte source, ref byte destination,
            Vector256<byte> a0, Vector256<byte> b0, Vector256<byte> a1, Vector256<byte> b1, Vector256<byte> a2,
            Vector256<byte> b2, Vector256<byte> a3, Vector256<byte> b3)
            where TFormatter : struct, INinoFormatter<T>
            where TDirection : struct, INinoDirection
        {
            int vectors = NinoBlockPlan<T, TFormatter>.LanePlan<TDirection>.Vectors;
            var v0 = Lane32<T, TFormatter, TDirection>(ref source, 0, a0, b0);
            var v1 = vectors > 1 ? Lane32<T, TFormatter, TDirection>(ref source, 1, a1, b1) : default;
            var v2 = vectors > 2 ? Lane32<T, TFormatter, TDirection>(ref source, 2, a2, b2) : default;
            var v3 = vectors > 3 ? Lane32<T, TFormatter, TDirection>(ref source, 3, a3, b3) : default;
            v0.StoreUnsafe(ref destination);
            if (vectors > 1)
                v1.StoreUnsafe(ref destination, 32);
            if (vectors > 2)
                v2.StoreUnsafe(ref destination, 64);
            if (vectors > 3)
                v3.StoreUnsafe(ref destination, 96);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector256<byte> Lane32<T, TFormatter, TDirection>(ref byte source, int vector, Vector256<byte> a,
            Vector256<byte> b)
            where TFormatter : struct, INinoFormatter<T>
            where TDirection : struct, INinoDirection
        {
            var result = Avx2.Shuffle(Load32(ref source, NinoBlockPlan<T, TFormatter>.LanePlan<TDirection>.Window(vector, 0, 0),
                NinoBlockPlan<T, TFormatter>.LanePlan<TDirection>.Window(vector, 0, 1)), a);
            if (NinoBlockPlan<T, TFormatter>.LanePlan<TDirection>.Window(vector, 1, 0) == NinoLanes.None)
                return result;
            return result | Avx2.Shuffle(Load32(ref source, NinoBlockPlan<T, TFormatter>.LanePlan<TDirection>.Window(vector, 1, 0),
                NinoBlockPlan<T, TFormatter>.LanePlan<TDirection>.Window(vector, 1, 1)), b);
        }

        /// <summary>
        /// The 16 bytes at <paramref name="low"/> and the 16 at <paramref name="high"/>: one load when they follow;
        /// on the 16-byte grid, a lane of each of two loads on the 32-byte grid (vperm2i128), loads the group's other
        /// vectors share; else the low lane of one load and the high lane of another, blended (vpblendd issues three
        /// or four a cycle, where vinserti128 issues once a cycle on Intel and Zen 3).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector256<byte> Load32(ref byte source, int low, int high)
        {
            if (high == low + 16)
                return Vector256.LoadUnsafe(ref Unsafe.Add(ref source, low));
            if (NinoLanes.Paired(low, high))
            {
                // The lane of each that holds the window: its low (0) or high (1) half.
                var x = Vector256.LoadUnsafe(ref Unsafe.Add(ref source, low & ~31));
                var y = Vector256.LoadUnsafe(ref Unsafe.Add(ref source, high & ~31));
                return ((low >> 4) & 1, (high >> 4) & 1) switch
                {
                    (0, 0) => Avx2.Permute2x128(x, y, 0x20),
                    (0, _) => Avx2.Permute2x128(x, y, 0x30),
                    (_, 0) => Avx2.Permute2x128(x, y, 0x21),
                    _ => Avx2.Permute2x128(x, y, 0x31)
                };
            }

            return Avx2.Blend(Vector256.LoadUnsafe(ref Unsafe.Add(ref source, low)).AsInt32(),
                Vector256.LoadUnsafe(ref Unsafe.Add(ref source, high - 16)).AsInt32(), 0xF0).AsByte();
        }

        /// <summary>
        /// One group of 16-byte vectors: each one or two 16-byte loads, as one table lookup of one or two registers on
        /// Arm64 (the second's indices from 16), or each load shuffled (an index from 0x80 giving a zero) and ORed. As
        /// <see cref="Lanes32{T, TFormatter, TDirection}"/>, all before any is stored.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Lanes16<T, TFormatter, TDirection>(ref byte source, ref byte destination,
            Vector128<byte> a0, Vector128<byte> b0, Vector128<byte> a1, Vector128<byte> b1, Vector128<byte> a2,
            Vector128<byte> b2, Vector128<byte> a3, Vector128<byte> b3)
            where TFormatter : struct, INinoFormatter<T>
            where TDirection : struct, INinoDirection
        {
            int vectors = NinoBlockPlan<T, TFormatter>.LanePlan<TDirection>.Vectors;
            Vector128<byte> v0, v1, v2, v3;
            if (AdvSimd.Arm64.IsSupported && NinoBlockPlan<T, TFormatter>.LanePlan<TDirection>.Gridded)
            {
                // The group's windows once each, before any lookup: the JIT then gives them consecutive registers,
                // and each lookup takes two of them as they are (loaded for each lookup, the loads it repeats take
                // register copies).
                var w0 = NinoBlockPlan<T, TFormatter>.LanePlan<TDirection>.Loads(0) ? Vector128.LoadUnsafe(ref source) : default;
                var w1 = NinoBlockPlan<T, TFormatter>.LanePlan<TDirection>.Loads(1)
                    ? Vector128.LoadUnsafe(ref source, 16)
                    : default;
                var w2 = NinoBlockPlan<T, TFormatter>.LanePlan<TDirection>.Loads(2)
                    ? Vector128.LoadUnsafe(ref source, 32)
                    : default;
                var w3 = NinoBlockPlan<T, TFormatter>.LanePlan<TDirection>.Loads(3)
                    ? Vector128.LoadUnsafe(ref source, 48)
                    : default;
                v0 = Table16<T, TFormatter, TDirection>(0, w0, w1, w2, w3, a0);
                v1 = vectors > 1 ? Table16<T, TFormatter, TDirection>(1, w0, w1, w2, w3, a1) : default;
                v2 = vectors > 2 ? Table16<T, TFormatter, TDirection>(2, w0, w1, w2, w3, a2) : default;
                v3 = vectors > 3 ? Table16<T, TFormatter, TDirection>(3, w0, w1, w2, w3, a3) : default;
            }
            else
            {
                v0 = Lane16<T, TFormatter, TDirection>(ref source, 0, a0, b0);
                v1 = vectors > 1 ? Lane16<T, TFormatter, TDirection>(ref source, 1, a1, b1) : default;
                v2 = vectors > 2 ? Lane16<T, TFormatter, TDirection>(ref source, 2, a2, b2) : default;
                v3 = vectors > 3 ? Lane16<T, TFormatter, TDirection>(ref source, 3, a3, b3) : default;
            }

            v0.StoreUnsafe(ref destination);
            if (vectors > 1)
                v1.StoreUnsafe(ref destination, 16);
            if (vectors > 2)
                v2.StoreUnsafe(ref destination, 32);
            if (vectors > 3)
                v3.StoreUnsafe(ref destination, 48);
        }

        /// <summary>Vector <paramref name="vector"/> of a <see cref="NinoLanes.Gridded"/> group: a lookup in its
        /// window, or its two consecutive ones (Arm64).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<byte> Table16<T, TFormatter, TDirection>(int vector, Vector128<byte> w0,
            Vector128<byte> w1, Vector128<byte> w2, Vector128<byte> w3, Vector128<byte> a)
            where TFormatter : struct, INinoFormatter<T>
            where TDirection : struct, INinoDirection
        {
            int k = NinoBlockPlan<T, TFormatter>.LanePlan<TDirection>.Window(vector, 0, 0) / 16;
            if (NinoBlockPlan<T, TFormatter>.LanePlan<TDirection>.Window(vector, 1, 0) == NinoLanes.None)
                return AdvSimd.Arm64.VectorTableLookup(k == 0 ? w0 : k == 1 ? w1 : k == 2 ? w2 : w3, a);
            return k == 0 ? AdvSimd.Arm64.VectorTableLookup((w0, w1), a)
                : k == 1 ? AdvSimd.Arm64.VectorTableLookup((w1, w2), a)
                : AdvSimd.Arm64.VectorTableLookup((w2, w3), a);
        }

        /// <summary>
        /// For Arm64, <paramref name="a"/> holds the indices into both loads (a two-register lookup); elsewhere
        /// <paramref name="a"/> and <paramref name="b"/> those into each.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<byte> Lane16<T, TFormatter, TDirection>(ref byte source, int vector, Vector128<byte> a,
            Vector128<byte> b)
            where TFormatter : struct, INinoFormatter<T>
            where TDirection : struct, INinoDirection
        {
            var low = Vector128.LoadUnsafe(
                ref Unsafe.Add(ref source, NinoBlockPlan<T, TFormatter>.LanePlan<TDirection>.Window(vector, 0, 0)));
            int second = NinoBlockPlan<T, TFormatter>.LanePlan<TDirection>.Window(vector, 1, 0);
            if (second == NinoLanes.None)
                return NinoBlockPlan<T, TFormatter>.Shuffle(low, a);
            var high = Vector128.LoadUnsafe(ref Unsafe.Add(ref source, second));
            if (AdvSimd.Arm64.IsSupported)
                return AdvSimd.Arm64.VectorTableLookup((low, high), a);
            return NinoBlockPlan<T, TFormatter>.Shuffle(low, a) | NinoBlockPlan<T, TFormatter>.Shuffle(high, b);
        }
    }
}
#endif
