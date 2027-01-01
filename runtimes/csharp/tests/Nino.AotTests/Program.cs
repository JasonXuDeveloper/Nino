using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Security.Cryptography;
using Nino.Core;
using Nino.Core.Internal;
using Nino.UnitTests.Subset.Blocks;
using Nino.UnitTests.Subset.Flat;

// Round trips of every kind of type Nino handles, run trimmed and with NativeAOT by CI. The hash of everything written
// is printed so the runs can be compared byte for byte (raw structs included: padding must be cleared the same way).

namespace Nino.AotTests;

[NinoType]
public class Plain
{
    public int Id;
    public string Name;
    public double Score { get; set; }
    public int[] Numbers;
    public List<string> Tags;
    public Dictionary<string, List<int>> Map;
    public int[][] Jagged;
    public HashSet<long> Set;
    public Point Where;
    public Point? MaybeWhere;
    public (int, string) Tuple;
    public KeyValuePair<int, string> Pair;
}

// A record struct, for the hash code of Holder.StructKey's keys.
[NinoType]
public record struct Point
{
    public float X;
    public float Y;
}

[NinoType]
public struct Padded
{
    public byte A;
    public long B;
    public byte C;
}

public struct Vec
{
    public float X;
    public double Y;
    public Inner In;
}

public struct Inner
{
    public short S;
    public long L;
}

/// <summary>
/// A raw struct holding a function pointer, which reflection may not describe under NativeAOT: its layout comes from the
/// generated registry (NinoFunctionPointerFields).
/// </summary>
public unsafe struct Callbacks
{
    public byte A;
    public delegate*<int> F;
    public nint N;
}

/// <summary>
/// A raw struct with fixed-size buffers and an inline array: how often their one field repeats is told by reflection
/// (the size of the buffer's own struct, an attribute), which NativeAOT keeps only for what is asked of it.
/// </summary>
public unsafe struct Repeated
{
    public byte A;
    public fixed short Numbers[3];
    public fixed bool Flags[2];
    public Three<long?> Optional;
    public Three<Inner> Inners;
}

[InlineArray(3)]
public struct Three<T>
{
    private T _element;
}

public unsafe struct RepeatedIn<T> where T : unmanaged
{
    public byte A;
    private fixed int _numbers[2];
    public T Last;

    public static RepeatedIn<T> Of(int second, T last)
    {
        RepeatedIn<T> value;
        Unsafe.InitBlock(&value, 0xCC, (uint)sizeof(RepeatedIn<T>));
        (value.A, value._numbers[0], value._numbers[1], value.Last) = (1, 2, second, last);
        return value;
    }
}

[NinoType]
public unsafe struct RepeatedMembers
{
    public string Name;
    public fixed int Numbers[3];
    public Repeated Raw;
    public Three<int>[] Many;
}

public struct Vec2
{
    public int A;
    public long B;
}

[NinoType]
public class WithRaw
{
    public Padded P;
    public Vec V;
    public Vec[] Vs;
    public List<Padded> Ps;
}

[NinoType]
public abstract class Shape
{
    public string Label;
}

[NinoType]
public class Circle : Shape
{
    public float Radius;
}

[NinoType]
public class Rect : Shape
{
    public float W, H;
}

[NinoType]
public interface IAnimal
{
    string Name { get; set; }
}

[NinoType]
public class Dog : IAnimal
{
    public string Name { get; set; }
    public int Barks;
}

[NinoType]
public class Box<T>
{
    public T Value;
    public List<T> Items;
}

// Closed only by GetFixedSize<T>, the boxed methods and IsSupported (with typeof): the generator registers those too.
[NinoType]
public record struct Pair<TKey, TValue>(TKey Key, TValue Value);

[NinoType(format: NinoFormat.Keyed)]
public class KeyedThing
{
    public int A;
    public string B;
}

[NinoType(format: NinoFormat.VersionTolerant)]
public class TolerantThing
{
    public int A;
    public List<Shape> Shapes;
}

[NinoType, NinoPooled]
public sealed partial class Packet
{
    public int Id;
    public List<int> Values;

