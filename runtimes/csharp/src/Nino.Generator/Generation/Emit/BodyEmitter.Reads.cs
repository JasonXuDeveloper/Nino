using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Nino.Generator.Common;
using MemberRange = Nino.Generator.Generation.Emit.RawBlock.MemberRange;
using static Nino.Generator.Generation.Emit.MemberCode;
using static Nino.Generator.Generation.TypeNames;

namespace Nino.Generator.Generation.Emit;

internal sealed partial class BodyEmitter
{
    /// <summary>
    /// Whether the read body counts its nesting with the reader's <c>EnterStruct</c>: a struct whose nesting no bound
    /// covers (<see cref="DepthModel.Bound"/>, a struct that can reach itself or a type that is not known here),
    /// which opens no class body of its own to count it.
    /// </summary>
    private bool CountsStructDepth =>
        _m.Kind == FormatterKind.Struct && !_mode.Shallow && _m.Depth.Nests && _m.Depth.Bound == TypeFacts.Unbounded;

    /// <summary><see cref="TypeModel.ReadTop"/>, for the body of the type's own formatter.</summary>
    private bool ReadTop => !_mode.Shallow && _m.ReadTop;

    private bool SplitFresh => _m.SplitFresh;

    private bool _readDispatchPrefix;

    private static bool HasDispatchRead(TypeModel m) => m.IsDispatchTarget && !m.Depth.Nests &&
        (m.DispatchesSubtypes || m.Inheritance.HasNinoBase);

    /// <summary>
    /// How a polymorphic run reads the body at its cursor (<see cref="EmitCursorRead"/>), or null for a body it reads
    /// through the reader: one whose size is not known before it is read, or whose object is made from its values.
    /// </summary>
    internal static CursorRead? CursorReadOf(TypeModel m)
    {
        if (!HasDispatchRead(m) || !(m.RawBody || m.FixedBody) || m.Construction.Recreate || m.Pooled)
            return null;

        int bytes = 0;
        bool constant = true;
        foreach (var member in m.Members)
        {
            // A generated struct has the block read only where its own members allow one.
            if (member.Raw == null && !IsItem(m, member))
                return null;
            if (member.Raw is { IsConstant: true } raw)
                bytes += raw.Bytes;
            else
                constant = false;
        }

        return new CursorRead(bytes, constant, ReadsBlock(m));
    }

    // One field has no layout to prove and is one load and one store either way.
    private static bool ReadsBlock(TypeModel m) => m.RawBodyFields && m.Members.Length > 1;

    /// <summary>
    /// What a case of a polymorphic run calls for a body of fixed size (<see cref="CursorReadOf"/>): the object an
    /// empty slot gets, and the read of the body into it from an item at the run's cursor, which starts with the type
    /// id. The caller checked that the item is whole.
    /// </summary>
    private void EmitCursorRead(CursorRead read)
    {
        const int typeId = sizeof(int);
        var (offsets, size) = FixedLayout(emitOffsets: true, typeId);
        if (!read.IsConstant)
            _w.Line($"internal static int __ItemSize {{ {_names.Inline} get => {size}; }}");
        _w.Line(_names.Inline);
        _w.Line($"internal static {T} __New() => {Create(_m, _names.CompactSyntax)};");
        _w.Line(_names.Inline);
        _w.Open($"internal static void __ReadItem(ref byte item, {T} value, bool contiguous)");
        if (read.Block)
        {
            _w.Open("if (contiguous)");
            EmitRawParts(offsets, "item", "value");
            _w.Line("return;");
            _w.Close();
            _w.Line();
        }

        EmitFixedReads(offsets, "item");
        _w.Close();
    }

