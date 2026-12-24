using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;
using Nino.Core.CompilerServices;
using Nino.Core.Internal;

#nullable disable
namespace Nino.UnitTests;

[NinoType(format: NinoFormat.VersionTolerant)]
public class PrefetchItem
{
    public int Id;
    public string Name;
    public List<int> Values;
    public long Value;
}

[NinoType(format: NinoFormat.VersionTolerant)]
public class PrefetchHolder
{
    public PrefetchItem[] Items;
    public List<PrefetchItem> List;
}

[NinoType(format: NinoFormat.VersionTolerant)]
public abstract class PrefetchShape
{
    public string Tag;
}

[NinoType(format: NinoFormat.VersionTolerant)]
public sealed class PrefetchCircle : PrefetchShape
{
    public float Radius;
}

[NinoType(format: NinoFormat.VersionTolerant)]
public sealed class PrefetchSquare : PrefetchShape
{
    public int Side;
}

/// <summary>
/// Long top-level arrays and lists of objects not in allocation order are written, and read into their existing
/// objects, in runs that prefetch (NinoPrefetch; x64 and Arm64 on .NET 8+, Arm64 on netstandard2.1):
/// the lengths here are past this machine's threshold, so the runs are taken whatever its cache, and must give the
/// bytes and objects of the ordinary loop, null slots and partial last runs included. Also: the allocation-order
/// sample, the cache size the threshold is scaled to, and which formatters and calls the generator makes prefetch
/// The old project property is accepted without changing the generated code.
/// </summary>
[TestClass]
public class PrefetchTests
{
    /// <summary>
    /// Whether PrefetchItem's collections can prefetch on this runtime.
    /// </summary>
    private static bool Prefetches =>
        NinoKind<NinoGen.Nino_UnitTests_PrefetchItemFormatter>.PrefetchThreshold != int.MaxValue;

    /// <summary>Past the threshold of PrefetchItem's collections, and not a multiple of a run.</summary>
    private static int Long => Threshold + 37;

    private static int Threshold => Prefetches
        ? NinoKind<NinoGen.Nino_UnitTests_PrefetchItemFormatter>.PrefetchThreshold
        : 2000;

    private static PrefetchItem[] Items(int count, int seed, bool shuffled = true)
    {
        var items = new PrefetchItem[count];
        for (int i = 0; i < count; i++)
            items[i] = i % 7 == 3
                ? null
                : new PrefetchItem
                {
                    Id = i, Name = i % 5 == 0 ? null : "item " + i,
                    Values = i % 3 == 0 ? new List<int> { i, -i } : null, Value = i * 7L,
                };
        if (shuffled)
            Shuffle(items, new Random(seed));
        return items;
    }

    // Random.Shuffle is .NET 8+; this assembly also builds for netstandard2.1. No null among the first elements: they
    // decide whether a collection is in allocation order, and a null there turns the runs off.
    private static void Shuffle<T>(T[] values, Random random) where T : class
    {
        for (int i = values.Length - 1; i > 0; i--)
        {
            int j = random.Next(i + 1);
            (values[i], values[j]) = (values[j], values[i]);
        }

        for (int i = 0, from = 17; i < Math.Min(values.Length, 17); i++)
        {
            while (values[i] == null && from < values.Length)
            {
                (values[i], values[from]) = (values[from], values[i]);
                from++;
            }
        }
    }

    private static void AreEqual(PrefetchItem[] expected, IList<PrefetchItem> actual)
    {
        Assert.AreEqual(expected.Length, actual.Count);
        for (int i = 0; i < expected.Length; i++)
        {
            if (expected[i] == null)
            {
                Assert.IsNull(actual[i], $"[{i}]");
                continue;
            }

            Assert.AreEqual(expected[i].Id, actual[i].Id, $"[{i}]");
            Assert.AreEqual(expected[i].Name, actual[i].Name, $"[{i}]");
            CollectionAssert.AreEqual(expected[i].Values, actual[i].Values, $"[{i}]");
            Assert.AreEqual(expected[i].Value, actual[i].Value, $"[{i}]");
        }
    }

    /// <summary>The bytes the ordinary loop writes: each element on its own, after the length.</summary>
    private static byte[] OneByOne(PrefetchItem[] items)
    {
        var bytes = new List<byte>(BitConverter.GetBytes(items.Length));
        foreach (var item in items)
            bytes.AddRange(NinoSerializer.Serialize(item));
        return bytes.ToArray();
    }

