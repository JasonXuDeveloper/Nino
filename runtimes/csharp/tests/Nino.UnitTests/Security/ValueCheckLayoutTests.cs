#if NET8_0_OR_GREATER
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.InteropServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;
using Nino.Core.Internal;
using Nino.Core.CompilerServices;

namespace Nino.UnitTests;

/// <summary>
/// The checks of Untrusted mode (<see cref="NinoValueChecks"/>) over generated struct layouts: random fields of each
/// checked kind at random offsets and strides (aligned as the runtime lays them out, and packed), random bytes
/// everywhere else, runs of random lengths, and fields made invalid at random. Each run must fail exactly when a field
/// holds a value its type's own constructor rejects, whichever form checks it: the scalar loops, or the vector passes
/// (a bool joining a wider lane's pass, periods, the overlapping last vector) at the width this process has; CI's
/// SIMD levels and <c>DOTNET_MaxVectorTBitWidth</c> give the others. Each run is checked again where its bytes end
/// with its last value's last field, right before an inaccessible page (the values of raw dictionary pairs end a key
/// before the next pair): a check that reads past them crashes the test host.
/// </summary>
[TestClass]
public class ValueCheckLayoutTests
{
    private static readonly int[] Kinds =
    {
        NinoValueChecks.Bool, NinoValueChecks.DateTime, NinoValueChecks.Decimal, NinoValueChecks.DateOnly,
        NinoValueChecks.TimeOnly,
    };

    private static readonly FieldInfo PlanField =
        typeof(NinoValueChecks).GetField("_plan", BindingFlags.Instance | BindingFlags.NonPublic);

    [TestMethod, DoNotParallelize]
    public void NullableArraysAndListsCheckFlagsThroughTheGuardPage()
    {
        CheckNullableFlags(42);
        CheckNullableFlags(42L);
        CheckNullableFlags(new Aligned<int, Aligned<int, int>> { A = 1, B = new() { A = 2, B = 3 } });
        CheckNullableFlags(new Guid("00112233-4455-6677-8899-aabbccddeeff"));
    }

    private static void CheckNullableFlags<T>(T value) where T : unmanaged
    {
        foreach (int count in new[] { 1, 2, 3, 4, 7, 8, 31, 32, 33, 129 })
        {
            var values = new T?[count];
            for (int i = 0; i < count; i++)
                values[i] = i % 3 == 0 ? null : value;

            byte[] encoded = NinoSerializer.Serialize(values);
            CollectionAssert.AreEqual(encoded, NinoSerializer.Serialize(new List<T?>(values)));
            var guarded = GuardedMemory.AtEnd(encoded);
            if (guarded.IsEmpty)
                Assert.Inconclusive("Guard pages are unavailable.");

            CollectionAssert.AreEqual(values, NinoDeserializer.Deserialize<T?[]>(guarded));
            CollectionAssert.AreEqual(values, NinoDeserializer.Deserialize<List<T?>>(guarded));
            int stride = (encoded.Length - sizeof(int)) / count;
            for (int i = 0; i < count; i++)
            {
                int at = sizeof(int) + i * stride;
                byte valid = guarded[at];
                guarded[at] = 0x80;
                T?[] array = null;
                List<T?> list = null;
                RejectNullable(guarded, ref array);
                RejectNullable(guarded, ref list);
                if (NinoNullables<T>.Raw)
                    Assert.IsNull(array);
                Assert.IsNull(list);
                guarded[at] = valid;
            }
        }
    }

    private static void RejectNullable<T>(ReadOnlySpan<byte> data, ref T value)
    {
        try
        {
            NinoDeserializer.Deserialize(data, ref value);
            Assert.Fail("Accepted an invalid nullable presence byte.");
        }
        catch (NinoDataException)
        {
            // Expected.
        }
    }

    [TestMethod, DoNotParallelize]
    public void DateTimeOffsetLanesCheckEveryPositionAndPreserveOffsets()
    {
        foreach (int count in new[] { 1, 2, 3, 4, 5, 31, 32, 33, 65, 1000 })
        {
            var values = new DateTimeOffset[count];
            for (int i = 0; i < count; i++)
                values[i] = DateTimeOffset.UnixEpoch.AddSeconds(i)
                    .ToOffset(TimeSpan.FromMinutes((i % 3 - 1) * 840));
            byte[] bytes = NinoSerializer.Serialize(values);
            CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(new List<DateTimeOffset>(values)));
            var guarded = GuardedMemory.AtEnd(bytes);
            if (guarded.IsEmpty)
                Assert.Inconclusive("Guard pages are unavailable.");

            var array = NinoDeserializer.Deserialize<DateTimeOffset[]>(guarded);
            var list = NinoDeserializer.Deserialize<List<DateTimeOffset>>(guarded);
            for (int i = 0; i < count; i++)
            {
                Assert.IsTrue(array[i].EqualsExact(values[i]));
                Assert.IsTrue(list[i].EqualsExact(values[i]));
                var item = guarded.Slice(4 + 10 * i, 10);
                for (int kind = 0; kind < 3; kind++)
                {
                    var ticks = kind == 0 ? -1L : kind == 1 ? values[i].UtcTicks : 0;
                    var minutes = kind == 0 ? (short)0 : kind == 1 ? (short)841 : (short)-1;
                    BinaryPrimitives.WriteInt64LittleEndian(item, ticks);
                    BinaryPrimitives.WriteInt16LittleEndian(item[8..], minutes);
                    RejectDateTimeOffset<DateTimeOffset[]>(guarded);
                    RejectDateTimeOffset<List<DateTimeOffset>>(guarded);
                    AssertRejectsDateTimeOffset(guarded, ref array);
                    AssertRejectsDateTimeOffset(guarded, ref list);
                    Assert.IsTrue(array[i].EqualsExact(values[i]));
                    Assert.IsTrue(list[i].EqualsExact(values[i]));
                }
                bytes.AsSpan(4 + 10 * i, 10).CopyTo(item);
            }

            // A rejected tail must not publish a fresh container or change a caller-owned one.
            guarded[^1] = 0x7F;
            DateTimeOffset[] emptyArray = null;
            List<DateTimeOffset> emptyList = null;
            AssertRejectsDateTimeOffset(guarded, ref emptyArray);
            AssertRejectsDateTimeOffset(guarded, ref emptyList);
            Assert.IsNull(emptyArray);
            Assert.IsNull(emptyList);

            Array.Fill(array, DateTimeOffset.MinValue);
            list.Clear();
            list.Add(DateTimeOffset.MaxValue);
            AssertRejectsDateTimeOffset(guarded, ref array);
            AssertRejectsDateTimeOffset(guarded, ref list);
            foreach (var value in array)
                Assert.IsTrue(value.EqualsExact(DateTimeOffset.MinValue));
            CollectionAssert.AreEqual(new[] { DateTimeOffset.MaxValue }, list);
        }

