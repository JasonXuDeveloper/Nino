using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
#if NET8_0_OR_GREATER
using System.Numerics;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using Nino.Core.CompilerServices;
#endif

namespace Nino.Core.Internal
{
    /// <summary>
    /// The fields of a raw type that can hold bytes no constructor makes (<see cref="NinoLayout.ValueChecks"/>), and
    /// how runs of its values are checked in <see cref="NinoSettings.Untrusted"/> mode: one field at a time over every
    /// value, its test branch-free and accumulated, so the loop has one branch (where each value used to take a switch
    /// per field); on .NET 8 and later, runs of at least a vector as whole vectors, each lane's field masked and
    /// tested against its bound by masks repeated with the values' period (<see cref="Plan"/>), where the fields lie on
    /// lanes of their size and are dense enough for that to take half the work.
    /// </summary>
    internal sealed class NinoValueChecks
    {
        // Kinds: bool (0 or 1); DateTime: the ticks of its 64 bits (the top two are its kind), at most
        // DateTime.MaxValue's; decimal: flags first in every runtime's decimal, the sign (bit 31), the scale (bits 16
        // to 23, at most 28), nothing else; DateOnly: day numbers up to DateOnly.MaxValue's; TimeOnly: ticks below one day;
        // DateTimeOffset (its fields where ValueViews found them): an offset of at most 14 hours, and a UTC and a local
        // time that are both valid dates, as its constructor requires.
        // NinoNullable<T> (Presence, with T's size in the bits above KindBits): a presence of 0 or 1 in its first byte
        // and zeros in its others, and a value of zeros where the presence is 0 (GetValueOrDefault returns it).
        public const int Bool = 1, DateTime = 2, Decimal = 3, DateOnly = 4, TimeOnly = 5, DateTimeOffset = 6,
            Presence = 7, Slot = 8;

        /// <summary>The bits of a kind; a <see cref="Presence"/> keeps T's size above them.</summary>
        public const int KindBits = 8;
        private const int MaxOffsetMinutes = 14 * 60;

        private const ulong DateTimeTicksMask = 0x3FFF_FFFF_FFFF_FFFF;
        private const ulong MaxDateTimeTicks = 3155378975999999999;
        private const uint DecimalBits = 0x7F00_FFFF, DecimalScale = 0x00FF_0000, MaxDecimalScale = 28 << 16;
        private const uint MaxDayNumber = 3652058;
        private const ulong MaxTimeTicks = 864000000000 - 1;

        /// <summary>(offset in memory, kind) pairs.</summary>
        private readonly int[] _pairs;

        private readonly int[] _slots;

        public NinoValueChecks(int[] pairs, int[] slots = null)
        {
            _pairs = pairs;
            _slots = slots;
        }

        /// <summary>
        /// Checks <paramref name="count"/> values of <paramref name="type"/> in memory (or in the data, where it lays
        /// them out the same), <paramref name="stride"/> bytes apart, at <paramref name="first"/>: invalid data throws
        /// <see cref="NinoDataException"/>.
        /// </summary>
        public void Check(ref byte first, int count, int stride, Type type)
        {
#if NET8_0_OR_GREATER
            // Whole strides as vectors, but not the last value's: the run need not hold a stride past it (the values
            // of raw pairs end a key before the next pair, maybe the data's last byte). It takes the scalar loops.
            int whole = count - 1;
            // A single Arm64 vector does not repay building and dispatching a plan on first use.
            int minimumBytes = Vector<byte>.Count + (NinoSimd.HasArm64 ? 1 : 0);
            if (Vector.IsHardwareAccelerated && (long)whole * stride >= minimumBytes &&
                PlanFor(stride) is { } plan && plan.Valid<CheckOnly>(ref first, ref first, whole * stride))
            {
                CheckFields(ref Unsafe.Add(ref first, whole * stride), 1, stride, type);
                return;
            }
#endif
            CheckFields(ref first, count, stride, type);
        }

        /// <summary><see cref="Check"/> a field at a time (where an invalid one is found and named).</summary>
        private void CheckFields(ref byte first, int count, int stride, Type type)
        {
            for (int i = 0; i < _pairs.Length; i += 2)
            {
                ref byte field = ref Unsafe.Add(ref first, _pairs[i]);
                if (!Valid(ref field, count, stride, _pairs[i + 1]))
                    NinoThrow.InvalidValue(type, _pairs[i]);
            }
        }

