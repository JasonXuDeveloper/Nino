#if NET8_0_OR_GREATER && !NINO_CORE_NETSTANDARD
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core.Internal;

namespace Nino.UnitTests
{
    /// <summary>
    /// The copies that clear padding and the values of absent nullables (<see cref="NinoMaskPass"/>), each step at every
    /// width, against a loop over the bytes. The widths a host has no vectors of run in software.
    /// </summary>
    [TestClass]
    [DoNotParallelize] // GuardedMemory is one for all tests.
    public class MaskPassTests
    {
        /// <summary>The step of a <see cref="NinoLinesPass{TStep}"/> with its results joined to whole lines.</summary>
        private const string Lines = nameof(NinoLinesPass<FlagsWithin<Vector512<byte>, NinoVectors512>>);

        /// <summary>Behind the name of a step whose rounds start with a vector under no flag, and have it third too.</summary>
        private const string PlainFirst = " " + nameof(TwoTablesBehindPlainFirst),
            PlainThird = " " + nameof(TwoTablesBehindPlainThird);

        private sealed record Layout(string Name, byte[] Mask, int[] Absent);

        /// <summary>A <c>T?</c>: its flag, then the value from <paramref name="offset"/> on, without the bytes of
        /// <paramref name="holes"/>.</summary>
        private static Layout Slot(int offset, int size, params int[] holes)
        {
            var mask = new byte[offset + size];
            mask.AsSpan(offset).Fill(0xFF);
            mask[0] = 0xFF;
            foreach (int hole in holes)
                mask[offset + hole] = 0;
            string name = $"{offset}+{size}{(holes.Length == 0 ? "" : " with padding")}";
            return new Layout(name, mask, new[] { 0, offset, size });
        }

        /// <summary>A struct: per field its place, and that of its value where it is a nullable.</summary>
        private static Layout Struct(int length, params (int At, int Value, int Size)[] fields)
        {
            var mask = new byte[length];
            var absent = new List<int>();
            foreach (var (at, value, size) in fields)
            {
                mask.AsSpan(value, size).Fill(0xFF);
                if (at == value)
                    continue;
                mask[at] = 0xFF;
                absent.AddRange(new[] { at, value, size });
            }

            return new Layout(string.Join(' ', fields), mask, absent.ToArray());
        }

        private static IEnumerable<Layout> Layouts()
        {
            foreach (int offset in new[] { 1, 2, 4, 8, 16 })
                for (int size = offset; offset + size <= 32; size += offset)
                    yield return Slot(offset, size);
            yield return Slot(8, 16, 12, 13, 14, 15);
            yield return Slot(4, 12, 1, 2, 3);
            yield return Slot(4, 16, 9);
            yield return Struct(40, (0, 0, 4), (8, 16, 8), (24, 32, 8));
            yield return Struct(20, (0, 4, 4), (8, 12, 4), (16, 16, 4));
            yield return Struct(8, (0, 1, 1), (2, 3, 1), (4, 6, 2));
            yield return Struct(12, (0, 2, 2), (4, 8, 4));
            yield return Struct(48, (0, 8, 8), (16, 24, 8), (32, 32, 8), (40, 40, 6));
            yield return Struct(32, (0, 0, 8), (8, 9, 7), (16, 16, 4), (20, 21, 1));
            yield return Struct(36, (0, 4, 16), (20, 24, 4), (28, 32, 4));
            // A round's last vector under one flag: a 32-bit lane of its own, which one, and part of a lane.
            yield return Struct(28, (0, 4, 4), (8, 12, 16));
            yield return Struct(32, (0, 4, 4), (8, 16, 16));
            yield return Struct(24, (0, 1, 1), (2, 4, 20));
            // A vector of 16 bytes under no flag in rounds of four and six, and in one of three only from the run's start on.
            yield return Struct(64, (0, 0, 16), (16, 24, 8), (32, 40, 8), (48, 56, 8));
            yield return Struct(96, (0, 0, 16), (16, 24, 8), (32, 40, 8), (48, 56, 8), (64, 72, 8), (80, 88, 8));
            yield return Struct(48, (0, 0, 12), (12, 16, 4), (20, 24, 4), (28, 32, 4), (36, 40, 4), (44, 44, 4));
            // One in each half of a round of four; then values that leave a part of their lane as padding.
            yield return Struct(32, (0, 0, 16), (16, 24, 8));
            yield return Struct(32, (0, 0, 16), (16, 24, 6));
            yield return Struct(40, (0, 0, 4), (8, 16, 6), (24, 32, 8));
            // Values that fill the lane behind their flag's, of each size, in rounds of three vectors and of one alone.
            yield return Struct(3, (0, 1, 1), (2, 2, 1));
            yield return Struct(6, (0, 2, 2), (4, 4, 2));
            yield return Struct(12, (0, 4, 4), (8, 8, 4));
            yield return Struct(24, (0, 8, 8), (16, 16, 8));
            yield return Struct(16, (0, 0, 4), (4, 8, 4), (12, 12, 4));
        }

