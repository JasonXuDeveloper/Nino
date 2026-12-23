using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Nino.Core.Internal;

namespace Nino.Core.CompilerServices
{
    /// <summary>The exact types and type ids a generated run dispatch handles without the registry.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public interface INinoSubtypeCases<TBase> where TBase : class
    {
        /// <summary>Writes a known exact type at the cursor, or returns false without writing.</summary>
        bool TryWrite(TBase value, ref NinoWriteCursor cursor, ref Writer writer);

#if NET8_0_OR_GREATER
        bool HasRawPair => false;

        /// <summary>Writes a raw subtype together with its already bound raw key.</summary>
        bool TryWriteRawPair<TKey>(TBase value, ref byte key, ref NinoWriteCursor cursor, ref Writer writer)
            where TKey : struct => false;
#endif

        /// <summary>Writes a known exact type through the writer alone, for dense runs of non-raw bodies.</summary>
        bool TryWriteBody(TBase value, ref Writer writer) => false;

        /// <summary>Reads a known type id's body into its slot, or returns false without reading.</summary>
        bool TryRead(int id, ref Reader reader, ref TBase value, bool prefixChecked);

        /// <summary>Reads a fixed body whose layout was checked before the run, or returns -1 to leave the item.</summary>
        int TryReadRaw(int id, ref byte source, int available, ref TBase value) => -1;
    }

