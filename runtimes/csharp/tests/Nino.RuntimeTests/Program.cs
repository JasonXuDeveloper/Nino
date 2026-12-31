using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Nino.Core;

[NinoType]
public struct Padded { public int A; public short B; public bool C; public long D; }

// 8 bytes in memory, 7 as a block: eight to a 64-byte permute.
[NinoType]
public struct Small { public int A; public short B; public bool C; }

// Of fixed size, not raw (a value tuple, a pair, auto-properties): written as blocks (INinoFormatter.BlockMap).
[NinoType]
public struct Waypoint { public float X; public (int Tick, short Zone) Stamp; public bool Visited; }

[NinoType]
public struct Keyed { public KeyValuePair<int, short> K { get; set; } public bool On { get; set; } }

#if NET8_0_OR_GREATER
// Int128 is aligned to 16 on 64-bit .NET 8+ and to 8 on Arm32: written in the canonical layout (16) everywhere.
[NinoType]
public struct WideAfterByte { public byte A; public Int128 B; }
#endif

// DateTime after a smaller field: aligned to 8 on 64-bit runtimes and by Mono, to 4 by .NET on 32-bit x86 (an
// auto-layout struct as a field; long and TimeSpan are aligned to 8 there): { int; DateTime } is 16 bytes on x64, 12
// on x86 .NET. Plain structs are raw, [NinoType] ones
// too when not portable: the canonical (64-bit) layout everywhere.
public struct HoldsDateTime { public int A; public DateTime B; }
public struct HoldsDateTimes { public byte A; public DateTime B; public int C; }
public struct HoldsTimeSpan { public int A; public TimeSpan B; }
[NinoType]
public struct StampedEvent { public int Id; public DateTime At; }
// A polymorphic base: its generated run loop (WriteRun over Nino.Core's cursor) runs on every runtime, Mono's
// netstandard2.1 build included, over arrays, lists, sets and dictionaries, free entries skipped.
[NinoType]
public abstract class RtShape { public int Id; public override string ToString() => GetType().Name + Id; }
[NinoType]
public sealed class RtCircle : RtShape { public float R; }
[NinoType]
public sealed class RtRect : RtShape { public int W; public string Name; }
// Classes whose body is flat (#355): runs of 16 or more through Nino.Core's item loops, a block of primitives copied
// at once where the startup check proves this runtime lays them out as the wire does ("# flat"), the chain of fields
// elsewhere; a subtype leaves the run.
[NinoType]
public class RtFlat
{
    public long W; public double D; public int X; public byte K; public string S; [NinoUtf8] public string U;
    public DateTime At; public bool B; public decimal P;
}
[NinoType]
public sealed class RtFlatSub : RtFlat { public short Y; }
// Blocks holding bools, raw structs and NinoNullable members (#444), checked at startup ("# flat blocks") and the chain of
// fields where this runtime lays them out otherwise (Mono, IL2CPP, 32-bit).
[NinoType]
public sealed class RtFlatBlocks
{
    public long W; public int X; public short L; public bool B; public bool C; public DateTime At; public NinoNullable<int> N;
    public string S; public NinoNullable<long> M; public Guid G; public decimal P;
}
// A raw-only class nested in a flat body (#452): a presence byte and one block, its own startup check behind the outer's.
[NinoType]
public sealed class RtFlatBadge { public long W; public int X; public short Y; }
[NinoType]
public sealed class RtFlatUser { public int? Id; public RtFlatBadge Badge; public string Name; public int W; public RtFlatBadge Other; }
// Regions: their length is written in front of them once a part that calls out (a string) has moved the cursor (#631).
[NinoType(format: NinoFormat.VersionTolerant)]
public sealed class RtTolerant { public int Id; public string Name; public RtFlatBadge Badge; public List<string> Tags; }
[NinoType(format: NinoFormat.Keyed)]
public sealed class RtKeyed { public int Id; public Padded At; public float Speed; public string Tag; public int? N; }
[NinoType]
public class EventLog { public HoldsDateTime First; public List<HoldsDateTimes> Rest; public StampedEvent Last; }

[NinoType]
public class Item
{
    public int Id;
    public string Name;
    public List<(int, long)> Pairs;
    public SortedDictionary<string, Padded> ByName;
    public DateTimeOffset At;
}

/// <summary>
/// Round trips of the built-in collections and types whose fields Nino reads directly on some runtimes
/// (<c>CollectionViews</c>, <c>HashTables</c>, <c>ConcurrentTables</c>, <c>SortedSetNodes</c>, Nino.Immutable's
/// <c>HashTrees</c> and <c>SortedTrees</c>), printed as one line per case: name, size, hash of the bytes, and "ok"
/// when writing what was read gives the same bytes, so does writing to a buffer writer that is not Nino's own, and the
/// public API sees the same contents (also when read into the instance read before). Each of those paths must have been
/// taken: a runtime where one fell back to the public API fails (<see cref="FastPaths"/>).
/// </summary>
public static class Program
{
    private static int _failed;

    /// <summary>An array of these lengths and lower bounds, its elements numbered in row-major order.</summary>
    private static Array Bounded<T>(Func<int, T> item, params (int Length, int Bound)[] dimensions)
    {
        var array = Array.CreateInstance(typeof(T), dimensions.Select(d => d.Length).ToArray(),
            dimensions.Select(d => d.Bound).ToArray());
        for (int i = 0; i < array.Length; i++)
        {
            var at = new int[dimensions.Length];
            for (int d = at.Length - 1, rest = i; d >= 0; rest /= dimensions[d--].Length)
                at[d] = dimensions[d].Bound + rest % dimensions[d].Length;
            array.SetValue(item(i), at);
        }

        return array;
    }

    private static void Case<T>(string name, T value)
    {
        try
        {
            byte[] bytes = NinoSerializer.Serialize(value);
            T back = NinoDeserializer.Deserialize<T>(bytes);
            byte[] again = NinoSerializer.Serialize(back);
            bool same = bytes.SequenceEqual(again);
            // What was read holds what was written, seen through the public API (enumerators, Count): a collection
            // built through its fields is checked by the runtime's own code, not by Nino's writer.
            string contents = Contents(value);
            same &= Contents(back) == contents;
            // Read into an existing instance too (reuse paths).
            T into = back;
            NinoDeserializer.Deserialize(bytes, ref into);
            same &= bytes.SequenceEqual(NinoSerializer.Serialize(into)) && Contents(into) == contents;
            // A caller's own buffer writer gets them too, straight into its span or by way of Nino's scratch buffer.
            var foreign = new ForeignWriter(bytes.Length);
            NinoSerializer.Serialize(value, foreign);
            same &= foreign.Written.SequenceEqual(bytes);
            string hash = Fnv64(bytes).ToString("X16");
            if (!same) _failed++;
            Console.WriteLine($"{name,-24} {bytes.Length,6} {hash} {(same ? "ok" : "MISMATCH")}");
        }
        catch (Exception e)
        {
            _failed++;
            Console.WriteLine($"{name,-24} EXCEPTION {e.GetType().Name}: {e.Message}");
        }
    }

    /// <summary>
    /// A buffer writer that is not Nino's own with room for <c>size</c> bytes, none of them 0: one left out shows.
    /// </summary>
    private sealed class ForeignWriter : IBufferWriter<byte>
    {
        private readonly byte[] _bytes;
        private int _written;

        internal ForeignWriter(int size)
        {
            _bytes = new byte[size];
            _bytes.AsSpan().Fill(0xCC);
        }

        internal ReadOnlySpan<byte> Written => _bytes.AsSpan(0, _written);
        public void Advance(int count) => _written += count;
        public Memory<byte> GetMemory(int sizeHint = 0) => _bytes.AsMemory(_written);
        public Span<byte> GetSpan(int sizeHint = 0) => _bytes.AsSpan(_written);
    }

    /// <summary>
    /// <paramref name="value"/>, written by walking this runtime's internals, writes what an array of its elements in
    /// enumeration order writes; no hash printed, as the order depends on the runtime's tables.
    /// </summary>
    private static void Walked<T>(string name, IEnumerable<T> value)
    {
        bool same;
        try
        {
            same = NinoSerializer.SerializeBoxed(value, value.GetType()).SequenceEqual(NinoSerializer.Serialize(value.ToArray()));
        }
        catch (Exception e)
        {
            Console.WriteLine($"{name,-24} EXCEPTION {e.GetType().Name}: {e.Message}");
            same = false;
        }

        if (!same) _failed++;
        Console.WriteLine($"{name,-24} {(same ? "ok" : "MISMATCH")}");
    }

