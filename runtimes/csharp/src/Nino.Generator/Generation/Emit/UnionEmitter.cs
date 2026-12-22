using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Nino.Generator.Common;
using static Nino.Generator.Generation.TypeNames;

namespace Nino.Generator.Generation.Emit;

/// <summary>Emits Nino type-id dispatch over the closed set of case formatters of a C# union.</summary>
internal static class UnionEmitter
{
    private const string SharedWrites = "__NinoUnionWrites";

    public static string EmitSharedWrites(EquatableArray<UnionCase> cases, bool fileScoped)
    {
        var w = new CodeWriter();
        w.Line("#if ENABLE_IL2CPP");
        w.Open($"internal static class {SharedWrites}");
        foreach (var item in cases.Where(static c => c.TypeId.HasValue).GroupBy(static c => c.TypeName)
                     .Select(static g => g.First()))
        {
            w.Line(GeneratedCode.NoInline);
            w.Open($"internal static void {SharedWriteName(item)}({item.TypeName} value, ref {Core}Writer writer)");
            w.Line($"writer.UnsafeWrite({Id(item, 0)});");
            w.Line($"default({item.Formatter}).Serialize(value, ref writer);");
            w.Close();
        }
        if (cases.Any(static c => !c.TypeId.HasValue))
        {
            w.Line(GeneratedCode.NoInline);
            w.Open($"internal static void Write<T, TFormatter>(int id, T value, ref {Core}Writer writer) where TFormatter : struct, {Core}INinoFormatter<T>");
            w.Line("writer.UnsafeWrite(id);");
            w.Line("default(TFormatter).Serialize(value, ref writer);");
            w.Close();
        }
        w.Close();
        w.Line("#endif");
        var aliases = new List<string>();
        var body = GeneratedCode.WithAliases(w, null, aliases);
        return GeneratedCode.File("", GeneratedCode.InlineAliases.Concat(aliases), body, fileScoped);
    }

    public static void Emit(CodeWriter w, TypeModel model, FormatterNames names)
    {
        string type = model.TypeName;
        var cases = model.Cases;
        // Only a union with a case that can hold it again counts its own depth; leaves (raw values, strings) cannot.
        bool nests = false;
        foreach (var item in cases)
            nests |= !item.Leaf;
        var seen = new HashSet<int>();
        bool checkIds = false;
        for (int i = 0; i < cases.Length; i++)
        {
            if (cases[i].TypeId is not { } id)
            {
                w.Line($"private static readonly int s_id{i} = {Core}NinoTypeId.Of(typeof({cases[i].TypeName}));");
                checkIds = true;
            }
            else if (!seen.Add(id))
            {
                checkIds = true;
            }
        }

        if (checkIds)
            EmitIdCheck(w, cases);

        w.Line(names.Inline);
        w.Line($"{Signature.Serialize(type)} => WriteBody(value, ref writer);");
        w.Line(names.Inline);
        w.Line($"{Signature.Deserialize(type)} => ReadBody(ref reader, ref value);");
        w.Line();

        w.Open(Signature.WriteBody(type));
        w.Line("object payload = value.Value;");
        w.Open("if (payload == null)");
        w.Line($"writer.UnsafeWrite({NinoWire.NullTypeId});");
        w.Line("return;");
        w.Close();
        if (checkIds)
        {
            w.Line("if (!s_uniqueIds)");
            w.IndentedLine($"throw new global::System.InvalidOperationException(\"Nino: union {type} has colliding case type ids.\");");
        }
        if (nests)
        {
            // A case that can hold the union again (an array of it, a struct of it) opens no class body to count
            // the nesting: the writer counts it here, as a struct that can reach itself does (BodyEmitter).
            w.Line($"writer.EnterStruct(typeof({type}));");
            w.Open("try");
            w.Line("__WriteCase(payload, ref writer);");
            w.Close();
            w.Open("finally");
            w.Line("writer.ExitStruct();");
            w.Close();
        }
        else
        {
            w.Line("__WriteCase(payload, ref writer);");
        }

        w.Close();
        w.Line();

        // Inline the small type-id switch into the common value run. The exact case readers remain outlined.
        if (cases.Length <= 5)
            w.Line(names.Inline);
        w.Open(Signature.ReadBody(type));
        w.Line("int id = reader.UnsafeRead<int>();");
        w.Open($"if (id == {NinoWire.NullTypeId})");
        w.Line("value = default;");
        w.Line("return;");
        w.Close();
        if (checkIds)
        {
            w.Line("if (!s_uniqueIds)");
            w.IndentedLine("throw __InvalidCase(id);");
        }
        if (nests)
        {
            w.Line($"reader.EnterStruct(typeof({type}));");
            w.Open("try");
        }

        w.Line($"{type} next;");
        w.Open("switch (id)");
        seen.Clear();
        for (int i = 0; i < cases.Length; i++)
        {
            if (cases[i].TypeId is { } id && seen.Add(id))
                w.Line($"case {Id(cases[i], i)}: next = __ReadExact{i}(ref reader); break;");
        }
        for (int i = 0; i < cases.Length; i++)
        {
            if (cases[i].TypeId == null)
                w.Line($"case var _ when id == s_id{i}: next = __ReadExact{i}(ref reader); break;");
        }
        w.Line("default:");
        w.IndentedLine("throw __InvalidCase(id);");
        w.Close();
        w.Line("if (next.Value == null)");
        w.IndentedLine("throw __InvalidCase(id);");
        w.Line("value = next;");
        if (nests)
        {
            w.Close();
            w.Open("finally");
            w.Line("reader.ExitStruct();");
            w.Close();
        }

        w.Close();
        w.Line();

        EmitWriteDispatch(w, cases);
        w.Line();
        for (int i = 0; i < cases.Length; i++)
        {
            var item = cases[i];
            w.Line(names.NoInline);
            w.Open($"private static {type} __ReadExact{i}(ref {Core}Reader reader)");
            w.Line($"{item.TypeName} item = default;");
            w.Line($"default({item.Formatter}).Deserialize(ref reader, ref item);");
            w.Line($"return new {type}(item);");
            w.Close();
        }
        w.Line();
        w.Line(names.NoInline);
        w.Line($"private static {Core}NinoDataException __InvalidCase(int id) => new {Core}NinoDataException($" +
               $"\"Nino: invalid union case type id {{id}} for {{typeof({type})}}.\");");
    }

