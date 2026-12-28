using System;
using System.Buffers;
using System.IO;
using System.Linq;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;

namespace Nino.UnitTests;

[NinoType]
public sealed class InputNote
{
    public int Id;
    public string Text;
}

// Unmanaged, not raw: an array of it has a read of its own from a span.
[NinoType]
public struct InputSpot
{
    public (int, short) At;
    public bool On;
}

/// <summary>
/// The formatter of a sealed class that nests nothing writes and reads a whole payload itself (INinoTopFormatter), which
/// the top-level calls and their interceptors use: no depth check, and a small positional body is inlined into the
/// caller. The fixtures compare its bytes and reads with those of the calls that are given a writer or a reader,
/// including flat version-tolerant and keyed bodies, and a collection's with those of its elements alone.
/// </summary>
[TestClass]
public class TopLevelInlineTests
{
    private const string Source = @"
using System;
using System.Collections.Generic;
using System.Linq;
using Nino.Core;
using Nino.Core.CompilerServices;
namespace Top
{
    [NinoType] public sealed class Ints { public int Id; public int[] A; }
    [NinoType] public sealed class Text { public string A; [NinoUtf8] public string B; }
    [NinoType] public sealed class Dates { public List<DateTime> A; }
    [NinoType] public sealed class Map { public Dictionary<int, string> A; }
    [NinoType] public sealed class Raw { public int Id; public bool On; public long Stamp; public Guid Key; }
    [NinoType] public struct Pair { public int Id; public string Name; }
    [NinoType] public sealed class Big { public string A, B, C; }
    [NinoType] public struct Wide { public string A, B, C; }
    [NinoType] public struct Holder { public int Id; public Text T; }
    [NinoType] public struct Managed { public int Id; public string Name; public double Score; }
    [NinoType] public sealed class ManagedHolder { public Managed Value; public Managed? Optional; public string Label; }
    [NinoType] public sealed class WideHolder { public Wide? Optional; }
    [NinoType] public struct Recursive { public Recursive[] Children; }
    [NinoType] public sealed class Nullables { public int? A; public long? B; public Guid? C; public decimal? D; public string E; }
    [NinoType(format: NinoFormat.VersionTolerant)]
    public sealed class Tolerant { public int Id; [NinoUtf8] public string Text { get; set; } }
    [NinoType(format: NinoFormat.VersionTolerant)]
    public sealed class TolerantTwin
    {
        [NinoMemberFormatter(typeof(CachedFormatter<int>))] public int Id;
        [NinoUtf8] public string Text;
    }
    [NinoType(format: NinoFormat.Keyed)] public sealed class Keyed { public int Id; public string Text; }
    [NinoType(format: NinoFormat.Keyed)] public sealed class KeyedTwin
    {
        public int Id;
        [NinoMemberFormatter(typeof(CachedFormatter<string>))] public string Text;
    }
    [NinoType(format: NinoFormat.VersionTolerant)]
    public class TolerantBase { public string Text; }
    [NinoType(format: NinoFormat.VersionTolerant)]
    public sealed class TolerantDerived : TolerantBase { public int[] Values; }
    [NinoType(format: NinoFormat.VersionTolerant)]
    public sealed class TolerantNested { public Text Child; }
    [NinoType(format: NinoFormat.VersionTolerant)]
    public sealed class TolerantConstructor
    {
        public readonly int Id;
        [NinoConstructor(nameof(Id))] public TolerantConstructor(int id) => Id = id;
    }
    [NinoType] public sealed class Exact<T> where T : struct { public string Text; }
    [NinoType] public sealed class Shared<T> { public string Text; }
    [NinoType] public sealed class Nested { public Text Child; }
    [NinoType(format: NinoFormat.VersionTolerant)]
    public sealed class CustomGetter
    {
        private string text;
        public string Text { get => text ?? ""fallback""; set => text = value; }
    }

    public static class Api
    {
        static string Hex(byte[] b) => Convert.ToHexString(b);