    /// <summary>Run dispatch over a generated base's exact subtype cases.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static class NinoDispatch
    {
        /// <summary>Immutable exact-type lookup for the write cases known to a generated dispatcher.</summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public sealed class WriteMap
        {
            // Only the generated owner's own types go here. A miss never adds a type or pins a plugin.
            private readonly (nint Handle, int Body, int Id)[] _entries;

#if NET8_0_OR_GREATER && !ENABLE_IL2CPP
            private static readonly bool UseHeader = ObjectTypes.CanProbeCoreClr(8) &&
                NinoObject.Header(new object()) == typeof(object).TypeHandle.Value;
#endif

            /// <summary>Builds the map on the first write that needs it.</summary>
            public WriteMap((Type Type, int Body, int Id)[] cases)
            {
                int capacity = 4;
                while (capacity / 4 < cases.Length)
                    capacity = checked(capacity * 2);
                var entries = new (nint Handle, int Body, int Id)[capacity];
                int mask = capacity - 1;
                foreach (var (type, body, id) in cases)
                {
                    nint handle = type.TypeHandle.Value;
                    int slot = Hash(handle) & mask;
                    while (entries[slot].Handle != 0)
                        slot = (slot + 1) & mask;
                    entries[slot] = (handle, body, id);
                }
                _entries = entries;
            }

            /// <summary>Returns the body ordinal and wire id, or body zero for an unknown exact type.</summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public (int Body, int Id) Find(object value)
            {
#if NET8_0_OR_GREATER && !ENABLE_IL2CPP
                nint handle = UseHeader ? NinoObject.Header(value) : value.GetType().TypeHandle.Value;
#else
                nint handle = value.GetType().TypeHandle.Value;
#endif
                var entries = _entries;
                int mask = entries.Length - 1;
                int slot = Hash(handle) & mask;
                while (true)
                {
                    ref var entry = ref entries[slot];
                    if (entry.Handle == handle)
                        return (entry.Body, entry.Id);
                    if (entry.Handle == 0)
                        return default;
                    slot = (slot + 1) & mask;
                }
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static int Hash(nint handle) =>
                (int)(((ulong)(nuint)handle * 0x9E3779B97F4A7C15UL) >> 32);
        }

        /// <summary>Writes a shallow run, optionally testing entries and outlining the unknown-subtype lookup.</summary>
        // The generated call supplies constants, keeping the key and in-use test out of the dense loop.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteRun<TBase, TCases>(NinoRun run, ref Writer writer, bool entries, bool outlineUnknown = false)
            where TBase : class
            where TCases : struct, INinoSubtypeCases<TBase> =>
            WriteRun<TBase, TCases, EncodedKey>(run, ref writer, entries, outlineUnknown);

        private readonly struct EncodedKey { }

        /// <summary>Writes an entry run whose exact subtype bodies each have a fixed wire width.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteRawBodyEntries<TBase, TCases>(NinoRun run, ref Writer writer)
            where TBase : class
            where TCases : struct, INinoSubtypeCases<TBase>
        {
            if (run.InUse == NinoRun.AllInUse)
            {
                int keySize = NinoRun.KeySize(run.Key);
                if (keySize == sizeof(int))
                {
                    WriteWordKeys<TBase, TCases, int>(run, ref writer);
                    return;
                }

                if (keySize == sizeof(long))
                {
                    WriteWordKeys<TBase, TCases, long>(run, ref writer);
                    return;
                }
            }

            WriteRun<TBase, TCases, EncodedKey>(run, ref writer, entries: true, outlineUnknown: true);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteWordKeys<TBase, TCases, TKey>(NinoRun run, ref Writer writer)
            where TBase : class
            where TCases : struct, INinoSubtypeCases<TBase>
            where TKey : struct =>
            WriteRun<TBase, TCases, TKey>(run, ref writer, entries: true, outlineUnknown: true);

        /// <summary>Writes a dense run whose cases each write a non-raw body through the writer.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteBodies<TBase, TCases>(scoped ref byte first, int count, nint stride, ref Writer writer)
            where TBase : class
            where TCases : struct, INinoSubtypeCases<TBase>
        {
            for (; count > 0; count--, first = ref Unsafe.Add(ref first, stride))
            {
                var value = NinoRun.Value<TBase>(ref first);
                if (value == null)
                    writer.UnsafeWrite(0);
                else if (!default(TCases).TryWriteBody(value, ref writer))
                    NinoWriteCursor.Other(value, ref writer);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WriteRun<TBase, TCases, TKey>(NinoRun run, ref Writer writer, bool entries, bool outlineUnknown)
            where TBase : class
            where TCases : struct, INinoSubtypeCases<TBase>
            where TKey : struct
        {
            ref byte entry = ref run.First;
            nint stride = run.Stride;
            nint keyOffset = run.Key >> 8;
            var cursor = new NinoWriteCursor(ref writer);
            for (int left = run.Count; left > 0; left--, entry = ref Unsafe.Add(ref entry, stride))
            {
                TBase value;
                if (typeof(TKey) == typeof(EncodedKey))
                {
                    if (entries)
                    {
                        if (NinoRun.Skips(ref entry, run.InUse))
                            continue;
                        NinoWriteCursor.Key(ref entry, run.Key, ref cursor, ref writer);
                    }
                    value = NinoRun.Value<TBase>(ref entry);
                }
                else
                {
                    value = NinoRun.Value<TBase>(ref entry);
                    ref byte key = ref Unsafe.Add(ref entry, keyOffset);
#if NET8_0_OR_GREATER
                    if (value != null && default(TCases).TryWriteRawPair<TKey>(value, ref key, ref cursor, ref writer))
                        continue;
#endif

                    WriteWord<TKey>(ref key, ref cursor, ref writer);
                }

                if (value == null)
                    NinoWriteCursor.Null(ref cursor, ref writer);
                else if (
#if NET8_0_OR_GREATER
                    (typeof(TKey) != typeof(EncodedKey) && default(TCases).HasRawPair) ||
#endif
                    !default(TCases).TryWrite(value, ref cursor, ref writer))
                    NinoWriteCursor.Other(value, ref cursor, ref writer, outlineUnknown);
            }

            cursor.Back(ref writer);
        }

        private readonly struct NoWalkKey { }
        private readonly struct ShallowNodes { }
        private readonly struct DeepNodes { }

        /// <summary>Feeds a node's value directly into the generated subtype cases.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int WriteNodes<TBase, TCases, TWalk>(TWalk walk, int count, int key, ref Writer writer)
            where TBase : class
            where TCases : struct, INinoSubtypeCases<TBase>
            where TWalk : struct, INinoNodeWalk
        {
            if (NinoObject.IsDeep(ref writer))
                return WriteDeepNodes<TBase, TCases, TWalk>(walk, count, key, ref writer);

            return NinoRun.KeySize(key) switch
            {
                0 => WriteNodes<TBase, TCases, TWalk, NoWalkKey, ShallowNodes>(walk, count, key, ref writer),
                4 => WriteWordNodes<TBase, TCases, TWalk, int>(walk, count, key, ref writer),
                8 => WriteWordNodes<TBase, TCases, TWalk, long>(walk, count, key, ref writer),
                _ => WriteWordNodes<TBase, TCases, TWalk, EncodedKey>(walk, count, key, ref writer)
            };
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int WriteWordNodes<TBase, TCases, TWalk, TKey>(TWalk walk, int count, int key, ref Writer writer)
            where TBase : class
            where TCases : struct, INinoSubtypeCases<TBase>
            where TWalk : struct, INinoNodeWalk
            where TKey : struct =>
            WriteNodes<TBase, TCases, TWalk, TKey, ShallowNodes>(walk, count, key, ref writer);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int WriteNodes<TBase, TCases, TWalk, TKey, TDepth>(TWalk walk, int count, int key,
            ref Writer writer)
            where TBase : class
            where TCases : struct, INinoSubtypeCases<TBase>
            where TWalk : struct, INinoNodeWalk
            where TKey : struct
            where TDepth : struct
        {
            int limit = count < 0 ? int.MaxValue : count;
            int left = limit;
            nint keyOffset = key >> 8;
            var cursor = new NinoWriteCursor(ref writer);
            for (; left != 0; left--)
            {
                ref byte slot = ref walk.TakeValue();
                if (Unsafe.IsNullRef(ref slot))
                    break;

                if (typeof(TKey) == typeof(EncodedKey))
                {
                    if (key != NinoRun.NoKey)
                        NinoWriteCursor.Key(ref walk.Key(ref slot, keyOffset), NinoRun.KeySize(key), ref cursor, ref writer);
                }
                else if (typeof(TKey) != typeof(NoWalkKey))
                {
                    WriteWord<TKey>(ref walk.Key(ref slot, keyOffset), ref cursor, ref writer);
                }

                TBase value = NinoRun.Value<TBase>(ref slot);
                if (value == null)
                    NinoWriteCursor.Null(ref cursor, ref writer);
                else if (typeof(TDepth) == typeof(DeepNodes) || !default(TCases).TryWrite(value, ref cursor, ref writer))
                    NinoWriteCursor.Other(value, ref cursor, ref writer, outline: true);
            }
            cursor.Back(ref writer);
            if (count >= 0 ? left != 0 || !Unsafe.IsNullRef(ref walk.TakeValue())
                : left == 0 && !Unsafe.IsNullRef(ref walk.TakeValue()))
                NinoThrow.ModifiedDuringWrite();
            return limit - left;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WriteWord<TKey>(ref byte key, ref NinoWriteCursor cursor, ref Writer writer) where TKey : struct
        {
            int size = Unsafe.SizeOf<TKey>();
            Unsafe.WriteUnaligned(ref cursor.Room(size, ref writer), Unsafe.ReadUnaligned<TKey>(ref key));
            cursor.Advance(size);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int WriteDeepNodes<TBase, TCases, TWalk>(TWalk walk, int count, int key, ref Writer writer)
            where TBase : class
            where TCases : struct, INinoSubtypeCases<TBase>
            where TWalk : struct, INinoNodeWalk =>
            WriteNodes<TBase, TCases, TWalk, EncodedKey, DeepNodes>(walk, count, key, ref writer);

        /// <summary>Reads a dense run of polymorphic values, reusing each slot in place.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ReadRun<TBase, TCases>(in NinoRun run, ref Reader reader, int prefixSize)
            where TBase : class
            where TCases : struct, INinoSubtypeCases<TBase>
        {
            if (run.Key != NinoRun.NoKey)
                ReadKeyedRun<TBase, TCases>(in run, ref reader, prefixSize);
            else
                ReadRun<TBase, TCases>(in run, ref reader, prefixSize, keyed: false);
        }

        /// <summary>Reads a raw run with the cursor local for the duration of its fixed bodies.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ReadRawRun<TBase, TCases>(in NinoRun run, ref Reader reader, bool checkedLayouts)
            where TBase : class
            where TCases : struct, INinoSubtypeCases<TBase>
        {
            if (checkedLayouts && run.Key == NinoRun.NoKey && !NinoObject.IsDeep(ref reader))
                ReadRun<TBase, TCases>(in run, ref reader, 0, keyed: false, raw: true);
            else
                ReadRun<TBase, TCases>(in run, ref reader, 0);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ReadKeyedRun<TBase, TCases>(in NinoRun run, ref Reader reader, int prefixSize)
            where TBase : class
            where TCases : struct, INinoSubtypeCases<TBase> =>
            ReadRun<TBase, TCases>(in run, ref reader, prefixSize, keyed: true);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ReadRun<TBase, TCases>(in NinoRun run, ref Reader reader, int prefixSize, bool keyed, bool raw = false)
            where TBase : class
            where TCases : struct, INinoSubtypeCases<TBase>
        {
            ref byte entry = ref run.First;
            nint stride = run.Stride;
            int key = run.Key;
            // A successful subtype body returns at the depth at which it was entered.
            bool shallow = raw || !NinoObject.IsDeep(ref reader);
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
            if (!default(TCases).TryRead(id, ref reader, ref value, prefixChecked: false))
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
