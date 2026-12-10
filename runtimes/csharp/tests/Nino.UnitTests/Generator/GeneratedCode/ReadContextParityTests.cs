#if NET8_0_OR_GREATER
using System;
using System.Buffers;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;
using Nino.Core.CompilerServices;
using IntFormatter = Nino.Core.UnmanagedFormatter<int>;

#nullable disable
namespace Nino.UnitTests;

/// <summary>
/// Parity of the generator's <c>FormatterTraits.PreservesReadContext</c> with what the formatters declare and do at run
/// time. A member read through such a formatter is
/// assumed never to register a back reference or defer a body, so the emitted reads skip <c>Reader.EndRegion</c> at
/// the end of a version-tolerant region and keep only the length check of <c>Reader.EndMember</c> in a keyed one.
/// Both hand the region's read context (references, deferred bodies) back to the outer reader: if one of these
/// formatters started creating that state, it would be lost at the end of the region (a back reference that does not
/// resolve, a deferred body never read) and nothing else would notice.
/// <para>
/// The check is at the reader: the read context is rented from a one-slot cache per thread
/// (<c>NinoReadContext.Rent</c>) the first time a reader needs one, so each read starts with a sentinel in that slot
/// and passes when the sentinel is still there afterwards. Every formatter the generator marks, and every composition
/// of them it marks (arrays, collections, memory, segments, sequences, nullables, pairs and tuples over such elements),
/// has a case here, read fresh and into the value it returned; a control case that tracks references proves the probe
/// sees a context being created. A non-generic Nino.Core formatter the generator newly marks fails the test until it has
/// a case; a generic one is checked through the compositions listed (add a case with each new composition).
/// </para>
/// </summary>
[TestClass]
public class ReadContextParityTests
{
    private interface IProbe
    {
        Type Formatter { get; }

        /// <summary>Whether reading the value back (fresh, then into the instance read) created a read context.</summary>
        bool ReadCreatesContext();
    }

    private sealed class Probe<T, TFormatter> : IProbe where TFormatter : struct, INinoFormatter<T>
    {
        private readonly T _value;

        public Probe(T value) => _value = value;

        public Type Formatter => typeof(TFormatter);

        public bool ReadCreatesContext()
        {
            byte[] bytes = NinoDirect.Serialize<T, TFormatter>(_value);
            T value = default;
            bool fresh = Read(bytes, ref value);
            bool reused = Read(bytes, ref value);
            return fresh || reused;
        }

        private static bool Read(byte[] bytes, ref T value)
        {
            // The thread's cached context is now the sentinel: a reader that needs a context takes it.
            var sentinel = NinoReadContext.Rent();
            NinoReadContext.Return(sentinel);
            var reader = new Reader(bytes);
            default(TFormatter).Deserialize(ref reader, ref value);
            Assert.IsTrue(reader.Eof, typeof(TFormatter).Name + " left bytes unread");
            var cached = NinoReadContext.Rent();
            NinoReadContext.Return(cached);
            reader.ReleaseReferences();
            return !ReferenceEquals(sentinel, cached);
        }
    }

    private static IProbe P<T, TFormatter>(T value) where TFormatter : struct, INinoFormatter<T> =>
        new Probe<T, TFormatter>(value);

