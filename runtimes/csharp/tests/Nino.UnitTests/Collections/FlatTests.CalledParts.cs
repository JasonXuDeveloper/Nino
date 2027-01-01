using System;
using System.Linq;
using System.Reflection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;
using Nino.Core.CompilerServices;
using Nino.UnitTests.Subset.Flat;

namespace Nino.UnitTests
{
    /// <summary>
    /// Flat bodies with more members than one run loop has locals for, whose chains call parts
    /// (<see cref="NinoPartCall{TOwner,TPart}"/>): against twins written by generated bodies, over held and empty
    /// slots, growing the buffer at every byte, every cut, changed bytes, and data of an older version that ends at
    /// every byte.
    /// </summary>
    public partial class FlatTests
    {
        private static readonly string[] WideTexts =
        {
            null, "", "x", "seven c", "exactly sixteen!", "seventeen chars..", "a text past every short form's length",
            "é", "ünïcödé ïs Lätïn-1", "界", "界short", "漢字かな交じり文は二バイト",
            "漢字かな交じり文は二バイトで書かれる長い文です",
        };

        private static MemberInfo[] Members(Type type) =>
            type.GetFields().Concat<MemberInfo>(type.GetProperties())
                .OrderBy(static m => m.Name, StringComparer.Ordinal).ToArray();

        /// <summary>Values with every public member filled by its type.</summary>
        private static T[] Filled<T>(int count, int seed)
        {
            var random = new Random(seed);
            return Enumerable.Range(0, count).Select(_ => (T)Filled(typeof(T), random)).ToArray();
        }

        private static object Filled(Type type, Random random)
        {
            object value = Activator.CreateInstance(type);
            foreach (var member in Members(type))
            {
                var held = member is FieldInfo field ? field.FieldType : ((PropertyInfo)member).PropertyType;
                Set(member, value,
                    held == typeof(string) ? WideTexts[random.Next(WideTexts.Length)] :
                    held == typeof(int) ? random.Next() :
                    held == typeof(long) ? random.Next() * -5L :
                    held == typeof(bool) ? random.Next(2) == 0 :
                    held == typeof(DateTime) ? new DateTime(2024, 5, 6).AddSeconds(random.Next()) :
                    held == typeof(int?) ? random.Next(3) == 0 ? null : (int?)random.Next() :
                    held == typeof(long?) ? random.Next(3) == 0 ? null : (long?)random.Next() :
                    held == typeof(FlatOne) ? Ones(14, true, random.Next())[random.Next(14)] :
                    held == typeof(FlatWideUser) ? random.Next(5) == 0 ? null : Filled(held, random) :
                    held == typeof(FlatWideBadges) ? random.Next(5) switch
                    {
                        0 => null,
                        1 => Filled(typeof(FlatWideMedals), random),
                        _ => Filled(held, random),
                    } :
                    throw new NotSupportedException(held.Name));
            }

            return value;
        }

        private static void Set(MemberInfo member, object target, object value)
        {
            if (member is FieldInfo field)
                field.SetValue(target, value);
            else
                ((PropertyInfo)member).SetValue(target, value);
        }

        /// <summary>The twin with <paramref name="value"/>'s members.</summary>
        private static TTwin TwinOf<T, TTwin>(T value)
        {
            object twin = Activator.CreateInstance(typeof(TTwin));
            foreach (var (from, to) in Members(typeof(T)).Zip(Members(typeof(TTwin)), static (from, to) => (from, to)))
                Set(to, twin, from is FieldInfo field ? field.GetValue(value) : ((PropertyInfo)from).GetValue(value));
            return (TTwin)twin;
        }