    [TestMethod]
    public void TheFirstObjectsDecide()
    {
        object[] ordered = Enumerable.Range(0, 64).Select(i => (object)new PrefetchItem { Id = i }).ToArray();
        Assert.IsFalse(NinoPrefetch.Scattered(ref ordered[0]), "allocation order");
        object[] scattered = (object[])ordered.Clone();
        Shuffle(scattered, new Random(5));
        Assert.IsTrue(NinoPrefetch.Scattered(ref scattered[0]), "shuffled");
        object[] reversed = ordered.Reverse().ToArray();
        Assert.IsTrue(NinoPrefetch.Scattered(ref reversed[0]), "reversed");
        scattered[3] = null;
        Assert.IsFalse(NinoPrefetch.Scattered(ref scattered[0]), "a null slot");
    }

    [TestMethod]
    public void LongArraysAndListsRoundTrip()
    {
        foreach (int count in new[] { 0, 1, 16, 17, 1023, 1024, 5000, Long, Long + 15 })
        {
            foreach (bool shuffled in new[] { true, false })
            {
                var items = Items(count, count, shuffled);
                if (count >= 1024)
                {
                    // What decides that the runs are taken (with the length, past the threshold for Long).
                    object[] first = items.Take(17).ToArray<object>();
                    Assert.AreEqual(shuffled, NinoPrefetch.Scattered(ref first[0]), $"{count}, shuffled: {shuffled}");
                }

                Assert.AreEqual(Prefetches && shuffled && count > Threshold,
                    NinoPrefetch.Takes<PrefetchItem, NinoGen.Nino_UnitTests_PrefetchItemFormatter>(items),
                    $"{count}, shuffled: {shuffled}");

                byte[] bytes = NinoSerializer.Serialize(items);
                CollectionAssert.AreEqual(OneByOne(items), bytes, $"PrefetchItem[{count}]");
                AreEqual(items, NinoDeserializer.Deserialize<PrefetchItem[]>(bytes));
                var list = items.ToList();
                byte[] listBytes = NinoSerializer.Serialize(list);
                CollectionAssert.AreEqual(bytes, listBytes, $"List<PrefetchItem> x {count}");
                AreEqual(items, NinoDeserializer.Deserialize<List<PrefetchItem>>(listBytes));
            }
        }
    }

    [TestMethod]
    public void LongArraysAreReadIntoTheirObjects()
    {
        int count = Long;
        var items = Items(count, 1);
        byte[] bytes = NinoSerializer.Serialize(items);
        var target = Items(count, 2);
        var before = (PrefetchItem[])target.Clone();
        NinoDeserializer.Deserialize(bytes, ref target);
        AreEqual(items, target);
        int reused = 0;
        for (int i = 0; i < count; i++)
        {
            if (before[i] != null && items[i] != null)
            {
                Assert.AreSame(before[i], target[i], $"[{i}]");
                reused++;
            }
        }

        Assert.IsTrue(reused > count / 2);

        // A list of as many: its objects reused too; of another count, read as it is otherwise.
        var list = Items(count, 3).ToList();
        var objects = list.ToArray();
        NinoDeserializer.Deserialize(bytes, ref list);
        AreEqual(items, list);
        Assert.IsTrue(Enumerable.Range(0, count).Count(i => objects[i] != null && ReferenceEquals(objects[i], list[i])) >
                      count / 2);
        var shorter = Items(count - 1, 4).ToList();
        NinoDeserializer.Deserialize(bytes, ref shorter);
        AreEqual(items, shorter);
        var longer = Items(count + 1, 5);
        NinoDeserializer.Deserialize(bytes, ref longer);
        AreEqual(items, longer);
    }

    [TestMethod]
    public void NestedCollectionsAreWrittenAsTopLevelOnes()
    {
        // A member holding a long collection: the ordinary loop (only top-level calls prefetch), the same bytes.
        var items = Items(Long, 6);
        var holder = new PrefetchHolder { Items = items, List = items.ToList() };
        byte[] bytes = NinoSerializer.Serialize(holder);
        byte[] top = NinoSerializer.Serialize(items);
        CollectionAssert.AreEqual(top, bytes.Skip(bytes.Length - 2 * top.Length).Take(top.Length).ToArray());
        CollectionAssert.AreEqual(top, bytes.Skip(bytes.Length - top.Length).ToArray());
        var back = NinoDeserializer.Deserialize<PrefetchHolder>(bytes);
        AreEqual(items, back.Items);
        AreEqual(items, back.List);
    }

