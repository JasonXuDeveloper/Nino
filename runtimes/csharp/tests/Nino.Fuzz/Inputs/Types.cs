using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using Nino.Core;

// The root types the fuzzer reads, one per feature: Samples.cs builds a value of each, Targets.cs lists them.
namespace Nino.Fuzz
{
    public enum Color : byte { Red, Green, Blue }
    public enum Big : long { A = 1, B = long.MaxValue }

    // Raw structs (unmanaged, copied as their memory) and an empty one.
    [NinoType] public struct RawS { public int A; public bool B; public Color C; public long D; }
    [NinoType] public struct Pair2 { public byte A; public int B; }
    [NinoType] public struct Empty { }
    public struct PlainBlock { public long A; public int B; public short C; public byte D; }

    // An [InlineArray] and a fixed buffer, written element by element (spec §5.2): of numbers, of structs with padding,
    // nested, inside a raw struct and as members of one that is not raw. RawRepeatedChecked: elements that only
    // Untrusted mode checks.
    [InlineArray(3)] public struct Three<T> { private T _element; }
    public unsafe struct RawRepeated { public byte A; public fixed short Numbers[5]; public Three<Pair2> Pairs; public Three<Three<long>> Nested; }
    public unsafe struct RawRepeatedChecked { public byte A; public fixed bool Flags[3]; public Three<long?> Maybe; public Three<DateTime> Dates; public Three<decimal> Decimals; }
    [NinoType] public unsafe struct RepeatedMembers { public string Name; public fixed bool Flags[3]; public fixed long Numbers[2]; public RawRepeated Raw; public int Last; }

    // BCL structs inside a raw struct, in the canonical layout (spec §5.2): tuples and pairs by 64-bit CoreCLR's
    // auto-layout rule, DateTimeOffset's int minutes, nint and nuint as 8 bytes, Int128 and the vectors aligned to
    // their size. A runtime whose memory layout differs converts each field (NinoLayout.Convert: .NET 8 narrows the
    // minutes to a short, rejecting what does not fit); Untrusted mode checks the dates, decimals and bools inside.
    public struct RawBcl
    {
        public byte A; public (int, long) T; public (byte, short) S; public KeyValuePair<int, long> P;
        public DateTimeOffset O; public nint N; public nuint U; public Int128 W; public decimal D; public DateTime Dt;
        public TimeSpan Ts; public Guid G; public DateOnly Do; public TimeOnly To;
        public bool B; public Half H; public (byte, DateTimeOffset) TO;
        public System.Runtime.Intrinsics.Vector64<int> V64; public System.Runtime.Intrinsics.Vector128<long> V128;
        public System.Runtime.Intrinsics.Vector256<long> V256; public System.Runtime.Intrinsics.Vector512<byte> V512;
    }

    // Nullables inside a raw struct: only Untrusted mode checks their flags (spec §9.3, §10 item 12). A flag of 2 read
    // in the default mode makes the value unequal to itself once the JIT tiers up (a long? boxed as null by one
    // compiled body and as a value by another), which the Raws target's dictionary checks report: RawsUntrusted.
    public struct RawFlags { public byte A; public long? L; public (int, long)? T; public DateTimeOffset? O; public bool B; }

    [NinoType]
    public sealed class RawUntrusted
    {
        public RawFlags One; public RawFlags[] Many; public List<RawFlags> List; public Dictionary<int, RawFlags> ById;
        public RawBcl Bcl; public RawBcl[] Bcls; public Dictionary<(int, long), RawBcl> ByTuple;
        public RawRepeatedChecked Repeated; public RawRepeatedChecked[] Repeats; public Three<RawFlags>? MaybeFlags;
        // Last, so that the input ends with it: raw pairs whose values the vector checks read (a run that ends a key
        // short of a whole pair).
        public Dictionary<long, DateTime> Dates;
    }

