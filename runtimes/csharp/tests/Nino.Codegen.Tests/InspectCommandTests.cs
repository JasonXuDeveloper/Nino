using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Codegen.Inspect;
using Nino.Codegen.Model;
using Nino.Core;
using Nino.Tests;

namespace Nino.Codegen.Tests
{
    /// <summary>
    /// <c>nino-gen inspect</c>: every case of the conformance corpus read with the layouts of its types (each valid one
    /// to its end and to the value the corpus records, each malicious one and each truncation to an error, never a
    /// crash), the text of representative messages against committed files (Inspect/*.txt, rewritten with
    /// <c>NINO_UPDATE_GENERATED=1</c>), custom formatters, and the command line.
    /// </summary>
    [TestClass]
    public class InspectCommandTests
    {
        private static CodegenModel _conformance;

        [ClassInitialize]
        public static void Load(TestContext _) =>
            _conformance = CodegenModel.Load(GeneratedFilesTests.Conformance, new List<string>());

        [ClassCleanup]
        public static void Unload() => _conformance?.Dispose();

        private static string Corpus(params string[] parts) =>
            RepositoryFiles.Of(new[] { "tests", "conformance", "corpus" }.Concat(parts).ToArray());

        private static InspectResult Inspect(CodegenModel model, string typeName, byte[] data)
        {
            var type = model.ResolveType(typeName);
            Assert.IsNotNull(type, typeName);
            return InspectCommand.OnLargeStack(() => Inspector.Read(model, model.RootValue(type), type, data, 0));
        }

        /// <summary>Deep cases nest their values as deep as their data.</summary>
        private static readonly JsonDocumentOptions Deep = new() { MaxDepth = 10000 };

        private static IEnumerable<(string Name, JsonElement Case)> Cases(string kind)
        {
            using var index = JsonDocument.Parse(File.ReadAllText(Corpus("index.json")));
            foreach (var name in index.RootElement.GetProperty(kind).EnumerateArray().Select(e => e.GetString()))
                yield return (name, JsonDocument.Parse(File.ReadAllText(Corpus(kind, name + ".json")), Deep).RootElement);
        }

        private static (int Exit, string Output) Run(params string[] args) => Run(null, args);

        private static (int Exit, string Output) Run(byte[] input, params string[] args)
        {
            var output = new StringWriter { NewLine = "\n" };
            int exit = InspectCommand.Run(args, output, () => new MemoryStream(input ?? Array.Empty<byte>()));
            return (exit, output.ToString());
        }

        [TestMethod]
        public void LongKeysAreComparedBeyondTheirDisplayPrefix()
        {
            string prefix = new('x', 300);
            string first = prefix + "a", second = prefix + "b";
            const string setType = "System.Collections.Generic.HashSet<System.String>";
            const string mapType = "System.Collections.Generic.Dictionary<System.String,System.Int32>";

            Assert.IsNull(Inspect(_conformance, setType, NinoSerializer.Serialize(new HashSet<string>
            {
                first, second
            })).Error);
            Assert.IsNull(Inspect(_conformance, mapType, NinoSerializer.Serialize(new Dictionary<string, int>
            {
                [first] = 1, [second] = 2
            })).Error);

            // An array has the same encoding as a set and can write a repeated element.
            var duplicate = Inspect(_conformance, setType, NinoSerializer.Serialize(new[] { first, first }));
            Assert.IsNotNull(duplicate.Error);
            StringAssert.Contains(duplicate.Error.Message, "repeated");
        }

        /// <summary>An array of two values writes what a set of them never does: two elements .NET has equal.</summary>
        [TestMethod]
        public void KeysDotNetHasEqualAreRepeatedWithOtherBits()
        {
            var noon = new DateTime(2024, 2, 29, 12, 0, 0, DateTimeKind.Utc);
            Repeated("System.Half", new[] { Half.Zero, Half.NegativeZero });
            Repeated("System.Single", new[] { 0f, -0f });
            Repeated("System.Double", new[] { 0d, -0d });
            Repeated("System.DateTime", new[] { noon, DateTime.SpecifyKind(noon, DateTimeKind.Local) });
            Repeated("System.Decimal", new[] { 1.0m, 1.00m });
            Repeated("System.Decimal", new[] { 0m, 0.0m });

            void Repeated<T>(string element, T[] equal)
            {
                Assert.HasCount(1, new HashSet<T>(equal), element);
                var error = Inspect(_conformance, $"System.Collections.Generic.HashSet<{element}>",
                    NinoSerializer.Serialize(equal)).Error;
                Assert.IsNotNull(error, element);
                StringAssert.Contains(error.Message, "repeated");
            }
        }

