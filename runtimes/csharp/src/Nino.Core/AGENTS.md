# Nino.Core: file map

> Read when: reading or changing anything in `runtimes/csharp/src/Nino.Core` (the runtime: the public API, formatters, Reader/Writer, settings, polymorphism, pooling, the internal fast paths).

The runtime every generated formatter calls, packed as `Nino.Serialization`; netstandard2.1 (Unity and
Mono: no hardware intrinsics), net8.0 and net10.0 (trimmable, NativeAOT compatible).
`audit-core` audits this directory, `audit-security` its read paths, `optimize` their machine code.

When you add, rename or delete a file here, update its line (`tools/agents.sh --check` fails on a `.cs` file it does
not find named here).

## Root

```
NinoSerializer.cs            the public Serialize<T> / SerializeBoxed (to a byte[], an IBufferWriter<byte>, a Writer or
                             a Stream; SerializeAsync / SerializeBoxedAsync),
                             GetFixedSize<T>, IsSupported; byte[] results go through the scratch buffer (NinoScratch)
NinoDeserializer.cs          the public Deserialize<T> (a new value, or into an existing one by ref) / DeserializeBoxed,
                             from a span, a ReadOnlySequence<byte>, a Reader or a Stream (read to its end;
                             DeserializeAsync / DeserializeBoxedAsync)
NinoSettings.cs              every process-wide setting (MaxDepth, MaxCollectionLength, MaxHashCollisions, Untrusted,
                             pool sizes, SetRecycler<T>), plain fields frozen on first use (NinoLimits)
NinoDataException.cs         the exception every check of the data throws (an InvalidOperationException)
NinoNullable.cs              NinoNullable<T>: a nullable value whose memory is always clean (its presence a whole T), a
                             raw struct written as that memory everywhere (two T a value; the bytes of a T? run where T
                             is as large as its alignment)
NinoKernels.cs               NinoKernels: native Permute / Interleave32 / NormalizeBoolSlots / NullableSlots / Narrow / Widen /
                             NarrowAscii / WidenAscii function pointers the netstandard2.1 build calls when registered (Unity's Burst and WebGL
                             kernels), with their scalar forms
Properties.cs                [module: SkipLocalsInit]
```

## Attributes/

```
NinoTypeAttribute.cs         [NinoType]: marks a type for the generator (autoCollect, includeNonPublicMembers,
                             inheritedBySubtypes, format, trackReferences)
NinoFormat.cs                NinoFormat: Positional, VersionTolerant, Keyed (also compiled into the generator)
FormatterTraits.cs           formatter flags shared with the generator
NinoFormatterTraitsAttribute.cs  the internal declarations of formatter traits and their type argument conditions
NinoMemberAttribute.cs       [NinoMember(index)]: selects and orders members under [NinoType(false)]
NinoIgnoreAttribute.cs       [NinoIgnore]: skips a member a [NinoType] collects
NinoUtf8Attribute.cs         [NinoUtf8]: a string member written as UTF-8
NinoFormerNameAttribute.cs   [NinoFormerName]: a type's former name (its type id) or a keyed member's former names
NinoConstructorAttribute.cs  [NinoConstructor]: the constructor deserialization uses
NinoFactoryAttribute.cs      [NinoFactory]: a static method Nino calls to create an instance (a pool, ...)
NinoPooledAttribute.cs       [NinoPooled]: the generator adds ReturnToPool() and pool hooks to a sealed class
NinoCallbackAttributes.cs    [NinoOnSerializing], [NinoOnSerialized], [NinoOnDeserializing], [NinoOnDeserialized]:
                             methods the generated formatter calls around writing and reading a value
NinoMemberFormatterAttribute.cs  [NinoMemberFormatter(typeof(F))]: a member written by a formatter of the user's
NinoFormatterAttribute.cs    [assembly: NinoFormatter(typeof(F<>))]: registers a struct formatter for the generator and
                             the runtime resolver alike (rules shared through NinoFormatterBinding)
NinoCreatedAttribute.cs      [NinoCreated] on a formatter's type parameter: the formatter creates it (NinoActivator)
NinoRawAttribute.cs          [NinoRaw] on a formatter's type parameter: bound only to types written as raw bytes
NinoTypeLayoutAttribute.cs   [assembly: NinoTypeLayout]: the published wire layout of a [NinoType] (read by nino-gen,
                             the corpus); NinoHeader
NinoLayoutsAttribute.cs      [assembly: NinoLayouts(@"...")]: an assembly's layout baseline (TOML) the analyzer checks
                             changes against; [Conditional("NINO_LAYOUTS")], so never in metadata
```

## CompilerServices/ (public, for generated code)

