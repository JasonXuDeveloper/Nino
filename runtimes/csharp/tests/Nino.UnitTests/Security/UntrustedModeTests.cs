#if NET8_0_OR_GREATER
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;
using Nino.Core.CompilerServices;
using Nino.Core.Internal;
using Nino.UnitTests.Subset.RawNullables;

namespace Nino.UnitTests;

/// <summary>Unmanaged, every field serialized: written as its memory. A and the time mark where its fields are.</summary>
[NinoType(format: NinoFormat.VersionTolerant)]
public struct UntrustedRaw
{
    public int A;
    public bool B;
    public DateTime When;
}

/// <summary>
/// Every kind of checked field, at offsets of each lane size (bools on byte lanes, the decimal's flags and the
/// DateOnly on 4-byte lanes, the times on 8-byte lanes): 48 bytes, so runs of it cover vector periods and tails. Not a
/// [NinoType]: a raw struct, whose runs are checked in the data before one copy.
/// </summary>
public struct UntrustedMixed
{
    public bool A;
    public DateOnly Day;
    public decimal Price;
    public TimeOnly Time;
    public bool B;
    public DateTime When;
}

/// <summary>Checked fields packed densely (8 bytes, three of them): checked as vectors where the CPU has them.</summary>
public struct UntrustedDense
{
    public bool A;
    public bool B;
    public short C;
    public DateOnly Day;
}

/// <summary>A checked field in 20 bytes aligned to 4: without the check its nullable would be read as one block.</summary>
public struct UntrustedKeyed
{
    public Guid Id;
    public DateOnly Day;
}

/// <summary>
/// Bools inside 8-byte lanes next to unchecked fields (Valid joins the DateTime's pass) and on a lane's top byte (Last
/// keeps a pass of bytes): 24 bytes, as the Untrusted benchmark's struct. A record struct, for the hash code of a set's
/// elements.
/// </summary>
public record struct UntrustedLaned
{
    public DateTime When;
    public double Value;
    public int Id;
    public bool Valid;
    public byte Level;
    public byte Pad;
    public bool Last;
}

/// <summary>Not version tolerant: past the inline depth its bodies are deferred outside any region.</summary>
[NinoType(format: NinoFormat.VersionTolerant)]
public sealed class UntrustedChain
{
    public int V;
    public UntrustedChain Next;

    public static UntrustedChain Of(int depth)
    {
        UntrustedChain node = null;
        for (int i = depth; i > 0; i--)
            node = new UntrustedChain { V = i, Next = node };
        return node;
    }
}

/// <summary>Raw members of types with values to check, each found in the data by its value.</summary>
[NinoType(format: NinoFormat.VersionTolerant)]
public sealed class UntrustedHolder
{
    public int Id;
    public DateTime When;
    public decimal Price;
    public UntrustedRaw Raw;
    public (bool, int) Pair;
    public string Name;
}

/// <summary>
/// <see cref="NinoSettings.Untrusted"/>: seeded comparers, values checked as their constructors would, and no bytes
/// after the value. Each case runs in a copy of Nino of its own (<see cref="SettingsTests"/>), where it turns the mode
/// on before anything is read.
/// </summary>
[TestClass]
public class UntrustedModeTests
{
    [TestMethod]
    public void TrustedModeCopiesValues()
    {
        // The default mode: what the raw paths copy is not checked (a bool alone is: StrictReadTests).
        Assert.IsFalse(NinoSettings.Untrusted);
        var bad = BitConverter.GetBytes(SettingsProbes.BadTicks);
        _ = NinoDeserializer.Deserialize<DateTime>(bad);
        Assert.AreEqual(5, NinoDeserializer.Deserialize<int>(new byte[] { 5, 0, 0, 0, 9 }));
        Assert.AreSame(EqualityComparer<int>.Default,
            NinoDeserializer.Deserialize<Dictionary<int, int>>(NinoSerializer.Serialize(new Dictionary<int, int> { [1] = 2 }))
                .Comparer);
    }

    [TestMethod]
    public void NullableSlotsAreChecked() => SettingsTests.RunProbe(nameof(SettingsProbes.UntrustedNullableSlots));

    [TestMethod]
    public void TrustedModeReadsNoncanonicalNullableSlots() => SettingsProbes.CheckNullableSlots(untrusted: false);

    [TestMethod]
    public void SeededComparers() => SettingsTests.RunProbe(nameof(SettingsProbes.UntrustedComparers));

    [TestMethod]
    public void ValuesAreChecked() => SettingsTests.RunProbe(nameof(SettingsProbes.UntrustedValues));

    [TestMethod]
    public void RunsOfValuesAreChecked() => SettingsTests.RunProbe(nameof(SettingsProbes.UntrustedValueRuns));

    [TestMethod]
    public void SetsOfValuesAreChecked() => SettingsTests.RunProbe(nameof(SettingsProbes.UntrustedSetRuns));

    [TestMethod]
    public void RawPairsAreCheckedWithinTheData() => SettingsTests.RunProbe(nameof(SettingsProbes.UntrustedPairsAtTheEnd));