        // With a writer of the caller's: the formatter's Serialize, which tests the depth.
        static byte[] Written<T, TFormatter>(T value) where TFormatter : struct, INinoFormatter<T>
        {
            var buffer = new NinoArrayBufferWriter(16);
            var writer = new Writer(buffer);
            NinoDirect.Serialize<T, TFormatter>(value, ref writer);
            writer.Flush();
            return buffer.WrittenSpan.ToArray();
        }

        // The formatter's whole-payload calls (what NinoSerializer, NinoDeserializer and the interceptors reach), a null
        // value included: the presence byte alone, written and read without a writer or reader of its own.
        static string Check<T, TFormatter>(T value)
            where T : class where TFormatter : struct, INinoTopFormatter<T>, INinoBodyFormatter<T>
        {
            var expected = Written<T, TFormatter>(value);
            var top = NinoDirect.SerializeTop<T, TFormatter>(value);
            var buffer = new NinoArrayBufferWriter(1);
            buffer.GetSpan(1)[0] = 0xEE; // a byte before the payload, so a null is written after it
            buffer.Advance(1);
            NinoDirect.SerializeTop<T, TFormatter>(value, buffer);
            var appended = buffer.WrittenSpan.Slice(1).ToArray();
            var again = Written<T, TFormatter>(NinoDirect.DeserializeTop<T, TFormatter>(expected));
            var reader = new Reader(expected);
            T held = NinoDirect.Deserialize<T, TFormatter>(ref reader), reused = held;
            NinoDirect.DeserializeTop<T, TFormatter>(expected, ref reused);
            var reread = Written<T, TFormatter>(reused);
            return Hex(top) == Hex(expected) && Hex(appended) == Hex(expected) && Hex(again) == Hex(expected) &&
                   Hex(reread) == Hex(expected) && ReferenceEquals(reused, held)
                ? ""ok""
                : typeof(T).Name + "": "" + Hex(expected) + "" / "" + Hex(top) + "" / "" + Hex(appended) + "" / "" +
                  Hex(again) + "" / "" + Hex(reread);
        }

        // A collection of such values as an intercepted call writes it: the count, then the bytes of each alone; read
        // into a new collection and into one that holds them.
        static string CheckMany<TMany, TManyFormatter, T, TFormatter>(TMany values)
            where TMany : class, ICollection<T> where TManyFormatter : struct, INinoFormatter<TMany>
            where T : class where TFormatter : struct, INinoTopFormatter<T>
        {
            var expected = values == null
                ? new byte[] { 255, 255, 255, 255 }
                : BitConverter.GetBytes(values.Count)
                    .Concat(values.SelectMany(value => NinoDirect.SerializeTop<T, TFormatter>(value))).ToArray();
            var bytes = NinoDirect.Serialize<TMany, TManyFormatter>(values);
            var again = NinoDirect.Serialize<TMany, TManyFormatter>(NinoDirect.Deserialize<TMany, TManyFormatter>(bytes));
            var reused = NinoDirect.Deserialize<TMany, TManyFormatter>(bytes);
            NinoDirect.Deserialize<TMany, TManyFormatter>(bytes, ref reused);
            var reread = NinoDirect.Serialize<TMany, TManyFormatter>(reused);
            return Hex(bytes) == Hex(expected) && Hex(again) == Hex(expected) && Hex(reread) == Hex(expected)
                ? ""ok""
                : typeof(TMany).Name + "": "" + Hex(expected) + "" / "" + Hex(bytes) + "" / "" + Hex(again) + "" / "" + Hex(reread);
        }

        static string CheckArray<T, TFormatter>(T[] values)
            where T : class where TFormatter : struct, INinoTopFormatter<T> =>
            CheckMany<T[], ArrayFormatter<T, TFormatter>, T, TFormatter>(values);

        static string CheckList<T, TFormatter>(List<T> values)
            where T : class where TFormatter : struct, INinoTopFormatter<T> =>
            CheckMany<List<T>, ListFormatter<List<T>, T, TFormatter>, T, TFormatter>(values);

