using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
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

        /// <summary>Writes the known body ordinal when its raw copy plan is unavailable.</summary>
        bool TryWriteMappedBody(int body, TBase value, ref NinoWriteCursor cursor, ref Writer writer) => false;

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
            private const ulong FirstMultiplier = 0x9E3779B97F4A7C15UL;
            private const int PerfectHashAttempts = 64;

#if NET8_0_OR_GREATER && !ENABLE_IL2CPP
            /// <summary>Whether the validated CoreCLR header can stand in for a runtime type handle.</summary>
            public static readonly bool UsesObjectHeader = ObjectTypes.CanProbeCoreClr(8) &&
                NinoObject.Header(new object()) == typeof(object).TypeHandle.Value;
#else
            /// <summary>Whether the validated CoreCLR header can stand in for a runtime type handle.</summary>
            public static readonly bool UsesObjectHeader;
#endif

            /// <summary>The immutable lookup state, which a run can take once before its loop.</summary>
            public Table Lookup { get; }

            /// <summary>Builds the map on the first write that needs it.</summary>
            public WriteMap((Type Type, int Body, int Id)[] cases)
            {
                int capacity = 4;
                int shift = 62;
                while (capacity / 2 < cases.Length)
                {
                    capacity = checked(capacity * 2);
                    shift--;
                }

                // The table owns only handles of types already named by the generated owner.
                // In particular, no miss can publish a handle for a plugin.
                var entries = new (nint Handle, int Body, int Id)[capacity];
                var known = new (nint Handle, int Body, int Id)[cases.Length];
                int uniformPlan = cases.Length != 0 && cases[0].Body < 0 ? cases[0].Body : 0;
                bool overlap = false, otherWidth = false;
                for (int i = 0; i < cases.Length; i++)
                {
                    known[i] = (cases[i].Type.TypeHandle.Value, cases[i].Body, cases[i].Id);
                    int width = BodyLength(cases[i].Body);
                    if (cases[i].Body != uniformPlan)
                        uniformPlan = 0;
                    if (cases[i].Body < 0 && width is >= 8 and <= 16)
                        overlap = true;
                    else if (cases[i].Body < 0)
                        otherWidth = true;
                }

                // Small tables can usually use one probe for every hit. Bound startup work
                // and keep the same storage and exact identity checks if no multiplier fits.
                if (capacity <= 1024)
                {
                    ulong multiplier = FirstMultiplier;
                    for (int size = 0; size < 2; size++)
                    {
                        for (int attempt = 0; attempt < PerfectHashAttempts; attempt++)
                        {
                            if (TryPlace(entries, known, multiplier, shift))
                            {
                                Lookup = new Table(entries, multiplier, shift, probes: false, uniformPlan, overlap && !otherWidth);
                                return;
                            }
                            Array.Clear(entries, 0, entries.Length);
                            multiplier = unchecked(multiplier + 0xD1B54A32D192ED02UL);
                        }
                        if (size == 0)
                        {
                            capacity *= 2;
                            shift--;
                            entries = new (nint Handle, int Body, int Id)[capacity];
                        }
                    }
                }

                int mask = capacity - 1;
                foreach (var entry in known)
                {
                    int slot = Hash(entry.Handle, FirstMultiplier, shift) & mask;
                    while (entries[slot].Handle != 0)
                        slot = (slot + 1) & mask;
                    entries[slot] = entry;
                }
                Lookup = new Table(entries, FirstMultiplier, shift, probes: true, uniformPlan: 0, overlap && !otherWidth);
            }

            private static bool TryPlace((nint Handle, int Body, int Id)[] entries,
                (nint Handle, int Body, int Id)[] known, ulong multiplier, int shift)
            {
                foreach (var entry in known)
                {
                    int slot = Hash(entry.Handle, multiplier, shift) & (entries.Length - 1);
                    if (entries[slot].Handle != 0)
                        return false;
                    entries[slot] = entry;
                }
                return true;
            }

            /// <summary>Returns the body ordinal and wire id, or body zero for an unknown exact type.</summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public (int Body, int Id) Find(object value) => Lookup.Find(value);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static int Hash(nint handle, ulong multiplier, int shift) =>
                (int)(unchecked((ulong)(nuint)handle * multiplier) >> shift);

            /// <summary>A read-only view of the exact-type write table.</summary>
            [EditorBrowsable(EditorBrowsableState.Never)]
            public readonly struct Table
            {
                private readonly (nint Handle, int Body, int Id)[] _entries;
                private readonly ulong _multiplier;
                private readonly int _shift;
                private readonly int _mask;
                private readonly bool _probes;
                internal readonly int UniformPlan;
                internal readonly bool OverlappingWords;

                internal Table((nint Handle, int Body, int Id)[] entries, ulong multiplier, int shift, bool probes,
                    int uniformPlan, bool overlappingWords)
                {
                    _entries = entries;
                    _multiplier = multiplier;
                    _shift = shift;
                    _mask = entries.Length - 1;
                    _probes = probes;
                    UniformPlan = uniformPlan;
                    OverlappingWords = overlappingWords;
                }

                /// <summary>Returns the body and id of a non-null value, or zeroes on an exact-type miss.</summary>
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                public (int Body, int Id) Find(object value) => Find(value, UsesObjectHeader);

                /// <summary>Looks up a non-null value. Only pass true after checking <see cref="UsesObjectHeader"/>.</summary>
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                public (int Body, int Id) Find(object value, bool useObjectHeader)
                {
#if NET8_0_OR_GREATER && !ENABLE_IL2CPP
                    nint handle = useObjectHeader ? NinoObject.Header(value) : value.GetType().TypeHandle.Value;
#else
                    nint handle = value.GetType().TypeHandle.Value;
#endif
                    return Find(ref First(), handle);
                }

                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                internal (int Body, int Id) Find(ref (nint Handle, int Body, int Id) first, nint handle)
                {
                    // The mask is from this immutable power-of-two array.
                    int slot = Hash(handle, _multiplier, _shift) & _mask;
                    ref var entry = ref Unsafe.Add(ref first, (nint)(uint)slot);
                    if (entry.Handle == handle)
                        return (entry.Body, entry.Id);
                    return _probes && entry.Handle != 0 ? Probe(ref first, handle, slot, _mask) : default;
                }

                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                internal bool MatchPair(ref (nint Handle, int Body, int Id) first, object left, object right,
                    out int a, out int b)
                {
                    nint lhs = NinoObject.Header(left), rhs = NinoObject.Header(right);
                    ref var x = ref Unsafe.Add(ref first, (nint)(uint)(Hash(lhs, _multiplier, _shift) & _mask));
                    ref var y = ref Unsafe.Add(ref first, (nint)(uint)(Hash(rhs, _multiplier, _shift) & _mask));
                    a = x.Id;
                    b = y.Id;
                    nint xMismatch = x.Handle ^ lhs;
                    nint yMismatch = y.Handle ^ rhs;
                    return (xMismatch | yMismatch) == 0 || ClearPairMisses(xMismatch, yMismatch, ref a, ref b);
                }

                [MethodImpl(MethodImplOptions.NoInlining)]
                private static bool ClearPairMisses(nint aMismatch, nint bMismatch,
                    ref int a, ref int b)
                {
                    if (aMismatch != 0)
                        a = default;
                    if (bMismatch != 0)
                        b = default;
                    return false;
                }

                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                internal ref (nint Handle, int Body, int Id) First()
                {
#if NET8_0_OR_GREATER
                    return ref MemoryMarshal.GetArrayDataReference(_entries);
#else
                    return ref MemoryMarshal.GetReference(_entries.AsSpan());
#endif
                }

                [MethodImpl(MethodImplOptions.NoInlining)]
                private static (int Body, int Id) Probe(ref (nint Handle, int Body, int Id) first,
                    nint handle, int slot, int mask)
                {
                    while (true)
                    {
                        slot = (slot + 1) & mask;
                        ref var entry = ref Unsafe.Add(ref first, (nint)(uint)slot);
                        if (entry.Handle == handle)
                            return (entry.Body, entry.Id);
                        if (entry.Handle == 0)
                            return default;
                    }
                }
            }
        }

        /// <summary>Encodes the measured start and size of a proven contiguous body, or returns zero.</summary>
        public static int EncodeCopyPlan<TField>(object value, in TField first, int size)
        {
            nint offset = Unsafe.ByteOffset(ref NinoObject.DataAnchor(value),
                ref Unsafe.As<TField, byte>(ref Unsafe.AsRef(in first)));
            if (unchecked((nuint)offset) > 0x7FFF || size <= 0 || size > ushort.MaxValue)
                return 0;
            return int.MinValue | ((int)offset << 16) | size;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int BodyLength(int plan) => plan & ushort.MaxValue;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ref byte CopySource(object value, int plan) =>
            ref Unsafe.Add(ref NinoObject.DataAnchor(value), (plan >> 16) & 0x7FFF);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int CopyWidth(int plan) => sizeof(int) + BodyLength(plan);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WriteCopy(object value, int id, int plan, int width, ref byte destination)
        {
            ref byte source = ref CopySource(value, plan);
            if (width == sizeof(int))
            {
                uint word = Unsafe.ReadUnaligned<uint>(ref source);
                uint tag = unchecked((uint)id);
                NinoUnsafe.Write(ref destination, BitConverter.IsLittleEndian ? tag | ((ulong)word << 32) : ((ulong)tag << 32) | word);
                return;
            }
            NinoUnsafe.Write(ref destination, id);
            NinoUnsafe.Copy(ref Unsafe.Add(ref destination, sizeof(int)), ref source, (uint)width);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WriteOverlappingWords(object value, int id, int plan, int width, ref byte destination)
        {
            NinoUnsafe.Write(ref destination, id);
            NinoUnsafe.Copy8To16(ref Unsafe.Add(ref destination, sizeof(int)), ref CopySource(value, plan), (uint)width);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ulong PackFourBytes(object value, int id, int offset)
        {
            uint payload = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref NinoObject.DataAnchor(value), offset));
            uint tag = unchecked((uint)id);
            return BitConverter.IsLittleEndian ? tag | ((ulong)payload << 32) : ((ulong)tag << 32) | payload;
        }

        /// <summary>Writes a checked contiguous body, or reports that its generated body is needed.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryWriteMappedCopy(object value, (int Body, int Id) known, ref NinoWriteCursor cursor,
            ref Writer writer)
        {
            if (known.Body >= 0)
                return false;
            WriteCopy(value, known.Id, known.Body, BodyLength(known.Body),
                ref NinoWriteCursor.Reserve(CopyWidth(known.Body), ref cursor, ref writer));
            return true;
        }

        /// <summary>Writes a dense run using one reservation for a group of checked copy plans.</summary>
        public static void WriteMappedRun<TBase, TCases>(WriteMap.Table table, NinoRun run, ref Writer writer)
            where TBase : class
            where TCases : struct, INinoSubtypeCases<TBase>
        {
            if (WriteMap.UsesObjectHeader && table.UniformPlan < 0 && BodyLength(table.UniformPlan) == sizeof(int))
                WriteMappedRun<TBase, TCases, int>(table, run, ref writer, true);
            else if (WriteMap.UsesObjectHeader && NinoUnsafe.Is64Bit && table.OverlappingWords)
                WriteMappedRun<TBase, TCases, OverlappingWidth>(table, run, ref writer, true);
            else if (WriteMap.UsesObjectHeader)
                WriteMappedRun<TBase, TCases, VariableWidth>(table, run, ref writer, true);
            else
                WriteMappedRun<TBase, TCases, VariableWidth>(table, run, ref writer, false);
        }

        private readonly struct VariableWidth { }
        private readonly struct OverlappingWidth { }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WriteMappedRun<TBase, TCases, TWidth>(WriteMap.Table table, NinoRun run, ref Writer writer, bool header)
            where TBase : class
            where TCases : struct, INinoSubtypeCases<TBase>
        {
            ref var first = ref table.First();
            ref byte item = ref run.First;
            nint stride = run.Stride;
            int remaining = run.Count;
            var cursor = new NinoWriteCursor(ref writer);
            int uniformPlan = table.UniformPlan;
            int uniformOffset = (uniformPlan >> 16) & 0x7FFF;
            for (; remaining >= 2; remaining -= 2)
            {
                TBase left = NinoRun.Value<TBase>(ref item);
                TBase right = NinoRun.Value<TBase>(ref Unsafe.Add(ref item, stride));
                item = ref Unsafe.Add(ref item, stride * 2);
                if (typeof(TWidth) == typeof(int))
                {
                    if (left != null && right != null)
                    {
                        if (table.MatchPair(ref first, left, right, out var exactLeft, out var exactRight))
                        {
                            ref byte pair = ref NinoWriteCursor.Reserve(2 * (sizeof(int) + sizeof(int)), ref cursor, ref writer);
                            NinoUnsafe.Write(ref pair, PackFourBytes(left, exactLeft, uniformOffset));
                            NinoUnsafe.Write(ref pair, sizeof(ulong), PackFourBytes(right, exactRight, uniformOffset));
                        }
                        else
                        {
                            WriteMappedOne<TBase, TCases>(left, (exactLeft == 0 ? 0 : uniformPlan, exactLeft), ref cursor, ref writer);
                            WriteMappedOne<TBase, TCases>(right, (exactRight == 0 ? 0 : uniformPlan, exactRight), ref cursor, ref writer);
                        }
                    }
                    else
                        WriteMappedPairSlow<TBase, TCases>(left, right, table, ref first, ref cursor, ref writer);
                    continue;
                }
                var a = Resolve(table, ref first, left, header);
                var b = Resolve(table, ref first, right, header);
                if ((a.Body & b.Body) < 0)
                {
                    int width = CopyWidth(a.Body);
                    ref byte block = ref NinoWriteCursor.Reserve(width + CopyWidth(b.Body), ref cursor, ref writer);
                    if (typeof(TWidth) == typeof(OverlappingWidth))
                    {
                        WriteOverlappingWords(left, a.Id, a.Body, width - sizeof(int), ref block);
                        WriteOverlappingWords(right, b.Id, b.Body, BodyLength(b.Body), ref Unsafe.Add(ref block, width));
                    }
                    else
                    {
                        WriteCopy(left, a.Id, a.Body, width - sizeof(int), ref block);
                        WriteCopy(right, b.Id, b.Body, BodyLength(b.Body), ref Unsafe.Add(ref block, width));
                    }
                }
                else
                {
                    WriteMappedOne<TBase, TCases>(left, a, ref cursor, ref writer);
                    WriteMappedOne<TBase, TCases>(right, b, ref cursor, ref writer);
                }
            }
            if (remaining != 0)
            {
                TBase value = NinoRun.Value<TBase>(ref item);
                WriteMappedOne<TBase, TCases>(value, Resolve(table, ref first, value, header), ref cursor, ref writer);
            }
            cursor.Back(ref writer);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteMappedPairSlow<TBase, TCases>(TBase left, TBase right, WriteMap.Table table,
            ref (nint Handle, int Body, int Id) first, ref NinoWriteCursor cursor, ref Writer writer)
            where TBase : class
            where TCases : struct, INinoSubtypeCases<TBase>
        {
            WriteMappedOne<TBase, TCases>(left, Resolve(table, ref first, left, true), ref cursor, ref writer);
            WriteMappedOne<TBase, TCases>(right, Resolve(table, ref first, right, true), ref cursor, ref writer);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static (int Body, int Id) Resolve(WriteMap.Table table, ref (nint Handle, int Body, int Id) first,
            object value, bool header) =>
            value == null ? default : table.Find(ref first, header ? NinoObject.Header(value) : value.GetType().TypeHandle.Value);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteMappedOne<TBase, TCases>(TBase value, (int Body, int Id) known,
            ref NinoWriteCursor cursor, ref Writer writer)
            where TBase : class
            where TCases : struct, INinoSubtypeCases<TBase>
        {
            if (value == null)
                NinoWriteCursor.Null(ref cursor, ref writer);
            else if (!TryWriteMappedCopy(value, known, ref cursor, ref writer) &&
                !default(TCases).TryWriteMappedBody(known.Body, value, ref cursor, ref writer))
                NinoWriteCursor.Other(value, ref cursor, ref writer, outline: true);
        }

        /// <summary>Writes a shallow run, optionally testing entries and outlining the unknown-subtype lookup.</summary>
        // The generated call supplies constants, keeping the key and in-use test out of the dense loop.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteRun<TBase, TCases>(NinoRun run, ref Writer writer, bool entries, bool outlineUnknown = false)
            where TBase : class
            where TCases : struct, INinoSubtypeCases<TBase> =>
            WriteRun<TBase, TCases, EncodedKey>(default, run, ref writer, entries, outlineUnknown);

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

            WriteRun<TBase, TCases, EncodedKey>(default, run, ref writer, entries: true, outlineUnknown: true);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteWordKeys<TBase, TCases, TKey>(NinoRun run, ref Writer writer)
            where TBase : class
            where TCases : struct, INinoSubtypeCases<TBase>
            where TKey : struct =>
            WriteRun<TBase, TCases, TKey>(default, run, ref writer, entries: true, outlineUnknown: true);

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
        private static void WriteRun<TBase, TCases, TKey>(TCases cases, NinoRun run, ref Writer writer, bool entries, bool outlineUnknown)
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
                    if (value != null && cases.TryWriteRawPair<TKey>(value, ref key, ref cursor, ref writer))
                        continue;
#endif

                    WriteWord<TKey>(ref key, ref cursor, ref writer);
                }

                if (value == null)
                    NinoWriteCursor.Null(ref cursor, ref writer);
                else if (
#if NET8_0_OR_GREATER
                    (typeof(TKey) != typeof(EncodedKey) && cases.HasRawPair) ||
#endif
                    !cases.TryWrite(value, ref cursor, ref writer))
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

        /// <summary>A table of exact ids whose contiguous bodies can be copied into this base's slots.</summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public sealed class ReadMap<TBase> where TBase : class
        {
            private static readonly (int Id, int Plan, nint Handle)[] Empty = new (int, int, nint)[1];

            private readonly (int Id, int Plan, nint Handle)[] _entries = Empty;
            private readonly int _mask;
            private readonly ulong _multiplier;
            private readonly int _shift;

            internal readonly int UniformWidth;
            internal readonly int Count;
            internal readonly bool CanAllocate;

            /// <summary>Builds an exact id table from proved layouts. Failed proofs remain on the generated path.</summary>
            public ReadMap((Type Type, int Id, int Copy, bool Retype)[] cases)
            {
                if (!WriteMap.UsesObjectHeader || !BitConverter.IsLittleEndian)
                    return;

                var known = new (int Id, int Plan, nint Handle)[cases.Length];
                int count = 0;
                int uniform = -1;
                bool canAllocate = false;
                foreach (var (type, id, copy, retype) in cases)
                {
                    int offset = (copy >> 16) & 0x7FFF;
                    int width = BodyLength(copy);
                    if (id == 0 || copy >= 0 || width == 0 || offset > byte.MaxValue ||
                        !type.IsSealed || !typeof(TBase).IsAssignableFrom(type))
                        continue;

                    int size = retype ? ObjectTypes.RetypeSize(type) : 0;
                    if (offset + width > size - 2 * IntPtr.Size)
                        size = 0;
                    int plan = (size << 24) | (offset << 16) | width;
                    known[count++] = (id, plan, type.TypeHandle.Value);
                    uniform = uniform == -1 || uniform == width ? width : 0;
                    canAllocate |= size != 0;
                }
                if (count == 0)
                    return;

                int capacity = 2;
                int shift = 63;
                while (capacity / 2 < count)
                {
                    capacity = checked(capacity * 2);
                    shift--;
                }
                ulong multiplier = 0x9E3779B97F4A7C15UL;
                for (int growth = 0; growth < 2; growth++)
                {
                    var entries = new (int Id, int Plan, nint Handle)[capacity];
                    int mask = capacity - 1;
                    for (int attempt = 0; attempt < 64; attempt++)
                    {
                        int i = 0;
                        for (; i < count; i++)
                        {
                            var entry = known[i];
                            int slot = HashId(entry.Id, multiplier, shift) & mask;
                            if (entries[slot].Id != 0)
                                break;
                            entries[slot] = entry;
                        }
                        if (i == count)
                        {
                            _entries = entries;
                            _mask = mask;
                            _multiplier = multiplier;
                            _shift = shift;
                            UniformWidth = uniform;
                            Count = count;
                            CanAllocate = canAllocate;
                            return;
                        }
                        Array.Clear(entries, 0, entries.Length);
                        multiplier = unchecked(multiplier + 0xD1B54A32D192ED02UL);
                    }
                    capacity = checked(capacity * 2);
                    shift--;
                }
            }

            /// <summary>Whether any cases have a proved layout and an exact id table.</summary>
            public bool Enabled => _mask != 0;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static int HashId(int id, ulong multiplier, int shift) =>
                (int)(unchecked((uint)id * multiplier) >> shift);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal ref (int Id, int Plan, nint Handle) First() =>
#if NET8_0_OR_GREATER
                ref MemoryMarshal.GetArrayDataReference(_entries);
#else
                ref MemoryMarshal.GetReference(_entries.AsSpan());
#endif

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal ref (int Id, int Plan, nint Handle) Find(ref (int Id, int Plan, nint Handle) first, int id) =>
                ref Unsafe.Add(ref first, (nint)(uint)(HashId(id, _multiplier, _shift) & _mask));
        }

        /// <summary>Tries the exact read table for a dense run. The caller keeps its normal path for keyed or deep runs.</summary>
        public static bool TryReadMappedRun<TBase, TCases>(ReadMap<TBase> map, in NinoRun run, ref Reader reader)
            where TBase : class
            where TCases : struct, INinoSubtypeCases<TBase>
        {
            if (!map.Enabled || run.Count == 0 || run.Key != NinoRun.NoKey || NinoObject.IsDeep(ref reader))
                return false;

            // Preserve the switch when a short refill is predictable or this fresh run has no allocators.
            // In a mixed run this only chooses which exact implementation to try first.
            if (NinoRun.Value<TBase>(ref run.First) == null ? !map.CanAllocate : map.Count < 8)
                return false;

            if (map.UniformWidth != 0)
                ReadMappedRun<TBase, TCases>(map, in run, ref reader, fixedStride: true);
            else
                ReadMappedRun<TBase, TCases>(map, in run, ref reader, fixedStride: false);
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ReadMappedRun<TBase, TCases>(ReadMap<TBase> map, in NinoRun run, ref Reader reader,
            bool fixedStride)
            where TBase : class
            where TCases : struct, INinoSubtypeCases<TBase>
        {
            ref var first = ref map.First();
            ref byte slot = ref run.First;
            nint stride = run.Stride;
            ref byte cursor = ref reader.Peek();
            int available = reader.Remaining;
            int fixedWidth = map.UniformWidth;
            for (int left = run.Count; left > 0; left--, slot = ref Unsafe.Add(ref slot, stride))
            {
                ref TBase value = ref NinoRun.Slot<TBase>(ref slot);
                if (available >= sizeof(int))
                {
                    int id = Unsafe.ReadUnaligned<int>(ref cursor);
                    ref var hit = ref map.Find(ref first, id);
                    if (id != 0 && hit.Id == id)
                    {
                        int plan = hit.Plan;
                        int width = fixedStride ? fixedWidth : BodyLength(plan);
                        if (available - sizeof(int) >= width)
                        {
                            TBase existing = value;
                            if (existing == null)
                            {
                                int size = (int)((uint)plan >> 24);
                                if (size != 0)
                                {
                                    var made = ObjectTypes.CreateRetyped(hit.Handle, size);
                                    ReadCopy(made, plan, ref Unsafe.Add(ref cursor, sizeof(int)), width);
                                    value = Unsafe.As<TBase>(made);
                                    goto Advance;
                                }
                            }
                            else if (NinoObject.Header(existing) == hit.Handle)
                            {
                                ReadCopy(existing, plan, ref Unsafe.Add(ref cursor, sizeof(int)), width);
                                goto Advance;
                            }

                            goto Fallback;

                        Advance:
                            int consumed = sizeof(int) + width;
                            cursor = ref Unsafe.Add(ref cursor, consumed);
                            available -= consumed;
                            continue;
                        }
                    }
                }

            Fallback:
                reader.UnsafeAdvance(reader.Remaining - available);
                ReadRawFallback<TBase, TCases>(ref reader, ref value);
                cursor = ref reader.Peek();
                available = reader.Remaining;
            }
            reader.UnsafeAdvance(reader.Remaining - available);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ReadCopy(object value, int plan, ref byte source, int width) =>
            NinoUnsafe.Copy(ref Unsafe.Add(ref NinoObject.DataAnchor(value), (plan >> 16) & byte.MaxValue),
                ref source, (uint)width);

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
