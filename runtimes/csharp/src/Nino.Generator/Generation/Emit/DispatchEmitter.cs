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
internal static partial class DispatchEmitter
{
    // C# union structs have a separate case model and retain their existing threshold.
    internal const int MaxWriteChain = 64;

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
            var closedRuns = new List<(string Type, int Index, int Depth)>();
            if (closed != null)
            {
                foreach (var c in closed)
                {
                    var subtypes = Subtypes(subtypesOf, c, 0);
                    w.Open($"static class __NinoDispatch{closedCount}");
                    int depth = EmitBase(w, c, subtypes, services, closedForm: true, root: null,
                        runLoop: false, writeTargets);
                    if (subtypes is { Count: > 0 })
                        closedRuns.Add((c, closedCount, depth));
                    closedCount++;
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
            if (closedRuns.Count != 0)
            {
                EmitClosedWriteRun(w, e, closedRuns, genericServices);
                EmitClosedReadRun(w, e, closedRuns, genericServices);
            }
            else if (e.FlatRuns)
                EmitFlatRuns(w, genericServices);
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
    /// needs nothing more (its checks are exact); reading goes there only for null and the id of a type of this class.
    /// The id is tested before the read, not the object after it: a read stores a new object in the slot before its
    /// members, so data that ends inside a sibling's body would leave the sibling there, where no check behind the
    /// read is reached (#495). The registry rejects every other id.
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
        w.Line($"if (id == {NinoWire.NullTypeId} || {services}NinoSubtypes<{t}>.Find(id) != null)");
        w.IndentedLine($"{via.Self}.__ReadSubtype(id, ref reader, " +
            $"ref {services}NinoObject.AsBaseSlot<{t}, {via.TypeName}>(ref value), prefixChecked);");
        w.Line("else");
        w.IndentedLine(ReadOther(t, services) + ";");
        w.Close();
    }

    /// <summary>
    /// The dispatch of the non-generic (or closed generic) base <paramref name="t"/> to <paramref name="subtypes"/>;
    /// returns how many class bodies a value opens in each other where its case writes or reads it in place.
    /// </summary>
    private static int EmitBase(CodeWriter w, string t, List<DispatchEntry>? subtypes, string services, bool closedForm,
        DispatchEntry? root, bool runLoop, HashSet<DispatchEntry> writeTargets, bool canPrefetch = false)
    {
        if (subtypes is not { Count: > 0 })
        {
            w.Line($"{WriteSubtype(t)} => {WriteOther(t, services)};");
            w.Line("internal const int __MaxDispatchPrefix = 0;");
            w.Line($"{ReadSubtype(t)} => {ReadOther(t, services)};");
            if (runLoop && root!.FlatRuns)
                EmitFlatRuns(w, services);
            return 1;
        }

        // A class below a root has no run loop, and its formatter tested its own type.
        bool runs = closedForm || runLoop;
        bool hasOwnCase = root is { IsTarget: true };
        var cases = (runs && hasOwnCase ? subtypes.Prepend(root!) : subtypes)
            .Select(c => c.CalledBy.Contains(t) ? c with { Called = true } : c).ToArray();
        int depth = cases.Max(static c => c.RunDepth);
        var strategy = SelectWriteStrategy(cases, runs);
        if (strategy != WriteStrategy.Mapped)
        {
            writeTargets.UnionWith(subtypes);
            EmitHeaderCache(w, subtypes);
        }

        EmitWriteSubtype(w, t, subtypes, cases.Length, services, strategy, depth);
        if (runLoop)
            EmitWriteRun(w, root!, services, strategy, depth, canPrefetch && cases.Any(static c => c.PrefetchWrite));
        else if (closedForm)
            EmitClosedRunLoop(w, services, strategy);
        EmitWriteCases(w, t, cases, services, strategy);
        if (strategy != WriteStrategy.Direct)
            EmitWriteMap(w, cases, services);

        w.Line();
        // The caller skips its own check of this prefix, a base's own body included.
        int prefix = MaxDispatchPrefix(hasOwnCase ? subtypes.Prepend(root!) : subtypes);
        w.Line($"internal const int __MaxDispatchPrefix = {Number(prefix)};");
        EmitReadSubtype(w, t, subtypes, services);
        if (!runs)
            return depth;

        EmitReadRun(w, t, services, cases);
        if (runLoop)
        {
            string loops = $"{Core}INinoFormatter";
            w.Line();
            w.Line($"bool {loops}.HasReadRun => true;");
            w.Line();
            w.Open($"void {loops}.ReadRun(in {services}NinoRun run, ref {Core}Reader reader)");
            if (root!.FlatRuns)
            {
                w.Line("if (run.ReadsFlat)");
                w.IndentedLine($"{FlatEmitter.FlatRunRead}(in run, ref reader);");
                w.Line("else");
                w.IndentedLine("__ReadRun(in run, ref reader);");
            }
            else
                w.Line("__ReadRun(in run, ref reader);");
            w.Close();
        }
        EmitReadCases(w, t, cases, services);
        return depth;
    }

    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static string WriteSubtype(string t) => $"internal static void __WriteSubtype({t} value, ref {Core}Writer writer)";

    private static string ReadSubtype(string t) =>
        $"internal static void __ReadSubtype(int id, ref {Core}Reader reader, ref {t} value, bool prefixChecked)";

    /// <summary>The write of a subtype the dispatch does not know: through the registry.</summary>
    private static string WriteOther(string t, string services, string writer = "writer") =>
        $"{services}NinoSubtypes<{t}>.Serialize(value, ref {writer})";

    /// <summary>The read of a subtype the dispatch does not know: through the registry.</summary>
    private static string ReadOther(string t, string services) =>
        $"{services}NinoSubtypes<{t}>.DeserializeOther(id, ref reader, ref value)";

    private static string IsClosedInstance(string t, List<(string Type, int Index, int Depth)> closed) =>
        string.Join(" || ", closed.Select(c => $"typeof({t}) == typeof({c.Type})"));

    /// <summary>
    /// Calls the closed dispatch the base's type arguments select. Made only where <see cref="IsClosedInstance"/>
    /// holds, so the last instance needs no test.
    /// </summary>
    private static void EmitClosedCall(CodeWriter w, string t, List<(string Type, int Index, int Depth)> closed, string call)
    {
        for (int i = 0; i < closed.Count; i++)
        {
            var (type, index, _) = closed[i];
            string statement = $"__NinoDispatch{index}.{call};";
            w.Line(i + 1 < closed.Count ? $"if (typeof({t}) == typeof({type})) {{ {statement} return; }}" : statement);
        }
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