    // Only the leading fixed block can use the outer reader's bounds. Framed bodies have their own
    // boundary. The raw-field path reads its whole block even when the field-by-field path delegates.
    internal static int DispatchPrefixSize(TypeModel m)
    {
        if (!HasDispatchRead(m) || m.Tolerant || m.Keyed || m.IsCollection || (m.OutOfLineBody && !m.InlineBody))
            return 0;

        var members = new MemberRange(m.Members, 0, m.Members.Length);
        if (m.RawBodyFields && !m.Construction.Recreate)
            return ConstantSize(members);
        if (m.Inheritance.BaseFormatter.Length != 0)
            return 0;

        var groups = RawBlock.Groups(members);
        return groups.MoveNext() ? ConstantSize(groups.Current) : 0;

        static int ConstantSize(MemberRange block)
        {
            int size = 0;
            for (int i = 0; i < block.Count; i++)
            {
                if (block[i].Raw is not { IsConstant: true } raw)
                    return 0;
                size += raw.Bytes;
            }
            return size;
        }
    }

    public void EmitReadBody()
    {
        if (!_mode.Shallow && HasDispatchRead(_m))
        {
            if (CursorReadOf(_m) is { } cursorRead)
                EmitCursorRead(cursorRead);
            int size = DispatchPrefixSize(_m);
            _w.Line($"internal const int __DispatchPrefixSize = {size.ToString(CultureInfo.InvariantCulture)};");
            if (size != 0)
            {
                string parameters = Signature.ReadParameters(T);
                _w.Line(EmitForwardersReturningSignature("ReadBody", parameters) +
                        " => __ReadDispatchBody(ref reader, ref value, false);");
                _w.Line(_names.Inline);
                _w.Open($"internal static void __ReadDispatchBody({parameters}, bool prefixChecked)");
                _readDispatchPrefix = true;
                EmitReadBodyContents(fresh: false);
                _readDispatchPrefix = false;
                _w.Close();
                return;
            }

            _w.Line(_names.Inline);
            _w.Line($"internal static void __ReadDispatchBody({Signature.ReadParameters(T)}, bool prefixChecked) => default({_m.Self}).ReadBody(ref reader, ref value);");
        }

        if (SplitFresh)
        {
            EmitSplitReadBody();
            return;
        }

        _w.Open(EmitForwardersReturningSignature("ReadBody", Signature.ReadParameters(T)));
        if (CountsStructDepth)
        {
            // A struct that can hold itself (through a collection, a nullable, a Lazy or an interface) opens no class
            // body, so no depth counts its nesting: the reader counts it here, and throws before the stack runs out.
            _w.Line($"reader.EnterStruct(typeof({T}));");
            _w.Open("try");
            EmitReadBodyContents(fresh: false);
            _w.Close();
            _w.Open("finally");
            _w.Line("reader.ExitStruct();");
            _w.Close();
            _w.Close();
            return;
        }

        EmitLocalReadBodyContents(fresh: false);
        _w.Close();
    }

    /// <summary>
    /// The out-of-line body on a local copy of the reader where it can use one (<see cref="TypeModel.LocalReadBody"/>),
    /// else on the caller's. Where a whole payload's body (<see cref="EmitTopReadBody"/>) has the same statements, the
    /// call of that.
    /// </summary>
    private void EmitLocalReadBodyContents(bool fresh, bool present = false)
    {
        bool local = !_mode.Shallow && !_m.InlineBody && _m.LocalReadBody;
        string reader = local ? LocalReaderName : "reader";
        if (local)
        {
            _w.Line($"{Core}Reader {LocalReaderName} = default;");
            _w.Line($"reader.{(Tolerant ? "CopyTo" : "CopyCursorTo")}(ref {LocalReaderName});");
        }

        if (ReadTop && fresh == SplitFresh &&
            (local || !TakesReadCursor(_m.Construction.Recreate ? AllMembers : OwnMembers)))
            _w.Line($"{TopReadBody(_m)}(ref {reader}, ref value);");
        else
            EmitReadBodyContents(fresh, present, reader);
        if (local)
            _w.Line($"{LocalReaderName}.{(Tolerant ? "CopyTo" : "CopyPositionTo")}(ref reader);");
    }

    /// <summary>The local reader of a body that has one (<see cref="EmitLocalReadBodyContents"/>).</summary>
    private const string LocalReaderName = "__r";

