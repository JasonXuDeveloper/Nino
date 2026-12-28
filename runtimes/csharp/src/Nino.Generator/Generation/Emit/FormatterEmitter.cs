using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Nino.Generator.Common;
using static Nino.Generator.Generation.Emit.MemberCode;
using static Nino.Generator.Generation.TypeNames;

namespace Nino.Generator.Generation.Emit;

/// <summary>Emits the source file of one type's formatter.</summary>
internal static class FormatterEmitter
{
    public static string Emit(TypeModel m, bool fileScoped)
    {
        var names = new FormatterNames(m, fileScoped);
        var scratch = TextScratch.Rent(2048);
        var w = new CodeWriter(scratch);
        var aliases = new List<string>(4);
        EmitFormatter(w, m, names, aliases);
        AccessorEmitter.EmitGenericUnsafeAccessors(w, m, aliases);
        // The type's own name, which most lines of a formatter repeat, through an alias: not a generic type's, whose
        // name has the formatter's type parameters.
        names.AddInliningAliases(aliases);
        var body = GeneratedCode.WithAliases(w, m.IsGeneric ? null : m.TypeName, aliases, names.Formatters,
            names.RawTypes);
        TextScratch.Return(scratch);

        // The partial classes of the members' accessors follow in the types' own namespaces.
        string preamble = LayoutEmitter.Emit(m);
        if (m.Partial.Declarations.Length == 0)
            return GeneratedCode.File(preamble, aliases, body, fileScoped);

        var file = GeneratedCode.BuildBlockFile(preamble, aliases, body, tailCapacity: m.Pooled ? 3072 : 1024);
        var accessors = new CodeWriter(file);
        AccessorEmitter.EmitPartial(accessors, m);
        string source = accessors.Finish();
        TextScratch.Return(file);
        return source;
    }

