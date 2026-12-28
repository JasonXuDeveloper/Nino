using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Nino.Core.Internal;

namespace Nino.Codegen.Model
{
    /// <summary>
    /// The canonical layout (wire-format spec §5.2) of a type of the loaded assembly, by Nino.Core's own algorithm
    /// (<see cref="NinoLayoutCore"/>, linked source) under <see cref="NinoLayoutModel.Canonical"/>, as Nino.Core's
    /// wire layout: what a layout does not publish (a raw type's alignment, which a <c>T?</c> element's stride
    /// depends on), and the text it would publish for a raw type no layout describes.
    /// </summary>
    internal static class CanonicalLayout
    {
        /// <summary>
        /// An instance field of a struct, by the name a layout publishes, with its <c>[FieldOffset]</c> (or -1) and,
        /// where its memory cannot be known here, what it is.
        /// </summary>
        public readonly record struct Field(string Name, Type Type, int Offset = -1, string? Problem = null);

        /// <summary>The canonical alignment of <paramref name="type"/>; 0 when it has no canonical layout.</summary>
        public static int Align(Type type) => Measure(type, null, out _, out int align) ? align : 0;

        private static bool Measure(Type type, List<int>? offsets, out int size, out int align) =>
            NinoLayoutCore.Measure(default(View), type, NinoLayoutModel.Canonical, 0, new List<NinoLayoutCore.Leaf>(),
                out size, out align, offsets);

        /// <summary>
        /// The raw encoding of <paramref name="type"/> as the generator publishes it (its <c>RawLayout.Describe</c>):
        /// its size, and the fields of a struct at their offsets; <c>raw</c> alone when they are not known, or there
        /// are none (an empty struct is one byte).
        /// </summary>
        public static string Describe(Type type)
        {
            var text = new StringBuilder();
            return Unknown(type) == null && Describe(type, text) ? text.ToString() : "raw";
        }

        private static bool Describe(Type type, StringBuilder text)
        {
            var offsets = new List<int>();
            if (!Measure(type, offsets, out int size, out _))
                return false;
            text.Append("raw(").Append(size.ToString(CultureInfo.InvariantCulture)).Append(')');
            var leaf = default(View).Leaf(type);
            if (leaf == NinoLeaf.Int128)
                offsets = new List<int> { 0, 8 };
            else if (leaf != NinoLeaf.None)
                return true;
            var fields = Fields(type);
            if (fields.Count == 0)
                return false;
            for (int i = 0; i < fields.Count; i++)
            {
                text.Append(i == 0 ? '{' : ',').Append(fields[i].Name).Append(':');
                if (i == 0 && CodegenModel.Generic(type) == CodegenModel.NinoNullable)
                {
                    // The first byte of the T it is declared as; the others are zero.
                    text.Append("System.Boolean@0:raw(1)");
                    continue;
                }

                var element = ElementOf(fields[i].Type);
                text.Append(TypeNames.Runtime(element)).Append('@')
                    .Append(offsets[i].ToString(CultureInfo.InvariantCulture)).Append(':');
                if (!Describe(element, text))
                    return false;
                int count = element != fields[i].Type
                    ? NinoLayoutCore.RepeatsOf(fields[i].Type, element)
                    : NinoLayoutCore.InlineArrayLength(type);
                if (count > 0)
                    text.Append('*').Append(count.ToString(CultureInfo.InvariantCulture));
            }

            text.Append('}');
            return true;
        }

        /// <summary>
        /// The type of the values of a field: a fixed-size buffer's elements, where the field is of the struct the
        /// compiler makes for them, else the field's own (an inline array's field is declared as one of its values).
        /// </summary>
        public static Type ElementOf(Type field) =>
            field.Name.EndsWith(NinoLayoutCore.BufferSuffix, StringComparison.Ordinal) ? Fields(field)[0].Type : field;

        /// <summary>
        /// What <paramref name="type"/> is when its memory is not that of its fields one after the other, which is all
        /// a layout publishes, or null: a SIMD vector, or a struct holding one.
        /// </summary>
        public static string? Unknown(Type type)
        {
            var leaf = default(View).Leaf(type);
            if (leaf != NinoLeaf.None)
                return leaf == NinoLeaf.Vector ? "a SIMD vector" : null;
            foreach (var field in Fields(type))
            {
                string? problem = field.Problem ?? Unknown(field.Type) ??
                                  (default(View).Leaf(field.Type) == NinoLeaf.None && Fields(field.Type).Count == 0
                                      ? "an empty struct"
                                      : null);
                if (problem != null)
                    return $"a struct holding {field.Name}, {problem}";
            }

            return null;
        }

        /// <summary>Whether <paramref name="type"/> is a value without references: C#'s unmanaged types, <c>Vector&lt;T&gt;</c> aside.</summary>
        public static bool IsUnmanaged(Type type) => !type.IsGenericParameter && default(View).Leaf(type) switch
        {
            NinoLeaf.Unsupported => false,
            NinoLeaf.None => Fields(type).All(f => IsUnmanaged(f.Type)),
            _ => true,
        };

        /// <summary>The type of the field a layout publishes as <paramref name="name"/>, or null.</summary>
        public static Type? FieldType(Type type, string name)
        {
            foreach (var field in Fields(type))
                if (field.Name == name)
                    return field.Type;
            return null;
        }

