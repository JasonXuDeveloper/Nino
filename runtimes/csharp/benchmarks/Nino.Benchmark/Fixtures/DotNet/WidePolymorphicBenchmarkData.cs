#if !NINO_BENCH_V3
using LuminPack.Attribute;
using Nino.Core;
using MemoryPack;

#nullable disable

namespace Nino.Benchmark
{
    [NinoType, LuminPackable, MemoryPackable]
    [LuminPackUnion(0, typeof(WideCase00)), MemoryPackUnion(0, typeof(WideCase00))]
    [LuminPackUnion(1, typeof(WideCase01)), MemoryPackUnion(1, typeof(WideCase01))]
    [LuminPackUnion(2, typeof(WideCase02)), MemoryPackUnion(2, typeof(WideCase02))]
    [LuminPackUnion(3, typeof(WideCase03)), MemoryPackUnion(3, typeof(WideCase03))]
    [LuminPackUnion(4, typeof(WideCase04)), MemoryPackUnion(4, typeof(WideCase04))]
    [LuminPackUnion(5, typeof(WideCase05)), MemoryPackUnion(5, typeof(WideCase05))]
    [LuminPackUnion(6, typeof(WideCase06)), MemoryPackUnion(6, typeof(WideCase06))]
    [LuminPackUnion(7, typeof(WideCase07)), MemoryPackUnion(7, typeof(WideCase07))]
    [LuminPackUnion(8, typeof(WideCase08)), MemoryPackUnion(8, typeof(WideCase08))]
    [LuminPackUnion(9, typeof(WideCase09)), MemoryPackUnion(9, typeof(WideCase09))]
    [LuminPackUnion(10, typeof(WideCase10)), MemoryPackUnion(10, typeof(WideCase10))]
    [LuminPackUnion(11, typeof(WideCase11)), MemoryPackUnion(11, typeof(WideCase11))]
    [LuminPackUnion(12, typeof(WideCase12)), MemoryPackUnion(12, typeof(WideCase12))]
    [LuminPackUnion(13, typeof(WideCase13)), MemoryPackUnion(13, typeof(WideCase13))]
    [LuminPackUnion(14, typeof(WideCase14)), MemoryPackUnion(14, typeof(WideCase14))]
    [LuminPackUnion(15, typeof(WideCase15)), MemoryPackUnion(15, typeof(WideCase15))]
    [LuminPackUnion(16, typeof(WideCase16)), MemoryPackUnion(16, typeof(WideCase16))]
    [LuminPackUnion(17, typeof(WideCase17)), MemoryPackUnion(17, typeof(WideCase17))]
    [LuminPackUnion(18, typeof(WideCase18)), MemoryPackUnion(18, typeof(WideCase18))]
    [LuminPackUnion(19, typeof(WideCase19)), MemoryPackUnion(19, typeof(WideCase19))]
    [LuminPackUnion(20, typeof(WideCase20)), MemoryPackUnion(20, typeof(WideCase20))]
    [LuminPackUnion(21, typeof(WideCase21)), MemoryPackUnion(21, typeof(WideCase21))]
    [LuminPackUnion(22, typeof(WideCase22)), MemoryPackUnion(22, typeof(WideCase22))]
    [LuminPackUnion(23, typeof(WideCase23)), MemoryPackUnion(23, typeof(WideCase23))]
    [LuminPackUnion(24, typeof(WideCase24)), MemoryPackUnion(24, typeof(WideCase24))]
    [LuminPackUnion(25, typeof(WideCase25)), MemoryPackUnion(25, typeof(WideCase25))]
    [LuminPackUnion(26, typeof(WideCase26)), MemoryPackUnion(26, typeof(WideCase26))]
    [LuminPackUnion(27, typeof(WideCase27)), MemoryPackUnion(27, typeof(WideCase27))]
    [LuminPackUnion(28, typeof(WideCase28)), MemoryPackUnion(28, typeof(WideCase28))]
    [LuminPackUnion(29, typeof(WideCase29)), MemoryPackUnion(29, typeof(WideCase29))]
    [LuminPackUnion(30, typeof(WideCase30)), MemoryPackUnion(30, typeof(WideCase30))]
    [LuminPackUnion(31, typeof(WideCase31)), MemoryPackUnion(31, typeof(WideCase31))]
    [LuminPackUnion(32, typeof(WideCase32)), MemoryPackUnion(32, typeof(WideCase32))]
    [LuminPackUnion(33, typeof(WideCase33)), MemoryPackUnion(33, typeof(WideCase33))]
    [LuminPackUnion(34, typeof(WideCase34)), MemoryPackUnion(34, typeof(WideCase34))]
    [LuminPackUnion(35, typeof(WideCase35)), MemoryPackUnion(35, typeof(WideCase35))]
    [LuminPackUnion(36, typeof(WideCase36)), MemoryPackUnion(36, typeof(WideCase36))]
    [LuminPackUnion(37, typeof(WideCase37)), MemoryPackUnion(37, typeof(WideCase37))]
    [LuminPackUnion(38, typeof(WideCase38)), MemoryPackUnion(38, typeof(WideCase38))]
    [LuminPackUnion(39, typeof(WideCase39)), MemoryPackUnion(39, typeof(WideCase39))]
    [LuminPackUnion(40, typeof(WideCase40)), MemoryPackUnion(40, typeof(WideCase40))]
    [LuminPackUnion(41, typeof(WideCase41)), MemoryPackUnion(41, typeof(WideCase41))]
    [LuminPackUnion(42, typeof(WideCase42)), MemoryPackUnion(42, typeof(WideCase42))]
    [LuminPackUnion(43, typeof(WideCase43)), MemoryPackUnion(43, typeof(WideCase43))]
    [LuminPackUnion(44, typeof(WideCase44)), MemoryPackUnion(44, typeof(WideCase44))]
    [LuminPackUnion(45, typeof(WideCase45)), MemoryPackUnion(45, typeof(WideCase45))]
    [LuminPackUnion(46, typeof(WideCase46)), MemoryPackUnion(46, typeof(WideCase46))]
    [LuminPackUnion(47, typeof(WideCase47)), MemoryPackUnion(47, typeof(WideCase47))]
    [LuminPackUnion(48, typeof(WideCase48)), MemoryPackUnion(48, typeof(WideCase48))]
    [LuminPackUnion(49, typeof(WideCase49)), MemoryPackUnion(49, typeof(WideCase49))]
    [LuminPackUnion(50, typeof(WideCase50)), MemoryPackUnion(50, typeof(WideCase50))]
    [LuminPackUnion(51, typeof(WideCase51)), MemoryPackUnion(51, typeof(WideCase51))]
    [LuminPackUnion(52, typeof(WideCase52)), MemoryPackUnion(52, typeof(WideCase52))]
    [LuminPackUnion(53, typeof(WideCase53)), MemoryPackUnion(53, typeof(WideCase53))]
    [LuminPackUnion(54, typeof(WideCase54)), MemoryPackUnion(54, typeof(WideCase54))]
    [LuminPackUnion(55, typeof(WideCase55)), MemoryPackUnion(55, typeof(WideCase55))]
    [LuminPackUnion(56, typeof(WideCase56)), MemoryPackUnion(56, typeof(WideCase56))]
    [LuminPackUnion(57, typeof(WideCase57)), MemoryPackUnion(57, typeof(WideCase57))]
    [LuminPackUnion(58, typeof(WideCase58)), MemoryPackUnion(58, typeof(WideCase58))]
    [LuminPackUnion(59, typeof(WideCase59)), MemoryPackUnion(59, typeof(WideCase59))]
    [LuminPackUnion(60, typeof(WideCase60)), MemoryPackUnion(60, typeof(WideCase60))]
    [LuminPackUnion(61, typeof(WideCase61)), MemoryPackUnion(61, typeof(WideCase61))]
    [LuminPackUnion(62, typeof(WideCase62)), MemoryPackUnion(62, typeof(WideCase62))]
    [LuminPackUnion(63, typeof(WideCase63)), MemoryPackUnion(63, typeof(WideCase63))]
    [LuminPackUnion(64, typeof(WideCase64)), MemoryPackUnion(64, typeof(WideCase64))]
    public abstract partial class WidePolymorphicBase
    {
        public int Value;

