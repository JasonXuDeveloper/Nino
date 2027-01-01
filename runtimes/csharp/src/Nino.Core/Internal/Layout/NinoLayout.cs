using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core.CompilerServices;
#if NET8_0_OR_GREATER
using System.Runtime.Intrinsics;
#endif

namespace Nino.Core.Internal
{
    /// <summary>
    /// Layout of raw-copied unmanaged types. The wire format of such a type is its <b>canonical</b> layout: the one
    /// CoreCLR uses on 64-bit (every primitive aligned to its size, <c>decimal</c> aligned to 8, <c>nint</c> and
    /// pointers 8 bytes; auto-layout structs such as <c>ValueTuple</c> placed by its auto-layout rule,
    /// <see cref="NinoLayoutCore"/>; <c>DateTimeOffset</c> as .NET 10 lays it out, its offset in minutes as an
    /// <c>int</c>, then its UTC date at 8), padding zeroed. Runtimes that lay the type out differently are detected
    /// once by probe structs, and their values are converted field by field instead of copied: Mono on 32-bit x86
    /// aligns 8-byte primitives to 4; .NET on
    /// 32-bit x86 aligns <c>long</c>, <c>double</c> and sequential structs holding them (<c>TimeSpan</c>, <c>decimal</c>)
    /// to 8 but <c>DateTime</c>, an auto-layout struct, to 4 (<c>{ int; DateTime }</c> is 12 bytes there, 16 on 64-bit);
    /// IL2CPP and .NET Framework align <c>decimal</c> to 4; Arm32 and .NET 7 align <c>Int128</c> to 8. .NET Framework lays out a
    /// struct holding a <c>DateTime</c> as auto-layout (fields reordered): there, wherever the model misses a type's
    /// size, and for structs holding an auto-layout struct (whose placement differs between runtimes: Mono and IL2CPP
    /// keep a tuple's declaration order, .NET 8 has a <c>short</c> in <c>DateTimeOffset</c>), the offsets are read from
    /// an instance instead.
    /// </summary>
    internal static partial class NinoLayout
    {
        private struct LongProbe
        {
#pragma warning disable CS0649
            public byte A;
            public long B;
#pragma warning restore CS0649
        }

        private struct DecimalProbe
        {
#pragma warning disable CS0649
            public byte A;
            public decimal B;
#pragma warning restore CS0649
        }

        private struct DateTimeProbe
        {
#pragma warning disable CS0649
            public byte A;
            public DateTime B;
#pragma warning restore CS0649
        }

        private struct OrderProbe
        {
#pragma warning disable CS0649
            public byte A;
            public DateTime B;
            public int C;
#pragma warning restore CS0649
        }

        /// <summary>
        /// Whether this runtime lays out a sequential struct holding an auto-layout struct (<c>DateTime</c>) in
        /// declaration order, as the model assumes. .NET Framework lays such a struct out as auto-layout instead (the
        /// <c>int</c> of <c>{ byte; DateTime; int }</c> first): there the fields' offsets are read from instances
        /// (<see cref="MeasureMemory"/>).
        /// </summary>
        private static readonly bool KeepsDeclarationOrder = ProbeOrder();

        private static bool ProbeOrder()
        {
            var probe = default(OrderProbe);
            ref byte start = ref probe.A;
            return (long)Unsafe.ByteOffset(ref start, ref Unsafe.As<DateTime, byte>(ref probe.B)) > 0 &&
                   (long)Unsafe.ByteOffset(ref Unsafe.As<DateTime, byte>(ref probe.B),
                       ref Unsafe.As<int, byte>(ref probe.C)) > 0;
        }

        /// <summary>Alignment of 8-byte primitives inside structs on this runtime.</summary>
        private static readonly int LongAlign = Unsafe.SizeOf<LongProbe>() - 8;

        /// <summary>
        /// Alignment of <c>DateTime</c> inside structs on this runtime: 4 on 32-bit x86 .NET, where <see cref="LongAlign"/>
        /// is 8 (<c>DateTime</c> is an auto-layout struct, and those are aligned to the pointer size as fields there).
        /// </summary>
        internal static readonly int DateTimeAlign = Unsafe.SizeOf<DateTimeProbe>() - 8;

        /// <summary>Alignment of <c>decimal</c> inside structs on this runtime.</summary>
        private static readonly int DecimalAlign = Unsafe.SizeOf<DecimalProbe>() - 16;

        /// <summary>
        /// Alignment of <c>Int128</c> and <c>UInt128</c> inside structs on this runtime, probed: 16 on .NET 8 and later
        /// on 64-bit, 8 on Arm32 and on .NET 7. The canonical layout aligns them to 16, as CoreCLR does on 64-bit.
        /// </summary>
        internal static readonly int Int128Align = ProbeInt128Align();

        /// <summary>
        /// This runtime's layout rules, probed (<see cref="LongAlign"/>, <see cref="DecimalAlign"/>, the pointer size,
        /// <see cref="Int128Align"/>, <see cref="DateTimeAlign"/>), without the auto-layout rule: auto-layout structs are
        /// measured (<see cref="MeasureMemory"/>).
        /// </summary>
        private static readonly NinoLayoutModel Runtime =
            new(LongAlign, DecimalAlign, IntPtr.Size, Int128Align, DateTimeAlign);

#if NET8_0_OR_GREATER
        private struct Int128Probe
        {
#pragma warning disable CS0649
            public byte A;
            public Int128 B;
#pragma warning restore CS0649
        }