```
FormatterInterfaces.cs       INinoBodyFormatter<T> (+ NinoBodyTraits), INinoRawBodyFormatter<T>, INinoHeadedBody<T>
                             (the presence byte in the body's first reservation), INinoTopFormatter<T>
                             (whole payloads), INinoRawFormatter and INinoCursorBody (markers, tested as a type: raw
                             values; a class body that uses only its reader's or writer's cursor, which a run keeps in
                             a local)
NinoPrefetched.cs            NinoPrefetched.At: the prefetch generated INinoFormatter.PrefetchMembers calls
NinoObject.cs                header handling of generated class formatters: presence byte / type id / reference header,
                             then the body; the ...Raw forms write header and raw body into one reservation;
                             ReadRunItem: a class body read at a run's cursor
NinoDispatch.Mapped.cs       a base's write through its exact-type table (WriteMap): the loops of four-byte bodies, of
                             copies (handing over once other bodies are common), of scattered objects looked up a block
                             ahead, and of every other run
NinoDispatch.Runs.cs         a base's writes through its compare chain: the element items of NinoItemRuns' one write loop
                             (a value, a value behind a raw or an encoded key) over the generated cases; a row, keyed or
                             free entries, nodes, and bodies through the writer (DeepCases); the registry's fallback
                             (WriteOther)
NinoDispatch.Read.cs         the one read loop of a base's runs (ReadItems: a case reads its item and returns the next
                             one), a refill through the exact-type table (ReadMap), the deep path, the last item, and an
                             item no case takes (ReadOther)
NinoDispatch.cs              INinoWriteCases and INinoReadCases: the exact writes and the reads by type id a generated
                             base gives those loops; NinoDispatch.WriteMap: the exact-type table, and its loops without
                             a call (WriteWordBlock, WriteCopyBlock)
NinoItemChain.Groups.cs      NinoGroup: the chain a generated body is, two to four parts in a tree (#451)
NinoItemChain.Blocks.cs      NinoBlockAt: members copied as one block, its bools checked in its bytes (INinoBlockCheck,
                             NinoUnchecked, NinoBlockCheck: #444; layout proofs use NinoBlockCheck and an uninitialized
                             instance)
NinoItemChain.Properties.cs  INinoProperty and NinoPropertyAt, a member reached through its accessors (the bottom item over
                             a local copy); NinoReference, a class's slot in code shared over classes
NinoItemChain.Regions.cs     the parts of keyed and version-tolerant bodies (NinoRegionItem: the length-prefixed region,
                             NinoEntriesItem: a keyed region read whole, NinoKeyItem: a member's key and length or an
                             already framed payload, INinoKey, NinoTolerantItem: a member past the region's end keeps its
                             value); NinoKeyedEntry, an entry's length as the generated read of one keyed body checks it
NinoItemChain.Values.cs      the bottom items of values (NinoRawItem, NinoStructItem, NinoRawFormatterItem,
                             NinoNativeWordItem, NinoBoolItem, NinoValueItem, and NinoSlotItem: a raw T?'s single value, its
                             size a generator literal through INinoSize)
NinoItemChain.Text.cs        the bottom items of strings (NinoUtf16Item, NinoUtf8Item)
NinoItemChain.cs             the one item chain of #355, every composite's (a pair, a value tuple, a dictionary's entry,
                             a generated flat type): INinoItem (INinoReadItem, INinoWriteItem: a run's element or a part
                             of one, read and written at a cursor over one base, `ref byte item`), NinoLeaves (what an
                             item leaves to its element's formatter), INinoMember (where a member lies: a generated field
                             accessor, a constant offset, NinoWhole, the item itself, or NinoOffset, an offset as data for
                             composites holding a class), NinoMemberAccess, a member's item (NinoItemAt<TMember, TItem>),
                             the chain Nino.Core composes at run time (NinoItemAt<TMember, TItem, TNext>, NinoItemFirst: the
                             first item at the element's start), and a part of a long body with a method of its own for its
                             write and its read (NinoPartCall, the position by value: the loops' locals budget, #456)
NinoFlat.cs                  the generator seam of #355: INinoFlatLayout (construction, exact type, type id) and
                             NinoFlat<TLayout, TBody>, which a generated flat class derives over its chain of items: runs
                             (Write/ReadSealed, Write/ReadTyped and their rows in the caller's loop; INinoFixedBody: every
                             body one size), whether a base's run goes through its items (TakesRun), and one body's write
                             (WriteBody out of line, WriteInline, WriteTop a whole payload); one body is read by the
                             formatter's own code; the
                             element items of a class (Sealed: presence byte, read into held objects as Held and new ones
                             as Made; Typed: type id and exact type), which also make a flat body nested in another one
                             item of its chain (through the generated non-generic Nested struct); a body a base's
                             dispatch reads at its cursor (ReadDispatchBody);
                             NinoFlatValues<TBody>, a generated flat struct's runs, each element in place
NinoOutlined.cs              the methods that hold a class body too large to inline (INinoOutlinedBody), each with a
                             writer of its own in registers: a value behind its presence byte, the body alone, a whole
                             payload
NinoDirect.cs                the top-level calls with the formatter the generator resolved (what interceptors call; the
                             sequence and Stream forms, the latter through NinoStreams; ...Prefetched only for older
                             generated interceptors, the ordinary run now picks the prefetch)
NinoRun.cs                   NinoRun: the run cursor over any contiguous storage (first value, count, stride, the in-use
                             test of free entries; the key's offset and write only in the run of a pair's values), what
                             INinoFormatter.WriteRun and ReadRun take (by `in`: a copy waits for the stores that built
                             it), the one way a run of items is made (Items: a set's values, a pair's values with their
                             keys), and the pieces of a loop over it (Next, Skips, WriteKey, Value, Slot; WriteEach and
                             WriteDeepRow, the deep path, through NinoRuns.WriteLoop; WriteRow, a row for a formatter
                             without a row loop of its own)
NinoReadCursor.cs            NinoReadCursor: the one position of a read through items (next byte, bytes left, the raw
                             bytes of an element checked at once and held), which the parts of a chain move themselves;
                             ReadAt, an item read for a caller that keeps its own position
NinoWriteCursor.cs           NinoWriteCursor: the one position of a write through items (next byte, free bytes), taken from
                             the writer once and given back around a formatter's write; Write, an item written for a
                             caller that has a writer
NinoBlockMap.cs              NinoBlockMap: where a block's bytes lie in a value's memory, built item by item (Item)
NinoBlocks.cs                NinoBlocks: the items of composites (ItemSize, WriteItem, ReadItem: raw, or a block through
                             constrained calls), and the offsets NinoBlockMap is built from
NinoEffectiveSettings.cs     the frozen settings, for Nino's own packages (Nino.Immutable)
NinoGathered.cs              the seam for Nino's own packages (Nino.Immutable) to the shared writes and reads of
                             collections that are not one run: INinoGatherSource<T> (walked a chunk at a time),
                             INinoNodeWalk (the next node and its element's place, NinoNodes), NinoGathered (Write,
                             WriteReversed, Enumerated over a struct enumerator; WriteChain, WriteChainReversed,
                             ReadChain, ReadChainReversed over nodes laid out as NinoChainNode<T>)
NinoChainNode.cs             NinoChainNode<T>: an element and the next node, laid out as the nodes of the BCL's stacks
NinoTreeWalk.cs              NinoTreeWalk: the one write of every binary tree (SortedSet's, the immutable collections'),
                             from a description of its nodes (INinoTreeNodes with NinoTreeOffsets: the children, the
                             empty node, where the element, or the key and the value, lie); elements of a fixed size by
                             a recursion into one reservation, others through NinoNodes; Gives, the walk a startup check
                             compares
NinoTreeInput.cs             NinoTreeInput<T>: the sorted items a tree is built from (an array or a raw wire run read
                             unaligned), for Nino's own packages (Nino.Immutable)
NinoUnsafe.cs                unaligned little-endian memory access, ReadBool, array allocation, type queries; used by
                             Reader, Writer and generated code
NinoUnsafe.Copy.cs           NinoUnsafe.Copy and its parts, the one ladder of block copies by size: two or four moves
                             that overlap, one loop of vectors for every width, Memmove beyond; runs that share bytes
                             are copied right; CopyElements, the one copy of raw values into their storage
Registration/                what a generated registry calls at startup:
  NinoGeneratedAttribute.cs  [NinoGenerated]: marks an assembly with generated code, names its registry
  INinoRegistry.cs           INinoRegistry: an assembly's generated registry (lazy registration by type id)
  NinoTypes.cs               NinoTypes: how a generated registry registers a concrete [NinoType], its formatter and its
                             handler in one call (Register, RegisterFixed, RegisterTop, RegisterTracked)
  NinoSubtypes.cs            NinoSubtypes<TBase>: the registry of a base type's subtypes by type id
  NinoSubtypeHandler.cs      NinoSubtypeHandler: writes and reads one registered type; the registry's entry
  NinoParameterMarks.cs      what a formatter's type parameters require ([NinoRaw], unmanaged, [NinoCreated]): their
                             attributes, or where the runtime drops them (IL2CPP) the marks Nino.Core registers for its
                             own formatters and generated registries for the formatters they register (Register)
  NinoFunctionPointerFields.cs the delegate* fields of structs, by assembly and runtime name, as generated registries
                             register them (Register, merged across registries): the one source layouts take function
                             pointers from
  NinoLayoutOffsets.cs       NinoLayoutOffsets: the compiled offsets of the generic structs IL2CPP lays out in two ways,
                             as generated registries register them (the generator's SplitLayouts); NinoLayout measures
                             those structs from them
```

