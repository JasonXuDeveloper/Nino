using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;

#nullable disable
namespace Nino.UnitTests
{
    /// <summary>
    /// A write calls every getter once for each value (#481), so what it reserves room for is what it writes: in
    /// classes, structs and generic types of every format and for every kind of member, written alone, in a collection
    /// and for a base, whether the body is a chain or written member by member.
    /// </summary>
    public partial class FlatTests
    {
        // What a chain takes from a property: a value of each kind, and a class and a struct with chains of their own.
        private static readonly (string Type, string Name, string Value)[] ChainedGetters =
        {
            ("string", "Text", "\"text \" + i"), ("string", "Utf8", "\"utf8 \" + i"), ("int", "Number", "i"),
            ("bool", "Flag", "i % 2 == 0"), ("DateTime", "At", "new DateTime(i)"), ("nint", "Word", "i"),
            ("long?", "Slot", "i % 3 == 0 ? (long?)null : i"),
            ("Part", "Part", "new Part { PartName = \"part \" + i }"),
            ("Piece", "Piece", "new Piece { PieceName = \"piece \" + i }"),
        };

        // With one of these a body is written member by member.
        private static readonly (string Type, string Name, string Value)[] OtherGetters =
        {
            ("int[]", "Numbers", "new[] { i }"), ("List<string>", "Names", "new List<string> { \"name \" + i }"),
            ("(int, string)", "Pair", "(i, \"pair \" + i)"),
            ("(int, string)?", "Gap", "i % 2 == 0 ? ((int, string)?)null : (i, \"gap\")"),
        };

        [TestMethod]
        [DataRow("Positional")]
        [DataRow("VersionTolerant")]
        [DataRow("Keyed")]
        public void EveryGetterIsCalledOnceForEachValueWritten(string format)
        {
            string attribute = $"[NinoType(format: NinoFormat.{format})] public";
            var types = new StringBuilder();
            var checks = new StringBuilder();
            foreach (string kind in new[] { "Sealed", "Open", "Struct", "Derived", "Generic" })
            foreach (bool chained in new[] { true, false })
            {
                string name = kind + (chained ? "Chained" : "Other"), type = name, declared = name;
                string declaration = $"sealed class {name}";
                var members = chained ? ChainedGetters : ChainedGetters.Concat(OtherGetters).ToArray();
                switch (kind)
                {
                    case "Open":
                        declaration = $"class {name}";
                        break;
                    case "Struct":
                        declaration = $"struct {name}";
                        break;
                    case "Derived":
                        declaration += " : Root";
                        declared = "Root";
                        break;
                    case "Generic":
                        declaration += "<T>";
                        type = declared = name + "<int>";
                        members = members.Append(("T", "Item", "i")).ToArray();
                        break;
                }

                types.Append($"{attribute} {declaration}\n{{\n");
                foreach (var (member, property, _) in members)
                    types.Append($"    private {member} _{property};\n" +
                                 $"    {(property == "Utf8" ? "[NinoUtf8] " : "")}public {member} {property} {{ " +
                                 $"get => Getters.Count(\"{property}\", _{property}); " +
                                 $"set => _{property} = value; }}\n");
                types.Append("}\n");
                string values = string.Join(", ", members.Select(static m => $"{m.Name} = {m.Value}"));
                checks.Append($"Getters.Check<{type}, {declared}>(errors, i => new {type} {{ {values} }});\n");
            }

            var result = CornerCompiler.Compile($$"""
                using System;
                using System.Collections.Generic;
                using System.Linq;
                using Nino.Core;
                namespace {{format}}Getters;

                public static class Getters
                {
                    private static readonly Dictionary<string, int> s_calls = new Dictionary<string, int>();

                    public static T Count<T>(string member, T value)
                    {
                        s_calls[member] = s_calls.TryGetValue(member, out int calls) ? calls + 1 : 1;
                        return value;
                    }

                    public static void Check<T, TBase>(List<string> errors, Func<int, T> make) where T : TBase
                    {
                        var members = typeof(T).GetProperties().Select(p => p.Name).Append("PartName")
                            .Append("PieceName").ToArray();
                        foreach (int count in new[] { 1, 2, 20 })
                        {
                            var values = Enumerable.Range(0, count).Select(make).ToArray();
                            var bases = values.Select(v => (TBase)v).ToArray();
                            Once("values", () => { foreach (var v in values) NinoSerializer.Serialize(v); });
                            Once("values of a base", () => { foreach (var v in bases) NinoSerializer.Serialize(v); });
                            Once("array", () => NinoSerializer.Serialize(values));
                            Once("array of a base", () => NinoSerializer.Serialize(bases));
                            Once("list", () => NinoSerializer.Serialize(new List<T>(values)));
                            Once("queue", () => NinoSerializer.Serialize(new Queue<T>(values)));
                            Once("set", () => NinoSerializer.Serialize(new HashSet<T>(values)));
                            Once("map", () => NinoSerializer.Serialize(
                                Enumerable.Range(0, count).ToDictionary(i => i, i => values[i])));
                            Once("map of text", () => NinoSerializer.Serialize(
                                Enumerable.Range(0, count).ToDictionary(i => "key " + i, i => values[i])));

                            void Once(string what, Action write)
                            {
                                s_calls.Clear();
                                write();
                                foreach (string member in members)
                                    if (!s_calls.TryGetValue(member, out int calls) || calls != count)
                                        errors.Add($"{typeof(T)}, {what} of {count}: {member} called {calls} times");
                            }
                        }
                    }
                }

                public static class Probe
                {
                    public static List<string> Run()
                    {
                        var errors = new List<string>();
                        {{checks}}
                        return errors;
                    }
                }

                {{attribute}} sealed class Part
                {
                    private string _name;
                    public string PartName { get => Getters.Count("PartName", _name); set => _name = value; }
                }
                {{attribute}} struct Piece
                {
                    private string _name;
                    public string PieceName { get => Getters.Count("PieceName", _name); set => _name = value; }
                }
                {{attribute}} abstract class Root { }
                {{types}}
                """);
            Assert.AreEqual(0, result.Errors.Length, result.ErrorText);
            foreach (string kind in new[] { "Sealed", "Open", "Struct", "Derived" })
            {
                Assert.IsTrue(IsChain(kind + "Chained"), kind);
                Assert.IsFalse(IsChain(kind + "Other"), kind);
            }

            var errors = (List<string>)result.Assembly.GetType(format + "Getters.Probe", true)!
                .GetMethod("Run")!.Invoke(null, null);
            Assert.AreEqual(0, errors!.Count, string.Join("\n", errors.Take(30)));

            bool IsChain(string type) =>
                HasFlat(result.Assembly.GetType($"NinoGen.{format}Getters_{type}Formatter", true));
        }
    }
}
