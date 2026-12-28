using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Nino.Generator.Common;

namespace Nino.Generator.Generation;

/// <summary>
/// Whether a class's or struct's body is flat (#355, the generator seam), and its items (<see cref="FlatModel"/>):
/// decided from the body the generator would write, never from a list of member types. A body is flat where it is a
/// sequence of raw members, bools, raw <c>T?</c>s, strings and members whose type is itself flat, and nothing else runs
/// around it: a positional, version-tolerant (its members in a region) or keyed (each a key, a length and its value)
/// class or struct (open items of a positional sealed class can take the run path when closed over raw formatters),
/// neither tracked, pooled, made by a factory or
/// a constructor with arguments, a collection, nor calling callbacks; every member a field or property generated code
/// reads and assigns directly (a field by reference, NinoItemAt; a property through its accessors, NinoPropertyAt),
/// raw, a raw <c>T?</c> or a string written by the built-in formatters, or of a flat non-generic type generated here
/// written by its own formatter (a custom member formatter makes a member none of them), or, in a positional body, a
/// field holding a value tuple of those, which is taken apart into its items (<see cref="TakeApart"/>); a struct only
/// where it holds a reference. A positional class of raw members alone (<see cref="TypeModel.RawBody"/>) has its blocks
/// as its chain, for its runs and the bodies that nest it (<see cref="FlatModel.NestOnly"/>).
/// </summary>
internal static class FlatRules
{
    /// <summary>
    /// The most levels of inlining a flat body's chain takes (<see cref="FlatModel.Levels"/>): each item is a level in
    /// the kernels (a list nested in type arguments), as is each wrapper (a version-tolerant or keyed body's region and
    /// members, a nested body), and the JIT inlines at most 20 levels deep, the kernels' own frames included.
    /// </summary>
    public const int MaxItems = 12;

    /// <summary>
    /// The flat layout of <paramref name="type"/>, or null when its body is not flat. <paramref name="symbols"/> are the
    /// members' symbols in the order of <paramref name="members"/>; <paramref name="facts"/> tells the flat bodies of
    /// member types (<see cref="TypeFacts.Flat"/>).
    /// </summary>
    public static FlatModel? Build(INamedTypeSymbol type, FormatterKind kind, bool rawStruct, NinoFormat format, bool generic,
        bool trackReferences, bool collection, bool pooled, bool callbacks, ConstructionModel construction,
        IReadOnlyList<MemberModel> members, IReadOnlyList<ISymbol> symbols, TypeFacts facts)
    {
        if (!TypeFacts.EnterFlat(type))
            return null; // Reached again while its own body is decided: it holds itself, never flat.
        try
        {
            return facts.Flattened(type, Decide(type, kind, rawStruct, format, generic, trackReferences, collection, pooled,
                callbacks, construction, members, symbols, facts));
        }
        finally
        {
            TypeFacts.ExitFlat(type);
        }
    }

