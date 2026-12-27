using System;
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
#if NET8_0_OR_GREATER
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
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
        // Not for bool: its values are read one by one, checked (NinoLayout<T>.CopiesAsIs).
        internal static readonly bool Raw = NinoLayout<T>.CopiesAsIs && NullableLayout<T>.HasValueOffset == 0 &&
                                           NullableLayout<T>.ValueOffset == Offset &&
                                           Unsafe.SizeOf<T?>() == Stride;

        /// <summary>
        /// <c>bool?</c> slots laid out as on the wire: little-endian, the presence byte first and the value after it,
        /// two bytes a slot, so slots copy as they are once their bools are checked (the native slot kernels' gate).
        /// </summary>
        private static readonly bool NativeBoolSlots = BitConverter.IsLittleEndian &&
                                                       NullableLayout<T>.HasValueOffset == 0 &&
                                                       NullableLayout<T>.ValueOffset == 1 &&
                                                       Unsafe.SizeOf<T?>() == 2 && Stride == 2 && Offset == 1;

        /// <summary>
        /// Whether a run may be written over itself (<see cref="WriteSlots(ref byte, ReadOnlySpan{T?})"/> with the
        /// destination its own source): the slots are the values' memory and tile every vector (2, 4, 8 or 16
        /// bytes), so each step reads exactly the bytes it writes and writing a step twice changes nothing. The
        /// kernels of other strides store whole vectors past their last whole element and read those bytes again
        /// from the source in the next step.
        /// </summary>
        internal static readonly bool InPlace = Raw && Stride is 2 or 4 or 8 or 16;

        /// <summary>Whether T holds a <c>Nullable</c> itself: only the masked copy clears a value inside a value.</summary>
        private static readonly bool HoldsNullables = NinoLayout<T>.Info.Absent != null;

        /// <summary>
        /// One element as a masked copy takes it: the flag and T's bytes kept, the padding between them and T's own
        /// cleared, and T (with any <c>Nullable</c> inside it) cleared where its flag is 0
        /// (<see cref="NinoMask.Copy"/>): what writes the runs of strides the kernels below do not take where a
        /// vector clears across elements, and every run of a T that holds a <c>Nullable</c> itself.
        /// </summary>
        private static readonly NinoMask Mask = BuildMask(true);

#if !NET8_0_OR_GREATER
        private static readonly bool NativeSlots = Stride is 2 or 4 or 8 or 16 or 24;

        // Lazily built only for a write that can use the native kernel.
        private static class NativeKeep
        {
            internal static readonly byte[] Mask = Create();

            private static byte[] Create()
            {
                var keep = new byte[Stride];
                keep[0] = 0xFF;
                var value = NinoLayout<T>.Info.Mask;
                for (int b = Offset; b < Stride; b++)
                    keep[b] = value == null ? (byte)0xFF : value[b - Offset];
                return keep;
            }
        }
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

        /// <summary>
        /// Whether the masked copy clears absent values in its one pass, a 64-byte vector at a time, whatever the
        /// stride (<see cref="NinoMask.ClearsByVector"/>: AVX-512 VBMI, with GFNI on .NET 10).
        /// </summary>
#if NET8_0_OR_GREATER
        private static readonly bool ClearedByVector = Mask.ClearsByVector;
        private static readonly bool VectorPayload = Raw && BitConverter.IsLittleEndian &&
            Vector128.IsHardwareAccelerated && NinoLayout<T>.WireSize == 16 &&
            !NinoLayout<T>.HasPadding && Offset is 1 or 2 or 4 or 8 or 16;
#else
        private const bool ClearedByVector = false;
#endif

#if NET8_0_OR_GREATER
        // Strides through 16 tile the vector. A 24-byte stride repeats every three vectors.
        private static readonly bool Lanes = Vector128.IsHardwareAccelerated && !HoldsNullables &&
                                             (Stride == 2 || Stride == 4 || Stride == 8 || Stride == 16 ||
                                              Stride == 24);

        /// <summary>
        /// Whether every byte of an element is kept whole or cleared whole (no byte keeps only some of its bits):
        /// what a kernel that clears by a multiplication or by its element's flag alone needs.
        /// </summary>
        private static readonly bool WholeBytes = KeepsWholeBytes();

        private static bool KeepsWholeBytes()
        {
            foreach (byte keep in Keeps())
                if (keep != 0 && keep != 0xFF)
                    return false;
            return true;
        }

