using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core;

// The sample types of the corpus. Every wire feature a runtime outside .NET can support is reachable from one of the
// root types the cases name. Renaming or reordering anything here changes the corpus (type ids hash the full name).
namespace Conformance
{
    // ------------------------------------------------------------------ enums, every underlying type

    public enum E8 : sbyte { Min = sbyte.MinValue, Zero = 0, Max = sbyte.MaxValue }
    public enum EU8 : byte { Zero = 0, Max = byte.MaxValue }
    public enum E16 : short { Min = short.MinValue, Max = short.MaxValue }
    public enum EU16 : ushort { Zero = 0, Max = ushort.MaxValue }
    public enum E32 { Min = int.MinValue, Zero = 0, Max = int.MaxValue }
    public enum EU32 : uint { Zero = 0, Max = uint.MaxValue }
    public enum E64 : long { Min = long.MinValue, Max = long.MaxValue }
    public enum EU64 : ulong { Zero = 0, Max = ulong.MaxValue }

    [Flags]
    public enum Permissions : byte { None = 0, Read = 1, Write = 2, Execute = 4, All = Read | Write | Execute }

    [Flags]
    public enum WideFlags : ulong { None = 0, Low = 1, High = 1UL << 63 }

    // ------------------------------------------------------------------ primitives

    [NinoType]
    public sealed class Integers
    {
        public sbyte I8;
        public byte U8;
        public short I16;
        public ushort U16;
        public int I32;
        public uint U32;
        public long I64;
        public ulong U64;
        public Int128 I128;
        public UInt128 U128;
    }

    [NinoType]
    public sealed class Floats
    {
        public Half F16;
        public float F32;
        public double F64;
    }

    [NinoType]
    public sealed class Scalars
    {
        public bool Flag;
        public char Char;
        public decimal Decimal;
        public Guid Guid;
        public TimeSpan Span;
        public DateOnly Date;
        public TimeOnly Time;
    }

    [NinoType]
    public sealed class Dates
    {
        public DateTime Utc;
        public DateTime Local;
        public DateTime Unspecified;
        public DateTimeOffset Offset;
    }

    [NinoType]
    public sealed class Enums
    {
        public E8 A;
        public EU8 B;
        public E16 C;
        public EU16 D;
        public E32 E;
        public EU32 F;
        public E64 G;
        public EU64 H;
        public Permissions Flags;
        public WideFlags Wide;
        public E32[] Array;
    }

    [NinoType]
    public sealed class BigValues
    {
        public BigInteger Big;
        public Version Version;
    }

    // ------------------------------------------------------------------ strings and bytes

    [NinoType]
    public sealed class Strings
    {
        public string Text;
        [NinoUtf8] public string Utf8;
    }

    [NinoType]
    public sealed class StringCollections
    {
        public string[] Array;
        public List<string> List;
        [NinoUtf8] public string Utf8A;
        public string Plain;
        [NinoUtf8] public string Utf8B;
    }

    [NinoType]
    public sealed class Bytes
    {
        public byte[] Array;
        public List<byte> List;
        public sbyte[] Signed;
    }

    // ------------------------------------------------------------------ objects and structs

    [NinoType]
    public sealed class Point
    {
        public int X;
        public int Y;
    }

    /// <summary>Raw: written as its 8 bytes.</summary>
    [NinoType]
    public struct Vec2
    {
        public float X;
        public float Y;
    }

    /// <summary>Raw with padding: 1 byte, 7 zeroed bytes, 8 bytes (canonical 64-bit layout).</summary>
    [NinoType]
    public struct Padded
    {
        public byte A;
        public long B;
    }

    /// <summary>
    /// Raw although it holds nullables: an unmanaged struct is its memory (spec 5.1). 4 bytes, 4 of padding, a
    /// <c>long?</c> (flag, 7 of padding, the value), a <c>decimal?</c> (flag, 7 of padding, 16 bytes) and a
    /// <c>NinoNullable&lt;int&gt;</c> (two ints), 4 of padding at the end: 56 bytes.
    /// </summary>
    [NinoType]
    public struct RawOptional
    {
        public int Id;
        public long? Total;
        public decimal? Price;
        public NinoNullable<int> Count;
    }

