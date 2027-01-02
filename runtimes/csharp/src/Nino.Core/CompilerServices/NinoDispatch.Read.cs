using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core.Internal;

namespace Nino.Core.CompilerServices
{
    public static partial class NinoDispatch
    {
        /// <summary>A table of exact types whose contiguous bodies can be copied into this base's slots.</summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public sealed class ReadMap<TBase> where TBase : class
        {
            internal readonly WriteMap Lookup;

            /// <summary>Builds an exact type table from proved layouts. Failed proofs remain on the generated path.</summary>
            public ReadMap((Type Type, int Id, int Copy)[] cases)
            {
                if (!WriteMap.UsesObjectHeader || !BitConverter.IsLittleEndian)
                    return;

                var known = new (Type Type, int Body, int Id)[cases.Length];
                int count = 0;
                foreach (var (type, id, copy) in cases)
                {
                    if (id != 0 && copy < 0 && BodyLength(copy) != 0 && type.IsSealed &&
                        typeof(TBase).IsAssignableFrom(type))
                        known[count++] = (type, copy, id);
                }
                if (count < 8)
                    return;

                Array.Resize(ref known, count);
                Lookup = new WriteMap(known);
                Enabled = true;
            }

            /// <summary>Whether enough cases have proved layouts for the table to be worth using.</summary>
            public bool Enabled { get; }
        }

        /// <summary>
        /// Tries the exact read table for a dense refill. Fresh, keyed and deep runs use the normal path. Deep is what
        /// the format defers (<see cref="NinoDepth.Inline"/>): a copied body opens no other, so it needs no stack.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryReadMappedRun<TBase, TCases>(ReadMap<TBase> map, in NinoRun run, ref Reader reader,
            int depth)
            where TBase : class
            where TCases : struct, INinoReadCases
        {
            if (!map.Enabled || run.Count == 0 || run.Key != NinoRun.NoKey || reader.Depth > NinoDepth.Inline - depth ||
                NinoRun.Value<TBase>(ref run.First) == null)
                return false;

            ReadMappedRun<TCases>(map.Lookup, ref run.First, run.Count, run.Stride, ref reader);
            return true;
        }