    private static void EmitFormatter(CodeWriter w, TypeModel m, FormatterNames names, List<string> aliases)
    {
        string t = m.TypeName;
        string self = m.Self;
        string iface = m.Kind == FormatterKind.Polymorphic
            ? $"{Core}INinoFormatter<{t}>"
            : $"{CoreCompilerServices}INinoBodyFormatter<{t}>";
        if (m.RawStruct)
            iface += $", {CoreCompilerServices}INinoRawFormatter";
        if (m.RawBody || m.FixedBody)
            iface += $", {CoreCompilerServices}INinoRawBodyFormatter<{t}>";
        iface += BodyMarkers(m);

        // Partial where NinoGen.Dispatch.g.cs adds its dispatch: every class that dispatches its subtypes. Unsafe where it
        // names a fixed-size buffer, which its type's assembly must allow anyway.
        string modifiers = m.DispatchesSubtypes ? "partial " : m.Members.Any(static x => x.BufferOf != null) ? "unsafe " : "";
        w.Open($"internal {modifiers}struct {self} : {iface}{m.FormatterConstraints}");
        if (m.Kind == FormatterKind.Union)
        {
            EmitTypeId(w, m);
            EmitDeferral(w, m, names);
            w.Line();
            UnionEmitter.Emit(w, m, names);
            w.Close();
            return;
        }
        var body = new BodyEmitter(m, w, names);

        // TypeId, BodyTraits and Create are a few bytes of IL, which every runtime inlines without being told to. The
        // entry points and body forwarders are marked AggressiveInlining all the same: the JIT counts what it inlines
        // on its own judgement, and everything that inlines into that in turn, against the caller's inlining budget
        // (only a chain of AggressiveInlining methods from the caller raises the budget), and a caller that spent it
        // leaves even the small Nino.Core helpers its members' reads and writes inline as calls.
        if (m.Kind == FormatterKind.Polymorphic)
        {
            // Behind a reference header, subtypes are dispatched without one of their own.
            if (m.TrackReferences)
                EmitEntryPoints(w, m, names, $"{CoreCompilerServices}NinoSubtypes<{t}>.SerializeReferenced(value, ref writer)",
                    $"{CoreCompilerServices}NinoSubtypes<{t}>.DeserializeReferenced(reader.UnsafeRead<int>(), ref reader, ref value)");
            else
                EmitDispatchingEntryPoints(w, m, names, ownId: false);
            w.Line();
            if (m.DispatchesSubtypes)
            {
                EmitBodyTraits(w, m);
                w.Line();
            }

            if (m.Inheritance.EmitMembers)
            {
                body.EmitMembersMethods();
                w.Line();
            }

            EmitPrefetch(w, m, names);
            w.Close();
            return;
        }

        EmitTypeId(w, m);
        w.Line();
        EmitDeferral(w, m, names);
        w.Line();
        switch (m.Kind)
        {
            case FormatterKind.Struct when m.IsGeneric && m.FixedSize:
                // Of a fixed size where every item is raw or a block on this runtime (a JIT-time constant): one
                // reservation for the value, as a tuple's, and no depth to count; else member by member.
                w.Line(names.Inline);
                w.Open(Signature.Serialize(t));
                w.Open("if (FixedSize > 0)");
                w.Line("WriteFixed(in value, ref writer.Reserve(FixedSize));");
                w.Line("return;");
                w.Close();
                w.Line();
                w.Line("WriteBody(value, ref writer);");
                w.Close();
                w.Line();
                w.Line(names.Inline);
                if (m.Block)
                {
                    w.Open(Signature.Deserialize(t));
                    // FixedSize guards reference-containing instantiations before querying the item sizes.
                    w.Line("int size = FixedSize;");
                    w.Open("if (size > 0)");
                    w.Line($"{CoreCompilerServices}NinoBlocks.ReadItem<{t}, {self}>(ref value, ref reader.ReadBlock(size));");
                    w.Line("return;");
                    w.Close();
                    w.Line("ReadBody(ref reader, ref value);");
                    w.Close();
                }
                else
                    w.Line($"{Signature.Deserialize(t)} => ReadBody(ref reader, ref value);");
                break;
            case FormatterKind.Struct:
                w.Line(names.Inline);
                w.Line($"{Signature.Serialize(t)} => WriteBody(value, ref writer);");
                w.Line();
                w.Line(names.Inline);
                w.Line($"{Signature.Deserialize(t)} => ReadBody(ref reader, ref value);");
                break;
            case FormatterKind.SealedClass when m.TrackReferences:
                // The reference header already says the object is not null.
                EmitEntryPoints(w, m, names, $"{CoreCompilerServices}NinoObject.WriteBody<{t}, {self}>(value, ref writer)",
                    $"{CoreCompilerServices}NinoObject.ReadBody<{t}, {self}>(ref reader, ref value)");
                break;
            case FormatterKind.SealedClass when m.BoundedEntry:
                // The twin's bodies when the depth leaves room for the whole nesting bound (see TypeFacts.DepthBound).
                EmitEntryPoints(w, m, names,
                    $"{CoreCompilerServices}NinoObject.SerializeSealed<{t}, {self}, {ShallowTwinName}>(value, ref writer, {m.Depth.Bound})",
                    $"{CoreCompilerServices}NinoObject.DeserializeSealed<{t}, {self}, {ShallowTwinName}>(ref reader, ref value, {m.Depth.Bound})");
                break;
            case FormatterKind.SealedClass:
                EmitEntryPoints(w, m, names,
                    $"{CoreCompilerServices}NinoObject.{(m.RawBody ? "SerializeSealedRaw" : "SerializeSealed")}<{t}, {self}>(value, ref writer)",
                    $"{CoreCompilerServices}NinoObject.DeserializeSealed<{t}, {self}>(ref reader, ref value)");
                break;
            case FormatterKind.Class when m.TrackReferences:
                EmitEntryPoints(w, m, names, $"{CoreCompilerServices}NinoObject.SerializeReferenced<{t}, {self}>(value, ref writer)",
                    $"{CoreCompilerServices}NinoObject.DeserializeReferenced<{t}, {self}>(ref reader, ref value)");
                break;
            case FormatterKind.Class when m.DispatchesSubtypes:
                EmitDispatchingEntryPoints(w, m, names, ownId: true);
                break;
            default:
                EmitEntryPoints(w, m, names,
                    $"{CoreCompilerServices}NinoObject.{(m.RawBody ? "SerializeRaw" : "Serialize")}<{t}, {self}>(value, ref writer)",
                    $"{CoreCompilerServices}NinoObject.Deserialize<{t}, {self}>(ref reader, ref value)");
                break;
        }

        w.Line();
        if (m.Flat is { WriteSingle: true })
        {
            // Runs and one value's writes go through the flat kernels. BodyEmitter selects the single read path.
            FlatEmitter.Emit(w, m, names);
            w.Line();
            body.EmitReadBody();
            if (m.Inheritance.EmitMembers)
            {
                w.Line();
                if (m.Tolerant)
                    body.EmitMembersMethods();
                else
                    body.EmitReadMembers();
            }
        }
        else if (m.RawStruct)
        {
            body.EmitRawStruct();
        }
        else
        {
            body.EmitWriteBody();
            w.Line();
            body.EmitReadBody();
            // Other flat bodies keep their member-by-member single writes.
            if (m.Flat != null)
            {
                w.Line();
                FlatEmitter.Emit(w, m, names);
            }
        }

        if (m.FixedSize)
        {
            w.Line();
            body.EmitFixed();
        }

        EmitRawRun(w, m, names);
        if (m.WritePrefixBlocks.Length != 0)
            body.EmitWritePrefix();

        if (m.HasTop)
        {
            w.Line();
            if (m.ReadTop)
            {
                body.EmitTopReadBody();
                w.Line();
            }
            EmitTop(w, m, names, body);
        }

        if (m.Depth.Shallow)
        {
            if (m.ShallowBodies)
            {
                w.Line();
                body.EmitShallowBodies();
            }

            w.Line();
            EmitShallow(w, m, names, body);
        }

        EmitPrefetch(w, m, names);
        if (!m.IsGeneric)
            AccessorEmitter.EmitUnsafeAccessors(w, m, aliases);
        AccessorEmitter.EmitInterfaceAccessors(w, m);
        AccessorEmitter.EmitBuffers(w, m);

        w.Close();
    }