    /// <summary><see cref="RawOptional"/> as a member and in runs.</summary>
    [NinoType]
    public sealed class RawOptionals
    {
        public RawOptional One;
        public RawOptional[] Array;
        public List<RawOptional> List;
        public RawOptional? Maybe;
    }

    /// <summary>Raw with padding in the middle and at the end: byte, pad 1, short, int, byte, pad 3.</summary>
    [NinoType]
    public struct Mixed
    {
        public byte A;
        public short B;
        public int C;
        public byte D;
    }

    /// <summary>Raw, packed: no padding.</summary>
    [NinoType]
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct Packed
    {
        public byte A;
        public long B;
        public short C;
    }

    /// <summary>Raw, with an explicit size larger than its fields (trailing zero bytes).</summary>
    [NinoType]
    [StructLayout(LayoutKind.Sequential, Size = 16)]
    public struct Sized
    {
        public int A;
    }

    /// <summary>Raw, holding raw structs and an enum.</summary>
    [NinoType]
    public struct Nested
    {
        public Padded Inner;
        public Vec2 Position;
        public EU8 Kind;
        public bool Flag;
    }

    /// <summary>Not raw (holds a string): member by member, no header.</summary>
    [NinoType]
    public struct Label
    {
        public string Name;
        public int Weight;
    }

    [NinoType]
    public sealed class Structs
    {
        public Vec2 Vec;
        public Padded Padded;
        public Mixed Mixed;
        public Packed Packed;
        public Sized Sized;
        public Nested Nested;
        public Label Label;
        public Vec2[] VecArray;
        public List<Padded> PaddedList;
        public Mixed[] MixedArray;
        public Label[] Labels;
        public (byte, long) RawTuple;
        public (int, string) Tuple;
        public KeyValuePair<string, Vec2> Pair;
    }

    // Plain structs (no [NinoType]) holding BCL structs: raw, in the canonical layout (spec §5.2), the value tuples
    // placed by 64-bit CoreCLR's auto-layout rule, which Mono, IL2CPP, .NET Framework and 32-bit runtimes convert to.

    /// <summary>Value tuples of mixed sizes: (int, long) is the long then the int; (byte, short) the short then the byte.</summary>
    public struct HoldsTuples
    {
        public int A;
        public (int, long) B;
        public (byte, short) C;
        public (byte, long, int) D;
    }

    /// <summary>Pairs: sequential, key then value.</summary>
    public struct HoldsPairs
    {
        public byte A;
        public KeyValuePair<int, long> P;
        public KeyValuePair<long, byte> Q;
    }

    /// <summary>Tuples inside tuples: a struct item comes after the primitive ones.</summary>
    public struct HoldsNestedTuples
    {
        public byte A;
        public (int, (byte, long)) X;
        public ((byte, short), long) Y;
    }

    /// <summary>BCL leaves, alone and inside tuples.</summary>
    public struct HoldsBclLeaves
    {
        public byte A;
        public Guid G;
        public decimal D;
        public TimeSpan S;
        public (int, TimeSpan) T;
        public (byte, decimal) M;
        public (byte, Guid) U;
    }

    /// <summary>Nullables inside a raw struct: the flag, then the value at its alignment.</summary>
    public struct HoldsNullables
    {
        public byte A;
        public int? B;
        public (int, long)? C;
    }

    /// <summary>Int128 inside a raw struct: 16 bytes aligned to 16, after the byte's 15 bytes of padding.</summary>
    public struct HoldsWide
    {
        public byte A;
        public Int128 B;
        public UInt128 C;
    }

    /// <summary>DateTimeOffset inside a raw struct: .NET 10's fields, the offset in minutes at 0, the UTC ticks at 8.</summary>
    public struct HoldsOffset
    {
        public int A;
        public DateTimeOffset B;
    }

    /// <summary>nint and nuint inside a raw struct: 8 bytes on every runtime, sign- and zero-extended.</summary>
    public struct HoldsPointers
    {
        public int A;
        public nint B;
        public nuint C;
    }

