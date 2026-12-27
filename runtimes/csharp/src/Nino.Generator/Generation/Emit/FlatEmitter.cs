using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Nino.Generator.Common;
using static Nino.Generator.Generation.TypeNames;

namespace Nino.Generator.Generation.Emit;

/// <summary>
/// The members of a formatter whose body is flat (<see cref="TypeModel.Flat"/>, #355). A member accessor struct per
/// item (one line each), a layout struct,
/// the chain of items as the base class of <c>__Flat</c> (and of <c>__Fields</c>, one item per member, the fallback),
/// the startup check that picks one of them once per call (<c>__Check</c>), the run hooks and the single writes.
/// </summary>
internal static class FlatEmitter
{
    private const string Services = CoreCompilerServices;

    /// <summary>Everything but the twins' hooks (<see cref="EmitHooks"/>), in the formatter.</summary>
    public static void Emit(CodeWriter w, TypeModel m, FormatterNames names)
    {
        var flat = m.Flat!;
        string t = m.TypeName;
        w.Line("// The body is flat (raw members, bools, raw T?s, strings and flat bodies): Nino.Core's flat kernels write");
        w.Line("// and read it through the accessor of each item (a field, a constant offset; or a property), the layout and");
        w.Line("// the chain of items below.");
        foreach (var item in flat.Items)
        {
            if (item.Kind == FlatItemKind.Block && item.Count > 1)
            {
                var first = m.FlatMembers[item.Member];
                Accessor(w, m, names, first, BlockName(m, item), BlockOffset(m, item, item.Count));
            }

            if (item.Kind == FlatItemKind.Block)
                BlockCheck(w, m, names, item);

            for (int i = item.Member; i < item.Member + item.Count; i++)
            {
                var member = m.FlatMembers[i];
                string? key = m.Keyed ? member.Key.ToString(CultureInfo.InvariantCulture) : null;
                if (item.Property)
                    PropertyAccessor(w, m, names, item, member, item.Kind == FlatItemKind.Slot ? SlotSize(member) : "0", key);
                else
                    Accessor(w, m, names, member, MemberName(member),
                        item.Kind == FlatItemKind.Slot ? SlotSize(member) : member.Raw?.Expression ?? "0", key);
            }
        }

        w.Line();
        if (flat.ValueType)
        {
            // A struct: each element of a run in place, through one item per member.
            ChainClass(w, m, names, "__Flat", $"{Services}NinoFlatValues<{Chain(m, fields: true)}>", "Item");
            w.Line();
            EmitHooks(w, m, names, m.Self);
            return;
        }

        w.Open($"internal readonly struct __Layout : {Services}INinoFlatLayout");
        w.Line($"{names.Inline} public object Create() => {BodyEmitter.Create(m, compactSyntax: false)};");
        w.Line(m.Kind == FormatterKind.SealedClass
            ? $"{names.Inline} public bool IsExact(object value) => true;"
            : $"{names.Inline} public bool IsExact(object value) => value.GetType() == typeof({t});");
        w.Line($"public int TypeId => {FormatterEmitter.TypeIdValue(m)};"); // a generic class's from its formatter
        if (flat.HasGenericRawRunBody)
            w.Line($"public bool HasFixedRunBody => default({m.Self}).HasFlat;");
        else if (flat.NestOnly)
            w.Line("public bool HasFixedRunBody => true;");
        w.Close();
        w.Line();
        string element = m.Kind == FormatterKind.SealedClass ? "Sealed" : "Typed";
        ChainClass(w, m, names, "__Flat", $"{Services}NinoFlat<__Layout, {Chain(m, fields: false)}>", element);
        if (flat.Checks)
        {
            ChainClass(w, m, names, "__Fields", $"{Services}NinoFlat<__Layout, {Chain(m, fields: true)}>", element);
            w.Line();
            EmitCheck(w, m, flat.Items.Where(static i => i.Kind == FlatItemKind.Block).ToArray(),
                flat.Items.Where(static i => i.NestedChecks).Select(static i => i.Nested + ".__Check").Distinct().ToArray());
        }

        if (flat.GenericBlock)
        {
            var block = RawBodyBlock(m);
            w.Line();
            Accessor(w, m, names, m.Members[0], GenericBlockAccessor, BlockOffset(m, block, block.Count));
            BlockCheck(w, m, names, block, GenericBlockBools);
            string check = HasBlockBools(m, block) ? GenericBlockBools : Services + "NinoUnchecked";
            ChainClass(w, m, names, "__Block",
                $"{Services}NinoFlat<__Layout, {Services}NinoBlockAt<{GenericBlockAccessor}, {check}>.Ordered>", element);
            EmitCheck(w, m, new[] { block }, System.Array.Empty<string>(), genericBlock: true);
        }

        // A raw body (#452) writes and reads one value itself, through the same blocks.
        if (!m.HasFlatHooks)
            return;
        w.Line();
        EmitHooks(w, m, names, m.Self);
        if (m.IsDispatchTarget && m.FlatDispatchWrite || m.ClosedDispatchChain)
        {
            w.Line();
            EmitDispatchWrite(w, m, names);
        }
        if (ReadsRunItem(m) || m.ClosedDispatchChain)
        {
            w.Line();
            EmitRunItemRead(w, m, names);
        }

        if (!flat.WriteSingle)
            return;
        w.Line();
        EmitBodies(w, m, names);
    }

