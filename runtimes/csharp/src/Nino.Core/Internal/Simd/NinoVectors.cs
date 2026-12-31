using System;
using System.Runtime.CompilerServices;
#if NET8_0_OR_GREATER
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.Wasm;
using System.Runtime.Intrinsics.X86;
#else
using System.Numerics;
#endif

namespace Nino.Core.Internal
{
    /// <summary>
    /// The byte-vector operations every width shares, so a kernel is written once over <typeparamref name="TVector"/>
    /// and called per width: <see cref="NinoVectors128"/>, <see cref="NinoVectors256"/> and
    /// <see cref="NinoVectors512"/> on .NET 8+, <see cref="NinoVectors"/> (<see cref="Vector{T}"/> of bytes) in the
    /// netstandard2.1 build. The copies of <see cref="NinoVectorPass"/> and the flag checks (<see cref="NinoChecks"/>)
    /// use it; a kernel whose per-width work is its own (widening Latin-1 compares, bool slots on 16-bit lanes) keeps
    /// its own structs. Empty structs called through <c>default(TOps)</c>, so every call is direct and inlined; instance
    /// members, not static abstract ones, which the netstandard2.1 build cannot declare.
    /// </summary>
    internal interface INinoVectors<TVector> where TVector : struct
    {
        /// <summary>The vector at <paramref name="offset"/> bytes from <paramref name="at"/>, unaligned.</summary>
        TVector Load(ref byte at, nuint offset);

        /// <summary>Stores <paramref name="value"/> at <paramref name="offset"/> bytes from <paramref name="at"/>, unaligned.</summary>
        void Store(TVector value, ref byte at, nuint offset);

        /// <summary>
        /// The <paramref name="size"/> bytes there, 16, 32 or a whole vector, in the vector's low ones; the others are
        /// unspecified.
        /// </summary>
        TVector LoadPart(ref byte at, nuint offset, nuint size);

        /// <summary>Stores <paramref name="value"/>'s first <paramref name="size"/> bytes, 16, 32 or a whole vector.</summary>
        void StorePart(TVector value, ref byte at, nuint offset, nuint size);

        TVector And(TVector left, TVector right);

        TVector Or(TVector left, TVector right);

        /// <summary>The differences of the 64-bit lanes, wrapping.</summary>
        TVector SubtractLongs(TVector left, TVector right);

        /// <summary>Whether the first <paramref name="size"/> bytes are 0: 16, 32 or a whole vector.</summary>
        bool IsZero(TVector value, nuint size);
#if NET8_0_OR_GREATER

        /// <summary>The first 16 bytes.</summary>
        Vector128<byte> Lower(TVector value);

        /// <summary>The sums of the 16-bit lanes, wrapping.</summary>
        TVector AddShorts(TVector left, TVector right);

        /// <summary>The differences of the 32-bit lanes, wrapping.</summary>
        TVector SubtractInts(TVector left, TVector right);

        /// <summary>The larger of each pair of 32-bit lanes, unsigned.</summary>
        TVector MaxInts(TVector left, TVector right);

        /// <summary>Whether no 32-bit lane of <paramref name="values"/> is above that of <paramref name="limits"/>, unsigned.</summary>
        bool Within(TVector values, TVector limits);

        /// <summary>
        /// For each byte the one of its own 16-byte lane of <paramref name="table"/> that <paramref name="index"/> names
        /// (0 to 15), and 0 where the index is 0x80.
        /// </summary>
        TVector Shuffle(TVector table, TVector index);

        /// <summary>
        /// <see cref="Shuffle"/> in two tables at once: 16 to 31 name a byte of <paramref name="second"/>. Arm64's, which
        /// takes no longer for two; other hosts shuffle twice and join.
        /// </summary>
        TVector ShuffleTwo(TVector first, TVector second, TVector index);

        /// <summary><paramref name="value"/>'s bytes times <paramref name="flags"/>', each 0 or 1.</summary>
        TVector Times(TVector value, TVector flags);

        /// <summary><paramref name="value"/> less that: its bytes whose flag is 0.</summary>
        TVector LessTimes(TVector value, TVector flags);

        /// <summary>
        /// The same for the flags of two vectors: <paramref name="value"/>'s bytes that have one in either, where at most
        /// one of the two is not 0.
        /// </summary>
        TVector TimesEither(TVector value, TVector flags, TVector others);

        /// <summary><paramref name="value"/> less that: its bytes that have none.</summary>
        TVector LessTimesEither(TVector value, TVector flags, TVector others);

