using System;
using System.Buffers;
using System.Collections;
using System.Collections.Concurrent;
#if NET8_0_OR_GREATER && !NINO_CORE_NETSTANDARD
using System.Collections.Frozen;
#endif
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Linq;
using System.Reflection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;
using Nino.Core.CompilerServices;
using Nino.Core.Internal;
using Nino.UnitTests.Subset;
using Nino.UnitTests.Subset.Blocks;
using Nino.UnitTests.Subset.Corner;
using Nino.UnitTests.Subset.FieldBlocks;
using Nino.UnitTests.Subset.Fixed;
using Nino.UnitTests.Subset.Flat;

#nullable disable
namespace Nino.UnitTests;

/// <summary>
/// Collections of another assembly's <c>[NinoType]</c>s (#638). Its generated formatter is internal there, so a call
/// site composes them over <see cref="CachedFormatter{T}"/>, while the resolver, which has only a <see cref="Type"/>,
/// can name the formatter itself: whichever the process used first stays registered, so both have to move the values
/// alike.
/// </summary>
[TestClass]
public class ForeignElementTests
{
    /// <summary>A type argument that makes an element type of its own: what Nino resolves for a type is kept for the
    /// process, so each collection and order needs one nothing else has used.</summary>
    public struct Mark<TUse>
    {
        public int Value;
    }

    private sealed class ElementFirst
    {
    }

    private sealed class CollectionFirst
    {
    }

    /// <summary>The collections and composites a type is an item of, each made of the values it is given.</summary>
    private static class Collections<T>
    {
        public static readonly (Type Type, Func<T[], object> Create)[] All =
        {
            Of(static xs => xs),
            Of(static xs => new[] { xs }),
            Of(static xs => Fill(new T[1, xs.Length], xs, static (grid, i, x) => grid[0, i] = x)),
            Of(static xs => Fill(new T[xs.Length, 1, 1], xs, static (cube, i, x) => cube[i, 0, 0] = x)),
            Of(static xs => new List<T>(xs)),
            Of(static xs => new List<List<T>> { new(xs) }),
            Of(static xs => new ArraySegment<T>(xs)),
            Of(static xs => new Memory<T>(xs)),
            Of(static xs => new ReadOnlyMemory<T>(xs)),
            Of(static xs => new ReadOnlySequence<T>(xs)),
            Of(static xs => new LinkedList<T>(xs)),
            Of(static xs => new Queue<T>(xs)),
            Of(static xs => new Stack<T>(xs)),
            Of(static xs => new HashSet<T>(xs)),
            Of(static xs => new Collection<T>(xs.ToList())),
            Of(static xs => new ObservableCollection<T>(xs)),
            Of(static xs => new ReadOnlyCollection<T>(xs)),
            Of<IEnumerable<T>>(static xs => new List<T>(xs)),
            Of<ICollection<T>>(static xs => new List<T>(xs)),
            Of<IList<T>>(static xs => new List<T>(xs)),
            Of<IReadOnlyCollection<T>>(static xs => new List<T>(xs)),
            Of<IReadOnlyList<T>>(static xs => new List<T>(xs)),
            Of<ISet<T>>(static xs => new HashSet<T>(xs)),
            Of(static xs => new ConcurrentQueue<T>(xs)),
            Of(static xs => new ConcurrentStack<T>(xs)),
            Of(static xs => new ConcurrentBag<T>(xs)),
            Of(static xs => ImmutableArray.CreateRange(xs)),
            Of(static xs => ImmutableList.CreateRange(xs)),
            Of(static xs => ImmutableQueue.CreateRange(xs)),
            Of(static xs => ImmutableStack.CreateRange(xs)),
            Of(static xs => Map(xs)),
            Of<IDictionary<int, T>>(static xs => Map(xs)),
            Of<IReadOnlyDictionary<int, T>>(static xs => Map(xs)),
            Of(static xs => Fill(new Dictionary<T, int>(), xs, static (map, i, x) => map.Add(x, i))),
            Of(static xs => new SortedDictionary<int, T>(Map(xs))),
            Of(static xs => new SortedList<int, T>(Map(xs))),
            Of(static xs => new ConcurrentDictionary<int, T>(Map(xs))),
            Of(static xs => ImmutableDictionary.CreateRange(Map(xs))),
            Of(static xs => ImmutableSortedDictionary.CreateRange(Map(xs))),
#if NET8_0_OR_GREATER && !NINO_CORE_NETSTANDARD
            Of(static xs => new PriorityQueue<T, int>(xs.Select(static (x, i) => (x, i)))),
            Of(static xs => Map(xs).ToFrozenDictionary()),
#endif
#if NET10_0_OR_GREATER && !NINO_CORE_NETSTANDARD
            Of(static xs => new OrderedDictionary<int, T>(Map(xs))),
#endif
            Of(static xs => Map(xs).ToArray()),
            Of(static xs => xs.Select(static (x, i) => (i, x)).ToList()),
            Of(static xs => new KeyValuePair<int, T>(xs.Length, xs.FirstOrDefault())),
            Of(static xs => (xs.Length, xs.FirstOrDefault())),
            Of(static xs => System.Tuple.Create(xs.Length, xs.FirstOrDefault())),
        };

