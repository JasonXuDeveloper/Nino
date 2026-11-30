using Microsoft.CodeAnalysis;

namespace Nino.Generator.Generation;

internal static class FormatterTraitsOf
{
    /// <summary>The first matching declaration on a Nino.Core formatter, using the already bound argument traits.</summary>
    public static FormatterTraits Of(NinoSymbols symbols, INamedTypeSymbol? formatter, int count,
        FormatterTraits last = FormatterTraits.None, FormatterTraits previous = FormatterTraits.None)
    {
        if (formatter == null || !symbols.IsCoreFormatter(formatter))
            return FormatterTraits.None;

        if (symbols.FormatterTraitsAttribute is { } attribute)
        {
            foreach (var data in formatter.OriginalDefinition.GetAttributes())
            {
                if (!SymbolEqualityComparer.Default.Equals(data.AttributeClass, attribute))
                    continue;

                var args = data.ConstructorArguments;
                if (args.Length == 4 && args[0].Value is int traits && args[1].Value is int argumentCount &&
                    (argumentCount == -1 || argumentCount == count) &&
                    args[2].Value is int lastMask && Matches(last, lastMask) &&
                    args[3].Value is int previousMask && Matches(previous, previousMask))
                    return FormatterTraits.Core | (FormatterTraits)traits;
            }
        }

        return FormatterTraits.Core;
    }

    private static bool Matches(FormatterTraits traits, int mask) => mask == 0 || (traits & (FormatterTraits)mask) != 0;

    /// <summary>The traits of a closed formatter named by a <c>[NinoMemberFormatter]</c>.</summary>
    public static FormatterTraits Of(NinoSymbols symbols, INamedTypeSymbol? formatter)
    {
        if (formatter == null || !symbols.IsCoreFormatter(formatter))
            return FormatterTraits.None;

        var args = formatter.TypeArguments;
        int count = args.Length;
        return Of(symbols, formatter, count,
            count > 0 && args[count - 1] is INamedTypeSymbol last ? Of(symbols, last) : FormatterTraits.None,
            count > 1 && args[count - 2] is INamedTypeSymbol previous ? Of(symbols, previous) : FormatterTraits.None);
    }
}
