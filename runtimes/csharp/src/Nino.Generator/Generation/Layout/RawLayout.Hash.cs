using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.CodeAnalysis;

namespace Nino.Generator.Generation;

// What ValueType.GetHashCode takes of a struct (NINO048).
internal static partial class RawLayout
{
    /// <summary>
    /// The field that is all .NET hashes of a struct that inherits <c>ValueType.GetHashCode</c>, as a path into it
    /// (<c>P.A</c>, <c>Data[0]</c>), or null: it hashes the whole struct, the struct has a hash code of its own, or its
    /// fields are not known.
    /// <para>
    /// CoreCLR (read and tested on .NET 8, 10 and 11) hashes a struct's memory when it may compare two of them by it
    /// (<see cref="HashesMemory"/>). Of any other it hashes the first field that is not null, by that field's own hash
    /// code: of a struct without one, by these rules again. .NET 8 leaves out more (every byte past the last whole
    /// four, and the override of a struct in the first field), which this does not say: the same key hashes well on
    /// later versions. Mono hashes every field, by managed code that IL2CPP shares.
    /// </para>
    /// </summary>
    public static string? OnlyHashedField(ITypeSymbol type)
    {
        // An inline array's GetHashCode throws, and of a type parameter only the run time knows its fields.
        if (type.TypeKind != TypeKind.Struct || TypeNames.ContainsTypeParameter(type) || InlineArrayLength(type) != 0)
            return null;
        string path = "";
        bool partly = false;
        for (int depth = 0; depth <= NinoLayoutCore.MaxNesting; depth++)
        {
            type = ValueOf(type);
            if (type.TypeKind != TypeKind.Struct || IsPrimitive(type) || Overrides(type, "GetHashCode", 0) ||
                HashesMemory(type, out _) != false || Fields(type) is not { Count: > 0 } fields)
                return partly ? path.TrimStart('.') : null;
            var first = fields[0];
            partly |= first.Count > 1 || fields.Count > 1 && !Covers(type, first.Type);
            path += InlineArrayLength(type) != 0 ? "[0]" : "." + first.Name + (first.Count != 0 ? "[0]" : "");
            type = first.Type;
        }

        // It holds itself (CS0523, reported while it is written).
        return null;
    }

    /// <summary>
    /// A number, a <c>char</c>, a <c>bool</c>, an enum or a pointer: what the runtime itself lays out and compares.
    /// </summary>
    private static bool IsPrimitive(ITypeSymbol type) =>
        type.TypeKind is TypeKind.Enum or TypeKind.Pointer or TypeKind.FunctionPointer ||
        type.SpecialType is >= SpecialType.System_Boolean and <= SpecialType.System_UInt64 or
            SpecialType.System_Single or SpecialType.System_Double or SpecialType.System_IntPtr or
            SpecialType.System_UIntPtr;

    /// <summary>
    /// The <c>T</c> of a <c>T?</c>, which is hashed and compared as its value is; any other type itself.
    /// </summary>
    public static ITypeSymbol ValueOf(ITypeSymbol type) =>
        type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable
            ? nullable.TypeArguments[0]
            : type;

    /// <summary>
    /// Whether CoreCLR hashes the memory of a struct without a <c>GetHashCode</c> of its own: no reference, no padding,
    /// no overlapping fields, no floating-point number (-0.0 equals 0.0) and nothing in it that compares or hashes in a
    /// way of its own. Null when that is not known at compile time.
    /// </summary>
    private static bool? HashesMemory(ITypeSymbol type, out int size, int depth = 0)
    {
        size = 0;
        if (depth > NinoLayoutCore.MaxNesting || Fields(type) is not { } fields ||
            fields.Any(static f => f.Type.TypeKind == TypeKind.Error))
            return null;
        if (!type.IsUnmanagedType || InlineArrayLength(type) != 0 || Overrides(type, "Equals", 1))
            return false;
        foreach (var field in fields)
        {
            if (field.Type.SpecialType is SpecialType.System_Single or SpecialType.System_Double)
                return false;
            // The runtime finds padding by adding up the fields, and adds one byte for a field that is a struct,
            // however large (a fixed buffer is one too): one of any other size looks like padding.
            if (field.Count != 0 && field.Count * SizeOf(field.Type).Bytes != 1)
                return false;
            if (field.Count != 0 || IsPrimitive(field.Type))
                continue;
            if (Overrides(field.Type, "GetHashCode", 0))
                return false;
            // Its rules before its size: the first one larger than a byte ends the walk, which keeps it linear.
            if (HashesMemory(field.Type, out int nested, depth + 1) is var hashes && hashes != true)
                return hashes;
            if (nested != 1)
                return false;
        }

        return Canonical(type, out size, out _, out bool padded) ? !padded : null;
    }

    /// <summary>
    /// Whether a field of type <paramref name="first"/> lies over all of an explicit layout (a union), as far as known.
    /// </summary>
    private static bool Covers(ITypeSymbol type, ITypeSymbol first) =>
        KindOf(type) == LayoutKind.Explicit &&
        (!Canonical(type, out int size, out _, out _) || !Canonical(first, out int own, out _, out _) || own == size);

    private static bool Overrides(ITypeSymbol type, string method, int parameters)
    {
        foreach (var member in type.OriginalDefinition.GetMembers(method))
        {
            if (member is IMethodSymbol { IsOverride: true } own && own.Parameters.Length == parameters)
                return true;
        }

        return false;
    }
}