        private static (Type, Func<T[], object>) Of<TCollection>(Func<T[], TCollection> create) =>
            (typeof(TCollection), xs => create(xs));

        // Keys that no one changed bit makes equal (CompareAs): of two entries with one key a merge into existing ones
        // keeps the last, where a new dictionary, and an existing one of raw pairs, rejects them (wire format, 9.8).
        private static Dictionary<int, T> Map(T[] values) =>
            Fill(new Dictionary<int, T>(), values, static (map, i, x) => map.Add(i * 4, x));

        private static TCollection Fill<TCollection>(TCollection collection, T[] values,
            Action<TCollection, int, T> add)
        {
            for (int i = 0; i < values.Length; i++)
                add(collection, i, values[i]);
            return collection;
        }
    }

    public static IEnumerable<object[]> Kinds() =>
        Collections<int>.All.Select(static kind => new object[] { kind.Type.ToString() });

    /// <summary>A closed generic type's formatter is made on first use. A collection composed before that took
    /// <see cref="CachedFormatter{T}"/>, and wrote its blocks one by one for as long as the process ran.</summary>
    [TestMethod]
    [DynamicData(nameof(Kinds))]
    public void WhatRanFirstDoesNotDecideTheKernels(string kind)
    {
        int index = Array.FindIndex(Collections<int>.All, k => k.Type.ToString() == kind);
        foreach (var first in new[] { typeof(ElementFirst), typeof(CollectionFirst) })
        {
            var use = typeof(ValueTuple<,>).MakeGenericType(Collections<int>.All[index].Type, first);
            Assert.AreEqual((NinoElementKind.Block, 9), Call(nameof(Composed), new[] { use }, index, first),
                first.Name);
        }
    }

    private static (NinoElementKind, int) Composed<TUse>(int index, Type first)
    {
        var items = Items(3, static i => new GenericBlock<Mark<TUse>>
            { A = i, Item = new() { Value = -i }, B = i == 1 });
        if (first == typeof(ElementFirst))
            NinoSerializer.SerializeBoxed(items[0], typeof(GenericBlock<Mark<TUse>>));
        var (type, create) = Collections<GenericBlock<Mark<TUse>>>.All[index];
        NinoSerializer.SerializeBoxed(create(items), type);

        var formatter = ItemFormatter(NinoFormatterCache.Get(type).StructType, typeof(GenericBlock<Mark<TUse>>));
        Assert.IsNotNull(formatter, type.ToString());
        return ((NinoElementKind, int))Call(nameof(KindOf), new[] { typeof(GenericBlock<Mark<TUse>>), formatter });
    }

    private static (NinoElementKind, int) KindOf<T, TFormatter>() where TFormatter : struct, INinoFormatter<T> =>
        (NinoKind.Of<T, TFormatter>(), NinoKind.Stride<T, TFormatter>());

