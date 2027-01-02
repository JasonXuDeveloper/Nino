using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Runtime.CompilerServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;
using Nino.Core.Internal;
using Nino.UnitTests.GenericPolymorphism;

namespace Nino.UnitTests
{
    // Bases dispatch the subtypes of their assembly through generated code: the hierarchy's root over all of them, a
    // class below it over its own where they are at most half of the root's (DispatchMid, one of five), else through
    // the root's (ForwardMid, three of five).

    [NinoType(format: NinoFormat.VersionTolerant)]
    public abstract class DispatchRoot
    {
        public int A;
    }

    [NinoType(format: NinoFormat.VersionTolerant)]
    public class DispatchMid : DispatchRoot
    {
        public string B;
    }

    [NinoType(format: NinoFormat.VersionTolerant)]
    public sealed class DispatchLeaf : DispatchMid
    {
        public long C;
    }

    [NinoType(format: NinoFormat.VersionTolerant)]
    public sealed class DispatchSibling : DispatchRoot
    {
        public double D;
    }

    /// <summary>A subtype holding a list of the base: nested bodies, deep enough to take the deferred path.</summary>
    [NinoType(format: NinoFormat.VersionTolerant)]
    public sealed class DispatchHolder : DispatchRoot
    {
        public List<DispatchRoot> Kids;
    }

    [NinoType(format: NinoFormat.VersionTolerant)]
    public sealed class DispatchBounded : DispatchRoot
    {
        public DispatchPayload Payload;
    }

    [NinoType(format: NinoFormat.VersionTolerant)]
    public sealed class DispatchPayload
    {
        public int Number;
    }

    [NinoType]
    public abstract class ForwardRoot
    {
        public int A;
    }

    [NinoType]
    public class ForwardMid : ForwardRoot
    {
        public int B;
    }

    [NinoType]
    public sealed class ForwardA : ForwardMid
    {
        public int C;
    }

    [NinoType]
    public sealed class ForwardB : ForwardMid
    {
        public string D;
    }

    [NinoType]
    public sealed class ForwardC : ForwardMid
    {
        public long E;
    }

    [NinoType]
    public sealed class ForwardOther : ForwardRoot
    {
        public double F;
    }

    // A class below the root that forwards to the root's dispatch too, beside a sibling whose object is made before its
    // members can fail (ForwardOther's body is one block, checked as a whole before its object is made).
    [NinoType]
    public abstract class SlotRoot
    {
        public int A;
    }

    [NinoType]
    public class SlotMiddle : SlotRoot
    {
        public string B;
    }

    [NinoType]
    public sealed class SlotLeafA : SlotMiddle
    {
        public long C;
    }

    [NinoType]
    public sealed class SlotLeafB : SlotMiddle
    {
        public string D;
    }

    [NinoType]
    public sealed class SlotLeafC : SlotMiddle
    {
        public int[] E;
    }

    [NinoType]
    public sealed class SlotSibling : SlotRoot
    {
        public string Name;
        public int[] Scores;
    }

    [NinoType]
    public sealed class SlotHolder
    {
        public SlotMiddle Value;
    }

    /// <summary>
    /// <see cref="SlotHolder"/> as another writer declares it: the same bytes, with any subtype of the root.
    /// </summary>
    [NinoType]
    public sealed class SlotRootHolder
    {
        public SlotRoot Value;
    }

    [TestClass]
    public partial class DispatchTests
    {
        [TestMethod, DataRow(127), DataRow(130)]
        public void BoundedSubtypeReadsInShallowAndDeferredSlots(int parentCount)
        {
            DispatchRoot leaf = new DispatchBounded { A = 7, Payload = new DispatchPayload { Number = 41 } };
            byte[] bytes = NinoSerializer.Serialize(leaf);
            DispatchRoot shallow = new DispatchSibling();
            NinoDeserializer.Deserialize(bytes, ref shallow);
            Assert.AreEqual(41, ((DispatchBounded)shallow).Payload.Number);
            NinoDeserializer.Deserialize(bytes, ref shallow);
            Assert.AreEqual(7, shallow.A);

            DispatchRoot nested = leaf;
            for (int i = 0; i < parentCount; i++)
                nested = new DispatchHolder { Kids = new List<DispatchRoot> { nested } };

            // The limit's stack: unoptimized code reads these levels in 465 KB, and .NET 8 gives a thread 512 on macOS.
            DispatchRoot deep = null;
            Rt.OnSmallStack(() => deep = NinoDeserializer.Deserialize<DispatchRoot>(NinoSerializer.Serialize(nested)),
                Rt.DepthLimitStack);
            while (deep is DispatchHolder holder)
                deep = holder.Kids[0];
            Assert.AreEqual(41, ((DispatchBounded)deep).Payload.Number);
        }

        [NinoType(format: NinoFormat.VersionTolerant)]
        public abstract class CacheRoot
        {
            public int A;
        }

        [NinoType(format: NinoFormat.VersionTolerant)]
        public class CacheOpen : CacheRoot
        {
            public int B;
        }

        [NinoType(format: NinoFormat.VersionTolerant)]
        public sealed class CacheLeaf : CacheOpen
        {
            public int C;
        }

        // Tracked types are registered but deliberately excluded from the generated dispatch.
        [NinoType(format: NinoFormat.VersionTolerant, trackReferences: true)]
        public sealed class CacheTracked : CacheOpen
        {
            public int D;
        }

        [NinoType] public abstract class CopyReadRoot { public int X; }
        [NinoType] public abstract class CopyReadMiddle : CopyReadRoot { }
        [NinoType] public sealed class CopyReadA : CopyReadMiddle { public int Y; }
        [NinoType] public sealed class CopyReadB : CopyReadRoot { public int Y; public int Z; }
        [NinoType] public sealed class CopyReadC : CopyReadMiddle { public int Y; public int Z; }
        [NinoType] public sealed class CopyReadD : CopyReadMiddle { public int Y; }
        [NinoType] public sealed class CopyReadE : CopyReadMiddle { public int Y; }
        [NinoType] public sealed class CopyReadF : CopyReadMiddle { public int Y; }
        [NinoType] public sealed class CopyReadG : CopyReadMiddle { public int Y; }
        [NinoType] public sealed class CopyReadH : CopyReadMiddle { public int Y; }
        [NinoType] public sealed class CopyReadI : CopyReadMiddle { public int Y; }

        [NinoType]
        public sealed class CopyReadConstructor : CopyReadRoot
        {
            public int Y;
            [NinoIgnore] public int Marker;
            public CopyReadConstructor() => Marker = 37;
        }

        [NinoType]
        public sealed class CopyReadInitializer : CopyReadRoot
        {
            public int Y;
            [NinoIgnore] public int Marker = 41;
        }

        [NinoType]
        public sealed class CopyReadFinalizer : CopyReadRoot
        {
            public int Y;
            internal static int Finalized;
            ~CopyReadFinalizer() => System.Threading.Interlocked.Increment(ref Finalized);
        }

        [TestMethod]
        public void CopyReadKeepsExactSlotsAndReplacesOtherTypes()
        {
            CopyReadRoot[] values =
            {
                new CopyReadA { X = 1, Y = 17 }, new CopyReadB { X = 2, Y = 23, Z = -4 },
                new CopyReadConstructor { X = 3, Y = 29 }, new CopyReadInitializer { X = 4, Y = 31 }
            };
            var same = new CopyReadA();
            CopyReadRoot[] reused = { same, new CopyReadA(), null, null };
            var bytes = NinoSerializer.Serialize(values);
            NinoDeserializer.Deserialize(bytes, ref reused);
            Assert.AreSame(same, reused[0]);
            Assert.AreEqual(17, same.Y);
            Assert.AreEqual(-4, ((CopyReadB)reused[1]).Z);
            Assert.AreEqual(37, ((CopyReadConstructor)reused[2]).Marker);
            Assert.AreEqual(41, ((CopyReadInitializer)reused[3]).Marker);
            CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(reused));
        }

        [TestMethod]
        public void CopyReadRejectsWrongIdSiblingAndTruncatedBody()
        {
            CopyReadRoot[] values = { new CopyReadA { X = 1, Y = 17 } };
            var sample = NinoSerializer.Serialize(values);
            var wrong = (byte[])sample.Clone();
            BitConverter.GetBytes(int.MaxValue).CopyTo(wrong, sizeof(int));
            var retained = new CopyReadA { X = 9, Y = 99 };
            CopyReadRoot[] reused = { retained };
            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(wrong, ref reused));
            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(sample.AsSpan(0, sample.Length - 1), ref reused));
            Assert.AreEqual(99, retained.Y);
            CopyReadRoot[] siblings = { new CopyReadB { Y = 23 } };
            var siblingBytes = NinoSerializer.Serialize(siblings);
            CopyReadMiddle[] middle = { retained };
            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(siblingBytes, ref middle));
            // Rejected by its type id, before the slot is touched: it keeps the object it held, as it was (#495).
            Assert.AreSame(retained, middle[0]);
            Assert.AreEqual(99, retained.Y);
        }

