using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using MemberGroups = Nino.Generator.Generation.Emit.RawBlock.MemberGroups;
using MemberRange = Nino.Generator.Generation.Emit.RawBlock.MemberRange;
using static Nino.Generator.Generation.Emit.MemberCode;
using static Nino.Generator.Generation.TypeNames;

namespace Nino.Generator.Generation.Emit;

internal sealed partial class BodyEmitter
{
    private void EmitMemberWrites(bool batch = true)
    {
        _blocks = 0;
        if (Delegates)
            _w.Line($"{BaseFormatter}.WriteMembers(value, ref writer);");
        if (_m.Keyed)
        {
            EmitKeyedWrites(RawBlock.Groups(AllMembers), batch);
            return;
        }

        EmitPositionalWrites(RawBlock.Groups(OwnMembers), batch);
    }

    private bool EmitPolymorphicStringPrefix()
    {
        if (_m.Kind != FormatterKind.Polymorphic || Delegates || _m.Tolerant || _m.Keyed)
            return false;

        var members = OwnMembers;
        if (members.Count != 3 ||
            members[0] is not { Raw.IsConstant: true, IsProperty: false, Access: MemberAccess.Direct } ||
            members[1] is not { IsProperty: false, Access: MemberAccess.Direct } text ||
            Formatter(text) != Core + "StringFormatter" ||
            members[2] is not { Raw.IsConstant: true, IsProperty: false, Access: MemberAccess.Direct })
            return false;

        // Direct fields have no getters to call before growing the writer. Use the same string reference for its
        // bound and its payload, including the slack the SIMD encoder reserves.
        string beforeSize = members[0].Raw!.Bytes.ToString(CultureInfo.InvariantCulture);
        string afterSize = members[2].Raw!.Bytes.ToString(CultureInfo.InvariantCulture);
        string fixedSize = (members[0].Raw!.Bytes + members[2].Raw!.Bytes).ToString(CultureInfo.InvariantCulture);
        _w.Line($"string __text = {Get(_m, text, "value")};");
        _w.Line($"ref byte __textItem = ref {CompilerServices}Unsafe.As<string, byte>(ref __text);");
        _w.Line($"var __string = default({CoreCompilerServices}NinoUtf16Item);");
        _w.Line("long __bound = __string.MaxSize(ref __textItem);");
        _w.Line("ref byte __start = ref writer.UnsafeCursor(out int __available);");
        _w.Open($"if (__bound + {fixedSize} <= __available)");
        _w.Line(RawWrite(_m, members[0], "__start", "0"));
        _w.Line($"int __after = {beforeSize} + __string.WriteAt(ref {CompilerServices}Unsafe.Add(ref __start, {beforeSize}), (int)__bound, ref __textItem);");
        _w.Line(RawWrite(_m, members[2], "__start", "__after"));
        _w.Line($"int __written = __after + {afterSize};");
        _w.Line($"writer.UnsafeSetCursor(ref {CompilerServices}Unsafe.Add(ref __start, __written), __available - __written);");
        _w.Line("return;");
        _w.Close();
        _w.Line();
        return true;
    }

    /// <summary>
    /// A version-tolerant or keyed body whose first members are raw values (written here, not by a base's
    /// WriteMembers, nor after a collection's elements): the region's length and those members (keyed: with their
    /// headers) in one reservation, one capacity check rather than two.
    /// </summary>
    private bool TryEmitRegionWithBlock()
    {
        if (Delegates || _m.IsCollection)
            return false;
        var groups = RawBlock.Groups(OwnMembers);
        if (!groups.MoveNext() || groups.Current[0].Raw == null)
            return false;
        // Keep the leading fixed fields in a mixed run. The ordinary region writer opens the header separately.
        var mixed = groups;
        if (TryBoundedRun(ref mixed, out _))
            return false;
        _blocks = 0;
        var first = groups.Current;
        var block = new RawBlock(first, headers: _m.Keyed, start: NinoWire.LengthSize);
        if (first.Count == OwnMembers.Count)
        {
            // Raw stores cannot defer any bodies, so there is no open region or length to patch.
            EmitRawBlock(first, block, $"writer.ReserveFixedRegion({block.Plus(-NinoWire.LengthSize)})");
            return true;
        }

        bool patchOnly = CanPatchBody;
        if (patchOnly)
            _w.Line("int __length = writer.Position;");
        EmitRawBlock(first, block, patchOnly ? $"writer.Reserve({block.Total})" : $"writer.BeginRegion({block.Total}, out int __length)");
        if (_m.Keyed)
            EmitKeyedWrites(groups);
        else
            EmitPositionalWrites(groups);
        _w.Line(patchOnly ? "writer.PatchLength(__length);" : "writer.EndRegion(__length);");
        return true;
    }