        internal static WidePolymorphicBase Create(int i) => (i % 65) switch
        {
            0 => new WideCase00 { Value = i },
            1 => new WideCase01 { Value = i },
            2 => new WideCase02 { Value = i },
            3 => new WideCase03 { Value = i },
            4 => new WideCase04 { Value = i },
            5 => new WideCase05 { Value = i },
            6 => new WideCase06 { Value = i },
            7 => new WideCase07 { Value = i },
            8 => new WideCase08 { Value = i },
            9 => new WideCase09 { Value = i },
            10 => new WideCase10 { Value = i },
            11 => new WideCase11 { Value = i },
            12 => new WideCase12 { Value = i },
            13 => new WideCase13 { Value = i },
            14 => new WideCase14 { Value = i },
            15 => new WideCase15 { Value = i },
            16 => new WideCase16 { Value = i },
            17 => new WideCase17 { Value = i },
            18 => new WideCase18 { Value = i },
            19 => new WideCase19 { Value = i },
            20 => new WideCase20 { Value = i },
            21 => new WideCase21 { Value = i },
            22 => new WideCase22 { Value = i },
            23 => new WideCase23 { Value = i },
            24 => new WideCase24 { Value = i },
            25 => new WideCase25 { Value = i },
            26 => new WideCase26 { Value = i },
            27 => new WideCase27 { Value = i },
            28 => new WideCase28 { Value = i },
            29 => new WideCase29 { Value = i },
            30 => new WideCase30 { Value = i },
            31 => new WideCase31 { Value = i },
            32 => new WideCase32 { Value = i },
            33 => new WideCase33 { Value = i },
            34 => new WideCase34 { Value = i },
            35 => new WideCase35 { Value = i },
            36 => new WideCase36 { Value = i },
            37 => new WideCase37 { Value = i },
            38 => new WideCase38 { Value = i },
            39 => new WideCase39 { Value = i },
            40 => new WideCase40 { Value = i },
            41 => new WideCase41 { Value = i },
            42 => new WideCase42 { Value = i },
            43 => new WideCase43 { Value = i },
            44 => new WideCase44 { Value = i },
            45 => new WideCase45 { Value = i },
            46 => new WideCase46 { Value = i },
            47 => new WideCase47 { Value = i },
            48 => new WideCase48 { Value = i },
            49 => new WideCase49 { Value = i },
            50 => new WideCase50 { Value = i },
            51 => new WideCase51 { Value = i },
            52 => new WideCase52 { Value = i },
            53 => new WideCase53 { Value = i },
            54 => new WideCase54 { Value = i },
            55 => new WideCase55 { Value = i },
            56 => new WideCase56 { Value = i },
            57 => new WideCase57 { Value = i },
            58 => new WideCase58 { Value = i },
            59 => new WideCase59 { Value = i },
            60 => new WideCase60 { Value = i },
            61 => new WideCase61 { Value = i },
            62 => new WideCase62 { Value = i },
            63 => new WideCase63 { Value = i },
            _ => new WideCase64 { Value = i },
        };
    }

