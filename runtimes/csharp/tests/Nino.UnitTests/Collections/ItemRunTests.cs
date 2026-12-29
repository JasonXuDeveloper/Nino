using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;
using Nino.Core.CompilerServices;
using Nino.Core.Internal;

#nullable disable
namespace Nino.UnitTests;

/// <summary>A value without references that stands for an object: its formatter writes the object.</summary>
public struct ItemHandle
{
    public int Index;
}

/// <summary>Writes the chain a handle stands for, whose bodies nest and are deferred as those of any member.</summary>
public struct ItemHandleFormatter : INinoFormatter<ItemHandle>
{
    [ThreadStatic] internal static List<DeepLink> Chains;

    public void Serialize(ItemHandle value, ref Writer writer) =>
        default(NinoGen.Nino_UnitTests_DeepLinkFormatter).Serialize(Chains[value.Index], ref writer);

    public void Deserialize(ref Reader reader, ref ItemHandle value)
    {
        DeepLink chain = null;
        default(NinoGen.Nino_UnitTests_DeepLinkFormatter).Deserialize(ref reader, ref chain);
        value.Index = Chains.Count;
        Chains.Add(chain);
    }
}

[NinoType(format: NinoFormat.VersionTolerant)]
public sealed class ItemHandleNode
{
    public ItemHandleNode Next;

    [NinoMemberFormatter(typeof(DictionaryFormatter<int, ItemHandle, UnmanagedFormatter<int>, ItemHandleFormatter>))]
    public Dictionary<int, ItemHandle> Handles;

    public int After;
}

/// <summary>A class its constructor makes: no flat type, and its body cannot be written later.</summary>
[NinoType]
public sealed record RowNote(int Id, string Text);

/// <summary>A class of a dictionary, which is no part of an item; its body can be written later.</summary>
[NinoType]
public sealed class RowMap
{
    public Dictionary<int, int> Values;
    public string Text;
}

[NinoType]
public sealed class RowNode
{
    public RowNode Next;
    public List<RowNote> Notes;
    public RowMap[] Maps;
    public int After;
}

/// <summary>The layout of <see cref="RowNode"/> in collections that are written value by value.</summary>
[NinoType]
public sealed class LinkedRowNode
{
    public LinkedRowNode Next;
    public LinkedList<RowNote> Notes;
    public LinkedList<RowMap> Maps;
    public int After;
}

/// <summary>
/// The loop over a run of items (<see cref="NinoItemRuns"/>) takes the writer's free bytes by value where its item
/// calls no formatter; everything else keeps the caller's writer, with its depth and its deferred bodies.
/// </summary>
[TestClass]
public class ItemRunTests
{
    /// <summary>
    /// A dictionary whose keys and values have no references is still written through the caller's writer where the
    /// value's formatter opens class bodies: they count from the depth of the body around the dictionary, and the deep
    /// ones follow it.
    /// </summary>
    [TestMethod]
    [DataRow(1)]
    [DataRow(NinoDepth.Inline - 2)]
    [DataRow(NinoDepth.Inline - 1)]
    [DataRow(NinoDepth.Inline)]
    [DataRow(NinoDepth.Inline + 3)]
    public void AValueWithoutReferencesMayOpenBodies(int depth)
    {
        int[] lengths = { 0, 1, 3, NinoDepth.Inline - 1, NinoDepth.Inline, NinoDepth.Inline + 5 };
        ItemHandleFormatter.Chains = lengths.Select(Chain).ToList();
        ItemHandleNode root = null;
        for (int i = 0; i < depth; i++)
        {
            var handles = Enumerable.Range(0, lengths.Length).ToDictionary(k => k, k => new ItemHandle { Index = k });
            if (i % 2 != 0)
                handles.Remove(1);
            root = new ItemHandleNode { Next = root, Handles = handles, After = i };
        }

        byte[] bytes = NinoSerializer.Serialize(root);
        ItemHandleFormatter.Chains = new List<DeepLink>();
        var read = NinoDeserializer.Deserialize<ItemHandleNode>(bytes);
        for (int i = depth - 1; i >= 0; i--, read = read.Next)
        {
            Assert.AreEqual(i, read.After);
            Assert.AreEqual(i % 2 != 0 ? lengths.Length - 1 : lengths.Length, read.Handles.Count);
            foreach (var handle in read.Handles)
            {
                int length = 0;
                for (var link = ItemHandleFormatter.Chains[handle.Value.Index]; link != null; link = link.Next)
                    Assert.AreEqual(++length, link.Value);
                Assert.AreEqual(lengths[handle.Key], length);
            }
        }

        Assert.IsNull(read);
    }

