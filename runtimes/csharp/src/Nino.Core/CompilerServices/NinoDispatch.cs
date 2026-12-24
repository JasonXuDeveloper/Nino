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
                CheckedHeader(new object()) == typeof(object).TypeHandle.Value;
#else
            /// <summary>Whether the validated CoreCLR header can stand in for a runtime type handle.</summary>
            public static readonly bool UsesObjectHeader;
#endif

            /// <summary>The immutable lookup state, which a run can take once before its loop.</summary>
            public Table Lookup { get; }

            /// <summary>Builds the map on the first write that needs it.</summary>
            public WriteMap((Type Type, int Body, int Id)[] cases) : this(cases, preferOrdinals: false) { }

            /// <summary>Builds a map with a dense ordinal lookup for runs that mix generated bodies.</summary>
            public WriteMap((Type Type, int Body, int Id)[] cases, bool preferOrdinals)
            {
                preferOrdinals = preferOrdinals && UsesObjectHeader;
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
                bool overlap = false, otherWidth = false, hasBodies = false;
                for (int i = 0; i < cases.Length; i++)
                {
                    known[i] = (cases[i].Type.TypeHandle.Value, cases[i].Body, cases[i].Id);
                    int width = BodyLength(cases[i].Body);
                    hasBodies |= cases[i].Body >= 0;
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
                                Lookup = new Table(entries, multiplier, shift, probes: false, uniformPlan, overlap && !otherWidth,
                                    overlap || otherWidth, hasBodies, preferOrdinals ? BuildOrdinals(entries, known, multiplier, shift) : null);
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
                Lookup = new Table(entries, FirstMultiplier, shift, probes: true, uniformPlan: 0, overlap && !otherWidth,
                    overlap || otherWidth, hasBodies, preferOrdinals ? BuildOrdinals(entries, known, FirstMultiplier, shift) : null);
            }

            // The same slots with the ordinal of the generated body in place of the plan, so a run that takes one jump
            // an element reads one entry for the check and the jump.
            private static (nint Handle, int Body, int Id)[] BuildOrdinals((nint Handle, int Body, int Id)[] entries,
                (nint Handle, int Body, int Id)[] known, ulong multiplier, int shift)
            {
                var ordinals = ((nint Handle, int Body, int Id)[])entries.Clone();
                int mask = entries.Length - 1;
                for (int i = 0; i < known.Length; i++)
                {
                    nint handle = known[i].Handle;
                    int slot = Hash(handle, multiplier, shift) & mask;
                    while (entries[slot].Handle != handle)
                        slot = (slot + 1) & mask;
                    ordinals[slot].Body = i + 1;
                }
                return ordinals;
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
                internal readonly bool HasCopyPlans;
                internal readonly bool HasBodies;
                internal readonly (nint Handle, int Body, int Id)[] Ordinals;

                internal Table((nint Handle, int Body, int Id)[] entries, ulong multiplier, int shift, bool probes,
                    int uniformPlan, bool overlappingWords, bool hasCopyPlans, bool hasBodies,
                    (nint Handle, int Body, int Id)[] ordinals)
                {
                    _entries = entries;
                    _multiplier = multiplier;
                    _shift = shift;
                    _mask = entries.Length - 1;
                    _probes = probes;
                    UniformPlan = uniformPlan;
                    OverlappingWords = overlappingWords;
                    HasCopyPlans = hasCopyPlans;
                    HasBodies = hasBodies;
                    Ordinals = ordinals;
                }

                /// <summary>Returns the body and id of a non-null value, or zeroes on an exact-type miss.</summary>
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                public (int Body, int Id) Find(object value) => Find(value, UsesObjectHeader);

                /// <summary>Looks up a non-null value. Only pass true after checking <see cref="UsesObjectHeader"/>.</summary>
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                public (int Body, int Id) Find(object value, bool useObjectHeader)
                {
#if NET8_0_OR_GREATER && !ENABLE_IL2CPP
                    nint handle = useObjectHeader ? CheckedHeader(value) : value.GetType().TypeHandle.Value;
#else
                    nint handle = value.GetType().TypeHandle.Value;
#endif
                    return Find(ref First(), handle);
                }

                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                internal (int Body, int Id) Find(ref (nint Handle, int Body, int Id) first, nint handle)
                {
                    int slot = Index(handle, _multiplier, _shift, _mask);
                    ref var entry = ref Unsafe.Add(ref first, (nint)(uint)slot);
                    if (entry.Handle == handle)
                        return (entry.Body, entry.Id);
                    if (_probes && entry.Handle != 0)
                        return FindProbed(ref first, handle, slot, _mask);
                    return default;
                }

                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                internal static int Index(nint handle, ulong multiplier, int shift, int mask) =>
                    Hash(handle, multiplier, shift) & mask;

                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                internal void GetHash(out ulong multiplier, out int shift, out int mask, out bool probes)
                {
                    multiplier = _multiplier;
                    shift = _shift;
                    mask = _mask;
                    probes = _probes;
                }

                // Only the cursor's outer loop handles growth and misses. The two ids stay in registers.
                internal int WriteWordBlock(ref byte item, nint stride, int count, ref byte destination, int offset)
                {
                    ref var first = ref First();
                    ulong multiplier = _multiplier;
                    int shift = _shift;
                    int mask = _mask;
                    int i = 0;
                    for (; i + 1 < count; i += 2)
                    {
                        object left = NinoRun.Value<object>(ref item);
                        object right = NinoRun.Value<object>(ref Unsafe.Add(ref item, stride));
                        if (left == null || right == null)
                            break;
                        nint a = CheckedHeader(left), b = CheckedHeader(right);
                        ref var x = ref Unsafe.Add(ref first, (nint)(uint)(Hash(a, multiplier, shift) & mask));
                        ref var y = ref Unsafe.Add(ref first, (nint)(uint)(Hash(b, multiplier, shift) & mask));
                        if (((x.Handle ^ a) | (y.Handle ^ b)) != 0)
                            break;
                        NinoUnsafe.Write(ref destination, PackFourBytes(left, x.Id, offset));
                        NinoUnsafe.Write(ref destination, sizeof(ulong), PackFourBytes(right, y.Id, offset));
                        destination = ref Unsafe.Add(ref destination, 2 * sizeof(ulong));
                        item = ref Unsafe.Add(ref item, stride * 2);
                    }
                    return i;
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
                private static (int Body, int Id) FindProbed(ref (nint Handle, int Body, int Id) first,
                    nint handle, int slot, int mask)
                {
                    int match = ProbeIndex(ref first, handle, slot, mask);
                    if (match < 0)
                        return default;
                    ref var entry = ref Unsafe.Add(ref first, match);
                    return (entry.Body, entry.Id);
                }

                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                internal static int ProbeIndex(ref (nint Handle, int Body, int Id) first,
                    nint handle, int slot, int mask)
                {
                    while (true)
                    {
                        slot = (slot + 1) & mask;
                        ref var entry = ref Unsafe.Add(ref first, (nint)(uint)slot);
                        if (entry.Handle == handle)
                            return slot;
                        if (entry.Handle == 0)
                            return -1;
                    }
                }
            }
        }

        // Only used after UsesObjectHeader validates the position relative to the managed interior reference.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static nint CheckedHeader(object value) =>
            Unsafe.ReadUnaligned<nint>(ref Unsafe.Subtract(ref NinoObject.DataAnchor(value), IntPtr.Size));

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
                NinoUnsafe.Write(ref destination, PackFourBytes(ref source, id));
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
        private static ulong PackFourBytes(object value, int id, int offset) =>
            PackFourBytes(ref Unsafe.Add(ref NinoObject.DataAnchor(value), offset), id);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ulong PackFourBytes(ref byte source, int id)
        {
            uint payload = Unsafe.ReadUnaligned<uint>(ref source);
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
            bool header = WriteMap.UsesObjectHeader;
            if (header && table.UniformPlan < 0 && BodyLength(table.UniformPlan) == sizeof(int))
                WriteMappedWords<TBase, TCases>(in table, in run, ref writer);
            else if (header && table.HasBodies && !WritesCopies(in table, in run))
            {
                // One call of the direct loop, so that the JIT inlines it, and with it the generated bodies, here.
                if (table.Ordinals != null && run.Count >= OrdinalAheadThreshold && run.Stride == IntPtr.Size &&
                    NinoPrefetch.Scattered(ref Unsafe.As<byte, object>(ref run.First)))
                    WriteOrdinalRun<TBase, TCases>(in table, in run, ref writer);
                else
                    WritePlannedRun<TBase, TCases>(in table, in run, ref writer);
            }
            else if (header && NinoUnsafe.Is64Bit && table.OverlappingWords)
                WriteMappedRun<TBase, TCases, OverlappingWidth>(table, run, ref writer, true);
            else
                WriteMappedRun<TBase, TCases, VariableWidth>(table, run, ref writer, header);
        }

        // Whether a mixed base's run goes to the grouped copies.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool WritesCopies(in WriteMap.Table table, in NinoRun run) =>
            (table.Ordinals != null ? table.HasCopyPlans : table.OverlappingWords) && StartsWithCopyPlans(in table, in run);

        // Mixed bases can contain long runs of their fixed cases. Keep grouped copies for those runs.
        private static bool StartsWithCopyPlans(in WriteMap.Table table, in NinoRun run)
        {
            const int sample = 8;
            if (run.Count < 4 * sample)
                return false;

            ref var first = ref table.First();
            ref byte item = ref run.First;
            nint stride = run.Stride;
            for (int i = 0; i < sample; i++, item = ref Unsafe.Add(ref item, stride))
                if (Resolve(in table, ref first, NinoRun.Value<object>(ref item), header: true).Body >= 0)
                    return false;
            return true;
        }

        private const int OrdinalBlockSize = 32;
        private const int OrdinalAheadThreshold = 4096;

        // Finds the entries of a block of elements before it writes them: scattered objects' cache misses overlap, and
        // each jump's target is known early. The buffer holds slots of the table, never references.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteOrdinalRun<TBase, TCases>(in WriteMap.Table table, in NinoRun run, ref Writer writer)
            where TBase : class
            where TCases : struct, INinoSubtypeCases<TBase>
        {
            ref var first = ref NinoUnsafe.GetArrayDataReference(table.Ordinals);
            table.GetHash(out ulong multiplier, out int shift, out int mask, out bool probes);
            ref byte item = ref run.First;
            int count = run.Count;
            nint stride = run.Stride;
            Span<int> slots = stackalloc int[OrdinalBlockSize];
            ref int indices = ref MemoryMarshal.GetReference(slots);
            var cursor = new NinoWriteCursor(ref writer);
            while (count > 0)
            {
                int block = Math.Min(count, OrdinalBlockSize);
                ResolveOrdinalBlock(ref item, stride, block, multiplier, shift, mask, ref indices);

                for (int i = 0; i < block; i++, item = ref Unsafe.Add(ref item, stride))
                {
                    TBase value = NinoRun.Value<TBase>(ref item);
                    if (value == null)
                    {
                        NinoWriteCursor.Null(ref cursor, ref writer);
                        continue;
                    }

                    nint handle = CheckedHeader(value);
                    ref var entry = ref Unsafe.Add(ref first, (nint)(uint)Unsafe.Add(ref indices, i));
                    int body = entry.Handle == handle
                        ? entry.Body
                        : ResolveOrdinalMiss(ref first, handle, multiplier, shift, mask, probes);
                    if (body == 0 || !default(TCases).TryWriteMappedBody(body, value, ref cursor, ref writer))
                        NinoWriteCursor.Other(value, ref cursor, ref writer, outline: true);
                }
                count -= block;
            }
            cursor.Back(ref writer);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int ResolveOrdinalMiss(ref (nint Handle, int Body, int Id) first, nint handle,
            ulong multiplier, int shift, int mask, bool probes)
        {
            // In a staged run a callback or another thread may have replaced the slot. Resolve the reloaded value.
            int slot = WriteMap.Table.Index(handle, multiplier, shift, mask);
            ref var entry = ref Unsafe.Add(ref first, (nint)(uint)slot);
            if (entry.Handle == handle)
                return entry.Body;
            if (!probes || entry.Handle == 0)
                return 0;
            slot = WriteMap.Table.ProbeIndex(ref first, handle, slot, mask);
            return slot < 0 ? 0 : Unsafe.Add(ref first, (nint)(uint)slot).Body;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ResolveOrdinalBlock(ref byte item, nint stride, int count, ulong multiplier,
            int shift, int mask, ref int indices)
        {
            for (int i = 0; i < count; i++, item = ref Unsafe.Add(ref item, stride))
            {
                object value = NinoRun.Value<object>(ref item);
                nint handle = value == null ? 0 : CheckedHeader(value);
                Unsafe.Add(ref indices, i) = WriteMap.Table.Index(handle, multiplier, shift, mask);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WritePlannedRun<TBase, TCases>(in WriteMap.Table table, in NinoRun run, ref Writer writer)
            where TBase : class
            where TCases : struct, INinoSubtypeCases<TBase>
        {
            // Mixed bases keep the ordinals in their entries: no plan, so one jump an element.
            ref var first = ref (table.Ordinals != null
                ? ref NinoUnsafe.GetArrayDataReference(table.Ordinals)
                : ref table.First());
            var cursor = new NinoWriteCursor(ref writer);
            ref byte item = ref run.First;
            // Read once: in a loop this large the JIT leaves the property a call.
            nint stride = run.Stride;
            for (int left = run.Count; left > 0; left--, item = ref Unsafe.Add(ref item, stride))
            {
                TBase value = NinoRun.Value<TBase>(ref item);
                if (value == null)
                {
                    NinoWriteCursor.Null(ref cursor, ref writer);
                    continue;
                }
                var known = table.Find(ref first, CheckedHeader(value));
                if (known.Body < 0)
                    WriteCopy(value, known.Id, known.Body, BodyLength(known.Body),
                        ref NinoWriteCursor.Reserve(CopyWidth(known.Body), ref cursor, ref writer));
                else if (known.Body == 0 || !default(TCases).TryWriteMappedBody(known.Body, value, ref cursor, ref writer))
                    NinoWriteCursor.Other(value, ref cursor, ref writer, outline: true);
            }
            cursor.Back(ref writer);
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
            for (; remaining >= 2; remaining -= 2)
            {
                TBase left = NinoRun.Value<TBase>(ref item);
                TBase right = NinoRun.Value<TBase>(ref Unsafe.Add(ref item, stride));
                item = ref Unsafe.Add(ref item, stride * 2);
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

        private static void WriteMappedWords<TBase, TCases>(in WriteMap.Table table, in NinoRun run, ref Writer writer)
            where TBase : class
            where TCases : struct, INinoSubtypeCases<TBase>
        {
            ref var first = ref table.First();
            ref byte item = ref run.First;
            nint stride = run.Stride;
            int remaining = run.Count;
            int offset = (table.UniformPlan >> 16) & 0x7FFF;
            var cursor = new NinoWriteCursor(ref writer);
            while (remaining > 0)
            {
                // Bound any extra space requested ahead of a null, registry case or a short final segment.
                int count = Math.Min(remaining, 1024);
                ref byte destination = ref cursor.Room(count * sizeof(ulong), ref writer);
                int written = table.WriteWordBlock(ref item, stride, count, ref destination, offset);
                cursor.Advance(written * sizeof(ulong));
                item = ref Unsafe.Add(ref item, stride * written);
                remaining -= written;
                if (written != count)
                {
                    TBase value = NinoRun.Value<TBase>(ref item);
                    WriteMappedOne<TBase, TCases>(value, Resolve(table, ref first, value, true), ref cursor, ref writer);
                    item = ref Unsafe.Add(ref item, stride);
                    remaining--;
                }
            }
            cursor.Back(ref writer);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static (int Body, int Id) Resolve(in WriteMap.Table table, ref (nint Handle, int Body, int Id) first,
            object value, bool header) =>
            value == null ? default : table.Find(ref first, header ? CheckedHeader(value) : value.GetType().TypeHandle.Value);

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

                WriteCase<TBase, TCases>(value,
#if NET8_0_OR_GREATER
                    typeof(TKey) != typeof(EncodedKey) && cases.HasRawPair,
#else
                    false,
#endif
                    ref cursor, ref writer, outlineUnknown);
            }

            cursor.Back(ref writer);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WriteCase<TBase, TCases>(TBase value, bool registryOnly, ref NinoWriteCursor cursor,
            ref Writer writer, bool outlineUnknown)
            where TBase : class
            where TCases : struct, INinoSubtypeCases<TBase>
        {
            if (value == null)
                NinoWriteCursor.Null(ref cursor, ref writer);
            else if (registryOnly || !default(TCases).TryWrite(value, ref cursor, ref writer))
                NinoWriteCursor.Other(value, ref cursor, ref writer, outlineUnknown);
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
                WriteCase<TBase, TCases>(value, typeof(TDepth) == typeof(DeepNodes), ref cursor, ref writer, true);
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

        /// <summary>Tries the exact read table for a dense refill. Fresh, keyed and deep runs use the normal path.</summary>
        public static bool TryReadMappedRun<TBase, TCases>(ReadMap<TBase> map, in NinoRun run, ref Reader reader)
            where TBase : class
            where TCases : struct, INinoSubtypeCases<TBase>
        {
            if (!map.Enabled || run.Count == 0 || run.Key != NinoRun.NoKey || NinoObject.IsDeep(ref reader) ||
                NinoRun.Value<TBase>(ref run.First) == null)
                return false;

            if (BodyLength(map.Lookup.UniformPlan) == sizeof(int))
                ReadMappedRun<TBase, TCases>(in map.Lookup, in run, ref reader, word: true, overlap: false);
            else if (NinoUnsafe.Is64Bit && map.Lookup.OverlappingWords)
                ReadMappedRun<TBase, TCases>(in map.Lookup, in run, ref reader, word: false, overlap: true);
            else
                ReadMappedRun<TBase, TCases>(in map.Lookup, in run, ref reader, word: false, overlap: false);
            return true;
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