## Formatters/

```
NinoFormatter.cs             INinoFormatter<T> (Serialize, Deserialize; capability members with defaults: FixedSize,
                             WriteFixed, BlockMap, ReadBlock, internal slots with a slot's single value at a reference
                             (WriteAt, ReadAt), and a composite's ItemsMayRecycle, RecycleItems) and the non-generic
                             INinoFormatter it
                             extends (BodyTraits; the hooks of a run, one question for every collection: HasRunLoop with
                             WriteRow, a row after its count, and WriteRun; HasKeyedRunLoop, values behind a key;
                             HasReadRun, ReadRun;
                             HasFlat, whether those are the item loops over a flat body; the prefetch of long collections of
                             classes: PrefetchBytes, HasMemberPrefetch, PrefetchMembers; internal HasSizedWrite,
                             HasExternalWrite, HasCursorItem: a formatter that is an item, HasCursorRun, ReadCursorRun: a run
                             of pairs holding strings from the data and the bytes left; RecyclesItems);
                             NinoFormatterBase<T> and its struct wrappers (StructFormatter, FixedStructFormatter,
                             TopStructFormatter, NestingFormatter), RawFormatter, NinoSized, INinoRawArrayFormatter,
                             CachedFormatter<T> (which forwards the wrapped formatter's run hooks, a call per run)
NinoFormatterCache.cs        NinoFormatterCache<T>: the formatter of T (registered by generated code, else resolved);
                             NinoRaw<T>, NinoTopFormatter<T>, NinoRawArray<T> as static readonly fields;
                             NinoMissingFormatter<T> (the never-null stand-in of a type without one)
NinoFormatterResolver.cs     builds formatter types by reflection for unregistered types, applying the
                             [NinoFormatter] registrations with the generator's rules
BuiltInFormatters.cs         the [assembly: NinoFormatter] table of the BCL formatters below (generator and resolver read it)
BoxedFormatter.cs            BoxedFormatter: NinoFormatterCache<T> for a runtime Type (the Boxed APIs)
PrimitiveFormatters.cs       UnmanagedFormatter<T> (raw bytes), RawValueFormatter<T>, IntPtr / UIntPtr (8 bytes),
                             DateTimeOffset, String (Latin-1 or UTF-16), Utf8String, Nullable,
                             UnmanagedNullableFormatter (a raw T?: one presence byte and the value alone, a slot of
                             a fixed size as the element of any collection), ObjectFormatter
Collections/                the collection formatters, a folder per kind:
  Arrays/
    ArrayFormatter.cs        general T[] and reuse
    UnmanagedArrayFormatter.cs contiguous unmanaged arrays
    NullableArrayFormatter.cs raw T?[] at a fixed stride
    ArraySegmentFormatter.cs array segment read and write
    MultiDim.cs              the one codec of ranks 2 and up (lengths, which array a read fills, staged reads, writes into a
                             foreign buffer), a rank as a type (IRank), and the shells of ranks 2–4
    HigherRankArray.cs       the shell of ranks 5–32, and their elements where no reference reaches the first (netstandard2.1)
    BitArrayFormatter.cs     bit-packed arrays
  Sequences/
    ListFormatters.cs        general, unmanaged block and raw nullable lists
    InterfaceFormatters.cs   sequence, set and producer/consumer interfaces
    CollectionFormatter.cs   ICollection<T> enumeration and refill
    HashSetFormatter.cs      HashSet and derived sets: its entries as a run, written, and read through NinoEntries
    FrozenSetFormatter.cs    frozen set snapshots
    ReadOnlySetFormatter.cs  read-only set snapshots
    QueueFormatter.cs        Queue and derived queues, with a checked backing ring
    StackFormatter.cs        Stack and derived stacks, bottom-to-top wire order
    PriorityQueueFormatter.cs PriorityQueue and its unordered items view (net8.0 and net10.0 builds only)
  Dictionaries/
    DictionaryFormatter.cs   Dictionary and derived types
    DictionaryViewFormatters.cs concrete dictionary key and value views through the sequence drivers
    DictionaryLikeFormatter.cs any IDictionary implementation
    FrozenDictionaryFormatter.cs frozen map snapshots
    OrderedDictionaryFormatter.cs insertion-ordered pairs and comparer-aware refill
    InterfaceDictionaryFormatter.cs dictionary interface values
    KeyValuePairFormatter.cs standalone pairs and their block shape
    LookupFormatters.cs      groupings, lookups and their concrete backing types
  Legacy/
    LegacySequences.cs       non-generic object sequences, string lists and the enumerator adapter
    LegacyDictionaries.cs    non-generic object maps and DictionaryEntry, with staged commits
    LegacyHashGuard.cs       checks legacy hash collisions against the destination's equality comparer
    LegacyOrderedStorage.cs  checked ListDictionary linking and ordered SortedList reads
    SpecializedStrings.cs    string pairs and ordered sequences of names with multiple values
  Concurrent/
    ProducerConsumerFormatter.cs concurrent collection snapshots and refill
    ConcurrentStackFormatter.cs the same for ConcurrentStack, its refill through Clear and Push themselves
    BlockingCollectionFormatter.cs blocking collection snapshots and refill
TupleFormatters.g.cs         ValueTuple and Tuple of 1 to 8 items, blocks where their items are, their items recycled
                             (a Tuple's too), a value tuple of two to seven composed on a run from its items into the
                             one chain of items (NinoItems); a Tuple of strings and fixed items moves at one local cursor
                             (NinoCursor), one of fixed items alone into an array of its size (generated by
                             runtimes/csharp/tools/CodeGen; do not edit)
Bcl/                         standalone BCL formatters, one file per type:
  BigIntegerFormatter.cs, UriFormatter.cs, VersionFormatter.cs, StringBuilderFormatter.cs,
  CultureInfoFormatter.cs, TimeZoneInfoFormatter.cs, LazyFormatter.cs
Buffers/                     MemoryFormatters.cs (Memory and ReadOnlyMemory), ReadOnlySequenceFormatter.cs
```