    /// <summary>The formatters the generator marks <c>PreservesReadContext</c>, each with a value to read.</summary>
    private static IEnumerable<IProbe> Preserving()
    {
        var uris = new[] { new Uri("https://example.com/a?b=1"), null, new Uri("file:///tmp/x") };
        var versions = new[] { new Version(1, 2, 3, 4), null, new Version(5, 6) };
        var strings = new[] { "a", null, "héllo 你好" };

        yield return P<string, StringFormatter>("héllo 你好");
        yield return P<string, Utf8StringFormatter>("héllo 你好");
        yield return P<DateTimeOffset, DateTimeOffsetFormatter>(new DateTimeOffset(2024, 1, 2, 3, 4, 5, TimeSpan.FromHours(8)));
        yield return P<BigInteger, BigIntegerFormatter>(BigInteger.Parse("-123456789012345678901234567890"));
        yield return P<Uri, UriFormatter>(uris[0]);
        yield return P<Uri, UriFormatter>(null);
        yield return P<Version, VersionFormatter>(versions[0]);
        yield return P<StringBuilder, StringBuilderFormatter>(new StringBuilder("héllo"));
        yield return P<CultureInfo, CultureInfoFormatter>(CultureInfo.InvariantCulture);
        yield return P<TimeZoneInfo, TimeZoneInfoFormatter>(TimeZoneInfo.Utc);
        yield return P<BitArray, BitArrayFormatter>(new BitArray(new[] { true, false, true, true }));

        yield return P<int[], UnmanagedArrayFormatter<int>>(new[] { 1, 2, 3 });
        yield return P<List<int>, UnmanagedListFormatter<List<int>, int>>(new List<int> { 1, 2, 3 });
#if NET8_0_OR_GREATER && !NINO_CORE_NETSTANDARD
        yield return P<List<int>, UnmanagedListFormatter<int>>(new List<int> { 1, 2, 3 });
#endif
        yield return P<int?, NullableFormatter<int, UnmanagedFormatter<int>>>(5);
        yield return P<int?, NullableFormatter<int, UnmanagedFormatter<int>>>(null);
        yield return P<DateTimeOffset?, NullableFormatter<DateTimeOffset, DateTimeOffsetFormatter>>(DateTimeOffset.UnixEpoch);
        yield return P<int?[], NullableArrayFormatter<int>>(new int?[] { 1, null, 3 });
        yield return P<List<int?>, NullableListFormatter<List<int?>, int>>(new List<int?> { null, 2 });
#if NET8_0_OR_GREATER && !NINO_CORE_NETSTANDARD
        yield return P<List<int?>, NullableListFormatter<int>>(new List<int?> { null, 2 });
#endif

        yield return P<Uri[], ArrayFormatter<Uri, UriFormatter>>(uris);
        yield return P<string[], ArrayFormatter<string, StringFormatter>>(strings);
        yield return P<Version[][], ArrayFormatter<Version[], ArrayFormatter<Version, VersionFormatter>>>(
            new[] { versions, null, new Version[0] });
        yield return P<Memory<Version>, MemoryFormatter<Version, VersionFormatter>>(versions);
        yield return P<ReadOnlyMemory<string>, ReadOnlyMemoryFormatter<string, StringFormatter>>(strings);
        yield return P<ArraySegment<Uri>, ArraySegmentFormatter<Uri, UriFormatter>>(new ArraySegment<Uri>(uris, 1, 2));
        yield return P<ReadOnlySequence<string>, ReadOnlySequenceFormatter<string, StringFormatter>>(
            new ReadOnlySequence<string>(strings));
        yield return P<List<Uri>, ListFormatter<List<Uri>, Uri, UriFormatter>>(uris.ToList());
#if NET8_0_OR_GREATER && !NINO_CORE_NETSTANDARD
        yield return P<List<Uri>, ListFormatter<Uri, UriFormatter>>(uris.ToList());
#endif
        yield return P<HashSet<string>, HashSetFormatter<HashSet<string>, string, StringFormatter>>(
            new HashSet<string>(strings));
        yield return P<Queue<int>, QueueFormatter<int, UnmanagedFormatter<int>>>(new Queue<int>(new[] { 1, 2, 3 }));
        yield return P<Queue<Uri>, QueueFormatter<Queue<Uri>, Uri, UriFormatter>>(new Queue<Uri>(uris));
        yield return P<Stack<int>, StackFormatter<int, UnmanagedFormatter<int>>>(new Stack<int>(new[] { 1, 2, 3 }));
        yield return P<Stack<Uri>, StackFormatter<Stack<Uri>, Uri, UriFormatter>>(new Stack<Uri>(uris));
        yield return P<KeyValuePair<int, long>, KeyValuePairFormatter<int, long, UnmanagedFormatter<int>, UnmanagedFormatter<long>>>(
            new KeyValuePair<int, long>(1, 2));
        yield return P<KeyValuePair<int, string>, KeyValuePairFormatter<int, string, UnmanagedFormatter<int>, StringFormatter>>(
            new KeyValuePair<int, string>(1, "a"));
        yield return P<KeyValuePair<Version, Uri>, KeyValuePairFormatter<Version, Uri, VersionFormatter, UriFormatter>>(
            new KeyValuePair<Version, Uri>(versions[0], uris[0]));
        yield return P<(int, int), ValueTupleFormatter<int, int, IntFormatter, IntFormatter>>((1, 2));
        yield return P<Tuple<int, int>, TupleFormatter<int, int, IntFormatter, IntFormatter>>(Tuple.Create(1, 2));
        yield return P<(int, string, int), ValueTupleFormatter<int, string, int, IntFormatter, StringFormatter, IntFormatter>>(
            (1, strings[2], 3));
        yield return P<Tuple<int, string, int>, TupleFormatter<int, string, int, IntFormatter, StringFormatter, IntFormatter>>(
            Tuple.Create(1, strings[2], 3));
        yield return P<(int, int, int, int, int, int, int, string),
            ValueTupleFormatter<int, int, int, int, int, int, int, ValueTuple<string>,
                IntFormatter, IntFormatter, IntFormatter, IntFormatter, IntFormatter, IntFormatter, IntFormatter,
                ValueTupleFormatter<string, StringFormatter>>>((1, 2, 3, 4, 5, 6, 7, strings[2]));
        yield return P<Dictionary<int, string>, DictionaryFormatter<int, string, UnmanagedFormatter<int>, StringFormatter>>(
            new Dictionary<int, string> { [1] = "a", [2] = null });
        yield return P<Dictionary<int, string>, DictionaryFormatter<int, string, UnmanagedFormatter<int>, Utf8StringFormatter>>(
            new Dictionary<int, string> { [1] = strings[2], [2] = null });
        yield return P<Dictionary<int, string>,
            DictionaryFormatter<Dictionary<int, string>, int, string, UnmanagedFormatter<int>, Utf8StringFormatter>>(
            new Dictionary<int, string> { [1] = strings[2], [2] = null });
        yield return P<Dictionary<int, long>,
            DictionaryFormatter<Dictionary<int, long>, int, long, UnmanagedFormatter<int>, UnmanagedFormatter<long>>>(
            new Dictionary<int, long> { [1] = 2, [3] = 4 });
    }

