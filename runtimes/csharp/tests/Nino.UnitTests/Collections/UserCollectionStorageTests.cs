using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;

namespace Nino.UnitTests;

[TestClass]
public class UserCollectionStorageTests
{
    [TestMethod]
    public void SpanStorageAdvancesInChunksAndCompletesOnce()
    {
        var items = Enumerable.Range(0, 9000).ToArray();
        var value = new SpanCollection<int>();
        items.AsSpan().CopyTo(value.GetSpan(items.Length));
        value.Advance(items.Length);
        var bytes = NinoSerializer.Serialize(value);
        var existing = new SpanCollection<int>();
        NinoDeserializer.Deserialize(bytes, ref existing);
        Assert.AreEqual(1, existing.Completed);
        Assert.IsTrue(existing.Advances > 1);
        Check(bytes, value, items, existing, reuse: true);
    }

    [TestMethod]
    public void SettableCountAndSpanFillTheExistingBuffer()
    {
        var items = new[] { 5, 7, 9 };
        var value = new CountedSpanCollection { Count = items.Length };
        items.AsSpan().CopyTo(value.Span);
        var bytes = NinoSerializer.Serialize(value);
        Check(bytes, value, items, new CountedSpanCollection(), reuse: true);
    }

    [TestMethod]
    public void AddOnlyCollectionsUseTheirConcreteEnumerator()
    {
        var items = Enumerable.Range(0, 9000).Select(static i => i.ToString()).ToArray();
        var value = new AddCollection<string>();
        foreach (var item in items)
            value.Add(item);
        var bytes = NinoSerializer.Serialize(value);
        var existing = new AddCollection<string>();
        existing.Add("stale");
        Check(bytes, value, items, existing, reuse: true);
    }

    [TestMethod]
    public void SpanConstructorBuildsFromTheWholeSequence()
    {
        var items = Enumerable.Range(0, 9000).ToArray();
        var value = new SpanConstructedCollection<int>(items);
        var bytes = NinoSerializer.Serialize(value);
        Check(bytes, value, items, new SpanConstructedCollection<int>(new[] { 99 }), reuse: false);
    }

#if NET8_0_OR_GREATER
    [TestMethod]
    public void CollectionBuilderCreatesAReplacementFromTheWholeSequence()
    {
        var items = Enumerable.Range(0, 9000).ToArray();
        var value = CollectionBuilder.Create<int>(items);
        var bytes = NinoSerializer.Serialize(value);
        Check(bytes, value, items, CollectionBuilder.Create<int>(new[] { 99 }), reuse: false);
    }

    [TestMethod]
    public void UserCollectionRunsValidateUntrustedValues() =>
        SettingsTests.RunProbe(nameof(SettingsProbes.UntrustedUserCollectionRuns));
#endif

    [TestMethod]
    public void StructCollectionKeepsMutationsToItsOwnFields()
    {
        var items = Enumerable.Range(0, 9000).ToArray();
        var value = new ValueCollection<int>();
        foreach (var item in items)
            value.Add(item);
        var bytes = NinoSerializer.Serialize(value);
        var existing = new ValueCollection<int>();
        existing.Add(99);
        Check(bytes, value, items, existing, reuse: false);
    }

    private static void Check<TCollection, T>(byte[] bytes, TCollection original, T[] items, TCollection existing,
        bool reuse) where TCollection : IEnumerable<T>
    {
        CollectionAssert.AreEqual(NinoSerializer.Serialize(new List<T>(items)), bytes);
        var fresh = NinoDeserializer.Deserialize<TCollection>(bytes);
        CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(fresh));

        var previous = existing;
        NinoDeserializer.Deserialize(bytes, ref existing);
        if (!typeof(TCollection).IsValueType)
        {
            Assert.AreEqual(reuse, ReferenceEquals(previous, existing));
            Assert.AreNotSame(original, existing);
        }
        CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(existing));

        var truncated = bytes.AsSpan(0, bytes.Length - 1).ToArray();
        Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<TCollection>(truncated));
        var empty = NinoDeserializer.Deserialize<TCollection>(new byte[sizeof(int)]);
        CollectionAssert.AreEqual(new byte[sizeof(int)], NinoSerializer.Serialize(empty));
    }
}

public sealed class SpanCollection<T> : IEnumerable<T>
{
    private T[] _items = Array.Empty<T>();
    private int _count;

    public int Advances { get; private set; }
    public int Completed { get; private set; }
    public ReadOnlySpan<T> AsSpan() => _items.AsSpan(0, _count);

    public Span<T> GetSpan(int sizeHint)
    {
        if (_items.Length - _count < sizeHint)
            Array.Resize(ref _items, Math.Max(_items.Length * 2, _count + sizeHint));
        return _items.AsSpan(_count);
    }