    [NinoType]
    public sealed class BclRaw
    {
        public HoldsTuples Tuples;
        public HoldsPairs Pairs;
        public HoldsNestedTuples Nested;
        public HoldsBclLeaves Leaves;
        public HoldsTuples[] TupleArray;
        public List<HoldsPairs> PairList;
    }

    [NinoType]
    public sealed class BclRawNullables
    {
        public HoldsNullables Nullables;
        public HoldsNullables[] Array;
    }

    [NinoType]
    public sealed class BclRawHost
    {
        public HoldsWide Wide;
        public HoldsPointers Pointers;
        public HoldsWide[] Wides;
        public Int128?[] Gaps;
    }

    /// <summary>Not written to TypeScript, whose DateTime is a Date (milliseconds, written as UTC).</summary>
    [NinoType]
    public sealed class BclRawOffset
    {
        public HoldsOffset Offset;
        public List<HoldsOffset> Offsets;
    }

    [NinoType]
    public sealed class Outer
    {
        public string Name;
        public Point Point;
        public Middle Middle;
    }

    [NinoType]
    public sealed class Middle
    {
        public Point First;
        public Point Second;
        public Inner Inner;
    }

    [NinoType]
    public sealed class Inner
    {
        public long Value;
        public string Text;
        public Point Point;
    }

    // ------------------------------------------------------------------ collections

    [NinoType]
    public sealed class Collections
    {
        public int[] Ints;
        public List<int> IntList;
        public HashSet<int> IntSet;
        public long[] Longs;
        public double[] Doubles;
        public bool[] Bools;
        public char[] Chars;
        public List<string> Strings;
        public HashSet<string> StringSet;
        public Point[] Points;
        public List<Point> PointList;
        public Dictionary<int, int> IntMap;
        public Dictionary<string, string> StringMap;
        public Dictionary<string, Point> PointMap;
        public Dictionary<int, List<string>> ListMap;
        public SortedDictionary<int, string> SortedInts;
        public SortedDictionary<string, int> SortedStrings;
        public List<List<int>> Nested;
        public int[][] Jagged;
        public int[,] Grid;
        public string[,] StringGrid;
    }

    // ------------------------------------------------------------------ nullables

    [NinoType]
    public sealed class Nullables
    {
        public int? Int;
        public long? Long;
        public double? Double;
        public bool? Bool;
        public Guid? Guid;
        public E16? Enum;
        public Vec2? Vec;
        public Padded? Padded;
        public Label? Label;
        public int?[] IntArray;
        public List<long?> LongList;
        public Padded?[] PaddedArray;
        public Dictionary<int, int?> Map;
    }

    [NinoType]
    public sealed class NullableSlotRuns
    {
        public long?[] LongArray;
        public decimal?[] DecimalArray;
        public List<int?> IntList;
    }

    // ------------------------------------------------------------------ NinoNullable<T>: its memory, a raw struct

    /// <summary>
    /// A raw struct holding <see cref="NinoNullable{T}"/> fields: each is its memory at its offset (a presence and a
    /// value of a T each), so 48 bytes: Tag, 3 padding bytes, Count (8), Price (32).
    /// </summary>
    [NinoType]
    public struct NinoNullableFields
    {
        public byte Tag;
        public NinoNullable<int> Count;
        public NinoNullable<decimal> Price;
    }

    /// <summary>
    /// <see cref="NinoNullable{T}"/> alone, in arrays, lists, a queue, a dictionary and a raw struct: a T as large as
    /// its alignment (long), larger than it (decimal, Guid: 16 bytes aligned to 4) and a raw struct with padding.
    /// Every one is 2 x size(T) bytes: the presence (a whole T: 0 or 1 in its first byte, zeros above), then the
    /// value (zeros when absent).
    /// </summary>
    [NinoType]
    public sealed class NinoNullables
    {
        public NinoNullable<long> Long;
        public NinoNullable<decimal> Decimal;
        public NinoNullable<Guid> Guid;
        public NinoNullable<Padded> Padded;
        public NinoNullable<long>[] LongArray;
        public List<NinoNullable<long>> LongList;
        public NinoNullable<decimal>[] DecimalArray;
        public List<NinoNullable<decimal>> DecimalList;
        public NinoNullable<Guid>[] GuidArray;
        public List<NinoNullable<Guid>> GuidList;
        public NinoNullable<Padded>[] PaddedArray;
        public List<NinoNullable<Padded>> PaddedList;
        public Queue<NinoNullable<Guid>> GuidQueue;
        public Dictionary<int, NinoNullable<decimal>> DecimalMap;
        public NinoNullableFields Fields;
        public NinoNullableFields[] FieldsArray;
    }

