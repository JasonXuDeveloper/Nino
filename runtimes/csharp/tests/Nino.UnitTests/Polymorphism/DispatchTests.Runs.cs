using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;
using Nino.Core.CompilerServices;

namespace Nino.UnitTests
{
    // Runs of bases with many subtypes. With a body that is one copy of raw members among more than eight, the run goes
    // through a map (NinoDispatch.Mapped); its loop of copies hands over to the loops of mixed runs once more
    // than one value in four has another body. From eight such bodies on, a run read into existing objects goes through
    // a map too (NinoDispatch.TryReadMappedRun): its loop copies each item that has its object's type, and the
    // generated cases read the others.
    public partial class DispatchTests
    {
        // Copies of 8 to 16 bytes and two strings.
        [NinoType] public abstract class NarrowRoot { public int Id; }
        [NinoType] public sealed class Narrow0 : NarrowRoot { public int A; }
        [NinoType] public sealed class Narrow1 : NarrowRoot { public int A, B; }
        [NinoType] public sealed class Narrow2 : NarrowRoot { public int A, B, C; }
        [NinoType] public sealed class Narrow3 : NarrowRoot { public int A; }
        [NinoType] public sealed class Narrow4 : NarrowRoot { public int A, B; }
        [NinoType] public sealed class Narrow5 : NarrowRoot { public int A, B, C; }
        [NinoType] public sealed class Narrow6 : NarrowRoot { public int A; }
        [NinoType] public sealed class Narrow7 : NarrowRoot { public int A, B; }
        [NinoType] public sealed class NarrowText0 : NarrowRoot { public string S; }
        [NinoType] public sealed class NarrowText1 : NarrowRoot { public string S; public int A; }

        // Copies of one int each, and a string.
        [NinoType] public abstract class WordRoot { }
        [NinoType] public sealed class Word0 : WordRoot { public int A; }
        [NinoType] public sealed class Word1 : WordRoot { public int A; }
        [NinoType] public sealed class Word2 : WordRoot { public int A; }
        [NinoType] public sealed class Word3 : WordRoot { public int A; }
        [NinoType] public sealed class Word4 : WordRoot { public int A; }
        [NinoType] public sealed class Word5 : WordRoot { public int A; }
        [NinoType] public sealed class Word6 : WordRoot { public int A; }
        [NinoType] public sealed class Word7 : WordRoot { public int A; }
        [NinoType] public sealed class WordText : WordRoot { public string S; }

        // Copies of 5, 8, 20 and 84 bytes, and more bodies of other kinds.
        [NinoType] public abstract class MixedRoot { public int Id; }
        [NinoType] public sealed class Mixed5 : MixedRoot { public byte A; }
        [NinoType] public sealed class Mixed8 : MixedRoot { public int A; }
        [NinoType] public sealed class Mixed20 : MixedRoot { public int A, B, C, D; }
        [NinoType] public sealed class Mixed84 : MixedRoot { public int A, B, C, D, E, F, G, H, I, J, K, L, M, N, O, P, Q, R, S, T; }
        [NinoType] public sealed class MixedText0 : MixedRoot { public string S; }
        [NinoType] public sealed class MixedText1 : MixedRoot { public string S; public int A; }
        [NinoType] public sealed class MixedText2 : MixedRoot { public string S; public long A; }
        [NinoType] public sealed class MixedInts : MixedRoot { public int[] A; }
        [NinoType] public class MixedOpen : MixedRoot { public string S; }

