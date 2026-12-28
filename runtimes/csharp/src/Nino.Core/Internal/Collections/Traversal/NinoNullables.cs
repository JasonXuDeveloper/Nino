using System;
using System.Runtime.CompilerServices;
#if NET8_0_OR_GREATER
using System.Runtime.Intrinsics;
#endif
using Nino.Core.CompilerServices;
using Nino.Core.Internal;

namespace Nino.Core
{
    /// <summary>
    /// <c>T?</c> sequences with unmanaged <c>T</c>, in the canonical (64-bit corefx) <c>Nullable&lt;T&gt;</c> layout:
    /// a presence byte, zero padding up to T's alignment, then T in its canonical layout (zero when null).
    /// Where the runtime lays <c>T?</c> out the same way the elements are copied as one block (padding cleared);
    /// elsewhere (old Mono puts the value first, x86 aligns 8-byte values to 4) they are converted one by one.
    /// </summary>
    internal static partial class NinoNullables<T> where T : unmanaged
    {
        private static readonly int Offset = NinoLayout<T>.Info.Align > 0 ? NinoLayout<T>.Info.Align : 1;

        /// <summary>Wire size of one element.</summary>
        public static readonly int Stride = Offset + NinoLayout<T>.WireSize;

        /// <summary>Whether <c>T?</c> memory equals its wire layout on this runtime.</summary>
        private static readonly bool LiesAsWire = NinoLayout<T>.IsCanonical && NullableLayout<T>.HasValueOffset == 0 &&
                                                  NullableLayout<T>.ValueOffset == Offset && Unsafe.SizeOf<T?>() == Stride;

        /// <summary>
        /// Whether slots are written from their memory and read into it, their flags checked: <see cref="LiesAsWire"/>, and
        /// a T whose values need no check (<see cref="NinoLayout{T}.CopiesAsIs"/>), so not <c>bool</c>.
        /// </summary>
        internal static readonly bool Raw = LiesAsWire && NinoLayout<T>.CopiesAsIs;

        /// <summary><c>bool?</c> slots written as they are and read so once their bools are checked, several to a word.</summary>
        private static readonly bool NativeBoolSlots =
            typeof(T) == typeof(bool) && BitConverter.IsLittleEndian && LiesAsWire;

        /// <summary>
        /// Whether the slots are written from their memory: <see cref="Raw"/>, and bools, which only readers check.
        /// </summary>
        private static readonly bool WritesRaw = Raw || NativeBoolSlots;

        /// <summary>
        /// Whether a run may be written over itself (<see cref="WriteSlots(ref byte, ReadOnlySpan{T?})"/> with the
        /// destination its own source): the slots are the values' memory, and what clears them stores no byte it still
        /// has to read otherwise, and the same bytes again where vectors overlap. <see cref="CopyPieces"/>, which other
        /// strides can take, stores into the next slot before it reads that.
        /// </summary>
        internal static readonly bool InPlace = Raw && Stride is 2 or 4 or 8 or 16;

        /// <summary>Whether T holds a <c>Nullable</c> itself: only the masked copy clears a value inside a value.</summary>
        private static readonly bool HoldsNullables = NinoLayout<T>.Info.Absent != null;

        /// <summary>
        /// One element as a masked copy takes it: the flag and T's bytes kept, the padding between them and T's own
        /// cleared, and T (with any <c>Nullable</c> inside it) cleared where its flag is 0
        /// (<see cref="NinoMask.Copy"/>): its passes write most runs, and it every run of a T that holds a
        /// <c>Nullable</c> itself.
        /// </summary>
        private static readonly NinoMask Mask = BuildMask(true);

#if !NET8_0_OR_GREATER
        private static readonly bool NativeSlots = Stride is 2 or 4 or 8 or 16 or 24;
#endif

