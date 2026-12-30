using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Nino.Immutable
{
    /// <summary>
    /// An item to go into a hash tree: its key's hash and its place among the items, as one number, so that entries are
    /// put in order without moving the items.
    /// </summary>
    internal readonly struct HashEntry
    {
        private readonly long _number;

        public HashEntry(int hash, int index) => _number = (long)hash << 32 | (uint)index;

        public int Hash => (int)(_number >> 32);

        public int Index => (int)_number;

        /// <summary>
        /// Sorts <paramref name="count"/> entries, numbered as they come, by their hashes and then their numbers. A few
        /// by insertion; more by eight bits a pass, into <paramref name="scratch"/> or back, beginning with as many of the
        /// highest bits that differ as leave few hashes together, which insertion then puts in order. Where that would
        /// take long (hashes close to each other, or chosen to be) the passes go over all bits instead, so the time never
        /// grows faster than the count.
        /// </summary>
        public static void Sort(ref HashEntry entries, int count, ref HashEntry scratch)
        {
            if (count <= 32)
            {
                Insert(ref entries, count, moves: int.MaxValue);
                return;
            }

            int falling = 1;
            while (falling < count && Unsafe.Add(ref entries, falling).Hash < Unsafe.Add(ref entries, falling - 1).Hash)
                falling++;
            if (falling == count)
            {
                MemoryMarshal.CreateSpan(ref entries, count).Reverse();
                return;
            }

            int differing = 0, bits = 0;
            for (int i = 1; i < count; i++)
                differing |= Unsafe.Add(ref entries, i).Hash ^ entries.Hash;
            for (; differing != 0; differing = (int)((uint)differing >> 1))
                bits++;

            int passes = count <= 192 ? 1 : count <= 1 << 16 ? 2 : 3;
            for (int low = Math.Max(0, bits - passes * 8);; low = 0)
            {
                ref HashEntry from = ref entries;
                ref HashEntry to = ref scratch;
                for (int shift = low; shift < bits; shift += 8)
                {
                    Distribute(ref from, count, shift, ref to);
                    ref HashEntry sorted = ref to;
                    to = ref from;
                    from = ref sorted;
                }

                if (!Unsafe.AreSame(ref from, ref entries))
                    MemoryMarshal.CreateReadOnlySpan(ref from, count).CopyTo(MemoryMarshal.CreateSpan(ref entries, count));
                if (low == 0 || Insert(ref entries, count, moves: 8L * count))
                    return;
            }
        }

        // One pass: the entries by eight bits of their hashes, in the order they have where those are the same.
        private static void Distribute(ref HashEntry from, int count, int shift, ref HashEntry to)
        {
            Span<int> table = stackalloc int[256];
            table.Clear();
            ref int places = ref MemoryMarshal.GetReference(table);
            for (int i = 0; i < count; i++)
                Unsafe.Add(ref places, Unsafe.Add(ref from, i).Digit(shift))++;
            for (int i = 0, next = 0; i < 256; i++)
            {
                int here = next;
                next += Unsafe.Add(ref places, i);
                Unsafe.Add(ref places, i) = here;
            }

            for (int i = 0; i < count; i++)
            {
                var entry = Unsafe.Add(ref from, i);
                Unsafe.Add(ref to, Unsafe.Add(ref places, entry.Digit(shift))++) = entry;
            }
        }

        // The hash with its sign turned around, so that the negative ones come first.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int Digit(int shift) => (int)((uint)(Hash ^ int.MinValue) >> shift & 255);

        // An insertion sort; false once it has moved more entries than it may.
        private static bool Insert(ref HashEntry entries, int count, long moves)
        {
            for (int i = 1; i < count && moves >= 0; i++)
            {
                var entry = Unsafe.Add(ref entries, i);
                int at = i;
                for (; at > 0 && Unsafe.Add(ref entries, at - 1)._number > entry._number; at--)
                    Unsafe.Add(ref entries, at) = Unsafe.Add(ref entries, at - 1);
                Unsafe.Add(ref entries, at) = entry;
                moves -= i - at;
            }

            return moves >= 0;
        }
    }
}