        /// <summary>
        /// The 32-bit lanes of <paramref name="value"/> times that <paramref name="lane"/> of <paramref name="flags"/> (2 or
        /// 3), each 16 bytes by their own. Arm64's, which looks no flag up for it.
        /// </summary>
        TVector TimesLane(TVector value, TVector flags, int lane);

        /// <summary>
        /// The flags of a round of 12-, 20- or 24-byte elements, their first bytes, in one vector: where they lie in their
        /// own, at byte 0, 4, 8 or 12 of a 16-byte lane, and in the other lane 2 bytes behind that. A round has three
        /// <paramref name="vectors"/>, or five for 20 bytes; of 1 the flags in <paramref name="v0"/>. For 32-byte vectors.
        /// </summary>
        TVector Join(TVector v0, TVector v1, TVector v2, TVector v3, TVector last, int vectors);

        /// <summary>The first byte of <paramref name="value"/> in every byte.</summary>
        TVector First(Vector128<byte> value);

        /// <summary>
        /// The vector that starts <paramref name="reach"/> bytes, 16 at most or a whole vector, before the one
        /// <paramref name="at"/> bytes into a run, <paramref name="reach"/> at most: only the bytes from the run's
        /// <paramref name="start"/> on are read, and those before it are unspecified. <paramref name="size"/> as for
        /// <see cref="LoadPart"/>.
        /// </summary>
        TVector LoadBefore(ref byte start, nuint at, nuint reach, nuint size);

        /// <summary>
        /// The elements of <paramref name="left"/>, of <typeparamref name="T"/>'s size (1, 2, 4 or 8 bytes), each with
        /// <paramref name="right"/>'s behind it: those of the first halves, then those of the second.
        /// </summary>
        void Zip<T>(TVector left, TVector right, out TVector low, out TVector high) where T : unmanaged;

        /// <summary>What <see cref="Zip"/> made <paramref name="low"/> and <paramref name="high"/> of.</summary>
        void Unzip<T>(TVector low, TVector high, out TVector left, out TVector right) where T : unmanaged;
#endif
    }

#if !NET8_0_OR_GREATER
    /// <summary><see cref="Vector{T}"/> of bytes, the netstandard2.1 build's one width.</summary>
    internal readonly struct NinoVectors : INinoVectors<Vector<byte>>
    {
        // Plain ldobj / stobj (Unsafe.As), not Unsafe.ReadUnaligned / WriteUnaligned: classic Mono compiles their
        // unaligned. prefix on a 16-byte struct to a call to memcpy through a stack slot (mini_emit_memory_load in
        // mono/mini/memory-access.c), and plain ones to movups. RyuJIT never assumes a vector aligned: NinoMask's
        // machine code on .NET 10 is the same with either form (netstandard and net10.0 builds).
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector<byte> Load(ref byte at, nuint offset) =>
            Unsafe.As<byte, Vector<byte>>(ref Unsafe.Add(ref at, offset));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Store(Vector<byte> value, ref byte at, nuint offset) =>
            Unsafe.As<byte, Vector<byte>>(ref Unsafe.Add(ref at, offset)) = value;

        // Whole vectors only: Vector{T} has no parts.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector<byte> LoadPart(ref byte at, nuint offset, nuint size) => Load(ref at, offset);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void StorePart(Vector<byte> value, ref byte at, nuint offset, nuint size) => Store(value, ref at, offset);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector<byte> And(Vector<byte> left, Vector<byte> right) => left & right;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector<byte> Or(Vector<byte> left, Vector<byte> right) => left | right;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector<byte> SubtractLongs(Vector<byte> left, Vector<byte> right) =>
            Vector.AsVectorByte(Vector.AsVectorUInt64(left) - Vector.AsVectorUInt64(right));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool IsZero(Vector<byte> value, nuint size) => value == Vector<byte>.Zero;
    }
#else
    internal readonly struct NinoVectors128 : INinoVectors<Vector128<byte>>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector128<byte> Load(ref byte at, nuint offset) => Vector128.LoadUnsafe(ref at, offset);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Store(Vector128<byte> value, ref byte at, nuint offset) => value.StoreUnsafe(ref at, offset);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector128<byte> LoadPart(ref byte at, nuint offset, nuint size) => Load(ref at, offset);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void StorePart(Vector128<byte> value, ref byte at, nuint offset, nuint size) => Store(value, ref at, offset);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector128<byte> And(Vector128<byte> left, Vector128<byte> right) => left & right;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector128<byte> Or(Vector128<byte> left, Vector128<byte> right) => left | right;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector128<byte> SubtractLongs(Vector128<byte> left, Vector128<byte> right) =>
            (left.AsUInt64() - right.AsUInt64()).AsByte();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool IsZero(Vector128<byte> value, nuint size) => value == Vector128<byte>.Zero;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector128<byte> Lower(Vector128<byte> value) => value;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector128<byte> AddShorts(Vector128<byte> left, Vector128<byte> right) =>
            (left.AsUInt16() + right.AsUInt16()).AsByte();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector128<byte> SubtractInts(Vector128<byte> left, Vector128<byte> right) =>
            (left.AsUInt32() - right.AsUInt32()).AsByte();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector128<byte> MaxInts(Vector128<byte> left, Vector128<byte> right) =>
            Vector128.Max(left.AsUInt32(), right.AsUInt32()).AsByte();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Within(Vector128<byte> values, Vector128<byte> limits) => MaxInts(values, limits) == limits;

