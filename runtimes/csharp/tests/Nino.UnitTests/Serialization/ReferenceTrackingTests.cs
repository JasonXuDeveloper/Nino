using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;
using Nino.Core.Internal;
using Nino.UnitTests;
using Nino.UnitTests.Subset.Deep;
using static Nino.UnitTests.Rt;

[assembly: NinoFormatter(typeof(RemadeListFormatter<,,>))]

#nullable disable
namespace Nino.UnitTests;

[NinoType(trackReferences: true, format: NinoFormat.VersionTolerant)]
public class TrackedNode
{
    public int Value;
    public TrackedNode Next;
    public List<TrackedNode> Children;
}

[NinoType(trackReferences: true, format: NinoFormat.VersionTolerant)]
public sealed class TrackedLeaf
{
    public string Name;
}

[NinoType(trackReferences: true, format: NinoFormat.VersionTolerant)]
public abstract class TrackedShape
{
    public TrackedShape Parent;
}

[NinoType(format: NinoFormat.VersionTolerant)]
public class TrackedCircle : TrackedShape
{
    public float Radius;
}

[NinoType(format: NinoFormat.VersionTolerant)]
public class TrackedSquare : TrackedShape
{
    public float Side;
}

// Untracked holders whose bodies are sliced: references must stay shared across the slices.
[NinoType(format: NinoFormat.VersionTolerant)]
public class TolerantHolder
{
    public TrackedLeaf A;
    public TrackedLeaf B;
    public List<TrackedLeaf> More;
}

[NinoType(format: NinoFormat.Keyed)]
public class KeyedHolder
{
    public TrackedLeaf A;
    public int Number;
    public TrackedLeaf B;
}

[NinoType(format: NinoFormat.VersionTolerant)]
public class PlainHolder
{
    public TolerantHolder First;
    public TrackedLeaf Again;
}

[NinoType(trackReferences: true, format: NinoFormat.VersionTolerant)]
public sealed class TrackedBag : List<TrackedBag>
{
    public TrackedBag Twin;
}

/// <summary>A list whose formatter makes a new one on every read, whatever instance it is given.</summary>
public class RemadeList<T> : List<T>
{
}

public struct RemadeListFormatter<[NinoCreated] TList, T, TFormatter> : INinoFormatter<TList>
    where TList : RemadeList<T>, new() where TFormatter : struct, INinoFormatter<T>
{
    public void Serialize(TList value, ref Writer writer)
    {
        writer.Write(value.Count);
        foreach (var item in value)
            default(TFormatter).Serialize(item, ref writer);
    }

    public void Deserialize(ref Reader reader, ref TList value)
    {
        reader.Read(out int count);
        value = new TList();
        for (int i = 0; i < count; i++)
        {
            T item = default;
            default(TFormatter).Deserialize(ref reader, ref item);
            value.Add(item);
        }
    }
}

[NinoType(trackReferences: true, format: NinoFormat.VersionTolerant)]
public sealed class TrackedRemadeList : RemadeList<TrackedLeaf>
{
    public string Tag;
}

/// <summary>Made by its formatter from members already read, so only the end of its read records it.</summary>
public sealed class LatePair
{
    public LatePair Left;
    public LatePair Right;
}

public struct LatePairFormatter : INinoFormatter<LatePair>
{
    public void Serialize(LatePair value, ref Writer writer)
    {
        if (!writer.WriteReference(value))
            return;
        Serialize(value.Left, ref writer);
        Serialize(value.Right, ref writer);
    }

    public void Deserialize(ref Reader reader, ref LatePair value)
    {
        if (!reader.ReadReference(ref value, out int index))
            return;
        LatePair left = null, right = null;
        Deserialize(ref reader, ref left);
        Deserialize(ref reader, ref right);
        value = new LatePair { Left = left, Right = right };
        reader.EndReference(index, value);
    }
}

[TestClass]
public class ReferenceTrackingTests
{
    [TestMethod]
    public void CachedReferenceTableOpensEmptySlotsAfterGrowth()
    {
        const int count = 32;
        var context = NinoReadContext.Rent();
        try
        {
            for (int i = 0; i < count; i++)
                context.Refs.Set(context.Refs.Begin(), new object());
            Assert.AreEqual(count, context.Refs.Count);
        }
        finally
        {
            NinoReadContext.Return(context);
        }

        var reused = NinoReadContext.Rent();
        try
        {
            Assert.AreSame(context, reused);
            Assert.AreEqual(0, reused.Refs.Count);
            for (int i = 0; i < count; i++)
            {
                int index = reused.Refs.Begin();
                Assert.IsNull(reused.Refs.Find(index));
                StringAssert.Contains(
                    Assert.ThrowsExactly<NinoDataException>(
                        () => NinoThrow.BadReference(reused, index, typeof(object))).Message, "still being created");
            }
        }
        finally
        {
            NinoReadContext.Return(reused);
        }
    }

