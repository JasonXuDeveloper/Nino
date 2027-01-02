using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Collections.Immutable;
using System.Linq;
using System.Numerics;
using System.Text;
using Nino.Core;

namespace Nino.Fuzz
{
    /// <summary>
    /// The values whose bytes seed each target. Fixed contents (no random Guid, no clock) so a seed reproduces a run.
    /// </summary>
    public static class Samples
    {
        public static NameValueCollection LegacyNames()
        {
            var names = new NameValueCollection { { null, "first" }, { "name", "value" }, { "name", "value" } };
            names.Set("null", null);
            names.Add("null", "second");
            names.Add("empty", null);
            return names;
        }

        public static StringDictionary LegacyStringMap() => new() { { "Mixed", "value" }, { "É", null } };

        public static Prims Prims() => new()
        {
            B = true, C = Color.Blue, Bg = Big.B, Dec = 12.345m, Dt = new DateTime(2024, 5, 6, 7, 8, 9, DateTimeKind.Utc),
            Dto = DateTimeOffset.UnixEpoch.AddHours(3), G = new Guid("0f8fad5b-d9cb-469f-a165-70867728950e"),
            Ts = TimeSpan.FromHours(5), Ch = 'x', D = 3.5, NI = 5, Raw = new RawS { A = 1, B = true, C = Color.Green, D = 99 },
            Str = "hello wörld", U8 = "héllo 😀", BI = BigInteger.Parse("123456789012345678901234567890"),
            Uri = new Uri("https://example.com/a?b=c"), Ver = new Version(1, 2, 3, 4),
            Cul = System.Globalization.CultureInfo.GetCultureInfo("en-US"), SB = new StringBuilder("sb text ✓"),
            Zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin"),
            Bits = new System.Collections.BitArray(new[] { true, false, true }), Tup = (7, "seven"), Kvp = new(8, "eight"),
            Lz = new Lazy<int>(() => 42), H = (Half)1.5, I128 = Int128.MaxValue, DO = new DateOnly(2020, 1, 2),
            TO = new TimeOnly(10, 11), Ru = new Rune('A'),
        };

        public static Prims PrimsSparse() => new()
        {
            Str = "", NI = null, Dec = decimal.MinValue, Ver = new Version(0, 1),
            Zone = TimeZoneInfo.CreateCustomTimeZone("Europe/Berlin", TimeSpan.FromHours(3), "Custom", "Custom"),
        };

        public static Strings Strings() => new()
        {
            Ascii = "Nino fuzz", Latin1 = "Café crème", Utf16 = "中文字符串", Utf8 = "ニノ😀 ünï",
            Many = new[] { "a", null, "", "日本", "ÿĀ", new string('x', 70) },
            ManyUtf8 = new() { "é", null, "😀😀", "" }, Map = new() { ["k"] = "v", ["ключ"] = null, [""] = "e" },
            Chars = "chars".ToCharArray(), CharList = new() { 'a', '\uD800', 'z' }, Empty = "", Null = null,
            Counts = new() { ["one"] = 1, ["日本"] = 2, [""] = 3, ["x"] = 4, ["long key " + new string('k', 70)] = 5 },
            Names = new() { [1] = "a", [2] = null, [3] = "ÿĀ", [4] = "日本語", [5] = "" },
            SetUtf8 = new() { "é", "😀", "", "ascii", null }, CountsUtf8 = new() { ["ü"] = 1, ["😀😀"] = -2, ["k"] = 3, ["z"] = 4 },
            Pairs = new[] { new KeyValuePair<string, int>("p", 1), new("日", 2), new(null, 3) },
            Optional = new() { ["a"] = 1, ["b"] = null, ["ü"] = -3, [""] = null },
            Triples = new() { ("x", 1, "y"), (null, 2, "日本"), ("", -3, null) },
            Mixed = new[] { ((int?)1, "m", 2L, new DateTimeOffset(2020, 1, 2, 3, 4, 5, TimeSpan.FromHours(2))),
                (null, null, -1L, default) },
            TupleText = Tuple.Create(1, "日本", true, "t"),
            TupleFixed = Tuple.Create(true, new DateTimeOffset(2020, 1, 2, 3, 4, 5, TimeSpan.FromHours(-3))),
            TupleList = new() { Tuple.Create("a", (int?)1), null, Tuple.Create((string)null, (int?)null) },
            TupleMap = new() { [1] = Tuple.Create("ü", new Guid("0f8fad5b-d9cb-469f-a165-70867728950e")), [2] = null },
            TupleSet = new() { Tuple.Create(1, "x"), Tuple.Create(2, "ÿĀ"), Tuple.Create(3, (string)null) },
            TupleBlocks = new[] { Tuple.Create(1, 2L), null, Tuple.Create(-3, -4L) },
            // Nine pairs: keys that are tuples are read as a run from four pairs and written as one from eight.
            TripleMap = Enumerable.Range(0, 9).ToDictionary(i => i * 7, i => (i % 3 == 0 ? null : "t" + i, -i, i % 4 == 0 ? "日本" : "ÿ")),
            PairMap = Enumerable.Range(0, 9).ToDictionary(i => "k" + i, i => (i * 10L, i % 2 == 0 ? "v" : null)),
            ByPair = Enumerable.Range(0, 9).ToDictionary(i => (i, i % 3 == 0 ? "日" : "p" + i), i => -(long)i),
            OptionalById = Enumerable.Range(0, 9).ToDictionary(i => i, i => i % 3 == 0 ? (int?)null : i),
        };

