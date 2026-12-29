using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Nino.Generator.Common;
using static Nino.Generator.Generation.TypeNames;

namespace Nino.Generator.Generation.Emit;

// The write half: how a base tells its values apart (type tests or a table), its value as an element of Nino.Core's one
// write loop (__WriteCases), and the entry points of a run, a row and a single value, which all use that element.
internal static partial class DispatchEmitter
{
    private const int MaxDistinctWriteBodies = 64;

    /// <summary>
    /// The most types a long run tells apart by tests in a row; above it the table, whose time does not grow with them:
    /// 40 to 64 types of a string and an <c>int?</c> took 0.65 to 0.85 of the time (1,000 values, local M4), and on .NET 8
    /// more than 48 are past what the JIT inlines into the loop. Runs shorter than <see cref="MinPackedWordRun"/> keep
    /// the tests: the table costs 16 ns to enter, and lists of two values took twice as long.
    /// </summary>
    private const int MaxTestedInRun = 32;

    // Short runs cannot amortize table initialization. A handful of exact tests also keeps
    // the reservation size constant at each store, including keyed and scattered runs.
    private const int MinPackedWordRun = 8;

    private enum WriteStrategy { Direct, Mapped, DirectForShortRuns }

    private static WriteStrategy SelectWriteStrategy(DispatchEntry[] cases, bool runLoop)
    {
        if (cases.Length > MaxDistinctWriteBodies)
            return WriteStrategy.Mapped;
        if (cases.Length > MaxTestedTypes)
            return cases.Any(static entry => entry.CopyPlan) ? WriteStrategy.Mapped
                : runLoop && cases.Length > MaxTestedInRun ? WriteStrategy.DirectForShortRuns
                : WriteStrategy.Direct;

        // A tag and a four-byte body fit one store. Only this small hierarchy can use
        // the packed loop without a variable-width reservation or a per-case jump.
        return runLoop && cases.All(static entry => entry.CopyPlanBytes == sizeof(int))
            ? WriteStrategy.DirectForShortRuns
            : WriteStrategy.Direct;
    }

    /// <summary>The most types told apart by tests in a row where the table could copy some of the bodies.</summary>
    private const int MaxTestedTypes = 8;

    /// <summary>
    /// The locals the cases of a run loop may take (<see cref="FlatRules.WriteLocals"/>): past the JIT's limit for one
    /// method (<c>FlatRules.MaxLocals</c>) what it leaves out last is a call that takes the cursor's address, which
    /// keeps the cursor in memory for every element. Loops of eight kinds of bodies reached that at 480 and more,
    /// counted with <see cref="TypeTestLocals"/> and <see cref="FixedBodyLocals"/>.
    /// </summary>
    private const int MaxRunLocals = 448;

    /// <summary>What a case of a chain takes for its type test: bodies of 352 fit beside 96 of these, not beside
    /// 128.</summary>
    private const int TypeTestLocals = 8;

    /// <summary>What a fixed-size body takes, which is always inlined.</summary>
    private const int FixedBodyLocals = 16;

    /// <summary>The most cases a single value's write brings into its caller: 20 grew a caller up to 9 times.</summary>
    private const int MaxInlinedCases = 3;

