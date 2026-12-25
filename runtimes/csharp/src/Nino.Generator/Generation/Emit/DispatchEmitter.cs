using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Nino.Generator.Common;
using static Nino.Generator.Generation.TypeNames;

namespace Nino.Generator.Generation.Emit;

/// <summary>
/// Emits, for each base formatter that dispatches subtypes, the dispatch to the subtypes declared in this assembly:
/// on write exact runtime type checks or a lookup by exact type for larger hierarchies, in <c>__WriteSubtype</c>
/// and in the run cases; on read a switch on the type id whose cases read a subtype's body. The run loops live in Nino.Core,
/// with generated entry points preserving the call boundaries. The deep path, a slot holding another type, null, and anything the
/// dispatch does not know (subtypes in other assemblies, unobserved generic instantiations, tracked types), all through
/// <c>NinoSubtypes&lt;T&gt;</c>. A generic base dispatches each of its closed instances that subtypes here derive from
/// in the same way.
/// </summary>
internal static class DispatchEmitter
{
    private const int MaxDistinctWriteBodies = 64;

    // Short runs cannot amortize table initialization. A handful of exact tests also keeps
    // the reservation size constant at each store, including keyed and scattered runs.
    private const int MinPackedWordRun = 8;

    private enum WriteStrategy { Direct, Mapped, DirectForShortRuns }

    private static WriteStrategy SelectWriteStrategy(DispatchEntry[] cases, bool runLoop)
    {
        if (cases.Length > MaxDistinctWriteBodies)
            return WriteStrategy.Mapped;
        if (cases.Length > MaxInlinedRunLoop)
            return cases.Any(static entry => entry.CopyPlan) ? WriteStrategy.Mapped : WriteStrategy.Direct;

        // A tag and a four-byte body fit one store. Only this small hierarchy can use
        // the packed loop without a variable-width reservation or a per-case jump.
        return runLoop && cases.All(static entry => entry.CopyPlanBytes == sizeof(int))
            ? WriteStrategy.DirectForShortRuns
            : WriteStrategy.Direct;
    }

    // C# union structs have a separate case model and retain their existing threshold.
    internal const int MaxWriteChain = 64;

    /// <summary>The most types a run loop tests that is marked to inline into the collection's write.</summary>
    private const int MaxInlinedRunLoop = 8;

    /// <summary>The fewest values of a flat root's run its run loop hands to the flat kernels (EmitWriteFlat).</summary>
    private const int FlatRunLength = 16;

    /// <summary>
    /// The values of a flat root's run looked at for subtypes before it goes to the kernels (EmitWriteFlat): fewer than
    /// <see cref="FlatRunLength"/>.
    /// </summary>
    private const int FlatRunProbe = 8;

    /// <summary>
    /// A bucket of at most this many subtypes with distinct ids compares the ids directly, without the collision
    /// filter larger buckets need (5cf67a6d).
    /// </summary>
    private const int MaxDirectBucket = 4;

    private const string CompactServices = GeneratedCode.CompilerServicesPrefix;

    public static string Emit(EquatableArray<DispatchEntry> entries, EquatableArray<DispatchEntry> closedTargets,
        bool fileScoped, bool canPrefetch)
    {
        // Subtypes by base type name, in entry order.
        var subtypesOf = new Dictionary<string, List<DispatchEntry>>();
        Dictionary<string, SortedSet<string>>? closedOf = null;
        foreach (var e in entries.Concat(closedTargets))
        {
            if (!e.IsTarget)
                continue;
            AddSubtype(subtypesOf, e.BaseClasses, e);
            AddSubtype(subtypesOf, e.Interfaces, e);

            foreach (var ancestor in e.GenericAncestors)
            {
                closedOf ??= new Dictionary<string, SortedSet<string>>();
                if (!closedOf.TryGetValue(ancestor.Definition, out var instances))
                    closedOf[ancestor.Definition] = instances = new SortedSet<string>(StringComparer.Ordinal);
                instances.Add(ancestor.Type);
            }
        }

        string services = UseCompactServices(entries, closedOf) ? CompactServices : CoreCompilerServices;
        // Alias qualification bypasses a generic parameter with the same name.
        string genericServices = services == CompactServices ? GeneratedCode.CompilerServicesAlias + "::" : services;
        var w = new CodeWriter(4096);
        var writeTargets = new HashSet<DispatchEntry>();
        int closedCount = 0;
        Dictionary<string, DispatchEntry>? dispatchers = null;
        Dictionary<string, bool>? ownDispatch = null;
        foreach (var e in entries)
        {
            if (e.Middle || (e.IsBase && e.TypeParameterList.Length == 0))
                (dispatchers ??= new Dictionary<string, DispatchEntry>(StringComparer.Ordinal))[e.TypeName] = e;
        }

        // The nearest base of a class below a root that has a dispatch of its own, when the class forwards to it:
        // its own subtypes are more than half of that base's. A dispatch per (base, subtype) pair would grow with the
        // square of the depth of a chain of classes (PolymorphicFooBase's FooA to FooH, 16 to 19 of 20 subtypes each,
        // 1.8x the generated dispatch of the benchmark project and its generator benchmark 1.5x as long to analyze,
        // for no measured gain: PolymorphicClass 0.99-1.05x); halving at each level keeps it to n log n. A class with
        // few of the root's subtypes (CustomerEvent, 2 of DomainEvent's 8) tests only those: the root's whole chain
        // took the inlining budget of every caller (MethodJitInliningFailed "inline exceeds budget").
        DispatchEntry? ForwardTarget(DispatchEntry e, int count)
        {
            foreach (var ancestor in e.BaseClasses.Concat(e.Interfaces))
            {
                if (dispatchers == null || !dispatchers.TryGetValue(ancestor, out var a) || !OwnDispatchOf(a))
                    continue;
                int baseCount = Subtypes(subtypesOf, a.TypeName, a.TypeId)?.Count ?? 0;
                return count * 2 > baseCount ? a : null;
            }

            return null;
        }

        bool OwnDispatchOf(DispatchEntry e)
        {
            if (!e.Middle)
                return true;
            ownDispatch ??= new Dictionary<string, bool>(StringComparer.Ordinal);
            if (!ownDispatch.TryGetValue(e.TypeName, out bool own))
                ownDispatch[e.TypeName] = own =
                    ForwardTarget(e, Subtypes(subtypesOf, e.TypeName, e.TypeId)?.Count ?? 0) == null;
            return own;
        }

        foreach (var e in entries)
        {
            // A class below a root dispatches its own subtypes only where they are at most half of the subtypes of the
            // nearest base with a dispatch of its own, without the run loop: its collections go value by value, which
            // measured faster than a loop per such class (see EmitWriteRun). Any other class below a root forwards to
            // that base's dispatch (OwnDispatchOf).
            if (e.Middle)
            {
                var own = Subtypes(subtypesOf, e.TypeName, e.TypeId);
                var via = ForwardTarget(e, own?.Count ?? 0);
                w.Open($"partial struct {e.Self}");
                if (via == null)
                    EmitBase(w, e.TypeName, own, services, closedForm: false, e, runLoop: false, writeTargets);
                else
                    EmitForward(w, e, via, services);
                w.Close();
                w.Line();
                continue;
            }

            if (!e.IsBase)
                continue;
            if (e.TypeParameterList.Length == 0)
            {
                var own = Subtypes(subtypesOf, e.TypeName, e.TypeId);
                if (own is { Count: > 0 })
                    w.Line("[global::System.CodeDom.Compiler.GeneratedCode(\"Nino.Generator.KeyedReadRun\", \"1\")]");
                w.Open($"partial struct {e.Self}");
                EmitBase(w, e.TypeName, own, services, closedForm: false, e, runLoop: true, writeTargets, canPrefetch);
                w.Close();
                w.Line();
                continue;
            }

            // A generic base: each closed instance its subtypes here derive from gets the dispatch of a non-generic
            // base, in a class of its own (where ReadExactShallow is not shared code). The generic formatter selects it
            // by comparing types, which the JIT folds where the type arguments are value types; for reference types it
            // is one lookup in the method's generic context.
            var closed = closedOf != null && closedOf.TryGetValue(e.TypeName, out var instances) ? instances : null;
            int first = closedCount;
            var closedRuns = new List<(string Type, int Index)>();
            if (closed != null)
            {
                foreach (var c in closed)
                {
                    var subtypes = Subtypes(subtypesOf, c, 0);
                    if (subtypes is { Count: > 0 })
                        closedRuns.Add((c, closedCount));
                    w.Open($"static class __NinoDispatch{closedCount++}");
                    EmitBase(w, c, subtypes, services, closedForm: true, root: null,
                        runLoop: false, writeTargets);
                    w.Close();
                    w.Line();
                }
            }

            string t = e.TypeName;
            w.Open($"partial struct {e.Self}");
            EmitClosedSelection(w, t, closed, first, genericServices, write: true);
            // Two one-line forwarders stay together.
            if (closed is { Count: > 0 })
                w.Line();
            EmitClosedSelection(w, t, closed, first, genericServices, write: false);
            // A single value selects the closed dispatch after reading its id. Runs already have a closed dispatch.
            w.Line("internal const int __MaxDispatchPrefix = 0;");
            // Closed generic writes keep the per-value dispatch. A write run hands its cursor back and forth for
            // nested bodies, which regressed on the EPYC runners in #346.
            EmitClosedReadRun(w, t, closedRuns, genericServices);
            w.Close();
            w.Line();
        }

        if (writeTargets.Count != 0)
        {
            w.Line("#if ENABLE_IL2CPP");
            w.Open("internal static class __NinoSubtypeWrites");
            foreach (var entry in entries.Concat(closedTargets))
                if (writeTargets.Contains(entry))
                    EmitSharedWrite(w, entry, services);
            w.Close();
            w.Line("#endif");
        }

        // This file has a few lines per (base, subtype) pair, each repeating the same names.
        var aliases = new List<string>();
        if (services == CompactServices)
            aliases.Add(GeneratedCode.CompilerServicesDeclaration);
        var body = GeneratedCode.WithAliases(w, null, aliases);
        return GeneratedCode.File("", GeneratedCode.InlineAliases.Concat(aliases), body, fileScoped);
    }

