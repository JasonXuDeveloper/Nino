using Nino.Core;
using Nino.Immutable;

// Registered like Nino.Core's own BCL formatters: generated code and the runtime resolver both read these.
[assembly: NinoFormatter(typeof(ImmutableArrayFormatter<,>))]
[assembly: NinoFormatter(typeof(ImmutableListFormatter<,>))]
[assembly: NinoFormatter(typeof(ImmutableHashSetFormatter<,>))]
[assembly: NinoFormatter(typeof(ImmutableSortedSetFormatter<,>))]
[assembly: NinoFormatter(typeof(ImmutableQueueFormatter<,>))]
[assembly: NinoFormatter(typeof(ImmutableStackFormatter<,>))]
[assembly: NinoFormatter(typeof(ImmutableDictionaryFormatter<,,,>))]
[assembly: NinoFormatter(typeof(ImmutableSortedDictionaryFormatter<,,,>))]

[assembly: NinoFormatter(typeof(ImmutableSequenceInterfaceFormatter<,,>),
    typeof(System.Collections.Immutable.IImmutableList<>), typeof(System.Collections.Immutable.IImmutableSet<>),
    typeof(System.Collections.Immutable.IImmutableQueue<>), typeof(System.Collections.Immutable.IImmutableStack<>))]
[assembly: NinoFormatter(typeof(ImmutableDictionaryInterfaceFormatter<,,,>))]
[assembly: NinoFormatter(typeof(ImmutableSequenceBuilderFormatter<,,>),
    typeof(System.Collections.Immutable.ImmutableArray<>.Builder), typeof(System.Collections.Immutable.ImmutableList<>.Builder),
    typeof(System.Collections.Immutable.ImmutableHashSet<>.Builder), typeof(System.Collections.Immutable.ImmutableSortedSet<>.Builder))]
[assembly: NinoFormatter(typeof(ImmutableMapBuilderFormatter<,,,,>),
    typeof(System.Collections.Immutable.ImmutableDictionary<,>.Builder),
    typeof(System.Collections.Immutable.ImmutableSortedDictionary<,>.Builder))]
