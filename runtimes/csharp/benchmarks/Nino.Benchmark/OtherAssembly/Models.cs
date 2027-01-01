using MemoryPack;
using Nino.Core;

#nullable disable
namespace Nino.Benchmark.OtherAssembly
{
    /// <summary>
    /// CommonTypesTest's <c>Waypoint</c> in another assembly: a struct of fixed size that is not raw (the tuple), 15
    /// bytes, 24 in memory.
    /// </summary>
    [NinoType]
    [MemoryPackable]
    public partial struct OtherWaypoint
    {
        public float X;
        public float Y;
        public (int Tick, short Zone) Stamp;
        public bool Visited;

        public static OtherWaypoint Create(int i) =>
            new OtherWaypoint { X = i * 0.5f, Y = -i, Stamp = (i * 16, (short)(i % 7)), Visited = i % 4 == 0 };
    }

    /// <summary>A sealed class whose members all have a fixed size: a null flag and 28 bytes, whatever it holds.
    /// </summary>
    [NinoType]
    [MemoryPackable]
    public sealed partial class OtherFixedClass
    {
        public int Id;
        public long Ticks;
        public double Price;
        public float Weight;
        public int Count;

        public static OtherFixedClass Create(int i) => new OtherFixedClass
        {
            Id = i, Ticks = i * 10_000_019L, Price = i * 0.25, Weight = i * 0.5f, Count = i % 100,
        };
    }

    /// <summary>A sealed class with a string, and no other object below it.</summary>
    [NinoType]
    [MemoryPackable]
    public sealed partial class OtherFlatClass
    {
        public int Id;
        public string Name;
        public double Score;

        public static OtherFlatClass Create(int i) =>
            new OtherFlatClass { Id = i, Name = "name" + i, Score = i * 0.25 };
    }
}