        private static int ProbeInt128Align() => Unsafe.SizeOf<Int128Probe>() - 16;
#else
        // The netstandard2.1 build names no Int128 (it exists from .NET 7): the probe struct is made for the runtime's own.
        private struct Int128Probe<T>
        {
#pragma warning disable CS0649
            public byte A;
            public T B;
#pragma warning restore CS0649
        }

        private static int ProbeInt128Align()
        {
            try
            {
                var wide = typeof(object).Assembly.GetType("System.Int128");
                if (wide == null)
                    return 16; // no Int128 on this runtime: nothing is laid out with it
                return (int)typeof(NinoLayout).GetMethod(nameof(Int128ProbeSize), BindingFlags.NonPublic | BindingFlags.Static)!
                    .MakeGenericMethod(wide).Invoke(null, null)! - 16;
            }
            catch
            {
                return 0; // unknown: a struct with one is not laid out (Measure fails, the runtime size is used)
            }
        }

        private static int Int128ProbeSize<T>() => Unsafe.SizeOf<Int128Probe<T>>();
#endif

        /// <summary>A byte, then a <typeparamref name="T"/>: its alignment inside structs on this runtime.</summary>
        private struct AlignProbe<T>
        {
#pragma warning disable CS0649
            public byte A;
            public T B;
#pragma warning restore CS0649
        }

        private static int AlignOf<T>() => Unsafe.SizeOf<AlignProbe<T>>() - Unsafe.SizeOf<T>();

        /// <summary>
        /// The alignments of <c>Vector64&lt;T&gt;</c> to <c>Vector512&lt;T&gt;</c> inside structs on this runtime (0 where
        /// the type does not exist or could not be probed). The canonical ones are x64 CoreCLR's: their sizes (Arm64
        /// aligns the 32- and 64-byte vectors to 16, Arm32 every one of them to 8).
        /// </summary>
#if NET8_0_OR_GREATER
        private static readonly int[] IntrinsicAligns =
        {
            AlignOf<Vector64<byte>>(), AlignOf<Vector128<byte>>(), AlignOf<Vector256<byte>>(),
            AlignOf<Vector512<byte>>(),
        };
#else
        private static readonly int[] IntrinsicAligns = ProbeIntrinsicAligns();

        // The netstandard2.1 build names none of them (they exist from .NET Core 3.0, .NET 8 for Vector512).
        private static int[] ProbeIntrinsicAligns()
        {
            var aligns = new int[4];
            for (int i = 0; i < aligns.Length; i++)
            {
                try
                {
                    var definition = typeof(object).Assembly.GetType("System.Runtime.Intrinsics.Vector" + (64 << i) + "`1");
                    if (definition != null)
                        aligns[i] = (int)typeof(NinoLayout).GetMethod(nameof(AlignOf), BindingFlags.NonPublic | BindingFlags.Static)!
                            .MakeGenericMethod(definition.MakeGenericType(typeof(byte))).Invoke(null, null)!;
                }
                catch
                {
                    // Unknown: a struct with one is not laid out (Measure fails, the runtime size is used).
                }
            }

            return aligns;
        }
#endif

        /// <summary>
        /// Which vector <paramref name="type"/> is: 1 to 4 for <c>Vector64&lt;T&gt;</c> to <c>Vector512&lt;T&gt;</c>, -1 for
        /// none. <c>Vector&lt;T&gt;</c>, 16, 32 or 64 bytes by the CPU, is never laid out: <see cref="Create"/> refuses it
        /// (docs/spec/wire-format.md §3). The generator's mirror is <c>RawLayout.IsVector</c>.
        /// </summary>
        private static int VectorIndex(Type type)
        {
            if (!type.IsGenericType || type.IsGenericTypeDefinition)
                return -1;
            var definition = type.GetGenericTypeDefinition();
            if (definition.Assembly != typeof(object).Assembly)
                return -1;
            switch (definition.FullName)
            {
                case "System.Runtime.Intrinsics.Vector64`1": return 1;
                case "System.Runtime.Intrinsics.Vector128`1": return 2;
                case "System.Runtime.Intrinsics.Vector256`1": return 3;
                case "System.Runtime.Intrinsics.Vector512`1": return 4;
                default: return -1;
            }
        }

        /// <summary>
        /// The size and alignment of a vector (<see cref="VectorIndex"/>) canonically (x64's: its size) or on this
        /// runtime; its size is the same everywhere.
        /// </summary>
        private static bool VectorLayout(Type type, bool canonical, out int size, out int align)
        {
            int index = VectorIndex(type);
            size = index > 0 ? 4 << index : 0; // 8, 16, 32, 64
            align = index <= 0 ? 0 : canonical ? size : IntrinsicAligns[index - 1];
            return size > 0 && align > 0;
        }

        private static readonly ConcurrentDictionary<Type, Info> Cache = NinoUnload.Cache<Info>();

        // Initializes that class with this one, before any NinoLayout<T>: only then does the JIT fold its field.
        private static readonly bool CompilerKnown = NinoCompiler.AheadOfTime;

        internal sealed class Info
        {
            /// <summary>Whether the memory layout equals the canonical layout (raw copies are valid).</summary>
            public bool Canonical = true;

            /// <summary>Canonical (wire) size; 0 when unknown.</summary>
            public int Size;

            /// <summary>Canonical alignment; 0 when unknown.</summary>
            public int Align;

            /// <summary>Canonical byte mask: 0xFF for field bytes, 0 for padding. Null without padding.</summary>
            public byte[] Mask;

            /// <summary>When not canonical: (memory offset, wire offset, size) runs.</summary>
            public int[] Map;