        static string CheckDictionary()
        {
            var values = new Dictionary<int, Map> { [1] = new Map { A = new Dictionary<int, string> { [3] = ""c"" } }, [2] = null };
            var bytes = NinoSerializer.Serialize(values);
            var expected = BitConverter.GetBytes(values.Count).Concat(values.SelectMany(pair =>
                BitConverter.GetBytes(pair.Key).Concat(NinoSerializer.Serialize(pair.Value)))).ToArray();
            var read = NinoDeserializer.Deserialize<Dictionary<int, Map>>(bytes);
            return Hex(bytes) == Hex(expected) && Hex(NinoSerializer.Serialize(read)) == Hex(expected) ? ""ok"" : ""map: "" + Hex(bytes);
        }

        static string Throws(Func<object> read)
        {
            try { read(); return ""no exception""; }
            catch (NinoDataException) { return ""ok""; }
        }

        static string CheckManagedHolder()
        {
            var a = new Managed { Id = 7, Name = ""é"", Score = -0.5 };
            var b = new Managed { Id = -1, Name = ""second"", Score = 1.25 };
            var first = new ManagedHolder { Value = a, Optional = b, Label = ""label"" };
            var second = new ManagedHolder { Value = b };
            byte[] expected = new byte[] { 1 }
                .Concat(NinoSerializer.Serialize(a))
                .Append((byte)1)
                .Concat(NinoSerializer.Serialize(b))
                .Concat(NinoSerializer.Serialize(first.Label))
                .ToArray();
            byte[] bytes = NinoSerializer.Serialize(first);
            var array = NinoDeserializer.Deserialize<ManagedHolder[]>(NinoSerializer.Serialize(new[] { first, second, null }));
            var list = NinoDeserializer.Deserialize<List<ManagedHolder>>(
                NinoSerializer.Serialize(new List<ManagedHolder> { second, first }));
            var single = NinoDeserializer.Deserialize<ManagedHolder>(bytes);
            var reused = first;
            NinoDeserializer.Deserialize(NinoSerializer.Serialize(second), ref reused);
            return Hex(bytes) == Hex(expected) && Matches(single, a, b, ""label"") &&
                Matches(array[0], a, b, ""label"") && Matches(array[1], b, null, null) && array[2] == null &&
                Matches(list[0], b, null, null) && Matches(list[1], a, b, ""label"") &&
                ReferenceEquals(reused, first) && Matches(reused, b, null, null) &&
                Enumerable.Range(0, bytes.Length).All(length =>
                    Throws(() => NinoDeserializer.Deserialize<ManagedHolder>(bytes.AsSpan(0, length))) == ""ok"")
                ? ""ok"" : ""managed holder"";

            static bool Matches(ManagedHolder holder, Managed value, Managed? optional, string label) =>
                holder != null && holder.Value.Equals(value) && Nullable.Equals(holder.Optional, optional) && holder.Label == label;
        }

        static string CheckRecursive()
        {
            var value = new Recursive { Children = new[] { new Recursive { Children = Array.Empty<Recursive>() } } };
            var read = NinoDeserializer.Deserialize<Recursive>(NinoSerializer.Serialize(value));
            if (read.Children.Length != 1 || read.Children[0].Children.Length != 0)
                return ""recursive round trip"";

            // A chain of single-element arrays ending in an empty array exceeds the struct depth limit.
            int levels = NinoSettings.MaxDepth + 1;
            var deep = new byte[levels * sizeof(int)];
            for (int i = 0; i < levels - 1; i++)
                deep[i * sizeof(int)] = 1;
            if (Throws(() => NinoDeserializer.Deserialize<Recursive>(deep)) != ""ok"")
                return ""recursive read depth"";

            for (int i = 0; i < levels; i++)
                value = new Recursive { Children = new[] { value } };
            try { NinoSerializer.Serialize(value); }
            catch (InvalidOperationException e) when (e.GetType() == typeof(InvalidOperationException)) { return ""ok""; }
            return ""recursive write depth"";
        }

