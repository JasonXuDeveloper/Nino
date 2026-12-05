using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Nino.Generator.Common;
using static Nino.Generator.Generation.TypeNames;

namespace Nino.Generator.Generation;

internal sealed partial class FormatterResolver
{
    private const string CollectionAccessSuffix = "CollectionAccess";
    private const string BuilderAttribute = "System.Runtime.CompilerServices.CollectionBuilderAttribute";
    private readonly ConcurrentDictionary<string, CollectionAccessModel> _collectionAccess = new();

    private ResolvedFormatter? ResolveOpenCollection(INamedTypeSymbol type, bool utf8, bool allowBuilder)
    {
        var fallback = FirstMatch(_rules.Open, type, utf8);
        if (fallback is { } bound && bound.Code.Name != Core + "CollectionFormatter")
            return fallback;
        if (type.IsAbstract || type.TypeKind is not (TypeKind.Class or TypeKind.Struct) ||
            ContainsTypeParameter(type) || !_visibility.CanName(type) || UsesBclStorage(type))
            return fallback;

        var enumerable = type.AllInterfaces.Where(static i =>
            i.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T).Take(2).ToArray();
        if (enumerable.Length != 1 || !_visibility.CanName(enumerable[0].TypeArguments[0]))
            return fallback;

        var element = enumerable[0].TypeArguments[0].WithNullableAnnotation(NullableAnnotation.NotAnnotated);
        var collection = type.AllInterfaces.FirstOrDefault(static i =>
            i.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_ICollection_T);
        string target = Global(type);
        string item = Global(element);
        string? creator = CreateCollection(type, target);
        string? span = ReadOnlyStorage(type, element, collection != null);
        string? build = allowBuilder ? SpanBuilder(type, element, target) : null;
        (string? getSpan, string? advance, string? complete) = WritableStorage(type, element);
        var add = PublicMethod(type, "Add", m => Takes(m, element));
        var clear = PublicMethod(type, "Clear", static m => m.Parameters.IsEmpty && m.ReturnsVoid);
        bool inPlace = creator != null && getSpan != null;
        if (!inPlace && build == null && (creator == null || (collection == null && add == null)))
            return fallback;
        if (ResolveBinding(element, utf8) is not { } formatter)
            return fallback;

        bool list = DerivesFromList(type);
        (string write, CollectionEnumeratorModel? enumerator) = list
            ? ("$ops$.WriteList(value, ref writer)", null)
            : span != null ? ($"$ops$.WriteSpan({span}, ref writer)", null) : WriteEnumerator(type, collection, element);
        string? readClear = collection != null ? "$ops$.Clear(ref value)" : clear != null ? "value.Clear()" :
            inPlace && WritableCount(type) ? "value.Count = 0" : null;
        string? readAdd = collection != null
            ? CollectionMethod(type, collection, "Add", add) ? "value.Add(item)" : "$ops$.Add(ref value, item)"
            : add != null ? "value.Add(item)" : null;
        string name = "__" + ComputeId(RuntimeName(type)).ToString("X8", System.Globalization.CultureInfo.InvariantCulture) +
                      type.Name + CollectionAccessSuffix;
        if (inPlace)
            build = null;
        // A fresh read passes default(T), so a value type that explicitly initializes its storage must be created.
        bool reuse = readClear != null && (!type.IsValueType || _symbols.FindFactory(type) == null &&
            !type.InstanceConstructors.Any(static c => c.Parameters.IsEmpty && !c.IsImplicitlyDeclared));
        _collectionAccess.TryAdd(Gen + name, new CollectionAccessModel(name, target, item, type.IsValueType, write,
            creator, readClear, readAdd, build, inPlace ? getSpan : null, advance, complete,
            reuse, Counted: !list && span == null && collection != null, Enumerator: enumerator));
        var code = FormatterRef.Generic(CoreCompilerServices + "UserCollectionFormatter", new[]
        {
            FormatterRef.Of(type), FormatterRef.Of(element), formatter.Code,
            FormatterRef.Generic(Gen + name, new[] { formatter.Code }),
        });
        var factories = build == null && !type.IsValueType && Factory(type) is { } factory
            ? new EquatableArray<FactoryRegistration>(formatter.Factories.Append(factory))
            : formatter.Factories;
        return new ResolvedFormatter(code, true, $"seq({formatter.Slot ?? formatter.Encoding})",
            factories, formatter.OpensBodies, Elements: ImmutableArray.Create(element));
    }

    private static bool DerivesFromList(INamedTypeSymbol type)
    {
        for (var current = type; current != null; current = current.BaseType)
            if (HasMetadataName(current.OriginalDefinition, "System.Collections.Generic.List`1"))
                return true;
        return false;
    }

