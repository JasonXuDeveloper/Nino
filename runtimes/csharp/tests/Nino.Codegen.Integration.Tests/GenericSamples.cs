using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;
using Samples;

namespace Nino.Codegen.Integration.Tests
{
    /// <summary>
    /// Values of <see cref="Generics"/> (closed generic types as members) for the round trips in each language, and
    /// what the Go and Rust tests share: running a tool and the line protocol of their harnesses.
    /// </summary>
    internal static class GenericSamples
    {
        internal static Generics Full() => new()
        {
            Number = new Box<int> { Label = "number", Value = -42 },
            Text = new Box<string> { Label = null, Value = "text ✓" },
            Duo = new Duo<long, string> { First = long.MinValue, Second = "second" },
            Nested = new Box<Box<int>> { Label = "outer", Value = new Box<int> { Label = "inner", Value = 7 } },
            Mixed = new Box<Duo<string, Vec2>>
            {
                Label = "mixed", Value = new Duo<string, Vec2> { First = "vec", Second = new Vec2 { X = 1.5f, Y = -2 } },
            },
            Boxes = new List<Box<int>> { new() { Label = "a", Value = 1 }, null, new() { Value = 3 } },
            Many = new Many<Box<long>>
            {
                Items = new List<Box<long>> { new() { Value = long.MaxValue }, null },
                ByName = new Dictionary<string, Box<long>> { ["one"] = new() { Value = 1 }, ["none"] = null },
                Inner = new Box<Box<long>> { Label = "inner", Value = new Box<long> { Value = -1 } },
                Pair = new Duo<int, Box<long>> { First = 5, Second = new Box<long> { Label = "second", Value = 2 } },
                Next = new Many<Box<long>> { Items = new List<Box<long>>(), Tuple = (1, null) },
                Tuple = (-1, new Box<long> { Value = 10 }),
            },
            Array = new Box<int[]> { Value = new[] { 1, -2, int.MaxValue } },
            ByName = new Dictionary<string, Duo<int, Box<string>>>
            {
                ["x"] = new() { First = 1, Second = new Box<string> { Value = "x" } },
                ["y"] = new() { First = 2 },
            },
            Tags = new Box<List<Tag>> { Value = new List<Tag> { new() { Name = "tag", Weight = 3 } } },
            Tuple = new Box<(int, string)> { Value = (9, "nine") },
            Maybe = new Box<int?> { Label = "maybe", Value = 11 },
            Entry = new Box<KeyValuePair<string, long>> { Value = new KeyValuePair<string, long>("key", -5) },
            Ints = new Many<int>
            {
                Items = new List<int> { 1, 2, 3 }, Pair = new Duo<int, int> { First = 4, Second = 5 },
                Tuple = (6, 7), Inner = new Box<int> { Value = 8 },
            },
        };

        /// <summary>Closed generic types in polymorphic slots, among the other types the slots allow.</summary>
        internal static Pens Pens() => new()
        {
            Star = new Crate<int> { Name = "int crate", Content = 42 },
            Animals = new List<Animal>
            {
                new Crate<string> { Name = "string crate", Content = "s" },
                new Cat { Name = "Tom", Lives = 9 },
                null,
                new Crate<List<Tag>> { Content = new List<Tag> { new() { Name = "tag", Weight = 1 } } },
                new Crate<Box<long>> { Name = "boxed", Content = new Box<long> { Label = "box", Value = -7 } },
            },
            Shape = new Patch<string> { Area = 1.5, Value = "patch" },
            Shapes = new List<IShape> { new Square { Area = 4, Side = 2 }, new Patch<int> { Area = 2, Value = -3 }, null },
            Anything = new Crate<int> { Name = "anything", Content = 1 },
        };

        /// <summary><c>NinoNullable&lt;T&gt;</c> members with and without values.</summary>
        internal static Sparse Sparse() => new()
        {
            One = 7,
            Point = new Vec2 { X = 1.5f, Y = -2 },
            Array = new NinoNullable<long>[] { long.MinValue, default, 3 },
            List = new List<NinoNullable<Rank>> { default, Rank.Gold },
            Guids = new NinoNullable<Guid>[] { new Guid("0f8fad5b-d9cb-469f-a165-70867728950e"), default },
            Points = new List<NinoNullable<Vec2>> { default, new Vec2 { X = 3, Y = 4 } },
            Boxed = new Box<NinoNullable<int>> { Label = "boxed", Value = -1 },
            BoxedList = new Box<List<NinoNullable<long>>> { Value = new List<NinoNullable<long>> { 1, default } },
        };