    /// <summary>
    /// The prefetch members of a formatter whose collections prefetch (see <see cref="TypeModel.PrefetchBytes"/>;
    /// INinoFormatter.PrefetchBytes in Nino.Core): the bytes an element brings into the cache, and where its members
    /// point to objects worth prefetching, the prefetch of those (HasMemberPrefetch, PrefetchMembers), which Nino.Core's
    /// helper for long collections calls for each element of a run (inlined there). A twin
    /// (<paramref name="twin"/>) calls its formatter's.
    /// </summary>
    private static void EmitPrefetch(CodeWriter w, TypeModel m, FormatterNames names, bool twin = false)
    {
        if (m.PrefetchBytes == 0)
            return;
        const string signature = "public int PrefetchMembers(object value)";
        w.Line();
        w.Line($"public int PrefetchBytes => {m.PrefetchBytes};");
        if (m.PrefetchMembers.Length == 0)
            return;
        w.Line("public bool HasMemberPrefetch => true;");
        w.Line(names.Inline);
        if (twin)
            w.Line($"{signature} => default({m.Self}).PrefetchMembers(value);");
        else
        {
            // The element as its class, without a cast: the loop passes only elements of this formatter's collections.
            string element = $"global::System.Runtime.CompilerServices.Unsafe.As<{m.TypeName}>(value)";
            const string at = CoreCompilerServices + "NinoPrefetched.At";
            if (m.PrefetchMembers.Length == 1)
            {
                w.Line($"{signature} => {at}({element}.{m.PrefetchMembers[0]});");
                return;
            }

            w.Open(signature);
            w.Line($"var v = {element};");
            w.Line("return " + string.Join(" + ", m.PrefetchMembers.Select(name => $"{at}(v.{name})")) + ";");
            w.Close();
        }
    }