    /// <summary>
    /// The raw members of <paramref name="block"/> (keyed: each after its key and length) in the reservation that
    /// <paramref name="reserve"/> returns.
    /// </summary>
    private string EmitRawBlock(MemberRange group, RawBlock block, string reserve, bool presence = false)
    {
        string p = "__p" + _blocks++;
        _w.Line($"ref byte {p} = ref {reserve};");
        if (presence)
            _w.Line($"{p} = {NinoWire.NotNull};");
        bool headers = block.HeaderOffsets.Length != 0;
        for (int i = 0; i < group.Count; i++)
        {
            if (headers)
            {
                var member = group[i];
                string keyOffset = block.HeaderOffsets[2 * i];
                // Writer only accepts little-endian hosts, so the key occupies the low word.
                if (member.Raw is { IsConstant: true } raw)
                    _w.Line($"{CoreCompilerServices}NinoUnsafe.Write(ref {p}, {keyOffset}, {PackKeyHeader(member.Key, raw.Bytes)}L);");
                else
                {
                    _w.Line($"{CoreCompilerServices}NinoUnsafe.Write(ref {p}, {keyOffset}, {member.Key});");
                    _w.Line($"{CoreCompilerServices}NinoUnsafe.Write(ref {p}, {block.HeaderOffsets[2 * i + 1]}, {member.Raw!.Expression});");
                }
            }

            _w.Line(RawWrite(_m, group[i], p, block.Offsets[i]));
        }

        return p;
    }

    public void EmitCursorRowSerialize()
    {
        _blocks = 0;
        _w.Open(Signature.Serialize(T));
        _w.Open("if (value == null)");
        _w.Line($"writer.UnsafeWrite((byte){NinoWire.Null});");
        _w.Line("return;");
        _w.Close();

        // A leaf has no reference header or callback between the flag and the leading fixed fields.
        var groups = RawBlock.Groups(OwnMembers);
        groups.MoveNext();
        if (TryBoundedRun(ref groups, out var bounded))
        {
            EmitBoundedRun(bounded, keyed: false, presence: true);
            EmitPositionalWrites(groups);
            _w.Close();
            return;
        }

        var first = groups.Current;
        var block = new RawBlock(first, start: 1);
        EmitRawBlock(first, block, $"writer.Reserve({block.Total})", presence: true);
        EmitPositionalWrites(groups);
        _w.Close();
    }

    private void EmitPositionalWrites(MemberGroups groups, bool batch = true)
    {
        while (groups.MoveNext())
        {
            if (batch && TryBoundedRun(ref groups, out var bounded))
            {
                EmitBoundedRun(bounded, keyed: false);
                continue;
            }

            var group = groups.Current;
            var first = group[0];
            if (first.Raw == null)
            {
                EmitFormatterWrite(first);
                continue;
            }

            if (group.Count == 1)
            {
                if (WriteFrom(_m, first) != null)
                {
                    _w.Line(RawWrite(_m, first, $"writer.Reserve({first.Raw!.Expression})", "0"));
                    continue;
                }

                string method = RawBlock.IsStruct(first) ? "WriteValue" : "UnsafeWrite";
                _w.Line($"writer.{method}<{first.TypeName}>({Get(_m, first, "value")});");
                continue;
            }

            var block = new RawBlock(group);
            EmitRawBlock(group, block, $"writer.Reserve({block.Total})");
        }
    }

    private static bool TryBoundedRun(ref MemberGroups groups, out MemberRange run)
    {
        int count = BoundedMemberCount(groups.Remaining, out bool variable);
        if (!variable || count < 2 || count < groups.Current.Count)
        {
            run = default;
            return false;
        }
        run = groups.Remaining.Slice(0, count);
        groups.Consume(count);
        return true;
    }