        /// <summary>The instance fields of a struct, in declaration order, an auto-property's under the property's name.</summary>
        public static IReadOnlyList<Field> Fields(Type type)
        {
            if (Known(type) is { } known)
                return known;
            const string backing = ">k__BackingField";
            var fields = new List<Field>();
            foreach (var field in type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                var attributes = field.GetCustomAttributesData();
                string name = field.Name;
                if (name.StartsWith('<') && name.EndsWith(backing, StringComparison.Ordinal))
                    name = name.Substring(1, name.Length - 1 - backing.Length);
                var offset = attributes.FirstOrDefault(a =>
                    a.AttributeType.FullName == "System.Runtime.InteropServices.FieldOffsetAttribute");
                fields.Add(new Field(name, field.FieldType,
                    offset == null ? -1 : (int)offset.ConstructorArguments[0].Value!,
                    name is "_dummy" or "_dummyPrimitive" && Has(type.Assembly.GetCustomAttributesData(),
                        "System.Runtime.CompilerServices.ReferenceAssemblyAttribute")
                        ? "what its reference assembly has in place of its private fields"
                        : null));
            }

            return fields;
        }

        /// <summary>
        /// The fields of the .NET structs a layout publishes by their canonical names, which a runtime declares its own
        /// way (.NET 8's <c>DateTimeOffset</c> holds a short) and a reference assembly does not have.
        /// </summary>
        private static Field[]? Known(Type type)
        {
            Type Core(string name) => type.BaseType!.Assembly.GetType(name)!;
            Type Argument(int index) => type.GetGenericArguments()[index];
            return (CodegenModel.Generic(type) ?? type.FullName) switch
            {
                CodegenModel.Nullable => new Field[] { new("hasValue", Core("System.Boolean")), new("value", Argument(0)) },
                CodegenModel.NinoNullable => new Field[] { new("hasValue", Argument(0)), new("value", Argument(0)) },
                CodegenModel.Pair => new Field[] { new("key", Argument(0)), new("value", Argument(1)) },
                "System.Numerics.Complex" => Two("m_real", "m_imaginary", "System.Double"),
                "System.Range" => Two("Start", "End", "System.Index"),
                "System.Int128" or "System.UInt128" => Two("_lower", "_upper", "System.UInt64"),
                "System.DateTimeOffset" => new Field[]
                {
                    new("dateTime", Core("System.DateTime")), new("offsetMinutes", Core("System.Int32")),
                },
                _ => null,
            };

            Field[] Two(string first, string second, string name) =>
                new Field[] { new(first, Core(name)), new(second, Core(name)) };
        }

        private static bool Has(IEnumerable<CustomAttributeData> attributes, string name) =>
            attributes.Any(a => a.AttributeType.FullName == name);

        /// <summary><see cref="INinoLayoutView{TType}"/> over the types of a MetadataLoadContext.</summary>
        private struct View : INinoLayoutView<Type>
        {
            public NinoLeaf Leaf(Type type)
            {
                if (type.IsEnum)
                    type = type.GetEnumUnderlyingType();
                if (type.IsPointer || type.IsFunctionPointer)
                    return NinoLeaf.Pointer;
                if (VectorSize(type) > 0)
                    return NinoLeaf.Vector;
                if (CodegenModel.PrimitiveOf(type) is { } primitive)
                    return primitive switch
                    {
                        PrimitiveKind.Decimal => NinoLeaf.Decimal,
                        PrimitiveKind.Guid => NinoLeaf.Guid,
                        PrimitiveKind.DateTime => NinoLeaf.DateTime,
                        PrimitiveKind.I128 or PrimitiveKind.U128 => NinoLeaf.Int128,
                        PrimitiveKind.NInt => NinoLeaf.SignedPointer,
                        PrimitiveKind.NUInt => NinoLeaf.Pointer,
                        _ => CodegenModel.PrimitiveSize(primitive) switch
                        {
                            1 => NinoLeaf.Size1,
                            2 => NinoLeaf.Size2,
                            4 => NinoLeaf.Size4,
                            _ => NinoLeaf.Size8,
                        },
                    };
                if (type.FullName == "System.Index")
                    return NinoLeaf.Size4;
                // Vector<T> and reference types have no canonical layout.
                return type.IsValueType && !CodegenModel.IsHostSizedVector(type) ? NinoLeaf.None : NinoLeaf.Unsupported;
            }

            public bool TryGetFields(Type type, List<KeyValuePair<Type, int>> fields, out LayoutKind kind, out int pack,
                out int minSize, out int repeats)
            {
                foreach (var field in Fields(type))
                    fields.Add(new KeyValuePair<Type, int>(field.Type, field.Offset));
                repeats = NinoLayoutCore.RepeatsOf(type, fields.Count == 1 ? fields[0].Key : null);
                var layout = Known(type) == null ? type.StructLayoutAttribute : null;
                // Value tuples and DateTimeOffset are auto; a reference assembly says sequential.
                kind = CodegenModel.IsValueTuple(type) || type.FullName == "System.DateTimeOffset"
                    ? LayoutKind.Auto
                    : layout?.Value ?? LayoutKind.Sequential;
                pack = layout?.Pack > 0 ? layout.Pack : 0;
                minSize = layout?.Size ?? 0;
                return true;
            }

            public bool IsAutoPrimitive(Type type) =>
                type.IsPrimitive || type.IsEnum || type.IsPointer || type.IsFunctionPointer;

            public bool TryGetVector(Type type, out int size, out int align)
            {
                // x64 CoreCLR's: each aligned to its size.
                size = align = VectorSize(type);
                return size > 0;
            }

            private static int VectorSize(Type type) =>
                type.IsGenericType && type.Namespace == "System.Runtime.Intrinsics"
                    ? type.GetGenericTypeDefinition().Name switch
                    {
                        "Vector64`1" => 8,
                        "Vector128`1" => 16,
                        "Vector256`1" => 32,
                        "Vector512`1" => 64,
                        _ => 0,
                    }
                    : 0;
        }
    }
}
