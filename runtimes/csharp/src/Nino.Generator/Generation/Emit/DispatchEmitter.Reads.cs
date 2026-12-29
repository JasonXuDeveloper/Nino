using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using static Nino.Generator.Generation.TypeNames;

namespace Nino.Generator.Generation.Emit;

// The read half: the switch on a type id for one value (__ReadSubtype) and the cases of a run (__ReadCases).
internal static partial class DispatchEmitter
{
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
        w.Open("switch (id)");
        for (int i = 0; i < subtypes.Count; i++)
        {
            w.Line($"case {Number(subtypes[i].TypeId)}: // {Display(subtypes[i].TypeName)}");
            w.IndentedLine($"__ReadExact{i}(ref reader, ref value, prefixChecked);");
            w.IndentedLine("return;");
        }
        w.Close();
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

    private static int MaxDispatchPrefix(IEnumerable<DispatchEntry> cases)
    {
        int max = 0;
        foreach (var subtype in cases)
            max = Math.Max(max, subtype.DispatchPrefixSize);
        return max;
    }

    // As NinoDispatch.ReadMap: with fewer proved layouts it stays disabled.
    private const int MinMappedReads = 8;

    private static void EmitReadRun(CodeWriter w, string t, string services, DispatchEntry[] cases)
    {
        var mapped = cases.Where(static c => c.CopyRead).ToArray();
        var blocks = cases.Where(static c => c.CursorRead is { Block: true })
            .Select(static c => c.FormatterName + ".__Check.Read").ToArray();
        string scattered = blocks.Length == 0 ? "__ReadCases" : "__ScatteredCases";
        string depth = cases.Max(static c => c.RunDepth).ToString(CultureInfo.InvariantCulture);
        w.Line();
        // The loop is a method of Core's: here is only its choice, for a short run no more than a call of its own
        // takes.
        w.Line(mapped.Length >= MinMappedReads ? GeneratedCode.NoInline : GeneratedCode.Inline);
        w.Open($"internal static void __ReadRun(in {services}NinoRun run, ref {Core}Reader reader)");
        if (mapped.Length >= MinMappedReads)
        {
            w.Line($"if ({services}NinoDispatch.TryReadMappedRun<{t}, {scattered}>(__ReadTypes.Map, in run, ref reader, {depth}))");
            w.IndentedLine("return;");
        }

        string read = $"{services}NinoDispatch.ReadRun<{t}, ";
        if (blocks.Length == 0)
            w.Line($"{read}__ReadCases>(in run, ref reader, {depth});");
        else
        {
            // One check of the layouts for the run: a static read per element is a helper call where the check is not a
            // constant.
            w.Line($"if ({string.Join(" && ", blocks)})");
            w.IndentedLine($"{read}__ReadCases>(in run, ref reader, {depth});");
            w.Line("else");
            w.IndentedLine($"{read}__ScatteredCases>(in run, ref reader, {depth});");
        }
        w.Close();
        if (blocks.Length != 0)
            EmitScatteredCases(w, t, services, cases);
        if (mapped.Length < MinMappedReads)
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

    // The least bytes an item of a known type takes: what the run checks once for every item.
    private static int SmallestItem(DispatchEntry[] cases) =>
        sizeof(int) + cases.Min(static c => c.CursorRead?.Bytes ?? 0);

    // The cases of a run in which some layout is not contiguous: every body field by field.
    private static void EmitScatteredCases(CodeWriter w, string t, string services, DispatchEntry[] cases)
    {
        w.Line();
        w.Open($"private readonly struct __ScatteredCases : {services}INinoReadCases");
        EmitReadCasesHead(w, t, services, cases);
        w.Line(GeneratedCode.Inline);
        w.Line($"public ref byte ReadItem({ReadItemParameters}) => ref __ReadCases.ReadItem(ref item, available, ref slot, ref reader, contiguous: false);");
        w.Close();
    }

    private const string ReadItemParameters = $"ref byte item, int available, ref object slot, ref {Core}Reader reader";

    private static void EmitReadCasesHead(CodeWriter w, string t, string services, DispatchEntry[] cases)
    {
        w.Line($"public int SmallestItem {{ {GeneratedCode.Inline} get => {SmallestItem(cases).ToString(CultureInfo.InvariantCulture)}; }}");
        w.Line();
        w.Line(GeneratedCode.Inline);
        w.Line($"public ref byte ReadOther(int available, ref object slot, ref {Core}Reader reader) => ref {services}NinoDispatch.ReadOther<{t}>(available, ref slot, ref reader);");
        w.Line();
    }

    // INinoReadCases.ReadItem. A body of fixed size is read here, at the cursor: the case makes or checks the object,
    // fills it and steps over the item. Any other body is a call that returns the next item. An item no case can read
    // leaves the switch.
    private static void EmitReadCases(CodeWriter w, string t, DispatchEntry[] subtypes, string services)
    {
        w.Line();
        w.Open($"private readonly struct __ReadCases : {services}INinoReadCases");
        EmitReadCasesHead(w, t, services, subtypes);
        w.Line(GeneratedCode.Inline);
        if (subtypes.Any(static c => c.CursorRead is { Block: true }))
        {
            w.Line($"public ref byte ReadItem({ReadItemParameters}) => ref ReadItem(ref item, available, ref slot, ref reader, contiguous: true);");
            w.Line();
            w.Line(GeneratedCode.Inline);
            w.Open($"internal static ref byte ReadItem({ReadItemParameters}, bool contiguous)");
        }
        else
            w.Open($"public ref byte ReadItem({ReadItemParameters})");

        int smallest = SmallestItem(subtypes);
        w.Line("var existing = slot;");
        w.Open($"switch ({services}NinoUnsafe.Read<int>(ref item))");
        foreach (var subtype in subtypes)
        {
            string name = subtype.TypeName;
            string exact = subtype.Sealed ? $"existing is {name}" : $"existing.GetType() == typeof({name})";
            w.Line($"case {subtype.TypeId.ToString(CultureInfo.InvariantCulture)}: // {Display(name)}");
            using var indent = w.Indent();
            if (subtype.CursorRead is not { } read)
            {
                w.Line($"if (existing == null || {exact}) return ref {ReadRunItem(subtype, services)};");
                w.Line("break;");
                continue;
            }

            string size = read.IsConstant
                ? (sizeof(int) + read.Bytes).ToString(CultureInfo.InvariantCulture)
                : subtype.FormatterName + ".__ItemSize";
            if (!read.IsConstant || sizeof(int) + read.Bytes != smallest)
                w.Line($"if (available < {size}) break;");
            string fill = $"{subtype.FormatterName}.__ReadItem(ref item, global::System.Runtime.CompilerServices.Unsafe.As<{name}>(existing), " +
                          $"{(read.Block ? "contiguous" : "false")});";
            // A new object is stored full: it is then not needed after the store's call of the write barrier.
            w.Line($"if (existing == null) {{ existing = {subtype.FormatterName}.__New(); {fill} slot = existing; }}");
            w.Line($"else if ({exact}) {fill}");
            w.Line("else break;");
            w.Line($"return ref {services}NinoUnsafe.Add(ref item, {size});");
        }
        w.Line("case 0: // null");
        w.IndentedLine($"if (existing != null) break;");
        w.IndentedLine($"return ref {services}NinoUnsafe.Add(ref item, {sizeof(int)});");
        w.Close();
        w.Line("return ref new __ReadCases().ReadOther(available, ref slot, ref reader);");
        w.Close();
        w.Close();
    }

    // The read of an item whose body has no fixed size: its flat chain at the cursor, or its formatter through the
    // reader.
    private static string ReadRunItem(DispatchEntry subtype, string services)
    {
        const string arguments = "ref item, available, ref slot, ref reader";
        if (subtype.ChainRead)
            return $"{subtype.FormatterName}.{FlatEmitter.RunItemRead}({arguments})";
        bool bounded = subtype.BoundedRead >= 0;
        string formatter = bounded ? $"{subtype.FormatterName}.{ShallowTwinName}" : subtype.FormatterName;
        return $"{services}NinoObject.ReadRunItem<{subtype.TypeName}, {formatter}>({arguments}, bounded: {(bounded ? "true" : "false")})";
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

    /// <summary>
    /// Selects the closed dispatch once for a read run. Instances with no local cases use the ordinary formatter loop.
    /// </summary>
    private static void EmitClosedReadRun(CodeWriter w, DispatchEntry root,
        List<(string Type, int Index, int Depth)> closed, string services)
    {
        string t = root.TypeName;
        string loops = $"{Core}INinoFormatter";
        string isClosed = IsClosedInstance(t, closed);
        w.Line();
        w.Line($"bool {loops}.HasReadRun => {isClosed}{(root.FlatRuns ? " || HasFlat" : "")};");
        w.Line();
        w.Open($"void {loops}.ReadRun(in {services}NinoRun run, ref {Core}Reader reader)");
        if (root.FlatRuns)
        {
            w.Open($"if (HasFlat && (run.ReadsFlat || !({isClosed})))");
            w.Line($"{FlatEmitter.FlatRunRead}(in run, ref reader);");
            w.Line("return;");
            w.Close();
        }
        EmitClosedCall(w, t, closed, "__ReadRun(run, ref reader)");
        w.Close();
    }
}
