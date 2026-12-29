using System;
using System.Collections.Generic;
using Nino.Core;

// Raw positional classes use the same item and layout proof for their own body and when nested in a flat chain.
namespace Nino.UnitTests.Subset.FieldBlocks
{
    /// <summary>Fields the runtime keeps in declaration order without gaps: the raw body is one block copy.</summary>
    [NinoType]
    public sealed class FieldBlockInOrder
    {
        public int A;
        public float B;
        public int C;
    }

    [NinoType]
    public sealed class FieldBlockOuter
    {
        public FieldBlockInOrder Value;
        public int Tail;
    }

    [NinoType]
    public sealed class FieldBlockWithBool
    {
        public int A;
        public bool B;
    }

    /// <summary>Fields the runtime reorders (CoreCLR puts the long first): B and C are a block, A is beside it.</summary>
    [NinoType]
    public sealed class FieldBlockReordered
    {
        public byte A;
        public long B;
        public int C;
    }

    /// <summary>
    /// Each field larger than the one before it: CoreCLR lays no two out as the body does, so the body is written field
    /// by field.
    /// </summary>
    [NinoType]
    public sealed class FieldBlockAscending
    {
        public byte A;
        public short B;
        public int C;
        public long D;
    }

    /// <summary>
    /// A body CoreCLR splits: Id to Flag are a block that ends with a bool, Stamp and Last lie elsewhere, At and Key are
    /// a block that starts with a value Untrusted mode checks.
    /// </summary>
    [NinoType]
    public sealed class FieldBlockSplit
    {
        public int Id;
        public float Scale;
        public short Code;
        public bool Flag;
        public long Stamp;
        public bool Last;
        public DateTime At;
        public Guid Key;
    }

    /// <summary><see cref="FieldBlockSplit"/> with a callback: no blocks, the same bytes.</summary>
    [NinoType]
    public sealed class FieldBlockSplitTwin
    {
        [NinoOnSerializing]
        internal void Writing() { }

        public int Id;
        public float Scale;
        public short Code;
        public bool Flag;
        public long Stamp;
        public bool Last;
        public DateTime At;
        public Guid Key;
    }

    /// <summary>
    /// Runs of raw classes as members, each level nested in the one before it. The data after a run holds its longest
    /// form, though values in it are null.
    /// </summary>
    [NinoType]
    public sealed class FieldBlockRuns
    {
        public FieldBlockSplit[] Items;
        public List<FieldBlockSplit> List;
        public long[] Tail;
        public FieldBlockRuns Next;
    }

    [NinoType]
    public sealed class FieldBlockRunsTwin
    {
        public FieldBlockSplitTwin[] Items;
        public List<FieldBlockSplitTwin> List;
        public long[] Tail;
        public FieldBlockRunsTwin Next;
    }

    /// <summary>Bodies of one block each, of the sizes that end differently within the moves of a block copy: behind a
    /// presence byte in a run of their own class, behind a type id in one of this base.</summary>
    [NinoType]
    public abstract class FieldBlockSized { }

    [NinoType]
    public sealed class FieldBlock20 : FieldBlockSized { public int A, B, C, D, E; }

    [NinoType]
    public sealed class FieldBlock24 : FieldBlockSized { public int A, B, C, D, E, F; }

    [NinoType]
    public sealed class FieldBlock28 : FieldBlockSized { public int A, B, C, D, E, F, G; }

    [NinoType]
    public sealed class FieldBlock32 : FieldBlockSized { public int A, B, C, D, E, F, G, H; }

    [NinoType]
    public sealed class FieldBlock36 : FieldBlockSized { public int A, B, C, D, E, F, G, H, I; }

    [NinoType]
    public sealed class FieldBlock44 : FieldBlockSized { public int A, B, C, D, E, F, G, H, I, J, K; }

    [NinoType]
    public sealed class FieldBlock48 : FieldBlockSized { public int A, B, C, D, E, F, G, H, I, J, K, L; }

    [NinoType]
    public sealed class FieldBlock52 : FieldBlockSized { public int A, B, C, D, E, F, G, H, I, J, K, L, M; }

    [NinoType]
    public sealed class FieldBlock64 : FieldBlockSized { public int A, B, C, D, E, F, G, H, I, J, K, L, M, N, O, P; }

    [NinoType]
    public sealed class FieldBlock68 : FieldBlockSized { public int A, B, C, D, E, F, G, H, I, J, K, L, M, N, O, P, Q; }

    /// <summary>A raw struct with padding: its value is never copied as it lies in memory.</summary>
    public struct FieldBlockPadded
    {
        public byte A;
        public int B;
    }

    [NinoType]
    public sealed class FieldBlockHoldsPadded
    {
        public int Id;
        public FieldBlockPadded Value;
    }

    /// <summary>A padded value beside a block (Id and Count): its padding is cleared, the block copied.</summary>
    [NinoType]
    public sealed class FieldBlockBesidePadded
    {
        public int Id;
        public int Count;
        public FieldBlockPadded Value;
    }

    [NinoType]
    public abstract class FieldBlockBase
    {
        public int Id;
    }

    /// <summary>The base's field, then the subtype's: one block in the object after the header.</summary>
    [NinoType]
    public sealed class FieldBlockDerived : FieldBlockBase
    {
        public int X;
        public float Y;
    }
}
