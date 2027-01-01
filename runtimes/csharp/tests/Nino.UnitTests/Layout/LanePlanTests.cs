#if NET8_0_OR_GREATER && !NINO_CORE_NETSTANDARD
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;
using Nino.Core.CompilerServices;
using Nino.Core.Internal;

namespace Nino.UnitTests
{
    /// <summary>
    /// Values shuffled to and from their blocks a group at a time (<see cref="NinoBlockCollections"/>.Lanes), by 16-, 32-
    /// and 64-byte vectors, and a few by the smallest groups, against each value's own formatter. A CPU has some of these
    /// for its runs; the others' plans run here all the same, a 32-byte load made of two and a 64-byte permute byte for
    /// byte where it has none.
    /// </summary>
    [TestClass]
    [DoNotParallelize] // GuardedMemory is one for all tests.
    public class LanePlanTests
    {
        private const int Slack = 64;

        [TestMethod]
        public void GroupsMoveWhatTheFormatterDoesAtEachWidth()
        {
            var plans = new List<string>();
            Check<(byte, short), ValueTupleFormatter<byte, short, UnmanagedFormatter<byte>, UnmanagedFormatter<short>>>(plans,
                i => ((byte)i, (short)(i * 0x0107)));
            Check<(short, bool), ValueTupleFormatter<short, bool, UnmanagedFormatter<short>, UnmanagedFormatter<bool>>>(plans,
                i => ((short)(i * 0x0107), i % 3 == 0), 2);
            Check<(byte, int), ValueTupleFormatter<byte, int, UnmanagedFormatter<byte>, UnmanagedFormatter<int>>>(plans,
                i => ((byte)i, i * 0x01030507));
            Check<(int, short), ValueTupleFormatter<int, short, UnmanagedFormatter<int>, UnmanagedFormatter<short>>>(plans,
                i => (i * 0x01030507, (short)-i));
            Check<(short, long), ValueTupleFormatter<short, long, UnmanagedFormatter<short>, UnmanagedFormatter<long>>>(plans,
                i => ((short)-i, i * 0x0102030405060709));
            Check<(int, long), ValueTupleFormatter<int, long, UnmanagedFormatter<int>, UnmanagedFormatter<long>>>(plans,
                i => (i * 7 - 3, (long)i << 36 | (uint)i));
            Check<(long, int), ValueTupleFormatter<long, int, UnmanagedFormatter<long>, UnmanagedFormatter<int>>>(plans,
                i => (-((long)i << 33) - i, i ^ 0x5A5A));
            Check<(int, bool), ValueTupleFormatter<int, bool, UnmanagedFormatter<int>, UnmanagedFormatter<bool>>>(plans,
                i => (~i, i % 3 == 0), 4);
            Check<(long, bool), ValueTupleFormatter<long, bool, UnmanagedFormatter<long>, UnmanagedFormatter<bool>>>(plans,
                i => (i * 0x0102030405060709, i % 3 == 0), 8);
            Check<(bool, long, short), ValueTupleFormatter<bool, long, short, UnmanagedFormatter<bool>,
                UnmanagedFormatter<long>, UnmanagedFormatter<short>>>(plans, i => (i % 3 == 0, ~i, (short)i), 0);
            Check<(int, int, byte), ValueTupleFormatter<int, int, byte, UnmanagedFormatter<int>, UnmanagedFormatter<int>,
                UnmanagedFormatter<byte>>>(plans, i => (i * 0x01030507, ~i, (byte)i));
            Check<(byte, Guid), ValueTupleFormatter<byte, Guid, UnmanagedFormatter<byte>, UnmanagedFormatter<Guid>>>(plans,
                i => ((byte)i, new Guid(i, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10)));
            Check<(double, long, double, float, byte), ValueTupleFormatter<double, long, double, float, byte,
                UnmanagedFormatter<double>, UnmanagedFormatter<long>, UnmanagedFormatter<double>,
                UnmanagedFormatter<float>, UnmanagedFormatter<byte>>>(plans, i => (i, ~i, -i, i / 4f, (byte)i));
            Check<KeyValuePair<int, (int, bool)>, KeyValuePairFormatter<int, (int, bool), UnmanagedFormatter<int>,
                ValueTupleFormatter<int, bool, UnmanagedFormatter<int>, UnmanagedFormatter<bool>>>>(plans,
                i => new(i, (~i, i % 3 == 0)), 8);
            Check<(int, DateTimeOffset), ValueTupleFormatter<int, DateTimeOffset, UnmanagedFormatter<int>,
                DateTimeOffsetFormatter>>(plans, i => (i, DateTimeOffset.UnixEpoch.AddTicks(i)));
            Check<DateTimeOffset, DateTimeOffsetFormatter>(plans,
                i => DateTimeOffset.UnixEpoch.AddTicks(i).ToOffset(TimeSpan.FromMinutes(i * 7 % 840)));
            Check<(long, bool, long), ValueTupleFormatter<long, bool, long, UnmanagedFormatter<long>,
                UnmanagedFormatter<bool>, UnmanagedFormatter<long>>>(plans,
                i => (~i, i % 3 == 0, i * 0x0102030405060709), 8);
            Check<(float, float, (int, short), bool), ValueTupleFormatter<float, float, (int, short), bool,
                UnmanagedFormatter<float>, UnmanagedFormatter<float>, ValueTupleFormatter<int, short,
                    UnmanagedFormatter<int>, UnmanagedFormatter<short>>, UnmanagedFormatter<bool>>>(plans,
                i => (i / 4f, -i, (i * 0x01030507, (short)~i), i % 3 == 0), 14);
            // The entries of a dictionary, only written so.
            CheckEntries<int, byte>(i => (i * 0x01030507, (byte)~i));
            CheckEntries<short, long>(i => ((short)~i, i * 0x0102030405060709));
            CheckEntries<int, double>(i => (i * 0x01030507, i / 8d));
            CheckEntries<long, int>(i => (i * 0x0102030405060709, ~i));
            // The entries of a hash set, only written so: 64 bytes of items from three loads.
            Check<CollectionFields.SetEntry<int>, NinoEntryFormatter<CollectionFields.SetEntry<int>, int,
                UnmanagedFormatter<int>>, Vector512<byte>, NinoVectors512, NinoMany>(plans, i => new() { HashCode = ~i, Next = -i, Value = i * 0x01030507 }, null);

            AtLeast(8, "by 16");
            AtLeast(16, "by 32");
            // Where the CPU has no shuffle, a few values are moved one at a time.
            AtLeast(NinoLanes.IsSupported ? 16 : 0, "by 16, few");
            // AVX-512F permutes 32-bit words (12-byte blocks here), VBMI bytes.
            bool bytes = Avx512Vbmi.IsSupported || !Avx512F.IsSupported;
            AtLeast(bytes ? 21 : 5, "by 64");
            AtLeast(bytes ? 24 : 0, "by 64, few");
            AtLeast(bytes ? 3 : 2, "by 64, 8 bytes on");

            void CheckEntries<TKey, TValue>(Func<int, (TKey Key, TValue Value)> create)
                where TKey : unmanaged where TValue : unmanaged =>
                Check<CollectionFields.MapEntry<TKey, TValue>, NinoMapEntryFormatter<TKey, TValue, UnmanagedFormatter<TKey>,
                    UnmanagedFormatter<TValue>>>(plans,
                    i => new() { HashCode = ~i, Next = -i, Key = create(i).Key, Value = create(i).Value }, null);

            void AtLeast(int least, string kind)
            {
                int count = plans.Count(plan => plan.EndsWith(kind));
                Assert.IsTrue(count >= least, $"{count} {kind}: {string.Join("; ", plans)}");
            }
        }