        DateTimeOffset[] edges = { DateTimeOffset.MinValue, DateTimeOffset.MaxValue, DateTimeOffset.UnixEpoch };
        var decoded = NinoDeserializer.Deserialize<DateTimeOffset[]>(NinoSerializer.Serialize(edges));
        for (int i = 0; i < edges.Length; i++)
            Assert.IsTrue(decoded[i].EqualsExact(edges[i]));
    }

    [TestMethod, DoNotParallelize]
    public void DateTimeOffsetCompositeWritesKeepTheirWireAndRejectBeforePublication()
    {
        foreach (int count in new[] { 1, 4, 7, 8, 31, 32, 33, 65 })
        {
            var tuples = new (int, DateTimeOffset)[count];
            var pairs = new KeyValuePair<int, DateTimeOffset>[count];
            var records = new OffsetRecord[count];
            var nested = new (int, (DateTimeOffset, DateTimeOffset))[count];
            for (int i = 0; i < count; i++)
            {
                var stamp = DateTimeOffset.UnixEpoch.AddTicks(i).ToOffset(TimeSpan.FromMinutes((i % 3 - 1) * 840));
                tuples[i] = (i, stamp);
                pairs[i] = new(i, stamp);
                records[i] = new() { Id = i, Stamp = stamp };
                nested[i] = (i, (stamp, stamp.ToOffset(TimeSpan.FromMinutes(7 - i))));
            }

            CheckComposite(tuples, 14, 12);
            CheckComposite(pairs, 14, 12);
            CheckComposite(records, 14, 12);
            CheckComposite(nested, 24, 12, 22);
        }
    }

    private static void CheckComposite<T>(T[] values, int stride, params int[] minutesOffsets)
    {
        byte[] bytes = NinoSerializer.Serialize(values);
        Assert.AreEqual(sizeof(int) + values.Length * stride, bytes.Length);
        for (int i = 0; i < values.Length; i++)
            CollectionAssert.AreEqual(NinoSerializer.Serialize(values[i]), bytes.AsSpan(sizeof(int) + i * stride, stride).ToArray());
        var guarded = GuardedMemory.AtEnd(bytes);
        if (guarded.IsEmpty)
            Assert.Inconclusive("Guard pages are unavailable.");

        CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(NinoDeserializer.Deserialize<T[]>(guarded)));
        CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(NinoDeserializer.Deserialize<List<T>>(guarded)));
        for (int i = 0; i < values.Length; i++)
        foreach (int offset in minutesOffsets)
        {
            int minute = sizeof(int) + i * stride + offset;
            BinaryPrimitives.WriteInt16LittleEndian(guarded[minute..], 841);
            RejectDateTimeOffset<T[]>(guarded);
            RejectDateTimeOffset<List<T>>(guarded);
            T[] array = null;
            List<T> list = null;
            AssertRejectsDateTimeOffset(guarded, ref array);
            AssertRejectsDateTimeOffset(guarded, ref list);
            Assert.IsNull(array);
            Assert.IsNull(list);
            array = (T[])values.Clone();
            list = new List<T>(values);
            AssertRejectsDateTimeOffset(guarded, ref array);
            AssertRejectsDateTimeOffset(guarded, ref list);
            CollectionAssert.AreEqual(values, array);
            CollectionAssert.AreEqual(values, list);
            bytes.AsSpan(minute, sizeof(short)).CopyTo(guarded[minute..]);
        }
    }

    [NinoType]
    public struct OffsetRecord
    {
        public int Id;
        public DateTimeOffset Stamp;
    }

    /// <summary>The ticks between which the vector check, which looks at a value's top 16 bits, accepts every offset.</summary>
    private const long FirstVectorTicks = 1L << 48, LastVectorTicks = (0x2BCAL << 48) - 1;

    // The dates it leaves to the scalar read are valid; the others are not.
    private static readonly long[] TicksTheVectorsRefuse =
    {
        0, FirstVectorTicks - 1, LastVectorTicks + 1, DateTime.MaxValue.Ticks, DateTime.MaxValue.Ticks + 1, -1,
        long.MinValue, long.MaxValue,
    };

    private static void WriteOffset(Span<byte> field, long ticks, short minutes)
    {
        BinaryPrimitives.WriteInt64LittleEndian(field, ticks);
        BinaryPrimitives.WriteInt16LittleEndian(field[8..], minutes);
    }

    /// <summary>
    /// Entries are filled and checked in one pass, in the collection's own storage: invalid data anywhere leaves a
    /// new collection without items (a set is published before its fill, a dictionary after) and one the caller holds
    /// usable, empty or (a dictionary whose keys match is refilled value by value) with the values it had.
    /// </summary>
    [TestMethod]
    public void DateTimeOffsetEntriesRejectEveryPositionAndLeaveNoPartialCollection()
    {
        foreach (int count in new[] { 1, 5, 8, 9, 13, 32, 65 })
        {
            var map = new Dictionary<int, (int, DateTimeOffset)>();
            var set = new HashSet<DateTimeOffset>();
            for (int i = 0; i < count; i++)
            {
                map.Add(i, (~i, DateTimeOffset.UnixEpoch.AddTicks(i).ToOffset(TimeSpan.FromMinutes((i % 3 - 1) * 840))));
                set.Add(DateTimeOffset.UnixEpoch.AddTicks(i).ToOffset(TimeSpan.FromMinutes(i)));
            }

            CheckEntries<Dictionary<int, (int, DateTimeOffset)>, KeyValuePair<int, (int, DateTimeOffset)>>(map, count, 18, 8,
                refills: true);
            CheckEntries<HashSet<DateTimeOffset>, DateTimeOffset>(set, count, 10, 0, refills: false);
        }
    }

    private static void CheckEntries<TCollection, TItem>(TCollection values, int count, int stride, int offset, bool refills)
        where TCollection : class, ICollection<TItem>, new()
    {
        byte[] wire = NinoSerializer.Serialize(values), original = (byte[])wire.Clone();
        var items = new List<TItem>(values);
        Assert.AreEqual(sizeof(int) + count * stride, wire.Length);
        for (int i = 0; i < count; i++)
        {
            var field = wire.AsSpan(sizeof(int) + i * stride + offset, 10);
            byte[] valid = field.ToArray();
            foreach (var (ticks, minutes) in new (long, short)[]
                     {
                         (DateTime.UnixEpoch.Ticks, 841), (DateTime.UnixEpoch.Ticks, -841), (-1, 0), (0, -1),
                         (DateTime.MaxValue.Ticks, 1), (DateTime.MaxValue.Ticks + 1, 0), (long.MinValue, 0),
                     })
            {
                WriteOffset(field, ticks, minutes);
                TCollection fresh = null;
                AssertRejectsDateTimeOffset(wire, ref fresh);
                Assert.AreEqual(0, fresh?.Count ?? 0);
                foreach (var held in new[] { new TCollection(), NinoDeserializer.Deserialize<TCollection>(original) })
                {
                    var kept = refills && held.Count != 0 ? items : new List<TItem>();
                    var existing = held;
                    AssertRejectsDateTimeOffset(wire, ref existing);
                    Assert.AreSame(held, existing);
                    CollectionAssert.AreEqual(kept, new List<TItem>(existing));
                    NinoDeserializer.Deserialize(original, ref existing);
                    CollectionAssert.AreEqual(items, new List<TItem>(existing));
                }
            }
            valid.CopyTo(field);
        }
    }

    /// <summary>The first and last dates, which the vector check leaves to the scalar read, among others it takes.</summary>
    [TestMethod]
    public void DateTimeOffsetRunsKeepBothEndsOfTheCalendar()
    {
        long max = DateTime.MaxValue.Ticks;
        var ends = new (long Ticks, short Minutes)[]
        {
            (0, 0), (0, 840), (1, 840), (504_000_000_000, -840), (FirstVectorTicks - 1, -840), (FirstVectorTicks, -840),
            (LastVectorTicks, 840), (LastVectorTicks + 1, 840), (max - 504_000_000_000, 840), (max, -840), (max, 0),
        };
        const int count = 21;
        foreach (var (ticks, minutes) in ends)
            for (int at = 0; at < count; at++)
            {
                var values = new DateTimeOffset[count];
                var map = new Dictionary<int, (int, DateTimeOffset)>();
                for (int i = 0; i < count; i++)
                {
                    values[i] = i == at
                        ? new DateTimeOffset(ticks, TimeSpan.Zero).ToOffset(TimeSpan.FromMinutes(minutes))
                        : DateTimeOffset.UnixEpoch.AddTicks(i).ToOffset(TimeSpan.FromMinutes(-i));
                    map.Add(i, (i, values[i]));
                }

                var array = NinoDeserializer.Deserialize<DateTimeOffset[]>(NinoSerializer.Serialize(values));
                var tuples = NinoDeserializer.Deserialize<(int, DateTimeOffset)[]>(
                    NinoSerializer.Serialize(Array.ConvertAll(values, value => (1, value))));
                var entries = NinoDeserializer.Deserialize<Dictionary<int, (int, DateTimeOffset)>>(NinoSerializer.Serialize(map));
                for (int i = 0; i < count; i++)
                {
                    Assert.IsTrue(array[i].EqualsExact(values[i]));
                    Assert.IsTrue(tuples[i].Item2.EqualsExact(values[i]));
                    Assert.IsTrue(entries[i].Item2.EqualsExact(values[i]));
                }
            }
    }

    [TestMethod]
    public void FixedArrayEntryChecksThePayloadAndAppendsAfterAnExistingPrefix()
    {
        var array = new DateTimeOffset[32];
        for (int i = 0; i < array.Length; i++)
            array[i] = DateTimeOffset.UnixEpoch.AddTicks(i).ToOffset(TimeSpan.FromMinutes(i - 16));
        byte[] expected = NinoSerializer.Serialize(array);
        using var output = new NinoArrayBufferWriter(1);
        output.GetSpan(1)[0] = 0xA5;
        output.Advance(1);

#if NINO_CORE_NETSTANDARD
        NinoSerializer.Serialize(array, output);
        static DateTimeOffset[] Read(ReadOnlySpan<byte> bytes) => NinoDeserializer.Deserialize<DateTimeOffset[]>(bytes);
#else
        NinoDirect.SerializeArray<DateTimeOffset, DateTimeOffsetFormatter>(array, output);
        static DateTimeOffset[] Read(ReadOnlySpan<byte> bytes) =>
            NinoDirect.DeserializeArray<DateTimeOffset, DateTimeOffsetFormatter>(bytes);
#endif
        Assert.AreEqual((byte)0xA5, output.WrittenSpan[0]);
        CollectionAssert.AreEqual(expected, output.WrittenSpan[1..].ToArray());
        var decoded = Read(output.WrittenSpan[1..]);
        for (int i = 0; i < array.Length; i++)
            Assert.IsTrue(array[i].EqualsExact(decoded[i]));
        Assert.ThrowsExactly<NinoDataException>(() => Read(expected.AsSpan(0, expected.Length - 1)));
    }

    [TestMethod]
    public void CompositeWithSignedFieldsStillChecksBooleanBytes()
    {
        var values = new (bool, DateTimeOffset)[33];
        Array.Fill(values, (true, DateTimeOffset.UnixEpoch));
        var wire = NinoSerializer.Serialize(values);
        wire[sizeof(int) + 32 * 11] = 2;
        var existing = ((bool, DateTimeOffset)[])values.Clone();
        Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(wire, ref existing));
        CollectionAssert.AreEqual(values, existing);
    }

    [TestMethod]
    public void DateTimeOffsetRefillReadsTheOriginalBytesWhenItsInputOverlaps()
    {
        var values = new DateTimeOffset[33];
        for (int i = 0; i < values.Length; i++)
            values[i] = DateTimeOffset.UnixEpoch.AddTicks(i).ToOffset(TimeSpan.FromMinutes(i - 16));
        values[0] = DateTimeOffset.MinValue;
        values[^1] = DateTimeOffset.MaxValue;

        var existing = new DateTimeOffset[values.Length];
        var wire = NinoSerializer.Serialize(values);
        var alias = MemoryMarshal.AsBytes(existing.AsSpan())[..wire.Length];
        wire.CopyTo(alias);
        NinoDeserializer.Deserialize(alias, ref existing);
        for (int i = 0; i < values.Length; i++)
            Assert.IsTrue(values[i].EqualsExact(existing[i]));
    }

    private static void RejectDateTimeOffset<T>(ReadOnlySpan<byte> data)
    {
        try
        {
            _ = NinoDeserializer.Deserialize<T>(data);
            Assert.Fail("Accepted an out-of-range DateTimeOffset.");
        }
        catch (NinoDataException ex)
        {
            Assert.AreEqual(typeof(NinoDataException), ex.GetType());
        }
    }

    private static void AssertRejectsDateTimeOffset<T>(ReadOnlySpan<byte> data, ref T value)
    {
        try
        {
            NinoDeserializer.Deserialize(data, ref value);
            Assert.Fail("Accepted an out-of-range DateTimeOffset.");
        }
        catch (NinoDataException ex)
        {
            Assert.AreEqual(typeof(NinoDataException), ex.GetType());
        }
    }

    [TestMethod, DoNotParallelize]
    public void BooleanCopiesCheckEveryByteUpToTheGuardPage()
    {
        foreach (int count in new[] { 1, 4, 15, 16, 17, 31, 32, 33, 63, 64, 65, 127, 128, 129, 1000 })
        {
            var expected = new bool[count];
            for (int i = 0; i < count; i++)
                expected[i] = i % 3 == 0;
            byte[] encoded = NinoSerializer.Serialize(expected);
            var data = GuardedMemory.AtEnd(encoded);
            if (data.IsEmpty)
                Assert.Inconclusive("Guard pages are unavailable.");

            CollectionAssert.AreEqual(expected, NinoDeserializer.Deserialize<bool[]>(data));
            CollectionAssert.AreEqual(expected, NinoDeserializer.Deserialize<List<bool>>(data));
            var existing = new bool[count];
            var list = new List<bool> { true };
            for (int i = 0; i < count; i++)
            {
                int at = sizeof(int) + i;
                byte valid = data[at];
                data[at] = i % 2 == 0 ? (byte)2 : (byte)128;
                AssertRejectsBoolean(data, ref existing, existing);
                AssertRejectsBoolean(data, ref list, list);
                bool[] freshArray = null;
                List<bool> freshList = null;
                AssertRejectsBoolean(data, ref freshArray, null);
                AssertRejectsBoolean(data, ref freshList, null);
                data[at] = valid;
            }
            CollectionAssert.AreEqual(new bool[count], existing);
            CollectionAssert.AreEqual(new[] { true }, list);
        }
    }

