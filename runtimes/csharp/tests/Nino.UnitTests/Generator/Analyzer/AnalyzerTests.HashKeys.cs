using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Testing;
using Microsoft.CodeAnalysis.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Immutable;
using Verify = Microsoft.CodeAnalysis.CSharp.Testing.CSharpAnalyzerVerifier<
    Nino.Generator.Analysis.NinoAnalyzer,
    Microsoft.CodeAnalysis.Testing.DefaultVerifier>;

namespace Nino.UnitTests;

// Keys of hash tables whose ValueType.GetHashCode hashes one field (NINO048).
public partial class AnalyzerTests
{
    private const string PoorKey = "public struct Key { public byte A; public int B; }\n";

    private static DiagnosticResult PoorHash(int location, string what, string collection, string key = "Key",
        string field = "A") =>
        Verify.Diagnostic("NINO048").WithLocation(location).WithArguments(what, collection, key, field);

    private static string HolderMember(string name) => $"Member '{name}' of NinoType 'Holder'";

    /// <summary>A NinoType 'Holder' with one member per type: M0, M1, ... at the locations 0, 1, ...</summary>
    private static string HolderOf(string declarations, IEnumerable<string> types)
    {
        var code = new StringBuilder("using System;\nusing System.Collections.Generic;\nusing Nino.Core;\n");
        code.Append(declarations).Append("[NinoType]\npublic class Holder\n{\n");
        int i = 0;
        foreach (string type in types)
            code.Append("    public ").Append(type).Append(" {|#").Append(i).Append(":M").Append(i++).Append("|};\n");
        return code.Append("}\n").ToString();
    }

    private CSharpAnalyzerTest<Generator.Analysis.NinoAnalyzer, DefaultVerifier> SetUpImmutableTest(string code,
        params DiagnosticResult[] diagnostics)
    {
        var test = SetUpAnalyzerTest(code, diagnostics);
        test.TestState.AdditionalReferences.Add(
            MetadataReference.CreateFromFile(typeof(ImmutableListFormatter<,>).Assembly.Location));
        return test;
    }

    [TestMethod]
    public async Task NINO048_EveryHashTable()
    {
        var tables = new List<string>
        {
            "System.Collections.Generic.HashSet<Key>",
            "System.Collections.Generic.ISet<Key>",
            "System.Collections.Generic.Dictionary<Key, int>",
            "System.Collections.Generic.IDictionary<Key, int>",
            "System.Collections.Generic.IReadOnlyDictionary<Key, int>",
            "System.Collections.Generic.Dictionary<Key, int>.KeyCollection",
            "System.Collections.ObjectModel.ReadOnlyDictionary<Key, int>",
            "System.Collections.ObjectModel.ReadOnlyDictionary<Key, int>.KeyCollection",
            "System.Collections.Concurrent.ConcurrentDictionary<Key, int>",
            "System.Linq.ILookup<Key, int>",
            "System.Collections.Immutable.ImmutableHashSet<Key>",
            "System.Collections.Immutable.IImmutableSet<Key>",
            "System.Collections.Immutable.ImmutableHashSet<Key>.Builder",
            "System.Collections.Immutable.ImmutableDictionary<Key, int>",
            "System.Collections.Immutable.IImmutableDictionary<Key, int>",
            "System.Collections.Immutable.ImmutableDictionary<Key, int>.Builder",
        };
#if NET8_0_OR_GREATER && !NINO_CORE_NETSTANDARD
        tables.Add("System.Collections.Generic.IReadOnlySet<Key>");
        tables.Add("System.Collections.Frozen.FrozenSet<Key>");
        tables.Add("System.Collections.Frozen.FrozenDictionary<Key, int>");
#endif
#if NET10_0_OR_GREATER && !NINO_CORE_NETSTANDARD
        tables.Add("System.Collections.ObjectModel.ReadOnlySet<Key>");
        tables.Add("System.Collections.Generic.OrderedDictionary<Key, int>");
        tables.Add("System.Collections.Generic.OrderedDictionary<Key, int>.KeyCollection");
#endif
        // A key that may be null hashes as its value does.
        tables.Add("System.Collections.Generic.HashSet<Key?>");

        await SetUpImmutableTest(HolderOf(PoorKey, tables),
            tables.Select((table, i) => PoorHash(i, HolderMember("M" + i), table)).ToArray()).RunAsync();
    }

