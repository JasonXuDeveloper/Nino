using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;

#nullable disable
namespace Nino.UnitTests
{
    [NinoType(format: NinoFormat.VersionTolerant)]
    public sealed class LongTuples
    {
        public (int, int, int, int, int, int, int, int, int) Nine;
        public (byte, string, long, int, int, int, int, string, int, int, int, int, int, int, LongTupleItem) Fifteen;
        public List<(int, int, int, int, int, int, int, string)> Eights;
    }

    [NinoType(format: NinoFormat.VersionTolerant)]
    public sealed class LongTupleObjects
    {
        public Tuple<int, string, long, int, int, int, int, Tuple<string>> Eight;
        public List<Tuple<int, int, int, int, int, int, int,
            Tuple<int, int, int, int, int, int, int, Tuple<LongTupleItem>>>> Fifteens;
    }

    [NinoType(format: NinoFormat.VersionTolerant)]
    public sealed class LongTupleItem
    {
        public string Name;
    }

    /// <summary>
    /// Tuples of eight items or more are a <c>ValueTuple</c> whose eighth argument is a tuple of the rest. Nino.Core's
    /// formatter of eight type arguments writes every item in order, as for the shorter ones (they were skipped, with a
    /// NINO007 warning), in generated code and where Nino.Core resolves the formatter at run time. So does its
    /// formatter of a <c>Tuple</c> of eight (#490), whose rest is an object of its own, with a presence byte.
    /// </summary>
    [TestClass]
    public class LongTupleTests
    {
        [TestMethod]
        public void RoundTrips()
        {
            var value = new LongTuples
            {
                Nine = (1, 2, 3, 4, 5, 6, 7, 8, 9),
                Fifteen = (1, "two", 3, 4, 5, 6, 7, "eight", 9, 10, 11, 12, 13, 14, new LongTupleItem { Name = "fifteen" }),
                Eights = new List<(int, int, int, int, int, int, int, string)> { (1, 2, 3, 4, 5, 6, 7, "a"), default },
            };
            var copy = NinoDeserializer.Deserialize<LongTuples>(NinoSerializer.Serialize(value));
            Assert.AreEqual(value.Nine, copy.Nine);
            Assert.AreEqual(value.Fifteen.Item14, copy.Fifteen.Item14);
            Assert.AreEqual("eight", copy.Fifteen.Item8);
            Assert.AreEqual("fifteen", copy.Fifteen.Item15.Name);
            Assert.AreEqual(value.Fifteen with { Item15 = null }, copy.Fifteen with { Item15 = null });
            CollectionAssert.AreEqual(value.Eights, copy.Eights);
        }

        [TestMethod]
        public void WritesEveryItemInOrder()
        {
            var tuple = new LongTuples { Nine = (1, 2, 3, 4, 5, 6, 7, 8, 9) };
            var bytes = NinoSerializer.Serialize(tuple.Nine);
            // The first seven items as Nino.Core's tuple of seven writes them, then the rest as its tuple of two.
            CollectionAssert.AreEqual(NinoSerializer.Serialize((1, 2, 3, 4, 5, 6, 7))
                .Concat(NinoSerializer.Serialize((8, 9))).ToArray(), bytes);
            Assert.AreEqual(tuple.Nine, NinoDeserializer.Deserialize<(int, int, int, int, int, int, int, int, int)>(bytes));
        }

        [TestMethod]
        public void TupleObjectsRoundTrip()
        {
            var value = new LongTupleObjects
            {
                Eight = Tuple.Create(1, "two", 3L, 4, 5, 6, 7, "eight"),
                Fifteens = new()
                {
                    new(1, 2, 3, 4, 5, 6, 7,
                        Tuple.Create(8, 9, 10, 11, 12, 13, 14, new LongTupleItem { Name = "fifteen" })),
                    null,
                },
            };
            byte[] bytes = NinoSerializer.Serialize(value);
            var copy = NinoDeserializer.Deserialize<LongTupleObjects>(bytes);
            Assert.AreEqual(value.Eight, copy.Eight);
            Assert.AreEqual(7, copy.Fifteens[0].Item7);
            Assert.AreEqual(14, copy.Fifteens[0].Rest.Item7);
            Assert.AreEqual("fifteen", copy.Fifteens[0].Rest.Rest.Item1.Name);
            Assert.IsNull(copy.Fifteens[1]);
            CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(copy));
        }

