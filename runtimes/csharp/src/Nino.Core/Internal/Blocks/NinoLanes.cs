using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
#if NET8_0_OR_GREATER
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.Wasm;
using System.Runtime.Intrinsics.X86;
#endif

namespace Nino.Core.Internal
{
#if NET8_0_OR_GREATER
    /// <summary>
    /// How <see cref="NinoBlockPlan{T, TFormatter}.LanePlan{TDirection, TVector, TRun}"/> moves a group: worked out once,
    /// read into its constants. Each vector is the bytes of one or two loads, each load two 16-byte windows of the source
    /// (one per lane of a 32-byte vector; one window for 16-byte vectors), shuffled within each lane. A 64-byte vector is
    /// one lane: AVX-512 permutes a whole load, or two of them.
    /// </summary>
    /// <remarks>
    /// A group of 16-byte vectors that has 16 bytes or more on both sides can be closed: its windows end with its last
    /// value and its last vector with its last target, over bytes the vector before stored. A run of any length from one
    /// group on is then whole groups, the last one ending with the run, and no value is left to be moved alone.
    /// </remarks>
    internal sealed class NinoLanes
    {
        /// <summary>
        /// Whether this CPU shuffles the bytes of 16 by a variable mask, an index from 0x80 up giving a zero: SSSE3,
        /// Arm64, or WebAssembly SIMD on .NET 10.
        /// </summary>
        public static bool IsSupported
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => Ssse3.IsSupported || AdvSimd.Arm64.IsSupported
#if NET10_0_OR_GREATER
                   || PackedSimd.IsSupported
#endif
                ;
        }

        /// <summary>A second load not taken, or a register not used.</summary>
        public const int None = int.MinValue;

        /// <summary>What becomes of a vector's load: a shuffle, the bytes that are no value's cleared, or nothing.</summary>
        public const int Shuffled = 0, Cleared = 1, Whole = 2;

        /// <summary>The bytes of a vector, and the values and vectors (1 to 4) of a group.</summary>
        public readonly int Width, Group, Vectors;

        /// <summary>The first value a group may start at, and where its last load ends.</summary>
        public int Start, End;

        /// <summary>
        /// For each vector, load and lane, where its window starts from the group's first value. A 64-byte vector has one
        /// lane, and a third load in place of the first one's second.
        /// </summary>
        public readonly int[] Windows = new int[16];

        /// <summary>Where each vector is stored from the group's first value.</summary>
        public readonly int[] Stores = new int[4];

        /// <summary>For each vector, <see cref="Shuffled"/>, <see cref="Cleared"/> (its mask then keeps the others) or
        /// <see cref="Whole"/>.</summary>
        public readonly int[] Moves = new int[4];

        /// <summary>Whether each value has vectors of its own, from its first byte on, none of them shuffled.</summary>
        public readonly bool IsApart;

        /// <summary>
        /// Arm64 and 64-byte vectors: the group's windows in ascending order (<see cref="None"/> after the last), each
        /// loaded once, on Arm64 into consecutive registers that every lookup takes one or two of as they are; null where a
        /// lookup's two are not neighbours there, or for more than four.
        /// </summary>
        public int[] Shared;

        /// <summary>
        /// Whether 64-byte vectors are made of whole 32-bit lanes of the source, which the masks then name: a permute of
        /// those is one micro-op, one a cycle, on Intel, where one of bytes from two loads takes three and issues every
        /// other cycle (1,000 12-byte blocks of 16-byte values on an AVX-512 Xeon: 121 ns with words, 150 to 190 with
        /// bytes, 123 for a copy of their memory).
        /// </summary>
        public bool Words;

        /// <summary>
        /// Whether 64-byte vectors hold padding, which a permute fills with some byte of the source: cleared by the second
        /// mask of each (0 at padding), so that a read writes every byte of the values.
        /// </summary>
        public bool Pads;

        private readonly NinoBlockBytes _bytes;
        private readonly bool _writes, _tables, _grid;

        // Where in the first value the vectors start (reads).
        private readonly int _phase;

        // For each vector and load, the shuffle index of each byte (0x80 for none); Arm64 and 64-byte vectors: both loads in
        // the first.
        private readonly byte[][] _masks = new byte[8][];

        // For each vector, the source byte of each of its bytes from the group's first value (-1: padding).
        private readonly int[][] _sources = new int[4][];

