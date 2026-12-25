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
            internal readonly WriteMap.Table Lookup;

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
                Lookup = new WriteMap(known).Lookup;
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
        public static bool TryReadMappedRun<TBase, TCases>(ReadMap<TBase> map, in NinoRun run, ref Reader reader)
            where TBase : class
            where TCases : struct, INinoSubtypeCases<TBase>
        {
            if (!map.Enabled || run.Count == 0 || run.Key != NinoRun.NoKey || reader.Depth >= NinoDepth.Inline ||
                NinoRun.Value<TBase>(ref run.First) == null)
                return false;

            ReadMappedRun<TBase, TCases>(map, in run, ref reader);
            return true;
        }

        // Out of line: inlined into the generated run, the three loops give its fresh reads their frame.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ReadMappedRun<TBase, TCases>(ReadMap<TBase> map, in NinoRun run, ref Reader reader)
            where TBase : class
            where TCases : struct, INinoSubtypeCases<TBase>
        {
            if (BodyLength(map.Lookup.UniformPlan) == sizeof(int))
                ReadMappedRun<TBase, TCases>(in map.Lookup, in run, ref reader, word: true, overlap: false);
            else if (NinoUnsafe.Is64Bit && map.Lookup.OverlappingWords)
                ReadMappedRun<TBase, TCases>(in map.Lookup, in run, ref reader, word: false, overlap: true);
            else
                ReadMappedRun<TBase, TCases>(in map.Lookup, in run, ref reader, word: false, overlap: false);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ReadMappedRun<TBase, TCases>(in WriteMap.Table table, in NinoRun run, ref Reader reader,
            bool word, bool overlap)
            where TBase : class
            where TCases : struct, INinoSubtypeCases<TBase>
        {
            ref var first = ref table.First();
            ref byte slot = ref run.First;
            nint stride = run.Stride;
            ref byte cursor = ref reader.Peek();
            int available = reader.Remaining;
            int offset = (table.UniformPlan >> 16) & 0x7FFF;
            for (int left = run.Count; left > 0; left--, slot = ref Unsafe.Add(ref slot, stride))
            {
                ref TBase value = ref NinoRun.Slot<TBase>(ref slot);
                TBase existing = value;
                if (existing != null)
                {
                    // The slot's type determines the candidate width independently of the input cursor.
                    // Compare the wire id before mutating the slot, even on a proved layout.
                    var hit = table.Find(ref first, CheckedHeader(existing));
                    int width = word ? sizeof(int) : BodyLength(hit.Body);
                    int consumed = sizeof(int) + width;
                    if (hit.Body < 0 && available >= consumed && Unsafe.ReadUnaligned<int>(ref cursor) == hit.Id)
                    {
                        ref byte source = ref Unsafe.Add(ref cursor, sizeof(int));
                        if (word)
                            Unsafe.WriteUnaligned(ref Unsafe.Add(ref NinoObject.DataAnchor(existing), offset),
                                Unsafe.ReadUnaligned<int>(ref source));
                        else
                        {
                            ref byte target = ref CopySource(existing, hit.Body);
                            if (overlap)
                                NinoUnsafe.Copy8To16(ref target, ref source, (uint)width);
                            else
                                NinoUnsafe.Copy(ref target, ref source, (uint)width);
                        }
                        cursor = ref Unsafe.Add(ref cursor, consumed);
                        available -= consumed;
                        continue;
                    }
                }

                reader.UnsafeAdvance(reader.Remaining - available);
                ReadRawFallback<TBase, TCases>(ref reader, ref value);
                cursor = ref reader.Peek();
                available = reader.Remaining;
            }
            reader.UnsafeAdvance(reader.Remaining - available);
        }

        /// <summary>Reads a dense run of polymorphic values, reusing each slot in place.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ReadRun<TBase, TCases>(in NinoRun run, ref Reader reader, int prefixSize)
            where TBase : class
            where TCases : struct, INinoSubtypeCases<TBase>
        {
            if (run.Key != NinoRun.NoKey)
                ReadKeyedRun<TBase, TCases>(in run, ref reader, prefixSize);
            else
                ReadBodyRun<TBase, TCases>(in run, ref reader, prefixSize, keyed: false);
        }

        /// <summary>
        /// Reads a raw run with the cursor local for the duration of its fixed bodies, when
        /// <paramref name="checkedLayouts"/> says that the cases fit the layouts of their types.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ReadRawRun<TBase, TCases>(in NinoRun run, ref Reader reader, bool checkedLayouts)
            where TBase : class
            where TCases : struct, INinoSubtypeCases<TBase>
        {
            if (run.Key != NinoRun.NoKey)
                ReadKeyedRun<TBase, TCases>(in run, ref reader, 0);
            // Every case is a fixed body, which opens no other, so only the format's depth counts here, not the stack.
            // Any other type goes to the registry, which asks about the stack.
            else if (reader.Depth >= NinoDepth.Inline)
                ReadRun<TBase, TCases>(in run, ref reader, 0, keyed: false, shallow: false);
            else if (checkedLayouts)
                ReadRun<TBase, TCases>(in run, ref reader, 0, keyed: false, raw: true);
            else
                ReadRun<TBase, TCases>(in run, ref reader, 0, keyed: false);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ReadKeyedRun<TBase, TCases>(in NinoRun run, ref Reader reader, int prefixSize)
            where TBase : class
            where TCases : struct, INinoSubtypeCases<TBase> =>
            ReadBodyRun<TBase, TCases>(in run, ref reader, prefixSize, keyed: true);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ReadBodyRun<TBase, TCases>(in NinoRun run, ref Reader reader, int prefixSize, bool keyed)
            where TBase : class
            where TCases : struct, INinoSubtypeCases<TBase>
        {
            // Each successful body restores its entry depth. Deep runs need the registry from the first slot.
            if (!NinoObject.IsDeep(ref reader))
                ReadRun<TBase, TCases>(in run, ref reader, prefixSize, keyed);
            else
                ReadRun<TBase, TCases>(in run, ref reader, 0, keyed, shallow: false);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ReadRun<TBase, TCases>(in NinoRun run, ref Reader reader, int prefixSize, bool keyed, bool raw = false, bool shallow = true)
            where TBase : class
            where TCases : struct, INinoSubtypeCases<TBase>
        {
            ref byte entry = ref run.First;
            nint stride = run.Stride;
            int key = run.Key;
            ref byte cursor = ref (raw ? ref reader.Peek() : ref Unsafe.NullRef<byte>());
            int available = raw ? reader.Remaining : 0;
            for (int left = run.Count; left > 0; left--)
            {
                ref TBase value = ref NinoRun.Slot<TBase>(ref entry);
                ref byte current = ref entry;
                // Import the advance before the cases can exhaust the JIT's locals budget.
                entry = ref Unsafe.Add(ref entry, stride);
                if (raw)
                {
                    if (available >= sizeof(int))
                    {
                        int type = NinoUnsafe.Read<int>(ref cursor);
                        int read = default(TCases).TryReadRaw(type, ref Unsafe.Add(ref cursor, sizeof(int)),
                            available - sizeof(int), ref value);
                        if (read >= 0)
                        {
                            int consumed = sizeof(int) + read;
                            cursor = ref Unsafe.Add(ref cursor, consumed);
                            available -= consumed;
                            continue;
                        }
                    }

                    reader.UnsafeAdvance(reader.Remaining - available);
                    ReadRawFallback<TBase, TCases>(ref reader, ref value);
                    cursor = ref reader.Peek();
                    available = reader.Remaining;
                    continue;
                }

                int id;
                bool prefixChecked;
                if (keyed)
                    id = ReadKeyAndTypeId(ref current, key, ref reader, prefixSize, out prefixChecked);
                else
                    id = ReadTypeId(ref reader, prefixSize, out prefixChecked);
                if (!shallow || !default(TCases).TryRead(id, ref reader, ref value, prefixChecked))
                    NinoSubtypes<TBase>.DeserializeOther(id, ref reader, ref value);
            }
            if (raw)
                reader.UnsafeAdvance(reader.Remaining - available);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ReadRawFallback<TBase, TCases>(ref Reader reader, ref TBase value)
            where TBase : class
            where TCases : struct, INinoSubtypeCases<TBase>
        {
            int id = reader.UnsafeRead<int>();
            // Any case can come here, one that nests too, and its run has not asked about the stack.
            if (NinoObject.IsDeep(ref reader) ||
                !default(TCases).TryRead(id, ref reader, ref value, prefixChecked: false))
                NinoSubtypes<TBase>.DeserializeOther(id, ref reader, ref value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int ReadKeyAndTypeId(ref byte entry, int key, ref Reader reader, int prefixSize,
            out bool prefixChecked)
        {
            prefixChecked = prefixSize != 0 && HasDispatchPrefix(ref reader, prefixSize + sizeof(int));
            ref byte pair = ref reader.ReadDispatchPrefix(2 * sizeof(int), prefixChecked);
            Unsafe.WriteUnaligned(ref NinoRun.KeyAddress(ref entry, key), Unsafe.ReadUnaligned<int>(ref pair));
            return NinoUnsafe.Read<int>(ref Unsafe.Add(ref pair, sizeof(int)));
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