        /// <summary>Whether the field of <paramref name="kind"/> at <paramref name="field"/> is valid in each of <paramref name="count"/> values.</summary>
        private bool Valid(ref byte field, int count, int stride, int kind)
        {
            // Each test branch-free, or-ed in (bad is non-zero once one fails), one branch per loop.
            ulong bad = 0;
            ref byte at = ref field;
            switch (kind & ((1 << KindBits) - 1))
            {
                case Bool:
                    for (int n = count; n > 0; n--, at = ref Unsafe.Add(ref at, stride))
                        bad |= at;
                    return (bad & 0xFE) == 0;
                case Presence:
                    int size = kind >> KindBits;
                    return NinoChecks.ValidSlots(ref field, count, stride, size, size);
                case Slot:
                    int slot = kind >> KindBits;
                    return NinoChecks.ValidSlots(ref field, count, stride, _slots[slot + 1] - _slots[slot],
                        _slots[slot + 2]);
                case DateTime:
                    // Both sides below 2^62: the difference wraps past 2^63 exactly when the ticks are past the maximum.
                    for (int n = count; n > 0; n--, at = ref Unsafe.Add(ref at, stride))
                        bad |= MaxDateTimeTicks - (Unsafe.ReadUnaligned<ulong>(ref at) & DateTimeTicksMask);
                    return bad >> 63 == 0;
                case Decimal:
                    for (int n = count; n > 0; n--, at = ref Unsafe.Add(ref at, stride))
                    {
                        uint flags = Unsafe.ReadUnaligned<uint>(ref at);
                        bad |= flags & DecimalBits | (ulong)((long)MaxDecimalScale - (flags & DecimalScale)) >> 63;
                    }

                    return bad == 0;
                case DateOnly:
                    for (int n = count; n > 0; n--, at = ref Unsafe.Add(ref at, stride))
                        bad |= (ulong)((long)MaxDayNumber - Unsafe.ReadUnaligned<uint>(ref at));
                    return bad >> 63 == 0;
                case DateTimeOffset:
                    // Rare (a DateTimeOffset inside a raw struct): one value at a time.
                    for (int n = count; n > 0; n--, at = ref Unsafe.Add(ref at, stride))
                    {
                        ulong utc = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref at, ValueViews.DateTimeOffsetUtc));
                        ref byte offset = ref Unsafe.Add(ref at, ValueViews.DateTimeOffsetMinutes);
                        long minutes = ValueViews.DateTimeOffsetMinutesSize == 4
                            ? Unsafe.ReadUnaligned<int>(ref offset)
                            : Unsafe.ReadUnaligned<short>(ref offset);
                        if ((ulong)(minutes + MaxOffsetMinutes) > 2 * MaxOffsetMinutes || utc > MaxDateTimeTicks ||
                            (ulong)((long)utc + minutes * System.TimeSpan.TicksPerMinute) > MaxDateTimeTicks)
                            return false;
                    }

                    return true;
                default:
                    // Ticks of 2^63 and more fail as well: unsigned, any carry out is caught by the second term.
                    for (int n = count; n > 0; n--, at = ref Unsafe.Add(ref at, stride))
                    {
                        ulong ticks = Unsafe.ReadUnaligned<ulong>(ref at);
                        bad |= (MaxTimeTicks - ticks) | ticks;
                    }

                    return bad >> 63 == 0;
            }
        }

