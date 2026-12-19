#if !NINO_BENCH_V3
using LuminPack.Attribute;
using Nino.Core;

namespace Nino.Benchmark
{
    [NinoType, LuminPackable]
    [LuminPackUnion(0, typeof(WideCase00))]
    [LuminPackUnion(1, typeof(WideCase01))]
    [LuminPackUnion(2, typeof(WideCase02))]
    [LuminPackUnion(3, typeof(WideCase03))]
    [LuminPackUnion(4, typeof(WideCase04))]
    [LuminPackUnion(5, typeof(WideCase05))]
    [LuminPackUnion(6, typeof(WideCase06))]
    [LuminPackUnion(7, typeof(WideCase07))]
    [LuminPackUnion(8, typeof(WideCase08))]
    [LuminPackUnion(9, typeof(WideCase09))]
    [LuminPackUnion(10, typeof(WideCase10))]
    [LuminPackUnion(11, typeof(WideCase11))]
    [LuminPackUnion(12, typeof(WideCase12))]
    [LuminPackUnion(13, typeof(WideCase13))]
    [LuminPackUnion(14, typeof(WideCase14))]
    [LuminPackUnion(15, typeof(WideCase15))]
    [LuminPackUnion(16, typeof(WideCase16))]
    [LuminPackUnion(17, typeof(WideCase17))]
    [LuminPackUnion(18, typeof(WideCase18))]
    [LuminPackUnion(19, typeof(WideCase19))]
    [LuminPackUnion(20, typeof(WideCase20))]
    [LuminPackUnion(21, typeof(WideCase21))]
    [LuminPackUnion(22, typeof(WideCase22))]
    [LuminPackUnion(23, typeof(WideCase23))]
    [LuminPackUnion(24, typeof(WideCase24))]
    [LuminPackUnion(25, typeof(WideCase25))]
    [LuminPackUnion(26, typeof(WideCase26))]
    [LuminPackUnion(27, typeof(WideCase27))]
    [LuminPackUnion(28, typeof(WideCase28))]
    [LuminPackUnion(29, typeof(WideCase29))]
    [LuminPackUnion(30, typeof(WideCase30))]
    [LuminPackUnion(31, typeof(WideCase31))]
    [LuminPackUnion(32, typeof(WideCase32))]
    [LuminPackUnion(33, typeof(WideCase33))]
    [LuminPackUnion(34, typeof(WideCase34))]
    [LuminPackUnion(35, typeof(WideCase35))]
    [LuminPackUnion(36, typeof(WideCase36))]
    [LuminPackUnion(37, typeof(WideCase37))]
    [LuminPackUnion(38, typeof(WideCase38))]
    [LuminPackUnion(39, typeof(WideCase39))]
    [LuminPackUnion(40, typeof(WideCase40))]
    [LuminPackUnion(41, typeof(WideCase41))]
    [LuminPackUnion(42, typeof(WideCase42))]
    [LuminPackUnion(43, typeof(WideCase43))]
    [LuminPackUnion(44, typeof(WideCase44))]
    [LuminPackUnion(45, typeof(WideCase45))]
    [LuminPackUnion(46, typeof(WideCase46))]
    [LuminPackUnion(47, typeof(WideCase47))]
    [LuminPackUnion(48, typeof(WideCase48))]
    [LuminPackUnion(49, typeof(WideCase49))]
    [LuminPackUnion(50, typeof(WideCase50))]
    [LuminPackUnion(51, typeof(WideCase51))]
    [LuminPackUnion(52, typeof(WideCase52))]
    [LuminPackUnion(53, typeof(WideCase53))]
    [LuminPackUnion(54, typeof(WideCase54))]
    [LuminPackUnion(55, typeof(WideCase55))]
    [LuminPackUnion(56, typeof(WideCase56))]
    [LuminPackUnion(57, typeof(WideCase57))]
    [LuminPackUnion(58, typeof(WideCase58))]
    [LuminPackUnion(59, typeof(WideCase59))]
    [LuminPackUnion(60, typeof(WideCase60))]
    [LuminPackUnion(61, typeof(WideCase61))]
    [LuminPackUnion(62, typeof(WideCase62))]
    [LuminPackUnion(63, typeof(WideCase63))]
    [LuminPackUnion(64, typeof(WideCase64))]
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