        private NinoLanes(int width, NinoBlockBytes bytes, bool writes, bool tables, int group, int vectors, bool grid = false,
            int phase = 0, bool apart = false)
        {
            Width = width;
            Group = group;
            Vectors = vectors;
            IsApart = apart;
            _bytes = bytes;
            _writes = writes;
            _tables = tables;
            _grid = grid;
            _phase = phase;
        }

        // The bytes of a vector that a shuffle takes from one window.
        private int Lane => Width == 64 ? 64 : 16;

        private static int From(NinoBlockBytes bytes, bool writes) => writes ? bytes.MemorySize : bytes.Size;

        private static int To(NinoBlockBytes bytes, bool writes) => writes ? bytes.Size : bytes.MemorySize;

        /// <summary>
        /// Where lane <paramref name="lane"/> of load <paramref name="load"/> of vector <paramref name="vector"/>
        /// starts: its slot in <see cref="Windows"/>, laid out as LanePlan's W0 to W15.
        /// </summary>
        private ref int Window(int vector, int load, int lane) => ref Windows[vector * 4 + load * 2 + lane];

        /// <summary>
        /// The plan for a long run, or null when a group would take more than four vectors or a lane draws on bytes no two
        /// windows cover. <paramref name="bytes"/> matches the bytes of a value and its block.
        /// </summary>
        // x64 takes the group that fills its vectors exactly, where four do. Where they do not (5-byte blocks: 32 values,
        // five 32-byte vectors) and nothing else moves several values at a time (partial), as many values as one to four
        // vectors hold instead, the rest of the last vector over the next value, which the next group writes again (1,000
        // (byte, int) on an AVX-512 Xeon with AVX-512 off took 690 ns a value at a time; AVX2, six values a 32-byte vector:
        // 157 ns; SSSE3, twelve values a group of four 16-byte vectors: 161 ns, three a group of one: 253 ns). Arm64 always
        // chooses among those.
        // Windows start anywhere (fewest loads when each lane's bytes follow) or on a 16-byte grid (loads repeat across a
        // group's vectors; AVX2: two lanes far apart come from them by one lane permute rather than two more loads). On
        // Arm64 the grid is better at the same cost: two Waypoints a step (15-byte blocks of 24-byte values) from three
        // loads on it, not three loads anywhere, wrote 1,000 of them in 0.76 times the time on GitHub's Neoverse-N2 runners
        // (430 to 325 ns, .NET A/B run 41164356389).
        public static NinoLanes Solve(int width, NinoBlockBytes bytes, bool writes, bool tables, bool partial)
        {
            if (bytes == null)
                return null;
            int first = 1, last = 4;
            if (!tables)
            {
                int target = To(bytes, writes), whole = target / Gcd(target, width);
                if (whole <= 4)
                    first = last = whole;
                else if (!partial)
                    return null;
            }

            return Cheapest(width, bytes, writes, tables, first, last, pairs: tables);
        }

        // Of the groups of that many vectors and the values apart what costs least a value, by its store instructions too
        // with pairs.
        private static NinoLanes Cheapest(int width, NinoBlockBytes bytes, bool writes, bool tables, int first, int last,
            bool pairs)
        {
            int source = From(bytes, writes), target = To(bytes, writes);
            NinoLanes best = null;
            for (int vectors = first; vectors <= last; vectors++)
            for (int form = 0; form < 4; form++)
            {
                bool grid = (form & 1) != 0, closed = (form & 2) != 0;
                int values = vectors * width / target;
                if (tables && grid)
                    values = Math.Min(values, 64 / source);
                // A group that fills its vectors is closed as it is. One value only where it does: Few's does not pay for a
                // long run.
                bool fills = values * target % width == 0;
                if (closed ? values > 1 && !fills : values > 1 || values == 1 && fills)
                    best = Cheaper(best, Plan(width, bytes, writes, tables, values, grid, closed), pairs);
            }

            if (tables && best is { Shared: null })
                best.Spread();
            // At the same cost the values apart where shuffles wait for one port. Lookups do not, and their groups end with
            // a value, which leaves none to move alone (eight reads of eight 15-byte blocks: 106 cycles, apart 123, Apple M4).
            var apart = Apart(width, bytes, writes, tables);
            return best == null || apart != null && apart.Vectors * best.Group <= best.Vectors * apart.Group &&
                apart.CostOver(best, pairs) < (tables ? 0 : 1) ? apart : best;
        }

