using System;
using System.Runtime.CompilerServices;
#if NET8_0_OR_GREATER
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
#endif
using Nino.Core.CompilerServices;

namespace Nino.Core.Internal
{
    /// <summary>
    /// How values of <typeparamref name="T"/> map to their blocks (<see cref="INinoFormatter{T}.BlockMap"/>),
    /// worked out once. The flags are JIT-time constants.
    /// </summary>
    internal static partial class NinoBlockPlan<T, TFormatter> where TFormatter : struct, INinoFormatter<T>
    {
        /// <summary>
        /// Where the bytes of a block lie in a value's memory, as the formatter describes it (an empty or failed map:
        /// not known), or null when its values are not blocks. Both queries are read once here (a formatter without
        /// blocks answers them through its interface's defaults, boxed): every other member and method reads the
        /// fields, and a composite holding these values merges it into its own
        /// (<see cref="NinoBlockMap.Item{TItem, TFormatter}"/>).
        /// </summary>
        internal static readonly NinoBlockMap Description = default(TFormatter).FixedSize > 0
            ? default(TFormatter).BlockMap()
            : null;

        /// <summary>
        /// <see cref="NinoBlockCollections.FixedSize{T, TFormatter}"/>, read from a field: one load where the query
        /// and the size were each an inlined call, which the JIT counts against what else it inlines into the method.
        /// </summary>
        public static readonly int Size = Description != null ? default(TFormatter).FixedSize : -1;

        /// <summary>
        /// (memory offset, block offset, size) triples covering every byte of a block once (see
        /// <see cref="NinoBlockMap"/>), or null: values are then moved one at a time.
        /// </summary>
        private static readonly int[] Map = Description?.Runs(NinoBlockCollections.FixedSize<T, TFormatter>(), Unsafe.SizeOf<T>());

        /// <summary>Copies complete mapped items without invoking their formatter. Never inlined: it is the rare end of
        /// runs whose loops would keep registers across it.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void WriteMapped(ref byte destination, ref byte source, int count)
        {
            var map = Map;
            for (; count > 0; count--)
            {
                for (int i = 0; i < map.Length; i += 3)
                    NinoUnsafe.Copy(ref Unsafe.Add(ref destination, map[i + 1]), ref Unsafe.Add(ref source, map[i]),
                        (uint)map[i + 2]);
                destination = ref Unsafe.Add(ref destination, Size);
                source = ref Unsafe.Add(ref source, Unsafe.SizeOf<T>());
            }
        }

        /// <summary>Whether the map covers every byte of a block (<see cref="Map"/> is not null).</summary>
        internal static readonly bool Mapped = Map != null;

        internal static readonly NinoReadCheck Check = Description?.Check == NinoReadCheck.Fused
            ? NinoReadCheck.Fused
            : Size > 0 && (Map == null || Description.Bools != null) ? NinoReadCheck.Separate : NinoReadCheck.None;
#if NET8_0_OR_GREATER
        /// <summary>The bytes of a value and of its block matched, which every table below is read from.</summary>
        internal static readonly NinoBlockBytes Bytes = Map != null
            ? new NinoBlockBytes(Map, Size, Unsafe.SizeOf<T>())
            : null;

        /// <summary>Whether the lanes of a run's vectors can check and widen the signed fields of its values.</summary>
        internal static readonly bool SignedLanes =
            Check == NinoReadCheck.Fused && Map != null && Bytes.HoldsSigned(Description.SignedFields);

        /// <summary>The reader of values that are one such lane, else null.</summary>
        internal static readonly NinoSignedLane SignedLane =
            SignedLanes ? NinoSignedLane.Create(Bytes, Description.SignedFields) : null;
#endif

        /// <summary>
        /// <see cref="NinoBlockCollections.ReadSize{T, TFormatter}"/>: -1 in <see cref="NinoSettings.Untrusted"/> mode
        /// for values with fields to check, by their layout (<see cref="NinoLayout{T}.Checks"/>) or their items'
        /// (<see cref="NinoBlockMap.Checked"/>), unless their block read checks the wire itself.
        /// </summary>
        public static readonly int ReadSize =
#if NET8_0_OR_GREATER
            SignedLane != null ? Size :
#endif
            Size > 0 && NinoLimits.Untrusted && (NinoLayout<T>.Checks != null || Description?.Checked == true)
                ? -1
                : Size;

        /// <summary>
        /// Whether a read of values can reject the data after it has started writing them: a block with a
        /// <c>bool</c> (0 or 1), or one whose map failed (values read one at a time, their bools not all known).
        /// Such reads clear the values when they do (<see cref="NinoBlockCollections"/>.ReadRejecting).
        /// </summary>
        public static readonly bool Rejects = Check != NinoReadCheck.None;

        /// <summary>Whether a value's memory is its block: a collection of them is one copy.</summary>
        public static readonly bool IsMemory = ComputeIsMemory();

        /// <summary>Last source byte of a short identity-mapped prefix, or -1 if it cannot use word stores.</summary>
        public static readonly int SingleWriteLastByte = FindSingleWriteLastByte();

        /// <summary>Whether one value is written by words (<see cref="NinoBlockCollections"/>.WriteWords).</summary>
        public static readonly bool WritesWords = SingleWriteLastByte >= 0 && NinoUnsafe.Is64Bit;

        private static int FindSingleWriteLastByte()
        {
            if (Size < 9 || Size > 17 || Map == null)
                return -1;

            int last = -1;
            for (int i = 0; i < Map.Length; i += 3)
            {
                int memory = Map[i], wire = Map[i + 1], length = Map[i + 2];
                if (wire < Size - 1 && memory != wire)
                    return -1;
                if (wire + length == Size)
                    last = memory + length - 1;
            }

            return last;
        }