        /// <summary>
        /// Raw nullables with and without values in each sequence, and in a dictionary's value; one element in each
        /// set unless <paramref name="ordered"/> (written in the same order by any set).
        /// </summary>
        internal static Slots Slots(bool ordered)
        {
            var stack = new Stack<Vec2?>();
            stack.Push(null);
            stack.Push(new Vec2 { X = 1.5f, Y = -2 });
            var value = new Slots
            {
                Queue = new Queue<long?>(new long?[] { long.MinValue, null, 3 }),
                Set = new HashSet<int?> { 4 },
                Stack = stack,
                Nested = new List<SortedSet<int?>> { new() { null }, null, new() },
                BoxedSet = new Box<HashSet<int?>> { Label = "boxed", Value = new HashSet<int?> { null } },
                Map = new Dictionary<int, long?> { [1] = null },
            };
            if (ordered)
            {
                value.Set.Add(null);
                value.Nested[0].UnionWith(new int?[] { 2, -2 });
                value.BoxedSet.Value.Add(7);
            }

            return value;
        }

        /// <summary><see cref="Full"/> with at most one entry in each map: written in the same order by any map.</summary>
        internal static Generics SingleEntries()
        {
            var value = Full();
            value.Many.ByName.Remove("none");
            value.ByName.Remove("y");
            return value;
        }

        /// <summary>Each cave holds the next in another of its members, before values read after it.</summary>
        private static Cave MakeCave(int depth)
        {
            var cave = new Cave { Value = depth };
            for (int i = depth - 1; i > 0; i--)
            {
                var next = cave;
                cave = new Cave { Value = i, Way = new Way("way") };
                switch (i % 6)
                {
                    case 0: cave.Caves = new[,] { { new Cave { Value = -i }, next }, { null, new Cave { Value = -i } } }; break;
                    case 1: cave.Door = new Door { Key = i, Cave = next }; break;
                    case 2: cave.Doors = new List<Door> { new() { Key = i }, new() { Key = -i, Cave = next }, default }; break;
                    case 3: cave.Back = new Door { Key = i, Cave = next }; break;
                    case 4: cave.Duo = new Duo<int, Cave> { First = i, Second = next }; break;
                    default: cave.Way = new Way(next); break;
                }
            }

            return cave;
        }

        private static Thicket MakeThicket(int depth)
        {
            var thicket = new Thicket();
            for (int i = depth; i > 0; i--)
                thicket = new Thicket { new() { Label = "leaf" + i }, null, new() { Label = "t" + i, Value = thicket } };
            return thicket;
        }

        /// <summary>
        /// The deepest data .NET reads of types that nest without a deferred body, and one level more, which it refuses:
        /// each type alone and in a class, whose body counts too. .NET says where it stops: near 512 where one body a
        /// level counts, near 256 where a struct and a class both do.
        /// </summary>
        internal static List<(string Type, byte[] Bytes, bool Refused)> DepthLimits()
        {
            var cases = new List<(string, byte[], bool)>();
            var nest = new Nest { Inner = new List<Nest> { default } };
            var burrow = new Burrow(new List<Burrow> { default });
            Add(default, nest, 0);
            Add(new Den(), new Den { Nest = nest }, 1);
            Add(default, burrow, 0);
            Add(new Warren(), new Warren { Burrow = burrow }, 1);
            Add(new Grove(), new Grove { new() }, 0);
            var hook = new Hook { Next = new Coupling(default) };
            Add(default, hook, 0);
            int levels = Add(new Coupling(default), new Coupling(hook), 0);
            // Neither can hold itself, so what they hold nests as deep as alone.
            Assert.AreEqual(levels, Add(new Bogie { First = new Coupling(default) }, new Bogie { First = new Coupling(hook) }, 4));
            Assert.AreEqual(levels, Add(new Shunt(new Coupling(default)), new Shunt(new Coupling(hook)), 4));
            Add(new Train(), new Train { First = hook }, 1);
            Add(new Wrapping(), new Wrapping { Inside = new Wrapping() }, 0);
            Add(new Locker(), new Locker { Content = new Locker() }, 0);
            Add(new Delivery { Parcel = new Wrapping() }, new Delivery { Parcel = new Wrapping { Inside = new Wrapping() } }, 1);
            return cases;

            // From the values of one level and of two: after the header, each level writes the same before the next.
            int Add<T>(T one, T two, int header)
            {
                byte[] last = NinoSerializer.Serialize(one), data = NinoSerializer.Serialize(two);
                var level = data.Skip(header).Take(data.Length - last.Length).ToArray();
                byte[] Nested(int depth) => data.Take(header).Concat(Enumerable.Repeat(level, depth - 1).SelectMany(b => b))
                    .Concat(last.Skip(header)).ToArray();
                bool Reads(int depth)
                {
                    try
                    {
                        NinoDeserializer.Deserialize<T>(Nested(depth));
                        return true;
                    }
                    catch (NinoDataException)
                    {
                        return false;
                    }
                }

                int limit = Enumerable.Range(200, 400).TakeWhile(Reads).Last();
                Assert.IsLessThan(599, limit, $"{typeof(T)} has no limit");
                string type = NinoTypeId.GetRuntimeName(typeof(T));
                cases.Add((type, Nested(limit), false));
                cases.Add((type, Nested(limit + 1), true));
                return limit;
            }
        }