    [NinoType, LuminPackable, MemoryPackable] public sealed partial class WideCase00 : WidePolymorphicBase { }
    [NinoType, LuminPackable, MemoryPackable] public sealed partial class WideCase01 : WidePolymorphicBase { }
    [NinoType, LuminPackable, MemoryPackable] public sealed partial class WideCase02 : WidePolymorphicBase { }
    [NinoType, LuminPackable, MemoryPackable] public sealed partial class WideCase03 : WidePolymorphicBase { }
    [NinoType, LuminPackable, MemoryPackable] public sealed partial class WideCase04 : WidePolymorphicBase { }
    [NinoType, LuminPackable, MemoryPackable] public sealed partial class WideCase05 : WidePolymorphicBase { }
    [NinoType, LuminPackable, MemoryPackable] public sealed partial class WideCase06 : WidePolymorphicBase { }
    [NinoType, LuminPackable, MemoryPackable] public sealed partial class WideCase07 : WidePolymorphicBase { }
    [NinoType, LuminPackable, MemoryPackable] public sealed partial class WideCase08 : WidePolymorphicBase { }
    [NinoType, LuminPackable, MemoryPackable] public sealed partial class WideCase09 : WidePolymorphicBase { }
    [NinoType, LuminPackable, MemoryPackable] public sealed partial class WideCase10 : WidePolymorphicBase { }
    [NinoType, LuminPackable, MemoryPackable] public sealed partial class WideCase11 : WidePolymorphicBase { }
    [NinoType, LuminPackable, MemoryPackable] public sealed partial class WideCase12 : WidePolymorphicBase { }
    [NinoType, LuminPackable, MemoryPackable] public sealed partial class WideCase13 : WidePolymorphicBase { }
    [NinoType, LuminPackable, MemoryPackable] public sealed partial class WideCase14 : WidePolymorphicBase { }
    [NinoType, LuminPackable, MemoryPackable] public sealed partial class WideCase15 : WidePolymorphicBase { }
    [NinoType, LuminPackable, MemoryPackable] public sealed partial class WideCase16 : WidePolymorphicBase { }
    [NinoType, LuminPackable, MemoryPackable] public sealed partial class WideCase17 : WidePolymorphicBase { }
    [NinoType, LuminPackable, MemoryPackable] public sealed partial class WideCase18 : WidePolymorphicBase { }
    [NinoType, LuminPackable, MemoryPackable] public sealed partial class WideCase19 : WidePolymorphicBase { }
    [NinoType, LuminPackable, MemoryPackable] public sealed partial class WideCase20 : WidePolymorphicBase { }
    [NinoType, LuminPackable, MemoryPackable] public sealed partial class WideCase21 : WidePolymorphicBase { }
    [NinoType, LuminPackable, MemoryPackable] public sealed partial class WideCase22 : WidePolymorphicBase { }
    [NinoType, LuminPackable, MemoryPackable] public sealed partial class WideCase23 : WidePolymorphicBase { }
    [NinoType, LuminPackable, MemoryPackable] public sealed partial class WideCase24 : WidePolymorphicBase { }
    [NinoType, LuminPackable, MemoryPackable] public sealed partial class WideCase25 : WidePolymorphicBase { }
    [NinoType, LuminPackable, MemoryPackable] public sealed partial class WideCase26 : WidePolymorphicBase { }
    [NinoType, LuminPackable, MemoryPackable] public sealed partial class WideCase27 : WidePolymorphicBase { }
    [NinoType, LuminPackable, MemoryPackable] public sealed partial class WideCase28 : WidePolymorphicBase { }
    [NinoType, LuminPackable, MemoryPackable] public sealed partial class WideCase29 : WidePolymorphicBase { }
    [NinoType, LuminPackable, MemoryPackable] public sealed partial class WideCase30 : WidePolymorphicBase { }
    [NinoType, LuminPackable, MemoryPackable] public sealed partial class WideCase31 : WidePolymorphicBase { }
    [NinoType, LuminPackable, MemoryPackable] public sealed partial class WideCase32 : WidePolymorphicBase { }
    [NinoType, LuminPackable, MemoryPackable] public sealed partial class WideCase33 : WidePolymorphicBase { }
    [NinoType, LuminPackable, MemoryPackable] public sealed partial class WideCase34 : WidePolymorphicBase { }
    [NinoType, LuminPackable, MemoryPackable] public sealed partial class WideCase35 : WidePolymorphicBase { }
    [NinoType, LuminPackable, MemoryPackable] public sealed partial class WideCase36 : WidePolymorphicBase { }
    [NinoType, LuminPackable, MemoryPackable] public sealed partial class WideCase37 : WidePolymorphicBase { }
    [NinoType, LuminPackable, MemoryPackable] public sealed partial class WideCase38 : WidePolymorphicBase { }
    [NinoType, LuminPackable, MemoryPackable] public sealed partial class WideCase39 : WidePolymorphicBase { }
    [NinoType, LuminPackable, MemoryPackable] public sealed partial class WideCase40 : WidePolymorphicBase { }
    [NinoType, LuminPackable, MemoryPackable] public sealed partial class WideCase41 : WidePolymorphicBase { }
    [NinoType, LuminPackable, MemoryPackable] public sealed partial class WideCase42 : WidePolymorphicBase { }
    [NinoType, LuminPackable, MemoryPackable] public sealed partial class WideCase43 : WidePolymorphicBase { }
    [NinoType, LuminPackable, MemoryPackable] public sealed partial class WideCase44 : WidePolymorphicBase { }
    [NinoType, LuminPackable, MemoryPackable] public sealed partial class WideCase45 : WidePolymorphicBase { }
    [NinoType, LuminPackable, MemoryPackable] public sealed partial class WideCase46 : WidePolymorphicBase { }
    [NinoType, LuminPackable, MemoryPackable] public sealed partial class WideCase47 : WidePolymorphicBase { }
    [NinoType, LuminPackable, MemoryPackable] public sealed partial class WideCase48 : WidePolymorphicBase { }
    [NinoType, LuminPackable, MemoryPackable] public sealed partial class WideCase49 : WidePolymorphicBase { }
    [NinoType, LuminPackable, MemoryPackable] public sealed partial class WideCase50 : WidePolymorphicBase { }
    [NinoType, LuminPackable, MemoryPackable] public sealed partial class WideCase51 : WidePolymorphicBase { }
    [NinoType, LuminPackable, MemoryPackable] public sealed partial class WideCase52 : WidePolymorphicBase { }
    [NinoType, LuminPackable, MemoryPackable] public sealed partial class WideCase53 : WidePolymorphicBase { }
    [NinoType, LuminPackable, MemoryPackable] public sealed partial class WideCase54 : WidePolymorphicBase { }
    [NinoType, LuminPackable, MemoryPackable] public sealed partial class WideCase55 : WidePolymorphicBase { }
    [NinoType, LuminPackable, MemoryPackable] public sealed partial class WideCase56 : WidePolymorphicBase { }
    [NinoType, LuminPackable, MemoryPackable] public sealed partial class WideCase57 : WidePolymorphicBase { }
    [NinoType, LuminPackable, MemoryPackable] public sealed partial class WideCase58 : WidePolymorphicBase { }
    [NinoType, LuminPackable, MemoryPackable] public sealed partial class WideCase59 : WidePolymorphicBase { }
    [NinoType, LuminPackable, MemoryPackable] public sealed partial class WideCase60 : WidePolymorphicBase { }
    [NinoType, LuminPackable, MemoryPackable] public sealed partial class WideCase61 : WidePolymorphicBase { }
    [NinoType, LuminPackable, MemoryPackable] public sealed partial class WideCase62 : WidePolymorphicBase { }
    [NinoType, LuminPackable, MemoryPackable] public sealed partial class WideCase63 : WidePolymorphicBase { }
    [NinoType, LuminPackable, MemoryPackable] public sealed partial class WideCase64 : WidePolymorphicBase { }

