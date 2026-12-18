using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Linq;
using System.Numerics;
using System.Reflection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;
using Nino.Immutable;
#if NET8_0_OR_GREATER && !NINO_CORE_NETSTANDARD
using System.Collections.Frozen;
#endif

#nullable disable
namespace Nino.UnitTests;

[TestClass]
public class BclBindingTests
{
    [TestMethod]
    public void GeneratedLayoutPublishesExistingSequenceAndMapEncodings()
    {
        var type = typeof(BclBindingFixture<>);
        var members = type.Assembly.GetCustomAttributes<NinoTypeLayoutAttribute>()
            .Single(layout => layout.Type == type).Members.Split(';');
        foreach (var member in new[] { "Producer", "List", "Set", "Stack", "Queue", "Array", "ListBuilder", "Hash", "Sorted" })
            StringAssert.Contains(members.Single(entry => entry.StartsWith(member + ":", StringComparison.Ordinal)), ":seq(");
        foreach (var member in new[] { "Map", "Dictionary", "SortedDictionary", "KeyMap", "KeyBuilder", "SortedKeyBuilder" })
            StringAssert.Contains(members.Single(entry => entry.StartsWith(member + ":", StringComparison.Ordinal)), ":map(");
        foreach (var member in new[] { "DictionaryKeys", "SortedDictionaryKeys", "ReadOnlyDictionaryKeys" })
            StringAssert.Contains(members.Single(entry => entry.StartsWith(member + ":", StringComparison.Ordinal)), ":seq(");
#if NET8_0_OR_GREATER && !NINO_CORE_NETSTANDARD
        StringAssert.Contains(members.Single(entry => entry.StartsWith("QueueItems:", StringComparison.Ordinal)), ":seq(pair(");
#endif
#if NET10_0_OR_GREATER && !NINO_CORE_NETSTANDARD
        StringAssert.Contains(members.Single(entry => entry.StartsWith("OrderedDictionaryKeys:", StringComparison.Ordinal)), ":seq(");
#endif
        var valueLayout = type.Assembly.GetCustomAttributes<NinoTypeLayoutAttribute>()
            .Single(layout => layout.Type == typeof(BclValueViewFixture));
        StringAssert.Contains(valueLayout.Members, ":seq(");
    }

    [TestMethod]
    public void GeneratedBindingsRoundTripEveryElementKind()
    {
        Check(BclBindingFixture<int>.Create(7), x => NinoSerializer.Serialize(x),
            b => NinoDeserializer.Deserialize<BclBindingFixture<int>>(b));
        Check(BclBindingFixture<BclBindingManaged>.Create(new() { Name = "managed" }),
            x => NinoSerializer.Serialize(x), b => NinoDeserializer.Deserialize<BclBindingFixture<BclBindingManaged>>(b));
        Check(BclBindingFixture<BclBindingSealed>.Create(new() { Name = "sealed" }),
            x => NinoSerializer.Serialize(x), b => NinoDeserializer.Deserialize<BclBindingFixture<BclBindingSealed>>(b));
        Check(BclBindingFixture<BclBindingBase>.Create(new BclBindingLeaf { Value = 11 }),
            x => NinoSerializer.Serialize(x), b => NinoDeserializer.Deserialize<BclBindingFixture<BclBindingBase>>(b));
        Check(BclBindingFixture<string>.Create("héllo"),
            x => NinoSerializer.Serialize(x), b => NinoDeserializer.Deserialize<BclBindingFixture<string>>(b));
        Check(BclBindingFixture<int?>.Create(42),
            x => NinoSerializer.Serialize(x), b => NinoDeserializer.Deserialize<BclBindingFixture<int?>>(b));
        Check(BclBindingFixture<int?>.Create(null),
            x => NinoSerializer.Serialize(x), b => NinoDeserializer.Deserialize<BclBindingFixture<int?>>(b));

        static void Check<T>(BclBindingFixture<T> fixture, Func<BclBindingFixture<T>, byte[]> write,
            Func<byte[], BclBindingFixture<T>> read)
        {
            var bytes = write(fixture);
            var result = read(bytes);
            Assert.AreEqual(1, result.Array.Count);
            Assert.AreEqual(1, result.Dictionary.Count);
            CollectionAssert.AreEqual(bytes, write(result));

            var values = new Dictionary<Action, T> { [static () => { }] = fixture.Array[0] };
            var expected = NinoSerializer.Serialize(new[] { fixture.Array[0] });
            CheckValues(values.Values, expected);
            var sorted = new SortedDictionary<int, T> { [1] = fixture.Array[0] };
            CheckValues(sorted.Values, expected);
            CheckValues(new ReadOnlyDictionary<Action, T>(values).Values, expected);
#if NET10_0_OR_GREATER && !NINO_CORE_NETSTANDARD
            var ordered = new OrderedDictionary<Action, T> { [static () => { }] = fixture.Array[0] };
            CheckValues(ordered.Values, expected);
#endif
        }
    }

