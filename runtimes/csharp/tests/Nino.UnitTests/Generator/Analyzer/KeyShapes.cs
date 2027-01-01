using System;
using System.Reflection;
using System.Runtime.InteropServices;
using Nino.Core;

namespace Nino.UnitTests;

/// <summary>
/// Structs used as keys, for AnalyzerTests.NINO048_KeyHashesAsTheRuntimeDoes, and what this runtime's hash code makes
/// of one. Reflection sets their fields, so none is unaligned: Arm64 faults on one.
/// </summary>
public static class KeyShapes
{
    /// <summary>.NET 8's hash code leaves out bytes of this struct that later versions hash.</summary>
    [AttributeUsage(AttributeTargets.Struct)]
    public sealed class PoorOnNet8Attribute : Attribute
    {
    }

    public enum Small : byte
    {
    }

    public enum Large
    {
    }

    // No padding, no reference, no floating-point number and no field with a hash code of its own: every byte.
    public struct Ints { public int A, B; }
    public struct Shorts { public short A, B; }
    public struct Chars { public char A, B; }
    public struct Mixed { public int A; public short B, C; }
    public struct Enums { public Large A; public int B; }
    public struct Natives { public IntPtr A; public UIntPtr B; }
    public struct OneInt { public int A; }
    [PoorOnNet8] public struct OneByte { public byte A; }
    [PoorOnNet8] public struct OneShort { public short A; }
    [PoorOnNet8] public struct TwoBytes { public byte A, B; }
    [PoorOnNet8] public struct ThreeShorts { public short A, B, C; }
    [StructLayout(LayoutKind.Sequential, Pack = 4)] public struct Packed { public long A; public int B; }
    [StructLayout(LayoutKind.Auto)] public struct Auto { public int A; public long B; public int C; }

    [StructLayout(LayoutKind.Explicit)]
    public struct Explicit
    {
        [FieldOffset(4)] public int A;
        [FieldOffset(0)] public int B;
    }

    public struct Equatable : IEquatable<Equatable>
    {
        public int A, B;

        public bool Equals(Equatable other) => A == other.A && B == other.B;
    }

    // A hash code of their own.
    public record struct Record(byte A, int B);

    public struct Hashed
    {
        public byte A;
        public int B;

        public override bool Equals(object obj) => obj is Hashed other && other.A == A && other.B == B;
        public override int GetHashCode() => A * 31 ^ B;
    }

    // Padding anywhere, a floating-point number, a reference or a field with a hash code of its own: the first field.
    public struct ByteInt { public byte A; public int B; }
    public struct IntByte { public int A; public byte B; }
    public struct LongInt { public long A; public int B; }
    public struct BoolInt { public bool A; public int B; }
    public struct SmallEnum { public Small A; public int B; }
    public struct Private { private byte _a; private int _b; public Private(byte a, int b) { _a = a; _b = b; } }
    public struct Properties { public byte A { get; set; } public int B { get; set; } }
    [StructLayout(LayoutKind.Sequential, Size = 16)] public struct Sized { public int A, B; }
    public struct Floats { public float A, B; }
    public struct LongDouble { public long A; public double B; }
    public struct GuidInt { public Guid A; public int B; }
    public struct IntGuid { public int A; public Guid B; }
    public struct DateTimeLong { public DateTime A; public long B; }
    public struct TimeSpanLong { public TimeSpan A; public long B; }
    public struct DecimalLong { public decimal A; public long B; }
    public struct NullableInt { public int? A; public int B; }
    public struct TupleInt { public (int, int) A; public int B; }
    public struct HashedInt { public Hashed A; public int B; }
    public struct RecordInt { public Record A; public int B; }
    [NinoType(format: NinoFormat.VersionTolerant)] public struct StringInt { public string A; public int B; }
    [NinoType(format: NinoFormat.VersionTolerant)] public struct LongString { public long A; public string B; }

    [StructLayout(LayoutKind.Explicit)]
    public struct Gap
    {
        [FieldOffset(0)] public int A;
        [FieldOffset(8)] public int B;
    }

#pragma warning disable CS0659 // Equals without GetHashCode is the shape tested.
    public struct EqualsOnly
    {
        public int A, B;

