# Nino.Immutable: file map

> Read when: reading or changing the System.Collections.Immutable formatters (package Nino.Immutable).

netstandard2.1 and net8.0 (trimmable, NativeAOT compatible) library, packed as `Nino.Immutable`: formatters for the
eight immutable collections, registered with `[assembly: NinoFormatter]` so generated code and the runtime resolver
bind them. Writes the bytes of the matching mutable collection. `audit-core` audits it; the
tree builders follow `runtime-internals` (building a runtime's own objects).

```
Nino.Immutable.csproj        targets, the Nino.Core reference (-p:NinoCoreTfm=netstandard2.1 picks a build),
                             System.Collections.Immutable on netstandard2.1, links Nino.Core's ObjectTypes.cs
                             (Internal/Layout) and HashFloodAdvice.cs (Internal/Validation)
ImmutableFormatters.cs       the [assembly: NinoFormatter] list of the formatters below
ImmutableCollections.cs      the one read of every collection built as a tree (ReadTree over IImmutableBuilder: a rented
                             array, or the items as they lie in the data), bounded thread-local immutable read cache,
                             duplicate-key checks (Distinct, AddAll)
Formatters/                  one formatter per collection, each written through Nino.Core's walks (NinoTreeWalk,
                             NinoGathered.WriteChain), its struct enumerator where a layout check fails;
                             ImmutableArrayFormatter.cs (as T[], wrapped without a copy), ImmutableListFormatter.cs,
                             ImmutableHashSetFormatter.cs, ImmutableSortedSetFormatter.cs, ImmutableQueueFormatter.cs
                             (its nodes, the count patched; read into its nodes), ImmutableStackFormatter.cs (its nodes,
                             written from their end; read into its nodes), ImmutableDictionaryFormatter.cs,
                             ImmutableSortedDictionaryFormatter.cs, ImmutableInterfaceFormatters.cs (canonical concrete
                             destinations) and ImmutableBuilderFormatters.cs (written from the array or the tree the
                             builder holds, read as the immutable collection is built, then its builder)
BuilderFields.cs             the builders' roots, versions and array through mirror classes, checked at startup; their
                             enumerators and AddRange otherwise
TreeBuilder.cs               the one builder of every AVL tree (a list's, a set's or a dictionary's nodes, a hash tree's
                             buckets) in one pass over items in order; TreeItems, the items where they lie
HashEntry.cs                 a key's hash and its item's place as one number, and the sort that puts them in order
HashTrees.cs                 ImmutableDictionary / ImmutableHashSet as their tree of hash buckets (mirror classes,
                             checked at startup, the builder's Add otherwise): built, and described for a write
                             (DictionaryTree.Nodes, SetTree.Nodes: each bucket's first item, then the tree of the
                             further ones that share its hash, the enumerator's order)
SortedTrees.cs               ImmutableSortedDictionary / ImmutableSortedSet / ImmutableList as their trees: built from
                             items in order, and described for a write (SortedDictionaryTree, SortedSetTree, ListTree;
                             PairNode, ListNode: the node ImmutableList and ImmutableSortedSet share)
StackNodes.cs                ImmutableStack / ImmutableQueue as their nodes (NinoChainNode, QueueView), written and read
                             through NinoGathered's chains, checked at startup: a queue's front stack, then its back one
                             as the queue keeps it reversed; their enumerators (Pop and Peek per element) for a back not
                             reversed yet and where the check fails
Properties.cs                [module: SkipLocalsInit]
```

## Rules for these files

- Read paths reach Nino.Core only through its public and `CompilerServices` API (`NinoEffectiveSettings` for the
  frozen settings); only `ObjectTypes.cs` and `HashFloodAdvice.cs` are compiled in. A formatter says only what its
  collection's storage is, never how an element is written or read, so each element kind takes Nino.Core's loop for it
  (`optimize`): a tree is an `INinoTreeNodes` struct with its mirror's offsets, handed to `NinoTreeWalk`; linked nodes
  are laid out as `NinoChainNode<T>` and go to `NinoGathered.WriteChain` and `ReadChain`; anything else is its struct
  enumerator, never `IEnumerable<T>`, through `NinoGathered.Enumerated`. Trees are built by `TreeBuilder` alone.
- A startup check builds its collections from enumerables, never through a `params` call (`ImmutableList.Create(a, b)`):
  the compiler binds that to the `ReadOnlySpan<T>` overload of the newer System.Collections.Immutable it compiles
  against, which Mono's lacks, and the check then fails there with `MissingMethodException`.
- The mirror classes must match the fields of every System.Collections.Immutable version users may have (1.5 to
  10.0 share them); `Usable` falls back to the builders when the layout check fails, and `runtimes/csharp/tests/Nino.RuntimeTests`
  has a `FastPaths` row for `HashTrees.Usable`, `SortedTrees.Usable`, `StackNodes.Usable`, `BuilderFields.Usable` and
  `BuilderFields.ArrayUsable`, so a runtime that falls back fails there.
