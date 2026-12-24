using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core.Internal;

namespace Nino.Core.CompilerServices
{
    public static partial class NinoDispatch
    {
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
            if (run.Count >= NinoPrefetch.LongRun && table.Ordinals == null &&
                NinoPrefetch.TryWriteCases<TBase, TCases>(in run, ref writer, table, mapped: true))
                return;
            if (header && table.UniformPlan < 0 && BodyLength(table.UniformPlan) == sizeof(int))
                WriteMappedWords<TBase, TCases>(in table, in run, ref writer);
            else if (header && table.HasBodies && !WritesCopies(in table, in run))
            {
                // One call of the direct loop, so that the JIT inlines it, and with it the generated bodies, here.
                if (table.Ordinals != null && run.Count >= NinoPrefetch.LongRun &&
                    run.Stride == IntPtr.Size && NinoPrefetch.Scattered(ref Unsafe.As<byte, object>(ref run.First)))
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
    }
}