#if NET8_0_OR_GREATER
        [TestMethod]
        [DoNotParallelize]
        public void CopyReadLayoutProbeDoesNotRegisterFinalizer()
        {
            var original = new CopyReadFinalizer { X = 3, Y = 7 };
            CopyReadFinalizer.Finalized = 0;
            var finalizerBytes = NinoSerializer.Serialize<CopyReadRoot[]>(new CopyReadRoot[] { original });
            ReadFinalizable(finalizerBytes);
            for (int i = 0; i < 5 && CopyReadFinalizer.Finalized == 0; i++)
            {
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
            }
            Assert.AreEqual(1, CopyReadFinalizer.Finalized);
            GC.KeepAlive(original);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static void ReadFinalizable(byte[] bytes)
        {
            var value = NinoDeserializer.Deserialize<CopyReadRoot[]>(bytes);
            Assert.AreEqual(7, ((CopyReadFinalizer)value[0]).Y);
        }
#endif

        // Fixed bodies whose fields the runtime reorders in memory, so no body but Move's is one block of its object.
        [NinoType] public abstract class ScatterRoot { }
        [NinoType] public sealed class ScatterMove : ScatterRoot { public int X; public int Y; }
        [NinoType] public sealed class ScatterCast : ScatterRoot { public short Skill; public int Target; public short Slot; public bool Aimed; }
        [NinoType] public sealed class ScatterWait : ScatterRoot { public byte Frames; public long Until; public DayOfWeek Day; }
        [NinoType] public sealed class ScatterStop : ScatterRoot { } // its id alone

        [NinoType]
        public sealed class ScatterChain
        {
            public ScatterRoot[] Run;
            public ScatterChain Next;
        }

        private static ScatterRoot Scattered(int kind, int seed) => kind switch
        {
            0 => null,
            1 => new ScatterMove { X = seed, Y = -seed },
            2 => new ScatterCast { Skill = (short)~seed, Target = seed * 65_537, Slot = (short)(seed * 257), Aimed = seed % 2 == 0 },
            3 => new ScatterWait { Frames = (byte)seed, Until = seed * -4_294_967_311L, Day = (DayOfWeek)(seed % 7) },
            _ => new ScatterStop()
        };

        private static ScatterRoot[] ScatteredRun(int count, int seed)
        {
            var random = new Random(seed);
            return Enumerable.Range(1, count).Select(i => Scattered(random.Next(5), i * 31 + seed)).ToArray();
        }

        private static void AssertScattered(ScatterRoot[] expected, IReadOnlyList<ScatterRoot> actual, string message)
        {
            Assert.AreEqual(expected.Length, actual.Count, message);
            for (int i = 0; i < expected.Length; i++)
            {
                Assert.AreEqual(expected[i]?.GetType(), actual[i]?.GetType(), $"{message} [{i}]");
                switch (expected[i])
                {
                    case ScatterMove move:
                        Assert.AreEqual((move.X, move.Y), (((ScatterMove)actual[i]).X, ((ScatterMove)actual[i]).Y), $"{message} [{i}]");
                        break;
                    case ScatterCast cast:
                        var other = (ScatterCast)actual[i];
                        Assert.AreEqual((cast.Skill, cast.Target, cast.Slot, cast.Aimed),
                            (other.Skill, other.Target, other.Slot, other.Aimed), $"{message} [{i}]");
                        break;
                    case ScatterWait wait:
                        var read = (ScatterWait)actual[i];
                        Assert.AreEqual((wait.Frames, wait.Until, wait.Day), (read.Frames, read.Until, read.Day), $"{message} [{i}]");
                        break;
                }
            }
        }

        [TestMethod]
        public void ScatteredBodiesReadIntoNewAndExistingRuns()
        {
            foreach (int count in new[] { 0, 1, 2, 3, 40 })
            for (int seed = 0; seed < 8; seed++)
            {
                var expected = ScatteredRun(count, seed);
                var bytes = NinoSerializer.Serialize(expected);
                CollectionAssert.AreEqual(Elements(expected, count), bytes, $"array of {count}, {seed}");
                AssertScattered(expected, NinoDeserializer.Deserialize<ScatterRoot[]>(bytes), $"array of {count}, {seed}");
                AssertScattered(expected, NinoDeserializer.Deserialize<List<ScatterRoot>>(bytes), $"list of {count}, {seed}");

                // A slot of the same type keeps its object; another type or none is replaced.
                var target = ScatteredRun(count, seed + 100);
                var before = (ScatterRoot[])target.Clone();
                NinoDeserializer.Deserialize(bytes, ref target);
                AssertScattered(expected, target, $"refill of {count}, {seed}");
                for (int i = 0; i < count; i++)
                    if (expected[i] != null)
                        Assert.AreEqual(before[i]?.GetType() == expected[i].GetType(), ReferenceEquals(before[i], target[i]), $"[{i}]");
            }
        }

        [TestMethod]
        public void ScatteredBodiesRejectInvalidData()
        {
            ScatterRoot[] values = { Scattered(1, 5), Scattered(2, 6), null, Scattered(3, 7), Scattered(4, 0), Scattered(2, 8) };
            var bytes = NinoSerializer.Serialize(values);
            for (int length = 0; length < bytes.Length; length++)
            {
                var cut = bytes.AsSpan(0, length).ToArray();
                Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<ScatterRoot[]>(cut), $"{length} bytes");
                var target = ScatteredRun(values.Length, 3);
                Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(cut, ref target), $"{length} bytes, refill");
            }

            var invalidBool = (byte[])bytes.Clone();
            Assert.AreEqual(1, invalidBool[^1], "the last cast's Aimed");
            invalidBool[^1] = 2;
            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<ScatterRoot[]>(invalidBool));

            var unknown = (byte[])bytes.Clone();
            BitConverter.GetBytes(int.MaxValue).CopyTo(unknown, sizeof(int));
            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<ScatterRoot[]>(unknown));
        }

        [TestMethod]
        public void ScatteredBodiesReadPastTheInlineDepth()
        {
            ScatterChain chain = null;
            for (int i = 0; i < 140; i++)
                chain = new ScatterChain { Run = ScatteredRun(3, i), Next = chain };
            var read = NinoDeserializer.Deserialize<ScatterChain>(NinoSerializer.Serialize(chain));
            for (int i = 139; i >= 0; i--, read = read.Next)
                AssertScattered(ScatteredRun(3, i), read.Run, $"level {i}");
            Assert.IsNull(read);
        }

        // Bodies the run loops compose from others: a nested object the constructor made, an open nested class (whose
        // data can be of its subtype, which leaves the loop), a tuple taken apart, texts enough for more locals than one
        // loop inlines, and a run of the root.
        [NinoType] public abstract class NestRoot { public int A; }
        [NinoType] public sealed class NestPoint { public int X; public int Y; [NinoIgnore] public int Marker; }
        [NinoType] public class NestOpen { public int X; }
        [NinoType] public sealed class NestLeaf : NestOpen { public string Text; }
        [NinoType] public sealed class NestMade : NestRoot { public NestPoint Point = new() { Marker = 7 }; public int B; }
        [NinoType] public sealed class NestHeld : NestRoot { public string Before; public NestOpen Open; public string After; public NestOpen Last; }
        [NinoType] public sealed class NestPair : NestRoot { public (NestPoint Point, (string Text, long Number) Named) Pair; }
        [NinoType] public sealed class NestTexts : NestRoot { public string B, C, D, E, F; public NestPoint Point; }
        [NinoType] public sealed class NestOther : NestRoot { public NestPoint First, Second; public string B, C, D; }
        [NinoType] public sealed class NestRun : NestRoot { public NestRoot[] Run; }

        private static NestRoot Nested(int kind, int seed)
        {
            string text = new string("aé界"[seed % 3], seed % 23);
            NestPoint point = seed % 4 == 0 ? null : new NestPoint { X = seed, Y = -seed };
            return kind switch
            {
                0 => null,
                1 => new NestMade { A = seed, Point = point, B = seed * 3 },
                2 => new NestHeld { A = seed, Before = text, Open = Opened(seed), After = "after" + text, Last = Opened(seed / 3) },
                3 => new NestPair { A = seed, Pair = (point, (text, seed * -4_294_967_311L)) },
                4 => new NestTexts { A = seed, B = text, C = null, D = "", E = text + "e", F = "f", Point = point },
                5 => new NestOther { A = seed, First = point, Second = null, B = "b", C = text, D = null },
                _ => new NestRun { A = seed, Run = NestedRun(3, 6, seed) },
            };

            NestOpen Opened(int kind) =>
                (kind % 3) switch { 0 => null, 1 => new NestOpen { X = seed }, _ => new NestLeaf { X = seed, Text = text } };
        }

        private static NestRoot[] NestedRun(int count, int kinds, int seed)
        {
            var random = new Random(seed);
            return Enumerable.Range(1, count).Select(i => Nested(random.Next(kinds), i * 31 + seed)).ToArray();
        }

        [TestMethod]
        public void NestedBodiesWriteAndReadInNewAndExistingRuns()
        {
            foreach (int count in new[] { 1, 2, 3, 60 })
            for (int seed = 0; seed < 8; seed++)
            {
                var expected = NestedRun(count, 7, seed);
                var bytes = Elements(expected, count);
                CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(expected));
                using var growing = new NinoArrayBufferWriter(1);
                NinoSerializer.Serialize(expected, growing);
                CollectionAssert.AreEqual(bytes, growing.WrittenSpan.ToArray());

                CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(NinoDeserializer.Deserialize<NestRoot[]>(bytes)));
                CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(NinoDeserializer.Deserialize<List<NestRoot>>(bytes)));

                // A slot of the same type keeps its object; another type or none is replaced.
                var target = NestedRun(count, 7, seed + 100);
                var before = (NestRoot[])target.Clone();
                NinoDeserializer.Deserialize(bytes, ref target);
                CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(target));
                for (int i = 0; i < count; i++)
                    if (expected[i] != null)
                        Assert.AreEqual(before[i]?.GetType() == expected[i].GetType(), ReferenceEquals(before[i], target[i]), $"[{i}]");
            }
        }

        [TestMethod]
        public void NestedSubtypesInSeveralMembersLeaveARunTogether()
        {
            // Seeds with a subtype in neither, one and both members, in a run of the sealed class and of its root.
            int[] seeds = { 1, 2, 3, 6, 8, 17, 26 };
            Assert.IsTrue(seeds.Select(s => (NestHeld)Nested(2, s)).Count(v => v.Open is NestLeaf && v.Last is NestLeaf) >= 3);
            NestHeld[] values = seeds.Select(s => (NestHeld)Nested(2, s)).ToArray();
            var bytes = NinoSerializer.Serialize(values);
            var expected = new List<byte>(BitConverter.GetBytes(values.Length));
            foreach (NestHeld value in values)
                expected.AddRange(NinoSerializer.Serialize(value));
            CollectionAssert.AreEqual(expected.ToArray(), bytes);
            CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(NinoDeserializer.Deserialize<NestHeld[]>(bytes)));

            NestRoot[] mixed = values;
            CollectionAssert.AreEqual(Elements(mixed, mixed.Length), NinoSerializer.Serialize(new List<NestRoot>(mixed)));
        }

        [TestMethod]
        public void NestedObjectMadeByAConstructorIsFilledInARun()
        {
            NestRoot[] values = { Nested(1, 1), Nested(1, 4), Nested(1, 2) };
            var bytes = NinoSerializer.Serialize(values);
            var read = NinoDeserializer.Deserialize<NestRoot[]>(bytes);
            Assert.AreEqual((1, 7), (((NestMade)read[0]).Point.X, ((NestMade)read[0]).Point.Marker));
            Assert.IsNull(((NestMade)read[1]).Point);
            Assert.AreEqual((-2, 7), (((NestMade)read[2]).Point.Y, ((NestMade)read[2]).Point.Marker));
            Assert.AreEqual(7, ((NestMade)NinoDeserializer.Deserialize<NestRoot>(NinoSerializer.Serialize(values[0]))).Point.Marker);
        }

        [TestMethod]
        public void NestedBodiesRejectInvalidData()
        {
            NestRoot[] values = { Nested(1, 5), Nested(2, 5), null, Nested(2, 7), Nested(3, 6), Nested(4, 7), Nested(5, 9), Nested(6, 11), Nested(3, 4) };
            var bytes = NinoSerializer.Serialize(values);
            for (int length = 0; length < bytes.Length; length++)
            {
                var cut = bytes.AsSpan(0, length).ToArray();
                Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<NestRoot[]>(cut), $"{length} bytes");
                var target = NestedRun(values.Length, 7, length);
                Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(cut, ref target), $"{length} bytes, refill");
            }

            BitConverter.GetBytes(int.MaxValue).CopyTo(bytes, bytes.Length - NinoSerializer.Serialize(values[^1]).Length);
            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<NestRoot[]>(bytes));
        }

        [TestMethod]
        public void ARejectedItemLeavesItsEmptySlotEmpty()
        {
            // Bodies read in one piece, their object stored after it. The general reader (6, and 2 where it leaves the
            // piece) makes the object in its slot.
            foreach (int kind in new[] { 1, 3, 4, 5 })
            {
                var bytes = NinoSerializer.Serialize(new[] { Nested(kind, 5) });
                for (int length = 2 * sizeof(int); length < bytes.Length; length++)
                {
                    var cut = bytes.AsSpan(0, length).ToArray();
                    var target = new NestRoot[1];
                    Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(cut, ref target));
                    Assert.IsNull(target[0], $"kind {kind}, {length} bytes");
                }
            }
        }

        [TestMethod]
        public void NestedBodiesReadPastTheInlineDepth()
        {
            // Every depth of a run around NinoDepth.Inline: the bodies of a run that opens one there are deferred.
            NestRoot[] run = NestedRun(7, 6, 1);
            for (int i = 0; i < 135; i++)
                run = NestedRun(3, 6, i).Append(new NestRun { A = i, Run = run }).Concat(NestedRun(2, 6, i + 1000)).ToArray();
            var bytes = NinoSerializer.Serialize(run);
            var read = NinoDeserializer.Deserialize<NestRoot[]>(bytes);
            CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(read));
            NinoDeserializer.Deserialize(bytes, ref read);
            CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(read));
            for (int i = 134; i >= 0; i--)
            {
                CollectionAssert.AreEqual(NinoSerializer.Serialize(NestedRun(3, 6, i)), NinoSerializer.Serialize(read[..3]), $"level {i}");
                Assert.AreEqual(i, read[3].A);
                read = ((NestRun)read[3]).Run;
            }
        }

        [NinoType] public abstract class CopyWriteRoot { public int Inherited; }
        [NinoType] public sealed class CopyWriteA : CopyWriteRoot { public int Number; }
        [NinoType] public sealed class CopyWriteB : CopyWriteRoot { public int First; public int Second; }
        [NinoType] public sealed class CopyWriteProperty : CopyWriteRoot { public int Number { get; set; } }
        [NinoType] public sealed class CopyWriteText : CopyWriteRoot { public string Text; }
        [NinoType] public sealed class CopyWriteNested : CopyWriteRoot { public DispatchPayload Child; }
        [NinoType] public abstract class CopyWriteGeneric<T> { public T Inherited; }
        [NinoType] public sealed class CopyWriteGenericA : CopyWriteGeneric<int> { public int Number; }
        [NinoType] public sealed class CopyWriteGenericB : CopyWriteGeneric<int> { public int Number { get; set; } }
        [NinoType] public sealed class CopyWriteGenericC : CopyWriteGeneric<int> { public string Text; }

        [TestMethod]
        public void CopyWriteMixedRunsUseOneWireOrderAcrossFallbacks()
        {
            CopyWriteRoot[] values =
            {
                new CopyWriteA { Inherited = -1, Number = 11 },
                new CopyWriteB { Inherited = 2, First = 17, Second = 19 },
                new CopyWriteProperty { Inherited = 3, Number = 23 },
                new CopyWriteText { Inherited = 4, Text = new string('z', 513) },
                null,
                new CopyWriteNested { Inherited = 5, Child = new DispatchPayload { Number = 31 } },
                new CopyWriteB { Inherited = 6, First = 37, Second = -41 }
            };
            using var buffer = new NinoArrayBufferWriter(1);
            NinoSerializer.Serialize(values, buffer);
            CollectionAssert.AreEqual(Elements(values, values.Length), buffer.WrittenSpan.ToArray());
            var restored = NinoDeserializer.Deserialize<CopyWriteRoot[]>(buffer.WrittenSpan);
            Assert.AreEqual(23, ((CopyWriteProperty)restored[2]).Number);
            Assert.AreEqual(513, ((CopyWriteText)restored[3]).Text.Length);
            Assert.AreEqual(31, ((CopyWriteNested)restored[5]).Child.Number);
            Assert.AreEqual(-41, ((CopyWriteB)restored[6]).Second);

            CopyWriteGeneric<int>[] generic =
            {
                new CopyWriteGenericA { Inherited = 7, Number = -43 },
                new CopyWriteGenericB { Inherited = 8, Number = 47 },
                new CopyWriteGenericC { Inherited = 9, Text = "generic" },
                new CopyWriteGenericA { Inherited = 10, Number = 53 }
            };
            CollectionAssert.AreEqual(Elements(generic, generic.Length), NinoSerializer.Serialize(generic));
        }

        [NinoType] public abstract class WideRoot { public int Value; }
        [NinoType] public class WideA : WideRoot { }
        [NinoType] public class WideB : WideA { }
        [NinoType] public sealed class WideC : WideB { }
        [NinoType] public sealed class WideD : WideRoot { }
        [NinoType] public sealed class WideE : WideRoot { }
        [NinoType] public sealed class WideF : WideRoot { }
        [NinoType] public sealed class WideG : WideRoot { }
        [NinoType] public sealed class WideH : WideRoot { }
        [NinoType] public sealed class WideI : WideRoot { }
        [NinoType] public sealed class WideJ : WideRoot { }
        [NinoType] public sealed class WideK : WideRoot { }
        [NinoType] public sealed class WideL : WideRoot { }
        [NinoType] public sealed class WideM : WideRoot { }
        [NinoType] public sealed class WideN : WideRoot { }
        [NinoType] public sealed class WideO : WideRoot { }
        [NinoType] public sealed class WideP : WideRoot { }
        [NinoType] public sealed class WideQ : WideRoot { }
        [NinoType] public sealed class WideR : WideRoot { }
        [NinoType] public sealed class WideS : WideRoot { }
        [NinoType] public sealed class WideT : WideRoot { }
        [NinoType] public sealed class WideU : WideRoot { }
        [NinoType] public sealed class WideExtra : WideRoot { public int Extra; }
        [NinoType]
        public sealed class WideGap : WideRoot
        {
            public int First;
            [NinoIgnore] public int Unserialized;
            public int Last;
        }
        [NinoType] public sealed class WideGeneric<T> : WideB { public T Item; }
        [NinoType] public sealed class WideHolder { public WideRoot Value; }

        [TestMethod]
        public void WideDispatchWritesExactIdsAndBodiesAcrossSlots()
        {
            WideRoot[] values =
            {
                new WideA { Value = 1 }, new WideU { Value = 2 }, new WideC { Value = 3 }, null,
                new WideExtra { Value = 4, Extra = 42 }, new WideGeneric<int> { Value = 5, Item = 43 },
            };

            byte[] expected = Elements(values, values.Length);
            using var buffer = new NinoArrayBufferWriter(1);
            NinoSerializer.Serialize(values, buffer);
            CollectionAssert.AreEqual(expected, buffer.WrittenSpan.ToArray());
            CollectionAssert.AreEqual(expected, NinoSerializer.Serialize(values.ToList()));
            PairsMatch(values, static i => i);
            var keys = values.Where(static v => v != null).Select((value, i) => (value, i))
                .ToDictionary(static entry => entry.value, static entry => entry.i);
            CollectionAssert.AreEqual(Pairs(keys), NinoSerializer.Serialize(keys));
            foreach (var value in values)
            {
                var holder = new WideHolder { Value = value };
                Assert.AreEqual(value?.GetType(), NinoDeserializer.Deserialize<WideHolder>(
                    NinoSerializer.Serialize(holder)).Value?.GetType());
            }

            var roundTrip = NinoDeserializer.Deserialize<WideRoot[]>(expected);
            Assert.AreEqual(42, ((WideExtra)roundTrip[4]).Extra);
            Assert.AreEqual(43, ((WideGeneric<int>)roundTrip[5]).Item);
        }