    /// <summary>
    /// The entries, each with the bases whose run loops call its body (<see cref="DispatchEntry.CalledBy"/>). A called
    /// body returns the bytes it wrote into the cursor's window, so the cursor stays in registers around the call. The
    /// lightest stay inline while they fit <see cref="MaxRunLocals"/>, where a call would cost the largest part of the
    /// body's time: with every body called, four subtypes of a string and an int took 1.27 times as long, and a map of
    /// eight fixed-size bodies and four with a string 1.15 times.
    /// Decided in the pipeline, which drops the weights here: a member added to a subtype emits the dispatch again only
    /// where a body changes sides.
    /// </summary>
    internal static EquatableArray<DispatchEntry> CallBodies((int Locals, DispatchEntry Entry)[] entries)
    {
        // By base, a root's own body before its subtypes'.
        var bodies = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (int i = 0; i < entries.Length; i++)
            if (entries[i].Entry is { IsBase: true, IsTarget: true })
                AddBody(entries[i].Entry.TypeName, i);
        for (int i = 0; i < entries.Length; i++)
            if (entries[i].Entry.IsTarget)
                foreach (string ancestor in entries[i].Entry.BaseClasses.Concat(entries[i].Entry.Interfaces))
                    AddBody(ancestor, i);

        var calledBy = new List<string>?[entries.Length];
        foreach (var pair in bodies)
        {
            var cases = pair.Value.Select(i => entries[i].Entry).ToArray();
            int room = MaxRunLocals - FixedBodyLocals * pair.Value.Count(i => entries[i].Locals == 0);
            if (SelectWriteStrategy(cases, runLoop: true) != WriteStrategy.Mapped)
                room -= TypeTestLocals * cases.Length;
            foreach (int i in pair.Value.Where(i => entries[i].Locals != 0).OrderBy(i => entries[i].Locals))
            {
                room -= entries[i].Locals;
                if (room < 0)
                    (calledBy[i] ??= new List<string>()).Add(pair.Key);
            }
        }

        return new EquatableArray<DispatchEntry>(entries.Select((e, i) => calledBy[i] is { } bases
            ? e.Entry with { CalledBy = new EquatableArray<string>(bases.OrderBy(static name => name, StringComparer.Ordinal)) }
            : e.Entry));

        void AddBody(string type, int index)
        {
            if (!bodies.TryGetValue(type, out var list))
                bodies[type] = list = new List<int>();
            list.Add(index);
        }
    }

    /// <summary>
    /// <c>__WriteSubtype</c>: a single value, through the cases of the base's runs. The depth is checked here, once for
    /// all of them; a value too deep goes to the registry, so no case holds the deep path.
    /// </summary>
    private static void EmitWriteSubtype(CodeWriter w, string t, List<DispatchEntry> subtypes, int cases,
        string services, WriteStrategy strategy, int depth)
    {
        bool inlines = cases <= MaxInlinedCases;
        if (inlines)
            w.Line("#if ENABLE_IL2CPP");
        w.Line(GeneratedCode.NoInline);
        if (inlines)
            w.Line("#endif");
        w.Open(WriteSubtype(t));
        w.Open($"if ({IsDeep("writer", depth, services)})");
        w.Line($"{services}NinoSubtypes<{t}>.SerializeDeep(value, ref writer);");
        w.Line("return;");
        w.Close();
        w.Line();
        bool tested = strategy != WriteStrategy.Mapped;
        if (tested)
        {
            w.Line("#if ENABLE_IL2CPP");
            EmitCompactWriteCases(w, subtypes, services);
            w.Line(WriteOther(t, services) + ";");
            w.Line("#else");
        }
        w.Line($"{services}NinoDispatch.WriteOne({CasesValue(strategy, services)}, value, ref writer);");
        if (tested)
            w.Line("#endif");
        w.Close();
    }

    private static string CasesValue(WriteStrategy strategy, string services) => strategy == WriteStrategy.Mapped
        ? $"new {services}NinoDispatch.Mapped<__WriteCases>(__WriteTypes.Map)"
        : "default(__WriteCases)";

    private static string IsDeep(string writer, int depth, string services) =>
        $"{services}NinoObject.IsDeep(ref {writer}, {Number(depth)})";

