using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Runtime.ExceptionServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;
using static Nino.UnitTests.Rt;

#nullable disable
namespace Nino.UnitTests;

// Collections that hold themselves, with no [NinoType] body in between to count the depth.
public sealed class SelfTree : List<SelfTree> { }

public sealed class SelfMap : Dictionary<string, SelfMap> { }

public sealed class SelfSet : HashSet<SelfSet> { }

public sealed class SelfIntMap : Dictionary<int, SelfIntMap> { }

public sealed class SelfQueue : Queue<SelfQueue> { }

public sealed class SelfStack : Stack<SelfStack> { }

public sealed class SelfLinked : LinkedList<SelfLinked> { }

public sealed class SelfSorted : SortedDictionary<int, SelfSorted> { }

public sealed class SelfConcurrent : ConcurrentDictionary<int, SelfConcurrent> { }

public sealed class SelfArrays : List<SelfArrays[]> { }

// Only ever read through its Type: the formatter the resolver builds at run time, which no generated code names.
public sealed class SelfRuntimeOnly : List<SelfRuntimeOnly> { }

[NinoType(format: NinoFormat.VersionTolerant)]
public sealed class SelfNestingHolder
{
    public SelfTree T;
    public SelfMap D;
}

[NinoType(format: NinoFormat.VersionTolerant)]
public sealed class SelfNestingKinds
{
    public SelfSet Set;
    public SelfQueue Queue;
    public SelfStack Stack;
    public SelfLinked Linked;
    public SelfSorted Sorted;
    public SelfConcurrent Concurrent;
    public SelfArrays Arrays;
}

// Structs that reach themselves through a collection, each in its own way (through a list: UntrustedStructNode). The
// generator meets each of them again while it finds out what its members need.
[NinoType(format: NinoFormat.VersionTolerant)]
public struct SelfArrayStruct
{
    public SelfArrayStruct[] Items;
}

[NinoType(format: NinoFormat.VersionTolerant)]
public struct SelfMapStruct
{
    public Dictionary<int, SelfMapStruct> Items;
}

[NinoType(format: NinoFormat.VersionTolerant)]
public struct SelfNullableStruct
{
    public List<SelfNullableStruct?> Items;
}

[NinoType(format: NinoFormat.VersionTolerant)]
public struct SelfObservableStruct
{
    public ObservableCollection<SelfObservableStruct> Items;
}

[NinoType(format: NinoFormat.VersionTolerant)]
public struct SelfPairA
{
    public List<SelfPairB> Items;
}

[NinoType(format: NinoFormat.VersionTolerant)]
public struct SelfPairB
{
    public List<SelfPairA> Items;
}

[NinoType(format: NinoFormat.VersionTolerant)]
public sealed class SelfStructHolder
{
    public SelfArrayStruct Struct;
    public SelfArrayStruct? Maybe;
}

/// <summary>
/// Data nesting a collection that holds itself, or a struct that reaches itself through one, deeper than
/// NinoSettings.MaxDepth throws, as [NinoType] bodies do, instead of overflowing the stack (which aborts the process).
/// </summary>
[TestClass]
public class SelfNestingCollectionTests
{
    private const int Hostile = 100_000;
    private const int Legal = 400; // under NinoSettings.MaxDepth (512), with the holder's body
    private const int Illegal = 1000;

    private static byte[] Repeat(byte[] head, byte[] level, int count, byte[] tail)
    {
        var bytes = new byte[head.Length + level.Length * count + tail.Length];
        head.CopyTo(bytes, 0);
        for (int i = 0; i < count; i++)
            level.CopyTo(bytes, head.Length + i * level.Length);
        tail.CopyTo(bytes, head.Length + level.Length * count);
        return bytes;
    }