    // The reuse body of a split type receives a non-null instance from its forwarder.
    private void EmitReadBodyContents(bool fresh, bool present = false, string reader = "reader")
    {
        string r = reader;
        // The static [NinoOnDeserializing]s, before the instance is taken or created; the rest go with the instance.
        EmitCallbacks(CallbackKind.Deserializing, null);
        if (fresh)
        {
            // The slot held null and the pool, if any, had nothing: a new instance, whose members are null.
            // The test always passes (the callers send a null slot only), but it is kept: a method without a branch
            // gets no profile from tiered PGO, and without one the JIT stops inlining the collection constructors
            // of the member reads. An instance passed in anyway is still read correctly (its members are replaced,
            // not reused).
            ReadIntoLocal(_m.Need(_m.Construction.Creator, nameof(ConstructionModel.Creator)) + "()");
            using (InMode(_mode with { Fresh = true, Target = "__v" }))
                EmitInPlaceMembers(r);
        }
        else if (_m.Construction.Recreate)
            EmitRecreatingRead(r);
        else
            EmitInPlaceRead(r, present);
    }

    /// <summary>
    /// The local <c>__v</c>, which the reads that follow go to (<see cref="BodyMode.Target"/>): the instance in
    /// <c>value</c>, or when null a new one (<paramref name="create"/>) stored in both.
    /// </summary>
    private void ReadIntoLocal(string create)
    {
        _w.Line("var __v = value;");
        _w.Line("if (__v == null)");
        _w.IndentedLine($"value = __v = {create};");
    }

    /// <summary>
    /// The statements of the inlined <c>ReadBody</c> of a <see cref="TypeModel.SplitFresh"/> body (named
    /// <paramref name="body"/>): a null slot is read as a new instance (a pooled type takes one from its pool
    /// first, read as an existing one).
    /// </summary>
    public void EmitFreshForwarder(string body)
    {
        _w.Open("if (value == null)");
        if (_m.Pooled)
        {
            _w.Line($"var __p = {T}.RentFromNinoPool();");
            _w.Open("if (__p == null)");
            _w.Line($"{body}Fresh(ref reader, ref value);");
            _w.Line("return;");
            _w.Close();
            _w.Line("value = __p;");
        }
        else
        {
            _w.Line($"{body}Fresh(ref reader, ref value);");
            _w.Line("return;");
        }

        _w.Close();
        _w.Line($"{body}(ref reader, ref value);");
    }

    private void EmitSplitReadBody()
    {
        string parameters = Signature.ReadParameters(T);
        string body = _mode.Shallow ? "__ReadBodyShallow" : "__ReadBody";
        if (!_mode.Shallow)
        {
            // The shallow twin's forwarder is its struct's (FormatterEmitter).
            _w.Line(_names.Inline);
            _w.Open($"public void ReadBody({parameters})");
            EmitFreshForwarder(body);
            _w.Close();
            _w.Line();
        }

        // Private: the forwarder above (or the __Shallow twin's, nested in this struct) is the only caller, and
        // sends a null slot to {body}Fresh, so value is never null here.
        _w.Line(_names.NoInline);
        _w.Open($"private static void {body}({parameters})");
        EmitLocalReadBodyContents(fresh: false, present: true);
        _w.Close();
        _w.Line();
        _w.Line(_names.NoInline);
        _w.Open($"private static void {body}Fresh({parameters})");
        EmitLocalReadBodyContents(fresh: true);
        _w.Close();
    }

    /// <summary>The method that holds the body a whole payload's read inlines (<see cref="EmitTopReadBody"/>).</summary>
    public static string TopReadBody(TypeModel m) => m.SplitFresh ? "__ReadBodyFreshInline" : "__ReadBodyInline";

    public void EmitTopReadBody()
    {
        // The span entry point owns the reader. Use the member reads that let the JIT promote its fields.
        _w.Line(_names.Inline);
        _w.Open($"private static void {TopReadBody(_m)}({Signature.ReadParameters(T)})");
        using (InMode(_mode with { TopRead = true }))
            EmitReadBodyContents(fresh: SplitFresh);
        _w.Close();
    }

