using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Linq;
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
        }
    }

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
#if NET8_0_OR_GREATER && !NINO_CORE_NETSTANDARD
    public FrozenSet<T> Frozen;
    public FrozenDictionary<int, T> FrozenMap;
    public FrozenDictionary<T, int> FrozenKeyMap;
#endif
#if NET10_0_OR_GREATER && !NINO_CORE_NETSTANDARD
    public ReadOnlySet<T> ReadOnly;
    public OrderedDictionary<int, T> Ordered;
    public OrderedDictionary<T, int> OrderedKeyMap;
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
#if NET8_0_OR_GREATER && !NINO_CORE_NETSTANDARD
            fixture.FrozenKeyMap = keys.ToFrozenDictionary();
#endif
#if NET10_0_OR_GREATER && !NINO_CORE_NETSTANDARD
            fixture.OrderedKeyMap = new OrderedDictionary<T, int> { [item] = 1 };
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