    private static void CheckValues<TView>(TView view, byte[] expected)
    {
        CollectionAssert.AreEqual(expected, NinoSerializer.Serialize(view));
        var error = Assert.ThrowsExactly<NotSupportedException>(() => NinoDeserializer.Deserialize<TView>(expected));
        StringAssert.Contains(error.Message, "List<TValue>");
    }

    [TestMethod]
    public void ViewsOnlyRequireAFormatterForTheirElements()
    {
        var source = new Dictionary<Vector<int>, int?> { [new Vector<int>(1)] = 42 };
        var fixture = new BclValueViewFixture { Values = source.Values };
        var bytes = NinoSerializer.Serialize(fixture);
        Assert.ThrowsExactly<NotSupportedException>(() => NinoDeserializer.Deserialize<BclValueViewFixture>(bytes));

        var keys = new Dictionary<int, Vector<int>> { [42] = default }.Keys;
        var sequence = NinoSerializer.Serialize(new[] { 42 });
        CollectionAssert.AreEqual(sequence, NinoSerializer.Serialize(keys));
        CollectionAssert.AreEqual(sequence, NinoSerializer.SerializeBoxed(keys, keys.GetType()));
        CollectionAssert.AreEqual(new[] { 42 },
            NinoDeserializer.Deserialize<Dictionary<int, Vector<int>>.KeyCollection>(sequence).ToArray());
    }