    [TestMethod]
    public void EntriesOfSetsAndDictionariesAreChecked() =>
        SettingsTests.RunProbe(nameof(SettingsProbes.UntrustedEntries));

    [TestMethod]
    public void ValuesReadOneAfterAnotherAreChecked() =>
        SettingsTests.RunProbe(nameof(SettingsProbes.UntrustedSingleValues));

    [TestMethod]
    public void NestedBlocksAreChecked() => SettingsTests.RunProbe(nameof(SettingsProbes.UntrustedNestedBlocks));

    [TestMethod]
    public void TrailingBytesAreInvalid() => SettingsTests.RunProbe(nameof(SettingsProbes.UntrustedTrailing));

    [TestMethod]
    public void StructMembersOfFlatClassesAreChecked() => SettingsTests.RunProbe(nameof(SettingsProbes.UntrustedFlatRuns));
}

public static partial class SettingsProbes
{
    /// <summary>DateTime.MaxValue's ticks + 1, of kind Utc.</summary>
    public static readonly ulong BadTicks = (ulong)(DateTime.MaxValue.Ticks + 1) | 1UL << 62;

    private static string Fails<T>(byte[] data, string what)
    {
        try
        {
            NinoDeserializer.Deserialize<T>(data);
        }
        catch (NinoDataException)
        {
            return null;
        }
        catch (Exception e)
        {
            return $"{what}: {e.GetType().Name}: {e.Message}";
        }

        return $"{what}: read";
    }

    private static int Find(byte[] data, byte[] pattern)
    {
        for (int i = 0; i + pattern.Length <= data.Length; i++)
            if (data.AsSpan(i, pattern.Length).SequenceEqual(pattern))
                return i;
        throw new InvalidOperationException("pattern not found");
    }

    private static byte[] With(byte[] data, int at, params byte[] bytes)
    {
        var copy = (byte[])data.Clone();
        bytes.CopyTo(copy, at);
        return copy;
    }

    public static string UntrustedComparers(byte[] _)
    {
        NinoSettings.Untrusted = true;
        // Longs whose halves cancel out: one bucket under the default comparer, more of them than the limit allows.
        var keys = Enumerable.Range(1, NinoSettings.DefaultMaxHashCollisions + 50).Select(i => (long)i << 32 | (uint)i)
            .ToArray();
        var map = NinoDeserializer.Deserialize<Dictionary<long, int>>(
            NinoSerializer.Serialize(keys.ToDictionary(k => k, k => (int)k)));
        var set = NinoDeserializer.Deserialize<HashSet<long>>(NinoSerializer.Serialize(keys.ToHashSet()));
        var names = NinoDeserializer.Deserialize<Dictionary<string, int>>(
            NinoSerializer.Serialize(new Dictionary<string, int> { ["a"] = 1, ["b"] = 2 }));
        // Empty, made by a path of its own: a server fills it with its clients' keys later.
        var unnamed = NinoDeserializer.Deserialize<Dictionary<string, int>>(
            NinoSerializer.Serialize(new Dictionary<string, int>()));
        var guids = NinoDeserializer.Deserialize<HashSet<Guid>>(NinoSerializer.Serialize(new HashSet<Guid> { Guid.Empty }));
        // Strings, read by the item loops: into tables with the seeded comparer too.
        var tags = NinoDeserializer.Deserialize<HashSet<string>>(
            NinoSerializer.Serialize(new HashSet<string> { "a", "b", "c", "d", "e" }));
        var texts = NinoDeserializer.Deserialize<Dictionary<string, string>>(
            NinoSerializer.Serialize(new Dictionary<string, string> { ["a"] = "x", ["b"] = "y" }));
        var objects = NinoDeserializer.Deserialize<Dictionary<FloodKey, int>>(
            NinoSerializer.Serialize(new Dictionary<FloodKey, int> { [new FloodKey { Id = 1 }] = 1 }));
        var lookup = NinoDeserializer.Deserialize<ILookup<int, string>>(
            NinoSerializer.Serialize(new[] { "a", "bb" }.ToLookup(s => s.Length)));
        if (map.Count != keys.Length || keys.Any(k => map[k] != (int)k) || set.Count != keys.Length ||
            !keys.All(set.Contains) || names["b"] != 2 || !guids.Contains(Guid.Empty) || lookup[2].Single() != "bb" ||
            tags.Count != 5 || !tags.Contains("e") || texts["b"] != "y" || unnamed.Count != 0)
            return "contents";
        if (ReferenceEquals(map.Comparer, EqualityComparer<long>.Default) ||
            ReferenceEquals(set.Comparer, EqualityComparer<long>.Default) ||
            ReferenceEquals(names.Comparer, EqualityComparer<string>.Default) ||
            ReferenceEquals(unnamed.Comparer, EqualityComparer<string>.Default) ||
            ReferenceEquals(tags.Comparer, EqualityComparer<string>.Default) ||
            ReferenceEquals(texts.Comparer, EqualityComparer<string>.Default) ||
            ReferenceEquals(guids.Comparer, EqualityComparer<Guid>.Default))
            return "default comparer";
        // Other keys keep the default one, with the collision limit; equality is the default one.
        if (!ReferenceEquals(objects.Comparer, EqualityComparer<FloodKey>.Default) || !map.Comparer.Equals(5, 5) ||
            map.Comparer.Equals(5, 6) || !names.Comparer.Equals("a", new string('a', 1)))
            return "comparer";
        // An existing dictionary keeps its own.
        var existing = new Dictionary<long, int>();
        NinoDeserializer.Deserialize(NinoSerializer.Serialize(new Dictionary<long, int> { [1] = 1 }), ref existing);
        return ReferenceEquals(existing.Comparer, EqualityComparer<long>.Default) && existing[1] == 1 ? "ok" : "existing";
    }