#if NET10_0_OR_GREATER
        /// <summary>
        /// Whether a 16-byte element is cleared by a multiplication (GFNI): its bytes are kept whole or cleared whole
        /// (no byte keeps only some of its bits).
        /// </summary>
        // Strides of 2 to 8 bytes too, with AVX-512 (VL) as well: their lane test (the flags ANDed, vptestm, a masked
        // AND) is three operations to this two, 1,000 int? 99-115 ns against 117-125 (local AVX-512 Xeon, in process).
        private static readonly bool Multiplies = Gfni.IsSupported && WholeBytes &&
                                                  (Stride is 2 or 4 or 8 or 16);

        /// <summary>
        /// The elements of a 16-byte stride as the wire holds them, in two operations: every byte multiplied in GF(2^8)
        /// by its element's flag (gf2p8mulb: times 1 it is kept, times 0 cleared), the padding by 0. A test into a
        /// mask register and a masked AND after the shuffle are three, two of them on port 5 of an Intel core. A flag
        /// is 0 or 1 in every <c>Nullable</c> the runtime makes; any other value is invalid data to every reader.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector512<byte> Kept(Vector512<byte> value) =>
            Gfni.V512.GaloisFieldMultiply(value, Avx512BW.Shuffle(value, SpreadFlags512));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector256<byte> Kept(Vector256<byte> value) =>
            Gfni.V256.GaloisFieldMultiply(value, Avx2.Shuffle(value, SpreadFlags256));
#endif

        // Bytes in one 128-bit lane period: 16 when slots tile a vector, 48 when three vectors hold two 24-byte slots.
        private static readonly int LaneStep = Stride == 24 ? NinoMask.Period(Stride, 16) : 16;

        /// <summary>
        /// The flag byte of each element over one vector (strides of 2 to 8 bytes); for 16 and 24 the low byte of each
        /// 8-byte lane, applied after each lane holds its element's first 8 bytes.
        /// </summary>
        private static readonly Vector512<byte> Flags =
            Stride >= 16 ? Vector512.Create(0xFFUL).AsByte() : Repeat(Flag(), 0);

        /// <summary>
        /// The bytes a present element keeps: all but the padding (<see cref="Mask"/>). One vector for strides that tile
        /// it; for 24 three, the period of 192 bytes (its first 96 bytes are the period of 32-byte vectors, its first
        /// 48 that of 16-byte ones).
        /// </summary>
        private static readonly Vector512<byte> Keep = Repeat(Keeps(), 0);

        private static readonly Vector512<byte> Keep1 = Repeat(Keeps(), 64);

        private static readonly Vector512<byte> Keep2 = Repeat(Keeps(), 128);

        /// <summary>
        /// For a 24-byte stride, by where a 64-byte line of the destination starts in an element (0, 4, ... 20 bytes
        /// in, a sixth each): the dword permutation (vpermt2d) of the line before and the line that gives each dword
        /// its element's first dword (the flag's), and the bytes the wire keeps there.
        /// </summary>
        private static readonly Vector512<uint>[] GatherIndex = Stride == 24 ? GatherIndexes() : null;

        private static readonly Vector512<byte>[] GatherKeep = Stride == 24 ? GatherKeeps() : null;

        private static Vector512<uint>[] GatherIndexes()
        {
            var rows = new Vector512<uint>[Stride / 4];
            var dwords = new uint[16];
            for (int p = 0; p < Stride; p += 4)
            {
                for (int d = 0; d < 16; d++)
                    dwords[d] = (uint)(16 + d - (p + 4 * d) % Stride / 4);
                rows[p / 4] = Vector512.Create(dwords);
            }

            return rows;
        }

        private static Vector512<byte>[] GatherKeeps()
        {
            var rows = new Vector512<byte>[Stride / 4];
            var keep = Keeps();
            var bytes = new byte[64];
            for (int p = 0; p < Stride; p += 4)
            {
                for (int b = 0; b < 64; b++)
                    bytes[b] = keep[(p + b) % Stride];
                rows[p / 4] = Vector512.Create(bytes);
            }

            return rows;
        }

        private static readonly Vector512<byte> FlagBytes0 = FlagBytes(0);

        private static readonly Vector512<byte> FlagBytes1 = FlagBytes(1);

        private static readonly Vector512<byte> FlagBytes2 = FlagBytes(2);

        // Locate each byte's slot flag in the one- or two-vector input window for a 24-byte period.
        private static Vector512<byte> FlagBytes(int vector)
        {
            var bytes = new byte[64];
            for (int i = 0; i < bytes.Length; i++)
            {
                int at = 64 * vector + i;
                // The element's first byte (strides of 24), from the start of the first source vector.
                bytes[i] = (byte)(at - at % 24 - 64 * Math.Max(vector - 1, 0));
            }

            return Vector512.Create(bytes);
        }

        private static byte[] Flag()
        {
            var flag = new byte[Stride];
            flag[0] = 0xFF;
            return flag;
        }

        private static byte[] Keeps()
        {
            var keep = new byte[Stride];
            keep.AsSpan().Fill(0xFF);
            if (Mask != null)
                for (int g = 0; g < Mask.Gaps.Length; g += 2)
                    keep.AsSpan(Mask.Gaps[g], Mask.Gaps[g + 1]).Clear();
            return keep;
        }

        /// <summary>The 64 bytes at <paramref name="offset"/> of <paramref name="element"/> repeated.</summary>
        private static Vector512<byte> Repeat(byte[] element, int offset)
        {
            var bytes = new byte[64];
            for (int i = 0; i < bytes.Length; i++)
                bytes[i] = element[(offset + i) % element.Length];
            return Vector512.Create(bytes);
        }

        private static readonly Vector128<byte> Arm24Mask0 = BuildArm24Mask(0);
        private static readonly Vector128<byte> Arm24Mask1 = BuildArm24Mask(1);
        private static readonly Vector128<byte> Arm24Mask2 = BuildArm24Mask(2);

        /// <summary>
        /// The bytes of a 16-byte vector's whole elements, for strides up to 16 bytes: the vector where they tile
        /// it (2, 4, 8, 16), else as many elements as it holds (15 bytes of 3 or 5, 12 of 6 or 12, ...).
        /// </summary>
        private static readonly int SpreadStep = Stride <= 16 ? 16 / Stride * Stride : 0;

        /// <summary>
        /// For strides up to 16 bytes, the shuffle (tbl, pshufb) that gives each byte of a 16-byte vector its
        /// element's flag where a present element keeps it, and zero (an index out of the table) in the padding
        /// and past the vector's whole elements.
        /// </summary>
        private static readonly Vector128<byte> SpreadFlags = Spread();
        // Repeat the same flag period within each 16-byte lane of the wider shuffle.
        private static readonly Vector256<byte> SpreadFlags256 = Vector256.Create(SpreadFlags, SpreadFlags);