    private void EmitInPlaceRead(string r, bool present)
    {
        if (_m.Kind != FormatterKind.Struct)
        {
            string create = Create(_m, _names.CompactSyntax);
            // The instance in a local (a collection formatter may replace value, so not for collections).
            if (!_m.IsCollection)
            {
                if (present)
                    _w.Line("var __v = value;");
                else
                    ReadIntoLocal(create);
                using (InMode(_mode with { Target = "__v" }))
                    EmitInPlaceMembers(r);
                return;
            }

            _w.Line("if (value == null)");
            _w.IndentedLine($"value = {create};");
        }

        EmitInPlaceMembers(r);
    }

    /// <summary>
    /// The reads of an instance in <see cref="BodyMode.Target"/> (or of a struct in place), in its regions, between
    /// the callbacks around them.
    /// </summary>
    private void EmitInPlaceMembers(string r)
    {
        EmitCallbacks(CallbackKind.Deserializing, _mode.Target);
        EmitInPlaceReads(r);
        EmitCallbacks(CallbackKind.Deserialized, _mode.Target);
    }

    private void EmitInPlaceReads(string r)
    {
        if (_m.TrackReferences)
            _w.Line($"reader.SetReference({_mode.Target});");

        // Keyed: the region holds everything; version tolerant: the members (the elements of a collection come first).
        string outer = r;
        if (_m.Keyed)
            r = BeginRegionRead(r);
        if (_m.IsCollection)
        {
            _w.Line($"default({CollectionFormatter}).Deserialize(ref {r}, ref value);");
            // The elements are the object: a count of -1 (null) would leave nothing to read the members into.
            _w.Line($"{CoreCompilerServices}NinoObject.EnsureElements(value);");
        }

        if (Tolerant)
            r = BeginRegionRead(r);

        if (_m.Inheritance.EmitMembers && !_mode.Shallow && !_mode.Fresh)
            _w.Line($"ReadMembers(ref {r}, {_mode.Target}{(_readDispatchPrefix ? ", prefixChecked" : "")});");
        else
            EmitMemberReads(r, inPlace: true, eof: $"goto {EndLabel};");

        if (Region)
            EndRegionRead(outer);
    }

    /// <summary>The label a version-tolerant read jumps to at the end of its region (one per copy of the reads).</summary>
    private string EndLabel => _mode.Fresh ? "__endFresh" : "__end";

    private bool UsesReadCursor => !_mode.TopRead && !_m.Keyed && _m.Kind != FormatterKind.Struct;

    /// <summary>Whether the reads of <paramref name="members"/> from the caller's reader take a cursor of their own.</summary>
    private bool TakesReadCursor(MemberRange members) =>
        UsesReadCursor && members.Count != 0 && (Tolerant || HasCursorBatch(members));

    /// <summary>Opens the region of the members (<c>__reader</c>, read from <paramref name="r"/>).</summary>
    private string BeginRegionRead(string r)
    {
        if (UsesReadCursor)
        {
            _w.Line($"long __region = {r}.OpenCursorRegion();");
            return r;
        }

        _w.Line($"var __reader = {r}.ReadRegion();");
        return "__reader";
    }

    /// <summary>
    /// Closes the region, the target of the version-tolerant reads' jump when it ends before the members do.
    /// </summary>
    private void EndRegionRead(string outer)
    {
        if (Tolerant)
        {
            // These members do not register references or queue deferred bodies.
            // ReadRegion still validates a section written by a newer version whose members we do not read.
            bool readContext = _m.IsCollection || !_m.Members.All(PreservesReadContext);
            if (UsesReadCursor)
            {
                _w.Line($"{outer}.CloseCursorRegion(__region, {(readContext ? "true" : "false")});");
                return;
            }

            if (!readContext)
            {
                _w.Line(EndLabel + ":;");
                return;
            }

            _w.Line(EndLabel + ":");
        }

        _w.Line($"{outer}.EndRegion(in __reader);");
    }