        // A struct that is not raw, as a value and as T?: alone, in an array with nulls, and read into an existing
        // array (values kept where the data has them, dropped where it has null).
        static string CheckStruct<T, TFormatter>(T a, T b) where T : struct where TFormatter : struct, INinoFormatter<T>
        {
            byte[] body = NinoDirect.Serialize<T, TFormatter>(a), other = NinoDirect.Serialize<T, TFormatter>(b);
            var one = NinoDirect.Serialize<T?, NullableFormatter<T, TFormatter>>(a);
            var none = NinoDirect.Serialize<T?, NullableFormatter<T, TFormatter>>(null);
            var array = new T?[] { a, null, b };
            var many = NinoDirect.Serialize<T?[], ArrayFormatter<T?, NullableFormatter<T, TFormatter>>>(array);
            var expected = new byte[] { 3, 0, 0, 0, 1 }.Concat(body).Append((byte)0).Append((byte)1).Concat(other).ToArray();
            var read = NinoDirect.Deserialize<T?[], ArrayFormatter<T?, NullableFormatter<T, TFormatter>>>(many);
            var reused = new T?[] { null, b, a };
            NinoDirect.Deserialize<T?[], ArrayFormatter<T?, NullableFormatter<T, TFormatter>>>(many, ref reused);
            T? single = b;
            NinoDirect.Deserialize<T?, NullableFormatter<T, TFormatter>>(one, ref single);
            T? gone = a;
            NinoDirect.Deserialize<T?, NullableFormatter<T, TFormatter>>(none, ref gone);
            return Hex(one) == ""01"" + Hex(body) && Hex(none) == ""00"" && Hex(many) == Hex(expected) &&
                   Hex(NinoDirect.Serialize<T?[], ArrayFormatter<T?, NullableFormatter<T, TFormatter>>>(read)) == Hex(expected) &&
                   Hex(NinoDirect.Serialize<T?[], ArrayFormatter<T?, NullableFormatter<T, TFormatter>>>(reused)) == Hex(expected) &&
                   !reused[1].HasValue && !gone.HasValue &&
                   Hex(NinoDirect.Serialize<T, TFormatter>(single.Value)) == Hex(body)
                ? ""ok""
                : typeof(T).Name + ""?: "" + Hex(one) + "" / "" + Hex(many) + "" / "" + Hex(expected);
        }