#if NET8_0_OR_GREATER
        [TestMethod]
        public void WideDispatchRejectsAnUnregisteredRuntimeType()
        {
            var name = new System.Reflection.AssemblyName("UnregisteredWideSubtype");
            var assembly = System.Reflection.Emit.AssemblyBuilder.DefineDynamicAssembly(name,
                System.Reflection.Emit.AssemblyBuilderAccess.RunAndCollect);
            var type = assembly.DefineDynamicModule(name.Name).DefineType("Unknown",
                System.Reflection.TypeAttributes.Public, typeof(WideRoot)).CreateType();
            var value = (WideRoot)Activator.CreateInstance(type);
            Assert.ThrowsExactly<InvalidOperationException>(() => NinoSerializer.Serialize(value));
        }
#endif

        [TestMethod]
        public void WideDispatchReadsKnownGenericAndNullSlots()
        {
            WideRoot[] values =
            {
                new WideA { Value = 1 }, new WideB { Value = 2 }, new WideC { Value = 3 },
                new WideD { Value = 4 }, new WideE { Value = 5 }, new WideF { Value = 6 },
                new WideG { Value = 7 }, new WideH { Value = 8 }, new WideI { Value = 9 },
                null, new WideGeneric<int> { Value = 10, Item = 42 },
            };

            var bytes = NinoSerializer.Serialize(values);
            var target = new WideRoot[values.Length];
            var reused = new WideB();
            target[1] = reused;
            target[2] = new WideA();
            target[9] = new WideC();
            NinoDeserializer.Deserialize(bytes, ref target);

            Assert.AreSame(reused, target[1]);
            Assert.IsNull(target[9]);
            Assert.AreEqual(42, ((WideGeneric<int>)target[10]).Item);
            for (int i = 0; i < values.Length; i++)
            {
                Assert.AreEqual(values[i]?.GetType(), target[i]?.GetType());
                Assert.AreEqual(values[i]?.Value, target[i]?.Value);
            }
            CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(target));
        }

        [TestMethod]
        public void WideDispatchRejectsAnUnknownId()
        {
            var bytes = NinoSerializer.Serialize<WideRoot[]>(new WideRoot[] { new WideA { Value = 1 } });
            BitConverter.GetBytes(0x5EED1200).CopyTo(bytes, sizeof(int));
            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<WideRoot[]>(bytes));
            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<WideRoot>(bytes.AsSpan(sizeof(int))));
        }

        [TestMethod]
        public void WideFixedBodiesPreserveEachFieldAndSkipUnserializedStorage()
        {
            WideRoot[] values =
            {
                new WideExtra { Value = -10, Extra = 42 },
                new WideGap { Value = 7, First = -19, Unserialized = 99, Last = 53 },
                null,
                new WideA { Value = int.MinValue }
            };
            using var buffer = new NinoArrayBufferWriter(1);
            NinoSerializer.Serialize(values, buffer);
            CollectionAssert.AreEqual(Elements(values, values.Length), buffer.WrittenSpan.ToArray());
            var output = NinoDeserializer.Deserialize<WideRoot[]>(buffer.WrittenSpan);
            Assert.AreEqual(-10, output[0].Value);
            Assert.AreEqual(42, ((WideExtra)output[0]).Extra);
            var gap = (WideGap)output[1];
            Assert.AreEqual(7, gap.Value);
            Assert.AreEqual(-19, gap.First);
            Assert.AreEqual(53, gap.Last);
            Assert.AreEqual(0, gap.Unserialized);
            Assert.IsNull(output[2]);
            Assert.AreEqual(int.MinValue, output[3].Value);
        }

        [TestMethod]
        public void SmallRunsUseExactTypesAcrossStorage()
        {
            var compiled = CornerCompiler.Compile("""
                using System;
                using System.Collections.Generic;
                using Nino.Core;
                [NinoType] public abstract class SmallBase { public int X; }
                [NinoType] public class SmallA : SmallBase { public int Y; }
                [NinoType] public sealed class SmallB : SmallBase { public int Y, Z; }
                [NinoType] public sealed class SmallC : SmallA { public long Extra; }
                public static class SmallProbe
                {
                    public static bool RoundTrip()
                    {
                        var items = new SmallBase[] {
                            new SmallA { X = 1, Y = 2 }, null,
                            new SmallC { X = 3, Y = 4, Extra = long.MaxValue },
                            new SmallB { X = 5, Y = 6, Z = 7 }
                        };
                        var expected = new List<byte>(BitConverter.GetBytes(items.Length));
                        var keyed = new List<byte>(BitConverter.GetBytes(items.Length));
                        var map = new Dictionary<int, SmallBase>();
                        for (int i = 0; i < items.Length; i++)
                        {
                            var bytes = NinoSerializer.Serialize(items[i]);
                            expected.AddRange(bytes);
                            keyed.AddRange(BitConverter.GetBytes(i));
                            keyed.AddRange(bytes);
                            map.Add(i, items[i]);
                        }
                        using var buffer = new NinoArrayBufferWriter(1);
                        NinoSerializer.Serialize(items, buffer);
                        return buffer.WrittenSpan.SequenceEqual(expected.ToArray()) &&
                            NinoSerializer.Serialize(new LinkedList<SmallBase>(items)).AsSpan().SequenceEqual(buffer.WrittenSpan) &&
                            NinoSerializer.Serialize(map).AsSpan().SequenceEqual(keyed.ToArray()) &&
                            NinoDeserializer.Deserialize<SmallBase[]>(buffer.WrittenSpan)[2] is SmallC { Extra: long.MaxValue };
                    }
                }
                """);
            Assert.AreEqual(0, compiled.Errors.Length, compiled.ErrorText);
            Assert.IsFalse(compiled.GeneratedCode.Contains("INinoMappedCases", StringComparison.Ordinal));
            Assert.IsFalse(compiled.GeneratedCode.Contains("__WriteTypes.Map", StringComparison.Ordinal));
            Assert.IsTrue((bool)compiled.Assembly.GetType("SmallProbe").GetMethod("RoundTrip").Invoke(null, null));
        }

        [TestMethod]
        public void WideCopyRunPreservesBlockBoundariesNullsAndTheOddTail()
        {
            var subtypes = string.Join("\n", Enumerable.Range(0, 8).Select(static i =>
                $"[NinoType] public sealed class PairCase{i} : PairRoot {{ }}"));
            var compiled = CornerCompiler.Compile("""
                using System;
                using System.Collections.Generic;
                using Nino.Core;
                [NinoType] public abstract class PairRoot { public int Value; }
                public static class PairProbe
                {
                    public static bool RoundTrip()
                    {
                        // Both sides of the short-run cutoff must agree with single-value dispatch.
                        // The null at 9 is the odd one behind the pairs of a block.
                        foreach (int count in new[] { 0, 1, 4, 7, 8, 9, 10 })
                        {
                            var shortRun = new PairRoot[count];
                            var expectedShort = new List<byte>(BitConverter.GetBytes(count));
                            for (int i = 0; i < count; i++)
                            {
                                shortRun[i] = i == 2 || i == 9 ? null : new PairCase1 { Value = i };
                                expectedShort.AddRange(NinoSerializer.Serialize(shortRun[i]));
                            }
                            if (!NinoSerializer.Serialize(shortRun).AsSpan().SequenceEqual(expectedShort.ToArray()))
                                return false;
                        }
                        var input = new PairRoot[2051];
                        for (int i = 0; i < input.Length; i++)
                            input[i] = i % 2 == 0 ? new PairCase0 { Value = -i } : new PairCase1 { Value = i };
                        input[1023] = null;
                        input[1025] = null;
                        input[2049] = null;
                        var expected = new List<byte>(BitConverter.GetBytes(input.Length));
                        foreach (var value in input) expected.AddRange(NinoSerializer.Serialize(value));
                        using var buffer = new NinoArrayBufferWriter(1);
                        NinoSerializer.Serialize(input, buffer);
                        if (!buffer.WrittenSpan.SequenceEqual(expected.ToArray())) return false;
                        var output = NinoDeserializer.Deserialize<PairRoot[]>(buffer.WrittenSpan);
                        var first = output[0];
                        first.Value = 1234;
                        NinoDeserializer.Deserialize(buffer.WrittenSpan, ref output);
                        return ReferenceEquals(first, output[0]) &&
                            NinoSerializer.Serialize(output).AsSpan().SequenceEqual(buffer.WrittenSpan);
                    }
                }
                """ + subtypes);
            Assert.AreEqual(0, compiled.Errors.Length, compiled.ErrorText);
            StringAssert.Contains(compiled.GeneratedCode, "NinoDispatch.WriteRun(default(__WriteCases), run, ref target)");
            StringAssert.Contains(compiled.GeneratedCode, "NinoDispatch.WriteRun<__WriteCases>(__WriteTypes.Map, run, ref target)");
            Assert.IsTrue((bool)compiled.Assembly.GetType("PairProbe").GetMethod("RoundTrip").Invoke(null, null));
        }

        [TestMethod]
        public void AClassBelowARootWritesManySubtypesThroughAMapOfItsOwn()
        {
            // Half of the root's subtypes, enough for a map, with more bodies of strings than the JIT inlines into one
            // method: the map's switch calls those beyond that.
            var subtypes = string.Concat(Enumerable.Range(0, 25).Select(static i =>
                $"[NinoType] public sealed class MidCase{i} : MidClass {{ public {(i == 0 ? "int" : "string")} Value; }}\n" +
                $"[NinoType] public sealed class TopCase{i} : MidRoot {{ public string Value; }}\n"));
            var compiled = CornerCompiler.Compile("""
                using System;
                using System.Collections.Generic;
                using Nino.Core;
                [NinoType] public abstract class MidRoot { }
                [NinoType] public abstract class MidClass : MidRoot { }
                public static class MidProbe
                {
                    public static bool RoundTrip()
                    {
                        var items = new MidClass[] {
                            new MidCase0 { Value = 7 }, new MidCase1 { Value = "a" }, null, new MidCase8 { Value = new string('b', 300) },
                            new MidCase24 { Value = "c" }
                        };
                        var expected = new List<byte>(BitConverter.GetBytes(items.Length));
                        foreach (MidRoot item in items) expected.AddRange(NinoSerializer.Serialize(item));
                        using var buffer = new NinoArrayBufferWriter(1);
                        NinoSerializer.Serialize(items, buffer);
                        var output = NinoDeserializer.Deserialize<List<MidClass>>(buffer.WrittenSpan);
                        return buffer.WrittenSpan.SequenceEqual(expected.ToArray()) &&
                            output[1] is MidCase1 { Value: "a" } && output[2] == null &&
                            NinoSerializer.Serialize(output).AsSpan().SequenceEqual(buffer.WrittenSpan);
                    }
                }
                """ + subtypes);
            Assert.AreEqual(0, compiled.Errors.Length, compiled.ErrorText);
            Assert.IsTrue(CallsBodies(compiled.GeneratedCode, "partial struct MidClassFormatter"));
            Assert.IsTrue((bool)compiled.Assembly.GetType("MidProbe").GetMethod("RoundTrip").Invoke(null, null));
        }

        [NinoType] public abstract class BoundedSequenceBase { public int Number; }

        [NinoType]
        public sealed class BoundedSequenceArray : BoundedSequenceBase
        {
            public string Text;
            public NinoNullable<int>[] Samples;
        }

        [NinoType]
        public sealed class BoundedSequenceList : BoundedSequenceBase
        {
            public List<NinoNullable<int>> Samples;
            public string Text;
        }

        [NinoType] public sealed class BoundedSequenceFixed : BoundedSequenceBase { public int Extra; }

        [NinoType] public abstract class ArrayOnlyBase { }

        [NinoType]
        public sealed class ArrayOnlyBody : ArrayOnlyBase
        {
            public int[] Values;
        }

        [TestMethod]
        public void BoundedSequenceBodiesPreserveBytesWithAndWithoutGrowth()
        {
            var samples = Enumerable.Range(0, 4096).Select(i => i % 2 == 0 ? new NinoNullable<int>(i) : default).ToArray();
            BoundedSequenceBase[] values =
            {
                new BoundedSequenceArray { Number = 3, Text = new string('λ', 1536), Samples = samples },
                new BoundedSequenceList { Number = -5, Text = "short", Samples = samples.ToList() },
                new BoundedSequenceArray { Number = 7, Text = "null array" },
                new BoundedSequenceList { Number = 9, Samples = new List<NinoNullable<int>>() },
                new BoundedSequenceList { Number = 11, Text = "null list" }
            };
            var expected = new List<byte>(BitConverter.GetBytes(values.Length));
            foreach (var value in values)
                expected.AddRange(NinoSerializer.Serialize(value));

            using var growing = new NinoArrayBufferWriter(1);
            using var ready = new NinoArrayBufferWriter(expected.Count + 64);
            NinoSerializer.Serialize(values, growing);
            NinoSerializer.Serialize(values, ready);
            CollectionAssert.AreEqual(expected.ToArray(), growing.WrittenSpan.ToArray());
            CollectionAssert.AreEqual(expected.ToArray(), ready.WrittenSpan.ToArray());

            var restored = NinoDeserializer.Deserialize<BoundedSequenceBase[]>(ready.WrittenSpan);
            CollectionAssert.AreEqual(samples, ((BoundedSequenceArray)restored[0]).Samples);
            CollectionAssert.AreEqual(samples, ((BoundedSequenceList)restored[1]).Samples);
            Assert.IsNull(((BoundedSequenceArray)restored[2]).Samples);
            Assert.AreEqual(0, ((BoundedSequenceList)restored[3]).Samples.Count);
            Assert.IsNull(((BoundedSequenceList)restored[4]).Samples);

            ArrayOnlyBase[] only = { new ArrayOnlyBody { Values = new[] { 17, 29, -5 } } };
            ready.ResetWrittenCount();
            NinoSerializer.Serialize(only, ready);
            var onlyRestored = NinoDeserializer.Deserialize<ArrayOnlyBase[]>(ready.WrittenSpan);
            CollectionAssert.AreEqual(((ArrayOnlyBody)only[0]).Values, ((ArrayOnlyBody)onlyRestored[0]).Values);
        }

        [TestMethod]
        public void OrdinalRunReloadsSlotsAfterBufferGrowth()
        {
            string text = new string('a', 1024);
            var random = new Random(277);
            BoundedSequenceBase[] values = Enumerable.Range(0, 4096)
                .Select(i => (BoundedSequenceBase)new BoundedSequenceArray { Number = i, Text = text })
                .OrderBy(_ => random.Next())
                .ToArray();
            var pool = new OnRentPool();
            using var growing = new NinoArrayBufferWriter(sizeof(int), pool);
            // Leave the first pair alone: the portable loop can load both slots before growing.
            pool.OnNextRent = () =>
            {
                values[2] = new BoundedSequenceList { Number = -5, Samples = new List<NinoNullable<int>> { 23 } };
                values[3] = null;
                values[4] = new BoundedSequenceFixed { Number = -13, Extra = 47 };
            };

            NinoSerializer.Serialize(values, growing);
            Assert.IsNull(pool.OnNextRent);
            CollectionAssert.AreEqual(NinoSerializer.Serialize(values), growing.WrittenSpan.ToArray());

            var restored = NinoDeserializer.Deserialize<BoundedSequenceBase[]>(growing.WrittenSpan);
            Assert.AreEqual(-5, ((BoundedSequenceList)restored[2]).Number);
            Assert.IsNull(restored[3]);
            Assert.AreEqual(47, ((BoundedSequenceFixed)restored[4]).Extra);
        }

        internal sealed class OnRentPool : ArrayPool<byte>
        {
            public Action OnNextRent;

            public override byte[] Rent(int minimumLength)
            {
                Action callback = OnNextRent;
                OnNextRent = null;
                callback?.Invoke();
                return new byte[minimumLength];
            }

            public override void Return(byte[] array, bool clearArray = false) { }
        }

        [TestMethod]
        public void ClosedGenericBaseUsesWideDispatch()
        {
            var subtypes = string.Join("\n", Enumerable.Range(0, 22).Select(static i =>
                $"[NinoType] public sealed class Case{i} : Wide<int> {{ }}"));
            var compiled = CornerCompiler.Compile("""
                using Nino.Core;
                [NinoType] public abstract class Wide<T> { public int Value; }
                public static class Probe
                {
                    public static bool RoundTrip()
                    {
                        Wide<int>[] input = { new Case0 { Value = 17 }, null, new Case21 { Value = 42 } };
                        var output = NinoDeserializer.Deserialize<Wide<int>[]>(NinoSerializer.Serialize(input));
                        return output[0] is Case0 { Value: 17 } && output[1] is null && output[2] is Case21 { Value: 42 };
                    }
                }
                """ + subtypes);
            Assert.AreEqual(0, compiled.Errors.Length, compiled.ErrorText);
            StringAssert.Contains(compiled.GeneratedCode, "NinoDispatch.WriteMap");
            Assert.IsTrue((bool)compiled.Assembly.GetType("Probe").GetMethod("RoundTrip").Invoke(null, null));
        }

        [TestMethod]
        public void MixedListWritesTheSameBytesBeforeAndAfterHeaderCapture()
        {
            var values = new List<CacheRoot>
            {
                new CacheOpen { A = 1, B = 2 }, null, new CacheLeaf { A = 3, B = 4, C = 5 },
                new CacheTracked { A = 6, B = 7, D = 8 },
            };

            byte[] first = NinoSerializer.Serialize(values);
            CollectionAssert.AreEqual(first, NinoSerializer.Serialize(values));
            CollectionAssert.AreEqual(Elements(values, values.Count), first);

            var result = NinoDeserializer.Deserialize<List<CacheRoot>>(first);
            Assert.AreEqual(2, ((CacheOpen)result[0]).B);
            Assert.AreEqual(typeof(CacheOpen), result[0].GetType());
            Assert.IsNull(result[1]);
            Assert.AreEqual(5, ((CacheLeaf)result[2]).C);
            Assert.AreEqual(8, ((CacheTracked)result[3]).D);
        }

        [TestMethod]
        public void ElementLoopWritesWhatEachElementWritesAlone()
        {
            DispatchRoot[] values =
            {
                new DispatchSibling { A = 1, D = 2.5 }, null, new DispatchLeaf { A = 3, B = "leaf", C = 4 },
                new DispatchMid { A = 5, B = "mid" }, new DispatchHolder { A = 6, Kids = new List<DispatchRoot> { null } },
            };
            var expected = new List<byte>(BitConverter.GetBytes(values.Length));
            foreach (var value in values)
                expected.AddRange(NinoSerializer.Serialize(value));

            CollectionAssert.AreEqual(expected.ToArray(), NinoSerializer.Serialize(values));
            CollectionAssert.AreEqual(expected.ToArray(), NinoSerializer.Serialize(values.ToList()));
        }

        /// <summary>
        /// The run loop keeps the writer's cursor in locals: a buffer that starts at one byte grows in the middle of the
        /// run, at a null, at a raw body and at a body written through the writer (a string), and the bytes match.
        /// </summary>
        [TestMethod]
        public void ElementLoopGrowsTheBufferInTheRun()
        {
            var values = new ForwardRoot[1000];
            for (int i = 0; i < values.Length; i++)
            {
                values[i] = (i % 5) switch
                {
                    0 => null,
                    1 => new ForwardA { A = i, B = -i, C = i * 3 },
                    2 => new ForwardB { A = i, B = i + 1, D = "s" + i },
                    3 => new ForwardC { A = i, B = 7, E = long.MaxValue - i },
                    _ => new ForwardOther { A = i, F = i / 3.0 },
                };
            }

            var expected = new List<byte>(BitConverter.GetBytes(values.Length));
            foreach (var value in values)
                expected.AddRange(NinoSerializer.Serialize(value));
            foreach (var collection in new object[] { values, values.ToList() })
            {
                using var buffer = new NinoArrayBufferWriter(1);
                if (collection is ForwardRoot[] array)
                    NinoSerializer.Serialize(array, buffer);
                else
                    NinoSerializer.Serialize((List<ForwardRoot>)collection, buffer);
                CollectionAssert.AreEqual(expected.ToArray(), buffer.WrittenSpan.ToArray());
                CollectionAssert.AreEqual(values, NinoDeserializer.Deserialize<ForwardRoot[]>(buffer.WrittenSpan),
                    ForwardComparer.Instance);
            }
        }

        private sealed class ForwardComparer : System.Collections.IComparer
        {
            public static readonly ForwardComparer Instance = new();

            public int Compare(object x, object y) => (x, y) switch
            {
                (null, null) => 0,
                (ForwardA a, ForwardA b) when a.A == b.A && a.B == b.B && a.C == b.C => 0,
                (ForwardB a, ForwardB b) when a.A == b.A && a.B == b.B && a.D == b.D => 0,
                (ForwardC a, ForwardC b) when a.A == b.A && a.B == b.B && a.E == b.E => 0,
                (ForwardOther a, ForwardOther b) when a.A == b.A && a.F == b.F => 0,
                _ => 1,
            };
        }

        /// <summary>
        /// Arrays, lists and dictionary values of <typeparamref name="T"/> write each element as it writes alone (the
        /// element loops go through the generated WriteRun, the dispatch inline), and so does every other collection
        /// that holds them (#349): a set's entries, a ring, an <c>ImmutableArray</c>, a linked list's nodes, and the
        /// values of a sorted, a concurrent and a sorted-list dictionary and of an array of pairs after their keys.
        /// </summary>
        private static void ElementsMatch<T>(params T[] values) where T : class
        {
            var elements = new List<byte>();
            var pairs = new List<byte>(BitConverter.GetBytes(values.Length));
            for (int i = 0; i < values.Length; i++)
            {
                var alone = NinoSerializer.Serialize(values[i]);
                elements.AddRange(alone);
                pairs.AddRange(BitConverter.GetBytes(i));
                pairs.AddRange(alone);
            }

            var expected = BitConverter.GetBytes(values.Length).Concat(elements).ToArray();
            CollectionAssert.AreEqual(expected, NinoSerializer.Serialize(values));
            CollectionAssert.AreEqual(expected, NinoSerializer.Serialize(values.ToList()));
            var dictionary = new Dictionary<int, T>();
            for (int i = 0; i < values.Length; i++)
                dictionary.Add(i, values[i]);
            CollectionAssert.AreEqual(pairs.ToArray(), NinoSerializer.Serialize(dictionary));

            CollectionAssert.AreEqual(expected, NinoSerializer.Serialize(new HashSet<T>(values, ByReference<T>.Instance)));
            CollectionAssert.AreEqual(expected, NinoSerializer.Serialize(new Queue<T>(values)));
            CollectionAssert.AreEqual(expected, NinoSerializer.Serialize(ImmutableArray.Create(values)));
            CollectionAssert.AreEqual(expected, NinoSerializer.Serialize(new LinkedList<T>(values)));
            CollectionAssert.AreEqual(pairs.ToArray(), NinoSerializer.Serialize(new SortedDictionary<int, T>(dictionary)));
            CollectionAssert.AreEqual(pairs.ToArray(), NinoSerializer.Serialize(new SortedList<int, T>(dictionary)));
            CollectionAssert.AreEqual(pairs.ToArray(), NinoSerializer.Serialize(dictionary.ToArray()));
            var concurrent = new ConcurrentDictionary<int, T>(dictionary);
            CollectionAssert.AreEqual(Pairs(concurrent, concurrent.Count), NinoSerializer.Serialize(concurrent));
            // Gathered a chunk at a time (Nino.Immutable): a tree's nodes, a stack's (bottom to top) and a queue's, a
            // hash tree's buckets in their enumeration order, and a sorted tree's pairs.
            CollectionAssert.AreEqual(expected, NinoSerializer.Serialize(ImmutableList.CreateRange(values)));
            CollectionAssert.AreEqual(expected, NinoSerializer.Serialize(ImmutableStack.CreateRange(values)));
            CollectionAssert.AreEqual(expected, NinoSerializer.Serialize(ImmutableQueue.CreateRange(values)));
            var hashSet = ImmutableHashSet.CreateRange(ByReference<T>.Instance, values.Where(v => v != null));
            CollectionAssert.AreEqual(Elements(hashSet, hashSet.Count), NinoSerializer.Serialize(hashSet));
            var immutable = ImmutableDictionary.CreateRange(dictionary);
            CollectionAssert.AreEqual(Pairs(immutable, immutable.Count), NinoSerializer.Serialize(immutable));
            CollectionAssert.AreEqual(pairs.ToArray(), NinoSerializer.Serialize(ImmutableSortedDictionary.CreateRange(dictionary)));

            // Keys the generated run loop takes (HasRunLoop: their memory is their wire form, or strings).
            PairsMatch(values, i => "key" + i);
            PairsMatch(values, i => (long)i << 40);
            PairsMatch(values, i => (uint)i);
            PairsMatch(values, i => (DispatchKey)i);
            PairsMatch(values, i => (short)i);
        }

        /// <summary>
        /// A dictionary of <paramref name="values"/> writes its count, then each key and each value as they write
        /// alone, in its enumeration order: whole, and with an entry removed (no longer read in place).
        /// </summary>
        private static void PairsMatch<TKey, T>(T[] values, Func<int, TKey> key)
        {
            var dictionary = new Dictionary<TKey, T>();
            for (int i = 0; i < values.Length; i++)
                dictionary.Add(key(i), values[i]);
            CollectionAssert.AreEqual(Pairs(dictionary), NinoSerializer.Serialize(dictionary));

            dictionary.Add(key(values.Length), values[0]);
            dictionary.Remove(key(0));
            CollectionAssert.AreEqual(Pairs(dictionary), NinoSerializer.Serialize(dictionary));
        }

        private static byte[] Pairs<TKey, T>(Dictionary<TKey, T> dictionary) => Pairs(dictionary, dictionary.Count);

        private static byte[] Elements<T>(IEnumerable<T> values, int count)
        {
            var expected = new List<byte>(BitConverter.GetBytes(count));
            foreach (var value in values)
                expected.AddRange(NinoSerializer.Serialize(value));
            return expected.ToArray();
        }

        private static byte[] Pairs<TKey, T>(IEnumerable<KeyValuePair<TKey, T>> dictionary, int count)
        {
            var expected = new List<byte>(BitConverter.GetBytes(count));
            foreach (var pair in dictionary)
            {
                expected.AddRange(NinoSerializer.Serialize(pair.Key));
                expected.AddRange(NinoSerializer.Serialize(pair.Value));
            }

            return expected.ToArray();
        }

        /// <summary>Equal only to itself, as values of a type that overrides Equals are not.</summary>
        private sealed class ByReference<T> : IEqualityComparer<T> where T : class
        {
            public static readonly ByReference<T> Instance = new();

            public bool Equals(T x, T y) => ReferenceEquals(x, y);

            public int GetHashCode(T value) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(value);
        }

        public enum DispatchKey
        {
        }

        [TestMethod]
        public void PolymorphicDictionariesRoundTripAtEverySize()
        {
            foreach (int count in new[] { 1, 4, 12, 32, 100 })
            {
                var byInt = new Dictionary<int, DispatchRoot>();
                var byString = new Dictionary<string, DispatchRoot>();
                for (int i = 0; i < count; i++)
                {
                    DispatchRoot value = (i % 4) switch
                    {
                        0 => new DispatchSibling { A = i, D = i * 0.5 },
                        1 => new DispatchLeaf { A = i, B = "leaf" + i, C = -i },
                        2 => new DispatchMid { A = i, B = "mid" + i },
                        _ => i % 8 == 3 ? null : new DispatchHolder { A = i, Kids = new List<DispatchRoot> { null } },
                    };
                    byInt.Add(i * 7, value);
                    byString.Add("k" + i, value);
                }

                RoundTrips(byInt);
                RoundTrips(byString);
            }
        }

        [TestMethod]
        public void PolymorphicDictionariesOfStructKeysRoundTrip()
        {
            // Pairs read into a new dictionary's entries, its buckets built after them (HashTables.Link).
            var byGuid = new Dictionary<Guid, DispatchRoot>();
            for (int i = 0; i < 40; i++)
                byGuid.Add(new Guid(i, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10),
                    i % 3 == 0 ? new DispatchSibling { A = i } : i % 3 == 1 ? null : new DispatchLeaf { A = i, C = i });
            RoundTrips(byGuid);
            var back = NinoDeserializer.Deserialize<Dictionary<Guid, DispatchRoot>>(NinoSerializer.Serialize(byGuid));
            back.Add(Guid.Empty, new DispatchMid { B = "added" });
            Assert.IsTrue(back.Remove(new Guid(3, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10)));
            Assert.AreEqual(40, back.Count);
            Assert.AreEqual("added", ((DispatchMid)back[Guid.Empty]).B);
        }

        [TestMethod]
        public void PolymorphicDictionaryWithAKeyTwiceIsInvalidData()
        {
            // A dictionary's bytes are its count and its pairs, as a list of pairs writes them. Five pairs: from four on
            // the pairs are read into the entries and linked after (NinoEntries, HashTables.Link), so a rejected read
            // leaves the dictionary empty; below four each pair is inserted as it is read.
            var pairs = new List<KeyValuePair<int, DispatchRoot>>
            {
                new(1, new DispatchSibling { A = 1 }), new(2, null), new(3, new DispatchMid { B = "3" }),
                new(4, new DispatchLeaf { A = 4 }), new(1, new DispatchLeaf { A = 2 }),
            };
            var bytes = NinoSerializer.Serialize(pairs);
            var e = Assert.ThrowsExactly<NinoDataException>(() =>
                NinoDeserializer.Deserialize<Dictionary<int, DispatchRoot>>(bytes));
            StringAssert.Contains(e.Message, "twice");

            // Into an existing empty dictionary: rejected, and left empty and usable.
            var target = new Dictionary<int, DispatchRoot>();
            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(bytes, ref target));
            Assert.AreEqual(0, target.Count);
            Assert.IsFalse(target.ContainsKey(1));
            target.Add(5, new DispatchMid { B = "five" });
            Assert.AreEqual("five", ((DispatchMid)target[5]).B);
        }

        [TestMethod]
        public void PolymorphicDictionaryCutShortLeavesNothingBehind()
        {
            var source = new Dictionary<int, DispatchRoot>();
            for (int i = 0; i < 12; i++)
                source.Add(i, new DispatchMid { A = i, B = "v" + i });
            var bytes = NinoSerializer.Serialize(source);
            // The wire prefix is the count and eleven complete pairs. Cut the final key and type id at each byte.
            var prefix = source.Take(11).ToDictionary(pair => pair.Key, pair => pair.Value);
            int lastPair = NinoSerializer.Serialize(prefix).Length;
            foreach (int cut in new[] { 6, bytes.Length / 2, bytes.Length - 1 }
                         .Concat(Enumerable.Range(lastPair, 2 * sizeof(int))))
            {
                var data = bytes.AsSpan(0, cut).ToArray();
                Assert.ThrowsExactly<NinoDataException>(() =>
                    NinoDeserializer.Deserialize<Dictionary<int, DispatchRoot>>(data));
                var target = new Dictionary<int, DispatchRoot>();
                Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(data, ref target));
                Assert.AreEqual(0, target.Count);
                // Its entries hold none of the values read before the data ran out.
                foreach (var pair in target)
                    Assert.Fail("an entry was left: " + pair.Key);
                NinoDeserializer.Deserialize(bytes, ref target);
                Assert.AreEqual(12, target.Count);
                Assert.AreEqual("v7", ((DispatchMid)target[7]).B);
            }
        }

        [TestMethod]
        public void ElementLoopReadsIntoListsOfOtherSubtypes()
        {
            // Null slots and slots of the same subtype read in place; a slot of another type is replaced, a body that
            // nests is read deeper, and an id the dispatch does not know is invalid data.
            DispatchRoot[] values =
            {
                new DispatchSibling { A = 1, D = 2 }, new DispatchLeaf { A = 3, C = 4 }, null,
                new DispatchHolder { A = 5, Kids = new List<DispatchRoot> { new DispatchMid { B = "kid" } } },
                new DispatchMid { A = 6, B = "m" },
            };
            var bytes = NinoSerializer.Serialize(values.ToList());
            var sameSibling = new DispatchSibling { D = 9 };
            var target = new List<DispatchRoot>
            {
                sameSibling, new DispatchSibling(), new DispatchMid(), new DispatchLeaf(), new DispatchHolder(),
            };
            NinoDeserializer.Deserialize(bytes, ref target);
            Assert.AreSame(sameSibling, target[0]);
            Assert.AreEqual(2d, ((DispatchSibling)target[0]).D);
            Assert.AreEqual(4, ((DispatchLeaf)target[1]).C);
            Assert.IsNull(target[2]);
            Assert.AreEqual("kid", ((DispatchMid)((DispatchHolder)target[3]).Kids[0]).B);
            Assert.AreEqual("m", ((DispatchMid)target[4]).B);
            CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(target));

            // An id no subtype has.
            var unknown = bytes.ToArray();
            BitConverter.GetBytes(0x5EED1234).CopyTo(unknown, 4);
            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<List<DispatchRoot>>(unknown));
        }

        private static void RoundTrips<TKey>(Dictionary<TKey, DispatchRoot> dictionary)
        {
            var bytes = NinoSerializer.Serialize(dictionary);
            var back = NinoDeserializer.Deserialize<Dictionary<TKey, DispatchRoot>>(bytes);
            Assert.AreEqual(dictionary.Count, back.Count);
            foreach (var pair in dictionary)
            {
                var read = back[pair.Key];
                Assert.AreEqual(pair.Value?.GetType(), read?.GetType());
                Assert.AreEqual(pair.Value?.A, read?.A);
            }

            CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(back));
        }

        [TestMethod]
        public void TruncatedFlatSubtypeBodyIsEndOfDataInArraysAndLists()
        {
            ForwardRoot last = new ForwardOther { A = 7, F = 2.5 };
            ForwardRoot[] values = { new ForwardA { A = 1, B = 2, C = 3 }, last };
            byte[] bytes = NinoSerializer.Serialize(values);
            CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(values.ToList()));

            byte[] element = NinoSerializer.Serialize(last);
            int lastId = bytes.Length - element.Length;
            for (int length = lastId; length < bytes.Length; length++)
            {
                byte[] data = bytes.AsSpan(0, length).ToArray();
                ForwardRoot[] array = { new ForwardA(), new ForwardOther() };
                var list = new List<ForwardRoot> { new ForwardA(), new ForwardOther() };
                Check(() => NinoDeserializer.Deserialize<ForwardRoot[]>(data));
                Check(() => NinoDeserializer.Deserialize<List<ForwardRoot>>(data));
                Check(() => NinoDeserializer.Deserialize(data, ref array));
                Check(() => NinoDeserializer.Deserialize(data, ref list));
            }

            for (int length = 0; length < element.Length; length++)
            {
                byte[] data = element.AsSpan(0, length).ToArray();
                Check(() => NinoDeserializer.Deserialize<ForwardRoot>(data));
            }

            static void Check(Action read) =>
                Assert.AreEqual("Nino: unexpected end of data.", Assert.ThrowsExactly<NinoDataException>(read).Message);
        }

        [TestMethod]
        public void EveryDispatchingBaseWritesElementsAsAlone()
        {
            // An instantiable base (its own id first), a middle class, a generic root and a generic subtype's base.
            ElementsMatch<DelegLevel1>(new DelegLevel1 { A = 1, Name = "one" }, null,
                new DelegLevel2 { A = 2, Items = new List<int> { 3 } }, new DelegLevel3 { A = 4, D = 5, E = 6 });
            ElementsMatch<DelegLevel2>(new DelegLevel2 { A = 7 }, new DelegLevel3 { A = 8, E = 9 }, null);
            ElementsMatch<PureBox<int>>(new PureIntBox { Value = 1, X = 2 }, null, new PureIntBox { Value = 3 });
            ElementsMatch<GenericPolyBase>(new GenericPolyIntBox { Id = 1, Value = 2 }, null);
            ElementsMatch<NonGenericPolyBase>(new NonGenericPolyLeaf { Id = 5, Value = 6 }, null);
            ElementsMatch<TrackedBox<int>>(new TrackedIntBox { Value = 1 }, null);
        }

        [TestMethod]
        public void ClosedGenericDispatchWritesAndReadsRunsOfKnownSubtypes()
        {
#if ENABLE_IL2CPP
            Assert.IsFalse(NinoTopFormatter<PureBox<int>>.Formatter.Facts.Runs); // each value through the dispatch
#else
            Assert.IsTrue(NinoTopFormatter<PureBox<int>>.Formatter.Facts.Runs);
#endif
            Assert.IsTrue(NinoTopFormatter<PureBox<int>>.Formatter.Facts.ReadRuns);
            Assert.IsFalse(NinoTopFormatter<PureBox<string>>.Formatter.Facts.Runs);
            Assert.IsFalse(NinoTopFormatter<PureBox<string>>.Formatter.Facts.ReadRuns);
            PureBox<int>[] values = { new PureIntBox { Value = 1, X = 2 }, null!, new PureIntBox { Value = 3 } };
            byte[] arrayBytes = NinoSerializer.Serialize(values);
            CollectionAssert.AreEqual(arrayBytes,
                NinoSerializer.Serialize(NinoDeserializer.Deserialize<PureBox<int>[]>(arrayBytes)));
            var map = new Dictionary<int, PureBox<int>> { [1] = values[0], [2] = values[1], [3] = values[2] };
            map.Remove(2);
            Assert.IsTrue(map.TryAdd(4, null!));

            var expected = map.SelectMany(pair => NinoSerializer.Serialize(pair)).ToArray();
            byte[] bytes = NinoSerializer.Serialize(map);
            CollectionAssert.AreEqual(expected, bytes.AsSpan(sizeof(int)).ToArray());
            var target = map.ToDictionary(pair => pair.Key, pair => pair.Value);
            NinoDeserializer.Deserialize(bytes, ref target);
            CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(target));
        }

        [TestMethod]
        public void DeepElementLoopsRoundTrip()
        {
            // Past NinoDepth.Inline open bodies, the loop writes each element through the dispatch's deep path.
            DispatchRoot node = new DispatchSibling { A = -1, D = 1 };
            for (int i = 0; i < 300; i++)
                node = new DispatchHolder { A = i, Kids = new List<DispatchRoot> { node, null, new DispatchMid { B = "m" + i } } };

            var bytes = NinoSerializer.Serialize(node);
            var back = NinoDeserializer.Deserialize<DispatchRoot>(bytes);
            CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(back));
            int depth = 0;
            while (back is DispatchHolder holder)
            {
                Assert.IsNull(holder.Kids[1]);
                Assert.AreEqual("m" + holder.A, ((DispatchMid)holder.Kids[2]).B);
                back = holder.Kids[0];
                depth++;
            }

            Assert.AreEqual(300, depth);
            Assert.AreEqual(1d, ((DispatchSibling)back).D);
        }

        [TestMethod]
        public void DeepReadsIntoExistingInstancesGoThroughTheRegistry()
        {
            // The switch reads only shallow bodies into null or the same subtype; past NinoDepth.Inline open bodies, and
            // into a slot holding another type, the registry reads, reusing an instance of the same subtype there too.
            DispatchRoot Chain(int depth, Func<int, DispatchRoot> leaf)
            {
                DispatchRoot node = leaf(-1);
                for (int i = 0; i < depth; i++)
                    node = new DispatchHolder { A = i, Kids = new List<DispatchRoot> { node, leaf(i) } };
                return node;
            }

            var bytes = NinoSerializer.Serialize(Chain(200, i => new DispatchSibling { A = i, D = i * 2 }));
            // The target: the same holders, its leaves of another type every other level and of the same type else.
            DispatchRoot target = Chain(200, i => i % 2 == 0 ? new DispatchMid { B = "old" } : new DispatchSibling());
            var kept = new List<DispatchRoot>();
            for (var node = target; node is DispatchHolder h; node = h.Kids[0])
                kept.Add(h.Kids[1]);

            NinoDeserializer.Deserialize(bytes, ref target);
            CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(target));
            int level = 0;
            for (var node = target; node is DispatchHolder h; node = h.Kids[0], level++)
            {
                var leaf = (DispatchSibling)h.Kids[1];
                Assert.AreEqual(h.A * 2d, leaf.D);
                if (kept[level] is DispatchSibling)
                    Assert.AreSame(kept[level], leaf);
            }

            Assert.AreEqual(200, level);
        }

        [TestMethod]
        public void EveryLevelRoundTrips()
        {
            DispatchRoot[] values =
            {
                new DispatchMid { A = 1, B = "m" }, new DispatchLeaf { A = 2, B = "l", C = 3 },
                new DispatchSibling { A = 4, D = 5.5 }, null,
            };
            var back = NinoDeserializer.Deserialize<DispatchRoot[]>(NinoSerializer.Serialize(values));
            Assert.AreEqual("m", ((DispatchMid)back[0]).B);
            Assert.AreEqual(3, ((DispatchLeaf)back[1]).C);
            Assert.AreEqual(5.5, ((DispatchSibling)back[2]).D);
            Assert.IsNull(back[3]);

            // Through the middle class: its own type and its subtype.
            DispatchMid mid = new DispatchLeaf { A = 7, B = "x", C = 8 };
            var midBack = NinoDeserializer.Deserialize<DispatchMid>(NinoSerializer.Serialize(mid));
            Assert.AreEqual(8, ((DispatchLeaf)midBack).C);
            midBack = NinoDeserializer.Deserialize<DispatchMid>(NinoSerializer.Serialize(new DispatchMid { B = "own" }));
            Assert.AreEqual(typeof(DispatchMid), midBack.GetType());
        }

        /// <summary>
        /// A slot of a class below the root rejects a sibling, in the class's own switch (DispatchMid) or before it
        /// forwards to the root's (SlotMiddle). The check must hold in optimized code, where the JIT knows the slot's
        /// declared type (a check of the object behind the read was folded away), for every kind of slot, and leave no
        /// sibling behind in the caller's variable. The sleeps let the tier-up timer run between bursts.
        /// </summary>
        [TestMethod]
        [Timeout(60000)]
        public void SiblingInAMiddleSlotIsRejectedInOptimizedCode()
        {
            var sibling = new DispatchSibling { A = 1, D = 2 };
            var one = NinoSerializer.Serialize<DispatchRoot>(sibling);
            var array = NinoSerializer.Serialize(new DispatchRoot[] { new DispatchMid(), sibling });
            var map = NinoSerializer.Serialize(new Dictionary<int, DispatchRoot> { [1] = sibling });
            var forwarded = NinoSerializer.Serialize(new SlotRoot[] { new SlotSibling { Name = "sibling" } });
            for (int burst = 0; burst < 10; burst++, System.Threading.Thread.Sleep(120))
            {
                for (int i = 0; i < 100; i++)
                {
                    Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<DispatchMid>(one));
                    Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<DispatchMid[]>(array));
                    Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<List<DispatchMid>>(array));
                    Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<Dictionary<int, DispatchMid>>(map));

                    DispatchMid target = null;
                    Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(one, ref target));
                    Assert.IsNull(target);
                    var slots = new DispatchMid[2];
                    Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(array, ref slots));
                    foreach (object slot in slots)
                        Assert.IsTrue(slot is null or DispatchMid);

                    var middles = new SlotMiddle[1];
                    Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(forwarded, ref middles));
                    AssertHoldsMiddle(middles[0]);
                }
            }
        }

        /// <summary>
        /// A read stores a new object in the slot before it reads its members, so data that names a sibling and then
        /// ends inside its body never reaches a check behind the read: the sibling must be rejected before it is stored,
        /// in every kind of slot, whatever the slot held (#495).
        /// </summary>
        [TestMethod]
        public void SiblingCutInsideItsBodyIsNotLeftInAMiddleSlot()
        {
            SlotRoot sibling = new SlotSibling { A = 1, Name = "sibling", Scores = new[] { 2, 3 } };
            byte[] one = NinoSerializer.Serialize(sibling);
            byte[] run = NinoSerializer.Serialize(new[] { new SlotMiddle { A = 4 }, sibling });
            byte[] member = NinoSerializer.Serialize(new SlotRootHolder { Value = sibling });

            var rejected = Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<SlotMiddle>(one));
            StringAssert.Contains(rejected.Message, typeof(SlotSibling).FullName);
            StringAssert.Contains(rejected.Message, typeof(SlotMiddle).FullName);

            for (int cut = 0; cut <= one.Length - sizeof(int); cut++)
            {
                byte[] data = one.AsSpan(0, one.Length - cut).ToArray();
                foreach (var held in new[] { null, new SlotMiddle { A = 5 }, new SlotLeafA { C = 6 } })
                {
                    var target = held;
                    Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(data, ref target));
                    AssertHoldsMiddle(target);
                    Assert.AreSame(held, target);

                    var holder = new SlotHolder { Value = held };
                    byte[] holderData = member.AsSpan(0, member.Length - cut).ToArray();
                    Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(holderData, ref holder));
                    AssertHoldsMiddle(holder.Value);

                    byte[] runData = run.AsSpan(0, run.Length - cut).ToArray();
                    var array = new[] { held, held };
                    Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(runData, ref array));
                    foreach (var slot in array)
                        AssertHoldsMiddle(slot);
                    var list = new List<SlotMiddle> { held, held };
                    Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(runData, ref list));
                    foreach (var slot in list)
                        AssertHoldsMiddle(slot);
                }
            }
        }

        // Never inlined: where the JIT sees the declaration of the slot it takes what it holds for a SlotMiddle.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void AssertHoldsMiddle(object slot) =>
            Assert.IsTrue(slot is null or SlotMiddle, $"the slot holds a {slot?.GetType().Name}");

        [TestMethod]
        public void SiblingTypeInAMiddleSlotIsRejected()
        {
            var bytes = NinoSerializer.Serialize<DispatchRoot>(new DispatchSibling { D = 1 });
            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<DispatchMid>(bytes));
        }

        [TestMethod]
        public void MiddleClassThroughTheRootsDispatchRoundTripsAndRejectsASibling()
        {
            ForwardMid[] values =
            {
                new ForwardA { A = 1, B = 2, C = 3 }, null, new ForwardB { D = "b" }, new ForwardC { E = 4 },
                new ForwardMid { B = 5 },
            };
            ElementsMatch(values);
            var back = NinoDeserializer.Deserialize<ForwardMid[]>(NinoSerializer.Serialize(values));
            Assert.AreEqual(3, ((ForwardA)back[0]).C);
            Assert.IsNull(back[1]);
            Assert.AreEqual("b", ((ForwardB)back[2]).D);
            Assert.AreEqual(4, ((ForwardC)back[3]).E);
            Assert.AreEqual(typeof(ForwardMid), back[4].GetType());

            var sibling = NinoSerializer.Serialize<ForwardRoot>(new ForwardOther { F = 1 });
            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<ForwardMid>(sibling));
        }

        [TestMethod]
        public void InstanceOfAnotherSubtypeIsReplaced()
        {
            DispatchRoot target = new DispatchSibling { D = 9 };
            NinoDeserializer.Deserialize(NinoSerializer.Serialize<DispatchRoot>(new DispatchLeaf { C = 6 }), ref target);
            Assert.AreEqual(6, ((DispatchLeaf)target).C);

            // The same subtype is reused in place.
            var same = target;
            NinoDeserializer.Deserialize(NinoSerializer.Serialize<DispatchRoot>(new DispatchLeaf { C = 10 }), ref target);
            Assert.AreSame(same, target);
            Assert.AreEqual(10, ((DispatchLeaf)target).C);
        }
    }
}
