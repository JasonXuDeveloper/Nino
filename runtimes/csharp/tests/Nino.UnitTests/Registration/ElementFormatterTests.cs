using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Runtime.CompilerServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;
using Nino.Core.CompilerServices;
using Nino.Core.Internal;
using Nino.UnitTests;

// A user's formatter with nothing but Serialize and Deserialize, bound as the element of every collection.
[assembly: NinoFormatter(typeof(LabelFormatter))]

namespace Nino.UnitTests;

/// <summary>A value Nino has no formatter for: its code, then its text.</summary>
public readonly record struct Label(string Text, int Code);

/// <summary>Writes a <see cref="Label"/> as a <c>(int, string)</c> is written. No capability members.</summary>
public struct LabelFormatter : INinoFormatter<Label>
{
    public void Serialize(Label value, ref Writer writer)
    {
        writer.Write(value.Code);
        writer.Write(value.Text);
    }

    public void Deserialize(ref Reader reader, ref Label value)
    {
        reader.Read(out int code);
        reader.Read(out string text);
        value = new Label(text, code);
    }
}

[NinoType(format: NinoFormat.VersionTolerant)]
public sealed class LabelCollections
{
    public List<Label> List;
    public Label[] Array;
    public HashSet<Label> Set;
    public Dictionary<Label, Label> Map;
    public LinkedList<Label> Linked;
    public Queue<Label> Queue;
    public Stack<Label> Stack;
    public IList<Label> Interface;
    public ImmutableArray<Label> Immutable;
}

[NinoType(format: NinoFormat.VersionTolerant)]
public sealed class TupleCollections
{
    public List<(int, string)> List;
    public (int, string)[] Array;
    public HashSet<(int, string)> Set;
    public Dictionary<(int, string), (int, string)> Map;
    public LinkedList<(int, string)> Linked;
    public Queue<(int, string)> Queue;
    public Stack<(int, string)> Stack;
    public IList<(int, string)> Interface;
    public ImmutableArray<(int, string)> Immutable;
}

/// <summary>Six bytes on the wire (X, then Y), eight in memory: its padding is never written.</summary>
public struct Cell
{
    public int X;
    public short Y;
}

/// <summary>A user's formatter of <see cref="Cell"/> with the block members: collections move cells as blocks.</summary>
public struct CellBlockFormatter : INinoFormatter<Cell>
{
    public void Serialize(Cell value, ref Writer writer) => WriteFixed(in value, ref writer.Reserve(6));

    public void Deserialize(ref Reader reader, ref Cell value) => ReadBlock(ref value, ref reader.ReadBlock(6));

    public int FixedSize => 6;

    public void WriteFixed(in Cell value, ref byte destination)
    {
        Unsafe.WriteUnaligned(ref destination, value.X);
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref destination, 4), value.Y);
    }

    public NinoBlockMap BlockMap()
    {
        var cell = default(Cell);
        return new NinoBlockMap().Item<int, UnmanagedFormatter<int>>(NinoBlocks.Offset(ref cell, ref cell.X))
            .Item<short, UnmanagedFormatter<short>>(NinoBlocks.Offset(ref cell, ref cell.Y));
    }

    public void ReadBlock(ref Cell value, ref byte source)
    {
        value.X = Unsafe.ReadUnaligned<int>(ref source);
        value.Y = Unsafe.ReadUnaligned<short>(ref Unsafe.Add(ref source, 4));
    }
}

/// <summary>The same bytes as <see cref="CellBlockFormatter"/>, value by value: no capability members.</summary>
public struct CellPlainFormatter : INinoFormatter<Cell>
{
    public void Serialize(Cell value, ref Writer writer)
    {
        writer.Write(value.X);
        writer.Write(value.Y);
    }

    public void Deserialize(ref Reader reader, ref Cell value)
    {
        reader.Read(out value.X);
        reader.Read(out value.Y);
    }
}

/// <summary>A sealed class Nino has no formatter for, as the value of collections and dictionaries.</summary>
public sealed class Note
{
    public int Code;
    public string Text;
}

/// <summary>Writes a <see cref="Note"/> (not null) as a <c>(int, string)</c>. No capability members.</summary>
public struct NotePlainFormatter : INinoFormatter<Note>
{
    public void Serialize(Note value, ref Writer writer)
    {
        writer.Write(value.Code);
        writer.Write(value.Text);
    }