            /// <summary>
            /// When not canonical, the integers whose size differs between memory and wire (<c>nint</c> and
            /// <c>nuint</c> on 32-bit, the minutes of a <c>DateTimeOffset</c> where they are a <c>short</c>): (memory
            /// offset, memory size, wire offset, wire size, 1 when signed) quintuples, the unsigned ones zero-extended;
            /// null for none.
            /// </summary>
            public int[] Resized;

            /// <summary>
            /// The <c>Nullable</c> values in the wire layout, nested ones included: (flag offset, value offset, value
            /// size) triples, outer before inner. A value whose flag is 0 is written as zeros (spec 6.2): memory never
            /// assigned may hold other bytes there. Null for none.
            /// </summary>
            public int[] Absent;

            /// <summary>
            /// Whether the type is or holds <c>Vector&lt;T&gt;</c> (<see cref="NinoReflection.HostSizedVectorIn"/>): not
            /// canonical and of no size, and <see cref="NinoLayout{T}"/> refuses to write or read it.
            /// </summary>
            public bool HostSizedVector;

            /// <summary>
            /// The struct the type is or holds whose layout is not known: on IL2CPP, a generic one whose fields IL2CPP
            /// places in two ways and whose compiled offsets no generated registry registered
            /// (<see cref="UnregisteredSplit"/>); anywhere, one with more in it than the fields reflection shows
            /// (<see cref="LongerThanItsFields"/>). Not canonical, and <see cref="NinoLayout{T}"/> refuses to write or read
            /// it. Null otherwise.
            /// </summary>
            public Type Unknown;
        }

        /// <summary>Layout info for <paramref name="type"/>; <paramref name="runtimeSize"/> validates the model.</summary>
        public static Info Get(Type type, int runtimeSize) =>
            runtimeSize < 0 ? Create(type, runtimeSize) : GetCached(type, runtimeSize);

        private static Info GetCached(Type type, int runtimeSize) => Cache.GetOrAdd(type, Create, runtimeSize);

        private static Info Create(Type type, int runtimeSize)
        {
            // A Vector<T> has no canonical layout, and copying it as it lies in memory (the fallback below) would write
            // 16 bytes on one host and 32 on another: neither raw nor convertible (RawFormatter.Is is false), and no
            // formatter of it exists (NinoReflection.RefuseHostSizedVector throws when one is resolved). Not thrown here:
            // Mono and IL2CPP run NinoLayout<T>'s initializer whenever a method naming it is compiled.
            if (NinoReflection.HostSizedVectorIn(type) != null)
                return new Info { Canonical = false, HostSizedVector = true };
            try
            {
                bool measured = !KeepsDeclarationOrder || HoldsTabled(type);
                var unknown = UnregisteredSplit(type);
                var info = unknown == null ? Compute(type, runtimeSize, Runtime, measured) : null;
                // Where a field takes every byte, and where the sizes are not this runtime's own rule, nothing is hidden.
                if (info != null && !measured && (info.Mask != null || !info.Canonical || info.Align == 0))
                    unknown = LongerThanItsFields(type, runtimeSize);
                // With a size: a collection's length is checked against it before its memory is taken.
                return unknown == null ? info : new Info { Canonical = false, Size = runtimeSize, Unknown = unknown };
            }
            catch
            {
                // Reflection limits (AOT stripping): assume the memory layout is the wire layout.
                return new Info { Size = runtimeSize };
            }
        }

        /// <summary>
        /// Layout info as a runtime laid out by <paramref name="memoryModel"/> would see it (<see cref="Runtime"/>; other
        /// models for tests). The memory layout is modeled, or, with <paramref name="measured"/> or where the model
        /// misses the runtime's size, read from instances of this runtime (<see cref="MeasureMemory"/>).
        /// </summary>
        internal static Info Compute(Type type, int runtimeSize, in NinoLayoutModel memoryModel, bool measured = false)
        {
            var wire = new List<NinoLayoutCore.Leaf>();
            var memory = new List<NinoLayoutCore.Leaf>();
            if (!NinoLayoutCore.Measure(new RuntimeView { Canonical = true }, type, NinoLayoutModel.Canonical, 0, wire,
                    out int wireSize, out int wireAlign))
                return new Info { Size = runtimeSize };
            // Auto-layout structs are not modeled for this runtime (AutoPointerSize 0): their offsets are measured.
            if (measured ||
                !NinoLayoutCore.Measure<Type, RuntimeView>(default, type, memoryModel, 0, memory, out int memorySize,
                    out _) ||
                (runtimeSize >= 0 && memorySize != runtimeSize))
            {
                // The model does not describe this runtime (or was not asked): the offsets this runtime gives.
                memorySize = runtimeSize;
                if (!MeasuredLeaves(type, runtimeSize, memory) || memory.Count != wire.Count)
                    // Neither: the value is copied as it lies in memory, which other runtimes may lay out
                    // differently. runtimes/csharp/tests/Nino.RuntimeTests checks the canonical bytes on every runtime CI has.
                    return new Info { Size = runtimeSize };
            }

            if (wire.Count != memory.Count)
                return new Info { Size = runtimeSize };
            // A leaf of another size is an integer of another width (nint, a DateTimeOffset's minutes), and only that.
            for (int i = 0; i < wire.Count; i++)
                if (wire[i].Size != memory[i].Size && !(Resizable(wire[i].Size) && Resizable(memory[i].Size)))
                    return new Info { Size = runtimeSize };

            var info = new Info
            {
                Size = wireSize, Align = wireAlign, Canonical = wireSize == memorySize, Mask = PaddingMask(wire, wireSize),
            };
            for (int i = 0; i < wire.Count && info.Canonical; i++)
                info.Canonical = wire[i].Offset == memory[i].Offset && wire[i].Size == memory[i].Size;
            // Where the fields cannot be measured, the values are copied as they are (as without a layout).
            var absent = new List<int>();
            if (AbsentValues(type, 0, absent) && absent.Count != 0)
                info.Absent = absent.ToArray();
            if (!info.Canonical)
                MapLeaves(wire, memory, info);
            return info;
        }