        public static RawRoot RawRoot() => new()
        {
            One = new RawS { A = 7, B = true, C = Color.Blue, D = -1 },
            Many = Enumerable.Range(0, 9).Select(i => new RawS { A = i, D = i * 1000L }).ToArray(),
            Pairs = Enumerable.Range(0, 40).Select(i => new Pair2 { A = (byte)i, B = -i }).ToList(),
            Blocks = new[] { new PlainBlock { A = 1, B = 2, C = 3, D = 4 }, default },
            Empties = new Empty[3], Tuples = Enumerable.Range(0, 70).Select(i => ((byte)i, i * 7)).ToArray(),
            Wide = Enumerable.Range(0, 17).Select(i => ((short)i, (long)i << 40)).ToList(),
            Guids = new[] { Guid.Empty, new Guid("0f8fad5b-d9cb-469f-a165-70867728950e") }, Decimals = new[] { 1.5m, -0.0001m },
            Maybe = new RawS { A = 3 }, ById = new() { [1] = new RawS { A = 1 }, [2] = default },
            Bcl = Bcl(1), Bcls = Enumerable.Range(0, 5).Select(Bcl).ToArray(), BclList = new() { Bcl(-2), default },
            MaybeBcl = Bcl(3),
            DtoTuples = Enumerable.Range(0, 6).Select(i => ((byte)i, DateTimeOffset.UnixEpoch.AddDays(i).ToOffset(TimeSpan.FromMinutes(-30 * i)))).ToArray(),
            PairArray = Enumerable.Range(0, 4).Select(i => new KeyValuePair<long, (int, long)>(-i, (i, (long)i << 33))).ToArray(),
            ByTuple = Enumerable.Range(0, 3).ToDictionary(i => (i, -(long)i), Bcl),
            Repeated = Repeated(1), Repeats = Enumerable.Range(0, 5).Select(Repeated).ToArray(),
            Threes = Enumerable.Range(0, 9).Select(i => Three(i, j => new Pair2 { A = (byte)j, B = -j })).ToList(),
            MaybeThree = Three(6, i => (long)i << 40),
            Members = RepeatedMembers(1), ManyMembers = Enumerable.Range(0, 4).Select(RepeatedMembers).ToArray(),
        };

        private static Three<T> Three<T>(int first, Func<int, T> element)
        {
            var value = new Three<T>();
            for (int i = 0; i < 3; i++) value[i] = element(first + i);
            return value;
        }

        /// <summary>A <see cref="RawRepeated"/> whose every element depends on <paramref name="i"/>.</summary>
        private static unsafe RawRepeated Repeated(int i)
        {
            var value = new RawRepeated
            {
                A = (byte)i, Pairs = Three(i, j => new Pair2 { A = (byte)j, B = -j }),
                Nested = Three(i, j => Three(j, k => (long)k << 33)),
            };
            for (int j = 0; j < 5; j++) value.Numbers[j] = (short)(i - j);
            return value;
        }

        /// <summary>A <see cref="RawRepeatedChecked"/> of <paramref name="i"/>, some of its nullables null.</summary>
        private static unsafe RawRepeatedChecked RepeatedChecked(int i)
        {
            var value = new RawRepeatedChecked
            {
                A = (byte)i, Maybe = Three<long?>(i, j => j % 2 == 0 ? -j : null),
                Dates = Three(i, j => DateTime.UnixEpoch.AddDays(j)), Decimals = Three(i, j => j / 7m),
            };
            for (int j = 0; j < 3; j++) value.Flags[j] = (i + j) % 2 == 0;
            return value;
        }

        private static unsafe RepeatedMembers RepeatedMembers(int i)
        {
            var value = new RepeatedMembers { Name = i % 3 == 2 ? null : "m" + i, Raw = Repeated(i), Last = ~i };
            for (int j = 0; j < 3; j++) value.Flags[j] = (i + j) % 2 == 0;
            for (int j = 0; j < 2; j++) value.Numbers[j] = (long)(i + j) << 35;
            return value;
        }

