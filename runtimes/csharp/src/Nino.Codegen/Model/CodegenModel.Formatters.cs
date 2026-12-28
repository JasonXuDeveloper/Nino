using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Nino.Codegen.Layouts;

namespace Nino.Codegen.Model
{
    public sealed partial class CodegenModel
    {
        internal const string Nullable = "System.Nullable`1";

        internal const string Pair = "System.Collections.Generic.KeyValuePair`2";

        /// <summary>
        /// Nino.Core's <c>NinoNullable&lt;T&gt;</c>, which Nino writes as its memory everywhere (a raw struct) and
        /// publishes as a <c>T?</c> in raw memory is: a flag and the value, here at <c>T</c>'s size.
        /// </summary>
        internal const string NinoNullable = "Nino.Core.NinoNullable`1";

        /// <summary>
        /// The collections Nino.Core has a rule for, in the order it tries them (<c>NinoFormatterAttribute.Priority</c>):
        /// a class that is one is written as that collection, whatever else it implements.
        /// </summary>
        private static readonly string[] CollectionRules =
        {
            "System.Collections.Generic.List`1", "System.Collections.Generic.HashSet`1",
            "System.Collections.Generic.Queue`1", "System.Collections.Generic.Stack`1",
            "System.Collections.Generic.Dictionary`2", "System.Collections.Generic.IDictionary`2",
            "System.Collections.Concurrent.IProducerConsumerCollection`1", "System.Collections.Generic.ICollection`1",
        };

        /// <summary>What the collections with a formatter of their own are besides (<see cref="CollectionRules"/>): the read-only ones.</summary>
        private static readonly string[] ReadOnlyCollections =
        {
            "System.Collections.Generic.IReadOnlyDictionary`2", "System.Collections.Generic.IEnumerable`1",
        };

        /// <summary>The collections whose items are being resolved: one met again among them is <c>type(itself)</c>.</summary>
        private readonly HashSet<Type> _inside = new();

        /// <summary>
        /// A value no layout describes (a whole payload, a union's case, a type argument), which Nino.Core reads and
        /// writes with the formatter it finds for the type (<see cref="ArgumentEncoding"/>).
        /// </summary>
        internal ValueModel RootValue(Type type) => Value(WireEncoding.Parse(ArgumentEncoding(type)), type);

        /// <summary>
        /// The encoding of a value no layout describes, in the text a layout publishes for a member: what the formatter
        /// Nino.Core finds for the type at run time writes (<c>CachedFormatter&lt;T&gt;</c>), by the rules of
        /// <c>NinoFormatterResolver.TryBuild</c> in their order. A <c>ValueTuple</c>, a <c>KeyValuePair</c> and a
        /// <c>T?</c> are written item by item, every other unmanaged struct as its memory
        /// (<c>NinoReflection.IsRawUnmanaged</c>). <c>formatter(F)</c> for a type with a formatter of its own, whose
        /// bytes only its code says, and <c>formatter</c> for one no rule here takes.
        /// </summary>
        internal string ArgumentEncoding(Type type)
        {
            string definition = Definition(type).FullName ?? "";
            switch (definition)
            {
                case "System.String":
                    return "string";
                case "System.Object":
                    return "object";
            }

            if (type.IsGenericParameter || _inside.Contains(type) || Find(Definition(type)) != null)
                return $"type({TypeNames.Runtime(type)})";
            if (CustomFormatter(type) is { } own)
                return $"formatter({TypeNames.Runtime(own)})";
            if (type.IsArray && type.GetArrayRank() > 1)
                return $"grid({type.GetArrayRank()},{ElementEncoding(type.GetElementType()!)})";

            string Items() => string.Join(",", type.GetGenericArguments().Select(ArgumentEncoding));
            switch (definition)
            {
                case "System.Uri":
                case "System.Globalization.CultureInfo":
                case "System.Text.StringBuilder":
                    return "string";
                case "System.IntPtr":
                case "System.UIntPtr":
                    return "raw(8)";
                case "System.DateTimeOffset":
                    return "datetimeoffset";
                case "System.Numerics.BigInteger":
                    return "bigint";
                case "System.Version":
                    return "version";
                case "System.Collections.BitArray":
                    return "bits";
                case "System.TimeZoneInfo":
                    return "timezone";
                case Nullable:
                case "System.Lazy`1":
                    return $"nullable({Items()})";
                case Pair:
                    return $"pair({Items()})";
            }

            if (IsValueTuple(type))
                return $"tuple({Items()})";
            if (definition.StartsWith("System.Tuple`", StringComparison.Ordinal))
                return $"nullable(tuple({Items()}))";
            if (IsRaw(type))
                return CanonicalLayout.Describe(type);
            if (CustomFormatter(type, byRule: true) is { } rule)
                return $"formatter({TypeNames.Runtime(rule)})";
            return Inside(type, () => (IsRegistered(type) ? ItemsOf(type) : IsCreatable(type) ? ItemsOf(type, CollectionRules) : Type.EmptyTypes) switch
            {
                [var element] => $"seq({ElementEncoding(element)})",
                [var key, var value] => $"map({ArgumentEncoding(key)},{ArgumentEncoding(value)})",
                _ => "formatter",
            });
        }