    /// <summary>
    /// <c>__WriteCases</c>: the base's value as an element of the shared loop, told apart by type tests
    /// (<c>INinoWriteCases</c>) or by the number its table found (<c>INinoMappedCases</c>). Each case returns the
    /// position behind the value. A body that hands back the bytes it wrote shares one read of the cursor before all
    /// cases and one step past it behind them: with both inlined per case, 44 cases passed the JIT's inlining budget
    /// and took 1.7 times as long.
    /// </summary>
    /// <remarks>
    /// Type tests stand in a row with the bodies behind them, and each test sets the id its body writes. A body right
    /// behind its test costs every failed test a taken branch where the loop's profile saw other element types (a
    /// process that writes several hierarchies: 24 subtypes took 3 times as long), and so does a bare <c>goto</c> where
    /// there is no profile: the JIT then places a test's jump target, not its other way, behind it.
    /// </remarks>
    private static void EmitWriteCases(CodeWriter w, string t, DispatchEntry[] cases, string services,
        WriteStrategy strategy)
    {
        bool tested = strategy != WriteStrategy.Mapped;
        bool mapped = strategy != WriteStrategy.Direct;
        w.Line();
        if (tested)
            w.Line("#if !ENABLE_IL2CPP");
        w.Open("private readonly struct __WriteCases : " + (tested ? $"{services}INinoWriteCases" : "") +
               (tested && mapped ? ", " : "") + (mapped ? $"{services}INinoMappedCases" : ""));
        EmitWriteSpace(w, cases, services);
        if (tested)
            w.Line($"public bool IsSmall => {(IsSmall(cases) ? "true" : "false")};");
        string parameters = $"object value, ref {services}NinoWriteCursor cursor, int at, ref {Core}Writer writer";
        const string arguments = "value, ref cursor, at, ref writer";
        string other = $"{services}NinoDispatch.WriteOther<{t}>({arguments})";
        bool passes = cases.Any(static s => s.Called || s.WindowWrite);
        if (tested)
        {
            OpenCases($"public int Write({parameters})");
            w.Line("int id;");
            for (int i = 0; i < cases.Length; i++)
                w.Line($"if (value.GetType() == typeof({cases[i].TypeName})) {{ id = {Number(cases[i].TypeId)}; goto __Case{Number(i)}; }}");
            w.Line($"return {other};");
            for (int i = 0; i < cases.Length; i++)
            {
                w.Line($"__Case{Number(i)}:");
                w.IndentedLine(WriteCase(cases[i], "id", services));
            }
            CloseCases();
            w.Line();
            w.Line(GeneratedCode.Inline);
            w.Line($"public int WriteOther({parameters}) => {other};");
        }

        string writeBody = $"public int WriteBody(int body, {parameters})";
        if (tested && mapped)
        {
            w.Line();
            w.Line(GeneratedCode.Inline);
            w.Line($"{writeBody} => Write({arguments});");
        }
        else if (mapped)
        {
            OpenCases(writeBody);
            w.Open("switch (body)");
            for (int i = 0; i < cases.Length; i++)
            {
                w.Line($"case {Number(i + 1)}:");
                w.IndentedLine(WriteCase(cases[i], Number(cases[i].TypeId), services));
            }
            w.Line("default:");
            w.IndentedLine($"return {other};");
            w.Close();
            CloseCases();
        }

        foreach (var entry in cases.Where(static s => s.Called && s.WindowWrite))
        {
            w.Line();
            w.Line(GeneratedCode.NoInline);
            w.Line($"private static int {entry.CalledWriteName}(object value, int id, ref byte destination, int available, ref {Core}Writer writer) =>");
            w.IndentedLine($"{entry.FormatterName}.__WriteWindow(value, id, ref destination, available, ref writer);");
        }
        w.Close();
        if (tested)
            w.Line("#endif");

        void OpenCases(string signature)
        {
            w.Line();
            w.Line(GeneratedCode.Inline);
            w.Open(signature);
            if (!passes)
                return;
            w.Line("ref byte destination = ref cursor.At(at);");
            w.Line("int available = cursor.Available - at;");
            w.Line("int written;");
        }

        void CloseCases()
        {
            if (passes)
            {
                w.Line("__Passed:");
                w.IndentedLine("return cursor.Pass(written, at, ref writer);");
            }
            w.Close();
        }
    }

    /// <summary>
    /// Whether the loop over a base's values in a row is part of the collection's write (<c>INinoWriteCases.IsSmall</c>):
    /// up to eight types with raw bodies among them, a few instructions each, and none written item by item. Behind a
    /// call, 80 lists of one or two of four raw types took 1.10 to 1.21 times as long on x64 (<c>LockstepFrames</c>), and
    /// 64 lists of up to five with a list in one of the types 1.03 to 1.06 (<c>StateSnapshot</c>). More cases, or
    /// bodies of a chain, take the registers of the method around the loop (20 subtypes: 25 to 116 stack accesses,
    /// #477).
    /// </summary>
    private static bool IsSmall(DispatchEntry[] cases) =>
        cases.Length <= MaxCasesInRow && cases.Any(static s => s.SizedBody) &&
        cases.All(static s => s.WriteChain.Length == 0 && !s.WindowWrite);