        /// <summary>
        /// Replaces <paramref name="memory"/> with the leaves this runtime gives a value of <paramref name="type"/>
        /// (<see cref="MeasureMemory"/>); false when they cannot be measured.
        /// </summary>
        private static bool MeasuredLeaves(Type type, int runtimeSize, List<NinoLayoutCore.Leaf> memory)
        {
            memory.Clear();
            var values = runtimeSize > 0 ? MeasureMemory(type, runtimeSize) : null;
            if (values == null)
                return false;
            foreach (var value in values)
            {
                int size = LeafSize(value.Key);
                if (size > 0)
                    memory.Add(new NinoLayoutCore.Leaf
                    {
                        Offset = value.Value, Size = size,
                        Signed = value.Key == typeof(IntPtr) || value.Key == typeof(short) || value.Key == typeof(int),
                    });
            }

            return true;
        }

        /// <summary>
        /// Adds <see cref="Info.Absent"/>'s triples of <paramref name="type"/> at <paramref name="baseOffset"/> of the
        /// wire layout, from the canonical offsets of each struct's own fields; false where they cannot be measured.
        /// </summary>
        private static bool AbsentValues(Type type, int baseOffset, List<int> absent)
        {
            var view = new RuntimeView { Canonical = true };
            if (view.Leaf(type) != NinoLeaf.None)
                return true;
            var fields = new List<KeyValuePair<Type, int>>();
            if (!NinoLayoutCore.Measure(view, type, NinoLayoutModel.Canonical, 0, new List<NinoLayoutCore.Leaf>(),
                    out _, out _, placedFields: fields))
                return false;
            if (Nullable.GetUnderlyingType(type) is { } underlying)
            {
                if (fields.Count != 2 || !NinoLayoutCore.Measure(view, underlying, NinoLayoutModel.Canonical, 0,
                        new List<NinoLayoutCore.Leaf>(), out int size, out _))
                    return false;
                absent.Add(baseOffset + fields[0].Value);
                absent.Add(baseOffset + fields[1].Value);
                absent.Add(size);
            }

            for (int i = 0, last = 0; i < fields.Count; i++)
            {
                int start = absent.Count;
                if (i > 0 && fields[i].Key == fields[i - 1].Key)
                    AddMoved(absent, last, 3, fields[i].Value - fields[i - 1].Value);
                else if (!AbsentValues(fields[i].Key, baseOffset + fields[i].Value, absent))
                    return false;
                last = start;
            }

            return true;
        }

        /// <summary>
        /// Adds the entries of <paramref name="entries"/> from <paramref name="start"/> on again, <paramref name="delta"/>
        /// bytes further: those of a field of the same type as the one before it, which an array of thousands of elements
        /// has as many of. An entry is <paramref name="width"/> numbers, all but the last of them offsets.
        /// </summary>
        private static void AddMoved(List<int> entries, int start, int width, int delta)
        {
            for (int i = 0, count = entries.Count - start; i < count; i++)
                entries.Add(entries[start + i] + (i % width == width - 1 ? 0 : delta));
        }

        /// <summary>Zeroes the values <paramref name="absent"/> (<see cref="Info.Absent"/>) lists whose flag is 0.</summary>
        internal static void ClearAbsent(int[] absent, ref byte value)
        {
            for (int i = 0; i < absent.Length; i += 3)
                if (Unsafe.Add(ref value, absent[i]) == 0)
                    NinoMask.Zero(ref Unsafe.Add(ref value, absent[i + 1]), absent[i + 2]);
        }

        /// <summary>0xFF for the bytes of <paramref name="wire"/>'s leaves, 0 for padding; null without padding.</summary>
        private static byte[] PaddingMask(List<NinoLayoutCore.Leaf> wire, int wireSize)
        {
            var mask = new byte[wireSize];
            foreach (var leaf in wire)
                for (int i = 0; i < leaf.Size; i++)
                    mask[leaf.Offset + i] = 0xFF;
            return Array.IndexOf(mask, (byte)0) >= 0 ? mask : null;
        }

        /// <summary>
        /// <see cref="Info.Map"/> and <see cref="Info.Resized"/> of a layout that is not canonical: leaves contiguous
        /// in both layouts merged into runs, integers of another width apart.
        /// </summary>
        private static void MapLeaves(List<NinoLayoutCore.Leaf> wire, List<NinoLayoutCore.Leaf> memory, Info info)
        {
            var runs = new List<int>();
            var resized = new List<int>();
            for (int i = 0; i < wire.Count; i++)
            {
                if (wire[i].Size != memory[i].Size)
                {
                    resized.Add(memory[i].Offset);
                    resized.Add(memory[i].Size);
                    resized.Add(wire[i].Offset);
                    resized.Add(wire[i].Size);
                    resized.Add(memory[i].Signed ? 1 : 0);
                    continue;
                }

                int n = runs.Count;
                if (n != 0 && runs[n - 3] + runs[n - 1] == memory[i].Offset &&
                    runs[n - 2] + runs[n - 1] == wire[i].Offset)
                {
                    runs[n - 1] += wire[i].Size;
                    continue;
                }

                runs.Add(memory[i].Offset);
                runs.Add(wire[i].Offset);
                runs.Add(wire[i].Size);
            }

            info.Map = runs.ToArray();
            if (resized.Count != 0)
                info.Resized = resized.ToArray();
        }