    [TestMethod]
    public async Task NINO048_NotForCollectionsThatCompareOrKeepNoKeys()
    {
        // Sorted ones and lists never hash, and a dictionary's values are not its keys.
        var types = new List<string>
        {
            "List<Key>", "Key[]", "Queue<Key>", "LinkedList<Key>", "SortedSet<Key>", "SortedDictionary<Key, int>",
            "SortedDictionary<Key, int>.KeyCollection", "SortedList<Key, int>", "Dictionary<int, Key>",
            "IDictionary<int, Key>", "KeyValuePair<Key, int>", "(Key, int)", "System.Linq.ILookup<int, Key>",
            "System.Linq.IGrouping<Key, int>", "System.Collections.Concurrent.ConcurrentBag<Key>",
            "System.Collections.Immutable.ImmutableArray<Key>", "System.Collections.Immutable.ImmutableSortedSet<Key>",
            "System.Collections.Immutable.ImmutableSortedSet<Key>.Builder",
            "System.Collections.Immutable.ImmutableSortedDictionary<Key, int>",
            "System.Collections.Immutable.ImmutableDictionary<int, Key>",
            "System.Collections.Immutable.ImmutableDictionary<int, Key>.Builder",
        };
#if NET8_0_OR_GREATER && !NINO_CORE_NETSTANDARD
        types.Add("PriorityQueue<Key, int>");
#endif
        await SetUpImmutableTest(HolderOf(PoorKey, types)).RunAsync();
    }

    [TestMethod]
    public async Task NINO048_NamesTheFieldHashed()
    {
        // The first field, or what its own hash takes: a struct of several fields hashes whole only without padding.
        var keys = new List<(string Type, string Field)>
        {
            ("Padded", "A"), ("Trailing", "A"), ("Real", "X"), ("Text", "Name"), ("Property", "Id"), ("Sized", "A"),
            ("Gap", "A"), ("EqualsOnly", "A"), ("Whole", "P"), ("Holds", "P.A"), ("Deep", "H.P.A"), ("Own", "P"),
            ("OneHolds", "P.A"), ("Buffer", "Data[0]"), ("Generic<byte>", "A"), ("KeyValuePair<byte, int>", "key"),
            ("KeyValuePair<Padded, int>", "key.A"), ("KeyValuePair<int, string>", "key"), ("Overlapped", "A"),
        };
        string declarations = """
            using System.Runtime.InteropServices;
            public struct Padded { public byte A; public int B; }
            public struct Trailing { public int A; public byte B; }
            public struct Real { public float X, Y; }
            [NinoType] public struct Text { public string Name; public int Id; }
            public struct Property { public int Id { get; set; } public byte Kind { get; set; } }
            [StructLayout(LayoutKind.Sequential, Size = 12)] public struct Sized { public int A, B; }
            [StructLayout(LayoutKind.Explicit)] public struct Gap { [FieldOffset(0)] public int A; [FieldOffset(8)] public int B; }
            [StructLayout(LayoutKind.Explicit)] public struct Overlapped { [FieldOffset(0)] public int A; [FieldOffset(0)] public long B; }
            public struct EqualsOnly { public int A, B; public override bool Equals(object o) => o is EqualsOnly e && e.A == A && e.B == B; }
            public struct Tight { public int A, B; }
            public struct Whole { public Tight P; public int Q; }
            public struct Holds { public Padded P; public int Q; }
            public struct Deep { public Holds H; public int Q; }
            public struct OneHolds { public Padded P; }
            public struct Hashed { public byte A; public int B; public override int GetHashCode() => A ^ B; public override bool Equals(object o) => o is Hashed h && h.A == A && h.B == B; }
            public struct Own { public Hashed P; public int Q; }
            public unsafe struct Buffer { public fixed int Data[3]; }
            public struct Generic<T> { public T A; public int B; }

            """;
#if NET8_0_OR_GREATER && !NINO_CORE_NETSTANDARD
        keys.Add(("Lanes", "P[0]"));
        declarations += """
            [System.Runtime.CompilerServices.InlineArray(3)] public struct Three { private int _item; }
            public struct Lanes { public Three P; }

            """;
#endif
        var test = SetUpAnalyzerTest(HolderOf(declarations, keys.Select(k => $"HashSet<{k.Type}>")),
            keys.Select((key, i) =>
            {
                string type = key.Type.Replace("KeyValuePair", "System.Collections.Generic.KeyValuePair");
                return PoorHash(i, HolderMember("M" + i), $"System.Collections.Generic.HashSet<{type}>", type,
                    key.Field);
            }).ToArray());
        test.SolutionTransforms.Add((solution, project) => solution.WithProjectCompilationOptions(project,
            ((CSharpCompilationOptions)solution.GetProject(project)!.CompilationOptions!).WithAllowUnsafe(true)));
        await test.RunAsync();
    }