    private static void AddSubtype(Dictionary<string, List<DispatchEntry>> subtypesOf,
        EquatableArray<string> ancestors, DispatchEntry entry)
    {
        foreach (var ancestor in ancestors)
        {
            if (!subtypesOf.TryGetValue(ancestor, out var list))
                subtypesOf[ancestor] = list = new List<DispatchEntry>();
            list.Add(entry);
        }
    }

    private static bool UseCompactServices(EquatableArray<DispatchEntry> entries,
        Dictionary<string, SortedSet<string>>? closedOf)
    {
        // Each base dispatch has two registry fallbacks. Two bodies pay for the alias.
        int bodies = 0;
        foreach (var entry in entries)
        {
            if (!entry.IsBase && !entry.Middle)
                continue;
            if (++bodies == 2 || (entry.TypeParameterList.Length != 0 && closedOf != null &&
                closedOf.ContainsKey(entry.TypeName)))
                return true;
        }

        return false;
    }

    /// <summary>A type name as a comment shows it: without the <c>global::</c> qualifier.</summary>
    private static string Display(string typeName) => typeName.Replace("global::", "");

    /// <summary>
    /// <c>__ReadSubtype</c>: the depth checked once, then a switch on the ids whose cases only read a body
    /// (<c>NinoObject.ReadExactShallow</c>: the slot holds null or that subtype), each ending in a tail call;
    /// the rest goes to the registry (<c>NinoSubtypes.DeserializeOther</c>): a body too deep, null or an id the
    /// switch does not know after the switch, a slot holding another type from the case. Each case returning
    /// whether it read, with the registry once after the switch, cost the out-of-line cases their tail call (a
    /// call, a test and a frame; __NinoDispatch0.__ReadSubtype 207 to 331 bytes).
    /// Switch directly on the sparse ids in both single reads and runs. Runner A/B 48732424952
    /// (efa1ba59 against 16a88e11) rejected the perfect hash. In 9V45 / 7763 / Xeon / N2 order, sparse time
    /// divided by hash time was 1.07 / 0.58 / 1.04 / 0.97 for PolymorphicFooArray and 0.75 / 0.56 / 0.80 /
    /// 1.00 for PolymorphicFooShuffled. PolymorphicClass measured 1.06 / 0.61 / 1.05 / 0.97, ClassArray
    /// 0.97 / 0.83 / 1.02 / 0.99, and Zoos and EventStream were near parity. The shuffled x64 results match
    /// the earlier probe where indirect-branch mispredictions made the hash about 45% slower in random order
    /// with 20 subtypes. That probe tied in fixed order.
    /// Each case reading its own deep path, replacement and deferral (as before #355's switch step)
    /// spent the containing body's locals (PolymorphicClass.ReadBody:
    /// "too many locals" with FooD's 20 cases inlined).
    /// </summary>
    private static void EmitReadSubtype(CodeWriter w, string t, List<DispatchEntry> subtypes, string services)
    {
        w.Line(GeneratedCode.Inline);
        w.Open(ReadSubtype(t));
        w.Line($"if (!{services}NinoObject.IsDeep(ref reader))");
        w.Open();
        EmitReadSwitch(w, subtypes, "return;", (_, i) =>
            w.Line($"__ReadExact{i}(ref reader, ref value, prefixChecked);"));
        w.Close();
        w.Line();
        w.Line(ReadOther(t, services) + ";");
        w.Close();

        // Each subtype's read in a method of this non-generic struct, where ReadExactShallow is not shared code.
        // Only flat bodies (no class body inside, DispatchEntry.Flat) are inlined into the switch, which is inlined
        // into the element loop, as LuminPack reads its unions: out of line, each element took a call and two jumps
        // (LuminPack's List<IFoo> of 1,000 read in 21.0 us against 18.1 inlined, LuminPack 17.5; local x64, #305).
        // Subtypes holding a class each, inlined too, read 3-14 % slower on every runner CPU
        // (GenericSealedClassTupleBase, GenericOpenClassTupleBase, run 43764424839), the rest 11-20 % faster.
        w.Line();
        for (int i = 0; i < subtypes.Count; i++)
        {
            var s = subtypes[i];
            if (s.Flat)
            {
                w.Line("#if ENABLE_IL2CPP");
                w.Line(GeneratedCode.NoInline);
                w.Line("#else");
                w.Line(GeneratedCode.Inline);
                w.Line("#endif");
            }
            else
            {
                w.Line(GeneratedCode.NoInline);
            }
            w.Open($"static void __ReadExact{i}(ref {Core}Reader reader, ref {t} value, bool prefixChecked)");
            EmitReadCase(w, s, t, services);
            w.Close();
        }
    }

