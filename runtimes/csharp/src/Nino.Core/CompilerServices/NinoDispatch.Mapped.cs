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

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static nint HandleOf(object value) =>
            WriteMap.UsesObjectHeader ? CheckedHeader(value) : value.GetType().TypeHandle.Value;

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
            destination = ref Unsafe.Add(ref destination, sizeof(int));
            // Copy calls for more than 64 bytes: a loop that writes copies alone is to have no call.
            if ((uint)width > 64)
            {
                nint last = width - 64;
                for (nint offset = 0; offset < last; offset += 64)
                    NinoUnsafe.Copy(ref Unsafe.Add(ref destination, offset), ref Unsafe.Add(ref source, offset), 64);
                NinoUnsafe.Copy(ref Unsafe.Add(ref destination, last), ref Unsafe.Add(ref source, last), 64);
                return;
            }
            NinoUnsafe.Copy(ref destination, ref source, (uint)width);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WriteOverlappingWords(object value, int id, int plan, int width, ref byte destination)
        {
            NinoUnsafe.Write(ref destination, id);
            NinoUnsafe.Copy8To16(ref Unsafe.Add(ref destination, sizeof(int)), ref CopySource(value, plan), (uint)width);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ulong PackFourBytes(object value, int id, nint offset) =>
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

        /// <summary>Writes a run without keys or free entries through the table of its base's types.</summary>
        public static void WriteMappedRun<TCases>(WriteMap.Table table, NinoRun run, ref Writer writer)
            where TCases : struct, INinoWriteCases
        {
            if (BodyLength(table.UniformPlan) == sizeof(int))
            {
                WriteMappedWords<TCases>(in table, in run, ref writer);
                return;
            }
            if (!table.HasBodies || WritesCopies(in table, in run))
            {
                int left = NinoUnsafe.Is64Bit && table.OverlappingWords
                    ? WriteCopyRun<TCases, OverlappingWidth>(in table, in run, ref writer)
                    : WriteCopyRun<TCases, VariableWidth>(in table, in run, ref writer);
                if (left == 0)
                    return;
                nint stride = run.Stride;
                run = new NinoRun(ref Unsafe.Add(ref run.First, stride * (run.Count - left)), left, run.Stride,
                    NinoRun.NoKey, NinoRun.AllInUse);
            }
            if (table.Ordinals != null && run.Count >= NinoPrefetch.LongRun &&
                run.Stride == IntPtr.Size && NinoPrefetch.Scattered(ref Unsafe.As<byte, object>(ref run.First)))
                WriteOrdinalRun<TCases>(in table, in run, ref writer);
            else
                WritePlannedRun<TCases>(in table, in run, ref writer);
        }

        // Whether a mixed base's run starts in the loop of copies.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool WritesCopies(in WriteMap.Table table, in NinoRun run) =>
            (table.Ordinals != null ? table.HasCopyPlans : table.OverlappingWords) && StartsWithCopyPlans(in table, in run);

        // Mixed bases can contain long runs of their fixed cases.
        private static bool StartsWithCopyPlans(in WriteMap.Table table, in NinoRun run)
        {
            const int sample = 8;
            if (run.Count < 4 * sample)
                return false;

            ref byte item = ref run.First;
            nint stride = run.Stride;
            for (int i = 0; i < sample; i++, item = ref Unsafe.Add(ref item, stride))
            {
                object value = NinoRun.Value<object>(ref item);
                if (value == null || table.Find(value).Body >= 0)
                    return false;
            }
            return true;
        }

        private const int OrdinalBlockSize = 32;

        // Finds the entries of a block of elements before it writes them: scattered objects' cache misses overlap, and
        // each jump's target is known early. The buffer holds slots of the table, never references.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteOrdinalRun<TCases>(in WriteMap.Table table, in NinoRun run, ref Writer writer)
            where TCases : struct, INinoWriteCases
        {
            ref var first = ref NinoUnsafe.GetArrayDataReference(table.Ordinals);
            table.GetHash(out ulong multiplier, out nint mask, out bool probes);
            ref byte item = ref run.First;
            int count = run.Count;
            nint stride = run.Stride;
            Span<int> slots = stackalloc int[OrdinalBlockSize];
            ref int offsets = ref MemoryMarshal.GetReference(slots);
            var cursor = new NinoWriteCursor(ref writer);
            while (count > 0)
            {
                int block = Math.Min(count, OrdinalBlockSize);
                ResolveOrdinalBlock(ref item, stride, block, multiplier, mask, ref offsets);

                for (int i = 0; i < block; i++, item = ref Unsafe.Add(ref item, stride))
                {
                    object value = NinoRun.Value<object>(ref item);
                    if (value == null)
                    {
                        NinoWriteCursor.Null(ref cursor, ref writer);
                        continue;
                    }

                    nint handle = CheckedHeader(value);
                    ref var entry = ref Unsafe.AddByteOffset(ref first, (nint)(uint)Unsafe.Add(ref offsets, i));
                    int body = entry.Handle == handle
                        ? entry.Body
                        : ResolveOrdinalMiss(ref first, handle, multiplier, mask, probes);
                    if (body == 0 || !default(TCases).TryWriteMappedBody(body, value, ref cursor, ref writer))
                        WriteOther<TCases>(value, ref cursor, ref writer);
                }
                count -= block;
            }
            cursor.Back(ref writer);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int ResolveOrdinalMiss(ref WriteMap.Entry first, nint handle, ulong multiplier, nint mask,
            bool probes)
        {
            // In a staged run a callback or another thread may have replaced the slot. Resolve the reloaded value.
            nint slot = WriteMap.Slot(handle, multiplier, mask);
            ref var entry = ref Unsafe.AddByteOffset(ref first, slot);
            if (entry.Handle == handle)
                return entry.Body;
            if (!probes || entry.Handle == 0)
                return 0;
            slot = WriteMap.Table.Probe(ref first, handle, slot, mask);
            return slot < 0 ? 0 : Unsafe.AddByteOffset(ref first, slot).Body;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ResolveOrdinalBlock(ref byte item, nint stride, int count, ulong multiplier, nint mask,
            ref int offsets)
        {
            for (int i = 0; i < count; i++, item = ref Unsafe.Add(ref item, stride))
            {
                object value = NinoRun.Value<object>(ref item);
                nint handle = value == null ? 0 : CheckedHeader(value);
                Unsafe.Add(ref offsets, i) = (int)WriteMap.Slot(handle, multiplier, mask);
            }
        }

        // Not inlined: next to the other loops of WriteMappedRun the bodies of a large hierarchy used up the JIT's
        // inlining budget, the cursor's steps behind them became calls and the cursor stayed in memory.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WritePlannedRun<TCases>(in WriteMap.Table table, in NinoRun run, ref Writer writer)
            where TCases : struct, INinoWriteCases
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
                object value = NinoRun.Value<object>(ref item);
                if (value == null)
                {
                    NinoWriteCursor.Null(ref cursor, ref writer);
                    continue;
                }
                var known = table.Find(ref first, HandleOf(value));
                if (known.Body < 0)
                    WriteCopy(value, known.Id, known.Body, BodyLength(known.Body),
                        ref NinoWriteCursor.Reserve(CopyWidth(known.Body), ref cursor, ref writer));
                else if (known.Body == 0 || !default(TCases).TryWriteMappedBody(known.Body, value, ref cursor, ref writer))
                    WriteOther<TCases>(value, ref cursor, ref writer);
            }
            cursor.Back(ref writer);
        }

        private readonly struct VariableWidth { }
        private readonly struct OverlappingWidth { }

        // Writes a run of copies, and returns how many values it left: more than one in four had a body of another kind,
        // for which the loops of mixed runs do less.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int WriteCopyRun<TCases, TWidth>(in WriteMap.Table table, in NinoRun run, ref Writer writer)
            where TCases : struct, INinoWriteCases
            where TWidth : struct
        {
            ref byte item = ref run.First;
            nint stride = run.Stride;
            int remaining = run.Count;
            for (int others = 0; ; others++)
            {
                int left = table.WriteCopyBlock<TWidth>(ref item, stride, remaining, ref writer);
                if (left == 0 || (table.HasBodies && others > (run.Count - left) / 4))
                    return left;
                item = ref Unsafe.Add(ref item, stride * (remaining - left));
                WriteMappedOne<TCases>(NinoRun.Value<object>(ref item), in table, ref writer);
                item = ref Unsafe.Add(ref item, stride);
                remaining = left - 1;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteMappedWords<TCases>(in WriteMap.Table table, in NinoRun run, ref Writer writer)
            where TCases : struct, INinoWriteCases
        {
            ref byte item = ref run.First;
            nint stride = run.Stride;
            int remaining = run.Count;
            nint offset = (table.UniformPlan >> 16) & 0x7FFF;
            var cursor = new NinoWriteCursor(ref writer);
            while (remaining > 0)
            {
                // Bound any extra space requested ahead of a null, registry case or a short final segment.
                int count = Math.Min(remaining, 1024);
                ref byte destination = ref cursor.Room(count * sizeof(ulong), ref writer);
                int written = count - table.WriteWordBlock(ref item, stride, count, ref destination, offset);
                cursor.Advance(written * sizeof(ulong));
                item = ref Unsafe.Add(ref item, stride * written);
                remaining -= written;
                if (written != count)
                {
                    cursor.Back(ref writer);
                    WriteMappedOne<TCases>(NinoRun.Value<object>(ref item), in table, ref writer);
                    cursor.Take(ref writer);
                    item = ref Unsafe.Add(ref item, stride);
                    remaining--;
                }
            }
            cursor.Back(ref writer);
        }

        // Takes the writer, not the loop's cursor, which stays in memory once its address reaches a call.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteMappedOne<TCases>(object value, in WriteMap.Table table, ref Writer writer)
            where TCases : struct, INinoWriteCases
        {
            var cursor = new NinoWriteCursor(ref writer);
            if (value == null)
                NinoWriteCursor.Null(ref cursor, ref writer);
            else
            {
                var known = table.Find(value);
                if (!TryWriteMappedCopy(value, known, ref cursor, ref writer) &&
                    !default(TCases).TryWriteMappedBody(known.Body, value, ref cursor, ref writer))
                    WriteOther<TCases>(value, ref cursor, ref writer);
            }
            cursor.Back(ref writer);
        }
    }
}