    [TestMethod]
    public async Task NINO048_NotForKeysWithAHashOfTheirOwn()
    {
        // Structs that hash whole are KeyHashesAsTheRuntimeDoes'. A type parameter may be any type.
        var types = new List<string>
        {
            "HashSet<int>", "HashSet<string>", "HashSet<double>", "HashSet<decimal>", "HashSet<Guid>",
            "HashSet<DateTime>", "HashSet<int?>", "HashSet<Kind>", "HashSet<(byte, int)>", "HashSet<(Key, int)>",
            "HashSet<Reference>", "HashSet<Record>", "HashSet<Hashed>", "HashSet<Hashed?>",
            "Dictionary<Record, Key>", "Dictionary<Guid, int>",
        };
        string declarations = PoorKey + """
            public enum Kind : byte { }
            [NinoType] public class Reference { public byte A; public int B; }
            public record struct Record(byte A, int B);
            public readonly struct Hashed : IEquatable<Hashed>
            {
                public readonly byte A;
                public readonly int B;
                public bool Equals(Hashed other) => A == other.A && B == other.B;
                public override bool Equals(object other) => other is Hashed hashed && Equals(hashed);
                public override int GetHashCode() => A ^ B;
            }
            [NinoType] public class Open<T> { public HashSet<T> Set; public Dictionary<KeyValuePair<T, int>, int> Map; }

            """;
        await SetUpAnalyzerTest(HolderOf(declarations, types)).RunAsync();
    }

    [TestMethod]
    public async Task NINO048_InsideOtherTypes()
    {
        // Wherever the member's formatter writes the table, one diagnostic per member. Not where nothing writes it, or
        // a formatter of the user's does.
        var code = """
            using System;
            using System.Collections.Generic;
            using System.Collections.Immutable;
            using Nino.Core;

            [assembly: NinoFormatter(typeof(OwnFormatter))]

            public struct Key { public byte A; public int B; }
            public struct Registered { public byte A; public int B; }

            [NinoType] public class Box<T> { public T Value; }
            [NinoType] public class Tag<T> { public int Id; }

            [NinoType]
            public class Holder
            {
                public List<HashSet<Key>> {|#0:Listed|};
                public IList<HashSet<Key>> {|#1:Interface|};
                public ImmutableArray<HashSet<Key>> {|#2:Immutable|};
                public Dictionary<int, HashSet<Key>[]> {|#3:Mapped|};
                public Box<HashSet<Key>> {|#4:Boxed|};
                public (int, HashSet<Key>) {|#5:Paired|};
                public Dictionary<Key, HashSet<Key>> {|#6:Twice|};
                public HashSet<Key> {|#7:Property|} { get; set; }
                public Tag<HashSet<Key>> Unwritten;
                public HashSet<Registered> Own;
                [NinoMemberFormatter(typeof(MemberFormatter))] public HashSet<Key> ByMember;
                [NinoIgnore] public HashSet<Key> Ignored;
            }

            public class Derived : Holder { }

            public struct OwnFormatter : INinoFormatter<HashSet<Registered>>
            {
                public void Serialize(HashSet<Registered> value, ref Writer writer) { }
                public void Deserialize(ref Reader reader, ref HashSet<Registered> value) { }
            }

            public struct MemberFormatter : INinoFormatter<HashSet<Key>>
            {
                public void Serialize(HashSet<Key> value, ref Writer writer) { }
                public void Deserialize(ref Reader reader, ref HashSet<Key> value) { }
            }
            """;
        const string set = "System.Collections.Generic.HashSet<Key>";
        await SetUpImmutableTest(code,
            PoorHash(0, HolderMember("Listed"), set), PoorHash(1, HolderMember("Interface"), set),
            PoorHash(2, HolderMember("Immutable"), set), PoorHash(3, HolderMember("Mapped"), set),
            PoorHash(4, HolderMember("Boxed"), set), PoorHash(5, HolderMember("Paired"), set),
            PoorHash(6, HolderMember("Twice"),
                "System.Collections.Generic.Dictionary<Key, System.Collections.Generic.HashSet<Key>>"),
            PoorHash(7, HolderMember("Property"), set)).RunAsync();
    }

