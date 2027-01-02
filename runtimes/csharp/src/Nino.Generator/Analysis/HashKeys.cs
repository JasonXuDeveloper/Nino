using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Nino.Generator.Generation;

namespace Nino.Generator.Analysis;

/// <summary>Which types hash keys when Nino reads them, and whether with the default comparer (NINO048).</summary>
internal static class HashKeys
{
    /// <summary>
    /// The type whose values <paramref name="type"/> hashes, when it is a hash table, derives from one, or is a builder
    /// of one or a view of its keys. Null for a type that compares its keys or keeps none, and for one that may be
    /// either (a class that implements <c>ISet</c> itself).
    /// </summary>
    public static ITypeSymbol? Of(ITypeSymbol type) => TableIn(type) is { } table
        ? RawLayout.ValueOf((table.ContainingType ?? table).TypeArguments[0])
        : null;

    /// <summary>
    /// Whether a read of <paramref name="type"/> surely hashes by the default comparer. It fills the table that
    /// <paramref name="member"/> starts with (null: a value of no member) and keeps its comparer, so what the
    /// initializer and the constructors give the member counts, and what the constructors of a class derived from the
    /// table give that. By syntax, which shows less than it could: what this does not know (a factory method) may give
    /// a comparer.
    /// </summary>
    public static bool HasDefaultComparer(ITypeSymbol type, ISymbol? member, CancellationToken ct)
    {
        var table = TableIn(type);
        for (var derived = (INamedTypeSymbol)type;
             !SymbolEqualityComparer.Default.Equals(derived, table);
             derived = derived.BaseType!)
        {
            if (!derived.InstanceConstructors.All(c => c.IsImplicitlyDeclared || GivesBaseNoComparer(SyntaxOf(c, ct))))
                return false;
        }

        return member == null || !KeepsComparer(table!) || StartsWithoutComparer(member, ct);
    }

    private static INamedTypeSymbol? TableIn(ITypeSymbol type)
    {
        for (var table = type as INamedTypeSymbol; table != null; table = table.BaseType)
        {
            if (table.ContainingType == null
                    ? IsTable(table)
                    : table.Name is "KeyCollection" or "Builder" && IsTable(table.ContainingType))
                return table;
        }

        return null;
    }

    private static bool IsTable(INamedTypeSymbol type)
    {
        var definition = type.OriginalDefinition;
        string? home = definition.MetadataName switch
        {
            "HashSet`1" or "ISet`1" or "IReadOnlySet`1" or "Dictionary`2" or "IDictionary`2" or
                "IReadOnlyDictionary`2" or "OrderedDictionary`2" => "System.Collections.Generic.",
            "ReadOnlySet`1" or "ReadOnlyDictionary`2" => "System.Collections.ObjectModel.",
            "ConcurrentDictionary`2" => "System.Collections.Concurrent.",
            "FrozenSet`1" or "FrozenDictionary`2" => "System.Collections.Frozen.",
            "ImmutableHashSet`1" or "IImmutableSet`1" or "ImmutableDictionary`2" or "IImmutableDictionary`2" =>
                "System.Collections.Immutable.",
            "ILookup`2" => "System.Linq.",
            _ => null,
        };
        return home != null && TypeNames.HasMetadataName(definition, home + definition.MetadataName);
    }

    /// <summary>
    /// Whether a read into an existing table keeps its comparer. The keys of a dictionary, a lookup and an immutable
    /// collection are made anew with the default one; an immutable collection's builder is not.
    /// </summary>
    private static bool KeepsComparer(INamedTypeSymbol table) => table.ContainingType != null
        ? table.Name == "Builder"
        : table.Name is not ("ILookup" or "ImmutableHashSet" or "IImmutableSet" or "ImmutableDictionary" or
            "IImmutableDictionary");