        private static bool Resizable(int size) => size == 2 || size == 4 || size == 8;

        /// <summary>The size in memory of a leaf of <paramref name="type"/> on this runtime; 0 for a struct of fields.</summary>
        private static int LeafSize(Type type)
        {
            var leaf = default(RuntimeView).Leaf(type);
            if (leaf == NinoLeaf.Vector)
                return VectorLayout(type, false, out int size, out _) ? size : 0;
            return NinoLayoutCore.SizeOf(leaf, IntPtr.Size);
        }

        /// <summary>Why reading the instance fields of an unmanaged struct is safe after trimming and under NativeAOT.</summary>
        internal const string FieldsJustification =
            "Reads the instance fields of a struct the program uses. ILLink keeps every instance field of a struct " +
            "with sequential or explicit layout (the fields make up its size) and removes fields only from " +
            "auto-layout structs, storage included, so reflection describes the runtime layout. NativeAOT keeps " +
            "field metadata only when asked: generated code asks ([DynamicDependency] in the registry) for every " +
            "struct it names. For another struct the fields read as missing, the measured size does not match " +
            "Unsafe.SizeOf<T>() and the value is copied as it lies in memory, as on any reflection failure here.";

        /// <summary>
        /// The runtime's view of a type for <see cref="NinoLayoutCore"/>; with <see cref="Canonical"/>, the canonical
        /// layout's: <c>DateTimeOffset</c> as the fields of .NET 10, whatever this runtime declares. With
        /// <see cref="FieldsOf"/>, of that struct only: every struct it holds is one block, as long and as aligned as this
        /// runtime has it (<see cref="LongerThanItsFields"/>).
        /// </summary>
        private struct RuntimeView : INinoLayoutView<Type>
        {
            public bool Canonical;
            public Type FieldsOf;

            public bool IsAutoPrimitive(Type type) => type.IsPrimitive || type.IsEnum || type.IsPointer;

            public bool TryGetVector(Type type, out int size, out int align) =>
                VectorIndex(type) < 0 ? RuntimeLayout(type, out size, out align)
                : VectorLayout(type, Canonical, out size, out align);

            public NinoLeaf Leaf(Type type)
            {
                if (type.IsEnum)
                    type = Enum.GetUnderlyingType(type);
                if (type == typeof(decimal))
                    return NinoLeaf.Decimal;
                if (type == typeof(DateTime))
                    return NinoLeaf.DateTime;
                if (type == typeof(TimeSpan))
                    return NinoLeaf.Size8;
                if (type == typeof(Guid))
                    return NinoLeaf.Guid;
                if (type == typeof(IntPtr))
                    return NinoLeaf.SignedPointer;
                if (type.IsPointer || type == typeof(UIntPtr))
                    return NinoLeaf.Pointer;
                if (VectorIndex(type) >= 0)
                    return NinoLeaf.Vector;
                // By name: the netstandard2.1 build names no Int128. Without a known alignment (the probe failed), its
                // two ulongs (8-byte aligned), as before.
                if (Int128Align > 0 && type.Assembly == typeof(object).Assembly &&
                    (type.FullName == "System.Int128" || type.FullName == "System.UInt128"))
                    return NinoLeaf.Int128;
                switch (Type.GetTypeCode(type))
                {
                    case TypeCode.Boolean:
                    case TypeCode.Byte:
                    case TypeCode.SByte:
                        return NinoLeaf.Size1;
                    case TypeCode.Char:
                    case TypeCode.Int16:
                    case TypeCode.UInt16:
                        return NinoLeaf.Size2;
                    case TypeCode.Int32:
                    case TypeCode.UInt32:
                    case TypeCode.Single:
                        return NinoLeaf.Size4;
                    case TypeCode.Int64:
                    case TypeCode.UInt64:
                    case TypeCode.Double:
                        return NinoLeaf.Size8;
                }

                return !type.IsValueType || type.IsPrimitive ? NinoLeaf.Unsupported
                    : FieldsOf == null || FieldsOf == type ? NinoLeaf.None : NinoLeaf.Vector;
            }

            [UnconditionalSuppressMessage("Trimming", "IL2070", Justification = FieldsJustification)]
            public bool TryGetFields(Type type, List<KeyValuePair<Type, int>> fields, out LayoutKind kind, out int pack,
                out int minSize, out int repeats)
            {
                repeats = 1;
                if (Canonical && type == typeof(DateTimeOffset))
                {
                    // .NET 10's fields (.NET 8, .NET Framework and Mono have a short for the minutes).
                    kind = LayoutKind.Auto;
                    pack = minSize = 0;
                    fields.Add(new KeyValuePair<Type, int>(typeof(DateTime), -1));
                    fields.Add(new KeyValuePair<Type, int>(typeof(int), -1));
                    return true;
                }

                var layout = type.StructLayoutAttribute;
                kind = layout?.Value ?? LayoutKind.Sequential;
                pack = layout != null && layout.Pack > 0 ? layout.Pack : 0;
                minSize = layout?.Size ?? 0;
                var declared = type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                foreach (var field in declared)
                    fields.Add(new KeyValuePair<Type, int>(NinoReflection.LayoutFieldType(field),
                        kind == LayoutKind.Explicit ? (int)Marshal.OffsetOf(type, field.Name) : -1));
                if (declared.Length == 0 && BufferElement(type) is { } element)
                    fields.Add(new KeyValuePair<Type, int>(element, -1));
                repeats = RepeatsOf(type, fields.Count == 1 ? fields[0].Key : null);
                return repeats > 0;
            }
        }

#if NET8_0_OR_GREATER
        private const bool HasInlineArrays = true;
#else
        /// <summary>
        /// Whether this runtime has inline arrays (.NET 8 and later): a library may declare the attribute for itself, and
        /// elsewhere it changes nothing.
        /// </summary>
        private static readonly bool HasInlineArrays =
            typeof(object).Assembly.GetType(NinoLayoutCore.InlineArrayAttribute) != null;
#endif