    [TestMethod]
    public void ACachedFormatterSaysWhatTheFormatterBehindItDoes()
    {
        Block<BlockTuple>();
        Block<BlockAuto>();
        Block<BlockWaypoint>();
        Block<BlockDated>();
        Block<GenericBlock<long>>();
        Block<GenericBlock<DateTimeOffset>>();
        Raw<RawPadded>();
        Raw<SubsetRawStruct>();
        Fixed(new FixedIgnored());
        Fixed(new NotBlockConstructed());
        Fixed(new FixedTupleSealed());
        Fixed(new FixedSealed());
        // And so do the composites that hold one.
        Assert.AreEqual((NinoElementKind.Block, 21), KindOf<(int, BlockTuple), ValueTupleFormatter<int, BlockTuple,
            UnmanagedFormatter<int>, CachedFormatter<BlockTuple>>>());
        Assert.AreEqual((NinoElementKind.Block, 19), KindOf<KeyValuePair<BlockWaypoint, int>, KeyValuePairFormatter<
            BlockWaypoint, int, CachedFormatter<BlockWaypoint>, UnmanagedFormatter<int>>>());

        Values<FlatMany>();
        Values<FlatManyProps>();
        Values<FieldBlockBase>();
        Values<GenericBlock<string>>();

        // Nothing: of a slot, whose bytes in a collection are not those of a value alone, of a type that counts the
        // depth of each value, and of one without a formatter.
        Nothing<int?>();
        Nothing<SelfTree>();
        Nothing<Action>();

        static void Block<T>() where T : struct
        {
            Fixed(default(T));
            Assert.AreEqual((NinoElementKind.Block, NinoSerializer.Serialize(default(T)).Length),
                KindOf<T, CachedFormatter<T>>(), typeof(T).ToString());
        }

        // Moved as their memory: no size or map is asked for.
        static void Raw<T>() where T : struct
        {
            Assert.AreEqual((NinoElementKind.Raw, NinoSerializer.Serialize(default(T)).Length),
                KindOf<T, CachedFormatter<T>>(), typeof(T).ToString());
            SameLoops<T>();
        }

        static void Fixed<T>(T value)
        {
            INinoFormatter<T> formatter = default(CachedFormatter<T>);
            Assert.AreEqual(NinoSerializer.Serialize(value).Length, formatter.FixedSize, typeof(T).ToString());
            SameLoops<T>();
        }

        static void Values<T>()
        {
            NotFixed<T>();
            SameLoops<T>();
        }

        static void Nothing<T>()
        {
            NotFixed<T>();
            Assert.DoesNotContain(true, Loops<CachedFormatter<T>>(), typeof(T).ToString());
        }

        static void SameLoops<T>() => CollectionAssert.AreEqual(
            (bool[])Call(nameof(Loops), new[] { NinoTopFormatter<T>.Formatter.StructType }),
            Loops<CachedFormatter<T>>(), typeof(T).ToString());

        static void NotFixed<T>()
        {
            INinoFormatter<T> formatter = default(CachedFormatter<T>);
            Assert.AreEqual(-1, formatter.FixedSize, typeof(T).ToString());
            Assert.AreEqual((NinoElementKind.PerValue, -1), KindOf<T, CachedFormatter<T>>(), typeof(T).ToString());
        }
    }

    /// <summary>The loops of its own a formatter has for a run of its values.</summary>
    private static bool[] Loops<TFormatter>() where TFormatter : struct, INinoFormatter => new[]
    {
        NinoKind<TFormatter>.Runs, NinoKind<TFormatter>.KeyedRuns, NinoKind<TFormatter>.KeyItemRuns,
        NinoKind<TFormatter>.WordKeyRuns, NinoKind<TFormatter>.ReadRuns, NinoKind<TFormatter>.KeyedReadRuns,
        NinoKind<TFormatter>.IntKeyedReadRuns, NinoKind<TFormatter>.Flat,
    };