        [TestMethod]
        public void EveryPassKeepsOnlyWhatTheFlagsKeep()
        {
            var steps = new SortedSet<string>();
            foreach (var layout in Layouts())
                foreach (int widest in new[] { 16, 32, 64 })
                    if (NinoMaskPass.ForAbsent(layout.Mask, layout.Absent, widest) is { } pass)
                        Check(layout, pass, widest, steps);
            const string before = nameof(FlagsBefore<Vector128<byte>, NinoVectors128, TwoTablesBehind>),
                lanes = nameof(FlagLanesBefore<ulong, TwoTablesBehind>);
            // FlagsPermuted is for hosts without AVX-512, which look a vector's flags up in two in one operation.
            if (NinoSimd.Shuffles)
                CollectionAssert.IsSubsetOf(new[]
                {
                    nameof(FlagLines), nameof(FlagsAcross<Vector128<byte>, NinoVectors128, OneTableCarried>), before,
                    before + PlainFirst, before + PlainThird, nameof(FlagsWithin<Vector128<byte>, NinoVectors128>),
                    nameof(FlagsJoined), Lines,
                }, steps.ToArray());
            if (AdvSimd.Arm64.IsSupported)
                CollectionAssert.IsSubsetOf(new[] { lanes, lanes + PlainFirst, lanes + PlainThird }, steps.ToArray());
        }

        [TestMethod]
        public void ALineStartsAtEveryLaneOfAVector()
        {
            var random = new Random(12);
            var steps = new SortedSet<string>();
            int least = 4 * 64 + NinoVectorPass.Aligned; // a shorter run takes the rounds of its step
            foreach (var layout in new[] { Slot(4, 4), Slot(8, 8) })
                if (NinoMaskPass.ForAbsent(layout.Mask, layout.Absent, 64) is { } pass)
                    for (int at = 0; at < 64; at += 4)
                        for (int total = least; total < least + 5 * 64; total += layout.Mask.Length)
                            Check(layout, pass, 64, steps, total / layout.Mask.Length, at, at, random);
            Assert.AreEqual(NinoSimd.Shuffles, steps.Contains(Lines));
        }

        [TestMethod]
        public void EveryWidthClearsThePadding()
        {
            foreach (int length in new[] { 2, 3, 8, 12, 16, 20, 24, 28, 36, 40, 56, 64, 72, 96, 104 })
            {
                var layout = new Layout(length.ToString(),
                    Enumerable.Range(0, length).Select(i => (byte)(i % 3 == 1 ? 0 : 0xFF)).ToArray(), Array.Empty<int>());
                foreach (int widest in new[] { 16, 32, 64 })
                    Check(layout, NinoMaskPass.ForPadding(layout.Mask, widest), widest, new SortedSet<string>());
            }
        }

        private static void Check(Layout layout, NinoVectorPass pass, int widest, ISet<string> steps)
        {
            var random = new Random(11);
            int length = layout.Mask.Length, least = (Math.Max(pass.Least, 16) + length - 1) / length;
            // Every count to two rounds, of seven vectors at most, then as many of runs long enough to have them on a boundary.
            int counts = Math.Min(2 * 7 * 64 / length + 3, 100), longest = Math.Max(least, 1600 / length);
            for (int c = 0; c < 2 * counts; c++)
            {
                int count = c < counts ? least + c : longest + c - counts, to = random.Next(64), from = random.Next(64);
                if (c % 2 != 0)
                    to = to / 4 * 4; // whole lines start at 32-bit lanes
                Check(layout, pass, widest, steps, count, to, from, random);
            }
        }