        [TestMethod]
        public void BodiesWithCalledPartsWriteAndReadTheGeneratedBodysBytes()
        {
            Check<FlatWide, FlatWideTwin>();
            Check<FlatWideMixed, FlatWideMixedTwin>();
            Check<FlatWideNested, FlatWideNestedTwin>();
            Check<FlatWidePoint, FlatWidePointTwin>();
            Check<FlatWideKeyed, FlatWideKeyedTwin>();
            Check<FlatWideTolerant, FlatWideTolerantTwin>();

            static void Check<T, TTwin>()
            {
                string name = typeof(T).Name;
                StringAssert.Contains(Formatter<T>("__Flat").BaseType!.ToString(), "NinoPartCall`2[", name);
                Assert.IsFalse(HasFlat(Formatter<TTwin>()), name);
                SameRuns<T, TTwin>(Filled<T>, TwinOf<T, TTwin>, name);
                EveryCutIsRejected(static seed => Filled<T>(4, seed));
                MutationsReadAlike<T, TTwin>(NinoSerializer.Serialize(Filled<T>(17, 3)), name);
                foreach (T value in Filled<T>(20, 5))
                {
                    byte[] one = NinoSerializer.Serialize(value);
                    CollectionAssert.AreEqual(NinoSerializer.Serialize(TwinOf<T, TTwin>(value)), one, name);
                    CollectionAssert.AreEqual(one, NinoSerializer.Serialize(NinoDeserializer.Deserialize<T>(one)), name);
                    T held = Filled<T>(1, 7)[0];
                    NinoDeserializer.Deserialize(one, ref held);
                    CollectionAssert.AreEqual(one, NinoSerializer.Serialize(held), $"{name} into existing");
                }
            }
        }

        /// <summary>
        /// The JITs before .NET 10's take fewer locals' worth of a body into a run's loop (FlatRules.MaxLocals), so the
        /// target decides from how many strings on a body calls parts.
        /// </summary>
        [TestMethod]
        [DataRow("", 3, false, false)]
        [DataRow("", 4, true, false)]
        [DataRow("", 6, true, false)]
        [DataRow("", 7, true, true)]
        [DataRow("[NinoUtf8] ", 10, false, false)]
        [DataRow("[NinoUtf8] ", 11, true, false)]
        [DataRow("[NinoUtf8] ", 18, true, false)]
        [DataRow("[NinoUtf8] ", 19, true, true)]
        public void TheTargetDecidesWhichBodiesCallParts(string encoding, int strings, bool before, bool since)
        {
            string members = string.Concat(Enumerable.Range(0, strings).Select(i => $"{encoding}public string S{i}; "));
            string source = "using Nino.Core; namespace Budget { [NinoType] public sealed class Texts { public int Id; " +
                            members + "} }";
            Assert.AreEqual(before, CallsParts());
            Assert.AreEqual(before, CallsParts("NET8_0_OR_GREATER", "NET9_0_OR_GREATER"));
            Assert.AreEqual(since, CallsParts("NET8_0_OR_GREATER", "NET9_0_OR_GREATER", "NET10_0_OR_GREATER"));

            bool CallsParts(params string[] symbols) =>
                CornerCompiler.Compile(source, load: false, preprocessorSymbols: symbols).GeneratedCode
                    .Contains("NinoPartCall<");
        }

        [TestMethod]
        public void CalledPartsReadOverHeldAndEmptySlots()
        {
            ReadsOverSlots(Filled<FlatWide>);
            ReadsOverSlots(Filled<FlatWideMixed>);
            ReadsOverSlots(Filled<FlatWideNested>);
            ReadsOverSlots(Filled<FlatWideKeyed>);
            ReadsOverSlots(Filled<FlatWideTolerant>);
        }

        [TestMethod]
        public void CalledPartsGrowTheBufferAtEveryByte()
        {
            GrowAtEveryByte((id, first, second) => new FlatWide
            {
                Id = id, A = first, B = second, C = first, E = second, F = first, H = second, I = first, K = second,
                L = first,
            });
            GrowAtEveryByte((id, first, second) => new FlatWidePoint
            {
                Id = id, A = first, B = second, C = first, D = second, E = first, G = second, H = first, I = second,
            });
        }

        /// <summary>A version-tolerant body that ends after any of its bytes: members it has none of keep their values,
        /// and one cut in two is rejected, as in the twin.</summary>
        [TestMethod]
        public void OlderDataEndsAnywhereInACalledPart()
        {
            const int header = 4 + 1 + 4; // the array's length, a presence byte and the region's length
            byte[] whole = NinoSerializer.Serialize(Filled<FlatWideTolerant>(1, 11));
            byte[] next = NinoSerializer.Serialize(Filled<FlatWideTolerant>(17, 12)).AsSpan(4).ToArray();
            for (int members = 0; members <= whole.Length - header; members++)
            {
                byte[] data = whole.AsSpan(0, header + members).ToArray().Concat(next).ToArray();
                BitConverter.GetBytes(18).CopyTo(data, 0);
                BitConverter.GetBytes(members).CopyTo(data, header - 4);
                ReadsAlike<FlatWideTolerant, FlatWideTolerantTwin>(data, $"{members} bytes");
            }
        }
    }
}
