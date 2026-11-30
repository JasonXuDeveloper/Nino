using System;

namespace Nino.Core
{
    /// <summary>
    /// Traits the generator may assume for this formatter. The first matching declaration wins.
    /// Each nonzero mask requires at least one of its flags on the corresponding type argument.
    /// </summary>
    [AttributeUsage(AttributeTargets.Struct, AllowMultiple = true, Inherited = false)]
    internal sealed class NinoFormatterTraitsAttribute : Attribute
    {
        public NinoFormatterTraitsAttribute(FormatterTraits traits, int argumentCount = -1,
            FormatterTraits last = FormatterTraits.None, FormatterTraits previous = FormatterTraits.None)
        {
        }
    }
}