    [TestMethod]
    public void KeyViewsReadSequencesAndReplaceTheirOwners()
    {
        // Action has no formatter. The value type of a key view is outside the wire shape.
        var dictionary = new Dictionary<string, Action> { ["b"] = null, ["a"] = null };
        var unsorted = NinoSerializer.Serialize(new[] { "b", "a" });
        var sorted = NinoSerializer.Serialize(new[] { "a", "b" });
        CollectionAssert.AreEqual(unsorted, NinoSerializer.Serialize(dictionary.Keys));
        var keys = dictionary.Keys;
        NinoDeserializer.Deserialize(unsorted, ref keys);
        Assert.AreNotSame(dictionary.Keys, keys);
        CollectionAssert.AreEqual(new[] { "b", "a" }, keys.ToArray());
        CollectionAssert.AreEqual(new[] { "a", "b" },
            NinoDeserializer.Deserialize<SortedDictionary<string, Action>.KeyCollection>(unsorted).ToArray());
        var readOnly = NinoDeserializer.Deserialize<ReadOnlyDictionary<string, Action>.KeyCollection>(unsorted);
        CollectionAssert.AreEqual(unsorted, NinoSerializer.Serialize(readOnly));
        var sortedView = new SortedDictionary<string, Action>(dictionary).Keys;
        CollectionAssert.AreEqual(sorted, NinoSerializer.Serialize(sortedView));
#if NET10_0_OR_GREATER && !NINO_CORE_NETSTANDARD
        var orderedView = NinoDeserializer.Deserialize<OrderedDictionary<string, Action>.KeyCollection>(unsorted);
        CollectionAssert.AreEqual(unsorted, NinoSerializer.Serialize(orderedView));
#endif
        Assert.IsNull(NinoDeserializer.Deserialize<Dictionary<string, Action>.KeyCollection>(
            NinoSerializer.Serialize((string[])null)));
        Assert.AreEqual(0, NinoDeserializer.Deserialize<Dictionary<string, Action>.KeyCollection>(
            NinoSerializer.Serialize(System.Array.Empty<string>())).Count);
        Assert.IsFalse(NinoSerializer.IsSupported(typeof(KeyedCollection<int, string>)));

        Assert.ThrowsExactly<NinoDataException>(() => Read(NinoSerializer.Serialize(new[] { "a", "a" })));
        Assert.ThrowsExactly<NinoDataException>(() => Read(NinoSerializer.Serialize(new string[] { null })));
        Assert.ThrowsExactly<NinoDataException>(() => Read(BitConverter.GetBytes(int.MaxValue)));
        CollectionAssert.AreEqual(new[] { "b", "a" }, keys.ToArray());

        void Read(byte[] bytes) => NinoDeserializer.Deserialize(bytes, ref keys);
    }

#if NET8_0_OR_GREATER && !NINO_CORE_NETSTANDARD
    [TestMethod]
    public void PriorityQueueViewUsesPairBytesAndEnqueuesInANewOwner()
    {
        var queue = new PriorityQueue<int?, int?>();
        queue.Enqueue(42, 9);
        queue.Enqueue(null, null);
        queue.Enqueue(7, 3);
        var bytes = NinoSerializer.Serialize(queue.UnorderedItems.ToArray());
        CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(queue.UnorderedItems));
        var items = NinoDeserializer.Deserialize<PriorityQueue<int?, int?>.UnorderedItemsCollection>(bytes);
        Assert.AreNotSame(queue.UnorderedItems, items);
        CollectionAssert.AreEquivalent(queue.UnorderedItems.ToArray(), items.ToArray());
        Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(
            BitConverter.GetBytes(int.MaxValue), ref items));
        CollectionAssert.AreEquivalent(queue.UnorderedItems.ToArray(), items.ToArray());
    }
#endif

    [TestMethod]
    public void ProducerConsumerQueueReusesItsDestination()
    {
        IProducerConsumerCollection<int?> source = new ConcurrentStack<int?>(new int?[] { 1, null, 3 });
        var bytes = NinoSerializer.Serialize(source);
        CollectionAssert.AreEqual(NinoSerializer.Serialize(source.ToArray()), bytes);
        var queue = new ConcurrentQueue<int?>(new int?[] { -1 });
        IProducerConsumerCollection<int?> destination = queue;
        NinoDeserializer.Deserialize(bytes, ref destination);
        Assert.AreSame(queue, destination);
        CollectionAssert.AreEqual(source.ToArray(), queue.ToArray());
    }

    [TestMethod]
    public void BuilderRejectsHostileLengthAndDuplicateWithoutReplacingDestination()
    {
        var formatter = default(ImmutableSequenceBuilderFormatter<ImmutableHashSet<int>.Builder, int,
            UnmanagedFormatter<int>>);
        var original = ImmutableHashSet.Create(99).ToBuilder();
        var destination = original;
        var duplicate = NinoSerializer.Serialize(new[] { 3, 3 });
        Assert.ThrowsExactly<NinoDataException>(() => Read(duplicate));
        Assert.ThrowsExactly<NinoDataException>(() => Read(BitConverter.GetBytes(int.MaxValue)));
        Assert.AreSame(original, destination);
        Assert.IsTrue(destination.Contains(99));

        void Read(byte[] bytes)
        {
            var reader = new Reader(bytes);
            formatter.Deserialize(ref reader, ref destination);
        }
    }

    [TestMethod]
    public void NewBindingsUseCanonicalSequenceAndPairBytes()
    {
        var elements = new int?[] { 1, null, 2 };
        IImmutableStack<int?> stack = ImmutableStack.CreateRange(elements);
        IImmutableQueue<int?> queue = ImmutableQueue.CreateRange(elements);
        IImmutableList<int?> list = ImmutableList.CreateRange(elements);
        CollectionAssert.AreEqual(NinoSerializer.Serialize(elements), NinoSerializer.Serialize(stack));
        CollectionAssert.AreEqual(NinoSerializer.Serialize(elements), NinoSerializer.Serialize(queue));
        CollectionAssert.AreEqual(NinoSerializer.Serialize(elements), NinoSerializer.Serialize(list));
        CollectionAssert.AreEqual(NinoSerializer.Serialize(elements),
            NinoSerializer.Serialize(ImmutableArray.CreateRange(elements).ToBuilder()));

        var map = ImmutableSortedDictionary<string, int>.Empty.WithComparers(StringComparer.OrdinalIgnoreCase)
            .Add("b", 1).Add("A", 2);
        var builder = map.ToBuilder();
        CollectionAssert.AreEqual(NinoSerializer.Serialize(map), NinoSerializer.Serialize(builder));
        var replacement = ImmutableSortedDictionary<string, int>.Empty.WithComparers(StringComparer.OrdinalIgnoreCase)
            .ToBuilder();
        NinoDeserializer.Deserialize(NinoSerializer.Serialize(builder), ref replacement);
        Assert.AreSame(StringComparer.OrdinalIgnoreCase, replacement.KeyComparer);
        Assert.AreEqual(1, replacement["B"]);
    }