    [NinoType]
    public sealed class RawRoot
    {
        public RawS One; public RawS[] Many; public List<Pair2> Pairs; public PlainBlock[] Blocks; public Empty[] Empties;
        public (byte, int)[] Tuples; public List<(short, long)> Wide; public Guid[] Guids; public decimal[] Decimals;
        public RawS? Maybe; public Dictionary<int, RawS> ById;
        public RawBcl Bcl; public RawBcl[] Bcls; public List<RawBcl> BclList; public RawBcl? MaybeBcl;
        public (byte, DateTimeOffset)[] DtoTuples; public KeyValuePair<long, (int, long)>[] PairArray;
        public Dictionary<(int, long), RawBcl> ByTuple;
        public RawRepeated Repeated; public RawRepeated[] Repeats; public List<Three<Pair2>> Threes; public Three<long>? MaybeThree;
        public RepeatedMembers Members; public RepeatedMembers[] ManyMembers;
    }

    // Deep nesting: positional, version tolerant and keyed chains.
    [NinoType] public sealed class Node { public int V; public Node Next; }
    [NinoType(format: NinoFormat.VersionTolerant)] public sealed class VNode { public int V; public VNode Next; public string S; }
    [NinoType(format: NinoFormat.Keyed)] public sealed class KNode { public int V; public KNode Next; public List<int> L; public string S; }
    [NinoType(format: NinoFormat.VersionTolerant)] public class VBase { public int A; public VBase Child; }
    [NinoType(format: NinoFormat.VersionTolerant)] public class VDerived : VBase { public string B; public List<VBase> Kids; }

    // Keyed members: each written with its name hash and length, unknown keys skipped.
    [NinoType(format: NinoFormat.Keyed)]
    public sealed class Keyed
    {
        public string Name;
        public int Id;
        public List<KeyedPart> Parts;
        public Dictionary<string, int> Tags;
        public KeyedStruct Inline;
    }

    [NinoType(format: NinoFormat.Keyed)] public sealed class KeyedPart { public long At; public string Note; }
    [NinoType(format: NinoFormat.Keyed)] public struct KeyedStruct { public double X; public int[] Ys; }

    // Polymorphism: abstract class, interface, object.
    [NinoType] public abstract class Shape { public int Id; }
    [NinoType] public class Circle : Shape { public double R; }
    [NinoType] public class Square : Shape { public float S; public Shape Inner; public List<Shape> More; }
    [NinoType] public interface IAnimal { }
    [NinoType] public class Dog : IAnimal { public string Name; public IAnimal Friend; }
    [NinoType] public class Cat : IAnimal { public int Lives; }

    // Reference tracking: cycles, shared objects, a subtype, an untracked type that points back.
    [NinoType(trackReferences: true)] public class TNode { public int V; public TNode Next; public TNode Other; public object Any; }
    [NinoType(trackReferences: true)] public class TLeaf : TNode { public string S; }
    [NinoType(trackReferences: true)] public sealed class TOther { public string S; public TNode Back; }

    // Explicit implementations of a [NinoType] interface's members, read and written through the interface: a class
    // (a cast) and a raw struct (constrained accessors) whose bool and DateTime are explicit, so its runs take the
    // raw paths and their checks.
    [NinoType] public interface ITagged { int Tag { get; set; } string Label { get; set; } List<int> Items { get; set; } }
    [NinoType] public interface IFlag { bool On { get; set; } DateTime At { get; set; } }

    [NinoType]
    public class Bird : IAnimal, ITagged
    {
        int ITagged.Tag { get; set; }
        string ITagged.Label { get; set; }
        List<int> ITagged.Items { get; set; }
        public IFlag Flag;
    }

    [NinoType]
    public struct Flag : IFlag
    {
        public byte Id;
        bool IFlag.On { get; set; }
        DateTime IFlag.At { get; set; }
    }

    [NinoType] public abstract class CopyShape { public int X; }
    [NinoType] public abstract class CopyMiddleShape : CopyShape { }
    [NinoType] public sealed class CopyShapeA : CopyMiddleShape { public int Y; }
    [NinoType] public sealed class CopyShapeB : CopyMiddleShape { public int Y; public int Z; }
    [NinoType] public sealed class CopyShapeC : CopyMiddleShape { public int Y; }
    [NinoType] public sealed class CopyShapeD : CopyMiddleShape { public int Y; }
    [NinoType] public sealed class CopyShapeE : CopyMiddleShape { public int Y; }
    [NinoType] public sealed class CopyShapeF : CopyShape { public int Y; }
    [NinoType] public sealed class CopyShapeG : CopyMiddleShape { public int Y; }
    [NinoType] public sealed class CopyShapeH : CopyMiddleShape { public int Y; }
    [NinoType] public sealed class CopyShapeText : CopyShape { public string Text; }