        // Nothing but copies, the widest of more than two blocks of 64 bytes.
        [NinoType] public abstract class CopiedRoot { public int Id; }
        [NinoType] public sealed class Copied5 : CopiedRoot { public byte A; }
        [NinoType] public sealed class Copied6 : CopiedRoot { public short A; }
        [NinoType] public sealed class Copied8 : CopiedRoot { public int A; }
        [NinoType] public sealed class Copied12 : CopiedRoot { public int A, B; }
        [NinoType] public sealed class Copied16 : CopiedRoot { public int A, B, C; }
        [NinoType] public sealed class Copied20 : CopiedRoot { public int A, B, C, D; }
        [NinoType] public sealed class Copied32 : CopiedRoot { public int A, B, C, D, E, F, G; }
        [NinoType] public sealed class Copied64 : CopiedRoot { public int A, B, C, D, E, F, G, H, I, J, K, L, M, N, O; }
        [NinoType] public sealed class Copied84 : CopiedRoot { public int A, B, C, D, E, F, G, H, I, J, K, L, M, N, O, P, Q, R, S, T; }
        [NinoType] public sealed class Copied132 : CopiedRoot { public int A, B, C, D, E, F, G, H, I, J, K, L, M, N, O, P, Q, R, S, T, U, V, W, X, Y, Z, A1, B1, C1, D1, E1, F1; }

        private static NarrowRoot[] NarrowRun(int count, int every) => CopyRun(count, every,
            new NarrowRoot[] { new Narrow0(), new Narrow1(), new Narrow2(), new Narrow3(), new Narrow4(), new Narrow5(), new Narrow6(), new Narrow7() },
            static i => i % 2 == 0 ? new NarrowText0 { Id = i, S = "日本" + i } : new NarrowText1 { Id = i, S = "text " + i, A = -i });

        private static WordRoot[] WordRun(int count, int every) => CopyRun(count, every,
            new WordRoot[] { new Word0(), new Word1(), new Word2(), new Word3(), new Word4(), new Word5(), new Word6(), new Word7() },
            static i => new WordText { S = "text " + i });

        private static MixedRoot[] MixedRun(int count, int every) => CopyRun(count, every,
            new MixedRoot[] { new Mixed5(), new Mixed8(), new Mixed20(), new Mixed84() }, static i => (i / 2 % 5) switch
            {
                0 => new MixedText0 { Id = i, S = "text " + i },
                1 => new MixedText1 { Id = i, A = -i },
                2 => new MixedText2 { Id = i, S = new string('é', 40), A = (long)i << 40 },
                3 => new MixedInts { Id = i, A = Enumerable.Range(i, 9).ToArray() },
                _ => new MixedOpen { Id = i, S = "" },
            });

        private static CopiedRoot[] CopiedRun(int count) => CopyRun(count, every: 0, new CopiedRoot[]
        {
            new Copied5(), new Copied6(), new Copied8(), new Copied12(), new Copied16(), new Copied20(), new Copied32(),
            new Copied64(), new Copied84(), new Copied132()
        }, other: null);

        /// <summary>
        /// Sixteen copies of random bytes and types, then one value in <paramref name="every"/> (none for 0) with a body
        /// of another kind; one null, behind the values that decide the loop.
        /// </summary>
        private static T[] CopyRun<T>(int count, int every, T[] copies, Func<int, T> other) where T : class
        {
            var random = new Random(count * 31 + every);
            return Enumerable.Range(0, count).Select(i => i == 20 ? null
                : i >= 16 && every != 0 && i % every == 0 ? other(i) : Copy(copies[random.Next(copies.Length)])).ToArray();

            // The body, all raw members, from random bytes: what the copy writes is known without it.
            T Copy(T empty)
            {
                byte[] bytes = NinoSerializer.Serialize(empty);
                random.NextBytes(bytes.AsSpan(sizeof(int)));
                var value = NinoDeserializer.Deserialize<T>(bytes);
                CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(value));
                return value;
            }
        }

        [TestMethod]
        [DataRow(0)]
        [DataRow(1)]
        [DataRow(3)]
        [DataRow(6)]
        [DataRow(12)]
        [DataRow(30)]
        public void MappedRunsWriteEveryValueAsAlone(int every)
        {
            foreach (int count in new[] { 1, 8, 21, 31, 32, 33, 200 })   // 21: the null is the last
            {
                Check(NarrowRun(count, every));
                Check(MixedRun(count, every));
                if (every == 0)
                    Check(CopiedRun(count));
            }

            static void Check<T>(T[] run) where T : class
            {
                ElementsMatch(run);
                byte[] bytes = NinoSerializer.Serialize(run);
                var read = NinoDeserializer.Deserialize<T[]>(bytes);
                CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(read));
                var kept = (T[])read.Clone();
                NinoDeserializer.Deserialize(bytes, ref read);
                CollectionAssert.AreEqual(kept, read);
                CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(read));

