#if NET8_0_OR_GREATER && !NINO_CORE_NETSTANDARD
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Intrinsics;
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
        }

        [TestMethod]
        public void EveryPassKeepsOnlyWhatTheFlagsKeep()
        {
            var steps = new SortedSet<string>();
            foreach (var layout in Layouts())
                foreach (int widest in new[] { 16, 32, 64 })
                    if (NinoMaskPass.ForAbsent(layout.Mask, layout.Absent, widest) is { } pass)
                        Check(layout, pass, widest, steps);
            // FlagsPermuted is for hosts without AVX-512, which look a vector's flags up in two in one operation.
            if (NinoSimd.Shuffles)
                CollectionAssert.IsSubsetOf(new[]
                {
                    nameof(FlagLines), nameof(FlagsAcross<Vector128<byte>, NinoVectors128, OneTableCarried>),
                    nameof(FlagsBefore<Vector128<byte>, NinoVectors128>),
                    nameof(FlagsWithin<Vector128<byte>, NinoVectors128>),
                }, steps.ToArray());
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
                int count = c < counts ? least + c : longest + c - counts;
                int total = count * length, to = random.Next(64), from = random.Next(64);
                if (c % 2 != 0)
                    to = to / 4 * 4; // FlagLines starts at whole 32-bit lanes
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

        /// <summary>The step a run takes: a pass with rounds has one for these and one for the runs without.</summary>
        private static string Step(NinoVectorPass pass, NinoRound round, ref byte destination, nuint total)
        {
            bool rounds = total > (nuint)(4 * round.Width) && total >= (nuint)round.Bytes &&
                !(pass is NinoLinesPass<FlagsWithin<Vector512<byte>, NinoVectors512>, OneTable> lines &&
                  lines.TakesRounds(ref destination, total));
            var taken = pass.GetType();
            while (taken.GetGenericTypeDefinition() is var type && type != typeof(NinoPairPass<,,,,>) &&
                   !(rounds && type == typeof(NinoRoundPass<,,,,,,,>)))
                taken = taken.BaseType;
            return taken.GetGenericArguments()[0].Name.Split('`')[0];
        }
    }
}
#endif