        /// <summary>
        /// The encoding of the element of a sequence or a grid: a <c>T?</c> with a raw <c>T</c> is a slot of a fixed
        /// size there, as it is in memory (wire-format spec §6.2), every other type what it is as a single value.
        /// </summary>
        private string ElementEncoding(Type type) =>
            Generic(type) == Nullable && IsRaw(type.GetGenericArguments()[0])
                ? CanonicalLayout.Describe(type)
                : ArgumentEncoding(type);

        /// <summary>Whether a value of a type no layout describes is written as its memory (<c>NinoReflection.IsRawUnmanaged</c>).</summary>
        private bool IsRaw(Type type)
        {
            if (Find(Definition(type)) is { } known)
                return known.Raw;
            return !type.IsPointer && CanonicalLayout.IsUnmanaged(type) && !IsValueTuple(type) &&
                   Definition(type).FullName is not (Nullable or Pair or "System.IntPtr" or "System.UIntPtr" or "System.DateTimeOffset") &&
                   CustomFormatter(type) == null;
        }

        internal static bool IsValueTuple(Type type) =>
            Generic(type)?.StartsWith("System.ValueTuple`", StringComparison.Ordinal) == true;

        private static bool IsView(Type type) => Generic(type) is "System.Memory`1" or "System.ReadOnlyMemory`1"
            or "System.ArraySegment`1" or "System.Buffers.ReadOnlySequence`1";

        /// <summary>
        /// Whether Nino.Core has a formatter for the collection itself: an array, a view of memory, one of .NET's own
        /// or their interfaces. Any other is a class one of <see cref="CollectionRules"/> takes.
        /// </summary>
        private static bool IsRegistered(Type type) => type.IsArray || IsView(type) || type.Namespace switch
        {
            "System.Collections.Generic" or "System.Collections.Concurrent" or "System.Collections.ObjectModel" =>
                type.IsInterface || !type.IsAbstract,
            "System.Collections.Frozen" => true,
            _ => false,
        };

        private static Type[] ItemsOf(Type type) => ItemsOf(type, CollectionRules.Concat(ReadOnlyCollections));

        /// <summary>
        /// The types of a collection's items by the first of <paramref name="rules"/> it is once (Nino.Core passes over
        /// an interface implemented twice): one for a sequence, two for a dictionary, none when it is none of them.
        /// </summary>
        private static Type[] ItemsOf(Type type, IEnumerable<string> rules)
        {
            if (type.IsArray)
                return type.GetArrayRank() == 1 ? new[] { type.GetElementType()! } : Type.EmptyTypes;
            if (IsView(type))
                return type.GetGenericArguments();
            return rules.Select(rule => BasesOf(type).Where(b => Generic(b) == rule).ToArray())
                .FirstOrDefault(found => found.Length == 1)?[0].GetGenericArguments() ?? Type.EmptyTypes;
        }

        /// <summary>
        /// Whether Nino.Core can create an instance to read into (<c>NinoActivator</c>), which its rules for collections
        /// need: a public constructor or <c>[NinoFactory]</c> method called without arguments.
        /// </summary>
        private static bool IsCreatable(Type type)
        {
            static bool Has(IEnumerable<CustomAttributeData> attributes, string name) =>
                attributes.Any(a => a.AttributeType.FullName == name);
            static bool Callable(MethodBase method) => method.GetParameters().All(p =>
                p.IsOptional || Has(p.GetCustomAttributesData(), "System.ParamArrayAttribute"));
            return type.IsClass && !type.IsAbstract &&
                   (type.GetConstructors().Any(Callable) ||
                    type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly).Any(m =>
                        m.ReturnType == type && Callable(m) &&
                        Has(m.GetCustomAttributesData(), "Nino.Core.NinoFactoryAttribute")));
        }

        /// <summary>
        /// Resolves the items of <paramref name="type"/>, which are <c>type(itself)</c> where they are the collection
        /// again: only a class can hold itself, .NET's own collections hold themselves through one.
        /// </summary>
        private T Inside<T>(Type type, Func<T> resolve)
        {
            if (IsRegistered(type) || !_inside.Add(type))
                return resolve();
            try
            {
                return resolve();
            }
            finally
            {
                _inside.Remove(type);
            }
        }

        /// <summary>
        /// The formatter another assembly than Nino.Core registers for <paramref name="type"/>
        /// (<c>[assembly: NinoFormatter]</c>), or null: the one for the type itself, or with <paramref name="byRule"/>
        /// one for every type its constraints allow, which Nino.Core tries last.
        /// </summary>
        private Type? CustomFormatter(Type type, bool byRule = false)
        {
            foreach (var registered in _reader.Formatters)
            {
                bool rule = registered.Formats.IsGenericParameter && registered.Targets.Count == 0;
                if (rule == byRule && (!registered.Formats.IsGenericParameter
                        ? Unify(registered.Formats, type, new Type?[registered.Formatter.GetGenericArguments().Length])
                        : !rule
                            ? registered.Targets.Any(t => Definition(t) == Definition(type))
                            : registered.Formats.GetGenericParameterConstraints().All(c =>
                                BasesOf(type).Any(b => Definition(b) == Definition(c)))))
                    return registered.Formatter;
            }

            return null;
        }
    }
}