        // ---------------------------------------------------------------- the corpus

        [TestMethod]
        public void EveryValidCaseReadsToItsEndAsTheValueRecorded()
        {
            int cases = 0, leaves = 0;
            foreach (var (name, json) in Cases("valid"))
            {
                var data = File.ReadAllBytes(Corpus("valid", name + ".bin"));
                var result = Inspect(_conformance, json.GetProperty("type").GetString(), data);
                Assert.IsNull(result.Error, $"{name}: {result.Error?.Offset}: {result.Error?.Message}");
                Assert.AreEqual(data.Length, result.End, name);
                Assert.AreEqual(data.Length, result.Root.Length, name);
                leaves += Compare(result.Root, json.GetProperty("value"), name);
                cases++;
            }

            Assert.IsGreaterThan(100, cases, $"{cases} cases");
            Assert.IsGreaterThan(1000, leaves, $"{leaves} values compared");
        }

        /// <summary>
        /// Every malicious input fails with the offset and the reason, as the reader of every runtime must (the
        /// untrusted ones too: inspect makes the untrusted mode's checks); deep inline nesting outside regions, which
        /// .NET reads as deferred bodies, may read. Bytes after the value are reported, not read.
        /// </summary>
        [TestMethod]
        public void EveryMaliciousCaseFails()
        {
            int cases = 0;
            foreach (var (name, json) in Cases("malicious"))
            {
                var data = File.ReadAllBytes(Corpus("malicious", name + ".bin"));
                var result = Inspect(_conformance, json.GetProperty("type").GetString(), data);
                cases++;
                if (json.GetProperty("expected").GetString() == "error-or-value" && result.Error == null)
                    continue;
                if (json.GetProperty("category").GetString() == "trailing")
                {
                    Assert.IsNull(result.Error, name);
                    Assert.IsLessThan(data.Length, result.End, name);
                    continue;
                }

                Assert.IsNotNull(result.Error, $"{name} ({json.GetProperty("exercises").GetString()}) read");
                Assert.IsTrue(result.Error.Offset >= 0 && result.Error.Offset <= data.Length, name);
            }

            Assert.IsGreaterThan(100, cases, $"{cases} cases");
        }

        [TestMethod]
        public void EveryTruncationFails()
        {
            using var truncations = JsonDocument.Parse(File.ReadAllText(Corpus("malicious", "truncations.json")));
            int prefixes = 0;
            foreach (var entry in truncations.RootElement.GetProperty("cases").EnumerateArray())
            {
                string name = entry.GetProperty("case").GetString();
                var data = File.ReadAllBytes(Corpus("valid", name + ".bin"));
                var type = entry.GetProperty("type").GetString();
                for (int length = 0; length < data.Length; length++)
                {
                    var result = Inspect(_conformance, type, data.AsSpan(0, length).ToArray());
                    Assert.IsNotNull(result.Error, $"{name}, {length} of {data.Length} bytes, read");
                    prefixes++;
                }
            }

            Assert.AreEqual(truncations.RootElement.GetProperty("prefixCount").GetInt32(), prefixes);
        }