    private static bool StartsWithoutComparer(ISymbol member, CancellationToken ct)
    {
        EqualsValueClauseSyntax? initializer;
        switch (SyntaxOf(member, ct))
        {
            case VariableDeclaratorSyntax field:
                initializer = field.Initializer;
                break;
            // One with a body returns what that says, and a partial one what its other part does.
            case PropertyDeclarationSyntax { AccessorList.Accessors: var accessors } property
                when !property.Modifiers.Any(SyntaxKind.PartialKeyword) &&
                     accessors.All(static a => a.Body == null && a.ExpressionBody == null):
                initializer = property.Initializer;
                break;
            case ParameterSyntax:   // of a record
                initializer = null;
                break;
            default:
                return false;
        }

        // The parameters of a primary constructor are in the initializer's scope.
        IMethodSymbol? primary = null;
        foreach (var constructor in member.ContainingType.InstanceConstructors)
        {
            var syntax = SyntaxOf(constructor, ct);
            if (syntax is TypeDeclarationSyntax)
                primary = constructor;
            else if (syntax is ConstructorDeclarationSyntax declared && declared.DescendantNodes()
                         .OfType<AssignmentExpressionSyntax>()
                         .Any(a => Assigns(a.Left, member.Name) && !HasNoComparer(a.Right, constructor)))
                return false;
        }

        return initializer == null || HasNoComparer(initializer.Value, primary);
    }

    private static bool Assigns(ExpressionSyntax target, string member) => target switch
    {
        IdentifierNameSyntax name => name.Identifier.ValueText == member,
        MemberAccessExpressionSyntax access => access.Name.Identifier.ValueText == member,
        TupleExpressionSyntax tuple => tuple.Arguments.Any(a => Assigns(a.Expression, member)),
        _ => false,
    };

    /// <summary>
    /// Whether <paramref name="value"/> is surely null or a table with the default comparer, in the scope of
    /// <paramref name="constructor"/>'s parameters: when Nino calls it, it passes what it has read.
    /// </summary>
    private static bool HasNoComparer(ExpressionSyntax value, IMethodSymbol? constructor) => value switch
    {
        LiteralExpressionSyntax or DefaultExpressionSyntax or ThrowExpressionSyntax => true,
        IdentifierNameSyntax name => constructor?.Parameters.Any(p => p.Name == name.Identifier.ValueText) == true,
        ParenthesizedExpressionSyntax inner => HasNoComparer(inner.Expression, constructor),
        PostfixUnaryExpressionSyntax notNull => HasNoComparer(notNull.Operand, constructor),
        BinaryExpressionSyntax either when either.IsKind(SyntaxKind.CoalesceExpression) =>
            HasNoComparer(either.Left, constructor) && HasNoComparer(either.Right, constructor),
        ImplicitObjectCreationExpressionSyntax made => !MayPassComparer(made.ArgumentList),
        ObjectCreationExpressionSyntax made => NamesTable(made.Type) && !MayPassComparer(made.ArgumentList),
        MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Empty" } empty => NamesTable(empty.Expression),
        // A collection expression, which this version of Roslyn has no name for: [with(comparer), ...] passes one.
        _ => value.GetFirstToken() is var first && first.IsKind(SyntaxKind.OpenBracketToken) &&
             first.GetNextToken().ValueText != "with",
    };

    /// <summary>
    /// Whether <paramref name="name"/> is that of a BCL table, which has the default comparer unless it is given one.
    /// </summary>
    private static bool NamesTable(ExpressionSyntax name) => (name switch
    {
        QualifiedNameSyntax qualified => qualified.Right,
        AliasQualifiedNameSyntax aliased => aliased.Name,
        MemberAccessExpressionSyntax access => access.Name,
        _ => name,
    }) is GenericNameSyntax
    {
        Identifier.ValueText: "HashSet" or "Dictionary" or "OrderedDictionary" or "ConcurrentDictionary" or
        "FrozenSet" or "FrozenDictionary" or "ReadOnlySet" or "ReadOnlyDictionary"
    };

    private static bool GivesBaseNoComparer(SyntaxNode? constructor) =>
        constructor is ConstructorDeclarationSyntax { Initializer: var initializer } &&
        (initializer == null || initializer.IsKind(SyntaxKind.ThisConstructorInitializer) ||
         !MayPassComparer(initializer.ArgumentList));

    // A number (the capacity) is not one, and neither is null.
    private static bool MayPassComparer(ArgumentListSyntax? arguments) =>
        arguments?.Arguments.Any(static a => a.Expression is not LiteralExpressionSyntax) == true;

    // Of a partial constructor the part with the body.
    private static SyntaxNode? SyntaxOf(ISymbol symbol, CancellationToken ct) =>
        ((symbol as IMethodSymbol)?.PartialImplementationPart ?? symbol)
        .DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(ct);
}