        /// <summary>A <see cref="RawBcl"/> whose every field depends on <paramref name="i"/>.</summary>
        public static RawBcl Bcl(int i) => new()
        {
            A = (byte)i, T = (i, -(long)i << 40), S = ((byte)(i + 1), (short)-i), P = new KeyValuePair<int, long>(-i, i),
            O = new DateTimeOffset(2020, 1, 1 + (i & 15), 0, 0, 0, TimeSpan.FromMinutes(i % 2 == 0 ? 330 : -840)),
            N = -i, U = (nuint)i, W = (Int128)i << 70, D = i / 7m, Dt = DateTime.UnixEpoch.AddHours(i), Ts = TimeSpan.FromTicks(-i),
            G = new Guid(i, (short)i, 3, 4, 5, 6, 7, 8, 9, 10, 11), Do = DateOnly.FromDayNumber(i & 0xFFFF),
            To = new TimeOnly(i & 0xFFFF),
            B = i % 2 == 0, H = (Half)i, TO = ((byte)i, DateTimeOffset.UnixEpoch.AddMinutes(i)),
            V64 = System.Runtime.Intrinsics.Vector64.Create(i), V128 = System.Runtime.Intrinsics.Vector128.Create(i, -i),
            V256 = System.Runtime.Intrinsics.Vector256.Create((long)i), V512 = System.Runtime.Intrinsics.Vector512.Create((byte)i),
        };

        /// <summary>A <see cref="RawFlags"/> of <paramref name="i"/>, its nullables null for odd ones.</summary>
        public static RawFlags Flags(int i) => new()
        {
            A = (byte)i, L = i % 2 == 0 ? -i : null, T = i % 2 == 0 ? (i, i) : null,
            O = i % 2 == 0 ? DateTimeOffset.UnixEpoch.AddDays(i).ToOffset(TimeSpan.FromHours(-i % 14)) : null, B = i % 3 == 0,
        };

        public static RawUntrusted RawUntrusted() => new()
        {
            One = Flags(2), Many = Enumerable.Range(0, 7).Select(Flags).ToArray(), List = new() { Flags(4), Flags(5) },
            ById = Enumerable.Range(0, 4).ToDictionary(i => i, Flags),
            Bcl = Bcl(9), Bcls = Enumerable.Range(0, 3).Select(Bcl).ToArray(),
            ByTuple = Enumerable.Range(0, 3).ToDictionary(i => (i, -(long)i), Bcl),
            Repeated = RepeatedChecked(2), Repeats = Enumerable.Range(0, 5).Select(RepeatedChecked).ToArray(), MaybeFlags = Three(3, Flags),
            Dates = Enumerable.Range(0, 9).ToDictionary(i => (long)i, i => new DateTime(2026, 11, 7).AddDays(i)),
        };

        public static Keyed Keyed() => new()
        {
            Name = "keyed", Id = 42, Tags = new() { ["a"] = 1, ["b"] = 2 },
            Parts = Enumerable.Range(0, 6).Select(i => new KeyedPart { At = i, Note = i % 2 == 0 ? "n" + i : null }).ToList(),
            Inline = new KeyedStruct { X = 1.25, Ys = new[] { 1, 2, 3 } },
        };

        private static PriorityQueue<int, int> Queue(int count)
        {
            var queue = new PriorityQueue<int, int>();
            for (int i = 0; i < count; i++)
                queue.Enqueue(i, (i * 37) % 11);
            return queue;
        }

        private static Guid? MaybeGuid(int i) =>
            i % 3 == 0 ? null : new Guid(i, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11);

        public static Colls Colls() => new()
        {
            LI = Enumerable.Range(0, 20).ToList(), LS = new() { "a", "bb", "ccc", null, "ünï", "日本" }, AI = Enumerable.Range(0, 40).ToArray(),
            AS = new[] { "x", "y" }, LBI = Enumerable.Range(0, 70).Select(i => ((byte)i, i * 3)).ToList(),
            ASI = Enumerable.Range(0, 40).Select(i => ((short)i, -i)).ToArray(),
            ADto = new[] { DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddDays(1) }, LRaw = new() { new RawS { A = 1, B = true }, new RawS { A = 2 } },
            AP = Enumerable.Range(0, 33).Select(i => new Pair2 { A = (byte)i, B = i }).ToArray(),
            HI = new() { 1, 2, 3, 100, -5 }, HS = new() { "a", "b", "c" }, HL = new() { 1L << 40, 5, 6 },
            DIS = new() { [1] = "one", [2] = "two", [3] = null }, DLI = new() { [10] = 1, [20] = 2 }, DSI = new() { ["k"] = 1, ["l"] = 2 },
            DII = new() { [1] = 1, [2] = 2, [3] = 3 }, SSI = new() { 1, 5, 9, 12 }, SSS = new() { "a", "m", "z" },
            SDI = new() { [1] = 2, [3] = 4, [5] = 6 }, SDS = new() { ["a"] = "b", ["c"] = "d" },
            SLI = new() { [1] = "a", [2] = "b", [9] = "c" }, SLS = new() { ["x"] = 1, ["y"] = 2 },
            SLII = new() { [3] = -1, [7] = 2 }, PQ = Queue(5), ANB = new bool?[] { true, null, false }, LNB = new() { null, true },
            LLI = new(new[] { 1, 2, 3, 4 }), LLS = new(new[] { "p", "q" }), QI = new(new[] { 5, 6 }), StS = new(new[] { "s", "t" }),
            QS = new(new[] { "u" }), CD = new(new Dictionary<int, int> { [1] = 1, [2] = 2 }), CQ = new(new[] { 1, 2 }), CS = new(new[] { 3, 4 }),
            M2 = new int[2, 3] { { 1, 2, 3 }, { 4, 5, 6 } }, M3 = new string[1, 2, 2] { { { "a", "b" }, { "c", null } } },
            AGuids = Enumerable.Range(0, 4).Select(MaybeGuid).ToArray(),
            RawGuids = Enumerable.Range(0, 4).Select(i => (NinoNullable<Guid>)MaybeGuid(i)).ToArray(),
            LNI = new() { 1, null, 3 }, ANI = new int?[] { null, 2 }, AB = new[] { true, false }, LB = new() { true },
            AC = new[] { Color.Red, Color.Blue }, LLInt = new() { new() { 1 }, new() { 2, 3 } }, DNested = new() { [1] = new() { "a" } },
            Look = new[] { 1, 1, 2 }.ToLookup(i => i, i => i.ToString()), IL = new List<int> { 9, 8 }, IE = new[] { "e1", "e2" },
            IRD = new Dictionary<int, int> { [5] = 6 }, Mem = new[] { 1, 2, 3 }, Seg = new ArraySegment<int>(new[] { 4, 5 }),
        };