    public void Advance(int count)
    {
        _count += count;
        Advances++;
    }

    public void Complete() => Completed++;
    public void Clear() => _count = 0;

    public IEnumerator<T> GetEnumerator() => throw new NotSupportedException();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

public sealed class CountedSpanCollection : IEnumerable<int>
{
    private readonly int[] _items = new int[8];
    public int Count { get; set; }
    public Span<int> Span => _items;
    public IEnumerator<int> GetEnumerator() => throw new NotSupportedException();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

public sealed class AddCollection<T> : IEnumerable<T>
{
    private readonly List<T> _items = new();
    public void Add(T item) => _items.Add(item);
    public void Clear() => _items.Clear();
    public Enumerator GetEnumerator() => new(_items.GetEnumerator());
    IEnumerator<T> IEnumerable<T>.GetEnumerator() => throw new NotSupportedException();
    IEnumerator IEnumerable.GetEnumerator() => throw new NotSupportedException();

    public struct Enumerator
    {
        private List<T>.Enumerator _items;

        public Enumerator(List<T>.Enumerator items) => _items = items;
        public bool MoveNext() => _items.MoveNext();
        public T Current => _items.Current;
    }
}

public sealed class SpanConstructedCollection<T> : IEnumerable<T>
{
    private readonly T[] _items;

    public SpanConstructedCollection(ReadOnlySpan<T> items) => _items = items.ToArray();

    public static implicit operator ReadOnlySpan<T>(SpanConstructedCollection<T> collection) => collection._items;
    public IEnumerator<T> GetEnumerator() => throw new NotSupportedException();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

#if NET8_0_OR_GREATER
[CollectionBuilder(typeof(CollectionBuilder), nameof(CollectionBuilder.Create))]
public sealed class BuilderCollection<T> : IEnumerable<T>
{
    private readonly List<T> _items;

    internal BuilderCollection(T[] items) => _items = new List<T>(items);
    public List<T>.Enumerator GetEnumerator() => _items.GetEnumerator();
    IEnumerator<T> IEnumerable<T>.GetEnumerator() => throw new NotSupportedException();
    IEnumerator IEnumerable.GetEnumerator() => throw new NotSupportedException();
}

public static class CollectionBuilder
{
    public static BuilderCollection<T> Create<T>(ReadOnlySpan<T> items) => new(items.ToArray());
}

public static partial class SettingsProbes
{
    public static string UntrustedUserCollectionRuns(byte[] _)
    {
        NinoSettings.Untrusted = true;
        var dates = Enumerable.Repeat(DateTime.UnixEpoch, 3000).ToList();
        byte[] invalid = NinoSerializer.Serialize(dates);
        BitConverter.GetBytes(BadTicks).CopyTo(invalid, invalid.Length - sizeof(long));
        var existing = new SpanCollection<DateTime>();
        Assert.ThrowsExactly<NinoDataException>(() =>
            NinoDeserializer.Deserialize(invalid, ref existing));
        Assert.IsTrue(existing.AsSpan().IsEmpty);
        Assert.AreEqual(0, existing.Completed);
        Assert.ThrowsExactly<NinoDataException>(() =>
            NinoDeserializer.Deserialize<AddCollection<DateTime>>(invalid));
        Assert.ThrowsExactly<NinoDataException>(() =>
            NinoDeserializer.Deserialize<SpanConstructedCollection<DateTime>>(invalid));
        Assert.ThrowsExactly<NinoDataException>(() =>
            NinoDeserializer.Deserialize<BuilderCollection<DateTime>>(invalid));
        Assert.ThrowsExactly<NinoDataException>(() =>
            NinoDeserializer.Deserialize<ValueCollection<DateTime>>(invalid));
        return "ok";
    }
}
#endif

public struct ValueCollection<T> : ICollection<T>
{
    private readonly List<T> _items = new();
    private int _count;

    public ValueCollection() { }

    public int Count => _count;
    public bool IsReadOnly => false;
    public void Add(T item)
    {
        _items.Add(item);
        _count++;
    }

    public void Clear()
    {
        _items.Clear();
        _count = 0;
    }

    public bool Contains(T item) => _items.Contains(item);
    public void CopyTo(T[] array, int index) => _items.CopyTo(array, index);
    public bool Remove(T item)
    {
        if (!_items.Remove(item))
            return false;
        _count--;
        return true;
    }

    public List<T>.Enumerator GetEnumerator() => _items.GetEnumerator();
    IEnumerator<T> IEnumerable<T>.GetEnumerator() => throw new NotSupportedException();
    IEnumerator IEnumerable.GetEnumerator() => throw new NotSupportedException();
}