## IO/

```
Reader.cs                    ref struct Reader (partial, a file per concern): its fields, constructors and the cursor
                             (the only code that reads the position fields, per target)
Reader.References.cs         back references (ReadReference, SetReference) and the depth of struct bodies (EnterStruct)
Reader.Regions.cs            slices and length-prefixed regions, deferred bodies and the sections after them
Reader.Values.cs             position, blocks, unmanaged values, lengths checked before allocating, presence, raw bytes
Reader.Strings.cs            strings (Latin-1 or UTF-16 through NinoStrings, UTF-8), shared or reused; ReadUtf8At, the
                             cursor form of a UTF-8 read
Writer.cs                    ref struct Writer (partial, as Reader): writes into a NinoArrayBufferWriter (Flush when
                             done); its fields, the cursor, Flush and reserving buffer space (growing it)
Writer.References.cs         back references (WriteReference) and the depth of struct bodies (EnterStruct)
Writer.Regions.cs            patched lengths, regions and deferred bodies
Writer.Values.cs             unmanaged values, lengths and presence, raw bytes, reservations for counted elements
Writer.Strings.cs            strings (NinoStrings) and UTF-8, each one method at a cursor (WriteText, WriteUtf8: the free bytes in
                             and what is left of them out), which the item loops call too; Utf8MaxSize
NinoArrayBufferWriter.cs     the pooled, growable IBufferWriter<byte> Writer writes into
NinoWire.cs                  the wire constants (null length, presence bytes, headers; also compiled into the generator)
NinoDepth.cs                 depth bounds: bodies past Inline (128) open bodies are deferred; the limit is MaxDepth
NinoDeferral.cs              deferred bodies of one call (NinoDeferredBody<T, TFormatter>, NinoDeferrals)
NinoCallContext.cs           NinoReadContext / NinoWriteContext: back references and deferrals of one call, rented per thread
```

## Polymorphism/

```
NinoPolymorphic.cs           NinoPolymorphic.TryRegister; SubtypeHandler / TrackedSubtypeHandler (created by NinoTypes)
NinoRegistry.cs              NinoRegistry: runs the generated registries (module initializers, Unity hooks, lazy
                             lookups; re-entrant), Remove for unloaded assemblies
NinoTypeId.cs                NinoTypeId: FNV-1a type ids of runtime-form type names ([NinoFormerName] replaces it)
NinoReferences.cs            reference tables of one call (write: identity hash, read: by number) for trackReferences
NinoUnknownIds.cs            type ids a polymorphic read did not find, cached so a repeated unknown id costs nothing
```

## Pooling/

```
NinoActivator.cs             NinoActivator<T>: creates the instances Nino needs (a registered creator: the [NinoFactory]
                             method, else new T(); resolved by reflection for types generated code never saw)
NinoPool.cs                  INinoPooled, NinoPool<T> (per-thread stacks over a shared one); NinoPoolLine and
                             NinoPoolThreadLine, the padded structs that keep its hot fields on a cache line of their own
NinoRecycler.cs              NinoRecycler<T> / NinoRecycler: where reuse deserialization sends the instances it drops,
                             and the ownership rules of a formatter's Deserialize(ref T); the elements a collection drops,
                             a composite's items recycled as its formatter composes them (DiscardAll, MayRecycle<T,
                             TFormatter>, Recycle<T, TFormatter>)
```