    [TestMethod]
    public async Task NINO048_TheComparerAMemberStartsWith()
    {
        // A read keeps the table a member starts with, and its comparer: reported where that is surely the default one.
        // An immutable collection and a lookup are read with the default comparer whatever they held.
        var code = """
            using System;
            using System.Collections.Generic;
            using System.Collections.Immutable;
            using Nino.Core;

            public struct Key { public byte A; public int B; }

            public class KeyComparer : IEqualityComparer<Key>
            {
                public static readonly KeyComparer Instance = new();
                public bool Equals(Key x, Key y) => x.A == y.A && x.B == y.B;
                public int GetHashCode(Key key) => key.A ^ key.B;
            }

            [NinoType]
            public class Holder
            {
                public HashSet<Key> {|#0:New|} = new();
                public HashSet<Key> {|#1:Named|} = new System.Collections.Generic.HashSet<Key>(16) { default };
                public Dictionary<Key, int> {|#2:Null|} = null!;
                public Dictionary<Key, int> {|#3:Default|} { get; set; } = default;
                public ISet<Key> {|#4:Interface|} = new HashSet<Key>();
                public ImmutableHashSet<Key> {|#5:Empty|} = ImmutableHashSet<Key>.Empty;
                public ImmutableHashSet<Key> {|#6:Immutable|} = ImmutableHashSet.Create<Key>(KeyComparer.Instance);
                public List<HashSet<Key>> {|#7:Inner|} = new() { new(KeyComparer.Instance) };
                public HashSet<Key> {|#8:Assigned|};
                public HashSet<Key> {|#9:Read|};
                public Dictionary<Key, int> {|#10:ReadOrNew|} { get; }

                public HashSet<Key> Compared = new(KeyComparer.Instance);
                public Dictionary<Key, int> Sized = new Dictionary<Key, int>(16, KeyComparer.Instance);
                public Dictionary<Key, int> Property { get; set; } = new(KeyComparer.Instance);
                public HashSet<Key> Made = Make();
                public ISet<Key> Ordered = new SortedSet<Key>();
                public ImmutableHashSet<Key>.Builder Builder = ImmutableHashSet.CreateBuilder<Key>(KeyComparer.Instance);
                public HashSet<Key> Constructed;
                public HashSet<Key> Deconstructed;
                public HashSet<Key> Behind { get => _behind; set => _behind = value; }

                private HashSet<Key> _behind = new(KeyComparer.Instance);

                // The values it is called with are those Nino has read.
                [NinoConstructor(nameof(Read), nameof(ReadOrNew))]
                public Holder(HashSet<Key> read, Dictionary<Key, int> readOrNew)
                {
                    Assigned = new HashSet<Key>();
                    Read = read ?? throw new ArgumentNullException(nameof(read));
                    ReadOrNew = readOrNew ?? new();
                    this.Constructed = new HashSet<Key>(KeyComparer.Instance);
                    (Deconstructed, _) = (new HashSet<Key>(KeyComparer.Instance), 0);
                }

                private static HashSet<Key> Make() => new(KeyComparer.Instance);
            }
            """;
        const string set = "System.Collections.Generic.HashSet<Key>";
        const string map = "System.Collections.Generic.Dictionary<Key, int>";
        await SetUpImmutableTest(code,
            PoorHash(0, HolderMember("New"), set), PoorHash(1, HolderMember("Named"), set),
            PoorHash(2, HolderMember("Null"), map), PoorHash(3, HolderMember("Default"), map),
            PoorHash(4, HolderMember("Interface"), "System.Collections.Generic.ISet<Key>"),
            PoorHash(5, HolderMember("Empty"), "System.Collections.Immutable.ImmutableHashSet<Key>"),
            PoorHash(6, HolderMember("Immutable"), "System.Collections.Immutable.ImmutableHashSet<Key>"),
            PoorHash(7, HolderMember("Inner"), set), PoorHash(8, HolderMember("Assigned"), set),
            PoorHash(9, HolderMember("Read"), set), PoorHash(10, HolderMember("ReadOrNew"), map)).RunAsync();
    }

#if NET8_0_OR_GREATER
    [TestMethod]
    public async Task NINO048_InitializersSinceCSharp12()
    {
        // Collection expressions, the parameters of a primary constructor, and a partial property or constructor, whose
        // other part says what it returns or passes.
        var code = HolderOf("using System.Collections.ObjectModel;\n" + PoorKey + """
            public partial class Parted : HashSet<Key>
            {
                public static IEqualityComparer<Key> ItsComparer;
                public partial Parted();
                public partial Parted() : base(ItsComparer) { }
            }

            """, Array.Empty<string>()).Replace("public class Holder\n{\n", """
            public partial class Holder
            {
                private HashSet<Key> _split = new(comparer);
                public partial HashSet<Key> Split { get => _split; set => _split = value; }
                public partial Holder() : this(null, null) => Assigned = new(Parted.ItsComparer);
            }

            public partial class Holder(HashSet<Key> read, IEqualityComparer<Key> comparer)
            {
                public partial Holder();
                public HashSet<Key> Assigned;
                public partial HashSet<Key> Split { get; set; }
                public HashSet<Key> {|#0:Empty|} = [];
                public HashSet<Key> {|#1:One|} = [default];
                public HashSet<Key> {|#2:Read|} = read;
                public ReadOnlyDictionary<Key, int> {|#3:Wrapped|} = ReadOnlyDictionary<Key, int>.Empty;
                public HashSet<Key> Compared = new(comparer);
                public Parted Derived;

            """);
        const string set = "System.Collections.Generic.HashSet<Key>";
        await SetUpAnalyzerTest(code, PoorHash(0, HolderMember("Empty"), set), PoorHash(1, HolderMember("One"), set),
            PoorHash(2, HolderMember("Read"), set),
            PoorHash(3, HolderMember("Wrapped"), "System.Collections.ObjectModel.ReadOnlyDictionary<Key, int>"))
            .RunAsync();
    }
#endif

