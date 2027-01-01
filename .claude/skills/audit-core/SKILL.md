---
name: audit-core
description: "Audit Nino's runtime libraries (runtimes/csharp/src/Nino.Core, Nino.Immutable, Nino.AspNetCore, Nino.UnityTypes) for correctness and design - redundant mechanisms, duplicated logic, coupling, API shapes that differ for one act, lifecycle bugs (pooling, reuse, recycling, unloading), thread safety of registries and caches, unbounded memory, platform fallbacks - and fix what is proven. Use for a core review round, before a release, or when a bug shows up in serialization, deserialization into existing instances, pooling or registration. Triggers: core, runtimes/csharp/src/Nino.Core, Nino.Immutable, Nino.AspNetCore, Nino.UnityTypes, NinoSerializer, NinoDeserializer, NinoSettings, registry, NinoPool, NinoPooled, pooling, thread safety, race, leak, unload, 核心, 竞态, 线程安全, 正确性, 复用."
metadata:
  internal: true
  triggers: "InlineArray, 固定缓冲区, 自定义集合, 用户自己的集合, 集合类型, formatter"
---

# Core audit

AGENTS.md's principles apply; speed is `optimize`, hostile input `audit-security`, runtime internals
`runtime-internals`. A fix is done when `feature`'s checklist is. The map of each project is its `AGENTS.md`.

## Look for