## Internal/

### Internal/Collections/Storage/

```
CollectionFields.cs          those fields at the offsets CollectionViews found (SetEntry, MapEntry with their items'
                             offsets, LinkedNode), the in-use test of a set's or a dictionary's entries (InUse), their
                             runs (Run: in use, or new ones a read fills), whether their entries are blocks on this runtime
                             (EntryBlocks, the startup proof), where a KeyValuePair keeps its items (PairLayout, PairMirror)
NinoStorageElement.cs        the storage elements (#355): a set's, a concurrent queue's and a dictionary's entry as the
                             element of its run, its value (INinoEntry), or its key and value, at their offsets, the
                             rest of its stride skipped (NinoEntryFormatter, NinoMapEntryFormatter: the entry's fields
                             read as fields, also in code shared over a class): a block where its items are, so the
                             block kernels move a run of them; NinoMemoryItem, an item moved as its memory (a set's
                             slots)
CollectionViews.cs           field layouts of List, Stack, Queue, LinkedList, HashSet, Dictionary, SortedList, SortedSet,
                             SortedDictionary per runtime (offsets, the first candidate that passes), as static fields;
                             how a set and a dictionary mark free entries (SetFree, MapFree)
CollectionViews.Mirrors.cs   the candidates: mirror classes per runtime, the fields by name (UnsafeAccessor, net10.0)
CollectionViews.Checks.cs    the startup checks of each candidate against an instance with known contents
OrderedStorage.cs            a .NET 10+ OrderedDictionary's entries written as one run of pairs, filled by a read and
                             linked as a dictionary's (HashLinks); the public API where the layout check fails
ConcurrentStackNodes.cs      CoreLib's ConcurrentStack as its chain of nodes (NinoNodes): a snapshot written, a new one
                             read into its nodes, startup-checked for each element layout
ConcurrentBagQueues.cs       ConcurrentBag's work-stealing rings: written frozen, a new bag read into this thread's
ConcurrentQueueSegments.cs   ConcurrentQueue's segments: written from CoreLib's preserved snapshot (QueueSlotWalk, or
                             runs of slots), a new queue read into the slots of one
ListAccess.cs                a List<T>'s elements as a span (CollectionsMarshal, its fields, or copies); TryUnwrap, the
                             span under a read-only or observable collection that wraps an array or a list
PriorityQueueHeap.cs         a .NET 8+ PriorityQueue's heap as one run of pairs, written also through its items view
                             and read in place for any element and priority (Write, Adopt: published once in heap
                             order); verified offsets
                             on .NET 8/9, typed accessors on .NET 10+
SortedSetNodes.cs            SortedSet<T> red-black trees built in one pass (SortedSetTrees), and the description of
                             their nodes NinoTreeWalk writes them from (SortedSetNodes<T>); whether keys ascend
                             (InOrder), also for the sorted dictionaries' keys and pairs; DefaultOrder and CustomOrder,
                             which comparer an order check calls (PriorityQueueHeap's too)
NinoCollectionViews.cs       reads into the backing storage shared by Queue and Stack formatters
```

### Internal/Collections/Hashing/

```
ConcurrentTables.cs          the same for ConcurrentDictionary (mirror classes per runtime, Builder: each pair read into
                             the node that keeps it), and its nodes walked along its buckets' chains for a write
                             (BucketNodeWalk)
ConcurrentTables.Checks.cs   its startup checks (the layout, the hash mask, chains, a built table)
HashLinks.cs                 the one link of every table a read filled (HashLinks<TKey, TValue, TShape>): hashes the
                             keys and puts each entry into its bucket, counting collisions against MaxHashCollisions; a
                             set, a dictionary and an ordered one told apart by a type (IHashTableShape); the key's
                             own type says how it hashes and whether two are linked a round (KeyKind)
HashTables.cs                which of them links the entries of a new HashSet, Dictionary or OrderedDictionary (Link),
                             one entry added to a table in use (Insert, Added), Unlink, which empties a table whose fill
                             was rejected (NinoFill in NinoEntries.cs), and what the types alone decide (Plan); a
                             dictionary's null key is invalid data
HashTables.Checks.cs         its startup checks (the hashing of each implementation, chains, references and strings)
NinoStringTables.cs          sets of strings and dictionaries keyed by them, read by the item loops: into the entries and
                             linked afterwards, or one by one through the table's add where its buckets are guarded
```

### Internal/Collections/Traversal/