    [TestMethod]
    public void LongPolymorphicArraysRoundTrip()
    {
        int count = (Prefetches ? NinoKind<NinoGen.Nino_UnitTests_PrefetchShapeFormatter>.PrefetchThreshold : 2000) + 21;
        var shapes = new PrefetchShape[count];
        for (int i = 0; i < count; i++)
            shapes[i] = (i % 11) switch
            {
                < 6 => new PrefetchCircle { Tag = "c" + i, Radius = i },
                _ => new PrefetchSquare { Tag = i % 2 == 0 ? null : "s" + i, Side = -i },
            };
        Shuffle(shapes, new Random(3));
        // Keep the sample non-null so the prefetch gate can take the generated run.
        shapes[17] = null;
        var bytes = NinoSerializer.Serialize(shapes);
        CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(new LinkedList<PrefetchShape>(shapes)));
        var back = NinoDeserializer.Deserialize<PrefetchShape[]>(bytes);
        var refill = (PrefetchShape[])shapes.Clone();
        NinoDeserializer.Deserialize(bytes, ref refill);
        for (int i = 0; i < count; i++)
        {
            Assert.AreSame(shapes[i], refill[i]);
            Assert.AreEqual(shapes[i]?.GetType(), back[i]?.GetType(), $"[{i}]");
            Assert.AreEqual(shapes[i]?.Tag, back[i]?.Tag, $"[{i}]");
            if (shapes[i] is PrefetchCircle c)
                Assert.AreEqual(c.Radius, ((PrefetchCircle)back[i]).Radius);
            else if (shapes[i] is PrefetchSquare s)
                Assert.AreEqual(s.Side, ((PrefetchSquare)back[i]).Side);
        }
    }

    [TestMethod]
    public void CacheProbeReadsMobileSizesAndFallsBackQuietly()
    {
        string root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            Assert.AreEqual(32L << 20, NinoPrefetch.LastLevelCache(root));
            string index = System.IO.Directory.CreateDirectory(System.IO.Path.Combine(root, "index0")).FullName;
            System.IO.File.WriteAllText(System.IO.Path.Combine(index, "level"), "1\n");
            System.IO.File.WriteAllText(System.IO.Path.Combine(index, "size"), "64K\n");
            string last = System.IO.Directory.CreateDirectory(System.IO.Path.Combine(root, "index2")).FullName;
            System.IO.File.WriteAllText(System.IO.Path.Combine(last, "level"), "3\n");
            System.IO.File.WriteAllText(System.IO.Path.Combine(last, "size"), "2M\n");
            Assert.AreEqual(2L << 20, NinoPrefetch.LastLevelCache(root));
            System.IO.File.WriteAllText(System.IO.Path.Combine(last, "size"), "unavailable");
            Assert.AreEqual(64L << 10, NinoPrefetch.LastLevelCache(root));
            Assert.AreEqual(32L << 20, NinoPrefetch.LastLevelCache(System.IO.Path.Combine(last, "size")));
        }
        finally
        {
            if (System.IO.Directory.Exists(root))
                System.IO.Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public void TheCacheIsTheLastLevel()
    {
        long bytes = NinoPrefetch.CacheBytes;
        Assert.IsTrue(bytes >= 1 << 20, bytes.ToString());
        const string sys = "/sys/devices/system/cpu/cpu0/cache";
        if (!System.IO.Directory.Exists(sys))
            return;
        // The largest size of the highest level, as /sys lists them ("32768K").
        var caches = System.IO.Directory.GetDirectories(sys, "index*")
            .Where(d => System.IO.File.Exists(d + "/level") && System.IO.File.Exists(d + "/size"))
            .Select(d => (Level: int.Parse(System.IO.File.ReadAllText(d + "/level").Trim()),
                Size: System.IO.File.ReadAllText(d + "/size").Trim()))
            .ToList();
        if (caches.Count == 0)
            return;
        int top = caches.Max(c => c.Level);
        long expected = caches.Where(c => c.Level == top).Max(c =>
            c.Size.EndsWith("K") ? long.Parse(c.Size[..^1]) << 10 :
            c.Size.EndsWith("M") ? long.Parse(c.Size[..^1]) << 20 : long.Parse(c.Size));
        Assert.AreEqual(expected, bytes);
    }

    [TestMethod]
    public void TopLevelCallsUseOrdinaryInterceptors()
    {
        // The ordinary entry points must stay independent of the run's prefetch decision.
        var assembly = typeof(PrefetchTests).Assembly;
        var interceptors = assembly.GetTypes().FirstOrDefault(t => t.Name.EndsWith("NinoInterceptors"));
        if (interceptors == null)
            return; // built with -p:NinoRegularCalls=true
        var called = new HashSet<(string, Type)>();
        foreach (var method in interceptors.GetMethods(System.Reflection.BindingFlags.Public |
                                                       System.Reflection.BindingFlags.NonPublic |
                                                       System.Reflection.BindingFlags.Static))
        {
            var il = method.GetMethodBody()?.GetILAsByteArray();
            for (int i = 0; il != null && i + 4 < il.Length; i++)
            {
                // call <MethodSpec token>: a generic method's instantiation
                if (il[i] != 0x28 || il[i + 4] != 0x2B)
                    continue;
                try
                {
                    if (method.Module.ResolveMethod(BitConverter.ToInt32(il, i + 1)) is System.Reflection.MethodInfo
                        {
                            IsGenericMethod: true, DeclaringType.Name: "NinoDirect",
                        } target)
                        called.Add((target.Name, Value(target)));
                }
                catch (ArgumentException)
                {
                    // not an instruction boundary
                }
            }
        }

        string all = string.Join(", ", called.Select(c => c.Item1 + "(" + c.Item2.Name + ")"));
        Assert.IsFalse(called.Any(c => c.Item1.EndsWith("Prefetched")), all);
        Assert.IsTrue(called.Contains(("Serialize", typeof(PrefetchItem[]))), all);
        Assert.IsTrue(called.Contains(("Serialize", typeof(List<PrefetchItem>))), all);
        Assert.IsTrue(called.Contains(("Deserialize", typeof(PrefetchItem[]))), all);
        Assert.IsTrue(called.Contains(("Deserialize", typeof(List<PrefetchItem>))), all);
    }

    /// <summary>The collection a NinoDirect method writes or reads: its value parameter, or what it returns.</summary>
    private static Type Value(System.Reflection.MethodInfo method)
    {
        var parameters = method.GetParameters();
        var type = method.Name.StartsWith("Serialize") ? parameters[0].ParameterType
            : method.ReturnType != typeof(void) ? method.ReturnType
            : parameters[parameters.Length - 1].ParameterType;
        return type.IsByRef ? type.GetElementType() : type;
    }

    /// <summary>The build properties the generator reads, as MSBuild hands them over (CompilerVisibleProperty).</summary>
    private sealed class BuildProperties : AnalyzerConfigOptionsProvider
    {
        private sealed class Options : AnalyzerConfigOptions
        {
            private readonly Dictionary<string, string> _values;
            public Options(Dictionary<string, string> values) => _values = values;
            public override bool TryGetValue(string key, out string value) => _values.TryGetValue(key, out value);
        }

        private static readonly AnalyzerConfigOptions None = new Options(new Dictionary<string, string>());
        public BuildProperties(Dictionary<string, string> values) => GlobalOptions = new Options(values);
        public override AnalyzerConfigOptions GlobalOptions { get; }
        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => None;
        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => None;
    }

    [TestMethod]
    public void OnlyNonGenericClassesOfVaryingSizePrefetch()
    {
        const string source = """
            using System.Collections.Generic;
            using Nino.Core;
            namespace Pf {
            [NinoType] public class Item { public int Id; public string Name; public List<int> Values { get; set; } public long Value; }
            [NinoType] public class Computed { public string Name { get => _name; set => _name = value; } private string _name; public List<int> Other; }
            [NinoType] public class Virtual { public virtual string Name { get; set; } public List<int> Other; }
            [NinoType] public class Plain { public int A; public List<int> B; }
            [NinoType(format: NinoFormat.VersionTolerant)] public sealed class Scalar { public int A; public long B; }
            [NinoType] public sealed class Fixed { public int A; public long B; }
            [NinoType] public struct Value { public int A; public string S; }
            [NinoType] public class Box<T> { public T Item; }
            [NinoType] public abstract class RawBase { public int Id; }
            [NinoType] public sealed class RawA : RawBase { public int A; }
            [NinoType] public sealed class RawB : RawBase { public long B; }
            [NinoType] public abstract class MixedBase { public int Id; }
            [NinoType] public sealed class MixedA : MixedBase { public int A; }
            [NinoType] public sealed class MixedB : MixedBase { public string B; }
            }
            """;
        var compilation = TestCompilation.Create("Pf" + Guid.NewGuid().ToString("N"),
            new[] { CSharpSyntaxTree.ParseText(source, TestCompilation.Parse) });
        IEnumerable<GeneratedSourceResult> Run(string property)
        {
            var properties = new Dictionary<string, string>();
            if (property != null)
                properties["build_property.NinoPrefetchLargeCollections"] = property;
            GeneratorDriver driver = CSharpGeneratorDriver.Create(
                new[] { new Generator.Generation.NinoGenerator().AsSourceGenerator() },
                optionsProvider: new BuildProperties(properties));
            return driver.RunGenerators(compilation).GetRunResult().Results[0].GeneratedSources;
        }

        var sources = Run("true");
        foreach (string off in new[] { null, "false" })
            CollectionAssert.AreEqual(sources.Select(s => s.SourceText.ToString()).ToArray(),
                Run(off).Select(s => s.SourceText.ToString()).ToArray(), off ?? "unset");
        string Output(string type) =>
            sources.Single(s => s.HintName == $"NinoGen.Pf_{type}Formatter.g.cs").SourceText.ToString()
                .Replace("__CS.", "global::Nino.Core.CompilerServices.");

        string dispatch = sources.Single(s => s.HintName == "NinoGen.Dispatch.g.cs").SourceText.ToString();
        Assert.IsFalse(dispatch.Contains("NinoPrefetched.TryWrite<global::Pf.RawBase,"));
        bool canPrefetch = typeof(NinoPrefetched).GetMethods()
            .Any(m => m.Name == "TryWriteRow" && m.GetParameters().Length == 4);
        Assert.AreEqual(canPrefetch, dispatch.Contains("NinoPrefetched.TryWrite<global::Pf.MixedBase,"));
        Assert.AreEqual(canPrefetch, dispatch.Contains("NinoPrefetched.TryWriteRow<global::Pf.MixedBase,"));
        int mixed = dispatch.IndexOf("partial struct Pf_MixedBaseFormatter", StringComparison.Ordinal);
        int entries = dispatch.IndexOf("private static void __WriteEntries", mixed, StringComparison.Ordinal);
        string run = dispatch.Substring(mixed, entries - mixed);
        StringAssert.Contains(run, "[__MI(__IL.Inline)]\n    void __C.INinoFormatter.WriteRun");
        Assert.IsFalse(dispatch.Contains("NinoPrefetched.TryWriteRow<global::Pf.RawBase,"));
        StringAssert.Contains(dispatch, "public bool HasRawPair => true;");

        // Two reference members at most, fields and auto-properties only, read directly.
        string item = Output("Item");
        // 16 (header) + 4 + 8 + two references of 8 + 64: 172 bytes.
        StringAssert.Contains(item, "public int PrefetchBytes => 172;");
        StringAssert.Contains(item, "public bool HasMemberPrefetch => true;");
        StringAssert.Contains(item,
            "return global::Nino.Core.CompilerServices.NinoPrefetched.At(v.Name) + global::Nino.Core.CompilerServices.NinoPrefetched.At(v.Values);");
        // One member: the element's prefetch in one expression (Nino.Core's loop calls it per element).
        string computed = Output("Computed");
        string prefetch = computed.Split('\n').Single(l => l.Contains("public int PrefetchMembers(object value)"));
        StringAssert.Contains(prefetch,
            "=> global::Nino.Core.CompilerServices.NinoPrefetched.At(global::System.Runtime.CompilerServices.Unsafe.As<__T>(value).Other);");
        Assert.IsFalse(prefetch.Contains(".Name"), "a property with a body of its own");
        string virtualPrefetch = Output("Virtual").Split('\n')
            .Single(l => l.Contains("NinoPrefetched.At"));
        StringAssert.Contains(virtualPrefetch, ".Other");
        Assert.IsFalse(virtualPrefetch.Contains(".Name"), "a getter that can dispatch to an override");

        string scalar = Output("Scalar");
        // No member to prefetch: the objects alone (INinoFormatter.HasMemberPrefetch keeps its default).
        StringAssert.Contains(scalar, "public int PrefetchBytes =>");
        Assert.IsFalse(scalar.Contains("PrefetchMembers"));
        Assert.IsFalse(scalar.Contains("HasMemberPrefetch"));

        foreach (string type in new[] { "Fixed", "Value", "Box_1" })
            Assert.IsFalse(Output(type).Contains("PrefetchBytes"), type);
    }
}