        /// <summary>
        /// Valid cases with bytes changed at random (a fixed seed): every read ends, in a value or in an
        /// <see cref="InspectException"/>; nothing else is thrown.
        /// </summary>
        [TestMethod]
        public void MutatedInputsFailCleanly()
        {
            var random = new Random(4_000_010);
            int reads = 0, failed = 0;
            foreach (var (name, json) in Cases("valid"))
            {
                var data = File.ReadAllBytes(Corpus("valid", name + ".bin"));
                if (data.Length == 0 || data.Length > 4096)
                    continue;
                string type = json.GetProperty("type").GetString();
                for (int round = 0; round < 40; round++)
                {
                    var mutated = (byte[])data.Clone();
                    for (int n = random.Next(1, 4); n > 0; n--)
                        mutated[random.Next(mutated.Length)] = random.Next(3) switch
                        {
                            0 => 0xFF,
                            1 => (byte)random.Next(256),
                            _ => (byte)(mutated[random.Next(mutated.Length)] ^ (1 << random.Next(8))),
                        };
                    var result = Inspect(_conformance, type, mutated);
                    reads++;
                    if (result.Error != null)
                        failed++;
                }
            }

            Assert.IsTrue(reads > 4000 && failed > reads / 4, $"{failed} of {reads} mutated inputs failed");
        }

        /// <summary>
        /// Compares what was read with the corpus's value (README.md, "The value as JSON"): every value inspect shows
        /// as JSON that the corpus records in the same form (floats it records as their bits are skipped), objects
        /// member by member, collections element by element. Returns the number of values compared.
        /// </summary>
        private static int Compare(InspectNode node, JsonElement expected, string path)
        {
            // A member older data lacks: the reader keeps its default, which the tree does not make up.
            if (node.Note?.EndsWith("default value", StringComparison.Ordinal) == true)
                return 0;
            if (expected.ValueKind == JsonValueKind.Null)
            {
                Assert.AreEqual("null", node.Json, path);
                return 1;
            }

            if (node.Json != null)
            {
                if (expected.ValueKind == JsonValueKind.Object && !expected.TryGetProperty("$ref", out _) &&
                    !expected.TryGetProperty("ticks", out _) && !expected.TryGetProperty("utcTicks", out _))
                    return 0;
                using var actual = JsonDocument.Parse(node.Json);
                return Same(actual.RootElement, expected, path);
            }

            int compared = 0;
            if (expected.ValueKind == JsonValueKind.Object)
            {
                var members = Members(node).ToList();
                foreach (var property in expected.EnumerateObject())
                {
                    // The type a type id names (elsewhere the declared type, which the tree does not repeat).
                    if (property.Name == "$type" && node.Children.Any(c => c.Name == "type id"))
                    {
                        string type = property.Value.GetString();
                        Assert.IsTrue(node.Type == type || node.Note?.Contains(type) == true,
                            $"{path}: {type}, not {node.Type} ({node.Note})");
                        continue;
                    }

                    if (property.Name == "$elements")
                    {
                        compared += Compare(members.First(m => m.Name == "[elements]"), property.Value, path + ".$elements");
                        continue;
                    }

                    if (property.Name.StartsWith('$'))
                        continue;
                    var member = members.FirstOrDefault(m => m.Name == property.Name);
                    if (member != null)
                        compared += Compare(member, property.Value, path + "." + property.Name);
                }
            }
            else if (expected.ValueKind == JsonValueKind.Array)
            {
                var elements = node.Children.Where(c => c.Name.StartsWith('[') && c.Name != "[elements]").ToList();
                if (elements.Count != expected.GetArrayLength())
                    return 0; // a tuple or a pair: its items, not elements
                int i = 0;
                foreach (var item in expected.EnumerateArray())
                {
                    var element = elements[i++];
                    if (item.ValueKind == JsonValueKind.Array && element.Children.Any(c => c.Name == "key"))
                    {
                        compared += Compare(element.Children.First(c => c.Name == "key"), item[0], path + "[key]");
                        compared += Compare(element.Children.First(c => c.Name == "value"), item[1], path + "[value]");
                    }
                    else
                        compared += Compare(element, item, $"{path}[{i - 1}]");
                }
            }

            return compared;
        }

        /// <summary>A body's members, wherever it was read (inline, or deferred).</summary>
        private static IEnumerable<InspectNode> Members(InspectNode node) =>
            node.Children.SelectMany(c => c.Name == "(body)" ? Members(c) : new[] { c });