```
NinoCollections.cs           shared collection helpers (rented reads of collections built in one go, enumerable writes
                             through the gather, AddAll), including RentedItems (a borrowed array as ICollection<T>)
NinoKind.cs                  the one element-kind decision every collection reads: NinoKind<TFormatter> (what a formatter
                             says of every value, read once: Traits, IsString, Strings, Cursor, the run loop, prefetch,
                             the sized and external top-level writes), NinoKind<T, TFormatter> (NinoElementKind: raw,
                             slot, block or per value, with Stride, MinWire, CopiedWhole, ReadOverwrites, Heavy,
                             HeavyHashed), NinoKind.Of / Stride (read behind the no-references guard)
NinoRuns.cs                  the one write of a run (NinoRun) of any stride and the one read of values in a row, over
                             <T, TFormatter> only (Write, Read: arrays, lists, spans, a ring in two segments, a set's or a
                             dictionary's entries, each the element), each kind by its kernel, a formatter's own loops in
                             one call through its run hooks, strings and pairs holding them by the item loops, the rest
                             through the one loop per direction (WriteLoop, ReadLoop; WriteEach, ReadEachValue out of line);
                             KeyOf: the keys a pair's run writes
NinoRuns.Read.cs             its reads, with NinoPayload: an already bounded raw payload copied, with the checked copy for
                             layouts that require validation
NinoItemRuns.cs              the item loops (#355), one per direction (WriteItems, ReadItems), over any INinoItem: strings,
                             pairs and tuples holding them, flat classes and structs. Type arguments say what differs:
                             the item, where the elements lie (INinoRunShape: Packed, Spaced, Entries with free ones), and
                             what becomes of one read (INinoRunStore: InPlace, FreshEntries, a table's adds). A row of
                             classes whose bodies all have one size checks its room once, in front of the loop
                             (WriteFixedRow, its item Fitting). A read leaves its loop for an element the item leaves (a
                             subtype, another id) and takes the rest of the run element by element where they leave
                             often (MixedRun); a run deeper than NinoDepth.Inline goes through the formatter
NinoItems.cs                 what a composite of any number of items (a KeyValuePair, a value tuple of two to seven, a
                             dictionary's entry) does on a run, composed once from its items at their offsets: the
                             cursor form (Part, Pair, Cursor; each item's bottom item picked outside the loop into the
                             one chain of items, NinoItemAt over NinoOffset: a pair by Write and Read, statically, as
                             code shared over a class needs, three items or more through a plan); recycling is
                             NinoRecycler's per item
NinoItems.Loops.cs           the run loops of a pair whose second item has one of its own (RunLoop, WriteRun), or whose
                             key has (a polymorphic key beside 4 or 8 bytes, Shifts), and of pairs that need the reader
                             or writer between their items (Mixed: WriteMixed, ReadMixed)
NinoItemPlan.cs              the plan of three items or more (INinoItemPlan, NinoItemPlan, declared last item first) and
                             its ends: the run as it is, one with a key in front of each element, one of objects
NinoNodes.cs                 the one write of a collection that keeps each element in a node or a slot of its own: a
                             walk (INinoNodeWalk) gives the next node, and the element is written from there: at its
                             place in one reservation (INinoFixedItem), at the writer's cursor (a string: WriteItems),
                             through its formatter, or, a tuple that holds references, by rows of 16 moved as a run
                             (Row, WriteRows)
NinoNodes.Chains.cs          chains of nodes (ConcurrentStack, ImmutableStack, ImmutableQueue): the walk along their
                             links, the write from their end (fixed-size elements that are few or wide counted and
                             filled in, others through a row on the stack, FillRow: one long one of values, ValueRow, or
                             a few that hold references, Rows; the rest gathered), and the one read into new nodes
                             (ReadChain)
NinoNodes.Trees.cs           the walks of trees that keep their ancestors on the stack (NinoNodeTree, NinoHashNodeTree)
NinoFixedItem.cs             INinoFixedItem: an element, or a key and its value apart in their node, whose wire bytes
                             are always as many (NinoFixedItem, NinoFixedPair)
NinoEntries.cs               the one read of a set's and a dictionary's entries (NinoEntries: a block scattered into new
                             entries, or value by value through NinoRuns.ReadLoop, filled then linked from the first
                             entry), over the collection's own layer (INinoHashTable: SetTable, MapTable; fallback
                             adds through the collection when a direct fill is unavailable); NinoFill, the one guard
                             that empties a reachable table when its fill ends early; Replay, a filled map's pairs added
                             one by one where the runtime has to randomize its strings' hashing
NinoCursor.cs                which values the item loops move (Own: strings by their formatter's type, pairs by
                             INinoFormatter.HasCursorRun; Item: a value read as one or a slot's value) and the cursor
                             read and write of one item (ReadAt, WriteSpace,
                             Write: a dictionary's merge, a Tuple's items)
NinoElements.cs              the read policies of array-like formatters (capacity budgets, ReadGrowing, EnsureLength,
                             NewOrSame/Publish; MinWireSize, CopiedWhole, ReadOverwrites from NinoKind), the one-block
                             write and the one-value write and read of a sequence not held in a run
NinoNesting.cs               which types can hold themselves through collections (they count depth per level)
NinoPrefetch.cs              software prefetch for long top-level collections of scattered objects: the gate (formatter,
                             length against the last-level cache, allocation order sampled), the loops in runs, the
                             out-of-line helper per run; Threshold and ReverseReadIsLocal of a formatter's PrefetchBytes
NinoDictionary.Write.cs      raw and formatted entry runs and enumeration fallback
NinoDictionary.Refill.cs     existing keys, value overwrites, stale entries and recycling
NinoDictionary.Read.cs       new maps, table fills and publication
NinoDictionary.Cursor.cs     raw and string cursor reads into new and emptied maps: fill and link, or guarded adds
NinoDictionary.cs            the dictionary's top layer: reaches the entries, fills and links fresh maps, or merges
                             existing values by key. NinoEntries handles blocks and value runs, NinoItems reads
                             pairs at the entry's field offsets, and ReadNewGuardedPairs handles string-key cursors
NinoNullables.cs             fixed-stride nullable encoding: the slot's shape, the host layout probe, and the passes
                             over slots this CPU has (Internal/Layout/NinoMaskPass, Internal/Validation/NinoCheckPass)
NinoNullables.Write.cs       length, slot payload (which kernel takes a run), short runs in words, conversion writes
NinoNullables.Read.cs        the slot payload read: checked while it is copied, or before; bools; rejected runs
NinoNullables.Pieces.cs      slots a pass does not take (the flag too far from its value, slots of whole vectors, runs
                             too short to repay it), one by one in overlapping pieces
BclCollections.cs            runtime-owned collections using their checked views: SortedSet's tree, LinkedList's ring
                             (LinkedNodeWalk; raw values from both its ends at once) and its nodes linked as read
                             (ReadLinked), the concurrent collections read into their storage (TryCreate)
BclDictionaries.cs           runtime-owned concurrent and sorted dictionaries; SortedList written by one zip (Zip, the
                             pair kernels as its layer) or from its two arrays (SplitNodeWalk), read key and value
                             straight into them (pairs whose memory is their wire form split in one go, SplitInPlace),
                             and published once in order
```

