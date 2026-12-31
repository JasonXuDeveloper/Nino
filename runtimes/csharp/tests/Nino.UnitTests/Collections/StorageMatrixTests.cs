using System;
using System.Buffers;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;
#if NET8_0_OR_GREATER && !NINO_CORE_NETSTANDARD
using System.Collections.Frozen;
#endif

#nullable disable
namespace Nino.UnitTests;

[TestClass]
public class StorageMatrixTests
{
    private static readonly Dictionary<string, Type> Kinds = new()
    {
        ["Int32"] = typeof(int),
        [nameof(MatrixManaged)] = typeof(MatrixManaged),
        [nameof(MatrixSealed)] = typeof(MatrixSealed),
        [nameof(MatrixBase)] = typeof(MatrixBase),
        ["String"] = typeof(string),
        ["NullableInt32"] = typeof(int?),
    };

    public static IEnumerable<object[]> Cases()
    {
        // MSTest must be able to serialize each row during test discovery for the shard counts to agree.
        yield return new object[] { nameof(LegacyAndPacked), "" };
        foreach (var kind in Kinds.Keys)
            yield return new object[] { kind, "" };
        foreach (var key in Kinds.Keys)
        foreach (var value in Kinds.Keys)
            yield return new object[] { key, value };
    }

    [TestMethod]
    [DynamicData(nameof(Cases))]
    public void StorageMatrix(string element, string value)
    {
        var matrix = new Matrix();
        if (element == nameof(LegacyAndPacked))
            LegacyAndPacked(matrix);
        else
        {
            bool sequence = value.Length == 0;
            var method = typeof(StorageMatrixTests).GetMethod(sequence ? nameof(Sequences) : nameof(Maps),
                BindingFlags.NonPublic | BindingFlags.Static);
            var types = sequence ? new[] { Kinds[element] } : new[] { Kinds[element], Kinds[value] };
            method.MakeGenericMethod(types).Invoke(null, new object[] { matrix });
        }
        Assert.AreEqual("", string.Join("\n", matrix.Failures));
    }