        private static int Same(JsonElement actual, JsonElement expected, string path)
        {
            // Floats are recorded as their bits ("0x3ff0000000000000"), inspect shows their value.
            if (expected.ValueKind == JsonValueKind.String && expected.GetString().StartsWith("0x", StringComparison.Ordinal))
                return 0;
            // A string holding a surrogate is recorded as its code units.
            if (expected.ValueKind == JsonValueKind.Object && expected.TryGetProperty("utf16", out var units))
            {
                Assert.AreEqual(new string(units.EnumerateArray().Select(u => (char)u.GetInt32()).ToArray()),
                    actual.GetString(), path);
                return 1;
            }

            Assert.AreEqual(expected.ValueKind == JsonValueKind.Array ? JsonValueKind.Array : expected.ValueKind,
                actual.ValueKind, path);
            switch (expected.ValueKind)
            {
                case JsonValueKind.Array:
                {
                    Assert.AreEqual(expected.GetArrayLength(), actual.GetArrayLength(), path);
                    int compared = 0;
                    for (int i = 0; i < expected.GetArrayLength(); i++)
                        compared += Same(actual[i], expected[i], $"{path}[{i}]");
                    return compared;
                }
                case JsonValueKind.Object:
                {
                    int compared = 0;
                    foreach (var property in expected.EnumerateObject())
                        compared += Same(actual.GetProperty(property.Name), property.Value, path + "." + property.Name);
                    return compared;
                }
                case JsonValueKind.String:
                    Assert.AreEqual(expected.GetString(), actual.GetString(), path);
                    return 1;
                default:
                    Assert.AreEqual(expected.GetRawText(), actual.GetRawText(), path);
                    return 1;
            }
        }

        // ---------------------------------------------------------------- the text

        /// <summary>Messages of each kind, as the text shows them (Inspect/&lt;case&gt;.txt).</summary>
        [TestMethod]
        [DataRow("keyed-v2-to-v1", DisplayName = "keyed, newer data: unknown keys skipped, missing members")]
        [DataRow("tolerant-new-to-old", DisplayName = "version tolerant, newer data: bytes skipped")]
        [DataRow("polymorphism", DisplayName = "type ids, closed generic types")]
        [DataRow("generic-slots", DisplayName = "generic types behind type ids")]
        [DataRow("references-shared", DisplayName = "reference tracking")]
        [DataRow("nino-collections", DisplayName = "[NinoType] collections")]
        [DataRow("bcl-raw-values", DisplayName = "BCL values in raw structs")]
        [DataRow("inline-arrays", DisplayName = "inline arrays: numbers as one value, structs one by one")]
        [DataRow("fixed-buffers", DisplayName = "fixed-size buffers, in raw structs and in others")]
        [DataRow("ninonullables-values", DisplayName = "NinoNullable<T>: its memory, alone, in collections and in raw structs")]
        [DataRow("nullable-sequences", DisplayName = "raw nullables: slots in sets, grids and nested sequences, single values in maps and pairs")]
        [DataRow("deep-tolerant-chain-129", DisplayName = "a section of deferred bodies")]
        [DataRow("presence-bool-02", DisplayName = "malformed: an invalid bool")]
        [DataRow("keyed-member-too-short", DisplayName = "malformed: a keyed entry too short")]
        [DataRow("presence-nullable-grid-flag-02", DisplayName = "malformed: the presence byte of a slot in a grid")]
        [DataRow("length-nullable-set-single-values", DisplayName = "malformed: a set of raw nullables written as single values")]
        [DataRow("unions-values", DisplayName = "C# unions: case type ids, the empty union")]
        [DataRow("type-id-union-null-string", DisplayName = "malformed: a union case without a value")]
        public void PrintsTheTree(string name)
        {
            string kind = File.Exists(Corpus("valid", name + ".bin")) ? "valid" : "malicious";
            using var json = JsonDocument.Parse(File.ReadAllText(Corpus(kind, name + ".json")), Deep);
            var (exit, output) = Run("--assembly", GeneratedFilesTests.Conformance, "--type",
                json.RootElement.GetProperty("type").GetString(), Corpus(kind, name + ".bin"));
            Assert.AreEqual(kind == "valid" ? 0 : InspectCommand.Malformed, exit, output);
            Golden(name, output.Replace(Corpus(kind, name + ".bin"), name + ".bin"));
        }