        public static Colls CollsLarge() => new()
        {
            LI = Enumerable.Range(0, 300).ToList(), HI = Enumerable.Range(0, 200).ToHashSet(),
            DII = Enumerable.Range(0, 150).ToDictionary(i => i, i => -i), SSI = new(Enumerable.Range(0, 120).Select(i => i * 3)),
            SDI = new(Enumerable.Range(0, 90).ToDictionary(i => i, i => i)), LLI = new(Enumerable.Range(0, 64)),
            SLS = new(Enumerable.Range(0, 40).ToDictionary(i => "k" + i, i => i)), HS = Enumerable.Range(0, 50).Select(i => "s" + i).ToHashSet(),
            // Past the fast paths' thresholds: SortedList pair split (32), heap adoption (16), bool slot kernels (32).
            SLII = new(Enumerable.Range(0, 70).ToDictionary(i => i * 5 - 90, i => -i)), PQ = Queue(40),
            ANB = Enumerable.Range(0, 70).Select(i => i % 3 == 0 ? (bool?)null : i % 2 == 0).ToArray(),
            LNB = Enumerable.Range(0, 40).Select(i => i % 5 == 0 ? (bool?)null : i % 3 == 0).ToList(),
            AGuids = Enumerable.Range(0, 65).Select(MaybeGuid).ToArray(),
            RawGuids = Enumerable.Range(0, 129).Select(i => (NinoNullable<Guid>)MaybeGuid(i)).ToArray(),
            AB = Enumerable.Range(0, 129).Select(i => i % 3 == 0).ToArray(),
            LB = Enumerable.Range(0, 65).Select(i => i % 2 == 0).ToList(),
            ADto = Enumerable.Range(0, 65).Select(i => DateTimeOffset.UnixEpoch.AddMinutes(i)).ToArray(),
            LDto = Enumerable.Range(0, 33)
                .Select(i => DateTimeOffset.UnixEpoch.ToOffset(TimeSpan.FromMinutes(i - 16))).ToList(),
        };

        public static Imm Imm() => new()
        {
            IA = ImmutableArray.Create(1, 2, 3), IL = ImmutableList.Create("a", "b"), IHI = ImmutableHashSet.Create(1, 2, 3, 4, 5),
            IHS = ImmutableHashSet.Create("x", "y"),
            IDI = ImmutableDictionary.CreateRange(Enumerable.Range(0, 10).Select(i => new KeyValuePair<int, string>(i, "v" + i))),
            IDS = ImmutableDictionary.CreateRange(new[] { new KeyValuePair<string, int>("a", 1), new KeyValuePair<string, int>("b", 2) }),
            ISS = ImmutableSortedSet.Create(1, 4, 9),
            ISD = ImmutableSortedDictionary.CreateRange(new[] { new KeyValuePair<string, int>("a", 1), new KeyValuePair<string, int>("z", 2) }),
            IQ = ImmutableQueue.Create(1, 2), IS = ImmutableStack.Create("s1", "s2"), IAS = ImmutableArray.Create("q", "r"),
            ISSS = ImmutableSortedSet.Create("m", "n", "o"),
            IDShape = ImmutableDictionary.CreateRange(new[] { new KeyValuePair<long, Shape>(1, new Circle { Id = 1 }), new KeyValuePair<long, Shape>(2, null) }),
        };

