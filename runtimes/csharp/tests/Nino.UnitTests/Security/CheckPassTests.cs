#if NET8_0_OR_GREATER && !NINO_CORE_NETSTANDARD
using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core.Internal;

namespace Nino.UnitTests
{
    /// <summary>
    /// The passes that check what they read (<see cref="NinoCheckPass"/>, <see cref="NinoMaskPass.ForSlots"/> and
    /// <see cref="NinoMaskPass.ForBoolSlots"/>) at every width: a valid run passes, and the same run with one field of one
    /// element invalid does not, wherever that lies. The widths a host has no vectors of run in software.
    /// </summary>
    [TestClass]
    [DoNotParallelize] // GuardedMemory is one for all tests.
    public class CheckPassTests
    {
        private const ulong MaxTicks = 3155378975999999999, Day = 864000000000, Kinds = 3ul << 62, High = 1ul << 63;
        private const uint MaxDay = 3652058;

        /// <summary>A field: its bits, its bound, the bits that are 0 in a valid one, and values at both edges.</summary>
        private sealed record Kind(int Size, ulong Mask, ulong Bound, ulong Tests, ulong[] Valid, ulong[] Invalid);

        private static readonly Kind
            Bool = new(1, 0xFE, 0, 0xFE, new ulong[] { 0, 1 }, new ulong[] { 2, 3, 16, 0x7F, 0x80, 0xFF }),
            DateTime = new(8, ~Kinds, MaxTicks, High, new ulong[] { 0, 1, MaxTicks, MaxTicks | Kinds, 1ul << 62 },
                new[] { MaxTicks + 1, ~Kinds, MaxTicks + 1 | Kinds, ulong.MaxValue }),
            DecimalFlags = new(4, 0x7FFF_FFFF, 28 << 16, 0x8000_FFFF, new ulong[] { 0, 1 << 16, 28 << 16, 0x801C_0000 },
                new ulong[] { 1, 0x8000, 29 << 16, 0xFF_0000, 0x0100_0000, 0x4000_0000, 0x001C_0001, 0xFFFF_FFFF }),
            DateOnly = new(4, uint.MaxValue, MaxDay, 0x8000_0000, new ulong[] { 0, 1, MaxDay },
                new ulong[] { MaxDay + 1, int.MaxValue, 0x8000_0000, uint.MaxValue }),
            TimeOnly = new(8, ulong.MaxValue, Day - 1, High, new ulong[] { 0, 1, Day - 1 },
                new ulong[] { Day, long.MaxValue, High, ulong.MaxValue });

        /// <summary>How to fill an element with valid data, what a copy makes of it, and each way to spoil it.</summary>
        private sealed record Layout(string Name, int Length, Action<byte[], int, Random> Fill, Action<byte[], int> Copied,
            Action<byte[], int, Random>[] Spoil);

        private delegate NinoVectorPass Factory(int widest);

        private static void Write(byte[] data, int at, int size, ulong value)
        {
            for (int b = 0; b < size; b++)
                data[at + b] = (byte)(value >> 8 * b);
        }

        private static ulong Any(ulong[] of, Random random) => of[random.Next(of.Length)];

        private static Layout Fields(int length, params (int At, Kind Kind)[] fields) =>
            new(length + ": " + string.Join(' ', fields.Select(f => f.At + "+" + f.Kind.Size)), length,
                (data, at, random) =>
                {
                    random.NextBytes(data.AsSpan(at, length));
                    foreach (var (offset, kind) in fields)
                        Write(data, at + offset, kind.Size, Any(kind.Valid, random));
                },
                null,
                fields.Select(f => (Action<byte[], int, Random>)((data, at, random) =>
                    Write(data, at + f.At, f.Kind.Size, Any(f.Kind.Invalid, random)))).ToArray());