        // pshufb, tbl or i8x16.swizzle, each asked for by name behind its IsSupported. NativeAOT compiles x64 code for SSE2
        // and emits a later set's instructions only there (a check at run time, which the JIT folds): Vector128.ShuffleNative
        // took its software form under NativeAOT where SSSE3 was found (1,000 (int, long) written 200 times as slowly as
        // under the JIT), and a last form that is a call, never reached, left the vectors around it on the stack. So there
        // is none under NativeAOT; under the JIT it serves tests without SIMD.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector128<byte> Shuffle(Vector128<byte> table, Vector128<byte> index) =>
            Ssse3.IsSupported ? Ssse3.Shuffle(table, index)
            : AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.VectorTableLookup(table, index)
            : PackedSimd.IsSupported ? PackedSimd.Swizzle(table, index)
            : RuntimeFeature.IsDynamicCodeSupported ? Vector128.Shuffle(table, index)
            : table;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector128<byte> ShuffleTwo(Vector128<byte> first, Vector128<byte> second, Vector128<byte> index) =>
            AdvSimd.Arm64.VectorTableLookup((first, second), index);

        // gf2p8mulb or psignb on x64, mul on Arm64; the last form for WebAssembly, which multiplies no bytes.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector128<byte> Times(Vector128<byte> value, Vector128<byte> flags)
        {
            if (AdvSimd.IsSupported)
                return AdvSimd.Multiply(value, flags);
#if NET10_0_OR_GREATER
            if (Gfni.IsSupported)
                return Gfni.GaloisFieldMultiply(value, flags);
#endif
            return Ssse3.IsSupported ? Ssse3.Sign(value.AsSByte(), flags.AsSByte()).AsByte()
                : value & (Vector128<byte>.Zero - flags);
        }

        // One instruction on Arm64 (mls), which RyuJIT does not make of a product and a difference.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector128<byte> LessTimes(Vector128<byte> value, Vector128<byte> flags) =>
            AdvSimd.IsSupported ? AdvSimd.MultiplySubtract(value, value, flags) : value ^ Times(value, flags);

        // Arm64 compares them: as many instructions as joined flags and a product, but Neoverse multiplies on half of its
        // vector pipes only, and takes 4 cycles for it to 2 for each of these.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector128<byte> TimesEither(Vector128<byte> value, Vector128<byte> flags, Vector128<byte> others) =>
            AdvSimd.IsSupported ? AdvSimd.BitwiseClear(value, AdvSimd.CompareEqual(flags, others))
                : Times(value, flags | others);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector128<byte> LessTimesEither(Vector128<byte> value, Vector128<byte> flags, Vector128<byte> others) =>
            AdvSimd.IsSupported ? value & AdvSimd.CompareEqual(flags, others) : LessTimes(value, flags | others);

        // The lane as literals: for one it had to compute .NET 8's JIT calls the instruction's method, in every round.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector128<byte> TimesLane(Vector128<byte> value, Vector128<byte> flags, int lane)
        {
            if (lane == 2)
                return AdvSimd.MultiplyBySelectedScalar(value.AsUInt32(), flags.AsUInt32(), 2).AsByte();
            return AdvSimd.MultiplyBySelectedScalar(value.AsUInt32(), flags.AsUInt32(), 3).AsByte();
        }