    /// <summary>
    /// The subtypes of <paramref name="baseType"/> (other than itself, id <paramref name="baseId"/>) that bases dispatch
    /// to, without colliding ids, which cannot be switch cases: the registry reports the collision when one is used.
    /// </summary>
    private static List<DispatchEntry>? Subtypes(Dictionary<string, List<DispatchEntry>> subtypesOf, string baseType,
        int baseId)
    {
        if (!subtypesOf.TryGetValue(baseType, out var all))
            return null;
        if (all.Count == 1)
            return all[0].TypeId == baseId ? null : all;

        if (all.Count <= MaxDirectBucket && HasUniqueIds(all, baseId))
            return all;

        var subtypes = new List<DispatchEntry>();
        var seen = new HashSet<int>();
        HashSet<int>? collisions = null;
        foreach (var subtype in all)
        {
            if (subtype.TypeId == baseId)
                continue;
            if (seen.Add(subtype.TypeId))
                subtypes.Add(subtype);
            else
                (collisions ??= new HashSet<int>()).Add(subtype.TypeId);
        }

        if (collisions != null)
            subtypes.RemoveAll(t => collisions.Contains(t.TypeId));
        return subtypes;
    }

    private static bool HasUniqueIds(List<DispatchEntry> subtypes, int baseId)
    {
        for (int i = 0; i < subtypes.Count; i++)
        {
            int id = subtypes[i].TypeId;
            if (id == baseId)
                return false;
            for (int j = 0; j < i; j++)
            {
                if (subtypes[j].TypeId == id)
                    return false;
            }
        }

        return true;
    }

    /// <summary>
    /// The dispatch of a class below a root through the dispatch of <paramref name="via"/>, a base of it: writing
    /// needs nothing more (its checks are exact); reading checks that the type the data named is one of this class.
    /// </summary>
    private static void EmitForward(CodeWriter w, DispatchEntry entry, DispatchEntry via, string services)
    {
        string t = entry.TypeName;
        w.Line($"{WriteSubtype(t)} => {via.Self}.__WriteSubtype(value, ref writer);");
        w.Line($"internal const int __MaxDispatchPrefix = {via.Self}.__MaxDispatchPrefix;");
        w.Line();
        w.Line(GeneratedCode.Inline);
        w.Open(ReadSubtype(t));
        if (entry.IsTarget && entry.Flat)
        {
            w.Open($"if (id == {entry.TypeId.ToString(CultureInfo.InvariantCulture)} && !{services}NinoObject.IsDeep(ref reader))");
            EmitReadCase(w, entry, t, services);
            w.Line("return;");
            w.Close();
        }
        w.Line($"{via.Self}.__ReadSubtype(id, ref reader, ref {services}NinoObject.AsBaseSlot<{t}, {via.TypeName}>(ref value), prefixChecked);");
        w.Line($"{services}NinoObject.EnsureSubtype<{t}>(ref value);");
        w.Close();
    }

    /// <summary>The dispatch of the non-generic (or closed generic) base <paramref name="t"/> to <paramref name="subtypes"/>.</summary>
    private static void EmitBase(CodeWriter w, string t, List<DispatchEntry>? subtypes, string services, bool closedForm,
        DispatchEntry? root, bool runLoop, HashSet<DispatchEntry> writeTargets, bool canPrefetch = false)
    {
        // value.GetType() == typeof(X) compiles to one method table compare. WriteExactShallow is inlined where the
        // caller's inlining budget allows (the dispatch is inlined into its callers), else called as shared code. A
        // non-generic method per subtype, as on read, was measured: it writes 4.5% fewer instructions for an array of
        // 20 subtypes, but more where the bodies would have been inlined, and one more method per subtype costs about
        // 2.5% more compile time on a workload of hierarchies; outlining only the subtypes whose bodies nest (a70aab2c)
        // cost Neoverse-N2 a call per element (GenericSealedClassTupleBase serialize 0.84x). The depth is checked once
        // here instead: each subtype keeps its write inline without the deep path (a writer copy, or a deferral, per
        // subtype), and a body too deep goes to the registry out of line with a local writer
        // (NinoSubtypes.SerializeDeep), so no second chain is generated for it.
        // A closed generic base's dispatch (__NinoDispatch<n>) is reached through the base formatter's selection, one
        // inlining level more than a non-generic base's: it is marked to inline, or a collection loop calls it per
        // element (341560ef without it: GenericIntBase serialize 0.84x on x64 runners, run 43174700489). The
        // non-generic one stays to the JIT's heuristics: forced, a 20-subtype dispatch grew its callers up to 9x.
        bool hasOwnCase = root is { IsTarget: true };
        int firstSubtype = hasOwnCase ? 1 : 0;
        var cases = hasOwnCase ? (subtypes ?? Enumerable.Empty<DispatchEntry>()).Prepend(root!).ToArray()
            : subtypes?.ToArray() ?? Array.Empty<DispatchEntry>();
        var strategy = SelectWriteStrategy(cases, runLoop);
        if (subtypes is { Count: > 0 })
        {
            if (strategy != WriteStrategy.Mapped)
            {
                writeTargets.UnionWith(subtypes);
                EmitHeaderCache(w, subtypes);
            }
            if (strategy != WriteStrategy.Direct)
                EmitWriteMap(w, t, cases, services, strategy);
            w.Line("#if ENABLE_IL2CPP");
            w.Line(GeneratedCode.NoInline);
            if (closedForm)
            {
                w.Line("#else");
                w.Line(GeneratedCode.Inline);
            }
            w.Line("#endif");
            w.Open(WriteSubtype(t));
            w.Line($"if ({services}NinoObject.IsDeep(ref writer))");
            w.Open();
            w.Line($"{services}NinoSubtypes<{t}>.SerializeDeep(value, ref writer);");
            w.Line("return;");
            w.Close();
            w.Line();
            if (strategy != WriteStrategy.Mapped)
            {
                w.Line("#if ENABLE_IL2CPP");
                EmitCompactWriteCases(w, subtypes, services);
                w.Line("#else");
                EmitWriteCases(w, cases, firstSubtype, services, "return;");
                w.Line("#endif");
            }
            else
            {
                w.Line("var known = __WriteTypes.Map.Find(value);");
                w.Line($"var cursor = new {services}NinoWriteCursor(ref writer);");
                w.Open($"if ({services}NinoDispatch.TryWriteMappedCopy(value, known, ref cursor, ref writer) || __WriteMappedBody(known.Body, value, ref cursor, ref writer))");
                w.Line("cursor.Back(ref writer);");
                w.Line("return;");
                w.Close();
            }
            w.Line(WriteOtherCase(services, "ref writer"));
            w.Close();
            if (runLoop)
                EmitWriteRun(w, t, root!, subtypes, services, strategy, canPrefetch);
        }
        else
        {
            w.Line($"{WriteSubtype(t)} => {WriteOther(t, services)};");
        }

        if (subtypes is not { Count: > 0 })
        {
            w.Line("internal const int __MaxDispatchPrefix = 0;");
            w.Line($"{ReadSubtype(t)} => {ReadOther(t, services)};");
            return;
        }

        w.Line();
        int prefix = MaxDispatchPrefix(cases);
        w.Line($"internal const int __MaxDispatchPrefix = {prefix.ToString(CultureInfo.InvariantCulture)};");
        EmitReadSubtype(w, t, subtypes, services);
        if (closedForm || runLoop)
            EmitReadRun(w, t, services, cases);
        if (runLoop)
        {
            string loops = $"{Core}INinoFormatter";
            w.Line();
            w.Line($"bool {loops}.HasReadRun => true;");
            w.Line();
            w.Line($"void {loops}.ReadRun(in {services}NinoRun run, ref {Core}Reader reader) => __ReadRun(run, ref reader);");
        }
        if (closedForm || runLoop)
            EmitRunCases(w, t, cases, firstSubtype, runLoop,
                runLoop && WritesDenseBodies(root!, subtypes), services, strategy);
    }