    /// <summary>
    /// One body in a polymorphic base's run, in the run cursor's window, its type id in the same reservation. The chain
    /// of fields, as every single write (<see cref="EmitBodies"/>). A body that nests classes says how many bodies it
    /// opens and names its formatter, which writes a value past the inline depth or one the chain leaves. A generic
    /// class's, in a closed base's run, takes the chain where its type arguments allow it.
    /// </summary>
    private static void EmitDispatchWrite(CodeWriter w, TypeModel m, FormatterNames names)
    {
        string depth = m.Flat!.RunDepth.ToString(CultureInfo.InvariantCulture);
        string call = m.Flat.Depth == 0
            ? "WriteDispatchBody(value, id"
            : $"WriteNestedDispatchBody<{m.TypeName}, {m.Self}>(value, id, {depth}";
        string into = "ref destination, available, ref writer)";
        w.Line(names.Inline);
        w.Line($"internal static int __WriteDispatchBody(object value, int id, ref byte destination, int available, ref {Core}Writer writer) =>" +
               (m.IsGeneric ? "" : $" {Body(m)}.{call}, {into};"));
        if (m.IsGeneric)
            w.IndentedLine($"default({m.Self}).HasFlat ? {Body(m)}.{call}, {into} : {Services}NinoWriteCursor.Body<{m.TypeName}, {m.Self}>(value, id, {into};");
    }

    /// <summary>
    /// One body in a polymorphic base's run, read at the run's cursor. Out of line: the chain's code for this class
    /// alone, called once an item. A generic class of raw members alone, a few loads and stores, stays in the loop, as
    /// a closed one of fixed size does.
    /// </summary>
    private static void EmitRunItemRead(CodeWriter w, TypeModel m, FormatterNames names)
    {
        string signature = $"internal static ref byte {RunItemRead}(ref byte item, int available, ref object slot, ref {Core}Reader reader)";
        string read = $"ref {Body(m)}.ReadDispatchBody<{m.TypeName}, {m.Self}>(ref item, available, ref slot, ref reader);";
        w.Line(m.Flat!.HasGenericRawRunBody ? names.Inline : names.NoInline);
        if (!m.IsGeneric)
        {
            w.Line($"{signature} => {read}");
            return;
        }

        w.Open(signature);
        w.Line($"if (default({m.Self}).HasFlat)");
        w.IndentedLine($"return {read}");
        w.Line($"return ref {Services}NinoObject.ReadRunItem<{m.TypeName}, {m.Self}>(ref item, available, ref slot, ref reader, bounded: false);");
        w.Close();
    }

    /// <summary>The method that reads one item of a polymorphic base's run through the flat chain, at the run's
    /// cursor.</summary>
    public const string RunItemRead = "__ReadRunItem";

    /// <summary>Whether a polymorphic base's runs read the body through its flat chain. A framed body reads through the
    /// reader, which keeps its region.</summary>
    public static bool ReadsRunItem(TypeModel m) => m.IsDispatchTarget && !m.IsGeneric && m.Format == NinoFormat.Positional &&
        m.FlatDispatchWrite;

    /// <summary>Emits the same block and proof for raw bodies that cannot be nested in a flat chain.</summary>
    public static void EmitStandaloneRawBlock(CodeWriter w, TypeModel m, FormatterNames names)
    {
        var item = RawBodyBlock(m);
        w.Line();
        Accessor(w, m, names, m.Members[0], BlockName(m, item), BlockOffset(m, item, item.Count));
        BlockCheck(w, m, names, item);
        EmitCheck(w, m, new[] { item }, System.Array.Empty<string>());
        if (FormatterEmitter.HasRawRun(m))
        {
            w.Line();
            w.Open($"internal readonly struct __Layout : {Services}INinoFlatLayout");
            w.Line($"{names.Inline} public object Create() => default({m.Self}).Create();");
            w.Line($"{names.Inline} public bool IsExact(object value) => true;");
            w.Line($"public int TypeId => {FormatterEmitter.TypeIdValue(m)};");
            w.Close();
        }
    }

    public static string RawBlockType(TypeModel m, string owner = "") => BlockType(m, RawBodyBlock(m), owner);

    private static FlatItem RawBodyBlock(TypeModel m) => new(FlatItemKind.Block, 0, m.Members.Length);