        /// <summary>
        /// The cases each harness reads and writes back: the codec's .NET type name and the bytes; with maps of more
        /// than one entry when <paramref name="ordered"/> (the reader keeps their order).
        /// </summary>
        internal static List<(string Type, byte[] Bytes)> Cases(bool ordered)
        {
            var cases = new List<(string, byte[])>
            {
                ("Samples.Generics", NinoSerializer.Serialize(SingleEntries())),
                ("Samples.Generics", NinoSerializer.Serialize(new Generics())),
                ("Samples.Generics", NinoSerializer.Serialize<Generics>(null)),
                ("Samples.Tag", NinoSerializer.Serialize(new Tag { Name = "tag", Weight = -1 })),
                ("Samples.Sparse", NinoSerializer.Serialize(Sparse())),
                ("Samples.Sparse", NinoSerializer.Serialize(new Sparse())),
                ("Samples.Slots", NinoSerializer.Serialize(Slots(ordered))),
                ("Samples.Slots", NinoSerializer.Serialize(new Slots())),
                ("Samples.Pens", NinoSerializer.Serialize(Pens())),
                ("Samples.Pens", NinoSerializer.Serialize(new Pens { Anything = new Patch<int> { Value = 5 } })),
            };
            // C# unions: as members, in a list, at the top level and held as an object (behind the union's type id).
            cases.Add(("Samples.Shots", NinoSerializer.Serialize(new Shots
            {
                One = new Shot(new Vec2 { X = 1.5f, Y = -2 }),
                Two = new Shot(new Dog { Name = "Fido", Bones = 3 }),
                Many = new List<Shot> { new(7), default, new("shot"), new(new List<long> { 1, -2 }) },
                Amount = new Amount(2.5f),
                Amounts = new List<Amount>
                {
                    new(1), new(new List<string> { "a", null }), default, new(new List<int> { 3 }), new(-0.5f),
                },
            })));
            cases.Add(("Samples.Amount", NinoSerializer.Serialize(new Amount(new List<int> { 4, 5 }))));
            cases.Add(("Samples.Shots", NinoSerializer.Serialize(new Shots())));
            cases.Add(("Samples.Shot", NinoSerializer.Serialize(new Shot("top"))));
            cases.Add(("Samples.Pens", NinoSerializer.Serialize(new Pens { Anything = new Shot(5) })));
            cases.Add(("Samples.Ledger", NinoSerializer.Serialize(new Ledger
            {
                Rows = new() { (1, long.MinValue), null, (255, 2) },
                Notes = new() { ("a", new() { TimeSpan.MinValue, new TimeSpan(5) }), default },
                Days = new() { [3] = new() { Access.Read | Access.Admin, default } },
            })));
            cases.Add(("Samples.Cave", NinoSerializer.Serialize(MakeCave(300))));
            if (ordered)
                cases.Add(("Samples.Generics", NinoSerializer.Serialize(Full())));
            return cases;
        }

        /// <summary>The <c>--roots</c> option every language's harness generates with.</summary>
        internal const string RootsOption =
            "Ints=System.Collections.Generic.List<System.Int32>;Tags=System.Collections.Generic.Dictionary<System.String,Samples.Tag>;" +
            "MaybeLong=System.Nullable<System.Int64>;Words=System.String[];Vectors=System.Numerics.Vector4[];" +
            "MaybeInts=System.Nullable<System.Int32>[,];Memory=System.Memory<System.Int32>;" +
            "Pairs=System.ValueTuple<System.String,System.Int32>[,,,,];Things=System.Object[];" +
            "Groves=Samples.Grove;Thickets=Samples.Thicket";

