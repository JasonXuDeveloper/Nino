using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace Nino.Core.Internal
{
    /// <summary>
    /// The fields of a raw type that can hold bytes no constructor makes (<see cref="NinoLayout.ValueChecks"/>), and
    /// how runs of its values are checked in <see cref="NinoSettings.Untrusted"/> mode: whole vectors of every field at
    /// once where a pass over the bytes takes them (<see cref="Plan"/>), else one field at a time over every value, its
    /// test branch-free and accumulated, so that the loop has one branch.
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
        private const int KindMask = (1 << KindBits) - 1;
        private const int MaxOffsetMinutes = 14 * 60;

        private const ulong DateTimeTicksMask = 0x3FFF_FFFF_FFFF_FFFF;
        private const ulong MaxDateTimeTicks = 3155378975999999999;
        private const uint DecimalBits = 0x7F00_FFFF, DecimalScale = 0x00FF_0000, MaxDecimalScale = 28 << 16;
        private const uint MaxDayNumber = 3652058;
        private const ulong MaxTimeTicks = 864000000000 - 1;

        /// <summary>(offset in memory, kind) pairs.</summary>
        private readonly int[] _pairs;

        private readonly int[] _slots;

        /// <summary>The bytes of a value, which may lie further apart (<see cref="Check"/>).</summary>
        private readonly int _size;

        public NinoValueChecks(int[] pairs, int size, int[] slots = null)
        {
            _pairs = pairs;
            _size = size;
            _slots = slots;
        }

        /// <summary>
        /// Checks <paramref name="count"/> values of <paramref name="type"/> in memory (or in the data, where it lays
        /// them out the same), <paramref name="stride"/> bytes apart, at <paramref name="first"/>: invalid data throws
        /// <see cref="NinoDataException"/>.
        /// </summary>
        public void Check(ref byte first, int count, int stride, Type type)
        {
            int[] pairs = _pairs;
#if NET8_0_OR_GREATER
            if ((long)(count - 1) * stride > LeastPassed)
            {
                // Whole strides, so not the last value's where something lies between them: the run need not hold a stride
                // past it (the values of raw pairs end a key before the next pair, maybe the data's last byte).
                int whole = stride == _size ? count : count - 1;
                var plan = PlanFor(stride);
                if (plan.Passes(ref first, (long)whole * stride))
                {
                    if (whole != count)
                        CheckFields(pairs, ref Unsafe.Add(ref first, (nint)whole * stride), 1, stride, type);
                    pairs = plan.Left;
                    count = whole;
                }
            }
#endif
            CheckFields(pairs, ref first, count, stride, type);
        }

        /// <summary><see cref="Check"/> a field at a time, where an invalid one is found and named.</summary>
        private void CheckFields(int[] pairs, ref byte first, int count, int stride, Type type)
        {
            for (int i = 0; i < pairs.Length; i += 2)
            {
                if (!Valid(ref Unsafe.Add(ref first, pairs[i]), count, stride, pairs[i + 1]))
                    NinoThrow.InvalidValue(type, pairs[i]);
            }
        }

        /// <summary>Whether the field of <paramref name="kind"/> at <paramref name="field"/> is valid in each of <paramref name="count"/> values.</summary>
        private bool Valid(ref byte field, int count, int stride, int kind)
        {
            // Each test branch-free, or-ed in (bad is non-zero once one fails), one branch per loop.
            ulong bad = 0;
            ref byte at = ref field;
            switch (kind & KindMask)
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
        /// <summary>The bytes up to which a run is not worth a plan and a call.</summary>
        private const int LeastPassed = 16;

        /// <summary>
        /// Copies the <paramref name="bytes"/> of an array's values to storage nobody else has yet; false for invalid ones,
        /// and where no pass both copies and checks them.
        /// </summary>
        internal bool TryCopy(ref byte first, ref byte destination, int bytes, int stride) =>
            PlanFor(stride).Copy is { } pass && bytes >= pass.Least &&
            pass.TryCopy(ref destination, ref first, (nuint)bytes);

        // The plan of the last stride checked (one per type in practice: its size, or a pair's): replaced whole, so a
        // race only builds it twice.
        private Plan _plan;

        private Plan PlanFor(int stride)
        {
            var plan = _plan;
            return plan != null && plan.Stride == stride ? plan : _plan = new Plan(_pairs, _slots, stride);
        }

        /// <summary>Whether a check is of a flag and the value it keeps, not of a field's own bits.</summary>
        private static bool IsSlot(int kind) => (kind & KindMask) is Presence or Slot;

        /// <summary>
        /// The passes over values one stride apart: one checks every flag with the value it keeps, one all other fields, and
        /// one copies on the way where either does it all. Null where the scalar loops do these fields: a
        /// <see cref="DateTimeOffset"/>, fields across lanes of their size or over each other, too few for their bytes.
        /// </summary>
        private sealed class Plan
        {
            public readonly int Stride;

            /// <summary>The checks no pass does.</summary>
            public readonly int[] Left;

            public readonly NinoVectorPass Copy;
            private readonly NinoVectorPass _slots, _fields;
            private readonly long _least = long.MaxValue;

            /// <summary>Whether there is a pass, for as many bytes, and all it checks is valid.</summary>
            public bool Passes(ref byte first, long bytes) =>
                bytes >= _least && _slots?.Valid(ref first, (nuint)bytes) != false &&
                _fields?.Valid(ref first, (nuint)bytes) != false;

            public Plan(int[] pairs, int[] slots, int stride)
            {
                Stride = stride;
                int widest = NinoVectorPass.Widest;
                if (widest == 0 || stride <= 0 || !BitConverter.IsLittleEndian)
                    return;
                byte[] mask = new byte[stride], bound = new byte[stride], tests = new byte[stride];
                var absent = new List<int>();
                int fields = 0;
                bool apart = true, bounded = false;
                for (int i = 0; i < pairs.Length; i += 2)
                {
                    int at = pairs[i], above = pairs[i + 1] >> KindBits;
                    if (IsSlot(pairs[i + 1]))
                    {
                        bool presence = (pairs[i + 1] & KindMask) == Presence;
                        absent.Add(at);
                        absent.Add(at + (presence ? above : slots[above + 1] - slots[above]));
                        absent.Add(presence ? above : slots[above + 2]);
                        continue;
                    }

                    fields++;
                    bounded |= pairs[i + 1] != Bool;
                    apart &= pairs[i + 1] switch
                    {
                        Bool => Set(at, 1, NinoCheckPass.Flag, 0, NinoCheckPass.Flag),
                        DateTime => Set(at, 8, DateTimeTicksMask, MaxDateTimeTicks, 1ul << 63),
                        // The sign may be set: it is masked out, and what a scale past its bound leaves is tested in it.
                        Decimal => Set(at, 4, DecimalBits | DecimalScale, MaxDecimalScale, 1u << 31 | DecimalBits),
                        DateOnly => Set(at, 4, uint.MaxValue, MaxDayNumber, 1u << 31),
                        TimeOnly => Set(at, 8, ulong.MaxValue, MaxTimeTicks, 1ul << 63),
                        _ => false,
                    };
                }

                if (absent.Count != 0)
                    _slots = NinoMaskPass.ForSlots<Compared>(new byte[stride], absent.ToArray(), widest);
                // Under half a field to a vector of 32 bytes, the vectors take longer than the loop over each field.
                bool passed = apart && fields != 0 && 2 * stride <= fields * Math.Min(widest, 32);
                if (!bounded)
                    mask = bound = null;
                if (passed)
                    _fields = NinoCheckPass.ForFields<Checked>(mask, bound, tests, widest);
                if ((_slots ?? _fields) != null)
                    _least = Math.Max(_slots?.Least ?? 0, _fields?.Least ?? 0);
                if (fields == 0)
                    Copy = NinoMaskPass.ForSlots<ComparedCopy>(new byte[stride], absent.ToArray(), widest);
                else if (passed && absent.Count == 0)
                    Copy = NinoCheckPass.ForFields<CheckedCopy>(mask, bound, tests, widest);
                var left = new List<int>();
                for (int i = 0; i < pairs.Length; i += 2)
                    if ((IsSlot(pairs[i + 1]) ? _slots : _fields) == null)
                        left.AddRange(new[] { pairs[i], pairs[i + 1] });
                Left = left.ToArray();

                bool Set(int at, int size, ulong kept, ulong most, ulong tested)
                {
                    if (at % size != 0 || stride % size != 0)
                        return false;
                    for (int b = 0; b < size; b++, at++)
                    {
                        if (tests[at] != 0 || mask[at] != 0)
                            return false;
                        mask[at] = (byte)(kept >> 8 * b);
                        bound[at] = (byte)(most >> 8 * b);
                        tests[at] = (byte)(tested >> 8 * b);
                    }

                    return true;
                }
            }
        }
#endif
    }
}