    /// <summary>
    /// The formatter the intercepted top-level calls use (see <see cref="TypeModel.HasTop"/>): the same bytes, with
    /// no depth check, and the body inlined into the caller (<see cref="TypeModel.TopInline"/>) or called directly.
    /// </summary>
    private static void EmitTop(CodeWriter w, TypeModel m, FormatterNames names, BodyEmitter body)
    {
        string t = m.TypeName;
        string top = TopTwinName;
        // An out-of-line body on a local writer (TypeModel.LocalWriter, not inlined at the top): the presence
        // byte is written there too, on the local, rather than by the caller on a writer whose address the call
        // takes (each write a load and store of its cursor in memory). The top-level calls that create their writer
        // have it created in a method of its own (__WriteTop, see INinoTopFormatter), where the JIT keeps it in
        // registers and knows it starts empty (no region open, no context) instead of loading it from the caller's
        // memory and storing it back.
        // Positional flat bodies also use __WriteTop. A framed body uses its existing top-level entry point,
        // which calls the same chain either in __WriteTop (LocalWriter) or through the regular WriteBody.
        bool serializeTop = !m.TopInline &&
                            (m.LocalWriter || m.Flat is { WriteSingle: true, Format: NinoFormat.Positional });
        bool readTop = m.ReadTop;
        if (serializeTop)
        {
            w.Line(names.NoInline);
            w.Open($"private static void __SerializeTop({Signature.WriteParameters(t)})");
            BodyEmitter.BeginLocalWrite(w);
            EmitTopWrite(w, m);
            BodyEmitter.EndLocalWrite(w);
            w.Close();
            w.Line();
            w.Line(names.NoInline);
            w.Open($"private static void __WriteTop({t} value, {Core}NinoArrayBufferWriter buffer)");
            w.Line($"var __w = new {Core}Writer(buffer);");
            EmitTopWrite(w, m);
            w.Line("__w.Flush();");
            w.Line("__w.ReleaseReferences();");
            w.Close();
            w.Line();
        }

        OpenTwin(w, m, names, top, $"{CoreCompilerServices}INinoBodyFormatter<{t}>, {CoreCompilerServices}INinoTopFormatter<{t}>");
        w.Line(names.Inline);
        if (!serializeTop && IsCursorRow(m) && m.Callbacks == null &&
            m.Members[0] is { Raw: not null, IsProperty: false, Access: MemberAccess.Direct })
            body.EmitCursorRowSerialize();
        else
            w.Line(serializeTop
                ? $"{Signature.Serialize(t)} => __SerializeTop(value, ref writer);"
                : $"{Signature.Serialize(t)} => {SerializeTop(m, top)};");
        w.Line(names.Inline);
        // A null value is its presence byte alone, written inline: the writer is created out of line (__WriteTop).
        w.Line(serializeTop
            ? $"public void Write({t} value, {Core}NinoArrayBufferWriter buffer) {{ if (value == null) {CoreCompilerServices}NinoDirect.WriteNull(buffer); else __WriteTop(value, buffer); }}"
            : $"public void Write({t} value, {Core}NinoArrayBufferWriter buffer) => {CoreCompilerServices}NinoDirect.Write<{t}, {top}>(value, buffer);");
        w.Line(names.Inline);
        w.Line($"{Signature.Deserialize(t)} => {CoreCompilerServices}NinoObject.DeserializeTop<{t}, {top}>(ref reader, ref value);");
        if (readTop)
        {
            // A null value (its presence byte 0) is returned inline; the reader is created in a static method out of
            // line (an instance method out of line takes the twin's address: a byte stored on the caller's stack).
            w.Line(names.Inline);
            w.Line($"public {t} Read(global::System.ReadOnlySpan<byte> data) => {CoreCompilerServices}NinoDirect.ReadsNull(data) ? null : __ReadTop(data);");
            w.Line(names.NoInline);
            w.Open($"private static {t} __ReadTop(global::System.ReadOnlySpan<byte> data)");
            w.Line($"var __r = new {Core}Reader(data);");
            w.Line("if (!__r.ReadPresent())");
            w.IndentedLine("return null;");
            w.Line($"{t} value = null;");
            w.Line($"{(m.SplitFresh ? "__ReadBodyFreshInline" : "__ReadBodyInline")}(ref __r, ref value);");
            if (m.TrackReferences || m.IsCollection || !m.Members.All(BodyEmitter.PreservesReadContext))
                w.Line("__r.ReleaseReferences();");
            w.Line("return value;");
            w.Close();
        }
        else
        {
            w.Line(names.Inline);
            w.Line($"public {t} Read(global::System.ReadOnlySpan<byte> data) => {CoreCompilerServices}NinoDirect.Deserialize<{t}, {top}>(data);");
        }
        ForwardWriteBody(w, m, names, m.TopInline ? "__WriteBodyInline" : null);
        ForwardReadBody(w, m, names, m.ReadTopInline ? "__ReadBodyInline" : null);
        if (m.HasFlatHooks)
            FlatEmitter.EmitHooks(w, m, names, top);
        EmitRawRun(w, m, names);
        if (m.FixedSize)
        {
            // An array of them is written straight into its result (NinoFlatRuns.WriteSized).
            w.Line($"public int FixedSize => default({m.Self}).FixedSize;");
            w.Line(names.Inline);
            w.Line($"public void WriteFixed(in {t} value, ref byte destination) => default({m.Self}).WriteFixed(in value, ref destination);");
        }
        EmitPrefetch(w, m, names, twin: true);
        w.Close();
    }