    /// <summary>
    /// Runs of <see cref="NinoNullable{T}"/> of a T as large as its alignment: the bytes of the <c>T?</c> runs of
    /// <see cref="NullableTwins"/> (a T?[] element is the presence byte, zeros up to T's alignment, then T).
    /// </summary>
    [NinoType]
    public sealed class NinoNullableRuns
    {
        public NinoNullable<long>[] LongArray;
        public List<NinoNullable<long>> LongList;
        public NinoNullable<int>[] IntArray;
        public List<NinoNullable<byte>> ByteList;
    }

    /// <summary><see cref="NinoNullableRuns"/> declared with <c>T?</c>: either reads the other's data.</summary>
    [NinoType]
    public sealed class NullableTwins
    {
        public long?[] LongArray;
        public List<long?> LongList;
        public int?[] IntArray;
        public List<byte?> ByteList;
    }

    // ------------------------------------------------------------------ version tolerance and keyed members

    [NinoType(format: NinoFormat.VersionTolerant)]
    public sealed class TolerantV1
    {
        public int A;
        public string B;
    }

    /// <summary><see cref="TolerantV1"/> with members appended.</summary>
    [NinoType(format: NinoFormat.VersionTolerant)]
    public sealed class TolerantV2
    {
        public int A;
        public string B;
        public long C;
        public List<int> D;
    }

    [NinoType(format: NinoFormat.VersionTolerant)]
    public sealed class TolerantEmpty
    {
    }

    [NinoType(format: NinoFormat.VersionTolerant)]
    public class TolerantBase
    {
        public int A;
    }

    [NinoType(format: NinoFormat.VersionTolerant)]
    public sealed class TolerantLeaf : TolerantBase
    {
        public int B;
    }

    [NinoType]
    public sealed class TolerantHolder
    {
        public TolerantV1 First;
        public TolerantBase Polymorphic;
        public TolerantEmpty Empty;
        public int After;
    }

    [NinoType(format: NinoFormat.Keyed)]
    public sealed class KeyedV1
    {
        public int Health;
        public string Name;
        public List<int> Items;
        public long Score;
    }

    /// <summary>
    /// <see cref="KeyedV1"/> reordered, with Health renamed to Hp, Items removed and Level added: reads data of
    /// either version.
    /// </summary>
    [NinoType(format: NinoFormat.Keyed)]
    public sealed class KeyedV2
    {
        public long Score;
        public string Name;
        [NinoFormerName("Health")] public int Hp;
        public int Level;
    }

    [NinoType(format: NinoFormat.Keyed)]
    public struct KeyedStruct
    {
        public int A;
        public double B;
    }

    [NinoType]
    public sealed class KeyedHolder
    {
        public KeyedV1 Keyed;
        public KeyedStruct Struct;
        public KeyedV1[] Array;
    }

    // ------------------------------------------------------------------ polymorphism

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

    /// <summary>A generic subtype: its id is computed from its type arguments.</summary>
    [NinoType]
    public sealed class Box<T> : Animal
    {
        public T Value;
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

    [NinoType]
    public class Circle : IShape
    {
        public double Area { get; set; }
        public double Radius;
    }

    /// <summary>A non-sealed class with no subtype in use: still written behind a type id.</summary>
    [NinoType]
    public class Plain
    {
        public int Value;
    }

    [NinoType]
    public sealed class Zoo
    {
        public Animal Star;
        public Dog Dog;
        public List<Animal> Animals;
        public Animal[] Cages;
        public IShape Shape;
        public List<IShape> Shapes;
        public Plain Plain;
        public object Anything;
        public Dictionary<string, Animal> ByName;
    }