        /// <summary>
        /// A run of <c>NinoNullable&lt;T&gt;</c> of a <c>T</c> as large as its alignment is printed as the run of
        /// <c>T?</c> it is: the same tree for the same bytes read as either declaration, but for the types' names.
        /// </summary>
        [TestMethod]
        public void PrintsANinoNullableRunAsARunOfNullables()
        {
            string Tree(string type)
            {
                var (exit, output) = Run("--assembly", GeneratedFilesTests.Conformance, "--type", type,
                    Corpus("valid", "ninonullable-runs.bin"));
                Assert.AreEqual(0, exit, output);
                return output;
            }

            string ninoNullable = Tree("Conformance.NinoNullableRuns");
            StringAssert.Contains(ninoNullable, "IntArray: Nino.Core.NinoNullable<int>[] [seq(raw(8){...}]  (2 elements)");
            Assert.AreEqual(Tree("Conformance.NullableTwins"),
                ninoNullable.Replace("Conformance.NinoNullableRuns", "Conformance.NullableTwins")
                    .Replace("Nino.Core.NinoNullable<", "System.Nullable<"));
        }

        /// <summary>
        /// <c>NinoNullable&lt;T&gt;</c> in type arguments, a set and a tuple, whose encodings the
        /// model works out or takes from the layout: .NET's bytes read back to the values written.
        /// </summary>
        [TestMethod]
        public void ReadsNinoNullableWhereverNinoCoreWritesIt()
        {
            var bytes = NinoSerializer.Serialize(ModelTests.NinoNullableArgsValue());
            var (exit, output) = Run(bytes, "--assembly", GeneratedFilesTests.Shapes, "--type",
                "Shapes.NinoNullableArgs");
            Assert.AreEqual(0, exit, output);
            Golden("shapes-ninonullable-args", output);
        }

        /// <summary>
        /// A raw <c>T?</c> in the sequences the corpus lacks (a queue, a stack, a linked list, a sorted set, a list
        /// interface, nested, a set inside type arguments, grids of two and three dimensions): .NET's bytes read back
        /// to the values written, a slot each; a presence byte other than 0 or 1 fails in any of them.
        /// </summary>
        [TestMethod]
        public void ReadsRawNullableSlotsInEverySequence()
        {
            var slots = NinoSerializer.Serialize(ModelTests.NullableSlotsValue());
            var (exit, output) = Run(slots, "--assembly", GeneratedFilesTests.Shapes, "--type", "Shapes.NullableSlots");
            Assert.AreEqual(0, exit, output);
            Golden("shapes-nullable-slots", output);
            var grids = NinoSerializer.Serialize(ModelTests.NullableGridsValue());
            (exit, output) = Run(grids, "--assembly", GeneratedFilesTests.Shapes, "--type", "Shapes.NullableGrids");
            Assert.AreEqual(0, exit, output);
            Golden("shapes-nullable-grids", output);

            // The queue's first slot (at 5), the sorted set's second (at 77), the set's inside a type argument (at 158);
            // the grid's first element (at 9), the cube's second (at 53).
            foreach (var (data, type, offsets) in new[]
                     {
                         (slots, "Shapes.NullableSlots", new[] { 5, 77, 158 }),
                         (grids, "Shapes.NullableGrids", new[] { 9, 53 }),
                     })
            foreach (int at in offsets)
            {
                var bad = (byte[])data.Clone();
                bad[at] = 2;
                (exit, output) = Run(bad, "--assembly", GeneratedFilesTests.Shapes, "--type", type);
                Assert.AreEqual(InspectCommand.Malformed, exit, output);
                StringAssert.Contains(output, $"malformed data at offset {at}: ", output);
            }
        }