    private static int BoundedMemberCount(MemberRange members, out bool variable)
    {
        int count = 0, texts = 0, sequences = 0;
        variable = false;
        for (; count < members.Count; count++)
        {
            var member = members[count];
            // A getter may change a later member, so only capture direct fields in advance.
            if (member.IsProperty || member.Access is not (MemberAccess.Direct or MemberAccess.Cast) ||
                member.Raw is { IsConstant: false } ||
                (member.Raw == null && !IsBoundedString(member) && RawSequenceElement(member) == null && SlotBound(member) == 0))
                break;
            // Keep sizing a later string out of the copy of the current one (#589).
            if (IsBoundedString(member) && ++texts > 1)
                break;
            // Leave the next sequence to its own copy. Capturing several backing buffers together slows large meshes.
            if (RawSequenceElement(member) != null && ++sequences > 1)
                break;
            variable |= member.Raw == null;
        }
        return count;
    }

    private static bool IsBoundedString(MemberModel member) => member.Formatter.Name == Core + "StringFormatter";

    private static FormatterRef? RawSequenceElement(MemberModel member) => member.Formatter.Name switch
    {
        Core + "UnmanagedArrayFormatter" => member.Formatter.Args[0],
        Core + "UnmanagedListFormatter" => member.Formatter.Args[member.Formatter.Args.Length - 1],
        _ => null,
    };

    private static int SlotBound(MemberModel member) =>
        member.Formatter.Name == Core + "UnmanagedNullableFormatter" && !member.Formatter.Open
            ? FlatRules.SlotBytes(member)
            : 0;

    /// <summary>Whether a window's size is known before its stores: its members are raw but for a raw sequence.</summary>
    private static bool IsExactRun(MemberRange run)
    {
        for (int i = 0; i < run.Count; i++)
            if (run[i].Raw == null && RawSequenceElement(run[i]) == null)
                return false;
        return true;
    }

    private void EmitBoundedRun(MemberRange run, bool keyed, bool presence = false)
    {
        string id = "__run" + _blocks++;
        string start = id + "Start", available = id + "Available", size = id + "Size", end = id + "End";
        string bound = EmitBoundedSize(run, keyed, id, out string layoutChecks, presence ? 1 : 0);
        _w.Line($"ref byte {start} = ref writer.UnsafeCursor(out int {available});");
        _w.Line($"long {size} = 0L + {bound};");
        _w.Open($"if ((ulong){size} <= (uint){available}{layoutChecks})");
        bool exact = IsExactRun(run);
        if (exact)
        {
            _w.Line($"ref byte {end} = ref {CompilerServices}Unsafe.Add(ref {start}, (nint){size});");
            _w.Line($"writer.UnsafeSetCursor(ref {end}, {available} - (int){size});");
        }
        if (presence)
            _w.Line($"{start} = {NinoWire.NotNull};");
        string written = EmitBoundedStores(run, keyed, id, start, exact ? end : null, "", presence ? 1 : 0);
        if (!exact)
            _w.Line($"writer.UnsafeSetCursor(ref {CompilerServices}Unsafe.Add(ref {start}, {written}), {available} - ({written}));");
        _w.Close();
        _w.Open("else");
        _w.Line($"writer.UnsafeSetPosition({id}Slow(value, writer.UnsafeBuffer, writer.Position));");
        _w.Close();
        // Pass the owner and position so the cold call needs neither a Writer argument home nor a return buffer.
        _w.Line("[global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]");
        _w.Open($"static int {id}Slow({T} value, {Core}NinoArrayBufferWriter buffer, int position)");
        _w.Line($"var writer = new {Core}Writer(buffer);");
        _w.Line("writer.UnsafeSetPosition(position);");
        if (presence)
            _w.Line($"writer.UnsafeWrite((byte){NinoWire.NotNull});");
        if (keyed)
            EmitKeyedWrites(new MemberGroups(run), batch: false, lengthPrefix: id + "Length");
        else
            EmitPositionalWrites(new MemberGroups(run), batch: false);
        _w.Line("return writer.Position;");
        _w.Close();
    }

