using System.Threading.Tasks;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Testing;
using Microsoft.CodeAnalysis.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Verify = Microsoft.CodeAnalysis.CSharp.Testing.CSharpAnalyzerVerifier<
    Nino.Generator.Analysis.NinoAnalyzer,
    Microsoft.CodeAnalysis.Testing.DefaultVerifier>;

namespace Nino.UnitTests;

// Inline arrays and fixed-size buffers whose elements Nino cannot write (NINO047), and buffers as members (NINO002, NINO028).
public partial class AnalyzerTests
{
    [TestMethod]
    public async Task NINO047_InlineArraysOfOneMember()
    {
        // Member by member, an inline array is its one field, the first element: a managed one, a type parameter (which a
        // [NinoType] never writes raw), a format with a header per member. One whose field is no member says it alone,
        // without NINO023. Written whole: a raw one, one of a single element, and any without [NinoType].
        var code = """
            using System.Collections.Generic;
            using System.Runtime.CompilerServices;
            using Nino.Core;

            [NinoType, InlineArray(3)]
            public struct {|#0:Strings|} { public string Item; }

            [NinoType, InlineArray(3)]
            public struct {|#1:Generic|}<T> where T : unmanaged { public T Item; }

            [NinoType(format: NinoFormat.VersionTolerant), InlineArray(3)]
            public struct {|#2:Tolerant|} { public int Item; }

            [NinoType, InlineArray(3)]
            public struct {|#3:Hidden|} { private int _item; }

            [NinoType, InlineArray(3)]
            public struct Raw { public int Item; }

            [NinoType, InlineArray(1)]
            public struct One { public string Item; }

            [InlineArray(3)]
            public struct Plain { private int _item; }

            [NinoType]
            public class Holder
            {
                public Raw A;
                public One B;
                public Plain?[] C;
                public Dictionary<Plain, Raw> D;
            }
            """;

        const string firstOnly = "it is an inline array, and only its first element would be written; " +
                                 "remove [NinoType]: Nino writes an inline array of unmanaged values without it, every element";
        await SetUpAnalyzerTest(code,
            Verify.Diagnostic("NINO047").WithLocation(0).WithArguments("NinoType 'Strings'", firstOnly),
            Verify.Diagnostic("NINO047").WithLocation(1).WithArguments("NinoType 'Generic<T>'", firstOnly),
            Verify.Diagnostic("NINO047").WithLocation(2).WithArguments("NinoType 'Tolerant'", firstOnly),
            Verify.Diagnostic("NINO047").WithLocation(3).WithArguments("NinoType 'Hidden'", firstOnly)).RunAsync();
    }

    [TestMethod]
    public async Task NINO047_MembersOfManagedInlineArrays()
    {
        // Wherever a member would write one: alone, as an element, as a type argument a [NinoType] writes, in an open
        // generic. Not one of unmanaged values, one with a formatter of the user's, or an ignored member; and no
        // NINO007 or NINO023 beside it.
        var code = """
            using System.Collections.Generic;
            using System.Runtime.CompilerServices;
            using Nino.Core;

            [assembly: NinoFormatter(typeof(DeclaredFormatter))]

            [InlineArray(3)] public struct Three<T> { private T _item; }
            [InlineArray(3)] public struct Declared { private string _item; }

            public struct DeclaredFormatter : INinoFormatter<Declared>
            {
                public void Serialize(Declared value, ref Writer writer) { }
                public void Deserialize(ref Reader reader, ref Declared value) { }
            }

            [NinoType] public class Box<T> { public T Value; }

            [NinoType]
            public class Holder
            {
                public Three<string> {|#0:Alone|};
                public List<Three<string>> {|#1:InList|};
                public Three<string>[] {|#2:InArray|} { get; set; }
                public Box<Three<string>> {|#3:InBox|};
                public Three<Three<string>> {|#4:Nested|};
                public Three<int> Fine;
                public Dictionary<int, Three<int>?> FineMap;
                public Declared Written;
                public List<Declared> WrittenList;
                [NinoIgnore] public Three<string> Ignored;
            }

            [NinoType] public struct Only { public Three<string> {|#5:Item|}; }

            [NinoType] public class Open<T> { public Three<T> {|#6:Items|}; }

            [NinoType] public class OpenUnmanaged<T> where T : unmanaged { public Three<T> Items; }
            """;

        static DiagnosticResult Nino047(int location, string member, string type, string array) =>
            Verify.Diagnostic("NINO047").WithLocation(location).WithArguments($"Member '{member}' of NinoType '{type}'",
                $"'{array}' is an inline array, and Nino writes only those of unmanaged values; use an array, or declare a formatter for it");

        await SetUpAnalyzerTest(code,
            Nino047(0, "Alone", "Holder", "Three<string>"),
            Nino047(1, "InList", "Holder", "Three<string>"),
            Nino047(2, "InArray", "Holder", "Three<string>"),
            Nino047(3, "InBox", "Holder", "Three<string>"),
            Nino047(4, "Nested", "Holder", "Three<Three<string>>"),
            Nino047(5, "Item", "Only", "Three<string>"),
            Nino047(6, "Items", "Open<T>", "Three<T>")).RunAsync();
    }