    private static int MaxDispatchPrefix(IEnumerable<DispatchEntry> cases)
    {
        int max = 0;
        foreach (var subtype in cases)
            max = Math.Max(max, subtype.DispatchPrefixSize);
        return max;
    }

    // Keep the out-of-line run boundary in the generated formatter. The Core loop inlines here, where the
    // concrete base and case types are known.
    private static void EmitReadRun(CodeWriter w, string t, string services, DispatchEntry[] cases)
    {
        w.Line();
        w.Line(GeneratedCode.NoInline);
        bool raw = cases.All(static c => c.RawCursorRead);
        var mapped = cases.Where(static c => c.CopyPlan && c.RawCursorRead).ToArray();
        w.Open($"internal static void __ReadRun(in {services}NinoRun run, ref {Core}Reader reader)");
        if (mapped.Length >= 2)
        {
            w.Line($"if ({services}NinoDispatch.TryReadMappedRun<{t}, __Cases>(__ReadTypes.Map, in run, ref reader))");
            w.IndentedLine("return;");
        }
        if (raw)
        {
            // One check of the layouts for the run: a static read per element is a helper call where the check is not a constant.
            w.Line($"if ({string.Join(" && ", cases.Select(static c => c.FormatterName + ".__Check.Read"))})");
            w.IndentedLine($"{services}NinoDispatch.ReadRawRun<{t}, __Cases>(in run, ref reader, true);");
            w.Line("else");
            w.IndentedLine($"{services}NinoDispatch.ReadRawRun<{t}, __ScatteredCases>(in run, ref reader, true);");
        }
        else
        {
            // Let each fixed body check its own width. A shared prefix check would also have to keep its result across the switch.
            string prefix = cases.All(static c => c.RawBody && c.DispatchPrefixSize > 0) ? "0" : "__MaxDispatchPrefix";
            w.Line($"{services}NinoDispatch.ReadRun<{t}, __Cases>(in run, ref reader, {prefix});");
        }
        w.Close();
        if (raw)
            EmitScatteredCases(w, t, services);
        if (mapped.Length < 2)
            return;
        w.Open("private static class __ReadTypes");
        w.Line($"internal static readonly {services}NinoDispatch.ReadMap<{t}> Map = new {services}NinoDispatch.ReadMap<{t}>(");
        w.Open("new (global::System.Type, int, int)[]");
        foreach (var entry in mapped)
            w.Line($"(typeof({entry.TypeName}), {entry.TypeId.ToString(CultureInfo.InvariantCulture)}, " +
                   $"{entry.FormatterName}.__DispatchCopyPlan(0)),");
        w.Close(");");
        w.Close();
    }

    // The cases of a run in which some layout is not contiguous: each body reads as a block or field by field.
    private static void EmitScatteredCases(CodeWriter w, string t, string services)
    {
        w.Line();
        w.Open($"private readonly struct __ScatteredCases : {services}INinoSubtypeCases<{t}>");
        w.Line($"public bool TryWrite({t} value, ref {services}NinoWriteCursor cursor, ref {Core}Writer writer) => false;");
        w.Line();
        w.Line(GeneratedCode.Inline);
        w.Line($"public bool TryRead(int id, ref {Core}Reader reader, ref {t} value, bool prefixChecked) => default(__Cases).TryRead(id, ref reader, ref value, prefixChecked);");
        w.Line();
        w.Line(GeneratedCode.Inline);
        w.Line($"public int TryReadRaw(int id, ref byte source, int available, ref {t} value) => __Cases.ReadRaw(id, ref source, available, ref value, contiguous: false);");
        w.Close();
    }

