#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

// Linked into Nino.Generator, where a Nino.Core namespace would shadow its TypeNames.Core constant.
#if NINO_GENERATOR
namespace Nino.Generator.Generation
#else
namespace Nino.Core.Internal
#endif
{
    /// <summary>How a type is laid out when it is not a struct with fields of its own.</summary>
    internal enum NinoLeaf
    {
        /// <summary>Not a leaf: a struct laid out from its fields.</summary>
        None,

        /// <summary>A type that cannot be laid out (reference, pointer-sized where not supported...).</summary>
        Unsupported,

        /// <summary>1, 2 or 4 bytes aligned to their size (<c>bool</c>, <c>char</c>, <c>int</c>, <c>float</c>...).</summary>
        Size1,
        Size2,
        Size4,

        /// <summary>8 bytes aligned to the runtime's alignment of 8-byte primitives (<c>long</c>, <c>TimeSpan</c>...).</summary>
        Size8,

        /// <summary>
        /// <c>DateTime</c>: 8 bytes aligned to the runtime's alignment of it, which is not that of <c>long</c> on 32-bit
        /// x86 CoreCLR (an auto-layout struct as a field is aligned to 4 there, a <c>long</c> to 8). Only Nino.Core's view
        /// returns it; the generator's is <see cref="Size8"/>, which its 4-byte model aligns to 4 as well.
        /// </summary>
        DateTime,

        /// <summary><c>decimal</c>: 16 bytes aligned to the runtime's alignment of <c>decimal</c>.</summary>
        Decimal,

        /// <summary><c>Guid</c>: 16 bytes aligned to 4 (an int, two shorts and eight bytes).</summary>
        Guid,

        /// <summary><c>UIntPtr</c> and pointers: the runtime's pointer size (zero-extended to 8 bytes on the wire).</summary>
        Pointer,

        /// <summary>
        /// <c>IntPtr</c>: the runtime's pointer size, sign-extended to 8 bytes on the wire. Only Nino.Core's view
        /// returns it; the generator's is <see cref="Pointer"/>.
        /// </summary>
        SignedPointer,

        /// <summary>
        /// <c>Int128</c> and <c>UInt128</c>: 16 bytes aligned to the runtime's alignment of them (16 on .NET 8 and
        /// later, 8 on .NET 7). Only Nino.Core's view returns it; the generator treats a struct with one as not portable.
        /// </summary>
        Int128,

        /// <summary>
        /// A SIMD vector of fixed size (<c>Vector64&lt;T&gt;</c> to <c>Vector512&lt;T&gt;</c>), aligned per runtime: its
        /// size and alignment come from the view (<see cref="INinoLayoutView{TType}.TryGetVector"/>). Only Nino.Core's view
        /// returns it; the generator treats a struct with one as not portable. <c>Vector&lt;T&gt;</c>, 16, 32 or 64
        /// bytes by the CPU, is never serialized (NINO029, docs/spec/wire-format.md §3).
        /// </summary>
        Vector,
    }

    /// <summary>
    /// What <see cref="NinoLayoutCore"/> needs to know about a type: <c>System.Type</c> at run time,
    /// <c>ITypeSymbol</c> in the generator.
    /// </summary>
    internal interface INinoLayoutView<TType>
    {
        /// <summary>How the type is laid out if it is a leaf (enums are their underlying type).</summary>
        NinoLeaf Leaf(TType type);

        /// <summary>
        /// The instance fields of a struct, in declaration order, each with its explicit offset (or -1), and its
        /// layout. <paramref name="repeats"/> is how many values, one after the other, its one field stands for: the length of
        /// an <c>[InlineArray]</c>, the elements of a <c>fixed</c> buffer (a struct the compiler makes for the field), 1 for
        /// every other struct. False when the type is not a struct this view can describe.
        /// </summary>
        bool TryGetFields(TType type, List<KeyValuePair<TType, int>> fields, out LayoutKind kind, out int pack,
            out int minSize, out int repeats);

        /// <summary>
        /// Whether a field of the type is placed as a primitive by an auto layout (a primitive, an enum or a
        /// pointer), rather than as a struct (<see cref="NinoLayoutCore"/>, <see cref="NinoLayoutModel.AutoPointerSize"/>).
        /// </summary>
        bool IsAutoPrimitive(TType type);

        /// <summary>The size and alignment of a <see cref="NinoLeaf.Vector"/>; false when unknown.</summary>
        bool TryGetVector(TType type, out int size, out int align);
    }

    /// <summary>
    /// The layout rules of one runtime, as <see cref="NinoLayoutCore"/> models them: the alignments of 8-byte
    /// primitives, <c>decimal</c>, <c>Int128</c> and <c>DateTime</c> inside structs, the pointer size, and the
    /// pointer size of the auto-layout rule (0: auto-layout structs are not modeled).
    /// </summary>
    internal readonly struct NinoLayoutModel
    {
        /// <summary>Alignment of 8-byte primitives (<c>long</c>, <c>double</c>, <c>TimeSpan</c>).</summary>
        public readonly int LongAlign;

        /// <summary>Alignment of <c>decimal</c>.</summary>
        public readonly int DecimalAlign;

        /// <summary>Size and alignment of pointers, <c>nint</c> and <c>nuint</c>.</summary>
        public readonly int PointerSize;

        /// <summary>Alignment of <c>Int128</c> and <c>UInt128</c> (<see cref="NinoLeaf.Int128"/>).</summary>
        public readonly int Int128Align;

        /// <summary>Alignment of <c>DateTime</c> (<see cref="NinoLeaf.DateTime"/>).</summary>
        public readonly int DateTimeAlign;

        /// <summary>
        /// The pointer size of 64-bit CoreCLR's auto-layout rule (<see cref="NinoLayoutCore"/>'s PlaceAuto), by which
        /// an auto-layout struct with several fields is placed; 0 where such a struct is not modeled (Measure fails).
        /// </summary>
        public readonly int AutoPointerSize;

        /// <param name="dateTimeAlign">0 for <paramref name="longAlign"/>.</param>
        public NinoLayoutModel(int longAlign, int decimalAlign, int pointerSize, int int128Align = 16,
            int dateTimeAlign = 0, int autoPointerSize = 0)
        {
            LongAlign = longAlign;
            DecimalAlign = decimalAlign;
            PointerSize = pointerSize;
            Int128Align = int128Align;
            DateTimeAlign = dateTimeAlign > 0 ? dateTimeAlign : longAlign;
            AutoPointerSize = autoPointerSize;
        }

        /// <summary>
        /// The canonical layout, the wire format of raw structs: 64-bit CoreCLR's (8-byte primitives, <c>decimal</c>,
        /// <c>DateTime</c> and pointers at 8, <c>Int128</c> at 16, its auto-layout rule).
        /// </summary>
        public static NinoLayoutModel Canonical => new(8, 8, 8, 16, 8, 8);
    }

    /// <summary>
    /// The struct layout algorithm shared by the runtime (<c>NinoLayout</c>: the wire layout, and this runtime's memory
    /// layout to convert from) and the generator (<c>RawLayout</c>: whether a struct is laid out the same on every
    /// runtime), so both apply the same rules. This file is compiled into Nino.Core and linked into Nino.Generator.
    /// </summary>
    internal static class NinoLayoutCore
    {
        /// <summary>
        /// The most bytes a field may repeat over (1 MiB): what .NET loads an inline array with. A buffer has the same
        /// limit, so that the generator, which lays out code while it is typed, never lists a billion elements.
        /// </summary>
        public const int MaxRepeated = 1 << 20;

        /// <summary>
        /// How deep structs lie in each other: one that holds itself, which no runtime loads, is laid out by the
        /// generator while the code is typed, and would never end.
        /// </summary>
        public const int MaxNesting = 128;

        /// <summary>The attribute of an inline array, by the name the runtime finds it by: a library may declare its own.</summary>
        public const string InlineArrayAttribute = "System.Runtime.CompilerServices.InlineArrayAttribute";

        /// <summary>
        /// The end of the name of the struct the compiler makes for a <c>fixed</c> buffer, <c>&lt;X&gt;e__FixedBuffer</c> for
        /// the field <c>X</c>, which C# cannot write.
        /// </summary>
        public const string BufferSuffix = ">e__FixedBuffer";

        /// <summary>
        /// How many values the one field of <paramref name="type"/> stands for, back to back
        /// (<see cref="INinoLayoutView{TType}.TryGetFields"/>), as reflection tells it: the length of an
        /// <c>[InlineArray]</c>, or the elements of the struct the compiler makes for a <c>fixed</c> buffer, which only
        /// its size gives. 1 for every other struct; 0 for a buffer whose field reflection does not show, whose bytes
        /// would pass for padding. <paramref name="field"/> is the field's type, null unless the struct has one field;
        /// without <paramref name="inlineArrays"/> the runtime has none, and the attribute changes nothing.
        /// </summary>
        public static int RepeatsOf(Type type, Type? field, bool inlineArrays = true)
        {
            if (type.Name.EndsWith(BufferSuffix, StringComparison.Ordinal))
                return field == null ? 0 : type.StructLayoutAttribute!.Size / Type.GetTypeCode(field) switch
                {
                    TypeCode.Boolean or TypeCode.SByte or TypeCode.Byte => 1,
                    TypeCode.Char or TypeCode.Int16 or TypeCode.UInt16 => 2,
                    TypeCode.Int32 or TypeCode.UInt32 or TypeCode.Single => 4,
                    _ => 8,
                };
            return field != null && inlineArrays && InlineArrayLength(type) is > 0 and var length ? length : 1;
        }

        /// <summary>The length of an <c>[InlineArray]</c> struct; 0 for any other type.</summary>
        public static int InlineArrayLength(Type type)
        {
            foreach (var attribute in type.GetCustomAttributesData())
            {
                if (attribute.AttributeType.FullName == InlineArrayAttribute)
                    return (int)attribute.ConstructorArguments[0].Value!;
            }

            return 0;
        }

        /// <summary>A leaf of a laid out type: offset and size.</summary>
        public struct Leaf
        {
            public int Offset;
            public int Size;

            /// <summary>Whether the leaf is a signed integer extended by its sign where sizes differ (<c>nint</c>).</summary>
            public bool Signed;
        }

        /// <summary>
        /// The size of a leaf other than <see cref="NinoLeaf.Vector"/> (whose size the view gives), with pointers of
        /// <paramref name="pointerSize"/> bytes; 0 for <see cref="NinoLeaf.None"/> and <see cref="NinoLeaf.Unsupported"/>.
        /// </summary>
        public static int SizeOf(NinoLeaf leaf, int pointerSize)
        {
            switch (leaf)
            {
                case NinoLeaf.None:
                case NinoLeaf.Unsupported:
                    return 0;
                case NinoLeaf.Size1:
                    return 1;
                case NinoLeaf.Size2:
                    return 2;
                case NinoLeaf.Size4:
                    return 4;
                case NinoLeaf.Size8:
                case NinoLeaf.DateTime:
                    return 8;
                case NinoLeaf.Decimal:
                case NinoLeaf.Guid:
                case NinoLeaf.Int128:
                    return 16;
                case NinoLeaf.Pointer:
                case NinoLeaf.SignedPointer:
                    return pointerSize;
                default:
                    // The leaf as a number, not as the object the (string, object, string) overload boxes.
                    throw new System.ArgumentOutOfRangeException(nameof(leaf),
                        "leaf " + ((int)leaf).ToString(System.Globalization.CultureInfo.InvariantCulture) +
                        " has no size of its own");
            }
        }

        /// <summary>
        /// Lays out <paramref name="type"/> at <paramref name="baseOffset"/> under <paramref name="model"/>, collecting its
        /// leaves in field order, and optionally the offsets of its own fields in <paramref name="fieldOffsets"/>.
        /// An empty <paramref name="placedFields"/> receives the field types with their resolved offsets, a field that
        /// repeats (<see cref="INinoLayoutView{TType}.TryGetFields"/>) once per element, as the leaves are. An
        /// auto-layout struct with more than one field is laid out by the rule of 64-bit CoreCLR (<see cref="PlaceAuto"/>)
        /// when <see cref="NinoLayoutModel.AutoPointerSize"/> gives its pointer size, and not at all (false) when it is 0;
        /// neither is a field that repeats over more than <see cref="MaxRepeated"/> bytes, nor one inside more than
        /// <see cref="MaxNesting"/> structs (<paramref name="depth"/>, which no caller gives).
        /// </summary>
        public static bool Measure<TType, TView>(TView view, TType type, in NinoLayoutModel model, int baseOffset,
            List<Leaf> leaves, out int size, out int align, List<int>? fieldOffsets = null,
            List<KeyValuePair<TType, int>>? placedFields = null, int depth = 0)
            where TView : INinoLayoutView<TType>
        {
            var leafKind = view.Leaf(type);
            switch (leafKind)
            {
                case NinoLeaf.Unsupported:
                    size = align = 0;
                    return false;
                case NinoLeaf.None:
                    break;
                case NinoLeaf.Vector:
                    if (!view.TryGetVector(type, out int vectorSize, out int vectorAlign) || vectorSize <= 0 ||
                        vectorAlign <= 0)
                    {
                        size = align = 0;
                        return false;
                    }

                    return Add(vectorSize, vectorAlign, baseOffset, leaves, out size, out align);
                default:
                    int leafSize = SizeOf(leafKind, model.PointerSize);
                    int leafAlign = leafKind switch
                    {
                        NinoLeaf.Size8 => model.LongAlign,
                        NinoLeaf.DateTime => model.DateTimeAlign,
                        NinoLeaf.Decimal => model.DecimalAlign,
                        NinoLeaf.Guid => 4,
                        NinoLeaf.Int128 => model.Int128Align,
                        _ => leafSize, // 1, 2 and 4 bytes, pointers: their size
                    };
                    return Add(leafSize, leafAlign, baseOffset, leaves, out size, out align,
                        leafKind == NinoLeaf.SignedPointer);
            }

            size = align = 0;
            var fields = placedFields ?? new List<KeyValuePair<TType, int>>();
            if (depth > MaxNesting ||
                !view.TryGetFields(type, fields, out var kind, out int pack, out int minSize, out int repeats))
                return false;
            if (kind == LayoutKind.Auto && fields.Count > 1)
                return model.AutoPointerSize > 0 &&
                       PlaceAuto(view, fields, model, baseOffset, leaves, out size, out align, fieldOffsets,
                           placedFields != null, depth);
            if (pack <= 0)
                pack = int.MaxValue;

            int end = 0, first = leaves.Count;
            align = 1;
            for (int index = 0; index < fields.Count; index++)
            {
                var field = fields[index];
                int start = leaves.Count;
                if (!Measure(view, field.Key, model, 0, leaves, out int fieldSize, out int fieldAlign,
                        depth: depth + 1))
                    return false;
                fieldAlign = fieldAlign < pack ? fieldAlign : pack;
                int offset;
                if (kind == LayoutKind.Explicit)
                {
                    if (field.Value < 0)
                        return false;
                    offset = field.Value;
                }
                else
                {
                    offset = (end + fieldAlign - 1) / fieldAlign * fieldAlign;
                }

                fieldOffsets?.Add(offset);
                if (placedFields != null)
                    fields[index] = new KeyValuePair<TType, int>(field.Key, offset);

                for (int i = start; i < leaves.Count; i++)
                {
                    var leaf = leaves[i];
                    leaf.Offset += baseOffset + offset;
                    leaves[i] = leaf;
                }

                if (offset + fieldSize > end)
                    end = offset + fieldSize;
                if (fieldAlign > align)
                    align = fieldAlign;
            }

            size = (end + align - 1) / align * align;
            if (repeats > 1)
            {
                if (size > MaxRepeated / repeats)
                    return false;
                // CoreCLR's rule: the elements lie as far apart as one is long, in a struct as long as it is with one
                // element, times their number. The two differ for an element whose explicit Size is no multiple of its
                // alignment (7 bytes around an int: at 0, 7 and 14 of 24).
                int count = leaves.Count;
                for (int i = 1; i < repeats; i++)
                {
                    int offset = i * end;
                    for (int j = first; j < count; j++)
                    {
                        var leaf = leaves[j];
                        leaf.Offset += offset;
                        leaves.Add(leaf);
                    }

                    placedFields?.Add(new KeyValuePair<TType, int>(fields[0].Key, offset));
                }

                size *= repeats;
            }

            if (minSize > size)
                size = minSize;
            return size > 0;
        }

        /// <summary>
        /// The fields of an auto-layout struct placed as 64-bit CoreCLR places them (its type loader, and crossgen2's
        /// MetadataFieldLayoutAlgorithm.ComputeAutoFieldLayout, the same on .NET 8 and 10): the primitive fields first,
        /// by size from 8 bytes down to 1 and in declaration order within a size, each aligned to its size; then the
        /// struct fields in declaration order, each aligned to its own alignment. The struct is aligned to
        /// <see cref="NinoLayoutModel.AutoPointerSize"/> when it has a primitive field and to its fields' largest alignment
        /// otherwise, and where its fields end within <see cref="NinoLayoutModel.AutoPointerSize"/> bytes, to the least power of
        /// two that holds them instead: <c>(int, long)</c> is the long, then the int (16 bytes), <c>(byte, short)</c>
        /// the short, then the byte (4 bytes, aligned to 4), <c>(int, int, int)</c> 16 bytes. Leaves and
        /// <paramref name="fieldOffsets"/> stay in declaration order.
        /// </summary>
        private static bool PlaceAuto<TType, TView>(TView view, List<KeyValuePair<TType, int>> fields,
            in NinoLayoutModel model, int baseOffset, List<Leaf> leaves, out int size, out int align,
            List<int>? fieldOffsets, bool recordFields, int depth)
            where TView : INinoLayoutView<TType>
        {
            int autoPointerSize = model.AutoPointerSize;
            size = align = 0;
            int count = fields.Count;
            var own = new List<Leaf>[count];
            var sizes = new int[count];
            var aligns = new int[count];
            var primitive = new bool[count];
            int largest = 1;
            for (int i = 0; i < count; i++)
            {
                own[i] = new List<Leaf>();
                if (!Measure(view, fields[i].Key, model, 0, own[i], out sizes[i], out aligns[i], depth: depth + 1))
                    return false;
                primitive[i] = view.IsAutoPrimitive(fields[i].Key);
                int required = primitive[i] ? autoPointerSize : aligns[i];
                if (required > largest)
                    largest = required;
            }

            var offsets = new int[count];
            int end = PlacePrimitives(sizes, aligns, primitive, offsets);
            for (int i = 0; i < count; i++)
                if (!primitive[i])
                    Place(i);

            if (end > autoPointerSize)
            {
                align = largest;
            }
            else
            {
                align = 1;
                while (align < end)
                    align *= 2;
            }

            size = (end + align - 1) / align * align;
            for (int i = 0; i < count; i++)
            {
                fieldOffsets?.Add(offsets[i]);
                if (recordFields)
                    fields[i] = new KeyValuePair<TType, int>(fields[i].Key, offsets[i]);
                foreach (var leaf in own[i])
                    leaves.Add(new Leaf
                        { Offset = baseOffset + offsets[i] + leaf.Offset, Size = leaf.Size, Signed = leaf.Signed });
            }

            return size > 0;

            void Place(int i)
            {
                offsets[i] = end = (end + aligns[i] - 1) / aligns[i] * aligns[i];
                end += sizes[i];
            }
        }

        /// <summary>
        /// The first pass of 64-bit CoreCLR's auto layout (<see cref="PlaceAuto"/>): the fields marked
        /// <paramref name="primitive"/> placed from offset 0, by size from 8 bytes down to 1 and in declaration order
        /// within a size, each aligned to its alignment, their offsets written to <paramref name="offsets"/>. Returns
        /// where they end. The generator predicts with it which raw fields of a class lie in its memory as on the
        /// wire (a class's primitive fields are placed the same way after its references), for the flat bodies of
        /// #355, which a startup check then proves.
        /// </summary>
        public static int PlacePrimitives(int[] sizes, int[] aligns, bool[] primitive, int[] offsets)
        {
            int end = 0;
            for (int primitiveSize = 8; primitiveSize >= 1; primitiveSize >>= 1)
                for (int i = 0; i < sizes.Length; i++)
                    if (primitive[i] && sizes[i] == primitiveSize)
                    {
                        offsets[i] = end = (end + aligns[i] - 1) / aligns[i] * aligns[i];
                        end += sizes[i];
                    }

            return end;
        }

        private static bool Add(int leafSize, int leafAlign, int baseOffset, List<Leaf> leaves, out int size,
            out int align, bool signed = false)
        {
            size = leafSize;
            align = leafAlign;
            leaves.Add(new Leaf { Offset = baseOffset, Size = leafSize, Signed = signed });
            return true;
        }
    }
}