    // A wide hierarchy whose case payloads vary in width and include managed values.
    [NinoType, LuminPackable, MemoryPackable]
    [LuminPackUnion(0, typeof(MixedWideCase00)), MemoryPackUnion(0, typeof(MixedWideCase00))]
    [LuminPackUnion(1, typeof(MixedWideCase01)), MemoryPackUnion(1, typeof(MixedWideCase01))]
    [LuminPackUnion(2, typeof(MixedWideCase02)), MemoryPackUnion(2, typeof(MixedWideCase02))]
    [LuminPackUnion(3, typeof(MixedWideCase03)), MemoryPackUnion(3, typeof(MixedWideCase03))]
    [LuminPackUnion(4, typeof(MixedWideCase04)), MemoryPackUnion(4, typeof(MixedWideCase04))]
    [LuminPackUnion(5, typeof(MixedWideCase05)), MemoryPackUnion(5, typeof(MixedWideCase05))]
    [LuminPackUnion(6, typeof(MixedWideCase06)), MemoryPackUnion(6, typeof(MixedWideCase06))]
    [LuminPackUnion(7, typeof(MixedWideCase07)), MemoryPackUnion(7, typeof(MixedWideCase07))]
    [LuminPackUnion(8, typeof(MixedWideCase08)), MemoryPackUnion(8, typeof(MixedWideCase08))]
    [LuminPackUnion(9, typeof(MixedWideCase09)), MemoryPackUnion(9, typeof(MixedWideCase09))]
    [LuminPackUnion(10, typeof(MixedWideCase10)), MemoryPackUnion(10, typeof(MixedWideCase10))]
    [LuminPackUnion(11, typeof(MixedWideCase11)), MemoryPackUnion(11, typeof(MixedWideCase11))]
    [LuminPackUnion(12, typeof(MixedWideCase12)), MemoryPackUnion(12, typeof(MixedWideCase12))]
    [LuminPackUnion(13, typeof(MixedWideCase13)), MemoryPackUnion(13, typeof(MixedWideCase13))]
    [LuminPackUnion(14, typeof(MixedWideCase14)), MemoryPackUnion(14, typeof(MixedWideCase14))]
    [LuminPackUnion(15, typeof(MixedWideCase15)), MemoryPackUnion(15, typeof(MixedWideCase15))]
    [LuminPackUnion(16, typeof(MixedWideCase16)), MemoryPackUnion(16, typeof(MixedWideCase16))]
    [LuminPackUnion(17, typeof(MixedWideCase17)), MemoryPackUnion(17, typeof(MixedWideCase17))]
    [LuminPackUnion(18, typeof(MixedWideCase18)), MemoryPackUnion(18, typeof(MixedWideCase18))]
    [LuminPackUnion(19, typeof(MixedWideCase19)), MemoryPackUnion(19, typeof(MixedWideCase19))]
    [LuminPackUnion(20, typeof(MixedWideCase20)), MemoryPackUnion(20, typeof(MixedWideCase20))]
    [LuminPackUnion(21, typeof(MixedWideCase21)), MemoryPackUnion(21, typeof(MixedWideCase21))]
    [LuminPackUnion(22, typeof(MixedWideCase22)), MemoryPackUnion(22, typeof(MixedWideCase22))]
    [LuminPackUnion(23, typeof(MixedWideCase23)), MemoryPackUnion(23, typeof(MixedWideCase23))]
    [LuminPackUnion(24, typeof(MixedWideCase24)), MemoryPackUnion(24, typeof(MixedWideCase24))]
    [LuminPackUnion(25, typeof(MixedWideCase25)), MemoryPackUnion(25, typeof(MixedWideCase25))]
    [LuminPackUnion(26, typeof(MixedWideCase26)), MemoryPackUnion(26, typeof(MixedWideCase26))]
    [LuminPackUnion(27, typeof(MixedWideCase27)), MemoryPackUnion(27, typeof(MixedWideCase27))]
    [LuminPackUnion(28, typeof(MixedWideCase28)), MemoryPackUnion(28, typeof(MixedWideCase28))]
    [LuminPackUnion(29, typeof(MixedWideCase29)), MemoryPackUnion(29, typeof(MixedWideCase29))]
    [LuminPackUnion(30, typeof(MixedWideCase30)), MemoryPackUnion(30, typeof(MixedWideCase30))]
    [LuminPackUnion(31, typeof(MixedWideCase31)), MemoryPackUnion(31, typeof(MixedWideCase31))]
    [LuminPackUnion(32, typeof(MixedWideCase32)), MemoryPackUnion(32, typeof(MixedWideCase32))]
    [LuminPackUnion(33, typeof(MixedWideCase33)), MemoryPackUnion(33, typeof(MixedWideCase33))]
    [LuminPackUnion(34, typeof(MixedWideCase34)), MemoryPackUnion(34, typeof(MixedWideCase34))]
    [LuminPackUnion(35, typeof(MixedWideCase35)), MemoryPackUnion(35, typeof(MixedWideCase35))]
    [LuminPackUnion(36, typeof(MixedWideCase36)), MemoryPackUnion(36, typeof(MixedWideCase36))]
    [LuminPackUnion(37, typeof(MixedWideCase37)), MemoryPackUnion(37, typeof(MixedWideCase37))]
    [LuminPackUnion(38, typeof(MixedWideCase38)), MemoryPackUnion(38, typeof(MixedWideCase38))]
    [LuminPackUnion(39, typeof(MixedWideCase39)), MemoryPackUnion(39, typeof(MixedWideCase39))]
    [LuminPackUnion(40, typeof(MixedWideCase40)), MemoryPackUnion(40, typeof(MixedWideCase40))]
    [LuminPackUnion(41, typeof(MixedWideCase41)), MemoryPackUnion(41, typeof(MixedWideCase41))]
    [LuminPackUnion(42, typeof(MixedWideCase42)), MemoryPackUnion(42, typeof(MixedWideCase42))]
    [LuminPackUnion(43, typeof(MixedWideCase43)), MemoryPackUnion(43, typeof(MixedWideCase43))]
    public abstract partial class MixedWidePolymorphicBase
    {
        public int Id;