    [NinoType]
    public class Holder
    {
        public object O; public TNode T; public TOther TO; public Shape S; public IAnimal A; public List<object> Objs;
        public ITagged Tagged; public Flag F; public Flag[] Flags; public List<Bird> Birds;
        public CopyShape[] FixedCases; public CopyMiddleShape[] NarrowCases;
    }

    // Classes whose generated body is flat (#355): raw members, bools, raw T?s and strings read by Nino.Core's item
    // loops in runs of 16 or more, a block of primitives copied at once (FlatOpen, not sealed: subtypes leave the run),
    // a DateTime and a decimal Untrusted mode checks (FlatSealed).
    [NinoType] public class FlatOpen { public long W; public int X; public string S; }
    [NinoType] public class FlatOpenSub : FlatOpen { public short Y; }
    [NinoType]
    public sealed class FlatSealed
    {
        public int Id; public string Name; [NinoUtf8] public string Tag; public DateTime At; public bool Flag;
        public string Text; public decimal Price;
    }

    // Step B (#355): properties, raw T?s, a body without a string, a struct's runs and a generic type's.
    [NinoType] public sealed class FlatProps { public int Id { get; set; } public int? N; public string S { get; set; } public bool B { get; set; } public long? L { get; set; } }
    [NinoType] public sealed class FlatBareFuzz { public int A; public short? B; public byte? C { get; set; } }
    [NinoType] public struct FlatStructFuzz { public string K; public int V; public double? D; public bool B { get; set; } }
    [NinoType] public sealed class FlatGeneric<T> { public int Id; public string S; public long? L; }

    // Step C (#355): keyed and version-tolerant bodies (a region, a key and a length per member) and flat bodies nested in
    // a flat body, each one item of the outer chain (a subtype or another key leaves the element to its formatter).
    [NinoType(format: NinoFormat.Keyed)] public sealed class FlatKeyedFuzz { public int Id; public string S; public long? L { get; set; } public bool B; }
    [NinoType(format: NinoFormat.VersionTolerant)] public sealed class FlatTolerantFuzz { public int Id; public string S; public double? D { get; set; } }
    [NinoType(format: NinoFormat.VersionTolerant)] public struct FlatTolerantStruct { public string K; public int V; }
    [NinoType]
    public sealed class FlatNest
    {
        public int Id; public FlatOpen Open; public FlatSealed Sealed; public FlatStructFuzz Struct { get; set; }
        public FlatKeyedFuzz Keyed; public FlatTolerantStruct Tolerant;
    }

    // #444: blocks that hold bools, raw structs and NinoNullable members (checked in the block's bytes, Untrusted mode's
    // values through the chain of fields), and a struct with padding as its own item.
    public struct FlatPaddedFuzz { public byte A; public int B; }
    [NinoType]
    public sealed class FlatBlockFuzz
    {
        public long W; public int X; public bool B; public bool C; public DateTime D; public NinoNullable<int> N; public string S;
        public NinoNullable<long> L; public Guid G; public FlatPaddedFuzz P;
    }

    // #452: a raw-only class nested in a flat body as a presence byte and one block.
    [NinoType]
    public sealed class FlatRawFuzz { public long W; public int X; public short Y; }
    [NinoType]
    public sealed class FlatUserFuzz { public int? Id; public FlatRawFuzz R; public string S; public int W; public FlatRawFuzz Q; }

    // A struct with a class between its raw fields: a run sets the fields' bytes aside before it reads the class, which
    // leaves the element for null data over a held object.
    [NinoType] public struct FlatWrapFuzz { public short N; public FlatRawFuzz R; public int X; }