    private static FlatModel? Decide(INamedTypeSymbol type, FormatterKind kind, bool rawStruct, NinoFormat format, bool generic,
        bool trackReferences, bool collection, bool pooled, bool callbacks, ConstructionModel construction,
        IReadOnlyList<MemberModel> members, IReadOnlyList<ISymbol> symbols, TypeFacts facts)
    {
        // A string, a T? or a nested body needs a chain for one value too; a positional body of raw members alone does not
        // (TypeModel.RawBody). A version-tolerant or keyed one is never raw, its region makes it a chain.
        // A struct (not raw: a raw one is a block) composes in place, its runs only, as a pair does: with a reference
        // (a string, or one inside a nested body), so that collections move it through the run kernels (NinoCursor.Own);
        // never in blocks (no startup check).
        bool valueType = kind == FormatterKind.Struct;
        bool positional = format == NinoFormat.Positional;
        // Generic chains run only over value-type arguments, where their accessors have specialized code.
        if (!(valueType ? !rawStruct : kind is FormatterKind.Class or FormatterKind.SealedClass) ||
            trackReferences || collection || pooled || callbacks ||
            construction.Recreate || construction.Factory.Length != 0 ||
            !valueType && !construction.Creator.StartsWith("new ", System.StringComparison.Ordinal) ||
            members.Count == 0 || members.Count != symbols.Count)
            return null;

        bool apart = positional && TakeApart(ref members, ref symbols, facts);
        var nested = new FlatModel?[members.Count];
        bool holdsReference = false, needsChain = !positional, conditionalRaw = false;
        for (int i = 0; i < members.Count; i++)
        {
            var member = members[i];
            if (member.Access != MemberAccess.Direct || member.ConstructionOnly || member.Unassignable ||
                member.Raw?.Read == RawRead.Bools) // no item of a chain checks them
                return null;
            if (generic && member.Formatter.Open)
            {
                if (!positional || kind != FormatterKind.SealedClass ||
                    TypeOf(symbols[i]) is not ITypeParameterSymbol { HasReferenceTypeConstraint: false } ||
                    facts.Symbols.HasCustomFormatter(symbols[i]))
                    return null;
                conditionalRaw = true;
                continue;
            }

            if (member.IsString)
            {
                holdsReference = needsChain = true;
                continue;
            }

            if (IsSlot(member))
            {
                needsChain = true;
                continue;
            }

            if (member.Raw != null || IsNativeWord(member))
                continue;
            if ((nested[i] = Nested(member, symbols[i], facts)) is not { } inner)
                return null;
            // A class is a reference; a flat struct holds one.
            holdsReference = needsChain = true;
        }

        // A positional class of raw members alone, a non-generic one: its chain for its runs (TypeModel.HasFlatHooks) and
        // for the flat bodies that nest it (#452). With value tuples among them it is a body of fixed size
        // (TypeModel.FixedBody), written in one reservation without a chain: declared flat, GenericUnmanagedTupleBase
        // took 1.11 to 1.19 times as long (#491).
        bool nestOnly = !valueType && !needsChain && !conditionalRaw;
        if (valueType ? !holdsReference : !needsChain && (apart || nestOnly && generic))
            return null;

        var offsets = PredictedOffsets(members, symbols);
        var sizes = new int[members.Count];
        var joinable = new bool[members.Count];
        // A tuple's item never joins a block: its predicted offset counts from the tuple.
        for (int i = 0; i < members.Count; i++)
            joinable[i] = members[i].Path.Length == 0 && Joinable(members[i], symbols[i], out sizes[i]);
        bool genericBlock = conditionalRaw && members.Count > 1;
        var items = new List<FlatItem>(members.Count);
        int depth = 0;
        for (int i = 0; i < members.Count;)
        {
            var member = members[i];
            bool property = member.IsProperty;
            if (generic && member.Formatter.Open)
            {
                genericBlock &= symbols[i] is IFieldSymbol;
                items.Add(new FlatItem(FlatItemKind.GenericRaw, i++, 1, property));
                continue;
            }

            genericBlock &= joinable[i];
            if (nested[i] is { } inner)
            {
                // The type's generated Nested (its chain as one item, a type without arguments: #451).
                depth = System.Math.Max(depth, inner.RunDepth);
                items.Add(new FlatItem(FlatItemKind.Nested, i, 1, property, member.Formatter.Name, !inner.ValueType,
                    inner.Checks, inner.Locals, inner.WriteLocals, inner.Levels));
                i++;
                continue;
            }

            if (member.IsString)
            {
                bool utf8 = (member.Traits & FormatterTraits.Utf8String) != 0;
                items.Add(new FlatItem(utf8 ? FlatItemKind.Utf8 : FlatItemKind.String, i++, 1, property));
                continue;
            }

            if (IsSlot(member))
            {
                items.Add(new FlatItem(FlatItemKind.Slot, i++, 1, property));
                continue;
            }

            var raw = FieldRaw(member);
            // A positional class's field whose memory is its bytes on the wire (a primitive, a bool, a raw struct
            // without padding: #444) starts a block, which takes every next member that lies right after it in the
            // object; the startup check proves the offsets, a read checks the bools in the block's bytes (NinoBlockAt's
            // TCheck) and Untrusted mode's values through the chain of fields.
            if (!property && !valueType && positional && joinable[i])
            {
                int end = i + 1;
                while (end < members.Count && nested[end] == null && Continues(members, offsets, joinable, sizes, end))
                    end++;
                // A block of one: a struct copied as its bytes (proven at startup); a primitive's or a bool's own item.
                var single = IsNativeWord(member) ? FlatItemKind.NativeWord
                    : raw.Read == RawRead.Bool ? FlatItemKind.Bool
                    : raw.IsConstant && raw.Read == RawRead.Plain ? FlatItemKind.Value
                    : FlatItemKind.Block;
                items.Add(new FlatItem(end - i > 1 ? FlatItemKind.Block : single, i, end - i));
                i = end;
                continue;
            }

            if (raw.Read == RawRead.Bool)
            {
                items.Add(new FlatItem(FlatItemKind.Bool, i++, 1, property));
                continue;
            }

            // A struct with padding, or a value Untrusted mode checks (DateTime, decimal) where nothing proves its
            // memory (a property's, a struct's, a region's): its own item, padding cleared and values checked.
            items.Add(new FlatItem(IsNativeWord(member) ? FlatItemKind.NativeWord
                : !raw.IsConstant || raw.Read != RawRead.Plain ? FlatItemKind.Struct : FlatItemKind.Value,
                i++, 1, property));
        }

        for (int i = 0; i < items.Count; i++)
            if (items[i].Property && HasStableGetter(symbols[items[i].Member]) && HasAutomaticSetter(symbols[items[i].Member]))
                items[i] = items[i] with { Automatic = true };

        int locals = 0, writeLocals = 0, levels = 0;
        foreach (bool fields in new[] { false, true })
        {
            var parts = Parts(items, format, fields);
            var calls = Calls(parts, facts.Net10);
            locals = System.Math.Max(locals, Locals(parts, calls, static p => p.Locals));
            writeLocals = System.Math.Max(writeLocals, Locals(parts, calls, static p => p.WriteLocals));
            levels = System.Math.Max(levels, Levels(parts, calls, format));
        }

        if (levels > MaxItems)
            return null;

        bool stableGetters = symbols.All(HasStableGetter) && nested.All(static inner => inner?.StableGetters != false);
        if (conditionalRaw && !stableGetters)
            return null;
        return new FlatModel(new EquatableArray<FlatItem>(items.ToArray()), valueType, generic, format, depth, levels,
            kind == FormatterKind.SealedClass, nestOnly, locals, facts.Net10,
            StableGetters: stableGetters,
            ValueTypeArgumentsOnly: generic && TypeNames.AllTypeParameters(type)
                .All(static p => p.HasValueTypeConstraint || p.HasUnmanagedTypeConstraint),
            GenericBlock: genericBlock,
            HasNativeWords: members.Any(IsNativeWord) || nested.Any(static inner => inner?.HasNativeWords == true),
            WriteLocals: writeLocals,
            Parts: apart ? new EquatableArray<MemberModel>(members) : default);
    }

