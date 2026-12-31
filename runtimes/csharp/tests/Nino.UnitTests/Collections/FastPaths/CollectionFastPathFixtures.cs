using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Nino.Core;

#nullable disable
namespace Nino.UnitTests;

/// <summary>A fixed-size value with a member the data does not hold.</summary>
[NinoType]
public partial struct NotedValue
{
    public int Value;
    public byte Flag;
    [NinoIgnore] public int Note;
}

[NinoType(format: NinoFormat.VersionTolerant)]
public struct PaddedItem
{
    public int Id;
    public short Count;
    public bool Bound;
}

[NinoType(format: NinoFormat.VersionTolerant)]
public struct NamedItem
{
    public int Id;
    public string Name;
}

[NinoType(format: NinoFormat.VersionTolerant)]
public struct WideItem
{
    public long A, B, C, D;
    public string Name { get; set; }
    public int E;
}

[NinoType(format: NinoFormat.VersionTolerant)]
public struct WidestItem
{
    public Guid A, B, C, D, E, F, G, H;
    public string Name;
}

[NinoType(format: NinoFormat.VersionTolerant)]
public class InlineNote
{
    public int Id;
    public string Text;
}

[NinoType(format: NinoFormat.VersionTolerant)]
public class TaggedNote : InlineNote
{
    public string Tag;
}

[NinoType(format: NinoFormat.VersionTolerant)]
public class NoteBook
{
    public string Title;
    public List<InlineNote> Notes;
}

/// <summary>Keys, items and formatters shared by the collections' fast-path tests.</summary>
internal static class CollectionFastPathFixtures
{
    internal enum Int8Key : sbyte { }

    /// <summary>An int whose formatter runs <see cref="Hook"/> for each one, as a user's formatter can.</summary>
    internal struct HookedFormatter : INinoFormatter<int>
    {
        [ThreadStatic]
        internal static Action Hook;

        public void Serialize(int value, ref Writer writer)
        {
            writer.Write(value);
            Hook();
        }

        public void Deserialize(ref Reader reader, ref int value)
        {
            value = reader.Read<int>();
            Hook();
        }
    }

    /// <summary>
    /// Strings of one hash under the runtime's hashing before it is randomized (HashFloodingTests explains the words).
    /// </summary>
    internal static string CollidingString(int index)
    {
        static uint Mix(uint value) => unchecked(((value << 5) | (value >> 27)) + value);
        const uint seed = (5381u << 16) + 5381u;
        uint third = Mix(Mix(seed) ^ (uint)index) ^ Mix(Mix(seed));
        return new string(MemoryMarshal.Cast<uint, char>(new uint[] { (uint)index, 0, third, 0 }));
    }

    internal readonly record struct ReverseIndex(int Value) : IComparable<ReverseIndex>
    {
        public int CompareTo(ReverseIndex other) => other.Value.CompareTo(Value);
    }
}

