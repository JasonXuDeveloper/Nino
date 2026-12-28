using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core.CompilerServices;
#if NET8_0_OR_GREATER
using System.Runtime.Intrinsics;
#endif

namespace Nino.Core.Internal
{
    /// <summary>
    /// Checks of values read from the data that Nino never writes otherwise: a <c>bool</c> other than 0 or 1, in every
    /// mode. Where the check goes decides what it costs the other types, so: a single bool by its own read
    /// (<see cref="Reader.ReadBool"/> and <see cref="NinoUnsafe.ReadBool"/>, which generated code uses for bool members),
    /// or out of line (<see cref="NinoLayout{T}.Read"/>, the top-level APIs through the formatter); a block of them in
    /// the data, before it is copied (<see cref="Bools(ref byte, int)"/>), behind a JIT-time test of the type written
    /// in place (<c>typeof(T) == typeof(bool)</c>), not in a helper: in a large method the inliner gives up on a helper,
    /// even one that folds away.
    /// </summary>
    internal static class NinoChecks
    {
        /// <summary>Throws if a byte of the <paramref name="count"/> at <paramref name="first"/> is neither 0 nor 1.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void Bools(ref byte first, int count)
        {
#if NET8_0_OR_GREATER
            if (count == 1)
            {
                byte value = first;
                if (value > 1)
                    NinoThrow.InvalidBool(value);
                return;
            }

            if (FlagPasses.Valid(ref first, count, 1))
                return;
            // Vectorized by the runtime, for runs no pass takes and to find the invalid one.
            int at = MemoryMarshal.CreateReadOnlySpan(ref first, count).IndexOfAnyExcept((byte)0, (byte)1);
            if (at >= 0)
                NinoThrow.InvalidBool(Unsafe.Add(ref first, at));
#else
            // Eight at a time: any bit other than each byte's lowest.
            const ulong high = 0xFEFE_FEFE_FEFE_FEFE;
            int i = 0;
            ulong any = 0;
            for (; i + 8 <= count; i += 8)
                any |= Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref first, i));
            for (; i < count; i++)
                any |= Unsafe.Add(ref first, i);
            if ((any & high) != 0)
                NinoThrow.InvalidBool(2);
#endif
        }

        /// <summary>
        /// Throws if a presence byte of the <paramref name="count"/> raw nullables at <paramref name="first"/>,
        /// <paramref name="stride"/> bytes apart, is neither 0 nor 1.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void Flags(ref byte first, int count, int stride)
        {
            int bits = Together(ref first, count, stride);
            if (bits > 1)
                NinoThrow.InvalidPresence(bits);
        }

        /// <summary>Whether every presence byte <see cref="Flags"/> checks is 0 or 1.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static bool ValidFlags(ref byte first, int count, int stride) => Together(ref first, count, stride) <= 1;

        /// <summary>
        /// Whether each of the <paramref name="count"/> slots has a flag of 0 or 1, zeros from it to its value
        /// (<paramref name="size"/> bytes, <paramref name="offset"/> behind it) and, with a flag of 0, zeros in this too:
        /// the runs no pass takes (<see cref="NinoMaskPass.ForSlots"/>).
        /// </summary>
        internal static bool ValidSlots(ref byte first, int count, int stride, int offset, int size)
        {
            uint bad = 0;
            for (int n = count; n > 0; n--, first = ref Unsafe.Add(ref first, stride))
            {
                uint absent = (uint)first - 1;
                bad |= (uint)first & 0xFE;
                for (int b = 1; b < offset; b++)
                    bad |= Unsafe.Add(ref first, b);
                for (int b = offset; b < offset + size; b++)
                    bad |= Unsafe.Add(ref first, b) & absent;
            }

            return bad == 0;
        }