    /// <summary>
    /// The parts of a body of raw fields in wire order: the blocks of fields that adjoin in the object and the fields
    /// beside them, or one block of the whole body for a type without a chain.
    /// </summary>
    public static EquatableArray<FlatItem> RawParts(TypeModel m) =>
        m.Flat?.Items ?? EquatableArray<FlatItem>.Single(RawBodyBlock(m));

    /// <summary>Builds a copy plan only if the whole body, including any inherited fields, is contiguous.</summary>
    public static void EmitDispatchCopyPlan(CodeWriter w, TypeModel m)
    {
        var block = RawBodyBlock(m);
        string first = MemberCode.Ref(m, m.Members[0], "value")!;
        w.Line();
        w.Open("internal static int __DispatchCopyPlan(int fallback)");
        w.Line("int plan = __DispatchCopy.Value;");
        w.Line("return plan != 0 ? plan : fallback;");
        w.Close();
        w.Open("private static class __DispatchCopy");
        w.Line("internal static readonly int Value = Prove();");
        w.Open("private static int Prove()");
        w.Line($"if (!{Services}NinoDispatch.WriteMap.UsesObjectHeader) return 0;");
        w.Line($"var value = {Services}NinoBlockCheck.Probe<{m.TypeName}>();");
        w.Line("if (value != null");
        EmitBlockProof(w, m, block);
        w.Line(")");
        w.IndentedLine($"return {Services}NinoDispatch.EncodeCopyPlan(value, in {first}, {BlockOffset(m, block, block.Count)});");
        w.Line("return 0;");
        w.Close();
        w.Close();
    }

    private const string GenericBlockAccessor = "__GenericBlock";
    private const string GenericBlockBools = "__GenericBlockBools";

    public static string BlockType(TypeModel m, FlatItem item, string owner = "") =>
        $"{Services}NinoBlockAt<{owner}{BlockName(m, item)}, {CheckName(m, item, owner)}>";

    /// <summary>
    /// A chain's class (<paramref name="name"/>, deriving <paramref name="type"/>) and, for a type other flat bodies can
    /// nest (not generic), its <c>Nested</c>: the body as one item (<paramref name="item"/>: NinoFlat's Sealed or Typed,
    /// NinoFlatValues' Item) under a name without type arguments. A node whose type arguments held the nested chain went
    /// past the JIT's context complexity (64 type arguments, counted through every level), which it reports as a
    /// recursive inline and leaves as a call per element (#451: FlatOuter's node after its nested FlatLeaf).
    /// </summary>
    private static void ChainClass(CodeWriter w, TypeModel m, FormatterNames names, string name, string type, string item)
    {
        if (m.Flat!.Generic)
        {
            w.Line($"internal sealed class {name} : {type} {{ }}");
            return;
        }

        w.Open($"internal sealed class {name} : {type}");
        w.Open($"internal readonly struct Nested : {Services}INinoItem");
        w.Line($"public bool Leaves {{ {names.Inline} get => default({item}).Leaves; }}");
        w.Line($"{names.Inline} public long MaxSize(ref byte item) => default({item}).MaxSize(ref item);");
        w.Line($"public int RequiredWriteSpace {{ {names.Inline} get => default({item}).RequiredWriteSpace; }}");
        w.Line($"{names.Inline} public int WriteAt(ref byte destination, int available, ref byte item) => " +
               $"default({item}).WriteAt(ref destination, available, ref item);");
        // Typed's own ReadAt is this same call, a level of inlining further down (the JIT has 20 for classes that nest).
        w.Line($"{names.Inline} public int ReadAt(ref byte source, int available, ref byte item, bool fresh) => " +
               (item == "Typed"
                   ? $"{Services}NinoReadCursor.ReadAt(default({item}), ref source, available, ref item, fresh);"
                   : $"default({item}).ReadAt(ref source, available, ref item, fresh);"));
        w.Close();
        w.Close();
    }