    private static void BagWalked<T>(string name, T[] items)
    {
        var bag = new ConcurrentBag<T>(items);
        var producer = new System.Threading.Thread(() =>
        {
            for (int i = 0; i < 57; i++)
                bag.Add(items[i]);
        });
        producer.Start();
        producer.Join();
        var expected = NinoSerializer.Serialize(Enumerable.Reverse(bag.ToArray()).ToArray());
        using var buffer = new NinoArrayBufferWriter(expected.Length);
        NinoSerializer.Serialize(bag, buffer);
        bool same = buffer.WrittenSpan.SequenceEqual(expected);
        if (!same) _failed++;
        Console.WriteLine($"{name,-24} {(same ? "ok" : "MISMATCH")}");
    }

    /// <summary>
    /// FNV-1a over <paramref name="bytes"/>: compares what each runtime wrote, in managed code (SHA256 needs OpenSSL,
    /// which the Arm32 job's qemu sysroot lacks).
    /// </summary>
    private static ulong Fnv64(byte[] bytes)
    {
        ulong h = 14695981039346656037;
        foreach (byte b in bytes)
            h = (h ^ b) * 1099511628211;
        return h;
    }

    /// <summary>
    /// What <paramref name="value"/> holds, through the public API only: items in enumeration order (sorted for the
    /// hash collections, whose order depends on their capacity), each collection's Count, fields and properties.
    /// </summary>
    private static string Contents(object value)
    {
        switch (value)
        {
            case null:
                return "null";
            case string s:
                return "\"" + s + "\"";
            case DateTime d:
                return d.Ticks + "/" + d.Kind;
            case DateTimeOffset o:
                return o.Ticks + "/" + o.Offset.Ticks;
            case IFormattable f:
                return f.ToString(null, CultureInfo.InvariantCulture);
            case IConvertible c:
                return c.ToString(CultureInfo.InvariantCulture);
            case IEnumerable e:
                var items = new List<string>();
                foreach (var item in e)
                    items.Add(Contents(item));
                var type = value.GetType();
                if (new[] { "HashSet`", "Dictionary`", "ConcurrentDictionary`", "ImmutableHashSet`", "ImmutableDictionary`" }
                    .Any(n => type.Name.StartsWith(n, StringComparison.Ordinal)))
                    items.Sort(StringComparer.Ordinal);
                var count = type.GetProperty("Count", BindingFlags.Public | BindingFlags.Instance);
                return "[" + string.Join(",", items) + "]" +
                       (count != null && count.GetIndexParameters().Length == 0 ? "#" + count.GetValue(value) : "");
        }

        var t = value.GetType();
        return "{" + string.Join(",", t.GetFields(BindingFlags.Public | BindingFlags.Instance)
                   .Select(f => f.Name + "=" + Contents(f.GetValue(value)))
                   .Concat(t.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                       .Where(p => p.CanRead && p.GetIndexParameters().Length == 0)
                       .Select(p => p.Name + "=" + Property(p, value)))) + "}";
    }

    /// <summary>A property's contents, or "!" where its getter throws (NinoNullable's Value without a value).</summary>
    private static string Property(PropertyInfo p, object value)
    {
        try
        {
            return Contents(p.GetValue(value));
        }
        catch (TargetInvocationException)
        {
            return "!";
        }
    }

    /// <summary>
    /// The paths through a runtime's own internals, each found (or not) at startup; each must be found on every
    /// runtime this program runs on (.NET 64-bit and 32-bit, Mono): one that is not
    /// means Nino silently uses the public API there, and its layouts for that runtime are wrong or missing.
    /// </summary>
    private static readonly (Assembly Assembly, string Type, string Field)[] FastPaths =
    {
        (typeof(NinoSerializer).Assembly, "Nino.Core.Internal.ObjectTypes", "Usable"),
        (typeof(NinoSerializer).Assembly, "Nino.Core.Internal.CollectionViews", "List"),
        (typeof(NinoSerializer).Assembly, "Nino.Core.Internal.CollectionViews", "Stack"),
        (typeof(NinoSerializer).Assembly, "Nino.Core.Internal.CollectionViews", "Collection"),
        (typeof(NinoSerializer).Assembly, "Nino.Core.Internal.CollectionViews", "ObservableCollection"),
        (typeof(NinoSerializer).Assembly, "Nino.Core.Internal.CollectionViews", "ReadOnlyCollectionBuilder"),
        (typeof(NinoSerializer).Assembly, "Nino.Core.Internal.CollectionViews", "Queue"),
        (typeof(NinoSerializer).Assembly, "Nino.Core.Internal.CollectionViews", "SortedList"),
        (typeof(NinoSerializer).Assembly, "Nino.Core.LegacyOrderedStorage", "ListUsable"),
        (typeof(NinoSerializer).Assembly, "Nino.Core.LegacyOrderedStorage", "SortedUsable"),
        (typeof(NinoSerializer).Assembly, "Nino.Core.Internal.CollectionViews", "SortedSet"),
        (typeof(NinoSerializer).Assembly, "Nino.Core.Internal.CollectionViews", "SortedDictionary"),
        (typeof(NinoSerializer).Assembly, "Nino.Core.Internal.CollectionViews", "LinkedList"),
        (typeof(NinoSerializer).Assembly, "Nino.Core.Internal.CollectionViews", "HashSet"),
        (typeof(NinoSerializer).Assembly, "Nino.Core.Internal.CollectionViews", "Dictionary"),
        (typeof(NinoSerializer).Assembly, "Nino.Core.Internal.CollectionViews", "SetFree"),
        (typeof(NinoSerializer).Assembly, "Nino.Core.Internal.CollectionViews", "MapFree"),
        (typeof(NinoSerializer).Assembly, "Nino.Core.Internal.CollectionFields+PairLayout", "Mirrors"),
        (typeof(NinoSerializer).Assembly, "Nino.Core.Internal.CollectionFields+EntryBlocks", "Mapped"),
        (typeof(NinoSerializer).Assembly, "Nino.Core.Internal.SortedSetNodes", "Layout"),
        (typeof(NinoSerializer).Assembly, "Nino.Core.Internal.HashTables", "Set"),
        (typeof(NinoSerializer).Assembly, "Nino.Core.Internal.HashTables", "Map"),
        (typeof(NinoSerializer).Assembly, "Nino.Core.Internal.HashTables", "SetReferenceChains"),
        (typeof(NinoSerializer).Assembly, "Nino.Core.Internal.HashTables", "MapReferenceChains"),
        (typeof(NinoSerializer).Assembly, "Nino.Core.Internal.HashTables", "SetReferences"),
        (typeof(NinoSerializer).Assembly, "Nino.Core.Internal.HashTables", "MapReferences"),
        (typeof(NinoSerializer).Assembly, "Nino.Core.Internal.HashTables", "SetStrings"),
        (typeof(NinoSerializer).Assembly, "Nino.Core.Internal.HashTables", "MapStrings"),
        (typeof(NinoSerializer).Assembly, "Nino.Core.Internal.ConcurrentTables", "Chains"),
        (typeof(NinoSerializer).Assembly, "Nino.Core.Internal.ConcurrentTables+Plan`2", "Chained"),
        (typeof(NinoSerializer).Assembly, "Nino.Core.Internal.ConcurrentTables", "ReferenceChains"),
        (typeof(NinoSerializer).Assembly, "Nino.Core.Internal.ConcurrentTables", "Builds"),
        (typeof(NinoSerializer).Assembly, "Nino.Core.Internal.ConcurrentTables+Plan`2", "Builds"),
        (typeof(NinoSerializer).Assembly, "Nino.Core.TupleFields1", "Mirror"),
        (typeof(NinoSerializer).Assembly, "Nino.Core.TupleFields2", "Mirror"),
        (typeof(NinoSerializer).Assembly, "Nino.Core.TupleFields3", "Mirror"),
        (typeof(NinoSerializer).Assembly, "Nino.Core.TupleFields4", "Mirror"),
        (typeof(NinoSerializer).Assembly, "Nino.Core.TupleFields5", "Mirror"),
        (typeof(NinoSerializer).Assembly, "Nino.Core.TupleFields6", "Mirror"),
        (typeof(NinoSerializer).Assembly, "Nino.Core.TupleFields7", "Mirror"),
#if NET10_0_OR_GREATER
        (typeof(NinoSerializer).Assembly, "Nino.Core.Internal.HashTables", "GuardedSetComparer"),
        (typeof(NinoSerializer).Assembly, "Nino.Core.Internal.HashTables", "GuardedMapComparer"),
        (typeof(NinoSerializer).Assembly, "Nino.Core.Internal.ConcurrentStackNodes`1", "Usable"),
        (typeof(NinoSerializer).Assembly, "Nino.Core.Internal.ConcurrentBagQueues`1", "Usable"),
        (typeof(NinoSerializer).Assembly, "Nino.Core.Internal.ConcurrentQueueSegments`1", "Usable"),
        (typeof(NinoSerializer).Assembly, "Nino.Core.Internal.CollectionViews+SortedListPlan`2", "Usable"),
        (typeof(NinoSerializer).Assembly, "Nino.Core.Internal.PriorityQueueHeap", "Usable"),
        (typeof(NinoSerializer).Assembly, "Nino.Core.Internal.PriorityQueueHeap+Plan`2", "Usable"),
        (typeof(NinoSerializer).Assembly, "Nino.Core.Internal.PriorityQueueHeap+Items`2", "Usable"),
        (typeof(NinoSerializer).Assembly, "Nino.Core.Internal.OrderedStorage", "Usable"),
        (typeof(NinoSerializer).Assembly, "Nino.Core.Internal.OrderedStorage+Plan`2", "Usable"),
        (typeof(NinoSerializer).Assembly, "Nino.Core.GroupingFormatter`4+GroupStorage", "Usable"),
#endif
        (typeof(Nino.Immutable.ImmutableArrayFormatter<,>).Assembly, "Nino.Immutable.BuilderFields", "Usable"),
        (typeof(Nino.Immutable.ImmutableArrayFormatter<,>).Assembly, "Nino.Immutable.BuilderFields", "ArrayUsable"),
        (typeof(Nino.Immutable.ImmutableArrayFormatter<,>).Assembly, "Nino.Immutable.HashTrees", "Usable"),
        (typeof(Nino.Immutable.ImmutableArrayFormatter<,>).Assembly, "Nino.Immutable.SortedTrees", "Usable"),
        (typeof(Nino.Immutable.ImmutableArrayFormatter<,>).Assembly, "Nino.Immutable.StackNodes", "Usable"),
    };