    private static readonly Dictionary<string, Action> Elements = new()
    {
        [nameof(BlockTuple)] = static () => Compare(static i => new BlockTuple
            { A = i * 3 - 7, T = (i, (long)i << 40), B = i % 3 == 0 }),
        [nameof(BlockWaypoint)] = static () => Compare(static i => new BlockWaypoint
            { X = i * 1.5f, Y = -i, Stamp = (i, (short)i), Visited = i % 3 == 1 }),
        [nameof(BlockDated)] = static () => Compare(static i => new BlockDated
        {
            Id = i, When = new DateTime(2026, 1, 1, 0, 0, 0, (DateTimeKind)(i % 3)).AddHours(i),
            Flags = ((short)i, i % 2 == 0),
        }),
        [nameof(DateTimeOffset)] = static () => Compare(static i => new GenericBlock<DateTimeOffset>
        {
            A = i, Item = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.FromHours(i % 14)).AddMinutes(i),
            B = i % 2 == 0,
        }),
        [nameof(SubsetRawStruct)] = static () => Compare(static i => new SubsetRawStruct
            { X = i * 3 - 7, W = -i, Y = (long)i << 40 }),
        // .NET 8 hashes a struct with gaps by its first field alone, four bytes at a time. This one starts with a byte,
        // so all have one hash code, and a set of more than MaxHashCollisions of them is rejected.
        [nameof(RawPadded)] = static () => Compare(static i => new RawPadded
            { A = (byte)i, B = i * 3, C = (short)-i, D = (long)i << 40 }, most: 100),
        [nameof(FixedIgnored)] = static () => Compare(static i => new FixedIgnored
            { A = i - 5, B = (long)i << 40, C = i % 2 == 0 }),
        [nameof(FixedTupleSealed)] = static () => Compare(static i => new FixedTupleSealed
            { Id = i, T = (-i, (long)i << 33) }),
        [nameof(FlatMany)] = static () => Compare(static i => new FlatMany
        {
            Id = i, Name = "name " + i, Tag = i % 4 == 1 ? null : "tag", At = new DateTime(2026, 1, 1).AddMinutes(i),
            Flag = i % 3 == 0, Text = i % 3 == 1 ? "" : "text", Price = i / 4m,
        }),
        [nameof(FlatPoint)] = static () => Compare(static i => new FlatPoint
        {
            Id = i, Name = i % 5 == 1 ? null : "p" + i, X = i / 2.0, Flag = i % 2 == 0,
            Count = i % 3 == 0 ? null : i, Tag = "t",
        }),
        [nameof(FlatManyProps)] = static () => Compare(static i => new FlatManyProps
            { Id = i, Name = "name " + i, Text = i % 3 == 1 ? null : "text", Price = i / 4m }),
        [nameof(FlatOne)] = static () => Compare(static i => i % 4 == 2
            ? new FlatOneDerived { Id = i, Name = "derived", Extra = -i }
            : new FlatOne { Id = i, Name = "one " + i, Score = i / 8.0 }),
        [nameof(FieldBlockBase)] = static () => Compare(static i => (FieldBlockBase)new FieldBlockDerived
            { Id = i, X = -i, Y = i / 2f }),
    };

    public static IEnumerable<object[]> ElementNames() => Elements.Keys.Select(static name => new object[] { name });

    /// <summary>Each collection over <see cref="CachedFormatter{T}"/> against itself over the formatter behind it: the
    /// same bytes, the same values from them, new and over others, the same data rejected and, of values, the same left
    /// of the collection it was read into.</summary>
    [TestMethod]
    [DynamicData(nameof(ElementNames))]
    public void ACachedFormatterMovesTheSameBytes(string element) => Elements[element]();

