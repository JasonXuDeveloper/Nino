using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;
using Nino.Core.Internal;
using Nino.Immutable;

#nullable disable
namespace Nino.UnitTests;

/// <summary>
/// Collections that keep each element in a node of its own write what an array of their elements writes, for each kind
/// of element another form of the write takes, at every number of elements where a write changes its form; and read it
/// back into nodes the collection goes on with.
/// </summary>
[TestClass]
public class NodeCollectionFastPathTests
{
    // Around a round of a chain written from its end (4), the least for a row (8), a row (16), the longest such chain
    // that is counted first (32), its rows of elements with references (32 each, 16 wide ones) up to the last one on the
    // stack (128), what its one row of values holds (128 of 16 bytes, 256 of 8, 512 int), and a chunk of the gather.
    private static readonly int[] Counts =
    {
        0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 15, 16, 17, 31, 32, 33, 47, 48, 49, 63, 64, 65, 95, 96, 97, 127, 128, 129, 255, 256,
        257, 511, 512, 513, 818, 819, 820, 1023, 1024, 1025, 2047, 2048, 2049, 4500
    };

    [TestMethod]
    public void ElementsAreWrittenInOrder()
    {
        Elements<int, UnmanagedFormatter<int>>(i => i * 31);
        Elements<Guid, UnmanagedFormatter<Guid>>(Id);
        Elements<int?, UnmanagedNullableFormatter<int>>(i => i % 3 == 0 ? null : i);
        Elements<Guid?, UnmanagedNullableFormatter<Guid>>(i => i % 3 == 0 ? null : Id(i));
        Elements<DateTimeOffset, DateTimeOffsetFormatter>(Time);
        // Blocks: with padding, and two wider than the values of a stack that go into a row.
        Elements<(byte, long), ValueTupleFormatter<byte, long, UnmanagedFormatter<byte>, UnmanagedFormatter<long>>>(i =>
            ((byte)i, -i));
        Elements<(Guid, Guid, Guid, Guid), ValueTupleFormatter<Guid, Guid, Guid, Guid, UnmanagedFormatter<Guid>,
            UnmanagedFormatter<Guid>, UnmanagedFormatter<Guid>, UnmanagedFormatter<Guid>>>(i =>
            (Id(i), Id(-i), Id(i * 3), Id(~i)));
        Elements<(decimal, decimal, decimal, decimal, decimal),
            ValueTupleFormatter<decimal, decimal, decimal, decimal, decimal, UnmanagedFormatter<decimal>,
                UnmanagedFormatter<decimal>, UnmanagedFormatter<decimal>, UnmanagedFormatter<decimal>,
                UnmanagedFormatter<decimal>>>(i => (i, i + 1, i + 2, i + 3, -i));
        Elements<(int, int?), ValueTupleFormatter<int, int?, UnmanagedFormatter<int>, UnmanagedNullableFormatter<int>>>(i =>
            (i, i % 3 == 0 ? null : -i));
        Elements<string, StringFormatter>(Text);
        Elements<(int, string), ValueTupleFormatter<int, string, UnmanagedFormatter<int>, StringFormatter>>(i => (i, Text(i)));
        Elements<(string, int?), ValueTupleFormatter<string, int?, StringFormatter, UnmanagedNullableFormatter<int>>>(i =>
            (Text(i), i % 3 == 0 ? null : -i));
        Elements<NamedItem, NinoGen.Nino_UnitTests_NamedItemFormatter>(i => new NamedItem { Id = i, Name = Text(i) });
        // Of these no whole number of the rows that fill it goes into a chunk of the gather.
        Elements<(Guid, string), ValueTupleFormatter<Guid, string, UnmanagedFormatter<Guid>, StringFormatter>>(i =>
            (Id(i), Text(i)));
        // Two wide ones, of which a row takes fewer, and one wider than a row takes.
        Elements<(decimal, decimal, decimal, decimal, string),
            ValueTupleFormatter<decimal, decimal, decimal, decimal, string, UnmanagedFormatter<decimal>,
                UnmanagedFormatter<decimal>, UnmanagedFormatter<decimal>, UnmanagedFormatter<decimal>, StringFormatter>>(i =>
            (i, i + 1, i + 2, i + 3, Text(i)));
        Elements<WideItem, NinoGen.Nino_UnitTests_WideItemFormatter>(i => new WideItem { A = i, D = -i, Name = Text(i), E = i });
        Elements<WidestItem, NinoGen.Nino_UnitTests_WidestItemFormatter>(i => new WidestItem { A = Id(i), H = Id(-i), Name = Text(i) });
        Elements<TaggedNote, NinoGen.Nino_UnitTests_TaggedNoteFormatter>(i => i % 7 == 3 ? null : Note(i));
        Elements<InlineNote, NinoGen.Nino_UnitTests_InlineNoteFormatter>(i =>
            i % 7 == 3 ? null : i % 5 == 2 ? Note(i) : new InlineNote { Id = i, Text = Text(i) });
    }

