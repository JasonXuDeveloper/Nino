using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Codegen.Layouts;
using Nino.Codegen.Model;
using Nino.Core;
using Nino.Core.Internal;

namespace Nino.Codegen.Tests
{
    /// <summary>The layout model (the IR every target reads), from the corpus's types and Shapes.cs.</summary>
    [TestClass]
    public class ModelTests
    {
        private static CodegenModel Load(string path) => CodegenModel.Load(path, new List<string>());

        private static TypeModel Type(CodegenModel model, string name) =>
            model.Find(name) ?? throw new AssertFailedException("no " + name);

        [TestMethod]
        public void ReadsFormatsHeadersAndIds()
        {
            using var model = Load(GeneratedFilesTests.Conformance);
            var integers = Type(model, "Conformance.Integers");
            Assert.AreEqual(BodyFormat.Positional, integers.Format);
            Assert.AreEqual(HeaderKind.Presence, integers.Header);
            Assert.AreEqual(NinoHash.Compute("Conformance.Integers"), integers.TypeId);
            Assert.AreEqual(BodyFormat.VersionTolerant, Type(model, "Conformance.TolerantV2").Format);
            Assert.AreEqual(BodyFormat.Keyed, Type(model, "Conformance.KeyedV2").Format);
            Assert.AreEqual(HeaderKind.TypeId, Type(model, "Conformance.Animal").Header);
            Assert.AreEqual(HeaderKind.None, Type(model, "Conformance.KeyedStruct").Header);
            Assert.IsTrue(Type(model, "Conformance.Vec2").Raw);
            Assert.IsTrue(Type(model, "Conformance.Box`1").IsGenericDefinition);
            Assert.IsTrue(Type(model, "Conformance.Tracked").TrackReferences);
        }

        [TestMethod]
        public void KeyedMembersCarryTheirKeysAndFormerKeys()
        {
            using var model = Load(GeneratedFilesTests.Conformance);
            var hp = Type(model, "Conformance.KeyedV2").Members.Single(m => m.Name == "Hp");
            Assert.AreEqual(NinoHash.Compute("Hp"), hp.Key);
            Assert.AreSequenceEqual(new[] { NinoHash.Compute("Health") }, hp.FormerKeys);
        }

        [TestMethod]
        public void PolymorphicTypesListWhatTheyAllow()
        {
            using var model = Load(GeneratedFilesTests.Conformance);
            var allowed = Type(model, "Conformance.Animal").Assignable.Select(t => t.FullName).ToList();
            CollectionAssert.IsSubsetOf(new[] { "Conformance.Cat", "Conformance.Dog", "Conformance.Puppy" }, allowed);
            Assert.DoesNotContain("Conformance.Animal", allowed);
            Assert.AreEqual(BodyFormat.Positional, Type(model, "Conformance.Puppy").BaseType!.Format);
            Assert.AreEqual("Conformance.Dog", Type(model, "Conformance.Puppy").BaseType!.FullName);
        }

        /// <summary>
        /// A count (<c>raw(4)*3</c>, wire-format spec 8.1) belongs to a member or to a field of a raw struct, and to a
        /// raw value whose size the layout has. Anywhere else it is an error, never dropped.
        /// </summary>
        [TestMethod]
        public void CountsAreReadWhereTheGrammarHasThem()
        {
            static WireEncoding Field(string text)
            {
                int pos = 0;
                var encoding = WireEncoding.ParseField(text, ref pos);
                Assert.AreEqual(text, encoding.Source);
                return encoding;
            }

            static (string, int, int, string) Parts(WireEncoding e) =>
                (e.Kind, e.Count, e.Size, string.Join(",", e.Arguments.Select(a => a.Source)));

            Assert.AreEqual(("repeat", 3, 12, "raw(4)"), Parts(Field("raw(4)*3")));
            Assert.AreEqual(("raw", 0, 4, ""), Parts(Field("raw(4)")));
            Assert.AreEqual(("repeat", 5, 35, "raw(7){A:int@0:raw(4)}"), Parts(WireEncoding.Parse(
                "raw(40){Item:Conformance.Seven@0:raw(7){A:int@0:raw(4)}*5}").Fields.Single().Encoding));
            foreach (var text in new[] { "raw(4)*3", "seq(raw(4)*3)", "map(raw(4)*3,raw(4))", "nullable(raw(4)*3)" })
                Assert.ThrowsExactly<FormatException>(() => WireEncoding.Parse(text), text);
            foreach (var text in new[]
                     {
                         "raw*3", "string*3", "seq(raw(4))*3", "raw(4)*", "raw(4)*0", "raw(4)*-1", "raw(4)*536870912",
                         "raw(8){A:int@0:raw(4)*0}",
                     })
                Assert.ThrowsExactly<FormatException>(() => Field(text), text);
        }

        [TestMethod]
        public void RawStructsHaveTheirOffsetsAndPadding()
        {
            using var model = Load(GeneratedFilesTests.Shapes);
            var gappy = Type(model, "Shapes.Gappy").RawValue!.Struct!;
            Assert.AreEqual(8, gappy.Size);
            Assert.IsFalse(gappy.Packed);
            Assert.AreSequenceEqual(new[] { 0, 4 }, gappy.Fields.Select(f => f.Offset).ToList());
        }

        [TestMethod]
        public void NullableStridesAreThoseNinoCoreWrites()
        {
            using var model = Load(GeneratedFilesTests.Shapes);
            var strides = Type(model, "Shapes.Strides");
            ValueModel Member(string name) => strides.Members.Single(m => m.Name == name).Value;
            ValueModel Element(string name) =>
                (name == "Boxed" ? Member(name).Arguments.Single() : Member(name)).Element!;
            // One element after the four-byte count: the stride .NET writes, the value after the flag's padding.
            void Check(string member, byte[] bytes, int valueSize)
            {
                var element = Element(member);
                Assert.AreEqual(ValueKind.RawNullable, element.Kind, member);
                Assert.AreEqual(bytes.Length - 4, element.Size, member);
                Assert.AreEqual(bytes.Length - 4 - valueSize, element.ValueOffset, member);
            }

            var cells = NinoSerializer.Serialize(new Shapes.TupleCell?[] { default(Shapes.TupleCell) });
            Check("Cells", cells, 12);
            Check("Boxed", cells, 12);
        }