        private static NinoMask BuildMask(bool withAbsent)
        {
            var mask = new byte[Stride];
            mask[0] = 0xFF;
            var value = NinoLayout<T>.Info.Mask;
            for (int i = 0; i < NinoLayout<T>.WireSize; i++)
                mask[Offset + i] = value == null ? (byte)0xFF : value[i];
            // The element's own value first, then those of a T holding a Nullable, past the element's flag: outer
            // before inner, as NinoLayout.Info.Absent lists them.
            var inner = NinoLayout<T>.Info.Absent ?? Array.Empty<int>();
            var absent = new int[3 + inner.Length];
            absent[1] = Offset;
            absent[2] = NinoLayout<T>.WireSize;
            for (int i = 0; i < inner.Length; i += 3)
            {
                absent[3 + i] = Offset + inner[i];
                absent[4 + i] = Offset + inner[i + 1];
                absent[5 + i] = inner[i + 2];
            }

            return NinoMask.Create(mask, withAbsent ? absent : null);
        }

        /// <summary>
        /// The element's padding alone (null without any), for runs no vector clears: copied with it, then cleared
        /// by <see cref="ClearAbsent"/>, whose sizes are constants here. Through <see cref="Mask"/>'s list of
        /// values instead, every run of a host without vectors (and of the netstandard2.1 build) took 1.3 to 2
        /// times as long (1,000 <c>int?</c> 1,820 ns against 1,110, <c>Guid?</c> 5,200 against 3,600, local,
        /// <c>DOTNET_EnableHWIntrinsic=0</c>).
        /// </summary>
        private static readonly NinoMask Padding = HoldsNullables ? null : BuildMask(false);

        /// <summary>
        /// Zeroes the value of each element written without one: memory a <c>T?</c> was never assigned in (a rented or
        /// uninitialized array) may hold old bytes behind a cleared flag, and the wire holds zeros there (spec §6.2).
        /// </summary>
        // Out of line: a pass over the flags after the block copy, for the runs no kernel takes.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ClearAbsent(ref byte destination, int count)
        {
            for (int i = 0; i < count; i++)
            {
                ref byte slot = ref Unsafe.Add(ref destination, i * Stride);
                if (slot == 0)
                    NinoMask.Zero(ref Unsafe.Add(ref slot, Offset), NinoLayout<T>.WireSize);
            }
        }

        /// <summary>The bytes present elements keep of a run's first, second and third 8-byte words.</summary>
        private static readonly ulong KeepWord0 = KeepWord(0), KeepWord1 = KeepWord(8), KeepWord2 = KeepWord(16);

        /// <summary>The presence bits of a word of 2- or 4-byte slots.</summary>
        private const ulong FlagsOf2 = 0x0001_0001_0001_0001, FlagsOf4 = 0x0000_0001_0000_0001;

        private static ulong KeepWord(int at)
        {
            ulong word = 0;
            for (int i = 7; i >= 0; i--)
                word = word << 8 | Mask.Bytes[(at + i) % Stride];
            return word;
        }

#if NET8_0_OR_GREATER
        /// <summary>
        /// Whether <see cref="Mask"/> clears the absent values of 64 bytes and more in its one pass
        /// (<see cref="NinoMask.ClearsByVector"/>).
        /// </summary>
        private static readonly bool ClearsByVector = Mask.ClearsByVector;

        /// <summary>
        /// The pass that clears the padding and the absent values of a run of <see cref="FlaggedFrom"/> bytes or more; null
        /// for the strides whose flags are too far from their values, and for slots of whole vectors: one at a time they
        /// take no more vectors, and one lookup of a flag for all of a slot.
        /// </summary>
        private static readonly NinoVectorPass Flagged =
            Mask.Flagged is { } pass && (Stride <= 16 || Stride % NinoVectorPass.Widest != 0) ? pass : null;

        /// <summary>
        /// Slots of one, two or three words, or several to a word: <see cref="CopyWords"/> takes the runs too short for a
        /// pass, and all without vectors.
        /// </summary>
        private static readonly bool Words =
            BitConverter.IsLittleEndian && !HoldsNullables && Stride is 2 or 4 or 8 or 16 or 24;

        // Slots across lanes look up two flags a vector, so a pass gains with their number alone: from as many as 128 bytes
        // have vectors (vectors-nullable.md, Writes).
        private static readonly int FlaggedFrom = Flagged == null ? 0
            : Math.Max(Flagged.Least, Stride * (Stride > 16 ? 128 / NinoVectorPass.Widest : Words ? 2 : 1));