    private static void EmitRunCases(CodeWriter w, string t, DispatchEntry[] subtypes, int firstSubtype, bool writeCases,
        bool writeBodies, string services, WriteStrategy strategy)
    {
        w.Line();
        w.Open($"private readonly struct __Cases : {services}INinoSubtypeCases<{t}>");
        bool direct = strategy != WriteStrategy.Mapped;
        string write = $"public bool TryWrite({t} value, ref {services}NinoWriteCursor cursor, ref {Core}Writer writer)";
        if (writeCases)
        {
            w.Line("#if ENABLE_IL2CPP");
            w.Line($"{write} => false;");
            w.Line("#else");
            w.Line(GeneratedCode.Inline);
            w.Open(write);
            if (direct)
                EmitWriteCases(w, subtypes, 0, services, "return true;", cursor: true);
            else
            {
                w.Line("var known = __WriteTypes.Map.Find(value);");
                w.Line($"return {services}NinoDispatch.TryWriteMappedCopy(value, known, ref cursor, ref writer) || __WriteMappedBody(known.Body, value, ref cursor, ref writer);");
            }
            if (direct)
                w.Line("return false;");
            w.Close();
            w.Line("#endif");
        }
        else
        {
            w.Line(GeneratedCode.Inline);
            w.Line($"{write} => false;");
        }

        if (writeCases && direct && subtypes.All(static subtype => subtype.RawBody))
        {
            w.Line();
            w.Line("#if NET8_0_OR_GREATER && !ENABLE_IL2CPP");
            w.Line("public bool HasRawPair => true;");
            w.Line(GeneratedCode.Inline);
            w.Open($"public bool TryWriteRawPair<__TKey>({t} value, ref byte key, ref {services}NinoWriteCursor cursor, ref {Core}Writer writer) where __TKey : struct");
            foreach (var subtype in subtypes)
            {
                w.Open($"if (value.GetType() == typeof({subtype.TypeName}))");
                w.Line($"{services}NinoWriteCursor.RawPair<__TKey, {subtype.TypeName}, {subtype.FormatterName}>(value, ref key, ref cursor, ref writer);");
                w.Line("return true;");
                w.Close();
            }
            w.Line("return false;");
            w.Close();
            w.Line("#endif");
        }

        if (writeBodies)
        {
            w.Line();
            w.Line("#if !ENABLE_IL2CPP");
            w.Line(GeneratedCode.Inline);
            w.Open($"public bool TryWriteBody({t} value, ref {Core}Writer writer)");
            EmitWriteCases(w, subtypes, 0, services, "return true;");
            w.Line("return false;");
            w.Close();
            w.Line("#endif");
        }

        w.Line();
        w.Line(GeneratedCode.Inline);
        w.Open($"public bool TryRead(int id, ref {Core}Reader reader, ref {t} value, bool prefixChecked)");
        if (subtypes.Count(static entry => entry.CopyPlan && entry.RawCursorRead) >= 2)
            EmitRunReadSwitch(w, t, subtypes, firstSubtype, services, reuseCases: true);
        else
        {
            w.Line("#if ENABLE_IL2CPP");
            EmitRunReadSwitch(w, t, subtypes, firstSubtype, services, reuseCases: true);
            w.Line("#else");
            EmitRunReadSwitch(w, t, subtypes, firstSubtype, services, reuseCases: false);
            w.Line("#endif");
        }
        w.Line("return false;");
        w.Close();
        if (subtypes.All(static subtype => subtype.RawCursorRead))
        {
            w.Line();
            w.Line(GeneratedCode.Inline);
            w.Line($"public int TryReadRaw(int id, ref byte source, int available, ref {t} value) => ReadRaw(id, ref source, available, ref value, contiguous: true);");
            w.Line();
            w.Line(GeneratedCode.Inline);
            w.Open($"internal static int ReadRaw(int id, ref byte source, int available, ref {t} value, bool contiguous)");
            w.Line("var existing = value;");
            w.Open("switch (id)");
            foreach (var subtype in subtypes)
            {
                w.Line($"case {subtype.TypeId.ToString(CultureInfo.InvariantCulture)}:");
                using var indent = w.Indent();
                w.Line($"if (existing != null && !(existing is {subtype.TypeName})) return -1;");
                w.Line($"return {subtype.FormatterName}.__ReadRawDispatch(ref source, available, " +
                       $"ref {services}NinoObject.SameTypeSlot<{t}, {subtype.TypeName}>(ref value), " +
                       $"global::System.Runtime.CompilerServices.Unsafe.As<{subtype.TypeName}>(existing), " +
                       $"contiguous || {subtype.FormatterName}.__Check.Read);");
            }
            w.Close();
            w.Line("return -1;");
            w.Close();
        }
        if (writeCases && strategy != WriteStrategy.Direct)
        {
            w.Line(GeneratedCode.Inline);
            string fallback = direct ? "TryWrite(value, ref cursor, ref writer)" :
                "__WriteMappedBody(body, value, ref cursor, ref writer)";
            w.Line($"public bool TryWriteMappedBody(int body, {t} value, ref {services}NinoWriteCursor cursor, ref {Core}Writer writer) => {fallback};");
        }
        w.Close();
    }

    private static void EmitRunReadSwitch(CodeWriter w, string t, DispatchEntry[] subtypes, int firstSubtype,
        string services, bool reuseCases)
    {
        EmitReadSwitch(w, subtypes, "return true;", (subtype, i) =>
        {
            if (reuseCases && i >= firstSubtype)
                w.Line($"__ReadExact{i - firstSubtype}(ref reader, ref value, prefixChecked);");
            else
                EmitReadCase(w, subtype, t, services);
        }, $"{services}NinoSubtypes<{t}>.Deserialize(0, ref reader, ref value);");
    }

    private static void EmitReadSwitch(CodeWriter w, IReadOnlyList<DispatchEntry> cases, string exit,
        Action<DispatchEntry, int> emitBody, string? readNull = null)
    {
        w.Open("switch (id)");
        if (readNull != null)
        {
            w.Line("case 0:");
            w.IndentedLine(readNull);
            w.IndentedLine(exit);
        }
        for (int i = 0; i < cases.Count; i++)
        {
            var subtype = cases[i];
            w.Line($"case {subtype.TypeId.ToString(CultureInfo.InvariantCulture)}: // {Display(subtype.TypeName)}");
            using var indent = w.Indent();
            emitBody(subtype, i);
            w.Line(exit);
        }
        w.Close();
    }

    private static void EmitReadCase(CodeWriter w, DispatchEntry s, string t, string services)
    {
        string obj = services + "NinoObject";
        if (!s.Flat)
        {
            if (s.BoundedRead >= 0)
                w.Line($"{obj}.ReadExactShallow<{t}, {s.TypeName}, {s.FormatterName}, {s.FormatterName}.{ShallowTwinName}>(ref reader, ref value, {s.BoundedRead});");
            else
                w.Line($"{obj}.ReadExactShallow<{t}, {s.TypeName}, {s.FormatterName}>(ref reader, ref value);");
            return;
        }

        string id = s.TypeId.ToString(CultureInfo.InvariantCulture);
        if (s.Sealed)
        {
            w.Line($"if (!(value is null) && !(value is {s.TypeName}))");
            w.IndentedLine($"{services}NinoSubtypes<{t}>.DeserializeOther({id}, ref reader, ref value);");
            w.Line("else");
        }
        else
            w.Line($"if (!{obj}.ReadOtherIfDifferent<{t}, {s.TypeName}>({id}, ref reader, ref value))");
        w.IndentedLine($"{s.FormatterName}.__ReadDispatchBody(ref reader, ref {obj}.SameTypeSlot<{t}, {s.TypeName}>(ref value), prefixChecked);");
    }

    private static void EmitHeaderCache(CodeWriter w, List<DispatchEntry> cases)
    {
        if (cases.All(static s => s.Sealed))
            return;

        w.Line("#if ENABLE_IL2CPP");
        // A slot starts at zero. All captures of a known type publish the same nonzero native word.
        w.Open("private static class __DispatchHeaders");
        for (int i = 0; i < cases.Count; i++)
            if (!cases[i].Sealed)
                w.Line($"internal static nint Slot{i};");
        w.Close();
        w.Line(GeneratedCode.NoInline);
        w.Open("private static bool __CaptureDispatchHeader(object value, nint header)");
        w.Line("var type = value.GetType();");
        for (int i = 0; i < cases.Count; i++)
        {
            if (cases[i].Sealed)
                continue;

            w.Line($"if (type == typeof({cases[i].TypeName})) {{ __DispatchHeaders.Slot{i} = header; return true; }}");
        }
        w.Line("return false;");
        w.Close();
        w.Line("#endif");
    }