        private static void Golden(string name, string text)
        {
            string path = RepositoryFiles.CSharp("tests", "Nino.Codegen.Tests", "Inspect", name + ".txt");
            if (Environment.GetEnvironmentVariable("NINO_UPDATE_GENERATED") == "1")
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                Program.WriteIfChanged(path, text);
                return;
            }

            Assert.IsTrue(File.Exists(path), $"{path} is missing: run with NINO_UPDATE_GENERATED=1");
            Assert.AreEqual(File.ReadAllText(path).Replace("\r\n", "\n"), text,
                $"{name}: not what nino-gen inspect prints: run the tests with NINO_UPDATE_GENERATED=1 and review the diff");
        }

        [TestMethod]
        public void MalformedDataShowsWhatWasReadThenWhereAndWhy()
        {
            // integers-mixed.bin cut to 20 bytes, from standard input: the members up to there, then the failing check.
            var data = File.ReadAllBytes(Corpus("valid", "integers-mixed.bin"));
            var (exit, output) = Run(data[..20], "--assembly", GeneratedFilesTests.Conformance, "--type",
                "Conformance.Integers", "-");
            Assert.AreEqual(InspectCommand.Malformed, exit, output);
            StringAssert.Contains(output, "      11       4    U32: uint [raw(4)] = ");
            StringAssert.Contains(output, "      15       0    I64: long [raw(8)]\n");
            StringAssert.EndsWith(output, "nino-gen: malformed data at offset 15: unexpected end of data: 8 byte(s) " +
                                          "needed, 5 left\n");
        }

        // ---------------------------------------------------------------- custom formatters

        [TestMethod]
        public void AFormatterMemberOfAKeyedBodyIsShownAsItsBytes()
        {
            var bytes = NinoSerializer.Serialize(new InspectSamples.KeyedCustom { Before = 1, Delta = -300, After = "z" });
            var (exit, output) = Run(bytes, "--assembly", GeneratedFilesTests.Shapes, "--type",
                "InspectSamples.KeyedCustom");
            Assert.AreEqual(0, exit, output);
            StringAssert.Contains(output, "Delta: long [formatter(InspectSamples.VarLong)] = d7 04  (key 0x");
            StringAssert.Contains(output, "opaque: written by the custom formatter InspectSamples.VarLong");
            StringAssert.Contains(output, "After: string [string] = \"z\"");
        }

        [TestMethod]
        public void AFormatterMemberOfAPositionalBodyStopsTheRead()
        {
            var bytes = NinoSerializer.Serialize(new InspectSamples.PositionalCustom { Before = 1, Delta = -300, After = "z" });
            var (exit, output) = Run(bytes, "--assembly", GeneratedFilesTests.Shapes, "--type",
                "InspectSamples.PositionalCustom");
            Assert.AreEqual(InspectCommand.Malformed, exit, output);
            StringAssert.Contains(output, "Before: int [raw(4)] = 1");
            StringAssert.Contains(output, "nino-gen: malformed data at offset 5: cannot read Delta: written by the " +
                                          "custom formatter InspectSamples.VarLong, and its length is not written");
        }

        // ---------------------------------------------------------------- the command line

        [TestMethod]
        public void ReadsHexFromStandardInputAtAnOffset()
        {
            // Two bytes of a frame header, then Conformance.Point {X = 1, Y = 2}, then a byte after it.
            var hex = Encoding.ASCII.GetBytes("AA BB\n01 0x01000000 02-00-00-00 FF");
            var (exit, output) = Run(hex, "--assembly", GeneratedFilesTests.Conformance, "--type", "Conformance.Point",
                "--hex", "--offset", "2");
            Assert.AreEqual(0, exit, output);
            StringAssert.Contains(output, "       2       9  value: Conformance.Point");
            StringAssert.Contains(output, "       7       4    Y: int [raw(4)] = 2");
            StringAssert.Contains(output, "nino-gen: 1 byte(s) after the value, from offset 11, not read");
        }

