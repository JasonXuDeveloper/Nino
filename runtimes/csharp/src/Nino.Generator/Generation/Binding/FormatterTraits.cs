using System;
using Microsoft.CodeAnalysis;

namespace Nino.Generator.Generation;

internal static class FormatterTraitsOf
{
    /// <summary>The first matching declaration on a Nino.Core formatter. Non-formatter arguments have null traits.</summary>
    public static FormatterTraits Of(NinoSymbols symbols, INamedTypeSymbol formatter,
        ReadOnlySpan<FormatterTraits?> argumentTraits)
    {
        int count = argumentTraits.Length;
        var last = count > 0 ? argumentTraits[count - 1].GetValueOrDefault() : FormatterTraits.None;
        var previous = count > 1 ? argumentTraits[count - 2].GetValueOrDefault() : FormatterTraits.None;
        if (symbols.FormatterTraitsAttribute is { } attribute)
        {
            foreach (var data in formatter.OriginalDefinition.GetAttributes())
            {
                if (!SymbolEqualityComparer.Default.Equals(data.AttributeClass, attribute))
                    continue;

                var args = data.ConstructorArguments;
                bool matches = args.Length switch
                {
                    2 => args[1].Value is int allMask && MatchesAll(argumentTraits, allMask),
                    4 => args[1].Value is int argumentCount && (argumentCount == -1 || argumentCount == count) &&
                         args[2].Value is int lastMask && Matches(last, lastMask) &&
                         args[3].Value is int previousMask && Matches(previous, previousMask),
                    _ => false,
                };
                if (matches && args[0].Value is int traits)
                    return FormatterTraits.Core | (FormatterTraits)traits;
            }
        }

        return FormatterTraits.Core;
    }

    private static bool Matches(FormatterTraits traits, int mask) => mask == 0 || (traits & (FormatterTraits)mask) != 0;

    private static bool MatchesAll(ReadOnlySpan<FormatterTraits?> argumentTraits, int mask)
    {
        if (mask == 0)
            return true;

        bool hasFormatter = false;
        foreach (var argument in argumentTraits)
        {
            if (argument is not { } traits)
                continue;
            if (!Matches(traits, mask))
                return false;
            hasFormatter = true;
        }

        return hasFormatter;
    }

    /// <summary>The traits of a closed formatter named by a <c>[NinoMemberFormatter]</c>.</summary>
    public static FormatterTraits Of(NinoSymbols symbols, INamedTypeSymbol? formatter)
    {
        if (formatter == null || !symbols.IsCoreFormatter(formatter))
            return FormatterTraits.None;

        int count = formatter.Arity;
        Span<FormatterTraits?> argumentTraits = count <= 32
            ? stackalloc FormatterTraits?[count]
            : new FormatterTraits?[count];
        for (int i = 0; i < count; i++)
        {
            argumentTraits[i] = FormatterRules.FormatterElement(formatter.TypeParameters[i], symbols) == null
                ? null
                : Of(symbols, formatter.TypeArguments[i] as INamedTypeSymbol);
        }

        return Of(symbols, formatter, argumentTraits);
    }
}
