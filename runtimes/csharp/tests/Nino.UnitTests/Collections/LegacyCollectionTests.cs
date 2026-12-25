using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;

#nullable disable
namespace Nino.UnitTests;

[TestClass]
public class LegacyCollectionTests
{
    [TestMethod]
    public void LegacySequencesUseTheOrdinaryObjectRun()
    {
        object[] items = { new LegacyKey(3), null, new LegacyKey(7) };
        var expected = NinoSerializer.Serialize(items);
        var array = new ArrayList(items);
        var queue = new Queue(items);
        var stack = new Stack(items);
        var collection = new LegacyList();
        foreach (var item in items)
            ((IList)collection).Add(item);

        CollectionAssert.AreEqual(expected, NinoSerializer.Serialize(array));
        CollectionAssert.AreEqual(expected, NinoSerializer.Serialize(queue));
        CollectionAssert.AreEqual(expected, NinoSerializer.Serialize(stack));
        CollectionAssert.AreEqual(expected, NinoSerializer.Serialize(collection));
        IEnumerable enumerable = array;
        ICollection counted = array;
        IList list = array;

        CollectionAssert.AreEqual(items, NinoDeserializer.Deserialize<ArrayList>(expected).ToArray());
        CollectionAssert.AreEqual(items, NinoDeserializer.Deserialize<Queue>(expected).ToArray());
        CollectionAssert.AreEqual(stack.ToArray(), NinoDeserializer.Deserialize<Stack>(expected).ToArray());
        CollectionAssert.AreEqual(items, NinoDeserializer.Deserialize<LegacyList>(expected).Cast<object>().ToArray());
        CollectionAssert.AreEqual(items, NinoDeserializer.Deserialize<IEnumerable>(NinoSerializer.Serialize(enumerable)).Cast<object>().ToArray());
        CollectionAssert.AreEqual(items, NinoDeserializer.Deserialize<ICollection>(NinoSerializer.Serialize(counted)).Cast<object>().ToArray());
        CollectionAssert.AreEqual(items, NinoDeserializer.Deserialize<IList>(NinoSerializer.Serialize(list)).Cast<object>().ToArray());

        ArrayList readOnly = ArrayList.ReadOnly(array);
        var old = readOnly;
        NinoDeserializer.Deserialize(expected, ref readOnly);
        Assert.AreNotSame(old, readOnly);
        CollectionAssert.AreEqual(items, old.ToArray());
        Assert.IsTrue(readOnly.IsReadOnly);
    }