        /// <summary>
        /// Each value by vectors of its own, as many values as four hold, or null where one would have to be shuffled: for
        /// blocks that are the first bytes of a value's memory, where packed vectors would be no fewer. What a vector stores
        /// past the end of its value, the next value's cover.
        /// </summary>
        // Not by 32-byte vectors where 16 bytes hold a value, which are then as many stores: of 5-byte blocks all but one in
        // 32 would cross a 32-byte boundary, half of the 16-byte ones do. IdleSave, whose map of 120 int to byte was written
        // so, took 308 to 325 ns on GitHub's EPYC 7763 runners, 228 to 260 by a 16-byte shuffle a value (.NET A/B run
        // 53070754226).
        private static NinoLanes Apart(int width, NinoBlockBytes bytes, bool writes, bool tables)
        {
            int to = To(bytes, writes), each = (to + width - 1) / width;
            if (each > 4 || width == 32 && to <= 16)
                return null;
            var plan = new NinoLanes(width, bytes, writes, tables, 4 / each, 4 / each * each, apart: true);
            for (int vector = 0; vector < plan.Vectors; vector++)
            {
                int value = vector / each * to;
                if (!plan.Place(vector, value + vector % each * width, value + to) || plan.Moves[vector] == Shuffled)
                    return null;
            }

            plan.Bound();
            return plan;
        }

        /// <summary>
        /// The plan for a run too short for <see cref="Solve"/>'s, of values and blocks of at most 16 bytes, or of 16 to 32:
        /// the fewest that close a group, or one value by a shuffle of its own where that costs less. Of the larger ones
        /// always one, or null where that takes more than a load for each vector and one shuffle: its fields take no longer.
        /// </summary>
        // The fewest, even where more would cost nothing more: eight values of 3-byte blocks a group in place of six took
        // 0.91 times as long for eight, but 1.3 to 1.4 times for six and seven, then moved one at a time (Apple M4).
        public static NinoLanes Few(NinoBlockBytes bytes, bool writes, bool tables)
        {
            int least = Math.Min(bytes.Size, bytes.MemorySize), values = (15 + least) / least;
            var plan = Plan(16, bytes, writes, tables, 1, grid: false, closed: false);
            plan = Cheaper(plan, Plan(16, bytes, writes, tables, values, grid: false, closed: true));
            plan = Cheaper(plan, Plan(16, bytes, writes, tables, values, grid: true, closed: true));
            return plan is { Group: 1 } && plan.Cost() > 3 * plan.Vectors + 2 ? null : plan;
        }

        /// <summary>
        /// The plan by Arm64's lookups for a write too short for <see cref="Solve"/>'s where <see cref="Few"/> has none: the
        /// group of the fewest loads and lookups a value, or null where that one reaches past its values.
        /// </summary>
        // Solve's plan stores in pairs, which pays for the values it leaves alone after a long run, but a run of 2 to 6
        // Waypoints (15-byte blocks of 24-byte values) or of 2 to 7 (long, bool, long) would be moved one at a time.
        public static NinoLanes Closed(NinoBlockBytes bytes)
        {
            var plan = bytes == null ? null
                : Cheapest(16, bytes, writes: true, tables: true, first: 1, last: 4, pairs: false);
            return plan == null || plan.Group == 1 || plan.End > plan.Group * bytes.MemorySize ||
                plan.Stores[plan.Vectors - 1] + 16 > plan.Group * bytes.Size ? null : plan;
        }