    private static void Sequences<T>(Matrix matrix)
    {
        var items = new[] { Item<T>(1), Item<T>(2), Item<T>(3) };
        if (!typeof(T).IsValueType || Nullable.GetUnderlyingType(typeof(T)) != null)
            items[1] = default;
        var seed = new[] { Item<T>(9) };

        void Sequence<C>(Func<T[], C> create, Func<C, IEnumerable<T>> elements, bool reuse = false,
            bool unordered = false, bool reverseWire = false)
        {
            matrix.Check(typeof(C).Name, () =>
            {
                var source = create(items);
                var expected = elements(source).ToArray();
                Verify(source, create(seed), c => Stamp(elements(c), unordered), reuse,
                    Encode(reverseWire ? expected.Reverse().ToArray() : expected));
            });
        }

        void EnumerableSequence<C>(Func<T[], C> create, bool reuse = false, bool unordered = false,
            bool reverseWire = false) where C : IEnumerable<T> =>
            Sequence(create, static value => value, reuse, unordered, reverseWire);

        matrix.Check("SZ array", () =>
            Verify(items, new T[items.Length], xs => Stamp(xs), true));
        EnumerableSequence(static xs => new List<T>(xs), reuse: true);
        EnumerableSequence(static xs => new LinkedList<T>(xs), reuse: true);
        EnumerableSequence(static xs => new Queue<T>(xs), reuse: true);
        EnumerableSequence(static xs => new Stack<T>(xs), reuse: true, reverseWire: true);
        EnumerableSequence(static xs => new HashSet<T>(xs), reuse: true, unordered: true);
        EnumerableSequence(static xs => new SortedSet<T>(xs), reuse: true);
        EnumerableSequence(static xs => new Collection<T>(xs.ToList()), reuse: true);
        EnumerableSequence(static xs => new ObservableCollection<T>(xs), reuse: true);
        EnumerableSequence(static xs => new ReadOnlyCollection<T>(xs));
        EnumerableSequence(static xs => new ReadOnlyObservableCollection<T>(new ObservableCollection<T>(xs)));
        EnumerableSequence(static xs => new ReadOnlyCollectionBuilder<T>(xs), reuse: true);
        EnumerableSequence(static xs => new ArraySegment<T>(xs));
        Sequence(static xs => new Memory<T>(xs), static value => value.ToArray());
        Sequence(static xs => new ReadOnlyMemory<T>(xs), static value => value.ToArray());
        Sequence(static xs => new ReadOnlySequence<T>(xs), static value => value.ToArray());
        Sequence(static xs => Segments(xs), static value => value.ToArray());
        EnumerableSequence<IEnumerable<T>>(static xs => new List<T>(xs), reuse: true);
        EnumerableSequence<ICollection<T>>(static xs => new List<T>(xs), reuse: true);
        EnumerableSequence<IList<T>>(static xs => new List<T>(xs), reuse: true);
        EnumerableSequence<IReadOnlyCollection<T>>(static xs => new List<T>(xs), reuse: true);
        EnumerableSequence<IReadOnlyList<T>>(static xs => new List<T>(xs), reuse: true);
        EnumerableSequence<ISet<T>>(static xs => new HashSet<T>(xs), reuse: true, unordered: true);
        EnumerableSequence(static xs => new ConcurrentQueue<T>(xs), reuse: true);
        EnumerableSequence(static xs => new ConcurrentStack<T>(xs), reuse: true, reverseWire: true);
        EnumerableSequence(static xs => new ConcurrentBag<T>(xs), reuse: true, unordered: true, reverseWire: true);
        Sequence(static xs => new BlockingCollection<T>(new ConcurrentQueue<T>(xs)), static value => value.ToArray());
        EnumerableSequence<IProducerConsumerCollection<T>>(static xs => new ConcurrentQueue<T>(xs), reuse: true);
#if NET8_0_OR_GREATER && !NINO_CORE_NETSTANDARD
        EnumerableSequence<IReadOnlySet<T>>(static xs => new HashSet<T>(xs), reuse: true, unordered: true);
        EnumerableSequence(static xs => xs.ToFrozenSet(), unordered: true);
#endif
#if NET10_0_OR_GREATER && !NINO_CORE_NETSTANDARD
        EnumerableSequence(static xs => new ReadOnlySet<T>(new HashSet<T>(xs)), unordered: true);
#endif
        EnumerableSequence(static xs => ImmutableArray.CreateRange(xs));
        EnumerableSequence(static xs => ImmutableList.CreateRange(xs));
        EnumerableSequence(static xs => ImmutableHashSet.CreateRange(xs), unordered: true);
        EnumerableSequence(static xs => ImmutableSortedSet.CreateRange(xs));
        EnumerableSequence(static xs => ImmutableQueue.CreateRange(xs));
        EnumerableSequence(static xs => ImmutableStack.CreateRange(xs), reverseWire: true);
        EnumerableSequence<IImmutableList<T>>(static xs => ImmutableList.CreateRange(xs));
        EnumerableSequence<IImmutableSet<T>>(static xs => ImmutableHashSet.CreateRange(xs), unordered: true);
        EnumerableSequence<IImmutableQueue<T>>(static xs => ImmutableQueue.CreateRange(xs));
        EnumerableSequence<IImmutableStack<T>>(static xs => ImmutableStack.CreateRange(xs), reverseWire: true);
        EnumerableSequence(static xs => ImmutableArray.CreateRange(xs).ToBuilder());
        EnumerableSequence(static xs => ImmutableList.CreateRange(xs).ToBuilder());
        EnumerableSequence(static xs => ImmutableHashSet.CreateRange(xs).ToBuilder(), unordered: true);
        EnumerableSequence(static xs => ImmutableSortedSet.CreateRange(xs).ToBuilder());

        matrix.Check("jagged array", () => Verify(new[] { items, items[..1] }, new[] { seed, seed },
            xs => string.Join("/", xs.Select(x => Stamp(x))), true));
        matrix.Check("nested list", () => Verify(new List<List<T>> { items.ToList(), items[..1].ToList() },
            new List<List<T>> { seed.ToList() }, xs => string.Join("/", xs.Select(x => Stamp(x))), true));

        for (int rank = 2; rank <= 32; rank++)
        {
            matrix.Check($"rank {rank}", () =>
            {
                var lengths = Enumerable.Repeat(1, rank).ToArray();
                lengths[rank - 1] = items.Length;
                var source = Array.CreateInstance(typeof(T), lengths);
                var indices = new int[rank];
                for (int i = 0; i < items.Length; i++)
                {
                    indices[rank - 1] = i;
                    source.SetValue(items[i], indices);
                }
                var expected = lengths.SelectMany(BitConverter.GetBytes).Concat(Encode(items).Skip(4)).ToArray();
                Verify(source, Array.CreateInstance(typeof(T), lengths), a => Stamp(((Array)a).Cast<T>()),
                    true, expected, source.GetType());
            });
        }
    }