#if NET10_0_OR_GREATER && !NINO_CORE_NETSTANDARD
    [TestMethod]
    public void OrderedMapReusesItsComparerAndPreservesWireOrder()
    {
        var source = new OrderedDictionary<string, int> { ["b"] = 2, ["a"] = 1 };
        var expected = new[] { new KeyValuePair<string, int>("b", 2), new KeyValuePair<string, int>("a", 1) };
        var bytes = NinoSerializer.Serialize(source);
        CollectionAssert.AreEqual(NinoSerializer.Serialize(expected), bytes);

        var reuse = new OrderedDictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["old"] = 0 };
        var original = reuse;
        NinoDeserializer.Deserialize(bytes, ref reuse);
        Assert.AreSame(original, reuse);
        Assert.AreEqual(2, reuse["B"]);
        Assert.AreEqual(expected[0], reuse.GetAt(0));
        Assert.AreEqual(expected[1], reuse.GetAt(1));
    }
#endif
}

[NinoType]
public sealed class BclValueViewFixture
{
#pragma warning disable NINO046 // The test exercises the write-only formatter and its runtime exception.
    public Dictionary<Vector<int>, int?>.ValueCollection Values;
#pragma warning restore NINO046
}

[NinoType]
public sealed class BclBindingFixture<T>
{
    public IProducerConsumerCollection<T> Producer;
    public IImmutableList<T> List;
    public IImmutableSet<T> Set;
    public IImmutableStack<T> Stack;
    public IImmutableQueue<T> Queue;
    public IImmutableDictionary<int, T> Map;
    public ImmutableArray<T>.Builder Array;
    public ImmutableList<T>.Builder ListBuilder;
    public ImmutableHashSet<T>.Builder Hash;
    public ImmutableSortedSet<T>.Builder Sorted;
    public ImmutableDictionary<int, T>.Builder Dictionary;
    public ImmutableSortedDictionary<int, T>.Builder SortedDictionary;
    public IImmutableDictionary<T, int> KeyMap;
    public ImmutableDictionary<T, int>.Builder KeyBuilder;
    public ImmutableSortedDictionary<T, int>.Builder SortedKeyBuilder;
    public Dictionary<T, Action>.KeyCollection DictionaryKeys;
    public SortedDictionary<T, Action>.KeyCollection SortedDictionaryKeys;
    public ReadOnlyDictionary<T, Action>.KeyCollection ReadOnlyDictionaryKeys;
#if NET8_0_OR_GREATER && !NINO_CORE_NETSTANDARD
    public FrozenSet<T> Frozen;
    public FrozenDictionary<int, T> FrozenMap;
    public FrozenDictionary<T, int> FrozenKeyMap;
    public PriorityQueue<T, T>.UnorderedItemsCollection QueueItems;
#endif
#if NET10_0_OR_GREATER && !NINO_CORE_NETSTANDARD
    public ReadOnlySet<T> ReadOnly;
    public OrderedDictionary<int, T> Ordered;
    public OrderedDictionary<T, int> OrderedKeyMap;
    public OrderedDictionary<T, Action>.KeyCollection OrderedDictionaryKeys;
#endif