    private static partial IEnumerable<Packet> OnNinoPoolWarmup() => null;
    #pragma warning disable CA1822 // The generator declares this pool callback as an instance method.
    private partial void OnNinoPoolReturn() { }
    #pragma warning restore CA1822
}

[NinoType(trackReferences: true)]
public class Node
{
    public int Value;
    public Node Next;
    public List<Node> Children;
}

[NinoType]
public class Holder
{
    public Shape One;
    public List<Shape> Many;
    public Shape[] Arr;
    public IAnimal Pet;
    public Box<int> IntBox;
    public Box<Shape> ShapeBox;
    public Dictionary<int, Shape> ShapeMap;
    public Queue<int> Q;
    public Stack<string> S;
    public LinkedList<int> LL;
    public SortedDictionary<string, int> Sorted;
    public IList<int> IL;
    public IReadOnlyList<string> IRL;
    public IDictionary<string, int> ID;
    public List<Point> Points;
    public Point[] PointArr;
    public int?[] NullableArr;
    public List<int?> NullableList;
    public Dictionary<Point, Shape> StructKey;
}

// Nino.Immutable's formatters, reached from generated code (members) and top level. Hash-ordered collections have
// keys whose hash codes are the same in every process (not strings), so the payload hash compares across runs.
[NinoType]
public class Frozen
{
    public ImmutableArray<int> Array;
    public ImmutableList<string> List;
    public ImmutableHashSet<long> Set;
    public ImmutableSortedSet<string> Sorted;
    public ImmutableQueue<int> Queue;
    public ImmutableStack<string> Stack;
    public ImmutableDictionary<int, Shape> Map;
    public ImmutableSortedDictionary<int, string> SortedMap;
}

// Collections of another assembly's types: their formatters are that assembly's, reached at run time without
// reflection.
[NinoType]
public sealed class Foreign
{
    public BlockWaypoint[] Blocks;
    public List<BlockWaypoint> BlockList;
    public LinkedList<BlockWaypoint> BlockNodes;
    public Dictionary<int, BlockWaypoint> BlockMap;
    public FixedTupleSealed[] Fixed;
    public List<FixedTupleSealed> FixedList;
    public Dictionary<int, FixedTupleSealed> FixedMap;
    public FlatShortTexts[] Flat;
    public List<FlatShortTexts> FlatList;
    public Dictionary<int, FlatShortTexts> FlatMap;
}

// Collections that hold themselves: each level is the generated nesting formatter, a direct call that counts the depth.
public sealed class SelfTree : List<SelfTree> { }

public sealed class SelfMap : Dictionary<string, SelfMap> { }

[NinoType]
public sealed class SelfHolder
{
    public SelfTree Tree;
    public SelfMap Map;
}

public static class Program
{
    private static int _failures;
    private static readonly MemoryStream AllBytes = new();

    private static byte[] Ser<T>(T value)
    {
        var bytes = NinoSerializer.Serialize(value);
        AllBytes.Write(bytes);
        return bytes;
    }

    // Generic code: the generator cannot see these closed types.
    private static List<T> GenericList<T>(List<T> list) =>
        NinoDeserializer.Deserialize<List<T>>(NinoSerializer.Serialize(list));

    private static SortedSet<T> GenericSet<T>(SortedSet<T> set) =>
        NinoDeserializer.Deserialize<SortedSet<T>>(NinoSerializer.Serialize(set));

    private static void Check(bool ok, string what)
    {
        Console.WriteLine((ok ? "PASS " : "FAIL ") + what);
        if (!ok)
            _failures++;
    }

    /// <summary>What the formatter of another assembly's type has, known here without reflection.</summary>
    private static void CheckForeign<T, TFormatter>(NinoElementKind kind, int size)
        where TFormatter : struct, INinoFormatter<T> =>
        Check(NinoKind.Of<T, TFormatter>() == kind && default(TFormatter).FixedSize == size,
            string.Concat("kind and size of another assembly's ", typeof(T).Name));