    // ------------------------------------------------------------------ deep nesting

    /// <summary>A sealed recursive class: bodies past 128 open ones are deferred to after the top-level object.</summary>
    [NinoType]
    public sealed class Chain
    {
        public int Value;
        public Chain Next;
    }

    /// <summary>Recursive and version tolerant: deferred bodies go to the outermost region's section.</summary>
    [NinoType(format: NinoFormat.VersionTolerant)]
    public sealed class TolerantChain
    {
        public int Value;
        public TolerantChain Next;
    }

    /// <summary>Recursive and keyed: deferred bodies go to the outermost region's section.</summary>
    [NinoType(format: NinoFormat.Keyed)]
    public sealed class KeyedChain
    {
        public int Value;
        public KeyedChain Next;
    }

    /// <summary>Recursive through a list.</summary>
    [NinoType]
    public sealed class TreeNode
    {
        public int Value;
        public List<TreeNode> Children;
    }

    /// <summary>Recursive and polymorphic: written behind type ids.</summary>
    [NinoType]
    public abstract class Link
    {
        public int Value;
        public Link Next;
    }

    [NinoType]
    public sealed class RedLink : Link
    {
    }

    [NinoType]
    public sealed class BlueLink : Link
    {
        public string Note;
    }

    /// <summary>Built by its constructor: never deferred, nests inline up to the depth limit (512 open bodies).</summary>
    [NinoType]
    public sealed record RecordChain(int Value, RecordChain Next);

    /// <summary>A recursive tolerant class holding a positional recursive one: a deferral inside a region.</summary>
    [NinoType(format: NinoFormat.VersionTolerant)]
    public sealed class TolerantRoot
    {
        public string Name;
        public Chain Chain;
        public int After;
    }

    // ------------------------------------------------------------------ reference tracking (optional feature)

    [NinoType(trackReferences: true)]
    public class Tracked
    {
        public int Value;
        public Tracked Next;
        public Tracked Other;
    }

    [NinoType(trackReferences: true)]
    public sealed class TrackedLeaf : Tracked
    {
        public string Name;
    }

    [NinoType]
    public sealed class TrackedHolder
    {
        public Tracked A;
        public Tracked B;
        public List<Tracked> All;
        public object Any;
    }

    // ------------------------------------------------------------------ self-nesting collections

    /// <summary>A collection of itself: no class body in between, so its formatter counts each level (spec §9.9).</summary>
    public class Tree : List<Tree>
    {
    }

    public class DictTree : Dictionary<string, DictTree>
    {
    }

    [NinoType]
    public sealed class TreeHolder
    {
        public Tree Tree;
        public DictTree DictTree;
    }

    // ------------------------------------------------------------------ everything empty

    [NinoType]
    public sealed class Empty
    {
    }

    [NinoType]
    public struct EmptyStruct
    {
    }

    [NinoType]
    public sealed class Empties
    {
        public Empty Class;
        public EmptyStruct Struct;
        public EmptyStruct[] Structs;
        public List<Empty> Classes;
    }

    // ------------------------------------------------------------------ reference tracking, every slot form

    /// <summary>A sealed tracked class: the reference header alone, no presence byte or type id.</summary>
    [NinoType(trackReferences: true)]
    public sealed class TrackedNode
    {
        public int Value;
        public TrackedNode Next;
    }

    /// <summary>Tracked and version tolerant: deferred bodies go to a section, their headers stay in place.</summary>
    [NinoType(format: NinoFormat.VersionTolerant, trackReferences: true)]
    public sealed class TrackedTolerant
    {
        public int Value;
        public TrackedTolerant Next;
    }

    /// <summary>Every slot a tracked object is written through, sharing one numbering.</summary>
    [NinoType]
    public sealed class TrackedMix
    {
        public object Any;
        public TrackedNode Node;
        public Tracked Base;
        public List<TrackedNode> Nodes;
        public Dictionary<int, TrackedNode> ById;
        public TrackedTolerant Tolerant;
    }

    // ------------------------------------------------------------------ [NinoType] collections

