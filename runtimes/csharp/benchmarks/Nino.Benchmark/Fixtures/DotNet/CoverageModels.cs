#if !NINO_BENCH_V3
using System;
using System.Collections.Generic;
using LuminPack.Attribute;
using MemoryPack;
using Nino.Core;

#nullable disable
namespace Nino.Benchmark
{
    public enum CoverageIntEnum { Unset, Open, Closed }
    public enum CoverageByteEnum : byte { Unset, Open, Closed }

    [NinoType, MemoryPackable, LuminPackable]
    public sealed partial class CoveragePrimitives
    {
        public bool Flag;
        public byte Byte;
        public sbyte SignedByte;
        public char Letter;
        public short Short;
        public ushort UnsignedShort;
        public int Int;
        public uint UnsignedInt;
        public long Long;
        public ulong UnsignedLong;
        public float Single;
        public double Double;
        public decimal Decimal;
        public string Text;
        public nint NativeInt;
        public nuint NativeUInt;
    }

    [NinoType, MemoryPackable, LuminPackable]
    public sealed partial class CoverageBcl
    {
        public CoverageIntEnum State;
        public DateTime Time;
        public Guid Key;
        public TimeSpan Elapsed;
        public decimal Amount;
    }

    [NinoType, MemoryPackable, LuminPackable]
    public sealed partial class CoverageNullableBcl
    {
        public CoverageIntEnum? State;
        public DateTime? Time;
        public Guid? Key;
        public TimeSpan? Elapsed;
        public decimal? Amount;
    }

    [NinoType, MemoryPackable, LuminPackable]
    public partial struct CoverageTextStruct
    {
        public int Id;
        public string Name;
    }

    [NinoType, MemoryPackable, LuminPackable]
    public sealed partial class CoverageItem
    {
        public int Id;
        public string Name;
        public string Label;
    }

    [NinoType, MemoryPackable, LuminPackable]
    public sealed partial class CoverageMixed
    {
        public CoverageIntEnum State;
        public DateTime Time;
        public Guid Key;
        public TimeSpan Elapsed;
        public decimal Amount;
        public bool Flag;
        public byte Byte;
        public sbyte SignedByte;
        public char Letter;
        public short Short;
        public ushort UnsignedShort;
        public int Int;
        public uint UnsignedInt;
        public long Long;
        public ulong UnsignedLong;
        public float Single;
        public double Double;
        public decimal Decimal;
        public string Text;
        public int[] Samples;
        public List<int> History;
        public double? Average;
        public Guid? Previous;
        public string Category;
        public DateTimeOffset Created;
    }

    [NinoType, MemoryPackable, LuminPackable]
    public sealed partial record CoverageRecord
    {
        public int Id { get; init; }
        public string Name { get; init; }

        [NinoConstructor, MemoryPackConstructor]
        public CoverageRecord(int id, string name)
        {
            Id = id;
            Name = name;
        }
    }

    [NinoType, MemoryPackable, LuminPackable]
    public partial struct CoverageTwelveBytes
    {
        public int X;
        public int Y;
        public int Z;
    }

    /// <summary>A generic struct: closed over a fixed type it is of fixed size, though GetFixedSize does not say so.</summary>
    [NinoType, MemoryPackable, LuminPackable]
    public partial struct CoverageStamped<T>
    {
        public int Version;
        public T Item;
        public bool Final;
    }

    internal static class CoverageData
    {
        internal static DateTime Date(int i) => new DateTime(638400000000000000L + i * 1234567L, DateTimeKind.Utc);
        internal static DateTimeOffset Offset(int i) => new DateTimeOffset(Date(i)).ToOffset(TimeSpan.FromHours(i % 25 - 12));
        internal static Guid KeyOf(int i) => new Guid(i, 0x1234, 0x5678, 1, 2, 3, 4, 5, 6, 7, 8);
        internal static T? Maybe<T>(int i, T value) where T : struct => i % 5 == 0 ? (T?)null : value;

        internal static CoveragePrimitives Primitives(int i) => new CoveragePrimitives
        {
            Flag = (i & 1) == 0,
            Byte = (byte)i,
            SignedByte = unchecked((sbyte)i),
            Letter = (char)(65 + i % 26),
            Short = (short)-i,
            UnsignedShort = (ushort)i,
            Int = i,
            UnsignedInt = (uint)i,
            Long = i * 10000000001L,
            UnsignedLong = (ulong)i * 10000000001UL,
            Single = i * 0.25f,
            Double = i * 0.125,
            Decimal = i / 100m,
            Text = "value-" + i,
            NativeInt = i,
            NativeUInt = (nuint)i,
        };

        internal static CoverageBcl Bcl(int i) => new CoverageBcl
        {
            State = (CoverageIntEnum)(i % 3),
            Time = Date(i),
            Key = KeyOf(i),
            Elapsed = TimeSpan.FromTicks(-i * 301L),
            Amount = i / 100m,
        };

        internal static CoverageNullableBcl NullableBcl(int i) => new CoverageNullableBcl
        {
            State = Maybe(i, (CoverageIntEnum)(i % 3)),
            Time = Maybe(i + 1, Date(i)),
            Key = Maybe(i + 2, KeyOf(i)),
            Elapsed = Maybe(i + 3, TimeSpan.FromTicks(-i * 301L)),
            Amount = Maybe(i + 4, i / 100m),
        };

        internal static CoverageTextStruct TextStruct(int i) => new CoverageTextStruct
        {
            Id = i,
            Name = "item-" + i,
        };

        internal static CoverageItem Item(int i) => new CoverageItem
        {
            Id = i,
            Name = "item-" + i,
            Label = i % 7 == 0 ? null : "label-" + i % 31,
        };

        internal static CoverageMixed Mixed(int i) => new CoverageMixed
        {
            State = (CoverageIntEnum)(i % 3),
            Time = Date(i),
            Key = KeyOf(i),
            Elapsed = TimeSpan.FromTicks(-i * 301L),
            Amount = i / 100m,
            Flag = (i & 1) == 0,
            Byte = (byte)i,
            SignedByte = unchecked((sbyte)i),
            Letter = (char)(65 + i % 26),
            Short = (short)-i,
            UnsignedShort = (ushort)i,
            Int = i,
            UnsignedInt = (uint)i,
            Long = i * 10000000001L,
            UnsignedLong = (ulong)i * 10000000001UL,
            Single = i * 0.25f,
            Double = i * 0.125,
            Decimal = i / 100m,
            Text = "value-" + i,
            Samples = new[] { i, -i, i + 1 },
            History = new List<int> { -i, i },
            Average = Maybe(i, i * 0.25),
            Previous = Maybe(i + 1, KeyOf(i + 1)),
            Category = "group-" + i % 8,
            Created = Offset(i),
        };

    }
}
#endif