    /// <summary>A collection of these values as bytes: the count, then each value written alone, after its key.
    /// </summary>
    private static IEnumerable<byte> Bytes<T>(T[] values, bool keys = false) =>
        BitConverter.GetBytes(values.Length).Concat(values.SelectMany((value, i) =>
            (keys ? BitConverter.GetBytes(i) : Array.Empty<byte>()).Concat(NinoSerializer.Serialize(value))));

    private static void CheckListDictionary(int count, string what)
    {
        var comparer = Comparer<Plain>.Create((left, right) => left.Id.CompareTo(right.Id));
        var source = new ListDictionary(comparer);
        for (int i = count - 1; i >= 0; i--)
            source.Add(new Plain { Id = i }, null);

        var original = new ListDictionary(comparer) { { new Plain { Id = -1 }, null } };
        var destination = original;
        NinoDeserializer.Deserialize(Ser(source), ref destination);
        Check(ReferenceEquals(original, destination) &&
              destination.Keys.Cast<Plain>().Select(key => key.Id).SequenceEqual(Enumerable.Range(0, count).Reverse()) &&
              destination.Contains(new Plain { Id = 0 }) && !destination.Contains(new Plain { Id = -1 }), what);
    }

    public static int Main()
    {
        var p = new Plain
        {
            Id = 7, Name = "seven", Score = 1.5, Numbers = new[] { 1, 2, 3 }, Tags = new List<string> { "a", "b" },
            Map = new Dictionary<string, List<int>> { ["x"] = new List<int> { 9, 8 } },
            Jagged = new[] { new[] { 1 }, new[] { 2, 3 } }, Set = new HashSet<long> { 5, 6 },
            Where = new Point { X = 1, Y = 2 }, MaybeWhere = new Point { X = 3, Y = 4 }, Tuple = (4, "four"),
            Pair = new KeyValuePair<int, string>(1, "one")
        };
        var p2 = NinoDeserializer.Deserialize<Plain>(Ser(p));
        Check(p2.Id == 7 && p2.Name == "seven" && p2.Score == 1.5 && p2.Numbers.SequenceEqual(p.Numbers)
              && p2.Tags.SequenceEqual(p.Tags) && p2.Map["x"].SequenceEqual(new[] { 9, 8 })
              && p2.Jagged[1].SequenceEqual(new[] { 2, 3 }) && p2.Set.SetEquals(p.Set)
              && p2.Where.Y == 2 && p2.MaybeWhere.Value.X == 3 && p2.Tuple == (4, "four") && p2.Pair.Value == "one",
            "plain class with collections");

        var pt = NinoDeserializer.Deserialize<Point>(Ser(new Point { X = 5, Y = 6 }));
        Check(pt.X == 5 && pt.Y == 6, "struct");

        Shape s = new Circle { Label = "c", Radius = 2 };
        var s2 = NinoDeserializer.Deserialize<Shape>(Ser(s));
        Check(s2 is Circle c && c.Radius == 2 && c.Label == "c", "polymorphic base -> subtype");

        var h = new Holder
        {
            One = new Rect { Label = "r", W = 1, H = 2 },
            Many = new List<Shape> { new Circle { Radius = 1 }, new Rect { W = 3 }, null },
            Arr = new Shape[] { new Rect { H = 9 } },
            Pet = new Dog { Name = "rex", Barks = 3 },
            IntBox = new Box<int> { Value = 4, Items = new List<int> { 1, 2 } },
            ShapeBox = new Box<Shape> { Value = new Circle { Radius = 8 }, Items = new List<Shape> { new Rect() } },
            ShapeMap = new Dictionary<int, Shape> { [1] = new Circle { Radius = 5 } },
            Q = new Queue<int>(new[] { 1, 2 }), S = new Stack<string>(new[] { "a", "b" }),
            LL = new LinkedList<int>(new[] { 7, 8 }),
            Sorted = new SortedDictionary<string, int> { ["b"] = 2, ["a"] = 1 },
            IL = new List<int> { 3, 4 }, IRL = new List<string> { "z" },
            ID = new Dictionary<string, int> { ["k"] = 1 },
            Points = new List<Point> { new() { X = 1 } }, PointArr = new[] { new Point { Y = 2 } },
            NullableArr = new int?[] { 1, null }, NullableList = new List<int?> { null, 2 },
            StructKey = new Dictionary<Point, Shape> { [new Point { X = 1 }] = new Rect { W = 4 } },
        };
        var h2 = NinoDeserializer.Deserialize<Holder>(Ser(h));
        Check(h2.One is Rect r && r.H == 2 && h2.Many[0] is Circle && h2.Many[1] is Rect { W: 3 } && h2.Many[2] == null
              && h2.Arr[0] is Rect { H: 9 } && h2.Pet is Dog { Name: "rex", Barks: 3 }
              && h2.IntBox.Value == 4 && h2.IntBox.Items.SequenceEqual(new[] { 1, 2 })
              && h2.ShapeBox.Value is Circle { Radius: 8 } && h2.ShapeBox.Items[0] is Rect
              && h2.ShapeMap[1] is Circle { Radius: 5 } && h2.Q.SequenceEqual(new[] { 1, 2 })
              && h2.S.SequenceEqual(h.S) && h2.LL.SequenceEqual(new[] { 7, 8 }) && h2.Sorted["b"] == 2
              && h2.IL.SequenceEqual(new[] { 3, 4 }) && h2.IRL[0] == "z" && h2.ID["k"] == 1
              && h2.Points[0].X == 1 && h2.PointArr[0].Y == 2 && h2.NullableArr[1] == null && h2.NullableList[1] == 2
              && h2.StructKey[new Point { X = 1 }] is Rect { W: 4 },
            "polymorphic members, generic NinoType, collections, interfaces");

        var gb = NinoDeserializer.Deserialize<Box<string>>(Ser(new Box<string> { Value = "v", Items = new List<string> { "i" } }));
        Check(gb.Value == "v" && gb.Items[0] == "i", "generic NinoType top level");

        var k = NinoDeserializer.Deserialize<KeyedThing>(Ser(new KeyedThing { A = 1, B = "b" }));
        Check(k.A == 1 && k.B == "b", "keyed format");

        var t = NinoDeserializer.Deserialize<TolerantThing>(Ser(new TolerantThing { A = 2, Shapes = new List<Shape> { new Circle { Radius = 3 } } }));
        Check(t.A == 2 && t.Shapes[0] is Circle { Radius: 3 }, "version tolerant format");

        var pk = NinoDeserializer.Deserialize<Packet>(Ser(new Packet { Id = 1, Values = new List<int> { 1, 2 } }));
        Check(pk.Id == 1 && pk.Values.Count == 2, "pooled deserialize");
        pk.ReturnToPool();
        var pk2 = NinoDeserializer.Deserialize<Packet>(Ser(new Packet { Id = 2, Values = new List<int> { 3 } }));
        Check(ReferenceEquals(pk, pk2) && pk2.Id == 2 && pk2.Values.SequenceEqual(new[] { 3 }), "pooled instance reused");

        var a = new Node { Value = 1 };
        var b = new Node { Value = 2, Next = a };
        a.Next = b;
        a.Children = new List<Node> { b, a };
        var a2 = NinoDeserializer.Deserialize<Node>(Ser(a));
        Check(a2.Next.Next == a2 && a2.Children[0] == a2.Next && a2.Children[1] == a2 && a2.Next.Value == 2, "reference tracking (cycle)");

        var existing = new Plain { Id = 0, Tags = new List<string> { "old" } };
        var keepTags = existing.Tags;
        NinoDeserializer.Deserialize(Ser(p), ref existing);
        Check(existing.Id == 7 && existing.Tags.SequenceEqual(new[] { "a", "b" }) && ReferenceEquals(existing.Tags, keepTags), "deserialize into existing object (reuse)");

        var boxed = NinoSerializer.SerializeBoxed(new Circle { Radius = 6 }, typeof(Shape));
        var ub = NinoDeserializer.DeserializeBoxed(boxed, typeof(Shape));
        Check(ub is Circle { Radius: 6 }, "boxed serialize/deserialize");

        // A generic [NinoType] is never of fixed size (-1, as on the JIT); before, NativeAOT threw "no formatter".
        Check(NinoSerializer.GetFixedSize<Pair<int, short>>() == -1, "GetFixedSize of a closed generic NinoType");
        var pb = NinoSerializer.SerializeBoxed(new Pair<int, long>(1, 2), typeof(Pair<int, long>));
        Check(NinoDeserializer.DeserializeBoxed(pb, typeof(Pair<int, long>)) is Pair<int, long> { Key: 1, Value: 2 },
            "boxed calls of a closed generic NinoType");
        Check(NinoSerializer.IsSupported(typeof(Pair<byte, byte>)), "IsSupported of a closed generic NinoType");
        AllBytes.Write(pb);

        var tree = new SelfTree { new SelfTree { new SelfTree() }, new SelfTree() };
        var self = NinoDeserializer.Deserialize<SelfHolder>(Ser(new SelfHolder
            { Tree = tree, Map = new SelfMap { ["a"] = new SelfMap { ["b"] = new SelfMap() } } }));
        var topTree = NinoDeserializer.Deserialize<SelfTree>(Ser(tree));
        Check(self.Tree.Count == 2 && self.Tree[0][0].Count == 0 && self.Map["a"]["b"].Count == 0 &&
              topTree[0].Count == 1, "collections that hold themselves");
        var deep = new byte[4 * 100_000 + 4];
        for (int i = 0; i < 100_000; i++)
            deep[4 * i] = 1;
        try
        {
            NinoDeserializer.Deserialize<SelfTree>(deep);
            Check(false, "self-holding collection nested past MaxDepth throws");
        }
        catch (NinoDataException)
        {
            Check(true, "self-holding collection nested past MaxDepth throws");
        }

        var lst = NinoDeserializer.Deserialize<List<Dictionary<string, int[]>>>(Ser(new List<Dictionary<string, int[]>> { new() { ["q"] = new[] { 1 } } }));
        Check(lst[0]["q"][0] == 1, "top-level nested built-in collections");

        var wr = new WithRaw
        {
            P = new Padded { A = 1, B = 2, C = 3 }, V = new Vec { X = 1.5f, Y = 2.5, In = new Inner { S = 7, L = 8 } },
            Vs = new[] { new Vec { X = 3, In = new Inner { L = 9 } } }, Ps = new List<Padded> { new() { C = 4 } }
        };
        var wr2 = NinoDeserializer.Deserialize<WithRaw>(Ser(wr));
        Check(wr2.P.A == 1 && wr2.P.B == 2 && wr2.P.C == 3 && wr2.V.Y == 2.5 && wr2.V.In.S == 7 && wr2.V.In.L == 8
              && wr2.Vs[0].In.L == 9 && wr2.Ps[0].C == 4, "raw structs with padding");
        var pd = NinoDeserializer.Deserialize<Padded>(Ser(new Padded { A = 5, B = 6, C = 7 }));
        Check(pd.A == 5 && pd.B == 6 && pd.C == 7, "padded raw NinoType struct top level");

        unsafe
        {
            // The function pointer zero-extended, the nint sign-extended: the bytes of every runtime (spec §5.2).
            var cb = Ser(new Callbacks { A = 1, F = (delegate*<int>)(nuint)0x87654321u, N = -2 });
            var cbBack = NinoDeserializer.Deserialize<Callbacks>(cb);
            Check(Convert.ToHexString(cb) == "01000000000000002143658700000000FEFFFFFFFFFFFFFF" &&
                  (nuint)cbBack.F == 0x87654321u && cbBack.N == -2, "raw struct with a function pointer");
        }

        unsafe
        {
            // Memory that is no zero before the fields are set: the padding, between the elements too, is written as zeros.
            Repeated repeated;
            Unsafe.InitBlock(&repeated, 0xCC, (uint)sizeof(Repeated));
            repeated.A = 1;
            for (int i = 0; i < 3; i++)
            {
                repeated.Numbers[i] = (short)(2 + i);
                repeated.Optional[i] = i == 1 ? null : 5 - i;
                repeated.Inners[i].S = (short)(6 + i);
                repeated.Inners[i].L = -1 - i;
            }

            repeated.Flags[0] = true;
            repeated.Flags[1] = false;
            const string Hex = "0100" + "020003000400" + "0100" + "000000000000" +
                "01000000000000000500000000000000" + "00000000000000000000000000000000" + "01000000000000000300000000000000" +
                "0600000000000000FFFFFFFFFFFFFFFF" + "0700000000000000FEFFFFFFFFFFFFFF" + "0800000000000000FDFFFFFFFFFFFFFF";
            Check(Convert.ToHexString(Ser(repeated)) == Hex &&
                  Convert.ToHexString(Ser(NinoDeserializer.Deserialize<Repeated>(Convert.FromHexString(Hex)))) == Hex,
                "raw struct with fixed-size buffers and inline arrays");
            Check(Convert.ToHexString(Ser(RepeatedIn<short>.Of(3, 4))) == "01000000" + "0200000003000000" + "04000000",
                "generic raw struct with a private fixed-size buffer");

            var members = new RepeatedMembers { Name = "r", Raw = repeated, Many = new Three<int>[2] };
            members.Numbers[2] = 7;
            members.Many[1][2] = 8;
            var membersBack = NinoDeserializer.Deserialize<RepeatedMembers>(Ser(members));
            Check(membersBack.Name == "r" && membersBack.Numbers[2] == 7 && membersBack.Many[1][2] == 8 &&
                  Convert.ToHexString(Ser(membersBack.Raw)) == Hex, "fixed-size buffer and inline arrays as members");
        }

        var fr = new Frozen
        {
            Array = ImmutableArray.Create(1, 2, 3), List = ImmutableList.Create("a", "b"),
            Set = ImmutableHashSet.Create(5L, 6L, 7L), Sorted = ImmutableSortedSet.Create("z", "y"),
            Queue = ImmutableQueue.Create(8, 9), Stack = ImmutableStack.Create("bottom", "top"),
            Map = ImmutableDictionary<int, Shape>.Empty.Add(1, new Circle { Radius = 2 }).Add(2, new Rect { W = 3 }),
            SortedMap = ImmutableSortedDictionary<int, string>.Empty.Add(2, "two").Add(1, "one"),
        };
        var fr2 = NinoDeserializer.Deserialize<Frozen>(Ser(fr));
        Check(fr2.Array.SequenceEqual(fr.Array) && fr2.List.SequenceEqual(fr.List) && fr2.Set.SetEquals(fr.Set)
              && fr2.Sorted.SequenceEqual(new[] { "y", "z" }) && fr2.Queue.SequenceEqual(fr.Queue)
              && fr2.Stack.SequenceEqual(fr.Stack) && fr2.Map[1] is Circle { Radius: 2 } && fr2.Map[2] is Rect { W: 3 }
              && fr2.SortedMap.Keys.SequenceEqual(new[] { 1, 2 }) && fr2.SortedMap[2] == "two",
            "immutable collections as members");

        var imap = NinoDeserializer.Deserialize<ImmutableDictionary<int, string>>(
            Ser(Enumerable.Range(0, 100).ToImmutableDictionary(i => i, i => i.ToString())));
        Check(imap.Count == 100 && imap[42] == "42", "immutable dictionary top level");
        var iset = NinoDeserializer.Deserialize<ImmutableHashSet<int>>(Ser(ImmutableHashSet.Create(4, 5)));
        Check(iset.Count == 2 && iset.Contains(5), "immutable hash set top level");
        var iarr = NinoDeserializer.Deserialize<ImmutableArray<Point>>(Ser(ImmutableArray.Create(new Point { X = 1, Y = 2 })));
        Check(iarr.Length == 1 && iarr[0].Y == 2, "immutable array of structs top level");

        CheckListDictionary(2, "ListDictionary public-API refill");
        CheckListDictionary(NinoSettings.DefaultMaxHashCollisions + 2, "ListDictionary checked node refill");

        CheckForeign<BlockWaypoint, CachedFormatter<BlockWaypoint>>(NinoElementKind.Block, 15);
        CheckForeign<FixedTupleSealed, CachedFormatter<FixedTupleSealed>>(NinoElementKind.PerValue, 17);
        CheckForeign<FlatShortTexts, CachedFormatter<FlatShortTexts>>(NinoElementKind.PerValue, -1);
        var blocks = Enumerable.Range(0, 40).Select(static i => new BlockWaypoint
        {
            X = i, Y = -i, Stamp = (i * 1000, (short)-i), Visited = i % 3 == 0
        }).ToArray();
        var fixeds = Enumerable.Range(0, 40).Select(static i => new FixedTupleSealed { Id = i, T = (i, -i) }).ToArray();
        var flats = Enumerable.Range(0, 40).Select(static i => i % 7 == 6 ? null : new FlatShortTexts
        {
            Id = i, First = string.Concat("text ", i.ToString()), Second = i % 3 == 0 ? null : "\u00FC"
        }).ToArray();
        var foreignBytes = new byte[] { 1 }.Concat(Bytes(blocks)).Concat(Bytes(blocks)).Concat(Bytes(blocks))
            .Concat(Bytes(blocks, keys: true))
            .Concat(Bytes(fixeds)).Concat(Bytes(fixeds)).Concat(Bytes(fixeds, keys: true))
            .Concat(Bytes(flats)).Concat(Bytes(flats)).Concat(Bytes(flats, keys: true)).ToArray();
        var foreign = NinoDeserializer.Deserialize<Foreign>(foreignBytes);
        Check(foreign.Blocks.SequenceEqual(blocks) && foreign.BlockList.SequenceEqual(blocks)
              && foreign.BlockNodes.SequenceEqual(blocks) && foreign.BlockMap[39].Equals(blocks[39])
              && foreign.FixedMap[39].T == (39, -39) && foreign.FlatMap[38].Second == "\u00FC"
              && foreign.FlatList[6] == null && Ser(foreign).SequenceEqual(foreignBytes),
            "collections of another assembly's types");

        // Block types are moved by a 16-byte shuffle where Ssse3.IsSupported, a check made at run time here: NativeAOT
        // compiles x64 code for SSE2 and emits pshufb only behind that check, else a software form (1,000 (int, long)
        // were written 200 times as slowly as under the JIT). pshufb takes an index's low four bits, the software form
        // gives a zero from 16 on.
        if (Ssse3.IsSupported)
        {
            var shuffled = NinoBlockPlan<int, UnmanagedFormatter<int>>.Shuffle(
                Vector128.Create((byte)0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15), Vector128.Create((byte)0x11));
            Check(shuffled.GetElement(0) == 1, "block shuffles by SSSE3 (pshufb)");
        }

        Console.WriteLine("payload sha256: " + Convert.ToHexString(SHA256.HashData(AllBytes.ToArray())));

        // Types the generator cannot see (built at run time from generic code) need dynamic code; without it Nino
        // says so instead of failing in the runtime.
        try
        {
            var gl = GenericList(new List<Vec2> { new() { A = 1, B = 2 } });
            var gs = GenericSet(new SortedSet<long> { 3, 1, 2 });
            Check(gl[0].B == 2 && gs.SequenceEqual(new long[] { 1, 2, 3 }), "runtime-built formatters (generic code)");
        }
        catch (InvalidOperationException e) when (!RuntimeFeature.IsDynamicCodeSupported)
        {
            Check(e.Message.Contains("cannot build formatters at run time"), string.Concat("runtime-built formatters refused without dynamic code: ", e.Message.AsSpan(0, 60)));
        }

        Console.WriteLine(_failures == 0 ? "ALL PASSED" : $"{_failures} FAILED");
        return _failures == 0 ? 0 : 1;
    }
}