        /// <summary>
        /// Groups written by lookups in two registers, as Arm64 writes them: their vectors stored in pairs, and no load of
        /// a lookup 16 bytes from one of another, which the JIT would load together and then copy. Solved for any CPU, so
        /// that a host without lookups sees the choice change too.
        /// </summary>
        [TestMethod]
        [DataRow(new[] { 8, 0, 8, 0, 8, 2 }, 16, 3, 2, DisplayName = "DateTimeOffset")]
        [DataRow(new[] { 0, 0, 14, 16, 14, 1 }, 24, 2, 2, DisplayName = "the benchmarks' Waypoint")]
        [DataRow(new[] { 0, 0, 8, 16, 8, 6, 8, 14, 1 }, 24, 2, 2, DisplayName = "(float, float, (int, short), bool)")]
        [DataRow(new[] { 4, 0, 1, 0, 1, 4 }, 8, 6, 2, DisplayName = "(byte, int)")]
        [DataRow(new[] { 0, 0, 4, 8, 4, 5 }, 16, 7, 4, DisplayName = "KeyValuePair<int, (int, bool)>")]
        [DataRow(new[] { 0, 0, 8, 16, 8, 1, 8, 9, 8 }, 24, 3, 4, DisplayName = "(long, bool, long)")]
        [DataRow(new[] { 8, 0, 2, 16, 2, 8 }, 24, 3, 2, DisplayName = "an entry of a short and a long")]
        [DataRow(new[] { 8, 0, 4, 16, 4, 8 }, 24, 5, 4, DisplayName = "an entry of an int and a double")]
        [DataRow(new[] { 8, 0, 8, 16, 8, 4 }, 24, 5, 4, DisplayName = "an entry of a long and an int")]
        public void LookupsStoreInPairsAndLoadApart(int[] map, int memory, int values, int vectors)
        {
            var plan = Solve(16, map, memory, tables: true);
            Assert.AreEqual(values, plan.Group);
            CollectionAssert.AreEqual(Enumerable.Range(0, vectors).Select(v => 16 * v).ToArray(),
                plan.Stores.Take(plan.Vectors).ToArray());
            // Shared loads come once each, before any lookup, in registers in a row.
            if (plan.Shared != null)
                return;
            var loads = Enumerable.Range(0, vectors).Select(v => new[] { plan.Windows[4 * v], plan.Windows[4 * v + 2] })
                .Where(pair => pair[1] != NinoLanes.None).ToArray();
            for (int v = 0; v < loads.Length; v++)
                foreach (int at in loads[v])
                    Assert.IsFalse(loads.Take(v).Any(pair => pair.Any(other => Math.Abs(at - other) == 16)),
                        string.Join("; ", loads.Select(pair => string.Join(", ", pair))));
        }