    private static void EmitWriteDispatch(CodeWriter w, EquatableArray<UnionCase> cases)
    {
        bool useTable = cases.Length > DispatchEmitter.MaxWriteChain;
        if (useTable)
        {
            const string dictionary = "global::System.Collections.Generic.Dictionary<global::System.Type, int>";
            w.Line($"private static readonly {dictionary} s_writeCases = __BuildWriteCases();");
            w.Open($"private static {dictionary} __BuildWriteCases()");
            w.Line($"var cases = new {dictionary}({cases.Length});");
            for (int i = 0; i < cases.Length; i++)
                w.Line($"cases.TryAdd(typeof({cases[i].MatchType}), {i});");
            w.Line("return cases;");
            w.Close();
            w.Line();
        }

        w.Open($"private static void __WriteCase(object payload, ref {Core}Writer writer)");
        // A broad case such as object must not hide an explicitly declared case of the actual type.
        if (useTable)
        {
            w.Line("var runtimeType = payload.GetType();");
            w.Open("if (s_writeCases.TryGetValue(runtimeType, out int index))");
            w.Open("switch (index)");
            for (int i = 0; i < cases.Length; i++)
            {
                w.Line("#if ENABLE_IL2CPP");
                w.Line($"case {i}: {SharedWrite(cases[i], i, $"({cases[i].TypeName})payload")} return;");
                w.Line("#else");
                w.Line($"case {i}: __WriteExact{i}(payload, ref writer); return;");
                w.Line("#endif");
            }
            w.Close();
            w.Close();
        }
        else
        {
            for (int i = 0; i < cases.Length; i++)
            {
                var item = cases[i];
                w.Line("#if ENABLE_IL2CPP");
                string match = item.CanMatchSubtype
                    ? $"payload.GetType() == typeof({item.MatchType})"
                    : $"payload is {item.MatchType} __exact{i}";
                string typedValue = item.CanMatchSubtype ? "payload" : $"__exact{i}";
                if (item.CanMatchSubtype || item.TypeName != item.MatchType)
                    typedValue = $"({item.TypeName}){typedValue}";
                w.Line($"if ({match}) {{ {SharedWrite(item, i, typedValue)} return; }}");
                w.Line("#else");
                // Keep GetType next to typeof so CoreCLR can fold the comparison to a method-table check.
                w.Line($"if (payload.GetType() == typeof({item.MatchType}))");
                // Unbox while the exact type check is still visible to the JIT, even if it outlines the write.
                string value = item.CanMatchSubtype ? "payload" : ExactPayload(item);
                w.Line($"{{ __WriteExact{i}({value}, ref writer); return; }}");
                w.Line("#endif");
            }
        }
        for (int i = 0; i < cases.Length; i++)
        {
            if (cases[i].CanMatchSubtype)
            {
                w.Line("#if ENABLE_IL2CPP");
                w.Line($"if (payload is {cases[i].MatchType} __subtype{i}) {{ {SharedWrite(cases[i], i, $"__subtype{i}")} return; }}");
                w.Line("#else");
                w.Line($"if (payload is {cases[i].MatchType}) {{ __WriteExact{i}(payload, ref writer); return; }}");
                w.Line("#endif");
            }
        }
        const string invalidCase = "new global::System.InvalidOperationException($\"Nino: {runtimeType} is not a declared union case.\")";
        w.Line(useTable ? $"throw {invalidCase};" : "throw __InvalidPayload(payload);");
        w.Close();

        if (!useTable)
        {
            w.Line(GeneratedCode.NoInline);
            w.Open("private static global::System.InvalidOperationException __InvalidPayload(object payload)");
            w.Line("var runtimeType = payload.GetType();");
            w.Line($"return {invalidCase};");
            w.Close();
        }

        w.Line("#if !ENABLE_IL2CPP");
        for (int i = 0; i < cases.Length; i++)
        {
            var item = cases[i];
            bool typed = !useTable && !item.CanMatchSubtype;
            string parameter = typed ? $"{item.TypeName} value" : "object payload";
            string value = typed ? "value" : item.CanMatchSubtype ? $"({item.TypeName})payload" : ExactPayload(item);
            w.Open($"private static void __WriteExact{i}({parameter}, ref {Core}Writer writer)");
            w.Line($"writer.UnsafeWrite({Id(item, i)});");
            w.Line($"default({item.Formatter}).Serialize({value}, ref writer);");
            w.Close();
        }
        w.Line("#endif");
    }