    /// <summary>
    /// The run hooks of <c>INinoFormatter</c> on the formatter or a twin (<paramref name="formatter"/>, which writes and
    /// reads an element the run leaves): the chain of blocks where the startup check holds, else the chain of fields.
    /// </summary>
    public static void EmitHooks(CodeWriter w, TypeModel m, FormatterNames names, string formatter)
    {
        var flat = m.Flat!;
        string t = m.TypeName;
        string kind = m.Kind == FormatterKind.SealedClass ? "Sealed" : "Typed";
        // A generic type's chain is exact where every type argument is a value type; shared over a class, each accessor
        // would be a call, and its runs go element by element.
        var eligibility = m.TypeParameters.Select(static p => $"typeof({p}).IsValueType")
            .Concat(flat.Items.Where(static i => i.Kind == FlatItemKind.GenericRaw)
                .Select(i => m.FlatMembers[i.Member])
                .Select(member => $"{Services}NinoRawFormatterItem<{member.TypeName}>.CanUse<{member.Formatter}>()")
                .Distinct());
        w.Line(m.IsGeneric
            ? $"public bool HasFlat => {string.Join(" && ", eligibility)};"
            : "public bool HasFlat => true;");
        w.Line($"bool {Core}INinoFormatter.HasStridedFlat => HasFlat;");
        // The class bodies an element opens, a literal: runs deeper than the inline depth allows go element by element.
        string depth = flat.RunDepth.ToString(CultureInfo.InvariantCulture);
        if (flat.ValueType)
        {
            if (flat.RunDepth == 0 && flat.StableGetters && flat.Format == NinoFormat.Positional)
                EmitCursorItem(w, names, "__Flat.Item", sealedItem: false);
            w.Line("#if NET8_0_OR_GREATER");
            w.Line($"bool {Core}INinoFormatter.HasDenseWriteRun => HasFlat && __Flat.WritesRows;");
            w.Line(names.Inline);
            w.Line($"void {Core}INinoFormatter.WriteDenseRun(ref byte first, int count, ref {Core}Writer writer) => __Flat.WriteRow<{t}>(ref first, count, ref writer);");
            w.Line("#endif");
            w.Line(names.Inline);
            w.Line($"public void WriteFlat(in {Services}NinoRun run, ref {Core}Writer writer) => __Flat.Write<{t}, {formatter}>(in run, ref writer, {depth});");
            w.Line(names.Inline);
            w.Line($"public void ReadFlat(in {Services}NinoRun run, ref {Core}Reader reader) => __Flat.Read<{t}, {formatter}>(in run, ref reader, {depth});");
            return;
        }

        if (HasSealedRunItem(m))
            EmitCursorItem(w, names, "__Flat.Sealed", sealedItem: true, flat.Checks ? "__Fields.Sealed" : null);

        if (m.Kind == FormatterKind.SealedClass)
        {
            // Values in a row, in the caller's loop or a call away. A twin's writer is new: no body is open there, and
            // no depth test takes its address.
            string row = formatter == m.Self ? depth : "0";
            w.Line("#if NET8_0_OR_GREATER");
            string rows = m.FixedRunBody ? "" : " && __Flat.WritesRows" + (flat.Checks ? " && __Fields.WritesRows" : "");
            w.Line($"bool {Core}INinoFormatter.HasDenseWriteRun => HasFlat{rows};");
            Hook(w, names, flat.Checks,
                $"void {Core}INinoFormatter.WriteDenseRun(ref byte first, int count, ref {Core}Writer writer)",
                "Write", $"WriteSealedRow<{t}, {formatter}>(ref first, count, ref writer, {row})", flat.GenericBlock);
            w.Line("#endif");
        }

        Hook(w, names, flat.Checks, $"public void WriteFlat(in {Services}NinoRun run, ref {Core}Writer writer)",
            "Write", $"Write{kind}<{t}, {formatter}>(in run, ref writer, {depth})", flat.GenericBlock);
        // Nullable scalars already have a generated reader that advances a single cursor in field order.
        // Keep the item chain for string and nested runs, where bypassing the formatter can save work.
        if (m.Kind == FormatterKind.SealedClass && !flat.Generic && flat.Format == NinoFormat.Positional &&
            flat.Items.Any(static item => item.Kind == FlatItemKind.Slot) &&
            flat.Items.All(static item => item.Kind is not (FlatItemKind.String or FlatItemKind.Utf8 or FlatItemKind.Nested)))
        {
            w.Line(names.Inline);
            w.Line($"public void ReadFlat(in {Services}NinoRun run, ref {Core}Reader reader) => __Flat.ReadSealedFormatted<{t}, {formatter}>(in run, ref reader);");
        }
        else
            Hook(w, names, flat.Checks, $"public void ReadFlat(in {Services}NinoRun run, ref {Core}Reader reader)",
                "Read", $"Read{kind}{(m.FixedRunBody ? "Row" : "")}<{t}, {formatter}>(in run, ref reader, {depth})", flat.GenericBlock);
    }

    private static bool HasSealedRunItem(TypeModel m) =>
        m.Kind == FormatterKind.SealedClass && !m.IsGeneric && !m.TrackReferences &&
        m.Flat is { RunDepth: 1, StableGetters: true, Format: NinoFormat.Positional };

