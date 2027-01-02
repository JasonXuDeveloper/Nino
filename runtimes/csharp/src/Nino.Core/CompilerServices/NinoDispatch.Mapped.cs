using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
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
            CopyBody(ref Unsafe.Add(ref destination, sizeof(int)), ref source, (uint)width);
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
            public Mapped(WriteMap map)
            {
                // Once for all of a run's values. The room stays a constant then: the larger of the two was a value, and
                // took one of the few registers a loop keeps across its calls.
                if (map.LongestCopy > default(TCases).WriteSpace)
                    NinoThrow.CopyBeyondRoom();
                _map = map;
            }

            /// <inheritdoc/>
            public int WriteSpace
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => default(TCases).WriteSpace;
            }

            /// <inheritdoc/>
            public bool IsSmall => false;

            /// <inheritdoc/>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public int Write(object value, ref NinoWriteCursor cursor, int at, ref Writer writer) =>
                Write(value, _map.Known(value), ref cursor, at, ref writer);

            /// <summary>Writes a value of the type the map <paramref name="known"/> is from.</summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal static int Write(object value, ulong known, ref NinoWriteCursor cursor, int at, ref Writer writer)
            {
                int body = (int)known;
                if (body >= 0)
                    return default(TCases).WriteBody(body, value, ref cursor, at, ref writer);
                WriteCopy(value, (int)(known >> 32), body, BodyLength(body), ref cursor.At(at));
                return at + CopyWidth(body);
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
            if (!IsRow(in run))
            {
                WriteMappedEntries<TCases>(map, in run, ref writer);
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
                first = ref Unsafe.Add(ref first, (nint)run.Stride * (run.Count - count));
            }
            if (count != 0)
                WriteMappedRow<TCases>(map, ref first, count, run.Stride, ref writer);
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
                if (value == null || (int)map.KnownPlan(value) >= 0)
                    return false;
            }
            return true;
        }

        // Values without keys, all in use, at least one.
        private static void WriteMappedRow<TCases>(WriteMap map, ref byte first, int count, nint stride,
            ref Writer writer) where TCases : struct, INinoMappedCases
        {
            if (stride == IntPtr.Size)
                WriteMapped<TCases, NinoItemRuns.Packed<nint>, NoKeys>(map, ref first, count, default, NinoRun.NoKey,
                    ref writer);
            else
                WriteMapped<TCases, NinoItemRuns.Spaced, NoKeys>(map, ref first, count, new(stride), NinoRun.NoKey,
                    ref writer);
        }

        // The entries of a set or a dictionary.
        private static void WriteMappedEntries<TCases>(WriteMap map, in NinoRun run, ref Writer writer)
            where TCases : struct, INinoMappedCases
        {
            switch (NinoRun.KeySize(run.Key))
            {
                case 0:
                    WriteMappedEntries<TCases, NoKeys>(map, in run, ref writer);
                    break;
                case sizeof(int):
                    WriteMappedEntries<TCases, int>(map, in run, ref writer);
                    break;
                case sizeof(long):
                    WriteMappedEntries<TCases, long>(map, in run, ref writer);
                    break;
                default:
                    WriteMappedEntries<TCases, EncodedKey>(map, in run, ref writer);
                    break;
            }
        }

        private static void WriteMappedEntries<TCases, TKey>(WriteMap map, in NinoRun run, ref Writer writer)
            where TCases : struct, INinoMappedCases
            where TKey : struct
        {
            if (run.Count == 0)
                return;
            if (run.InUse == NinoRun.AllInUse)
                WriteMapped<TCases, NinoItemRuns.Spaced, TKey>(map, ref run.First, run.Count, new(run.Stride), run.Key,
                    ref writer);
            else
                WriteMapped<TCases, NinoItemRuns.Entries, TKey>(map, ref run.First, run.Count,
                    new(run.Stride, run.InUse), run.Key, ref writer);
        }

        // Finds the entry of the next value's type before it writes this one: where types mix, the jump to a body is often
        // mispredicted, and costs less the earlier its target is known. The entry is a guess. A value and its type are
        // read when its turn comes, since a growth or a callback may have replaced it. What changes from value to value
        // has to fit the registers a call keeps: one offset, zero at the last entry, is both place and count.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteMapped<TCases, TShape, TKey>(WriteMap map, ref byte first, int count, TShape shape,
            int key, ref Writer writer)
            where TCases : struct, INinoMappedCases
            where TShape : struct, INinoRunShape
            where TKey : struct
        {
            int space = new Mapped<TCases>(map).WriteSpace + KeyRoom<TKey>();
            ref var types = ref map.Cases();
            nint offset = -count * shape.Stride;
            ref byte last = ref Unsafe.Subtract(ref first, offset + shape.Stride);
            ref var next = ref Next(ref types, ref last, shape, ref offset);
            if (offset > 0)
                return;

            // The loop's one end test serves both: a row that is not warmed stops at its last entry only.
            nint stop = count >= NinoPrefetch.LongRun && IsScattered(ref first, count, shape.Stride, shape.InUse)
                ? WarmObjects(ref last, offset, shape.Stride)
                : 0;
            var cursor = new NinoWriteCursor(ref writer);
            while (true)
            {
                cursor.Room(space, ref writer);
                if (typeof(TKey) == typeof(EncodedKey))
                {
                    WriteKey(ref Unsafe.Add(ref last, offset), key, ref cursor.At(0), cursor.Available, space,
                        ref writer);
                    cursor.Take(ref writer);
                }
                else if (typeof(TKey) != typeof(NoKeys))
                    Unsafe.WriteUnaligned(ref cursor.At(0),
                        Unsafe.ReadUnaligned<TKey>(ref NinoRun.KeyAddress(ref Unsafe.Add(ref last, offset), key)));

                object value = NinoRun.Value<object>(ref Unsafe.Add(ref last, offset));
                int written;
                if (value == null)
                {
                    next = ref Next(ref types, ref last, shape, ref offset);
                    written = WriteNull(ref cursor, KeyRoom<TKey>());
                }
                else
                {
                    ulong known = WriteMap.Known(ref types, value, ref next);
                    next = ref Next(ref types, ref last, shape, ref offset);
                    written = Mapped<TCases>.Write(value, known, ref cursor, KeyRoom<TKey>(), ref writer);
                }
#if NET8_0_OR_GREATER
                // By hand, behind bodies that may use up what the JIT inlines, as in NinoItemRuns.WriteItemsInline.
                cursor.Cur = ref Unsafe.Add(ref cursor.Cur, (nuint)(uint)written);
                cursor.Avail -= written;
#else
                cursor.Advance(written);
#endif
                if (offset <= stop)
                    continue;
                if (stop == 0)
                    break;
                stop = WarmObjects(ref last, offset, shape.Stride);
            }

            writer.UnsafeSetCursor(ref cursor.Cur, cursor.Avail);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool IsScattered(ref byte first, int count, nint stride, int inUse) =>
            NinoPrefetch.Supported && NinoPrefetch.Start<NinoPrefetch.Objects>(
                new NinoRun(ref first, count, (int)stride, NinoRun.NoKey, inUse), read: false);

        // Loads the objects of a later batch, and returns the last entry to write before the next one. The loop's look one
        // value ahead is enough only where a header comes from a near cache. Where the last level is far, each mispredicted
        // jump waits for a miss of its own, and a short window (160 instructions on Neoverse-N2) holds no other value
        // meanwhile. A batch of loads fits that window, so its misses overlap; a load an element inside the loop does not.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static nint WarmObjects(ref byte last, nint offset, nint stride)
        {
            NinoPrefetch.Ahead<NinoPrefetch.Objects>(ref Unsafe.Add(ref last, offset), (int)stride,
                1 - (int)(offset / stride));
            return (nint)Math.Min(0L, offset + (NinoPrefetch.Run - 1) * stride);
        }

        // Moves to the next entry in use and returns the guess for its value, any behind the last entry.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ref WriteMap.Entry Next<TShape>(ref WriteMap.Entry types, ref byte last, TShape shape,
            ref nint offset)
            where TShape : struct, INinoRunShape
        {
            do
                offset += shape.Stride;
            while (shape.InUse != NinoRun.AllInUse && offset <= 0 &&
                   NinoRun.Skips(ref Unsafe.Add(ref last, offset), shape.InUse));
            if (offset > 0)
                return ref types;
            return ref WriteMap.Guess(ref types, NinoRun.Value<object>(ref Unsafe.Add(ref last, offset)));
        }

        // The bytes of a key the loop writes itself in front of each value.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int KeyRoom<TKey>() where TKey : struct =>
            typeof(TKey) == typeof(NoKeys) || typeof(TKey) == typeof(EncodedKey) ? 0 : Unsafe.SizeOf<TKey>();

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
                WriteMappedRow<TCases>(map, ref item, 1, IntPtr.Size, ref writer);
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
                    WriteMappedRow<TCases>(map, ref item, 1, IntPtr.Size, ref writer);
                    cursor.Take(ref writer);
                    item = ref Unsafe.Add(ref item, stride);
                    remaining--;
                }
            }
            cursor.Back(ref writer);
        }
    }
}