        /// <summary>Slots as strict reads take them: (flag, value, size) each, and flags of the struct's own.</summary>
        private static Layout Slots(int length, int[] bools, params (int At, int Value, int Size)[] slots)
        {
            var spoil = new List<Action<byte[], int, Random>>();
            foreach (int flag in bools)
                spoil.Add((data, at, random) => data[at + flag] = (byte)Any(Bool.Invalid, random));
            foreach (var (flag, value, size) in slots)
            {
                spoil.Add((data, at, random) => data[at + flag] = (byte)Any(Bool.Invalid, random));
                if (value > flag + 1)
                    spoil.Add((data, at, random) =>
                        data[at + random.Next(flag + 1, value)] = (byte)(1 << random.Next(8)));
                spoil.Add((data, at, random) =>
                {
                    data[at + flag] = 0;
                    data.AsSpan(at + value, size).Clear();
                    data[at + value + random.Next(size)] = (byte)(1 << random.Next(8));
                });
            }

            return new Layout(length + ": " + string.Join(' ', slots) + (bools.Length == 0 ? "" : " and flags"), length,
                (data, at, random) =>
                {
                    random.NextBytes(data.AsSpan(at, length));
                    foreach (int flag in bools)
                        data[at + flag] = (byte)random.Next(2);
                    foreach (var (flag, value, size) in slots)
                    {
                        data.AsSpan(at + flag, value - flag).Clear();
                        data[at + flag] = (byte)random.Next(2);
                        if (data[at + flag] == 0)
                            data.AsSpan(at + value, size).Clear();
                    }
                }, null, spoil.ToArray());
        }

        private static readonly Layout BoolSlots = new("bool?", 2,
            (data, at, random) =>
            {
                data[at] = (byte)random.Next(2);
                data[at + 1] = data[at] == 0 ? (byte)random.Next(256) : (byte)random.Next(2);
            },
            (data, at) => data[at + 1] = data[at] == 0 ? (byte)0 : data[at + 1],
            new Action<byte[], int, Random>[]
            {
                (data, at, random) => data[at] = (byte)Any(Bool.Invalid, random),
                (data, at, random) => (data[at], data[at + 1]) = (1, (byte)Any(Bool.Invalid, random)),
            });

        [TestMethod]
        public void EveryFlagOfARunIsChecked()
        {
            foreach (int stride in new[] { 1, 2, 3, 4, 5, 6, 8, 12, 16, 20, 24, 28, 32, 40, 48, 56, 64, 72, 96 })
            {
                var layout = Fields(stride, (0, Bool));
                Check(layout, widest => NinoCheckPass.ForFlags<Checked>(stride, widest), false);
                Check(layout, widest => NinoCheckPass.ForFlags<CheckedCopy>(stride, widest), true);
            }
        }

        /// <summary>The entry that takes a pass or reads one by one: its runs may end with their last flag.</summary>
        [TestMethod]
        public void EveryFlagIsCheckedAtEveryStride()
        {
            var random = new Random(29);
            for (int stride = 1; stride <= 24; stride++)
            foreach (int count in new[] { 1, 2, 3, 4, 7, 8, 9, 63, 64, 65, 130, 200 })
            {
                var data = new byte[(count - 1) * stride + 1];
                random.NextBytes(data);
                for (int i = 0; i < count; i++)
                    data[i * stride] = (byte)Any(Bool.Valid, random);
                var run = GuardedMemory.AtEnd(data);
                if (run.IsEmpty)
                    run = data; // no pages here
                Assert.IsTrue(NinoChecks.ValidFlags(ref run[0], count, stride), $"{count} flags {stride} bytes apart");
                for (int i = 0; i < count; i++)
                {
                    byte valid = run[i * stride];
                    run[i * stride] = (byte)Any(Bool.Invalid, random);
                    Assert.IsFalse(NinoChecks.ValidFlags(ref run[0], count, stride),
                        $"{count} flags {stride} bytes apart: number {i} is invalid");
                    run[i * stride] = valid;
                }
            }
        }