    private const int MaxCasesInRow = 8;

    // The room the longest case takes, in a field: in the loop the sums of all cases came first in what the JIT
    // inlines.
    private static void EmitWriteSpace(CodeWriter w, DispatchEntry[] cases, string services)
    {
        var spaces = cases.Where(static s => s.WriteChain.Length != 0 || s.SizedBody)
            .Select(static s => s.WriteChain.Length != 0
                ? $"{s.FormatterName}.{s.WriteChain}.CaseSpace"
                : $"sizeof(int) + default({s.FormatterName}).BodySize")
            .Distinct().ToArray();
        string space = "sizeof(int)";
        if (spaces.Length != 0)
        {
            space = "__space";
            w.Line($"private static readonly int __space = {services}NinoDispatch.MaxSpace({string.Join(", ", spaces)});");
            w.Line();
        }
        w.Line($"public int WriteSpace {{ {GeneratedCode.Inline} get => {space}; }}");
    }

    /// <summary>
    /// The write of <paramref name="s"/>, id and body, as the statements of its case: at the cursor (its flat chain, or
    /// a body of a fixed size), into the bytes behind it (<c>written</c>: a call, or a body with a raw sequence), or
    /// through its formatter. A closed generic's chain takes the type arguments it can.
    /// </summary>
    private static string WriteCase(DispatchEntry s, string id, string services)
    {
        string types = $"<{s.TypeName}, {s.FormatterName}>";
        string into = $"(value, {id}, ref destination, available, ref writer); goto __Passed;";
        string formatter = $"return {services}NinoDispatch.WriteBody{types}(value, {id}, ref cursor, at, ref writer);";
        if (s.WriteChain.Length != 0)
        {
            string chain = $"{s.FormatterName}.{s.WriteChain}.";
            return (s.ClosedGeneric ? $"if (!default({s.FormatterName}).HasFlat) {formatter} " : "") +
                   (s.Called ? $"written = {chain}CallCase{into}"
                       : $"return {chain}WriteCase(value, {id}, ref cursor, at, ref writer);");
        }
        if (s.WindowWrite)
            return $"written = {(s.Called ? s.CalledWriteName : s.FormatterName + ".__WriteWindow")}{into}";
        return s.SizedBody ? $"return {services}NinoDispatch.WriteRaw{types}(value, {id}, ref cursor, at);" : formatter;
    }

    private static void EmitWriteMap(CodeWriter w, DispatchEntry[] cases, string services)
    {
        // Favor the copy loop when most cases have a plan. For the other mixed bases the dense loop
        // uses ordinals, with copy plans still available for a run of fixed values.
        int copies = cases.Count(static entry => entry.CopyPlan);
        bool preferOrdinals = cases.Length - copies >= 2 && copies < cases.Length - copies;
        w.Line();
        w.Open("private static class __WriteTypes");
        w.Line($"internal static readonly {services}NinoDispatch.WriteMap Map = new {services}NinoDispatch.WriteMap(");
        w.Open("new (global::System.Type, int, int)[]");
        for (int i = 0; i < cases.Length; i++)
        {
            var entry = cases[i];
            string body = Number(i + 1);
            if (entry.CopyPlan)
                body = $"{entry.FormatterName}.__DispatchCopyPlan({body})";
            w.Line($"(typeof({entry.TypeName}), {body}, {Number(entry.TypeId)}),");
        }
        w.Close(preferOrdinals ? ", preferOrdinals: true);" : ");");
        w.Close();
    }