        /// <summary>
        /// The plan by 64-byte vectors, each a permute of one load or of two (AVX-512F by 32-bit words, VBMI by bytes), for
        /// a long run, or with <paramref name="few"/> for one too short for the others; null for none. Vectors start
        /// <paramref name="phase"/> bytes into the first value: only reads have one.
        /// </summary>
        // As many values as fill whole vectors of blocks, for blocks smaller than their values (padding left out): each
        // vector is stored once, a quarter fewer stores than a copy of the values' memory for 12-byte blocks of 16-byte
        // values. Values over 16 bytes where those are too many: reads as many as fill whole vectors of memory, writes as
        // many as two loads and one store hold, from three on (1,000 24-byte values, 15-byte blocks, four a store on
        // GitHub's Xeon Platinum 8573C runners: 386 ns by two a group of 32-byte vectors, 252 ns so, MemoryPack's copy 234
        // ns). Smaller ones: what one load holds, where 32-byte vectors have no group that fills them.
        public static NinoLanes Wide(NinoBlockBytes bytes, bool writes, bool few, int phase)
        {
            int size = bytes.Size, memory = bytes.MemorySize, target = To(bytes, writes);
            // Hosts without AVX-512 make all these plans, for the tests.
            bool anyByte = Avx512Vbmi.IsSupported || !Avx512F.IsSupported;
            // A phase only where values can start that far past a boundary (arrays are 8-byte aligned).
            if (phase > 0 && (writes || phase >= Gcd(memory, 64)))
                return null;
            NinoLanes plan = null;
            if (!few && size < memory)
            {
                int values = 64 / Gcd(size, 64);
                if (values * target % 64 == 0)
                    plan = Of(values);
                if (plan == null && memory > 16)
                {
                    values = writes ? Math.Min(128 / memory, 64 / size) : 64 / Gcd(memory, 64);
                    if (!writes || values >= 3)
                        plan = Of(values);
                }
            }

            if (plan == null && memory <= 16 && anyByte && phase == 0 && (few || target / Gcd(target, 32) > 4))
                plan = Of(64 / memory);
            return plan;

            // Three loads a vector pay for words only.
            NinoLanes Of(int values)
            {
                var wide = Plan(64, bytes, writes, tables: true, values, grid: true, closed: false, phase);
                return wide != null && (wide.Words || anyByte && wide.Windows[1] == None) ? wide : null;
            }
        }

        // The plan that costs less a value, with three for the loop around a group. On a tie the one with fewer store
        // instructions a value where stores come in pairs, then the later one of 16-byte vectors (more values a round,
        // closed, on the grid) and the first one of 32, which leaves fewer to move alone.
        private static NinoLanes Cheaper(NinoLanes best, NinoLanes plan, bool pairs = false)
        {
            if (best == null || plan == null)
                return best ?? plan;
            int more = plan.CostOver(best, pairs);
            if (more == 0 && pairs)
                more = plan.StoreInstructions() * best.Group - best.StoreInstructions() * plan.Group;
            return more < 0 || more == 0 && plan.Width == 16 ? plan : best;
        }

        // What this plan costs more than another a value, times both groups' values. Where stores come in pairs, a write's
        // count as much as its loads; a read stores the memory of its values by any plan.
        private int CostOver(NinoLanes other, bool pairs = false)
        {
            int store = pairs && _writes ? 3 : 0;
            return (Cost() + store * StoreInstructions() + 3) * other.Group -
                (other.Cost() + store * other.StoreInstructions() + 3) * Group;
        }

        // The instructions that store a group on Arm64: one for two vectors in a row (stp), from a place it can name, a
        // multiple of 16. A closed group saves no loads or lookups over an open one often enough to pay for the pairs it
        // breaks: on GitHub's Neoverse-V3 runners 1,000 Waypoints (two a group, by the same loads and lookups) took 263 ns
        // stored at 0 and 16, 312 at 0 and 14, and 1,000 DateTimeOffsets 176 ns by three a group at 0 and 16, 242 by four at
        // 0, 14 and 24 (.NET A/B run 53070754226). Short runs (Few) count none: what a group leaves costs them more.
        private int StoreInstructions()
        {
            int count = 0;
            for (int v = 0; v < Vectors; v++, count++)
                if (v + 1 < Vectors && Stores[v] % 16 == 0 && Stores[v + 1] == Stores[v] + 16)
                    v++;
            return count;
        }

        private static NinoLanes Plan(int width, NinoBlockBytes bytes, bool writes, bool tables, int group, bool grid,
            bool closed, int phase = 0)
        {
            int targets = group * To(bytes, writes);
            if (targets > 4 * width || closed && (width == 32 || targets < 16))
                return null;
            var plan = new NinoLanes(width, bytes, writes, tables, group, (targets + width - 1) / width, grid, phase);
            for (int vector = 0, next = 0; vector < plan.Vectors; next = plan.Stores[vector++] + width)
            {
                int at = next, least = next;
                if (closed)
                {
                    // As late as leaves no gap and ends with the targets, or before that where two windows then cover it,
                    // while the vectors after it still reach their end.
                    at = Math.Min(next, targets - 16);
                    least = Math.Max(Math.Max(0, next - 15), targets - 16 * (plan.Vectors - vector));
                }

                // Reads by whole longs where values are made of them: no vector may cut a signed field, which its lanes
                // widen (NinoBlockBytes.HoldsSigned).
                while (at >= least && !plan.Place(vector, at, targets))
                    at -= writes || bytes.MemorySize % 8 != 0 ? 1 : 8;
                if (at < least)
                    return null;
            }

            plan.Bound();
            if (width == 64)
                plan.FindWords();
            return tables && grid && plan.Shared == null ? null : plan;
        }