    [NinoType]
    public sealed class FlatRoot
    {
        public FlatOpen[] Opens; public List<FlatSealed> Sealeds; public FlatSealed One; public HashSet<FlatOpen> Set;
        public FlatProps[] Props; public List<FlatBareFuzz> Bares; public FlatStructFuzz[] Structs;
        public List<FlatGeneric<int>> Generics;
        public List<FlatKeyedFuzz> Keyeds; public FlatTolerantFuzz[] Tolerants; public FlatTolerantStruct[] TolerantStructs;
        public FlatNest[] Nests; public List<FlatBlockFuzz> Blocks; public List<FlatUserFuzz> Users; public FlatWrapFuzz[] Wraps;
    }

    // #587: sealed classes whose body reads only the data and the position (INinoCursorBody), in runs on a local reader
    // that gives back its position; a body with such a reader of its own around maps with raw keys, and a member after
    // them that a wrong position shows in; maps and sets that are read other ways (string keys, int?, structs).
    [NinoType] public sealed class CursorRaw { public long W; public Guid G; public int X { get; set; } public byte B; }
    [NinoType] public sealed class CursorItems { public int A; public float B; public List<int> Items; }
    [NinoType] public sealed class CursorNullables { public NinoNullable<int> N; public NinoNullable<long> L { get; set; } public int[] Items; }
    public sealed class CursorNames : Dictionary<int, string> { }
    [NinoType]
    public sealed class CursorMaps
    {
        public int Id; public Dictionary<int, int> Raw; public Dictionary<int, string> Names;
        public Dictionary<long, DateTime> Dates; public CursorNames Own; public short After;
    }

    [NinoType]
    public sealed class CursorRoot
    {
        public CursorRaw[] Raws; public List<CursorItems> Items; public CursorNullables[] Nullables; public List<CursorMaps> Maps;
        public Dictionary<int, int?> Optional; public Dictionary<string, int> Counts; public Dictionary<string, string> Texts;
        public HashSet<NinoNullable<int>> Optionals; public HashSet<int?> Nulls; public HashSet<Guid> Guids;
    }

    // #587: runs of polymorphic elements, all read by one loop of NinoDispatch. The closed types of a generic base: eight
    // leaves whose body is the base's member alone, a body with a string, and a leaf that is not sealed and holds a run
    // itself; over raw values (an int, a DateTime, a tuple) and over tuples of a string and of classes. Two leaves close
    // the base themselves and have members of their own. CopyShape's run is the one written through a map.
    [NinoType] public abstract class RunBox<T> { public T Value; }
    [NinoType] public sealed class RunA<T> : RunBox<T> { }
    [NinoType] public sealed class RunB<T> : RunBox<T> { }
    [NinoType] public sealed class RunC<T> : RunBox<T> { }
    [NinoType] public sealed class RunD<T> : RunBox<T> { }
    [NinoType] public sealed class RunE<T> : RunBox<T> { }
    [NinoType] public sealed class RunF<T> : RunBox<T> { }
    [NinoType] public sealed class RunG<T> : RunBox<T> { }
    [NinoType] public sealed class RunH<T> : RunBox<T> { }
    [NinoType] public sealed class RunText<T> : RunBox<T> { public string Text; public bool Flag; }
    [NinoType] public class RunOpen<T> : RunBox<T> { public int X; public RunBox<T>[] Inner; }
    [NinoType] public sealed class RunOpenSub<T> : RunOpen<T> { public List<T> Items; }
    [NinoType] public sealed class RunInt : RunBox<int> { public int Extra; }
    [NinoType] public sealed class RunPair : RunBox<(int, long)> { public string Name; public short Extra; }
    [NinoType] public sealed class RunItem { public int X; public long Y; }
    [NinoType] public class RunOpenItem { public int X; public long Y; }
    [NinoType] public sealed class RunOpenItemSub : RunOpenItem { public string S; }
    [NinoType] public class RunOpenAlone { public int X; public string S; }