    [TestMethod]
    public void ElementsAreReadIntoTheirNodes()
    {
        Reads<int, UnmanagedFormatter<int>>(i => i * 31);
        Reads<Guid, UnmanagedFormatter<Guid>>(Id);
        Reads<Guid?, UnmanagedNullableFormatter<Guid>>(i => i % 3 == 0 ? null : Id(i));
        Reads<DateTimeOffset, DateTimeOffsetFormatter>(Time);
        Reads<string, StringFormatter>(Text);
        Reads<(int, string), ValueTupleFormatter<int, string, UnmanagedFormatter<int>, StringFormatter>>(i => (i, Text(i)));
        Reads<InlineNote, NinoGen.Nino_UnitTests_InlineNoteFormatter>(i => i % 7 == 3 ? null : Note(i));
    }

    [TestMethod]
    public void SetsAreWrittenInOrder()
    {
        Sets<int, UnmanagedFormatter<int>>(i => i * 31);
        Sets<Guid, UnmanagedFormatter<Guid>>(Id);
        Sets<Guid?, UnmanagedNullableFormatter<Guid>>(i => i == 3 ? null : Id(i));
        Sets<DateTimeOffset, DateTimeOffsetFormatter>(Time);
        Sets<string, StringFormatter>(i => i == 3 ? null : "s" + i);
        Sets<(int, int?), ValueTupleFormatter<int, int?, UnmanagedFormatter<int>, UnmanagedNullableFormatter<int>>>(i =>
            (i, i % 3 == 0 ? null : -i));
        Sets<(int, string), ValueTupleFormatter<int, string, UnmanagedFormatter<int>, StringFormatter>>(i => (i, Text(i)));
    }

    [TestMethod]
    public void PairsAreWrittenInOrder()
    {
        Pairs<int?, UnmanagedNullableFormatter<int>>(i => i % 3 == 0 ? null : i);
        Pairs<Guid?, UnmanagedNullableFormatter<Guid>>(i => i % 3 == 0 ? null : Id(i));
        Pairs<string, StringFormatter>(Text);
        Pairs<(int, int?), ValueTupleFormatter<int, int?, UnmanagedFormatter<int>, UnmanagedNullableFormatter<int>>>(i =>
            (i, i % 3 == 0 ? null : -i));
        Pairs<(int, string), ValueTupleFormatter<int, string, UnmanagedFormatter<int>, StringFormatter>>(i => (i, Text(i)));
        Pairs<(string, string), ValueTupleFormatter<string, string, StringFormatter, StringFormatter>>(i => (Text(i), Text(i + 1)));
        // Keys that take another place at the cursor than an int does.
        Pairs<string, string, StringFormatter, StringFormatter>(i => i.ToString("D4") + Text(i), Text);
        Pairs<string, int?, StringFormatter, UnmanagedNullableFormatter<int>>(i => i.ToString("D4") + Text(i), i =>
            i % 3 == 0 ? null : i);
        Pairs<DateTimeOffset, string, DateTimeOffsetFormatter, StringFormatter>(Time, Text);
    }

    [TestMethod]
    public void SmallTreesOfEveryShapeAreWrittenInOrder()
    {
        Trees<int, UnmanagedFormatter<int>>(i => i * 31);
        Trees<string, StringFormatter>(i => "s" + i);
    }