    [TestMethod]
    public async Task NINO048_ClassesDerivedFromTables()
    {
        // A derived class makes its table in its constructors: silent when one may give it a comparer.
        var code = """
            using System.Collections.Generic;
            using Nino.Core;

            public struct Key { public byte A; public int B; }

            public class KeyComparer : IEqualityComparer<Key>
            {
                public bool Equals(Key x, Key y) => x.A == y.A && x.B == y.B;
                public int GetHashCode(Key key) => key.A ^ key.B;
            }

            public class Plain : HashSet<Key> { }
            public class Further<T> : Dictionary<Key, T> { public Further() { } public Further(int n) : this() { } }
            public class Sized : Further<int> { public Sized() : base(16) { } }
            public class Compared : HashSet<Key> { public Compared() : base(new KeyComparer()) { } }
            public class Offered : HashSet<Key> { public Offered() { } public Offered(IEqualityComparer<Key> c) : base(c) { } }
            public class Below : Compared { }
            [NinoType] public class Marked : HashSet<Key> { public int Extra; }

            [NinoType]
            public class Holder
            {
                public Plain {|#0:A|};
                public Further<string> {|#1:B|};
                public Sized {|#2:C|};
                public Marked {|#3:D|};
                public Compared E;
                public Offered F;
                public Below G;
            }
            """;
        await SetUpAnalyzerTest(code, PoorHash(0, HolderMember("A"), "Plain"),
            PoorHash(1, HolderMember("B"), "Further<string>"), PoorHash(2, HolderMember("C"), "Sized"),
            PoorHash(3, HolderMember("D"), "Marked")).RunAsync();
    }

    [TestMethod]
    public async Task NINO048_DeserializeCalls()
    {
        // A call that reads a new value. One with a ref target keeps the target's comparer, and writing throws nothing.
        var code = """
            using System;
            using System.Collections.Generic;
            using Nino.Core;

            public struct Key { public byte A; public int B; }

            public static class Calls
            {
                public static void Read(byte[] data, System.IO.Stream stream)
                {
                    HashSet<Key> set = {|#0:NinoDeserializer.Deserialize<HashSet<Key>>(data)|};
                    var inner = {|#1:NinoDeserializer.DeserializeAsync<List<Dictionary<Key, int>>>(stream)|};
                    object boxed = {|#2:NinoDeserializer.DeserializeBoxed(data, typeof(HashSet<Key>))|};
                    NinoDeserializer.Deserialize(data, ref set);
                    NinoDeserializer.DeserializeBoxed(data, ref boxed, typeof(HashSet<Key>));
                    NinoSerializer.Serialize(set);
                    NinoDeserializer.Deserialize<HashSet<(byte, int)>>(data);
                }

                public static HashSet<T> Any<T>(byte[] data) => NinoDeserializer.Deserialize<HashSet<T>>(data);
            }
            """;
        const string set = "System.Collections.Generic.HashSet<Key>";
        await SetUpAnalyzerTest(code, PoorHash(0, "The value of this NinoDeserializer.Deserialize call", set),
            PoorHash(1, "The value of this NinoDeserializer.DeserializeAsync call",
                "System.Collections.Generic.Dictionary<Key, int>"),
            PoorHash(2, "The value of this NinoDeserializer.DeserializeBoxed call", set)).RunAsync();
    }

