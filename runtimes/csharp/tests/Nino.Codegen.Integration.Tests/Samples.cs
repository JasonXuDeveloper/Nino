using System;
using System.Collections.Generic;
using Nino.Core;

namespace Samples
{
    public enum Rank : byte { None, Bronze, Silver, Gold }

    [Flags]
    public enum Access { Read = 1, Write = 2, Admin = 4 }

    public enum Big : long { Small = 1, Huge = 1L << 40 }

    [NinoType]
    public struct Vec2
    {
        public float X;
        public float Y;
    }

    public readonly record struct PlayerId(long Value);

    /// <summary>A struct that is not raw (it holds a string): written member by member, without a header.</summary>
    [NinoType]
    public struct Tag
    {
        public string Name;
        public int Weight;
    }

    [NinoType]
    public sealed class Player
    {
        public PlayerId Id;
        public string Name;
        [NinoUtf8] public string Motto;
        public Rank Rank;
        public Access Access;
        public Big Big;
        public bool Online;
        public char Initial;
        public double Score;
        public decimal Balance;
        public Guid Session;
        public DateTime Joined;
        public TimeSpan Played;
        public List<Vec2> Path;
        public int[] Levels;
        public byte[] Avatar;
        public Dictionary<string, int[]> Inventory;
        public HashSet<int> Friends;
        public int? Maybe;
        public long?[] Gaps;
        public (int, string) Pair;
        public Tuple<int> Boxed;
        public KeyValuePair<string, Vec2> Spawn;
        public Tag Tag;
        public Animal Pet;
        public List<Animal> Zoo;
        public IShape Shape;
        public object Anything;
        public Saved Saved;
        public Tolerant Tolerant;
    }

    [NinoType]
    public abstract class Animal
    {
        public string Name;
    }

    [NinoType]
    public class Dog : Animal
    {
        public int Bones;
    }

    [NinoType]
    public sealed class Puppy : Dog
    {
        public bool Sleepy;
    }

    [NinoType]
    public sealed class Cat : Animal
    {
        public float Lives;
    }

    [NinoType]
    public interface IShape
    {
        double Area { get; set; }
    }

    [NinoType]
    public sealed class Square : IShape
    {
        public double Area { get; set; }
        public double Side;
    }

    [NinoType(format: NinoFormat.Keyed)]
    public sealed class Saved
    {
        [NinoFormerName("Hp")] public int Health;
        public string Note;
    }

    [NinoType(format: NinoFormat.VersionTolerant)]
    public sealed class Tolerant
    {
        public int A;
        public string B;
    }

    /// <summary>A raw struct with padding (3 bytes after A), which Nino writes zeroed.</summary>
    [NinoType]
    public struct Padded
    {
        public byte A;
        public int B;
    }

    /// <summary>Members of the shapes Player has none of, each read and written its own way in TypeScript.</summary>
    [NinoType]
    public sealed class Extras
    {
        public Padded Padded;
        public Padded[] PaddedArray;
        public (byte, long) RawPair;
        public int?[] Maybes;
        public (int?, string) NullablePair;
        public Dictionary<int, Vec2> Spots;
        public Dictionary<int, string> Names;
        public HashSet<long> Ids;
        public List<string> Words;
        public Rank[] Ranks;
        public string Text;
        [NinoUtf8] public string Ascii;
        public Guid[] Guids;
        public decimal[] Decimals;
    }

    /// <summary>
    /// Arrays and lists of every fixed-size number (typed arrays in TypeScript, copied in one block, at offsets of every
    /// alignment), and of the primitives that stay arrays.
    /// </summary>
    [NinoType]
    public sealed class Numbers
    {
        public byte Odd;
        public sbyte[] SBytes;
        public List<byte> ByteList;
        public short[] Shorts;
        public List<ushort> UShorts;
        public int[] Ints;
        public List<uint> UInts;
        public long[] Longs;
        public List<ulong> ULongs;
        public float[] Floats;
        public List<double> Doubles;
        public bool[] Bools;
        public List<char> Chars;
    }

    // Deep nesting: past 128 open class bodies, a body is deferred (see "Deep nesting" in docs/v4-design/binary-format.md).

    /// <summary>Deferred bodies follow the top-level object.</summary>
    [NinoType]
    public sealed class Chain
    {
        public int Value;
        public Chain Next;
    }

    /// <summary>Deferred behind a type id: the id is written in place, the body later.</summary>
    [NinoType]
    public class Link
    {
        public string Name;
        public Link Next;
    }

    [NinoType]
    public sealed class BigLink : Link
    {
        public long Extra;
    }

    /// <summary>Deferred inside a region: in a section at the end of the outermost one.</summary>
    [NinoType(format: NinoFormat.VersionTolerant)]
    public sealed class TolerantChain
    {
        public int Value;
        public TolerantChain Next;
    }