    /// <summary>
    /// Replaces every field holding a value tuple by the tuple's items, each a member with its own accessor
    /// (<see cref="MemberModel.Path"/>): a tuple writes its items in order and nothing else, so the body's bytes are
    /// the same, and one chain writes and reads the items where the tuple's formatter was a call with its own
    /// reservations. Returns whether it took one apart. A property stays whole (its items cannot be assigned), as does
    /// a tuple of more than seven items or one written by another formatter.
    /// </summary>
    private static bool TakeApart(ref IReadOnlyList<MemberModel> members, ref IReadOnlyList<ISymbol> symbols, TypeFacts facts)
    {
        if (!members.Any(IsTuple))
            return false;
        var parts = new List<MemberModel>(members.Count + 4);
        var fields = new List<ISymbol>(members.Count + 4);
        for (int i = 0; i < members.Count; i++)
        {
            if (!(symbols[i] is IFieldSymbol field && TakeItems(members[i], field, facts.Symbols.WritesUtf8(field), facts,
                    parts, fields)))
            {
                parts.Add(members[i]);
                fields.Add(symbols[i]);
            }
        }

        // An item's accessor takes its member's name and its own: another member can already have it.
        if (parts.Count == members.Count && parts.All(static part => part.Path.Length == 0) ||
            parts.Select(static part => part.Name).Distinct().Count() != parts.Count)
            return false;
        members = parts;
        symbols = fields;
        return true;
    }