    public void Deserialize(ref Reader reader, ref Note value)
    {
        value ??= new Note();
        reader.Read(out value.Code);
        reader.Read(out value.Text);
    }
}

/// <summary>
/// The bytes of <see cref="NotePlainFormatter"/>, with the members a generated formatter of a polymorphic base has: a
/// loop over a run of any collection's storage (counting its calls), and a body that opens no class body.
/// </summary>
public struct NoteLoopFormatter : INinoFormatter<Note>
{
    [ThreadStatic] public static int RunLoops;

    public void Serialize(Note value, ref Writer writer) => default(NotePlainFormatter).Serialize(value, ref writer);

    public void Deserialize(ref Reader reader, ref Note value) =>
        default(NotePlainFormatter).Deserialize(ref reader, ref value);

    public int BodyTraits => 0;

    public bool HasRunLoop => true;

    public bool HasKeyedRunLoop => true;

    // Nino.Core's own loop over the run (each key as the run says, each value through Serialize).
    public void WriteRun(in NinoRun run, ref Writer writer)
    {
        RunLoops++;
        NinoRun.WriteEach<Note, NotePlainFormatter>(in run, ref writer);
    }

    public void WriteRow(ref byte first, int count, bool counted, ref Writer writer) =>
        NinoRun.WriteRow<NoteLoopFormatter>(ref first, count, counted, IntPtr.Size, ref writer);
}

/// <summary>
/// The bytes of <see cref="NotePlainFormatter"/>, with the prefetch a generated formatter of a class has in a project
/// with automatic prefetch: an element's bytes (large, so the smallest long collection
/// prefetches) and the objects its members point to (counting the calls).
/// </summary>
public struct NotePrefetchFormatter : INinoFormatter<Note>
{
    [ThreadStatic] public static int MemberPrefetches;

    public void Serialize(Note value, ref Writer writer) => default(NotePlainFormatter).Serialize(value, ref writer);

    public void Deserialize(ref Reader reader, ref Note value) =>
        default(NotePlainFormatter).Deserialize(ref reader, ref value);

    public int PrefetchBytes => 1 << 30;

    public bool HasMemberPrefetch => true;

    public int PrefetchMembers(object value)
    {
        MemberPrefetches++;
        return NinoPrefetched.At(Unsafe.As<Note>(value).Text);
    }
}

/// <summary>As <see cref="NotePrefetchFormatter"/>, prefetching the elements' own objects only.</summary>
public struct NoteObjectPrefetchFormatter : INinoFormatter<Note>
{
    public void Serialize(Note value, ref Writer writer) => default(NotePlainFormatter).Serialize(value, ref writer);

    public void Deserialize(ref Reader reader, ref Note value) =>
        default(NotePlainFormatter).Deserialize(ref reader, ref value);

    public int PrefetchBytes => 24;
}

/// <summary>
/// Users' formatters as the elements of collections: one with only Serialize and Deserialize (every capability of
/// <see cref="INinoFormatter{T}"/> its default), one with the block members, one with the loops of a polymorphic
/// base and two with the prefetch of long collections, each writing the bytes of the type it stands in for.
/// </summary>
[TestClass]
public class ElementFormatterTests
{
    private static readonly Label[] Labels = { new("a", 1), new("bc", -2), new("", 3), new(null, 4) };

    private static readonly Cell[] Cells = Enumerable.Range(0, 37)
        .Select(i => new Cell { X = i * 1_000_003, Y = (short)(i - 18) }).ToArray();

    [TestMethod]
    public void PlainFormatterHasNoCapabilities()
    {
        Assert.AreEqual(-1, NinoBlockPlan<Label, LabelFormatter>.Size);
        Assert.AreEqual(NinoElementKind.PerValue, NinoKind.Of<Label, LabelFormatter>());
        Assert.AreEqual(-1, NinoBlockPlan<Cell, CellPlainFormatter>.Size);
        Assert.AreEqual(-1, NinoKind.Stride<Cell, CellPlainFormatter>());
        Assert.AreEqual(6, NinoBlockPlan<Cell, CellBlockFormatter>.Size);
        Assert.AreEqual(6, NinoKind.Stride<Cell, CellBlockFormatter>());
        Assert.IsFalse(NinoKind<LabelFormatter>.SizedWrite);
        Assert.IsFalse(NinoKind<LabelFormatter>.ExternalWrite);
        Assert.IsTrue(NinoKind<ArrayFormatter<Label, LabelFormatter>>.SizedWrite);
        Assert.IsTrue(NinoKind<UnmanagedListFormatter<List<int>, int>>.ExternalWrite);
        Assert.AreEqual(int.MaxValue, NinoKind<LabelFormatter>.PrefetchThreshold);
        Assert.IsFalse(NinoKind<LabelFormatter>.PrefetchMembers);
    }

