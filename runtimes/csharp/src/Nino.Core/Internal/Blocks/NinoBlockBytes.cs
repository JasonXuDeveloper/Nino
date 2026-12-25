#if NET8_0_OR_GREATER
using System;
using System.Collections.Generic;

namespace Nino.Core.Internal
{
    // Offsets are relative to the destination value. A composite rebases the same descriptors as its byte runs.
    internal readonly struct NinoSignedField
    {
        public readonly int Word, Signed;
        public readonly long Lower;
        public readonly ulong Range;
        public readonly int Limit;

        public NinoSignedField(int word, int signed, long lower, ulong range, int limit)
        {
            Word = word;
            Signed = signed;
            Lower = lower;
            Range = range;
            Limit = limit;
        }

        public NinoSignedField Rebase(int offset) => new(Word + offset, Signed + offset, Lower, Range, Limit);

        // The word's top 16 bits between which every value of the other 48 is in range. The rest of the range (for
        // DateTimeOffset the first 326 days of year 1 and the last 51 of 9999) takes the exact scalar read.
        private ulong LowestTop => (ulong)(Lower + 0xFFFF_FFFF_FFFFL) >> 48;
        private ulong HighestTop => (((ulong)Lower + Range + 1) >> 48) - 1;

        /// <summary>Whether <see cref="Check"/> accepts any word at all.</summary>
        public bool Fits => Lower >= 0 && LowestTop <= HighestTop && HighestTop < ushort.MaxValue && 2 * Limit <= ushort.MaxValue;

        /// <summary>
        /// What a vector adds to the 16-bit lanes of the eight bytes <paramref name="at"/> of a value, and the most
        /// each of their 32-bit lanes may then hold (see <see cref="NinoSignedLanePlan"/>).
        /// </summary>
        public static void Check(IReadOnlyList<NinoSignedField> fields, int at, out ulong bias, out ulong limit)
        {
            bias = 0;
            limit = ulong.MaxValue;
            foreach (var field in fields)
                if (at == field.Word)
                {
                    bias = (0x1_0000 - field.LowestTop) << 48;
                    limit = (field.HighestTop - field.LowestTop) << 48 | 0xFFFF_FFFF_FFFF;
                }
                else if (at == field.Signed)
                {
                    bias = (ulong)field.Limit;
                    limit = 0xFFFF_FFFF_0000_0000 | (ulong)(2 * field.Limit);
                }
        }
    }

    /// <summary>
    /// The bytes of a value and of its block matched one to one, from a block map
    /// (<see cref="CompilerServices.NinoBlockMap"/>, from
    /// <see cref="INinoFormatter{T}.BlockMap"/>: memory offset, block offset, size triples).
    /// Built once per type, off the hot paths: every shuffle mask, permute index and lane plan of
    /// <see cref="NinoBlockPlan{T, TFormatter}"/> and <see cref="NinoLanes"/> is read from it.
    /// </summary>
    internal sealed class NinoBlockBytes
    {
        /// <summary>The size of a block and of a value in memory.</summary>
        public readonly int Size, MemorySize;

        /// <summary>For each byte of a block, the byte of the value's memory it holds (-1: none).</summary>
        private readonly int[] _memoryOf;

        /// <summary>For each byte of a value's memory, the byte of its block that holds it (-1: padding).</summary>
        private readonly int[] _wireOf;

        public NinoBlockBytes(int[] map, int size, int memorySize)
        {
            Size = size;
            MemorySize = memorySize;
            _memoryOf = new int[size];
            _wireOf = new int[memorySize];
            _memoryOf.AsSpan().Fill(-1);
            _wireOf.AsSpan().Fill(-1);
            for (int i = 0; i < map.Length; i += 3)
            for (int b = 0; b < map[i + 2]; b++)
            {
                _memoryOf[map[i + 1] + b] = map[i] + b;
                _wireOf[map[i] + b] = map[i + 1] + b;
            }
        }

        /// <summary>
        /// Whether a byte shuffle leaves each signed short alone in its eight bytes, zeros after it, for
        /// <see cref="NinoSignedLanePlan"/> to check and widen there.
        /// </summary>
        internal bool HoldsSigned(IReadOnlyList<NinoSignedField> fields)
        {
            if (fields == null || MemorySize % 8 != 0)
                return false;
            foreach (var field in fields)
            {
                int at = field.Signed;
                if (!field.Fits || ((at | field.Word) & 7) != 0 || (uint)at > (uint)(MemorySize - 8) ||
                    (uint)field.Word > (uint)(MemorySize - 8) ||
                    _wireOf[at] < 0 || _wireOf[at + 1] < 0)
                    return false;
                for (int i = 2; i < 8; i++)
                    if (_wireOf[at + i] >= 0)
                        return false;
            }

            return true;
        }

        /// <summary>
        /// The byte of consecutive values' memory that byte <paramref name="wire"/> of their consecutive blocks holds
        /// (-1: none).
        /// </summary>
        public int MemoryAt(int wire)
        {
            int memory = _memoryOf[wire % Size];
            return memory < 0 ? -1 : wire / Size * MemorySize + memory;
        }

        /// <summary>The byte of consecutive blocks that holds byte <paramref name="memory"/> of their values (-1:
        /// padding).</summary>
        public int WireAt(int memory)
        {
            int wire = _wireOf[memory % MemorySize];
            return wire < 0 ? -1 : memory / MemorySize * Size + wire;
        }

        /// <summary>
        /// For each byte <paramref name="toWire"/> writes (blocks: <see cref="MemoryAt"/>; memory:
        /// <see cref="WireAt"/>) of the first <paramref name="values"/> values, the byte it comes from, as an index of
        /// a byte shuffle or permute (0x80: none, a zero), in <paramref name="length"/> bytes.
        /// </summary>
        public byte[] Indices(bool toWire, int values, int length)
        {
            var indices = new byte[length];
            indices.AsSpan().Fill(0x80);
            int bytes = values * (toWire ? Size : MemorySize);
            for (int at = 0; at < bytes; at++)
            {
                int from = toWire ? MemoryAt(at) : WireAt(at);
                if (from >= 0)
                    indices[at] = (byte)from;
            }

            return indices;
        }
    }
}
#endif