    // Adds the items of the tuple the member holds (a nested tuple's own items); false, adding none, for another member.
    private static bool TakeItems(MemberModel member, IFieldSymbol field, bool utf8, TypeFacts facts,
        List<MemberModel> parts, List<ISymbol> fields)
    {
        if (!IsTuple(member) || field.Type is not INamedTypeSymbol tuple || !TypeNames.IsValueTuple(tuple.OriginalDefinition) ||
            member.Formatter.Args.Length != 2 * tuple.Arity)
            return false;
        int from = parts.Count;
        for (int i = 0; i < tuple.Arity; i++)
        {
            string name = "Item" + (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
            var item = tuple.GetMembers(name).OfType<IFieldSymbol>().FirstOrDefault();
            // ValueTupleFormatter<T1, T2, TF1, TF2>: the types, then their formatters.
            if (item == null || facts.Resolver.Resolve(item.Type, utf8) is not { } resolved ||
                !resolved.Code.Equals(member.Formatter.Args[tuple.Arity + i]))
            {
                parts.RemoveRange(from, parts.Count - from);
                fields.RemoveRange(from, fields.Count - from);
                return false;
            }

            var raw = facts.IsRawMember(item.Type) ? RawLayout.OfMember(item.Type, 0) : null;
            var part = member with
            {
                Name = member.Name + "_" + name,
                Path = member.Path + "." + name,
                TypeName = TypeNames.Global(item.Type),
                Formatter = resolved.Code,
                ShallowFormatter = resolved.Code,
                Traits = resolved.Traits,
                OpensBodies = resolved.OpensBodies,
                StructBody = resolved.StructBody,
                Encoding = raw?.Layout ?? resolved.Encoding,
                Raw = raw,
                TypeId = 0,
                Fresh = false,
                ReadsLoop = false,
                NullableFixedWire = false,
            };
            if (TakeItems(part, item, utf8, facts, parts, fields))
                continue;
            parts.Add(part);
            fields.Add(item);
        }

        return true;
    }

    private static bool IsTuple(MemberModel member) =>
        !member.IsProperty && member.Access == MemberAccess.Direct && !member.ConstructionOnly && !member.Unassignable &&
        !member.Formatter.Open && member.Formatter.Name == TypeNames.Core + "ValueTupleFormatter";

    // The chain loads a property both to size it and to write it, even inside a nested struct. A custom,
    // virtual or partial getter can invalidate the reservation by returning a different value on the second load.
    private static bool HasStableGetter(ISymbol symbol) =>
        symbol is IFieldSymbol { IsVolatile: false } ||
        symbol is IPropertySymbol { IsVirtual: false, IsOverride: false } property && IsAutomatic(property.GetMethod);

    // A setter with a body runs for every value read, also for one equal to the value held.
    private static bool HasAutomaticSetter(ISymbol symbol) =>
        symbol is IPropertySymbol { IsVirtual: false, IsOverride: false } property && IsAutomatic(property.SetMethod);

    private static bool IsAutomatic(IMethodSymbol? accessor) =>
        accessor is { IsExtern: false, DeclaringSyntaxReferences: { Length: 1 } references } &&
        references[0].GetSyntax() is AccessorDeclarationSyntax
            { Body: null, ExpressionBody: null, Parent.Parent: PropertyDeclarationSyntax declaration } &&
        !declaration.Modifiers.Any(SyntaxKind.PartialKeyword);

    /// <summary>
    /// The most locals the parts of a chain may take in one method (<see cref="FlatPart.Locals"/>). The JIT stops
    /// inlining into a method at 512 locals, every inlined method's included, and leaves the rest as calls, which take
    /// the run's cursor by reference: from there on the position lies in memory for every member of every element. Parts
    /// past the budget go to methods of their own (<see cref="Calls"/>). The run's loop takes about 30 of the 512, and
    /// the rest is a margin. The JITs before .NET 10's make more locals of the same code: .NET 8's takes 252 of these, not
    /// 265, and reading over 100 objects of four strings past it took 3.5 times as long.
    /// </summary>
    private static int MaxLocals(bool net10) => net10 ? 430 : 255;

    // The same for what stays in the loop of a chain with a nested body: the string kernels write it (NinoStringRuns), and
    // their loop holds an element's write twice (295 fit on .NET 11, 354 did not; before .NET 10 less in proportion).
    private static int MaxNestedLocals(bool net10) => net10 ? 300 : 175;

    // What a call of parts leaves in its caller.
    private const int CallLocals = 10;

    /// <summary>
    /// The parts of a chain of <paramref name="items"/>, in order: that of blocks, a block one part; or
    /// (<paramref name="fields"/>) that of one part per member.
    /// </summary>
    public static List<FlatPart> Parts(IEnumerable<FlatItem> items, NinoFormat format, bool fields)
    {
        var parts = new List<FlatPart>();
        foreach (var item in items)
        {
            bool whole = item.Kind == FlatItemKind.Block && !fields;
            for (int i = 0; i < (whole ? 1 : item.Count); i++)
                parts.Add(new FlatPart(item, item.Member + i, whole, PartLocals(item, format), PartWriteLocals(item, format),
                    1 + (format == NinoFormat.Positional ? 0 : 1) +
                    (item.Kind == FlatItemKind.Nested ? 2 + item.NestedLevels : 0)));
        }

        return parts;
    }

    // Counted by .NET 11's inlining events over classes of up to 50 members of a kind, reading into existing objects (the
    // most): a string's read has its lengths, the comparison with the string held, its allocation and the transcoding.
    private static int PartLocals(FlatItem item, NinoFormat format) =>
        (format == NinoFormat.Positional ? 0 : 13) + (!item.Property ? 0 : item.Reference ? 20 : 12) +
        item.Kind switch
        {
            FlatItemKind.String => 65,
            FlatItemKind.Utf8 => 15,
            FlatItemKind.Slot => 13,
            FlatItemKind.Nested => 20 + item.NestedLocals,
            _ => 5,
        };

    private static int PartWriteLocals(FlatItem item, NinoFormat format) =>
        (format == NinoFormat.Positional ? 0 : 8) + WriteLocals(item.Kind) + item.NestedWriteLocals;

    /// <summary>
    /// What one member's write adds to the locals of the method it is inlined into, a nested body's own not counted: what
    /// a loop that holds the writes of several bodies weighs (<c>DispatchEmitter.CallBodies</c>). In scale with the reads'
    /// (<see cref="PartLocals"/>): loops of eight kinds of bodies reached the JIT's 512 at 480 of these.
    /// </summary>
    public static int WriteLocals(FlatItemKind kind) => kind switch
    {
        FlatItemKind.String or FlatItemKind.Utf8 => 24,
        FlatItemKind.Slot or FlatItemKind.Nested => 16,
        _ => 8,
    };

    /// <summary>
    /// The parts of a chain that go to methods of their own (Nino.Core's NinoPartCall), as ranges in order, so that the
    /// rest fits <see cref="MaxLocals"/> (<see cref="MaxNestedLocals"/> with a nested body): each time the heaviest
    /// neighbors that fit one method (or one part that is heavier alone, a nested body), since a call costs an element the
    /// same whatever it holds.
    /// </summary>
    public static List<(int From, int To)> Calls(IReadOnlyList<FlatPart> parts, bool net10)
    {
        var calls = new List<(int From, int To)>();
        var called = new bool[parts.Count];
        int method = MaxLocals(net10);
        int most = parts.Any(static p => p.Item.Kind == FlatItemKind.Nested) ? MaxNestedLocals(net10) : method;
        for (int left = parts.Sum(static p => p.Locals); left > most;)
        {
            int from = 0, to = 0, heaviest = CallLocals;
            for (int start = 0; start < parts.Count; start++)
            {
                int sum = 0;
                for (int end = start; end < parts.Count && !called[end]; end++)
                {
                    sum += parts[end].Locals;
                    if (sum > method && end > start)
                        break;
                    if (sum > heaviest)
                        (from, to, heaviest) = (start, end + 1, sum);
                }
            }

            if (to == 0)
                break;
            for (int i = from; i < to; i++)
                called[i] = true;
            calls.Add((from, to));
            left -= heaviest - CallLocals;
        }

        calls.Sort();
        return calls;
    }

    // The locals (of its reads or its writes) a chain adds to its caller, the called parts as calls.
    private static int Locals(IReadOnlyList<FlatPart> parts, List<(int From, int To)> calls, System.Func<FlatPart, int> of) =>
        parts.Sum(of) - calls.Sum(call => parts.Skip(call.From).Take(call.To - call.From).Sum(of) - CallLocals);

    /// <summary>The most parts of a group of a chain (Nino.Core's NinoGroup of two to four).</summary>
    public const int Fanout = 4;

    /// <summary>
    /// The chain of <paramref name="count"/> parts as a tree (#452): parts in order, under groups of at most
    /// <see cref="Fanout"/> (NinoGroup), as even as can be; <paramref name="part"/> gets each part's index and its
    /// groups above it, <paramref name="open"/> and <paramref name="close"/> each group with its parts' count. One part
    /// is the chain itself. The levels of inlining grow with the logarithm of the parts: a right-nested chain took one
    /// per part, and the class nesting two classes nesting a raw one (Comment, ShallowUser, BadgeCount) went past
    /// <see cref="MaxItems"/>.
    /// </summary>
    public static void Tree(int count, System.Action<int, int> part, System.Action<int>? open = null,
        System.Action? close = null) => Tree(0, count, 0, part, open, close);

    private static void Tree(int from, int to, int groups, System.Action<int, int> part, System.Action<int>? open,
        System.Action? close)
    {
        int count = to - from;
        if (count == 1)
        {
            part(from, groups);
            return;
        }

        int size = (count + Fanout - 1) / Fanout;
        open?.Invoke((count + size - 1) / size);
        for (int at = from; at < to; at += size)
            Tree(at, System.Math.Min(at + size, to), groups + 1, part, open, close);
        close?.Invoke();
    }

    /// <summary>
    /// The levels of inlining a chain takes (<see cref="FlatModel.Levels"/>): each part's groups and its own node, a
    /// region (and a keyed body's entries) around them and a wrapper of each member in one, and a nested body's
    /// <c>Nested</c>, its element item (a class's) and its own levels; the parts of a call start again at its method.
    /// </summary>
    private static int Levels(IReadOnlyList<FlatPart> parts, List<(int From, int To)> calls, NinoFormat format)
    {
        int frames = format == NinoFormat.Positional ? 0 : format == NinoFormat.Keyed ? 2 : 1;
        var nodes = new List<int>();
        int at = 0, levels = 0;
        foreach (var (from, to) in calls)
        {
            nodes.AddRange(parts.Skip(at).Take(from - at).Select(static p => p.Levels));
            nodes.Add(1);
            levels = System.Math.Max(levels, Deepest(parts.Skip(from).Take(to - from).Select(static p => p.Levels).ToList()));
            at = to;
        }

        nodes.AddRange(parts.Skip(at).Select(static p => p.Levels));
        return System.Math.Max(levels, frames + Deepest(nodes));

        static int Deepest(List<int> nodes)
        {
            int deepest = 0;
            Tree(nodes.Count, (i, groups) => deepest = System.Math.Max(deepest, groups + nodes[i]));
            return deepest;
        }
    }

    /// <summary>
    /// The flat body of <paramref name="member"/>'s type, where the chain nests it: a non-generic <c>[NinoType]</c>
    /// generated here, written by its own generated formatter (no custom one), whose body is flat; else null.
    /// </summary>
    private static FlatModel? Nested(MemberModel member, ISymbol symbol, TypeFacts facts)
    {
        if (TypeOf(symbol) is not INamedTypeSymbol { IsGenericType: false } type || !member.Formatter.Generated ||
            member.Formatter.Args.Length != 0 ||
            member.Formatter.Name != TypeNames.Gen + TypeNames.FormatterName(type.OriginalDefinition))
            return null;
        return facts.Flat(type) is { Generic: false } inner ? inner : null;
    }

    private static ITypeSymbol? TypeOf(ISymbol symbol) => symbol switch
    {
        IFieldSymbol field => field.Type,
        IPropertySymbol property => property.Type,
        _ => null,
    };

    /// <summary>
    /// Whether <paramref name="member"/> is a raw <c>T?</c>: written by <c>UnmanagedNullableFormatter</c>, a slot's
    /// single value (a presence byte, then the value).
    /// </summary>
    private static bool IsSlot(MemberModel member) =>
        member.Formatter.Name == TypeNames.Core + "UnmanagedNullableFormatter" && !member.Formatter.Open &&
        SlotBytes(member) > 0;

    /// <summary>
    /// The most bytes a raw <c>T?</c> member's single value takes (its item's size, a literal of the generated
    /// accessor): its presence byte and the canonical bytes of <c>T</c>, as its encoding publishes them
    /// (<c>nullable(raw(N)...)</c>, WireEncoding); 0 where the encoding names none.
    /// </summary>
    public static int SlotBytes(MemberModel member)
    {
        const string prefix = "nullable(raw(";
        string encoding = member.Encoding;
        if (!encoding.StartsWith(prefix, System.StringComparison.Ordinal))
            return 0;
        int end = encoding.IndexOf(')', prefix.Length);
        return end > prefix.Length && int.TryParse(encoding.Substring(prefix.Length, end - prefix.Length),
            System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int bytes)
            ? 1 + bytes
            : 0;
    }

    /// <summary>
    /// Whether <paramref name="member"/> may lie in a block (#444): a field of raw memory that is its bytes on the wire
    /// (<paramref name="bytes"/>, the canonical size): a primitive or enum, a bool (checked in the block's bytes on
    /// read), or a raw struct without padding (a <c>DateTime</c>, a <c>NinoNullable&lt;T&gt;</c>, a user struct; Untrusted
    /// mode's checks of it through the chain of fields). A struct with padding stays its own item (padding cleared).
    /// </summary>
    private static bool Joinable(MemberModel member, ISymbol symbol, out int bytes)
    {
        bytes = 0;
        if (member.IsProperty || symbol is not IFieldSymbol field ||
            (member.Raw == null && !IsNativeWord(member)))
            return false;
        var raw = FieldRaw(member);
        if (raw.IsConstant && raw.Read != RawRead.Checked)
        {
            bytes = raw.Bytes;
            return true;
        }

        return RawLayout.Canonical(field.Type, out bytes, out _, out bool padded) && !padded && bytes > 0 &&
               (!raw.IsConstant || raw.Bytes == bytes);
    }

    // Only the built-in native integer formatters have the eight-byte scalar fallback.
    internal static bool IsNativeWord(MemberModel member) =>
        member.Formatter.Name is TypeNames.Core + "IntPtrFormatter" or TypeNames.Core + "UIntPtrFormatter";

    internal static RawSize FieldRaw(MemberModel member) => member.Raw ?? RawSize.Constant(sizeof(long));

    /// <summary>Contiguous raw blocks in a non-flat record's bounded fixed prefix.</summary>
    public static EquatableArray<FlatItem> WritePrefixBlocks(IReadOnlyList<MemberModel> members,
        IReadOnlyList<ISymbol> symbols)
    {
        int count = 0;
        while (count < members.Count && members[count] is
               { Raw.IsConstant: true, IsProperty: false, Access: MemberAccess.Direct })
            count++;
        // For a short header, the startup flag test costs more than it saves.
        if (count < 8 || count == members.Count || members.Count != symbols.Count)
            return default;

        var offsets = PredictedOffsets(members, symbols);
        var sizes = new int[count];
        var joinable = new bool[count];
        for (int i = 0; i < count; i++)
            joinable[i] = Joinable(members[i], symbols[i], out sizes[i]);

        var blocks = new List<FlatItem>();
        for (int start = 0; start < count;)
        {
            int end = start + 1;
            while (end < count && Continues(members, offsets, joinable, sizes, end))
                end++;
            if (end - start > 1)
                blocks.Add(new FlatItem(FlatItemKind.Block, start, end - start));
            start = end;
        }
        return blocks.Count >= 2 ? new EquatableArray<FlatItem>(blocks) : default;
    }

    /// <summary>
    /// Whether member <paramref name="i"/> extends the block of the member before it: both may lie in a block,
    /// declared by the same class, and predicted next to each other in its memory.
    /// </summary>
    private static bool Continues(IReadOnlyList<MemberModel> members, int[] offsets, bool[] joinable, int[] sizes, int i) =>
        joinable[i] && joinable[i - 1] && offsets[i] >= 0 && offsets[i - 1] >= 0 &&
        members[i].DeclaringType == members[i - 1].DeclaringType && offsets[i] == offsets[i - 1] + sizes[i - 1];

    /// <summary>
    /// Where 64-bit CoreCLR places each raw field member among the instance fields of the class declaring it, relative
    /// to the first primitive: its references first, then its primitives by size (<c>NinoLayoutCore.PlacePrimitives</c>),
    /// then its structs in declaration order, each aligned to its own alignment (the canonical layout's,
    /// <see cref="RawLayout.Canonical"/>); -1 for the others, and for every struct after one whose layout is not known.
    /// A prediction only: the generated startup check proves it on the runtime.
    /// </summary>
    private static int[] PredictedOffsets(IReadOnlyList<MemberModel> members, IReadOnlyList<ISymbol> symbols)
    {
        var offsets = new int[members.Count];
        var placed = new Dictionary<IFieldSymbol, int>(SymbolEqualityComparer.Default);
        var done = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        for (int i = 0; i < members.Count; i++)
        {
            offsets[i] = -1;
            if ((members[i].Raw == null && !IsNativeWord(members[i])) || symbols[i] is not IFieldSymbol field)
                continue;
            if (done.Add(field.ContainingType))
                Place(field.ContainingType, placed);
            if (placed.TryGetValue(field, out int offset))
                offsets[i] = offset;
        }

        return offsets;
    }

    /// <summary>The predicted offsets of the primitive and struct instance fields <paramref name="type"/> declares.</summary>
    private static void Place(INamedTypeSymbol type, Dictionary<IFieldSymbol, int> placed)
    {
        var fields = new List<IFieldSymbol>();
        var sizes = new List<int>();
        var structs = new List<IFieldSymbol>();
        foreach (var member in type.GetMembers())
        {
            if (member is not IFieldSymbol { IsStatic: false, IsConst: false } field)
                continue;
            if (field.Type.TypeKind == TypeKind.TypeParameter)
                return; // A field of unknown kind: no prediction.
            int size = PrimitiveSize(field.Type);
            if (size == 0)
                continue; // A reference, placed before the primitives.
            if (size < 0)
            {
                structs.Add(field); // A struct, placed after the primitives.
                continue;
            }

            fields.Add(field);
            sizes.Add(size);
        }

        var sizeArray = sizes.ToArray();
        var offsets = new int[sizeArray.Length];
        int end = NinoLayoutCore.PlacePrimitives(sizeArray, sizeArray, Enumerable.Repeat(true, sizeArray.Length).ToArray(),
            offsets);
        for (int i = 0; i < fields.Count; i++)
            placed[fields[i]] = offsets[i];
        foreach (var field in structs)
        {
            // The primitives start at an offset aligned to 8 (after the object's references), so an alignment of up
            // to 8 holds relative to them too.
            if (!RawLayout.Canonical(field.Type, out int size, out int align, out _) || align > 8 || align <= 0)
                return;
            end = (end + align - 1) / align * align;
            placed[field] = end;
            end += size;
        }
    }

    /// <summary>The size of a primitive or enum field, 0 for a reference, -1 for anything else.</summary>
    private static int PrimitiveSize(ITypeSymbol type)
    {
        if (type.IsReferenceType)
            return 0;
        if (type is INamedTypeSymbol { TypeKind: TypeKind.Enum, EnumUnderlyingType: { } underlying })
            type = underlying;
        return type.SpecialType switch
        {
            SpecialType.System_Boolean or SpecialType.System_Byte or SpecialType.System_SByte => 1,
            SpecialType.System_Char or SpecialType.System_Int16 or SpecialType.System_UInt16 => 2,
            SpecialType.System_Int32 or SpecialType.System_UInt32 or SpecialType.System_Single => 4,
            SpecialType.System_Int64 or SpecialType.System_UInt64 or SpecialType.System_Double or
                SpecialType.System_IntPtr or SpecialType.System_UIntPtr => 8,
            _ => -1,
        };
    }
}