    /// <summary>A positional collection behind a type id (not sealed): its elements, then its members.</summary>
    [NinoType]
    public class Bag : List<int>
    {
        public string Tag;
    }

    /// <summary>Version tolerant: the elements outside the region, the members inside.</summary>
    [NinoType(format: NinoFormat.VersionTolerant)]
    public sealed class TolerantBag : List<string>
    {
        public string Tag;
    }

    /// <summary>Keyed: the elements inside the region, before the entries.</summary>
    [NinoType(format: NinoFormat.Keyed)]
    public sealed class KeyedBag : Dictionary<string, int>
    {
        public int Version;
    }

    [NinoType]
    public sealed class PointSet : HashSet<int>
    {
        public Point Origin;
    }

    [NinoType]
    public sealed class BagHolder
    {
        public Bag Bag;
        public TolerantBag Tolerant;
        public KeyedBag Keyed;
        public PointSet Set;
        public List<Bag> Bags;
    }

    // ------------------------------------------------------------------ generic types behind type ids

    [NinoType]
    public abstract class Shelf<T>
    {
        public T Item;
    }

    /// <summary>A non-generic subtype of one closed type of a generic base.</summary>
    [NinoType]
    public sealed class IntShelf : Shelf<int>
    {
        public int Extra;
    }

    /// <summary>A generic subtype: one closed type per closed base.</summary>
    [NinoType]
    public sealed class ListShelf<T> : Shelf<T>
    {
        public List<T> More;
    }

    /// <summary>A generic class written behind a type id (not sealed), with a subtype.</summary>
    [NinoType]
    public class Crate<T>
    {
        public T Content;
    }

    [NinoType]
    public sealed class LabeledCrate<T> : Crate<T>
    {
        public string Label;
    }

    [NinoType]
    public interface IHolder<T>
    {
        T Held { get; set; }
    }

    [NinoType]
    public sealed class Holder<T> : IHolder<T>
    {
        public T Held { get; set; }
        public int Count;
    }

    [NinoType]
    public sealed class GenericSlots
    {
        public Shelf<int> IntShelf;
        public Shelf<string> TextShelf;
        public Crate<int> Crate;
        public Crate<string> TextCrate;
        public IHolder<long> Holder;
        public List<Shelf<int>> Shelves;
    }

    // ------------------------------------------------------------------ generic types holding themselves

    /// <summary>Holds itself with another type argument: every level is another closed type.</summary>
    [NinoType]
    public sealed class Nest<T>
    {
        public T Value;
        public Nest<List<T>> Deeper;
    }

    [NinoType]
    public sealed class NestHolder
    {
        public Nest<int> Nest;
    }

    // ------------------------------------------------------------------ nullables and pairs as type arguments

    [NinoType]
    public sealed class Wrap<T>
    {
        public T Value;
    }

    [NinoType]
    public sealed class WrappedArgs
    {
        public Wrap<int?[]> NullableArray;
        public Wrap<List<int?>> NullableList;
        public Wrap<HashSet<int?>> NullableSet;
        public Wrap<List<Vec2?>> NullableStructs;
        public Wrap<Dictionary<int, double?>> NullableValues;
        public Wrap<List<KeyValuePair<int, string>>> Pairs;
        public Wrap<KeyValuePair<string, int?>[]> PairArray;
    }

    // ------------------------------------------------------------------ C# unions (C# 15, .NET 11)

    /// <summary>
    /// A C# union: the type id of the case it holds (0 for the empty union), then the case's value as the case type's
    /// own formatter writes it (wire-format spec §7.12).
    /// </summary>
    [NinoType]
    public union Choice(int, string, Point, Animal, List<int>, long?);

    /// <summary>A union with a case that holds it again: .NET counts its depth.</summary>
    [NinoType]
    public union UnionTree(UnionTree[], long);

    [NinoType]
    public sealed class Unions
    {
        public Choice Number;
        public Choice Text;
        public Choice Point;
        public Choice Pet;
        public Choice Numbers;
        public Choice Maybe;
        public Choice Empty;
        public List<Choice> Many;
        public UnionTree Tree;
    }
}

namespace Conformance
{
    // ------------------------------------------------------------------ raw nullables as the elements of sequences