        /// <summary>
        /// A raw <c>T?</c> is a slot of a fixed size as the element of every sequence (a queue, a stack, a linked
        /// list, a set, an interface, a grid, nested ones), from the layout and inside type arguments, where nino-gen
        /// works the encoding out; a dictionary's value and a tuple's item are single values. Each slot is
        /// <c>T</c>'s alignment and its size, the value after the flag's padding.
        /// </summary>
        [TestMethod]
        public void RawNullablesAreSlotsInEverySequenceAndSingleValuesElsewhere()
        {
            using var model = Load(GeneratedFilesTests.Shapes);
            ValueModel Member(string type, string name) => Type(model, type).Members.Single(m => m.Name == name).Value;
            ValueModel Unboxed(ValueModel value) => value.Kind == ValueKind.Generic ? value.Arguments.Single() : value;
            void Slot(ValueModel sequence, int size, int valueOffset)
            {
                Assert.IsTrue(sequence.Kind is ValueKind.Sequence or ValueKind.Grid, sequence.ToString());
                var element = sequence.Element!;
                Assert.AreEqual(ValueKind.RawNullable, element.Kind, sequence.ToString());
                Assert.IsFalse(element.Clean, sequence.ToString());
                Assert.AreEqual((0, valueOffset, size), (element.FlagOffset, element.ValueOffset, element.Size), sequence.ToString());
            }

            const string slots = "Shapes.NullableSlots", grids = "Shapes.NullableGrids";
            Slot(Member(slots, "Queue"), 8, 4);
            Slot(Member(slots, "Stack"), 16, 8);
            Slot(Member(slots, "Linked"), 2, 1);
            Slot(Member(slots, "Sorted"), 8, 4);
            Slot(Member(slots, "ReadOnly"), 16, 4);
            Slot(Member(slots, "Nested").Element!, 8, 4);
            Slot(Unboxed(Member(slots, "BoxedSet")), 8, 4);
            Slot(Unboxed(Member(slots, "BoxedNested")).Element!, 16, 8);
            Slot(Member(grids, "Grid"), 8, 4);
            Slot(Member(grids, "Cube"), 16, 8);
            Slot(Member(grids, "Cells"), 16, 4);
            foreach (var single in new[]
                     {
                         Member(slots, "Map").Value!, Unboxed(Member(slots, "BoxedMap")).Value!,
                         Member(slots, "Tuples").Element!.Items[1],
                     })
            {
                Assert.AreEqual(ValueKind.Nullable, single.Kind, single.ToString());
                Assert.AreEqual(ValueKind.Primitive, single.Element!.Kind, single.ToString());
            }
        }

        /// <summary>The value whose bytes <see cref="NullableSlotsHex"/> are.</summary>
        internal static Shapes.NullableSlots NullableSlotsValue()
        {
            var cell = new Shapes.TupleCell { A = 1 };
            var stack = new Stack<long?>();
            stack.Push(null);
            stack.Push(7);
            return new Shapes.NullableSlots
            {
                Queue = new Queue<int?>(new int?[] { 5, null }),
                Stack = stack,
                Linked = new LinkedList<byte?>(new byte?[] { null, 9 }),
                Sorted = new SortedSet<int?> { 3, null, -1 },
                ReadOnly = new Shapes.TupleCell?[] { cell, null },
                Nested = new List<Queue<int?>> { new(new int?[] { 1 }), null, new() },
                BoxedSet = new() { Value = new HashSet<int?> { 4, null } },
                BoxedNested = new() { Value = new List<HashSet<long?>> { new() { null, -2 } } },
                Map = new Dictionary<int, long?> { [1] = null, [2] = 7 },
                BoxedMap = new() { Value = new Dictionary<int, long?> { [3] = 8 } },
                Tuples = new List<(int, int?)> { (1, null), (2, 9) },
            };
        }

        /// <summary>The value whose bytes <see cref="NullableGridsHex"/> are.</summary>
        internal static Shapes.NullableGrids NullableGridsValue() => new()
        {
            Grid = new int?[,] { { 5, null } },
            Cube = new long?[1, 2, 1] { { { null }, { 7 } } },
            Cells = new Shapes.TupleCell?[,] { { null }, { new Shapes.TupleCell { A = 1 } } },
        };

        /// <summary>
        /// The bytes .NET writes for the raw nullables of Shapes.NullableSlots and Shapes.NullableGrids, which the
        /// runtimes' tests of the generated shapes read and write: a queue of <c>{5, null}</c> is the two slots of an
        /// <c>int?[]</c>, a dictionary's <c>{1: null, 2: 7}</c> a presence byte and the value only when present.
        /// </summary>
        [TestMethod]
        public void RawNullableSlotsAreTheBytesNinoCoreWrites()
        {
            var bytes = NinoSerializer.Serialize(NullableSlotsValue());
            Assert.AreEqual(NullableSlotsHex, Convert.ToHexString(bytes).ToLowerInvariant());
            Assert.AreSequenceEqual(bytes, NinoSerializer.Serialize(NinoDeserializer.Deserialize<Shapes.NullableSlots>(bytes)));
            bytes = NinoSerializer.Serialize(NullableGridsValue());
            Assert.AreEqual(NullableGridsHex, Convert.ToHexString(bytes).ToLowerInvariant());
            Assert.AreSequenceEqual(bytes, NinoSerializer.Serialize(NinoDeserializer.Deserialize<Shapes.NullableGrids>(bytes)));

            static string Hex<T>(T value) => Convert.ToHexString(NinoSerializer.Serialize(value)).ToLowerInvariant();
            Assert.AreEqual(QueueHex, Hex(new Queue<int?>(new int?[] { 5, null })));
            Assert.AreEqual(QueueHex, Hex(new int?[] { 5, null }));
            Assert.AreEqual(MapHex, Hex(new Dictionary<int, long?> { [1] = null, [2] = 7 }));
            StringAssert.StartsWith(NullableSlotsHex, "01" + QueueHex);
            StringAssert.Contains(NullableSlotsHex, MapHex);
        }

        /// <summary><c>Queue&lt;int?&gt; {5, null}</c>: the count, then two slots of 8 bytes.</summary>
        internal const string QueueHex = "0200000001000000050000000000000000000000";

        /// <summary><c>Dictionary&lt;int, long?&gt; {1: null, 2: 7}</c>: the count, then a key, a presence byte and the value when present.</summary>
        internal const string MapHex = "02000000010000000002000000010700000000000000";

        /// <summary>
        /// What .NET writes for <see cref="NullableSlotsValue"/> and <see cref="NullableGridsValue"/>, which
        /// runtimes/typescript/test/shapes.test.ts (the slots), runtimes/go/internal/generated/shapes/shapes_test.go and
        /// runtimes/rust/tests/generated.rs hold too.
        /// </summary>
        internal const string NullableSlotsHex =
            "0102000000010000000500000000000000000000000200000000000000000000000000000000000000010000000000000007000000000000000200" +
            "00000000010903000000000000000000000001000000ffffffff010000000300000002000000010000000100000000000000000000000000000000" +
            "000000000000000000000003000000010000000100000001000000ffffffff00000000010200000001000000040000000000000000000000010100" +
            "000002000000000000000000000000000000000000000100000000000000feffffffffffffff020000000100000000020000000107000000000000" +
            "00010100000003000000010800000000000000020000000100000000020000000109000000";