    [NinoType(format: NinoFormat.Keyed)]
    public sealed class KeyedChain
    {
        public int Value;
        public KeyedChain Next;
        public List<KeyedChain> More;
    }

    /// <summary>A tree: deferred bodies in lists.</summary>
    [NinoType]
    public sealed class Tree
    {
        public string Name;
        public List<Tree> Children;
    }

    /// <summary>Built by its constructor: never deferred, nested in place up to 512 bodies.</summary>
    [NinoType]
    public sealed record RecordChain(int Value, RecordChain Next);

    /// <summary>A struct that holds itself: no class body counts its nesting.</summary>
    [NinoType]
    public struct Nest
    {
        public int Value;
        public List<Nest> Inner;
    }

    /// <summary>A class around a struct that holds itself: its body and the struct's count together.</summary>
    [NinoType]
    public sealed class Den
    {
        public Nest Nest;
    }

    /// <summary>A union that holds itself, whose cases count their nesting.</summary>
    [NinoType]
    public union Burrow(List<Burrow>, string);

    [NinoType]
    public sealed class Warren
    {
        public Burrow Burrow;
    }

    /// <summary>
    /// A struct that holds itself through a class that is never deferred: the struct counts beside the class's body, two
    /// of the 512 a level.
    /// </summary>
    [NinoType]
    public struct Hook
    {
        public int Value;
        public Coupling Next;
    }

    [NinoType]
    public sealed record Coupling(Hook Link);

    /// <summary>
    /// A struct that holds one that nests, never itself: it counts no body, so it holds as many levels as
    /// <see cref="Coupling"/> alone.
    /// </summary>
    [NinoType]
    public struct Bogie
    {
        public string Name;
        public Coupling First;
    }

    /// <summary>A union that holds one that nests, never itself: it counts no body either.</summary>
    [NinoType]
    public union Shunt(Coupling, string);

    /// <summary>
    /// A struct with a slot anything fits, itself too: a slot that takes the stack of every type at each level
    /// overflows it (Rust's <c>read_boxed_apart</c>).
    /// </summary>
    [NinoType]
    public struct Locker
    {
        public object Content;
    }

    /// <summary>The struct below another class: <see cref="Coupling"/>'s levels start one body deeper.</summary>
    [NinoType]
    public sealed class Train
    {
        public Hook First;
    }

    /// <summary>A struct behind a type id, which the interface can hold again.</summary>
    [NinoType]
    public interface IParcel
    {
    }

    [NinoType]
    public struct Wrapping : IParcel
    {
        public int Layers;
        public IParcel Inside;
    }

    [NinoType]
    public sealed class Delivery
    {
        public IParcel Parcel;
    }

    /// <summary>
    /// A class that holds itself through what has no body of its own: an array of two dimensions, a union, and a
    /// struct as a member, in a list, as a nullable and as a generic struct. A deferred body is put in its place
    /// through each.
    /// </summary>
    [NinoType]
    public sealed class Cave
    {
        public int Value;
        public Cave[,] Caves;
        public Door Door;
        public List<Door> Doors;
        public Door? Back;
        public Duo<int, Cave> Duo;
        public Way Way;
    }

    [NinoType]
    public struct Door
    {
        public int Key;
        public Cave Cave;
    }

    [NinoType]
    public union Way(Cave, string);

    // Collections of themselves, which no layout describes: --roots names them, and each language declares a type.

    public sealed class Grove : List<Grove>
    {
    }

    /// <summary>Through a class body, which is deferred.</summary>
    public sealed class Thicket : List<Box<Thicket>>
    {
    }

    /// <summary>All of them, in a struct.</summary>
    [NinoType]
    public struct Deep
    {
        public Chain Chain;
        public Link Link;
        public TolerantChain Tolerant;
        public KeyedChain Keyed;
        public Tree Tree;
        public RecordChain Record;
        public Nest Nest;
    }

    // Generic types: generated as generic types, read and written with the codecs of their type arguments.

    /// <summary>One type parameter.</summary>
    [NinoType]
    public sealed class Box<T>
    {
        public string Label;
        public T Value;
    }

    /// <summary>Two type parameters, in a struct (not raw: its formatter counts its nesting).</summary>
    [NinoType]
    public struct Duo<TFirst, TSecond>
    {
        public TFirst First;
        public TSecond Second;
    }

    /// <summary>Type parameters in collections and in other generic types, in a keyed body.</summary>
    [NinoType(format: NinoFormat.Keyed)]
    public sealed class Many<T>
    {
        public List<T> Items;
        public Dictionary<string, T> ByName;
        public Box<T> Inner;
        public Duo<int, T> Pair;
        public Many<T> Next;
        public (int, T) Tuple;
    }