        /// <summary><see cref="NinoLayoutCore.RepeatsOf"/> on this runtime.</summary>
        private static int RepeatsOf(Type type, Type field) => NinoLayoutCore.RepeatsOf(type, field, HasInlineArrays);

        /// <summary>
        /// The element type of a <c>fixed</c> buffer from the struct the compiler made for it, where reflection shows no
        /// field of that struct: NativeAOT keeps those of the types generated code names, and C# has no name for this one.
        /// The attribute of the field it was made for tells it too. Null for every other type.
        /// </summary>
        [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = FieldsJustification)]
        internal static Type BufferElement(Type type) =>
            type.Name.EndsWith(NinoLayoutCore.BufferSuffix, StringComparison.Ordinal)
                ? type.DeclaringType?.GetField(type.Name.Substring(1, type.Name.Length - NinoLayoutCore.BufferSuffix.Length - 1),
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                    ?.GetCustomAttribute<FixedBufferAttribute>()?.ElementType
                : null;
    }

    /// <summary>
    /// Whether NativeAOT compiled this code. It folds no field of <see cref="NinoLayout{T}"/>, so what a type does not
    /// need stays in each of its reads and writes: 338 instructions to write one raw value, 44 without the clearing of
    /// padding most types have not. There the rare parts are calls. A field of a class that has nothing else: NativeAOT
    /// computes it while it compiles, and the JIT folds it as it imports the test, where .NET 8 left calls of
    /// <see cref="RuntimeFeature"/>'s property in the write of a struct with padding.
    /// </summary>
    internal static class NinoCompiler
    {
#if NET8_0_OR_GREATER
        internal static readonly bool AheadOfTime = !RuntimeFeature.IsDynamicCodeCompiled;
#else
        internal static bool AheadOfTime => false;
#endif
    }

    /// <summary>
    /// Canonical layout of <typeparamref name="T"/> (see <see cref="NinoLayout"/>). The flags are JIT-time constants:
    /// on runtimes where the layout is canonical and the type has no padding, raw writes cost nothing extra.
    /// </summary>
    internal static class NinoLayout<T>
    {
        internal static readonly NinoLayout.Info Info = RuntimeHelpers.IsReferenceOrContainsReferences<T>()
            ? new NinoLayout.Info { Size = 0 }
            : NinoLayout.Get(typeof(T), Unsafe.SizeOf<T>());

        /// <summary>Whether values can be copied as raw memory on this runtime.</summary>
        public static readonly bool IsCanonical = Info.Canonical;

        /// <summary>
        /// Whether <typeparamref name="T"/> is or holds <c>Vector&lt;T&gt;</c>: its converted paths throw
        /// <see cref="NotSupportedException"/>, so code that writes it without the resolver (a hand-made
        /// <see cref="UnmanagedFormatter{T}"/>, <see cref="Writer.WriteValue{T}"/>) is refused as the resolver refuses it.
        /// A JIT-time constant, false for every other type and folded away on canonical ones; the throw is never in this
        /// initializer, which Mono runs when a method naming the class is compiled.
        /// </summary>
        private static readonly bool HoldsHostSizedVector = Info.HostSizedVector;

        /// <summary>
        /// Whether <typeparamref name="T"/> is or holds a struct whose layout is not known
        /// (<see cref="NinoLayout.Info.Unknown"/>): its converted paths throw, as <see cref="HoldsHostSizedVector"/>'s.
        /// </summary>
        private static readonly bool HoldsUnknown = Info.Unknown != null;

        /// <summary>
        /// In <see cref="NinoSettings.Untrusted"/> mode, the fields of <typeparamref name="T"/> with invalid values
        /// (<see cref="NinoLayout.ValueChecks"/>: offset and kind pairs in the wire layout); null otherwise, and for a
        /// type without such fields. Declared before <see cref="CopiesAsIs"/>, which reads it.
        /// </summary>
        internal static readonly NinoValueChecks Checks = NinoLimits.Untrusted && typeof(T) != typeof(bool) &&
                                                !RuntimeHelpers.IsReferenceOrContainsReferences<T>()
            ? NinoLayout.ValueChecks(typeof(T), Unsafe.SizeOf<T>(), Info.Canonical ? Info.Absent : null)
            : null;

        // Conversion can discard the wire padding, so check nullable fields before moving their bytes.
        private static readonly NinoValueChecks WireSlotChecks = NinoLimits.Untrusted && !Info.Canonical && Info.Absent != null
            ? NinoLayout.WithSlots(new List<int>(), Info.Absent)
            : null;