    // fields: the chain for a layout the startup check did not confirm, which takes the same bytes.
    private static void EmitCursorItem(CodeWriter w, FormatterNames names, string body, bool sealedItem, string? fields = null)
    {
        string item = $"{Services}INinoItem";
        string capability = sealedItem ? "HasSealedRunItem" : "HasCursorItem";
        w.Line($"bool {Core}INinoFormatter.{capability} => HasFlat;");
        w.Line($"bool {item}.Leaves {{ {names.Inline} get => {(sealedItem ? "true" : "false")}; }}");
        w.Line($"int {item}.RequiredWriteSpace {{ {names.Inline} get => default({body}).RequiredWriteSpace; }}");
        w.Line($"{names.Inline} long {item}.MaxSize(ref byte item) => default({body}).MaxSize(ref item);");
        Forward("Write", "WriteAt(ref byte destination, int available, ref byte item)",
            "WriteAt(ref destination, available, ref item)");
        const string read = "ReadAt(ref byte source, int available, ref byte item, bool fresh)";
        if (sealedItem)
            Forward("Read", read, "ReadFreshAt(ref source, available, ref item, fresh)");
        else
            // The body, not the item around it: a level of inlining less (NinoReadCursor.ReadAt).
            w.Line($"{names.Inline} int {item}.{read} => " +
                   $"{Services}NinoReadCursor.ReadAt(__Flat.Body, ref source, available, ref item, fresh);");

        void Forward(string operation, string signature, string call)
        {
            string chain = fields == null
                ? $"default({body}).{call}"
                : $"__Check.{operation} ? default({body}).{call} : default({fields}).{call}";
            w.Line($"{names.Inline} int {item}.{signature} => {chain};");
        }
    }

    private static void Hook(CodeWriter w, FormatterNames names, bool checks, string signature, string operation,
        string call, bool genericBlock)
    {
        w.Line(names.Inline);
        if (!checks && !genericBlock)
        {
            w.Line($"{signature} => __Flat.{call};");
            return;
        }

        w.Open(signature);
        if (genericBlock)
        {
            w.Open($"if (__BlockCheck.{operation})");
            w.Line($"__Block.{call};");
            w.Line("return;");
            w.Close();
        }

        if (checks)
        {
            w.Line($"if (__Check.{operation})");
            w.IndentedLine($"__Flat.{call};");
            w.Line("else");
            w.IndentedLine($"__Fields.{call};");
        }
        else
            w.Line($"__Flat.{call};");
        w.Close();
    }

    /// <summary>
    /// <c>WriteBody</c> (and a positional base's <c>WriteMembers</c>): one body through the chain of fields, which needs no check
    /// (a block's copy pays off in runs, not in one body). A sealed class's writes are out of line on a local copy of
    /// the writer whatever their size: the chain inlined into its callers (a polymorphic base's dispatch, a union's
    /// cases) took their inlining budgets, which then left the accessors themselves as calls (PolymorphicTest's
    /// UnionArray, 1.08 times the base's time to write), and its own JIT budget inlines the whole chain. A positional
    /// single read stays in BodyEmitter: through the chain, a body in a dispatch kept more on the stack
    /// (ChatMessage's 14 stack accesses became 33) and UnionArray read in up to 1.16 times the base's time.
    /// </summary>
    private static void EmitBodies(CodeWriter w, TypeModel m, FormatterNames names)
    {
        string t = m.TypeName;
        string body = Body(m);
        // A sealed class's top-level writes have their own twin (__WriteTop), so its WriteBody serves the dispatch and
        // the members of other types: out of line. A class that is not sealed writes a top-level value through
        // WriteBody: out of line, one value took 1.3 times the base's time under NativeAOT; a small body stays inline.
        string write = m.InlineBody && m.Kind != FormatterKind.SealedClass ? "WriteInline" : "WriteBody";
        w.Line(names.Inline);
        w.Line($"{Signature.WriteBody(t)} => {body}.{write}(value, ref writer);");
        // A subtype supplies its own region, so a version-tolerant base's unframed WriteMembers stays in BodyEmitter.
        if (!m.Inheritance.EmitMembers || m.Format != NinoFormat.Positional)
            return;
        // A base's WriteMembers, inline in its subtypes' bodies.
        w.Line();
        w.Line(names.Inline);
        w.Line($"{Signature.WriteMembers(t)} => {body}.WriteInline(value, ref writer);");
    }