        [TestMethod]
        public void PublishesEveryItem()
        {
            Assert.AreEqual(string.Join(";",
                "Nine:System.ValueTuple<int, int, int, int, int, int, int, System.ValueTuple<int, int>>:" +
                "tuple(raw(4),raw(4),raw(4),raw(4),raw(4),raw(4),raw(4),raw(4),raw(4))",
                "Fifteen:System.ValueTuple<byte, string, long, int, int, int, int, System.ValueTuple<string, int, int, " +
                "int, int, int, int, System.ValueTuple<Nino.UnitTests.LongTupleItem>>>:" +
                "tuple(raw(1),string,raw(8),raw(4),raw(4),raw(4),raw(4),string,raw(4),raw(4),raw(4),raw(4),raw(4)," +
                "raw(4),type(Nino.UnitTests.LongTupleItem))",
                "Eights:System.Collections.Generic.List<System.ValueTuple<int, int, int, int, int, int, int, " +
                "System.ValueTuple<string>>>:seq(tuple(raw(4),raw(4),raw(4),raw(4),raw(4),raw(4),raw(4),string))"),
                Layout<LongTuples>());
            Assert.AreEqual(string.Join(";",
                "Eight:System.Tuple<int, string, long, int, int, int, int, System.Tuple<string>>:" +
                "nullable(tuple(raw(4),string,raw(8),raw(4),raw(4),raw(4),raw(4),nullable(tuple(string))))",
                "Fifteens:System.Collections.Generic.List<System.Tuple<int, int, int, int, int, int, int, " +
                "System.Tuple<int, int, int, int, int, int, int, System.Tuple<Nino.UnitTests.LongTupleItem>>>>:" +
                "seq(nullable(tuple(raw(4),raw(4),raw(4),raw(4),raw(4),raw(4),raw(4)," +
                "nullable(tuple(raw(4),raw(4),raw(4),raw(4),raw(4),raw(4),raw(4)," +
                "nullable(tuple(type(Nino.UnitTests.LongTupleItem))))))))"),
                Layout<LongTupleObjects>());

            static string Layout<T>() => typeof(T).Assembly.GetCustomAttributes<NinoTypeLayoutAttribute>()
                .Single(a => a.Type == typeof(T)).Members;
        }

        [TestMethod]
        public void ResolvesAtRunTime()
        {
            // Box<T> of a tuple the generator never sees closed: Nino.Core resolves its formatter (it had none).
            var result = CornerCompiler.Compile(@"
using Nino.Core;
namespace LongTuple
{
    [NinoType] public sealed class Box<T> { public T V; }
    public static class Api
    {
        public static byte[] Write<T>(T v) => NinoSerializer.Serialize(new Box<T> { V = v });
        public static T Read<T>(byte[] b) => NinoDeserializer.Deserialize<Box<T>>(b).V;
    }
}");
            Assert.AreEqual(0, result.Errors.Length, result.ErrorText);
            var api = result.Assembly.GetType("LongTuple.Api", true);
            Check((1, 2, 3, 4, 5, 6, 7, "eight", 9), NinoSerializer.Serialize((1, 2, 3, 4, 5, 6, 7, "eight", 9)));
            Check(Tuple.Create(1, 2, 3, 4, 5, 6, 7, "eight"),
                NinoSerializer.Serialize(Tuple.Create(1, 2, 3, 4, 5, 6, 7, "eight")));

            void Check<T>(T value, byte[] generated)
            {
                object Call(string method, object argument) =>
                    api.GetMethod(method)!.MakeGenericMethod(typeof(T)).Invoke(null, new[] { argument });

                var bytes = (byte[])Call("Write", value);
                // The null flag of the box, then the items as generated code writes them.
                CollectionAssert.AreEqual(new byte[] { 1 }.Concat(generated).ToArray(), bytes);
                Assert.AreEqual(value, Call("Read", bytes));
            }
        }

        [TestMethod]
        public void IsNoLongerSkipped()
        {
            var result = CornerCompiler.Compile(@"
using Nino.Core;
namespace LongTuple
{
    [NinoType] public sealed class Nine { public (int, int, int, int, int, int, int, int, int) T; }
    [NinoType] public sealed class Eight
    {
        public System.Tuple<int, int, int, int, int, int, int, System.Tuple<int>> T;
    }
}");
            Assert.AreEqual(0, result.Errors.Length, result.ErrorText);
            Assert.IsFalse(result.HasAnalyzer("NINO007"), string.Join("\n", result.AnalyzerDiagnostics));
        }
    }
}