        /// <summary>
        /// Whether values are read as their bytes, one (<see cref="Read"/>) or a block of them (arrays, lists): canonical,
        /// not a <c>bool</c>, whose byte is checked (0 or 1), and without <see cref="Checks"/>. The read paths test this field where they tested
        /// <see cref="IsCanonical"/> and take their other path for the rest, so the check costs the other types nothing,
        /// not even code to fold (in a large method the inliner counts that too).
        /// </summary>
        internal static readonly NinoReadCheck Check = !Info.Canonical ? NinoReadCheck.Separate
            : typeof(T) == typeof(bool) ? NinoReadCheck.Fused
            : Checks != null ? NinoReadCheck.Separate : NinoReadCheck.None;

        internal static readonly bool CopiesAsIs = Check == NinoReadCheck.None;


        private static readonly NinoMask Mask = Info.Mask == null && Info.Absent == null
            ? null
            : NinoMask.Create(Info.Mask ?? NinoMask.Whole(Info.Size), Info.Absent);

        /// <summary>
        /// Whether the canonical layout has bytes cleared on write: padding, or the values of <c>Nullable</c> fields
        /// without one (<see cref="Info.Absent"/>). Paths that copy values as they lie in memory take the masked copy
        /// for these types.
        /// </summary>
        public static readonly bool HasPadding = Mask != null;

        /// <summary>Size of a value on the wire.</summary>
        public static readonly int WireSize = Info.Size;

        /// <summary>Wire size, as a JIT-time constant on runtimes with the canonical layout.</summary>
        public static int Size
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => IsCanonical ? Unsafe.SizeOf<T>() : WireSize;
        }

        /// <summary>Clears the padding of <paramref name="count"/> consecutive wire values.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ClearPadding(ref byte destination, int count = 1)
        {
            if (!HasPadding)
                return;
            if (NinoCompiler.AheadOfTime)
                ClearApart(ref destination, count);
            else
                ClearInline(ref destination, count);
        }

        // For a compiler that folds none of the fields below (NinoCompiler.AheadOfTime).
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ClearApart(ref byte destination, int count) => ClearInline(ref destination, count);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ClearInline(ref byte destination, int count)
        {
            // A single value with at most four padding runs and two Nullable fields (a struct of a few T? fields):
            // constant stores and tests, inlined. Mask.Clear's loops over the tables took 9.6 ns for a 40-byte
            // struct of an int, a long? and a double?, against 3.3 for MemoryPack's copy (local, AVX-512 Xeon).
            if (count == 1 && GapCount <= 4 && AbsentCount <= 2)
            {
                if (GapCount > 0)
                    NinoMask.Zero(ref Unsafe.Add(ref destination, Gap0Offset), Gap0Length);
                if (GapCount > 1)
                    NinoMask.Zero(ref Unsafe.Add(ref destination, Gap1Offset), Gap1Length);
                if (GapCount > 2)
                    NinoMask.Zero(ref Unsafe.Add(ref destination, Gap2Offset), Gap2Length);
                if (GapCount > 3)
                    NinoMask.Zero(ref Unsafe.Add(ref destination, Gap3Offset), Gap3Length);
                // Outer before inner (Info.Absent): an outer value cleared clears an inner flag before its test.
                if (AbsentCount > 0 && Unsafe.Add(ref destination, Absent0Flag) == 0)
                    NinoMask.Zero(ref Unsafe.Add(ref destination, Absent0Value), Absent0Size);
                if (AbsentCount > 1 && Unsafe.Add(ref destination, Absent1Flag) == 0)
                    NinoMask.Zero(ref Unsafe.Add(ref destination, Absent1Value), Absent1Size);
                return;
            }

            Mask.Clear(ref destination, count);
        }

        // The first four padding runs and two Nullable values, as JIT-time constants for single values.
        private static readonly int GapCount = Mask == null ? 0 : Mask.Gaps.Length / 2;
        private static readonly int Gap0Offset = GapCount > 0 ? Mask.Gaps[0] : 0;
        private static readonly int Gap0Length = GapCount > 0 ? Mask.Gaps[1] : 0;
        private static readonly int Gap1Offset = GapCount > 1 ? Mask.Gaps[2] : 0;
        private static readonly int Gap1Length = GapCount > 1 ? Mask.Gaps[3] : 0;
        private static readonly int Gap2Offset = GapCount > 2 ? Mask.Gaps[4] : 0;
        private static readonly int Gap2Length = GapCount > 2 ? Mask.Gaps[5] : 0;
        private static readonly int Gap3Offset = GapCount > 3 ? Mask.Gaps[6] : 0;
        private static readonly int Gap3Length = GapCount > 3 ? Mask.Gaps[7] : 0;
        private static readonly int AbsentCount = Info.Absent == null ? 0 : Info.Absent.Length / 3;
        private static readonly int Absent0Flag = AbsentCount > 0 ? Info.Absent[0] : 0;
        private static readonly int Absent0Value = AbsentCount > 0 ? Info.Absent[1] : 0;
        private static readonly int Absent0Size = AbsentCount > 0 ? Info.Absent[2] : 0;
        private static readonly int Absent1Flag = AbsentCount > 1 ? Info.Absent[3] : 0;
        private static readonly int Absent1Value = AbsentCount > 1 ? Info.Absent[4] : 0;
        private static readonly int Absent1Size = AbsentCount > 1 ? Info.Absent[5] : 0;