        public static Imm ImmLarge() => new()
        {
            IHI = ImmutableHashSet.CreateRange(Enumerable.Range(0, 300)),
            IDI = ImmutableDictionary.CreateRange(Enumerable.Range(0, 200).Select(i => new KeyValuePair<int, string>(i * 31, null))),
            ISS = ImmutableSortedSet.CreateRange(Enumerable.Range(0, 150)), IL = ImmutableList.CreateRange(Enumerable.Range(0, 80).Select(i => "" + i)),
        };

        public static FlatRoot Flat() => new()
        {
            Opens = Enumerable.Range(0, 24).Select(i => i % 7 == 3 ? null : i % 5 == 2
                ? new FlatOpenSub { W = i * 1000L, X = -i, S = "sub" + i, Y = (short)i }
                : new FlatOpen { W = i * 1000L, X = i, S = i % 4 == 0 ? null : i % 6 == 1 ? "日本" + i : "open " + i }).ToArray(),
            Sealeds = Enumerable.Range(0, 20).Select(i => i == 9 ? null : new FlatSealed
            {
                Id = i, Name = i % 3 == 0 ? null : "name " + i, Tag = i % 4 == 1 ? "ü😀" : "tag", Flag = i % 2 == 0,
                At = new DateTime(2024, 1, 2, 3, 4, 5, (DateTimeKind)(i % 3)).AddDays(i), Text = new string('t', i * 3),
                Price = i * 1.25m,
            }).ToList(),
            One = new FlatSealed { Id = 7, Name = "one", Tag = "", At = DateTime.MaxValue, Text = "x", Price = decimal.MaxValue },
            Set = new HashSet<FlatOpen>(Enumerable.Range(0, 18).Select(i => new FlatOpen { W = i, S = "s" + i })),
            Props = Enumerable.Range(0, 20).Select(i => i == 5 ? null : new FlatProps
            {
                Id = i, N = i % 3 == 0 ? null : i, S = i % 4 == 0 ? null : "prop " + i, B = i % 2 == 0, L = i % 5 == 0 ? null : -i,
            }).ToArray(),
            Bares = Enumerable.Range(0, 18).Select(i => new FlatBareFuzz { A = i, B = i % 2 == 0 ? null : (short)i, C = (byte)i }).ToList(),
            Structs = Enumerable.Range(0, 17).Select(i => new FlatStructFuzz { K = "k" + i, V = i, D = i % 3 == 0 ? null : i, B = i % 2 == 1 }).ToArray(),
            Generics = Enumerable.Range(0, 16).Select(i => new FlatGeneric<int> { Id = i, S = "g" + i, L = i }).ToList(),
            Keyeds = Enumerable.Range(0, 18).Select(i => i == 4 ? null : new FlatKeyedFuzz { Id = i, S = i % 3 == 0 ? null : "k" + i, L = i % 2 == 0 ? null : i, B = i % 2 == 1 }).ToList(),
            Tolerants = Enumerable.Range(0, 17).Select(i => i == 8 ? null : new FlatTolerantFuzz { Id = i, S = "t" + i, D = i % 4 == 0 ? null : i * 0.5 }).ToArray(),
            TolerantStructs = Enumerable.Range(0, 16).Select(i => new FlatTolerantStruct { K = i % 5 == 0 ? null : "v" + i, V = i }).ToArray(),
            Nests = Enumerable.Range(0, 18).Select(i => new FlatNest
            {
                Id = i,
                Open = i % 6 == 2 ? null : i % 5 == 1 ? new FlatOpenSub { W = i, S = "sub", Y = 1 } : new FlatOpen { W = i, X = -i, S = "o" + i },
                Sealed = i % 4 == 3 ? null : new FlatSealed { Id = i, Name = "n", Tag = "t", Text = "x", Price = i },
                Struct = new FlatStructFuzz { K = "s" + i, V = i, D = i, B = true },
                Keyed = i % 7 == 0 ? null : new FlatKeyedFuzz { Id = i, S = "nk", L = i },
                Tolerant = new FlatTolerantStruct { K = "nt", V = i },
            }).ToArray(),
            Blocks = Enumerable.Range(0, 20).Select(i => i == 6 ? null : new FlatBlockFuzz
            {
                W = i * 77L, X = -i, B = i % 2 == 0, C = i % 3 == 0, D = new DateTime(2024, 5, 6, 0, 0, 0, (DateTimeKind)(i % 3)).AddHours(i),
                N = i % 4 == 0 ? default : new Nino.Core.NinoNullable<int>(i), S = i % 5 == 0 ? null : "b" + i,
                L = i % 3 == 1 ? default : new Nino.Core.NinoNullable<long>(-i), G = new Guid(i, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10),
                P = new FlatPaddedFuzz { A = (byte)i, B = i * 3 },
            }).ToList(),
            Users = Enumerable.Range(0, 20).Select(i => i == 4 ? null : new FlatUserFuzz
            {
                Id = i % 3 == 0 ? null : i, R = i % 5 == 1 ? null : new FlatRawFuzz { W = i * 99L, X = -i, Y = (short)i },
                S = i % 4 == 2 ? null : "u" + i, W = i, Q = i % 2 == 0 ? null : new FlatRawFuzz { W = -i },
            }).ToList(),
            Wraps = Enumerable.Range(0, 20).Select(i => new FlatWrapFuzz
            {
                N = (short)i, R = i % 6 == 2 ? null : new FlatRawFuzz { W = i * 99L, X = i, Y = (short)-i }, X = -i,
            }).ToArray(),
        };