#if NET8_0_OR_GREATER
    /// <summary>The same where values are checked as their constructors would, which the formatter behind it has to do:
    /// times, offsets and bools, in blocks, in raw values and in flat classes.</summary>
    [TestMethod]
    [DataRow(nameof(SettingsProbes.UntrustedForeignBlocks))]
    [DataRow(nameof(SettingsProbes.UntrustedForeignValues))]
    public void ACachedFormatterChecksTheSameValues(string probe) => SettingsTests.RunProbe(probe);
#endif

    internal static string Compare(params string[] elements)
    {
        foreach (string element in elements)
            Elements[element]();
        return "ok";
    }

    private static void Compare<T>(Func<int, T> item, int most = 1000)
    {
        int[] counts = new[] { 0, 1, 3, 40, 1000 }.Where(count => count <= most).ToArray();
        foreach (var (type, create) in Collections<T>.All)
        {
            Call(nameof(CompareAs), new[] { type, typeof(T) }, create, item, counts);
            // Nulls among them, from the fourth on.
            if (!typeof(T).IsValueType && type != typeof(Dictionary<T, int>))
                Call(nameof(CompareAs), new[] { type, typeof(T) }, create,
                    (Func<int, T>)(i => i % 5 == 3 ? default : item(i)),
                    counts.Where(static count => count > 3).ToArray());
        }
    }

    private static void CompareAs<TCollection, T>(Func<T[], object> create, Func<int, T> item, int[] counts)
    {
        var generated = NinoTopFormatter<T>.Formatter.StructType;
        Assert.IsNotNull(generated, typeof(T).ToString());
        Assert.AreNotEqual(typeof(CachedFormatter<T>), generated);
        // Over which of the two it is composed here depends on the tests that ran before: name both.
        var composed = NinoFormatterResolver.GetFormatterType(typeof(TCollection));
        if (ItemFormatter(composed, typeof(T)) == null)
        {
            // An array of raw values is copied whole, by a formatter that takes none for its elements.
            Assert.IsTrue(NinoRaw.Is<T>(), composed.ToString());
            return;
        }

        var own = Wrap<TCollection>(Over(composed, typeof(T), generated));
        var cached = Wrap<TCollection>(Over(composed, typeof(T), typeof(CachedFormatter<T>)));
        foreach (int count in counts)
        {
            string what = $"{typeof(TCollection)} of {count}";
            var value = (TCollection)create(Items(count, item));
            byte[] bytes = Write(own, value);
            AssertBytes(bytes, Write(cached, value), what);
            var foreign = new ArrayBufferWriter<byte>();
            cached.WriteExternal(value, foreign);
            AssertBytes(bytes, foreign.WrittenSpan, what + ", into another buffer writer");

            AssertBytes(Write(own, own.Read(bytes)), Write(own, cached.Read(bytes)), what + ", read");
            AssertBytes(Write(own, ReadInto(own)), Write(own, ReadInto(cached)), what + ", read over others");
            // Of many, a few: each reads all that is in front of it.
            for (int cut = 0; cut < bytes.Length; cut += Math.Max(1, bytes.Length / (count > 40 ? 5 : 20)))
                Assert.ThrowsExactly<NinoDataException>(() => cached.Read(bytes.AsSpan(0, cut)),
                    $"{what}, cut at {cut}");
            for (int i = 0; count == 3 && i < bytes.Length; i++)
            {
                byte[] changed = (byte[])bytes.Clone();
                changed[i] ^= 2;
                foreach (bool over in new[] { false, true })
                    Assert.AreEqual(Outcome(own, changed, over), Outcome(cached, changed, over),
                        $"{what}, byte {i} changed, over others: {over}");
            }

            TCollection Others() => (TCollection)create(Items(count / 2 + 1, i => item(i + 5000)));

            TCollection ReadInto(NinoFormatterBase<TCollection> formatter)
            {
                var others = Others();
                var reader = new Reader(bytes);
                formatter.Deserialize(ref reader, ref others);
                Assert.AreEqual(0, reader.Remaining, what);
                return others;
            }

            string Outcome(NinoFormatterBase<TCollection> formatter, byte[] data, bool over)
            {
                var result = over ? Others() : default;
                string outcome = "read ";
                try
                {
                    var reader = new Reader(data);
                    formatter.Deserialize(ref reader, ref result);
                }
                catch (NinoDataException)
                {
                    outcome = "rejected ";
                }

                // Whatever is left can be written. A new block's memory is not cleared before it is read, so what is
                // left of values is compared; which objects of a class are there depends on the loop that made them.
                string left = Contents(result);
                return outcome == "read " || typeof(T).IsValueType ? outcome + left : outcome;
            }

            // A dictionary's order says nothing: a refill keeps an entry in its place, or writes all of them again.
            string Contents(TCollection values)
            {
                if (values is not IDictionary)
                    return BitConverter.ToString(Write(own, values));
                var entries = values is IEnumerable<KeyValuePair<int, T>> pairs
                    ? pairs.Select(static pair => NinoSerializer.Serialize(pair))
                    : ((IEnumerable<KeyValuePair<T, int>>)values).Select(static pair => NinoSerializer.Serialize(pair));
                return string.Join(" ", entries.Select(static entry => BitConverter.ToString(entry))
                    .OrderBy(static text => text, StringComparer.Ordinal));
            }
        }
    }

    private static T[] Items<T>(int count, Func<int, T> item) => Enumerable.Range(0, count).Select(item).ToArray();

    private static byte[] Write<T>(NinoFormatterBase<T> formatter, T value)
    {
        var buffer = new NinoArrayBufferWriter();
        formatter.Write(value, buffer);
        return buffer.WrittenSpan.ToArray();
    }

    private static NinoFormatterBase<T> Wrap<T>(Type formatter) => (NinoFormatterBase<T>)Activator.CreateInstance(
        typeof(StructFormatter<,>).MakeGenericType(typeof(T), formatter));

    /// <summary>The formatter of <paramref name="item"/> that <paramref name="formatter"/> is composed over.</summary>
    private static Type ItemFormatter(Type formatter, Type item) =>
        typeof(INinoFormatter<>).MakeGenericType(item).IsAssignableFrom(formatter)
            ? formatter
            : formatter.GetGenericArguments().Where(static t => t.IsValueType)
                .Select(argument => ItemFormatter(argument, item)).FirstOrDefault(static found => found != null);

    /// <summary><paramref name="formatter"/>, composed over <paramref name="other"/> instead of the item's own.
    /// </summary>
    private static Type Over(Type formatter, Type item, Type other)
    {
        if (typeof(INinoFormatter<>).MakeGenericType(item).IsAssignableFrom(formatter))
            return other;
        return formatter.IsGenericType
            ? formatter.GetGenericTypeDefinition().MakeGenericType(formatter.GetGenericArguments()
                .Select(argument => Over(argument, item, other)).ToArray())
            : formatter;
    }

    private static object Call(string method, Type[] types, params object[] arguments) =>
        typeof(ForeignElementTests).GetMethod(method, BindingFlags.NonPublic | BindingFlags.Static)!
            .MakeGenericMethod(types).Invoke(null, BindingFlags.DoNotWrapExceptions, null, arguments, null);

    private static void AssertBytes(ReadOnlySpan<byte> expected, ReadOnlySpan<byte> actual, string what)
    {
        if (!expected.SequenceEqual(actual))
            Assert.Fail($"{what}: {BitConverter.ToString(actual.ToArray())}, expected " +
                        BitConverter.ToString(expected.ToArray()));
    }
}

#if NET8_0_OR_GREATER
public static partial class SettingsProbes
{
    public static string UntrustedForeignBlocks(byte[] _)
    {
        NinoSettings.Untrusted = true;
        return ForeignElementTests.Compare(nameof(BlockWaypoint), nameof(BlockDated), nameof(DateTimeOffset));
    }

    public static string UntrustedForeignValues(byte[] _)
    {
        NinoSettings.Untrusted = true;
        return ForeignElementTests.Compare(nameof(FixedIgnored), nameof(FlatMany), nameof(FlatPoint));
    }
}
#endif