    [TestMethod]
    public void FormattersMarkedPreservingCreateNoReadContext()
    {
        var compilation = TestCompilation.Create("ReadContext", Array.Empty<string>());
        foreach (var probe in Preserving())
        {
            string name = Display(probe.Formatter);
            Assert.IsTrue(Preserves(compilation, probe.Formatter), $"the generator no longer marks {name}: drop its case");
            Assert.IsFalse(probe.ReadCreatesContext(), $"{name} creates reference or deferral state when read");
        }
    }

    [TestMethod]
    public void TheProbeSeesAReadContext()
    {
        // A tracked class registers its reference: the control the probe must catch.
        var tracked = new DeepTracked { Value = 1 };
        Assert.IsTrue(P<DeepTracked, CachedFormatter<DeepTracked>>(tracked).ReadCreatesContext());
        Assert.IsTrue(P<DeepTracked[], ArrayFormatter<DeepTracked, CachedFormatter<DeepTracked>>>(new[] { tracked, tracked })
            .ReadCreatesContext());
        Assert.IsTrue(P<(DeepTracked, int, int),
            ValueTupleFormatter<DeepTracked, int, int, CachedFormatter<DeepTracked>, IntFormatter, IntFormatter>>(
                (tracked, 2, 3)).ReadCreatesContext());
        Assert.IsTrue(P<(int, int, int, int, int, int, int, DeepTracked),
            ValueTupleFormatter<int, int, int, int, int, int, int, ValueTuple<DeepTracked>,
                IntFormatter, IntFormatter, IntFormatter, IntFormatter, IntFormatter, IntFormatter, IntFormatter,
                ValueTupleFormatter<DeepTracked, CachedFormatter<DeepTracked>>>>(
                (1, 2, 3, 4, 5, 6, 7, tracked)).ReadCreatesContext());
    }

