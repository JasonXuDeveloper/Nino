#if !NINO_BENCH_V3
using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Linq;
using Nino.Core;
using MemoryPack;

#nullable disable
namespace Nino.Benchmark;

// .NET-only coverage. Size suffixes keep the 32-element cases together in the report shards.
[BenchClass(Buffer = "1 << 20", Order = "case")]
[NinoJob]
[BenchCase("ByteArray1000", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("ByteArray100000", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("BoolArray32", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("BoolArray1000", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("LongArray32", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("LongArray1000", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("FloatArray32", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("FloatArray1000", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("GuidArray32", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("GuidArray1000", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("DateTimeArray32", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("DateTimeArray1000", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("DateTimeOffsetArray32", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("DateTimeOffsetArray1000", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("TimeSpanArray32", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("TimeSpanArray1000", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("DecimalArray32", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("DecimalArray1000", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("DateOnlyArray32", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("DateOnlyArray1000", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("IntEnumArray32", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("IntEnumArray1000", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("ByteEnumArray32", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("ByteEnumArray1000", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("IntList32", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("IntList1000", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("GuidList32", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("GuidList1000", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
public partial class CoverageValuesTest
{
    private static readonly byte[] ByteArray1000 = ArrayOf(1000, i => (byte)(i % 251));
    private static readonly byte[] ByteArray100000 = ArrayOf(100000, i => (byte)(i % 251));
    private static readonly bool[] BoolArray32 = ArrayOf(32, i => i % 3 == 0);
    private static readonly bool[] BoolArray1000 = ArrayOf(1000, i => i % 3 == 0);
    private static readonly long[] LongArray32 = ArrayOf(32, i => i * 10000000001L);
    private static readonly long[] LongArray1000 = ArrayOf(1000, i => i * 10000000001L);
    private static readonly float[] FloatArray32 = ArrayOf(32, i => i * 0.25f - 16);
    private static readonly float[] FloatArray1000 = ArrayOf(1000, i => i * 0.25f - 16);
    private static readonly Guid[] GuidArray32 = ArrayOf(32, i => CoverageData.KeyOf(i));
    private static readonly Guid[] GuidArray1000 = ArrayOf(1000, i => CoverageData.KeyOf(i));
    private static readonly DateTime[] DateTimeArray32 = ArrayOf(32, i => CoverageData.Date(i));
    private static readonly DateTime[] DateTimeArray1000 = ArrayOf(1000, i => CoverageData.Date(i));
    private static readonly DateTimeOffset[] DateTimeOffsetArray32 = ArrayOf(32, i => CoverageData.Offset(i));
    private static readonly DateTimeOffset[] DateTimeOffsetArray1000 = ArrayOf(1000, i => CoverageData.Offset(i));
    private static readonly TimeSpan[] TimeSpanArray32 = ArrayOf(32, i => TimeSpan.FromTicks(i * -301L));
    private static readonly TimeSpan[] TimeSpanArray1000 = ArrayOf(1000, i => TimeSpan.FromTicks(i * -301L));
    private static readonly decimal[] DecimalArray32 = ArrayOf(32, i => i / 100m);
    private static readonly decimal[] DecimalArray1000 = ArrayOf(1000, i => i / 100m);
    private static readonly DateOnly[] DateOnlyArray32 = ArrayOf(32, i => DateOnly.FromDayNumber(738885 + i));
    private static readonly DateOnly[] DateOnlyArray1000 = ArrayOf(1000, i => DateOnly.FromDayNumber(738885 + i));
    private static readonly CoverageIntEnum[] IntEnumArray32 = ArrayOf(32, i => (CoverageIntEnum)(i % 3));
    private static readonly CoverageIntEnum[] IntEnumArray1000 = ArrayOf(1000, i => (CoverageIntEnum)(i % 3));
    private static readonly CoverageByteEnum[] ByteEnumArray32 = ArrayOf(32, i => (CoverageByteEnum)(i % 3));
    private static readonly CoverageByteEnum[] ByteEnumArray1000 = ArrayOf(1000, i => (CoverageByteEnum)(i % 3));
    private static readonly List<int> IntList32 = ArrayOf(32, i => i * 11).ToList();
    private static readonly List<int> IntList1000 = ArrayOf(1000, i => i * 11).ToList();
    private static readonly List<Guid> GuidList32 = ArrayOf(32, i => CoverageData.KeyOf(i)).ToList();
    private static readonly List<Guid> GuidList1000 = ArrayOf(1000, i => CoverageData.KeyOf(i)).ToList();

    private static T[] ArrayOf<T>(int count, Func<int, T> make) => Enumerable.Range(0, count).Select(make).ToArray();
}

[BenchClass(Buffer = "1 << 20", Order = "case")]
[NinoJob]
[BenchCase("StringClassMap32", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("GuidClassMap32", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("EnumIntMap32", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("StringIntListMap32", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("LongStringMap32", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("ReadOnlyStringIntMap32", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false, Without = "MemoryPack")]
[BenchCase("FrozenStringIntMap32", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("StringClassMap1000", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("GuidClassMap1000", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("EnumIntMap1000", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("StringIntListMap1000", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("LongStringMap1000", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("ReadOnlyStringIntMap1000", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false, Without = "MemoryPack")]
[BenchCase("FrozenStringIntMap1000", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
public partial class CoverageMapsTest
{
    private static readonly Dictionary<string, CoverageItem> StringClassMap32 = Enumerable.Range(0, 32).ToDictionary(i => "key-" + i, i => CoverageData.Item(i));
    private static readonly Dictionary<Guid, CoverageItem> GuidClassMap32 = Enumerable.Range(0, 32).ToDictionary(i => CoverageData.KeyOf(i), i => CoverageData.Item(i));
    private static readonly Dictionary<CoverageIntEnum, int> EnumIntMap32 = Enumerable.Range(0, 32).ToDictionary(i => (CoverageIntEnum)(i * 3), i => -i);
    private static readonly Dictionary<string, List<int>> StringIntListMap32 = Enumerable.Range(0, 32).ToDictionary(i => "key-" + i, i => new List<int> { i, -i, i + 1 });
    private static readonly Dictionary<long, string> LongStringMap32 = Enumerable.Range(0, 32).ToDictionary(i => i * 10000000001L, i => "value-" + i);
    private static readonly ReadOnlyDictionary<string, int> ReadOnlyStringIntMap32 = new(Enumerable.Range(0, 32).ToDictionary(i => "key-" + i, i => i));
    private static readonly FrozenDictionary<string, int> FrozenStringIntMap32 = Enumerable.Range(0, 32).ToFrozenDictionary(i => "key-" + i, i => i);
    private static readonly Dictionary<string, CoverageItem> StringClassMap1000 = Enumerable.Range(0, 1000).ToDictionary(i => "key-" + i, i => CoverageData.Item(i));
    private static readonly Dictionary<Guid, CoverageItem> GuidClassMap1000 = Enumerable.Range(0, 1000).ToDictionary(i => CoverageData.KeyOf(i), i => CoverageData.Item(i));
    private static readonly Dictionary<CoverageIntEnum, int> EnumIntMap1000 = Enumerable.Range(0, 1000).ToDictionary(i => (CoverageIntEnum)(i * 3), i => -i);
    private static readonly Dictionary<string, List<int>> StringIntListMap1000 = Enumerable.Range(0, 1000).ToDictionary(i => "key-" + i, i => new List<int> { i, -i, i + 1 });
    private static readonly Dictionary<long, string> LongStringMap1000 = Enumerable.Range(0, 1000).ToDictionary(i => i * 10000000001L, i => "value-" + i);
    private static readonly ReadOnlyDictionary<string, int> ReadOnlyStringIntMap1000 = new(Enumerable.Range(0, 1000).ToDictionary(i => "key-" + i, i => i));
    private static readonly FrozenDictionary<string, int> FrozenStringIntMap1000 = Enumerable.Range(0, 1000).ToFrozenDictionary(i => "key-" + i, i => i);
}

[BenchClass(Buffer = "1 << 20", Order = "case")]
[NinoJob]
[BenchCase("StringClassList32", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("IntStack32", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("FrozenStringSet32", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("ImmutableIntArray32", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("ImmutableIntList32", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("ObservableStrings32", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("IntMatrix32", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("ReferenceTupleArray32", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("StringValueTupleArray32", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("IntStringPairArray32", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("StringClassList1000", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("IntStack1000", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("FrozenStringSet1000", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("ImmutableIntArray1000", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("ImmutableIntList1000", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("ObservableStrings1000", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("IntMatrix1000", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("ReferenceTupleArray1000", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("ReferenceTupleDictionary", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("StringValueTupleArray1000", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("IntStringPairArray1000", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
public partial class CoverageCollectionsTest
{
    private static readonly List<CoverageItem> StringClassList32 = ArrayOf(32, CoverageData.Item).ToList();
    private static readonly Stack<int> IntStack32 = new(Enumerable.Range(0, 32));
    private static readonly FrozenSet<string> FrozenStringSet32 = ArrayOf(32, i => "item-" + i).ToFrozenSet();
    private static readonly ImmutableArray<int> ImmutableIntArray32 = ImmutableArray.CreateRange(Enumerable.Range(0, 32));
    private static readonly ImmutableList<int> ImmutableIntList32 = ImmutableList.CreateRange(Enumerable.Range(0, 32));
    private static readonly ObservableCollection<string> ObservableStrings32 = new(ArrayOf(32, i => "item-" + i));
    private static readonly int[,] IntMatrix32 = Matrix(32);
    private static readonly Tuple<int, string, Guid>[] ReferenceTupleArray32 = ArrayOf(32, i => Tuple.Create(i, "item-" + i, CoverageData.KeyOf(i)));
    private static readonly (int, string)[] StringValueTupleArray32 = ArrayOf(32, i => (i, "item-" + i));
    private static readonly KeyValuePair<int, string>[] IntStringPairArray32 = ArrayOf(32, i => new KeyValuePair<int, string>(i, "item-" + i));
    private static readonly List<CoverageItem> StringClassList1000 = ArrayOf(1000, CoverageData.Item).ToList();
    private static readonly Stack<int> IntStack1000 = new(Enumerable.Range(0, 1000));
    private static readonly FrozenSet<string> FrozenStringSet1000 = ArrayOf(1000, i => "item-" + i).ToFrozenSet();
    private static readonly ImmutableArray<int> ImmutableIntArray1000 = ImmutableArray.CreateRange(Enumerable.Range(0, 1000));
    private static readonly ImmutableList<int> ImmutableIntList1000 = ImmutableList.CreateRange(Enumerable.Range(0, 1000));
    private static readonly ObservableCollection<string> ObservableStrings1000 = new(ArrayOf(1000, i => "item-" + i));
    private static readonly int[,] IntMatrix1000 = Matrix(1000);
    private static readonly Tuple<int, string, Guid>[] ReferenceTupleArray1000 = ArrayOf(1000, i => Tuple.Create(i, "item-" + i, CoverageData.KeyOf(i)));
    private static readonly Dictionary<int, Tuple<int, string>> ReferenceTupleDictionary =
        Enumerable.Range(0, 1000).ToDictionary(i => i, i => Tuple.Create(i, "item-" + i));
    private static readonly (int, string)[] StringValueTupleArray1000 = ArrayOf(1000, i => (i, "item-" + i));
    private static readonly KeyValuePair<int, string>[] IntStringPairArray1000 = ArrayOf(1000, i => new KeyValuePair<int, string>(i, "item-" + i));

    private static T[] ArrayOf<T>(int count, Func<int, T> make) => Enumerable.Range(0, count).Select(make).ToArray();

    private static int[,] Matrix(int count)
    {
        var values = new int[count / 8, 8];
        for (int i = 0; i < count; i++)
            values[i / 8, i % 8] = i;
        return values;
    }
}

[BenchClass(Buffer = "1 << 20", Order = "case")]
[NinoJob]
[BenchCase("ScalarInt", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("ShortString", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("ScalarGuid", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("ScalarDateTime", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("SingleTuple", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("SinglePair", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("SingleReferenceTuple", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("EmptyIntArray", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("EmptyIntList", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("EmptyStringIntDictionary", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("NullClass", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false, ReadsNull = true)]
public partial class CoverageTopLevelTest
{
    private static readonly int ScalarInt = 123456;
    private static readonly string ShortString = "short text";
    private static readonly Guid ScalarGuid = CoverageData.KeyOf(7);
    private static readonly DateTime ScalarDateTime = CoverageData.Date(7);
    private static readonly (int, string, Guid) SingleTuple = (123456, "short text", CoverageData.KeyOf(7));
    private static readonly KeyValuePair<int, string> SinglePair = new(123456, "short text");
    private static readonly Tuple<int, string, Guid> SingleReferenceTuple = Tuple.Create(123456, "short text", CoverageData.KeyOf(7));
    private static readonly int[] EmptyIntArray = Array.Empty<int>();
    private static readonly List<int> EmptyIntList = new();
    private static readonly Dictionary<string, int> EmptyStringIntDictionary = new();
    private static readonly CoverageItem NullClass = null;
}

[BenchClass(Buffer = "1 << 20", Order = "case")]
[NinoJob]
[BenchCase("Primitives", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("PrimitivesArray32", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("PrimitivesArray1000", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("Mixed", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("MixedArray32", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("MixedArray1000", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("Record", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("RecordArray32", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("RecordArray1000", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("TextStruct", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("TextStructArray32", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("TextStructArray1000", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("Bcl", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("BclArray32", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("BclArray1000", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("NullableBcl", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("NullableBclArray32", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("NullableBclArray1000", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
public partial class CoverageModelsTest
{
    private static readonly CoveragePrimitives Primitives = CoverageData.Primitives(7);
    private static readonly CoveragePrimitives[] PrimitivesArray32 = ArrayOf(32, i => CoverageData.Primitives(i));
    private static readonly CoveragePrimitives[] PrimitivesArray1000 = ArrayOf(1000, i => CoverageData.Primitives(i));
    private static readonly CoverageMixed Mixed = CoverageData.Mixed(7);
    private static readonly CoverageMixed[] MixedArray32 = ArrayOf(32, i => CoverageData.Mixed(i));
    private static readonly CoverageMixed[] MixedArray1000 = ArrayOf(1000, i => CoverageData.Mixed(i));
    private static readonly CoverageRecord Record = new CoverageRecord(7, "name-7");
    private static readonly CoverageRecord[] RecordArray32 = ArrayOf(32, i => new CoverageRecord(i, "name-" + i));
    private static readonly CoverageRecord[] RecordArray1000 = ArrayOf(1000, i => new CoverageRecord(i, "name-" + i));
    private static readonly CoverageTextStruct TextStruct = CoverageData.TextStruct(7);
    private static readonly CoverageTextStruct[] TextStructArray32 = ArrayOf(32, i => CoverageData.TextStruct(i));
    private static readonly CoverageTextStruct[] TextStructArray1000 = ArrayOf(1000, i => CoverageData.TextStruct(i));
    private static readonly CoverageBcl Bcl = CoverageData.Bcl(7);
    private static readonly CoverageBcl[] BclArray32 = ArrayOf(32, i => CoverageData.Bcl(i));
    private static readonly CoverageBcl[] BclArray1000 = ArrayOf(1000, i => CoverageData.Bcl(i));
    private static readonly CoverageNullableBcl NullableBcl = CoverageData.NullableBcl(7);
    private static readonly CoverageNullableBcl[] NullableBclArray32 = ArrayOf(32, i => CoverageData.NullableBcl(i));
    private static readonly CoverageNullableBcl[] NullableBclArray1000 = ArrayOf(1000, i => CoverageData.NullableBcl(i));

    private static T[] ArrayOf<T>(int count, Func<int, T> make) => Enumerable.Range(0, count).Select(make).ToArray();
}

// Nino canonicalizes both forms. The default row gives every library T?[].
// The canonical rows compare against MemoryPack SafeNullable<T>; LuminPack rc.3 has no such public wrapper.
[BenchClass(Buffer = "1 << 20", Order = "case")]
[NinoJob]
[BenchCase("LibraryDefaultNullableInt32", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("CanonicalNullableInt32", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false, Value = "LibraryDefaultNullableInt32", MemoryPackValue = "SafeInt32", Without = "LuminPack")]
[BenchCase("CanonicalNinoNullableInt32", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false, MemoryPackValue = "SafeInt32", Without = "LuminPack")]
[BenchCase("LibraryDefaultNullableInt1000", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("CanonicalNullableInt1000", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false, Value = "LibraryDefaultNullableInt1000", MemoryPackValue = "SafeInt1000", Without = "LuminPack")]
[BenchCase("CanonicalNinoNullableInt1000", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false, MemoryPackValue = "SafeInt1000", Without = "LuminPack")]
[BenchCase("LibraryDefaultNullableLong32", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("CanonicalNullableLong32", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false, Value = "LibraryDefaultNullableLong32", MemoryPackValue = "SafeLong32", Without = "LuminPack")]
[BenchCase("CanonicalNinoNullableLong32", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false, MemoryPackValue = "SafeLong32", Without = "LuminPack")]
[BenchCase("LibraryDefaultNullableLong1000", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("CanonicalNullableLong1000", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false, Value = "LibraryDefaultNullableLong1000", MemoryPackValue = "SafeLong1000", Without = "LuminPack")]
[BenchCase("CanonicalNinoNullableLong1000", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false, MemoryPackValue = "SafeLong1000", Without = "LuminPack")]
[BenchCase("LibraryDefaultNullableDouble32", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("CanonicalNullableDouble32", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false, Value = "LibraryDefaultNullableDouble32", MemoryPackValue = "SafeDouble32", Without = "LuminPack")]
[BenchCase("CanonicalNinoNullableDouble32", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false, MemoryPackValue = "SafeDouble32", Without = "LuminPack")]
[BenchCase("LibraryDefaultNullableDouble1000", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("CanonicalNullableDouble1000", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false, Value = "LibraryDefaultNullableDouble1000", MemoryPackValue = "SafeDouble1000", Without = "LuminPack")]
[BenchCase("CanonicalNinoNullableDouble1000", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false, MemoryPackValue = "SafeDouble1000", Without = "LuminPack")]
[BenchCase("LibraryDefaultNullableGuid32", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("CanonicalNullableGuid32", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false, Value = "LibraryDefaultNullableGuid32", MemoryPackValue = "SafeGuid32", Without = "LuminPack")]
[BenchCase("CanonicalNinoNullableGuid32", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false, MemoryPackValue = "SafeGuid32", Without = "LuminPack")]
[BenchCase("LibraryDefaultNullableGuid1000", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("CanonicalNullableGuid1000", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false, Value = "LibraryDefaultNullableGuid1000", MemoryPackValue = "SafeGuid1000", Without = "LuminPack")]
[BenchCase("CanonicalNinoNullableGuid1000", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false, MemoryPackValue = "SafeGuid1000", Without = "LuminPack")]
[BenchCase("LibraryDefaultNullableDateTime32", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("CanonicalNullableDateTime32", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false, Value = "LibraryDefaultNullableDateTime32", MemoryPackValue = "SafeDateTime32", Without = "LuminPack")]
[BenchCase("CanonicalNinoNullableDateTime32", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false, MemoryPackValue = "SafeDateTime32", Without = "LuminPack")]
[BenchCase("LibraryDefaultNullableDateTime1000", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("CanonicalNullableDateTime1000", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false, Value = "LibraryDefaultNullableDateTime1000", MemoryPackValue = "SafeDateTime1000", Without = "LuminPack")]
[BenchCase("CanonicalNinoNullableDateTime1000", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false, MemoryPackValue = "SafeDateTime1000", Without = "LuminPack")]
[BenchCase("LibraryDefaultNullableDecimal32", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("CanonicalNullableDecimal32", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false, Value = "LibraryDefaultNullableDecimal32", MemoryPackValue = "SafeDecimal32", Without = "LuminPack")]
[BenchCase("CanonicalNinoNullableDecimal32", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false, MemoryPackValue = "SafeDecimal32", Without = "LuminPack")]
[BenchCase("LibraryDefaultNullableDecimal1000", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("CanonicalNullableDecimal1000", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false, Value = "LibraryDefaultNullableDecimal1000", MemoryPackValue = "SafeDecimal1000", Without = "LuminPack")]
[BenchCase("CanonicalNinoNullableDecimal1000", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false, MemoryPackValue = "SafeDecimal1000", Without = "LuminPack")]
[BenchCase("LibraryDefaultNullableTwelveBytes32", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("CanonicalNullableTwelveBytes32", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false, Value = "LibraryDefaultNullableTwelveBytes32", MemoryPackValue = "SafeTwelveBytes32", Without = "LuminPack")]
[BenchCase("CanonicalNinoNullableTwelveBytes32", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false, MemoryPackValue = "SafeTwelveBytes32", Without = "LuminPack")]
[BenchCase("LibraryDefaultNullableTwelveBytes1000", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("CanonicalNullableTwelveBytes1000", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false, Value = "LibraryDefaultNullableTwelveBytes1000", MemoryPackValue = "SafeTwelveBytes1000", Without = "LuminPack")]
[BenchCase("CanonicalNinoNullableTwelveBytes1000", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false, MemoryPackValue = "SafeTwelveBytes1000", Without = "LuminPack")]
public partial class CoverageNullablesTest
{
    private static readonly int?[] LibraryDefaultNullableInt32 = ArrayOf(32, i => CoverageData.Maybe(i, i * 13));
    private static readonly NinoNullable<int>[] CanonicalNinoNullableInt32 = Array.ConvertAll(LibraryDefaultNullableInt32, static item => (NinoNullable<int>)item);
    private static readonly int?[] LibraryDefaultNullableInt1000 = ArrayOf(1000, i => CoverageData.Maybe(i, i * 13));
    private static readonly NinoNullable<int>[] CanonicalNinoNullableInt1000 = Array.ConvertAll(LibraryDefaultNullableInt1000, static item => (NinoNullable<int>)item);
    private static readonly long?[] LibraryDefaultNullableLong32 = ArrayOf(32, i => CoverageData.Maybe(i, i * 10000000001L));
    private static readonly NinoNullable<long>[] CanonicalNinoNullableLong32 = Array.ConvertAll(LibraryDefaultNullableLong32, static item => (NinoNullable<long>)item);
    private static readonly long?[] LibraryDefaultNullableLong1000 = ArrayOf(1000, i => CoverageData.Maybe(i, i * 10000000001L));
    private static readonly NinoNullable<long>[] CanonicalNinoNullableLong1000 = Array.ConvertAll(LibraryDefaultNullableLong1000, static item => (NinoNullable<long>)item);
    private static readonly double?[] LibraryDefaultNullableDouble32 = ArrayOf(32, i => CoverageData.Maybe(i, i * 0.125));
    private static readonly NinoNullable<double>[] CanonicalNinoNullableDouble32 = Array.ConvertAll(LibraryDefaultNullableDouble32, static item => (NinoNullable<double>)item);
    private static readonly double?[] LibraryDefaultNullableDouble1000 = ArrayOf(1000, i => CoverageData.Maybe(i, i * 0.125));
    private static readonly NinoNullable<double>[] CanonicalNinoNullableDouble1000 = Array.ConvertAll(LibraryDefaultNullableDouble1000, static item => (NinoNullable<double>)item);
    private static readonly Guid?[] LibraryDefaultNullableGuid32 = ArrayOf(32, i => CoverageData.Maybe(i, CoverageData.KeyOf(i)));
    private static readonly NinoNullable<Guid>[] CanonicalNinoNullableGuid32 = Array.ConvertAll(LibraryDefaultNullableGuid32, static item => (NinoNullable<Guid>)item);
    private static readonly Guid?[] LibraryDefaultNullableGuid1000 = ArrayOf(1000, i => CoverageData.Maybe(i, CoverageData.KeyOf(i)));
    private static readonly NinoNullable<Guid>[] CanonicalNinoNullableGuid1000 = Array.ConvertAll(LibraryDefaultNullableGuid1000, static item => (NinoNullable<Guid>)item);
    private static readonly DateTime?[] LibraryDefaultNullableDateTime32 = ArrayOf(32, i => CoverageData.Maybe(i, CoverageData.Date(i)));
    private static readonly NinoNullable<DateTime>[] CanonicalNinoNullableDateTime32 = Array.ConvertAll(LibraryDefaultNullableDateTime32, static item => (NinoNullable<DateTime>)item);
    private static readonly DateTime?[] LibraryDefaultNullableDateTime1000 = ArrayOf(1000, i => CoverageData.Maybe(i, CoverageData.Date(i)));
    private static readonly NinoNullable<DateTime>[] CanonicalNinoNullableDateTime1000 = Array.ConvertAll(LibraryDefaultNullableDateTime1000, static item => (NinoNullable<DateTime>)item);
    private static readonly decimal?[] LibraryDefaultNullableDecimal32 = ArrayOf(32, i => CoverageData.Maybe(i, i / 100m));
    private static readonly NinoNullable<decimal>[] CanonicalNinoNullableDecimal32 = Array.ConvertAll(LibraryDefaultNullableDecimal32, static item => (NinoNullable<decimal>)item);
    private static readonly decimal?[] LibraryDefaultNullableDecimal1000 = ArrayOf(1000, i => CoverageData.Maybe(i, i / 100m));
    private static readonly NinoNullable<decimal>[] CanonicalNinoNullableDecimal1000 = Array.ConvertAll(LibraryDefaultNullableDecimal1000, static item => (NinoNullable<decimal>)item);
    private static readonly CoverageTwelveBytes?[] LibraryDefaultNullableTwelveBytes32 = ArrayOf(32, i => CoverageData.Maybe(i, new CoverageTwelveBytes { X = i, Y = -i, Z = i + 1 }));
    private static readonly NinoNullable<CoverageTwelveBytes>[] CanonicalNinoNullableTwelveBytes32 = Array.ConvertAll(LibraryDefaultNullableTwelveBytes32, static item => (NinoNullable<CoverageTwelveBytes>)item);
    private static readonly CoverageTwelveBytes?[] LibraryDefaultNullableTwelveBytes1000 = ArrayOf(1000, i => CoverageData.Maybe(i, new CoverageTwelveBytes { X = i, Y = -i, Z = i + 1 }));
    private static readonly NinoNullable<CoverageTwelveBytes>[] CanonicalNinoNullableTwelveBytes1000 = Array.ConvertAll(LibraryDefaultNullableTwelveBytes1000, static item => (NinoNullable<CoverageTwelveBytes>)item);
    private static readonly SafeNullable<int>[] SafeInt32 = SafeNullables.From(LibraryDefaultNullableInt32);
    private static readonly SafeNullable<int>[] SafeInt1000 = SafeNullables.From(LibraryDefaultNullableInt1000);
    private static readonly SafeNullable<long>[] SafeLong32 = SafeNullables.From(LibraryDefaultNullableLong32);
    private static readonly SafeNullable<long>[] SafeLong1000 = SafeNullables.From(LibraryDefaultNullableLong1000);
    private static readonly SafeNullable<double>[] SafeDouble32 = SafeNullables.From(LibraryDefaultNullableDouble32);
    private static readonly SafeNullable<double>[] SafeDouble1000 = SafeNullables.From(LibraryDefaultNullableDouble1000);
    private static readonly SafeNullable<Guid>[] SafeGuid32 = SafeNullables.From(LibraryDefaultNullableGuid32);
    private static readonly SafeNullable<Guid>[] SafeGuid1000 = SafeNullables.From(LibraryDefaultNullableGuid1000);
    private static readonly SafeNullable<DateTime>[] SafeDateTime32 = SafeNullables.From(LibraryDefaultNullableDateTime32);
    private static readonly SafeNullable<DateTime>[] SafeDateTime1000 = SafeNullables.From(LibraryDefaultNullableDateTime1000);
    private static readonly SafeNullable<decimal>[] SafeDecimal32 = SafeNullables.From(LibraryDefaultNullableDecimal32);
    private static readonly SafeNullable<decimal>[] SafeDecimal1000 = SafeNullables.From(LibraryDefaultNullableDecimal1000);
    private static readonly SafeNullable<CoverageTwelveBytes>[] SafeTwelveBytes32 = SafeNullables.From(LibraryDefaultNullableTwelveBytes32);
    private static readonly SafeNullable<CoverageTwelveBytes>[] SafeTwelveBytes1000 = SafeNullables.From(LibraryDefaultNullableTwelveBytes1000);

    private static T[] ArrayOf<T>(int count, Func<int, T> make) => Enumerable.Range(0, count).Select(make).ToArray();
}

#endif