        [TestMethod]
        public void WritesJsonForTools()
        {
            var (exit, output) = Run("--assembly", GeneratedFilesTests.Conformance, "--type", "Conformance.Zoo",
                "--json", Corpus("valid", "polymorphism.bin"));
            Assert.AreEqual(0, exit, output);
            using var json = JsonDocument.Parse(output);
            var root = json.RootElement;
            Assert.AreEqual(JsonValueKind.Null, root.GetProperty("error").ValueKind);
            Assert.AreEqual(0, root.GetProperty("trailing").GetInt32());
            var value = root.GetProperty("value");
            Assert.AreEqual("Conformance.Zoo", value.GetProperty("type").GetString());
            var star = value.GetProperty("children").EnumerateArray().First(c => c.GetProperty("name").GetString() == "Star");
            var id = star.GetProperty("children").EnumerateArray().First(c => c.GetProperty("name").GetString() == "type id");
            Assert.AreEqual(4, id.GetProperty("length").GetInt32());
            StringAssert.StartsWith(id.GetProperty("note").GetString(), "Conformance.");
        }

        [TestMethod]
        public void JsonCarriesTheError()
        {
            var (exit, output) = Run("--assembly", GeneratedFilesTests.Conformance, "--type", "Conformance.Targets.AnimalSlot",
                "--json", Corpus("malicious", "type-id-unknown.bin"));
            Assert.AreEqual(InspectCommand.Malformed, exit, output);
            using var json = JsonDocument.Parse(output);
            StringAssert.StartsWith(json.RootElement.GetProperty("error").GetProperty("message").GetString(),
                "unknown type id");
        }

        [TestMethod]
        public void NamesClosedGenericAndBuiltInTypes()
        {
            Assert.IsNotNull(_conformance.ResolveType("Conformance.Box<System.Int32>"));
            Assert.IsNotNull(_conformance.ResolveType("System.Collections.Generic.List<Conformance.Point>"));
            Assert.IsNotNull(_conformance.ResolveType("System.Int32[]"));
            Assert.IsNull(_conformance.ResolveType("Conformance.Box"));
            Assert.IsNull(_conformance.ResolveType("Conformance.Missing"));
            var result = Inspect(_conformance, "System.Collections.Generic.List<System.String>",
                Convert.FromHexString("0200000003610100"));
            Assert.IsNull(result.Error);
            Assert.AreEqual("[\"a\",\"\"]", "[" + string.Join(",", result.Root.Children.Select(c => c.Json)) + "]");
        }