        // Case families zero and two carry different widths of contiguous ints, including Id.
        internal static MixedWidePolymorphicBase CreateFixed(int i) =>
            Create(i / 12 * 44 + ((i % 12) / 2) * 8 + (i % 2) * 2);

        internal static MixedWidePolymorphicBase Create(int i) => (i % 44) switch
        {
            0 => new MixedWideCase00 { Id = i, Count = i + 2, Flags = i & 7 },
            1 => new MixedWideCase01 { Id = i, Name = "name-" + (i % 29), Count = i + 5 },
            2 => new MixedWideCase02 { Id = i, Count = i + 7, Flags = i & 7, Limit = i / 3 },
            3 => new MixedWideCase03 { Id = i, Samples = new[] { i, i + 1, -i } },
            4 => new MixedWideCase04 { Id = i, Score = i * .25, Name = "score-" + (i % 17) },
            5 => new MixedWideCase05 { Id = i, Name = "series-" + (i % 13), Samples = new[] { i, -i } },
            6 => new MixedWideCase06 { Id = i, Samples = new[] { i * 3, i - 1, i + 1 }, Score = i * .5 },
            7 => new MixedWideCase07 { Id = i, Flags = i & 15, Score = i * .75, Name = "item-" + (i % 19) },
            8 => new MixedWideCase08 { Id = i, Count = i + 2, Flags = i & 7 },
            9 => new MixedWideCase09 { Id = i, Name = "name-" + (i % 29), Count = i + 5 },
            10 => new MixedWideCase10 { Id = i, Count = i + 7, Flags = i & 7, Limit = i / 3 },
            11 => new MixedWideCase11 { Id = i, Samples = new[] { i, i + 1, -i } },
            12 => new MixedWideCase12 { Id = i, Score = i * .25, Name = "score-" + (i % 17) },
            13 => new MixedWideCase13 { Id = i, Name = "series-" + (i % 13), Samples = new[] { i, -i } },
            14 => new MixedWideCase14 { Id = i, Samples = new[] { i * 3, i - 1, i + 1 }, Score = i * .5 },
            15 => new MixedWideCase15 { Id = i, Flags = i & 15, Score = i * .75, Name = "item-" + (i % 19) },
            16 => new MixedWideCase16 { Id = i, Count = i + 2, Flags = i & 7 },
            17 => new MixedWideCase17 { Id = i, Name = "name-" + (i % 29), Count = i + 5 },
            18 => new MixedWideCase18 { Id = i, Count = i + 7, Flags = i & 7, Limit = i / 3 },
            19 => new MixedWideCase19 { Id = i, Samples = new[] { i, i + 1, -i } },
            20 => new MixedWideCase20 { Id = i, Score = i * .25, Name = "score-" + (i % 17) },
            21 => new MixedWideCase21 { Id = i, Name = "series-" + (i % 13), Samples = new[] { i, -i } },
            22 => new MixedWideCase22 { Id = i, Samples = new[] { i * 3, i - 1, i + 1 }, Score = i * .5 },
            23 => new MixedWideCase23 { Id = i, Flags = i & 15, Score = i * .75, Name = "item-" + (i % 19) },
            24 => new MixedWideCase24 { Id = i, Count = i + 2, Flags = i & 7 },
            25 => new MixedWideCase25 { Id = i, Name = "name-" + (i % 29), Count = i + 5 },
            26 => new MixedWideCase26 { Id = i, Count = i + 7, Flags = i & 7, Limit = i / 3 },
            27 => new MixedWideCase27 { Id = i, Samples = new[] { i, i + 1, -i } },
            28 => new MixedWideCase28 { Id = i, Score = i * .25, Name = "score-" + (i % 17) },
            29 => new MixedWideCase29 { Id = i, Name = "series-" + (i % 13), Samples = new[] { i, -i } },
            30 => new MixedWideCase30 { Id = i, Samples = new[] { i * 3, i - 1, i + 1 }, Score = i * .5 },
            31 => new MixedWideCase31 { Id = i, Flags = i & 15, Score = i * .75, Name = "item-" + (i % 19) },
            32 => new MixedWideCase32 { Id = i, Count = i + 2, Flags = i & 7 },
            33 => new MixedWideCase33 { Id = i, Name = "name-" + (i % 29), Count = i + 5 },
            34 => new MixedWideCase34 { Id = i, Count = i + 7, Flags = i & 7, Limit = i / 3 },
            35 => new MixedWideCase35 { Id = i, Samples = new[] { i, i + 1, -i } },
            36 => new MixedWideCase36 { Id = i, Score = i * .25, Name = "score-" + (i % 17) },
            37 => new MixedWideCase37 { Id = i, Name = "series-" + (i % 13), Samples = new[] { i, -i } },
            38 => new MixedWideCase38 { Id = i, Samples = new[] { i * 3, i - 1, i + 1 }, Score = i * .5 },
            39 => new MixedWideCase39 { Id = i, Flags = i & 15, Score = i * .75, Name = "item-" + (i % 19) },
            40 => new MixedWideCase40 { Id = i, Count = i + 2, Flags = i & 7 },
            41 => new MixedWideCase41 { Id = i, Name = "name-" + (i % 29), Count = i + 5 },
            42 => new MixedWideCase42 { Id = i, Count = i + 7, Flags = i & 7, Limit = i / 3 },
            _ => new MixedWideCase43 { Id = i, Samples = new[] { i, i + 1, -i } },
        };
    }