    private static void Maps<K, V>(Matrix matrix)
    {
        var pairs = new[] { Pair(1), Pair(2), Pair(3) };
        if (!typeof(V).IsValueType || Nullable.GetUnderlyingType(typeof(V)) != null)
            pairs[1] = new(pairs[1].Key, default);
        var seed = new[] { Pair(9) };

        static KeyValuePair<K, V> Pair(int n) => new(Item<K>(n), Item<V>(n + 5));
        static Dictionary<K, V> Dictionary(IEnumerable<KeyValuePair<K, V>> xs) =>
            xs.ToDictionary(static p => p.Key, static p => p.Value);

        void Map<C>(Func<KeyValuePair<K, V>[], C> create, bool reuse = false, bool unordered = false)
            where C : IEnumerable<KeyValuePair<K, V>>
        {
            matrix.Check(typeof(C).Name, () =>
            {
                var source = create(pairs);
                Verify(source, create(seed), c => Stamp(c, unordered), reuse, Encode(source.ToArray()));
            });
        }

        void View<C, T>(Func<KeyValuePair<K, V>[], C> create, bool writeOnly = false)
            where C : IEnumerable<T>
        {
            matrix.Check(typeof(C).FullName, () =>
            {
                var source = create(pairs);
                var expected = Encode(source.ToArray());
                if (writeOnly)
                {
                    CollectionAssert.AreEqual(expected, Encode(source));
                    Assert.ThrowsExactly<NotSupportedException>(() => NinoDeserializer.DeserializeBoxed(expected, typeof(C)));
                }
                else
                    Verify(source, create(seed), c => Stamp(c), false, expected);
            });
        }

        Map(static xs => Dictionary(xs), reuse: true);
        Map<IDictionary<K, V>>(static xs => Dictionary(xs), reuse: true);
        Map<IReadOnlyDictionary<K, V>>(static xs => Dictionary(xs), reuse: true);
        Map(static xs => new SortedDictionary<K, V>(Dictionary(xs)), reuse: true);
        Map(static xs => new SortedList<K, V>(Dictionary(xs)), reuse: true);
        Map(static xs => new ConcurrentDictionary<K, V>(xs), reuse: true, unordered: true);
        Map(static xs => new ReadOnlyDictionary<K, V>(Dictionary(xs)));
        Map(static xs => ImmutableDictionary.CreateRange(xs), unordered: true);
        Map(static xs => ImmutableSortedDictionary.CreateRange(xs));
        Map<IImmutableDictionary<K, V>>(static xs => ImmutableDictionary.CreateRange(xs), unordered: true);
        Map(static xs => ImmutableDictionary.CreateRange(xs).ToBuilder(), unordered: true);
        Map(static xs => ImmutableSortedDictionary.CreateRange(xs).ToBuilder());
        View<Dictionary<K, V>.KeyCollection, K>(static xs => Dictionary(xs).Keys);
        View<Dictionary<K, V>.ValueCollection, V>(static xs => Dictionary(xs).Values, writeOnly: true);
        View<SortedDictionary<K, V>.KeyCollection, K>(static xs => new SortedDictionary<K, V>(Dictionary(xs)).Keys);
        View<SortedDictionary<K, V>.ValueCollection, V>(static xs => new SortedDictionary<K, V>(Dictionary(xs)).Values,
            writeOnly: true);
        View<ReadOnlyDictionary<K, V>.KeyCollection, K>(static xs => new ReadOnlyDictionary<K, V>(Dictionary(xs)).Keys);
        View<ReadOnlyDictionary<K, V>.ValueCollection, V>(static xs => new ReadOnlyDictionary<K, V>(Dictionary(xs)).Values,
            writeOnly: true);
#if NET8_0_OR_GREATER && !NINO_CORE_NETSTANDARD
        Map(static xs => xs.ToFrozenDictionary(), unordered: true);
        matrix.Check("PriorityQueue and UnorderedItems", () =>
        {
            var queue = new PriorityQueue<V, K>(pairs.Select(static p => (p.Value, p.Key)));
            var old = new PriorityQueue<V, K>(seed.Select(static p => (p.Value, p.Key)));
            var expected = Encode(queue.UnorderedItems.ToArray());
            Verify(queue, old, q => Stamp(q.UnorderedItems, unordered: true), true, expected);
            Verify(queue.UnorderedItems, old.UnorderedItems, q => Stamp(q, unordered: true), false, expected);
        });
#endif
#if NET10_0_OR_GREATER && !NINO_CORE_NETSTANDARD
        static OrderedDictionary<K, V> Ordered(KeyValuePair<K, V>[] xs)
        {
            var map = new OrderedDictionary<K, V>();
            foreach (var pair in xs)
                map.Add(pair.Key, pair.Value);
            return map;
        }
        Map(static xs => Ordered(xs), reuse: true);
        View<OrderedDictionary<K, V>.KeyCollection, K>(static xs => Ordered(xs).Keys);
        View<OrderedDictionary<K, V>.ValueCollection, V>(static xs => Ordered(xs).Values, writeOnly: true);
#endif

        matrix.Check("dictionary of lists", () =>
        {
            var source = pairs.ToDictionary(static p => p.Key, static p => new List<V> { p.Value, p.Value });
            var old = seed.ToDictionary(static p => p.Key, static p => new List<V> { p.Value });
            Verify(source, old, map => Stamp(map), true, Encode(source.ToArray()));
        });

        matrix.Check("Grouping", () =>
        {
            var source = pairs.ToLookup(_ => pairs[0].Key, static p => p.Value).First();
            var old = seed.ToLookup(static p => p.Key, static p => p.Value).First();
            Verify<IGrouping<K, V>>(source, old, GroupStamp);
        });
        matrix.Check("Lookup", () =>
        {
            var source = pairs.ToLookup(static p => p.Key, static p => p.Value);
            var old = seed.ToLookup(static p => p.Key, static p => p.Value);
            Verify<ILookup<K, V>>(source, old, lookup => string.Join("|", lookup.Select(GroupStamp)));
        });

        static string GroupStamp(IGrouping<K, V> group) => Stamp(new[] { group.Key }) + ":" + Stamp(group);
    }