    [TestMethod]
    public void SelfHoldingListAndDictionaryThrowPastTheLimit()
    {
        // The audit's two shapes: a list one element wide, and a map of one entry, nested a million deep.
        Check(d => new SelfNestingHolder { T = Nest<SelfTree>(d, (o, i) => o.Add(i)) }, h => h.T,
            t => t.FirstOrDefault(), 1_000_000);
        Check(d => new SelfNestingHolder { D = Nest<SelfMap>(d, (o, i) => o.Add("", i)) }, h => h.D,
            m => m.Count == 0 ? null : m[""], 1_000_000);

        // The list as the audit wrote it: the holder's body length, then counts of 1, the innermost list empty and
        // the map null.
        CollectionAssert.AreEqual(
            FromHex("01" + "10000000" + "01000000" + "01000000" + "00000000" + "FFFFFFFF"),
            NinoSerializer.Serialize(new SelfNestingHolder { T = Nest<SelfTree>(3, (o, i) => o.Add(i)) }));
    }

    [TestMethod]
    public void SelfHoldingCollectionsAsTheTopLevelType()
    {
        var tree = Nest<SelfTree>(Legal, (outer, inner) => outer.Add(inner));
        OnSmallStack(() => Assert.AreEqual(Legal, Depth(
            NinoDeserializer.Deserialize<SelfTree>(NinoSerializer.Serialize(tree)),
            t => t.FirstOrDefault())), DepthLimitStack);
        var hostile = new byte[4 * Hostile + 4];
        for (int i = 0; i < Hostile; i++)
            hostile[4 * i] = 1;
        OnSmallStack(() =>
        {
            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<SelfTree>(hostile));
            Assert.ThrowsExactly<NinoDataException>(
                () => NinoDeserializer.DeserializeBoxed(hostile, typeof(SelfRuntimeOnly)));
        });