    private static bool UsesBclStorage(INamedTypeSymbol type)
    {
        for (var current = type; current != null; current = current.BaseType)
        {
            var definition = current.OriginalDefinition;
            if (HasMetadataName(definition, "System.Collections.Generic.SortedSet`1") ||
                HasMetadataName(definition, "System.Collections.Generic.LinkedList`1") ||
                HasMetadataName(definition, "System.Collections.ObjectModel.Collection`1"))
                return true;
        }

        return false;
    }

    private string? CreateCollection(INamedTypeSymbol type, string target)
    {
        if (!type.IsValueType)
            return IsCreatable(type) ? $"{Core}NinoActivator<{target}>.Create()" : null;
        if (_symbols.FindFactory(type) is { } factory)
            return $"{target}.{Identifier(factory.Name)}()";
        if (!NinoSymbols.HasRequiredMembers(type) ||
            type.InstanceConstructors.Any(static c => c.Parameters.IsEmpty && NinoSymbols.SetsRequiredMembers(c)))
            return $"new {target}()";
        return null;
    }

    private (string, CollectionEnumeratorModel?) WriteEnumerator(INamedTypeSymbol type, INamedTypeSymbol? collection,
        ITypeSymbol element)
    {
        var getEnumerator = PublicMethod(type, "GetEnumerator", static m => m.Parameters.IsEmpty);
        string count = collection == null ? "-1" : "count";
        if (getEnumerator?.ReturnType is INamedTypeSymbol { IsValueType: true, IsRefLikeType: false } enumerator &&
            _visibility.CanName(enumerator))
        {
            if (enumerator.AllInterfaces.Any(i =>
                    i.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerator_T &&
                    Same(i.TypeArguments[0], element)))
                return ($"$ops$.WriteEnumerated(value.GetEnumerator(), {count}, ref writer)", null);
            if (PublicMethod(enumerator, "MoveNext", static m => m.Parameters.IsEmpty &&
                    m.ReturnType.SpecialType == SpecialType.System_Boolean) != null &&
                PublicProperty(enumerator, "Current", p => Same(p.Type, element)) != null)
            {
                string name = Global(enumerator);
                bool disposable = enumerator.AllInterfaces.Any(static i => i.SpecialType == SpecialType.System_IDisposable);
                return ($"$ops$.WriteEnumerated<{name}, EnumeratorAccess>(value.GetEnumerator(), {count}, ref writer)",
                    new CollectionEnumeratorModel(name, disposable));
            }
        }

        return ($"$ops$.WriteEnumerated($ops$.GetEnumerator(ref value), {count}, ref writer)", null);
    }

    private string? ReadOnlyStorage(INamedTypeSymbol type, ITypeSymbol element, bool counted)
    {
        if (PublicMethod(type, "AsSpan", m => m.Parameters.IsEmpty && IsSpan(m.ReturnType, element)) != null)
            return "value.AsSpan()";
        if (PublicProperty(type, "Span", p => IsSpan(p.Type, element)) != null)
        {
            if (counted)
                return "value.Span.Slice(0, $ops$.Count(ref value))";
            if (PublicProperty(type, "Count", static p => p.Type.SpecialType == SpecialType.System_Int32) != null)
                return "value.Span.Slice(0, value.Count)";
            return "value.Span";
        }
        var span = _compilation.GetTypeByMetadataName("System.ReadOnlySpan`1")?.Construct(element);
        return span != null && _compilation is CSharpCompilation csharp &&
            csharp.ClassifyConversion(type, span) is { IsUserDefined: true }
            ? $"({Global(span)})value"
            : null;
    }

    private (string?, string?, string?) WritableStorage(INamedTypeSymbol type, ITypeSymbol element)
    {
        var integer = _compilation.GetSpecialType(SpecialType.System_Int32);
        var complete = PublicMethod(type, "Complete", static m => m.Parameters.IsEmpty && m.ReturnsVoid) != null
            ? "value.Complete();"
            : null;
        if (PublicMethod(type, "GetSpan", m => Takes(m, integer) && IsSpan(m.ReturnType, element, writable: true)) != null &&
            PublicMethod(type, "Advance", m => Takes(m, integer) && m.ReturnsVoid) != null)
            return ("return value.GetSpan(sizeHint);", "value.Advance(count);", complete);

        if (type.AllInterfaces.Any(i => HasMetadataName(i.OriginalDefinition, "System.Buffers.IBufferWriter`1") &&
                Same(i.TypeArguments[0], element)))
            return ("return $ops$.GetSpan(ref value, sizeHint);", "$ops$.Advance(ref value, count);", complete);

        if (!WritableCount(type))
            return default;
        string? span = PublicMethod(type, "AsSpan", m => m.Parameters.IsEmpty &&
            IsSpan(m.ReturnType, element, writable: true)) != null ? "value.AsSpan()" :
            PublicProperty(type, "Span", p => IsSpan(p.Type, element, writable: true)) != null ? "value.Span" : null;
        return span == null ? default :
            ($"int start = value.Count;\nvalue.Count = checked(start + sizeHint);\nreturn {span}.Slice(start, sizeHint);",
                null, complete);
    }