    private static void EmitCompactWriteCases(CodeWriter w, List<DispatchEntry> cases, string services)
    {
        bool cacheHeaders = cases.Any(static s => !s.Sealed);
        if (cacheHeaders)
        {
            w.Line($"nint __header = {services}NinoObject.Header(value);");
            w.Line("__Dispatch:");
        }

        for (int i = 0; i < cases.Count; i++)
        {
            var entry = cases[i];
            string test = entry.Sealed ? $"value is {entry.TypeName} __exact{i}" : $"__header == __DispatchHeaders.Slot{i}";
            string value = entry.Sealed ? $"__exact{i}" : $"({entry.TypeName})value";
            w.Line($"if ({test}) {{ __NinoSubtypeWrites.{entry.SharedWriteName}({value}, ref writer); return; }}");
        }

        if (cacheHeaders)
        {
            // A successful capture fills an exact slot in this chain. Retry the compares without reloading the header.
            w.Line("if (__CaptureDispatchHeader(value, __header))");
            w.IndentedLine("goto __Dispatch;");
        }
    }

    private static void EmitSharedWrite(CodeWriter w, DispatchEntry entry, string services)
    {
        w.Line(GeneratedCode.NoInline);
        string method = $"internal static void {entry.SharedWriteName}({entry.TypeName} value, ref {Core}Writer writer)";
        if (!entry.Flat)
        {
            w.Line($"{method} => {services}NinoObject.WriteExactShallow<{entry.TypeName}, {entry.FormatterName}>(value, ref writer);");
            return;
        }

        w.Open(method);
        string id = entry.TypeId.ToString(CultureInfo.InvariantCulture);
        if (entry.RawBody)
        {
            w.Line($"ref byte block = ref writer.Reserve(sizeof(int) + default({entry.FormatterName}).BodySize);");
            w.Line($"{services}NinoUnsafe.Write(ref block, {id});");
            w.Line($"default({entry.FormatterName}).WriteRawBody(value, ref block, sizeof(int));");
        }
        else
        {
            w.Line($"writer.UnsafeWrite({id});");
            w.Line($"default({entry.FormatterName}).WriteBody(value, ref writer);");
        }
        w.Close();
    }

    private static void EmitWriteCases(CodeWriter w, DispatchEntry[] cases, int first, string services, string exit,
        bool cursor = false)
    {
        for (int i = first; i < cases.Length; i++)
            WriteCase(w, cases[i], services, exit, cursor);
    }

    private static void EmitWriteMap(CodeWriter w, string t, DispatchEntry[] cases, string services, WriteStrategy strategy)
    {
        // Favor the copy loop when most cases have a plan. For the other mixed bases the dense loop
        // uses ordinals, with copy plans still available for a run of fixed values.
        int copies = cases.Count(static entry => entry.CopyPlan);
        bool preferOrdinals = cases.Length - copies >= 2 && copies < cases.Length - copies;
        w.Open("private static class __WriteTypes");
        w.Line($"internal static readonly {services}NinoDispatch.WriteMap Map = new {services}NinoDispatch.WriteMap(");
        w.Open("new (global::System.Type, int, int)[]");
        for (int i = 0; i < cases.Length; i++)
        {
            var entry = cases[i];
            string body = (i + 1).ToString(CultureInfo.InvariantCulture);
            if (entry.CopyPlan)
                body = $"{entry.FormatterName}.__DispatchCopyPlan({body})";
            w.Line($"(typeof({entry.TypeName}), {body}, {entry.TypeId.ToString(CultureInfo.InvariantCulture)}),");
        }
        w.Close(preferOrdinals ? ", preferOrdinals: true);" : ");");
        w.Close();
        // A failed layout probe needs the same exact body as a short run. Reuse that
        // chain on the fallback instead of emitting a second switch for these cases.
        if (strategy == WriteStrategy.DirectForShortRuns)
            return;
        w.Line(GeneratedCode.Inline);
        w.Open($"private static bool __WriteMappedBody(int body, {t} value, ref {services}NinoWriteCursor cursor, ref {Core}Writer writer)");
        w.Open("switch (body)");
        for (int i = 0; i < cases.Length; i++)
        {
            w.Line($"case {i + 1}:");
            using var indent = w.Indent();
            EmitWriteBody(w, cases[i], services, "return true;", cursor: true);
        }
        w.Close();
        w.Line("return false;");
        w.Close();
        w.Line();
    }

    /// <summary>
    /// The write of <paramref name="s"/> when the value is exactly that subtype and its body is not too deep, ending in
    /// <paramref name="exit"/>. In a cursor run the cursor owns the reservation. In a single-value raw case emit
    /// the reservation and exact formatter call directly, so a chain of these cases can spend its inline budget
    /// on the subtype bodies rather than shared generic wrappers.
    /// </summary>
    private static void WriteCase(CodeWriter w, DispatchEntry s, string services, string exit, bool cursor)
    {
        w.Line($"if (value.GetType() == typeof({s.TypeName}))");
        EmitWriteBody(w, s, services, exit, cursor);
    }

    private static void EmitWriteBody(CodeWriter w, DispatchEntry s, string services, string exit, bool cursor)
    {
        string id = s.TypeId.ToString(CultureInfo.InvariantCulture);
        if (s.RawBody && !cursor)
        {
            w.Line($"{{ ref byte __block = ref writer.Reserve(sizeof(int) + default({s.FormatterName}).BodySize); {services}NinoUnsafe.Write(ref __block, {id}); default({s.FormatterName}).WriteRawBody({services}NinoObject.SameType<{s.TypeName}>(value), ref __block, sizeof(int)); {exit} }}");
        }
        else if (cursor && (s.FlatWrite || s.BoundedWrite) && !s.RawBody)
        {
            w.Line($"{{ {s.FormatterName}.__WriteDispatchBody(value, {id}, ref cursor, ref writer); {exit} }}");
        }
        else
        {
            string method = s.RawBody ? "Raw" : "Body";
            string args = cursor ? "ref cursor, ref writer" : "ref writer";
            w.Line($"{{ {services}NinoWriteCursor.{method}<{s.TypeName}, {s.FormatterName}>(value, {args}); {exit} }}");
        }
    }

    /// <summary>The write of a subtype the chain does not know, through the registry, as <see cref="WriteCase"/>.</summary>
    private static string WriteOtherCase(string services, string at) => $"{services}NinoWriteCursor.Other(value, {at});";