    /// <summary>
    /// <c>WriteRun</c> (<c>HasRunLoop</c>): the values of a run of any collection's storage (<c>NinoRun</c>) through
    /// Nino.Core's write loop, with the cases inline and the cursor in registers. What is once a run is here: the depth
    /// its values open, lookahead, a flat root's kernels. Written one value at a time through <c>Serialize</c>, each
    /// value took a call into the dispatch with the writer in memory: LuminPack's List&lt;IFoo&gt; of 1,000 values of
    /// 20 subtypes took 5.0 us that way and 3.85 in this form (LuminPack 4.4; local x64, #305), and a loop in Nino.Core
    /// that called a generated step per value 1.4 to 1.8 times as long as this one (#355's probe, run 44379569172).
    /// <c>WriteRow</c>: an array's or a list's values; a base of few types builds no <c>NinoRun</c> for them, whose
    /// five fields the JIT does not take apart.
    /// </summary>
    private static void EmitWriteRun(CodeWriter w, DispatchEntry root, string services, WriteStrategy strategy, int depth,
        bool prefetch)
    {
        string types = $"<{root.TypeName}, {root.Self}>";
        string run = $"{services}NinoRun";
        string loops = $"{Core}INinoFormatter";
        bool flat = root is { FlatRuns: true, IsTarget: true };
        w.Line();
        w.Line($"bool {loops}.HasRunLoop => true;");
        w.Line($"bool {loops}.HasKeyedRunLoop => true;");
        w.Line();
        w.Line("#if ENABLE_IL2CPP");
        w.Line(GeneratedCode.NoInline);
        w.Line("#else");
        w.Line(GeneratedCode.Inline);
        w.Line("#endif");
        w.Open($"void {loops}.WriteRun(in {run} run, ref {Core}Writer target)");
        EmitDeepRun(w, $"{run}.WriteEach{types}(run, ref target);", "target", depth, services);
        if (flat)
        {
            w.Open("if (__Flat.TakesRun(in run))");
            w.Line($"{FlatEmitter.FlatRunWrite}(in run, ref target);");
            w.Line("return;");
            w.Close();
        }
        w.Line("#if ENABLE_IL2CPP");
        w.Line($"{run}.WriteEach{types}(run, ref target);");
        w.Line("#else");
        if (prefetch)
        {
            w.Line($"if ({services}NinoPrefetched.TryWrite{types}(run, ref target))");
            w.IndentedLine("return;");
        }
        EmitRunWrite(w, services, strategy);
        w.Line("#endif");
        w.Close();
        w.Line();
        w.Line("#if NET8_0_OR_GREATER && !ENABLE_IL2CPP");
        w.Line($"bool {loops}.HasNodeWrite => true;");
        w.Line();
        w.Line(GeneratedCode.Inline);
        w.Line($"int {loops}.WriteNodes<__Walk>(__Walk walk, int count, int key, ref {Core}Writer writer) =>");
        w.IndentedLine($"{services}NinoDispatch.WriteNodes({CasesValue(strategy, services)}, walk, count, key, {Number(depth)}, ref writer);");
        w.Line("#endif");
        w.Line();
        if (flat || strategy != WriteStrategy.Direct)
        {
            w.Line(RowAsRun(root, services));
            return;
        }

        w.Line("#if NET8_0_OR_GREATER && !ENABLE_IL2CPP");
        w.Line(GeneratedCode.Inline);
        w.Open(WriteRow);
        EmitDeepRun(w, $"{run}.WriteDeepRow{types}(ref first, count, counted, ref writer);", "writer", depth, services);
        if (prefetch)
        {
            w.Line($"if ({services}NinoPrefetched.TryWriteRow{types}(ref first, count, counted, ref writer))");
            w.IndentedLine("return;");
        }
        w.Line($"{services}NinoDispatch.WriteRow({CasesValue(strategy, services)}, ref first, count, counted, global::System.IntPtr.Size, ref writer);");
        w.Close();
        w.Line("#else");
        w.Line(RowAsRun(root, services));
        w.Line("#endif");
    }

    private const string WriteRow =
        $"void {Core}INinoFormatter.WriteRow(ref byte first, int count, bool counted, ref {Core}Writer writer)";

    /// <summary>The <c>WriteRow</c> of a root without a loop of its own for a row.</summary>
    private static string RowAsRun(DispatchEntry root, string services) =>
        $"{WriteRow} => {services}NinoRun.WriteRow<{root.Self}>(ref first, count, counted, global::System.IntPtr.Size, ref writer);";