    /// <summary>
    /// Opens the twin struct <paramref name="name"/> of the formatter: its type id, traits and empty instance are the
    /// formatter's.
    /// </summary>
    private static void OpenTwin(CodeWriter w, TypeModel m, FormatterNames names, string name, string interfaces)
    {
        w.Open($"internal struct {name} : {interfaces}{BodyMarkers(m)}");
        EmitTypeId(w, m);
        EmitDeferral(w, m, names, forwardCreate: true, cursorRow: name == TopTwinName && IsCursorRow(m));
    }

    private static string BodyMarkers(TypeModel m) =>
        (m.CursorBody ? $", {CoreCompilerServices}INinoCursorBody" : "") +
        (m.FixedRunBody ? $", {CoreCompilerServices}INinoFixedBody" : "");

    private static bool IsCursorRow(TypeModel m) =>
        !m.TrackReferences && !m.Depth.Nests && !m.IsCollection && m.Inheritance.BaseMemberCount == 0 &&
        m.Format == NinoFormat.Positional && m.Members.Any(IsCursorArray) &&
        m.Members.All(static member => member.Raw != null || IsCursorArray(member));

    /// <summary>A twin's <c>Serialize</c>: the presence byte, then the body with no depth check.</summary>
    private static string SerializeTop(TypeModel m, string twin) => m.RawBody
        ? $"{CoreCompilerServices}NinoObject.SerializeTopRaw<{m.TypeName}, {m.Self}>(value, ref writer)"
        : $"{CoreCompilerServices}NinoObject.SerializeTop<{m.TypeName}, {twin}>(value, ref writer)";

    /// <summary>
    /// A twin's <c>WriteBody</c>: a call to the static body <paramref name="body"/>, or (null) to the formatter's
    /// <c>WriteBody</c>.
    /// </summary>
    private static void ForwardWriteBody(CodeWriter w, TypeModel m, FormatterNames names, string? body)
    {
        w.Line(names.Inline);
        w.Line(body == null
            ? $"{Signature.WriteBody(m.TypeName)} => default({m.Self}).WriteBody(value, ref writer);"
            : $"{Signature.WriteBody(m.TypeName)} => {body}({BodyEmitter.ValueArgument(m)}, ref writer);");
    }

    /// <summary>A twin's <c>ReadBody</c>: a call to <paramref name="body"/>, or (null) to the formatter's.</summary>
    private static void ForwardReadBody(CodeWriter w, TypeModel m, FormatterNames names, string? body)
    {
        w.Line(names.Inline);
        w.Line($"{Signature.ReadBody(m.TypeName)} => {body ?? $"default({m.Self}).ReadBody"}(ref reader, ref value);");
    }

    /// <summary>The presence byte and the body of <c>value</c>, on the local writer <c>__w</c>.</summary>
    private static void EmitTopWrite(CodeWriter w, TypeModel m)
    {
        w.Line($"byte __present = (byte)(value == null ? {NinoWire.Null} : {NinoWire.NotNull});");
        w.Line("__w.UnsafeWrite(__present);");
        w.Line($"if (__present != {NinoWire.Null})");
        w.IndentedLine(m.Flat is { WriteSingle: true } ? $"{FlatEmitter.Body(m)}.WriteInline(value, ref __w);" : "__WriteBodyInline(value, ref __w);");
    }