    [TestMethod]
    public void EveryNonGenericFormatterMarkedPreservingHasACase()
    {
        var compilation = TestCompilation.Create("ReadContext", Array.Empty<string>());
        var covered = new HashSet<Type>(Preserving().Select(p => p.Formatter));
        var missing = typeof(NinoDirect).Assembly.GetTypes()
            .Where(t => t.IsPublic && t.IsValueType && !t.IsGenericTypeDefinition && t.GetInterfaces().Any(i =>
                i.IsGenericType && i.GetGenericTypeDefinition() == typeof(INinoFormatter<>)))
            .Where(t => !covered.Contains(t) && Preserves(compilation, t))
            .Select(Display)
            .ToList();
        Assert.AreEqual(0, missing.Count, "marked PreservesReadContext without a case here: " + string.Join(", ", missing));
    }

    private static readonly Assembly GeneratorAssembly = typeof(Generator.Generation.NinoGenerator).Assembly;
    private static readonly Type NinoSymbolsType = GeneratorAssembly.GetType("Nino.Generator.Generation.NinoSymbols", true)!;
    private static readonly MethodInfo TraitsOf = GeneratorAssembly.GetType("Nino.Generator.Generation.FormatterTraitsOf", true)!
        .GetMethod("Of", BindingFlags.Public | BindingFlags.Static, null,
            new[] { NinoSymbolsType, typeof(INamedTypeSymbol) }, null)!;