    private string EmitBoundedSize(MemberRange run, bool keyed, string id, out string layoutChecks, int fixedSize = 0)
    {
        string item = CoreCompilerServices + "NinoUtf16Item";
        string symbolic = "";
        layoutChecks = "";
        HashSet<string>? checkedLayouts = null;
        for (int i = 0; i < run.Count; i++)
        {
            var member = run[i];
            fixedSize += keyed ? NinoWire.KeySize + NinoWire.LengthSize : 0;
            if (member.Raw is { } raw)
                fixedSize += raw.Bytes;
            else if (IsBoundedString(member) || RawSequenceElement(member) != null)
            {
                string snapshot = id + "Snapshot" + i;
                string type = RawSequenceElement(member) is { } element
                    ? $"{CoreCompilerServices}NinoRawItem<{element}>.Sequence"
                    : item + ".Snapshot";
                _w.Line($"var {snapshot} = new {type}({Get(_m, member, "value")});");
                symbolic = RawBlock.AppendSymbolic(symbolic, $"{snapshot}.MaxSize");
            }
            else
            {
                int slot = SlotBound(member);
                fixedSize += slot;
                // The slow formatter converts noncanonical layouts using the runtime's measured offsets.
                // A cursor store is only legal when it does not need that conversion and fits its slot.
                string valueType = member.Formatter.Args[0].ToString();
                if ((checkedLayouts ??= new()).Add(valueType))
                    layoutChecks += $" && {CoreCompilerServices}NinoBlockCheck.ReadsAsIs<{valueType}>()" +
                        $" && {CoreCompilerServices}NinoUnsafe.SizeOf<{valueType}>() == {slot - 1}";
            }
        }

        return RawBlock.Offset(fixedSize, symbolic);
    }

    /// <summary>
    /// The stores of a window behind its check, each at a constant distance: from <paramref name="start"/>, or behind a
    /// member of variable size from where that one ended (<paramref name="ended"/>: the local or, first, the header).
    /// Where the size was known before (<see cref="IsExactRun"/>), the members behind the sequence count back from
    /// <paramref name="end"/> and the sequence comes last: its copy may be a call, and then no more than the writer's
    /// new cursor lives across it (x64 has five registers a call keeps, and a run loop holds its element, its count,
    /// the buffer, the cursor and the free bytes). Returns the bytes written.
    /// </summary>
    private string EmitBoundedStores(MemberRange run, bool keyed, string id, string start, string? end, string ended,
        int offset)
    {
        string from = start, last = "";
        int i = 0;
        if (!keyed && run.Start == 0 && _m.WritePrefixBlocks.Length != 0)
        {
            _w.Line($"__WritePrefix(value, ref {CompilerServices}Unsafe.Add(ref {start}, {RawBlock.Offset(offset, ended)}));");
            for (int prefix = WritePrefixCount(); i < prefix; i++)
                offset += run[i].Raw!.Bytes;
        }
        for (; i < run.Count; i++)
        {
            var member = run[i];
            if (member.Raw is { } raw)
            {
                if (keyed)
                {
                    _w.Line($"{CoreCompilerServices}NinoUnsafe.Write(ref {from}, {RawBlock.Offset(offset, ended)}, {PackKeyHeader(member.Key, raw.Bytes)}L);");
                    offset += NinoWire.KeySize + NinoWire.LengthSize;
                }
                _w.Line(RawWrite(_m, member, from, RawBlock.Offset(offset, ended)));
                offset += raw.Bytes;
                continue;
            }

            string length = RawBlock.Offset(offset + NinoWire.KeySize, ended);
            if (keyed)
            {
                _w.Line($"{CoreCompilerServices}NinoUnsafe.Write(ref {from}, {RawBlock.Offset(offset, ended)}, {member.Key});");
                offset += NinoWire.KeySize + NinoWire.LengthSize;
            }
            string at = RawBlock.Offset(offset, ended);
            if (end != null)
            {
                if (keyed)
                    _w.Line($"{CoreCompilerServices}NinoUnsafe.Write(ref {start}, {length}, (int){id}Snapshot{i}.MaxSize);");
                last = $"{id}Snapshot{i}.WriteAt(ref {CompilerServices}Unsafe.Add(ref {start}, {at}));";
                (from, ended, offset) = (end, "", 0);
                for (int behind = i + 1; behind < run.Count; behind++)
                    offset -= run[behind].Raw!.Bytes + (keyed ? NinoWire.KeySize + NinoWire.LengthSize : 0);
                continue;
            }

            string next = id + "Ended" + i;
            if (SlotBound(member) is var slot && slot == 0)
                _w.Line($"int {next} = {at} + {id}Snapshot{i}.WriteAt(ref {CompilerServices}Unsafe.Add(ref {start}, {at}));");
            else
            {
                string value = id + "Nullable" + i;
                _w.Line($"var {value} = {Get(_m, member, "value")};");
                _w.Line($"{CompilerServices}Unsafe.Add(ref {start}, {at}) = {value}.HasValue ? (byte){NinoWire.NotNull} : (byte){NinoWire.Null};");
                _w.Line($"int {next} = {RawBlock.Offset(offset + 1, ended)};");
                _w.Open($"if ({value}.HasValue)");
                _w.Line($"{CoreCompilerServices}NinoUnsafe.WriteValue(ref {start}, {next}, {value}.GetValueOrDefault());");
                _w.Line($"{next} = {RawBlock.Offset(offset + slot, ended)};");
                _w.Close();
            }
            if (keyed)
                _w.Line($"{CoreCompilerServices}NinoUnsafe.Write(ref {start}, {length}, {next} - ({at}));");
            (ended, offset) = (next, 0);
        }
        if (last.Length != 0)
            _w.Line(last);
        return RawBlock.Offset(offset, ended);
    }