        // Moves the windows of a lookup by a byte where one lies 16 bytes from a window of a lookup before it. The JIT gives
        // two loads right before their lookup the registers in a row it takes, but it loads two such windows together, as
        // for an ldp, wherever they lie, and then copies registers. Nearly all would be: the last window of a vector ends
        // where the next one's first begins. 1,000 KeyValuePair<int, (int, bool)>, seven a group of four lookups, took 251 ns
        // on GitHub's Neoverse-V3 runners with five copies a group, 224 with three (.NET A/B run 53070754226).
        private void Spread()
        {
            int loads = Loads().Count;
            for (int vector = 1; vector < Vectors; vector++)
                // Its first window a byte earlier, its second a byte later, both, or else as they were.
                for (int shift = 1; shift <= 4 && (Follows(vector) || Loads().Count > loads); shift++)
                    Place(vector, Stores[vector], Group * To(_bytes, _writes), shift % 4);
            Bound();
        }

        // Whether a window of a lookup of two registers lies 16 bytes from one of such a lookup before it.
        private bool Follows(int vector)
        {
            for (int v = 0; v < vector && Window(vector, 1, 0) != None; v++)
            for (int pair = 0; pair < 4 && Window(v, 1, 0) != None; pair++)
                if (Math.Abs(Window(vector, pair / 2, 0) - Window(v, pair % 2, 0)) == 16)
                    return true;
            return false;
        }

        /// <summary>Stores vector <paramref name="vector"/> at <paramref name="at"/>, of the bytes up to
        /// <paramref name="targets"/>: false where a lane draws on bytes no two windows cover.</summary>
        private bool Place(int vector, int at, int targets, int shift = 0)
        {
            // The source byte of each byte of the vector (-1: padding, any value).
            var sources = new int[Width];
            for (int b = 0; b < Width; b++)
                sources[b] = at + b >= targets ? -1 : _writes ? _bytes.MemoryAt(at + b) : _bytes.WireAt(_phase + at + b);
            // The windows of 16- and 64-byte vectors end with the group's sources, where it has as many and is not apart.
            int limit = Width == 32 || IsApart ? int.MaxValue
                : Math.Max((Group + (_phase > 0 ? 1 : 0)) * From(_bytes, _writes) - Width, 0);
            if (!Cover(sources, limit, shift, out int[] first, out int[] second, out int third))
                return false;
            Stores[vector] = at;
            _sources[vector] = sources;
            var a = new byte[Width];
            var c = new byte[Width];
            for (int b = 0; b < Width; b++)
            {
                int lane = b / Lane, s = sources[b];
                a[b] = c[b] = 0x80;
                if (s < 0)
                    continue;
                if (s >= first[lane] && s < first[lane] + Lane)
                    a[b] = (byte)(s - first[lane]);
                else if (_tables)
                    a[b] = (byte)(Lane + s - second[lane]);
                else
                    c[b] = (byte)(s - second[lane]);
            }

            _masks[vector * 2] = a;
            _masks[vector * 2 + 1] = c;
            if (Width == 64)
            {
                // The second mask adds a third load's bytes to those of the first two, or clears padding.
                for (int b = 0; b < Width; b++)
                    c[b] = third == None ? sources[b] < 0 && at + b < targets ? (byte)0 : (byte)0xFF
                        : (byte)(sources[b] >= second[0] + Lane ? Lane + sources[b] - third : b);
                Pads |= third == None && Array.IndexOf(c, (byte)0) >= 0;
                Window(vector, 0, 0) = first[0];
                Window(vector, 0, 1) = third;
                Window(vector, 1, 0) = second?[0] ?? None;
                Window(vector, 1, 1) = None;
                return true;
            }

            for (int lane = 0; lane < 2; lane++)
            {
                Window(vector, 0, lane) = lane < Width / 16 ? first[lane] : first[0] + 16;
                Window(vector, 1, lane) = second == null ? None : lane < Width / 16 ? second[lane] : second[0] + 16;
            }

            if (second == null)
                Moves[vector] = Unshuffled(sources, a);
            return true;
        }

