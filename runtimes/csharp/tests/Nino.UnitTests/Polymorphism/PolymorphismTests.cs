using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;

#nullable disable
namespace Nino.UnitTests;

[TestClass]
public class PolymorphismTests
{
    [TestMethod]
    public void FixedPolymorphicRunResumesAfterNullAndReplacement()
    {
        FixedRunBase[] source = Enumerable.Range(0, 32)
            .Select(i => i % 2 == 0 ? (FixedRunBase)new FixedRunOne { Id = i, X = i * 2 }
                : new FixedRunTwo { Id = i, X = i * 3, Y = -i }).ToArray();
        var target = NinoDeserializer.Deserialize<FixedRunBase[]>(NinoSerializer.Serialize(source));
        var first = target[0];
        var last = target[^1];
        source[3] = null;
        source[4] = new FixedRunTwo { Id = 4, X = 17, Y = -89 };

        var bytes = NinoSerializer.Serialize(source);
        NinoDeserializer.Deserialize(bytes, ref target);

        Assert.AreSame(first, target[0]);
        Assert.AreSame(last, target[^1]);
        Assert.IsNull(target[3]);
        var replaced = (FixedRunTwo)target[4];
        Assert.AreEqual(17, replaced.X);
        Assert.AreEqual(-89, replaced.Y);
        CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(target));
        Assert.ThrowsExactly<NinoDataException>(() =>
            NinoDeserializer.Deserialize<FixedRunBase[]>(bytes.AsSpan(0, bytes.Length - 1)));
    }

    [TestMethod]
    public void SplitPairsAndQueueAndLookupPreservePolymorphicWireOrder()
    {
        TestClass[] items = { new TestClass2 { A = 3, C = 7 }, null, new() { A = 5 } };
        var queue = ImmutableQueue.Create(items[0]).Enqueue(items[1]).Enqueue(items[2]);
        var wire = NinoSerializer.Serialize(items);
        CollectionAssert.AreEqual(wire, NinoSerializer.Serialize(queue));
        _ = queue.Last();
        CollectionAssert.AreEqual(wire, NinoSerializer.Serialize(queue));

        var map = new SortedList<string, TestClass> { ["c"] = items[2], ["a"] = items[0], ["b"] = items[1] };
        CollectionAssert.AreEqual(NinoSerializer.Serialize(map.ToArray()), NinoSerializer.Serialize(map));

        IGrouping<int, TestClass> group = items.ToLookup(_ => 7).First();
        var groupWire = wire.Take(sizeof(int)).Concat(NinoSerializer.Serialize(7)).Concat(wire.Skip(sizeof(int)));
        CollectionAssert.AreEqual(groupWire.ToArray(), NinoSerializer.Serialize(group));
    }

    [TestMethod]
    public void OrderedAndImmutableWalksUseTheSameWireOrderAsRuns()
    {
        TestClass[] items = { new TestClass2 { A = 3, B = "derived", C = 7 }, null, new() { A = 5 } };
        CollectionAssert.AreEqual(NinoSerializer.Serialize(items),
            NinoSerializer.Serialize(ImmutableList.CreateRange(items)));

        var keyed = ImmutableSortedDictionary<int, TestClass>.Empty
            .Add(3, items[2]).Add(1, items[0]).Add(2, items[1]);
        CollectionAssert.AreEqual(NinoSerializer.Serialize(new[]
        {
            new KeyValuePair<int, TestClass>(1, items[0]), new(2, items[1]), new(3, items[2])
        }), NinoSerializer.Serialize(keyed));

        // The tuple contains a reference, so the node writer cannot encode its key from a raw key descriptor.
        var sorted = new SortedDictionary<(int, string), TestClass> { [(2, "b")] = items[1], [(1, "a")] = items[0] };
        CollectionAssert.AreEqual(NinoSerializer.Serialize(new[]
        {
            new KeyValuePair<(int, string), TestClass>((1, "a"), items[0]), new((2, "b"), items[1])
        }), NinoSerializer.Serialize(sorted));
    }

    [TestMethod]
    public void TestPolymorphism()
    {
        var arr = new List<TestClass>
        {
            new() { A = 1, B = "Hello" },
            new TestClass2 { A = 2, B = "World", C = 3 },
            new TestClass3 { A = 5, B = "Test", C = 4, D = true },
            null
        };
        byte[] bytes = NinoSerializer.Serialize(arr);
        Console.WriteLine(string.Join(", ", bytes));
        Assert.IsNotNull(bytes);
        List<TestClass> result = NinoDeserializer.Deserialize<List<TestClass>>(bytes);
        Assert.AreEqual(4, result.Count);
        Assert.AreEqual(1, result[0].A);
        Assert.AreEqual("Hello", result[0].B);
        Assert.IsInstanceOfType(result[0], typeof(TestClass));
        Assert.IsInstanceOfType(result[1], typeof(TestClass2));
        Assert.IsInstanceOfType(result[2], typeof(TestClass3));
        Assert.IsNull(result[3]);
        //should throw error due to type mismatch in polymorphism
        Assert.ThrowsExactly<NinoDataException>(() =>
        {
            var _ = NinoDeserializer.Deserialize<List<TestClass3>>(bytes);
        });
    }

    [TestMethod]
    public void TestInterfaceVariants()
    {
        Struct1 a = new()
        {
            A = 1,
            B = DateTime.Today,
            C = Guid.NewGuid()
        };
        // Data must be read as the type it was written as: a polymorphic payload carries a type id, a
        // concrete struct payload has no header.
        byte[] bytes = NinoSerializer.Serialize(a);
        Console.WriteLine(string.Join(",", bytes));
        Struct1 i11 = NinoDeserializer.Deserialize<Struct1>(bytes);
        Assert.AreEqual(a, i11);

        // polymorphic serialization and deserialization
        bytes = NinoSerializer.Serialize((ISerializable)a);
        Console.WriteLine(string.Join(",", bytes));
        ISerializable i1 = NinoDeserializer.Deserialize<ISerializable>(bytes);

        Assert.AreEqual(i1, i11);

        Assert.IsInstanceOfType(i1, typeof(Struct1));
        var result = (Struct1)i1;
        Assert.AreEqual(a.A, result.A);

        Class1 b = new()
        {
            A = 1,
            B = DateTime.Today,
            C = Guid.NewGuid(),
            D = a
        };

        bytes = NinoSerializer.Serialize((ISerializable)b);
        ISerializable i2 = NinoDeserializer.Deserialize<ISerializable>(bytes);
        Assert.IsInstanceOfType(i2, typeof(Class1));
        var result2 = (Class1)i2;
        Assert.AreEqual(b.A, result2.A);
        Assert.AreEqual(b.B, result2.B);
        Assert.AreEqual(b.C, result2.C);
        Assert.AreEqual((Struct1)b.D, (Struct1)result2.D);

        Struct2 c = new()
        {
            A = 1,
            B = DateTime.Today,
            C = "Test",
            D = b
        };

        bytes = NinoSerializer.Serialize((ISerializable)c);
        ISerializable i3 = NinoDeserializer.Deserialize<ISerializable>(bytes);
        Assert.IsInstanceOfType(i3, typeof(Struct2));
        var result3 = (Struct2)i3;

        Assert.AreEqual(c.A, result3.A);
        Assert.AreEqual(c.B, result3.B);
        Assert.AreEqual(c.C, result3.C);
        Assert.AreEqual(c.D.A, result3.D.A);
        Assert.AreEqual(c.D.B, result3.D.B);
        Assert.AreEqual(c.D.C, result3.D.C);
        Assert.AreEqual(((Struct1)c.D.D).A, ((Struct1)result3.D.D).A);
    }

    [TestMethod]
    public void TestModifyListMemberDataStructure()
    {
        List<IListElementClass> list = new()
        {
            new ListElementClass
            {
                Id = 1,
                Name = "Test",
                CreateTime = new DateTime(2025, 2, 22)
            },
            new ListElementClass2Renamed
            {
                Id = 2,
                Name = "Test2",
                CreateTime = new DateTime(2025, 2, 22)
            }
        };

        byte[] bytes = NinoSerializer.Serialize(list);
        Assert.IsNotNull(bytes);
        Console.WriteLine(string.Join(", ", bytes));

        List<IListElementClass> result = NinoDeserializer.Deserialize<List<IListElementClass>>(bytes);
        Assert.AreEqual(list.Count, result.Count);
        foreach (var item in list)
        {
            switch (item)
            {
                case ListElementClass listElementClass:
                    Assert.IsTrue(result[0] is ListElementClass);
                    Assert.AreEqual(listElementClass.Id, ((ListElementClass)result[0]).Id);
                    Assert.AreEqual(listElementClass.Name, ((ListElementClass)result[0]).Name);
                    Assert.AreEqual(listElementClass.CreateTime, ((ListElementClass)result[0]).CreateTime);
                    break;
                case ListElementClass2Renamed listElementClass2:
                    Assert.IsTrue(result[1] is ListElementClass2Renamed);
                    Assert.AreEqual(listElementClass2.Id, ((ListElementClass2Renamed)result[1]).Id);
                    Assert.AreEqual(listElementClass2.Name, ((ListElementClass2Renamed)result[1]).Name);
                    Assert.AreEqual(listElementClass2.CreateTime, ((ListElementClass2Renamed)result[1]).CreateTime);
                    break;
            }
        }
    }
}

[NinoType]
public abstract class FixedRunBase
{
    public int Id;
}

[NinoType]
public sealed class FixedRunOne : FixedRunBase
{
    public int X;
}

[NinoType]
public sealed class FixedRunTwo : FixedRunBase
{
    public int X;
    public int Y;
}