    /// <summary>
    /// <c>WriteRun</c> (<c>HasRunLoop</c>): the values of a run of any collection's storage (<c>NinoRun</c>: an array's,
    /// a list's, a ring half's, a set's or a dictionary's entries, each value after its key where the run has keys) in
    /// one loop with the chain of type checks inline and the writer's cursor and free bytes in two locals, which the JIT
    /// keeps in registers.
    /// Nino.Core owns the rest (the count, the depth check once per collection, the steps over the entries, the
    /// in-use test, the key's write, the deep path); only the chain is the base's. Written one value at a time through
    /// <c>Serialize</c>, each value took a call into the dispatch (too large to inline into a Nino.Core loop) with the
    /// writer in memory: LuminPack's List&lt;IFoo&gt; of 1,000 values of 20 subtypes took 5.0 us that way and 3.85 in
    /// this form (LuminPack 4.4; local x64, #305). A loop in Nino.Core calling a generated step per value lost on
    /// large hierarchies (#355's probe, run 44379569172: 1.4-1.8x the time of this loop for 20 subtypes). The
    /// generated cases must inline into the Core loop. A concrete root tests its own type first.
    /// </summary>
    private static void EmitWriteRun(CodeWriter w, string t, DispatchEntry root, List<DispatchEntry> subtypes,
        string services, WriteStrategy strategy, bool canPrefetch)
    {
        string self = root.Self;
        string run = $"{services}NinoRun";
        string loops = $"{Core}INinoFormatter";
        w.Line();
        w.Line($"bool {loops}.HasRunLoop => true;");
        w.Line();
        w.Line("#if ENABLE_IL2CPP");
        w.Line(GeneratedCode.NoInline);
        w.Open($"void {loops}.WriteRun({run} run, ref {Core}Writer target)");
        bool flat = root is { FlatRuns: true, IsTarget: true };
        if (flat)
        {
            w.Line($"if ((run.Key | (run.InUse ^ {run}.AllInUse)) == 0 && run.Count >= {FlatRunLength} &&");
            w.IndentedLine($"!{services}NinoObject.IsDeep(ref target) && __WriteFlat(run, ref target))");
            w.IndentedLine("return;");
        }
        w.Line($"{run}.WriteEach<{t}, {self}>(run, ref target);");
        w.Close();
        w.Line("#else");
        // A small hierarchy's loop is marked to inline into the collection's write, where the JIT inlined the loop
        // that kept the writer in a local by itself: with the cursor's hand-offs around each body it no longer did,
        // and a collection of one to five values (StateSnapshot's components) paid a call and the run's copy. A large
        // one's stays out of line, as main's WriteElements did: left unmarked, the JIT inlined 20 subtypes' loop into
        // the bodies holding the collection (PolymorphicClass.__WriteBody: 25 to 116 stack accesses, #477).
        // Lookahead changes only the long path. Outlining the entry made every short component
        // list copy the run and call the dispatcher (StateSnapshot, Haswell: 1,411 to 2,045 ns).
        bool writeBodies = WritesDenseBodies(root, subtypes);
        bool prefetch = canPrefetch &&
            (root.IsTarget && root.PrefetchWrite || subtypes.Any(static s => s.PrefetchWrite));
        bool inline = subtypes.Count + (root.IsTarget ? 1 : 0) <= MaxInlinedRunLoop;
        w.Line(inline ? GeneratedCode.Inline : GeneratedCode.NoInline);
        w.Open($"void {loops}.WriteRun({run} run, ref {Core}Writer target)");
        w.Line($"if ({services}NinoObject.IsDeep(ref target))");
        w.Open();
        w.Line($"{run}.WriteEach<{t}, {self}>(run, ref target);");
        w.Line("return;");
        w.Close();
        w.Line();
        bool rawBodies = (!root.IsTarget || root.RawBody) && subtypes.All(static subtype => subtype.RawBody);
        EmitRunSplit(w, t, root, writeBodies, rawBodies, prefetch, services, strategy);
        w.Line("#endif");
        w.Line("#if NET8_0_OR_GREATER && !ENABLE_IL2CPP");
        w.Line($"bool {loops}.HasNodeWrite => true;");
        w.Line(GeneratedCode.NoInline);
        w.Open($"int {loops}.WriteNodes<__Walk>(__Walk walk, int count, int key, ref {Core}Writer writer)");
        w.Line($"return {services}NinoDispatch.WriteNodes<{t}, __Cases, __Walk>(walk, count, key, ref writer);");
        w.Close();
        w.Line("#endif");
        if (writeBodies)
            EmitDenseWriteRun(w, root, services, prefetch);
        if (flat)
            EmitWriteFlat(w, root, services);
    }

    private static void EmitDenseWriteRun(CodeWriter w, DispatchEntry root, string services, bool prefetch)
    {
        string t = root.TypeName;
        w.Line("#if NET8_0_OR_GREATER && !ENABLE_IL2CPP");
        w.Line($"bool {Core}INinoFormatter.HasDenseWriteRun => true;");
        w.Line(GeneratedCode.NoInline);
        w.Open($"void {Core}INinoFormatter.WriteDenseRun(ref byte first, int count, ref {Core}Writer writer)");
        w.Open($"if ({services}NinoObject.IsDeep(ref writer))");
        w.Line($"{services}NinoRun.WriteDeepRow<{t}, {root.Self}>(ref first, count, ref writer);");
        w.Line("return;");
        w.Close();
        if (prefetch)
        {
            w.Line($"if ({services}NinoPrefetched.TryWriteRow<{t}, {root.Self}>(ref first, count, ref writer))");
            w.IndentedLine("return;");
        }
        w.Line($"{services}NinoDispatch.WriteBodies<{t}, __Cases>(ref first, count, global::System.IntPtr.Size, ref writer);");
        w.Close();
        w.Line("#endif");
    }

    // A small dense dispatch with no cursor-native case can keep its run on the writer throughout.
    private static bool WritesDenseBodies(DispatchEntry root, List<DispatchEntry> subtypes) =>
        subtypes.Count + (root.IsTarget ? 1 : 0) <= MaxInlinedRunLoop &&
        (!root.IsTarget || !root.RawBody && !root.FlatWrite && !root.BoundedWrite) &&
        subtypes.All(static s => !s.RawBody && !s.FlatWrite && !s.BoundedWrite);