                bytes = NinoSerializer.Serialize(run.Select((value, i) => (i, value)).ToDictionary(p => p.i, p => p.value));
                CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(NinoDeserializer.Deserialize<Dictionary<int, T>>(bytes)));
            }
        }

        /// <summary>Objects of the types of <paramref name="values"/> with nothing set, null for a null.</summary>
        private static T[] Unset<T>(IEnumerable<T> values) where T : class => values
            .Select(static value => value == null ? null : (T)Activator.CreateInstance(value.GetType())).ToArray();

        [TestMethod]
        [DataRow(0)]
        [DataRow(2)]
        [DataRow(5)]
        [DataRow(12)]
        public void MappedRefillsReadIntoTheObjectsOfTheItemsTypes(int every)
        {
            foreach (int count in new[] { 1, 2, 21, 64, 200 })   // 21: the null is the last
            {
                Check(NarrowRun(count, every));
                Check(WordRun(count, every));
                if (every == 0)
                    Check(CopiedRun(count));
            }

            static void Check<T>(T[] run) where T : class
            {
                byte[] bytes = NinoSerializer.Serialize(run);
                for (int seed = 0; seed < 8; seed++)
                {
                    // One slot in eight is empty and one holds an object of another item's type; a null finds an
                    // object. The first is never empty: the map is only for a run that starts with an object.
                    var random = new Random(seed);
                    T[] target = Unset(run.Select((value, i) => random.Next(8) switch
                    {
                        0 when i != 0 => null,
                        1 => run[random.Next(run.Length)] ?? run[0],
                        _ => value ?? run[0],
                    }));
                    var before = (T[])target.Clone();
                    NinoDeserializer.Deserialize(bytes, ref target);
                    CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(target));
                    for (int i = 0; i < run.Length; i++)
                    {
                        if (before[i] == null)
                            continue;
                        bool kept = before[i].GetType() == run[i]?.GetType();
                        Assert.AreEqual(kept, ReferenceEquals(before[i], target[i]), $"[{i}]");
                        // Nothing was stored into an object that had to go.
                        if (!kept)
                            CollectionAssert.AreEqual(NinoSerializer.Serialize(Unset(new[] { before[i] })),
                                NinoSerializer.Serialize(new[] { before[i] }), $"[{i}]");
                    }
                }

                // A list that grows: its objects, then empty slots.
                List<T> list = Unset(run).Take(run.Length / 2).ToList();
                NinoDeserializer.Deserialize(bytes, ref list);
                CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(list));
            }
        }

        [TestMethod]
        public void MappedRefillsRejectCutDataAndUnknownIds()
        {
            Check(NarrowRun(24, every: 3));
            Check(WordRun(24, every: 3));
            Check(CopiedRun(24));

            static void Check<T>(T[] run) where T : class
            {
                byte[] bytes = NinoSerializer.Serialize(run);
                for (int length = 0; length < bytes.Length; length++)
                    Reject(bytes.AsSpan(0, length).ToArray(), Unset(run), $"{length} bytes");

                int offset = sizeof(int);
                for (int i = 0; i < run.Length; i++)
                {
                    byte[] data = (byte[])bytes.Clone();
                    BitConverter.GetBytes(int.MaxValue).CopyTo(data, offset);
                    T[] target = Unset(run);
                    Reject(data, target, $"[{i}]");
                    // The items in front of it are read, its own object and those behind it are as they were.
                    T[] expected = run.Take(i).Concat(Unset(run.Skip(i))).ToArray();
                    CollectionAssert.AreEqual(NinoSerializer.Serialize(expected), NinoSerializer.Serialize(target), $"[{i}]");
                    offset += NinoSerializer.Serialize(run[i]).Length;
                }
            }

            static void Reject<T>(byte[] data, T[] target, string message) where T : class
            {
                var error = Assert.ThrowsExactly<NinoDataException>(
                    () => NinoDeserializer.Deserialize(data, ref target), message);
                // Bytes cannot tell which loop ran: with a map, not the one over the generated cases.
                if (NinoDispatch.WriteMap.UsesObjectHeader && BitConverter.IsLittleEndian)
                    Assert.IsFalse(error.StackTrace.Contains("NinoDispatch.ReadItems"), error.StackTrace);
            }
        }

        [NinoType] public sealed class CopiedChain { public CopiedRoot[] Run; public CopiedChain Next; }
        [NinoType] public sealed class CopiedNodeChain { public LinkedList<CopiedRoot> Run; public CopiedNodeChain Next; }

        [TestMethod]
        public void MappedRunsPastTheInlineDepthDeferTheirBodies()
        {
            // Past NinoDepth.Inline a value writes its id and its body follows later: nothing to copy in place, neither
            // out of a linked list's nodes nor into the objects of an existing run.
            CopiedChain chain = null;
            CopiedNodeChain nodes = null;
            for (int i = 0; i < 140; i++)
            {
                var run = CopiedRun(i % 24);
                chain = new CopiedChain { Run = run, Next = chain };
                nodes = new CopiedNodeChain { Run = new LinkedList<CopiedRoot>(run), Next = nodes };
            }

            byte[] bytes = NinoSerializer.Serialize(chain);
            CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(nodes));
            var read = NinoDeserializer.Deserialize<CopiedChain>(bytes);
            CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(read));
            NinoDeserializer.Deserialize(bytes, ref read);
            CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(read));
        }

        [TestMethod]
        public void MappedRunsGrowTheBufferAtEveryByte()
        {
            Check(CopiedRun(40));
            foreach (int every in new[] { 1, 3 })
            {
                Check(NarrowRun(40, every));
                Check(MixedRun(40, every));
            }

            static void Check<T>(T[] run) where T : class
            {
                Grow(run);
                Grow(run.ToHashSet());
                Grow(new LinkedList<T>(run));
                Grow(run.Select((value, i) => (i, value)).ToDictionary(p => p.i, p => p.value));
                Grow(run.Select((value, i) => (i, value)).ToDictionary(p => "key" + p.i, p => p.value));
                Grow(new SortedDictionary<int, T>(run.Select((value, i) => (i, value)).ToDictionary(p => p.i, p => p.value)));
            }

            // ElementsMatch holds the bytes; here the first window ends after each of them in turn.
            static void Grow<T>(T value)
            {
                byte[] expected = NinoSerializer.Serialize(value);
                var pool = new OnRentPool();
                for (int size = 1; size <= expected.Length; size++)
                {
                    using var buffer = new NinoArrayBufferWriter(size, pool);
                    NinoSerializer.Serialize(value, buffer);
                    Assert.IsTrue(buffer.WrittenSpan.SequenceEqual(expected), $"{typeof(T)}, {size} bytes");
                }
            }
        }

        [TestMethod]
        public void AScatteredMappedRunReloadsSlotsChangedAfterTheirTypesWereFound()
        {
            // Enough values in random order for the loop that finds the types of 32 before it writes the first. That
            // write grows the buffer, and the pool replaces values the loop has already looked up.
            var random = new Random(587);
            var values = MixedRun(4200, every: 2).Where(static v => v != null).OrderBy(_ => random.Next())
                .Append(null).ToArray();
            int copy = Array.FindIndex(values, 2, static v => v is Mixed84);
            int text = Array.FindIndex(values, 2, static v => v is MixedText0);
            int ints = Array.FindIndex(values, 2, static v => v is MixedInts);
            Assert.IsTrue(copy < 32 && text < 32 && ints < 32);
            values[0] = new MixedText0 { S = "a run that starts with no copy" };
            var pool = new OnRentPool();
            using var growing = new NinoArrayBufferWriter(sizeof(int), pool);
            pool.OnNextRent = () =>
            {
                values[copy] = new MixedText2 { Id = -1, S = "was a copy" };
                values[text] = new Mixed5 { Id = -2, A = 200 };
                values[ints] = null;
            };

            NinoSerializer.Serialize(values, growing);
            Assert.IsNull(pool.OnNextRent);
            CollectionAssert.AreEqual(Elements(values, values.Length), growing.WrittenSpan.ToArray());
        }

        [TestMethod]
        public void BodiesBeyondTheInliningLimitAreCalledAndWriteTheSameBytes()
        {
            // More bodies of strings than the JIT inlines into one method, in a base without a map and in a closed type
            // of a generic base.
            var subtypes = string.Concat(Enumerable.Range(0, 24).Select(static i =>
                $"[NinoType] public sealed class Text{i} : TextRoot {{ public string Value; }}\n" +
                $"[NinoType] public sealed class Leaf{i}<T> : Wide<T> {{ public {(i % 4 == 0 ? "T" : "string")} Value; }}\n"));
            string texts = string.Join(", ", Enumerable.Range(0, 24).Select(static i => $"new Text{i} {{ Id = {i}, Value = \"text {i}\" }}"));
            string leaves = string.Join(", ", Enumerable.Range(0, 24).Select(static i =>
                $"new Leaf{i}<int> {{ Id = {i}, Value = " + (i % 4 == 0 ? $"{-i} }}" : $"\"leaf {i}\" }}")));
            var compiled = CornerCompiler.Compile($$"""
                using System;
                using System.Collections.Generic;
                using Nino.Core;
                [NinoType] public abstract class TextRoot { public int Id; }
                [NinoType] public abstract class Wide<T> { public T Id; }
                public static class CalledProbe
                {
                    public static bool RoundTrip()
                    {
                        TextRoot[] texts = { {{texts}}, null };
                        Wide<int>[] leaves = { null, {{leaves}} };
                        var textBytes = new List<byte>(BitConverter.GetBytes(texts.Length));
                        foreach (var value in texts) textBytes.AddRange(NinoSerializer.Serialize(value));
                        var leafBytes = new List<byte>(BitConverter.GetBytes(leaves.Length));
                        foreach (var value in leaves) leafBytes.AddRange(NinoSerializer.Serialize(value));
                        using var buffer = new NinoArrayBufferWriter(1);
                        NinoSerializer.Serialize(texts, buffer);
                        if (!buffer.WrittenSpan.SequenceEqual(textBytes.ToArray()) ||
                            NinoDeserializer.Deserialize<TextRoot[]>(buffer.WrittenSpan)[23] is not Text23 { Id: 23, Value: "text 23" })
                            return false;
                        buffer.ResetWrittenCount();
                        NinoSerializer.Serialize(leaves, buffer);
                        var read = NinoDeserializer.Deserialize<Wide<int>[]>(buffer.WrittenSpan);
                        return buffer.WrittenSpan.SequenceEqual(leafBytes.ToArray()) &&
                            read[0] == null && read[5] is Leaf4<int> { Id: 4, Value: -4 } &&
                            NinoSerializer.Serialize(read).AsSpan().SequenceEqual(buffer.WrittenSpan);
                    }
                }
                {{subtypes}}
                """);
            Assert.AreEqual(0, compiled.Errors.Length, compiled.ErrorText);
            Assert.IsTrue(CallsBodies(compiled.GeneratedCode, "partial struct TextRootFormatter"));
            Assert.IsTrue(CallsBodies(compiled.GeneratedCode, "static class __NinoDispatch0"));
            Assert.IsTrue((bool)compiled.Assembly.GetType("CalledProbe").GetMethod("RoundTrip").Invoke(null, null));
        }

        /// <summary>Whether the dispatch <paramref name="declaration"/> opens calls bodies of its subtypes.</summary>
        private static bool CallsBodies(string code, string declaration) =>
            Regex.Split(code, "^(?=(?:partial struct|static class) )", RegexOptions.Multiline).Any(part =>
                part.StartsWith(declaration, StringComparison.Ordinal) &&
                (part.Contains(".CallCase(", StringComparison.Ordinal) ||
                    part.Contains("__WriteBody_", StringComparison.Ordinal)));
    }
}