- End a loop over elements by a count, or by an address no more than the end of the array's data, never by one that lies
  further. A `ref` keeps an address inside its object right when the garbage collector moves it; one that points into the
  next object is moved with that object, and a comparison with it then never holds. The end of an array's data still
  counts as the array (its object ends 8 bytes later); the end of a run that starts inside an entry (a pair's value, a
  set's value: `NinoRun.Items`) does not. The loop over string runs compared with such an end: a collection in the
  middle of a write of pairs made the loop run on into other objects, an access violation or bytes from there
  (`CollectionSerializationTests.APairRunEndsAtItsLastEntryWhileTheHeapMoves`; only on feat/storage-layer, never
  released). It showed as one test that failed once in many runs: treat such a failure as a real one.
- **Redundancy**: two mechanisms for one job (two registries, two ways to resolve a formatter, two buffer
  abstractions); public overloads that duplicate each other; options nobody needs; two CompilerServices calls that
  generated code always makes together for one type (one entry point does both, as `NinoTypes` does; once per type at
  startup it calls nothing generic over the formatter: `optimize`, references/jit.md, Startup).
- **The code standard** (`audit-code`: DRY, decoupled, clear) applies to these files, here in its Nino.Core forms:
  the same loop or bookkeeping per collection kind, per TFM or per formatter family; a generic method with a body of
  its own per T (one core with thin typed wrappers; families from `runtimes/csharp/tools/CodeGen`). Redundancy in them (duplicated
  logic, dead code, two ways to do one job) is part of this audit; the sweep across layers is `audit-redundancy`.
  Collections in particular share one storage layer and one loop per element kind (`optimize`, "One storage layer for
  every collection"): a collection formatter that decides its element kind itself (anything but
  `NinoKind`), or holds a loop of its own, is a finding, and so is a loop, run field or helper type over the parts
  of a composite (a key apart from its value, a scratch copy of `KeyValuePair`, a marker that bends one loop shape into
  another) where the loop over `<T, TFormatter>` with the composite's composed formatter would do.
- **A class does what its name says**: a helper named for one direction or job that the other direction or another
  job calls is two concerns in one file; split it by job. `NinoBodyReader` (Nino.AspNetCore) also held MVC's
  supported-type cache, which the output formatter asked, and the response flush: now `NinoSupportedTypes` and
  `NinoBodyWriter` (r128). A loop that differs from another only by a check a `static readonly` flag already folds
  is the same loop: `BclDictionaries.CreateConcurrentWalked` repeated `ReadConcurrent`, whose
  `ConcurrentTables.Added` walks the bucket exactly when `Plan.Walks` is set (r128).
- **Not uniform**: features whose APIs have different shapes for the same act (a `TryX` here, a nullable there; a
  span overload for one direction and not the other), or internals that solve one problem two ways.
- **One contract per fact, kept apart where the JIT needs it** (round 101, owner-approved): "the size is known
  before writing" is `INinoFormatter<T>.FixedSize` (a JIT-time constant, -1 for a formatter whose values vary;
  `WriteFixed(in T value, ref byte destination)`), and blocks add `BlockMap` and `ReadBlock(ref T value, ref byte
  source)`: a block struct is a fixed-size type, one write for both. These are capability members of
  `INinoFormatter<T>` with defaults reporting none (#346): only the queries are called on a formatter that may lack
  them, once per type into a `static readonly` field, since calling a default boxes the struct; so are `BodyTraits`
  and the run loop of polymorphic bases (`HasRunLoop`, `WriteRun` over a `NinoRun`), the prefetch of long
  collections of classes (`PrefetchBytes`, `HasMemberPrefetch`, `PrefetchMembers`) and the internal top-level writes
  of collection formatters (`HasSizedWrite` with `Size(value)`, a size per value rather than a constant;
  `HasExternalWrite` with `TryWriteExternal`). A capability reached by an `is` test, a cast or a boxed interface field
  on a formatter is a finding. What `CachedFormatter<T>` has is known only at run time (another assembly's formatter):
  it reports all of it in one object (`INinoFormatter.Facts`, `NinoFormatterFacts`), which `NinoKind` asks first, so a
  capability a collection uses over such types is one property there, never a hook of its own on `NinoFormatterBase<T>`
  (#638). Stay apart on purpose: `INinoRawBodyFormatter` (`BodySize`, `WriteRawBody(T value,
  ref byte, int offset)`) writes a non-sealed class's body without its type id, into a reservation the caller shares
  with that id (not `Serialize`'s bytes, so not `FixedSize`), with a constant offset folded into every store;
  `INinoBodyFormatter` and `INinoTopFormatter` are only struct constraints (direct calls); `INinoRawFormatter` is a
  marker with no members, tested as a type in `RawFormatter` and the resolver alone, where a run is moved as memory (a
  raw formatter writes and reads one value itself, `WriteFixed`/`ReadBlock`); and `INinoRawArrayFormatter` is the boxed
  formatter `NinoRawArray<T>` holds for top-level calls generic over the array type alone, with no formatter type
  parameter to call through (#346 step 3). Members put the value first, then the memory
  (`Serialize(value, ref writer)`, `WriteFixed(in value, ref destination)`, `ReadBlock(ref value, ref source)`).
- **Coupling**: Nino.Core depending on an optional package's concerns; formatters reaching into each other's
  internals instead of a shared helper; `#if` blocks that grew into separate implementations.
- **Lifecycle**: deserializing into existing instances (reuse by index and by key, strings kept when unchanged,
  re-created types), pooled instances (`[NinoPooled]`, recyclers, double return), reference tracking, collectible
  assemblies (registry entries that keep an unloaded assembly alive). Every static table keyed by a type or holding
  one (a registry, a cache, registered marks) is created through `NinoUnload.Cache` or registers a
  `NinoUnload.OnRemove` hook, and `UnloadTests`' assembly declares the kind of type it holds: `NinoParameterMarks`
  kept a plain dictionary of the formatter definitions generated registries register, so a collectible assembly with
  a generic `[NinoFormatter]` whose parameter is `[NinoRaw]`, `unmanaged` or `[NinoCreated]` never unloaded (r104).
- Remove stale dictionary entries during enumeration only where the runtime guarantees it and no recycler needs the
  dropped pairs. The fallback removes every stale entry before invoking any recycler, so callbacks see the final keys.
- **Threads**: registries and caches are safe to read while another thread registers (copy-on-write or locks, with
  the contract written next to the code); per-thread state does not leak between calls; statics initialize once.
- **Exceptions**: data errors are `NinoDataException` (`audit-security`), caller mistakes say which call and why.
- **Platforms**: every TFM (netstandard2.1, net8.0, net10.0) builds the same behavior; Unity and IL2CPP
  constraints (`platforms`); trim and AOT annotations on every reflection path.
- **Boxing**: nothing on a read or write path boxes (`optimize`, "Never box"): no `== null` on a type parameter that
  may be a `T?` (`NinoUnsafe.IsNull`), no struct passed as `object` or an interface, no default interface member that
  uses its `this`; `AllocationTests` and `asm.py dump --boxes` prove it.
- **Unbounded memory**: pools, caches and registries with a cap or a release.
- **Dead code**: members, overloads and helpers nothing uses (`audit-code` owns the cross-project sweep).

## Fixing

- Check the removed-assembly marker under the registry lock before publishing any initialized assembly.
  The attribute reflection failure path could otherwise add a strong reference after concurrent removal.

- Restrict native zero-copy stream reads to concrete types whose pointer, length and position share the same bounds.
  Subclasses can override the stream contract, so use the existing buffered path for them. Consume the bytes before
  invoking the formatter, as the buffered path does, so malformed data leaves the same stream position.

- Every bug gets a regression test that fails before the fix.
- A hot-path change ships with the machine code checked and runner numbers (`optimize`, `benchmark`).
- A public API change: XML docs, the docs to-dos (`audit-docs`), the public skill, a changelog trailer; a removal or
  break is the owner's call.