        [TestMethod]
        public void EveryFieldOfARunIsChecked()
        {
            foreach (var (length, fields) in new (int, (int At, Kind Kind)[])[]
            {
                (8, new[] { (0, DateTime) }),
                (4, new[] { (0, DateOnly) }),
                (8, new[] { (0, TimeOnly) }),
                (16, new[] { (0, DecimalFlags) }),
                (12, new[] { (4, DateOnly) }),
                (12, new[] { (0, DecimalFlags), (4, DateOnly), (9, Bool) }),
                (24, new[] { (0, DateTime), (8, Bool), (9, Bool), (16, TimeOnly) }),
                (24, new[] { (4, DecimalFlags), (0, Bool), (1, Bool), (2, Bool), (3, Bool), (8, TimeOnly) }),
                (40, new[] { (0, DateOnly), (4, DateOnly), (8, DateTime), (16, DecimalFlags), (36, DateOnly) }),
                (48, new[] { (0, Bool), (7, Bool), (8, DateTime), (20, DecimalFlags), (40, TimeOnly) }),
                (20, new[] { (0, DateOnly), (16, DateOnly), (7, Bool) }),
                (64, new[] { (56, DateTime), (4, DateOnly) }),
            })
            {
                byte[] Table(Func<Kind, ulong> of)
                {
                    var table = new byte[length];
                    foreach (var (at, kind) in fields)
                        Write(table, at, kind.Size, of(kind));
                    return table;
                }

                byte[] mask = Table(k => k.Mask), bound = Table(k => k.Bound), tests = Table(k => k.Tests);
                var layout = Fields(length, fields);
                Check(layout, widest => NinoCheckPass.ForFields<Checked>(mask, bound, tests, widest), false);
                Check(layout, widest => NinoCheckPass.ForFields<CheckedCopy>(mask, bound, tests, widest), true);
            }
        }

        [TestMethod]
        public void EverySlotOfARunIsChecked()
        {
            var none = Array.Empty<int>();
            foreach (var (length, bools, slots) in new (int, int[], (int At, int Value, int Size)[])[]
            {
                (2, none, new[] { (0, 1, 1) }),
                (3, none, new[] { (0, 1, 2) }),
                (4, none, new[] { (0, 2, 2) }),
                (6, none, new[] { (0, 2, 4) }),
                (8, none, new[] { (0, 4, 4) }),
                (12, none, new[] { (0, 4, 8) }),
                (16, none, new[] { (0, 8, 8) }),
                (20, none, new[] { (0, 4, 16) }),
                (24, none, new[] { (0, 8, 16) }),
                (32, none, new[] { (0, 16, 16) }),
                (40, new[] { 7 }, new[] { (8, 16, 8), (24, 32, 8) }),
                (24, new[] { 16, 17 }, new[] { (0, 8, 8) }),
                (20, none, new[] { (0, 4, 4), (8, 12, 4) }),
                (8, none, new[] { (0, 1, 1), (2, 3, 1), (4, 6, 2) }),
                (48, new[] { 47 }, new[] { (0, 8, 8), (16, 24, 8) }),
            })
            {
                var tests = new byte[length];
                foreach (int flag in bools)
                    tests[flag] = NinoCheckPass.Flag;
                var absent = slots.SelectMany(s => new[] { s.At, s.Value, s.Size }).ToArray();
                var layout = Slots(length, bools, slots);
                bool any = Check(layout, widest => NinoMaskPass.ForSlots<Compared>(tests, absent, widest), false);
                Check(layout, widest => NinoMaskPass.ForSlots<ComparedCopy>(tests, absent, widest), true);
                Assert.AreEqual(NinoSimd.Shuffles, any, layout.Name);
            }

            Check(BoolSlots, NinoMaskPass.ForBoolSlots<Checked>, false);
            Check(BoolSlots, NinoMaskPass.ForBoolSlots<CheckedChange>, true);
        }