    public static BclBindingFixture<T> Create(T item)
    {
        var items = new[] { item };
        var pairs = new[] { new KeyValuePair<int, T>(1, item) };
        var fixture = new BclBindingFixture<T>
        {
            Producer = new ConcurrentQueue<T>(items),
            List = ImmutableList.CreateRange(items),
            Set = ImmutableHashSet.CreateRange(items),
            Stack = ImmutableStack.CreateRange(items),
            Queue = ImmutableQueue.CreateRange(items),
            Map = ImmutableDictionary.CreateRange(pairs),
            Array = ImmutableArray.CreateRange(items).ToBuilder(),
            ListBuilder = ImmutableList.CreateRange(items).ToBuilder(),
            Hash = ImmutableHashSet.CreateRange(items).ToBuilder(),
            Sorted = ImmutableSortedSet.CreateRange(items).ToBuilder(),
            Dictionary = ImmutableDictionary.CreateRange(pairs).ToBuilder(),
            SortedDictionary = ImmutableSortedDictionary.CreateRange(pairs).ToBuilder(),
#if NET8_0_OR_GREATER && !NINO_CORE_NETSTANDARD
            Frozen = items.ToFrozenSet(),
            FrozenMap = pairs.ToFrozenDictionary(),
            QueueItems = new PriorityQueue<T, T>(new[] { (item, item) }).UnorderedItems,
#endif
#if NET10_0_OR_GREATER && !NINO_CORE_NETSTANDARD
            ReadOnly = new ReadOnlySet<T>(new HashSet<T>(items)),
            Ordered = new OrderedDictionary<int, T> { [1] = item },
#endif
        };
        if (item is not null)
        {
            var keys = new[] { new KeyValuePair<T, int>(item, 1) };
            fixture.KeyMap = ImmutableDictionary.CreateRange(keys);
            fixture.KeyBuilder = ImmutableDictionary.CreateRange(keys).ToBuilder();
            fixture.SortedKeyBuilder = ImmutableSortedDictionary.CreateRange(keys).ToBuilder();
            var dictionary = new Dictionary<T, Action> { [item] = null };
            fixture.DictionaryKeys = dictionary.Keys;
            fixture.SortedDictionaryKeys = new SortedDictionary<T, Action> { [item] = null }.Keys;
            fixture.ReadOnlyDictionaryKeys = new ReadOnlyDictionary<T, Action>(dictionary).Keys;
#if NET8_0_OR_GREATER && !NINO_CORE_NETSTANDARD
            fixture.FrozenKeyMap = keys.ToFrozenDictionary();
#endif
#if NET10_0_OR_GREATER && !NINO_CORE_NETSTANDARD
            fixture.OrderedKeyMap = new OrderedDictionary<T, int> { [item] = 1 };
            fixture.OrderedDictionaryKeys = new OrderedDictionary<T, Action> { [item] = null }.Keys;
#endif
        }
        return fixture;
    }
}

[NinoType]
public struct BclBindingManaged
{
    public string Name;
}

[NinoType]
public sealed class BclBindingSealed
{
    public string Name;
}

[NinoType]
public abstract class BclBindingBase
{
}

[NinoType]
public sealed class BclBindingLeaf : BclBindingBase
{
    public int Value;
}