        public static CursorRoot Cursor() => new()
        {
            Raws = Enumerable.Range(0, 20).Select(i => i % 6 == 4 ? null
                : new CursorRaw { W = i * 99L, G = new Guid(i, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10), X = -i, B = (byte)i }).ToArray(),
            Items = Enumerable.Range(0, 18).Select(i => i == 7 ? null
                : new CursorItems { A = i, B = i * 0.5f, Items = i % 5 == 3 ? null : Enumerable.Range(i, i % 4).ToList() }).ToList(),
            Nullables = Enumerable.Range(0, 17).Select(i => i == 2 ? null : new CursorNullables
            {
                N = i % 3 == 0 ? default : new NinoNullable<int>(i), L = i % 4 == 1 ? default : new NinoNullable<long>(-i),
                Items = i % 5 == 0 ? null : Enumerable.Range(0, i % 3).ToArray(),
            }).ToArray(),
            Maps = Enumerable.Range(0, 6).Select(i => i == 3 ? null : new CursorMaps
            {
                Id = i, Raw = Enumerable.Range(0, i * 3).ToDictionary(k => k * 7, k => -k),
                Names = i == 1 ? null : Enumerable.Range(0, i + 1).ToDictionary(k => k, k => k % 4 == 1 ? null : "n" + k),
                Dates = Enumerable.Range(0, i * 2).ToDictionary(k => k * 9L, k => new DateTime(2024, 1, 1 + k, 0, 0, 0, DateTimeKind.Utc)),
                Own = i == 2 ? null : new CursorNames { { i, "日本" }, { i + 1, "o" + i } }, After = (short)(i + 100),
            }).ToList(),
            Optional = Enumerable.Range(0, 12).ToDictionary(k => k * 5, k => k % 3 == 0 ? (int?)null : k),
            Counts = Enumerable.Range(0, 11).ToDictionary(k => "c" + k, k => k),
            Texts = Enumerable.Range(0, 10).ToDictionary(k => "k" + k, k => k % 2 == 0 ? "日本" : "t" + k),
            Optionals = Enumerable.Range(0, 40).Select(i => i == 9 ? default : new NinoNullable<int>(i * 31)).ToHashSet(),
            Nulls = Enumerable.Range(0, 33).Select(i => i == 5 ? (int?)null : i * 17).ToHashSet(),
            Guids = Enumerable.Range(0, 21).Select(i => new Guid(i * 257, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10)).ToHashSet(),
        };

        public static Runs Runs()
        {
            return new Runs
            {
                Shapes = Enumerable.Range(0, 60).Select(i => Shape(i < 20 ? 0 : i % 9, i)).ToArray(),
                Ints = Boxes(48, i => i).Append(new RunInt { Value = 1, Extra = -1 }).ToArray(),
                Tuples = Boxes(40, i => (i, -1000L * i)).Append(new RunPair { Value = (1, 2), Name = "pair", Extra = 3 }).ToList(),
                Texts = Boxes(40, i => (i, i % 5 == 0 ? null : i % 7 == 3 ? "日本" + i : "text " + i)),
                Sealeds = Boxes(40, i => (i % 6 == 5 ? null : new RunItem { X = i, Y = -i }, i)),
                Opens = Boxes(40, i => (i % 6 == 5 ? null : i % 4 == 3 ? new RunOpenItemSub { X = i, S = "sub" } : new RunOpenItem { X = i, Y = -i }, i)).ToList(),
                Dates = Boxes(36, i => new DateTime(2024, 1, 2, 3, 4, 5, (DateTimeKind)(i % 3)).AddDays(i)),
                ShapesFirst = Enumerable.Range(0, 30).Select(i => (Shape(i % 9, i), -i)).ToArray(),
                ShapesNamed = Enumerable.Range(0, 20).Select(i => (Shape(i % 9, i), i % 4 == 1 ? null : "n" + i)).ToList(),
                BoxesFirst = Boxes(30, i => i).Select((box, i) => new KeyValuePair<RunBox<int>, int>(box, i * 31)).ToArray(),
                SealedLast = Enumerable.Range(0, 20).Select(i => (i, Sealed(i))).ToArray(),
                SealedFirst = Enumerable.Range(0, 20).Select(i => (Sealed(i), i % 4 == 2 ? null : "s" + i)).ToList(),
                OpensFirst = Enumerable.Range(0, 20).Select(i => (i % 5 == 1 ? null : new RunOpenAlone { X = i, S = "o" + i }, i)).ToArray(),
            };

            static CopyShape Shape(int kind, int i) => kind switch
            {
                0 => new CopyShapeA { X = i, Y = -i }, 1 => new CopyShapeB { X = i, Y = 8, Z = 32 },
                2 => new CopyShapeC { Y = i }, 3 => new CopyShapeD { Y = i }, 4 => new CopyShapeE { Y = i },
                5 => new CopyShapeF { Y = i }, 6 => new CopyShapeG { Y = i }, 7 => new CopyShapeH { Y = i },
                _ => i % 2 == 0 ? null : new CopyShapeText { Text = "shape " + i },
            };

            static FlatSealed Sealed(int i) => i % 5 == 3 ? null : new FlatSealed
            {
                Id = i, Name = "f" + i, Tag = i % 2 == 0 ? null : "日", At = new DateTime(2024, 1, 2).AddDays(i),
                Flag = i % 2 == 0, Text = "", Price = i,
            };

            // A run of one type, then every type in turn, with a null among them.
            static RunBox<T>[] Boxes<T>(int count, Func<int, T> value) => Enumerable.Range(0, count)
                .Select(i => Box(i < count / 3 ? 0 : i % 12, i, value)).ToArray();

            static RunBox<T> Box<T>(int kind, int i, Func<int, T> value) => kind switch
            {
                0 => new RunA<T> { Value = value(i) }, 1 => new RunB<T> { Value = value(i) },
                2 => new RunC<T> { Value = value(i) }, 3 => new RunD<T> { Value = value(i) },
                4 => new RunE<T> { Value = value(i) }, 5 => new RunF<T> { Value = value(i) },
                6 => new RunG<T> { Value = value(i) }, 7 => new RunH<T> { Value = value(i) },
                8 => new RunText<T> { Value = value(i), Text = "t" + i, Flag = i % 2 == 0 },
                9 => new RunOpen<T> { Value = value(i), X = i, Inner = new[] { Box(i % 3, i, value), Box(8, i, value), null } },
                10 => new RunOpenSub<T> { Value = value(i), X = -i, Items = new() { value(i), value(i + 1) } },
                _ => null,
            };
        }