    /// <summary>
    /// Whether the path <see cref="FastPaths"/> names <paramref name="field"/> is meant to be taken on this runtime:
    /// not string keys on .NET 5+, whose tables hash strings with a comparer of their own.
    /// </summary>
    private static bool Expected(string field)
    {
        string runtime = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription;
        bool core = runtime.StartsWith(".NET ", StringComparison.Ordinal);
        return !(field.EndsWith("Strings", StringComparison.Ordinal) && core);
    }

    /// <summary>
    /// Builds <paramref name="source"/>'s bytes into ten instances with a compacting collection after each (objects made
    /// through a runtime's internals must be what the GC expects), checks each through the public API, then changes
    /// the first through it (<paramref name="change"/>, which says whether it saw what it expected) and checks it after
    /// another collection.
    /// </summary>
    private static void Built<T>(string name, T source, Func<T, bool> change)
    {
        bool ok;
        try
        {
            var data = NinoSerializer.Serialize(source);
            var built = new List<T>();
            for (int i = 0; i < 10; i++)
            {
                built.Add(NinoDeserializer.Deserialize<T>(data));
                GC.Collect(2, GCCollectionMode.Forced, true, true);
            }

            string contents = Contents(source);
            ok = built.All(b => Contents(b) == contents) && change(built[0]);
            GC.Collect(2, GCCollectionMode.Forced, true, true);
            ok &= built.Skip(1).All(b => Contents(b) == contents);
        }
        catch (Exception e)
        {
            Console.WriteLine($"{name} EXCEPTION {e.GetType().Name}: {e.Message}");
            ok = false;
        }

        if (!ok) _failed++;
        Console.WriteLine($"{name,-24} {(ok ? "ok" : "WRONG")}");
    }