    [TestMethod]
    public void BackReferencesToNoObjectAreRejected()
    {
        // The next call gets the table of this one: what it held must be no object of that call.
        RoundTrip(Enumerable.Range(0, 32).Select(i => new TrackedLeaf { Name = "x" + i }).ToList());

        var leaf = new TrackedLeaf { Name = "x" };
        byte[] bytes = NinoSerializer.Serialize(new List<TrackedLeaf> { leaf, leaf });
        foreach (int index in new[] { 2, 8, 9, 32, 33, int.MaxValue, -2, int.MinValue })
        {
            BitConverter.GetBytes(index).CopyTo(bytes, bytes.Length - sizeof(int));
            var thrown = Assert.ThrowsExactly<NinoDataException>(
                () => NinoDeserializer.Deserialize<List<TrackedLeaf>>(bytes));
            Assert.AreEqual($"Nino: invalid object reference {index}.", thrown.Message);
        }

        // Before the first object: no table yet.
        bytes = BitConverter.GetBytes(1);
        StringAssert.Contains(
            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<TrackedLeaf>(bytes)).Message,
            "invalid object reference 1.");
    }

    [TestMethod]
    public void BackReferenceToAnotherTypeIsRejected()
    {
        // The node's header, null, is the last thing written: make it refer to object 1, the leaf.
        byte[] bytes = NinoSerializer.Serialize((new TrackedLeaf { Name = "x" }, (TrackedNode)null));
        BitConverter.GetBytes(1).CopyTo(bytes, bytes.Length - sizeof(int));
        var thrown = Assert.ThrowsExactly<NinoDataException>(
            () => NinoDeserializer.Deserialize<(TrackedLeaf, TrackedNode)>(bytes));
        StringAssert.Contains(thrown.Message,
            $"object reference to a {typeof(TrackedLeaf).FullName} where a {typeof(TrackedNode).FullName} is expected");
    }

    [TestMethod]
    public void AnObjectMadeFromItsMembersIsKnownAtItsEnd()
    {
        var shared = new LatePair();
        var back = Read<LatePair, LatePairFormatter>(
            Write<LatePair, LatePairFormatter>(new LatePair { Left = shared, Right = shared }));
        Assert.IsNotNull(back.Left);
        Assert.AreSame(back.Left, back.Right);

        var cycle = new LatePair();
        cycle.Right = new LatePair { Left = cycle };
        byte[] bytes = Write<LatePair, LatePairFormatter>(cycle);
        StringAssert.Contains(
            Assert.ThrowsExactly<NinoDataException>(() => Read<LatePair, LatePairFormatter>(bytes)).Message,
            "object reference 1 points at an object that is still being created");
    }

    [TestMethod]
    public void TrackedCollectionsStayShared()
    {
        var bag = new TrackedBag();
        bag.Add(bag);
        bag.Add(new TrackedBag { Twin = bag });
        bag.Twin = bag[1];
        var back = RoundTrip(bag);
        Assert.AreSame(back, back[0]);
        Assert.AreSame(back, back[1].Twin);
        Assert.AreSame(back[1], back.Twin);

        var remade = new TrackedRemadeList { new TrackedLeaf { Name = "x" } };
        remade.Tag = "t";
        var lists = RoundTrip(new List<TrackedRemadeList> { remade, remade });
        Assert.AreEqual("x", lists[0][0].Name);
        Assert.AreEqual("t", lists[0].Tag);
        Assert.AreSame(lists[0], lists[1], "the instance the formatter made is the one recorded");
    }

    [TestMethod]
    public void ADeferredObjectIsKnownBeforeItsBody()
    {
        // Nodes past the inline depth are read after the body that holds them, which refers to them again at once.
        DeepTracked head = null;
        for (int i = 299; i >= 0; i--)
            head = new DeepTracked { Value = i, Next = head, Prev = head };
        var node = RoundTrip(head);
        for (int i = 0; i < 300; i++, node = node.Next)
        {
            Assert.AreEqual(i, node.Value);
            Assert.AreSame(node.Next, node.Prev);
        }

        Assert.IsNull(node);
    }

    [TestMethod]
    public void PositionalCyclesRoundTrip()
    {
        var a = new PlainTracked { Value = 1 };
        a.Next = new PlainTracked { Value = 2, Next = a };
        a.Prev = a.Next;
        a.Next.Prev = a.Next;

        var back = RoundTrip(a);
        Assert.AreEqual(1, back.Value);
        Assert.AreEqual(2, back.Next.Value);
        Assert.AreSame(back, back.Next.Next);
        Assert.AreSame(back.Next, back.Prev);
        Assert.AreSame(back.Next, back.Next.Prev);
    }

    [TestMethod]
    public void SharedReferencesStayShared()
    {
        var leaf = new TrackedLeaf { Name = "x" };
        var list = RoundTrip(new List<TrackedLeaf> { leaf, null, leaf, new() { Name = "y" } });
        Assert.AreSame(list[0], list[2]);
        Assert.IsNull(list[1]);
        Assert.AreEqual("x", list[0].Name);
        Assert.AreEqual("y", list[3].Name);
        Assert.AreNotSame(list[0], list[3]);
    }

    [TestMethod]
    public void SharedReferencesAreWrittenOnce()
    {
        var leaf = new TrackedLeaf { Name = new string('a', 100) };
        int once = NinoSerializer.Serialize(new List<TrackedLeaf> { leaf }).Length;
        int twice = NinoSerializer.Serialize(new List<TrackedLeaf> { leaf, leaf }).Length;
        Assert.AreEqual(once + 4, twice);
    }

    [TestMethod]
    public void CyclesRoundTrip()
    {
        var a = new TrackedNode { Value = 1 };
        var b = new TrackedNode { Value = 2, Next = a };
        a.Next = b;
        a.Children = new List<TrackedNode> { a, b };

        var r = RoundTrip(a);
        Assert.AreEqual(1, r.Value);
        Assert.AreEqual(2, r.Next.Value);
        Assert.AreSame(r, r.Next.Next);
        Assert.AreSame(r, r.Children[0]);
        Assert.AreSame(r.Next, r.Children[1]);
    }

    [TestMethod]
    public void PolymorphicTrackedTypes()
    {
        var root = new TrackedSquare { Side = 2 };
        var circle = new TrackedCircle { Radius = 1, Parent = root };
        root.Parent = circle;
        var list = RoundTrip(new List<TrackedShape> { circle, root, circle });
        var c = (TrackedCircle)list[0];
        var s = (TrackedSquare)list[1];
        Assert.AreSame(c, list[2]);
        Assert.AreSame(s, c.Parent);
        Assert.AreSame(c, s.Parent);
        Assert.AreEqual(1, c.Radius);
        Assert.AreEqual(2, s.Side);
    }

    [TestMethod]
    public void ReferencesSurviveSlicedBodies()
    {
        var leaf = new TrackedLeaf { Name = "shared" };
        var holder = new PlainHolder
        {
            First = new TolerantHolder { A = leaf, B = leaf, More = new List<TrackedLeaf> { leaf } },
            Again = leaf,
        };
        var r = RoundTrip(holder);
        Assert.AreEqual("shared", r.Again.Name);
        Assert.AreSame(r.Again, r.First.A);
        Assert.AreSame(r.Again, r.First.B);
        Assert.AreSame(r.Again, r.First.More[0]);

        var k = RoundTrip(new KeyedHolder { A = leaf, Number = 3, B = leaf });
        Assert.AreSame(k.A, k.B);
        Assert.AreEqual(3, k.Number);

        var list = RoundTrip(new List<KeyedHolder> { new() { A = leaf }, new() { B = leaf } });
        Assert.AreSame(list[0].A, list[1].B);
    }

    [TestMethod]
    public void ReuseDeserializationReusesInstances()
    {
        var bytes = NinoSerializer.Serialize(new TrackedNode { Value = 5, Next = new TrackedNode { Value = 6 } });
        var target = new TrackedNode { Next = new TrackedNode() };
        var next = target.Next;
        NinoDeserializer.Deserialize(bytes, ref target);
        Assert.AreEqual(5, target.Value);
        Assert.AreSame(next, target.Next);
        Assert.AreEqual(6, next.Value);
    }
}