    [NinoType, LuminPackable, MemoryPackable]
    public sealed partial class MixedWideCase00 : MixedWidePolymorphicBase
    {
        public int Count;
        public int Flags;
    }

    [NinoType, LuminPackable, MemoryPackable]
    public sealed partial class MixedWideCase01 : MixedWidePolymorphicBase
    {
        public string Name;
        public int Count;
    }

    [NinoType, LuminPackable, MemoryPackable]
    public sealed partial class MixedWideCase02 : MixedWidePolymorphicBase
    {
        public int Count;
        public int Flags;
        public int Limit;
    }

    [NinoType, LuminPackable, MemoryPackable]
    public sealed partial class MixedWideCase03 : MixedWidePolymorphicBase
    {
        public int[] Samples;
    }

    [NinoType, LuminPackable, MemoryPackable]
    public sealed partial class MixedWideCase04 : MixedWidePolymorphicBase
    {
        public double Score;
        public string Name;
    }

    [NinoType, LuminPackable, MemoryPackable]
    public sealed partial class MixedWideCase05 : MixedWidePolymorphicBase
    {
        public string Name;
        public int[] Samples;
    }

    [NinoType, LuminPackable, MemoryPackable]
    public sealed partial class MixedWideCase06 : MixedWidePolymorphicBase
    {
        public int[] Samples;
        public double Score;
    }