    [TestMethod]
    public async Task NINO047_TopLevelCalls()
    {
        // IsSupported only asks (it answers false), and what a type parameter stands for is known at run time. Another
        // attribute of the struct may take an array.
        var code = """
            using System.Collections.Generic;
            using System.Runtime.CompilerServices;
            using Nino.Core;

            [assembly: NinoFormatter(typeof(DeclaredFormatter))]

            public sealed class MarksAttribute : System.Attribute { public MarksAttribute(params int[] marks) { } }

            [Marks(1, 2), InlineArray(3)] public struct Three<T> { private T _item; }
            [InlineArray(3)] public struct Declared { private string _item; }

            public struct DeclaredFormatter : INinoFormatter<Declared>
            {
                public void Serialize(Declared value, ref Writer writer) { }
                public void Deserialize(ref Reader reader, ref Declared value) { }
            }

            public static class Calls
            {
                public static byte[] Write(Three<string> value) => {|#0:NinoSerializer.Serialize(value)|};
                public static Three<string> Read(byte[] data) => {|#1:NinoDeserializer.Deserialize<Three<string>>(data)|};
                public static byte[] WriteList(List<Three<string>> value) => {|#2:NinoSerializer.Serialize(value)|};
                public static byte[] WriteInts(Three<int> value) => NinoSerializer.Serialize(value);
                public static byte[] WriteDeclared(List<Declared> value) => NinoSerializer.Serialize(value);
                public static byte[] WriteAny<T>(Three<T> value) => NinoSerializer.Serialize(value);
                public static bool Ask() => NinoSerializer.IsSupported(typeof(Three<string>));
            }
            """;

        static DiagnosticResult Nino047(int location, string call) =>
            Verify.Diagnostic("NINO047").WithLocation(location).WithArguments($"The value of this {call} call",
                "'Three<string>' is an inline array, and Nino writes only those of unmanaged values; use an array, or declare a formatter for it");

        await SetUpAnalyzerTest(code,
            Nino047(0, "NinoSerializer.Serialize"),
            Nino047(1, "NinoDeserializer.Deserialize"),
            Nino047(2, "NinoSerializer.Serialize")).RunAsync();
    }

    [TestMethod]
    public async Task NINO047_FixedSizeBuffers()
    {
        // A member formatter cannot name a buffer's type, and a layout repeats a value over 1 MiB at most. In a struct
        // written raw and in one written member by member; not for an ignored buffer.
        var code = """
            using Nino.Core;

            public struct IntFormatter : INinoFormatter<int>
            {
                public void Serialize(int value, ref Writer writer) { }
                public void Deserialize(ref Reader reader, ref int value) { }
            }

            [NinoType]
            public unsafe struct Raw
            {
                [NinoMemberFormatter(typeof(IntFormatter))] public fixed int {|#0:Formatted|}[3];
                public fixed byte {|#1:TooLong|}[(1 << 20) + 1];
                public fixed long Longest[1 << 17];
            }

            [NinoType]
            public unsafe struct WithText
            {
                public string Text;
                public fixed long {|#2:TooLong|}[(1 << 17) + 1];
                public fixed byte Longest[1 << 20];
                [NinoIgnore] public fixed byte Ignored[(1 << 20) + 1];
            }
            """;

        const string tooLong = "a fixed-size buffer over 1 MiB is too long for the layout of a type; use an array";
        await SetUpAnalyzerTest(code,
            Verify.Diagnostic("NINO047").WithLocation(0).WithArguments("Member 'Formatted' of NinoType 'Raw'",
                "[NinoMemberFormatter] 'IntFormatter' cannot name the type of a fixed-size buffer; remove it, and Nino writes every element"),
            Verify.Diagnostic("NINO047").WithLocation(1).WithArguments("Member 'TooLong' of NinoType 'Raw'", tooLong),
            Verify.Diagnostic("NINO047").WithLocation(2).WithArguments("Member 'TooLong' of NinoType 'WithText'", tooLong)).RunAsync();
    }

    [TestMethod]
    public async Task NINO002_NonPublicBuffersNeedPartial()
    {
        // [UnsafeAccessor], which spares .NET 8 the partial type, cannot name a buffer's type: it stays the accessor inside
        // the type. A struct written raw is copied whole and needs neither. [NinoMember] on a buffer is not NINO028.
        var code = """
            using Nino.Core;

            [NinoType(includeNonPublicMembers: true)]
            public unsafe struct {|#0:Buffer|} { private fixed int _values[3]; public string Name; }

            [NinoType(includeNonPublicMembers: true)]
            public struct Field { private int _value; public string Name; }

            [NinoType(includeNonPublicMembers: true)]
            public unsafe struct Raw { private fixed int _values[3]; }

            [NinoType(autoCollect: false)]
            public unsafe struct OptedIn { [NinoMember(0)] public fixed int Values[3]; public string Name; }
            """;

        var test = SetUpAnalyzerTest(code, Verify.Diagnostic("NINO002").WithLocation(0).WithArguments("Buffer"));
        test.SolutionTransforms.Add((solution, project) => solution.WithProjectParseOptions(project,
            ((CSharpParseOptions)solution.GetProject(project)!.ParseOptions!)
            .WithPreprocessorSymbols("NET8_0_OR_GREATER")));
        await test.RunAsync();
    }
}