    [NinoType]
    public sealed class Runs
    {
        public CopyShape[] Shapes; public RunBox<int>[] Ints; public List<RunBox<(int, long)>> Tuples;
        public RunBox<(int, string)>[] Texts; public RunBox<(RunItem, int)>[] Sealeds;
        public List<RunBox<(RunOpenItem, int)>> Opens; public RunBox<DateTime>[] Dates;
        // Two items, one of them polymorphic, or a flat class: sealed, which leaves the run for null data over a held
        // object, or not, with no subtype, whose run loop writes no keys.
        public (CopyShape, int)[] ShapesFirst; public List<(CopyShape, string)> ShapesNamed;
        public KeyValuePair<RunBox<int>, int>[] BoxesFirst; public (int, FlatSealed)[] SealedLast;
        public List<(FlatSealed, string)> SealedFirst; public (RunOpenAlone, int)[] OpensFirst;
    }

    [NinoType]
    public sealed class Prims
    {
        public bool B; public Color C; public Big Bg; public decimal Dec; public DateTime Dt; public DateTimeOffset Dto;
        public Guid G; public TimeSpan Ts; public char Ch; public double D; public int? NI; public RawS Raw;
        public string Str; [NinoUtf8] public string U8; public BigInteger BI; public Uri Uri; public Version Ver;
        public System.Globalization.CultureInfo Cul; public StringBuilder SB; public System.Collections.BitArray Bits;
        public TimeZoneInfo Zone;
        public (int, string) Tup; public KeyValuePair<int, string> Kvp; public Lazy<int> Lz; public Half H; public Int128 I128;
        public DateOnly DO; public TimeOnly TO; public Rune Ru;
    }

    // Strings in every encoding Nino writes: ASCII and Latin-1 (one byte a char), UTF-16, UTF-8.
    [NinoType]
    public sealed class Strings
    {
        public string Ascii; public string Latin1; public string Utf16; [NinoUtf8] public string Utf8;
        public string[] Many; [NinoUtf8] public List<string> ManyUtf8; public Dictionary<string, string> Map;
        public char[] Chars; public List<char> CharList; public string Empty; public string Null;
        // The item loops' pairs and sets: a string with a raw value on either side, UTF-8 sets and keys, and
        // pairs in a row.
        public Dictionary<string, int> Counts; public Dictionary<int, string> Names; [NinoUtf8] public HashSet<string> SetUtf8;
        [NinoUtf8] public Dictionary<string, long> CountsUtf8; public KeyValuePair<string, int>[] Pairs;
        // A slot's value beside a string, and value tuples of more than two items through the chain of items.
        public Dictionary<string, int?> Optional; public List<(string, int, string)> Triples;
        public (int?, string, long, DateTimeOffset)[] Mixed;
        // Tuple objects: strings and fixed items at one cursor, fixed items as one block, alone and in runs.
        public Tuple<int, string, bool, string> TupleText; public Tuple<bool, DateTimeOffset> TupleFixed;
        public List<Tuple<string, int?>> TupleList; public Dictionary<int, Tuple<string, Guid>> TupleMap;
        public HashSet<Tuple<int, string>> TupleSet; public Tuple<int, long>[] TupleBlocks;
        // Maps of value tuples with a string, as values (after a raw key and after a string) and as keys, and a slot's
        // value after a raw key: read as one run, and into an existing map in the order of its entries.
        public Dictionary<int, (string, int, string)> TripleMap; public Dictionary<string, (long, string)> PairMap;
        public Dictionary<(int, string), long> ByPair; public Dictionary<int, int?> OptionalById;
    }