    [TestMethod]
    public void FormatterTraitsMatchTheDeclaredClassification()
    {
        var compilation = TestCompilation.Create("FormatterTraits", new[]
        {
            "namespace Nino.Core { public struct StringFormatter { } }",
        });
        var symbols = Activator.CreateInstance(NinoSymbolsType, compilation);
        const FormatterTraits preserves = FormatterTraits.PreservesReadContext;
        const FormatterTraits flat = FormatterTraits.Flat | preserves;
        var cases = new (Type Formatter, FormatterTraits Traits)[]
        {
            (typeof(StringFormatter), FormatterTraits.String | flat),
            (typeof(Utf8StringFormatter), FormatterTraits.Utf8String | flat),
            (typeof(UnmanagedFormatter<int>), FormatterTraits.Raw),
            (typeof(ObjectFormatter), FormatterTraits.Object),
            (typeof(CachedFormatter<string>), FormatterTraits.Cached),
            (typeof(DateTimeOffsetFormatter), flat),
            (typeof(BigIntegerFormatter), preserves),
            (typeof(UriFormatter), preserves),
            (typeof(VersionFormatter), preserves),
            (typeof(StringBuilderFormatter), preserves),
            (typeof(CultureInfoFormatter), preserves),
            (typeof(TimeZoneInfoFormatter), preserves),
            (typeof(BitArrayFormatter), preserves),
            (typeof(UnmanagedArrayFormatter<int>), flat),
            (typeof(UnmanagedListFormatter<List<int>, int>), flat),
#if NET8_0_OR_GREATER && !NINO_CORE_NETSTANDARD
            (typeof(UnmanagedListFormatter<int>), flat),
#endif
            (typeof(UnmanagedNullableFormatter<int>), flat),
            (typeof(NullableArrayFormatter<int>), preserves),
            (typeof(NullableListFormatter<List<int?>, int>), preserves),
#if NET8_0_OR_GREATER && !NINO_CORE_NETSTANDARD
            (typeof(NullableListFormatter<int>), preserves),
#endif
            (typeof(NullableFormatter<int, UnmanagedFormatter<int>>), flat),
            (typeof(NullableFormatter<DateTimeOffset, DateTimeOffsetFormatter>), preserves),
            (typeof(NullableFormatter<int, CachedFormatter<int>>), FormatterTraits.None),
            (typeof(ArrayFormatter<int, UnmanagedFormatter<int>>), preserves),
            (typeof(ArrayFormatter<string, StringFormatter>), preserves),
            (typeof(ArrayFormatter<int[], ArrayFormatter<int, UnmanagedFormatter<int>>>), preserves),
            (typeof(ArrayFormatter<object, ObjectFormatter>), FormatterTraits.None),
            (typeof(MemoryFormatter<int, UnmanagedFormatter<int>>), preserves),
            (typeof(MemoryFormatter<object, ObjectFormatter>), FormatterTraits.None),
            (typeof(ReadOnlyMemoryFormatter<string, StringFormatter>), preserves),
            (typeof(ReadOnlyMemoryFormatter<object, ObjectFormatter>), FormatterTraits.None),
            (typeof(ArraySegmentFormatter<int, UnmanagedFormatter<int>>), preserves),
            (typeof(ArraySegmentFormatter<object, ObjectFormatter>), FormatterTraits.None),
            (typeof(ReadOnlySequenceFormatter<string, StringFormatter>), preserves),
            (typeof(ReadOnlySequenceFormatter<object, ObjectFormatter>), FormatterTraits.None),
            (typeof(ListFormatter<List<int>, int, UnmanagedFormatter<int>>), preserves),
            (typeof(ListFormatter<List<string>, string, StringFormatter>), preserves),
            (typeof(ListFormatter<List<object>, object, ObjectFormatter>), FormatterTraits.None),
            (typeof(HashSetFormatter<HashSet<int>, int, UnmanagedFormatter<int>>), preserves),
            (typeof(HashSetFormatter<HashSet<string>, string, StringFormatter>), preserves),
            (typeof(HashSetFormatter<HashSet<object>, object, ObjectFormatter>), FormatterTraits.None),
            (typeof(QueueFormatter<int, UnmanagedFormatter<int>>), preserves),
            (typeof(QueueFormatter<Queue<Uri>, Uri, UriFormatter>), preserves),
            (typeof(QueueFormatter<object, ObjectFormatter>), FormatterTraits.None),
            (typeof(QueueFormatter<Queue<object>, object, ObjectFormatter>), FormatterTraits.None),
            (typeof(StackFormatter<int, UnmanagedFormatter<int>>), preserves),
            (typeof(StackFormatter<Stack<Uri>, Uri, UriFormatter>), preserves),
            (typeof(StackFormatter<object, ObjectFormatter>), FormatterTraits.None),
            (typeof(StackFormatter<Stack<object>, object, ObjectFormatter>), FormatterTraits.None),
            (typeof(KeyValuePairFormatter<int, long, UnmanagedFormatter<int>, UnmanagedFormatter<long>>), flat),
            (typeof(KeyValuePairFormatter<int, string, UnmanagedFormatter<int>, Utf8StringFormatter>), preserves),
            (typeof(KeyValuePairFormatter<string, int, StringFormatter, UnmanagedFormatter<int>>), preserves),
            (typeof(KeyValuePairFormatter<object, int, ObjectFormatter, UnmanagedFormatter<int>>), FormatterTraits.None),
            (typeof(KeyValuePairFormatter<int, object, UnmanagedFormatter<int>, ObjectFormatter>), FormatterTraits.None),
            (typeof(ValueTupleFormatter<int, int, IntFormatter, IntFormatter>), preserves),
            (typeof(ValueTupleFormatter<string, int, StringFormatter, IntFormatter>), preserves),
            (typeof(ValueTupleFormatter<DeepTracked, int, CachedFormatter<DeepTracked>, IntFormatter>), FormatterTraits.None),
            (typeof(TupleFormatter<int, int, IntFormatter, IntFormatter>), preserves),
            (typeof(TupleFormatter<string, int, StringFormatter, IntFormatter>), preserves),
            (typeof(TupleFormatter<DeepTracked, int, CachedFormatter<DeepTracked>, IntFormatter>), FormatterTraits.None),
            (typeof(ValueTupleFormatter<int, int, int, IntFormatter, IntFormatter, IntFormatter>), preserves),
            (typeof(ValueTupleFormatter<string, int, int, StringFormatter, IntFormatter, IntFormatter>), preserves),
            (typeof(ValueTupleFormatter<DeepTracked, int, int, CachedFormatter<DeepTracked>, IntFormatter, IntFormatter>),
                FormatterTraits.None),
            (typeof(TupleFormatter<int, int, int, IntFormatter, IntFormatter, IntFormatter>), preserves),
            (typeof(TupleFormatter<string, int, int, StringFormatter, IntFormatter, IntFormatter>), preserves),
            (typeof(TupleFormatter<DeepTracked, int, int, CachedFormatter<DeepTracked>, IntFormatter, IntFormatter>),
                FormatterTraits.None),
            (typeof(ValueTupleFormatter<int, int, int, int, int, int, int, ValueTuple<int>,
                IntFormatter, IntFormatter, IntFormatter, IntFormatter, IntFormatter, IntFormatter, IntFormatter,
                ValueTupleFormatter<int, IntFormatter>>), preserves),
            (typeof(ValueTupleFormatter<int, int, int, int, int, int, int, ValueTuple<string>,
                IntFormatter, IntFormatter, IntFormatter, IntFormatter, IntFormatter, IntFormatter, IntFormatter,
                ValueTupleFormatter<string, StringFormatter>>), preserves),
            (typeof(ValueTupleFormatter<int, int, int, int, int, int, int, ValueTuple<DeepTracked>,
                IntFormatter, IntFormatter, IntFormatter, IntFormatter, IntFormatter, IntFormatter, IntFormatter,
                ValueTupleFormatter<DeepTracked, CachedFormatter<DeepTracked>>>), FormatterTraits.None),
            (typeof(DictionaryFormatter<int, string, UnmanagedFormatter<int>, StringFormatter>), flat),
            (typeof(DictionaryFormatter<int, string, UnmanagedFormatter<int>, Utf8StringFormatter>), flat),
            (typeof(DictionaryFormatter<Dictionary<int, string>, int, string, UnmanagedFormatter<int>, Utf8StringFormatter>), flat),
            (typeof(DictionaryFormatter<string, string, StringFormatter, Utf8StringFormatter>), FormatterTraits.None),
            (typeof(DictionaryFormatter<string, int, StringFormatter, UnmanagedFormatter<int>>), FormatterTraits.None),
            (typeof(DictionaryFormatter<Dictionary<int, int>, int, int, UnmanagedFormatter<int>, UnmanagedFormatter<int>>), flat),
            (typeof(DictionaryFormatter<Dictionary<int, object>, int, object, UnmanagedFormatter<int>, ObjectFormatter>),
                FormatterTraits.None),
        };
        foreach (var (formatter, traits) in cases)
            Assert.AreEqual(FormatterTraits.Core | traits, ReadTraits(symbols, (INamedTypeSymbol)Symbol(compilation, formatter)),
                Display(formatter));

        var foreign = compilation.Assembly.GetTypeByMetadataName("Nino.Core.StringFormatter");
        Assert.IsNotNull(foreign);
        Assert.AreEqual(FormatterTraits.None, ReadTraits(symbols, foreign));
    }