    public static string UntrustedFlatRuns(byte[] _)
    {
        // A flat class's struct members (DateTime, decimal) are checked in runs too: the startup check sends Untrusted
        // mode to the chain of fields (#355), one value and runs alike.
        NinoSettings.Untrusted = true;
        var when = new DateTime(0x0123456789ABCDEF, DateTimeKind.Utc);
        var price = new decimal(0x11223344, 0x55667788, 0x0A0B0C0D, false, 3);
        var value = new Nino.UnitTests.Subset.Flat.FlatMany { Id = 1, Name = "n", Tag = "t", At = when, Text = "x", Price = price };
        byte[] one = NinoSerializer.Serialize(value);
        int whenAt = Find(one, BitConverter.GetBytes(when.ToBinary()));
        int priceAt = Find(one, new byte[] { 0x0D, 0x0C, 0x0B, 0x0A }) - 4;
        byte[] badWhen = With(one, whenAt, BitConverter.GetBytes(BadTicks));
        byte[] badPrice = With(one, priceAt, BitConverter.GetBytes(29 << 16));
        const int count = 20;
        byte[] Run(byte[] last) => BitConverter.GetBytes(count)
            .Concat(Enumerable.Repeat(one, count - 1).SelectMany(x => x)).Concat(last).ToArray();
        var back = NinoDeserializer.Deserialize<Nino.UnitTests.Subset.Flat.FlatMany[]>(Run(one));
        if (back.Length != count || back[count - 1].At != when || back[0].Price != price)
            return "valid run";
        // A NinoNullable<int> inside a block (#444): a presence other than 0 or 1, and a value where it is absent.
        var blocks = new Nino.UnitTests.Subset.Flat.FlatBlocks { Count = new NinoNullable<int>(7), Name = "b" };
        byte[] block = NinoSerializer.Serialize(blocks);
        const int countAt = 1 + 8 + 4 + 2 + 1 + 1 + 8; // presence byte, Stamp, Id, Level, Flag, Done, At
        byte[] badPresence = With(block, countAt, BitConverter.GetBytes(2));
        byte[] badAbsent = With(block, countAt, BitConverter.GetBytes(0));
        byte[] BlockRun(byte[] last) => BitConverter.GetBytes(count)
            .Concat(Enumerable.Repeat(block, count - 1).SelectMany(x => x)).Concat(last).ToArray();
        if (NinoDeserializer.Deserialize<Nino.UnitTests.Subset.Flat.FlatBlocks[]>(BlockRun(block))[count - 1].Count.Value != 7)
            return "valid block run";
        return Fails<Nino.UnitTests.Subset.Flat.FlatMany>(badWhen, "one DateTime") ??
               Fails<Nino.UnitTests.Subset.Flat.FlatMany>(badPrice, "one decimal") ??
               Fails<Nino.UnitTests.Subset.Flat.FlatMany[]>(Run(badWhen), "run DateTime") ??
               Fails<List<Nino.UnitTests.Subset.Flat.FlatMany>>(Run(badPrice), "run decimal") ??
               Fails<Nino.UnitTests.Subset.Flat.FlatBlocks>(badPresence, "one presence") ??
               Fails<Nino.UnitTests.Subset.Flat.FlatBlocks[]>(BlockRun(badPresence), "run presence") ??
               Fails<Nino.UnitTests.Subset.Flat.FlatBlocks[]>(BlockRun(badAbsent), "run absent value") ?? "ok";
    }

    public static string UntrustedNullableSlots(byte[] _)
    {
        NinoSettings.Untrusted = true;
        CheckNullableSlots(untrusted: true);
        return "ok";
    }