    [NinoType, LuminPackable, MemoryPackable]
    public sealed partial class MixedWideCase07 : MixedWidePolymorphicBase
    {
        public int Flags;
        public double Score;
        public string Name;
    }

    [NinoType, LuminPackable, MemoryPackable]
    public sealed partial class MixedWideCase08 : MixedWidePolymorphicBase
    {
        public int Count;
        public int Flags;
    }

    [NinoType, LuminPackable, MemoryPackable]
    public sealed partial class MixedWideCase09 : MixedWidePolymorphicBase
    {
        public string Name;
        public int Count;
    }

    [NinoType, LuminPackable, MemoryPackable]
    public sealed partial class MixedWideCase10 : MixedWidePolymorphicBase
    {
        public int Count;
        public int Flags;
        public int Limit;
    }

    [NinoType, LuminPackable, MemoryPackable]
    public sealed partial class MixedWideCase11 : MixedWidePolymorphicBase
    {
        public int[] Samples;
    }

    [NinoType, LuminPackable, MemoryPackable]
    public sealed partial class MixedWideCase12 : MixedWidePolymorphicBase
    {
        public double Score;
        public string Name;
    }

    [NinoType, LuminPackable, MemoryPackable]
    public sealed partial class MixedWideCase13 : MixedWidePolymorphicBase
    {
        public string Name;
        public int[] Samples;
    }

    [NinoType, LuminPackable, MemoryPackable]
    public sealed partial class MixedWideCase14 : MixedWidePolymorphicBase
    {
        public int[] Samples;
        public double Score;
    }

    [NinoType, LuminPackable, MemoryPackable]
    public sealed partial class MixedWideCase15 : MixedWidePolymorphicBase
    {
        public int Flags;
        public double Score;
        public string Name;
    }

    [NinoType, LuminPackable, MemoryPackable]
    public sealed partial class MixedWideCase16 : MixedWidePolymorphicBase
    {
        public int Count;
        public int Flags;
    }

    [NinoType, LuminPackable, MemoryPackable]
    public sealed partial class MixedWideCase17 : MixedWidePolymorphicBase
    {
        public string Name;
        public int Count;
    }

    [NinoType, LuminPackable, MemoryPackable]
    public sealed partial class MixedWideCase18 : MixedWidePolymorphicBase
    {
        public int Count;
        public int Flags;
        public int Limit;
    }