#if !NINO_CORE_NETSTANDARD // This direct kernel test needs the .NET 8+ Nino.Core vector implementations.
    [TestMethod, DoNotParallelize]
    public void VectorPayloadRejectsFlagsPaddingAndAbsentBytesInEverySlot()
    {
        foreach (int offset in new[] { 1, 2, 4, 8, 16 })
        foreach (int count in new[] { 1, 2, 3, 4 })
        {
            int stride = offset + 16;
            var encoded = new byte[stride * count];
            var target = new byte[encoded.Length + 1];
            target[^1] = 0xA5;
            var guarded = GuardedMemory.AtEnd(encoded);
            if (guarded.IsEmpty)
                Assert.Inconclusive("Guard pages are unavailable.");

            Assert.IsTrue(NinoChecks.CopyVectorSlots(ref guarded[0], ref target[0], count, offset, strict: true));
            for (int i = 0; i < count; i++)
            {
                var slot = guarded.Slice(i * stride, stride);
                slot[0] = 0x80;
                Assert.IsFalse(NinoChecks.CopyVectorSlots(ref guarded[0], ref target[0], count, offset, strict: false));
                slot[0] = 0;
                for (int b = 1; b < stride; b++)
                {
                    slot[b] = 0x80;
                    Assert.IsFalse(NinoChecks.CopyVectorSlots(ref guarded[0], ref target[0], count, offset, strict: true));
                    Assert.IsTrue(NinoChecks.CopyVectorSlots(ref guarded[0], ref target[0], count, offset, strict: false));
                    slot[b] = 0;
                }
                slot[0] = 1;
                slot[^1] = 0xA5;
                Assert.IsTrue(NinoChecks.CopyVectorSlots(ref guarded[0], ref target[0], count, offset, strict: true));
                Assert.IsTrue(guarded.SequenceEqual(target.AsSpan(0, encoded.Length)));
            }
            Assert.AreEqual((byte)0xA5, target[^1]);
        }
    }

    private delegate bool ReadSignedLanes(ref byte source, ref byte target, int count);

    [TestMethod, DoNotParallelize]
    public void DateTimeOffsetFusedChecksCoverEveryLaneAtEachWidth()
    {
        foreach (int wordAt in new[] { 0, 8 })
        {
            var bytes = new NinoBlockBytes(new[] { wordAt, 0, 8, 8 - wordAt, 8, 2 }, 10, 16);
            var field = new NinoSignedField(wordAt, 8 - wordAt, 504_000_000_000L,
                (ulong)DateTime.MaxValue.Ticks - 1_008_000_000_000UL, 840);
            var plan = new NinoSignedLanePlan(bytes, new[] { field });
            CheckSignedLanes(plan.Move128<NinoSignedLanePlan.CheckedCopy>, 2, wordAt);
            CheckSignedLanes(plan.Move256<NinoSignedLanePlan.CheckedCopy>, 2, wordAt);
            CheckSignedLanes(plan.Move512<NinoSignedLanePlan.CheckedCopy>, 4, wordAt);
        }
    }

    private static void CheckSignedLanes(ReadSignedLanes read, int width, int wordAt)
    {
        foreach (int count in new[] { width, width + 1, 2 * width - 1, 2 * width, 2 * width + 1, 3 * width + 1 })
        {
            var bytes = new byte[10 * count];
            var target = new byte[16 * count + 1];
            target[^1] = 0xA5;
            for (int i = 0; i < count; i++)
            {
                BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(i * 10), DateTime.UnixEpoch.Ticks + i);
                BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(i * 10 + 8), (short)(i - 840));
            }
            var guarded = GuardedMemory.AtEnd(bytes);
            if (guarded.IsEmpty)
                Assert.Inconclusive("Guard pages are unavailable.");
            Assert.IsTrue(read(ref guarded[0], ref target[0], count));
            for (int i = 0; i < count; i++)
            {
                Assert.AreEqual(DateTime.UnixEpoch.Ticks + i,
                    BinaryPrimitives.ReadInt64LittleEndian(target.AsSpan(i * 16 + wordAt)));
                Assert.AreEqual(i - 840, BinaryPrimitives.ReadInt32LittleEndian(target.AsSpan(i * 16 + 8 - wordAt)));
                foreach (short minutes in new[] { short.MinValue, (short)-841, (short)841, short.MaxValue })
                {
                    BinaryPrimitives.WriteInt16LittleEndian(guarded[(i * 10 + 8)..], minutes);
                    Assert.IsFalse(read(ref guarded[0], ref target[0], count));
                }
                foreach (short minutes in new short[] { -840, 840 })
                {
                    BinaryPrimitives.WriteInt16LittleEndian(guarded[(i * 10 + 8)..], minutes);
                    Assert.IsTrue(read(ref guarded[0], ref target[0], count));
                    Assert.AreEqual(minutes, BinaryPrimitives.ReadInt32LittleEndian(target.AsSpan(i * 16 + 8 - wordAt)));
                }
                BinaryPrimitives.WriteInt16LittleEndian(guarded[(i * 10 + 8)..], (short)(i - 840));
                foreach (long ticks in TicksTheVectorsRefuse)
                {
                    BinaryPrimitives.WriteInt64LittleEndian(guarded[(i * 10)..], ticks);
                    Assert.IsFalse(read(ref guarded[0], ref target[0], count));
                }
                foreach (long ticks in new[] { FirstVectorTicks, LastVectorTicks })
                {
                    BinaryPrimitives.WriteInt64LittleEndian(guarded[(i * 10)..], ticks);
                    Assert.IsTrue(read(ref guarded[0], ref target[0], count));
                    Assert.AreEqual(ticks, BinaryPrimitives.ReadInt64LittleEndian(target.AsSpan(i * 16 + wordAt)));
                }
                BinaryPrimitives.WriteInt64LittleEndian(guarded[(i * 10)..], DateTime.UnixEpoch.Ticks + i);
            }
            Assert.AreEqual((byte)0xA5, target[^1]);
        }
    }

    /// <summary>
    /// The groups of values that hold an offset next to other fields, as each instruction set solves them: a process
    /// runs only its own, so the shuffles are done here, and the check, the widening and the loop are the library's.
    /// </summary>
    [TestMethod]
    public void MappedOffsetGroupsCheckEveryLaneAtEachWidth()
    {
        int solved =
            CheckMappedGroups<(int, DateTimeOffset),
                ValueTupleFormatter<int, DateTimeOffset, UnmanagedFormatter<int>, DateTimeOffsetFormatter>>(4) +
            CheckMappedGroups<(DateTimeOffset, DateTimeOffset),
                ValueTupleFormatter<DateTimeOffset, DateTimeOffset, DateTimeOffsetFormatter, DateTimeOffsetFormatter>>(0, 10) +
            CheckMappedGroups<CollectionFields.MapEntry<int, (int, DateTimeOffset)>,
                NinoMapEntryFormatter<int, (int, DateTimeOffset), UnmanagedFormatter<int>,
                    ValueTupleFormatter<int, DateTimeOffset, UnmanagedFormatter<int>, DateTimeOffsetFormatter>>>(8);
        // Vector shuffles or not, the solver has plans for these.
        Assert.IsTrue(solved >= 4, $"{solved} plans");
    }

    private static int CheckMappedGroups<T, TFormatter>(params int[] offsets)
        where T : struct
        where TFormatter : struct, INinoFormatter<T> =>
        CheckMappedGroups<T, TFormatter, Vector128<byte>, NinoVectors128>(offsets) +
        CheckMappedGroups<T, TFormatter, Vector256<byte>, NinoVectors256>(offsets);

    private static int CheckMappedGroups<T, TFormatter, TVector, TOps>(int[] offsets)
        where T : struct
        where TFormatter : struct, INinoFormatter<T>
        where TVector : struct
        where TOps : struct, INinoVectors<TVector>
    {
        var bytes = NinoBlockPlan<T, TFormatter>.Bytes;
        Assert.IsTrue(bytes.HoldsSigned(NinoBlockPlan<T, TFormatter>.Description.SignedFields));
        var plan = NinoLanes.Solve(Unsafe.SizeOf<TVector>(), bytes, writes: false, tables: false, partial: true);
        if (plan == null)
            return 0;

        int size = bytes.Size, memory = Unsafe.SizeOf<T>();
        var window = new SolvedWindow<T, TFormatter, TVector, TOps>(plan);
        foreach (int count in new[] { plan.Group, plan.Group + 1, 2 * plan.Group, 2 * plan.Group + 1, 5 * plan.Group + 1 })
        {
            int total = plan.Start + count + plan.End / size + 1;
            var wire = new byte[total * size];
            for (int i = 0; i < wire.Length; i++)
                wire[i] = (byte)(i * 37);
            for (int i = 0; i < total; i++)
            for (int k = 0; k < offsets.Length; k++)
                WriteOffset(wire.AsSpan(i * size + offsets[k]), DateTime.UnixEpoch.Ticks + i, (short)(i * 7 - 3 * k - 20));

            var expected = new T[total + 1];
            for (int i = plan.Start; i < plan.Start + count; i++)
                default(TFormatter).ReadBlock(ref expected[i], ref wire[i * size]);
            var read = new T[total + 1];
            Assert.IsTrue(Move(read));
            Assert.IsTrue(MemoryMarshal.AsBytes(expected.AsSpan()).SequenceEqual(MemoryMarshal.AsBytes(read.AsSpan())),
                $"{typeof(T)}, {Unsafe.SizeOf<TVector>()}-byte vectors, {count} values");

            for (int i = plan.Start; i < plan.Start + count; i++)
            foreach (int offset in offsets)
            {
                var field = wire.AsSpan(i * size + offset, 10);
                byte[] valid = field.ToArray();
                foreach (short minutes in new short[] { short.MinValue, -841, 841, short.MaxValue })
                {
                    BinaryPrimitives.WriteInt16LittleEndian(field[8..], minutes);
                    Assert.IsFalse(Move(read), $"{typeof(T)}, value {i} of {count}, {minutes} minutes");
                }
                foreach (long ticks in TicksTheVectorsRefuse)
                {
                    WriteOffset(field, ticks, 0);
                    Assert.IsFalse(Move(read), $"{typeof(T)}, value {i} of {count}, {ticks} ticks");
                }
                WriteOffset(field, FirstVectorTicks, -840);
                Assert.IsTrue(Move(read));
                WriteOffset(field, LastVectorTicks, 840);
                Assert.IsTrue(Move(read));
                valid.CopyTo(field);
            }

            bool Move(T[] target) => NinoSignedLanePlan.Move<SolvedWindow<T, TFormatter, TVector, TOps>, TVector, TOps>(
                window, ref wire[plan.Start * size], ref Unsafe.As<T, byte>(ref target[plan.Start]), count, plan.Group,
                size, memory);
        }

        return 1;
    }

    private readonly struct SolvedWindow<T, TFormatter, TVector, TOps> : NinoSignedLanePlan.IWindow<TVector>
        where TFormatter : struct, INinoFormatter<T>
        where TVector : struct
        where TOps : struct, INinoVectors<TVector>
    {
        private readonly NinoLanes _plan;
        private readonly byte[] _masks;

        public SolvedWindow(NinoLanes plan)
        {
            _plan = plan;
            _masks = Unsafe.SizeOf<TVector>() == 32
                ? MemoryMarshal.AsBytes(plan.Masks32().AsSpan()).ToArray()
                : MemoryMarshal.AsBytes(plan.Masks16().AsSpan()).ToArray();
        }

        public int Checked => _plan.Vectors;

        public NinoSignedLanePlan.Peaks<TVector> Limits
        {
            get
            {
                var checks = NinoBlockCollections.SignedChecks<T, TFormatter, TVector>.Masks;
                return new() { A = checks[0].Limit, B = checks[1].Limit, C = checks[2].Limit, D = checks[3].Limit };
            }
        }

        public NinoSignedLanePlan.Peaks<TVector> Read(ref byte source, ref byte target)
        {
            int width = Unsafe.SizeOf<TVector>();
            var biased = new TVector[4];
            Span<byte> lanes = stackalloc byte[width];
            for (int v = 0; v < _plan.Vectors; v++)
            {
                lanes.Clear();
                for (int load = 0; load < 2; load++)
                for (int i = 0; i < width; i++)
                {
                    int window = _plan.Windows[v * 4 + load * 2 + i / 16], index = _masks[(v * 2 + load) * width + i];
                    if (window != NinoLanes.None && index < 16)
                        lanes[i] |= Unsafe.Add(ref source, window + index);
                }
                biased[v] = NinoSignedLanePlan.Widen<NinoSignedLanePlan.CheckedCopy, TVector, TOps>(
                    MemoryMarshal.Read<TVector>(lanes),
                    NinoBlockCollections.SignedChecks<T, TFormatter, TVector>.Masks[v].Bias, ref target, (nuint)(v * width));
            }
            return new() { A = biased[0], B = biased[1], C = biased[2], D = biased[3] };
        }
    }

    [TestMethod, DoNotParallelize]
    public void BooleanVectorCopiesCheckEachWidthAndTail()
    {
        CheckBooleanCopies<Vector128<byte>, NinoVectors128>();
        CheckBooleanCopies<Vector256<byte>, NinoVectors256>();
        CheckBooleanCopies<Vector512<byte>, NinoVectors512>();
    }

    private static void CheckBooleanCopies<TVector, TOps>()
        where TVector : struct
        where TOps : struct, INinoVectors<TVector>
    {
        var mask = Vector128.Create(0xFEFE_FEFE_FEFE_FEFEUL);
        int width = Unsafe.SizeOf<TVector>();
        foreach (int count in new[] { width, width + 1, 2 * width - 1, 4 * width, 4 * width + 3 })
        {
            byte[] source = new byte[count];
            byte[] target = new byte[count + 1];
            target[count] = 0xA5;
            for (int i = 0; i < count; i++)
                source[i] = (byte)(i % 2);
            var data = GuardedMemory.AtEnd(source);
            if (data.IsEmpty)
                Assert.Inconclusive("Guard pages are unavailable.");

            Assert.IsTrue(NinoChecks.CopyFlags<TVector, TOps>(ref target[0], ref data[0], count, mask));
            Assert.IsTrue(target.AsSpan(0, count).SequenceEqual(source));
            for (int bad = 0; bad < count; bad++)
            {
                data[bad] = 0x80;
                Assert.IsFalse(NinoChecks.CopyFlags<TVector, TOps>(ref target[0], ref data[0], count, mask),
                    $"Width {width}, count {count}, byte {bad}");
                data[bad] = source[bad];
            }
            Assert.AreEqual((byte)0xA5, target[count]);
        }
    }