        /// <summary>
        /// Copies <paramref name="count"/> canonical values to the wire, padding cleared in the same pass (masking
        /// after a block copy would reload freshly stored bytes and stall on store forwarding). The destination is
        /// reserved by the caller, so the size fits an int: not checked again.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void CopyToWire(ref byte destination, ref byte source, int count)
        {
            if (HasPadding)
                Mask.Copy(ref destination, ref source, count);
            else
                NinoUnsafe.Copy(ref destination, ref source, (uint)count * (uint)Unsafe.SizeOf<T>());
        }

        /// <summary>Writes <paramref name="count"/> as an <c>int32</c>, then <see cref="CopyToWire"/>s the values.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteLengthPrefixed(ref byte destination, ref byte source, int count)
        {
            NinoUnsafe.Write(ref destination, count);
            if (count != 0)
                CopyToWire(ref Unsafe.Add(ref destination, NinoWire.LengthSize), ref source, count);
        }

        /// <summary>Writes <paramref name="value"/> in its wire layout (<see cref="Size"/> bytes).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write(ref byte destination, in T value)
        {
            if (IsCanonical)
            {
                NinoUnsafe.WriteIn(ref destination, in value);
                ClearPadding(ref destination);
            }
            else if (NinoCompiler.AheadOfTime)
            {
                WriteApart(ref destination, in value);
            }
            else
            {
                WriteConverted(ref destination, value);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteApart(ref byte destination, in T value) => WriteConverted(ref destination, value);

#if !NET8_0_OR_GREATER
        // A noncanonical NinoNullable<T> is still a raw struct. Its layout map can feed the existing byte
        // permutation kernel in both directions when every field keeps its width and there are no nested slots
        // to clean. Readers with value checks keep the checked conversion path.
        internal static bool CanPermuteNullable =>
            NullablePermutation.Applies && NinoKernelHook.HasPermute;

        private static class NullablePermutation
        {
            internal static readonly bool Applies = !IsCanonical && !HoldsHostSizedVector && !HoldsUnknown &&
                typeof(T).IsGenericType && typeof(T).GetGenericTypeDefinition() == typeof(NinoNullable<>) &&
                Info.Map != null && Info.Absent == null && Info.Resized == null &&
                WireSize is > 0 and <= 64 && Unsafe.SizeOf<T>() <= 64;

            internal static class Tables
            {
                internal static readonly IntPtr ToWire =
                    NinoKernelHook.Table(Info.Map, WireSize, Unsafe.SizeOf<T>(), toWire: true);
                internal static readonly IntPtr ToMemory =
                    NinoKernelHook.Table(Info.Map, WireSize, Unsafe.SizeOf<T>(), toWire: false);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static bool TryPermuteNullable(ref byte source, ref byte destination, int count, bool toWire)
        {
            int memorySize = Unsafe.SizeOf<T>();
            int sourceStride = toWire ? memorySize : WireSize;
            int destinationStride = toWire ? WireSize : memorySize;
            nint distance = Unsafe.ByteOffset(ref source, ref destination);
            if ((long)distance > -(long)count * destinationStride && (long)distance < (long)count * sourceStride)
                return false;

            return NinoKernelHook.TryPermute(ref source, sourceStride, ref destination, destinationStride,
                toWire ? NullablePermutation.Tables.ToWire : NullablePermutation.Tables.ToMemory, count);
        }
#endif

        // Its own method: taking the parameter's address in Write, even on a branch the JIT folds away, makes every
        // inlined caller pass the value through a stack temporary.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WriteConverted(ref byte destination, in T value)
        {
            if (HoldsHostSizedVector)
                NinoReflection.RefuseHostSizedVector(typeof(T));
            if (HoldsUnknown)
                NinoThrow.UnknownLayout(typeof(T), Info.Unknown);
            NinoLayout.Convert(Info, ref Unsafe.As<T, byte>(ref Unsafe.AsRef(in value)), ref destination, true);
        }

        /// <summary>Reads a value stored in its wire layout (a <c>bool</c> other than 0 or 1 is invalid data).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static T Read(ref byte source) =>
            CopiesAsIs ? NinoUnsafe.Read<T>(ref source)
            : typeof(T) == typeof(bool) ? ReadBool(ref source)
            : NinoCompiler.AheadOfTime ? ReadApart(ref source)
            : ReadConverted(ref source);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static T ReadApart(ref byte source) => ReadConverted(ref source);

        // A bool's byte is checked (0 or 1), which the other types never pay for. Inlined, only the throw is a call: a
        // call per value kept registers, and the vectors of the run around it, across it.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static T ReadBool(ref byte source)
        {
            bool value = NinoUnsafe.CheckedBool(source);
            return Unsafe.As<bool, T>(ref value);
        }

        // Its own method, as WriteConverted: where CopiesAsIs does not fold (Tier0, Mono, IL2CPP), a local whose
        // address is taken here would be one in every inlined caller.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static T ReadConverted(ref byte source)
        {
            if (HoldsHostSizedVector)
                NinoReflection.RefuseHostSizedVector(typeof(T));
            if (HoldsUnknown)
                NinoThrow.UnknownLayout(typeof(T), Info.Unknown);
            T value = default;
            if (Info.Canonical)
                value = NinoUnsafe.Read<T>(ref source);
            else
            {
                if (WireSlotChecks != null)
                    NinoLayout.Check(WireSlotChecks, ref source, 1, 0, typeof(T));
                NinoLayout.Convert(Info, ref Unsafe.As<T, byte>(ref value), ref source, false);
            }
            if (Checks != null)
                NinoLayout.Check(Checks, ref Unsafe.As<T, byte>(ref value), 1, 0, typeof(T));
            return value;
        }
    }
}