    /// <summary>
    /// <c>__Check</c>: whether each block lies in the object as on the wire (<c>Write</c>), and also nothing in them is
    /// checked on read (<c>Read</c>: Untrusted mode), measured once on an uninitialized instance, and the same of each
    /// nested body that has a check (its blocks in the chain of blocks); the hooks read it once per call, never per
    /// element. Internal: the bodies nesting this one read it.
    /// </summary>
    private static void EmitCheck(CodeWriter w, TypeModel m, FlatItem[] blocks, string[] inner, bool genericBlock = false)
    {
        w.Open($"internal static class {(genericBlock ? "__BlockCheck" : "__Check")}");
        // The block checks its bools in place. A checked struct needs the field path when its bytes require validation.
        var read = blocks.SelectMany(i => Enumerable.Range(i.Member, i.Count))
            .Select(i => m.FlatMembers[i])
            .Where(static member => !FlatRules.IsNativeWord(member) && member.Raw?.Read is null or RawRead.Checked)
            .Select(member =>
            {
                string copies = $"{Services}NinoBlockCheck.ReadsAsIs<{member.TypeName}>()";
                return member.Raw == null ? $"(typeof({member.TypeName}) == typeof(bool) || {copies})" : copies;
            }).Distinct()
            .Concat(inner.Select(static c => c + ".Read")).ToArray();
        var write = inner.Select(static c => c + ".Write");
        if (blocks.Length != 0)
            write = write.Prepend("Proves()");
        w.Line($"internal static readonly bool Write = {string.Join(" && ", write)};");
        w.Line(read.Length == 0
            ? "internal static readonly bool Read = Write;"
            : $"internal static readonly bool Read = Write && {string.Join(" && ", read)};");
        if (blocks.Length == 0)
        {
            w.Close();
            return;
        }

        w.Line();
        w.Open("private static bool Proves()");
        if (genericBlock)
        {
            w.Line($"if (!global::System.BitConverter.IsLittleEndian || !default({m.Self}).HasFlat)");
            w.IndentedLine("return false;");
        }

        w.Line($"var value = {Services}NinoBlockCheck.Probe<{m.TypeName}>();");
        w.Line("return value != null");
        for (int c = 0; c < blocks.Length; c++)
            EmitBlockProof(w, m, blocks[c], c == blocks.Length - 1 ? ";" : "");

        w.Close();
        w.Close();
    }

    internal static void EmitBlockProof(CodeWriter w, TypeModel m, FlatItem item, string suffix = "")
    {
        string first = MemberCode.Ref(m, m.FlatMembers[item.Member], "value")!;
        for (int i = item.Member; i < item.Member + item.Count; i++)
        {
            var member = m.FlatMembers[i];
            string end = i == item.Member + item.Count - 1 ? suffix : "";
            w.Line($"    && {Services}NinoBlockCheck.IsAt(in {first}, in {MemberCode.Ref(m, member, "value")}, " +
                   $"{BlockOffset(m, item, i - item.Member)}, {FieldSize(member)}){end}");
        }
    }

    /// <summary>
    /// The offset of member <paramref name="index"/> of a block in it (its first <paramref name="index"/> members'
    /// bytes; all of them for the block's size): a literal, or a sum with the sizes of its structs
    /// (<c>NinoUnsafe.SizeOf</c>, JIT-time constants).
    /// </summary>
    private static string BlockOffset(TypeModel m, FlatItem item, int index)
    {
        int constant = 0;
        string symbolic = "";
        for (int i = item.Member; i < item.Member + index; i++)
        {
            var member = m.FlatMembers[i];
            if (FlatRules.IsNativeWord(member))
                constant += sizeof(long);
            else if (member.Raw is { IsConstant: true } raw)
                constant += raw.Bytes;
            else
                symbolic = RawBlock.AppendSymbolic(symbolic, FieldSize(member));
        }

        return RawBlock.Offset(constant, symbolic);
    }

    private static string FieldSize(MemberModel member) =>
        FlatRules.IsNativeWord(member) ? "8" : member.Raw?.Expression ?? $"{Services}NinoUnsafe.SizeOf<{member.TypeName}>()";

    /// <summary>
    /// A block's check of its bytes before a read copies them (<c>INinoBlockCheck</c>, NinoBlockAt's TCheck): its bools'
    /// bytes, each 0 or 1, tested together. A block without a bool takes <c>NinoUnchecked</c>.
    /// </summary>
    private static void BlockCheck(CodeWriter w, TypeModel m, FormatterNames names, FlatItem item, string? name = null)
    {
        var flags = Enumerable.Range(item.Member, item.Count).Where(i => MayBeBool(m.FlatMembers[i]))
            .Select(i =>
            {
                var member = m.FlatMembers[i];
                string flag = $"{Services}NinoBlockCheck.Flag(ref source, {BlockOffset(m, item, i - item.Member)})";
                return member.Raw == null ? $"(typeof({member.TypeName}) == typeof(bool) ? {flag} : 0)" : flag;
            }).ToArray();
        if (flags.Length == 0)
            return;
        w.Line($"internal readonly struct {name ?? CheckName(m, item)} : {Services}INinoBlockCheck {{ {names.Inline} " +
               $"public void Check(ref byte source) => {Services}NinoBlockCheck.Bools({string.Join(" | ", flags)}); }}");
    }

    private static bool MayBeBool(MemberModel member) =>
        !FlatRules.IsNativeWord(member) && member.Raw?.Read is null or RawRead.Bool;

    private static bool HasBlockBools(TypeModel m, FlatItem item) =>
        Enumerable.Range(item.Member, item.Count).Any(i => MayBeBool(m.FlatMembers[i]));

