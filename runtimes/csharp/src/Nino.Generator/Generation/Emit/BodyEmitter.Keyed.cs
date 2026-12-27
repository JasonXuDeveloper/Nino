using MemberGroups = Nino.Generator.Generation.Emit.RawBlock.MemberGroups;
using MemberRange = Nino.Generator.Generation.Emit.RawBlock.MemberRange;
using static Nino.Generator.Generation.Emit.MemberCode;
using static Nino.Generator.Generation.TypeNames;

namespace Nino.Generator.Generation.Emit;

internal sealed partial class BodyEmitter
{
    /// <summary>
    /// Each member as (key, length, value). Consecutive raw members share one reservation, which also holds the key
    /// and length of the member after them; any other member's key and length are one reservation.
    /// </summary>
    private void EmitKeyedWrites(MemberGroups groups, bool batch = true, string lengthPrefix = "__l")
    {
        int lengths = 0;
        MemberRange run = default;
        while (groups.MoveNext())
        {
            if (batch && TryBoundedRun(ref groups, out var bounded))
            {
                if (run.Count != 0)
                {
                    var pending = new RawBlock(run, headers: true);
                    EmitRawBlock(run, pending, $"writer.Reserve({pending.Total})");
                    run = default;
                }
                EmitBoundedRun(bounded, keyed: true);
                continue;
            }

            var group = groups.Current;
            var first = group[0];
            if (first.Raw != null)
            {
                run = group;
                continue;
            }

            string l = lengthPrefix + lengths++;
            var block = new RawBlock(run, headers: true);
            // A member that cannot defer only needs its length patched.
            bool patchOnly = CanPatchMember(first);
            string reserve;
            if (patchOnly)
            {
                _w.Line($"int {l} = writer.Position + {block.Plus(NinoWire.KeySize)};");
                reserve = $"writer.Reserve({block.Plus(NinoWire.KeySize + NinoWire.LengthSize)})";
            }
            else
            {
                reserve = $"writer.BeginRegionAfter({block.Plus(NinoWire.KeySize)}, out int {l})";
            }
            string p = run.Count != 0 ? EmitRawBlock(run, block, reserve) : "__p" + _blocks++;
            if (run.Count == 0)
                _w.Line($"ref byte {p} = ref {reserve};");
            _w.Line($"{CoreCompilerServices}NinoUnsafe.Write(ref {p}, {block.Total}, {first.Key});");
            run = default;
            EmitFormatterWrite(first);
            _w.Line($"writer.{(patchOnly ? "PatchLength" : "EndRegion")}({l});");
        }

        if (run.Count != 0)
        {
            var block = new RawBlock(run, headers: true);
            EmitRawBlock(run, block, $"writer.Reserve({block.Total})");
        }
    }

    internal static bool PreservesReadContext(MemberModel member) =>
        member.Raw != null || (member.Traits & FormatterTraits.PreservesReadContext) != 0;

    /// <summary>
    /// (key, length) as the int64 a reader sees, for raw members of constant size, as an argument; else null.
    /// </summary>
    private static string? KeyHeader(MemberModel member)
    {
        if (member.Raw is not { IsConstant: true } raw)
            return null;
        // Reader rejects big-endian hosts before reading any headers.
        return $"{PackKeyHeader(member.Key, raw.Bytes)}L";
    }

    private static long PackKeyHeader(int key, int size) => (long)size << 32 | unchecked((uint)key);

    /// <summary>
    /// Reads members written in declaration order straight through (raw members check key and length with one
    /// 8-byte compare). Any other key (a member only the writer or only this type has, another order) is looked up
    /// once, and the reads go on in order from the member it names. So each member's read is in the body once, and data
    /// of another version takes the same reads as this type's own.
    /// </summary>
    private void EmitKeyedReads(MemberRange members, string r, bool inPlace)
    {
        for (int i = 0; i < members.Count; i++)
        {
            var member = members[i];
            var header = KeyHeader(member);
            if (KeyedLocal(member, i) is var (type, local))
            {
                _w.Line($"if (!{r}.TryReadKeyed({header}, out {type} {local})) goto __keyed;");
                _w.Line($"__read{i}:");
                string value = type == "byte" && member.Raw!.Read == RawRead.Bool
                    ? $"{CoreCompilerServices}NinoUnsafe.ReadBool(ref {local}, 0)" : local;
                _w.Line(Store(_m, member, inPlace, value, _mode.Target));
                continue;
            }

            _w.Line(header != null
                ? $"if (!{r}.TryReadInt64({header})) goto __keyed;"
                : $"if (!{r}.TryReadInt32({member.Key})) goto __keyed;");
            _w.Line($"__read{i}:");
            if (header != null)
                EmitMemberRead(member, r, inPlace);
            else
                EmitKeyedRegionRead(member, r, inPlace);
        }

        if (members.Count == 0)
        {
            _w.Open($"while (!{r}.Eof)");
            _w.Line($"{r}.UnsafeRead<int>();");
            _w.Line($"{r}.ReadRegion();");
            _w.Close();
            return;
        }

        _w.Line("__keyed:");
        _w.Open($"while (!{r}.Eof)");
        _w.Open($"switch ({r}.UnsafeRead<int>())");
        for (int i = 0; i < members.Count; i++)
        {
            var member = members[i];
            _w.Line($"case {member.Key}:");
            // Data written before a [NinoFormerName] rename; writes always use the current name.
            foreach (int formerKey in member.FormerKeys)
                _w.Line($"case {formerKey}:");
            using (_w.Indent())
            {
                // The rest of what the check in order takes at once.
                if (KeyHeader(member) != null)
                    _w.Line($"{CoreCompilerServices}NinoKeyedEntry.ReadLength(ref {r}, {member.Raw!.Bytes});");
                if (KeyedLocal(member, i) is var (type, local))
                    _w.Line($"{local} = {r}.UnsafeRead<{type}>();");
                _w.Line($"goto __read{i};");
            }
        }

        // A member this type does not have is skipped with its entry.
        _w.Line("default:");
        using (_w.Indent())
        {
            _w.Line($"{r}.ReadRegion();");
            _w.Line("break;");
        }
        _w.Close();
        _w.Close();
    }

    /// <summary>
    /// The local a raw member read as it lies is stored from, and its type (a bool's byte, which its store checks);
    /// null for a member read by a statement of its own.
    /// </summary>
    private static (string Type, string Local)? KeyedLocal(MemberModel member, int index) => member.Raw switch
    {
        { IsConstant: true, Read: RawRead.Bool } => ("byte", "__k" + index),
        { IsConstant: true, Read: RawRead.Plain } => (member.TypeName, "__k" + index),
        _ => null,
    };

    /// <summary>A member's entry after its key: a region that the value fills exactly.</summary>
    private void EmitKeyedRegionRead(MemberModel member, string r, bool inPlace)
    {
        _w.Open();
        _w.Line($"var __m = {r}.ReadRegion();");
        EmitMemberRead(member, "__m", inPlace);
        // A context-preserving member only needs the exact-length check.
        string end = PreservesReadContext(member) ? "if (!__m.Eof) " : "";
        _w.Line($"{end}{r}.EndMember(in __m);");
        _w.Close();
    }
}