    private int WritePrefixCount()
    {
        int count = 0;
        while (_m.Members[count] is { Raw.IsConstant: true, IsProperty: false, Access: MemberAccess.Direct })
            count++;
        return count;
    }

    public void EmitWritePrefix()
    {
        var blocks = _m.WritePrefixBlocks;
        _w.Line();
        _w.Open("private static class __PrefixLayout");
        _w.Line("internal static readonly bool CanCopy = Prove();");
        _w.Open("private static bool Prove()");
        _w.Line($"var value = {CoreCompilerServices}NinoBlockCheck.Probe<{T}>();");
        _w.Line("return value != null");
        for (int i = 0; i < blocks.Length; i++)
            FlatEmitter.EmitBlockProof(_w, _m, blocks[i], i == blocks.Length - 1 ? ";" : "");
        _w.Close();
        _w.Close();

        _w.Line(_names.Inline);
        _w.Open($"private static void __WritePrefix({T} value, ref byte destination)");
        _w.Open("if (__PrefixLayout.CanCopy)");
        EmitWritePrefixStores(useBlocks: true);
        _w.Line("return;");
        _w.Close();
        EmitWritePrefixStores(useBlocks: false);
        _w.Close();
    }

    private void EmitWritePrefixStores(bool useBlocks)
    {
        int block = 0, offset = 0, count = WritePrefixCount();
        for (int i = 0; i < count;)
        {
            var member = _m.Members[i];
            string start = offset.ToString(CultureInfo.InvariantCulture);
            if (useBlocks && block < _m.WritePrefixBlocks.Length && _m.WritePrefixBlocks[block].Member == i)
            {
                int end = i + _m.WritePrefixBlocks[block++].Count;
                int bytes = 0;
                for (; i < end; i++)
                    bytes += _m.Members[i].Raw!.Bytes;
                _w.Line($"{CoreCompilerServices}NinoUnsafe.Copy(ref {CompilerServices}Unsafe.Add(ref destination, {start}), " +
                        $"ref {CoreCompilerServices}NinoMemberAccess.Bytes(ref {MemberCode.Ref(_m, member, "value")}), {bytes});");
                offset += bytes;
                continue;
            }
            _w.Line(RawWrite(_m, member, "destination", start));
            offset += member.Raw!.Bytes;
            i++;
        }
    }

    /// <summary>The locals of a body that a run writes in its cursor's window (<see cref="DispatchEntry.WindowWrite"/>),
    /// counted as a flat chain's (<see cref="FlatRules.WriteLocals"/>); 0 for one it writes otherwise.</summary>
    internal static int WindowLocals(TypeModel m) =>
        m.RawBody || m.FixedBody ? 0
        : m.FlatDispatchWrite || m.ClosedDispatchChain ? m.Flat!.WriteLocals
        : HasBoundedDispatch(m) ? m.Members.Sum(static member => FlatRules.WriteLocals(
            IsBoundedString(member) ? FlatItemKind.String : SlotBound(member) > 0 ? FlatItemKind.Slot : FlatItemKind.Value))
        : 0;

