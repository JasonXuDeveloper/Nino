using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;
using Nino.Core.Internal;

#nullable disable
namespace Nino.UnitTests
{
    /// <summary>
    /// <c>fixed</c> buffers as members of <c>[NinoType]</c> structs that are not written as their memory (#617;
    /// RepeatedFieldTests has those that are): a buffer is its elements, as as many fields of their type would be. No
    /// <c>#if</c>: the netstandard2.1 build checks that the generated code compiles the way Unity compiles it.
    /// </summary>
    [TestClass]
    public unsafe partial class FixedBufferTests
    {
        [NinoType]
        public struct WithText
        {
            public int Id;
            public fixed short Values[3];
            public string Name;
            public fixed bool Flags[2];
            public byte Last;
        }

        /// <summary><see cref="WithText"/> with a field for each element.</summary>
        [NinoType]
        public struct WithTextFields
        {
            public int Id;
            public short V0, V1, V2;
            public string Name;
            public bool F0, F1;
            public byte Last;
        }

        [NinoType(format: NinoFormat.Keyed, includeNonPublicMembers: true)]
        public partial struct PrivateKeyed
        {
            private fixed int _values[3];
            public string Name;

            public static PrivateKeyed Of(int first, int second, int third)
            {
                var value = new PrivateKeyed { Name = "keyed" };
                (value._values[0], value._values[1], value._values[2]) = (first, second, third);
                return value;
            }

            public override string ToString() => $"{_values[0]},{_values[1]},{_values[2]} {Name}";
        }

        private static WithText Sample()
        {
            var value = new WithText { Id = 7, Name = "name", Last = 9 };
            for (int i = 0; i < 3; i++)
                value.Values[i] = (short)(i + 1);
            value.Flags[1] = true;
            return value;
        }

        [TestMethod]
        public void BuffersAreTheirElements()
        {
            var fields = new WithTextFields { Id = 7, V0 = 1, V1 = 2, V2 = 3, Name = "name", F1 = true, Last = 9 };
            var bytes = NinoSerializer.Serialize(Sample());
            CollectionAssert.AreEqual(NinoSerializer.Serialize(fields), bytes);
            CollectionAssert.AreEqual(NinoSerializer.Serialize(new[] { fields, fields }),
                NinoSerializer.Serialize(new[] { Sample(), Sample() }));

            var read = NinoDeserializer.Deserialize<WithText>(bytes);
            Assert.AreEqual("7 1,2,3 name False,True 9",
                $"{read.Id} {read.Values[0]},{read.Values[1]},{read.Values[2]} {read.Name} {read.Flags[0]},{read.Flags[1]} {read.Last}");
        }

        [TestMethod]
        public void PrivateBuffersAreReachedThroughTheirType()
        {
            var bytes = NinoSerializer.Serialize(PrivateKeyed.Of(1, 2, 3));
            Assert.AreEqual("1,2,3 keyed", NinoDeserializer.Deserialize<PrivateKeyed>(bytes).ToString());
        }

        [TestMethod]
        public void BoolsOfABufferAreCheckedInEveryMode()
        {
            var bytes = NinoSerializer.Serialize(Sample());
            bytes[^2] = 2; // Flags[1]
            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<WithText>(bytes));
        }

