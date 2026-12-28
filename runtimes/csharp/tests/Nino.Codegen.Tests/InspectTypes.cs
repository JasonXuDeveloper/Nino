using System.Collections;
using System.Collections.Generic;
using Nino.Core;

[assembly: NinoFormatter(typeof(InspectSamples.VarintFormatter))]

// Types the generated files of Shapes do not have, so that they do not change with them: members written by a custom
// formatter, which nino-gen cannot decode (each target leaves these types out with NINOGEN002), and types without a
// layout, which only a payload names (nino-gen inspect --type, --roots).
namespace InspectSamples
{
    /// <summary>A long as a ZigZag LEB128 varint: 1 to 10 bytes, a length no layout states.</summary>
    public struct VarLong : INinoFormatter<long>
    {
        public void Serialize(long value, ref Writer writer)
        {
            ulong v = (ulong)((value << 1) ^ (value >> 63));
            while (v >= 0x80)
            {
                writer.Write((byte)(v | 0x80));
                v >>= 7;
            }

            writer.Write((byte)v);
        }

        public void Deserialize(ref Reader reader, ref long value)
        {
            ulong v = 0;
            for (int shift = 0; ; shift += 7)
            {
                reader.Read(out byte b);
                v |= (ulong)(b & 0x7F) << shift;
                if (b < 0x80)
                    break;
            }

            value = (long)(v >> 1) ^ -(long)(v & 1);
        }
    }

    /// <summary>A keyed body: the formatter's bytes fill their entry, so they are shown and skipped.</summary>
    [NinoType(format: NinoFormat.Keyed)]
    public sealed class KeyedCustom
    {
        public int Before;
        [NinoMemberFormatter(typeof(VarLong))] public long Delta;
        public string After;
    }

    /// <summary>A positional body: nothing says where the formatter's bytes end, so reading stops there.</summary>
    [NinoType]
    public sealed class PositionalCustom
    {
        public int Before;
        [NinoMemberFormatter(typeof(VarLong))] public long Delta;
        public string After;
    }

    /// <summary>A struct with a formatter of its own: only that code says its bytes, which are not its memory.</summary>
    public struct Varint
    {
        public long Value;
    }

    public struct VarintFormatter : INinoFormatter<Varint>
    {
        public void Serialize(Varint value, ref Writer writer) => default(VarLong).Serialize(value.Value, ref writer);

        public void Deserialize(ref Reader reader, ref Varint value) =>
            default(VarLong).Deserialize(ref reader, ref value.Value);
    }

    /// <summary>A plain struct with padding, and an enum, which nothing with a layout holds.</summary>
    public struct Spot
    {
        public byte Row;
        public long Column;
        public Side Side;
    }

    public enum Side : short
    {
        Left = -1,
        Right = 1,
    }

    public struct Nothing
    {
    }

    /// <summary>A dictionary of itself.</summary>
    public class Folders : Dictionary<string, Folders>
    {
    }

    /// <summary>Two collections of each other.</summary>
    public class Odd : List<Even>
    {
    }

    public class Even : List<Odd>
    {
    }

    /// <summary>A collection of arrays of itself.</summary>
    public class Rows : List<Rows[]>
    {
    }

    /// <summary>A collection of itself with values behind a type id, whose class bodies are deferred.</summary>
    public class Things : List<(Things, Shapes.IThing)>
    {
    }

    /// <summary>Collections by what they derive from: a stack, and a list that also enumerates something else.</summary>
    public class Stacked : Stack<int>
    {
    }

    public class Both : List<int>, IEnumerable<string>
    {
        IEnumerator<string> IEnumerable<string>.GetEnumerator() => ((IEnumerable<string>)new[] { "no" }).GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