        // Out of line: inlined into the generated run, the three loops give its fresh reads their frame.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ReadMappedRun<TCases>(WriteMap table, ref byte slot, int count, nint stride,
            ref Reader reader)
            where TCases : struct, INinoReadCases
        {
            if (BodyLength(table.UniformPlan) == sizeof(int))
                ReadMappedRun<TCases>(table, ref slot, count, stride, ref reader, word: true, overlap: false);
            else if (NinoUnsafe.Is64Bit && table.OverlappingWords)
                ReadMappedRun<TCases>(table, ref slot, count, stride, ref reader, word: false, overlap: true);
            else
                ReadMappedRun<TCases>(table, ref slot, count, stride, ref reader, word: false, overlap: false);
        }

        // An item the table cannot copy takes a call, and what lives across a call gets only the registers a call
        // keeps, on x64 five. With the call inside the loop of copies, the cursor, the bytes left and the count were on
        // the stack, and each element waited for what the one before it had stored there. So that loop ends in front of
        // the call: the table, the slot, the stride, the count and the reader take those five, the end of the data is
        // loaded again behind it, the cursor goes in and comes back, and the rest is defined anew.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ReadMappedRun<TCases>(WriteMap table, ref byte slot, int count, nint stride,
            ref Reader reader, bool word, bool overlap)
            where TCases : struct, INinoReadCases
        {
            scoped ref byte cursor = ref reader.Peek();
            ref byte end = ref Unsafe.Add(ref cursor, reader.Remaining);
            while (true)
            {
                ref var first = ref table.Plans();
                nint offset = (table.UniformPlan >> 16) & 0x7FFF;
                nint available = Unsafe.ByteOffset(ref cursor, ref end);
                for (; count != 0; slot = ref Unsafe.Add(ref slot, stride), count--)
                {
                    object existing = NinoRun.Value<object>(ref slot);
                    if (existing == null)
                        break;
                    if (!WriteMap.TryFindSlot(ref first, CheckedHeader(existing), out nint at))
                        break;
                    ref var entry = ref Unsafe.AddByteOffset(ref first, at);
                    // Every entry of a read table is a proved copy (ReadMap), so a hit needs no test of its plan.
                    // The slot's type determines the candidate width independently of the input cursor.
                    // Compare the wire id before mutating the slot, even on a proved layout.
                    int plan = word ? sizeof(int) : entry.Body;
                    nint width = BodyLength(plan);
                    available -= sizeof(int) + width;
                    if (available < 0 || entry.Id != Unsafe.ReadUnaligned<int>(ref cursor))
                        break;
                    ref byte source = ref Unsafe.Add(ref cursor, sizeof(int));
                    if (word)
                        Unsafe.WriteUnaligned(ref Unsafe.Add(ref NinoObject.DataAnchor(existing), offset),
                            Unsafe.ReadUnaligned<int>(ref source));
                    else if (overlap)
                        NinoUnsafe.Copy8To16(ref CopySource(existing, plan), ref source, (uint)width);
                    else
                        CopyBody(ref CopySource(existing, plan), ref source, (uint)width);
                    cursor = ref Unsafe.Add(ref source, width);
                }
                if (count == 0)
                    break;

                cursor = ref ReadUnmapped<TCases>(ref cursor, (int)Unsafe.ByteOffset(ref cursor, ref end),
                    ref NinoRun.Slot<object>(ref slot), ref reader);
                slot = ref Unsafe.Add(ref slot, stride);
                count--;
            }
            reader.GiveCursor(ref cursor, (int)Unsafe.ByteOffset(ref cursor, ref end));
        }

        // An item the table cannot copy into its slot. Any case can come here, one that nests too, and its run has not
        // asked about the stack.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ref byte ReadUnmapped<TCases>(ref byte item, int available, ref object slot, ref Reader reader)
            where TCases : struct, INinoReadCases
        {
            if (available < default(TCases).SmallestItem || NinoObject.IsDeep(ref reader))
                return ref default(TCases).ReadOther(available, ref slot, ref reader);
            return ref default(TCases).ReadItem(ref item, available, ref slot, ref reader);
        }

        /// <summary>
        /// Reads a run of polymorphic values, each into its slot's object where that is of the item's type. The cursor
        /// stays in registers: a case makes or checks its object, fills it and steps over the item, and the reader
        /// follows behind the run. <paramref name="depth"/> is the most class bodies an item is known to open (a
        /// generated literal), compared with the inline depth once for all of them.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ReadRun<TBase, TCases>(in NinoRun run, ref Reader reader, int depth)
            where TBase : class
            where TCases : struct, INinoReadCases
        {
            // Every item leaves the reader at the depth it found, so one answer holds for the run.
            if (NinoObject.IsDeep(ref reader, depth))
                ReadDeepRun<TBase>(ref run.First, run.Count, run.Stride, run.Key, ref reader);
            else if (run.Key == NinoRun.NoKey)
                ReadItems<TCases, NoKeys>(ref run.First, run.Count, run.Stride, NinoRun.NoKey, ref reader);
            else
                ReadItems<TCases, Keys>(ref run.First, run.Count, run.Stride, run.Key, ref reader);
        }

        /// <summary>A run below the depth the generated cases may read at: the registry defers each body.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ReadDeepRun<TBase>(ref byte entry, int count, int stride, int key, ref Reader reader)
            where TBase : class
        {
            for (; count > 0; count--)
            {
                if (key != NinoRun.NoKey)
                    Unsafe.WriteUnaligned(ref NinoRun.KeyAddress(ref entry, key), reader.UnsafeRead<int>());
                NinoSubtypes<TBase>.DeserializeOther(reader.UnsafeRead<int>(), ref reader, ref NinoRun.Slot<TBase>(ref entry));
                entry = ref Unsafe.Add(ref entry, stride);
            }
        }

        // Whether each item starts with a key (NinoRun.Key), as a constant of the loop.
        private readonly struct Keys { }

        private readonly struct NoKeys { }

        // The JIT gives the cases of many types an inline budget only in the method that calls them: this loop is a
        // method of its own, not inlined into the generated code. It has no type parameter that is a class, so its code
        // is not shared and knows the cases. The run comes in registers: by reference it was stored and loaded again,
        // which a list of one or two values paid for each.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ReadItems<TCases, TKeys>(ref byte entry, int count, nint stride, int key, ref Reader reader)
            where TCases : struct, INinoReadCases
            where TKeys : struct
        {
            if (count == 0)
                return;
            // The entry to stop at instead of a count: read only, so where the registers run out (x64 keeps five across a
            // call) an entry costs a load, not a load and a store.
            ref byte last = ref Unsafe.Add(ref entry, (count - 1) * stride);
            int keySize = typeof(TKeys) == typeof(Keys) ? sizeof(int) : 0;
            scoped ref byte cursor = ref reader.Peek();
            // Its distance from the end, not a count beside it: one variable to step, and one register across the calls.
            ref byte end = ref Unsafe.Add(ref cursor, reader.Remaining);
            for (;;)
            {
                int available = (int)Unsafe.ByteOffset(ref cursor, ref end);
                if (available < keySize + default(TCases).SmallestItem)
                    goto LastItem;
                if (typeof(TKeys) == typeof(Keys))
                {
                    Unsafe.WriteUnaligned(ref NinoRun.KeyAddress(ref entry, key), Unsafe.ReadUnaligned<int>(ref cursor));
                    cursor = ref Unsafe.Add(ref cursor, keySize);
                    available -= keySize;
                }

                cursor = ref default(TCases).ReadItem(ref cursor, available, ref NinoRun.Slot<object>(ref entry), ref reader);
            Next:
                if (Unsafe.AreSame(ref entry, ref last))
                    break;
                entry = ref Unsafe.Add(ref entry, stride);
                continue;
                // Behind the loop, so that an item steps over nothing.
            LastItem:
                cursor = ref ReadLastItem<TCases>(available, ref entry, typeof(TKeys) == typeof(Keys) ? key : NinoRun.NoKey,
                    ref reader);
                goto Next;
            }
            reader.GiveCursor(ref cursor, (int)Unsafe.ByteOffset(ref cursor, ref end));
        }

        // An item near the end of the data: a null, which may be shorter than every body, or one that is cut off.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ref byte ReadLastItem<TCases>(int available, ref byte entry, int key, ref Reader reader)
            where TCases : struct, INinoReadCases
        {
            reader.UnsafeAdvance(reader.Remaining - available);
            if (key != NinoRun.NoKey)
                Unsafe.WriteUnaligned(ref NinoRun.KeyAddress(ref entry, key), reader.UnsafeRead<int>());
            return ref default(TCases).ReadOther(reader.Remaining, ref NinoRun.Slot<object>(ref entry), ref reader);
        }

        /// <summary>
        /// Generated cases of <see cref="INinoReadCases"/>: the item <paramref name="available"/> bytes before the end,
        /// which no case fits (a type they do not know, a slot holding another type, data that ends in it), read into
        /// <paramref name="slot"/> by the registry, which checks all of it. Returns the next item.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static ref byte ReadOther<TBase>(int available, ref object slot, ref Reader reader) where TBase : class
        {
            reader.UnsafeAdvance(reader.Remaining - available);
            NinoSubtypes<TBase>.DeserializeOther(reader.UnsafeRead<int>(), ref reader, ref Unsafe.As<object, TBase>(ref slot));
            return ref reader.Peek();
        }

        /// <summary>Reads the id and reports whether the generated switch's largest fixed prefix is also in bounds.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int ReadTypeId(ref Reader reader, int prefixSize, out bool prefixChecked)
        {
            prefixChecked = prefixSize != 0 && HasDispatchPrefix(ref reader, prefixSize);
            return prefixChecked ? ReadTypeIdUnchecked(ref reader) : reader.UnsafeRead<int>();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool HasDispatchPrefix(ref Reader reader, int prefixSize) =>
            (uint)reader.Remaining >= (ulong)(uint)prefixSize + sizeof(int);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int ReadTypeIdUnchecked(ref Reader reader) =>
            NinoUnsafe.Read<int>(ref reader.UnsafeAdvance(sizeof(int)));
    }
}