        /// <summary>
        /// Payloads of types no layout describes, whose encoding nino-gen works out as Nino.Core does at run time: the
        /// bytes Nino.Core writes for each, read to their end as the value written.
        /// </summary>
        [TestMethod]
        public void PayloadsNoLayoutDescribesAreReadAsNinoCoreWritesThem()
        {
            using var shapes = CodegenModel.Load(GeneratedFilesTests.Shapes, new List<string>());
            static string Text(InspectNode node) => node.Json ??
                "[" + string.Join(",", node.Children.Select(c => (c.Name.StartsWith('[') ? "" : c.Name + ":") + Text(c))) + "]";
            void Reads<T>(T value, string expected)
            {
                string name = NinoTypeId.GetRuntimeName(typeof(T));
                var data = NinoSerializer.Serialize(value);
                var result = Inspect(shapes, name, data);
                Assert.IsNull(result.Error, $"{name}: {result.Error?.Offset}: {result.Error?.Message}");
                Assert.AreEqual(data.Length, result.End, name);
                Assert.AreEqual(expected, Text(result.Root), name);
            }

            var spot = new InspectSamples.Spot { Row = 1, Column = 2, Side = InspectSamples.Side.Left };
            Reads(new[] { new Vector4(1, 2, 3, 4) }, "[[X:1,Y:2,Z:3,W:4]]");
            Reads(new Vector4?[] { new Vector4(1, 2, 3, 4), null }, "[[X:1,Y:2,Z:3,W:4],null]");
            Reads(new int?[,] { { 1, null }, { null, 4 } }, "[1,null,null,4]");
            Reads(new string[,] { { "a", null } }, "[\"a\",null]");
            Reads(new int[1, 1, 2, 1, 1] { { { { { 7 } }, { { 8 } } } } }, "[7,8]");
            Reads(new (string, int)[1, 1, 2] { { { ("a", 1), (null, 2) } } },
                "[[Item1:\"a\",Item2:1],[Item1:null,Item2:2]]");
            Reads(new Memory<int?>(new int?[] { 1, null }), "[1,null]");
            Reads(new ReadOnlySequence<int>(new[] { 1, 2 }), "[1,2]");
            Reads(default(ArraySegment<int>), "null");
            Reads(new[] { spot }, "[[Row:1,Column:2,Side:-1]]");
            Reads(new KeyValuePair<byte, InspectSamples.Spot>(9, spot), "[Key:9,Value:[Row:1,Column:2,Side:-1]]");
            Reads(new Dictionary<Vector2, InspectSamples.Spot> { [new Vector2(1, 2)] = spot },
                "[[key:[X:1,Y:2],value:[Row:1,Column:2,Side:-1]]]");
            Reads(default(InspectSamples.Nothing), "{}");
            Reads(new InspectSamples.Nothing[2], "[{},{}]");
            Reads(new Complex(1, 2), "[m_real:1,m_imaginary:2]");
            Reads(1..^2, "[Start:\"01000000\",End:\"fdffffff\"]");
            Reads(new[] { ^2 }, "[\"fdffffff\"]");
            Reads(new[] { (Int128)1 << 64 }, "[\"18446744073709551616\"]");
            Reads(new nint[] { -1 }, "[-1]");
            Reads(Tuple.Create(1, "a"), "[Item1:1,Item2:\"a\"]");
            Reads(new Lazy<int>(5), "5");
            Reads(new InspectSamples.Folders { ["a"] = new(), ["b"] = null },
                "[[key:\"a\",value:[]],[key:\"b\",value:null]]");
            Reads(new InspectSamples.Odd { new() { new() }, null }, "[[[]],null]");
            Reads(new InspectSamples.Rows { new InspectSamples.Rows[] { new(), null } }, "[[[],null]]");
            Reads(new InspectSamples.Things { (new() { (null, null) }, new Shapes.ThingStruct { Id = 1 }) },
                "[[Item1:[[Item1:null,Item2:null]],Item2:[type id:625751900,Id:1,Extra:0]]]");
            var stacked = new InspectSamples.Stacked();
            stacked.Push(1);
            stacked.Push(2);
            Reads(stacked, "[1,2]");
            Reads(new InspectSamples.Both { 1, 2 }, "[1,2]");
        }

        [TestMethod]
        public void RefusesWhatItCannotRead()
        {
            Assert.ThrowsExactly<ArgumentException>(() => Run("--assembly", GeneratedFilesTests.Conformance, "--type",
                "Conformance.Missing", Corpus("valid", "keyed.bin")));
            Assert.ThrowsExactly<ArgumentException>(() => Run("--assembly", GeneratedFilesTests.Conformance,
                Corpus("valid", "keyed.bin")));
            Assert.ThrowsExactly<ArgumentException>(() => Run(Encoding.ASCII.GetBytes("0g"), "--assembly",
                GeneratedFilesTests.Conformance, "--type", "Conformance.Point", "--hex"));
            Assert.ThrowsExactly<ArgumentException>(() => Run(new byte[2], "--assembly",
                GeneratedFilesTests.Conformance, "--type", "Conformance.Point", "--offset", "3"));
            foreach (var (type, reason) in new[]
                     {
                         ("InspectSamples.Varint", "is written by InspectSamples.VarintFormatter, a formatter whose " +
                                                   "bytes nino-gen does not know"),
                         ("System.Collections.Generic.PriorityQueue<System.Int32,System.Int32>",
                             "has no [NinoType] layout, and nino-gen knows no formatter of Nino.Core's for it"),
                     })
                Assert.AreEqual($"--type {type}: {type} {reason}.", Assert.ThrowsExactly<ArgumentException>(() =>
                    Run(new byte[4], "--assembly", GeneratedFilesTests.Shapes, "--type", type)).Message);
        }

        [TestMethod]
        public void UsageListsInspect() => StringAssert.Contains(CodegenOptions.Usage, InspectCommand.Usage);
    }
}