### Internal/Blocks/

```
NinoBlockBytes.cs            a value's bytes matched to its block's, built once per type for the plans
NinoBlockCollections.cs      collections of block values (INinoFormatter.BlockMap): whole-block reads and writes, value
                             by value or through a kernel
NinoBlockCollections.Lanes.cs      which groups a run takes (64-, 32- or 16-byte vectors, a short run by the smallest),
                             and the values before and after its groups, for plain, bool and signed fields
NinoGroupPass.cs             the one loop over groups of a few values, for any group and store: rounds, the start on a
                             vector's boundary, the last group (which always moves and ends with the run, unless the
                             caller takes the values left); stores that keep what a check needs (NinoSeen)
NinoSignedLanes.cs           signed fields widened and checked in a vector (DateTimeOffset's minutes): their constants,
                             the store, and a value alone in 16 bytes
NinoBlockPlan.cs             NinoBlockPlan<T, TFormatter>: the per-type block plan (the formatter's FixedSize and
                             BlockMap read once), its flags and tables as static
                             fields in initialization order (KernelTables in the netstandard2.1 build)
NinoBlockPlan.Lanes.cs       its lane plans per direction and vector width (LanePlan), as constants, and the group each
                             one moves (Mover)
NinoWireVectors.cs           a group of sixteen 32-byte values whose blocks are their first bytes, written as whole packed
                             vectors (Arm64, .NET 10 and later)
NinoLanes.cs                 the solver behind them: the windows a group loads, the shuffles within 16-byte lanes or of
                             whole 64-byte vectors (AVX-512), and the stores, tried by their cost (on Arm64 by the
                             instructions that store a group, too)
```

### Internal/Layout/

```
NinoLayout.cs                canonical (64-bit CoreCLR) layout of raw structs, BCL structs inside them included (tuples,
                             DateTimeOffset, nint): the runtime's probes, Info, padding masks; NinoLayout<T>
NinoLayout.Values.cs         its values between memory and the wire: blocks copied with their padding cleared, one
                             value, and the way through the conversion where the runtime lays the type out differently
NinoLayout.Checks.cs         the fields of a raw type Untrusted mode checks (ValueChecks)
NinoLayout.Convert.cs        conversion field by field where the runtime differs (x86, Mono, IL2CPP)
NinoLayout.Measure.cs        offsets read from an instance (MeasureMemory)
NinoLayoutCore.cs            the struct layout algorithm shared with the generator (RawLayout): NinoLeaf, NinoLayoutModel
                             (one runtime's rules; Canonical), Measure, CoreCLR's auto layout (PlaceAuto)
NinoMask.Cleared.cs          AVX-512 cleared copies and their tables
NinoMask.Copy.cs             which kernel takes a masked copy, the copy of up to 64 bytes by its ends (CopyPairs),
                             the scalar word loops and absent values
NinoMaskPass.cs              NinoMaskPass: one layout's way through NinoVectorPass, for padding (ForPadding), for the
                             values of absent nullables (ForAbsent) and for checking both in what was read (ForSlots,
                             ForBoolSlots): its step, round and tables, and the width it runs in
NinoMaskSteps.cs             its steps: padding cleared, and where a vector finds the flags of its bytes (FlagsWithin,
                             FlagsPermuted, FlagsJoined, FlagsBefore, FlagLanesBefore, FlagsAcross, FlagLines)
NinoMask.cs                  NinoMask: padding, and Nullable values without one, cleared while copying values to the wire
                             (vector masks, 8-byte words; CopyCleared: both in one pass with AVX-512 VBMI and GFNI)
ObjectFields.cs              an object's fields at byte offsets
ObjectTypes.cs               mirror-class instances retyped to the runtime's class (also compiled into Nino.Immutable)
ValueViews.cs                where value types' fields are on this runtime (DateTimeOffset: UTC ticks, minutes and their
                             width, found through its public API)
```

### Internal/Simd/

```
NinoSimd.cs                  managed SIMD CPU policy (HasArm64, Prefer512, AVX-512 VBMI) and shared vector helpers
NinoSimd.Latin1.cs           the managed text kernels: chars narrowed and bytes widened for both encodings (NarrowLong,
                             NarrowMedium, WidenText), Latin-1 compared with a string's chars
NinoSimd.Latin1.Legacy.cs    netstandard2.1 numeric-vector text kernels
NinoSimd.Utf8.cs             UTF-8 encoded and decoded (three-byte groups per instruction set, mixed text)
NinoSimd.Pairs.cs            keys and values between their two arrays and packed pairs (MovePairs): groups of vectors
                             (zips, Arm64's lookup in three registers, AVX-512's permutes of two), else a scalar loop;
                             the Burst hook
NinoSimd.KeyOrder.cs         whether keys ascend: while pairs are split (Arm64), over an array of numbers, over 128-bit
                             integers
NinoVectors.cs               INinoVectors: the operations of each width (128, 256, 512; Vector<byte> in the
                             netstandard2.1 build) that the vector pass, the flag checks (NinoChecks) and the pair
                             groups share: loads, lookups, tests, zips
NinoVectorPass.cs            the one way over whole vectors that changes or checks bytes, for every width: its entries,
                             which of its three methods takes a run, and what creates a pass for a shape
NinoPairPass.cs              its short runs: up to four vectors from both ends without a loop; longer ones in pairs that
                             load their tables, the first vector on a boundary and the last pair overlapping
NinoRoundPass.cs             its long runs: rounds with their tables in registers, the last round or its last two vectors
                             ending with the run; the step of its short runs may be another (FlagLines, FlagsJoined)
NinoLinesPass.cs             the long runs of elements that tile a cache line, stored a whole line at a time wherever they
                             lie (two results of their step joined), and which of them take the step's rounds instead
NinoVectorPolicies.cs        what a pass is made of: the step (IVectorStep: what becomes of a vector), what the loops load
                             and keep for it (StepTraits), the mode (PassMode: stored, kept, checked) and the round
NinoKernelHook.cs            registered native function pointers and call thresholds for Burst and WebGL
```