    /// <summary>
    /// Raw nullables as the elements of sequences other than arrays and lists (a fixed stride each, spec 6.2), and
    /// as single values inside collections (a presence byte, then the value).
    /// </summary>
    [NinoType]
    public sealed class NullableSequences
    {
        public HashSet<int?> IntSet;
        public HashSet<long?> LongSet;
        public int?[,] Grid;
        public Padded?[,] PaddedGrid;
        public List<HashSet<int?>> Nested;
        public Dictionary<int, long?> Values;
        public List<KeyValuePair<int, int?>> Pairs;
    }
}

namespace Conformance
{
    // ------------------------------------------------------------------ one field that stands for several (spec 5.2)

    // An [InlineArray(N)] struct declares one field for its N elements; a `fixed T X[N]` field is a struct the compiler
    // makes, with one field. Their elements lie one after another, one element's size apart, with no count.

    [InlineArray(3)]
    public struct ThreeInts
    {
        public int Item;
    }

    /// <summary>One element, which is still an array of one.</summary>
    [InlineArray(1)]
    public struct OneLong
    {
        public long Item;
    }

    /// <summary>Elements with padding: 7 zeroed bytes in each.</summary>
    [InlineArray(2)]
    public struct TwoPadded
    {
        public Padded Item;
    }

    /// <summary>An inline array of inline arrays: 24 bytes.</summary>
    [InlineArray(2)]
    public struct TwoThrees
    {
        public ThreeInts Item;
    }

    /// <summary>A short, a bool and a byte of padding.</summary>
    public struct Flagged
    {
        public short Id;
        public bool On;
    }

    [InlineArray(3)]
    public struct ThreeFlagged
    {
        public Flagged Item;
    }

    /// <summary>Elements that may be absent: 8 bytes each, as an int?[]'s.</summary>
    [InlineArray(3)]
    public struct ThreeMaybe
    {
        public int? Item;
    }

    [InlineArray(2)]
    public struct TwoPrices
    {
        public decimal Item;
    }

    [InlineArray(2)]
    public struct TwoKinds
    {
        public EU8 Item;
    }

    /// <summary>7 bytes, aligned to 4: the elements of an inline array of it are 7 bytes apart.</summary>
    [NinoType]
    [StructLayout(LayoutKind.Sequential, Size = 7)]
    public struct Seven
    {
        public int A;
    }

    /// <summary>40 bytes, 5 times a struct holding one: the elements at 0, 7, 14, 21 and 28, then 5 of padding.</summary>
    [NinoType]
    [InlineArray(5)]
    public struct FiveSevens
    {
        public Seven Item;
    }

    /// <summary>A [NinoType] that is an inline array: raw, 16 bytes.</summary>
    [NinoType]
    [InlineArray(4)]
    public struct Quad
    {
        public float Item;
    }

    /// <summary>Raw, holding an inline array between other fields: 20 bytes.</summary>
    [NinoType]
    public struct HoldsInline
    {
        public byte Before;
        public ThreeInts Values;
        public int After;
    }

    [NinoType]
    public sealed class InlineArrays
    {
        public ThreeInts Ints;
        public OneLong One;
        public TwoPadded Padded;
        public TwoThrees Nested;
        public ThreeFlagged Flagged;
        public ThreeMaybe Maybe;
        public TwoPrices Prices;
        public TwoKinds Kinds;
        public FiveSevens Sevens;
        public Quad Quad;
        public HoldsInline Holds;
        public ThreeInts[] IntsArray;
        public ThreeFlagged[] FlaggedArray;
        public List<TwoPadded> PaddedList;
        public Quad[] Quads;
        public List<HoldsInline> HoldsList;
        public ThreeInts?[] MaybeArray;
        public Dictionary<int, HoldsInline> ByKey;
    }

    /// <summary>Raw, holding buffers between other fields: a byte, 3 shorts at 2, 2 bools at 8, a long at 16.</summary>
    [NinoType]
    public unsafe struct HoldsBuffers
    {
        public byte Before;
        public fixed short Values[3];
        public fixed bool Flags[2];
        public long After;
    }

