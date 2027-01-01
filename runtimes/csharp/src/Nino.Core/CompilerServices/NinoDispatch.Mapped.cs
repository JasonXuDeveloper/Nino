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

        // Copies a body without a call: Copy calls for more than 64 bytes, and a loop of copies is to have none. A
        // 32-bit process calls for every size, so there one call takes them all.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void CopyBody(ref byte destination, ref byte source, uint width)
        {
            if (NinoUnsafe.Is64Bit && width > 64)
            {
                nint last = (nint)width - 64;
                for (nint offset = 0; offset < last; offset += 64)
                    NinoUnsafe.Copy(ref Unsafe.Add(ref destination, offset), ref Unsafe.Add(ref source, offset), 64);
                NinoUnsafe.Copy(ref Unsafe.Add(ref destination, last), ref Unsafe.Add(ref source, last), 64);
                return;
            }
            NinoUnsafe.Copy(ref destination, ref source, width);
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

        /// <summary>
        /// The cases of a base whose value's type <see cref="WriteMap"/> finds: a copy by its plan, or the body of the
        /// ordinal it has.
        /// </summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public readonly struct Mapped<TCases> : INinoWriteCases where TCases : struct, INinoMappedCases
        {
            private readonly WriteMap _map;

            /// <summary>The cases of <paramref name="map"/>.</summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public Mapped(WriteMap map) => _map = map;

            /// <inheritdoc/>
            public int WriteSpace => Math.Max(default(TCases).WriteSpace, _map.LongestCopy);

            /// <inheritdoc/>
            public bool IsSmall => false;

            /// <inheritdoc/>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public int Write(object value, ref NinoWriteCursor cursor, int at, ref Writer writer)
            {
                var known = _map.Find(value);
                if (known.Body >= 0)
                    return default(TCases).WriteBody(known.Body, value, ref cursor, at, ref writer);
                WriteCopy(value, known.Id, known.Body, BodyLength(known.Body), ref cursor.At(at));
                return at + CopyWidth(known.Body);
            }

            /// <inheritdoc/>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public int WriteOther(object value, ref NinoWriteCursor cursor, int at, ref Writer writer) =>
                default(TCases).WriteBody(0, value, ref cursor, at, ref writer);
        }

        /// <summary>Writes the values of a base through the table of its types.</summary>
        // Not inlined: a mapped run is long enough for a call, and what it hands on takes the stack.
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void WriteRun<TCases>(WriteMap map, in NinoRun run, ref Writer writer)
            where TCases : struct, INinoMappedCases
        {
            var cases = new Mapped<TCases>(map);
            if (!IsRow(in run))
            {
                WriteEntries(cases, in run, ref writer);
                return;
            }
            if (BodyLength(map.UniformPlan) == sizeof(int))
            {
                WriteMappedWords<TCases>(map, in run, ref writer);
                return;
            }

            ref byte first = ref run.First;
            int count = run.Count;
            if (!map.HasBodies || WritesCopies(map, in run))
            {
                count = NinoUnsafe.Is64Bit && map.OverlappingWords
                    ? WriteCopyRun<TCases, OverlappingWidth>(map, in run, ref writer)
                    : WriteCopyRun<TCases, VariableWidth>(map, in run, ref writer);
                if (count == 0)
                    return;
                first = ref Unsafe.Add(ref first, (nint)run.Stride * (run.Count - count));
            }
            if (map.HasOrdinals && count >= NinoPrefetch.LongRun &&
                run.Stride == IntPtr.Size && NinoPrefetch.Scattered(ref Unsafe.As<byte, object>(ref first)))
                WriteOrdinalRow<TCases>(map, ref first, count, ref writer);
            else if (count != 0)
                WriteRow(cases, ref first, count, counted: false, run.Stride, ref writer);
        }

        // Whether a mixed base's run starts in the loop of copies.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool WritesCopies(WriteMap map, in NinoRun run) =>
            (map.HasOrdinals ? map.HasCopyPlans : map.OverlappingWords) && StartsWithCopyPlans(map, in run);

        // Mixed bases can contain long runs of their fixed cases.
        private static bool StartsWithCopyPlans(WriteMap map, in NinoRun run)
        {
            const int sample = 8;
            if (run.Count < 4 * sample)
                return false;

            ref byte item = ref run.First;
            nint stride = run.Stride;
            for (int i = 0; i < sample; i++, item = ref Unsafe.Add(ref item, stride))
            {
                object value = NinoRun.Value<object>(ref item);
                if (value == null || map.FindPlan(value).Body >= 0)
                    return false;
            }
            return true;
        }

        private const int OrdinalBlockSize = 32;

        // Finds the entries of a block of elements before it writes them: scattered objects' cache misses overlap, and
        // each jump's target is known early. The buffer holds slots of the table, never references.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteOrdinalRow<TCases>(WriteMap map, ref byte item, int count, ref Writer writer)
            where TCases : struct, INinoMappedCases
        {
            int space = default(TCases).WriteSpace;
            Span<int> buffer = stackalloc int[OrdinalBlockSize];
            ref int slots = ref MemoryMarshal.GetReference(buffer);
            var cursor = new NinoWriteCursor(ref writer);
            for (; count > 0; count -= OrdinalBlockSize)
            {
                int block = Math.Min(count, OrdinalBlockSize);
                map.FindSlots(ref item, IntPtr.Size, block, ref slots);
                for (int i = 0; i < block; i++, item = ref Unsafe.Add(ref item, IntPtr.Size))
                {
                    cursor.Room(space, ref writer);
                    object value = NinoRun.Value<object>(ref item);
                    cursor.Advance(value == null
                        ? WriteNull(ref cursor, 0)
                        : default(TCases).WriteBody(map.BodyAt(Unsafe.Add(ref slots, i), value), value, ref cursor, 0,
                            ref writer));
                }
            }
            cursor.Back(ref writer);
        }

        private readonly struct VariableWidth { }
        private readonly struct OverlappingWidth { }

        // Writes a run of copies, and returns how many values it left: more than one in four had a body of another kind,
        // for which the loops of mixed runs do less.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int WriteCopyRun<TCases, TWidth>(WriteMap map, in NinoRun run, ref Writer writer)
            where TCases : struct, INinoMappedCases
            where TWidth : struct
        {
            ref byte item = ref run.First;
            nint stride = run.Stride;
            int remaining = run.Count;
            for (int others = 0; ; others++)
            {
                int left = map.WriteCopyBlock<TWidth>(ref item, stride, remaining, ref writer);
                if (left == 0 || (map.HasBodies && others > (run.Count - left) / 4))
                    return left;
                item = ref Unsafe.Add(ref item, stride * (remaining - left));
                WriteRow(new Mapped<TCases>(map), ref item, 1, counted: false, stride, ref writer);
                item = ref Unsafe.Add(ref item, stride);
                remaining = left - 1;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteMappedWords<TCases>(WriteMap map, in NinoRun run, ref Writer writer)
            where TCases : struct, INinoMappedCases
        {
            ref byte item = ref run.First;
            nint stride = run.Stride;
            int remaining = run.Count;
            nint offset = (map.UniformPlan >> 16) & 0x7FFF;
            var cursor = new NinoWriteCursor(ref writer);
            while (remaining > 0)
            {
                // Bound any extra space requested ahead of a null, registry case or a short final segment.
                int count = Math.Min(remaining, 1024);
                ref byte destination = ref cursor.Room(count * sizeof(ulong), ref writer);
                int written = count - map.WriteWordBlock(ref item, stride, count, ref destination, offset);
                cursor.Advance(written * sizeof(ulong));
                item = ref Unsafe.Add(ref item, stride * written);
                remaining -= written;
                if (written != count)
                {
                    cursor.Back(ref writer);
                    WriteRow(new Mapped<TCases>(map), ref item, 1, counted: false, stride, ref writer);
                    cursor.Take(ref writer);
                    item = ref Unsafe.Add(ref item, stride);
                    remaining--;
                }
            }
            cursor.Back(ref writer);
        }
    }
}