    internal static void CheckNullableSlots(bool untrusted)
    {
        foreach (int count in new[] { 1, 2, 3, 4, 5, 8, 9, 15, 16, 17, 127, 128, 129, 130 })
        {
            var longs = new long?[count];
            var triples = new Aligned<int, Aligned<int, int>>?[count];
            var decimals = new decimal?[count];
            var guids = new Guid?[count];
            var rawGuids = new NinoNullable<Guid>[count];
            for (int i = 1; i < count; i += 3)
            {
                longs[i] = -1;
                triples[i] = new Aligned<int, Aligned<int, int>> { A = -1, B = new() { A = -2, B = -3 } };
                decimals[i] = 1.25m;
                guids[i] = new Guid(i, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11);
                rawGuids[i] = guids[i];
            }

            Slots(longs, 4, 16, 8, count);
            Slots(triples, 4, 16, 4, count);
            Slots(decimals, 4, 24, 8, count);
            Slots(guids, 4, 20, 4, count);
            Slots(rawGuids, 4, 32, 16, count);
        }

        Slots(new List<int?> { 7, null }, 4, 8, 4, 2);
        Slots(new RawHoldsNullables(), 8, 16, 8, 1);

        void Slots<T>(T value, int start, int stride, int valueOffset, int count)
        {
            byte[] bytes = NinoSerializer.Serialize(value);
            _ = NinoDeserializer.Deserialize<T>(bytes);
            for (int i = 0; i < count; i++)
            {
                int at = start + i * stride;
                Read(With(bytes, at + valueOffset - 1, 1)); // Padding of present and absent slots.
                if (bytes[at] == 0)
                {
                    Read(With(bytes, at + valueOffset, 1));
                    Read(With(bytes, at + stride - 1, 1));
                }
            }

            void Read(byte[] data)
            {
                if (untrusted)
                    Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<T>(data));
                else
                    _ = NinoDeserializer.Deserialize<T>(data);
            }
        }
    }

    public static string UntrustedValues(byte[] _)
    {
        NinoSettings.Untrusted = true;
        byte[] Bytes<T>(T value) => NinoSerializer.Serialize(value);
        var badTicks = BitConverter.GetBytes(BadTicks);
        var when = new DateTime(0x0123456789ABCDEF, DateTimeKind.Utc);
        var whenBytes = BitConverter.GetBytes(when.ToBinary());
        var price = new decimal(0x11223344, 0x55667788, 0x0A0B0C0D, false, 3);
        var holder = new UntrustedHolder
        {
            Id = 1, When = when, Price = price, Raw = new UntrustedRaw { A = 0x5A5A5A5A, B = true, When = when },
            Pair = (true, 0x6B6B6B6B), Name = "n",
        };
        var data = Bytes(holder);
        var back = NinoDeserializer.Deserialize<UntrustedHolder>(data);
        if (back.When != when || back.Price != price || back.Raw.When != when || !back.Raw.B || back.Pair != (true, 0x6B6B6B6B))
            return "holder";
        // Local times in the repeated hour of a daylight saving change keep a fourth kind: valid.
        ulong localAmbiguous = (ulong)when.Ticks | 3UL << 62;
        if (NinoDeserializer.Deserialize<DateTime>(BitConverter.GetBytes(localAmbiguous)).Ticks != when.Ticks)
            return "kind 3";

        int whenAt = Find(data, whenBytes);
        int priceAt = Find(data, new byte[] { 0x0D, 0x0C, 0x0B, 0x0A }) - 4; // flags, then hi
        int rawAt = Find(data, BitConverter.GetBytes(0x5A5A5A5A));
        int pairAt = Find(data, BitConverter.GetBytes(0x6B6B6B6B)) - 1; // the wire packs (bool, int): 5 bytes
        var scale29 = BitConverter.GetBytes(29 << 16);
        var dateOnly = BitConverter.GetBytes(DateOnly.MaxValue.DayNumber + 1);
        var timeOnly = BitConverter.GetBytes(TimeOnly.MaxValue.Ticks + 1);
        var flagged = BitConverter.GetBytes(3 << 16 | 1);
        // UntrustedRaw.B follows A on the wire.
        byte[] BoolAfterA(byte[] bytes) => With(bytes, Find(bytes, BitConverter.GetBytes(0x5A5A5A5A)) + 4, 2);

        return Fails<UntrustedHolder>(With(data, whenAt, badTicks), "DateTime member") ??
               Fails<UntrustedHolder>(With(data, priceAt, scale29), "decimal member (scale)") ??
               Fails<UntrustedHolder>(With(data, priceAt, flagged), "decimal member (flags)") ??
               Fails<UntrustedHolder>(With(data, rawAt + 4, 2), "bool in a raw struct member") ??
               Fails<UntrustedHolder>(With(data, rawAt + 8, badTicks), "DateTime in a raw struct member") ??
               Fails<UntrustedHolder>(With(data, pairAt, 2), "bool in a tuple member") ??
               Fails<DateTime>(badTicks, "DateTime") ??
               Fails<decimal>(With(Bytes(1.5m), 0, scale29), "decimal") ??
               Fails<DateOnly>(dateOnly, "DateOnly") ??
               Fails<TimeOnly>(timeOnly, "TimeOnly") ??
               Fails<DateTime?>(With(Bytes((DateTime?)when), 1, badTicks), "DateTime?") ??
               Fails<UntrustedKeyed?>(With(Bytes((UntrustedKeyed?)new UntrustedKeyed { Day = DateOnly.MaxValue }), 1 + 16, dateOnly),
                   "UntrustedKeyed?") ??
               Fails<UntrustedRaw>(BoolAfterA(Bytes(holder.Raw)), "raw struct") ??
               Fails<DateTime[]>(With(Bytes(new[] { when, when }), 12, badTicks), "DateTime[]") ??
               Fails<List<DateTime>>(With(Bytes(new List<DateTime> { when }), 4, badTicks), "List<DateTime>") ??
               Fails<DateTime?[]>(With(Bytes(new DateTime?[] { when }), 4 + 8, badTicks), "DateTime?[]") ??
               Fails<(bool, int)[]>(With(Bytes(new[] { (true, 1), (false, 2) }), 4, 2), "(bool, int)[]") ??
               Fails<UntrustedRaw[]>(BoolAfterA(Bytes(new[] { holder.Raw })), "UntrustedRaw[]") ??
               // Read as blocks in the default mode (one at a time here, each checked by its read).
               Fails<Subset.Blocks.BlockDated[]>(With(Bytes(Enumerable.Range(0, 40)
                   .Select(i => new Subset.Blocks.BlockDated { Id = i, When = when }).ToArray()), 4 + 20 * 15 + 4,
                   BitConverter.GetBytes(BadTicks)), "BlockDated[]") ??
               Fails<HashSet<DateTime>>(With(Bytes(new HashSet<DateTime> { when }), 4, badTicks), "HashSet<DateTime>") ??
               Fails<Dictionary<int, DateTime>>(With(Bytes(new Dictionary<int, DateTime> { [1] = when }), 8, badTicks),
                   "Dictionary<int, DateTime>") ??
               Fails<Dictionary<DateTime, string>>(
                   With(Bytes(new Dictionary<DateTime, string> { [when] = "a" }), 4, badTicks), "Dictionary<DateTime, string>") ??
               Fails<KeyValuePair<int, DateTime>[]>(
                   With(Bytes(new[] { new KeyValuePair<int, DateTime>(1, when) }), 8, badTicks), "KeyValuePair[]") ??
               "ok";
    }

    /// <summary>
    /// Arrays of each checked type and of a struct with every kind, at lengths around the vector widths and their
    /// tails (NinoValueChecks): the largest valid values read, and an invalid field in the first, a middle or the last
    /// value fails.
    /// </summary>
    public static unsafe string UntrustedValueRuns(byte[] _)
    {
        NinoSettings.Untrusted = true;
        var lengths = Enumerable.Range(1, 20).Concat(new[] { 31, 32, 33, 63, 64, 65, 100, 1000, 1025 });
        var when = DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Local);
        var price = new decimal(-1, -1, -1, true, 28);
        var mixed = new UntrustedMixed
        {
            A = true, Day = DateOnly.MaxValue, Price = price, Time = TimeOnly.MaxValue, B = true, When = when,
        };
        var dense = new UntrustedDense { A = true, B = false, C = -1, Day = DateOnly.MaxValue };
        var laned = new UntrustedLaned { When = when, Value = -1, Id = -1, Valid = true, Level = 0xFF, Pad = 0xFF, Last = true };
        var badTicks = BitConverter.GetBytes(BadTicks);
        var scale29 = BitConverter.GetBytes(29 << 16);
        var flagged = BitConverter.GetBytes(3 << 16 | 1);
        var badDay = BitConverter.GetBytes(DateOnly.MaxValue.DayNumber + 1);
        var badTime = BitConverter.GetBytes(TimeOnly.MaxValue.Ticks + 1);
        var negativeTime = BitConverter.GetBytes(long.MinValue);
        foreach (int n in lengths)
        {
            string failed =
                Run(n, when, 0, badTicks, "DateTime") ??
                Run(n, price, 0, scale29, "decimal (scale)") ??
                Run(n, price, 0, flagged, "decimal (flags)") ??
                Run(n, DateOnly.MaxValue, 0, badDay, "DateOnly") ??
                Run(n, TimeOnly.MaxValue, 0, badTime, "TimeOnly") ??
                Run(n, TimeOnly.MaxValue, 0, negativeTime, "TimeOnly (negative)") ??
                Run(n, mixed, Offset(ref mixed, ref mixed.A), new byte[] { 2 }, "mixed A") ??
                Run(n, mixed, Offset(ref mixed, ref mixed.Day), badDay, "mixed Day") ??
                Run(n, mixed, Offset(ref mixed, ref mixed.Price), scale29, "mixed Price") ??
                Run(n, mixed, Offset(ref mixed, ref mixed.Time), badTime, "mixed Time") ??
                Run(n, mixed, Offset(ref mixed, ref mixed.B), new byte[] { 0x80 }, "mixed B") ??
                Run(n, mixed, Offset(ref mixed, ref mixed.When), badTicks, "mixed When") ??
                Run(n, dense, Offset(ref dense, ref dense.A), new byte[] { 2 }, "dense A") ??
                Run(n, dense, Offset(ref dense, ref dense.B), new byte[] { 0xFF }, "dense B") ??
                Run(n, dense, Offset(ref dense, ref dense.Day), badDay, "dense Day") ??
                Run(n, dense, Offset(ref dense, ref dense.Day), BitConverter.GetBytes(-1), "dense Day (negative)") ??
                Run(n, laned, Offset(ref laned, ref laned.When), badTicks, "laned When") ??
                Run(n, laned, Offset(ref laned, ref laned.Valid), new byte[] { 2 }, "laned Valid") ??
                Run(n, laned, Offset(ref laned, ref laned.Valid), new byte[] { 0x80 }, "laned Valid (high bit)") ??
                Run(n, laned, Offset(ref laned, ref laned.Last), new byte[] { 0xFE }, "laned Last");
            if (failed != null)
                return n + ": " + failed;
        }

        return "ok";

        static int Offset<TValue, TField>(ref TValue value, ref TField field) =>
            (int)System.Runtime.CompilerServices.Unsafe.ByteOffset(
                ref System.Runtime.CompilerServices.Unsafe.As<TValue, byte>(ref value),
                ref System.Runtime.CompilerServices.Unsafe.As<TField, byte>(ref field));

        // Every collection of raw values reads the run through one checked copy (NinoChecks.CopyValues): into new
        // storage checked while copied from 4,096 bytes, into an existing list checked first, which a rejected read
        // leaves as it was.
        static string Run<T>(int n, T value, int offset, byte[] bad, string what) where T : unmanaged
        {
            var data = NinoSerializer.Serialize(Enumerable.Repeat(value, n).ToArray());
            var back = NinoDeserializer.Deserialize<T[]>(data);
            if (back.Length != n || back.Any(v => !EqualityComparer<T>.Default.Equals(v, value)) ||
                !Same(NinoDeserializer.Deserialize<List<T>>(data)) || !Same(NinoDeserializer.Deserialize<Queue<T>>(data)) ||
                !Same(NinoDeserializer.Deserialize<Stack<T>>(data)))
                return what + ": valid values";
            foreach (int i in new[] { 0, n / 2, n - 1 })
            {
                var invalid = With(data, 4 + i * sizeof(T) + offset, bad);
                string at = what + " at " + i;
                if ((Fails<T[]>(invalid, at) ?? Fails<List<T>>(invalid, "List " + at) ??
                        Fails<Queue<T>>(invalid, "Queue " + at) ?? Fails<Stack<T>>(invalid, "Stack " + at)) is { } failure)
                    return failure;
                var existing = Enumerable.Repeat(value, n).ToList();
                try
                {
                    NinoDeserializer.Deserialize(invalid, ref existing);
                    return "existing List " + at + ": read";
                }
                catch (NinoDataException)
                {
                }

                if (!Same(existing))
                    return "existing List " + at + ": changed by a rejected read";
            }

            return null;

            bool Same(IEnumerable<T> values) =>
                values.Count() == n && values.All(v => EqualityComparer<T>.Default.Equals(v, value));
        }
    }

    /// <summary>
    /// Sets of raw values Untrusted mode checks (distinct values, read through the set's entries): an invalid field in
    /// the first, a middle or the last value fails, around the vector widths and past the fused copy's 4,096 bytes.
    /// </summary>
    public static unsafe string UntrustedSetRuns(byte[] _)
    {
        NinoSettings.Untrusted = true;
        var badTicks = BitConverter.GetBytes(BadTicks);
        foreach (int n in new[] { 1, 2, 3, 31, 33, 100, 513, 1000 })
        {
            var times = Enumerable.Range(0, n).Select(i => DateTime.MaxValue.AddTicks(-i)).ToHashSet();
            var laned = Enumerable.Range(0, n).Select(i => new UntrustedLaned { When = DateTime.MinValue.AddDays(i), Id = i, Valid = true })
                .ToHashSet();
            var timesData = NinoSerializer.Serialize(times);
            var lanedData = NinoSerializer.Serialize(laned);
            if (!NinoDeserializer.Deserialize<HashSet<DateTime>>(timesData).SetEquals(times) ||
                !NinoDeserializer.Deserialize<HashSet<UntrustedLaned>>(lanedData).SetEquals(laned))
                return n + ": valid values";
            UntrustedLaned probe = default;
            int validAt = (int)((byte*)&probe.Valid - (byte*)&probe);
            foreach (int i in new[] { 0, n / 2, n - 1 })
                if ((Fails<HashSet<DateTime>>(With(timesData, 4 + i * sizeof(DateTime), badTicks), n + ": HashSet<DateTime> at " + i) ??
                        Fails<HashSet<UntrustedLaned>>(With(lanedData, 4 + i * sizeof(UntrustedLaned), badTicks),
                            n + ": HashSet<UntrustedLaned> When at " + i) ??
                        Fails<HashSet<UntrustedLaned>>(With(lanedData, 4 + i * sizeof(UntrustedLaned) + validAt, 2),
                            n + ": HashSet<UntrustedLaned> Valid at " + i)) is { } failure)
                    return failure;
        }

        return "ok";
    }

    /// <summary>
    /// Dictionaries of raw pairs whose values Untrusted mode checks, ending the data right before an inaccessible page:
    /// the values' run ends a key short of a whole pair, and the vector checks (whole strides) once read up to the
    /// key's size past the data (an access violation on Dictionary&lt;long, DateTime&gt;). Read, and an invalid last value
    /// rejected.
    /// </summary>
    public static string UntrustedPairsAtTheEnd(byte[] _)
    {
        NinoSettings.Untrusted = true;
        var when = DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Local);
        var laned = new UntrustedLaned { When = when, Valid = true, Last = true };
        foreach (int n in new[] { 1, 2, 3, 4, 5, 8, 9, 33, 100 })
        {
            string failed =
                AtEnd(Enumerable.Range(0, n).ToDictionary(i => (long)i, _ => when), BitConverter.GetBytes(BadTicks),
                    "Dictionary<long, DateTime>") ??
                AtEnd(Enumerable.Range(0, n).ToDictionary(i => i, _ => DateOnly.MaxValue),
                    BitConverter.GetBytes(DateOnly.MaxValue.DayNumber + 1), "Dictionary<int, DateOnly>") ??
                AtEnd(Enumerable.Range(0, n).ToDictionary(i => (long)i, _ => laned), BitConverter.GetBytes(BadTicks),
                    "Dictionary<long, UntrustedLaned>");
            if (failed != null)
                return n + ": " + failed;
        }

        return "ok";

        // The last pair's value starts with the field bad overwrites.
        static string AtEnd<TKey, TValue>(Dictionary<TKey, TValue> value, byte[] bad, string what)
        {
            var data = NinoSerializer.Serialize(value);
            var at = GuardedMemory.AtEnd(data);
            if (at.IsEmpty)
                return null;
            if (NinoDeserializer.Deserialize<Dictionary<TKey, TValue>>(at).Count != value.Count)
                return what + ": valid values";
            bad.CopyTo(at.Slice(data.Length - System.Runtime.CompilerServices.Unsafe.SizeOf<TValue>()));
            try
            {
                NinoDeserializer.Deserialize<Dictionary<TKey, TValue>>(at);
            }
            catch (NinoDataException)
            {
                return null;
            }

            return what + ": invalid last value read";
        }
    }

    /// <summary>
    /// The entries of sets and dictionaries in Untrusted mode, whose items it checks: the entry blocks are read one
    /// entry at a time there (NinoBlockPlan.ReadSize), each item checked as its read checks it; an invalid value in
    /// the first, a middle or the last entry is rejected, for every count the block kernels split.
    /// </summary>
    public static string UntrustedEntries(byte[] _)
    {
        NinoSettings.Untrusted = true;
        var when = new DateTime(2024, 5, 6, 7, 8, 9, DateTimeKind.Utc);
        var bad = BitConverter.GetBytes(BadTicks);
        foreach (int n in new[] { 1, 2, 3, 4, 5, 8, 9, 16, 17, 33, 100 })
        {
            var map = NinoSerializer.Serialize(Enumerable.Range(0, n).ToDictionary(i => i, i => when.AddDays(i)));
            var set = NinoSerializer.Serialize(new HashSet<DateTime>(Enumerable.Range(0, n).Select(i => when.AddDays(i))));
            var bools = NinoSerializer.Serialize(Enumerable.Range(0, n).ToDictionary(i => (long)i, i => i % 2 == 0));
            if (NinoDeserializer.Deserialize<Dictionary<int, DateTime>>(map).Count != n ||
                NinoDeserializer.Deserialize<HashSet<DateTime>>(set).Count != n ||
                NinoDeserializer.Deserialize<Dictionary<long, bool>>(bools).Count != n)
                return n + ": valid entries";
            foreach (int i in new[] { 0, n / 2, n - 1 })
            {
                if (Fails<Dictionary<int, DateTime>>(With(map, 4 + 12 * i + 4, bad), $"{n}: Dictionary<int, DateTime> {i}") is { } a)
                    return a;
                if (Fails<HashSet<DateTime>>(With(set, 4 + 8 * i, bad), $"{n}: HashSet<DateTime> {i}") is { } b)
                    return b;
                if (Fails<Dictionary<long, bool>>(With(bools, 4 + 9 * i + 8, 3), $"{n}: Dictionary<long, bool> {i}") is { } c)
                    return c;
            }
        }

        return "ok";
    }

    /// <summary>
    /// The collections that take each value from the data themselves, after one check that it holds all of them: an
    /// invalid first, middle or last value fails, raw or in a block, and so does data a byte short.
    /// </summary>
    public static string UntrustedSingleValues(byte[] _)
    {
        NinoSettings.Untrusted = true;
        const int count = 9;
        var times = Enumerable.Range(0, count).Select(i => new DateTime(2024, 5, 6).AddDays(i)).ToArray();
        var pairs = times.Select((time, i) => KeyValuePair.Create(i, time)).ToArray();
        return Each(times, sizeof(long)) ?? Each(pairs, sizeof(int) + sizeof(long)) ??
               Check<SortedList<int, DateTime>, KeyValuePair<int, DateTime>>(new(new Dictionary<int, DateTime>(pairs)), 12) ??
               Check<ConcurrentDictionary<int, DateTime>, KeyValuePair<int, DateTime>>(new(pairs), 12) ?? "ok";

        static string Each<T>(T[] values, int size) =>
            Check<LinkedList<T>, T>(new(values), size) ??
            Check<Collection<T>, T>(new(values), size) ??
            Check<ConcurrentQueue<T>, T>(new(values), size) ??
            Check<ConcurrentStack<T>, T>(new(values), size) ??
            Check<ConcurrentBag<T>, T>(new(values), size) ??
            Check<ImmutableQueue<T>, T>(ImmutableQueue.Create(values), size) ??
            Check<ImmutableStack<T>, T>(ImmutableStack.Create(values), size);

        // Each value ends with its time.
        static string Check<TCollection, T>(TCollection value, int size) where TCollection : IEnumerable<T>
        {
            var data = NinoSerializer.Serialize(value);
            string what = typeof(TCollection).ToString();
            if (data.Length != sizeof(int) + count * size)
                return what + ": layout";
            if (!NinoDeserializer.Deserialize<TCollection>(data).ToHashSet().SetEquals(value))
                return what + ": valid values";
            foreach (int i in new[] { 0, count / 2, count - 1 })
                if (Fails<TCollection>(With(data, sizeof(int) + (i + 1) * size - sizeof(long), BitConverter.GetBytes(BadTicks)),
                        what + " at " + i) is { } failure)
                    return failure;
            return Fails<TCollection>(data[..^1], what + " a byte short");
        }
    }

    public static string UntrustedNestedBlocks(byte[] _)
    {
        NinoSettings.Untrusted = true;
        var map = NinoBlockPlan<(Guid, (DateTime, bool)), ValueTupleFormatter<Guid, (DateTime, bool),
            UnmanagedFormatter<Guid>, ValueTupleFormatter<DateTime, bool, UnmanagedFormatter<DateTime>,
                UnmanagedFormatter<bool>>>>.Description;
        if (map?.Checked != true || map.Bools?.SequenceEqual(new[] { 24 }) != true)
            return "nested DateTime or bool check missing from block map";

        var values = Enumerable.Range(0, 33)
            .Select(i => (Guid.Empty, (new DateTime(637_000_000_000_000_000 + i), i % 2 == 0))).ToArray();
        var data = NinoSerializer.Serialize(values);
        if (!values.SequenceEqual(NinoDeserializer.Deserialize<(Guid, (DateTime, bool))[]>(data)))
            return "valid nested tuple blocks";

        foreach (int index in new[] { 0, 16, 32 })
        {
            int item = sizeof(int) + index * 25;
            if (Fails<(Guid, (DateTime, bool))[]>(With(data, item + 24, 2), $"nested bool at {index}") is { } flag)
                return flag;
            if (Fails<(Guid, (DateTime, bool))[]>(With(data, item + 16, BitConverter.GetBytes(BadTicks)),
                    $"nested DateTime at {index}") is { } ticks)
                return ticks;
        }

        return "ok";
    }

    [StructLayout(LayoutKind.Sequential, Size = 1024)]
    private struct LargeRaw
    {
        public int V;
    }

    public static string UntrustedTrailing(byte[] _)
    {
        NinoSettings.Untrusted = true;
        static byte[] Plus(byte[] data) => data.Concat(new byte[] { 0 }).ToArray();
        var holder = NinoSerializer.Serialize(new UntrustedHolder { Name = "x" });
        var chain = NinoSerializer.Serialize(StrictChain.Of(300));
        var deep = NinoSerializer.Serialize(Chain(300));
        var plain = NinoSerializer.Serialize(UntrustedChain.Of(300));
        var ints = NinoSerializer.Serialize(new[] { 1, 2 });
        var raw = NinoSerializer.Serialize(new LargeRaw { V = 17 });
        // Exactly the value: read, also with its bodies deferred past the inline depth (in a region and outside).
        if (NinoDeserializer.Deserialize<UntrustedHolder>(holder).Name != "x" ||
            NinoDeserializer.Deserialize<StrictChain>(chain).Depth() != 300 ||
            NinoDeserializer.Deserialize<UntrustedStructNode>(deep).V != 1 ||
            NinoDeserializer.Deserialize<UntrustedChain>(plain).Next.Next.V != 3 ||
            NinoDeserializer.Deserialize<int[]>(ints).Length != 2 ||
            NinoDeserializer.Deserialize<int>(new byte[4]) != 0 ||
            NinoDirect.DeserializeRaw<int>(new byte[4]) != 0 ||
            NinoDirect.DeserializeRaw<LargeRaw>(raw).V != 17)
            return "exact";
        UntrustedHolder into = null;
        object boxed = null;
        return Fails<int>(new byte[5], "int") ??
               Throws<NinoDataException>(() => NinoDirect.DeserializeRaw<int>(new byte[5]), "direct raw int") ??
               Throws<NinoDataException>(() => NinoDirect.DeserializeRaw<LargeRaw>(Plus(raw)), "direct large raw") ??
               Fails<int[]>(Plus(ints), "int[]") ??
               Fails<UntrustedHolder>(Plus(holder), "class") ??
               Fails<StrictChain>(Plus(chain), "deferred in a region") ??
               Fails<UntrustedChain>(Plus(plain), "deferred outside regions") ??
               Fails<string>(Plus(NinoSerializer.Serialize("s")), "string") ??
               Throws<NinoDataException>(() => NinoDeserializer.Deserialize(Plus(holder), ref into), "into") ??
               Throws<NinoDataException>(() => NinoDeserializer.DeserializeBoxed(Plus(holder), ref boxed,
                   typeof(UntrustedHolder)), "boxed") ??
               "ok";
    }
}
#endif