        /// <summary>Whether an element's first word keeps only its flag, which is zero where it has no value.</summary>
        private static readonly bool FlagWordOnly = KeepWord0 == 0xFF;

        // CopyPieces, for slots across lanes that no pass takes or too few for theirs: the widest vectors a slot has a use
        // for, 0 without vectors. Its constants are here, behind Mask: initializers run a file at a time.
        private static readonly int PieceWidth = !Vector128.IsHardwareAccelerated || Stride <= 16 ? 0
            : Stride >= 64 && NinoSimd.Prefer512 ? 64
            : Vector256.IsHardwareAccelerated ? 32 : 16;

        private static readonly bool Pieces = PieceWidth != 0 && !Words && !HoldsNullables;
        private static readonly int PieceVectors = PieceWidth == 0 ? 0 : Stride / PieceWidth;
        private static readonly int PieceTail = PieceWidth == 0 ? 0 : Stride % PieceWidth;

        // One more whole vector, up to 12 bytes into the next slot, which writes those again, instead of exact pieces.
        // Further than that cost more than the pieces (vectors-nullable.md, Writes).
        private static readonly bool PieceRunsAhead = PieceTail != 0 && PieceWidth - PieceTail <= 12;

        // The bytes a present slot keeps, up to its last whole vector, and the end of the last one it clears: the
        // vectors behind it need the flag alone.
        private static readonly byte[] PieceKeeps = Pieces ? PieceKeepTable() : null;
        private static readonly int PieceKeepEnd = Pieces ? Array.LastIndexOf(Mask.Bytes, (byte)0) + 1 : 0;

        private static byte[] PieceKeepTable()
        {
            var bytes = new byte[Math.Max((PieceVectors + 1) * PieceWidth, Stride)];
            bytes.AsSpan().Fill(0xFF);
            Mask.Bytes.CopyTo(bytes, 0);
            return bytes;
        }
#endif
    }

    /// <summary>
    /// Field offsets of <c>Nullable&lt;T&gt;</c> in memory on the running runtime. Old Mono stores the value first
    /// while corefx stores the flag first, so the layout is probed rather than assumed.
    /// </summary>
    internal static class NullableLayout<T> where T : struct
    {
        public static readonly int HasValueOffset = ProbeHasValue();

        public static readonly int ValueOffset =
            HasValueOffset == 0 ? NinoLayout.NullableValueOffset(Unsafe.SizeOf<T?>(), Unsafe.SizeOf<T>()) : 0;

        private static int ProbeHasValue()
        {
            T? probe = default(T); // has value, zero value and padding
            ref byte b = ref Unsafe.As<T?, byte>(ref probe);
            for (int i = 0; i < Unsafe.SizeOf<T?>(); i++)
                if (Unsafe.Add(ref b, i) != 0)
                    return i;
            return 0;
        }
    }
#if NET8_0_OR_GREATER
    /// <summary>
    /// A single <c>T?</c> of 16 bytes read from its wire form (the presence byte, then T) as two 8-byte words built in
    /// registers: memory holds the flag, zeros up to T's alignment, then T. Through a local the JIT stored T (12 bytes
    /// of <c>SimpleStruct</c>: 8 and 4) and loaded the 16-byte nullable over those stores, two store-forwarding stalls
    /// a read (NullableTest.NinoDeserializeNullableStruct, 15 ns against MemoryPack's 1 ns in v4.0.0-rc.10). A larger one
    /// is its flag and one copy of T's bytes: a <c>Guid?</c> went through a local too, 9.6 cycles against 7.2 on Arm64.
    /// </summary>
    internal static class NullableWords<T> where T : struct
    {
        // One field a direction holds every fact, and all else these methods need is a constant: an arm that first runs
        // after its method reached Tier1 (a member that was null until then) pays a helper call and a load for each
        // static of a generic class. Never a property over the sizes instead: .NET 8 folds one only after it has imported
        // the arm it rules out, and that arm takes the value's address, which keeps a T? local on the stack (a new
        // decimal?, 11.3 cycles against 9.1 on Arm64).