        public static Holder Holder()
        {
            var t = new TNode { V = 1 };
            var leaf = new TLeaf { V = 2, S = "leaf", Next = t };
            t.Next = leaf; t.Other = t; t.Any = leaf;
            var o = new TOther { S = "o", Back = t };
            return new Holder
            {
                O = new Dog { Name = "rex", Friend = new Cat { Lives = 9 } }, T = t, TO = o,
                S = new Square { Id = 3, S = 2f, Inner = new Circle { Id = 4, R = 1 }, More = new() { new Circle() } },
                A = new Cat { Lives = 3 }, Objs = new() { leaf, o, new Circle { Id = 9 }, null, t, new RawS { A = 1 }, new Pair2 { B = 2 } },
                Tagged = Bird(7), F = Flag(1), Flags = new[] { Flag(2), Flag(3), default },
                Birds = new() { Bird(8), Bird(9), null },
                FixedCases = new CopyShape[]
                {
                    new CopyShapeA { X = 17, Y = -4 }, new CopyShapeB { X = 4, Y = 8, Z = 32 },
                    new CopyShapeC { Y = 1 }, new CopyShapeD { Y = 2 }, new CopyShapeE { Y = 3 },
                    new CopyShapeF { Y = 5 }, new CopyShapeG { Y = 8 }, new CopyShapeH { Y = 13 },
                    null, new CopyShapeText { Text = "fallback" },
                },
                NarrowCases = new CopyMiddleShape[]
                {
                    new CopyShapeA { Y = 10 }, new CopyShapeB { Z = 20 }, new CopyShapeC { Y = 30 },
                    new CopyShapeD { Y = 40 }, new CopyShapeE { Y = 50 }
                },
            };
        }

        private static Bird Bird(int tag)
        {
            var bird = new Bird { Flag = Flag(tag) };
            ITagged tagged = bird;
            tagged.Tag = tag; tagged.Label = "b" + tag; tagged.Items = new() { tag, -tag };
            return bird;
        }

        private static Flag Flag(int id)
        {
            var flag = new Flag { Id = (byte)id };
            ref Flag at = ref flag;
            Set(ref at, id % 2 == 1, new DateTime(2026, 11, 7).AddDays(id));
            return flag;

            static void Set<T>(ref T value, bool on, DateTime when) where T : IFlag
            {
                value.On = on;
                value.At = when;
            }
        }

        public static Node Chain(int n) { Node h = null; for (int i = 0; i < n; i++) h = new Node { V = i, Next = h }; return h; }

        public static VNode VChain(int n)
        {
            VNode h = null;
            for (int i = 0; i < n; i++) h = new VNode { V = i, Next = h, S = i % 50 == 0 ? "s" + i : null };
            return h;
        }

        public static KNode KChain(int n)
        {
            KNode h = null;
            for (int i = 0; i < n; i++) h = new KNode { V = i, Next = h, L = i % 40 == 0 ? new() { i } : null };
            return h;
        }