    /// <summary>Reads every member into locals, then constructs the instance from them.</summary>
    private void EmitRecreatingRead(string r)
    {
        var c = _m.Construction;
        foreach (var member in _m.Members)
            _w.Line($"{member.TypeName} {Local(member)} = default;");
        string outer = r;
        if (Region)
            r = BeginRegionRead(r);
        EmitMemberReads(r, inPlace: false, eof: $"goto {EndLabel};");
        if (Region)
            EndRegionRead(outer);

        if (c.Creator.Length == 0)
        {
            // The name as users write it: not global::-qualified, which the file's alias of the type would replace.
            string name = EscapeString(T.Replace("global::", ""));
            _w.Line($"throw new global::System.NotSupportedException(\"Nino: cannot construct {name}\");");
            return;
        }

        // A class is built in a local and then replaces the old instance (which is recycled); a struct is
        // assigned in place.
        bool isClass = _m.Kind != FormatterKind.Struct;
        string target = isClass ? "__new" : "value";
        string assign = isClass ? "var __new = " : "value = ";

        // The planner already matched each argument to its serialized member name.
        string call = assign + c.Creator + "(" + string.Join(", ", c.Arguments.Select(Local)) + ")";
        var args = c.Arguments.Length > MaxScannedArguments ? new HashSet<string>(c.Arguments) : null;
        bool initialized = false;
        foreach (var member in _m.Members)
        {
            if (!InInitializer(member) || member.Unassignable || IsConstructorArgument(c.Arguments, args, member.Name))
                continue;
            if (!initialized)
            {
                _w.Line(call);
                _w.Open();
                initialized = true;
            }
            _w.Line($"{Identifier(member.SourceName)} = {Local(member)},");
        }
        if (initialized)
            _w.Close(";");
        else
            _w.Line(call + ";");

        foreach (var member in _m.Members)
            if (!InInitializer(member) && !member.Unassignable && !IsConstructorArgument(c.Arguments, args, member.Name))
                _w.Line(Set(_m, member, target, Local(member)));

        if (isClass)
            _w.Line($"{Core}NinoRecycler.Replace(ref value, __new);");
        EmitCallbacks(CallbackKind.Deserialized, "value");
    }

    // An object initializer sets members by their own names, and cannot assign a fixed-size buffer.
    private static bool InInitializer(MemberModel member) =>
        member.Access == MemberAccess.Direct && member.BufferOf == null;

    private static bool IsConstructorArgument(EquatableArray<string> arguments, HashSet<string>? lookup, string name)
    {
        if (lookup != null)
            return lookup.Contains(name);
        foreach (string argument in arguments)
            if (argument == name)
                return true;
        return false;
    }

    /// <param name="eof">
    /// Version tolerant: the statement that ends the reads when the region ends before a member (older data).
    /// </param>
    private void EmitMemberReads(string r, bool inPlace, string eof)
    {
        if (inPlace && _m.RawBodyFields)
        {
            var block = new RawBlock(AllMembers);
            string source = ReadRawBlock(r, block, _readDispatchPrefix);
            _w.Open($"if ({_m.Self}.__Check.Read)");
            if (FlatEmitter.RawParts(_m).Length > 1)
            {
                _w.Line($"ref byte __raw = ref {source};");
                source = "__raw";
            }

            EmitRawParts(block.Offsets, source, _mode.Target);
            _w.Close();
            _w.Open("else");
            EmitMemberReadsCore(r, inPlace, eof);
            _w.Close();
            return;
        }

        EmitMemberReadsCore(r, inPlace, eof);
    }

    /// <summary>
    /// A body of raw fields read from <paramref name="p"/> (each member at its offset) where the startup check holds: each
    /// block by one copy, the fields beside the blocks one by one.
    /// </summary>
    private void EmitRawParts(string[] offsets, string p, string target)
    {
        foreach (var part in FlatEmitter.RawParts(_m))
        {
            string offset = offsets[part.Member];
            string source = offset == "0" ? p : $"{CoreCompilerServices}NinoUnsafe.Add(ref {p}, {offset})";
            _w.Line(part.Kind == FlatItemKind.Block
                ? $"{FlatEmitter.BlockType(_m, part, _m.Self + ".")}.Read(ref {source}, " +
                  $"ref {CoreCompilerServices}NinoMemberAccess.Bytes(in {target}));"
                : Set(_m, _m.Members[part.Member], target, ReadRaw(_m.Members[part.Member], p, offset)));
        }
    }