        /// <summary>Whole payloads of types with no layout of their own, read through <see cref="RootsOption"/>.</summary>
        internal static List<(string Name, string Type, byte[] Bytes)> RootCases()
        {
            var cases = new List<(string, string, byte[])>();
            void Add<T>(string name, params T[] values)
            {
                foreach (var value in values)
                    cases.Add((name, NinoTypeId.GetRuntimeName(typeof(T)), NinoSerializer.Serialize(value)));
            }

            Add("Ints", new List<int> { 1, -2, int.MaxValue }, null);
            Add("Tags", new Dictionary<string, Tag> { ["a"] = new Tag { Name = "a", Weight = 3 } });
            Add<long?>("MaybeLong", -7, null);
            Add("Words", new[] { new[] { "x", null, "中" } });
            Add("Vectors", new[] { new Vector4(1, 2, 3, 4), default }, null);
            Add("MaybeInts", new int?[,] { { 1, null }, { null, 4 } }, null);
            Add<Memory<int>>("Memory", new[] { 1, 2 }, default);
            Add("Pairs", new (string, int)[,,,,] { { { { { ("a", 1), (null, 2) } } } } }, null);
            Add("Things", new[] { new object[] { new Shot("held"), null, new Tag { Name = "tag" }, new Crate<int> { Content = 1 } } });
            Add("Groves", new Grove { new(), null, new() { new() } }, null);
            Add("Thickets", MakeThicket(300), null);
            return cases;
        }

        internal static string Hex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();

        /// <summary>
        /// Runs <paramref name="tool"/> in <paramref name="dir"/>: its exit code and output, or null when the tool is
        /// not on the PATH.
        /// </summary>
        internal static (int Code, string Output)? Run(string dir, string tool, params string[] args)
        {
            var start = new ProcessStartInfo(tool, args)
            {
                WorkingDirectory = dir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            Process process;
            try
            {
                process = Process.Start(start)!;
            }
            catch (System.ComponentModel.Win32Exception)
            {
                return null;
            }

            using (process)
            {
                var stderr = process.StandardError.ReadToEndAsync();
                string stdout = process.StandardOutput.ReadToEnd();
                process.WaitForExit();
                return (process.ExitCode, stdout + stderr.Result);
            }
        }

        /// <summary>
        /// Writes what the Go and Rust harnesses read, one per line (<c>type hex</c>): <see cref="Cases"/>,
        /// <see cref="RootCases"/> and <see cref="DepthLimits"/>.
        /// </summary>
        internal static List<(string Type, byte[] Bytes, bool Refused)> WriteCases(string path, bool ordered)
        {
            var cases = Cases(ordered).Concat(RootCases().Select(c => (c.Type, c.Bytes)))
                .Select(c => (c.Type, c.Bytes, Refused: false)).Concat(DepthLimits()).ToList();
            File.WriteAllText(path, string.Concat(cases.Select(c => c.Type + " " + Hex(c.Bytes) + "\n")));
            return cases;
        }

        /// <summary>
        /// The harness's lines (<c>ok hex</c> or <c>error message</c>): the bytes it wrote back are .NET's, and what .NET
        /// refuses is an error.
        /// </summary>
        internal static void AssertRoundTrips(List<(string Type, byte[] Bytes, bool Refused)> cases, string output)
        {
            var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Where(l => l.StartsWith("ok ", StringComparison.Ordinal) ||
                            l.StartsWith("error ", StringComparison.Ordinal)).ToList();
            Assert.AreEqual(cases.Count, lines.Count, output);
            for (int i = 0; i < cases.Count; i++)
            {
                if (cases[i].Refused)
                    StringAssert.StartsWith(lines[i], "error ", $"case {i} ({cases[i].Type})");
                else
                    Assert.AreEqual("ok " + Hex(cases[i].Bytes), lines[i], $"case {i} ({cases[i].Type})");
            }
        }

        /// <summary>A tool the test needs is not on the PATH: inconclusive locally, a failure in CI (which sets it up).</summary>
        internal static void Missing(string tool)
        {
            if (Environment.GetEnvironmentVariable("CI") == "true")
                Assert.Fail(tool + " is not on the PATH (CI sets it up: .github/workflows/ci.yml).");
            Assert.Inconclusive(tool + " is not on the PATH.");
        }

        internal static void Delete(string dir)
        {
            if (dir != null && Directory.Exists(dir))
                Directory.Delete(dir, true);
        }
    }
}