#if NET8_0_OR_GREATER
        /// <summary>The pass that copies bools in a row.</summary>
        private static class BoolCopy
        {
            public static readonly NinoVectorPass Pass = NinoCheckPass.ForFlags<CheckedCopy>(1, NinoVectorPass.Widest);
        }

        /// <summary>The passes that check flags up to 16 bytes apart.</summary>
        private static class FlagPasses
        {
            /// <summary>The flags from which a check takes a pass: fewer cost less than its call.</summary>
            private const int Least = 64;

            // By stride, each built when first asked for: a race only builds one twice.
            private static readonly NinoVectorPass[] Checks = new NinoVectorPass[Vector128<byte>.Count + 1];

            /// <summary>
            /// Whether a pass finds the flags valid; false as well for those none takes: few, flags so far apart that a
            /// vector holds only one (a load each, as one by one), and a stride whose places repeat after more than seven
            /// vectors. A round of so many loads a table for each: 1,000 flags 15 bytes apart took 211 ns in 64-byte
            /// vectors and 325 in 32-byte ones against 155 one by one (2.1 GHz AVX-512 Xeon).
            /// </summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static bool Valid(ref byte first, int count, int stride)
            {
                if (count < Least || (uint)(stride - 1) >= (uint)Vector128<byte>.Count ||
                    2 * stride > NinoVectorPass.Widest || stride > 7 && stride % 2 != 0)
                    return false;
                var pass = Checks[stride] ??= NinoCheckPass.ForFlags<Checked>(stride, NinoVectorPass.Widest);
                // Whole strides: the run may end with its last flag.
                nuint last = (nuint)(count - 1) * (nuint)stride;
                return pass.Valid(ref first, last) && Unsafe.Add(ref first, last) <= 1;
            }
        }

        /// <summary>
        /// Copies one to two vectors of bytes if neither the first nor the last has a bit of <paramref name="tests"/>:
        /// inline, for less than the call of a pass. Both loads precede the check and the stores, so the runs may overlap
        /// and storage in use keeps its values.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool CopyWindow<TVector, TOps>(ref byte target, ref byte source, int bytes, TVector tests)
            where TVector : struct
            where TOps : struct, INinoVectors<TVector>
        {
            var ops = default(TOps);
            nuint end = (nuint)(bytes - Unsafe.SizeOf<TVector>());
            TVector first = ops.Load(ref source, 0), last = ops.Load(ref source, end);
            if (!ops.IsZero(ops.And(ops.Or(first, last), tests), (nuint)Unsafe.SizeOf<TVector>()))
                return false;
            ops.Store(first, ref target, 0);
            ops.Store(last, ref target, end);
            return true;
        }
#endif

        /// <summary>
        /// Throws if a bool of the <paramref name="count"/> at <paramref name="first"/>, <paramref name="stride"/>
        /// bytes apart (the keys or values of raw pairs), is neither 0 nor 1.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void Bools(ref byte first, int count, int stride)
        {
            int bits = Together(ref first, count, stride);
            if (bits > 1)
                NinoThrow.InvalidBool(bits);
        }

        /// <summary>Copies contiguous Boolean bytes, validating in registers when the destination is unpublished.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void CopyBools(ref byte destination, ref byte source, int count, bool fresh)
        {
            if (count == 1)
            {
                byte bits = source;
                if (bits > 1)
                    NinoThrow.InvalidBool(bits);
                destination = bits;
                return;
            }
            if (count == sizeof(uint))
            {
                uint bits = Unsafe.ReadUnaligned<uint>(ref source);
                if ((bits & 0xFEFE_FEFEu) != 0)
                {
                    Bools(ref source, count);
                    NinoThrow.InvalidBool(2);
                }
                Unsafe.WriteUnaligned(ref destination, bits);
                return;
            }
#if NET8_0_OR_GREATER
            if (Vector128.IsHardwareAccelerated && count >= 16 && (fresh || count <= 32))
            {
                bool valid = count > 32
                    ? BoolCopy.Pass.TryCopy(ref destination, ref source, (uint)count)
                    : Vector256.IsHardwareAccelerated && count == 32
                        ? CopyWindow<Vector256<byte>, NinoVectors256>(ref destination, ref source, 32,
                            Vector256.Create(NinoCheckPass.Flag))
                        : CopyWindow<Vector128<byte>, NinoVectors128>(ref destination, ref source, count,
                            Vector128.Create(NinoCheckPass.Flag));
                if (!valid)
                    RejectBooleanCopy(ref source, count);
                return;
            }
#endif
            Bools(ref source, count);
            NinoUnsafe.CopyToNew(ref destination, ref source, (uint)count);
        }