        // No step of this width joins.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector128<byte> Join(Vector128<byte> v0, Vector128<byte> v1, Vector128<byte> v2, Vector128<byte> v3,
            Vector128<byte> last, int vectors) => v0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector128<byte> First(Vector128<byte> value) =>
            AdvSimd.Arm64.IsSupported ? AdvSimd.DuplicateSelectedScalarToVector128(value, 0)
            : Avx2.IsSupported ? Avx2.BroadcastScalarToVector128(value)
            : Ssse3.IsSupported ? Ssse3.Shuffle(value, Vector128<byte>.Zero)
            : Vector128.Create(value.ToScalar());

        private static ReadOnlySpan<byte> Moved =>
        [
            0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80,
            0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15
        ];

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector128<byte> LoadBefore(ref byte start, nuint at, nuint reach, nuint size) =>
            Shuffle(Load(ref start, 0), Load(ref MemoryMarshal.GetReference(Moved), 16 - reach + at));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Zip<T>(Vector128<byte> left, Vector128<byte> right, out Vector128<byte> low, out Vector128<byte> high)
            where T : unmanaged
        {
            switch (Unsafe.SizeOf<T>())
            {
                case 1:
                    low = NinoSimd.HasArm64 ? AdvSimd.Arm64.ZipLow(left, right) : Sse2.UnpackLow(left, right);
                    high = NinoSimd.HasArm64 ? AdvSimd.Arm64.ZipHigh(left, right) : Sse2.UnpackHigh(left, right);
                    break;
                case 2:
                    var (left2, right2) = (left.AsInt16(), right.AsInt16());
                    low = (NinoSimd.HasArm64 ? AdvSimd.Arm64.ZipLow(left2, right2) : Sse2.UnpackLow(left2, right2)).AsByte();
                    high = (NinoSimd.HasArm64 ? AdvSimd.Arm64.ZipHigh(left2, right2) : Sse2.UnpackHigh(left2, right2)).AsByte();
                    break;
                case 4:
                    var (left4, right4) = (left.AsInt32(), right.AsInt32());
                    low = (NinoSimd.HasArm64 ? AdvSimd.Arm64.ZipLow(left4, right4) : Sse2.UnpackLow(left4, right4)).AsByte();
                    high = (NinoSimd.HasArm64 ? AdvSimd.Arm64.ZipHigh(left4, right4) : Sse2.UnpackHigh(left4, right4)).AsByte();
                    break;
                default:
                    var (left8, right8) = (left.AsInt64(), right.AsInt64());
                    low = (NinoSimd.HasArm64 ? AdvSimd.Arm64.ZipLow(left8, right8) : Sse2.UnpackLow(left8, right8)).AsByte();
                    high = (NinoSimd.HasArm64 ? AdvSimd.Arm64.ZipHigh(left8, right8) : Sse2.UnpackHigh(left8, right8)).AsByte();
                    break;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Unzip<T>(Vector128<byte> low, Vector128<byte> high, out Vector128<byte> left, out Vector128<byte> right)
            where T : unmanaged
        {
            if (!NinoSimd.HasArm64)
            {
                if (Unsafe.SizeOf<T>() == 4)
                {
                    left = Sse.Shuffle(low.AsSingle(), high.AsSingle(), 0b10_00_10_00).AsByte();
                    right = Sse.Shuffle(low.AsSingle(), high.AsSingle(), 0b11_01_11_01).AsByte();
                }
                else
                {
                    Zip<long>(Halves<T>(low), Halves<T>(high), out left, out right);
                }

                return;
            }

            switch (Unsafe.SizeOf<T>())
            {
                case 1:
                    left = AdvSimd.Arm64.UnzipEven(low, high);
                    right = AdvSimd.Arm64.UnzipOdd(low, high);
                    break;
                case 2:
                    left = AdvSimd.Arm64.UnzipEven(low.AsInt16(), high.AsInt16()).AsByte();
                    right = AdvSimd.Arm64.UnzipOdd(low.AsInt16(), high.AsInt16()).AsByte();
                    break;
                case 4:
                    left = AdvSimd.Arm64.UnzipEven(low.AsInt32(), high.AsInt32()).AsByte();
                    right = AdvSimd.Arm64.UnzipOdd(low.AsInt32(), high.AsInt32()).AsByte();
                    break;
                default:
                    left = AdvSimd.Arm64.UnzipEven(low.AsInt64(), high.AsInt64()).AsByte();
                    right = AdvSimd.Arm64.UnzipOdd(low.AsInt64(), high.AsInt64()).AsByte();
                    break;
            }
        }

        // x64 has no unzip of one or two bytes: each 16-byte lane's even elements into its lower half, the odd ones above.
        internal const ulong EvenBytes = 0x0E0C0A0806040200, OddBytes = 0x0F0D0B0907050301;
        internal const ulong EvenShorts = 0x0D0C090805040100, OddShorts = 0x0F0E0B0A07060302;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private Vector128<byte> Halves<T>(Vector128<byte> value) where T : unmanaged => Unsafe.SizeOf<T>() switch
        {
            1 => Shuffle(value, Vector128.Create(EvenBytes, OddBytes).AsByte()),
            2 => Shuffle(value, Vector128.Create(EvenShorts, OddShorts).AsByte()),
            _ => value,
        };
    }

    internal readonly struct NinoVectors256 : INinoVectors<Vector256<byte>>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector256<byte> Load(ref byte at, nuint offset) => Vector256.LoadUnsafe(ref at, offset);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Store(Vector256<byte> value, ref byte at, nuint offset) => value.StoreUnsafe(ref at, offset);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector256<byte> LoadPart(ref byte at, nuint offset, nuint size) =>
            size < 32 ? Vector128.LoadUnsafe(ref at, offset).ToVector256Unsafe() : Load(ref at, offset);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void StorePart(Vector256<byte> value, ref byte at, nuint offset, nuint size)
        {
            if (size < 32)
                value.GetLower().StoreUnsafe(ref at, offset);
            else
                Store(value, ref at, offset);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector256<byte> And(Vector256<byte> left, Vector256<byte> right) => left & right;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector256<byte> Or(Vector256<byte> left, Vector256<byte> right) => left | right;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector256<byte> SubtractLongs(Vector256<byte> left, Vector256<byte> right) =>
            (left.AsUInt64() - right.AsUInt64()).AsByte();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool IsZero(Vector256<byte> value, nuint size) =>
            size < 32 ? value.GetLower() == Vector128<byte>.Zero : value == Vector256<byte>.Zero;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector128<byte> Lower(Vector256<byte> value) => value.GetLower();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector256<byte> AddShorts(Vector256<byte> left, Vector256<byte> right) =>
            (left.AsUInt16() + right.AsUInt16()).AsByte();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector256<byte> SubtractInts(Vector256<byte> left, Vector256<byte> right) =>
            (left.AsUInt32() - right.AsUInt32()).AsByte();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector256<byte> MaxInts(Vector256<byte> left, Vector256<byte> right) =>
            Vector256.Max(left.AsUInt32(), right.AsUInt32()).AsByte();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Within(Vector256<byte> values, Vector256<byte> limits) => MaxInts(values, limits) == limits;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector256<byte> Shuffle(Vector256<byte> table, Vector256<byte> index) =>
            Avx2.IsSupported ? Avx2.Shuffle(table, index)
            : Vector256.Create(default(NinoVectors128).Shuffle(table.GetLower(), index.GetLower()),
                default(NinoVectors128).Shuffle(table.GetUpper(), index.GetUpper()));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector256<byte> ShuffleTwo(Vector256<byte> first, Vector256<byte> second, Vector256<byte> index) =>
            Vector256.Create(default(NinoVectors128).ShuffleTwo(first.GetLower(), second.GetLower(), index.GetLower()),
                default(NinoVectors128).ShuffleTwo(first.GetUpper(), second.GetUpper(), index.GetUpper()));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector256<byte> Times(Vector256<byte> value, Vector256<byte> flags)
        {
#if NET10_0_OR_GREATER
            if (Gfni.V256.IsSupported)
                return Gfni.V256.GaloisFieldMultiply(value, flags);
#endif
            return Avx2.IsSupported ? Avx2.Sign(value.AsSByte(), flags.AsSByte()).AsByte()
                : value & (Vector256<byte>.Zero - flags);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector256<byte> LessTimes(Vector256<byte> value, Vector256<byte> flags) => value ^ Times(value, flags);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector256<byte> TimesEither(Vector256<byte> value, Vector256<byte> flags, Vector256<byte> others) =>
            Times(value, flags | others);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector256<byte> LessTimesEither(Vector256<byte> value, Vector256<byte> flags, Vector256<byte> others) =>
            LessTimes(value, flags | others);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector256<byte> TimesLane(Vector256<byte> value, Vector256<byte> flags, int lane) =>
            Vector256.Create(default(NinoVectors128).TimesLane(value.GetLower(), flags.GetLower(), lane),
                default(NinoVectors128).TimesLane(value.GetUpper(), flags.GetUpper(), lane));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector256<byte> Join(Vector256<byte> v0, Vector256<byte> v1, Vector256<byte> v2, Vector256<byte> v3,
            Vector256<byte> last, int vectors)
        {
            // The 32-bit lanes that elements start with in each vector but the first.
            var flags = v0;
            if (vectors == 3)
                flags = Blend(Blend(flags, v1, 0b1001_0010), last, 0b0010_0100);
            else if (vectors == 5)
                flags = Blend(Blend(Blend(Blend(flags, v1, 0b1000_0100), v2, 0b0001_0000), v3, 0b0100_0010), last,
                    0b0000_1000);
            // Every other 16 bits from the other lane.
            if (Avx2.IsSupported)
                return Avx2.Blend(flags.AsInt16(), Avx2.ShiftLeftLogical(Avx2.Permute2x128(flags, flags, 1).AsInt32(), 16)
                    .AsInt16(), 0b1010_1010).AsByte();
            return (flags.AsUInt32() & Vector256.Create(0xFFFFu) |
                Vector256.Create(flags.GetUpper(), flags.GetLower()).AsUInt32() << 16).AsByte();
        }

        /// <summary>The 32-bit <paramref name="lanes"/> of <paramref name="right"/>, a bit for each, the others of
        /// <paramref name="left"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector256<byte> Blend(Vector256<byte> left, Vector256<byte> right, [ConstantExpected] byte lanes)
        {
            if (Avx2.IsSupported)
                return Avx2.Blend(left.AsInt32(), right.AsInt32(), lanes).AsByte();
            var bits = Vector256.Create(1, 2, 4, 8, 16, 32, 64, 128);
            return Vector256.ConditionalSelect(Vector256.Equals(Vector256.Create((int)lanes) & bits, bits).AsByte(), right,
                left);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector256<byte> First(Vector128<byte> value) =>
            Avx2.IsSupported ? Avx2.BroadcastScalarToVector256(value) : Vector256.Create(value.ToScalar());

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector256<byte> LoadBefore(ref byte start, nuint at, nuint reach, nuint size)
        {
            var lower = default(NinoVectors128).LoadBefore(ref start, at, reach, size).ToVector256Unsafe();
            return size < 32 ? lower : lower.WithUpper(Vector128.LoadUnsafe(ref start, 16 - reach + at));
        }

        // AVX2 zips within each 16-byte lane: the lanes of both halves joined in order.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Zip<T>(Vector256<byte> left, Vector256<byte> right, out Vector256<byte> low, out Vector256<byte> high)
            where T : unmanaged
        {
            Unpack<T>(left, right, out var lower, out var upper);
            low = Avx2.Permute2x128(lower, upper, 0x20);
            high = Avx2.Permute2x128(lower, upper, 0x31);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Unzip<T>(Vector256<byte> low, Vector256<byte> high, out Vector256<byte> left, out Vector256<byte> right)
            where T : unmanaged
        {
            Vector256<byte> even, odd;
            if (Unsafe.SizeOf<T>() == 4)
            {
                even = Avx.Shuffle(low.AsSingle(), high.AsSingle(), 0b10_00_10_00).AsByte();
                odd = Avx.Shuffle(low.AsSingle(), high.AsSingle(), 0b11_01_11_01).AsByte();
            }
            else
            {
                Unpack<long>(Halves<T>(low), Halves<T>(high), out even, out odd);
            }

            // Of the 8-byte lanes low, high, low, high.
            left = Avx2.Permute4x64(even.AsInt64(), 0b11_01_10_00).AsByte();
            right = Avx2.Permute4x64(odd.AsInt64(), 0b11_01_10_00).AsByte();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Unpack<T>(Vector256<byte> left, Vector256<byte> right, out Vector256<byte> low,
            out Vector256<byte> high) where T : unmanaged
        {
            switch (Unsafe.SizeOf<T>())
            {
                case 1:
                    low = Avx2.UnpackLow(left, right);
                    high = Avx2.UnpackHigh(left, right);
                    break;
                case 2:
                    low = Avx2.UnpackLow(left.AsInt16(), right.AsInt16()).AsByte();
                    high = Avx2.UnpackHigh(left.AsInt16(), right.AsInt16()).AsByte();
                    break;
                case 4:
                    low = Avx2.UnpackLow(left.AsInt32(), right.AsInt32()).AsByte();
                    high = Avx2.UnpackHigh(left.AsInt32(), right.AsInt32()).AsByte();
                    break;
                default:
                    low = Avx2.UnpackLow(left.AsInt64(), right.AsInt64()).AsByte();
                    high = Avx2.UnpackHigh(left.AsInt64(), right.AsInt64()).AsByte();
                    break;
            }
        }

        // The indices as numbers: a Vector256 made of two constant Vector128s was built again for every shuffle.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private Vector256<byte> Halves<T>(Vector256<byte> value) where T : unmanaged => Unsafe.SizeOf<T>() switch
        {
            1 => Shuffle(value, Vector256.Create(NinoVectors128.EvenBytes, NinoVectors128.OddBytes,
                NinoVectors128.EvenBytes, NinoVectors128.OddBytes).AsByte()),
            2 => Shuffle(value, Vector256.Create(NinoVectors128.EvenShorts, NinoVectors128.OddShorts,
                NinoVectors128.EvenShorts, NinoVectors128.OddShorts).AsByte()),
            _ => value,
        };
    }

    /// <summary>64-byte vectors: callers check <c>Vector512.IsHardwareAccelerated</c> or <see cref="NinoSimd.Prefer512"/>.</summary>
    internal readonly struct NinoVectors512 : INinoVectors<Vector512<byte>>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector512<byte> Load(ref byte at, nuint offset) => Vector512.LoadUnsafe(ref at, offset);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Store(Vector512<byte> value, ref byte at, nuint offset) => value.StoreUnsafe(ref at, offset);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector512<byte> LoadPart(ref byte at, nuint offset, nuint size) =>
            size < 64 ? default(NinoVectors256).LoadPart(ref at, offset, size).ToVector512Unsafe() : Load(ref at, offset);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void StorePart(Vector512<byte> value, ref byte at, nuint offset, nuint size)
        {
            if (size < 64)
                default(NinoVectors256).StorePart(value.GetLower(), ref at, offset, size);
            else
                Store(value, ref at, offset);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector512<byte> And(Vector512<byte> left, Vector512<byte> right) => left & right;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector512<byte> Or(Vector512<byte> left, Vector512<byte> right) => left | right;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector512<byte> SubtractLongs(Vector512<byte> left, Vector512<byte> right) =>
            (left.AsUInt64() - right.AsUInt64()).AsByte();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool IsZero(Vector512<byte> value, nuint size) =>
            size < 64 ? default(NinoVectors256).IsZero(value.GetLower(), size) : value == Vector512<byte>.Zero;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector128<byte> Lower(Vector512<byte> value) => value.GetLower().GetLower();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector512<byte> AddShorts(Vector512<byte> left, Vector512<byte> right) =>
            (left.AsUInt16() + right.AsUInt16()).AsByte();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector512<byte> SubtractInts(Vector512<byte> left, Vector512<byte> right) =>
            (left.AsUInt32() - right.AsUInt32()).AsByte();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector512<byte> MaxInts(Vector512<byte> left, Vector512<byte> right) =>
            Vector512.Max(left.AsUInt32(), right.AsUInt32()).AsByte();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Within(Vector512<byte> values, Vector512<byte> limits) => MaxInts(values, limits) == limits;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector512<byte> Shuffle(Vector512<byte> table, Vector512<byte> index) =>
            Avx512BW.IsSupported ? Avx512BW.Shuffle(table, index)
            : Vector512.Create(default(NinoVectors256).Shuffle(table.GetLower(), index.GetLower()),
                default(NinoVectors256).Shuffle(table.GetUpper(), index.GetUpper()));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector512<byte> ShuffleTwo(Vector512<byte> first, Vector512<byte> second, Vector512<byte> index) =>
            Vector512.Create(default(NinoVectors256).ShuffleTwo(first.GetLower(), second.GetLower(), index.GetLower()),
                default(NinoVectors256).ShuffleTwo(first.GetUpper(), second.GetUpper(), index.GetUpper()));

        // .NET 8 and 9 have no GFNI API: 0 - flags, ANDed (vpsubb, vpandq).
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector512<byte> Times(Vector512<byte> value, Vector512<byte> flags)
        {
#if NET10_0_OR_GREATER
            if (Gfni.V512.IsSupported)
                return Gfni.V512.GaloisFieldMultiply(value, flags);
#endif
            return value & (Vector512<byte>.Zero - flags);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector512<byte> LessTimes(Vector512<byte> value, Vector512<byte> flags) => value ^ Times(value, flags);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector512<byte> TimesEither(Vector512<byte> value, Vector512<byte> flags, Vector512<byte> others) =>
            Times(value, flags | others);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector512<byte> LessTimesEither(Vector512<byte> value, Vector512<byte> flags, Vector512<byte> others) =>
            LessTimes(value, flags | others);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector512<byte> TimesLane(Vector512<byte> value, Vector512<byte> flags, int lane) =>
            Vector512.Create(default(NinoVectors256).TimesLane(value.GetLower(), flags.GetLower(), lane),
                default(NinoVectors256).TimesLane(value.GetUpper(), flags.GetUpper(), lane));

        // No step of this width joins: a permutation of two registers finds a line's flags (FlagLines).
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector512<byte> Join(Vector512<byte> v0, Vector512<byte> v1, Vector512<byte> v2, Vector512<byte> v3,
            Vector512<byte> last, int vectors) => v0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector512<byte> First(Vector128<byte> value) =>
            Avx512BW.IsSupported ? Avx512BW.BroadcastScalarToVector512(value) : Vector512.Create(value.ToScalar());

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector512<byte> LoadBefore(ref byte start, nuint at, nuint reach, nuint size)
        {
            if (reach != (nuint)Vector512<byte>.Count)
            {
                var lower = default(NinoVectors256).LoadBefore(ref start, at, reach, size).ToVector512Unsafe();
                return size < 64 ? lower : lower.WithUpper(Vector256.LoadUnsafe(ref start, 32 - reach + at));
            }

            // A whole vector, at whole 32-bit lanes: the run's first one rotated.
            var lanes = Vector512.Create(0u, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15) +
                Vector512.Create((uint)at / 4);
            return Permute(Load(ref start, 0), lanes.AsByte(), words: true);
        }

        /// <summary>
        /// The bytes of all of <paramref name="table"/> that <paramref name="index"/> names by the low six bits of each
        /// of its bytes (AVX-512 VBMI), or with <paramref name="words"/> the 32-bit lanes it names by the low four of each
        /// of its own (AVX-512F). In software without them, for the tests.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<byte> Permute(Vector512<byte> table, Vector512<byte> index, bool words)
        {
            if (words)
                return (Avx512F.IsSupported ? Avx512F.PermuteVar16x32(table.AsUInt32(), index.AsUInt32())
                    : Vector512.Shuffle(table.AsUInt32(), index.AsUInt32() & Vector512.Create(15u))).AsByte();
            return Avx512Vbmi.IsSupported ? Avx512Vbmi.PermuteVar64x8(table, index)
                : Vector512.Shuffle(table, index & Vector512.Create((byte)63));
        }

        /// <summary><see cref="Permute"/> from two vectors, by one bit more of each index.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<byte> PermuteTwo(Vector512<byte> first, Vector512<byte> second, Vector512<byte> index,
            bool words)
        {
            if (words)
            {
                if (Avx512F.IsSupported)
                    return Avx512F.PermuteVar16x32x2(first.AsUInt32(), index.AsUInt32(), second.AsUInt32()).AsByte();
                var lane = index.AsUInt32() & Vector512.Create(31u);
                return (Vector512.Shuffle(first.AsUInt32(), lane) |
                        Vector512.Shuffle(second.AsUInt32(), lane - Vector512.Create(16u))).AsByte();
            }

            if (Avx512Vbmi.IsSupported)
                return Avx512Vbmi.PermuteVar64x8x2(first, index, second);
            var at = index & Vector512.Create((byte)127);
            return Vector512.Shuffle(first, at) | Vector512.Shuffle(second, at - Vector512.Create((byte)64));
        }

        /// <summary>Whether the zips of <typeparamref name="T"/> take one instruction: below 32 bits AVX-512 VBMI's.</summary>
        internal static bool Zips<T>() where T : unmanaged => ZipIndex<T>.Words || Avx512Vbmi.IsSupported;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Zip<T>(Vector512<byte> left, Vector512<byte> right, out Vector512<byte> low, out Vector512<byte> high)
            where T : unmanaged
        {
            low = PermuteTwo(left, right, ZipIndex<T>.Low, ZipIndex<T>.Words);
            high = PermuteTwo(left, right, ZipIndex<T>.High, ZipIndex<T>.Words);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Unzip<T>(Vector512<byte> low, Vector512<byte> high, out Vector512<byte> left, out Vector512<byte> right)
            where T : unmanaged
        {
            left = PermuteTwo(low, high, ZipIndex<T>.Even, ZipIndex<T>.Words);
            right = PermuteTwo(low, high, ZipIndex<T>.Odd, ZipIndex<T>.Words);
        }

        private static class ZipIndex<T> where T : unmanaged
        {
            internal static readonly Vector512<byte> Low = Index(split: false, 0), High = Index(split: false, 64);
            internal static readonly Vector512<byte> Even = Index(split: true, 0), Odd = Index(split: true, 64);

            internal static bool Words
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => Unsafe.SizeOf<T>() >= sizeof(uint);
            }

            private static Vector512<byte> Index(bool split, int from)
            {
                var bytes = Vector512.Create<byte>(
                    NinoSimd.PairMap(Unsafe.SizeOf<T>(), Unsafe.SizeOf<T>(), 128, split).AsSpan(from));
                return Words ? (Vector512.ShiftRightLogical(bytes.AsUInt32(), 2) & Vector512.Create(31u)).AsByte() : bytes;
            }
        }
    }
#endif
}