    [NinoType, LuminPackable] public sealed partial class WideCase00 : WidePolymorphicBase { }
    [NinoType, LuminPackable] public sealed partial class WideCase01 : WidePolymorphicBase { }
    [NinoType, LuminPackable] public sealed partial class WideCase02 : WidePolymorphicBase { }
    [NinoType, LuminPackable] public sealed partial class WideCase03 : WidePolymorphicBase { }
    [NinoType, LuminPackable] public sealed partial class WideCase04 : WidePolymorphicBase { }
    [NinoType, LuminPackable] public sealed partial class WideCase05 : WidePolymorphicBase { }
    [NinoType, LuminPackable] public sealed partial class WideCase06 : WidePolymorphicBase { }
    [NinoType, LuminPackable] public sealed partial class WideCase07 : WidePolymorphicBase { }
    [NinoType, LuminPackable] public sealed partial class WideCase08 : WidePolymorphicBase { }
    [NinoType, LuminPackable] public sealed partial class WideCase09 : WidePolymorphicBase { }
    [NinoType, LuminPackable] public sealed partial class WideCase10 : WidePolymorphicBase { }
    [NinoType, LuminPackable] public sealed partial class WideCase11 : WidePolymorphicBase { }
    [NinoType, LuminPackable] public sealed partial class WideCase12 : WidePolymorphicBase { }
    [NinoType, LuminPackable] public sealed partial class WideCase13 : WidePolymorphicBase { }
    [NinoType, LuminPackable] public sealed partial class WideCase14 : WidePolymorphicBase { }
    [NinoType, LuminPackable] public sealed partial class WideCase15 : WidePolymorphicBase { }
    [NinoType, LuminPackable] public sealed partial class WideCase16 : WidePolymorphicBase { }
    [NinoType, LuminPackable] public sealed partial class WideCase17 : WidePolymorphicBase { }
    [NinoType, LuminPackable] public sealed partial class WideCase18 : WidePolymorphicBase { }
    [NinoType, LuminPackable] public sealed partial class WideCase19 : WidePolymorphicBase { }
    [NinoType, LuminPackable] public sealed partial class WideCase20 : WidePolymorphicBase { }
    [NinoType, LuminPackable] public sealed partial class WideCase21 : WidePolymorphicBase { }
    [NinoType, LuminPackable] public sealed partial class WideCase22 : WidePolymorphicBase { }
    [NinoType, LuminPackable] public sealed partial class WideCase23 : WidePolymorphicBase { }
    [NinoType, LuminPackable] public sealed partial class WideCase24 : WidePolymorphicBase { }
    [NinoType, LuminPackable] public sealed partial class WideCase25 : WidePolymorphicBase { }
    [NinoType, LuminPackable] public sealed partial class WideCase26 : WidePolymorphicBase { }
    [NinoType, LuminPackable] public sealed partial class WideCase27 : WidePolymorphicBase { }
    [NinoType, LuminPackable] public sealed partial class WideCase28 : WidePolymorphicBase { }
    [NinoType, LuminPackable] public sealed partial class WideCase29 : WidePolymorphicBase { }
    [NinoType, LuminPackable] public sealed partial class WideCase30 : WidePolymorphicBase { }
    [NinoType, LuminPackable] public sealed partial class WideCase31 : WidePolymorphicBase { }
    [NinoType, LuminPackable] public sealed partial class WideCase32 : WidePolymorphicBase { }
    [NinoType, LuminPackable] public sealed partial class WideCase33 : WidePolymorphicBase { }
    [NinoType, LuminPackable] public sealed partial class WideCase34 : WidePolymorphicBase { }
    [NinoType, LuminPackable] public sealed partial class WideCase35 : WidePolymorphicBase { }
    [NinoType, LuminPackable] public sealed partial class WideCase36 : WidePolymorphicBase { }
    [NinoType, LuminPackable] public sealed partial class WideCase37 : WidePolymorphicBase { }
    [NinoType, LuminPackable] public sealed partial class WideCase38 : WidePolymorphicBase { }
    [NinoType, LuminPackable] public sealed partial class WideCase39 : WidePolymorphicBase { }
    [NinoType, LuminPackable] public sealed partial class WideCase40 : WidePolymorphicBase { }
    [NinoType, LuminPackable] public sealed partial class WideCase41 : WidePolymorphicBase { }
    [NinoType, LuminPackable] public sealed partial class WideCase42 : WidePolymorphicBase { }
    [NinoType, LuminPackable] public sealed partial class WideCase43 : WidePolymorphicBase { }
    [NinoType, LuminPackable] public sealed partial class WideCase44 : WidePolymorphicBase { }
    [NinoType, LuminPackable] public sealed partial class WideCase45 : WidePolymorphicBase { }
    [NinoType, LuminPackable] public sealed partial class WideCase46 : WidePolymorphicBase { }
    [NinoType, LuminPackable] public sealed partial class WideCase47 : WidePolymorphicBase { }
    [NinoType, LuminPackable] public sealed partial class WideCase48 : WidePolymorphicBase { }
    [NinoType, LuminPackable] public sealed partial class WideCase49 : WidePolymorphicBase { }
    [NinoType, LuminPackable] public sealed partial class WideCase50 : WidePolymorphicBase { }
    [NinoType, LuminPackable] public sealed partial class WideCase51 : WidePolymorphicBase { }
    [NinoType, LuminPackable] public sealed partial class WideCase52 : WidePolymorphicBase { }
    [NinoType, LuminPackable] public sealed partial class WideCase53 : WidePolymorphicBase { }
    [NinoType, LuminPackable] public sealed partial class WideCase54 : WidePolymorphicBase { }
    [NinoType, LuminPackable] public sealed partial class WideCase55 : WidePolymorphicBase { }
    [NinoType, LuminPackable] public sealed partial class WideCase56 : WidePolymorphicBase { }
    [NinoType, LuminPackable] public sealed partial class WideCase57 : WidePolymorphicBase { }
    [NinoType, LuminPackable] public sealed partial class WideCase58 : WidePolymorphicBase { }
    [NinoType, LuminPackable] public sealed partial class WideCase59 : WidePolymorphicBase { }
    [NinoType, LuminPackable] public sealed partial class WideCase60 : WidePolymorphicBase { }
    [NinoType, LuminPackable] public sealed partial class WideCase61 : WidePolymorphicBase { }
    [NinoType, LuminPackable] public sealed partial class WideCase62 : WidePolymorphicBase { }
    [NinoType, LuminPackable] public sealed partial class WideCase63 : WidePolymorphicBase { }
    [NinoType, LuminPackable] public sealed partial class WideCase64 : WidePolymorphicBase { }
}
#endif