        public static VBase VTree()
        {
            VBase h = new() { A = -1 };
            for (int i = 0; i < 200; i++)
                h = i % 3 == 0
                    ? new VDerived { A = i, Child = h, B = "b", Kids = i % 30 == 0 ? new() { new VBase { A = 5 } } : null }
                    : new VBase { A = i, Child = h };
            return h;
        }

        public static Shape Shapes()
        {
            Shape s = new Circle { Id = 1, R = 2 };
            for (int i = 0; i < 160; i++) s = new Square { Id = i, Inner = s, More = i % 40 == 0 ? new() { new Circle { Id = 7 } } : null };
            return s;
        }

        public static TNode Tracked()
        {
            var nodes = Enumerable.Range(0, 200).Select(i => i % 4 == 0 ? new TLeaf { V = i, S = "l" } : new TNode { V = i }).ToArray();
            for (int i = 0; i < nodes.Length; i++)
            {
                nodes[i].Next = nodes[(i + 1) % nodes.Length];
                nodes[i].Other = nodes[(i * 7) % nodes.Length];
                if (i % 10 == 0) nodes[i].Any = new TOther { S = "x", Back = nodes[i] };
            }
            return nodes[0];
        }

        /// <summary>
        /// A Stale value of <paramref name="n"/> elements of 8 bytes or so per array (8 n bools, n / 2 decimals). From
        /// 11,000 each array is on the large object heap, whose freed memory a new one takes as it is: with the round
        /// 101 fixes undone, every rejected read there left one stale. Smaller ones come from the gen0 allocator,
        /// which clears memory 8 KB ahead (lists of 8 KB were never found stale in 120 s; of 16 KB, once in 800
        /// rejected inputs).
        /// </summary>
        public static Stale Stale(int n) => new()
        {
            Pairs = Enumerable.Range(0, n).Select(i => (i, i % 3 == 0)).ToArray(),
            PairList = Enumerable.Range(0, n).Select(i => (-i, i % 2 == 0)).ToList(),
            PairMemory = Enumerable.Range(0, n).Select(i => (i * 7, i % 5 == 0)).ToArray(),
            Nullables = Enumerable.Range(0, n).Select(i => i % 4 == 0 ? (int?)null : i).ToArray(),
            NullableList = Enumerable.Range(0, n).Select(i => i % 3 == 0 ? (int?)null : -i).ToList(),
            Bools = Enumerable.Range(0, 8 * n).Select(i => i % 3 == 0).ToArray(),
            BoolList = Enumerable.Range(0, 8 * n).Select(i => i % 2 == 0).ToList(),
            Raws = Enumerable.Range(0, n / 2).Select(i => new RawS { A = i, B = i % 2 == 0, C = Color.Blue, D = -i }).ToArray(),
            Times = Enumerable.Range(0, n).Select(i => DateTime.UnixEpoch.AddSeconds(i)).ToList(),
            Decimals = Enumerable.Range(0, n / 2).Select(i => i / 100m).ToArray(),
            Map = Enumerable.Range(0, n / 4).ToDictionary(i => i, i => i % 2 == 0),
            Set = Enumerable.Range(0, n / 4).Select(i => (i, i % 3 == 0)).ToHashSet(),
            Bcls = Enumerable.Range(0, n / 16).Select(Bcl).ToArray(),
        };

        /// <summary>
        /// The value Stale data is read into: an array of one element each (a new array is needed), lists null (a new
        /// list), a small dictionary and set.
        /// </summary>
        public static Stale StaleExisting() => new()
        {
            Pairs = new[] { (1, true) }, PairMemory = new[] { (2, false) }, Nullables = new int?[] { 3 }, Bools = new[] { true },
            Raws = new[] { new RawS { A = 4, B = true } }, Decimals = new[] { 5m },
            Map = new() { [6] = true }, Set = new() { (7, true) }, Bcls = new[] { Bcl(8) },
        };

        public static Nest Nest()
        {
            var s = new SNode { V = 0 };
            for (int i = 1; i < 20; i++) s = new SNode { V = i, Kids = new() { s, new SNode { V = -i } } };
            var r = new Rec { V = 0 };
            for (int i = 1; i < 30; i++) r = new Rec { V = i, Kids = new() { r } };
            var sr = new SRec { V = 0 };
            for (int i = 1; i < 25; i++) sr = new SRec { V = i, Kids = new[] { sr } };
            var d = new DictRec();
            for (int i = 1; i < 20; i++) d = new DictRec { D = new() { [i] = d, [-i] = null } };
            var v = new VRecList();
            for (int i = 1; i < 20; i++) v = new VRecList { K = new() { v, null } };
            return new Nest
            {
                S = s, R = r, SR = sr, D = d, V = v, L3 = new() { new() { new() { 1, 2 }, null }, new() },
                DD = new() { ["a"] = new() { [1] = new() { "x", null } } }, Empties = new[] { new List<Empty> { default, default }, null },
            };
        }
    }
}