    /// <summary>
    /// The rest of a run loop's method after the depth check: an array's or a list's run, which has no free entries and
    /// no keys, in this method's loop, a set's or a dictionary's entries in a loop of their own (<c>__WriteEntries</c>),
    /// which tests both. One loop testing a local for them held the key and the in-use test in two callee-saved
    /// registers and left the loop's count and value on the stack (x64 has six); closes the method.
    /// </summary>
    private static void EmitRunSplit(CodeWriter w, string t, DispatchEntry root, bool writeBodies, bool rawBodies,
        bool prefetch, string services, WriteStrategy strategy)
    {
        string run = $"{services}NinoRun";
        w.Line($"if ((run.Key | (run.InUse ^ {run}.AllInUse)) != 0)");
        w.Open();
        w.Line("__WriteEntries(run, ref target);");
        w.Line("return;");
        w.Close();
        w.Line();
        // A flat root (#440): an array's or a list's run through its flat kernels (__WriteFlat).
        bool flat = root is { FlatRuns: true, IsTarget: true };
        if (flat)
        {
            w.Line($"if (run.Count >= {FlatRunLength} && __WriteFlat(run, ref target))");
            w.Line("    return;");
            w.Line();
        }

        string tryWrite = $"{services}NinoPrefetched.TryWrite<{t}, {root.Self}>(in run, ref target)";
        if (prefetch && !writeBodies)
        {
            w.Line($"if ({services}NinoPrefetched.TryWriteRow<{t}, {root.Self}>(ref run.First, run.Count, run.Stride, ref target))");
            w.IndentedLine("return;");
        }

        string writeRun = $"{services}NinoDispatch.WriteRun<{t}, __Cases>";
        if (writeBodies)
            w.Line($"{services}NinoDispatch.WriteBodies<{t}, __Cases>(ref run.First, run.Count, run.Stride, ref target);");
        else if (strategy != WriteStrategy.Direct)
        {
            if (strategy == WriteStrategy.DirectForShortRuns)
            {
                w.Line($"if (run.Count < {MinPackedWordRun})");
                w.Open();
                w.Line($"{writeRun}(run, ref target, entries: false, outlineUnknown: true);");
                w.Line("return;");
                w.Close();
            }
            w.Line($"{services}NinoDispatch.WriteMappedRun<{t}, __Cases>(__WriteTypes.Map.Lookup, run, ref target);");
        }
        else
            w.Line($"{writeRun}(run, ref target, entries: false, outlineUnknown: true);");
        w.Close();
        w.Line();
        w.Line(GeneratedCode.NoInline);
        string entries = rawBodies
            ? $"{services}NinoDispatch.WriteRawBodyEntries<{t}, __Cases>(run, ref target)"
            : $"{writeRun}(run, ref target, entries: true, outlineUnknown: true)";
        if (prefetch)
        {
            w.Open($"private static void __WriteEntries({run} run, ref {Core}Writer target)");
            w.Line($"if ({tryWrite})");
            w.IndentedLine("return;");
            w.Line(entries + ";");
            w.Close();
        }
        else
            w.Line($"private static void __WriteEntries({run} run, ref {Core}Writer target) => {entries};");
    }

    /// <summary>
    /// <c>__WriteFlat</c>: a flat root's run of <see cref="FlatRunLength"/> values or more through its flat kernels,
    /// unless more than one of its first <see cref="FlatRunProbe"/> values is a subtype (each leaves the kernels for the
    /// dispatch and enters them again); returns whether it wrote (#440). Against the loop (local x64, alternated): a run
    /// of the root's own objects wrote in 0.63, 0.56 and 0.80 of its time at 16, 32 and 1,000 values, one in 13 a subtype
    /// in 0.85, 0.75 and 0.77, every other one on par. Out of line on a copy of the run: inline, with the run passed by
    /// <c>in</c>, runs of one to three values, which keep the loop, took 1.08 to 1.27 times as long; from four values a
    /// four-value run took 1.5 (the copy and the probe), and without the probe a run alternating with subtypes took 1.6
    /// to 2.3.
    /// </summary>
    private static void EmitWriteFlat(CodeWriter w, DispatchEntry root, string services)
    {
        string t = root.TypeName;
        string run = $"{services}NinoRun";
        w.Line();
        w.Line(GeneratedCode.NoInline);
        w.Open($"private static bool __WriteFlat({run} run, ref {Core}Writer target)");
        w.Line("ref byte entry = ref run.First;");
        w.Line("int subtypes = 0;");
        // The run has at least FlatRunLength values, more than the probe looks at.
        w.Line($"for (int i = {FlatRunProbe}; i > 0; i--, entry = ref {run}.Next(ref entry, run.Stride))");
        w.Open();
        w.Line($"var value = {run}.Value<{t}>(ref entry);");
        if (root.Sealed)
        {
            w.Line("#if ENABLE_IL2CPP");
            w.Line($"if (!(value is null) && !(value is {t}) && ++subtypes > 1)");
            w.Line("#else");
        }
        w.Line($"if (value != null && value.GetType() != typeof({t}) && ++subtypes > 1)");
        if (root.Sealed)
            w.Line("#endif");
        w.Line("    return false;");
        w.Close();
        w.Line();
        w.Line($"default({root.Self}).WriteFlat(in run, ref target);");
        w.Line("return true;");
        w.Close();
    }

    private static string WriteSubtype(string t) => $"internal static void __WriteSubtype({t} value, ref {Core}Writer writer)";

    private static string ReadSubtype(string t) =>
        $"internal static void __ReadSubtype(int id, ref {Core}Reader reader, ref {t} value, bool prefixChecked)";

    /// <summary>The write of a subtype the dispatch does not know: through the registry.</summary>
    private static string WriteOther(string t, string services, string writer = "writer") =>
        $"{services}NinoSubtypes<{t}>.Serialize(value, ref {writer})";

    /// <summary>The read of a subtype the dispatch does not know: through the registry.</summary>
    private static string ReadOther(string t, string services) =>
        $"{services}NinoSubtypes<{t}>.DeserializeOther(id, ref reader, ref value)";

    /// <summary>
    /// Selects the closed dispatch once for a read run. Instances with no local cases use the ordinary formatter loop.
    /// </summary>
    private static void EmitClosedReadRun(CodeWriter w, string t, List<(string Type, int Index)> closed,
        string services)
    {
        if (closed.Count == 0)
            return;
        string loops = $"{Core}INinoFormatter";
        w.Line();
        w.Line($"bool {loops}.HasReadRun => {string.Join(" || ", closed.Select(c => $"typeof({t}) == typeof({c.Type})"))};");
        w.Line();
        w.Open($"void {loops}.ReadRun(in {services}NinoRun run, ref {Core}Reader reader)");
        // Called only when HasReadRun is true, so the last instance needs no test.
        for (int i = 0; i < closed.Count; i++)
        {
            var (type, index) = closed[i];
            string read = $"__NinoDispatch{index}.__ReadRun(run, ref reader);";
            w.Line(i + 1 < closed.Count ? $"if (typeof({t}) == typeof({type})) {{ {read} return; }}" : read);
        }
        w.Close();
    }

    /// <summary>
    /// Selects a closed dispatch class in the same sorted order as its declaration, or forwards to the registry.
    /// </summary>
    private static void EmitClosedSelection(CodeWriter w, string t, SortedSet<string>? closed, int first,
        string services, bool write)
    {
        string signature = write ? WriteSubtype(t) : ReadSubtype(t);
        string fallback = write ? WriteOther(t, services) : ReadOther(t, services);
        if (closed is not { Count: > 0 })
        {
            w.Line($"{signature} => {fallback};");
            return;
        }

        w.Open(signature);
        foreach (var c in closed)
        {
            w.Line(write
                ? $$"""if (typeof({{t}}) == typeof({{c}})) { __NinoDispatch{{first}}.__WriteSubtype({{services}}NinoObject.SameType<{{c}}>(value), ref writer); return; }"""
                : $$"""if (typeof({{t}}) == typeof({{c}})) { __NinoDispatch{{first}}.__ReadSubtype(id, ref reader, ref {{services}}NinoObject.SameTypeSlot<{{t}}, {{c}}>(ref value), prefixChecked); return; }""");
            first++;
        }
        w.Line(fallback + ";");
        w.Close();
    }
}