    public static int Main(string[] args)
    {
        var views = typeof(NinoSerializer).Assembly.GetType("Nino.Core.Internal.CollectionViews");
        // Informational, not compared: where this runtime keeps the fields.
        if (views != null)
            Console.WriteLine("# views: " + string.Join(" ", views.GetFields(BindingFlags.Public | BindingFlags.Static)
                .Select(f => f.Name + "=" + f.GetValue(null))));
        var concurrent = typeof(NinoSerializer).Assembly.GetType("Nino.Core.Internal.ConcurrentTables");
        if (concurrent != null)
            Console.WriteLine("# concurrent: " + string.Join(" ", concurrent
                .GetFields(BindingFlags.NonPublic | BindingFlags.Static)
                .Where(f => f.FieldType == typeof(bool) || f.FieldType == typeof(int))
                .Select(f => f.Name + "=" + f.GetValue(null))));
        Console.WriteLine("# 64-bit: " + Environment.Is64BitProcess + ", runtime: " +
                          System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription);
        // Compared: the same line on every runtime when every path was found that is meant to be found there.
        var missing = new List<string>();
        var paths = new List<string>();
        foreach (var (assembly, typeName, fieldName) in FastPaths)
        {
            if (!Expected(fieldName))
                continue;
            var type = assembly.GetType(typeName);
#if NET10_0_OR_GREATER
            if (type?.IsGenericTypeDefinition == true &&
                typeName is "Nino.Core.Internal.CollectionViews+SortedListPlan`2" or
                    "Nino.Core.Internal.PriorityQueueHeap+Plan`2" or "Nino.Core.Internal.PriorityQueueHeap+Items`2" or
                    "Nino.Core.Internal.OrderedStorage+Plan`2")
                RecordPath(type.MakeGenericType(typeof(string), typeof(string)), typeName + "<string,string>", fieldName);
            if (type?.IsGenericTypeDefinition == true && type.GetGenericArguments().Length == 4)
                type = type.MakeGenericType(typeof(int), typeof(string), typeof(UnmanagedFormatter<int>),
                    typeof(StringFormatter));
#endif
            if (type?.IsGenericTypeDefinition == true)
                type = type.GetGenericArguments().Length == 1
                    ? type.MakeGenericType(typeof(int)) // ConcurrentStack<int> exercises the raw node path.
                    : type.MakeGenericType(typeof(long), typeof(float)); // Mixed-size keys and values or priorities.
            RecordPath(type, typeName, fieldName);
        }

        void RecordPath(Type type, string typeName, string fieldName)
        {
            var field = type?.GetField(fieldName,
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            object found = field?.GetValue(null);
            // A rule found (how a set or a dictionary marks a free entry): runtimes differ in which, not in having one.
            if (found is Enum rule)
                found = Convert.ToInt32(rule) != 0;
            // An object found in a runtime's table (its string comparer): having one is the check.
            else if (field != null && !field.FieldType.IsValueType)
                found = found != null;
            paths.Add(typeName.Substring(typeName.LastIndexOf('.') + 1) + "." + fieldName + "=" + found);
            if (!(found is true || found is int layout && layout != 0))
                missing.Add(typeName.Substring(typeName.LastIndexOf('.') + 1) + "." + fieldName + "=" +
                            (found ?? "(no such field)"));
        }

        Console.WriteLine("# paths: " + string.Join(" ", paths));
        if (missing.Count != 0) _failed++;
        Console.WriteLine(missing.Count == 0 ? "fast paths found" : "FAST PATHS MISSING: " + string.Join(" ", missing));

        var ints = Enumerable.Range(0, 300).Select(i => i * 7919 % 1000 - 500).ToArray();
        var strs = Enumerable.Range(0, 50).Select(i => i % 9 == 0 ? null : "s" + i + new string('x', i % 20)).ToArray();
        var padded = ints.Select(i => new Padded { A = i, B = (short)i, C = i % 2 == 0, D = (long)i << 33 }).ToArray();
        Case("int", 12345);
        Case("string", "héllo wörld");
        Case("string[]", strs);
        Case("decimal[]", ints.Select(i => i / 7m).ToArray());
        Case("DateTime[]", ints.Select(i => new DateTime(637000000000000000L + i * 1000L, DateTimeKind.Utc)).ToArray());
        Case("DateTimeOffset[]", ints.Select(i => new DateTimeOffset(637000000000000000L + i, TimeSpan.FromMinutes(i % 60))).ToList());
        Case("Guid[]", ints.Select(i => new Guid(i, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10)).ToArray());
        Case("int?[]", ints.Select(i => i % 3 == 0 ? (int?)null : i).ToArray());
        Case("List<int?>", ints.Select(i => i % 3 == 0 ? (int?)null : i).ToList());
        Case("List<int>", ints.ToList());
        Case("int[,]", new int[7, 9]);
        // Lower bounds other than zero: the first element is found another way on each runtime.
        Case("int[1..,-2..]", (int[,])Bounded<int>(i => i * 7, (2, 1), (3, -2)));
        Case("string[1..,0..,5..]", (string[,,])Bounded(i => "s" + i, (2, 1), (1, 0), (3, 5)));
        Case("Small[-1..,8..,0..,3..]", (Small[,,,])Bounded(i => new Small { A = i, B = (short)-i, C = i % 3 == 0 }, (1, -1), (2, 8), (1, 0), (2, 3)));
        Case("Padded[]", padded);
        Case("List<Padded>", padded.ToList());
        // Lengths around the 16- and 64-byte vector paths and their tails.
        foreach (int n in Enumerable.Range(0, 20).Concat(new[] { 31, 63, 64, 65, 100, 1000 }))
        {
            Case("Small[" + n + "]", Enumerable.Range(0, n).Select(i => new Small { A = i * 7, B = (short)-i, C = i % 3 == 0 }).ToArray());
            Case("Waypoint[" + n + "]", Enumerable.Range(0, n).Select(i => new Waypoint { X = i / 3f, Stamp = (i * 5, (short)-i), Visited = i % 3 == 0 }).ToArray());
            Case("List<Keyed>[" + n + "]", Enumerable.Range(0, n).Select(i => new Keyed { K = new KeyValuePair<int, short>(i, (short)i), On = i % 2 == 0 }).ToList());
            Case("(byte,short)[" + n + "]", Enumerable.Range(0, n).Select(i => ((byte)i, (short)(i * 3))).ToArray());
            // Written from their entries, several at a time by the vector permutes where the CPU has them.
            Case("Dictionary<int,int>[" + n + "]", Enumerable.Range(0, n).ToDictionary(i => i * 7919 % 1000 - 500, i => -i));
            Case("HashSet<int>[" + n + "]", new HashSet<int>(Enumerable.Range(0, n).Select(i => i * 31 - 100)));
        }
        foreach (int n in new[] { 1, 3, 7, 33, 100 })
        {
            Case("Dictionary<long,short>[" + n + "]", Enumerable.Range(0, n).ToDictionary(i => (long)i << 33, i => (short)i));
            Case("Dictionary<short,long>[" + n + "]", Enumerable.Range(0, n).ToDictionary(i => (short)-i, i => (long)i << 40));
            Case("Dictionary<int,Padded>[" + n + "]", Enumerable.Range(0, n).ToDictionary(i => i, i => padded[i]));
            Case("HashSet<Guid>[" + n + "]", new HashSet<Guid>(Enumerable.Range(0, n).Select(i => new Guid(i, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10))));
            Case("HashSet<short>[" + n + "]", new HashSet<short>(Enumerable.Range(0, n).Select(i => (short)(i * 3))));
            // Read into a new set's or dictionary's entries through their run, then linked (HashTables.Link): blocks
            // scattered by the block kernels, others value by value.
            Case("HashSet<Small>[" + n + "]", new HashSet<Small>(Enumerable.Range(0, n).Select(i => new Small { A = i * 7, B = (short)-i, C = i % 3 == 0 })));
            Case("HashSet<(int,short)>[" + n + "]", new HashSet<(int, short)>(Enumerable.Range(0, n).Select(i => (i * 9, (short)-i))));
            Case("HashSet<(int,str)>[" + n + "]", new HashSet<(int, string)>(Enumerable.Range(0, n).Select(i => (i, "s" + i))));
            Case("Dictionary<(int,short),Waypoint>[" + n + "]", Enumerable.Range(0, n).ToDictionary(i => (i * 3, (short)i), i => new Waypoint { X = i / 3f, Stamp = (i * 5, (short)-i), Visited = i % 3 == 0 }));
        }
        // A string read into an instance that holds one of the same length is compared with it (and kept when equal,
        // ASCII text on every runtime): a difference at any position must give the new string.
        {
            bool kept = true;
            for (int length = 1; length <= 80; length++)
            {
                bool ascii = length % 2 == 0;
                string name = new(Enumerable.Range(0, length)
                    .Select(i => (char)(!ascii && i % 3 == 0 ? 0xE9 : 'a' + i % 26)).ToArray());
                byte[] bytes = NinoSerializer.Serialize(new Item { Name = name });
                for (int at = 0; at < length; at++)
                {
                    var chars = name.ToCharArray();
                    chars[at] = chars[at] == 'z' ? 'y' : chars[at] == (char)0xE9 ? (char)0x1E9 : 'z';
                    var into = new Item { Name = new string(chars) };
                    NinoDeserializer.Deserialize(bytes, ref into);
                    kept &= into.Name == name;
                }

                var same = new Item { Name = new string(name.ToCharArray()) };
                string before = same.Name;
                NinoDeserializer.Deserialize(bytes, ref same);
                kept &= same.Name == name && (!ascii || ReferenceEquals(same.Name, before));
            }

            if (!kept) _failed++;
            Console.WriteLine($"Latin-1 strings reused {(kept ? "ok" : "WRONG")}");
        }
        Case("(int,int)[]", ints.Select(i => (i, i * 3)).ToArray());
        Case("List<(int,long)>", ints.Select(i => (i, (long)i << 40)).ToList());
        Case("List<(long,long,int)>", ints.Select(i => ((long)i, (long)i * 2, i)).ToList());
        // Over 6 KB: read into a new array allocated uninitialized where the CPU allows it.
        var many = Enumerable.Range(0, 1000).Select(i => (i * 7919 % 1000 - 500, (long)i << 40)).ToArray();
        Case("(int,long)[1000]", many);
        Case("List<(int,long)> 1000", many.ToList());
        Case("(byte,int,short)[]", ints.Select(i => ((byte)i, i, (short)i)).ToArray());
        Case("KVP<int,int>[]", ints.Select(i => new KeyValuePair<int, int>(i, -i)).ToArray());
        Case("HoldsDateTime[]", ints.Select(i => new HoldsDateTime { A = i, B = new DateTime(637000000000000000L + i * 1000L, DateTimeKind.Utc) }).ToArray());
        Case("List<HoldsDateTimes>", ints.Select(i => new HoldsDateTimes { A = (byte)i, B = new DateTime(637000000000000000L - i, DateTimeKind.Utc), C = -i }).ToList());
        Case("HoldsTimeSpan[]", ints.Select(i => new HoldsTimeSpan { A = i, B = TimeSpan.FromTicks((long)i << 33) }).ToArray());
        Case("StampedEvent[]", ints.Select(i => new StampedEvent { Id = i, At = new DateTime(637000000000000000L + i) }).ToArray());
        Case("EventLog", new EventLog
        {
            First = new HoldsDateTime { A = 7, B = new DateTime(637000000000000000L) },
            Rest = ints.Take(20).Select(i => new HoldsDateTimes { A = (byte)i, B = new DateTime(637000000000000000L + i), C = i }).ToList(),
            Last = new StampedEvent { Id = -1, At = DateTime.MaxValue },
        });
        Case("KVP<int,string>", ints.Take(30).Select(i => new KeyValuePair<int, string>(i, "v" + i)).ToList());
        // Runs of pairs whose value or key is a tuple: one loop over the items, a tuple object's through its fields.
        string Text(int i) => i % 9 == 4 ? null : "t" + i + (i % 5 == 0 ? "\u4e2d" : "") + new string('x', i % 20);
        foreach (int n in new[] { 1, 3, 4, 8, 60 })
        {
            Dictionary<TKey, TValue> Map<TKey, TValue>(Func<int, TKey> key, Func<int, TValue> value) =>
                Enumerable.Range(0, n).ToDictionary(key, value);
            Tuple<int, string> Object(int i) => i % 7 == 6 ? null : Tuple.Create(-i, Text(i));
            Case("Dictionary<int,Tuple2>[" + n + "]", Map(i => i, Object));
            Case("Dictionary<Guid,Tuple2>[" + n + "]", Map(i => new Guid(i, 1, 2, new byte[8]), Object));
            Case("Dictionary<str,Tuple2>[" + n + "]", Map(i => "k" + i, Object));
            Case("Dictionary<Tuple2,int>[" + n + "]", Map(i => Tuple.Create(i, Text(i)), i => -i));
            Case("Dictionary<int,Tuple7>[" + n + "]", Map(i => i,
                i => Tuple.Create((byte)i, Text(i), (long)i << 33, i * 0.5, Text(i + 1), (short)i, i % 2 == 0)));
            Case("Dictionary<int,(int,str)>[" + n + "]", Map(i => i, i => (-i, Text(i))));
            Case("Dictionary<str,(int,str)>[" + n + "]", Map(i => "k" + i, i => (-i, Text(i))));
            Case("Dictionary<(int,str),long>[" + n + "]", Map(i => (i, Text(i)), i => (long)i << 40));
            Case("KVP<Tuple2,int>[" + n + "]", Map(i => Tuple.Create(i, Text(i)), i => -i).ToArray());
        }
        Case("Stack<int>", new Stack<int>(ints));
        Case("Stack<string>", new Stack<string>(strs));
        var q = new Queue<int>(ints); for (int i = 0; i < 100; i++) { q.Dequeue(); q.Enqueue(i); }
        Case("Queue<int> wrapped", q);
        Case("HashSet<int>", new HashSet<int>(ints));
        Case("Dictionary<int,str>", ints.Distinct().ToDictionary(i => i, i => "v" + i));
        RtShape Shape(int i) => i % 5 == 4 ? null
            : i % 2 == 0 ? new RtCircle { Id = i, R = i * 0.5f } : new RtRect { Id = i, W = -i, Name = "r" + i };
        // Informational: whether this runtime lays out RtFlat's primitives as the wire does (its block is copied whole).
        var flatCheck = typeof(RtFlat).Assembly.GetTypes().FirstOrDefault(t => t.Name == "__Check" &&
            t.DeclaringType?.Name.EndsWith("RtFlatFormatter", StringComparison.Ordinal) == true);
        Console.WriteLine("# flat: " + (flatCheck?.GetField("Write", BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null) ?? "none"));
        RtFlat Flat(int i) => i % 9 == 4 ? null : new RtFlat
        {
            W = (long)i << 35, D = i * 0.25, X = -i, K = (byte)i, S = i % 7 == 0 ? null : "flat " + i,
            U = i % 5 == 0 ? "" : "ü" + i, At = new DateTime(637000000000000000L + i, (DateTimeKind)(i % 3)), B = i % 2 == 0,
            P = i / 3m,
        };
        RtFlat FlatOrSub(int i) => i % 11 == 6 ? new RtFlatSub { W = i, S = "sub", Y = (short)i } : Flat(i);
        Case("RtFlat[]", Enumerable.Range(0, 40).Select(FlatOrSub).ToArray());
        Case("List<RtFlat>", Enumerable.Range(0, 40).Select(Flat).ToList());
        Case("Dictionary<int,RtFlat>", Enumerable.Range(0, 40).ToDictionary(i => i, Flat));
        Case("RtFlat", Flat(3));
        var blocksCheck = typeof(RtFlatBlocks).Assembly.GetTypes().FirstOrDefault(t => t.Name == "__Check" &&
            t.DeclaringType?.Name.EndsWith("RtFlatBlocksFormatter", StringComparison.Ordinal) == true);
        Console.WriteLine("# flat blocks: " + (blocksCheck?.GetField("Write", BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null) ?? "none"));
        RtFlatBlocks Blocks(int i) => i % 8 == 3 ? null : new RtFlatBlocks
        {
            W = (long)i << 33, X = -i, L = (short)i, B = i % 2 == 0, C = i % 3 == 0,
            At = new DateTime(637000000000000000L + i, (DateTimeKind)(i % 3)), N = i % 4 == 0 ? default : new NinoNullable<int>(i),
            S = i % 5 == 0 ? null : "b" + i, M = i % 3 == 1 ? default : new NinoNullable<long>(-i),
            G = new Guid(i, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10), P = i / 7m,
        };
        Case("RtFlatBlocks[]", Enumerable.Range(0, 40).Select(Blocks).ToArray());
        Case("List<RtFlatBlocks>", Enumerable.Range(0, 40).Select(Blocks).ToList());
        RtFlatUser User(int i) => i % 9 == 4 ? null : new RtFlatUser
        {
            Id = i % 3 == 0 ? null : i, Badge = i % 5 == 1 ? null : new RtFlatBadge { W = (long)i << 34, X = -i, Y = (short)i },
            Name = i % 4 == 2 ? null : "u" + i, W = i, Other = i % 2 == 0 ? null : new RtFlatBadge { W = -i },
        };
        Case("RtFlatUser[]", Enumerable.Range(0, 40).Select(User).ToArray());
        Case("List<RtFlatUser>", Enumerable.Range(0, 40).Select(User).ToList());
        RtTolerant Tolerant(int i) => i % 7 == 6 ? null : new RtTolerant
        {
            Id = i, Name = strs[i], Badge = i % 3 == 0 ? null : new RtFlatBadge { W = i, X = -i, Y = 3 },
            Tags = i % 4 == 0 ? null : strs.Take(i % 4).ToList()
        };
        RtKeyed Keyed(int i) => i % 7 == 6 ? null
            : new RtKeyed { Id = i, At = padded[i], Speed = i / 4f, Tag = strs[i], N = i % 2 == 0 ? (int?)null : i };
        Case("Tolerant", Tolerant(1));
        Case("List<Tolerant>", Enumerable.Range(0, 50).Select(Tolerant).ToList());
        Case("Keyed", Keyed(1));
        Case("Keyed[]", Enumerable.Range(0, 50).Select(Keyed).ToArray());
        Case("List<Shape>", Enumerable.Range(0, 50).Select(Shape).ToList());
        Case("Dictionary<int,Shape>", Enumerable.Range(0, 50).ToDictionary(i => i * 3, Shape));
        Case("Dictionary<str,Shape>", Enumerable.Range(0, 50).ToDictionary(i => "k" + i, Shape));
        // Pairs of a polymorphic value in a list: the pair's formatter composes onto the base's run loop.
        Case("List<KVP<int,Shape>>", Enumerable.Range(0, 50).Select(i => new KeyValuePair<int, RtShape>(i * 5, Shape(i))).ToList());
        Case("KVP<str,Shape>[]", Enumerable.Range(0, 50).Select(i => new KeyValuePair<string, RtShape>("k" + i, Shape(i))).ToArray());
        var namedHole = Enumerable.Range(0, 50).ToDictionary(i => "k" + i, i => i);
        namedHole.Remove("k7");
        Case("Dictionary<str,int>-1", namedHole);
        Case("Dictionary<Guid,Shape>", Enumerable.Range(0, 50).ToDictionary(i => new Guid(i, 1, 2, new byte[8]), Shape));
        var withHole = Enumerable.Range(0, 50).ToDictionary(i => i, Shape);
        withHole.Remove(7);
        Case("Dictionary<int,Shape>-1", withHole);
        var setWithHole = new HashSet<int>(ints);
        setWithHole.Remove(setWithHole.First());
        Case("HashSet<int>-1", setWithHole);
        Case("SortedList<int,int>", new SortedList<int, int>(ints.Distinct().ToDictionary(i => i, i => i * 2)));
        Case("SortedList<str,int>", new SortedList<string, int>(strs.Where(s => s != null).Distinct().ToDictionary(s => s, s => s.Length), StringComparer.Ordinal));
        Case("SortedSet<int>", new SortedSet<int>(ints));
        Case("SortedSet<string>", new SortedSet<string>(strs.Where(s => s != null), StringComparer.Ordinal));
        Case("SortedDict<int,Padded>", new SortedDictionary<int, Padded>(ints.Distinct().ToDictionary(i => i, i => padded[0])));
        Case("SortedDict<int,long>", new SortedDictionary<int, long>(ints.Distinct().ToDictionary(i => i, i => (long)i)));
        Case("LinkedList<int>", new LinkedList<int>(ints));
        Case("LinkedList<Padded>", new LinkedList<Padded>(padded));
        Case("LinkedList<string>", new LinkedList<string>(strs));
        // Past a gather's chunk (NinoGather: 16 KB), so the walks and reads resume across chunks.
        var chunked = Enumerable.Range(0, 5000).ToArray();
        Case("LinkedList<long> chunks", new LinkedList<long>(chunked.Select(i => (long)i << 30)));
        Case("LinkedList<int?> chunks", new LinkedList<int?>(chunked.Select(i => i % 3 == 0 ? null : (int?)i)));
        Case("SortedSet<long> chunks", new SortedSet<long>(chunked.Select(i => (long)i * 7)));
        Case("SortedDict<int,str> chunks", new SortedDictionary<int, string>(chunked.ToDictionary(i => i, i => "v" + i)));
        Case("SortedList<long,double> chunks", new SortedList<long, double>(chunked.ToDictionary(i => (long)i << 20, i => i * 0.5)));
        Case("SortedList<int,str> chunks", new SortedList<int, string>(chunked.ToDictionary(i => i, i => "s" + i)));
        {
            var list = new SortedList(Comparer<RtCircle>.Create((a, b) => b.Id.CompareTo(a.Id)));
            var pairs = ints.Select(i => new KeyValuePair<object, object>(new RtCircle { Id = i }, null)).ToArray();
            NinoDeserializer.Deserialize(NinoSerializer.Serialize(pairs), ref list);
            bool same = list.Keys.Cast<RtCircle>().Select(c => c.Id).SequenceEqual(ints.OrderByDescending(i => i));
            if (!same) _failed++;
            Console.WriteLine($"SortedList legacy comparer {(same ? "ok" : "WRONG")}");
        }
        // One entry: the order of more depends on the dictionary's capacity, which reading may change.
        Case("ConcurrentDict", new ConcurrentDictionary<int, int>(new Dictionary<int, int> { [42] = 7 }));
        Built("ConcurrentDict raw", new ConcurrentDictionary<int, int>(chunked.ToDictionary(i => i, i => i * 7)),
            map => map.TryRemove(42, out int value) && value == 294 && map.TryAdd(-1, 11) && map[-1] == 11);
        Built("ConcurrentDict padded", new ConcurrentDictionary<long, float>(ints.ToDictionary(i => (long)i, i => i * 0.5f)),
            map => map.TryRemove(-500, out float value) && value == -250 && map.TryAdd(1000, 1));
        Case("ConcurrentQueue", new ConcurrentQueue<int>(ints));
        var queue = new ConcurrentQueue<KeyValuePair<int, long>>();
        for (int i = 0; i < 160; i++)
            queue.Enqueue(new KeyValuePair<int, long>(i, (long)i << 34));
        for (int i = 0; i < 29; i++)
            queue.TryDequeue(out _);
        Walked("ConcurrentQueue<KVP>", queue);
        BagWalked("ConcurrentBag<int>", ints);
        BagWalked("ConcurrentBag<(int,long)>", ints.Select(i => (i, (long)i << 34)).ToArray());
        Case("ConcurrentStack", new ConcurrentStack<int>(ints));
        // Written from the end of a copy where their nodes are not walked: a run with a negative stride (Mono, #631).
        Case("ConcurrentStack<string>", new ConcurrentStack<string>(strs));
        Case("ConcurrentStack<Shape>", new ConcurrentStack<RtShape>(Enumerable.Range(0, 50).Select(Shape)));
        Case("ConcurrentStack<EventLog>", new ConcurrentStack<EventLog>(Enumerable.Range(0, 9).Select(_ => new EventLog())));
        Case("ConcurrentStack<(i,s)>", new ConcurrentStack<(int, string)>(ints.Take(40).Select(i => (i, "t" + i))));
        Case("ObservableColl", new ObservableCollection<int>(ints));
        Built("Observable events", new ObservableCollection<int>(ints), collection =>
        {
            int changes = 0;
            bool blocked = false;
            bool refilling = false;
            bool tryingAgain = false;
            var payload = NinoSerializer.Serialize(new ObservableCollection<int>(ints));
            collection.CollectionChanged += (_, args) =>
            {
                changes++;
                if (refilling && !tryingAgain && args.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset)
                {
                    tryingAgain = true;
                    blocked = false;
                    var same = collection;
                    try { NinoDeserializer.Deserialize(payload, ref same); }
                    catch (InvalidOperationException) { blocked = true; }
                    tryingAgain = false;
                    return;
                }

                if (args.NewItems == null || (int)args.NewItems[0] != 72)
                    return;
                try { collection.Add(73); }
                catch (InvalidOperationException) { blocked = true; }
            };
            collection.CollectionChanged += (_, _) => { };
            collection.Add(72);
            collection.Add(74);
            if (!blocked)
                return false;
            refilling = true;
            var reused = collection;
            NinoDeserializer.Deserialize(payload, ref reused);
#if NET8_0_OR_GREATER
            const int refillEvents = 1;
#else
            int refillEvents = 1 + ints.Length;
#endif
            return blocked && changes == 2 + refillEvents && ReferenceEquals(reused, collection) &&
                   collection.SequenceEqual(ints);
        });
        Case("ReadOnlyBuilder", new ReadOnlyCollectionBuilder<int>(ints));
        Built("ReadOnlyBuilder refs", new ReadOnlyCollectionBuilder<string>(strs), builder =>
        {
            var reader = builder.GetEnumerator();
            var payload = NinoSerializer.Serialize(new ReadOnlyCollectionBuilder<string>(strs));
            var reused = builder;
            NinoDeserializer.Deserialize(payload, ref reused);
            bool invalidated;
            try { reader.MoveNext(); invalidated = false; }
            catch (InvalidOperationException) { invalidated = true; }
            return invalidated && ReferenceEquals(reused, builder) && builder.ToReadOnlyCollection().SequenceEqual(strs) &&
                   builder.Count == 0;
        });
        Case("Collection<int>", new Collection<int>(ints.ToList()));
        Case("Collection<string>", new Collection<string>(strs.ToList()));
        Case("Collection<int?>", new Collection<int?>(ints.Select(i => i % 3 == 0 ? (int?)null : i).ToList()));
        Case("Collection around an array", new Collection<int>(ints.ToArray()));
        Case("HashSet<int?>", new HashSet<int?>(ints.Select(i => i % 3 == 0 ? (int?)null : i)));
        Case("HashSet<long?>", new HashSet<long?>(ints.Select(i => i % 3 == 0 ? (long?)null : i * 5000000000L)));
        Case("IList<int>", (IList<int>)ints.ToList());
        Case("IEnumerable<str>", (IEnumerable<string>)strs.ToList());
        Case("Item", new Item { Id = 3, Name = "n", Pairs = ints.Take(9).Select(i => (i, (long)i)).ToList(),
            ByName = new SortedDictionary<string, Padded> { ["a"] = padded[1], ["b"] = padded[2] },
            At = new DateTimeOffset(2026, 10, 18, 1, 2, 3, TimeSpan.FromHours(8)) });
        Case("List<Item>", Enumerable.Range(0, 20).Select(i => new Item { Id = i, Name = i % 2 == 0 ? null : "x" + i }).ToList());
        // A bool byte other than 0 or 1 in a block, wherever the vector paths of this CPU move it: rejected.
        var waypoints = NinoSerializer.Serialize(Enumerable.Range(0, 100).Select(i => new Waypoint { Stamp = (i, 1) }).ToArray());
        foreach (int at in new[] { 0, 37, 99 })
        {
            var bad = (byte[])waypoints.Clone();
            bad[4 + at * 11 + 10] = 2;
            bool rejected;
            try { NinoDeserializer.Deserialize<Waypoint[]>(bad); rejected = false; }
            catch (NinoDataException) { rejected = true; }
            if (!rejected) _failed++;
            Console.WriteLine($"Waypoint[100] bool {at,-6} {(rejected ? "rejected" : "ACCEPTED")}");
        }
        // Keys built to share a hash bucket: up to NinoSettings.MaxHashCollisions others per key are read, more are
        // rejected, where this runtime's table layout was found (here: .NET 8+ and Mono).
        foreach (int count in new[] { 101, 102 })
        {
            var colliding = new ConcurrentDictionary<long, int>(Enumerable.Range(1, count)
                .ToDictionary(i => (long)i << 32 | (uint)i, i => i));
            var data = NinoSerializer.Serialize(colliding);
            string outcome;
            try { outcome = NinoDeserializer.Deserialize<ConcurrentDictionary<long, int>>(data).Count == count ? "read" : "WRONG"; }
            catch (NinoDataException) { outcome = "rejected"; }
            if (outcome != (count == 101 ? "read" : "rejected")) _failed++;
            Console.WriteLine($"ConcurrentDict flood {count,-4} {outcome}");
        }
        // Built from its nodes where this runtime's layout was found: many of them, through compacting collections,
        // then used through the public API (removes, adds that grow the table).
        {
            var source = new ConcurrentDictionary<long, string>(Enumerable.Range(0, 3000)
                .ToDictionary(i => (long)i * 31, i => "v" + i));
            var data = NinoSerializer.Serialize(source);
            var built = new List<ConcurrentDictionary<long, string>>();
            for (int i = 0; i < 10; i++)
            {
                built.Add(NinoDeserializer.Deserialize<ConcurrentDictionary<long, string>>(data));
                GC.Collect(2, GCCollectionMode.Forced, true, true);
            }

            bool same = built.All(d => d.Count == source.Count && source.All(p => d.TryGetValue(p.Key, out var v) && v == p.Value));
            var first = built[0];
            for (long i = 0; i < 3000; i += 2)
                same &= first.TryRemove(i * 31, out _);
            for (int i = 0; i < 20_000; i++)
                same &= first.TryAdd(-i - 1, "n" + i);
            GC.Collect(2, GCCollectionMode.Forced, true, true);
            same &= first.Count == 21_500 && first[-20_000] == "n19999" && first[31] == "v1" && !first.ContainsKey(62);
            if (!same) _failed++;
            Console.WriteLine($"ConcurrentDict built 3000 {(same ? "ok" : "WRONG")}");
        }
        // Nino.Immutable: the hash and sorted collections are built as their trees (HashTrees, SortedTrees).
        var distinct = ints.Distinct().ToArray();
        Case("ImmutableArray<int>", ImmutableArray.Create(ints));
        Case("ImmutableList<string>", ImmutableList.CreateRange(strs));
        Case("ImmutableHashSet<int>", ImmutableHashSet.CreateRange(ints));
        Case("ImmutableDict<int,str>", distinct.ToImmutableDictionary(i => i, i => "v" + i));
        // String keys only in the built cases below: their hash order (so the bytes) differs between processes.
        Case("ImmSortedSet<int>", ImmutableSortedSet.CreateRange(ints));
        Case("ImmSortedSet<string>", ImmutableSortedSet.CreateRange(StringComparer.Ordinal, strs.Where(s => s != null)));
        Case("ImmSortedDict<int,long>", distinct.ToImmutableSortedDictionary(i => i, i => (long)i << 20));
        Case("ImmutableQueue<int>", ImmutableQueue.CreateRange(ints));
        Case("ImmutableStack<int>", ImmutableStack.CreateRange(ints));
        Case("ImmutableArray builder", ImmutableArray.CreateRange(strs).ToBuilder());
        // The others' trees, written as the changes left them and read into builders that go on changing (BuilderFields).
        var listBuilder = ImmutableList.CreateRange(ints).ToBuilder();
        listBuilder.RemoveAt(7);
        listBuilder.Insert(3, 5001);
        Case("ImmutableList builder", listBuilder);
        var setBuilder = ImmutableHashSet.CreateRange(ints).ToBuilder();
        setBuilder.Remove(distinct[3]);
        setBuilder.Add(5001);
        Case("ImmHashSet builder", setBuilder);
        var sortedSetBuilder = ImmutableSortedSet.CreateRange(ints).ToBuilder();
        sortedSetBuilder.Remove(distinct[3]);
        sortedSetBuilder.Add(5001);
        Case("ImmSortedSet builder", sortedSetBuilder);
        var mapBuilder = distinct.ToImmutableDictionary(i => i, i => "v" + i).ToBuilder();
        mapBuilder.Remove(distinct[3]);
        mapBuilder.Add(5001, "added");
        Case("ImmDict builder", mapBuilder);
        var sortedMapBuilder = distinct.ToImmutableSortedDictionary(i => i, i => (long)i << 20).ToBuilder();
        sortedMapBuilder.Remove(distinct[3]);
        sortedMapBuilder.Add(5001, 1);
        Case("ImmSortedDict builder", sortedMapBuilder);
        var lookup = chunked.ToLookup(i => i % 7, i => "g" + i);
        var lookupBytes = NinoSerializer.Serialize(lookup);
        var groups = NinoDeserializer.Deserialize<ILookup<int, string>>(lookupBytes);
        bool sameGroups = lookupBytes.SequenceEqual(NinoSerializer.Serialize(groups)) &&
                          groups.Count == lookup.Count && lookup.All(g => groups[g.Key].SequenceEqual(g));
        if (!sameGroups) _failed++;
        Console.WriteLine($"{"Lookup groups",-24} {(sameGroups ? "ok" : "MISMATCH")}");
        // Written by walking this runtime's internals (ConcurrentTables.Pairs, NinoTreeWalk over the immutable trees
        // and their buckets of keys that share a hash, StackNodes over the stacks and queues), across several chunks
        // of the gather: the bytes of an array of the elements in enumeration order (a stack's reversed), whatever
        // order this runtime keeps them in.
        var walk = Enumerable.Range(0, 5000).ToArray();
        var collide = walk.Select(i => (long)i | (long)i << 32).Concat(walk.Select(i => (long)i * 7919 + 1)).ToArray();
        Walked("ConcurrentDict<int,int> walked", new ConcurrentDictionary<int, int>(walk.ToDictionary(i => i * 7, i => i)));
        Walked("ConcurrentDict<str,str> walked", new ConcurrentDictionary<string, string>(walk.ToDictionary(i => "k" + i, i => "v" + i)));
        Walked("ImmHashSet<long> walked", ImmutableHashSet.CreateRange(collide));
        Walked("ImmDict<long,int> walked", collide.Distinct().ToImmutableDictionary(i => i, i => (int)i));
        Walked("ImmDict<long,str> walked", collide.Distinct().ToImmutableDictionary(i => i, i => "v" + i));
        Walked("ImmList<string> walked", ImmutableList.CreateRange(walk.Select(i => "s" + i)));
        Walked("ImmQueue<int?> walked", ImmutableQueue.CreateRange(walk.Select(i => i % 3 == 0 ? null : (int?)i)));
        {
            // Grown at its back, enumerated once (which reverses its back and keeps it), then walked (StackNodes).
            var grown = walk.Aggregate(ImmutableQueue<string>.Empty, (queue, i) => queue.Enqueue("q" + i));
            foreach (var _ in grown)
            {
            }

            Walked("ImmQueue<string> grown", grown);
        }
        Walked("ImmSortedDict<str,int> walked", walk.ToImmutableSortedDictionary(i => "k" + i, i => i, StringComparer.Ordinal));
        {
            var stack = ImmutableStack.CreateRange(walk.Select(i => "s" + i));
            bool same = NinoSerializer.Serialize(stack).SequenceEqual(NinoSerializer.Serialize(stack.Reverse().ToArray()));
            if (!same) _failed++;
            Console.WriteLine($"{"ImmStack<string> walked",-24} {(same ? "ok" : "MISMATCH")}");
        }

        // Built from the data through a runtime's internals, then used through the public API.
        Built("SortedSet built", new SortedSet<int>(Enumerable.Range(0, 2000).Select(i => i * 3)), set =>
        {
            bool seen = set.Count == 2000 && set.Min == 0 && set.Max == 5997 && set.Contains(300) && !set.Contains(301);
            for (int i = 0; i < 6000; i += 6)
                seen &= set.Remove(i);
            for (int i = 1; i < 3000; i += 3)
                seen &= set.Add(i);
            return seen && set.Count == 2000 && set.GetViewBetween(0, 99).Count == 50 && set.Min == 1;
        });
        Built("SortedSet<str> built", new SortedSet<string>(Enumerable.Range(0, 500).Select(i => "s" + i)), set =>
            set.Remove("s7") && set.Add("s7x") && set.Count == 500 && set.Contains("s499") && !set.Contains("s7"));
        Built("SortedDict built", new SortedDictionary<int, string>(distinct.ToDictionary(i => i, i => "v" + i)), map =>
            map.Remove(distinct[0]) && map.Count == distinct.Length - 1 && map[distinct[1]] == "v" + distinct[1] &&
            map.Keys.SequenceEqual(map.Keys.OrderBy(k => k)));
        Built("LinkedList built", new LinkedList<string>(Enumerable.Range(0, 1000).Select(i => "n" + i)), list =>
        {
            list.AddFirst("first");
            list.Remove("n500");
            list.AddLast("last");
            return list.Count == 1001 && list.First.Value == "first" && list.Last.Value == "last" &&
                   list.Last.Previous.Value == "n999" && list.First.Next.Value == "n0" && list.Find("n500") == null &&
                   list.Reverse().Count() == 1001;
        });
        Built("SortedList<long,str> built", new SortedList<long, string>(Enumerable.Range(0, 3000).ToDictionary(i => (long)i * 3, i => "v" + i)), list =>
        {
            bool removed = list.Remove(3);
            list.Add(4, "x");
            return removed && list.Count == 3000 && list.IndexOfKey(4) == 1 && list[8997] == "v2999" &&
                   list.Keys.SequenceEqual(list.Keys.OrderBy(k => k));
        });
#if NET8_0_OR_GREATER
        // Sized for its pairs, as a queue read is (Contents compares the capacity too). The net472 build (Mono's) has
        // no PriorityQueue, so the line starts with '#': CI's diff against .NET leaves it out, and a failure still
        // counts (Built adds it to _failed).
        var heap = new PriorityQueue<string, long>(3000);
        heap.EnqueueRange(Enumerable.Range(0, 3000).Select(i => ("e" + i, (long)(i * 7919 % 3001))));
        Walked("# PriorityQueue items", heap.UnorderedItems);
#if NET10_0_OR_GREATER
        var ordered = new OrderedDictionary<string, int>();
        foreach (int i in Enumerable.Range(0, 3000))
            ordered.Add("k" + i, i);
        Built("# OrderedDictionary built", ordered, map =>
            map.Remove("k3") && map["k2999"] == 2999 && map.GetAt(3).Key == "k4");
#endif
        Built("# PriorityQueue<str,long> built", heap, queue =>
        {
            queue.Enqueue("first", -1);
            long last = long.MinValue;
            bool ordered = queue.Peek() == "first" && queue.Count == 3001;
            while (queue.TryDequeue(out _, out long priority))
            {
                ordered &= priority >= last;
                last = priority;
            }
            return ordered;
        });
#endif
        Built("HashSet<str> built", new HashSet<string>(Enumerable.Range(0, 3000).Select(i => "h" + i)), set =>
            set.Remove("h3") && set.Add("x") && !set.Add("h4") && set.Count == 3000 && set.Contains("h2999") &&
            !set.Contains("h3"));
        Built("Dictionary built", Enumerable.Range(0, 3000).ToDictionary(i => (long)i * 31, i => "v" + i), map =>
        {
            for (long i = 0; i < 3000; i += 2)
                map.Remove(i * 31);
            for (int i = 0; i < 5000; i++)
                map.Add(-i - 1, "n" + i);
            return map.Count == 6500 && map[31] == "v1" && !map.ContainsKey(62) && map[-5000] == "n4999";
        });
        Built("ImmutableDict built", distinct.ToImmutableDictionary(i => "k" + i, i => (long)i), map =>
        {
            var changed = map.Remove("k" + distinct[0]).Add("new", 1).SetItem("k" + distinct[1], -1);
            return changed.Count == map.Count && changed["new"] == 1 && changed["k" + distinct[1]] == -1 &&
                   !changed.ContainsKey("k" + distinct[0]) && map["k" + distinct[1]] == distinct[1];
        });
        Built("ImmutableHashSet built", ImmutableHashSet.CreateRange(Enumerable.Range(0, 2000).Select(i => (long)i << 33)),
            set => set.Remove(0).Add(1).Contains(1) && !set.Remove(0).Contains(0) && set.Contains(1999L << 33) &&
                   set.Union(new[] { 5L }).Count == 2001);
        Built("ImmSortedDict built", distinct.ToImmutableSortedDictionary(i => i, i => "v" + i), map =>
        {
            var changed = map.Remove(distinct.Min()).Add(int.MaxValue, "max");
            return changed.Count == map.Count && changed.Keys.Last() == int.MaxValue &&
                   changed.Keys.First() > distinct.Min() && map.Keys.SequenceEqual(map.Keys.OrderBy(k => k));
        });
        Built("ImmList builder built", ImmutableList.CreateRange(Enumerable.Range(0, 2000).Select(i => "s" + i)).ToBuilder(), list =>
        {
            list.RemoveAt(0);
            list.Insert(5, "new");
            var frozen = list.ToImmutable();
            list.Add("after");
            return list.Count == 2001 && list[5] == "new" && list[1999] == "s1999" && list[2000] == "after" &&
                   frozen.Count == 2000;
        });
        Built("ImmArray builder built", ImmutableArray.CreateRange(Enumerable.Range(0, 2000).Select(i => "s" + i)).ToBuilder(), array =>
        {
            array.RemoveAt(0);
            array.Add("new");
            array.Add("grown");
            return array.Count == 2001 && array[0] == "s1" && array[1999] == "new" && array[2000] == "grown";
        });
        Built("ImmSortedSet built", ImmutableSortedSet.CreateRange(Enumerable.Range(0, 2000).Select(i => "s" + i.ToString("D5"))),
            set => set.Remove("s00000").Add("t").Max == "t" && set.Min == "s00000" && set.IndexOf("s01000") == 1000);

#if NET8_0_OR_GREATER
        // Int128 after a byte: the canonical layout (16-byte alignment) whatever this runtime aligns it to, padding
        // written as zeros. Not compared (the net472 build, Mono's, has no Int128): checked against the expected bytes.
        {
            var value = new WideAfterByte { A = 1, B = -2 };
            var expected = new byte[32];
            expected[0] = 1;
            expected[16] = 0xFE;
            for (int i = 17; i < 32; i++)
                expected[i] = 0xFF;
            var wideAlign = typeof(NinoSerializer).Assembly.GetType("Nino.Core.Internal.NinoLayout")
                ?.GetField("Int128Align", BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null);
            var array = NinoSerializer.Serialize(new[] { value, value });
            bool ok = NinoSerializer.Serialize(value).SequenceEqual(expected) &&
                      NinoDeserializer.Deserialize<WideAfterByte>(expected).B == -2 &&
                      array.Skip(4).SequenceEqual(expected.Concat(expected)) &&
                      NinoDeserializer.Deserialize<WideAfterByte[]>(array)[1].B == -2;
            if (!ok) _failed++;
            Console.WriteLine($"# Int128 after a byte (aligned to {wideAlign} here): {(ok ? "ok" : "WRONG BYTES")}");
        }
#endif
        // { int; DateTime } in the canonical layout: the int, 4 bytes of padding written as zeros, the DateTime at 8,
        // whatever this runtime aligns DateTime to.
        {
            var value = new HoldsDateTime { A = 1, B = new DateTime(0x0102030405060708L) };
            var expected = new byte[] { 1, 0, 0, 0, 0, 0, 0, 0, 8, 7, 6, 5, 4, 3, 2, 1 };
            var array = NinoSerializer.Serialize(new[] { value, value });
            bool ok = NinoSerializer.Serialize(value).SequenceEqual(expected) &&
                      NinoDeserializer.Deserialize<HoldsDateTime>(expected).B == value.B &&
                      array.Skip(4).SequenceEqual(expected.Concat(expected)) &&
                      NinoDeserializer.Deserialize<HoldsDateTime[]>(array)[1].B == value.B;
            if (!ok) _failed++;
            Console.WriteLine($"DateTime after an int {(ok ? "ok" : "WRONG BYTES")}");
        }

        // What this runtime aligns 8-byte fields to (NinoLayout's probes): not compared.
        var ninoLayout = typeof(NinoSerializer).Assembly.GetType("Nino.Core.Internal.NinoLayout");
        Console.WriteLine("# layout: " + string.Join(" ", new[] { "LongAlign", "DateTimeAlign", "DecimalAlign", "Int128Align", "KeepsDeclarationOrder" }
            .Select(n => n + "=" + ninoLayout?.GetField(n, BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null))));
        // Every BCL struct inside a plain struct, and tuples and pairs: CoreCLR x64's bytes, both ways.
        BclStructs.Run(args.Contains("--write-fixtures"));
        _failed += BclStructs.Failed;
        // Function pointers inside a raw struct: 8 bytes zero-extended, from the generated registry (comment lines; the
        // net472 build has only the one reported as an IntPtr).
        _failed += FunctionPointers.Run();
        Console.WriteLine(_failed == 0 ? "ALL OK" : _failed + " FAILED");
        return _failed;
    }
}