        internal const string NullableGridsHex =
            "0101000000020000000100000005000000000000000000000001000000020000000100000000000000000000000000000000000000010000000000" +
            "0000070000000000000002000000010000000000000000000000000000000000000001000000010000000000000000000000";

        /// <summary>
        /// A <c>NinoNullable&lt;T&gt;</c> is its memory wherever it is declared: a member, an element of a collection and
        /// a field of a raw struct (the corpus's types), and inside type arguments, a set and a tuple (Shapes.cs),
        /// where no layout says so and nino-gen works the encoding out. The flag, then the value at <c>T</c>'s size,
        /// twice that in all, and marked as checked on read (<see cref="ValueModel.Clean"/>).
        /// </summary>
        [TestMethod]
        [DataRow("Conformance.NinoNullables", 18)]
        [DataRow("Shapes.NinoNullableArgs", 10)]
        public void NinoNullableIsItsMemoryWhereverItIs(string type, int count)
        {
            using var model = Load(type.StartsWith("Shapes.", StringComparison.Ordinal)
                ? GeneratedFilesTests.Shapes
                : GeneratedFilesTests.Conformance);
            var values = Type(model, type).Members.SelectMany(m => m.Value.Walk()).ToList();
            foreach (var value in values)
            {
                Assert.AreNotEqual(ValueKind.Unsupported, value.Kind, value.ToString());
                bool ninoNullable = value.ClrName.StartsWith("Nino.Core.NinoNullable<", StringComparison.Ordinal) &&
                                    !value.ClrName.EndsWith("[]", StringComparison.Ordinal);
                Assert.AreEqual(ninoNullable, value.Clean, value.ToString());
                if (!ninoNullable)
                    continue;
                Assert.AreEqual(ValueKind.RawNullable, value.Kind, value.ToString());
                int size = value.Element!.Size;
                Assert.AreEqual((0, size, 2 * size), (value.FlagOffset, value.ValueOffset, value.Size), value.ToString());
            }

            Assert.AreEqual(count, values.Count(v => v.Clean));
        }

        /// <summary>
        /// A run of <c>NinoNullable&lt;T&gt;</c> of a <c>T</c> as large as its alignment is the run of <c>T?</c>: the same
        /// encodings in the two declarations (the corpus writes one and reads it as the other).
        /// </summary>
        [TestMethod]
        public void NinoNullableRunsOfNarrowValuesAreTheRunsOfNullable()
        {
            using var model = Load(GeneratedFilesTests.Conformance);
            var (actual, expected) = (Type(model, "Conformance.NinoNullableRuns"), Type(model, "Conformance.NullableTwins"));
            Assert.AreSequenceEqual(expected.Members.Select(m => m.Name).ToList(),
                actual.Members.Select(m => m.Name).ToList());
            foreach (var (a, e) in actual.Members.Zip(expected.Members))
                Assert.AreEqual(Shape(e.Value), Shape(a.Value), a.Name);
        }

        /// <summary>
        /// What nino-gen works out for a type no layout describes (a whole payload, a type argument, a union case) is
        /// what the generator publishes for a member of that type, down to the fields and offsets of its raw structs.
        /// </summary>
        [TestMethod]
        public void EncodingsWorkedOutAreThoseTheGeneratorPublishes()
        {
            var compared = new HashSet<string>();
            var different = new List<string>();
            foreach (string path in new[] { GeneratedFilesTests.Shapes, GeneratedFilesTests.Conformance })
            {
                using var model = Load(path);
                foreach (var type in model.Types)
                foreach (var value in type.Members.Select(m => m.Value).Append(type.RawValue))
                {
                    // How a member is written may be the member's own choice ([NinoUtf8], [NinoMemberFormatter]), and a
                    // fixed-size buffer is a member's alone, no type another value can have.
                    if (value == null || value.Encoding.Contains("utf8") || value.Encoding.Contains("formatter") ||
                        value.Kind == ValueKind.RawArray ||
                        value.Walk().Any(v => v.Kind == ValueKind.Unsupported))
                        continue;
                    // A tuple of raw items is one block as a member and written item by item anywhere else.
                    bool raw = value == type.RawValue || value.Kind == ValueKind.RawTuple;
                    if (!raw && HoldsRawTuples(value))
                        continue;
                    string expected = Untyped(model, value.Encoding);
                    string actual = Untyped(model, raw
                        ? CanonicalLayout.Describe(value.Clr)
                        : model.ArgumentEncoding(value.Clr));
                    compared.Add(value.TypeKey);
                    if (actual != expected)
                        different.Add($"{type.FullName}, {value.ClrName}: {actual} for {expected}");
                }
            }

            Assert.AreEqual("", string.Join("\n", different));
            Assert.IsGreaterThan(250, compared.Count);
        }

        /// <summary>
        /// The values of an inline array or a fixed-size buffer are one value with a count, never the struct the compiler
        /// makes: in a raw struct, in one written member by member, behind a key, and of a struct or a <c>T?</c>.
        /// </summary>
        [TestMethod]
        [DataRow("Conformance.InlineArrays", "Ints.Item", ValueKind.Primitive, 3, 4)]
        [DataRow("Conformance.InlineArrays", "One.Item", ValueKind.Primitive, 1, 8)]
        [DataRow("Conformance.InlineArrays", "Padded.Item", ValueKind.RawStruct, 2, 16)]
        [DataRow("Conformance.InlineArrays", "Maybe.Item", ValueKind.RawNullable, 3, 8)]
        [DataRow("Conformance.InlineArrays", "Kinds.Item", ValueKind.Enum, 2, 1)]
        [DataRow("Conformance.InlineArrays", "Holds.Values.Item", ValueKind.Primitive, 3, 4)]
        [DataRow("Conformance.FixedBuffers", "Raw.Flags", ValueKind.Primitive, 2, 1)]
        [DataRow("Conformance.FixedBuffers", "Long.Hash", ValueKind.Primitive, 80, 1)]
        [DataRow("Conformance.BufferedLabel", "Values", ValueKind.Primitive, 3, 2)]
        [DataRow("Conformance.KeyedBuffers", "Values", ValueKind.Primitive, 3, 4)]
        public void RepeatedFieldsAreOneValueWithACount(string type, string path, ValueKind element, int count, int size)
        {
            using var model = Load(GeneratedFilesTests.Conformance);
            var names = path.Split('.');
            var value = Type(model, type).Members.Single(m => m.Name == names[0]).Value;
            foreach (string name in names.Skip(1))
                value = value.Struct!.Fields.Single(f => f.Name == name).Value;
            Assert.AreEqual((ValueKind.RawArray, element, count, count * size, size),
                (value.Kind, value.Element!.Kind, value.Count, value.Size, value.Element.Size));
            Assert.AreEqual(value.Element.ClrName + "[]", value.ClrName);
        }