    private void EmitMemberReadsCore(string r, bool inPlace, string eof)
    {
        _blocks = 0;
        // Base members through the base formatter (in place only: recreated types read everything into locals).
        bool delegates = inPlace && Delegates;
        var members = inPlace ? OwnMembers : AllMembers;
        if (delegates)
            _w.Line($"{BaseFormatter}.ReadMembers(ref {r}, {_mode.Target});");

        if (_m.Keyed)
        {
            EmitKeyedReads(members, r, inPlace);
            return;
        }

        // A local reader already is a cursor in registers.
        bool cursor = r != LocalReaderName && TakesReadCursor(members);
        if (cursor)
            TakeReadCursor(r, declare: true);
        bool dispatchPrefix = _readDispatchPrefix && !delegates;
        foreach (var group in RawBlock.Groups(members))
        {
            if (dispatchPrefix)
            {
                EmitRawBlockRead(group, new RawBlock(group), r, inPlace, cursor, dispatchPrefix: true);
                dispatchPrefix = false;
                continue;
            }

            if (group.Count == 1)
            {
                if (Tolerant)
                    EmitMemberEnd(r, cursor, eof);
                EmitMemberRead(group[0], r, inPlace, cursor);
                continue;
            }

            var block = new RawBlock(group);
            if (!Tolerant)
            {
                EmitRawBlockRead(group, block, r, inPlace, cursor);
                continue;
            }

            // Data written by an older version may end before any member (the rest keep their current or default
            // value); members appended by a newer one are skipped with the region. A run of raw members that is
            // all there (always, but for older data) is read as one block, under one check.
            string remaining = cursor ? "__avail" : $"{r}.Remaining";
            _w.Open($"if ((uint){remaining} >= {(block.IsConstant ? block.Total : $"(uint)({block.Total})")})");
            EmitRawBlockRead(group, block, r, inPlace, cursor);
            _w.Close();
            _w.Open("else");
            for (int i = 0; i < group.Count; i++)
            {
                EmitMemberEnd(r, cursor, eof);
                EmitMemberRead(group[i], r, inPlace, cursor);
            }

            _w.Close();
        }

        if (cursor)
        {
            if (Tolerant)
                _w.Line("__commitCursor:");
            GiveReadCursor(r);
        }
    }

    private static bool HasCursorBatch(MemberRange members)
    {
        // Positional string reads update the caller's reader from the decoder's result. Keeping a second
        // cursor live across those calls increases register pressure on SysV x64.
        for (int i = 0; i < members.Count; i++)
            if (members[i].IsString)
                return false;

        bool previous = false;
        foreach (var group in RawBlock.Groups(members))
        {
            bool direct = group[0].Raw != null || group[0].NullableFixedWire || CursorNullable(group[0]) >= 0;
            if (previous && direct)
                return true;
            previous = direct;
        }

        return false;
    }

    private void EmitMemberEnd(string reader, bool cursor, string eof) =>
        _w.Line(cursor ? "if (__avail <= 0) goto __commitCursor;" : $"if ({reader}.Eof) {eof}");

    private void TakeReadCursor(string reader, bool declare)
    {
        _w.Line($"{(declare ? "ref byte " : "")}__cur = ref {reader}.TakeCursor();");
        _w.Line($"{(declare ? "int " : "")}__avail = {reader}.Remaining;");
    }

    private void GiveReadCursor(string reader) => _w.Line($"{reader}.GiveCursor(ref __cur, __avail);");

    private void AdvanceReadCursor(string size)
    {
        _w.Line($"__cur = ref {Core}Reader.AdvanceCursor(ref __cur, {size});");
        _w.Line($"__avail -= {size};");
    }

    private string TakeRawBlock(string size, bool dispatchPrefix)
    {
        string p = "__p" + _blocks++;
        if (dispatchPrefix)
            _w.Line("if (!prefixChecked)");
        _w.Line($"{(dispatchPrefix ? "    " : "")}{Core}Reader.CheckCursorBlock({size}, __avail);");
        _w.Line($"ref byte {p} = ref __cur;");
        AdvanceReadCursor(size);
        return p;
    }