#if NET8_0_OR_GREATER
        private readonly struct CheckOnly { }
        private readonly struct Copy { }

        internal bool TryCopyVectorPresence(ref byte first, ref byte destination, int count, int stride)
        {
            if (_pairs.Length != 2 || _pairs[0] != 0 || !BitConverter.IsLittleEndian)
                return false;

            if (count <= 4 && stride == 32 && _pairs[1] == (Presence | (16 << KindBits)) && Vector128.IsHardwareAccelerated)
                return NinoChecks.CopyVectorSlots(ref first, ref destination, count, 16, strict: true);
            return count <= 4 && stride == 16 && _pairs[1] == (Presence | (8 << KindBits)) &&
                   (AdvSimd.Arm64.IsSupported || Sse2.IsSupported) &&
                   NinoChecks.CopySlots16(ref first, ref destination, count, 8);
        }

        // Whole array slots are readable, including the final slot. The caller owns an unpublished destination.
        internal bool TryCopy(ref byte first, ref byte destination, int bytes, int stride) =>
            Vector.IsHardwareAccelerated && PlanFor(stride) is { Passes.Length: 1 } plan &&
            plan.Valid<Copy>(ref first, ref destination, bytes);

        // The plan of the last stride checked (one per type in practice: its size, or a pair's): replaced whole, so a
        // race only builds it twice. Plan.None where the fields do not lie on lanes of their size.
        private Plan _plan;

        private Plan PlanFor(int stride)
        {
            var plan = _plan;
            if (plan == null || plan.Stride != stride)
                _plan = plan = Plan.Create(_pairs, stride);
            return plan.Passes == null ? null : plan;
        }

        /// <summary>
        /// The vector form of the checks for one stride: passes over the values' bytes as lanes of 1, 4 or 8 bytes,
        /// each lane masked and tested against its bound (<see cref="Test{T}"/>), from two tables repeated with the
        /// period of the values and the vectors (lcm(stride, vector width) bytes, one vector more for the last,
        /// overlapping one). Lanes without a field are masked to zero against a bound of zero. A field takes a pass of
        /// its size (its offset and the stride multiples of it). The sign-bit checks of DateOnly and TimeOnly
        /// start in a separate pass, which the plan can merge after choosing the vector path.
        /// </summary>
        private sealed class Plan
        {
            private const int MaxPeriod = 4096;

            public readonly int Stride;
            public readonly Pass[] Passes;
            private readonly int _period;

            private Plan(int stride, Pass[] passes, int period)
            {
                Stride = stride;
                Passes = passes;
                _period = period;
            }

            public static Plan Create(int[] pairs, int stride)
            {
                int width = Vector<byte>.Count;
                int period = stride / Gcd(stride, width) * width;
                var passes = new List<Pass>();
                if (stride <= 0 || period > MaxPeriod)
                    return new Plan(stride, null, 0);
                // Bools last: each joins a wider pass where it can (AddBool).
                for (int i = 0; i < pairs.Length; i += 2)
                {
                    int offset = pairs[i];
                    switch (pairs[i + 1] & ((1 << KindBits) - 1))
                    {
                        case Bool:
                            break;
                        case Presence:
                        case Slot:
                            passes.Add(null); // the value's bytes depend on its presence: the scalar loop
                            break;
                        case DateTime:
                            Add(passes, 8, offset, stride, period, DateTimeTicksMask, MaxDateTimeTicks);
                            break;
                        case Decimal:
                            Add(passes, 4, offset, stride, period, DecimalBits, 0);
                            Add(passes, 4, offset, stride, period, DecimalScale, MaxDecimalScale);
                            break;
                        case DateOnly:
                            Add(passes, 4, offset, stride, period, int.MaxValue, MaxDayNumber);
                            Add(passes, 4, offset, stride, period, 1u << 31, 0);
                            break;
                        case DateTimeOffset:
                            passes.Add(null); // no vector form: the scalar loop
                            break;
                        default:
                            Add(passes, 8, offset, stride, period, long.MaxValue, MaxTimeTicks);
                            Add(passes, 8, offset, stride, period, 1ul << 63, 0);
                            break;
                    }
                }

                for (int i = 0; i < pairs.Length; i += 2)
                    if (pairs[i + 1] == Bool)
                        AddBool(passes, pairs[i], stride, period);

                // Each pass costs about what one field of one value costs the scalar loop, per vector of bytes: worth it
                // where the fields are dense, at half the scalar work or less (DateTime[]: 415 ns a thousand instead of
                // 895; a 24-byte struct with a DateTime and a bool, two passes: 1,616 instead of 1,526, and the bool in
                // the DateTime's pass, one: 830 instead of 1,300; a 48-byte one with six fields, five passes: 9,849
                // instead of 5,658; AVX-512 Xeon, 32-byte vectors).
                if (passes.Contains(null) || 2 * passes.Count * stride > pairs.Length / 2 * width)
                    return new Plan(stride, null, period);

                FoldSignPasses(passes, period);
                return new Plan(stride, passes.ToArray(), period);
            }

            // Fuse checks of just the sign bit into a preceding pass of the same lane size.
            // Run after the density check so this does not introduce vectors into scalar layouts.
            private static void FoldSignPasses(List<Pass> passes, int period)
            {
                for (int i = passes.Count - 1; i > 0; i--)
                {
                    var upper = passes[i];
                    var lower = passes[i - 1];
                    if (upper.Size == 1 || upper.Size != lower.Size)
                        continue;

                    bool signsOnly = true;
                    for (int at = 0; at < period; at++)
                    {
                        byte mask = upper.Masks[at];
                        if (upper.Bounds[at] != 0 ||
                            (mask != 0 && (mask != 0x80 || at % upper.Size != upper.Size - 1)))
                        {
                            signsOnly = false;
                            break;
                        }
                    }

                    if (!signsOnly)
                        continue;

                    for (int at = 0; at < lower.Masks.Length; at++)
                        lower.Masks[at] |= upper.Masks[at];
                    lower.FullRange = true;
                    passes.RemoveAt(i);
                }
            }

            /// <summary>
            /// Adds the bool at <paramref name="offset"/> to a pass of wider lanes where its lane holds only tests against
            /// a bound of zero (its masked bits must be zero: a bool's 0xFE, which any lane size tests the same way while
            /// the lane's sign bit stays out of every mask), else to a pass of bytes. A 24-byte struct with a DateTime
            /// and a bool is then one pass, not two, and takes the vector form.
            /// </summary>
            private static void AddBool(List<Pass> passes, int offset, int stride, int period)
            {
                foreach (var p in passes)
                    if (p != null && p.Size > 1 && p.Joins(offset, stride, period))
                    {
                        for (int at = offset; at < p.Masks.Length; at += stride)
                            p.Masks[at] = 0xFE;
                        return;
                    }

                Add(passes, 1, offset, stride, period, 0xFE, 0);
            }

            /// <summary>
            /// Sets the lanes of the field at <paramref name="offset"/> in the first pass of <paramref name="size"/>-byte
            /// lanes where they are free (a new one otherwise); null where the field does not lie on such lanes.
            /// </summary>
            private static void Add(List<Pass> passes, int size, int offset, int stride, int period, ulong mask,
                ulong bound)
            {
                if (offset % size != 0 || stride % size != 0)
                {
                    passes.Add(null);
                    return;
                }

                Pass pass = null;
                foreach (var p in passes)
                    if (p != null && p.Size == size && p.Free(offset, stride, period))
                    {
                        pass = p;
                        break;
                    }

                if (pass == null)
                    passes.Add(pass = new Pass(size, period + Vector<byte>.Count));
                for (int at = offset; at < pass.Masks.Length; at += stride)
                {
                    pass.Set(pass.Masks, at, mask);
                    pass.Set(pass.Bounds, at, bound);
                }
            }

            /// <summary>Whether every value in the <paramref name="length"/> bytes at <paramref name="first"/> passes.</summary>
            public bool Valid<TMode>(ref byte first, ref byte destination, int length)
            {
                foreach (var pass in Passes)
                {
                    bool valid = pass.Size switch
                    {
                        1 => Valid<byte, Masked, TMode>(ref first, ref destination, length, pass),
                        4 => (NinoSimd.HasArm64 || pass.FullRange)
                            ? Valid<uint, FullRange, TMode>(ref first, ref destination, length, pass)
                            : Valid<uint, Masked, TMode>(ref first, ref destination, length, pass),
                        _ => (NinoSimd.HasArm64 || pass.FullRange)
                            ? Valid<ulong, FullRange, TMode>(ref first, ref destination, length, pass)
                            : Valid<ulong, Masked, TMode>(ref first, ref destination, length, pass),
                    };
                    if (!valid)
                        return false;
                }

                return true;
            }

            private readonly struct Masked { }
            private readonly struct FullRange { }

            private bool Valid<T, TRange, TMode>(ref byte first, ref byte destination, int length, Pass pass)
                where T : unmanaged
            {
                int width = Vector<byte>.Count;
                ref byte masks = ref NinoUnsafe.GetArrayDataReference(pass.Masks);
                ref byte bounds = ref NinoUnsafe.GetArrayDataReference(pass.Bounds);
                var bad = Vector<T>.Zero;
                int period = _period;
                int phase = 0;
                int last = length - width;
                for (int at = 0; at <= last; at += width)
                {
                    var value = Load<T>(ref first, at);
                    if (typeof(TMode) == typeof(Copy))
                        Unsafe.WriteUnaligned(ref Unsafe.Add(ref destination, at), value);
                    bad |= Test<T, TRange>(value, ref masks, ref bounds, phase);
                    phase += width;
                    if (phase == period)
                        phase = 0;
                }

                // Back up from the next vector's phase to the overlapping last vector.
                int tail = length & (width - 1);
                if (tail != 0)
                {
                    int tailPhase = phase + tail - width;
                    // Backing up can cross at most one period boundary.
                    tailPhase += period & (tailPhase >> 31);
                    var value = Load<T>(ref first, last);
                    if (typeof(TMode) == typeof(Copy))
                        Unsafe.WriteUnaligned(ref Unsafe.Add(ref destination, last), value);
                    bad |= Test<T, TRange>(value, ref masks, ref bounds, tailPhase);
                }
                // Arm64 comparisons already produce whole-lane masks.
                if (Unsafe.SizeOf<T>() == 1 || NinoSimd.HasArm64)
                    return bad == Vector<T>.Zero;
                // Wider lanes: their sign bits.
                return (Vector.AsVectorUInt64(bad) & new Vector<ulong>(Unsafe.SizeOf<T>() == 4
                    ? 0x8000_0000_8000_0000
                    : 0x8000_0000_0000_0000)) == Vector<ulong>.Zero;
            }

            /// <summary>
            /// Lanes of one byte: the bits of the mask, which a valid byte never has. Wider lanes: the bound less the
            /// masked lane, whose sign bit is set exactly when the lane is past the bound (masks and bounds below the
            /// sign bit, or a mask of the sign bit alone and a bound of zero). Arm64 has a native unsigned compare.
            /// On x64 use subtraction and OR because unsigned comparison takes several instructions.
            /// </summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static Vector<T> Test<T, TRange>(Vector<T> value, ref byte masks, ref byte bounds, int phase)
                where T : unmanaged
            {
                var masked = value & Load<T>(ref masks, phase);
                if (Unsafe.SizeOf<T>() == 1)
                    return masked;

                var bound = Load<T>(ref bounds, phase);
                if (NinoSimd.HasArm64)
                    return Vector.GreaterThan(masked, bound);
                if (typeof(TRange) == typeof(FullRange))
                {
                    // Test the high bit and the bounded low bits in the same pass.
                    var lowMask = Vector.As<ulong, T>(new Vector<ulong>(Unsafe.SizeOf<T>() == 4
                        ? 0x7FFF_FFFF_7FFF_FFFFUL
                        : 0x7FFF_FFFF_FFFF_FFFFUL));
                    return (bound - (masked & lowMask)) | masked;
                }

                return bound - masked;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static Vector<T> Load<T>(ref byte source, int at) where T : unmanaged =>
                Unsafe.ReadUnaligned<Vector<T>>(ref Unsafe.Add(ref source, at));

            private static int Gcd(int a, int b) => b == 0 ? a : Gcd(b, a % b);
        }

        /// <summary>One pass of <see cref="Plan"/>: lanes of <see cref="Size"/> bytes, their masks and bounds.</summary>
        private sealed class Pass
        {
            public readonly int Size;
            public readonly byte[] Masks, Bounds;
            public bool FullRange;

            public Pass(int size, int length)
            {
                Size = size;
                Masks = new byte[length];
                Bounds = new byte[length];
            }

            /// <summary>Whether no field has the lanes at <paramref name="offset"/> of each value yet.</summary>
            public bool Free(int offset, int stride, int period)
            {
                for (int at = offset; at < period; at += stride)
                    for (int b = 0; b < Size; b++)
                        if (Masks[at + b] != 0)
                            return false;
                return true;
            }

            /// <summary>
            /// Whether the byte at <paramref name="offset"/> of each value can take a bool's mask in this pass: its lane
            /// (aligned to <see cref="Size"/>, the stride a multiple of it) has no bound and no mask on that byte or on
            /// the lane's sign bit, and the byte is not the lane's top one (whose mask would hold the sign bit).
            /// </summary>
            public bool Joins(int offset, int stride, int period)
            {
                int lane = offset - offset % Size;
                if (stride % Size != 0 || offset - lane == Size - 1)
                    return false;
                for (int at = lane; at < period; at += stride)
                {
                    for (int b = 0; b < Size; b++)
                        if (Bounds[at + b] != 0)
                            return false;
                    if (Masks[at + offset - lane] != 0 || (Masks[at + Size - 1] & 0x80) != 0)
                        return false;
                }

                return true;
            }

            public void Set(byte[] table, int at, ulong value)
            {
                for (int b = 0; b < Size && at + b < table.Length; b++)
                    table[at + b] = (byte)(value >> (8 * b));
            }
        }
#endif
    }
}