    private static string CheckName(TypeModel m, FlatItem item, string owner = "") =>
        HasBlockBools(m, item)
            ? owner + "__C_" + m.FlatMembers[item.Member].Name
            : Services + "NinoUnchecked";

    /// <summary>
    /// The items as nested type arguments in wire order: blocks copied whole (<c>NinoBlockAt</c>, a raw field alone too),
    /// or (<paramref name="fields"/>) one part per member, and any other member <c>NinoItemAt</c> with its bottom item, as
    /// a tree of groups (<c>NinoGroup</c>, <see cref="FlatRules.Tree"/>), those past what one method takes in calls
    /// (<c>NinoPartCall</c>, <see cref="FlatRules.Calls"/>): the one chain of items every composite is (Nino.Core's
    /// NinoItemChain.cs).
    /// </summary>
    private static string Chain(TypeModel m, bool fields)
    {
        // Each part: "NinoBlockAt<__B_A, __C_A>" or "NinoItemAt<__M_S, NinoUtf16Item>". A version-tolerant or keyed
        // body: one item per member, each wrapped (NinoTolerantItem, NinoKeyItem), the chain in its region
        // (NinoRegionItem; a keyed one's entries NinoEntriesItem).
        var flat = m.Flat!;
        var parts = FlatRules.Parts(flat.Items, flat.Format, fields);
        var texts = parts.Select(part => ChainPart(m, part, fields)).ToList();
        // What holds the members: a class's reference by value, or the struct in place.
        string owner = flat.ValueType ? m.TypeName : Services + "NinoReference";
        var nodes = new List<string>();
        int at = 0;
        foreach (var (from, to) in FlatRules.Calls(parts, flat.Net10))
        {
            nodes.AddRange(texts.GetRange(at, from - at));
            nodes.Add($"{Services}NinoPartCall<{owner}, {Group(texts.GetRange(from, to - from))}>");
            at = to;
        }

        nodes.AddRange(texts.GetRange(at, texts.Count - at));
        string chain = Group(nodes);
        return flat.Format switch
        {
            NinoFormat.VersionTolerant => $"{Services}NinoRegionItem<{chain}>",
            NinoFormat.Keyed => $"{Services}NinoRegionItem<{Services}NinoEntriesItem<{chain}>>",
            _ => chain,
        };
    }

    private static string ChainPart(TypeModel m, FlatPart part, bool fields)
    {
        var item = part.Item;
        if (part.Whole)
            return BlockType(m, item);
        var member = m.FlatMembers[part.Member];
        // A block's members one by one: each by its own kind.
        var kind = item.Kind != FlatItemKind.Block ? item.Kind
            : FlatRules.IsNativeWord(member) ? FlatItemKind.NativeWord
            : member.Raw!.Read == RawRead.Bool ? FlatItemKind.Bool
            : member.Raw.IsConstant && member.Raw.Read == RawRead.Plain ? FlatItemKind.Value
            : FlatItemKind.Struct;
        string accessor = item.Property ? PropertyName(member) : MemberName(member);
        string bottom = kind switch
        {
            FlatItemKind.String => Services + (m.Flat!.HasNativeWords ? "NinoUtf16Item.Bounded" : "NinoUtf16Item"),
            FlatItemKind.Utf8 => Services + "NinoUtf8Item",
            FlatItemKind.Bool => Services + "NinoBoolItem",
            FlatItemKind.NativeWord => $"{Services}NinoNativeWordItem<{member.TypeName}>",
            FlatItemKind.Struct => $"{Services}NinoStructItem<{member.TypeName}>",
            FlatItemKind.GenericRaw => $"{Services}NinoRawFormatterItem<{member.TypeName}>",
            FlatItemKind.Slot => $"{Services}NinoSlotItem<{member.TypeName}, {member.Formatter}, {accessor}>",
            // The chain of blocks nests the type's blocks (its check is in this one's), the chain of fields its fields.
            FlatItemKind.Nested => item.Nested + (fields && item.NestedChecks ? ".__Fields" : ".__Flat") + ".Nested",
            _ => $"{Services}NinoRawItem<{member.TypeName}>",
        };
        // A raw field is a block of one.
        string text = kind == FlatItemKind.Value && !item.Property ? $"{Services}NinoBlockAt<{accessor}, {Services}NinoUnchecked>"
            : item.Property ? $"{Services}NinoPropertyAt<{accessor}, {PropertyValue(item, member)}, {bottom}>"
            : $"{Services}NinoItemAt<{accessor}, {bottom}>";
        // The frame is checked before the member is touched.
        return m.Flat!.Format switch
        {
            NinoFormat.VersionTolerant => $"{Services}NinoTolerantItem<{text}>",
            NinoFormat.Keyed => $"{Services}NinoKeyItem<{accessor}, {text}>",
            _ => text,
        };
    }

