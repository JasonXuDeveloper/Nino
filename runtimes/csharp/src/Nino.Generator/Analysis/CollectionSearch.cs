using System;
using System.Collections.Generic;
using System.Threading;
using Microsoft.CodeAnalysis;
using Nino.Generator.Generation;

namespace Nino.Generator.Analysis;

/// <summary>
/// What a value's collections are searched for, in one walk down the formatters that write them, so that arguments
/// outside the wire shape stay opaque: a dictionary's view of its values, which cannot be read (NINO046), and a hash
/// table whose keys hash one field (NINO048).
/// </summary>
internal struct CollectionSearch(TypeFacts facts, CancellationToken ct)
{
    private HashSet<ITypeSymbol>? _seen;

    public bool HasValueView { get; private set; }

    /// <summary>The first hash table found with such keys, its key, and the field that is hashed.</summary>
    public (ITypeSymbol Table, ITypeSymbol Key, string Field)? PoorKeys { get; private set; }

    /// <summary>
    /// Searches a value of <paramref name="type"/>: the whole value of <paramref name="member"/>, or of none.
    /// </summary>
    public void In(ITypeSymbol type, bool utf8, ISymbol? member = null)
    {
        // A number, a string: most members, and nothing in them. No constructed generic type is special.
        if (type.SpecialType != SpecialType.None || facts.Resolver.Resolve(type, utf8) is not { } formatter)
            return;
        var code = formatter.Code;
        if (code.Name == TypeNames.Core + "DictionaryValuesFormatter")
        {
            HasValueView = true;
            return;
        }

        bool immutable = code.Name.StartsWith("global::Nino.Immutable.", StringComparison.Ordinal);
        // Unity's Mono hashes every field of a struct (RawLayout.OnlyHashedField), and how a formatter of the user's
        // reads is not known.
        if (PoorKeys == null && !facts.Unity &&
            (immutable || code.Generated || code.Name.StartsWith(TypeNames.Core, StringComparison.Ordinal)) &&
            HashKeys.Of(type) is { } key && RawLayout.OnlyHashedField(key) is { } field &&
            HashKeys.HasDefaultComparer(type, member, ct))
            PoorKeys = (type, key, field);

        if (!formatter.Elements.IsDefaultOrEmpty)
        {
            if (Enter(type))
                foreach (var element in formatter.Elements)
                    In(element, utf8);
        }
        else if (type is INamedTypeSymbol { IsGenericType: true } named)
        {
            if (immutable)
            {
                if (Enter(type))
                    foreach (var element in TypeNames.AllTypeArguments(named))
                        In(element, utf8);
            }
            // A closed generated formatter can write some of its arguments. Its declaration reports its own members.
            else if ((code.Generated || code.Name == TypeNames.Core + "CachedFormatter") && Enter(type))
            {
                foreach (var (value, _) in facts.WrittenParameters.ValuesOf(named))
                    In(value, false);
            }
        }
    }

    // Each type once, and no more than a bound of them: a generic that holds a larger one of itself never repeats.
    private bool Enter(ITypeSymbol type) =>
        (_seen ??= new(SymbolEqualityComparer.Default)).Count < RawRules.MaxSearched && _seen.Add(type);
}