    /// <summary>A read of the raw <paramref name="member"/> at <paramref name="offset"/> of block <paramref name="p"/>.</summary>
    private static string ReadRaw(MemberModel member, string p, string offset) => member.Raw!.Read switch
    {
        RawRead.Bool => $"{CoreCompilerServices}NinoUnsafe.ReadBool(ref {p}, {offset})",
        RawRead.Bools => $"{CoreCompilerServices}NinoUnsafe.ReadBools<{member.TypeName}>(ref {p}, {offset})",
        RawRead.Checked => $"{CoreCompilerServices}NinoUnsafe.ReadChecked<{member.TypeName}>(ref {p}, {offset})",
        _ => $"{CoreCompilerServices}NinoUnsafe.Read<{member.TypeName}>(ref {p}, {offset})",
    };

    /// <summary>The raw members of <paramref name="group"/>, read from one block of <paramref name="r"/>.</summary>
    private void EmitRawBlockRead(MemberRange group, RawBlock block, string r, bool inPlace, bool cursor,
        bool dispatchPrefix = false)
    {
        string p;
        if (cursor)
            p = TakeRawBlock(block.Total, dispatchPrefix);
        else
        {
            p = "__p" + _blocks++;
            _w.Line($"ref byte {p} = ref {ReadRawBlock(r, block, dispatchPrefix)};");
        }

        EmitRawBlockStores(group, block, p, inPlace);
    }

    private static string ReadRawBlock(string reader, RawBlock block, bool dispatchPrefix) => dispatchPrefix
        ? $"{reader}.ReadDispatchPrefix({block.Total}, prefixChecked)"
        : $"{reader}.ReadBlock({block.Total})";

    /// <summary>The raw members of <paramref name="group"/> stored from block <paramref name="p"/>, one by one.</summary>
    private void EmitRawBlockStores(MemberRange group, RawBlock block, string p, bool inPlace)
    {
        // A bool through its own read, which rejects a byte other than 0 or 1; types with values to check in
        // Untrusted mode through theirs.
        for (int i = 0; i < group.Count; i++)
            _w.Line(Store(_m, group[i], inPlace, ReadRaw(group[i], p, block.Offsets[i]), _mode.Target));
    }

    /// <summary>Reads one member: raw members directly, others through their formatter.</summary>
    private void EmitMemberRead(MemberModel member, string r, bool inPlace, bool cursor = false)
    {
        if (member.Raw is { } raw)
        {
            if (cursor)
            {
                _w.Line(Store(_m, member, inPlace, ReadRaw(member, TakeRawBlock(raw.Expression, false), "0"),
                    _mode.Target));
                return;
            }

            _w.Line(Store(_m, member, inPlace, member.Raw.Read switch
            {
                RawRead.Bool => $"{r}.ReadBool()",
                RawRead.Bools => ReadRaw(member, $"{r}.ReadBlock({raw.Expression})", "0"),
                RawRead.Checked => $"{r}.ReadChecked<{member.TypeName}>()",
                _ => $"{r}.UnsafeRead<{member.TypeName}>()",
            }, _mode.Target));
            return;
        }

        // An existing instance's string is passed in, and kept when unchanged; a new instance's is null.
        bool existing = inPlace && !(_mode.Fresh && member.Fresh);
        if (existing && member.IsString && member.PlainStore)
        {
            // An unchanged string (kept by the read) is not stored again: a store into an existing object is a write
            // barrier call. Only where the store does nothing else (a field, an auto-property's setter).
            _w.Open();
            _w.Line($"var __c = {Get(_m, member, _mode.Target)};");
            _w.Line($"var __s = {EmitDirectRead(member, r, "__c", cursor)};");
            _w.Line("if (!object.ReferenceEquals(__s, __c))");
            _w.Line("    " + Set(_m, member, _mode.Target, "__s"));
            _w.Close();
            return;
        }

        if (cursor && member.IsString)
            _w.Open();
        var direct = EmitDirectRead(member, r, existing ? Get(_m, member, _mode.Target) : null, cursor);
        if (direct != null)
        {
            _w.Line(Store(_m, member, inPlace, direct, _mode.Target));
            if (cursor)
                _w.Close();
            return;
        }

        if (!inPlace)
        {
            EmitFormatterRead(member, r, Local(member), cursor);
            return;
        }

        if (_mode.Fresh && member.Fresh)
        {
            // The member of a new instance is null: read from a null local, which the formatter (inlined) knows,
            // so its reuse path folds away; then stored.
            _w.Open();
            _w.Line($"{member.TypeName} __t = null;");
            EmitFormatterRead(member, r, "__t", cursor);
            _w.Line(Set(_m, member, _mode.Target, "__t"));
            _w.Close();
            return;
        }

        var reference = Ref(_m, member, _mode.Target);
        if (reference != null)
        {
            EmitFormatterRead(member, r, reference, cursor);
            return;
        }

        // Properties: read through a local so the existing instance is reused, then assign it back.
        _w.Open();
        _w.Line($"var __t = {Get(_m, member, _mode.Target)};");
        EmitFormatterRead(member, r, "__t", cursor);
        _w.Line(Set(_m, member, _mode.Target, "__t"));
        _w.Close();
    }