        private static bool HoldsRawTuples(ValueModel value) => value.Kind == ValueKind.RawTuple ||
            value.Kind != ValueKind.RawStruct && value.Children().Any(HoldsRawTuples);

        /// <summary>
        /// An encoding without the names of its .NET types, which a layout writes in C# and nino-gen as the runtime does:
        /// a raw <c>[NinoType]</c>, which nino-gen names, is its memory, as a layout writes it.
        /// </summary>
        private static string Untyped(CodegenModel model, string text)
        {
            var encoding = WireEncoding.Parse(text);
            string Inner(WireEncoding inner) => inner.Kind == "repeat"
                ? $"{Inner(inner.Arguments[0])}*{inner.Count}"
                : Untyped(model, inner.Source);
            switch (encoding.Kind)
            {
                case "raw":
                    return $"raw({encoding.Size}){{{string.Join(",", encoding.Fields.Select(f => $"{f.Name}@{f.Offset}:{Inner(f.Encoding)}"))}}}";
                case "type":
                    return model.Types.FirstOrDefault(t => t.Raw && t.RuntimeName == encoding.Text) is { } raw
                        ? Untyped(model, raw.RawValue.Encoding)
                        : "type";
                case "grid":
                    int comma = encoding.Text.IndexOf(',');
                    return $"grid({encoding.Text[..comma]},{Untyped(model, encoding.Text[(comma + 1)..])})";
                default:
                    return $"{encoding.Kind}({string.Join(",", encoding.Arguments.Select(Inner))})";
            }
        }

        /// <summary>What a value is on the wire, without the .NET types it was declared with.</summary>
        private static string Shape(ValueModel v)
        {
            string text = $"{v.Kind} size={v.Size} primitive={v.Primitive} collection={v.Collection} " +
                          $"flag@{v.FlagOffset} value@{v.ValueOffset} packed={v.Packed} pair={v.IsPair} " +
                          $"enum={v.Enum?.Underlying} type={v.Type?.FullName} struct={v.Struct?.Size}" +
                          $"@[{string.Join(",", v.Struct?.Fields.Select(f => f.Offset) ?? Enumerable.Empty<int>())}] " +
                          $"offsets=[{string.Join(",", v.Offsets)}] count={v.Count}";
            return $"{text} {{{string.Join("; ", v.Children().Select(Shape))}}}";
        }

        /// <summary>The value whose bytes <see cref="NinoNullableArgsHex"/> are.</summary>
        internal static Shapes.NinoNullableArgs NinoNullableArgsValue()
        {
            var cell = new Shapes.TupleCell { A = 1 };
            return new Shapes.NinoNullableArgs
            {
                Enum = Shapes.Flags.B,
                Enums = new NinoNullable<Shapes.Flags>[] { Shapes.Flags.A, default },
                Cell = cell,
                One = new() { Value = 7 },
                Wide = new() { Value = 1.5m },
                Array = new() { Value = new NinoNullable<Shapes.TupleCell>[] { default, cell } },
                List = new() { Value = new List<NinoNullable<long>> { -1, default } },
                Set = new HashSet<NinoNullable<int>> { 4, default },
                Map = new Dictionary<int, NinoNullable<double>> { [1] = 0.5, [2] = default },
                Tuple = (9, new Guid("00112233-4455-6677-8899-aabbccddeeff")),
            };
        }

        /// <summary>
        /// The bytes .NET writes for <c>NinoNullable&lt;T&gt;</c> in type arguments and the other places of
        /// Shapes.NinoNullableArgs, which the runtimes' tests of the generated shapes read and write, and which
        /// nino-gen's model reads back to the same values (<c>nino-gen inspect</c>).
        /// </summary>
        [TestMethod]
        public void NinoNullableTypeArgumentsAreTheBytesNinoCoreWrites()
        {
            var bytes = NinoSerializer.Serialize(NinoNullableArgsValue());
            Assert.AreEqual(NinoNullableArgsHex, Convert.ToHexString(bytes).ToLowerInvariant());
            Assert.AreSequenceEqual(bytes, NinoSerializer.Serialize(NinoDeserializer.Deserialize<Shapes.NinoNullableArgs>(bytes)));
            // Box<NinoNullable<int>> { 7 }: the box's null flag, then eight bytes, where a Box<int?> is a flag and four.
            var one = NinoSerializer.Serialize(new Shapes.Generic.Box<NinoNullable<int>> { Value = 7 });
            Assert.AreEqual("010100000007000000", Convert.ToHexString(one).ToLowerInvariant());
            Assert.AreEqual("010107000000", Convert.ToHexString(NinoSerializer.Serialize(
                new Shapes.Generic.Box<int?> { Value = 7 })).ToLowerInvariant());
        }

        /// <summary>
        /// Inside a plain struct a <c>NinoNullable&lt;T&gt;</c> is its memory: a presence byte at the start of a whole
        /// <c>T</c>, then the value. The model has the flag and the value where Nino.Core writes them, for a
        /// <c>T</c> as large as its alignment (the bytes of <c>T?</c> there) and for a larger one (not those bytes).
        /// </summary>
        [TestMethod]
        public void NinoNullableInsideRawStructsIsWhereNinoCoreWritesIt()
        {
            using var model = Load(GeneratedFilesTests.Shapes);
            ValueModel Field(string type) =>
                Type(model, type).Members.Single(m => m.Name == "One").Value.Struct!.Fields.Single(f => f.Name == "B").Value;

            var narrow = Field("Shapes.NinoNullableRaw");
            Assert.AreEqual(ValueKind.RawNullable, narrow.Kind);
            Assert.AreEqual((0, 4, 8), (narrow.FlagOffset, narrow.ValueOffset, narrow.Size));
            var bytes = NinoSerializer.Serialize(new Shapes.NinoNullableRaw
            {
                One = new Shapes.HoldsNinoNullable { A = 1, B = 7 },
                Many = new[] { new Shapes.HoldsNinoNullable { A = 2 }, new Shapes.HoldsNinoNullable { A = 3, B = -1 } },
            });
            Assert.AreEqual(NinoNullableRawHex, Convert.ToHexString(bytes).ToLowerInvariant());
            // The flag of One.B at 4 of the struct (after the null flag), its value at 8.
            Assert.AreEqual(1, bytes[1 + 4 + narrow.FlagOffset]);
            Assert.AreEqual(7, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(1 + 4 + narrow.ValueOffset)));