    [TestMethod]
    public void LegacyRunsUseOnlyTheDecodedPrefixAndPreserveReuseAndOrder()
    {
        var list = new ArrayList();
        var queue = new Queue();
        var stack = new Stack();
        var strings = new StringCollection();
        foreach (int count in new[] { 1025, 1025, 16, 3, 0 })
        {
            var items = Enumerable.Range(0, count).Select(i => i % 3 == 0 ? null : (object)new LegacyKey(i)).ToArray();
            var text = items.Select(item => (item as LegacyKey)?.Value.ToString()).ToArray();
            var data = NinoSerializer.Serialize(items);
            var stringData = NinoSerializer.Serialize(text);
            CollectionAssert.AreEqual(items, NinoDeserializer.Deserialize<ArrayList>(data).ToArray());
            CollectionAssert.AreEqual(items, NinoDeserializer.Deserialize<Queue>(data).ToArray());
            CollectionAssert.AreEqual(items.Reverse().ToArray(), NinoDeserializer.Deserialize<Stack>(data).ToArray());
            CollectionAssert.AreEqual(text, NinoDeserializer.Deserialize<StringCollection>(stringData).Cast<string>().ToArray());
            Refill(ref list, data);
            Refill(ref queue, data);
            Refill(ref stack, data);
            Refill(ref strings, stringData);
        }

        static void Refill<T>(ref T target, byte[] bytes) where T : class
        {
            var before = NinoSerializer.Serialize(target);
            var original = target;
            Assert.ThrowsExactly<NinoDataException>(() =>
                NinoDeserializer.Deserialize(bytes.AsSpan(0, bytes.Length - 1), ref original));
            CollectionAssert.AreEqual(before, NinoSerializer.Serialize(target));
            NinoDeserializer.Deserialize(bytes, ref target);
            Assert.AreSame(original, target);
            CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(target));
        }
    }

    [TestMethod]
    public void LegacyListHooksRejectWithoutPublishingAPrefix()
    {
        var items = Enumerable.Range(0, 17).Select(i => (object)new LegacyKey(i)).ToArray();
        ArrayList list = new NonNullList();
        var fixedSize = ArrayList.FixedSize(new NonNullList { new LegacyKey(-1), new LegacyKey(-2) });
        items[^1] = null;
        var run = NinoSerializer.Serialize(items);
        Assert.ThrowsExactly<InvalidOperationException>(() => NinoDeserializer.Deserialize(run, ref list));
        Assert.AreEqual(0, list.Count);

        var pair = NinoSerializer.Serialize(items[^2..]);
        Assert.ThrowsExactly<InvalidOperationException>(() => NinoDeserializer.Deserialize(pair, ref fixedSize));
        CollectionAssert.AreEqual(new[] { new LegacyKey(-1), new LegacyKey(-2) }, fixedSize);
    }

    private sealed class NonNullList : ArrayList
    {
        public override int Add(object value) => base.Add(value ?? throw new InvalidOperationException());
        public override object this[int index]
        {
            get => base[index];
            set => base[index] = value ?? throw new InvalidOperationException();
        }
    }

    [TestMethod]
    public void LegacyMapsRoundTripAndPreserveTheOrderedAndSortedContracts()
    {
        var high = new LegacyKey(7);
        var low = new LegacyKey(2);
        var ordered = new System.Collections.Specialized.OrderedDictionary { { high, null }, { low, high } };
        var linked = new ListDictionary { { high, null }, { low, high } };
        var pairs = new[] { new KeyValuePair<object, object>(high, null), new KeyValuePair<object, object>(low, high) };
        var expected = NinoSerializer.Serialize(pairs);
        CollectionAssert.AreEqual(expected, NinoSerializer.Serialize(ordered));
        CollectionAssert.AreEqual(expected, NinoSerializer.Serialize(linked));

        var fresh = NinoDeserializer.Deserialize<System.Collections.Specialized.OrderedDictionary>(expected);
        CollectionAssert.AreEqual(new object[] { high, low }, fresh.Keys.Cast<object>().ToArray());
        var linkedResult = NinoDeserializer.Deserialize<ListDictionary>(expected);
        CollectionAssert.AreEqual(new object[] { high, low }, linkedResult.Keys.Cast<object>().ToArray());
        var sorted = NinoDeserializer.Deserialize<SortedList>(expected);
        CollectionAssert.AreEqual(new object[] { low, high }, sorted.Keys.Cast<object>().ToArray());
        Assert.AreEqual(high, NinoDeserializer.Deserialize<Hashtable>(expected)[low]);
        Assert.AreEqual(high, NinoDeserializer.Deserialize<HybridDictionary>(expected)[low]);
        Assert.AreEqual(high, NinoDeserializer.Deserialize<LegacyMap>(expected).Read(low));

        IOrderedDictionary orderedInterface = ordered;
        IDictionary dictionary = ordered;
        var orderedCopy = NinoDeserializer.Deserialize<IOrderedDictionary>(NinoSerializer.Serialize(orderedInterface));
        CollectionAssert.AreEqual(new object[] { high, low }, orderedCopy.Keys.Cast<object>().ToArray());
        Assert.AreEqual(high, NinoDeserializer.Deserialize<IDictionary>(NinoSerializer.Serialize(dictionary))[low]);

        var readOnly = new System.Collections.Specialized.OrderedDictionary().AsReadOnly();
        NinoDeserializer.Deserialize(expected, ref readOnly);
        Assert.IsTrue(readOnly.IsReadOnly);
        Assert.AreEqual(high, readOnly[low]);

        var entry = new DictionaryEntry(low, high);
        CollectionAssert.AreEqual(NinoSerializer.Serialize(pairs[1]), NinoSerializer.Serialize(entry));
        Assert.AreEqual(low, NinoDeserializer.Deserialize<DictionaryEntry>(NinoSerializer.Serialize(entry)).Key);
    }

    [TestMethod]
    public void StringCollectionsPreserveNullAndRepeatedValuesAndUseExistingFraming()
    {
        string[] items = { "", null, "é😀", "item" };
        var strings = new StringCollection();
        strings.AddRange(items);
        var expected = NinoSerializer.Serialize(items);
        CollectionAssert.AreEqual(expected, NinoSerializer.Serialize(strings));
        var original = strings;
        NinoDeserializer.Deserialize(expected, ref strings);
        Assert.AreSame(original, strings);
        CollectionAssert.AreEqual(items, strings.Cast<string>().ToArray());

        var map = new StringDictionary { { "MiXeD", null } };
        var mapBytes = NinoSerializer.Serialize(new[] { new KeyValuePair<string, string>("mixed", null) });
        CollectionAssert.AreEqual(mapBytes, NinoSerializer.Serialize(map));
        var result = NinoDeserializer.Deserialize<StringDictionary>(mapBytes);
        Assert.IsTrue(result.ContainsKey("MIXED"));
        Assert.IsNull(result["mixed"]);

        var names = new NameValueCollection();
        names.Add(null, "α");
        names.Add(null, "α");
        names.Add("NoValues", null);
        names.Set("LeadingNull", null);
        names.Add("LeadingNull", "a,b");
        var namedPairs = new[]
        {
            new KeyValuePair<string, string[]>(null, new[] { "α", "α" }),
            new KeyValuePair<string, string[]>("NoValues", null),
            new KeyValuePair<string, string[]>("LeadingNull", new[] { null, "a,b" }),
        };
        var namedBytes = NinoSerializer.Serialize(namedPairs);
        CollectionAssert.AreEqual(namedBytes, NinoSerializer.Serialize(names));
        var copy = NinoDeserializer.Deserialize<NameValueCollection>(namedBytes);
        CollectionAssert.AreEqual(names.AllKeys, copy.AllKeys);
        CollectionAssert.AreEqual(names.GetValues((string)null), copy.GetValues((string)null));
        CollectionAssert.AreEqual(names.GetValues("LeadingNull"), copy.GetValues("leadingnull"));
        Assert.IsNull(copy.GetValues("NoValues"));
    }

    [TestMethod]
    public void ReuseKeepsTheDestinationComparerAndTruncationLeavesItIntact()
    {
        var map = new Hashtable(new ParityComparer()) { { new LegacyKey(3), new LegacyKey(4) } };
        var original = map;
        var source = new Hashtable { { new LegacyKey(7), new LegacyKey(5) } };
        var bytes = NinoSerializer.Serialize(source);
        Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(bytes[..^1], ref map));
        Assert.AreSame(original, map);
        Assert.AreEqual(new LegacyKey(4), map[new LegacyKey(1)]);
        NinoDeserializer.Deserialize(bytes, ref map);
        Assert.AreSame(original, map);
        Assert.AreEqual(new LegacyKey(5), map[new LegacyKey(3)]);

        var names = new NameValueCollection(StringComparer.Ordinal) { { "a", "old" } };
        var sourceNames = new NameValueCollection(StringComparer.Ordinal) { { "a", "new" }, { "A", "upper" } };
        var named = NinoSerializer.Serialize(sourceNames);
        Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(named[..^1], ref names));
        Assert.AreEqual("old", names["a"]);
        NinoDeserializer.Deserialize(named, ref names);
        Assert.AreEqual("new", names["a"]);
        Assert.AreEqual("upper", names["A"]);

        var duplicate = new[] { new KeyValuePair<string, string>("É", "one"),
            new KeyValuePair<string, string>("é", "two") };
        var strings = new StringDictionary { { "original", "first" } };
        var duplicateBytes = NinoSerializer.Serialize(duplicate);
        Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(duplicateBytes, ref strings));
        Assert.AreEqual("first", strings["ORIGINAL"]);
    }

    [TestMethod]
    public void RejectedLegacyMapCommitsNeverLeaveAPrefix()
    {
        var pairs = new[] { new KeyValuePair<object, object>(new LegacyKey(1), null),
            new KeyValuePair<object, object>(new LegacyKey(2), null),
            new KeyValuePair<object, object>(new LegacyKey(3), null) };
        var map = new Hashtable(new ParityComparer());
        var data = NinoSerializer.Serialize(pairs);
        Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(data, ref map));
        Assert.AreEqual(0, map.Count);

        var names = new NameValueCollection(StringComparer.OrdinalIgnoreCase);
        var repeated = NinoSerializer.Serialize(new[] { new KeyValuePair<string, string[]>("A", new[] { "one" }),
            new KeyValuePair<string, string[]>("a", new[] { "two" }) });
        Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(repeated, ref names));
        Assert.AreEqual(0, names.Count);

        var sorted = new SortedList { { new LegacyKey(0), null } };
        var unsorted = NinoSerializer.Serialize(new[] { pairs[2], pairs[0], pairs[2] });
        Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(unsorted, ref sorted));
        Assert.AreEqual(1, sorted.Count);
        Assert.IsTrue(sorted.ContainsKey(new LegacyKey(0)));
    }

    [TestMethod]
    public void HostileLengthsAndHashFloodsAreRejectedBeforeClearingTheTarget()
    {
        byte[] impossible = BitConverter.GetBytes(int.MaxValue);
        Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<ArrayList>(impossible));
        Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<StringCollection>(impossible));
        Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<NameValueCollection>(impossible));
        Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<StringDictionary>(impossible));
        Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<Hashtable>(impossible));

        int count = NinoSettings.DefaultMaxHashCollisions + 2;
        var pairs = Enumerable.Range(0, count).Select(i =>
            new KeyValuePair<object, object>(new LegacyKey(i * 2), null)).ToArray();
        var bytes = NinoSerializer.Serialize(pairs);
        var map = new Hashtable(new ParityComparer()) { { new LegacyKey(3), new LegacyKey(5) } };
        var exception = Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(bytes, ref map));
        StringAssert.Contains(exception.Message, nameof(NinoSettings.MaxHashCollisions));
        Assert.AreEqual(1, map.Count);
        Assert.AreEqual(new LegacyKey(5), map[new LegacyKey(1)]);

        var healthy = Enumerable.Range(0, count).Select(i =>
            new KeyValuePair<object, object>(new LegacyKey(i), null)).ToArray();
        var healthyBytes = NinoSerializer.Serialize(healthy);
        Assert.AreEqual(count, NinoDeserializer.Deserialize<Hashtable>(healthyBytes).Count);

        var incomparable = new[] { new KeyValuePair<object, object>(new LegacyKey(1), null),
            new KeyValuePair<object, object>(new LegacyValue(), null) };
        var incomparableBytes = NinoSerializer.Serialize(incomparable);
        Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<SortedList>(incomparableBytes));
    }

    [TestMethod]
    public void LargeRunsKeepTheLegacyStorageSemantics()
    {
        int count = NinoSettings.DefaultMaxHashCollisions + 8;
        var reverse = Enumerable.Range(0, count).Reverse().Select(i =>
            new KeyValuePair<object, object>(new LegacyKey(i), null)).ToArray();
        var bytes = NinoSerializer.Serialize(reverse);

        var list = new ListDictionary(Comparer.Default) { { new LegacyKey(-1), null } };
        var old = list;
        var enumerator = list.GetEnumerator();
        Assert.IsTrue(enumerator.MoveNext());
        NinoDeserializer.Deserialize(bytes, ref list);
        Assert.AreSame(old, list);
        Assert.ThrowsExactly<InvalidOperationException>(() => enumerator.MoveNext());
        CollectionAssert.AreEqual(reverse.Select(p => p.Key).ToArray(), list.Keys.Cast<object>().ToArray());
        var sorted = NinoDeserializer.Deserialize<SortedList>(bytes);
        CollectionAssert.AreEqual(reverse.Reverse().Select(p => p.Key).ToArray(), sorted.Keys.Cast<object>().ToArray());
        Assert.AreEqual(count, NinoDeserializer.Deserialize<LegacyMap>(bytes).Count);
        Assert.AreEqual(count, NinoDeserializer.Deserialize<HybridDictionary>(bytes).Count);
        Assert.AreEqual(count, NinoDeserializer.Deserialize<System.Collections.Specialized.OrderedDictionary>(bytes).Count);

        var names = new NameValueCollection();
        var strings = new StringDictionary();
        for (int i = 0; i < count; i++)
        {
            string key = "name" + i;
            names.Add(key, "value");
            strings.Add(key, "value");
        }
        Assert.AreEqual(count, NinoDeserializer.Deserialize<NameValueCollection>(NinoSerializer.Serialize(names)).Count);
        Assert.AreEqual(count, NinoDeserializer.Deserialize<StringDictionary>(NinoSerializer.Serialize(strings)).Count);
    }

    [TestMethod]
    public void PackedLegacyValuesKeepTheirExistingWireFormats()
    {
        var vector = new BitVector32(unchecked((int)0x89ABCDEF));
        CollectionAssert.AreEqual(NinoSerializer.Serialize(vector.Data), NinoSerializer.Serialize(vector));
        Assert.AreEqual(vector, NinoDeserializer.Deserialize<BitVector32>(NinoSerializer.Serialize(vector)));

        var section = BitVector32.CreateSection(63, BitVector32.CreateSection(255));
        Assert.AreEqual(section, NinoDeserializer.Deserialize<BitVector32.Section>(NinoSerializer.Serialize(section)));

        var bits = new BitArray(new[] { true, false, true, false, false, false, false, true, true });
        CollectionAssert.AreEqual(new byte[] { 9, 0, 0, 0, 0x85, 1 }, NinoSerializer.Serialize(bits));
        CollectionAssert.AreEqual(bits.Cast<bool>().ToArray(),
            NinoDeserializer.Deserialize<BitArray>(NinoSerializer.Serialize(bits)).Cast<bool>().ToArray());
    }

    private sealed class ParityComparer : IEqualityComparer
    {
        public new bool Equals(object left, object right) =>
            ReferenceEquals(left, right) || left is LegacyKey a && right is LegacyKey b && (a.Value & 1) == (b.Value & 1);

        public int GetHashCode(object value) => ((LegacyKey)value).Value & 1;
    }
}

public sealed class LegacyList : CollectionBase
{
    protected override void OnValidate(object value) { }
}

public sealed class LegacyMap : DictionaryBase
{
    public object Read(object key) => Dictionary[key];
}

[NinoType]
public sealed class LegacyKey : IComparable
{
    public int Value;

    public LegacyKey() { }
    public LegacyKey(int value) => Value = value;
    public int CompareTo(object other) => other is LegacyKey key
        ? Value.CompareTo(key.Value) : throw new ArgumentException("Incompatible key.", nameof(other));
    public override bool Equals(object other) => other is LegacyKey key && key.Value == Value;
    public override int GetHashCode() => Value;
}

[NinoType]
public sealed class LegacyValue { }