        public override bool Equals(object obj) => obj is EqualsOnly other && other.A == A && other.B == B;
    }
#pragma warning restore CS0659

    // Fields over each other: the first one, which may be all of them.
    [StructLayout(LayoutKind.Explicit)]
    public struct Union
    {
        [FieldOffset(0)] public long A;
        [FieldOffset(0)] public double B;
    }

    [StructLayout(LayoutKind.Explicit)]
    public struct ShortUnion
    {
        [FieldOffset(0)] public int A;
        [FieldOffset(0)] public long B;
    }

    // A struct inside a struct: without padding only where it is one byte long, as the runtime counts it.
    public struct InnerByte { public OneByte A; public byte B; public short C; }
    public struct InnerByteLast { public short A; public byte B; public OneByte C; }
    public struct InnerInt { public OneInt A; public int B; }
    public struct InnerInts { public Ints A; public int B; }
    public struct InnerLast { public int A; public Ints B; }
    public struct InnerTwice { public Ints A, B; }
    public struct InnerPoor { public ByteInt A; public int B; }
    public struct Generic<T> { public T A; public int B; }

    // A single field is hashed with all its own hash code takes.
    public struct OneFloat { public float A; }
    public struct OneInts { public Ints A; }
    public struct OneInner { public OneInts A; }
    public struct OnePoor { public ByteInt A; }
    public struct OneNullablePoor { public ByteInt? A; }
    public struct OneDateTime { public DateTime A; }
    [PoorOnNet8] public struct OneGuid { public Guid A; }
    [PoorOnNet8] public struct OneDecimal { public decimal A; }
    [PoorOnNet8] public struct OneTuple { public (int, int) A; }
    [PoorOnNet8] public struct OneNullable { public int? A; }
    [PoorOnNet8] public struct OneHashed { public Hashed A; }
    [NinoType(format: NinoFormat.VersionTolerant)] public struct OneString { public string A; }
    [StructLayout(LayoutKind.Sequential, Size = 8)] public struct OneSized { public int A; }

    /// <summary>
    /// Whether two values of <paramref name="type"/> that differ in one byte of one field have one hash code: each byte
    /// of each field is changed in turn, and the values compared are unequal.
    /// </summary>
    internal static bool LeavesOutAByte(Type type)
    {
        int bytes = 0;
        object value = Make(type, -1, ref bytes);
        for (int i = 0; i < bytes; i++)
        {
            int at = 0;
            object other = Make(type, i, ref at);
            // A field written over by one behind it changed nothing.
            if (!other.Equals(value) && other.GetHashCode() == value.GetHashCode())
                return true;
        }

        return false;
    }

    /// <summary>A value without a zero byte, but for the byte with the number <paramref name="changed"/>.</summary>
    private static object Make(Type type, int changed, ref int at)
    {
        if (type == typeof(string))
            return at++ == changed ? "b" : "a";
        if (Nullable.GetUnderlyingType(type) is { } underlying)
            return at++ == changed ? null : Make(underlying, changed, ref at);
        if (type.IsPrimitive || type.IsEnum)
        {
            long bits = 0;
            int size = type == typeof(bool) ? 1
                : type == typeof(char) ? 2
                : Marshal.SizeOf(type.IsEnum ? type.GetEnumUnderlyingType() : type);
            for (int i = 0; i < size; i++)
                bits |= (at++ == changed ? 0L : 1L) << (8 * i);
            return type.IsEnum ? Enum.ToObject(type, bits)
                : type == typeof(bool) ? bits != 0
                : type == typeof(IntPtr) ? new IntPtr(bits)
                : type == typeof(UIntPtr) ? new UIntPtr((ulong)bits)
                : type == typeof(float) ? BitConverter.Int32BitsToSingle((int)bits)
                : type == typeof(double) ? BitConverter.Int64BitsToDouble(bits)
                : Convert.ChangeType(bits, type);
        }

        object value = Activator.CreateInstance(type);
        foreach (var field in type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            field.SetValue(value, Make(field.FieldType, changed, ref at));
        return value;
    }
}
