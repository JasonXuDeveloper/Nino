using System;

// Linked into the generator so it reads the same flag values that Nino.Core writes in formatter metadata.
#if NINO_GENERATOR
namespace Nino.Generator.Generation
#else
namespace Nino.Core
#endif
{
    /// <summary>
    /// What generated code knows about a formatter beyond its name: which of Nino.Core's formatters it is, and how it
    /// reads and writes. The generator reads these flags from formatter metadata and uses them when emitting code.
    /// </summary>
    [Flags]
    internal enum FormatterTraits
    {
        None = 0,

        /// <summary>One of Nino.Core's formatters.</summary>
        Core = 1,

        /// <summary><c>StringFormatter</c> (UTF-16): generated code calls the reader and writer directly.</summary>
        String = 1 << 1,

        /// <summary><c>Utf8StringFormatter</c>: generated code calls the reader and writer directly.</summary>
        Utf8String = 1 << 2,

        /// <summary><c>UnmanagedFormatter&lt;T&gt;</c>: the value's raw memory.</summary>
        Raw = 1 << 3,

        /// <summary><c>ObjectFormatter</c>.</summary>
        Object = 1 << 4,

        /// <summary><c>CachedFormatter&lt;T&gt;</c>: the formatter is resolved at runtime.</summary>
        Cached = 1 << 5,

        /// <summary>
        /// Reads and writes without a loop over elements in the generated body, and never passes the reader's or writer's
        /// address to a call that is not inlined: strings, nullable raw values, raw arrays and lists, and dictionaries of
        /// raw keys and raw or UTF-16 string values.
        /// </summary>
        Flat = 1 << 6,

        /// <summary>The generated formatter of the type itself.</summary>
        Generated = 1 << 7,

        /// <summary>Reads without creating reference or deferral state in its reader.</summary>
        PreservesReadContext = 1 << 8,
    }
}