    private static bool WritableCount(INamedTypeSymbol type) =>
        PublicProperty(type, "Count", static p => p.Type.SpecialType == SpecialType.System_Int32 &&
            p.SetMethod is { DeclaredAccessibility: Accessibility.Public, IsInitOnly: false }) != null;

    private string? SpanBuilder(INamedTypeSymbol type, ITypeSymbol element, string target)
    {
        if (type.InstanceConstructors.Any(c => c.DeclaredAccessibility == Accessibility.Public &&
            c.Parameters.Length == 1 && c.Parameters[0].RefKind == RefKind.None &&
            IsReadOnlySpan(c.Parameters[0].Type, element) &&
            (NinoSymbols.SetsRequiredMembers(c) || !NinoSymbols.HasRequiredMembers(type))))
            return $"new {target}(items)";

        var attribute = type.GetAttributes().FirstOrDefault(static a =>
            a.AttributeClass is { } attr && HasMetadataName(attr, BuilderAttribute));
        if (attribute?.ConstructorArguments is not { Length: 2 } args ||
            args[0].Value is not INamedTypeSymbol builder || args[1].Value is not string name ||
            builder.Arity != 0 || !_visibility.CanName(builder))
            return null;
        var arguments = type.TypeArguments;
        foreach (var candidate in builder.GetMembers(name).OfType<IMethodSymbol>())
        {
            if (!candidate.IsStatic || candidate.Arity != arguments.Length || candidate.Parameters.Length != 1 ||
                !_compilation.IsSymbolAccessibleWithin(candidate, _compilation.Assembly))
                continue;
            var method = candidate.Arity == 0 ? candidate : candidate.Construct(arguments.ToArray());
            if (!Same(method.ReturnType, type) || method.Parameters[0].RefKind != RefKind.None ||
                !IsReadOnlySpan(method.Parameters[0].Type, element) ||
                !candidate.TypeParameters.Select((parameter, i) => Satisfies(parameter, arguments[i], arguments.ToArray()))
                    .All(static valid => valid))
                continue;
            string generics = candidate.Arity == 0 ? "" : $"<{string.Join(", ", arguments.Select(Global))}>";
            return $"{Global(builder)}.{Identifier(name)}{generics}(items)";
        }

        return null;
    }

    private static IMethodSymbol? PublicMethod(INamedTypeSymbol type, string name, Func<IMethodSymbol, bool> matches) =>
        Lookup(type, name).OfType<IMethodSymbol>().FirstOrDefault(m =>
            m is { IsStatic: false, DeclaredAccessibility: Accessibility.Public, Arity: 0 } && matches(m));

    private static IPropertySymbol? PublicProperty(INamedTypeSymbol type, string name, Func<IPropertySymbol, bool> matches) =>
        Lookup(type, name).OfType<IPropertySymbol>().FirstOrDefault(p =>
            !p.IsStatic && p.Parameters.IsEmpty &&
            p.GetMethod is { DeclaredAccessibility: Accessibility.Public } && matches(p));

    private static ImmutableArray<ISymbol> Lookup(INamedTypeSymbol type, string name)
    {
        for (var current = type; current != null; current = current.BaseType)
        {
            var members = current.GetMembers(name);
            if (!members.IsEmpty)
                return members;
        }

        return ImmutableArray<ISymbol>.Empty;
    }

    private static bool CollectionMethod(INamedTypeSymbol type, INamedTypeSymbol collection, string name,
        IMethodSymbol? method) =>
        method != null && collection.GetMembers(name).Any(m => Same(type.FindImplementationForInterfaceMember(m), method));

    private static bool Takes(IMethodSymbol method, ITypeSymbol type) =>
        method.Parameters.Length == 1 && method.Parameters[0].RefKind == RefKind.None &&
        Same(method.Parameters[0].Type, type);

    private static bool IsSpan(ITypeSymbol type, ITypeSymbol element, bool writable = false) =>
        type is INamedTypeSymbol { Arity: 1 } span && Same(span.TypeArguments[0], element) &&
        (HasMetadataName(span.OriginalDefinition, "System.Span`1") || !writable && IsReadOnlySpan(span, element));

    private static bool IsReadOnlySpan(ITypeSymbol type, ITypeSymbol element) =>
        type is INamedTypeSymbol { Arity: 1 } span && Same(span.TypeArguments[0], element) &&
        HasMetadataName(span.OriginalDefinition, "System.ReadOnlySpan`1");

    private static bool Same(ISymbol? left, ISymbol? right) => SymbolEqualityComparer.Default.Equals(left, right);
}