#if NET8_0_OR_GREATER
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void RejectBooleanCopy(ref byte source, int count)
        {
            Bools(ref source, count);
            // Reject the bytes we already observed even if the caller changed the source during the check.
            NinoThrow.InvalidBool(2);
        }
#endif

        /// <summary>
        /// The raw-run kernel of values Nino checks (<see cref="NinoLayout{T}.CopiesAsIs"/> false, a canonical layout:
        /// bools, and Untrusted mode's fields): copies the <paramref name="count"/> values (not 0) at
        /// <paramref name="source"/> to <paramref name="destination"/>, and throws <see cref="NinoDataException"/> where
        /// one is invalid. Every collection that reads raw values reads them here (<see cref="NinoRuns"/>' raw branch,
        /// <see cref="Reader.ReadUnmanagedRaw{T}(Span{T})"/>, the raw array and list formatters).
        /// Into <paramref name="fresh"/> storage (new, and published by the caller only once the read returns) they are
        /// checked while copied where a pass does both (<see cref="CopyBools"/>, <see cref="NinoValueChecks.TryCopy"/>).
        /// Into storage that holds values (a reused array or list), the data is checked first and then copied, so a
        /// rejected read leaves those values as they were. Out of line: rare, and the checks are large.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void CopyValues<T>(ref byte destination, ref byte source, int count, bool fresh)
        {
            if (typeof(T) == typeof(bool))
            {
                CopyBools(ref destination, ref source, count, fresh);
                return;
            }

            uint bytes = (uint)count * (uint)Unsafe.SizeOf<T>();
            var checks = NinoLayout<T>.Checks;
#if NET8_0_OR_GREATER
            // False for invalid data, too, which the check below finds and names.
            if (fresh && checks.TryCopy(ref source, ref destination, (int)bytes, Unsafe.SizeOf<T>()))
                return;
#endif
            NinoLayout.Check(checks, ref source, count, Unsafe.SizeOf<T>(), typeof(T));
            NinoUnsafe.CopyToNew(ref destination, ref source, bytes);
        }

        /// <summary>
        /// <paramref name="value"/>, after its fields of <see cref="NinoLayout{T}.Checks"/> are checked (generated code,
        /// in <see cref="NinoSettings.Untrusted"/> mode). By value: the caller's copy never has its address taken.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static T Checked<T>(T value)
        {
            NinoLayout.Check(NinoLayout<T>.Checks, ref Unsafe.As<T, byte>(ref value), 1, 0, typeof(T));
            return value;
        }

        /// <summary>
        /// The <paramref name="count"/> flags from <paramref name="first"/> on, <paramref name="stride"/> bytes apart,
        /// or-ed together: more than 1 where one is neither 0 nor 1.
        /// </summary>
        // Branch-free: eight a step into four accumulators, so that the loads issue together instead of one a cycle
        // behind each or (1,000 bytes 15 apart: 155 ns instead of 535 on a 2.1 GHz AVX-512 Xeon; four a step, 195 ns).
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int Together(ref byte first, int count, int stride)
        {
            // One to three, without a branch on which: the second is the first again, the third the second.
            if ((uint)(count - 1) < 3)
                return first | Unsafe.Add(ref first, (count >> 1) * stride) | Unsafe.Add(ref first, (count - 1) * stride);
#if NET8_0_OR_GREATER
            if (FlagPasses.Valid(ref first, count, stride))
                return 0;
#endif

            int any = 0, left = count;
            nint s = stride;
            ref byte at = ref first;
            if (left >= 8)
            {
                int b = 0, c = 0, d = 0;
                nint s3 = 3 * s, s5 = 5 * s, s6 = 6 * s, s7 = 7 * s, s8 = 8 * s;
                do
                {
                    any |= at | Unsafe.Add(ref at, 4 * s);
                    b |= Unsafe.Add(ref at, s) | Unsafe.Add(ref at, s5);
                    c |= Unsafe.Add(ref at, 2 * s) | Unsafe.Add(ref at, s6);
                    d |= Unsafe.Add(ref at, s3) | Unsafe.Add(ref at, s7);
                    at = ref Unsafe.Add(ref at, s8);
                    left -= 8;
                } while (left >= 8);
                any |= b | c | d;
            }

            for (; left > 0; left--)
            {
                any |= at;
                at = ref Unsafe.Add(ref at, s);
            }

            return any;
        }
    }
}