    private static void LegacyAndPacked(Matrix matrix)
    {
        object[] items = { new LegacyKey(1), null, new LegacyKey(3) };
        object[] seed = { new LegacyKey(9) };
        void Sequence<C>(Func<object[], C> create, bool reverse = false) where C : IEnumerable =>
            matrix.Check(typeof(C).Name, () =>
            {
                var source = create(items);
                var ordered = source.Cast<object>().ToArray();
                Verify(source, create(seed), x => Stamp(x.Cast<object>()), true,
                    Encode(reverse ? ordered.Reverse().ToArray() : ordered));
            });
        Sequence(static xs => new ArrayList(xs));
        Sequence(static xs => new Queue(xs));
        Sequence(static xs => new Stack(xs), reverse: true);
        Sequence<IEnumerable>(static xs => new ArrayList(xs));
        Sequence<ICollection>(static xs => new ArrayList(xs));
        Sequence<IList>(static xs => new ArrayList(xs));
        Sequence(static xs =>
        {
            var list = new LegacyList();
            foreach (var x in xs)
                ((IList)list).Add(x);
            return list;
        });

        var pairs = new[] { new KeyValuePair<object, object>(new LegacyKey(2), null),
            new KeyValuePair<object, object>(new LegacyKey(1), new LegacyKey(3)) };
        void Map<C>(Func<C> create, bool unordered = false) where C : class, IDictionary =>
            matrix.Check(typeof(C).Name, () =>
            {
                var source = create();
                foreach (var p in pairs)
                    source.Add(p.Key, p.Value);
                var old = create();
                old.Add(new LegacyKey(9), null);
                Verify(source, old, m => Stamp(Entries(m), unordered), true, Encode(Entries(source)));
            });
        static KeyValuePair<object, object>[] Entries(IDictionary map) => map.Cast<DictionaryEntry>()
            .Select(static p => new KeyValuePair<object, object>(p.Key, p.Value)).ToArray();

        Map(static () => new Hashtable(), unordered: true);
        Map(static () => new HybridDictionary(), unordered: true);
        Map(static () => new ListDictionary());
        Map(static () => new System.Collections.Specialized.OrderedDictionary());
        Map(static () => new SortedList());
        Map(static () => new LegacyMap());
        Map<IDictionary>(static () => new Hashtable(), unordered: true);
        Map<IOrderedDictionary>(static () => new System.Collections.Specialized.OrderedDictionary());

        matrix.Check("StringCollection", () =>
        {
            var source = new StringCollection { "ascii", "é漢", null };
            Verify(source, new StringCollection { "old" }, x => Stamp(x.Cast<string>()), true,
                Encode(source.Cast<string>().ToArray()));
        });
        matrix.Check("StringDictionary", () =>
        {
            var source = new StringDictionary { { "Mixed", "value" }, { "é", null } };
            static KeyValuePair<string, string>[] Strings(StringDictionary dictionary) => dictionary.Cast<DictionaryEntry>()
                .Select(static p => new KeyValuePair<string, string>((string)p.Key, (string)p.Value)).ToArray();
            Verify(source, new StringDictionary { { "old", "old" } }, x => Stamp(Strings(x), unordered: true),
                true, Encode(Strings(source)));
        });
        matrix.Check("NameValueCollection", () =>
        {
            var source = new NameValueCollection { { null, "value" }, { null, "value" }, { "empty", null } };
            static KeyValuePair<string, string[]>[] Names(NameValueCollection names) =>
                Enumerable.Range(0, names.Count).Select(i =>
                    new KeyValuePair<string, string[]>(names.GetKey(i), names.GetValues(i))).ToArray();
            Verify(source, new NameValueCollection { { "old", "old" } }, x => Stamp(Names(x)),
                true, Encode(Names(source)));
        });
        matrix.Check("StringBuilder", () =>
        {
            var source = new StringBuilder(2).Append("漢").Append(new string('x', 120)).Append("🙂");
            Verify(source, new StringBuilder("old"), x => x.ToString(), true, Encode(source.ToString()));
        });
        matrix.Check("BitArray", () =>
        {
            var source = new BitArray(new[] { true, false, true, false, false, false, false, true, true });
            Verify(source, new BitArray(source.Count), x => Stamp(x.Cast<bool>()),
#if NET10_0_OR_GREATER && !NINO_CORE_NETSTANDARD
                reuse: true,
#endif
                counterpart: new byte[] { 9, 0, 0, 0, 0x85, 1 });
        });
    }