        [TestMethod]
        public void SlotsOneFlagDoesNotTellHaveNoPass()
        {
            // A nullable inside another's value, and a checked field there.
            Assert.IsNull(NinoMaskPass.ForSlots<Compared>(new byte[16], new[] { 0, 4, 12, 4, 8, 8 }, 16));
            Assert.IsNull(NinoMaskPass.ForSlots<Compared>(new byte[16], new[] { 4, 8, 8, 0, 4, 12 }, 16));
            var tests = new byte[16];
            tests[8] = NinoCheckPass.Flag;
            Assert.IsNull(NinoMaskPass.ForSlots<Compared>(tests, new[] { 0, 4, 12 }, 16));
        }

        /// <summary>Whether <paramref name="factory"/> has a pass for the layout at any width; each is checked.</summary>
        private static bool Check(Layout layout, Factory factory, bool copies)
        {
            bool any = false;
            foreach (int widest in new[] { 16, 32, 64 })
                if (factory(widest) is { } pass)
                {
                    any = true;
                    Check(layout, pass, widest, copies);
                }

            return any;
        }

        private static void Check(Layout layout, NinoVectorPass pass, int widest, bool copies)
        {
            var random = new Random(23);
            int length = layout.Length, least = (Math.Max(pass.Least, 16) + length - 1) / length;
            // Every count to two rounds, of seven vectors at most, then some long enough to have them on a boundary.
            int counts = Math.Min(2 * 7 * 64 / length + 3, 80), longest = Math.Max(least, 1500 / length);
            for (int c = 0; c < counts + 6; c++)
            {
                int count = c < counts ? least + c : longest + c - counts;
                int total = count * length, to = random.Next(64), from = random.Next(64);
                var source = new byte[from + total];
                for (int e = 0; e < count; e++)
                    layout.Fill(source, from + e * length, random);
                string name = $"{pass.GetType().GetGenericArguments()[0].Name}, {layout.Name}, {widest}-byte vectors, " +
                              $"{count} elements, {from} to {to}";
                var expected = source.AsSpan(from).ToArray();
                for (int e = 0; e < count && layout.Copied != null; e++)
                    layout.Copied(expected, e * length);
                Assert.IsTrue(Run(source, name), name);

                // One bad field at a time: in each of the first and last elements, and some between.
                for (int e = 0; e < count; e += e < 9 || e > count - 10 ? 1 : random.Next(1, 12))
                {
                    var spoil = layout.Spoil[random.Next(layout.Spoil.Length)];
                    var bad = (byte[])source.Clone();
                    spoil(bad, from + e * length, random);
                    Assert.IsFalse(Run(bad, null), $"{name}: element {e} is invalid");
                }

                bool Run(byte[] data, string valid)
                {
                    var run = data.AsSpan(from);
                    if (valid != null)
                    {
                        Assert.IsTrue(RunOn(GuardedMemory.AtEnd(run), valid), valid + ", at the end of a page");
                        Assert.IsTrue(RunOn(GuardedMemory.AtStart(run), valid), valid + ", at the start of a page");
                    }

                    return RunOn(run, valid);
                }

                bool RunOn(Span<byte> run, string valid)
                {
                    if (run.IsEmpty)
                        return true; // GuardedMemory has no pages here
                    if (!copies)
                        return pass.Valid(ref run[0], (nuint)total);
                    var destination = new byte[to + total + 70];
                    destination.AsSpan().Fill(0xAB);
                    bool passed = pass.TryCopy(ref destination[to], ref run[0], (nuint)total);
                    if (valid != null)
                        Assert.IsTrue(destination.AsSpan(to, total).SequenceEqual(expected), valid + ": the copy");
                    Assert.AreEqual(-1, destination.AsSpan(0, to).IndexOfAnyExcept((byte)0xAB), name + ": before it");
                    Assert.AreEqual(-1, destination.AsSpan(to + total).IndexOfAnyExcept((byte)0xAB), name + ": behind it");
                    return passed;
                }
            }
        }
    }
}
#endif