    private static string SharedWriteName(UnionCase item) =>
        "Write_" + ComputeId(item.TypeName).ToString("X8", CultureInfo.InvariantCulture);

    private static string SharedWrite(UnionCase item, int index, string value) =>
        item.TypeId.HasValue
            ? $"{SharedWrites}.{SharedWriteName(item)}({value}, ref writer);"
            : $"{SharedWrites}.Write<{item.TypeName}, {item.Formatter}>({Id(item, index)}, {value}, ref writer);";

    private static string ExactPayload(UnionCase item)
    {
        const string unsafeType = "global::System.Runtime.CompilerServices.Unsafe";
        if (!item.MatchIsValueType)
            return $"{unsafeType}.As<{item.TypeName}>(payload)";

        string value = $"{unsafeType}.Unbox<{item.MatchType}>(payload)";
        // A boxed Nullable<T> contains a T. Reconstruct the declared case before calling its formatter.
        return item.TypeName == item.MatchType ? value : $"({item.TypeName}){value}";
    }

    private static void EmitIdCheck(CodeWriter w, EquatableArray<UnionCase> cases)
    {
        w.Line("private static readonly bool s_uniqueIds = __CheckCaseIds();");
        w.Open("private static bool __CheckCaseIds()");
        w.Line("var ids = new global::System.Collections.Generic.Dictionary<int, global::System.Type>();");
        for (int i = 0; i < cases.Length; i++)
        {
            string id = Id(cases[i], i);
            w.Line($"if (!ids.TryAdd({id}, typeof({cases[i].TypeName})) && ids[{id}] != typeof({cases[i].TypeName}))");
            w.IndentedLine("return false;");
        }
        w.Line("return true;");
        w.Close();
        w.Line();
    }

    private static string Id(UnionCase item, int index) =>
        item.TypeId?.ToString(CultureInfo.InvariantCulture) ?? $"s_id{index}";
}