    /// <summary>Closed generic types as members: one and two arguments, nested, in collections.</summary>
    [NinoType]
    public sealed class Generics
    {
        public Box<int> Number;
        public Box<string> Text;
        public Duo<long, string> Duo;
        public Box<Box<int>> Nested;
        public Box<Duo<string, Vec2>> Mixed;
        public List<Box<int>> Boxes;
        public Many<Box<long>> Many;
        public Box<int[]> Array;
        public Dictionary<string, Duo<int, Box<string>>> ByName;
        public Box<List<Tag>> Tags;
        public Box<(int, string)> Tuple;
        public Box<int?> Maybe;
        public Box<KeyValuePair<string, long>> Entry;
        public Many<int> Ints;
    }

    /// <summary>
    /// <c>NinoNullable&lt;T&gt;</c> members, which Nino writes as their memory wherever they are (a presence and a
    /// value of a <c>T</c> each): alone, in an array and a list (of a value as large as its alignment, of a Guid and
    /// of a raw struct) and inside type arguments. Each language reads .NET's bytes and writes them back.
    /// </summary>
    [NinoType]
    public sealed class Sparse
    {
        public NinoNullable<int> One;
        public NinoNullable<Vec2> Point;
        public NinoNullable<long>[] Array;
        public List<NinoNullable<Rank>> List;
        public NinoNullable<Guid>[] Guids;
        public List<NinoNullable<Vec2>> Points;
        public Box<NinoNullable<int>> Boxed;
        public Box<List<NinoNullable<long>>> BoxedList;
    }

    /// <summary>
    /// Raw nullables as the elements of sequences other than arrays and lists (a queue, a set, a stack of a raw
    /// struct, nested sets, a set inside type arguments): a slot of a fixed size each, as in an array; as a
    /// dictionary's value, a presence byte and the value. Each language reads .NET's bytes and writes them back.
    /// </summary>
    [NinoType]
    public sealed class Slots
    {
        public Queue<long?> Queue;
        public HashSet<int?> Set;
        public Stack<Vec2?> Stack;
        public List<SortedSet<int?>> Nested;
        public Box<HashSet<int?>> BoxedSet;
        public Dictionary<int, long?> Map;
    }

    /// <summary>
    /// What is read new inside a collection that is read into: tuples, and what tuples and maps hold. No other type here
    /// holds a list of <c>TimeSpan</c> or <c>Access</c>, so <c>tsc</c> would find a function reading into one unused.
    /// </summary>
    [NinoType]
    public sealed class Ledger
    {
        public List<(byte, long)?> Rows;
        public List<(string, List<TimeSpan>)> Notes;
        public Dictionary<int, List<Access>> Days;
    }

    /// <summary>
    /// A generic subtype: written behind the id of its closed .NET name (Crate&lt;int&gt;), so a slot allows the closed
    /// types the assembly names (<see cref="Pens"/>'s values, in GenericSamples).
    /// </summary>
    [NinoType]
    public sealed class Crate<T> : Animal
    {
        public T Content;
    }

    /// <summary>A generic struct behind an interface: its closed types sit in the slots of IShape and object.</summary>
    [NinoType]
    public struct Patch<T> : IShape
    {
        public double Area { get; set; }
        public T Value;
    }

    /// <summary>Slots holding closed generic types next to the other types they allow.</summary>
    [NinoType]
    public sealed class Pens
    {
        public Animal Star;
        public List<Animal> Animals;
        public IShape Shape;
        public List<IShape> Shapes;
        public object Anything;
    }

    /// <summary>Reference tracking: a node may hold itself, and the same node is written once.</summary>
    [NinoType(trackReferences: true)]
    public sealed class Node
    {
        public Node Next;
    }

    /// <summary>A C# union: the type id of the case it holds (0 when empty), then the case's value.</summary>
    [NinoType]
    public union Shot(int, string, Vec2, Animal, List<long>);

    /// <summary>
    /// A union whose cases TypeScript cannot tell apart by their values (an int and a float are numbers, two lists
    /// arrays): tagged with each case's name there; Shot's are told apart, a plain TypeScript union.
    /// </summary>
    [NinoType]
    public union Amount(int, float, List<int>, List<string>);

    [NinoType]
    public sealed class Shots
    {
        public Shot One;
        public Shot Two;
        public Shot None;
        public List<Shot> Many;
        public Amount Amount;
        public List<Amount> Amounts;
    }

    /// <summary>Left out of TypeScript (<c>Half</c> has no TypeScript form), with a warning.</summary>
    [NinoType]
    public sealed class Halves
    {
        public Half Value;
    }
}