    private string? EmitDirectRead(MemberModel member, string reader, string? current, bool cursor)
    {
        if (!cursor)
            return DirectRead(member, reader, current);
        if (!member.IsString)
            return null;

        string method = (member.Traits & FormatterTraits.String) != 0 ? "ReadCursorString" : "ReadCursorUtf8";
        _w.Line($"var __text = {Core}Reader.{method}(ref __cur, __avail, {current ?? "null"});");
        AdvanceReadCursor("__text.Size");
        return "__text.Value";
    }

    // The fixed-width built-ins read only their wire value, with no reference or deferral context.
    private static int FixedBuiltInBytes(string formatter) => formatter switch
    {
        Core + "DateTimeOffsetFormatter" => NinoWire.DateTimeOffsetSize,
        Core + "IntPtrFormatter" or Core + "UIntPtrFormatter" => sizeof(long),
        _ => -1,
    };

    private static int CursorNullable(MemberModel member)
    {
        var formatter = member.Formatter;
        if (formatter.Name == Core + "UnmanagedNullableFormatter")
            return 0;
        return formatter.Name == Core + "NullableFormatter" && formatter.Args.Length == 2
            ? FixedBuiltInBytes(formatter.Args[1].Name)
            : -1;
    }

    /// <summary>Whether a member's read passes the reader's address to no call that is not inlined.</summary>
    private static bool KeepsReaderLocal(MemberModel member) =>
        member.StructBody == StructBodyKind.Inline || (member.Traits & FormatterTraits.Flat) != 0;

    private void EmitFormatterRead(MemberModel member, string reader, string value, bool cursor)
    {
        int fixedSize = cursor ? CursorNullable(member) : -1;
        if (cursor && (fixedSize >= 0 || member.NullableFixedWire))
        {
            _w.Open();
            string read;
            if (fixedSize == 0)
                read = $"{Core}Reader.ReadCursorNullableRaw(ref __cur, __avail, ref {value})";
            else
            {
                var args = member.Formatter.Args;
                string size = fixedSize > 0 ? ", " + fixedSize.ToString(CultureInfo.InvariantCulture) : "";
                read = $"{Core}Reader.ReadCursorNullable<{args[0]}, {args[1]}>(ref __cur, __avail, ref {value}{size})";
            }
            _w.Line($"int __size = {read};");
            AdvanceReadCursor("__size");
            _w.Close();
            return;
        }

        if (cursor)
            GiveReadCursor(reader);
        string formatter = Formatter(member);
        if (reader == LocalReaderName && !KeepsReaderLocal(member))
        {
            // An outlined member must take the caller's ref, not the hot body's local reader. A tolerant struct's
            // frame also bounds the data (netstandard keeps a span and a position).
            string copy = Tolerant ? "CopyCursorTo" : "CopyPositionTo";
            _w.Line($"{LocalReaderName}.{copy}(ref reader);");
            _w.Line($"default({formatter}).Deserialize(ref reader, ref {value});");
            _w.Line($"reader.{copy}(ref {LocalReaderName});");
        }
        else
            _w.Line($"default({formatter}).Deserialize(ref {reader}, ref {value});");
        if (cursor)
            TakeReadCursor(reader, declare: false);
    }

}