        /// <summary>
        /// Whether <see cref="Read"/> applies: T read as its bytes, and <c>T?</c> two words of a little-endian runtime or
        /// larger with T at an offset below 8. At 8 the JIT's own copy of the value is aligned, and one copy of its bytes
        /// took a single <c>decimal?</c> from 6.6 cycles to 7.3.
        /// </summary>
        public static readonly bool Applies =
            (Unsafe.SizeOf<T?>() == 16 ? BitConverter.IsLittleEndian : Unsafe.SizeOf<T?>() > 16 && Offset < 8) &&
            Ends && NinoLayout<T>.CopiesAsIs;

        /// <summary>
        /// Whether <see cref="Write"/> applies: <c>T?</c> two words of a little-endian runtime, T written as it lies in
        /// memory (canonical, no padding to clear).
        /// </summary>
        public static readonly bool Writes =
            Unsafe.SizeOf<T?>() == 16 && BitConverter.IsLittleEndian && Ends && NinoLayout<T>.IsCanonical &&
            !NinoLayout<T>.HasPadding;

        /// <summary>
        /// Where T starts in <c>T?</c> wherever this class is used (<see cref="Ends"/>): its alignment, the flag being
        /// first.
        /// </summary>
        private static int Offset => Unsafe.SizeOf<T?>() - Unsafe.SizeOf<T>();

        /// <summary>
        /// Whether <c>T?</c> is the flag, then T from <see cref="Offset"/> to its end: nothing is rounded up behind the
        /// value. In 16 bytes the wire's 17 - Offset then cover both words.
        /// </summary>
        private static bool Ends => NullableLayout<T>.HasValueOffset == 0 && NullableLayout<T>.ValueOffset == Offset &&
                                    Offset <= 8;

        /// <summary>
        /// Stores the value whose present flag <paramref name="flag"/> is (checked by the caller), and T after it, as two
        /// words over <paramref name="value"/>: a <c>T?</c> local the JIT split into its fields joins them again through
        /// the stack to be returned.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Read(ref byte flag, ref T? value)
        {
            if (Unsafe.SizeOf<T?>() > 16)
            {
                ref byte slot = ref Unsafe.As<T?, byte>(ref value);
                slot = NinoWire.NotNull;
                Unsafe.CopyBlockUnaligned(ref Unsafe.Add(ref slot, Offset), ref Unsafe.Add(ref flag, 1),
                    (uint)Unsafe.SizeOf<T>());
                return;
            }

            // The flag in byte 0 (it is 1), T's first bytes from Offset on; Offset 8 leaves T wholly in the high word.
            ulong low = Unsafe.SizeOf<T>() == 8 ? 1UL : NinoUnsafe.Read<ulong>(ref flag) >> 8 << (8 * Offset) | 1UL;
            ulong high = NinoUnsafe.Read<ulong>(ref Unsafe.Add(ref flag, 9 - Offset));
            Unsafe.As<T?, Words>(ref value) = new Words(low, high);
        }

        /// <summary>
        /// Writes the present <paramref name="value"/> as the wire holds it (the presence byte, then T) from its two
        /// words: the low one shifted down to T's first bytes behind the flag, the high one over its end. Why: the
        /// value copied T's 8 and 4 bytes from offset 4 of a 16-byte store, which Intel cores do not forward (a stall
        /// per write: NullableTest.NinoSerializeNullableStruct 6.9 ns against MemoryPack's 3.3 on a Xeon).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write(ref byte destination, in T? value)
        {
            ref Words words = ref Unsafe.As<T?, Words>(ref Unsafe.AsRef(in value));
            // Bytes 0 to 7 first (for Offset 8 only the flag counts), then bytes 9 - Offset to 16 - Offset over them.
            NinoUnsafe.Write(ref destination, Unsafe.SizeOf<T>() == 8 ? 1UL : words.Low >> (8 * Offset) << 8 | 1UL);
            NinoUnsafe.Write(ref destination, 9 - Offset, words.High);
        }

        private readonly struct Words
        {
            public readonly ulong Low;
            public readonly ulong High;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public Words(ulong low, ulong high)
            {
                Low = low;
                High = high;
            }
        }
    }
#endif
}