    /// <summary>
    /// The twin for where the nesting bound is known to stay below <c>NinoDepth.Inline</c> (see
    /// <see cref="DepthModel.Shallow"/>): the same bytes, with no depth counted or checked, here or in the members
    /// (their formatters' twins). Used by the bodies of other twins, by <see cref="TypeModel.BoundedEntry"/> and by the
    /// intercepted top-level calls.
    /// </summary>
    private static void EmitShallow(CodeWriter w, TypeModel m, FormatterNames names, BodyEmitter body)
    {
        string t = m.TypeName;
        // The twin by its own name: the code naming it is in the formatter, where its nested types are in scope.
        string twin = ShallowTwinName;
        OpenTwin(w, m, names, twin, $"{CoreCompilerServices}INinoBodyFormatter<{t}>");
        w.Line(names.Inline);
        w.Line(m.Kind == FormatterKind.Struct
            ? $"{Signature.Serialize(t)} => WriteBody(value, ref writer);"
            : $"{Signature.Serialize(t)} => {SerializeTop(m, twin)};");
        w.Line(names.Inline);
        w.Line(m.Kind == FormatterKind.Struct
            ? $"{Signature.Deserialize(t)} => ReadBody(ref reader, ref value);"
            : $"{Signature.Deserialize(t)} => {CoreCompilerServices}NinoObject.DeserializeTop<{t}, {twin}>(ref reader, ref value);");

        ForwardWriteBody(w, m, names, m.ShallowBodies ? "__WriteBodyShallow" : null);
        if (m.ShallowBodies && m.SplitFresh)
        {
            w.Line(names.Inline);
            w.Open(Signature.ReadBody(t));
            body.EmitFreshForwarder("__ReadBodyShallow");
            w.Close();
        }
        else
        {
            ForwardReadBody(w, m, names, m.ShallowBodies ? "__ReadBodyShallow" : null);
        }

        EmitRawRun(w, m, names);
        EmitPrefetch(w, m, names, twin: true);
        w.Close();
    }

    internal static bool HasRawRun(TypeModel m) => m.Kind == FormatterKind.SealedClass && m.RawBodyFields;

    /// <summary>The run hooks of a raw class without a chain (<see cref="TypeModel.Flat"/>), whose own are the flat ones.</summary>
    private static void EmitRawRun(CodeWriter w, TypeModel m, FormatterNames names)
    {
        if (!HasRawRun(m) || m.Flat != null)
            return;

        string run = $"{CoreCompilerServices}NinoRun";
        string loops = $"{Core}INinoFormatter";
        w.Line();
        w.Line($"bool {loops}.HasRunLoop => __Check.Write;");
        w.Line(names.Inline);
        w.Open($"void {loops}.WriteRun({run} run, ref {Core}Writer writer)");
        w.Line($"if (run.Count > 1 && run.Key == {run}.NoKey && run.InUse == {run}.AllInUse)");
        string kernel = $"{CoreCompilerServices}NinoFlat<__Layout, {FlatEmitter.RawBlockType(m)}>";
        w.IndentedLine($"{kernel}.WriteSealed<{m.TypeName}, {m.Self}>(in run, ref writer, 1);");
        w.Line("else");
        w.IndentedLine($"{run}.WriteEach<{m.TypeName}, {m.Self}>(run, ref writer);");
        w.Close();
    }

    private static void EmitTypeId(CodeWriter w, TypeModel m)
    {
        if (m.IsGeneric)
            w.Line($"private static readonly int s_typeId = {Core}NinoTypeId.Of(typeof({m.TypeName}));");
        w.Line($"public int TypeId => {TypeIdValue(m)};");
    }

    /// <summary>
    /// The type id of <paramref name="m"/> as generated code reads it inside its formatter: a constant, or for a
    /// generic type the formatter's <c>s_typeId</c>, computed from the closed type at run time (the model's id is 0).
    /// </summary>
    internal static string TypeIdValue(TypeModel m) =>
        m.IsGeneric ? "s_typeId" : m.TypeId.ToString(CultureInfo.InvariantCulture);

    private static bool IsCursorArray(MemberModel member) => member.Formatter.Name == Core + "UnmanagedArrayFormatter";

    /// <summary>The body traits NinoKind reads once per formatter.</summary>
    private static void EmitBodyTraits(CodeWriter w, TypeModel m, bool cursorRow = false)
    {
        int traits = (m.Depth.Nests ? 1 : 0) | (m.Depth.Deferrable ? 2 : 0) | (m.DispatchesSubtypes ? 4 : 0) |
            (cursorRow ? 8 : 0);
        // A generic struct is a composite of its type arguments: it dispatches where a member's formatter does
        // (NinoBlocks.Dispatches, read once per formatter type), the members whose formatter may (not raw, a string or
        // a flat one), as a tuple or a pair does.
        string members = m.Kind == FormatterKind.Struct && m.IsGeneric
            ? string.Concat(m.Members.Where(MayDispatch)
                .Select(x => $" | {CoreCompilerServices}NinoBlocks.Dispatches<{x.Formatter}>()"))
            : "";
        w.Line($"public int BodyTraits => {traits}{members};");
    }