        var runtimeOnly = Nest<SelfRuntimeOnly>(Legal, (outer, inner) => outer.Add(inner));
        OnSmallStack(() => Assert.AreEqual(Legal, Depth((SelfRuntimeOnly)NinoDeserializer.DeserializeBoxed(
            NinoSerializer.SerializeBoxed(runtimeOnly, typeof(SelfRuntimeOnly)), typeof(SelfRuntimeOnly)),
            t => t.FirstOrDefault())), DepthLimitStack);
    }

    /// <summary>
    /// Levels of several entries, the first of them the next level: each level has a table to empty when the data is
    /// rejected. A catch that rethrows at every level piles its dispatches up on the stack and ends the process.
    /// </summary>
    [TestMethod]
    [DataRow(1)]
    [DataRow(5)]
    [DataRow(40)]
    public void HashedLevelsOfSeveralEntriesThrowPastTheLimit(int count)
    {
        var sets = new byte[4 * Hostile + 4 * count];
        var maps = new byte[8 * Hostile + 8 * count];
        for (int i = 0; i < Hostile; i++)
            sets[4 * i] = maps[8 * i] = (byte)count;
        OnSmallStack(() =>
        {
            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<SelfSet>(sets));
            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<SelfIntMap>(maps));
        });
    }

    [TestMethod]
    public void EveryCollectionKindThrowsPastTheLimit()
    {
        Check(d => new SelfNestingKinds { Set = Nest<SelfSet>(d, (o, i) => o.Add(i)) }, k => k.Set,
            s => s.FirstOrDefault());
        Check(d => new SelfNestingKinds { Queue = Nest<SelfQueue>(d, (o, i) => o.Enqueue(i)) }, k => k.Queue,
            q => q.FirstOrDefault());
        Check(d => new SelfNestingKinds { Stack = Nest<SelfStack>(d, (o, i) => o.Push(i)) }, k => k.Stack,
            s => s.FirstOrDefault());
        Check(d => new SelfNestingKinds { Linked = Nest<SelfLinked>(d, (o, i) => o.AddLast(i)) }, k => k.Linked,
            l => l.First?.Value);
        Check(d => new SelfNestingKinds { Sorted = Nest<SelfSorted>(d, (o, i) => o.Add(1, i)) }, k => k.Sorted,
            s => s.Count == 0 ? null : s[1]);
        Check(d => new SelfNestingKinds { Concurrent = Nest<SelfConcurrent>(d, (o, i) => o[1] = i) },
            k => k.Concurrent, c => c.TryGetValue(1, out var next) ? next : null);
        Check(d => new SelfNestingKinds { Arrays = Nest<SelfArrays>(d, (o, i) => o.Add(new[] { i })) }, k => k.Arrays,
            a => a.Count == 0 ? null : a[0][0]);
    }

    /// <summary>
    /// Structs that reach themselves through a collection, with levels of one entry and of several, the first of them
    /// the next level: written, read and read into existing values.
    /// </summary>
    [TestMethod]
    [DataRow(1)]
    [DataRow(5)]
    public void StructsThatReachThemselvesThrowPastTheLimit(int count)
    {
        CheckStruct<SelfArrayStruct>(count, "", s => new() { Items = Entries(s, count).ToArray() });
        CheckStruct<SelfMapStruct>(count, "00000000",
            s => new() { Items = Enumerable.Range(0, count).ToDictionary(i => i, i => i == 0 ? s : default) });
        CheckStruct<SelfNullableStruct>(count, "01",
            s => new() { Items = Entries<SelfNullableStruct?>(s, count).ToList() });
        CheckStruct<SelfObservableStruct>(count, "",
            s => new() { Items = new ObservableCollection<SelfObservableStruct>(Entries(s, count)) });
        CheckStruct<SelfPairA>(count, "", s => new()
        {
            Items = Entries(new SelfPairB { Items = Entries(s, count).ToList() }, count).ToList(),
        }, step: 2);

        // As a class's member, and as its nullable one: behind an empty Struct and a presence byte.
        foreach (var (member, front) in new[] { ("Struct", ""), ("Maybe", "04000000" + "FFFFFFFF" + "01") })
        {
            var body = FromHex(front).Concat(StructLevels(Hostile, count, "")).ToArray();
            var data = new byte[] { 1 }.Concat(BitConverter.GetBytes(body.Length)).Concat(body).ToArray();
            OnSmallStack(() => RejectedOnce(
                () => NinoDeserializer.Deserialize<SelfStructHolder>(data), "deep", member));
        }
    }

    private static IEnumerable<T> Entries<T>(T first, int count) =>
        Enumerable.Range(0, count).Select(i => i == 0 ? first : default);

    /// <summary>
    /// Structs one in the other: each the length of all that follows, the count of its entries and what stands in
    /// front of the first one (<paramref name="entry"/>: a key, a presence byte), the next level. No struct ends them,
    /// so the data is rejected however many <paramref name="levels"/> there are.
    /// </summary>
    private static byte[] StructLevels(int levels, int count, string entry)
    {
        var level = new byte[4].Concat(BitConverter.GetBytes(count)).Concat(FromHex(entry)).ToArray();
        var data = Repeat(Array.Empty<byte>(), level, levels, Enumerable.Repeat((byte)0xFF, 64).ToArray());
        for (int at = 0; at < levels * level.Length; at += level.Length)
            BitConverter.TryWriteBytes(data.AsSpan(at), data.Length - at - 4);
        return data;
    }

    /// <summary>
    /// Structs nested past the limit throw, written, read and read into existing ones; nested <see cref="Legal"/> deep
    /// they round-trip. <paramref name="around"/> puts <paramref name="step"/> levels around a struct.
    /// </summary>
    private static void CheckStruct<T>(int count, string entry, Func<T, T> around, int step = 1) where T : struct
    {
        string name = typeof(T).Name;

        T Nested(int levels)
        {
            T value = default;
            for (int i = 0; i < levels; i += step)
                value = around(value);
            return value;
        }

        void Rejected(int levels, string because)
        {
            var data = StructLevels(levels, count, entry);
            RejectedOnce(() => NinoDeserializer.Deserialize<T>(data), because, name);
            var existing = Nested(Math.Min(levels, Illegal));
            RejectedOnce(() => NinoDeserializer.Deserialize(data, ref existing), because, name);
        }

        // Few enough levels first that one which catches and rethrows fails the test, before it ends the process.
        OnSmallStack(() => Rejected(50, "Nino:"), DepthLimitStack);
        OnSmallStack(() =>
        {
            Rejected(Hostile, "deep");
            var error = Assert.ThrowsExactly<InvalidOperationException>(
                () => NinoSerializer.Serialize(Nested(Illegal)), name);
            StringAssert.Contains(error.Message, "deep", name);
        });
        OnSmallStack(() =>
        {
            var bytes = NinoSerializer.Serialize(Nested(Legal));
            CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(NinoDeserializer.Deserialize<T>(bytes)), name);
        }, DepthLimitStack);
    }

    /// <summary>
    /// <paramref name="read"/> throws a NinoDataException that says <paramref name="because"/>, and throws it once: a
    /// level that catches it and rethrows counts again, and keeps its dispatch on the stack until the last one is done.
    /// </summary>
    private static void RejectedOnce(Action read, string because, string name)
    {
        int thrown = 0, thread = Environment.CurrentManagedThreadId;
        EventHandler<FirstChanceExceptionEventArgs> count = (_, e) =>
        {
            if (e.Exception is NinoDataException && Environment.CurrentManagedThreadId == thread)
                thrown++;
        };
        AppDomain.CurrentDomain.FirstChanceException += count;
        try
        {
            StringAssert.Contains(Assert.ThrowsExactly<NinoDataException>(read, name).Message, because, name);
        }
        finally
        {
            AppDomain.CurrentDomain.FirstChanceException -= count;
        }

        Assert.AreEqual(1, thrown, name);
    }

    /// <summary>
    /// Writes a holder with one member nested 1, 2 and 3 deep and takes the bytes one level adds from that (and the
    /// lengths in front of them that grow with it). The same bytes nested <paramref name="hostile"/> deep throw; nested
    /// <see cref="Legal"/> deep, they read.
    /// </summary>
    private static void Check<THolder, TCollection>(Func<int, THolder> make, Func<THolder, TCollection> get,
        Func<TCollection, TCollection> inner, int hostile = Hostile) where TCollection : class
    {
        string name = typeof(TCollection).Name;
        var one = NinoSerializer.Serialize(make(1));
        var two = NinoSerializer.Serialize(make(2));
        var three = NinoSerializer.Serialize(make(3));
        int width = two.Length - one.Length;
        Assert.IsTrue(width > 0, name);
        bool Grows(int p) => p >= 0 && p + 4 <= one.Length && BitConverter.ToInt32(two, p) ==
            BitConverter.ToInt32(one, p) + width && BitConverter.ToInt32(three, p) == BitConverter.ToInt32(one, p) + 2 * width;
        // Where the first level starts: the first byte that differs, past the lengths that grow with the nesting.
        int at = 0;
        while (true)
        {
            while (one[at] == two[at])
                at++;
            int length = at - 3;
            while (length <= at && !Grows(length))
                length++;
            if (length > at)
                break;
            at = length + 4;
        }

        byte[] Nested(int levels)
        {
            var head = one.AsSpan(0, at).ToArray();
            // Lengths in front (the holder's body): each level adds its width.
            for (int p = 0; p + 4 <= at; p++)
            {
                if (Grows(p))
                    BitConverter.TryWriteBytes(head.AsSpan(p), BitConverter.ToInt32(one, p) + (levels - 1) * width);
            }

            return Repeat(head, two.AsSpan(at, width).ToArray(), levels - 1, one.AsSpan(at).ToArray());
        }

        CollectionAssert.AreEqual(three, Nested(3), name);
        var bytes = Nested(hostile);
        OnSmallStack(() =>
        {
            var error = Assert.ThrowsExactly<NinoDataException>(
                () => NinoDeserializer.Deserialize<THolder>(bytes), name);
            StringAssert.Contains(error.Message, "deep", name);
        });

        OnSmallStack(() =>
        {
            var read = NinoDeserializer.Deserialize<THolder>(Nested(Legal));
            Assert.AreEqual(Legal, Depth(get(read), inner), name);
        }, DepthLimitStack);
    }

    /// <summary>A collection nested <paramref name="depth"/> deep, the innermost one empty.</summary>
    private static T Nest<T>(int depth, Action<T, T> add) where T : new()
    {
        var current = new T();
        for (int i = 1; i < depth; i++)
        {
            var outer = new T();
            add(outer, current);
            current = outer;
        }

        return current;
    }

    private static int Depth<T>(T value, Func<T, T> inner) where T : class
    {
        int depth = 0;
        for (; value != null; value = inner(value))
            depth++;
        return depth;
    }
}
