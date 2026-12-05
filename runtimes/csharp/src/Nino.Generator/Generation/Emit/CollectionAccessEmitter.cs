using System.Collections.Generic;
using static Nino.Generator.Generation.TypeNames;

namespace Nino.Generator.Generation.Emit;

/// <summary>Emits only the concrete operations that the Core collection loops call.</summary>
internal static class CollectionAccessEmitter
{
    public static string Emit(IEnumerable<CollectionAccessModel> accessors, bool fileScoped)
    {
        var w = new CodeWriter();
        foreach (var access in accessors)
        {
            Emit(w, access);
            w.Line();
        }

        var aliases = new List<string>();
        var body = GeneratedCode.WithAliases(w, null, aliases);
        return GeneratedCode.File("", aliases, body, fileScoped);
    }

    private static void Emit(CodeWriter w, CollectionAccessModel access)
    {
        string type = access.TypeName;
        string item = access.ElementName;
        string name = access.Name + "<TFormatter>";
        string types = $"{type}, {item}";
        string readInterface = access.Build != null ? "INinoCollectionBuilder" :
            access.GetSpan != null ? "INinoCollectionStorage" : "INinoAdder";
        w.Line(HiddenAttribute);
        w.Line($"internal struct {name} : {CoreCompilerServices}INinoCollectionAccess<{type}>, " +
               $"{CoreCompilerServices}{readInterface}<{types}>");
        w.Open($"    where TFormatter : struct, {Core}INinoFormatter<{item}>");
        w.Line(InlineAttribute);
        string ops = $"{CoreCompilerServices}NinoCollectionOperations<{item}, TFormatter>";
        string write = access.Write.Replace("$ops$", ops);
        string signature = $"public void Write({type} value, ref {Core}Writer writer)";
        if (access.Counted)
        {
            w.Open(signature);
            w.Line($"int count = {ops}.Count(ref value);");
            w.Line($"if (!{ops}.TryWriteCopied(ref value, count, ref writer))");
            w.IndentedLine(write + ";");
            w.Close();
        }
        else
        {
            w.Line($"{signature} => {write};");
        }
        w.Line();
        w.Line(InlineAttribute);
        w.Open($"public void Read(ref {type} value, int length, ref {Core}Reader reader)");
        if (access.Build != null)
        {
            w.Line($"{ops}.ReadBuilt<{type}, {name}>(ref value, length, ref reader);");
        }
        else
        {
            string read = access.GetSpan != null ? "ReadInPlace" : "ReadAdded";
            if (!access.Reuse)
            {
                w.Line($"var fresh = {access.Create};");
                if (access.Clear != null)
                    w.Line("Clear(ref fresh);");
                w.Line($"{ops}.{read}<{type}, {name}>(ref fresh, length, ref reader);");
                w.Line($"{ops}.Replace(ref value, fresh);");
            }
            else
            {
                if (!access.IsValueType)
                    w.Line($"value ??= {access.Create};");
                w.Line("Clear(ref value);");
                w.Line($"{ops}.{read}<{type}, {name}>(ref value, length, ref reader);");
            }
        }
        w.Close();
        w.Line();
        if (access.Build != null)
        {
            w.Line(InlineAttribute);
            w.Line($"public {type} Build(global::System.ReadOnlySpan<{item}> items) => {access.Build};");
        }
        else if (access.GetSpan != null)
        {
            w.Line(InlineAttribute);
            w.Open($"public global::System.Span<{item}> GetSpan(ref {type} value, int sizeHint)");
            foreach (var line in access.GetSpan.Split('\n'))
                w.Line(line.Replace("$ops$", ops));
            w.Close();
            w.Line(InlineAttribute);
            w.Open($"public void Advance(ref {type} value, int count)");
            if (access.Advance != null)
                w.Line(access.Advance.Replace("$ops$", ops));
            w.Close();
            w.Line(InlineAttribute);
            w.Open($"public void Complete(ref {type} value)");
            if (access.Complete != null)
                w.Line(access.Complete);
            w.Close();
        }
        else
        {
            w.Line(InlineAttribute);
            w.Line($"public void Add(ref {type} value, {item} item) => {access.Add!.Replace("$ops$", ops)};");
        }
        if (access.Build == null && (access.GetSpan != null || access.Clear != null))
        {
            w.Line(InlineAttribute);
            string visibility = access.GetSpan != null ? "public" : "private";
            w.Open($"{visibility} void Clear(ref {type} value)");
            if (access.Clear != null)
                w.Line(access.Clear.Replace("$ops$", ops) + ";");
            w.Close();
        }
        if (access.Enumerator is { } enumerator)
        {
            w.Line();
            string argument = $"ref {enumerator.TypeName} enumerator";
            w.Open($"private struct EnumeratorAccess : {CoreCompilerServices}INinoEnumerator<{item}, {enumerator.TypeName}>");
            w.Line(InlineAttribute);
            w.Line($"public bool MoveNext({argument}) => enumerator.MoveNext();");
            w.Line(InlineAttribute);
            w.Line($"public {item} Current({argument}) => enumerator.Current;");
            w.Line(InlineAttribute);
            w.Open($"public void Dispose({argument})");
            if (enumerator.Disposable)
                w.Line($"{ops}.Dispose(ref enumerator);");
            w.Close();
            w.Close();
        }
        w.Close();
    }
}