    [TestMethod]
    public void BucketsOfEqualHashesAreWrittenWhereverTheyLieInASmallTree()
    {
        // The first hash is the root, the others are its leaves, each with a second key of the same hash or without. A
        // long's hash is its halves XORed.
        static long Key(int hash, int other) => (long)other << 32 | (uint)(hash ^ other);
        for (int nodes = 2; nodes <= 3; nodes++)
            for (int more = 0; more < 1 << nodes; more++)
            {
                var set = ImmutableHashSet<long>.Empty;
                var map = ImmutableDictionary<long, int>.Empty;
                foreach (int hash in new[] { 2, 1, 3 }.Take(nodes))
                    Add(Key(hash, 0));
                for (int hash = 1; hash <= nodes; hash++)
                    if ((more >> (hash - 1) & 1) != 0)
                        Add(Key(hash, 1));
                string name = $"{nodes} nodes, more in {Convert.ToString(more, 2)}";
                Same(NinoSerializer.Serialize(set.ToArray()), set,
                    default(ImmutableHashSetFormatter<long, UnmanagedFormatter<long>>), name);
                Same(NinoSerializer.Serialize(map.ToArray()), map,
                    default(ImmutableDictionaryFormatter<long, int, UnmanagedFormatter<long>, UnmanagedFormatter<int>>), name);

                void Add(long key)
                {
                    set = set.Add(key);
                    map = map.Add(key, set.Count);
                }
            }
    }

    [TestMethod]
    public void QueuesAreWrittenFromWhereTheirItemsLie()
    {
        Queues<int, UnmanagedFormatter<int>>(i => i);
        Queues<Guid?, UnmanagedNullableFormatter<Guid>>(i => i % 3 == 0 ? null : Id(i));
        Queues<DateTimeOffset, DateTimeOffsetFormatter>(Time);
        Queues<string, StringFormatter>(Text);
        Queues<(int, string), ValueTupleFormatter<int, string, UnmanagedFormatter<int>, StringFormatter>>(i => (i, Text(i)));
        Queues<InlineNote, NinoGen.Nino_UnitTests_InlineNoteFormatter>(i => i % 7 == 3 ? null : Note(i));
    }

    [TestMethod]
    public void AQueueFilledWhileItIsWrittenHoldsEachItemItCounts()
    {
        Fill<long, UnmanagedFormatter<long>>(i => i + 1, item => item - 1);
        Fill<string, StringFormatter>(i => i.ToString(), long.Parse);
    }

    /// <summary>Threads that add their own numbers in order: a snapshot holds the first ones of each.</summary>
    private static void Fill<T, TFormatter>(Func<int, T> make, Func<T, long> number) where TFormatter : struct, INinoFormatter<T>
    {
        const int threads = 3, each = 20_000;
        var queue = new ConcurrentQueue<T>();
        var adding = Enumerable.Range(0, threads).Select(thread => Task.Run(() =>
        {
            for (int i = 0; i < each; i++)
                queue.Enqueue(make(i * threads + thread));
        })).ToArray();
        bool done;
        do
        {
            done = Task.WhenAll(adding).IsCompleted;
            var next = Enumerable.Range(0, threads).Select(thread => (long)thread).ToArray();
            foreach (var item in NinoDeserializer.Deserialize<T[]>(
                         Written(queue, default(ProducerConsumerFormatter<ConcurrentQueue<T>, T, TFormatter>))))
            {
                long at = number(item);
                Assert.AreEqual(next[at % threads], at);
                next[at % threads] += threads;
            }

            if (done)
                Assert.AreEqual(threads * (long)each * threads + 3, next.Sum());
        } while (!done);
        Task.WaitAll(adding);
    }

    private static void Queues<T, TFormatter>(Func<int, T> make) where TFormatter : struct, INinoFormatter<T>
    {
        // Rings of 32 slots at first, then of twice as many: one written past its end, a first one read to its end, all of
        // them, several, and a long one that starts near its end.
        foreach (var (added, taken, then) in new[]
                 {
                     (20, 15, 20), (32, 32, 0), (33, 32, 0), (33, 33, 0), (33, 33, 40), (1000, 37, 0), (1000, 995, 1018), (5000, 4900, 1500)
                 })
        {
            var queue = new ConcurrentQueue<T>();
            for (int i = 0; i < added; i++)
                queue.Enqueue(make(i));
            for (int i = 0; i < taken; i++)
                Assert.IsTrue(queue.TryDequeue(out _));
            for (int i = 0; i < then; i++)
                queue.Enqueue(make(added + i));
            var left = Items(added + then, make).Skip(taken).ToList();
            string name = $"{typeof(T).Name}s, {added} added, {taken} taken, {then} added";
            Check(name);
            // The write ended the last ring: these items lie in the next one.
            for (int i = 0; i < 40; i++)
            {
                queue.Enqueue(make(i));
                left.Add(make(i));
            }
            Check(name + ", again");

            void Check(string text) => Same(NinoSerializer.Serialize(left.ToArray()), queue,
                default(ProducerConsumerFormatter<ConcurrentQueue<T>, T, TFormatter>), text);
        }
    }