    [TestMethod]
    public void PlainFormatterAsElementOfEveryCollection()
    {
        var value = new LabelCollections
        {
            List = Labels.ToList(),
            Array = Labels,
            Set = new HashSet<Label>(Labels),
            Map = Labels.ToDictionary(x => x, x => new Label(x.Text + "!", -x.Code)),
            Linked = new LinkedList<Label>(Labels),
            Queue = new Queue<Label>(Labels),
            Stack = new Stack<Label>(Labels),
            Interface = Labels.ToList(),
            Immutable = Labels.ToImmutableArray(),
        };
        static (int, string) T(Label x) => (x.Code, x.Text);
        var tuples = new TupleCollections
        {
            List = Labels.Select(T).ToList(),
            Array = Labels.Select(T).ToArray(),
            Set = new HashSet<(int, string)>(Labels.Select(T)),
            Map = value.Map.ToDictionary(x => T(x.Key), x => T(x.Value)),
            Linked = new LinkedList<(int, string)>(Labels.Select(T)),
            Queue = new Queue<(int, string)>(Labels.Select(T)),
            Stack = new Stack<(int, string)>(Labels.Select(T)),
            Interface = Labels.Select(T).ToList(),
            Immutable = Labels.Select(T).ToImmutableArray(),
        };

        byte[] bytes = NinoSerializer.Serialize(value);
        CollectionAssert.AreEqual(NinoSerializer.Serialize(tuples), bytes);

        var read = NinoDeserializer.Deserialize<LabelCollections>(bytes);
        CollectionAssert.AreEqual(value.List, read.List);
        CollectionAssert.AreEqual(value.Array, read.Array);
        Assert.IsTrue(value.Set.SetEquals(read.Set));
        CollectionAssert.AreEquivalent(value.Map.ToList(), read.Map.ToList());
        CollectionAssert.AreEqual(value.Linked.ToList(), read.Linked.ToList());
        CollectionAssert.AreEqual(value.Queue.ToList(), read.Queue.ToList());
        CollectionAssert.AreEqual(value.Stack.ToList(), read.Stack.ToList());
        CollectionAssert.AreEqual(value.Interface.ToList(), read.Interface.ToList());
        CollectionAssert.AreEqual(value.Immutable.ToList(), read.Immutable.ToList());

        // Resolved at run time rather than named by generated code.
        CollectionAssert.AreEqual(NinoSerializer.Serialize(tuples.List), NinoSerializer.Serialize(value.List));
        CollectionAssert.AreEqual(value.List,
            NinoDeserializer.Deserialize<List<Label>>(NinoSerializer.Serialize(value.List)));
    }