    [TestMethod]
    public async Task NINO048_NotInUnity()
    {
        // Mono and IL2CPP hash every field of a struct.
        var test = SetUpAnalyzerTest(HolderOf(PoorKey, new[] { "HashSet<Key>" }) +
                                     "public static class Calls { public static object Read(byte[] data) => " +
                                     "NinoDeserializer.Deserialize<HashSet<Key>>(data); }");
        test.SolutionTransforms.Add((solution, project) => solution.WithProjectParseOptions(project,
            ((CSharpParseOptions)solution.GetProject(project)!.ParseOptions!)
            .WithPreprocessorSymbols("UNITY_5_3_OR_NEWER")));
        await test.RunAsync();
    }

    [TestMethod]
    public async Task NINO048_StructsThatHoldThemselves()
    {
        // The compiler's error, reported while the code is being written: the walk over the fields has to end.
        var test = SetUpAnalyzerTest(HolderOf("""
            public struct Self { public Self A, B; public float C; }
            public struct One { public Two A; public int B; }
            public struct Two { public One A; public byte B; }
            public struct Grows<T> { public Grows<Grows<T>> A, B; }

            """, new[] { "HashSet<Self>", "HashSet<One>", "HashSet<Grows<int>>", "Self", "One[]" }));
        test.CompilerDiagnostics = CompilerDiagnostics.None;
        await test.RunAsync();
    }

    /// <summary>
    /// A key is reported exactly when this runtime's hash code leaves out a byte of it: each shape's fields are changed
    /// byte by byte. .NET 8 leaves out more, which later versions hash: those shapes are marked, and not reported.
    /// </summary>
    [TestMethod]
    public async Task NINO048_KeyHashesAsTheRuntimeDoes()
    {
        if (Type.GetType("Mono.Runtime") != null)
            Assert.Inconclusive("Mono hashes every field of a struct.");
        var shapes = typeof(KeyShapes).GetNestedTypes()
            .Where(t => t.IsValueType && !t.IsEnum && !t.IsGenericTypeDefinition)
            .Select(t => (Name: "KeyShapes." + t.Name, Type: t)).ToList();
        shapes.AddRange(new[]
        {
            ("KeyShapes.Generic<int>", typeof(KeyShapes.Generic<int>)),
            ("KeyShapes.Generic<byte>", typeof(KeyShapes.Generic<byte>)),
            ("KeyShapes.Generic<KeyShapes.Ints>", typeof(KeyShapes.Generic<KeyShapes.Ints>)),
            ("KeyValuePair<int, int>", typeof(KeyValuePair<int, int>)),
            ("KeyValuePair<long, int>", typeof(KeyValuePair<long, int>)),
            ("KeyValuePair<int, string>", typeof(KeyValuePair<int, string>)),
            ("(byte, int)", typeof((byte, int))),
        });
        var expected = new List<DiagnosticResult>();
        for (int i = 0; i < shapes.Count; i++)
        {
            bool poor = KeyShapes.LeavesOutAByte(shapes[i].Type);
            bool onlyOnNet8 = Attribute.IsDefined(shapes[i].Type, typeof(KeyShapes.PoorOnNet8Attribute));
            if (onlyOnNet8)
                Assert.AreEqual(Environment.Version.Major == 8, poor, shapes[i].Name);
            else if (poor)
                expected.Add(new DiagnosticResult("NINO048", DiagnosticSeverity.Warning).WithLocation(i));
        }

        Assert.IsTrue(expected.Count > 10 && expected.Count < shapes.Count - 10, $"{expected.Count} of {shapes.Count}");
        var test = SetUpAnalyzerTest(HolderOf("using Nino.UnitTests;\n", shapes.Select(s => $"HashSet<{s.Name}>")),
            expected.ToArray());
        test.TestState.AdditionalReferences.Add(MetadataReference.CreateFromFile(typeof(KeyShapes).Assembly.Location));
        await test.RunAsync();
    }
}