    /// <summary>Whether the generator gives <paramref name="formatter"/> PreservesReadContext.</summary>
    private static bool Preserves(Compilation compilation, Type formatter) =>
        (ReadTraits(Activator.CreateInstance(NinoSymbolsType, compilation), (INamedTypeSymbol)Symbol(compilation, formatter)) &
         FormatterTraits.PreservesReadContext) != 0;

    private static FormatterTraits ReadTraits(object symbols, INamedTypeSymbol formatter) =>
        (FormatterTraits)Convert.ToInt32(TraitsOf.Invoke(null, new[] { symbols, formatter }));

    /// <summary>The symbol of <paramref name="type"/> (closed generics and arrays included) in <paramref name="compilation"/>.</summary>
    private static ITypeSymbol Symbol(Compilation compilation, Type type)
    {
        if (type.IsArray)
            return compilation.CreateArrayTypeSymbol(Symbol(compilation, type.GetElementType()), type.GetArrayRank());
        if (type.IsGenericType && !type.IsGenericTypeDefinition)
        {
            var definition = (INamedTypeSymbol)Symbol(compilation, type.GetGenericTypeDefinition());
            return definition.Construct(type.GetGenericArguments().Select(a => Symbol(compilation, a)).ToArray());
        }

        // By assembly: GetTypeByMetadataName on the compilation gives null for a name two references define.
        string assembly = type.Assembly.GetName().Name;
        foreach (var referenced in compilation.SourceModule.ReferencedAssemblySymbols)
            if (referenced.Name == assembly && referenced.GetTypeByMetadataName(type.FullName!) is { } found)
                return found;
        Assert.Fail($"{type.FullName} not found in {assembly}");
        return null;
    }