### Internal/Validation/

```
NinoChecks.cs                checks of values Nino never writes (bools other than 0 or 1) where each costs least, and
                             CopyValues, the raw-run kernel of values Nino checks (fused into the copy for new storage)
NinoCheckPass.cs             the pass that checks fields at a stride by the bits a valid value leaves 0, copying or not:
                             flags (ForFlags), values with a bound (ForFields)
NinoLimits.cs                the settings read paths check, frozen as static readonly fields
NinoSeededHash.cs            SipHash-1-3 comparers for the tables Nino creates in Untrusted mode
NinoThrow.cs                 throw helpers, out of line (NinoDataException for the data, InvalidOperationException else)
HashFloodAdvice.cs           what the exception for too many keys in one bucket says of a key that inherits
                             ValueType.GetHashCode (also compiled into Nino.Immutable)
NinoUntrusted.cs             the top-level reads in NinoSettings.Untrusted mode (trailing bytes, value checks)
NinoElementLayouts.cs        NinoElementLayouts<T>: on IL2CPP, arrays Nino creates of a struct whose run-time element is
                             smaller than its compiled sizeof (Pack in generic structs, #378, measured) get spare
                             elements and their length set back, so compiled code never writes past them
NinoValueChecks.cs           the fields of a raw type Untrusted mode checks (bool, DateTime, decimal, DateOnly, TimeOnly,
                             DateTimeOffset, a NinoNullable<T>'s presence and absent value), checked a field at a time
                             over a run of values, or all at once by a pass (Plan, .NET 8+)
```

### Internal/Buffers/

```
NinoScratch.cs               the per-thread scratch buffer of the top-level calls (Rent / Return also for NinoStreams)
NinoExternal.cs              the way into a buffer writer that is not Nino's own for a value whose size is known before:
                             one span of that size, written, then advanced (a fixed size, a size the formatter tells, a
                             collection's block of elements behind its lengths); false, and NinoScratch copies, elsewhere
NinoSequences.cs             the pooled contiguous copy of a multi-segment ReadOnlySequence<byte> the sequence
                             overloads read from
NinoStreams.cs               the I/O of every Stream overload: writes from the scratch buffer (a pending async write
                             takes its array), reads to the end into a pooled array grown as bytes arrive (bytes
                             already in memory in place: a MemoryStream's exposed buffer, an UnmanagedMemoryStream, a
                             memory-mapped view); INinoStreamReader
NinoThreadCache.cs           helpers for the per-thread caches
NinoGather.cs                the gather of collections that are not one run (enumerators, ICollection<T>.CopyTo): their
                             elements walked into a chunk of Nino's own per-thread buffer (NinoGather<T>: 16 KB chunks,
                             pinned and 64-byte aligned without references, kept for nesting), each chunk written by the
                             run loops (Write, the count around WriteItems, the one loop of a gather's elements:
                             straight into the writer's free space for values whose memory is their wire form, a known
                             count or not; WriteReversed; TryCopyOut, a CopyTo). NinoReads<T, TFormatter>, the one
                             source of a read that adds or links element after element: the loop is the collection's own
                             and asks for element i (NinoPairReads: keys and values that each have their own place);
                             ReadStaged, elements decoded whole before the collection is touched
```

### Internal/Metadata/

```
NinoFormatterBinding.cs      binding of [NinoFormatter] registrations, shared with the generator (INinoTypeSystem)
NinoHash.cs                  FNV-1a behind type ids and member keys (also compiled into the generator)
NinoReflection.cs            what Nino.Core reads by reflection with the generator's rules (NinoType, raw, tracking,
                             a struct field's type as layouts see it: a registered delegate* as UIntPtr)
NinoUnload.cs                hooks that forget an unloaded assembly's types (NinoRegistry.Remove)
```

### Internal/Text/

```
NinoStrings.cs               the default string encoding (header, then Latin-1 or UTF-16 chars), FastAllocateString;
                             UTF-8 ([NinoUtf8]) is in Reader / Writer
NinoStrings.Latin1.cs        Latin-1 chars narrowed, widened, appended and compared (the scalar and word paths; the
                             vector kernels are NinoSimd.Latin1), and a string made of ASCII bytes, each checked (NewAscii)
```

## Rules for these files

- `Formatters/*.g.cs` are written by `runtimes/csharp/tools/CodeGen` from its template: change the template and run
  `dotnet run --project runtimes/csharp/tools/CodeGen`; `TupleFormattersGenerationTests` fails while the file is stale.
- `NinoHash.cs`, `NinoLayoutCore.cs`, `NinoWire.cs`, `NinoFormat.cs`, `FormatterTraits.cs` and `NinoFormatterBinding.cs` are compiled into
  the generator too (netstandard2.0, `NINO_GENERATOR` picks its namespace; `Generator.Build.props`), `ObjectTypes.cs`
  and `HashFloodAdvice.cs` into Nino.Immutable: keep them free of what those builds lack.
- A formatter for a BCL type is a struct declared in `BuiltInFormatters.cs` with `[assembly: NinoFormatter]`, so the
  generator and the runtime resolver bind it the same way; never special-case it in one of them.
- Internals are visible to `Nino.UnitTests` and `Nino.UnityTypes` only (the csproj); other packages go through
  `CompilerServices` (`NinoEffectiveSettings`).