            var wide = Field("Shapes.NinoNullableRawWide");
            Assert.AreEqual(ValueKind.RawNullable, wide.Kind);
            Assert.AreEqual((0, 16, 32), (wide.FlagOffset, wide.ValueOffset, wide.Size));
            bytes = NinoSerializer.Serialize(new Shapes.NinoNullableRawWide
            {
                One = new Shapes.HoldsWideNinoNullable { A = 1, B = 1.5m },
                Many = new[] { new Shapes.HoldsWideNinoNullable { A = 2 } },
            });
            Assert.AreEqual(NinoNullableRawWideHex, Convert.ToHexString(bytes).ToLowerInvariant());
            Assert.AreEqual(1, bytes[1 + 8 + wide.FlagOffset]);
            Assert.AreEqual(15, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(1 + 8 + wide.ValueOffset + 8)));
        }

        /// <summary>What .NET writes for the values above, which the runtimes' tests of the generated shapes hold too.</summary>
        internal const string NinoNullableRawHex = "01010000000100000007000000020000000200000000000000000000000300000001000000ffffffff";

        internal const string NinoNullableRawWideHex =
            "0101000000000000000100000000000000000000000000000000000100000000000f000000000000000100" +
            "000002000000000000000000000000000000000000000000000000000000000000000000000000000000";

        /// <summary>
        /// Forty structs and dates and eighty bools, each value after the other: the bytes the runtimes' tests of the
        /// generated shapes build too (shapes.test.ts, shapes_test.go, generated.rs).
        /// </summary>
        [TestMethod]
        public unsafe void LongFieldsAreTheirValuesOneAfterTheOther()
        {
            var value = new Shapes.LongFields { Checklists = new Shapes.Checklist[2] };
            var expected = new List<byte> { 1 };
            for (int i = 0; i < 40; i++)
            {
                value.Gaps[i] = new Shapes.Gappy { Small = (byte)i, Large = -i };
                expected.AddRange(new byte[] { (byte)i, 0, 0, 0 });
                expected.AddRange(BitConverter.GetBytes(-i));
            }

            for (int i = 0; i < 40; i++)
            {
                value.Dates[i] = new DateTime(2024, 1, 1, 0, 0, i, DateTimeKind.Utc);
                expected.AddRange(BitConverter.GetBytes(638396640000000000 + i * 10000000L | 1L << 62));
            }

            for (int i = 0; i < 80; i++)
            {
                value.Checklist.Done[i] = i % 3 == 0;
                expected.Add((byte)(i % 3 == 0 ? 1 : 0));
            }

            expected.AddRange(BitConverter.GetBytes(2));
            for (int i = 0; i < 160; i++)
            {
                value.Checklists[i / 80].Done[i % 80] = i % 7 == 0;
                expected.Add((byte)(i % 7 == 0 ? 1 : 0));
            }

            var bytes = NinoSerializer.Serialize(value);
            Assert.AreEqual(Convert.ToHexString(expected.ToArray()), Convert.ToHexString(bytes));
            Assert.AreEqual(Convert.ToHexString(bytes),
                Convert.ToHexString(NinoSerializer.Serialize(NinoDeserializer.Deserialize<Shapes.LongFields>(bytes))));
        }

        /// <summary>
        /// What .NET writes for <see cref="NinoNullableArgsValue"/>, which runtimes/typescript/test/shapes.test.ts,
        /// runtimes/go/internal/generated/shapes/shapes_test.go and runtimes/rust/tests/generated.rs hold too.
        /// </summary>
        internal const string NinoNullableArgsHex =
            "0101000000000000000000000000010000020000000100000000000000010000000000000000000000000000000000000000000000010000000000" +
            "000000000000010000000000000000000000010100000007000000010100000000000000000000000000000000000100000000000f000000000000" +
            "0001020000000000000000000000000000000000000000000000000000000100000000000000000000000100000000000000000000000102000000" +
            "0100000000000000ffffffffffffffff00000000000000000000000000000000020000000100000004000000000000000000000002000000010000" +
            "000100000000000000000000000000e03f020000000000000000000000000000000000000009010000000000000000000000000000003322110055" +
            "4477668899aabbccddeeff";

        /// <summary>
        /// The leaves whose layout differs by runtime (Int128, nint, nuint, pointers, delegate*, DateTimeOffset) are where
        /// Nino.Core writes them: each field of the model, read at its offset from .NET's bytes, is the value written.
        /// </summary>
        [TestMethod]
        public unsafe void HostDependentLeavesAreWhereNinoCoreWritesThem()
        {
            using var model = Load(GeneratedFilesTests.Shapes);
            ValueModel Member(string type, string name) =>
                Type(model, type).Members.Single(m => m.Name == name).Value;
            RawFieldModel Field(RawStructModel s, string name) => s.Fields.Single(f => f.Name == name);

            var leaves = Member("Shapes.HostHolder", "Leaves").Struct!;
            var bytes = NinoSerializer.Serialize(new Shapes.HostLeaves
            {
                A = 0xA5, Wide = (System.Int128)long.MinValue * 3, Signed = -3, Unsigned = 0xFFFFFFFE,
                Pointer = (int*)0x12345678, Callback = (delegate*<int>)(nuint)0x87654321u,
            });
            Assert.AreEqual(bytes.Length, leaves.Size);
            Assert.AreEqual(0xA5, bytes[Field(leaves, "A").Offset]);
            var wide = Field(leaves, "Wide");
            Assert.AreEqual(PrimitiveKind.I128, wide.Value.Primitive);
            Assert.AreEqual((System.Int128)long.MinValue * 3,
                BinaryPrimitives.ReadInt128LittleEndian(bytes.AsSpan(wide.Offset)));
            void Check(string name, PrimitiveKind kind, ulong expected)
            {
                var field = Field(leaves, name);
                Assert.AreEqual(kind, field.Value.Primitive, name);
                Assert.AreEqual(8, field.Value.Size, name);
                Assert.AreEqual(expected, BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(field.Offset)), name);
            }

            Check("Signed", PrimitiveKind.NInt, unchecked((ulong)-3L));
            Check("Unsigned", PrimitiveKind.NUInt, 0xFFFFFFFE);
            Check("Pointer", PrimitiveKind.NUInt, 0x12345678);
            Check("Callback", PrimitiveKind.NUInt, 0x87654321);

            // Int128? at its stride: the flag, then the value at 16.
            var gap = Member("Shapes.HostHolder", "Gaps").Element!;
            var gaps = NinoSerializer.Serialize(new System.Int128?[] { -5 });
            Assert.AreEqual(ValueKind.RawNullable, gap.Kind);
            Assert.AreEqual(gaps.Length - 4, gap.Size);
            Assert.AreEqual((System.Int128)(-5), BinaryPrimitives.ReadInt128LittleEndian(gaps.AsSpan(4 + gap.ValueOffset)));

            // DateTimeOffset as its canonical fields: the minutes an int, the UTC ticks a DateTime of kind Unspecified.
            var leaf = Member("Shapes.OffsetHolder", "Leaf").Struct!;
            var at = new System.DateTimeOffset(2024, 2, 29, 23, 59, 58, System.TimeSpan.FromMinutes(-570)).AddTicks(7);
            var offsetBytes = NinoSerializer.Serialize(new Shapes.OffsetLeaf { A = -1, At = at });
            Assert.AreEqual(offsetBytes.Length, leaf.Size);
            var field = Field(leaf, "At");
            var dto = field.Value.Struct!;
            var minutes = Field(dto, "offsetMinutes");
            var ticks = Field(dto, "dateTime");
            Assert.AreEqual(PrimitiveKind.I32, minutes.Value.Primitive);
            Assert.AreEqual(PrimitiveKind.DateTime, ticks.Value.Primitive);
            Assert.AreEqual(-570, BinaryPrimitives.ReadInt32LittleEndian(offsetBytes.AsSpan(field.Offset + minutes.Offset)));
            Assert.AreEqual(at.UtcTicks, BinaryPrimitives.ReadInt64LittleEndian(offsetBytes.AsSpan(field.Offset + ticks.Offset)));
        }

        [TestMethod]
        public void ValuesResolveAgainstTheirDotNetTypes()
        {
            using var model = Load(GeneratedFilesTests.Shapes);
            var holder = Type(model, "Shapes.Holder");
            ValueModel Member(string name) => holder.Members.Single(m => m.Name == name).Value;
            Assert.AreEqual(ValueKind.Type, Member("Thing").Kind);
            Assert.AreEqual(ValueKind.Sequence, Member("Things").Kind);
            Assert.AreEqual(CollectionKind.Dictionary, Member("Names").Collection);
            Assert.AreEqual(ValueKind.Map, Member("Names").Kind);
            Assert.AreEqual(CollectionKind.HashSet, Member("Tags").Collection);
            Assert.AreEqual(ValueKind.Enum, Member("Flags").Kind);
            Assert.AreEqual(PrimitiveKind.I64, Member("Flags").Enum!.Underlying);
            Assert.IsTrue(Member("Flags").Enum!.Flags);
            Assert.AreEqual(ValueKind.Nullable, Member("Maybe").Kind);
            Assert.IsTrue(Member("Entry").IsPair);
            // List<Forest> where Forest : List<Forest>: a sequence of a collection of itself.
            var forest = Type(model, "Shapes.ForestHolder").Members[0].Value;
            Assert.AreEqual(ValueKind.Sequence, forest.Kind);
            Assert.AreEqual(ValueKind.Named, forest.Element!.Kind);
            Assert.IsTrue(model.NamedCollections.ContainsKey("Shapes.Forest"));
        }

        /// <summary>
        /// Which loops count one level for all their items: those over collections of themselves, each of which is one,
        /// with nothing beside them that checks the depth.
        /// </summary>
        [TestMethod]
        public void ALoopOverCollectionsOfThemselvesCountsOnce()
        {
            using var model = Load(GeneratedFilesTests.Shapes);
            var forest = Type(model, "Shapes.ForestHolder").Members[0].Value;
            Assert.IsTrue(model.CountedLoop(forest));
            Assert.IsFalse(model.CountedLoop(Type(model, "Shapes.OrchardHolder").Members[0].Value), "in a tuple");

            var holder = Type(model, "Shapes.Holder");
            ValueModel Member(string name) => holder.Members.Single(m => m.Name == name).Value;
            var map = Member("Names");
            Assert.IsFalse(model.CountedLoop(map));
            map.Value = forest.Element;
            Assert.IsTrue(model.CountedLoop(map));
            map.Key = Member("Tree");
            Assert.IsFalse(model.CountedLoop(map), "the key's own count would be a level higher than .NET's");
        }

        [TestMethod]
        public void GenericTypesKeepTheirParametersAndArguments()
        {
            using var model = Load(GeneratedFilesTests.Shapes);
            var bag = Type(model, "Shapes.Generic.Bag`1");
            Assert.AreSequenceEqual(new[] { "T" }, bag.TypeParameters.ToList());
            Assert.AreSequenceEqual(new[] { "TKey", "TValue" },
                Type(model, "Shapes.Generic.Pair`2").TypeParameters.ToList());
            ValueModel BagMember(string name) => bag.Members.Single(m => m.Name == name).Value;
            Assert.AreEqual(ValueKind.Parameter, BagMember("Items").Element!.Kind);
            Assert.AreEqual(0, BagMember("Items").Element!.Parameter);
            // Box<T> in Bag<T>: open (it holds T), and not Bag<T> itself.
            var inner = BagMember("Inner");
            Assert.AreEqual(ValueKind.Generic, inner.Kind);
            Assert.IsTrue(inner.IsOpen);
            Assert.IsFalse(inner.IsSelf(bag));
            var node = Type(model, "Shapes.Generic.Node`1");
            Assert.IsTrue(node.Members.Single(m => m.Name == "Next").Value.IsSelf(node));

            var uses = Type(model, "Shapes.Generic.Uses");
            ValueModel Member(string name) => uses.Members.Single(m => m.Name == name).Value;
            var nested = Member("Nested");
            Assert.AreEqual(ValueKind.Generic, nested.Kind);
            Assert.AreEqual("Shapes.Generic.Box`1", nested.Type!.FullName);
            Assert.IsFalse(nested.IsOpen);
            Assert.AreEqual(ValueKind.Generic, nested.Arguments.Single().Kind);
            Assert.AreEqual(ValueKind.Primitive, nested.Arguments.Single().Arguments.Single().Kind);
            var complex = Member("Complex");
            Assert.HasCount(2, complex.Arguments);
            Assert.AreEqual(ValueKind.Map, complex.Arguments[1].Kind);
            // A closed generic [NinoType] struct as a member is written by its formatter, member by member, even when
            // its arguments are unmanaged: its definition has fields of a type parameter, so it is never raw.
            Assert.AreEqual(ValueKind.Generic, Member("Raw").Kind);

            Assert.IsNull(CodegenModel.GenericProblem(bag));
            Assert.IsNull(CodegenModel.GenericProblem(node));
            // Written behind a type id, the hash of its closed .NET name: each closed type is a slot of its own.
            var open = Type(model, "Shapes.Generic.Open`1");
            Assert.IsNull(CodegenModel.GenericProblem(open));
            var openUse = Type(model, "Shapes.Generic.OpenUse").Members.Single().Value;
            Assert.AreEqual(ValueKind.Generic, openUse.Kind);
            Assert.AreEqual("Shapes.Generic.Open<System.Int32>", openUse.Slot!.RuntimeName);
        }

        [TestMethod]
        public void SlotsOfGenericTypesAllowTheClosedTypesOfTheirSubtypes()
        {
            using var model = Load(GeneratedFilesTests.Shapes);
            var names = model.ClosedTypes.Select(c => c.RuntimeName).ToList();
            // Reached through OpenHolder<long>'s slots of Open<T>, though the assembly names neither.
            CollectionAssert.IsSubsetOf(new[]
            {
                "Shapes.Generic.Open<System.Int64>", "Shapes.Generic.MoreOpen<System.Int64>",
                "Shapes.Generic.MoreOpen<System.Int32>",
            }, names);
            var slot = model.Slots.Single(s => s.RuntimeName == "Shapes.Generic.Open<System.Int64>");
            Assert.AreSequenceEqual(new[] { "Shapes.Generic.MoreOpen<System.Int64>", "Shapes.Generic.Open<System.Int64>" },
                slot.ClosedAssignable.Select(c => c.RuntimeName).ToList(), SequenceOrder.InAnyOrder);
            // OpenHolder<T>'s codec is given the slot of Open<T>; OpenHolder<long> gives it Open<long>'s.
            var holder = Type(model, "Shapes.Generic.OpenHolder`1");
            Assert.AreEqual("Shapes.Generic.Open`1[!0]", holder.SlotParameters.Single().TypeKey);
            var use = Type(model, "Shapes.Generic.OpenHolderUse").Members.Single().Value;
            Assert.AreEqual("Shapes.Generic.Open<System.Int64>", use.SlotArguments.Single().Slot!.RuntimeName);
            // MoreOpen<T> sits in the slots of itself and of Open<T>, with its own parameter.
            var more = Type(model, "Shapes.Generic.MoreOpen`1");
            Assert.AreSequenceEqual(new[] { "Shapes.Generic.MoreOpen`1[!0]", "Shapes.Generic.Open`1[!0]" },
                more.SlotBases.Select(b => b.TypeKey).ToList(), SequenceOrder.InAnyOrder);
        }

        [TestMethod]
        public void ClosedGenericTypesAreThoseTheAssemblyNames()
        {
            using var model = Load(GeneratedFilesTests.Conformance);
            var names = model.ClosedTypes.Select(c => c.RuntimeName).ToList();
            // Registered (NinoPolymorphic.TryRegister<Box<int>>()) and created (new Box<int>) by the corpus's code.
            CollectionAssert.IsSubsetOf(new[]
            {
                "Conformance.Box<System.Int32>", "Conformance.Box<System.String>", "Conformance.Box<Conformance.Vec2>",
                "Conformance.Box<System.Collections.Generic.List<Conformance.Point>>",
            }, names);
            // A closed type no code names is not one (the corpus's malicious case generic-not-in-use).
            Assert.DoesNotContain("Conformance.Box<System.Guid>", names);
            var box = model.ClosedTypes.Single(c => c.RuntimeName == "Conformance.Box<System.Int32>");
            Assert.AreEqual(NinoHash.Compute("Conformance.Box<System.Int32>"), box.TypeId);
            Assert.AreEqual("Conformance.Box`1", box.Definition.FullName);
            Assert.Contains(box, Type(model, "Conformance.Animal").ClosedAssignable);
            Assert.DoesNotContain(box, Type(model, "Conformance.IShape").ClosedAssignable);
        }

        [TestMethod]
        public void RecordsAreNotDeferrable()
        {
            using var model = Load(GeneratedFilesTests.Conformance);
            Assert.IsFalse(Type(model, "Conformance.RecordChain").Deferrable);
            Assert.IsTrue(Type(model, "Conformance.Chain").Deferrable);
        }

        /// <summary>
        /// Which structs and unions count toward the depth limit: those that can hold themselves by any route, or have a
        /// slot that code of another assembly can fill with them.
        /// </summary>
        [TestMethod]
        [DataRow("Shapes.Recursive", true)] // through a collection
        [DataRow("Shapes.Ring", true)] // through a class
        [DataRow("Shapes.RingLink", false)] // that class: the runtime counts its bodies itself
        [DataRow("Shapes.RingBox", false)] // holds a struct that nests, never itself
        [DataRow("Shapes.ThingStruct", false)] // behind an interface it does not hold
        [DataRow("Shapes.Generic.Pair`2", true)] // a type argument may hold it again
        [DataRow("Shapes.Labelled`1", false)] // it writes no value of its type parameter
        [DataRow("Shapes.UnsealedSlot", true)] // a class that is not sealed, whatever derives from it here
        [DataRow("Shapes.RingUnion", true)] // a union, through a class
        [DataRow("Shapes.RingCase", false)] // a union that holds what nests, never itself
        [DataRow("Shapes.Pick", false)] // sealed cases
        public void WhatCanHoldItselfIsCounted(string type, bool counted)
        {
            using var model = Load(GeneratedFilesTests.Shapes);
            Assert.AreEqual(counted, model.Counted(Type(model, type)));
        }

        /// <summary>
        /// .NET's generator and nino-gen decide it apart (<c>TypeFacts.HoldsItself</c> from symbols,
        /// <see cref="CodegenModel.Counted"/> from metadata) and must answer alike for every struct and union, or one
        /// language reads data another refuses. .NET's answer is read from the formatters it generated.
        /// What is not counted needs no count (spec 9.9): values nest without end only around a cycle of types. A class
        /// on it counts its own bodies, a collection of itself its own levels, and a struct or union on it reaches
        /// itself, so it is counted, or the cycle passes an open slot, whose holder is. Between two levels that count,
        /// each other type is thus entered once at most, and there are as many as the program declares.
        /// </summary>
        [TestMethod]
        public void DotNetCountsTheSameTypes()
        {
            int counted = 0, uncounted = 0;
            foreach (var assembly in new[] { typeof(Shapes.Ring).Assembly, Assembly.LoadFrom(GeneratedFilesTests.Conformance) })
            {
                using var model = Load(assembly.Location);
                var reads = TypesCountedBy(assembly, typeof(Reader));
                var writes = TypesCountedBy(assembly, typeof(Writer));
                foreach (var type in model.Types.Where(t => t.IsValueType && !t.Raw))
                {
                    // A union no language can write (a generic one) has no cases here; .NET counts its open one.
                    bool expected = type.UnionProblem != null || model.Counted(type);
                    Assert.AreEqual(expected, reads.Contains(type.FullName), $"{type.FullName}: reads");
                    Assert.AreEqual(expected, writes.Contains(type.FullName), $"{type.FullName}: writes");
                    if (expected)
                        counted++;
                    else
                        uncounted++;
                }
            }

            Assert.IsGreaterThan(5, counted);
            Assert.IsGreaterThan(5, uncounted);
        }

        /// <summary>
        /// The types whose nesting the code of <paramref name="assembly"/> counts: the <c>typeof(X)</c> of each
        /// <c>EnterStruct(typeof(X))</c> of <paramref name="counter"/>, from the IL (ldtoken, GetTypeFromHandle, call).
        /// </summary>
        private static HashSet<string> TypesCountedBy(Assembly assembly, Type counter)
        {
            const BindingFlags Declared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static |
                                          BindingFlags.Instance | BindingFlags.DeclaredOnly;
            const byte Call = 0x28, LoadToken = 0xD0;
            var enter = counter.GetMethod("EnterStruct", new[] { typeof(Type) });
            Assert.IsNotNull(enter);
            var types = new HashSet<string>();
            foreach (var method in assembly.GetTypes().SelectMany(t => t.GetMethods(Declared)))
            {
                byte[] il = method.GetMethodBody()?.GetILAsByteArray() ?? Array.Empty<byte>();
                for (int i = 10; i + 5 <= il.Length; i++)
                {
                    if (il[i] != Call || il[i - 5] != Call || il[i - 10] != LoadToken ||
                        method.Module.ResolveMethod(Token(i), method.DeclaringType!.GetGenericArguments(),
                            method.GetGenericArguments()) != enter)
                        continue;
                    var type = method.Module.ResolveType(Token(i - 10), method.DeclaringType.GetGenericArguments(),
                        method.GetGenericArguments());
                    types.Add((type.IsGenericType ? type.GetGenericTypeDefinition() : type).FullName);
                }

                int Token(int at) => BinaryPrimitives.ReadInt32LittleEndian(il.AsSpan(at + 1));
            }

            return types;
        }

        /// <summary>
        /// A C# union (spec 7.12): a struct whose body is the type id of its case, then the case's value, as the
        /// formatter .NET finds for the case's type writes it. Its cases come from its constructors, in declaration
        /// order; their ids are those .NET hashes (a [NinoType]'s own, any other type's runtime-form name).
        /// </summary>
        [TestMethod]
        public void UnionsListTheirCasesWithTheIdsDotNetWrites()
        {
            using var model = Load(GeneratedFilesTests.Conformance);
            var choice = Type(model, "Conformance.Choice");
            Assert.IsTrue(choice.IsUnion);
            Assert.AreEqual(HeaderKind.None, choice.Header);
            Assert.IsNull(choice.Elements);
            Assert.AreSequenceEqual(new[] { "Int32", "String", "Point", "Animal", "ListInt32", "NullableInt64" },
                choice.Cases.Select(c => c.Name).ToList());
            Assert.AreSequenceEqual(new[]
                {
                    NinoTypeId.Of(typeof(int)), NinoTypeId.Of(typeof(string)), NinoTypeId.Compute("Conformance.Point"),
                    NinoTypeId.Compute("Conformance.Animal"), NinoTypeId.Of(typeof(List<int>)), NinoTypeId.Of(typeof(long?)),
                },
                choice.Cases.Select(c => c.TypeId).ToList());
            Assert.AreSequenceEqual(new[]
                {
                    ValueKind.Primitive, ValueKind.String, ValueKind.Type, ValueKind.Type, ValueKind.Sequence,
                    ValueKind.Nullable,
                },
                choice.Cases.Select(c => c.Value.Kind).ToList());
            // A case read as null is invalid: .NET writes the empty union for a case given null.
            Assert.AreSequenceEqual(new[] { false, true, true, true, true, true }, choice.Cases.Select(c => c.Nullable).ToList());
            Assert.IsTrue(model.Counted(choice), "an Animal of another assembly can hold it");
            Assert.IsTrue(model.Counted(Type(model, "Conformance.UnionTree")));
            Assert.IsNull(choice.UnionProblem);
        }

        /// <summary>
        /// A generic union has no form, as its case ids depend on its type arguments. A case is written as its type is
        /// anywhere no layout describes it: a tuple item by item, 9 bytes for <c>(byte, long)</c>, whose memory is 16.
        /// </summary>
        [TestMethod]
        public void UnionCasesAreWrittenAsTheirTypesFormatterDoes()
        {
            using var model = Load(GeneratedFilesTests.Shapes);
            StringAssert.Contains(Type(model, "Shapes.Either`1").UnionProblem, "a generic C# union is not supported");
            var assorted = Type(model, "Shapes.Assorted");
            Assert.IsNull(assorted.UnionProblem);
            Assert.AreSequenceEqual(new[] { ValueKind.Tuple, ValueKind.RawStruct, ValueKind.Grid, ValueKind.Tuple, ValueKind.String },
                assorted.Cases.Select(c => c.Value.Kind).ToList());
            Assert.AreEqual(9, assorted.Cases[0].Value.Size);
            Assert.AreEqual(AssortedHex, Convert.ToHexString(NinoSerializer.Serialize(AssortedValue())).ToLowerInvariant());
            var pick = Type(model, "Shapes.Pick");
            Assert.AreEqual(ValueKind.Type, pick.Cases[1].Value.Kind);
        }

        /// <summary>One value of each case of Shapes.Assorted, and a union of none.</summary>
        internal static Shapes.AssortedHolder AssortedValue()
        {
            var marks = new Shapes.Right.Mark[1, 1, 1, 1, 1];
            marks[0, 0, 0, 0, 0] = new Shapes.Right.Mark { Suit = Shapes.Right.Suit.Hearts, At = 4 };
            return new Shapes.AssortedHolder
            {
                Items = new Shapes.Assorted[]
                {
                    ((byte)1, 2L), new Shapes.Left.Mark { Row = 3, Suit = Shapes.Left.Suit.Clubs }, marks,
                    new KeyValuePair<byte, Shapes.Right.Suit>(5, Shapes.Right.Suit.Hearts), "a", default,
                },
            };
        }

        /// <summary>
        /// What .NET writes for <see cref="AssortedValue"/>, which runtimes/typescript/test/shapes.test.ts,
        /// runtimes/go/internal/generated/shapes/shapes_test.go and runtimes/rust/tests/generated.rs hold too.
        /// </summary>
        internal const string AssortedHex =
            "010600000040dfc3c2010200000000000000df6e10db03017a5eaed10100000001000000010000000100000001000000ffff0000000000000400" +
            "0000000000009cbef46305ffffcbe911fc036100000000";
    }
}