    private static string Display(Type type) => type.IsGenericType
        ? type.Name.Substring(0, type.Name.IndexOf('`')) + "<" + string.Join(", ", type.GetGenericArguments().Select(Display)) + ">"
        : type.Name;

    [TestMethod]
    public void VersionTolerantMembersRoundTripAndRejectEveryCut()
    {
        AssertRoundTripAndCuts(new OffsetMember { Value = new DateTimeOffset(2024, 1, 2, 3, 4, 5, TimeSpan.FromHours(8)) });
        AssertRoundTripAndCuts(new SetMember { Value = new HashSet<string> { "one", null, "你好" } });
        AssertRoundTripAndCuts(new QueueMember { Value = new Queue<int>(new[] { 3, 1, 2 }) });
        AssertRoundTripAndCuts(new StackMember { Value = new Stack<string>(new[] { "one", null, "你好" }) });
        AssertRoundTripAndCuts(new PairMember { Value = new KeyValuePair<int, long>(-1, 4_000_000_000) });
        AssertRoundTripAndCuts(new ValueTupleMember { Value = (1, 2, 3, 4, 5, 6, 7, "héllo 你好") });
        AssertRoundTripAndCuts(new TupleMember { Value = Tuple.Create("héllo 你好", 2, 3) });
        var tracked = new DeepTracked { Value = 1 };
        tracked.Next = tracked;
        AssertRoundTripAndCuts(new TrackedTupleMember { Value = Tuple.Create(tracked, 2, 3) });
        AssertRoundTripAndCuts(new Utf8DictionaryMember
        {
            Value = new Dictionary<int, string> { [1] = "héllo 你好", [2] = null }
        });
    }

    private static void AssertRoundTripAndCuts<T>(T value) where T : class, new()
    {
        byte[] bytes = NinoSerializer.Serialize(value);
        var fresh = NinoDeserializer.Deserialize<T>(bytes);
        CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(fresh));

        T reused = new T();
        var original = reused;
        NinoDeserializer.Deserialize(bytes, ref reused);
        Assert.AreSame(original, reused);
        CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(reused));

        for (int cut = 0; cut < bytes.Length; cut++)
        {
            byte[] prefix = bytes.AsSpan(0, cut).ToArray();
            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<T>(prefix),
                $"{typeof(T).Name}, fresh read, cut {cut}");
            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(prefix, ref reused),
                $"{typeof(T).Name}, reuse read, cut {cut}");
        }
    }

    [NinoType(format: NinoFormat.VersionTolerant)]
    public sealed class OffsetMember
    {
        public DateTimeOffset Value;
    }

    [NinoType(format: NinoFormat.VersionTolerant)]
    public sealed class SetMember
    {
        public HashSet<string> Value;
    }

    [NinoType(format: NinoFormat.VersionTolerant)]
    public sealed class QueueMember
    {
        public Queue<int> Value;
    }

    [NinoType(format: NinoFormat.VersionTolerant)]
    public sealed class StackMember
    {
        public Stack<string> Value;
    }

    [NinoType(format: NinoFormat.VersionTolerant)]
    public sealed class PairMember
    {
        public KeyValuePair<int, long> Value;
    }

    [NinoType(format: NinoFormat.VersionTolerant)]
    public sealed class ValueTupleMember
    {
        public (int, int, int, int, int, int, int, string) Value;
    }

    [NinoType(format: NinoFormat.VersionTolerant)]
    public sealed class TupleMember
    {
        public Tuple<string, int, int> Value;
    }

    [NinoType(format: NinoFormat.VersionTolerant)]
    public sealed class TrackedTupleMember
    {
        public Tuple<DeepTracked, int, int> Value;
    }

    [NinoType(format: NinoFormat.VersionTolerant)]
    public sealed class Utf8DictionaryMember
    {
        [NinoUtf8] public Dictionary<int, string> Value;
    }
}
#endif