        /// <summary>Values stored apart by 32-byte vectors only where 16 bytes do not hold one.</summary>
        [TestMethod]
        public void SmallValuesAreNotStoredApartBy32()
        {
            Assert.IsNull(Solve(32, new[] { 8, 0, 5 }, 16, tables: false));
            Assert.IsTrue(Solve(32, new[] { 0, 0, 29 }, 32, tables: false).IsApart);
        }

        /// <summary>
        /// Runs too short for a group stored in pairs, of values the smallest groups have no plan for: the group of the
        /// fewest lookups, where it ends with its last value.
        /// </summary>
        [TestMethod]
        [DataRow(new[] { 0, 0, 14, 16, 14, 1 }, 24, 2, new[] { 0, 14 }, DisplayName = "the benchmarks' Waypoint")]
        [DataRow(new[] { 0, 0, 8, 16, 8, 1, 8, 9, 8 }, 24, 2, new[] { 0, 9, 18 }, DisplayName = "(long, bool, long)")]
        [DataRow(new[] { 8, 0, 2, 16, 2, 8 }, 24, 6, new[] { 0, 14, 30, 44 }, DisplayName = "an entry of a short and a long")]
        [DataRow(new[] { 0, 0, 8, 16, 8, 6, 8, 14, 1 }, 24, 0, new int[0],
            DisplayName = "(float, float, (int, short), bool), whose bool lies before the (int, short): none")]
        [DataRow(new[] { 8, 0, 4, 16, 4, 8 }, 24, 0, new int[0], DisplayName = "an entry of an int and a double: none")]
        [DataRow(new[] { 0, 0, 29 }, 40, 0, new int[0], DisplayName = "values set apart: none")]
        public void ShortRunsEndWithTheirGroup(int[] map, int memory, int values, int[] stores)
        {
            var plan = NinoLanes.Closed(BytesOf(map, memory));
            Assert.AreEqual(values, plan?.Group ?? 0);
            CollectionAssert.AreEqual(stores, plan?.Stores.Take(plan.Vectors).ToArray() ?? new int[0]);
        }

        private static NinoLanes Solve(int width, int[] map, int memory, bool tables) =>
            NinoLanes.Solve(width, BytesOf(map, memory), writes: true, tables, partial: true);

        private static NinoBlockBytes BytesOf(int[] map, int memory) =>
            new(map, map.Where((_, i) => i % 3 == 2).Sum(), memory);