    /// <summary>
    /// A row of bodies that write at the cursor and nothing else goes through a writer of its loop's own, which counts
    /// no depth: not where the bodies around the row are so many that these are deferred.
    /// </summary>
    [TestMethod]
    [DataRow(1)]
    [DataRow(NinoDepth.Inline - 1)]
    [DataRow(NinoDepth.Inline)]
    [DataRow(NinoDepth.Inline + 1)]
    [DataRow(NinoDepth.Inline + 7)]
    public void RowsOfCursorBodiesAreDeferredLikeTheirValues(int depth)
    {
        Assert.IsTrue(typeof(INinoCursorBody).IsAssignableFrom(typeof(NinoGen.Nino_UnitTests_RowNoteFormatter)));
        Assert.IsTrue(typeof(INinoCursorBody).IsAssignableFrom(typeof(NinoGen.Nino_UnitTests_RowMapFormatter)));
        Assert.AreEqual(NinoBodyTraits.Deferrable, default(NinoGen.Nino_UnitTests_RowMapFormatter).BodyTraits);

        RowNode root = null;
        LinkedRowNode linked = null;
        for (int i = 0; i < depth; i++)
        {
            var notes = Enumerable.Range(0, i % 5)
                .Select(k => k == 3 ? null : new RowNote(k, k % 2 == 0 ? "note" + i : "\u540D" + k)).ToList();
            var maps = Enumerable.Range(0, (i + 2) % 5).Select(k => k == 2 ? null : new RowMap
            {
                Values = Enumerable.Range(0, k).ToDictionary(x => x, x => x * i),
                Text = "map" + k,
            }).ToArray();
            root = new RowNode { Next = root, Notes = notes, Maps = maps, After = i };
            linked = new LinkedRowNode
            {
                Next = linked, Notes = new LinkedList<RowNote>(notes), Maps = new LinkedList<RowMap>(maps), After = i,
            };
        }

        byte[] bytes = NinoSerializer.Serialize(root);
        CollectionAssert.AreEqual(NinoSerializer.Serialize(linked), bytes);
        var read = NinoDeserializer.Deserialize<RowNode>(bytes);
        for (; root != null; root = root.Next, read = read.Next)
        {
            Assert.AreEqual(root.After, read.After);
            CollectionAssert.AreEqual(root.Notes, read.Notes);
            Assert.AreEqual(root.Maps.Length, read.Maps.Length);
            for (int i = 0; i < root.Maps.Length; i++)
            {
                Assert.AreEqual(root.Maps[i]?.Text, read.Maps[i]?.Text);
                CollectionAssert.AreEquivalent(root.Maps[i]?.Values, read.Maps[i]?.Values);
            }
        }

        Assert.IsNull(read);
    }

    private static DeepLink Chain(int length)
    {
        DeepLink chain = null;
        for (int i = length; i > 0; i--)
            chain = new DeepLink { Value = i, Next = chain };
        return chain;
    }

    /// <summary>Pairs of a fixed size that is not their memory's: packed, with a free entry, and enumerated.</summary>
    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(3)]
    [DataRow(40)]
    public void FixedSizePairsWriteEachPair(int count)
    {
        var start = new DateTimeOffset(2024, 2, 29, 1, 2, 3, TimeSpan.FromMinutes(330));
        var dates = Enumerable.Range(0, count + 1).ToDictionary(i => i * 7, i => start.AddHours(i));
        AssertPairs<DateTimeOffset, DateTimeOffsetFormatter>(dates);
        dates.Remove(0);
        AssertPairs<DateTimeOffset, DateTimeOffsetFormatter>(dates);
        AssertPairs<DateTimeOffset, DateTimeOffsetFormatter>(new Dictionary<int, DateTimeOffset>(dates));
    }

    private static void AssertPairs<TValue, TValueFormatter>(Dictionary<int, TValue> values)
        where TValueFormatter : struct, INinoFormatter<TValue>
    {
        byte[] Bytes(Action<NinoArrayBufferWriter> write)
        {
            using var buffer = new NinoArrayBufferWriter();
            write(buffer);
            return buffer.WrittenSpan.ToArray();
        }

        byte[] expected = Bytes(buffer =>
        {
            var writer = new Writer(buffer);
            writer.WriteLength(values.Count);
            foreach (var pair in values)
            {
                default(UnmanagedFormatter<int>).Serialize(pair.Key, ref writer);
                default(TValueFormatter).Serialize(pair.Value, ref writer);
            }

            writer.Flush();
        });
        CollectionAssert.AreEqual(expected, Bytes(buffer =>
        {
            var writer = new Writer(buffer);
            default(DictionaryFormatter<int, TValue, UnmanagedFormatter<int>, TValueFormatter>).Serialize(values,
                ref writer);
            writer.Flush();
        }));
        CollectionAssert.AreEqual(expected, Bytes(buffer =>
        {
            var writer = new Writer(buffer);
            NinoDictionary<int, TValue, UnmanagedFormatter<int>, TValueFormatter>.WriteEnumerated(values, values.Count,
                ref writer);
            writer.Flush();
        }));
        var read = NinoDeserializer.Deserialize<Dictionary<int, TValue>>(expected);
        CollectionAssert.AreEqual(values.ToArray(), read.ToArray());
    }

    /// <summary>
    /// A formatter that is itself an item is written without a writer (<see cref="INinoFormatter.HasCursorItem"/>), so
    /// none of its parts may hand one to a formatter.
    /// </summary>
    [TestMethod]
    public void NoCursorItemCallsAFormatter()
    {
        int items = 0;
        foreach (var type in new[] { typeof(NinoSerializer).Assembly, typeof(ItemRunTests).Assembly }
                     .SelectMany(assembly => assembly.GetTypes()))
        {
            if (!type.IsValueType || type.ContainsGenericParameters || !typeof(INinoFormatter).IsAssignableFrom(type))
                continue;
            var formatter = (INinoFormatter)Activator.CreateInstance(type, nonPublic: true);
            if (!formatter.HasCursorItem)
                continue;
            items++;
            Assert.AreEqual(NinoLeaves.None, formatter.Leaves & NinoLeaves.Write, type.FullName);
        }

        Assert.IsTrue(items > 0);
    }
}