#if NET10_0_OR_GREATER
        private static readonly Vector512<byte> SpreadFlags512 = Vector512.Create(SpreadFlags256, SpreadFlags256);
#endif

        private static Vector128<byte> Spread()
        {
            var bytes = new byte[16];
            bytes.AsSpan().Fill(0xFF);
            if (Stride <= 16)
            {
                var keep = Keeps();
                for (int i = 0; i < SpreadStep; i++)
                    if (keep[i % Stride] != 0)
                        bytes[i] = (byte)(i - i % Stride);
            }

            return Vector128.Create(bytes);
        }

        /// <summary>
        /// Whether a run of a stride under 16 bytes that does not tile a vector (3, 5, 6, 7, 9 to 15: a struct of
        /// two bytes, of an int and a byte packed, of three ints packed to 2) is cleared by <see cref="CopySpread"/>,
        /// a 16-byte vector's whole elements a step: where no wider vector clears it across elements
        /// (<see cref="ClearedByVector"/>) and a shuffle exists (SSSE3, Arm64).
        /// </summary>
        private static readonly bool Spreads = Stride < 16 && SpreadStep != 16 && !HoldsNullables && WholeBytes &&
                                               !ClearedByVector &&
                                               (Ssse3.IsSupported || AdvSimd.Arm64.IsSupported);

        /// <summary>The bytes the first, second and third 8-byte words of a present element keep.</summary>
        private static readonly ulong KeepWord0 = Stride >= 8 ? Word(Keeps(), 0) : 0;

        private static readonly ulong KeepWord1 = Stride >= 16 ? Word(Keeps(), 8) : 0;

        private static readonly ulong KeepWord2 = Stride == 24 ? Word(Keeps(), 16) : 0;

        /// <summary>Whether an element's first word keeps only its flag, which is zero where it has no value.</summary>
        private static readonly bool FlagWordOnly = KeepWord0 == 0xFF;

        private static readonly Vector256<byte> Own0 = Spread24(32, 0, false), Own1 = Spread24(32, 1, false),
            Own2 = Spread24(32, 2, false), Before0 = Spread24(32, 0, true), Before1 = Spread24(32, 1, true),
            Before2 = Spread24(32, 2, true);

        private static readonly Vector128<byte> Own16_0 = Spread24(16, 0, false).GetLower(),
            Own16_1 = Spread24(16, 1, false).GetLower(), Own16_2 = Spread24(16, 2, false).GetLower(),
            Before16_1 = Spread24(16, 1, true).GetLower(),
            Before16_2 = Spread24(16, 2, true).GetLower();

        private static readonly bool PermutesFlags24 = Avx2.IsSupported && !Avx512F.IsSupported && Stride == 24 &&
                                                       WholeBytes;

        // Within each 128-bit lane, a permuted flag is at byte 0 or byte 8. The shuffle clears padding through
        // its high-bit indices; the keep masks cover padding inside T as well as the seven bytes after the flag.
        private const ulong Byte8Indices = 0x0808080808080808UL;

        private static readonly Vector256<byte> PermutedFlags0 = PermutesFlags24
            ? FlagIndices24(Keep.GetLower(), 0, 0, 0, Byte8Indices) : default;
        private static readonly Vector256<byte> PermutedFlags1 = PermutesFlags24
            ? FlagIndices24(Keep.GetUpper(), Byte8Indices, Byte8Indices, 0, 0) : default;
        private static readonly Vector256<byte> PermutedFlags2 = PermutesFlags24
            ? FlagIndices24(Keep1.GetLower(), 0, Byte8Indices, 0, 0) : default;

        private static Vector256<byte> FlagIndices24(Vector256<byte> keep, ulong a, ulong b, ulong c, ulong d) =>
            Vector256.ConditionalSelect(keep, Vector256.Create(a, b, c, d).AsByte(), Vector256.Create((byte)0x80));

        // Vector width in bytes for large slots: 0 without this SIMD path, otherwise 16, 32 or 64.
        // Prefer wider vectors where the slot and the instruction set can use them.
        private static readonly int PieceWidth = !Vector128.IsHardwareAccelerated || Stride <= 16 ? 0
            : Stride >= 64 && NinoSimd.Prefer512 ? 64
            : Vector256.IsHardwareAccelerated ? 32 : 16;
        private static readonly bool Pieces = PieceWidth != 0 && !Lanes && !HoldsNullables && WholeBytes &&
                                              !ClearedByVector;
        private static readonly int PieceVectors = PieceWidth == 0 ? 0 : Stride / PieceWidth;
        private static readonly int PieceTail = PieceWidth == 0 ? 0 : Stride % PieceWidth;
        // Small overlaps save tail stores. Larger overlaps added enough store work to lose the saving
        // (vectors-nullable.md, Writes). The final slot always stays within the reserved run.
        private static readonly bool PieceRunsAhead = PieceTail != 0 && PieceWidth - PieceTail <= 12;
        private static readonly bool Grouped20 = Pieces && Stride == 20 && (AdvSimd.Arm64.IsSupported || Ssse3.IsSupported);

        private static readonly byte[] PieceKeeps = Pieces ? PieceKeepTable() : null;

        private static byte[] PieceKeepTable()
        {
            var bytes = new byte[Math.Max((PieceVectors + 1) * PieceWidth, Stride)];
            bytes.AsSpan().Fill(0xFF);
            Keeps().CopyTo(bytes, 0);
            return bytes;
        }

        private static readonly Vector512<byte> PieceKeep0 = PieceKeepRow(0), PieceKeep1 = PieceKeepRow(1),
            PieceKeep2 = PieceKeepRow(2), PieceKeep3 = PieceKeepRow(3);

        private static Vector512<byte> PieceKeepRow(int k)
        {
            if (!Pieces)
                return Vector512<byte>.AllBitsSet;
            var bytes = new byte[64];
            bytes.AsSpan().Fill(0xFF);
            for (int i = 0; i < 64 && k * PieceWidth + i < Stride; i++)
                bytes[i] = PieceKeeps[k * PieceWidth + i];
            return Vector512.Create(bytes);
        }

        // End of the last cleared byte within a present slot. Later pieces need only the presence mask.
        private static readonly int PieceKeepEnd = Pieces ? Array.LastIndexOf(Keeps(), (byte)0) + 1 : 0;

#endif

    }

    /// <summary>
    /// Field offsets of <c>Nullable&lt;T&gt;</c> in memory on the running runtime. Old Mono stores the value first
    /// while corefx stores the flag first, so the layout is probed rather than assumed.
    /// </summary>
    internal static class NullableLayout<T> where T : struct
    {
        public static readonly int HasValueOffset = ProbeHasValue();

#if NET8_0_OR_GREATER
        // The value's own address: a T whose explicit size is no multiple of its alignment (two ints and Size = 9) has
        // the bytes T? is rounded up by behind it, not in front.
        public static readonly int ValueOffset = ProbeValue();

        private static int ProbeValue()
        {
            T? probe = default(T);
            ref T value = ref Unsafe.AsRef(in Nullable.GetValueRefOrDefaultRef(ref probe));
            return (int)Unsafe.ByteOffset(ref Unsafe.As<T?, byte>(ref probe), ref Unsafe.As<T, byte>(ref value));
        }
#else
        // Too large where T? is also rounded up behind the value: who reads this compares the size of T? as well.
        public static readonly int ValueOffset =
            HasValueOffset == 0 ? Unsafe.SizeOf<T?>() - Unsafe.SizeOf<T>() : 0;
#endif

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