        // Whether the bytes of a load lie where they go. A write's bytes past its blocks may then hold anything, as another
        // block covers them; a read's are cleared, and its padding with them, by the shuffle's mask made one of the rest.
        private int Unshuffled(int[] sources, byte[] mask)
        {
            bool clears = false;
            for (int b = 0; b < Width; b++)
                if (sources[b] < 0)
                    clears |= !_writes;
                else if (mask[b] != b % 16)
                    return Shuffled;
            if (!clears)
                return Whole;
            for (int b = 0; b < Width; b++)
                mask[b] = sources[b] < 0 ? (byte)0 : (byte)0xFF;
            return Cleared;
        }

        // Names the 32-bit lanes of the source in the masks of 64-byte vectors, where those move no smaller part of one.
        private void FindWords()
        {
            // The second masks name bytes only of a third load.
            int step = Window(0, 0, 1) == None ? 2 : 1;
            for (int i = 0; i < 2 * Vectors; i += step)
            for (int b = 0; b < Width; b += 4)
            {
                uint word = Unsafe.ReadUnaligned<uint>(ref _masks[i][b]), at = word & 0xFF;
                if (word != 0x80808080 && (at % 4 != 0 || word != at * 0x01010101 + 0x03020100))
                    return;
            }

            Words = true;
            for (int i = 0; i < 2 * Vectors; i += step)
            for (int b = 0; b < Width; b += 4)
                Unsafe.WriteUnaligned(ref _masks[i][b], (uint)_masks[i][b] / 4);
        }

        // The bytes loaded, from the group's first value; loads from before it: groups start where they stay inside
        // the source.
        private void Bound()
        {
            int low = 0, high = 0, from = From(_bytes, _writes);
            var loads = Loads();
            foreach (int at in loads)
            {
                low = Math.Min(low, at);
                high = Math.Max(high, at + Width);
            }

            Start = (-low + from - 1) / from;
            End = high;
            if (!_tables || loads.Count > 4)
                return;
            loads.Sort();
            for (int v = 0; v < Vectors; v++)
                if (Window(v, 1, 0) != None && loads.IndexOf(Window(v, 1, 0)) != loads.IndexOf(Window(v, 0, 0)) + 1)
                    return;
            Shared = new[] { None, None, None, None };
            loads.CopyTo(Shared);
        }

        /// <summary>Whether the windows <paramref name="low"/> and <paramref name="high"/> of a 32-byte load are lanes
        /// of loads on the 32-byte grid, permuted (vperm2i128): both on the 16-byte grid, not one load.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool Paired(int low, int high) => high != low + 16 && low % 16 == 0 && high % 16 == 0;

        /// <summary>Where each load of a group starts (a vector width each), repeated loads once.</summary>
        private List<int> Loads()
        {
            var loads = new List<int>();
            for (int v = 0; v < Vectors; v++)
            for (int load = 0; load < 2; load++)
            {
                int low = Window(v, load, 0), high = Window(v, load, 1);
                if (low == None)
                    continue;
                if (Width == 64)
                {
                    Add(low);
                    if (high != None)
                        Add(high);
                }
                else if (Width == 16 || high == low + 16)
                    Add(low);
                else if (Paired(low, high))
                {
                    Add(low & ~31);
                    Add(high & ~31);
                }
                else
                {
                    Add(low);
                    Add(high - 16);
                }
            }

            return loads;

            void Add(int at)
            {
                if (!loads.Contains(at))
                    loads.Add(at);
            }
        }

        // Loads cost more than the shuffles: a load issues at most twice a cycle on Zen 3 for 32 bytes, and twice when
        // it straddles cache lines; a blend issues on any vector port, a lane permute on one or two. 16-byte plans also
        // differ in their shuffles: one a window, or a vector on Arm64, whose lookup takes two registers as fast as one; none
        // for a load stored as it is. Stores are counted where plans are compared (CostOver).
        private int Cost()
        {
            int cost = 3 * Loads().Count;
            for (int v = 0; v < Vectors; v++)
            for (int load = 0; load < 2; load++)
            {
                int low = Window(v, load, 0), high = Window(v, load, 1);
                if (low == None)
                    continue;
                if (Width == 16)
                    cost += _tables && load == 1 || Moves[v] == Whole ? 0 : 2;
                else if (high != low + 16)
                    cost += Paired(low, high) ? 3 : 2;
            }

            return cost;
        }