        /// <summary>
        /// NativeAOT hides the field of a buffer's own struct: the element type comes from the attribute of the field it
        /// was declared as (Nino.AotTests writes such structs there).
        /// </summary>
        [TestMethod]
        public void TheDeclaredFieldTellsTheElementType()
        {
            var buffers = new[] { typeof(WithText), typeof(PrivateKeyed), typeof(In<long>) }
                .SelectMany(t => t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                .Select(f => f.FieldType).Where(t => t.Name.EndsWith("e__FixedBuffer")).ToArray();
            CollectionAssert.AreEqual(new[] { typeof(short), typeof(bool), typeof(int), typeof(char) },
                buffers.Select(NinoLayout.BufferElement).ToArray());
            CollectionAssert.AreEqual(buffers.Select(t => t.GetFields().Single().FieldType).ToArray(),
                buffers.Select(NinoLayout.BufferElement).ToArray());
            Assert.IsNull(NinoLayout.BufferElement(typeof(WithText)));
        }

        public struct In<T>
        {
            public fixed char Chars[2];
            public T Last;
        }

#if NET8_0_OR_GREATER
        private static readonly string[] Elements =
            { "byte", "sbyte", "char", "short", "ushort", "int", "uint", "long", "ulong", "float", "double" };

        // What else the struct holds, which decides how it is written: nothing (raw), and each reason not to be.
        private static readonly (string Name, string Members, string Set, string Same)[] Companies =
        {
            ("Alone", "", "", "true"),
            ("Text", "public string Text;", "v.Text = \"text\";", "a.Text == b.Text"),
            ("Pointer", "public nint Pointer;", "v.Pointer = 5;", "a.Pointer == b.Pointer"),
            ("Nullable", "public int? Maybe;", "v.Maybe = 5;", "a.Maybe == b.Maybe"),
            ("List", "public List<int> List;", "v.List = new List<int> { 5 };", "a.List[0] == b.List[0]"),
            ("Init", "public int Set { get; init; }", "v = v with { Set = 5 };", "a.Set == b.Set"),
            ("Readonly", "public readonly int Id; [NinoConstructor(nameof(Id))] public @(int id) { Id = id; }",
                "v = new @(5) { Before = 7, After = 9 };", "a.Id == b.Id"),
        };

        /// <summary>
        /// Buffers with each reason a struct is not written as its memory, in every format, public and private, generic or
        /// not, of bools and of two of the other types a buffer may have, in turn: compiled, round-tripped alone and in a
        /// list, and (positional) written as the same struct with a field for each element.
        /// </summary>
        [TestMethod]
        public void EveryBufferCompilesAndRoundTrips()
        {
            var source = new StringBuilder("using System; using System.Collections.Generic; using Nino.Core;\n");
            var probes = new StringBuilder();
            int count = 0;
            foreach (string format in new[] { "Positional", "VersionTolerant", "Keyed" })
            foreach (bool isPrivate in new[] { false, true })
            foreach (bool generic in new[] { false, true })
            foreach (var company in Companies)
            foreach (string element in new[] { "bool", Elements[count % 11], Elements[(count + 5) % 11] })
            {
                string name = $"S{count++}", self = generic ? name + "<short>" : name;
                string of = generic ? "<T>" : "", last = generic ? "public T Extra;" : "";
                string item = element == "bool" ? "i % 2 == 0" : $"({element})(i + 1)";
                string attribute = $"[NinoType(format: NinoFormat.{format}, includeNonPublicMembers: true)]";
                string access = isPrivate ? "private" : "public";
                source.Append($@"
{attribute} public unsafe partial struct {name}{of}
{{
    public byte Before; {access} fixed {element} _x[3]; {company.Members.Replace("@", name)} public int After; {last}
    public static void Probe(List<string> errors)
    {{
        var v = new {self} {{ Before = 7, After = 9 }}; {company.Set.Replace("@", self)}
        for (int i = 0; i < 3; i++) v._x[i] = {item};
        byte[] bytes = NinoSerializer.Serialize(v);
        Same(errors, v, NinoDeserializer.Deserialize<{self}>(bytes));
        Same(errors, v, NinoDeserializer.Deserialize<List<{self}>>(NinoSerializer.Serialize(new List<{self}> {{ default, v }}))[1]);");
                if (format == "Positional")
                    source.Append($@"
        var f = new F{self} {{ Before = 7, After = 9 }}; {company.Set.Replace("@", "F" + self).Replace("v", "f")}
        for (int i = 0; i < 3; i++) {{ if (i == 0) f._x0 = {item}; else if (i == 1) f._x1 = {item}; else f._x2 = {item}; }}
        if (!bytes.AsSpan().SequenceEqual(NinoSerializer.Serialize(f))) errors.Add(""{name}: not the bytes of its elements"");");
                source.Append($@"
    }}
    private static void Same(List<string> errors, {self} a, {self} b)
    {{
        bool same = b.Before == 7 && b.After == 9 && {company.Same};
        for (int i = 0; i < 3; i++) same &= a._x[i] == b._x[i];
        if (!same) errors.Add(""{name} ({format}, {access}, {company.Name}, {element}{of}): read otherwise"");
    }}
}}");
                if (format == "Positional")
                    source.Append($@"
{attribute} public partial struct F{name}{of}
{{ public byte Before; public {element} _x0, _x1, _x2; {company.Members.Replace("@", "F" + name)} public int After; {last} }}");
                probes.Append($"        {self}.Probe(errors);\n");
            }

            source.Append($"\npublic static class Probes {{ public static List<string> Run() {{ var errors = new List<string>();\n{probes} return errors; }} }}");
            var result = CornerCompiler.Compile(source.ToString(), allowUnsafe: true);
            Assert.AreEqual(0, result.Errors.Length, string.Join("\n", result.Errors.Take(20)));
            var errors = (List<string>)result.Assembly.GetType("Probes")!.GetMethod("Run")!.Invoke(null, null);
            Assert.AreEqual(0, errors.Count, string.Join("\n", errors.Take(40)));
        }
#endif
    }
}