    [NinoType, LuminPackable, MemoryPackable]
    public sealed partial class MixedWideCase19 : MixedWidePolymorphicBase
    {
        public int[] Samples;
    }

    [NinoType, LuminPackable, MemoryPackable]
    public sealed partial class MixedWideCase20 : MixedWidePolymorphicBase
    {
        public double Score;
        public string Name;
    }

    [NinoType, LuminPackable, MemoryPackable]
    public sealed partial class MixedWideCase21 : MixedWidePolymorphicBase
    {
        public string Name;
        public int[] Samples;
    }

    [NinoType, LuminPackable, MemoryPackable]
    public sealed partial class MixedWideCase22 : MixedWidePolymorphicBase
    {
        public int[] Samples;
        public double Score;
    }

    [NinoType, LuminPackable, MemoryPackable]
    public sealed partial class MixedWideCase23 : MixedWidePolymorphicBase
    {
        public int Flags;
        public double Score;
        public string Name;
    }

    [NinoType, LuminPackable, MemoryPackable]
    public sealed partial class MixedWideCase24 : MixedWidePolymorphicBase
    {
        public int Count;
        public int Flags;
    }

    [NinoType, LuminPackable, MemoryPackable]
    public sealed partial class MixedWideCase25 : MixedWidePolymorphicBase
    {
        public string Name;
        public int Count;
    }

    [NinoType, LuminPackable, MemoryPackable]
    public sealed partial class MixedWideCase26 : MixedWidePolymorphicBase
    {
        public int Count;
        public int Flags;
        public int Limit;
    }

    [NinoType, LuminPackable, MemoryPackable]
    public sealed partial class MixedWideCase27 : MixedWidePolymorphicBase
    {
        public int[] Samples;
    }

    [NinoType, LuminPackable, MemoryPackable]
    public sealed partial class MixedWideCase28 : MixedWidePolymorphicBase
    {
        public double Score;
        public string Name;
    }

    [NinoType, LuminPackable, MemoryPackable]
    public sealed partial class MixedWideCase29 : MixedWidePolymorphicBase
    {
        public string Name;
        public int[] Samples;
    }

    [NinoType, LuminPackable, MemoryPackable]
    public sealed partial class MixedWideCase30 : MixedWidePolymorphicBase
    {
        public int[] Samples;
        public double Score;
    }

    [NinoType, LuminPackable, MemoryPackable]
    public sealed partial class MixedWideCase31 : MixedWidePolymorphicBase
    {
        public int Flags;
        public double Score;
        public string Name;
    }

    [NinoType, LuminPackable, MemoryPackable]
    public sealed partial class MixedWideCase32 : MixedWidePolymorphicBase
    {
        public int Count;
        public int Flags;
    }

    [NinoType, LuminPackable, MemoryPackable]
    public sealed partial class MixedWideCase33 : MixedWidePolymorphicBase
    {
        public string Name;
        public int Count;
    }

    [NinoType, LuminPackable, MemoryPackable]
    public sealed partial class MixedWideCase34 : MixedWidePolymorphicBase
    {
        public int Count;
        public int Flags;
        public int Limit;
    }

    [NinoType, LuminPackable, MemoryPackable]
    public sealed partial class MixedWideCase35 : MixedWidePolymorphicBase
    {
        public int[] Samples;
    }

    [NinoType, LuminPackable, MemoryPackable]
    public sealed partial class MixedWideCase36 : MixedWidePolymorphicBase
    {
        public double Score;
        public string Name;
    }

    [NinoType, LuminPackable, MemoryPackable]
    public sealed partial class MixedWideCase37 : MixedWidePolymorphicBase
    {
        public string Name;
        public int[] Samples;
    }

    [NinoType, LuminPackable, MemoryPackable]
    public sealed partial class MixedWideCase38 : MixedWidePolymorphicBase
    {
        public int[] Samples;
        public double Score;
    }

    [NinoType, LuminPackable, MemoryPackable]
    public sealed partial class MixedWideCase39 : MixedWidePolymorphicBase
    {
        public int Flags;
        public double Score;
        public string Name;
    }

    [NinoType, LuminPackable, MemoryPackable]
    public sealed partial class MixedWideCase40 : MixedWidePolymorphicBase
    {
        public int Count;
        public int Flags;
    }

    [NinoType, LuminPackable, MemoryPackable]
    public sealed partial class MixedWideCase41 : MixedWidePolymorphicBase
    {
        public string Name;
        public int Count;
    }

    [NinoType, LuminPackable, MemoryPackable]
    public sealed partial class MixedWideCase42 : MixedWidePolymorphicBase
    {
        public int Count;
        public int Flags;
        public int Limit;
    }

    [NinoType, LuminPackable, MemoryPackable]
    public sealed partial class MixedWideCase43 : MixedWidePolymorphicBase
    {
        public int[] Samples;
    }
}
#endif