        public static string Run()
        {
            var results = new[]
            {
                Check<Ints, NinoGen.Top_IntsFormatter>(new Ints { Id = 7, A = new[] { 1, 2, 3 } }),
                Check<Ints, NinoGen.Top_IntsFormatter>(new Ints { A = new int[0] }),
                Check<Ints, NinoGen.Top_IntsFormatter>(new Ints()),
                Check<Ints, NinoGen.Top_IntsFormatter>(null),
                Check<Text, NinoGen.Top_TextFormatter>(new Text { A = ""héllo"", B = ""wörld 你好"" }),
                Check<Text, NinoGen.Top_TextFormatter>(new Text { A = """", B = null }),
                Check<Text, NinoGen.Top_TextFormatter>(new Text { B = new string('é', 3000) }),
                Check<Dates, NinoGen.Top_DatesFormatter>(new Dates { A = new List<DateTime> { new DateTime(2020, 1, 2) } }),
                Check<Map, NinoGen.Top_MapFormatter>(new Map { A = new Dictionary<int, string> { [1] = ""a"", [2] = null } }),
                Check<Big, NinoGen.Top_BigFormatter>(new Big { A = ""a"", C = ""ç"" }),
                Check<Big, NinoGen.Top_BigFormatter>(null),
                Check<Nullables, NinoGen.Top_NullablesFormatter>(
                    new Nullables { A = 1, C = Guid.Empty, D = 2.5m, E = ""e"" }),
                Check<Nullables, NinoGen.Top_NullablesFormatter>(new Nullables()),
                Check<Nullables, NinoGen.Top_NullablesFormatter>(null),
                Check<Nullables, NinoGen.Top_NullablesFormatter>(new Nullables { B = -3, D = 1m, E = ""é"" }),
                Check<Text, NinoGen.Top_TextFormatter>(null),
                Check<Tolerant, NinoGen.Top_TolerantFormatter>(new Tolerant { Id = 3, Text = ""héllo"" }),
                Check<Keyed, NinoGen.Top_KeyedFormatter>(new Keyed { Id = 4, Text = ""wörld"" }),
                Hex(NinoDirect.Serialize<Tolerant, NinoGen.Top_TolerantFormatter>(new Tolerant { Id = 3, Text = ""héllo"" })) ==
                    Hex(NinoDirect.Serialize<TolerantTwin, NinoGen.Top_TolerantTwinFormatter>(
                        new TolerantTwin { Id = 3, Text = ""héllo"" })) ? ""ok"" : ""tolerant bytes"",
                Hex(NinoDirect.Serialize<Keyed, NinoGen.Top_KeyedFormatter>(new Keyed { Id = 4, Text = ""wörld"" })) ==
                    Hex(NinoDirect.Serialize<KeyedTwin, NinoGen.Top_KeyedTwinFormatter>(
                        new KeyedTwin { Id = 4, Text = ""wörld"" })) ? ""ok"" : ""keyed bytes"",
                Hex(NinoDirect.Serialize<Exact<int>, NinoGen.Top_Exact_1Formatter<int, UnmanagedFormatter<int>>>(
                    new Exact<int> { Text = ""exact"" })) ==
                    Hex(NinoDirect.Serialize<Shared<int>, NinoGen.Top_Shared_1Formatter<int, UnmanagedFormatter<int>>>(
                        new Shared<int> { Text = ""exact"" })) ? ""ok"" : ""generic bytes"",
                Throws(() => default(NinoGen.Top_NullablesFormatter).Read(new byte[] { 2 })),
                Throws(() => default(NinoGen.Top_NullablesFormatter).Read(Array.Empty<byte>())),
                CheckStruct<Pair, NinoGen.Top_PairFormatter>(new Pair { Id = 7, Name = ""é"" }, new Pair { Id = -1 }),
                CheckStruct<Wide, NinoGen.Top_WideFormatter>(new Wide { A = ""a"", C = new string('ç', 300) }, default),
                CheckStruct<Holder, NinoGen.Top_HolderFormatter>(new Holder { Id = 3, T = new Text { A = ""a"" } }, new Holder { Id = 4 }),
                CheckManagedHolder(),
                CheckRecursive(),
                Check<Raw, NinoGen.Top_RawFormatter>(new Raw { Id = 1, On = true, Stamp = -2, Key = new Guid(3, 4, 5, new byte[8]) }),
                Check<Raw, NinoGen.Top_RawFormatter>(null),
                Check<ManagedHolder, NinoGen.Top_ManagedHolderFormatter>(
                    new ManagedHolder { Value = new Managed { Id = 7, Name = ""é"" }, Label = ""label"" }),
                CheckArray<Text, NinoGen.Top_TextFormatter>(new[] { new Text { A = ""a"", B = ""é"" }, null, new Text() }),
                CheckArray<Text, NinoGen.Top_TextFormatter>(null),
                CheckArray<Raw, NinoGen.Top_RawFormatter>(
                    new[] { new Raw { Id = 1, On = true, Stamp = -2, Key = new Guid(3, 4, 5, new byte[8]) }, new Raw { Stamp = 9 } }),
                CheckArray<Raw, NinoGen.Top_RawFormatter>(new[] { null, new Raw { Id = 1, On = true }, null, new Raw { Stamp = 9 } }),
                CheckArray<Raw, NinoGen.Top_RawFormatter>(new Raw[0]),
                CheckArray<Raw, NinoGen.Top_RawFormatter>(null),
                CheckList<Raw, NinoGen.Top_RawFormatter>(new List<Raw> { new Raw { Id = 5 }, null, new Raw { On = true } }),
                CheckList<Ints, NinoGen.Top_IntsFormatter>(
                    Enumerable.Range(0, 50).Select(i => i % 7 == 0 ? null : new Ints { Id = i, A = new[] { i } }).ToList()),
                CheckDictionary(),
            };
            return string.Join(""; "", results.Where(r => r != ""ok""));
        }
    }
}";

    private static Assembly Compile()
    {
        var compilation = TestCompilation.Create("Top", new[] { Source });
        var run = TestCompilation.Generate(compilation);
        var sources = run.GeneratedTrees.ToDictionary(t => Path.GetFileName(t.FilePath), t => t.ToString());
        // Sealed classes only. A small body is inlined into the whole-payload calls (here through WriteHeaded, its
        // window holding the presence byte too; no __WriteBody is called); a flat one with three formatter members
        // (Big) is written out of line, where its writer is created.
        string ints = sources["NinoGen.Top_IntsFormatter.g.cs"];
        StringAssert.Contains(ints, "INinoTopFormatter<__T>");
        StringAssert.Contains(ints, "INinoHeadedBody<__T>");
        StringAssert.Contains(ints, "=> WriteHeaded(value, 0, ref writer);");
        Assert.IsFalse(ints.Contains(" __WriteBody("), ints);
        StringAssert.Contains(ints, "=> __CS.NinoDirect.WriteTop<__T, Top_IntsFormatter>(value, buffer);");
#if NET8_0_OR_GREATER && !NINO_CORE_NETSTANDARD
        StringAssert.Contains(sources["NinoGen.Top_DatesFormatter.g.cs"], "UnmanagedListFormatter<global::System.DateTime>");
#endif
        Assert.IsFalse(ints.Contains("reader.GiveCursor("),
            "A single raw group before a collection read does not need a separate cursor.");
        string big = sources["NinoGen.Top_BigFormatter.g.cs"];
        StringAssert.Contains(big, "INinoTopFormatter<__T>");
        StringAssert.Contains(big, "=> __Flat.WriteTop(value, buffer);");
        StringAssert.Contains(big, "reader.ReadString(");
        Assert.IsFalse(big.Contains("reader.TakeCursor()"), "A positional string body reads on the caller's reader.");
        int spanStart = big.IndexOf("private static void __ReadBodyInline(", StringComparison.Ordinal);
        Assert.IsTrue(spanStart >= 0, big);
        string spanBody = big.Substring(spanStart);
        StringAssert.Contains(spanBody, "reader.ReadString(");
        Assert.IsFalse(spanBody.Contains("reader.GiveCursor("), spanBody);
        Assert.IsFalse(sources["NinoGen.Top_PairFormatter.g.cs"].Contains("INinoTopFormatter"));
        // A struct has none, but a body that opens no class body is a class's: inlined where it is small (Pair, into
        // the loop over its array or its nullable's), else out of line on a local copy of the reader and the writer
        // (Wide), which copies only their cursors (CopyCursorTo). One holding a class (Holder) passes the reader and
        // writer on, and stays as it was.
        string pair = sources["NinoGen.Top_PairFormatter.g.cs"];
        StringAssert.Contains(pair, "public int BodyTraits => 0;");
        StringAssert.Contains(pair, "=> __WriteBodyInline(ref value, ref writer);");
        StringAssert.Contains(pair, "=> __ReadBodyInline(ref reader, ref value);");
        Assert.IsFalse(pair.Contains("NoInline"), pair);
        string wide = sources["NinoGen.Top_WideFormatter.g.cs"];
        StringAssert.Contains(wide, "writer.CopyCursorTo(ref __w);");
        StringAssert.Contains(wide, "reader.CopyCursorTo(ref __r);");
        string holder = sources["NinoGen.Top_HolderFormatter.g.cs"];
        StringAssert.Contains(holder, "public int BodyTraits => 1;");
        Assert.IsFalse(holder.Contains("CopyTo") || holder.Contains("Inline("), holder);
        string managedHolder = sources["NinoGen.Top_ManagedHolderFormatter.g.cs"];
        StringAssert.Contains(managedHolder, "INinoTopFormatter<__T>");
        // Nino.Core's calls hold a class's body that is written out of line, a value's and a whole payload's.
        StringAssert.Contains(managedHolder, "INinoOutlinedBody");
        StringAssert.Contains(managedHolder, "=> __CS.NinoOutlined.Serialize<__T, Top_ManagedHolderFormatter>(value, ref writer);");
        StringAssert.Contains(managedHolder, "=> __CS.NinoOutlined.WriteTop<Top_ManagedHolderFormatter>(value, buffer);");
        Assert.AreEqual(1, managedHolder.Split("public void WriteOutlined(object instance, ").Length - 1, managedHolder);
        // A null value is handled in the inlined Read, the rest out of line.
        StringAssert.Contains(managedHolder, "=> __CS.NinoDirect.ReadsNull(data) ? null : __ReadTop(data);");
        StringAssert.Contains(managedHolder, "private static __T __ReadTop(global::System.ReadOnlySpan<byte> data)");
        // The reads take a local reader too: on the caller's, every member loads the cursor from memory and stores it
        // back, and x64 reads it slower than main did (#587).
        StringAssert.Contains(managedHolder, "reader.CopyCursorTo(ref __r);");
        StringAssert.Contains(managedHolder, "__r.CopyPositionTo(ref reader);");
        // A run keeps its reader's or writer's position in registers over the bodies that use nothing else of it, which
        // the formatter says with INinoCursorBody: not one with kernels of its own (Text), one that hands the reader on
        // (ManagedHolder, Nested) or one of a region (Tolerant).
        foreach (var type in new[] { "Ints", "Dates", "Map" })
            StringAssert.Contains(sources[$"NinoGen.Top_{type}Formatter.g.cs"], "INinoCursorBody", type);
        foreach (var type in new[] { "Text", "Big", "Nullables", "ManagedHolder", "Nested", "Tolerant", "Keyed", "Pair" })
            Assert.IsFalse(sources[$"NinoGen.Top_{type}Formatter.g.cs"].Contains("INinoCursorBody"), type);
        string wideHolder = sources["NinoGen.Top_WideHolderFormatter.g.cs"];
        StringAssert.Contains(wideHolder, "INinoTopFormatter<__T>");
        Assert.IsFalse(wideHolder.Contains("CopyCursorTo") || wideHolder.Contains("BodyInline"), wideHolder);
        string recursive = sources["NinoGen.Top_RecursiveFormatter.g.cs"];
        StringAssert.Contains(recursive, "writer.EnterStruct(");
        StringAssert.Contains(recursive, "reader.EnterStruct(");
        // Nullable raw members are written by the flat chain, at a cursor of its own.
        StringAssert.Contains(sources["NinoGen.Top_NullablesFormatter.g.cs"], "=> __Flat.WriteTop(value, buffer);");

        foreach (var type in new[] { "Tolerant", "Keyed", "TolerantBase", "Exact_1" })
        {
            string formatter = sources[$"NinoGen.Top_{type}Formatter.g.cs"];
            StringAssert.Contains(formatter, "=> __Flat.WriteBody(value, ref writer);");
            Assert.IsFalse(formatter.Contains("static void __WriteBody("), type);
        }

        string tolerantBase = sources["NinoGen.Top_TolerantBaseFormatter.g.cs"];
        StringAssert.Contains(tolerantBase, "static void WriteMembers(");
        Assert.IsFalse(tolerantBase.Contains("=> __Flat.WriteInline(value, ref writer);"));
        StringAssert.Contains(sources["NinoGen.Top_TolerantDerivedFormatter.g.cs"],
            "Top_TolerantBaseFormatter.WriteMembers(value, ref writer);");

        // One framed body is read by generated code, each member's read written once: data in another order comes back
        // into the reads in order.
        string keyed = sources["NinoGen.Top_KeyedFormatter.g.cs"];
        StringAssert.Contains(keyed, "var __reader = reader.ReadRegion();");
        StringAssert.Contains(keyed, "goto __keyed;");
        StringAssert.Contains(keyed, "goto __read1;");
        StringAssert.Contains(keyed, "NinoKeyedEntry.ReadLength(ref ");
        Assert.AreEqual(1, keyed.Split("__read1:").Length - 1, keyed);

        foreach (var type in new[] { "Tolerant", "TolerantTwin", "TolerantNested", "TolerantConstructor", "CustomGetter" })
        {
            string formatter = sources[$"NinoGen.Top_{type}Formatter.g.cs"];
            StringAssert.Contains(formatter, "reader.OpenCursorRegion()");
            StringAssert.Contains(formatter, "if (__avail <= 0) goto __commitCursor;");
            StringAssert.Contains(formatter, "reader.CloseCursorRegion(__region,");
        }

        foreach (var type in new[] { "Shared_1", "Nested", "CustomGetter" })
        {
            string formatter = sources[$"NinoGen.Top_{type}Formatter.g.cs"];
            StringAssert.Contains(formatter, "class __Flat");
            Assert.IsFalse(formatter.Contains("=> __Flat.WriteBody(value, ref writer);"), type);
        }

        return TestCompilation.EmitAndLoad(compilation.AddSyntaxTrees(run.GeneratedTrees));
    }

    [TestMethod]
    public void TopFormatterWritesAndReadsTheSameBytes()
    {
        var api = Compile().GetType("Top.Api")!;
        Assert.AreEqual("", api.GetMethod("Run")!.Invoke(null, null));
    }

    [TestMethod]
    public void TopLevelCallsOfThisAssemblyAreIntercepted()
    {
        // The interceptors name their (file-local) [InterceptsLocation] through an alias: the calls of this assembly
        // must still be redirected to them, which shows as calls in the IL.
        var assembly = typeof(TopLevelInlineTests).Assembly;
        var interceptors = assembly.GetTypes().FirstOrDefault(t => t.Name.EndsWith("NinoInterceptors"));
        if (interceptors == null)
            return; // built with -p:NinoRegularCalls=true
        const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static |
                                 BindingFlags.Instance | BindingFlags.DeclaredOnly;
        int calls = 0;
        foreach (var type in assembly.GetTypes())
        {
            foreach (var method in type.GetMethods(all))
            {
                var il = method.GetMethodBody()?.GetILAsByteArray();
                if (il == null)
                    continue;
                for (int i = 0; i + 4 < il.Length; i++)
                {
                    // call <MethodDef token>
                    if (il[i] != 0x28 || il[i + 4] != 0x06)
                        continue;
                    try
                    {
                        if (method.Module.ResolveMethod(BitConverter.ToInt32(il, i + 1))?.DeclaringType == interceptors)
                            calls++;
                    }
                    catch (ArgumentException)
                    {
                        // not an instruction boundary
                    }
                }
            }
        }

        Assert.IsTrue(calls > 100, $"{calls} intercepted calls");
    }

    [TestMethod]
    public void ASpanAndASequenceHaveTheirOwnInterceptors()
    {
        // Reads that differ in their input only: an interceptor that calls what the other's input needs does not compile.
        byte[] bytes = NinoSerializer.Serialize(new InputNote { Id = 7, Text = "héllo" });
        var sequence = new ReadOnlySequence<byte>(bytes);
        InputNote held = new(), reused = held;
        NinoDeserializer.Deserialize(bytes, ref reused);
        CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(reused));
        reused.Text = null;
        NinoDeserializer.Deserialize(sequence, ref reused);
        CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(reused));
        Assert.AreSame(held, reused);
        CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(NinoDeserializer.Deserialize<InputNote>(bytes)));
        CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(NinoDeserializer.Deserialize<InputNote>(sequence)));

        var spots = new[] { new InputSpot { At = (1, 2), On = true }, new InputSpot { At = (-3, 4) } };
        bytes = NinoSerializer.Serialize(spots);
        sequence = new ReadOnlySequence<byte>(bytes);
        CollectionAssert.AreEqual(spots, NinoDeserializer.Deserialize<InputSpot[]>(bytes));
        CollectionAssert.AreEqual(spots, NinoDeserializer.Deserialize<InputSpot[]>(sequence));
    }
}
