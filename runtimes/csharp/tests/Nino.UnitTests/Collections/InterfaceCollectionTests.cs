using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;

#nullable disable
namespace Nino.UnitTests;

[NinoType]
public sealed class NestedGroup
{
    public int Id;
    public IReadOnlyCollection<NestedGroup> Children;
}

/// <summary>
/// Collections known by an interface write what an array of their elements writes: the runtime's wrappers the list or the
/// array they lie around, every other one what its CopyTo or its enumerator gives.
/// </summary>
[TestClass]
public class InterfaceCollectionTests
{
    private static readonly int[] Counts = { 0, 1, 4, 9, 300 };

    [TestMethod]
    public void WrappersWriteWhatTheyLieAround()
    {
        Check(i => i * 31);
        Check(i => i % 3 == 0 ? (Guid?)null : new Guid(i, 0, 0, new byte[8]));
        Check(Text);
        Check(i => (i, Text(i)));
        Check(Root);

        static void Check<T>(Func<int, T> create)
        {
            foreach (int count in Counts)
            {
                var items = Enumerable.Range(0, count).Select(create).ToArray();
                var list = new List<T>(count + 3);
                list.AddRange(items);
                byte[] expected = NinoSerializer.Serialize(items);
                CollectionAssert.AreEqual(expected, NinoSerializer.Serialize(items.Select(item => item)), "an iterator");
                Same(expected, new ReadOnlyCollection<T>(items));
                Same(expected, new ReadOnlyCollection<T>(list));
                Same(expected, new Collection<T>(items));
                Same(expected, new Collection<T>(list));
                Same(expected, new ObservableCollection<T>(list));
                Same(expected, new ReadOnlyObservableCollection<T>(new ObservableCollection<T>(list)));
                Same(expected, new ReadOnlyCollection<T>(new Collection<T>(new ReadOnlyCollection<T>(list))));
                Same(expected, new ReadOnlyCollection<T>(new Own<T>(items)));
            }
        }
    }

    [TestMethod]
    public void DerivedWrappersWriteWhatTheyGive()
    {
        foreach (int count in Counts)
        {
            var names = Enumerable.Range(0, count).Select(Text).ToArray();
            Same(NinoSerializer.Serialize(names.Reverse().ToArray()), new Backwards<string>(names));
            var numbers = Enumerable.Range(0, count).ToArray();
            Same(NinoSerializer.Serialize(numbers.Reverse().ToArray()), new Backwards<int>(numbers));
        }
    }

    [TestMethod]
    public void CollectionsThatChangeWhileTheyAreCopiedAreEnumerated()
    {
        Check(i => i * 31);
        Check(Text);
        Check(Root);

        static void Check<T>(Func<int, T> create)
        {
            foreach (int count in new[] { 1, 4, 9, 300 })
            {
                var items = Enumerable.Range(0, count + 1).Select(create).ToArray();
                byte[] fewer = NinoSerializer.Serialize(items.Take(count - 1).ToArray());
                byte[] more = NinoSerializer.Serialize(items);

                var shrinks = new Own<T>(items.Take(count));
                shrinks.OnCopied = () => shrinks.Items.RemoveAt(count - 1);
                CollectionAssert.AreEqual(fewer, NinoSerializer.Serialize<ICollection<T>>(shrinks));
                Same(fewer, shrinks);

                var grows = new Own<T>(items.Take(count));
                grows.OnCopied = () => grows.Items.Add(items[count]);
                CollectionAssert.AreEqual(more, NinoSerializer.Serialize<ICollection<T>>(grows));
                Same(more, grows);

                Same(more, new Own<T>(items) { HidesCount = true });

                var grouped = new Own<T>(items.Take(count));
                grouped.OnCopied = () => grouped.Items.Add(items[count]);
                byte[] group = NinoSerializer.Serialize(items.GroupBy(_ => 7).Single());
                CollectionAssert.AreEqual(group, NinoSerializer.Serialize<IGrouping<int, T>>(grouped));
                CollectionAssert.AreEqual(group, NinoSerializer.Serialize<IGrouping<int, T>>(grouped), "copied");
            }
        }
    }

    [TestMethod]
    public void ListsChangedWhileTheirWrappersAreWrittenAreRejected()
    {
        // The item that changes the list is not its last: what was written cannot be the list any more.
        var list = new List<ActingItem>();
        list.AddRange(Enumerable.Range(0, 5).Select(i => new ActingItem(i, i == 2 ? () => list.Add(new ActingItem(5)) : null)));
        Rejects<ReadOnlyCollection<ActingItem>>(new(list));
        Rejects<Collection<ActingItem>>(new(list));
        Rejects<IReadOnlyCollection<ActingItem>>(new ReadOnlyCollection<ActingItem>(list));
        Rejects<IEnumerable<ActingItem>>(new Collection<ActingItem>(list));

        void Rejects<TCollection>(TCollection values) where TCollection : class, IEnumerable<ActingItem>
        {
            Assert.ThrowsExactly<InvalidOperationException>(() => Write(values), typeof(TCollection).Name);
            list.RemoveAt(5);
            var calm = list.Select(item => new ActingItem(item.Value)).ToArray();
            CollectionAssert.AreEqual(NinoSerializer.Serialize(new[] { 0, 1, 2, 3, 4 }),
                Write<IEnumerable<ActingItem>>(new ReadOnlyCollection<ActingItem>(calm)), typeof(TCollection).Name);
        }

        static byte[] Write<TCollection>(TCollection values) where TCollection : class, IEnumerable<ActingItem>
        {
            using var buffer = new NinoArrayBufferWriter(0);
            var writer = new Writer(buffer);
            default(InterfaceListFormatter<TCollection, ActingItem, ActingItemFormatter>).Serialize(values, ref writer);
            writer.Flush();
            return buffer.WrittenSpan.ToArray();
        }
    }