        /// <summary>
        /// One window for each lane, or two: the first (the lowest that covers the lane's lowest byte, so it reaches
        /// furthest) and a second for the rest; null second when one is enough for every lane. On the grid, both start on a
        /// multiple of a lane, the second where the first ends; off it <paramref name="shift"/> moves the first a byte
        /// earlier (1) and the second a byte later (2). None starts past <paramref name="limit"/>. A 64-byte vector alone in
        /// its group may take a third one, else <see cref="None"/>.
        /// </summary>
        private bool Cover(int[] sources, int limit, int shift, out int[] first, out int[] second, out int third)
        {
            int size = Lane, lanes = Width / size;
            first = new int[lanes];
            second = null;
            third = None;
            var rest = new int[lanes];
            bool two = false;
            for (int lane = 0; lane < lanes; lane++)
            {
                if (!Range(sources, lane, 0, out int min, out _))
                {
                    first[lane] = rest[lane] = lane == 0 ? 0 : first[0] + size * lane;
                    continue;
                }

                first[lane] = rest[lane] = Math.Max(Math.Min(_grid ? min & -size : min, limit) - shift % 2, 0);
                if (!Range(sources, lane, first[lane] + size, out int low, out int high))
                    continue;
                rest[lane] = Math.Min(_grid ? first[lane] + size : high - (size - 1) + shift / 2, limit);
                if (Width == 64 && Vectors == 1 && high >= rest[lane] + size)
                    third = Math.Min(first[lane] + 2 * size, limit);
                if (low < rest[lane] || high >= (third == None ? rest[lane] : third) + size)
                    return false;
                two = true;
            }

            // Windows a lane apart make one 32-byte load: align the first lane's windows to the second's where they
            // still cover it.
            if (lanes == 2)
            {
                Align(sources, first);
                if (two)
                    Align(sources, rest);
            }

            if (two)
                second = rest;
            return true;
        }

        /// <summary>The lowest and the highest source byte of a lane from <paramref name="from"/> on: false for
        /// none.</summary>
        private bool Range(int[] sources, int lane, int from, out int min, out int max)
        {
            min = int.MaxValue;
            max = int.MinValue;
            for (int b = lane * Lane; b < (lane + 1) * Lane; b++)
                if (sources[b] >= from)
                {
                    min = Math.Min(min, sources[b]);
                    max = Math.Max(max, sources[b]);
                }

            return max >= from;
        }

        /// <summary>Moves lane 0's window to 16 bytes before lane 1's when it still covers lane 0's bytes
        /// there.</summary>
        private static void Align(int[] sources, int[] windows)
        {
            int wanted = windows[1] - 16;
            if (wanted == windows[0])
                return;
            for (int b = 0; b < 16; b++)
            {
                int s = sources[b];
                if (s >= 0 && (s >= windows[0] && s < windows[0] + 16) && (s < wanted || s >= wanted + 16))
                    return;
            }

            windows[0] = wanted;
        }

        /// <summary>
        /// Reads: for each vector, 0xFE at the bytes that hold a bool of a block (at <paramref name="bools"/> of each
        /// <paramref name="size"/>-byte block), whose bits other than the lowest must all be clear; 0 elsewhere.
        /// </summary>
        public byte[] Bools(int vector, int[] bools, int size)
        {
            var mask = new byte[Width];
            if (vector >= Vectors)
                return mask;
            for (int b = 0; b < Width; b++)
            {
                int s = _sources[vector][b];
                if (s >= 0 && Array.IndexOf(bools, s % size) >= 0)
                    mask[b] = 0xFE;
            }

            return mask;
        }

        /// <summary>The shuffle indices of each vector's first and second load (Arm64 and 64-byte vectors: of both, in the
        /// first), or what the first keeps (<see cref="Cleared"/>).</summary>
        public TVector[] Masks<TVector>() where TVector : struct
        {
            var masks = new TVector[8];
            for (int i = 0; i < 8; i++)
                if (_masks[i] != null)
                    masks[i] = MemoryMarshal.Read<TVector>(_masks[i]);
            return masks;
        }