    [TestMethod]
    public void BlockFormatterAsElementOfEveryCollection()
    {
        var pairs = Cells.Select(c => (c.X, c.Y)).ToArray();
        RoundTrip<List<Cell>, ListFormatter<List<Cell>, Cell, CellBlockFormatter>,
            ListFormatter<List<Cell>, Cell, CellPlainFormatter>>(Cells.ToList(),
            NinoSerializer.Serialize(pairs.ToList()), x => x);
        RoundTrip<Cell[], ArrayFormatter<Cell, CellBlockFormatter>, ArrayFormatter<Cell, CellPlainFormatter>>(
            Cells, NinoSerializer.Serialize(pairs), x => x);
        RoundTrip<HashSet<Cell>, HashSetFormatter<HashSet<Cell>, Cell, CellBlockFormatter>,
            HashSetFormatter<HashSet<Cell>, Cell, CellPlainFormatter>>(new HashSet<Cell>(Cells),
            NinoSerializer.Serialize(new HashSet<(int, short)>(pairs)), x => x);
        RoundTrip<Dictionary<int, Cell>, DictionaryFormatter<int, Cell, UnmanagedFormatter<int>, CellBlockFormatter>,
            DictionaryFormatter<int, Cell, UnmanagedFormatter<int>, CellPlainFormatter>>(
            Cells.ToDictionary(c => c.X), NinoSerializer.Serialize(pairs.ToDictionary(c => c.X)), x => x.Values);
        RoundTrip<LinkedList<Cell>, CollectionFormatter<LinkedList<Cell>, Cell, CellBlockFormatter>,
            CollectionFormatter<LinkedList<Cell>, Cell, CellPlainFormatter>>(new LinkedList<Cell>(Cells),
            NinoSerializer.Serialize(new LinkedList<(int, short)>(pairs)), x => x);
        RoundTrip<Queue<Cell>, QueueFormatter<Cell, CellBlockFormatter>, QueueFormatter<Cell, CellPlainFormatter>>(
            new Queue<Cell>(Cells), NinoSerializer.Serialize(new Queue<(int, short)>(pairs)), x => x);
        RoundTrip<Stack<Cell>, StackFormatter<Cell, CellBlockFormatter>, StackFormatter<Cell, CellPlainFormatter>>(
            new Stack<Cell>(Cells), NinoSerializer.Serialize(new Stack<(int, short)>(pairs)), x => x);
    }

    [TestMethod]
    public void LoopFormatterAsElementOfEveryCollection()
    {
        Assert.IsFalse(NinoKind<NotePlainFormatter>.Runs);
        Assert.IsTrue(NinoKind<NoteLoopFormatter>.Runs);
        Assert.IsFalse(NinoElements.OutlineWriteEach<Note, NotePlainFormatter>());
        Assert.IsTrue(NinoElements.OutlineWriteEach<Note, NoteLoopFormatter>());

        var notes = Enumerable.Range(0, 9).Select(i => new Note { Code = i * 7 - 20, Text = "n" + i }).ToArray();
        static bool Same(IEnumerable<Note> a, IEnumerable<Note> b) =>
            a.Select(x => (x.Code, x.Text)).SequenceEqual(b.Select(x => (x.Code, x.Text)));
        int runs = NoteLoopFormatter.RunLoops;

        Check<List<Note>, ListFormatter<List<Note>, Note, NoteLoopFormatter>,
            ListFormatter<List<Note>, Note, NotePlainFormatter>>(notes.ToList(), x => x);
        Check<Note[], ArrayFormatter<Note, NoteLoopFormatter>, ArrayFormatter<Note, NotePlainFormatter>>(notes, x => x);
        Check<Queue<Note>, QueueFormatter<Note, NoteLoopFormatter>, QueueFormatter<Note, NotePlainFormatter>>(
            new Queue<Note>(notes), x => x);
        Check<Stack<Note>, StackFormatter<Note, NoteLoopFormatter>, StackFormatter<Note, NotePlainFormatter>>(
            new Stack<Note>(notes), x => x);
        Check<HashSet<Note>, HashSetFormatter<HashSet<Note>, Note, NoteLoopFormatter>,
            HashSetFormatter<HashSet<Note>, Note, NotePlainFormatter>>(new HashSet<Note>(notes), x => x);
        Check<LinkedList<Note>, CollectionFormatter<LinkedList<Note>, Note, NoteLoopFormatter>,
            CollectionFormatter<LinkedList<Note>, Note, NotePlainFormatter>>(new LinkedList<Note>(notes), x => x);
        Assert.IsTrue(NoteLoopFormatter.RunLoops >= runs + 3, "arrays, lists and sets write through the loop");

        // Every key whose memory is its wire form, and strings, take the run loop, a dictionary with a removed entry
        // too (the run skips the free entry); a key of no fixed size does not.
        runs = NoteLoopFormatter.RunLoops;
        Check<Dictionary<int, Note>, DictionaryFormatter<int, Note, UnmanagedFormatter<int>, NoteLoopFormatter>,
            DictionaryFormatter<int, Note, UnmanagedFormatter<int>, NotePlainFormatter>>(
            notes.ToDictionary(x => x.Code), x => x.Values);
        Check<Dictionary<uint, Note>, DictionaryFormatter<uint, Note, UnmanagedFormatter<uint>, NoteLoopFormatter>,
            DictionaryFormatter<uint, Note, UnmanagedFormatter<uint>, NotePlainFormatter>>(
            notes.ToDictionary(x => (uint)x.Code), x => x.Values);
        Check<Dictionary<long, Note>, DictionaryFormatter<long, Note, UnmanagedFormatter<long>, NoteLoopFormatter>,
            DictionaryFormatter<long, Note, UnmanagedFormatter<long>, NotePlainFormatter>>(
            notes.ToDictionary(x => (long)x.Code << 40), x => x.Values);
        Check<Dictionary<string, Note>, DictionaryFormatter<string, Note, StringFormatter, NoteLoopFormatter>,
            DictionaryFormatter<string, Note, StringFormatter, NotePlainFormatter>>(
            notes.ToDictionary(x => x.Text), x => x.Values);
        Check<Dictionary<short, Note>, DictionaryFormatter<short, Note, UnmanagedFormatter<short>, NoteLoopFormatter>,
            DictionaryFormatter<short, Note, UnmanagedFormatter<short>, NotePlainFormatter>>(
            notes.ToDictionary(x => (short)x.Code), x => x.Values);
        var removed = notes.ToDictionary(x => x.Code);
        removed.Remove(notes[3].Code);
        Check<Dictionary<int, Note>, DictionaryFormatter<int, Note, UnmanagedFormatter<int>, NoteLoopFormatter>,
            DictionaryFormatter<int, Note, UnmanagedFormatter<int>, NotePlainFormatter>>(removed, x => x.Values);
        Assert.AreEqual(runs + 6, NoteLoopFormatter.RunLoops, "int, uint, long, string and short keys, an entry removed");
        Check<Dictionary<string, Note>, DictionaryFormatter<string, Note, Utf8StringFormatter, NoteLoopFormatter>,
            DictionaryFormatter<string, Note, Utf8StringFormatter, NotePlainFormatter>>(
            notes.ToDictionary(x => x.Text), x => x.Values);
        Assert.AreEqual(runs + 6, NoteLoopFormatter.RunLoops, "UTF-8 keys go value by value");

        // The same bytes and values through both formatters, and read back.
        void Check<T, TLoop, TPlain>(T value, Func<T, IEnumerable<Note>> items)
            where TLoop : struct, INinoFormatter<T>
            where TPlain : struct, INinoFormatter<T>
        {
            byte[] bytes = NinoDirect.Serialize<T, TPlain>(value);
            CollectionAssert.AreEqual(bytes, NinoDirect.Serialize<T, TLoop>(value), typeof(T).Name);
            Assert.IsTrue(Same(items(value), items(NinoDirect.Deserialize<T, TLoop>(bytes))), typeof(T).Name);
        }
    }