    private static bool MayDispatch(MemberModel member) => member.Raw == null &&
        (member.Traits & (FormatterTraits.String | FormatterTraits.Utf8String | FormatterTraits.Raw |
                          FormatterTraits.Flat | FormatterTraits.Object)) == 0;

    /// <summary>Whether a body nested too deep can be read later, and the empty instance it is read into.</summary>
    private static void EmitDeferral(CodeWriter w, TypeModel m, FormatterNames names, bool forwardCreate = false,
        bool cursorRow = false)
    {
        string t = m.TypeName;
        EmitBodyTraits(w, m, cursorRow);
        if (!m.Depth.Deferrable)
        {
            w.Line($"public {t} Create() => default;");
            return;
        }

        string create = forwardCreate ? $"default({m.Self}).Create()" : BodyEmitter.Create(m, names.CompactSyntax);
        w.Line($"public {t} Create() => {create};");
    }

    /// <summary>Serialize/Deserialize forwarding to the given calls, behind a reference header when tracked.</summary>
    private static void EmitEntryPoints(CodeWriter w, TypeModel m, FormatterNames names, string write, string read)
    {
        string t = m.TypeName;
        if (!m.TrackReferences)
        {
            w.Line(names.Inline);
            w.Line($"{Signature.Serialize(t)} => {write};");
            w.Line();
            w.Line(names.Inline);
            w.Line($"{Signature.Deserialize(t)} => {read};");
            return;
        }

        w.Line(names.Inline);
        w.Open(Signature.Serialize(t));
        w.Line("if (writer.WriteReference(value))");
        w.IndentedLine($"{write};");
        w.Close();
        w.Line();
        w.Line(names.Inline);
        w.Open(Signature.Deserialize(t));
        w.Line("if (!reader.ReadReference(ref value, out int __index))");
        w.IndentedLine("return;");
        w.Line($"{read};");
        w.Line("reader.EndReference(__index, value);");
        w.Close();
    }

    /// <summary>
    /// Type id (0 = null) and body. A class's own type is checked first; subtypes go through the generated dispatch
    /// (<see cref="DispatchEmitter"/>).
    /// </summary>
    private static void EmitDispatchingEntryPoints(CodeWriter w, TypeModel m, FormatterNames names, bool ownId)
    {
        string t = m.TypeName;
        string self = m.Self;
        // Every class that dispatches its subtypes has dispatch methods (DispatchEmitter): a root's cover its
        // hierarchy; a class below it tests its own subtypes, or forwards to a base's and checks that the type read is
        // one of its own (DispatchEmitter.ForwardTarget). A generic type is its own root: its dispatch selects one of
        // its closed instances.
        const string write = "__WriteSubtype(value, ref writer);";
        const string read = "__ReadSubtype(id, ref reader, ref value, prefixChecked);";
        w.Line(names.Inline);
        w.Open(Signature.Serialize(t));
        if (ownId)
        {
            w.Line($"if (!{CoreCompilerServices}NinoObject.{(m.RawBody ? "TryWriteOwnRaw" : "TryWriteOwn")}<{t}, {self}>(value, ref writer))");
            w.IndentedLine(write);
        }
        else
        {
            w.Line("if (value == null)");
            w.IndentedLine($"writer.UnsafeWrite({NinoWire.NullTypeId});");
            w.Line("else");
            w.IndentedLine(write);
        }
        w.Close();
        w.Line();
        w.Line(names.Inline);
        w.Open(Signature.Deserialize(t));
        w.Line($"int id = {CoreCompilerServices}NinoDispatch.ReadTypeId(ref reader, __MaxDispatchPrefix, out bool prefixChecked);");
        if (ownId)
        {
            w.Line($"if (!{CoreCompilerServices}NinoObject.TryReadOwn<{t}, {self}>(id, ref reader, ref value))");
            w.IndentedLine(read);
        }
        else
        {
            w.Line(read);
        }
        w.Close();
    }
}