        private static void Check<T, TFormatter>(List<string> plans, Func<int, T> create, params int[] bools)
            where T : struct
            where TFormatter : struct, INinoFormatter<T>
        {
            // The memory map's own way back is exact, and does not go through a group.
            Assert.IsTrue(NinoBlockPlan<T, TFormatter>.Mapped, typeof(T).ToString());
            Check<T, TFormatter, Vector128<byte>, NinoVectors128, NinoFew>(plans, create, bools);
            Check<T, TFormatter, Vector128<byte>, NinoVectors128, NinoMany>(plans, create, bools);
            Check<T, TFormatter, Vector256<byte>, NinoVectors256, NinoMany>(plans, create, bools);
            Check<T, TFormatter, Vector512<byte>, NinoVectors512, NinoFew>(plans, create, bools);
            Check<T, TFormatter, Vector512<byte>, NinoVectors512, NinoMany>(plans, create, bools);
            Check<T, TFormatter, Vector512<byte>, NinoVectors512, NinoPhase8>(plans, create, bools);
        }

        private static void Check<T, TFormatter, TVector, TOps, TRun>(List<string> plans, Func<int, T> create, int[] bools)
            where T : struct
            where TFormatter : struct, INinoFormatter<T>
            where TVector : struct
            where TOps : struct, INinoVectors<TVector>
            where TRun : struct, INinoRun
        {
            string run = typeof(TRun) == typeof(NinoFew) ? ", few" : typeof(TRun) == typeof(NinoPhase8) ? ", 8 bytes on" : "";
            string name = $"{typeof(T)} by {Unsafe.SizeOf<TVector>()}{run}";
            // Values with signed fields are not read by copies of their bytes.
            bool signed = NinoBlockPlan<T, TFormatter>.SignedLanes;
            if (NinoBlockPlan<T, TFormatter>.LanePlan<NinoWrites, TVector, TRun>.Group > 0)
            {
                plans.Add("writes " + name);
                foreach (int count in Counts(NinoBlockPlan<T, TFormatter>.LanePlan<NinoWrites, TVector, TRun>.Least,
                             NinoBlockPlan<T, TFormatter>.LanePlan<NinoWrites, TVector, TRun>.Round))
                    CheckWrites<T, TFormatter, TVector, TOps, TRun>(name, create, count);
            }

            if (bools == null || NinoBlockPlan<T, TFormatter>.LanePlan<NinoReads, TVector, TRun>.Group == 0)
                return;
            plans.Add("reads " + name);
            foreach (int count in Counts(NinoBlockPlan<T, TFormatter>.LanePlan<NinoReads, TVector, TRun>.Least,
                         NinoBlockPlan<T, TFormatter>.LanePlan<NinoReads, TVector, TRun>.Round))
                if (signed)
                    CheckReads<T, TFormatter, NinoSignedStore<NinoCheckedCopy, TVector, TOps>, TVector, TOps, TRun>(name,
                        create, count, bools);
                else
                    CheckReads<T, TFormatter, NinoBlockPlan<T, TFormatter>.LanePlan<NinoReads, TVector, TRun>.Copied<TOps>,
                        TVector, TOps, TRun>(name, create, count, bools);
        }

        // From the shortest run moved in groups, every remainder; and long enough to start on a boundary (1 KiB).
        private static IEnumerable<int> Counts(int least, int round) =>
            Enumerable.Range(least, 2 * round + 1).Append(300).Append(301);

        private static void CheckWrites<T, TFormatter, TVector, TOps, TRun>(string name, Func<int, T> create, int count)
            where T : struct
            where TFormatter : struct, INinoFormatter<T>
            where TVector : struct
            where TOps : struct, INinoVectors<TVector>
            where TRun : struct, INinoRun
        {
            int size = NinoBlockPlan<T, TFormatter>.Size;
            var values = Enumerable.Range(0, count).Select(create).ToArray();
            var expected = Blocks<T, TFormatter>(values);
            foreach (var source in Guarded(MemoryMarshal.AsBytes(values.AsSpan())))
                for (int shift = 0; shift < (count < 300 ? 1 : 32); shift++)
                {
                    var output = Filled(Slack + shift + count * size + Slack);
                    bool moved;
                    unsafe
                    {
                        moved = NinoBlockCollections.Lanes<T, TFormatter, NinoWrites,
                            NinoBlockPlan<T, TFormatter>.LanePlan<NinoWrites, TVector, TRun>.Copied<TOps>, TVector, TOps,
                            TRun>(ref *(byte*)source, ref output[Slack + shift], count);
                    }

                    Assert.IsTrue(moved, name);
                    CheckOutput(expected, expected.Length, output, Slack + shift,
                        $"{name}, {count} written, {shift} bytes on");
                }
        }