    /// <summary>Longer buffers, which a reader copies as a block where it reads the few of a short one one by one.</summary>
    public unsafe struct LongBuffers
    {
        public fixed char Text[4];
        public fixed byte Hash[80];
        public fixed double Weights[2];
    }

    /// <summary>A raw struct in a raw struct, each with repeated fields of its own.</summary>
    public struct HoldsBoth
    {
        public byte Tag;
        public HoldsBuffers Buffers;
        public HoldsInline Inline;
    }

    /// <summary>Not raw (holds a string): member by member, a buffer's elements one after another without padding.</summary>
    [NinoType]
    public unsafe struct BufferedLabel
    {
        public byte Id;
        public fixed short Values[3];
        public string Name;
        public fixed bool Flags[2];
    }

    [NinoType(format: NinoFormat.Keyed)]
    public unsafe struct KeyedBuffers
    {
        public fixed int Values[3];
        public string Name;
    }

    [NinoType]
    public sealed class FixedBuffers
    {
        public HoldsBuffers Raw;
        public LongBuffers Long;
        public HoldsBoth Both;
        public BufferedLabel Label;
        public KeyedBuffers Keyed;
        public HoldsBuffers[] RawArray;
        public List<LongBuffers> LongList;
        public BufferedLabel[] Labels;
        public List<KeyedBuffers> KeyedList;
    }
}

// Small roots the malicious cases are forged against: one member each, after the sealed class's null flag.
namespace Conformance.Targets
{
    [NinoType] public sealed class IntArray { public int[] Values; }
    [NinoType] public sealed class LongList { public List<long> Values; }
    [NinoType] public sealed class PaddedArray { public Padded[] Values; }
    [NinoType] public sealed class StringList { public List<string> Values; }
    [NinoType] public sealed class PointList { public List<Point> Values; }
    [NinoType] public sealed class ByteArray { public byte[] Values; }
    [NinoType] public sealed class IntMap { public Dictionary<int, int> Values; }
    [NinoType] public sealed class StringMap { public Dictionary<string, int> Values; }
    [NinoType] public sealed class IntSet { public HashSet<int> Values; }
    [NinoType] public sealed class StringSet { public HashSet<string> Values; }
    [NinoType] public sealed class SortedMap { public SortedDictionary<int, int> Values; }
    [NinoType] public sealed class Grid { public int[,] Values; }
    [NinoType] public sealed class TextValue { public string Value; }
    [NinoType] public sealed class Utf8Value { [NinoUtf8] public string Value; }
    [NinoType] public sealed class BoolValue { public bool Value; }
    [NinoType] public sealed class BoolArray { public bool[] Values; }
    [NinoType] public sealed class MaybeInt { public int? Value; }
    [NinoType] public sealed class MaybeIntArray { public int?[] Values; }
    [NinoType] public sealed class AnimalSlot { public Animal Value; }
    [NinoType] public sealed class DogSlot { public Dog Value; }
    [NinoType] public sealed class ShapeSlot { public IShape Value; }
    [NinoType] public sealed class ObjectSlot { public object Value; }
    [NinoType] public sealed class BigSlot { public BigInteger Value; }
    [NinoType] public sealed class VersionSlot { public Version Value; }
    [NinoType] public sealed class MaybeIntSet { public HashSet<int?> Values; }
    [NinoType] public sealed class MaybeIntGrid { public int?[,] Values; }

    // Keys that are equal with different bits: -0 and 0, every NaN, a DateTime of any kind.
    [NinoType] public sealed class HalfSet { public HashSet<Half> Values; }
    [NinoType] public sealed class MaybeHalfSet { public HashSet<Half?> Values; }
    [NinoType] public sealed class HalfMap { public Dictionary<Half, int> Values; }
    [NinoType] public sealed class DateTimeSet { public HashSet<DateTime> Values; }
    [NinoType] public sealed class MaybeDateTimeSet { public HashSet<DateTime?> Values; }
    [NinoType] public sealed class DateTimeMap { public Dictionary<DateTime, int> Values; }
}