    /// <summary>The <paramref name="nodes"/> under their groups; one is the chain itself.</summary>
    private static string Group(List<string> nodes)
    {
        var text = new StringBuilder();
        // A group's parts are separated by commas: one after each part or group that is not its group's last.
        var left = new Stack<int>();
        void Next()
        {
            if (left.Count == 0)
                return;
            int rest = left.Pop() - 1;
            left.Push(rest);
            if (rest > 0)
                text.Append(", ");
        }

        FlatRules.Tree(nodes.Count, (i, _) =>
            {
                text.Append(nodes[i]);
                Next();
            },
            count =>
            {
                text.Append(Services).Append("NinoGroup<");
                left.Push(count);
            },
            () =>
            {
                text.Append('>');
                left.Pop();
                Next();
            });
        return text.ToString();
    }

    /// <summary>A field's accessor (INinoMember), with its <paramref name="size"/> and, in a keyed body, its
    /// <paramref name="key"/> (INinoKey).</summary>
    private static void Accessor(CodeWriter w, TypeModel m, FormatterNames names, MemberModel member, string name,
        string size, string? key = null)
    {
        string target = $"{Services}NinoMemberAccess.As<{m.TypeName}>(ref v)";
        string field = MemberCode.Ref(m, member, target)!;
        // Readonly fields can take the write block path. The deserializer reconstructs those instances instead.
        if (member.ConstructionOnly || member.Unassignable)
            field = $"global::System.Runtime.CompilerServices.Unsafe.AsRef(in {field})";
        w.Line($"internal readonly struct {name} : {Services}INinoMember{(key != null ? $", {Services}INinoKey" : "")} {{ " +
               $"{names.Inline} public ref byte Ref(ref byte v) => ref {Services}NinoMemberAccess.Bytes(ref {field}); " +
               $"public int Size {{ {names.Inline} get => {size}; }} " +
               $"{(key != null ? $"public int Key {{ {names.Inline} get => {key}; }} " : "")}}}");
    }

    /// <summary>
    /// A property's accessor: its value read and assigned through the property (INinoProperty), its
    /// <paramref name="size"/> (a slot's) and, in a keyed body, its <paramref name="key"/> (INinoKey). A reference
    /// travels as NinoReference, assigned back without a cast (the bottom item read a value of the member's type).
    /// </summary>
    private static void PropertyAccessor(CodeWriter w, TypeModel m, FormatterNames names, FlatItem item,
        MemberModel member, string size, string? key)
    {
        string access = $"{Services}NinoMemberAccess.As<{m.TypeName}>(ref v).{member.SourceName}";
        string value = PropertyValue(item, member);
        string load = item.Reference ? $"new {value}({access})" : access;
        string store = item.Reference ? $"value.As<{member.TypeName}>()" : "value";
        w.Line($"internal readonly struct {PropertyName(member)} : {Services}INinoProperty<{value}>" +
               $"{(key != null ? $", {Services}INinoKey" : "")} {{ " +
               $"{names.Inline} public {value} Load(ref byte v) => {load}; " +
               $"{names.Inline} public void Store(ref byte v, {value} value) => {access} = {store}; " +
               $"public bool Automatic {{ {names.Inline} get => {(item.Automatic ? "true" : "false")}; }} " +
               $"public int Size {{ {names.Inline} get => {size}; }} " +
               $"{(key != null ? $"public int Key {{ {names.Inline} get => {key}; }} " : "")}}}");
    }

    /// <summary>The type of a property's local copy: the member's, or NinoReference for a class (a class as a type
    /// argument makes the chain code shared over classes).</summary>
    private static string PropertyValue(FlatItem item, MemberModel member) =>
        item.Reference ? Services + "NinoReference" : member.TypeName;

    /// <summary>The most bytes a raw <c>T?</c> member's single value takes, a literal (#436: never a field of Nino.Core
    /// read per element; <see cref="FlatRules.SlotBytes"/>).</summary>
    private static string SlotSize(MemberModel member) =>
        FlatRules.SlotBytes(member).ToString(CultureInfo.InvariantCulture);

    private static string PropertyName(MemberModel member) => "__P_" + member.Name;

    /// <summary>The class one body is written through: the chain of fields where there is one.</summary>
    public static string Body(TypeModel m) => m.Flat!.Checks ? "__Fields" : "__Flat";

    private static string MemberName(MemberModel member) => "__M_" + member.Name; // never __F_: a generic formatter's parameters

    /// <summary>A block's accessor: its first member's where it is the only one (a struct).</summary>
    private static string BlockName(TypeModel m, FlatItem item) =>
        item.Count > 1 ? "__B_" + m.FlatMembers[item.Member].Name : MemberName(m.FlatMembers[item.Member]);
}