#endif

    private static void AssertRejectsBoolean<T>(ReadOnlySpan<byte> data, ref T value, T original)
    {
        try
        {
            NinoDeserializer.Deserialize(data, ref value);
            Assert.Fail("Accepted a Boolean byte other than zero or one.");
        }
        catch (NinoDataException error)
        {
            Assert.AreEqual(typeof(NinoDataException), error.GetType());
            Assert.AreSame(original, value);
        }
    }

    [TestMethod]
    public void ChecksFailExactlyOnInvalidFields()
    {
        var random = new Random(129);
        int vectored = 0, invalid = 0;
        for (int layout = 0; layout < 3000; layout++)
        {
            var (pairs, stride) = Layout(random);
            var checks = new NinoValueChecks(pairs);
            for (int run = 0; run < 6; run++)
            {
                int count = random.Next(4) switch
                {
                    0 => random.Next(1, 4),
                    1 => random.Next(1, 300),
                    _ => Math.Max(1, (64 * random.Next(1, 5) + random.Next(-2, 3)) / stride),
                };
                var data = new byte[count * stride];
                random.NextBytes(data);
                for (int i = 0; i < count; i++)
                    for (int f = 0; f < pairs.Length; f += 2)
                        WriteValid(random, data, i * stride + pairs[f], pairs[f + 1]);
                // Half the runs valid, the others with one to three fields made invalid (some by bytes that stay valid).
                if (run % 2 == 1)
                    for (int bad = random.Next(1, 4); bad > 0; bad--)
                    {
                        int f = 2 * random.Next(pairs.Length / 2);
                        WriteInvalid(random, data, random.Next(count) * stride + pairs[f], pairs[f + 1]);
                    }

                bool expected = true;
                for (int i = 0; i < count && expected; i++)
                    for (int f = 0; f < pairs.Length && expected; f += 2)
                        expected = IsValid(data, i * stride + pairs[f], pairs[f + 1]);
                bool passed = Passes(checks, ref data[0], count, stride);
                var end = GuardedMemory.AtEnd(data.AsSpan(0, (count - 1) * stride + End(pairs)));
                if (!end.IsEmpty && Passes(checks, ref end[0], count, stride) != passed)
                    Assert.Fail($"stride {stride}, count {count}: the run at a page's end checked otherwise");

                if (passed != expected)
                    Assert.Fail($"{(expected ? "rejected" : "accepted")}: stride {stride}, count {count}, fields " +
                                $"[{string.Join(", ", pairs)}], vector width {System.Numerics.Vector<byte>.Count}, " +
                                $"data {Convert.ToHexString(data)}");
                if (!expected)
                    invalid++;
            }

            // The plan of this stride, built when a run was a vector or more: its passes are null where it stays scalar.
            if (PlanField?.GetValue(checks) is { } plan &&
                plan.GetType().GetField("Passes")?.GetValue(plan) != null)
                vectored++;
        }

        Assert.IsTrue(invalid > 3000, $"{invalid} invalid runs");
#if !NINO_CORE_NETSTANDARD // The vector passes are in the .NET 8+ builds of Nino.Core only.
        if (System.Numerics.Vector.IsHardwareAccelerated)
            Assert.IsTrue(vectored > 300, $"{vectored} layouts took the vector passes");
#endif
    }

    /// <summary>
    /// A <see cref="NinoNullable{T}"/>, alone and inside a struct: a presence of 0 or 1 with zeros above it, an
    /// absent value all zeros, and the value's own checks only where it is present.
    /// </summary>
    [TestMethod]
    public void NinoNullablePresenceAndAbsentValueAreChecked()
    {
        void Check<T>(T[] values, bool valid, string what) where T : unmanaged
        {
            var checks = NinoLayout.ValueChecks(typeof(T), Unsafe.SizeOf<T>());
            Assert.IsNotNull(checks, what);
            var data = System.Runtime.InteropServices.MemoryMarshal.AsBytes(values.AsSpan());
            Assert.AreEqual(valid, Passes(checks, ref data[0], values.Length, Unsafe.SizeOf<T>()), what);
        }

        T[] With<T>(T[] values, int offset, byte value) where T : unmanaged
        {
            var copy = (T[])values.Clone();
            System.Runtime.InteropServices.MemoryMarshal.AsBytes(copy.AsSpan())[offset] = value;
            return copy;
        }

        foreach (int count in new[] { 1, 3, 40 })
        {
            var longs = new NinoNullable<long>[count];
            for (int i = 0; i < count; i++)
                longs[i] = i % 3 == 0 ? default : new NinoNullable<long>(-i - 1);
            int last = (count - 1) * 16;
            Check(longs, true, "long");
            Check(With(longs, last, 2), false, "a presence of 2");
            Check(With(longs, last + 5, 1), false, "a presence with a byte above its first");
            Check(With(longs, 8 + 3, 9), false, "a value without a presence");
            Check(With(With(longs, 0, 1), 8 + 3, 9), true, "the same value, present");

            // A decimal: its flags are checked where it is present, and its presence (a decimal too) never as one.
            var decimals = new NinoNullable<decimal>[count];
            for (int i = 0; i < count; i++)
                decimals[i] = i % 3 == 1 ? default : new NinoNullable<decimal>(i + 0.5m);
            Check(decimals, true, "decimal");
            Check(With(decimals, 16 + 2, 200), false, "a decimal's scale");
            Check(With(decimals, 15, 1), false, "the presence's last byte");

            var inside = new (int Id, NinoNullable<int> Count, bool Flag)[count];
            for (int i = 0; i < count; i++)
                inside[i] = (i, i % 2 == 0 ? default : new NinoNullable<int>(i), true);
            int at = (int)Unsafe.ByteOffset(ref Unsafe.As<(int, NinoNullable<int>, bool), byte>(ref inside[0]),
                ref Unsafe.As<NinoNullable<int>, byte>(ref inside[0].Count));
            Check(inside, true, "inside a struct");
            Check(With(inside, at + 4, 7), false, "inside a struct, a value without a presence");
        }
    }

    private static bool Passes(NinoValueChecks checks, ref byte first, int count, int stride)
    {
        try
        {
            checks.Check(ref first, count, stride, typeof(ValueCheckLayoutTests));
            return true;
        }
        catch (NinoDataException)
        {
            return false;
        }
    }

    /// <summary>Where the last field of a value ends.</summary>
    private static int End(int[] pairs)
    {
        int end = 0;
        for (int i = 0; i < pairs.Length; i += 2)
            end = Math.Max(end, pairs[i] + Size(pairs[i + 1]));
        return end;
    }

    /// <summary>
    /// (offset, kind) pairs and a stride: fields at their natural alignment in a struct as long as its largest
    /// alignment requires (most layouts, densely packed with bools so they share lanes), or packed at any offset.
    /// </summary>
    private static (int[] Pairs, int Stride) Layout(Random random)
    {
        bool packed = random.Next(5) == 0;
        int fields = random.Next(1, 9);
        var pairs = new List<int>();
        int end = 0, align = 1;
        for (int i = 0; i < fields; i++)
        {
            int kind = random.Next(3) == 0 ? NinoValueChecks.Bool : Kinds[random.Next(Kinds.Length)];
            int size = Size(kind);
            int fieldAlign = packed ? 1 : Math.Min(size, 8);
            // Sometimes a gap of unchecked bytes (an int, a byte, padding).
            int at = end + (random.Next(3) == 0 ? random.Next(0, 9) : 0);
            at = (at + fieldAlign - 1) / fieldAlign * fieldAlign;
            pairs.Add(at);
            pairs.Add(kind);
            end = at + size;
            align = Math.Max(align, fieldAlign);
        }

        int stride = end + (random.Next(4) == 0 ? random.Next(0, 9) : 0);
        stride = (stride + align - 1) / align * align;
        return (pairs.ToArray(), stride);
    }

    private static int Size(int kind) => kind switch
    {
        NinoValueChecks.Bool => 1,
        NinoValueChecks.DateOnly => 4,
        NinoValueChecks.Decimal => 16,
        _ => 8,
    };

    private static void WriteValid(Random random, byte[] data, int at, int kind)
    {
        switch (kind)
        {
            case NinoValueChecks.Bool:
                data[at] = (byte)random.Next(2);
                break;
            case NinoValueChecks.DateTime:
                ulong ticks = random.Next(3) == 0
                    ? (ulong)DateTime.MaxValue.Ticks - (ulong)random.Next(2)
                    : (ulong)random.NextInt64(DateTime.MaxValue.Ticks);
                Write(data, at, ticks | (ulong)random.Next(4) << 62);
                break;
            case NinoValueChecks.Decimal:
                // Flags: the sign and a scale up to 28; then any 96-bit integer.
                Write(data, at, (uint)random.Next(2) << 31 | (uint)(random.Next(3) == 0 ? 28 : random.Next(29)) << 16);
                break;
            case NinoValueChecks.DateOnly:
                Write(data, at, random.Next(3) == 0 ? (uint)DateOnly.MaxValue.DayNumber : (uint)random.Next(DateOnly.MaxValue.DayNumber));
                break;
            default:
                Write(data, at, random.Next(3) == 0 ? (ulong)TimeOnly.MaxValue.Ticks : (ulong)random.NextInt64(TimeOnly.MaxValue.Ticks));
                break;
        }
    }

    /// <summary>A value just past the bound, a bit set the type never has, or random bytes over the field.</summary>
    private static void WriteInvalid(Random random, byte[] data, int at, int kind)
    {
        switch (kind)
        {
            case NinoValueChecks.Bool:
                data[at] = (byte)random.Next(2, 256);
                break;
            case NinoValueChecks.DateTime:
                Write(data, at, random.Next(2) == 0
                    ? (ulong)DateTime.MaxValue.Ticks + 1 + (ulong)random.Next(1000) | (ulong)random.Next(4) << 62
                    : (ulong)random.NextInt64());
                break;
            case NinoValueChecks.Decimal:
                uint flags = random.Next(3) switch
                {
                    0 => (uint)random.Next(29, 256) << 16,
                    1 => ReadUInt(data, at) | 1u << random.Next(32),
                    _ => (uint)random.Next() << 1 | (uint)random.Next(2),
                };
                Write(data, at, flags);
                break;
            case NinoValueChecks.DateOnly:
                Write(data, at, random.Next(2) == 0
                    ? (uint)DateOnly.MaxValue.DayNumber + 1 + (uint)random.Next(1000)
                    : (uint)random.Next() | (uint)random.Next(2) << 31);
                break;
            default:
                Write(data, at, random.Next(2) == 0
                    ? (ulong)TimeOnly.MaxValue.Ticks + 1 + (ulong)random.Next(1000)
                    : (ulong)random.NextInt64() | (ulong)random.Next(2) << 63);
                break;
        }
    }

    /// <summary>Whether the type's own constructor takes the field's bytes (the oracle, independent of Nino's masks).</summary>
    private static bool IsValid(byte[] data, int at, int kind)
    {
        try
        {
            switch (kind)
            {
                case NinoValueChecks.Bool:
                    return data[at] <= 1;
                case NinoValueChecks.DateTime:
                    _ = new DateTime((long)(ReadULong(data, at) & 0x3FFF_FFFF_FFFF_FFFF));
                    return true;
                case NinoValueChecks.Decimal:
                    // Flags first in memory (as Nino's checks read them); decimal(int[]) takes lo, mid, hi, flags.
                    _ = new decimal(new[] { 0, 0, 0, (int)ReadUInt(data, at) });
                    return true;
                case NinoValueChecks.DateOnly:
                    uint day = ReadUInt(data, at);
                    if (day > int.MaxValue)
                        return false;
                    _ = DateOnly.FromDayNumber((int)day);
                    return true;
                default:
                    _ = new TimeOnly((long)ReadULong(data, at));
                    return true;
            }
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static uint ReadUInt(byte[] data, int at) => Unsafe.ReadUnaligned<uint>(ref data[at]);
    private static ulong ReadULong(byte[] data, int at) => Unsafe.ReadUnaligned<ulong>(ref data[at]);
    private static void Write(byte[] data, int at, uint value) => Unsafe.WriteUnaligned(ref data[at], value);
    private static void Write(byte[] data, int at, ulong value) => Unsafe.WriteUnaligned(ref data[at], value);
}
#endif