    [TestMethod]
    public void NestedCollectionsTakeChunksOfTheirOwn()
    {
        // Deeper than the chunks a thread keeps, each level half enumerated while the next is written.
        var good = Nest(7, throwsAt: -1);
        byte[] expected = NinoSerializer.Serialize(Listed(good));
        CollectionAssert.AreEqual(expected, NinoSerializer.Serialize(good));
        for (int depth = 0; depth < 7; depth++)
        {
            var bad = Nest(7, throwsAt: depth);
            Assert.ThrowsExactly<ApplicationException>(() => NinoSerializer.Serialize(bad));
            CollectionAssert.AreEqual(expected, NinoSerializer.Serialize(good), $"after a write that threw at {depth}");
        }

        static NestedGroup Nest(int depth, int throwsAt, int id = 1) => new()
        {
            Id = id,
            Children = depth == 0 ? null : new Streamed<NestedGroup>(
                Enumerable.Range(0, 3).Select(i => Nest(depth - 1, throwsAt, id * 3 + i)).ToArray(), throws: depth == throwsAt + 1)
        };

        static NestedGroup Listed(NestedGroup group) => new()
        {
            Id = group.Id, Children = group.Children?.Select(Listed).ToList()
        };
    }

    private static string Text(int i) => i % 5 == 0 ? null : "name" + i;

    private static DispatchRoot Root(int i) => (i % 4) switch
    {
        0 => new DispatchSibling { A = i, D = i * 0.5 },
        1 => new DispatchLeaf { A = i, B = "leaf" + i, C = -i },
        2 => null,
        _ => new DispatchMid { A = i, B = "mid" + i }
    };

    private static void Same<T>(byte[] expected, IReadOnlyCollection<T> values)
    {
        CollectionAssert.AreEqual(expected, NinoSerializer.Serialize(values), $"{values.GetType()} of {values.Count}");
        CollectionAssert.AreEqual(expected, NinoSerializer.Serialize<IEnumerable<T>>(values), $"{values.GetType()} enumerable");
        CollectionAssert.AreEqual(expected, NinoSerializer.Serialize((ICollection<T>)values), $"{values.GetType()} collection");
    }

    private sealed record ActingItem(int Value, Action OnWrite = null);

    private struct ActingItemFormatter : INinoFormatter<ActingItem>
    {
        public void Serialize(ActingItem value, ref Writer writer)
        {
            value.OnWrite?.Invoke();
            writer.Write(value.Value);
        }

        public void Deserialize(ref Reader reader, ref ActingItem value) => value = new ActingItem(reader.Read<int>());
    }

    /// <summary>A wrapper that shows its elements from last to first.</summary>
    private sealed class Backwards<T> : ReadOnlyCollection<T>, ICollection<T>
    {
        public Backwards(IList<T> items) : base(items) { }

        void ICollection<T>.CopyTo(T[] array, int index)
        {
            CopyTo(array, index);
            Array.Reverse(array, index, Count);
        }

        IEnumerator<T> IEnumerable<T>.GetEnumerator() => Items.Reverse().GetEnumerator();
    }

    /// <summary>A collection that wraps nothing, and the elements of a group.</summary>
    private sealed class Own<T> : IList<T>, IReadOnlyCollection<T>, IGrouping<int, T>
    {
        public readonly List<T> Items;
        public Action OnCopied;
        public bool HidesCount;

        public Own(IEnumerable<T> items) => Items = items.ToList();

        public int Key => 7;
        public int Count => HidesCount ? -1 : Items.Count;
        public bool IsReadOnly => true;
        public T this[int index] { get => Items[index]; set => throw new NotSupportedException(); }

        public void CopyTo(T[] array, int index)
        {
            Items.CopyTo(array, index);
            OnCopied?.Invoke();
            OnCopied = null;
        }

        public IEnumerator<T> GetEnumerator() => Items.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        public int IndexOf(T item) => Items.IndexOf(item);
        public bool Contains(T item) => Items.Contains(item);
        public void Add(T item) => throw new NotSupportedException();
        public void Insert(int index, T item) => throw new NotSupportedException();
        public void RemoveAt(int index) => throw new NotSupportedException();
        public bool Remove(T item) => throw new NotSupportedException();
        public void Clear() => throw new NotSupportedException();
    }

    /// <summary>A counted collection that can only be enumerated.</summary>
    private sealed class Streamed<T> : IReadOnlyCollection<T>
    {
        private readonly T[] _items;
        private readonly bool _throws;

        public Streamed(T[] items, bool throws) => (_items, _throws) = (items, throws);

        public int Count => _items.Length;

        public IEnumerator<T> GetEnumerator()
        {
            for (int i = 0; i < _items.Length; i++)
            {
                if (_throws && i == 1)
                    throw new ApplicationException();
                yield return _items[i];
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