        private static bool ComputeIsMemory() =>
            Map != null && Unsafe.SizeOf<T>() == Size && HasIdentityOffsets();

        private static bool HasIdentityOffsets()
        {
            for (int i = 0; i < Map.Length; i += 3)
                if (Map[i] != Map[i + 1])
                    return false;
            return true;
        }

        /// <summary>
        /// The block offsets of the <c>bool</c>s of a block that reads move without
        /// <see cref="INinoFormatter{T}.ReadBlock"/> (as one copy where <see cref="IsMemory"/>, or by the vector
        /// paths), and so check first (<see cref="NinoBlockCollections"/>.ReadAll); null for none.
        /// </summary>
#if NET8_0_OR_GREATER
        public static readonly int[] Bools = Map != null ? Description.Bools : null;
#else
        public static readonly int[] Bools = IsMemory ? Description.Bools : null;
#endif

#if !NET8_0_OR_GREATER
        /// <summary>
        /// Whether values are moved by the registered kernels (<see cref="NinoKernels"/>, the netstandard2.1 build only):
        /// blocks not laid out as in memory, both at most 64 bytes.
        /// </summary>
        public static readonly bool Kernel = Map != null && !IsMemory && NinoBlockCollections.FixedSize<T, TFormatter>() <= 64 &&
                                             Unsafe.SizeOf<T>() <= 64;

        /// <summary>The tables of <see cref="NinoKernels.Permute"/>, built the first time a kernel is called for these
        /// values.</summary>
        internal static class KernelTables
        {
            /// <summary>For each block byte, the memory byte it comes from.</summary>
            public static readonly IntPtr ToWire =
                NinoKernelHook.Table(Map, NinoBlockCollections.FixedSize<T, TFormatter>(), Unsafe.SizeOf<T>(), toWire: true);

            /// <summary>For each memory byte, the block byte it comes from (0xFF: padding, cleared).</summary>
            public static readonly IntPtr ToMemory =
                NinoKernelHook.Table(Map, NinoBlockCollections.FixedSize<T, TFormatter>(), Unsafe.SizeOf<T>(), toWire: false);

            /// <summary>The block offsets of the bools, checked before a read (null: none).</summary>
            public static readonly int[] Bools = Kernel ? Description.Bools : null;
        }

#endif
#if NET8_0_OR_GREATER
        /// <summary>Whether a value of 32 bytes has its first ones, more than half, as its block, with nothing to check: two
        /// vectors that overlap move it.</summary>
        public static readonly bool IsPrefix = Map != null && Unsafe.SizeOf<T>() == 32 && Size > 16 && Size < 32 &&
                                               !Rejects && (Ssse3.IsSupported || AdvSimd.Arm64.IsSupported) &&
                                               HasIdentityOffsets();

#if NET10_0_OR_GREATER
        /// <summary>
        /// Whether long runs of prefixes are written as the whole vectors of their packed bytes
        /// (<see cref="NinoWireVectors{T, TFormatter}"/>, Arm64). The vectors that span two values are extracts
        /// at a count computed from <see cref="Size"/>: an instruction to CoreCLR's JIT from .NET 10 on, a call to .NET
        /// 8's (2 to 3.4 times the groups' time), a jump table to a compiler that does not know the field's value.
        /// </summary>
        public static readonly bool PrefixVectors = IsPrefix && AdvSimd.Arm64.IsSupported &&
                                                    ObjectTypes.CanProbeCoreClr(10);
#endif

        /// <summary>
        /// Whether values are moved to and from their blocks by one 16-byte shuffle each: both fit in 16 bytes.
        /// </summary>
        public static readonly bool Shuffles = Map != null && !IsMemory && Unsafe.SizeOf<T>() <= 16 &&
                                               NinoBlockCollections.FixedSize<T, TFormatter>() <= 16 &&
                                               NinoLanes.IsSupported;

        // For NinoEntries and HashSetFormatter, whose names for these they are: whether 64-byte vectors move a long run.
        internal static bool Groups => LanePlan<NinoWrites>.HasWide;

        internal static bool UsesTripletWords(int count) => false;

        internal static class ReadPlan<TPhase> where TPhase : struct
        {
            public static bool Enabled => LanePlan<NinoReads>.HasWide;
        }
#endif
    }

#if NET8_0_OR_GREATER
    internal struct NinoPhase0
    {
    }

    /// <summary>A direction values move in, as a type argument
    /// (<see cref="NinoBlockPlan{T, TFormatter}.LanePlan{TDirection}"/>).</summary>
    internal interface INinoDirection
    {
    }

    /// <summary>From their blocks to memory.</summary>
    internal struct NinoReads : INinoDirection
    {
    }

    /// <summary>From memory to their blocks.</summary>
    internal struct NinoWrites : INinoDirection
    {
    }

    /// <summary>How long the runs are that groups of values are made for, as a type argument
    /// (<see cref="NinoBlockPlan{T, TFormatter}.LanePlan{TDirection, TVector, TRun}"/>).</summary>
    internal interface INinoRun
    {
    }

    /// <summary>Of any length: the group that costs least a value.</summary>
    internal struct NinoMany : INinoRun
    {
    }

    /// <summary>Too short for that one: the group of the fewest values, or one that ends with its last value.</summary>
    internal struct NinoFew : INinoRun
    {
    }

    /// <summary>Of any length, by 64-byte vectors that start 8 bytes into the first value.</summary>
    internal struct NinoPhase8 : INinoRun
    {
    }
#endif
}