        /// <summary>
        /// A vector of the group <paramref name="at"/> bytes (a constant, as the windows are) after
        /// <paramref name="source"/>: its lanes from the windows at <paramref name="low"/> and <paramref name="high"/>,
        /// shuffled by <paramref name="a"/> or as <paramref name="move"/> says, and where they do not cover it from
        /// those at <paramref name="low2"/> and <paramref name="high2"/>, by <paramref name="b"/> (Arm64:
        /// <paramref name="a"/> picks from both).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static TVector Gather<TVector, TOps>(ref byte source, int at, int low, int high, int low2, int high2,
            TVector a, TVector b, int move)
            where TVector : struct
            where TOps : struct, INinoVectors<TVector>
        {
            var ops = default(TOps);
            if (low2 == None)
                return Apply<TVector, TOps>(Load<TVector, TOps>(ref source, at, low, high), a, move);
            if (AdvSimd.Arm64.IsSupported && typeof(TVector) == typeof(Vector128<byte>))
                return ops.ShuffleTwo(Load<TVector, TOps>(ref source, at, low, high),
                    Load<TVector, TOps>(ref source, at, low2, high2), a);
            return ops.Or(ops.Shuffle(Load<TVector, TOps>(ref source, at, low, high), a),
                ops.Shuffle(Load<TVector, TOps>(ref source, at, low2, high2), b));
        }

        /// <summary>A vector's one load with its bytes in their places: <paramref name="move"/>, a constant, says
        /// how.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static TVector Apply<TVector, TOps>(TVector value, TVector mask, int move)
            where TVector : struct
            where TOps : struct, INinoVectors<TVector> =>
            move == Whole ? value : move == Cleared ? default(TOps).And(value, mask) : default(TOps).Shuffle(value, mask);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static TVector Load<TVector, TOps>(ref byte source, int at, int low, int high)
            where TVector : struct
            where TOps : struct, INinoVectors<TVector>
        {
            if (typeof(TVector) == typeof(Vector128<byte>) || high == low + 16)
                return default(TOps).Load(ref Unsafe.Add(ref source, at + low), 0);
            var lanes = Load32(ref source, at, low, high);
            return Unsafe.As<Vector256<byte>, TVector>(ref lanes);
        }

        /// <summary>
        /// The 16 bytes at <paramref name="low"/> and at <paramref name="high"/> as lanes of one vector: on the 16-byte
        /// grid, a lane of each of two loads on the 32-byte grid (vperm2i128), loads the group's other vectors share;
        /// else the low lane of one load and the high lane of another, blended (vpblendd issues three or four a cycle,
        /// where vinserti128 issues once a cycle on Intel and Zen 3).
        /// </summary>
        // The immediates stay a switch: .NET 8 needs a constant when it imports the call.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector256<byte> Load32(ref byte source, int at, int low, int high)
        {
            if (!Avx2.IsSupported)
                return Vector256.Create(Vector128.LoadUnsafe(ref Unsafe.Add(ref source, at + low)),
                    Vector128.LoadUnsafe(ref Unsafe.Add(ref source, at + high)));
            if (!Paired(low, high))
                return Avx2.Blend(Vector256.LoadUnsafe(ref Unsafe.Add(ref source, at + low)).AsInt32(),
                    Vector256.LoadUnsafe(ref Unsafe.Add(ref source, at + high - 16)).AsInt32(), 0b11110000).AsByte();
            var lower = Vector256.LoadUnsafe(ref Unsafe.Add(ref source, at + (low & ~31)));
            var upper = Vector256.LoadUnsafe(ref Unsafe.Add(ref source, at + (high & ~31)));
            return ((low >> 4) & 1 | (high >> 4 & 1) << 1) switch
            {
                0 => Avx2.Permute2x128(lower, upper, 0x20),
                1 => Avx2.Permute2x128(lower, upper, 0x21),
                2 => Avx2.Permute2x128(lower, upper, 0x30),
                _ => Avx2.Permute2x128(lower, upper, 0x31)
            };
        }

        internal static int Gcd(int a, int b) => b == 0 ? a : Gcd(b, a % b);
    }
#endif
}