        private static void CheckReads<T, TFormatter, TStore, TVector, TOps, TRun>(string name, Func<int, T> create,
            int count, int[] bools)
            where T : struct
            where TFormatter : struct, INinoFormatter<T>
            where TStore : struct, INinoStore<TStore, TVector>
            where TVector : struct
            where TOps : struct, INinoVectors<TVector>
            where TRun : struct, INinoRun
        {
            int size = NinoBlockPlan<T, TFormatter>.Size, memory = Unsafe.SizeOf<T>(), slack = 1 + Slack / memory;
            var values = Enumerable.Range(0, count).Select(create).ToArray();
            var blocks = Blocks<T, TFormatter>(values);
            // Padding is written, as 0: the caller's array is not cleared.
            var expected = new byte[count * memory];
            for (int b = 0; b < expected.Length; b++)
                expected[b] = NinoBlockPlan<T, TFormatter>.Bytes.WireAt(b) is >= 0 and var at ? blocks[at] : (byte)0;
            foreach (var source in Guarded(blocks))
                for (int shift = 0; shift < (count < 300 ? 1 : 8); shift++)
                {
                    var target = new T[slack + shift + count + slack];
                    var output = MemoryMarshal.AsBytes(target.AsSpan());
                    output.Fill(0xA5);
                    string what = $"{name}, {count} read, {shift} values on";
                    Assert.IsTrue(Read(source, ref target[slack + shift]), name);
                    CollectionAssert.AreEqual(values, target.AsSpan(slack + shift, count).ToArray(), what);
                    // Signed fields are widened, not copied.
                    CheckOutput(NinoBlockPlan<T, TFormatter>.SignedLanes ? null : expected, count * memory, output,
                        (slack + shift) * memory, what);
                }

            if (count >= 300)
                return;
            var unused = new T[count];
            foreach (int offset in bools)
            foreach (int i in Enumerable.Range(0, count))
            foreach (byte bad in new byte[] { 2, 0x80 })
            {
                byte valid = blocks[i * size + offset];
                blocks[i * size + offset] = bad;
                Assert.IsTrue(Refused(blocks, ref unused[0]), $"{name}, bool {bad} of value {i} of {count}");
                blocks[i * size + offset] = valid;
            }

            // A value moved alone throws, a group's fails the check behind the loop.
            unsafe bool Refused(byte[] bytes, ref T first)
            {
                fixed (byte* at = bytes)
                    try
                    {
                        return !Read((nint)at, ref first);
                    }
                    catch (NinoDataException)
                    {
                        return true;
                    }
            }

            unsafe bool Read(nint source, ref T first) =>
                NinoBlockCollections.Lanes<T, TFormatter, NinoReads, TStore, TVector, TOps, TRun>(ref *(byte*)source,
                    ref Unsafe.As<T, byte>(ref first), count);
        }

        private static byte[] Blocks<T, TFormatter>(T[] values) where TFormatter : struct, INinoFormatter<T>
        {
            int size = NinoBlockPlan<T, TFormatter>.Size;
            var blocks = new byte[values.Length * size];
            for (int i = 0; i < values.Length; i++)
                default(TFormatter).WriteFixed(values[i], ref blocks[i * size]);
            return blocks;
        }

        // The run right behind an inaccessible page, and right before one: a load outside it ends the process.
        private static unsafe IEnumerable<nint> Guarded(ReadOnlySpan<byte> bytes)
        {
            var places = new List<nint>();
            // One window for both: the end's copy last, so that the start's is still whole where they do not overlap.
            var start = GuardedMemory.AtStart(bytes);
            if (start.IsEmpty)
                Assert.Inconclusive("Guard pages are unavailable.");
            Assert.IsTrue(2 * bytes.Length <= 1 << 16);
            places.Add((nint)Unsafe.AsPointer(ref start[0]));
            places.Add((nint)Unsafe.AsPointer(ref GuardedMemory.AtEnd(bytes)[0]));
            return places;
        }

        private static byte[] Filled(int length)
        {
            var bytes = new byte[length];
            bytes.AsSpan().Fill(0xA5);
            return bytes;
        }

        private static void CheckOutput(byte[] expected, int length, Span<byte> output, int at, string what)
        {
            Assert.IsTrue(expected == null || output.Slice(at, length).SequenceEqual(expected), what);
            Assert.IsTrue(output[..at].IndexOfAnyExcept((byte)0xA5) < 0, what + ": a store before the run");
            Assert.IsTrue(output[(at + length)..].IndexOfAnyExcept((byte)0xA5) < 0, what + ": a store past the run");
        }
    }
}
#endif