    private static void Verify<C>(C source, C target, Func<C, string> shape, bool reuse = false,
        byte[] counterpart = null, Type declared = null)
    {
        var type = declared ?? typeof(C);
        var bytes = NinoSerializer.SerializeBoxed(source, type);
        if (counterpart != null)
            CollectionAssert.AreEqual(counterpart, bytes, "counterpart bytes");
        var expected = shape(source);
        Assert.AreEqual(expected, shape((C)NinoDeserializer.DeserializeBoxed(bytes, type)), "fresh");
        object existing = target;
        var original = existing;
        NinoDeserializer.DeserializeBoxed(bytes, ref existing, type);
        Assert.AreEqual(expected, shape((C)existing), "existing");
        if (reuse)
            Assert.AreSame(original, existing);
        var truncated = bytes[..^1];
        Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.DeserializeBoxed(truncated, type), "truncated fresh");
        Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.DeserializeBoxed(truncated, ref existing, type),
            "truncated existing");
    }

    private static byte[] Encode<T>(T value) => NinoSerializer.SerializeBoxed(value, typeof(T));

    private static string Stamp<T>(IEnumerable<T> values, bool unordered = false)
    {
        var items = values.Select(value => BitConverter.ToString(Encode(value)));
        return string.Join("|", unordered ? items.OrderBy(static item => item, StringComparer.Ordinal) : items);
    }

    private static T Item<T>(int n)
    {
        object value = typeof(T) == typeof(MatrixManaged) ? new MatrixManaged { Id = n, Text = "managed " + n }
            : typeof(T) == typeof(MatrixSealed) ? new MatrixSealed { Id = n }
            : typeof(T) == typeof(MatrixBase) ? new MatrixLeaf { Id = n, Text = "leaf " + n }
            : typeof(T) == typeof(string) ? "string " + n
            : n;
        return (T)value;
    }

    [TestMethod]
    public void ReadOnlySequenceWriteHandlesOverlappingSegment()
    {
        using var buffer = new NinoArrayBufferWriter(256);
        var payload = Enumerable.Range(1, 96).Select(static i => (byte)i).ToArray();
        var source = buffer.GetMemory(256).Slice(12, payload.Length);
        payload.AsSpan().CopyTo(source.Span);

        var first = new Segment<byte>(new byte[] { 0 });
        var last = first.Append(source);
        var sequence = new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
        var writer = new Writer(buffer);
        default(ReadOnlySequenceFormatter<byte, UnmanagedFormatter<byte>>).Serialize(sequence, ref writer);
        writer.Flush();

        CollectionAssert.AreEqual(new byte[] { 0 }.Concat(payload).ToArray(),
            NinoDeserializer.Deserialize<byte[]>(buffer.WrittenSpan));
    }

    private static ReadOnlySequence<T> Segments<T>(T[] items)
    {
        if (items.Length < 2)
            return new ReadOnlySequence<T>(items);
        var first = new Segment<T>(items.AsMemory(0, 1));
        var last = first.Append(items.AsMemory(1));
        return new ReadOnlySequence<T>(first, 0, last, last.Memory.Length);
    }

    internal sealed class Segment<T> : ReadOnlySequenceSegment<T>
    {
        public Segment(ReadOnlyMemory<T> memory) => Memory = memory;
        public Segment<T> Append(ReadOnlyMemory<T> memory)
        {
            var tail = new Segment<T>(memory) { RunningIndex = RunningIndex + Memory.Length };
            Next = tail;
            return tail;
        }
    }

    private sealed class Matrix
    {
        public readonly List<string> Failures = new();
        public void Check(string name, Action check)
        {
            try { check(); }
            catch (Exception error) { Failures.Add($"{name}: {error.GetType().Name}: {error.Message}"); }
        }
    }
}

[NinoType]
public struct MatrixManaged : IComparable<MatrixManaged>
{
    public int Id;
    public string Text;
    public int CompareTo(MatrixManaged other) => Id.CompareTo(other.Id);
}

[NinoType]
public sealed class MatrixSealed : IComparable<MatrixSealed>
{
    public int Id;
    public int CompareTo(MatrixSealed other) => other is null ? 1 : Id.CompareTo(other.Id);
    public override bool Equals(object obj) => obj is MatrixSealed other && Id == other.Id;
    public override int GetHashCode() => Id;
}

[NinoType]
public abstract class MatrixBase : IComparable<MatrixBase>
{
    public int Id;
    public int CompareTo(MatrixBase other) => other is null ? 1 : Id.CompareTo(other.Id);
    public override bool Equals(object obj) => obj is MatrixBase other && Id == other.Id;
    public override int GetHashCode() => Id;
}

[NinoType]
public sealed class MatrixLeaf : MatrixBase
{
    public string Text;
}