    [NinoType]
    public sealed class Colls
    {
        public List<int> LI; public List<string> LS; public int[] AI; public string[] AS; public List<(byte, int)> LBI;
        public (short, int)[] ASI; public DateTimeOffset[] ADto; public List<RawS> LRaw; public Pair2[] AP;
        public HashSet<int> HI; public HashSet<string> HS; public HashSet<long> HL;
        public Dictionary<int, string> DIS; public Dictionary<long, int> DLI; public Dictionary<string, int> DSI; public Dictionary<int, int> DII;
        public SortedSet<int> SSI; public SortedSet<string> SSS; public SortedDictionary<int, int> SDI; public SortedDictionary<string, string> SDS;
        public SortedList<int, string> SLI; public SortedList<string, int> SLS; public SortedList<int, int> SLII;
        public PriorityQueue<int, int> PQ; public bool?[] ANB; public List<bool?> LNB;
        public LinkedList<int> LLI; public LinkedList<string> LLS; public Queue<int> QI; public Stack<string> StS; public Queue<string> QS;
        public ConcurrentDictionary<int, int> CD; public ConcurrentQueue<int> CQ; public ConcurrentStack<int> CS;
        public int[,] M2; public string[,,] M3; public List<int?> LNI; public int?[] ANI; public bool[] AB; public List<bool> LB;
        public Color[] AC; public List<List<int>> LLInt; public Dictionary<int, List<string>> DNested;
        public System.Linq.ILookup<int, string> Look; public IList<int> IL; public IEnumerable<string> IE; public IReadOnlyDictionary<int, int> IRD;
        public Memory<int> Mem; public ArraySegment<int> Seg;
        public List<DateTimeOffset> LDto;
        public Guid?[] AGuids; public NinoNullable<Guid>[] RawGuids;
    }

    [NinoType]
    public sealed class Imm
    {
        public ImmutableArray<int> IA; public ImmutableList<string> IL; public ImmutableHashSet<int> IHI; public ImmutableHashSet<string> IHS;
        public ImmutableDictionary<int, string> IDI; public ImmutableDictionary<string, int> IDS; public ImmutableSortedSet<int> ISS;
        public ImmutableSortedDictionary<string, int> ISD; public ImmutableQueue<int> IQ; public ImmutableStack<string> IS;
        public ImmutableArray<string> IAS; public ImmutableSortedSet<string> ISSS; public ImmutableDictionary<long, Shape> IDShape;
    }

    // Nesting through collections, structs, nullables and tuples (each bounded by Nino's depth limit).
    [NinoType] public struct SNode { public int V; public List<SNode> Kids; }
    [NinoType] public sealed class Rec { public int V; public List<Rec> Kids; }
    [NinoType] public struct SRec { public int V; public SRec[] Kids; }
    [NinoType] public sealed class LazyRec { public Lazy<LazyRec> L; }
    [NinoType] public sealed class KvRec { public KeyValuePair<int, KvRec> P; }
    [NinoType] public sealed class DictRec { public Dictionary<int, DictRec> D; }
    [NinoType] public sealed class TupleRec { public Tuple<int, TupleRec> T; }
    [NinoType(format: NinoFormat.VersionTolerant)] public sealed class VRecList { public List<VRecList> K; }

    [NinoType]
    public sealed class Nest
    {
        public SNode S; public Rec R; public SRec SR; public DictRec D; public VRecList V; public List<List<List<int>>> L3;
        public Dictionary<string, Dictionary<int, List<string>>> DD; public List<Empty>[] Empties;
    }

    // Reads that allocate their array uninitialized (from 6 KB) and can still reject the data once they have: blocks
    // with a bool, raw T? and bools, raw structs with a bool, values Untrusted mode checks (DateTime, decimal), and
    // entries of a dictionary and a set of such blocks. The Stale targets read invalid data into an existing value
    // over poisoned freed memory (StaleMemory.cs).
    [NinoType]
    public sealed class Stale
    {
        public (int, bool)[] Pairs; public List<(int, bool)> PairList; public Memory<(int, bool)> PairMemory;
        public int?[] Nullables; public List<int?> NullableList; public bool[] Bools; public List<bool> BoolList;
        public RawS[] Raws; public List<DateTime> Times; public decimal[] Decimals;
        public Dictionary<int, bool> Map; public HashSet<(int, bool)> Set; public RawBcl[] Bcls;
    }

    // Collections that hold themselves (Probes.cs: the "tree" and "dtree" probes) and colliding hashes ("hash").
    public class Tree : List<Tree> { }
    public class DTree : Dictionary<string, DTree> { }
    [NinoType] public sealed class TreeHolder { public Tree T; public DTree D; }
    [NinoType] public sealed class HashColl { public Dictionary<long, int> D; public HashSet<long> H; }
}