    // Longer than what a loop writes at its cursor too, and not ASCII.
    private static string Text(int i) =>
        i % 7 == 0 ? null
        : i % 5 == 0 ? ""
        : i % 11 == 1 ? new string((char)('a' + i % 26), 20 + i % 90)
        : i % 13 == 2 ? new string('字', i % 50)
        : new string((char)('a' + i % 26), i % 23);

    private static Guid Id(int i) => new Guid(i, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11);

    private static DateTimeOffset Time(int i) =>
        new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.FromMinutes(i % 60)).AddSeconds(i);

    private static TaggedNote Note(int i) => new TaggedNote { Id = i, Text = Text(i), Tag = Text(i + 1) };

    private static T[] Items<T>(int count, Func<int, T> make) => Enumerable.Range(0, count).Select(make).ToArray();

    private static void Elements<T, TFormatter>(Func<int, T> make) where TFormatter : struct, INinoFormatter<T>
    {
        // A chunk of the gather too, alone and behind what a chain written from its end keeps on the stack: 64, 96 or 128
        // elements with references, or 2 KB of values.
        var chunks = new[] { 0, 64, 96, 128, 256, 512 }
            .SelectMany(stacked => Enumerable.Range(NinoGather<T>.Length + stacked - 1, 3));
        foreach (int count in Counts.Union(chunks))
        {
            var items = Items(count, make);
            byte[] expected = NinoSerializer.Serialize(items);
            string name = $"{count} {typeof(T).Name}";
            Same(expected, new LinkedList<T>(items), default(CollectionFormatter<LinkedList<T>, T, TFormatter>), name);
            Same(expected, new ConcurrentQueue<T>(items), default(ProducerConsumerFormatter<ConcurrentQueue<T>, T, TFormatter>), name);
            Same(expected, new ConcurrentStack<T>(items), default(ConcurrentStackFormatter<T, TFormatter>), name);
            var bag = new ConcurrentBag<T>(items);
            Same(NinoSerializer.Serialize(bag.Reverse().ToArray()), bag,
                default(ProducerConsumerFormatter<ConcurrentBag<T>, T, TFormatter>), name);
            Same(expected, ImmutableList.CreateRange(items), default(ImmutableListFormatter<T, TFormatter>), name);
            Same(expected, ImmutableStack.CreateRange(items), default(ImmutableStackFormatter<T, TFormatter>), name);
            Same(expected, ImmutableQueue.CreateRange(items), default(ImmutableQueueFormatter<T, TFormatter>), name);

            // A queue's second chain, before and after an enumeration has turned it round.
            var queue = ImmutableQueue.CreateRange(items.Take(count / 3));
            foreach (var item in items.Skip(count / 3))
                queue = queue.Enqueue(item);
            Same(expected, queue, default(ImmutableQueueFormatter<T, TFormatter>), name + ", queued");
            Same(expected, queue, default(ImmutableQueueFormatter<T, TFormatter>), name + ", queued, again");
        }
    }

    private static void Reads<T, TFormatter>(Func<int, T> make) where TFormatter : struct, INinoFormatter<T>
    {
        // 1024 ends with a part of the chunk that slots and tuples with strings are read through, 1025 begins one more.
        foreach (int count in new[] { 0, 1, 2, 33, 1024, 1025, 4500 })
        {
            var items = Items(count, make);
            var next = make(count + 1);
            byte[] data = NinoSerializer.Serialize(items);
            var backwards = items.Reverse().ToArray();
            string name = $"{count} {typeof(T).Name}";

            var list = Read<LinkedList<T>, CollectionFormatter<LinkedList<T>, T, TFormatter>>(data);
            Holds(items, list, name);
            Assert.AreEqual(count, list.Count, name);
            list.AddLast(next);
            list.RemoveFirst();
            Holds(items.Append(next).Skip(1), list, name);

            var queue = Read<ConcurrentQueue<T>, ProducerConsumerFormatter<ConcurrentQueue<T>, T, TFormatter>>(data);
            Holds(items, queue, name);
            Assert.AreEqual(count, queue.Count, name);
            queue.Enqueue(next);
            Assert.IsTrue(queue.TryDequeue(out _), name);
            Holds(items.Append(next).Skip(1), queue, name);

            var stack = Read<ConcurrentStack<T>, ConcurrentStackFormatter<T, TFormatter>>(data);
            Holds(backwards, stack, name);
            Assert.AreEqual(count, stack.Count, name);
            stack.Push(next);
            Holds(backwards.Prepend(next), stack, name);

            var bag = Read<ConcurrentBag<T>, ProducerConsumerFormatter<ConcurrentBag<T>, T, TFormatter>>(data);
            Holds(backwards, bag, name);
            Assert.AreEqual(count, bag.Count, name);
            bag.Add(next);
            Holds(backwards.Prepend(next), bag, name);

            var pushed = Read<ImmutableStack<T>, ImmutableStackFormatter<T, TFormatter>>(data);
            Holds(backwards, pushed, name);
            Holds(backwards.Prepend(next), pushed.Push(next), name);
            Holds(backwards.Prepend(next).Skip(2), count == 0 ? pushed : pushed.Pop(), name);

            var queued = Read<ImmutableQueue<T>, ImmutableQueueFormatter<T, TFormatter>>(data);
            Holds(items, queued, name);
            Holds(items.Append(next), queued.Enqueue(next), name);
            Holds(items.Append(next).Skip(1), queued.Enqueue(next).Dequeue(), name);
            if (count == 0)
            {
                Assert.AreSame(ImmutableStack<T>.Empty, pushed);
                Assert.AreSame(ImmutableQueue<T>.Empty, queued);
                continue;
            }

            // Without its last byte.
            var cut = data.Take(data.Length - 1).ToArray();
            Assert.ThrowsExactly<NinoDataException>(() => Read<ImmutableStack<T>, ImmutableStackFormatter<T, TFormatter>>(cut), name);
            Assert.ThrowsExactly<NinoDataException>(() => Read<ImmutableQueue<T>, ImmutableQueueFormatter<T, TFormatter>>(cut), name);
        }

        byte[] none = NinoSerializer.Serialize<T[]>(null);
        Assert.IsNull(Read<ImmutableStack<T>, ImmutableStackFormatter<T, TFormatter>>(none));
        Assert.IsNull(Read<ImmutableQueue<T>, ImmutableQueueFormatter<T, TFormatter>>(none));
    }

    private static void Holds<T>(IEnumerable<T> expected, IEnumerable<T> items, string name) =>
        CollectionAssert.AreEqual(NinoSerializer.Serialize(expected.ToArray()), NinoSerializer.Serialize(items.ToArray()),
            $"{items.GetType().Name} of {name}");

    private static TCollection Read<TCollection, TFormatter>(byte[] data)
        where TFormatter : struct, INinoFormatter<TCollection>
    {
        var reader = new Reader(data);
        TCollection value = default;
        default(TFormatter).Deserialize(ref reader, ref value);
        Assert.AreEqual(0, reader.Remaining);
        return value;
    }

    private static void Sets<T, TFormatter>(Func<int, T> make) where TFormatter : struct, INinoFormatter<T>
    {
        foreach (int count in Counts)
        {
            var items = Items(count, make);
            string name = $"{count} {typeof(T).Name}";
            var sorted = new SortedSet<T>(items);
            byte[] expected = NinoSerializer.Serialize(sorted.ToArray());
            Same(expected, sorted, default(CollectionFormatter<SortedSet<T>, T, TFormatter>), name);
            Same(expected, ImmutableSortedSet.CreateRange(items), default(ImmutableSortedSetFormatter<T, TFormatter>), name);
            var hashed = ImmutableHashSet.CreateRange(items);
            Same(NinoSerializer.Serialize(hashed.ToArray()), hashed, default(ImmutableHashSetFormatter<T, TFormatter>), name);
        }
    }

    private static void Pairs<TValue, TFormatter>(Func<int, TValue> make)
        where TFormatter : struct, INinoFormatter<TValue> =>
        Pairs<int, TValue, UnmanagedFormatter<int>, TFormatter>(i => i * 5 - 7, make);

    private static void Pairs<TKey, TValue, TKeyFormatter, TFormatter>(Func<int, TKey> key, Func<int, TValue> make)
        where TKeyFormatter : struct, INinoFormatter<TKey>
        where TFormatter : struct, INinoFormatter<TValue>
    {
        foreach (int count in Counts)
        {
            var pairs = Items(count, i => new KeyValuePair<TKey, TValue>(key(i), make(i)));
            string name = $"{count} {typeof(TKey).Name}, {typeof(TValue).Name}";
            var map = pairs.ToDictionary(pair => pair.Key, pair => pair.Value);
            var sorted = new SortedDictionary<TKey, TValue>(map);
            byte[] expected = NinoSerializer.Serialize(sorted.ToArray());
            Same(expected, sorted,
                default(DictionaryLikeFormatter<SortedDictionary<TKey, TValue>, TKey, TValue, TKeyFormatter, TFormatter>), name);
            Same(expected, new SortedList<TKey, TValue>(map),
                default(DictionaryLikeFormatter<SortedList<TKey, TValue>, TKey, TValue, TKeyFormatter, TFormatter>), name);
            Same(expected, ImmutableSortedDictionary.CreateRange(pairs),
                default(ImmutableSortedDictionaryFormatter<TKey, TValue, TKeyFormatter, TFormatter>), name);
            var concurrent = new ConcurrentDictionary<TKey, TValue>(map);
            Same(NinoSerializer.Serialize(concurrent.ToArray()), concurrent,
                default(DictionaryLikeFormatter<ConcurrentDictionary<TKey, TValue>, TKey, TValue, TKeyFormatter, TFormatter>), name);
            var hashed = ImmutableDictionary.CreateRange(pairs);
            Same(NinoSerializer.Serialize(hashed.ToArray()), hashed,
                default(ImmutableDictionaryFormatter<TKey, TValue, TKeyFormatter, TFormatter>), name);
        }
    }

    private static void Trees<T, TFormatter>(Func<int, T> make) where TFormatter : struct, INinoFormatter<T>
    {
        for (int count = 1; count <= 6; count++)
        {
            byte[] items = NinoSerializer.Serialize(Items(count, make));
            byte[] pairs = NinoSerializer.Serialize(Items(count, i => new KeyValuePair<int, T>(i, make(i))));
            foreach (int[] order in Orders(count))
            {
                string name = $"{typeof(T).Name}s added as {string.Join(" ", order)}";
                var set = new SortedSet<T>();
                var map = new SortedDictionary<int, T>();
                var list = ImmutableList<T>.Empty;
                var sorted = ImmutableSortedSet<T>.Empty;
                var hashed = ImmutableHashSet<T>.Empty;
                var sortedMap = ImmutableSortedDictionary<int, T>.Empty;
                var hashedMap = ImmutableDictionary<int, T>.Empty;
                for (int at = 0; at < count; at++)
                {
                    int i = order[at];
                    var item = make(i);
                    set.Add(item);
                    map.Add(i, item);
                    list = list.Insert(order.Take(at).Count(other => other < i), item);
                    sorted = sorted.Add(item);
                    hashed = hashed.Add(item);
                    sortedMap = sortedMap.Add(i, item);
                    hashedMap = hashedMap.Add(i, item);
                }

                Same(items, set, default(CollectionFormatter<SortedSet<T>, T, TFormatter>), name);
                Same(items, list, default(ImmutableListFormatter<T, TFormatter>), name);
                Same(items, sorted, default(ImmutableSortedSetFormatter<T, TFormatter>), name);
                Same(NinoSerializer.Serialize(hashed.ToArray()), hashed, default(ImmutableHashSetFormatter<T, TFormatter>), name);
                Same(pairs, map,
                    default(DictionaryLikeFormatter<SortedDictionary<int, T>, int, T, UnmanagedFormatter<int>, TFormatter>), name);
                Same(pairs, sortedMap, default(ImmutableSortedDictionaryFormatter<int, T, UnmanagedFormatter<int>, TFormatter>), name);
                Same(pairs, hashedMap, default(ImmutableDictionaryFormatter<int, T, UnmanagedFormatter<int>, TFormatter>), name);
            }
        }
    }

    /// <summary>Every order of the numbers below <paramref name="count"/>.</summary>
    private static IEnumerable<int[]> Orders(int count) => count == 0
        ? new[] { Array.Empty<int>() }
        : Orders(count - 1).SelectMany(order => Enumerable.Range(0, count)
            .Select(at => order.Take(at).Append(count - 1).Concat(order.Skip(at)).ToArray()));

    private static void Same<T, TFormatter>(byte[] expected, T value, TFormatter formatter, string name)
        where TFormatter : struct, INinoFormatter<T> =>
        CollectionAssert.AreEqual(expected, Written(value, formatter), $"{typeof(T).Name} of {name}");

    private static byte[] Written<T, TFormatter>(T value, TFormatter formatter) where TFormatter : struct, INinoFormatter<T>
    {
        using var buffer = new NinoArrayBufferWriter();
        var writer = new Writer(buffer);
        formatter.Serialize(value, ref writer);
        writer.Flush();
        return buffer.WrittenSpan.ToArray();
    }
}