    private static bool HasBoundedDispatch(TypeModel m)
    {
        if (m.Kind != FormatterKind.SealedClass || !m.IsDispatchTarget || m.IsGeneric || m.IsCollection ||
            m.Depth.Nests || m.Inheritance.EmitMembers || m.Callbacks != null || m.TrackReferences ||
            m.Flat is { WriteSingle: true } || m.Tolerant || m.Keyed)
            return false;
        var all = new MemberRange(m.Members, 0, m.Members.Length);
        // A single sequence already has a counted writer. Its snapshot and dispatch fallback
        // consume the inline budget of the enclosing loop even on the other exact cases.
        if (all.Count < 2 || BoundedMemberCount(all, out bool variable) != all.Count || !variable)
            return false;
        for (int i = 0; i < all.Count; i++)
            if (RawSequenceElement(all[i]) != null)
                return true;
        return false;
    }

    private void EmitBoundedDispatch()
    {
        _w.Line();
        _w.Line(_names.Inline);
        _w.Open($"internal static int __WriteDispatchBody(object instance, int id, ref byte destination, int available, ref {Core}Writer writer)");
        _w.Line($"var value = {CoreCompilerServices}NinoObject.SameType<{T}>(instance);");
        _w.Line("int written = __TryWriteBoundedBody(value, ref destination, available, id);");
        _w.Line("return written != 0 ? written : __WriteDispatchSlow(value, id, ref destination, available, ref writer);");
        _w.Close();

        _w.Line(_names.NoInline);
        _w.Open($"private static int __WriteDispatchSlow({T} value, int id, ref byte destination, int available, ref {Core}Writer writer)");
        _w.Line("writer.UnsafeSetCursor(ref destination, available);");
        _w.Line("writer.UnsafeWrite(id);");
        _w.Line("__WriteUnboundedBody(value, ref writer);");
        _w.Line("return -1;");
        _w.Close();

        _w.Line(_names.Inline);
        _w.Open($"private static int __TryWriteBoundedBody({T} value, ref byte start, int available, int id)");
        string bound = EmitBoundedSize(AllMembers, keyed: false, "__body", out string layoutChecks);
        bool exact = IsExactRun(AllMembers);
        _w.Line("int header = id == 0 ? 0 : sizeof(int);");
        _w.Line($"long size = header + 0L + {bound};");
        _w.Open($"if ((ulong)size <= (uint)available{layoutChecks})");
        _w.Line($"if (header != 0) {CoreCompilerServices}NinoUnsafe.Write(ref start, id);");
        if (exact)
            _w.Line($"ref byte end = ref {CompilerServices}Unsafe.Add(ref start, (nint)size);");
        string written = EmitBoundedStores(AllMembers, keyed: false, "__body", "start", exact ? "end" : null, "header", 0);
        _w.Line($"return {(exact ? "(int)size" : written)};");
        _w.Close();
        _w.Line("return 0;");
        _w.Close();

        _blocks = 0;
        _w.Line(_names.NoInline);
        _w.Open($"private static void __WriteUnboundedBody({Signature.WriteParameters(T)})");
        EmitMemberWrites(batch: false);
        _w.Close();
    }

    private void EmitBoundedBodyCall()
    {
        _w.Line("ref byte start = ref writer.UnsafeCursor(out int available);");
        _w.Line("int written = __TryWriteBoundedBody(value, ref start, available, 0);");
        _w.Open("if (written != 0)");
        _w.Line($"writer.UnsafeSetCursor(ref {CompilerServices}Unsafe.Add(ref start, written), available - written);");
        _w.Close();
        _w.Open("else");
        _w.Line("__WriteUnboundedBody(value, ref writer);");
        _w.Close();
    }

    private void EmitFormatterWrite(MemberModel member)
    {
        string value = Get(_m, member, "value");
        _w.Line(DirectWrite(member, value) ?? $"default({Formatter(member)}).Serialize({value}, ref writer);");
    }
}