        private static void Check(Layout layout, NinoVectorPass pass, int widest, ISet<string> steps, int count, int to,
            int from, Random random)
        {
            int length = layout.Mask.Length, total = count * length;
            byte[] source = Source(layout, from, total, random), expected = Expected(layout, source, from, total);
            var data = source.AsSpan(from);
            // Every width on every host: a vector that reads or writes past the run crashes the test host.
            Copy(GuardedMemory.AtEnd(data), "the end of a page");
            Copy(GuardedMemory.AtStart(data), "the start of a page");
            Copy(data, $"{from} bytes into an array");

            void Copy(Span<byte> run, string where)
            {
                if (run.IsEmpty)
                    return;
                var destination = new byte[to + total + 70];
                destination.AsSpan().Fill(0xAB);
                pass.Copy(ref destination[to], ref run[0], (nuint)total);
                string step = Step(pass, new NinoRound(length, widest), ref destination[to], (nuint)total);
                steps.Add(step);
                string name = $"{step} {layout.Name}, {widest}-byte vectors, {count} elements from {where} to {to}";
                Assert.IsTrue(destination.AsSpan(to, total).SequenceEqual(expected), name);
                Assert.AreEqual(-1, destination.AsSpan(0, to).IndexOfAnyExcept((byte)0xAB), name + ": before the run");
                Assert.AreEqual(-1, destination.AsSpan(to + total).IndexOfAnyExcept((byte)0xAB), name + ": behind it");
                // Over itself, as a set's slots are cleared where they were copied to.
                pass.Copy(ref run[0], ref run[0], (nuint)total);
                Assert.IsTrue(run.SequenceEqual(expected), name + ": over itself");
            }
        }

        private static byte[] Source(Layout layout, int from, int total, Random random)
        {
            var source = new byte[from + total];
            random.NextBytes(source);
            for (int element = from; element < source.Length; element += layout.Mask.Length)
                for (int i = 0; i < layout.Absent.Length; i += 3)
                    source[element + layout.Absent[i]] = (byte)random.Next(2);
            return source;
        }

        private static byte[] Expected(Layout layout, byte[] source, int from, int total)
        {
            var expected = source.AsSpan(from, total).ToArray();
            for (int element = 0; element < total; element += layout.Mask.Length)
            {
                for (int i = 0; i < layout.Mask.Length; i++)
                    expected[element + i] &= layout.Mask[i];
                for (int i = 0; i < layout.Absent.Length; i += 3)
                    if (expected[element + layout.Absent[i]] == 0)
                        expected.AsSpan(element + layout.Absent[i + 1], layout.Absent[i + 2]).Clear();
            }

            return expected;
        }

        /// <summary>
        /// The step a run takes: a pass with rounds has one for these and one for the runs without. <see cref="Lines"/>
        /// where it joins the results of its step to whole lines, <see cref="PlainFirst"/> or <see cref="PlainThird"/>
        /// behind it where its rounds start so.
        /// </summary>
        private static string Step(NinoVectorPass pass, NinoRound round, ref byte destination, nuint total)
        {
            bool many = total > (nuint)(4 * round.Width), rounds = many && total >= (nuint)round.Bytes;
            if (many && pass is NinoLinesPass<FlagsWithin<Vector512<byte>, NinoVectors512>> lines &&
                !lines.TakesRounds(ref destination, total))
                return Lines;
            var taken = pass.GetType();
            while (taken.GetGenericTypeDefinition() is var type && type != typeof(NinoPairPass<,,,,>) &&
                   !(rounds && type == typeof(NinoRoundPass<,,,,,,,>)))
                taken = taken.BaseType;
            var arguments = taken.GetGenericArguments();
            string name = arguments[0].Name.Split('`')[0];
            if (total < 2 * (nuint)round.Bytes)
                return name;
            return arguments[1] == typeof(TwoTablesBehindPlainFirst) ? name + PlainFirst
                : arguments[1] == typeof(TwoTablesBehindPlainThird) ? name + PlainThird : name;
        }
    }
}
#endif