    /// <summary>The run hooks of a flat root none of whose subtypes are here.</summary>
    private static void EmitFlatRuns(CodeWriter w, string services)
    {
        EmitFlatWriteRun(w, services);
        w.Line($"void {Core}INinoFormatter.ReadRun(in {services}NinoRun run, ref {Core}Reader reader) => {FlatEmitter.FlatRunRead}(in run, ref reader);");
    }

    private static void EmitFlatWriteRun(CodeWriter w, string services)
    {
        w.Line($"void {Core}INinoFormatter.WriteRun(in {services}NinoRun run, ref {Core}Writer target) => {FlatEmitter.FlatRunWrite}(in run, ref target);");
        w.Line($"{WriteRow} => {FlatEmitter.FlatRowWrite}(ref first, count, counted, ref writer);");
    }

    private static void EmitDeepRun(CodeWriter w, string each, string writer, int depth, string services)
    {
        w.Open($"if ({IsDeep(writer, depth, services)})");
        w.Line(each);
        w.Line("return;");
        w.Close();
    }

    private static void EmitRunWrite(CodeWriter w, string services, WriteStrategy strategy)
    {
        string tested = $"{services}NinoDispatch.WriteRun(default(__WriteCases), run, ref target);";
        string mapped = $"{services}NinoDispatch.WriteRun<__WriteCases>(__WriteTypes.Map, run, ref target);";
        if (strategy != WriteStrategy.DirectForShortRuns)
        {
            w.Line(strategy == WriteStrategy.Mapped ? mapped : tested);
            return;
        }

        w.Line($"if (run.Count < {MinPackedWordRun})");
        w.IndentedLine(tested);
        w.Line("else");
        w.IndentedLine(mapped);
    }

    /// <summary>
    /// <c>__WriteRun</c>: the run of a closed instance of a generic base, whose formatter checked the depth and
    /// selected the instance (<see cref="EmitClosedWriteRun"/>).
    /// </summary>
    private static void EmitClosedRunLoop(CodeWriter w, string services, WriteStrategy strategy)
    {
        w.Line();
        w.Line("#if !ENABLE_IL2CPP");
        w.Line(GeneratedCode.Inline);
        w.Open($"internal static void __WriteRun(in {services}NinoRun run, ref {Core}Writer target)");
        EmitRunWrite(w, services, strategy);
        w.Close();
        w.Line("#endif");
    }

    /// <summary>
    /// Selects the closed dispatch once for a write run, as <see cref="EmitClosedReadRun"/>. Its loop pays only while
    /// the cursor stays in registers across the bodies (<see cref="CallBodies"/>): one that handed it to the writer
    /// around each nested body regressed on the EPYC runners in #346.
    /// </summary>
    private static void EmitClosedWriteRun(CodeWriter w, DispatchEntry root,
        List<(string Type, int Index, int Depth)> closed, string services)
    {
        string t = root.TypeName;
        string loops = $"{Core}INinoFormatter";
        string isClosed = IsClosedInstance(t, closed);
        w.Line("#if !ENABLE_IL2CPP");
        w.Line($"bool {loops}.HasRunLoop => {isClosed}{(root.FlatRuns ? " || HasFlat" : "")};");
        w.Line($"bool {loops}.HasKeyedRunLoop => {isClosed};");
        w.Line();
        w.Line(GeneratedCode.Inline);
        w.Open($"void {loops}.WriteRun(in {services}NinoRun run, ref {Core}Writer target)");
        if (root.FlatRuns)
        {
            w.Open($"if (!({isClosed}))");
            w.Line($"{FlatEmitter.FlatRunWrite}(in run, ref target);");
            w.Line("return;");
            w.Close();
        }
        EmitDeepRun(w, $"{services}NinoRun.WriteEach<{t}, {root.Self}>(in run, ref target);", "target",
            closed.Max(static c => c.Depth), services);
        EmitClosedCall(w, t, closed, "__WriteRun(in run, ref target)");
        w.Close();
        w.Line(RowAsRun(root, services));
        if (root.FlatRuns)
        {
            w.Line("#else");
            EmitFlatWriteRun(w, services);
        }
        w.Line("#endif");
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
}
