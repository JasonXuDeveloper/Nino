using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Nino.Core;

// Structs of fixed size that are not raw, whose generated formatters write collections of them as blocks
// (INinoFormatter.BlockMap): positional, as fixed-size types need.
namespace Nino.UnitTests.Subset.Blocks
{
    // A value tuple member (not raw): 4 + 12 + 1 = 17 bytes, 32 in memory.
    [NinoType]
    public struct BlockTuple
    {
        public int A;
        public (int, long) T;
        public bool B;
    }

    // Laid out by the runtime (not raw): the wire keeps the declared order, 1 + 8 + 2 + 1 = 12 bytes.
    [NinoType]
    [StructLayout(LayoutKind.Auto)]
    public struct BlockAuto
    {
        public byte Tag;
        public long L;
        public short S;
        public bool On;
    }

    // A pair and a float: 4 + 2 + 4 = 10 bytes.
    [NinoType]
    public struct BlockPair
    {
        public KeyValuePair<int, short> K;
        public float F;
    }

    // Auto-properties, a tuple of a bool among them: 4 + 1 + 3 = 8 bytes.
    [NinoType]
    public struct BlockProps
    {
        public int X { get; set; }
        public bool Flag { get; set; }
        public (short, bool) P { get; set; }
    }

    // Two padded tuples behind auto-properties, found by the marks a value of each leaves: 5 + 5 = 10 bytes, 16 in memory.
    [NinoType]
    public struct BlockTwoProps
    {
        public (int, byte) First { get; set; }
        public (int, byte) Second { get; set; }
    }

    // The benchmarks' Waypoint: 4 + 4 + 6 + 1 = 15 bytes, 24 in memory (9 of padding, two runs of it): AVX-512's read
    // groups of eight (three memory vectors), VBMI's pairs of vectors for writes and Arm64's partial lane groups.
    [NinoType]
    public struct BlockWaypoint
    {
        public float X;
        public float Y;
        public (int Tick, short Zone) Stamp;
        public bool Visited;
    }

    // Another block struct inside: 17 + 1 = 18 bytes.
    [NinoType]
    public struct BlockNested
    {
        public BlockTuple Inner;
        public byte Tag;
    }

    // Values checked in Untrusted mode: 4 + 8 + 3 = 15 bytes.
    [NinoType]
    public struct BlockDated
    {
        public int Id;
        public DateTime When;
        public (short, bool) Flags;
    }

    // Values far larger than their blocks, an explicit size around a tuple: 4 bytes of 8, the smallest block two
    // registers hold the values of a 16-byte lookup of, and 3 bytes of 8, one too small for it.
    [NinoType]
    [StructLayout(LayoutKind.Explicit, Size = 8)]
    public struct BlockFourOfEight
    {
        [FieldOffset(0)] public (byte, byte, short) T;
    }

    [NinoType]
    [StructLayout(LayoutKind.Explicit, Size = 8)]
    public struct BlockThreeOfEight
    {
        [FieldOffset(0)] public (byte, short) T;
    }

    // 5 bytes of 6: a 64-byte round ends three values, 18 bytes, before the last run that has room for one.
    [NinoType]
    [StructLayout(LayoutKind.Explicit, Size = 6)]
    public struct BlockFiveOfSix
    {
        [FieldOffset(0)] public (byte, short) T;
        [FieldOffset(4)] public short S;
    }

    // The first 17 and 24 bytes of 32, shorter than any tuple of that size has: with one byte of a value in its second
    // vector, and with every other vector of the packed blocks the end of a value and the start of the next.
    [NinoType]
    [StructLayout(LayoutKind.Explicit, Size = 32)]
    public struct BlockSeventeenOf32
    {
        [FieldOffset(0)] public (long, long, byte) T;
    }

    [NinoType]
    [StructLayout(LayoutKind.Explicit, Size = 32)]
    public struct BlockTwentyFourOf32
    {
        [FieldOffset(0)] public (long, long, long) T;
    }

    // A sealed class with a tuple member: of fixed size, 1 + 4 + 12 = 17 bytes.
    [NinoType]
    public sealed class FixedTupleSealed
    {
        public int Id;
        public (int, long) T;
    }

    // Not blocks: an ignored field keeps its own value, so reads may not overwrite the whole value.
    [NinoType]
    public struct NotBlockIgnored
    {
        public int A;
        [NinoIgnore] public int Kept;
        public (int, int) T;
    }

    // Not blocks: built by its constructor.
    [NinoType]
    public struct NotBlockConstructed
    {
        public readonly int A;
        public readonly (int, int) T;

        [NinoConstructor(nameof(A), nameof(T))]
        public NotBlockConstructed(int a, (int, int) t)
        {
            A = a;
            T = t;
        }
    }
}

// Generic structs whose members typed by a type parameter are items composed at run time (NinoBlocks.ItemSize): a
// block where every item is raw or a block on this runtime, written member by member otherwise.
namespace Nino.UnitTests.Subset.Blocks
{
    // 4 + T's bytes + 1: a block of 13 bytes for a long, of 15 for a DateTimeOffset, none for a string.
    [NinoType]
    public struct GenericBlock<T>
    {
        public int A;
        public T Item;
        public bool B;
    }

    // Two type parameters, one inside a tuple, as auto-properties: TKey's bytes + TValue's + 2.
    [NinoType]
    public struct GenericBlockPair<TKey, TValue>
    {
        public TKey Key { get; set; }
        public (TValue, short) Value { get; set; }
    }

    // A generic block inside a generic block: 1 + GenericBlock<T>'s bytes.
    [NinoType]
    public struct GenericBlockNested<T>
    {
        public byte Tag;
        public GenericBlock<T> Inner;
    }
}