    [TestMethod]
    public void PrefetchFormatterAsElementOfLongArraysAndLists()
    {
        Assert.IsTrue(NinoKind<NotePrefetchFormatter>.PrefetchMembers);
        Assert.IsFalse(NinoKind<NoteObjectPrefetchFormatter>.PrefetchMembers);
        Assert.AreEqual(NinoPrefetch.Supported, NinoKind<NotePrefetchFormatter>.PrefetchThreshold != int.MaxValue);
        Assert.AreEqual(NinoPrefetch.Supported, NinoKind<NoteObjectPrefetchFormatter>.PrefetchThreshold != int.MaxValue);

        // Longer than any threshold of NotePrefetchFormatter's, shuffled so the objects are not in allocation order.
        var notes = Enumerable.Range(0, 3000).Select(i => new Note { Code = i, Text = "n" + i }).ToArray();
        var random = new Random(346);
        for (int i = notes.Length - 1; i > 0; i--)
        {
            int j = random.Next(i + 1);
            (notes[i], notes[j]) = (notes[j], notes[i]);
        }

        byte[] bytes = NinoDirect.Serialize<Note[], ArrayFormatter<Note, NotePlainFormatter>>(notes);
        int prefetches = NotePrefetchFormatter.MemberPrefetches;
        CollectionAssert.AreEqual(bytes, NinoDirect.SerializePrefetched<Note, NotePrefetchFormatter>(notes));
        CollectionAssert.AreEqual(bytes, NinoDirect.SerializePrefetched<Note, NotePrefetchFormatter>(notes.ToList()));
        CollectionAssert.AreEqual(bytes, NinoDirect.SerializePrefetched<Note, NoteObjectPrefetchFormatter>(notes));
        Assert.AreEqual(NinoPrefetch.Supported, NotePrefetchFormatter.MemberPrefetches > prefetches,
            "the members of the elements ahead are prefetched where the runtime prefetches");

        // Count member visits on the ordinary paths, including the values inside strided entries.
        int beforeShort = NotePrefetchFormatter.MemberPrefetches;
        NinoDirect.Serialize<Note[], ArrayFormatter<Note, NotePrefetchFormatter>>(notes.Take(32).ToArray());
        Assert.AreEqual(beforeShort, NotePrefetchFormatter.MemberPrefetches, "short run");
        Check<Note[], ArrayFormatter<Note, NotePrefetchFormatter>, ArrayFormatter<Note, NotePlainFormatter>>(notes);
        Check<HashSet<Note>, HashSetFormatter<HashSet<Note>, Note, NotePrefetchFormatter>, HashSetFormatter<HashSet<Note>, Note, NotePlainFormatter>>(
            new HashSet<Note>(notes));
        Check<Dictionary<int, Note>, DictionaryFormatter<int, Note, UnmanagedFormatter<int>, NotePrefetchFormatter>,
            DictionaryFormatter<int, Note, UnmanagedFormatter<int>, NotePlainFormatter>>(
            notes.ToDictionary(note => note.Code));

        void Check<T, TPrefetch, TPlain>(T value)
            where TPrefetch : struct, INinoFormatter<T>
            where TPlain : struct, INinoFormatter<T>
        {
            int before = NotePrefetchFormatter.MemberPrefetches;
            CollectionAssert.AreEqual(NinoDirect.Serialize<T, TPlain>(value), NinoDirect.Serialize<T, TPrefetch>(value));
            Assert.AreEqual(NinoPrefetch.Supported, NotePrefetchFormatter.MemberPrefetches > before, typeof(T).Name);
        }

        // Read into the existing objects, as the interceptors of a top-level Deserialize(data, ref value) do.
        var existing = notes.Select(x => new Note { Code = -1 }).ToArray();
        for (int i = 0; i < existing.Length; i++)
            (existing[i], existing[notes[i].Code]) = (existing[notes[i].Code], existing[i]);
        var objects = existing.ToArray();
        prefetches = NotePrefetchFormatter.MemberPrefetches;
        NinoDirect.Deserialize<Note[], ArrayFormatter<Note, NotePrefetchFormatter>>(bytes, ref existing);
        Assert.AreEqual(NinoPrefetch.Supported, NotePrefetchFormatter.MemberPrefetches > prefetches, "reuse");
        prefetches = NotePrefetchFormatter.MemberPrefetches;
        var fresh = NinoDirect.Deserialize<Note[], ArrayFormatter<Note, NotePrefetchFormatter>>(bytes);
        Assert.AreEqual(notes.Length, fresh.Length);
        Assert.AreEqual(prefetches, NotePrefetchFormatter.MemberPrefetches, "fresh slots");
        CollectionAssert.AreEqual(objects, existing, "the objects are kept");
        CollectionAssert.AreEqual(notes.Select(x => (x.Code, x.Text)).ToList(),
            existing.Select(x => (x.Code, x.Text)).ToList());
    }

    /// <summary>
    /// <paramref name="value"/> written by the block formatter and the plain one: <paramref name="bytes"/> (the same
    /// elements as <c>(int, short)</c>) both times, and read back by both.
    /// </summary>
    private static void RoundTrip<T, TBlock, TPlain>(T value, byte[] bytes, System.Func<T, IEnumerable<Cell>> elements)
        where TBlock : struct, INinoFormatter<T>
        where TPlain : struct, INinoFormatter<T>
    {
        CollectionAssert.AreEqual(bytes, NinoDirect.Serialize<T, TBlock>(value), typeof(TBlock).Name);
        CollectionAssert.AreEqual(bytes, NinoDirect.Serialize<T, TPlain>(value), typeof(TPlain).Name);
        CollectionAssert.AreEqual(elements(value).ToList(), elements(NinoDirect.Deserialize<T, TBlock>(bytes)).ToList());
        CollectionAssert.AreEqual(elements(value).ToList(), elements(NinoDirect.Deserialize<T, TPlain>(bytes)).ToList());
    }
}
