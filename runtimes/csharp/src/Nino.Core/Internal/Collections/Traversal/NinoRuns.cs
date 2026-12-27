using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core.CompilerServices;

namespace Nino.Core.Internal
{
    /// <summary>
    /// Reads and writes a <see cref="NinoRun"/> over &lt;T, TFormatter&gt;. The run can be contiguous, strided or sparse.
    /// Each element kind uses its own kernel. The general loops inline into the entry point so dense runs can step
    /// by a constant stride. Reads fill dense runs, while writes skip freed entries in hash tables.
    /// </summary>
    internal static class NinoRuns
    {
        /// <summary>The caller writes the collection length, as for a ring or a gather.</summary>
        public const int NoLength = -1;

        // At one or two elements the formatter loop avoids opening a separate run kernel.
        internal const int ShortRunLimit = 2;

        /// <summary>Writes the elements of <paramref name="values"/> (the count is the caller's).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write<T, TFormatter>(ReadOnlySpan<T> values, ref Writer writer)
            where TFormatter : struct, INinoFormatter<T> =>
            Write<T, TFormatter>(NinoRun.Of(values), true, false, NoLength, ref writer);

        /// <summary>
        /// Writes the length of a run in two segments, then the <paramref name="firstCount"/> elements in a row from
        /// <paramref name="first"/> and the <paramref name="secondCount"/> from <paramref name="second"/>: a ring that wraps (a <c>Queue</c>'s, head to the end of its array,
        /// then from its start), the two-segment form of the one write. Elements of a fixed size take one reservation
        /// and one capacity check for both, each segment its own block (each its own alignment and, on AMD, its own
        /// 4K-aliasing test: the second starts at the array's start); the others write each segment as a run in a row.
        /// A form of the write rather than a second segment in <see cref="NinoRun"/>, whose fields the JIT does not
        /// fold: two more would be read by every loop over a run.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write<T, TFormatter>(ref T first, int firstCount, ref T second, int secondCount,
            ref Writer writer)
            where TFormatter : struct, INinoFormatter<T>
        {
            int count = firstCount + secondCount;
            int block = NinoKind.Stride<T, TFormatter>();
            if (block > 0)
            {
                ref byte target = ref writer.ReserveCounted(count, block);
                NinoElements.WriteBlockRanges<T, TFormatter>(ref target, ref first, firstCount, ref second,
                    secondCount, block);
                return;
            }

            writer.WriteLength(count);
            Write<T, TFormatter>(ref first, firstCount, ref writer);
            Write<T, TFormatter>(ref second, secondCount, ref writer);
        }

        /// <summary>
        /// Writes <paramref name="count"/> elements in a row starting at <paramref name="first"/> (a multi-dimensional
        /// array's; the count is the caller's).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write<T, TFormatter>(ref T first, int count, ref Writer writer)
            where TFormatter : struct, INinoFormatter<T> =>
            Write<T, TFormatter>(MemoryMarshal.CreateReadOnlySpan(ref first, count), ref writer);

        /// <summary>
        /// Writes <paramref name="length"/> (not <see cref="NoLength"/>: the elements in use), then the elements of
        /// <paramref name="run"/>, a run of any stride whose free entries are skipped: a set's or a dictionary's
        /// entries, each the element (a storage element, <see cref="NinoSetEntryFormatter{T,TFormatter}"/>: its items
        /// at their offsets, the rest of its stride skipped), or the values of a set's entries
        /// at the entries' stride (values with references). Never empty: the caller writes an empty collection itself.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write<T, TFormatter>(NinoRun run, int length, ref Writer writer)
            where TFormatter : struct, INinoFormatter<T> =>
            Write<T, TFormatter>(run, false, true, length, ref writer);

        /// <summary>
        /// The one write of a run (#355), every entry point's: writes <paramref name="length"/> first where
        /// <paramref name="counted"/> (a constant: a collection's length), then the entries of <paramref name="run"/>,
        /// those its in-use test says are free (<see cref="NinoRun.InUse"/>) skipped; <paramref name="row"/> (a
        /// constant) where they are values in a row, every one in use, so that nothing reads the run's stride or
        /// in-use test: the JIT does not fold a run's five fields, and the code of a run in a row is that of a span.
        /// By kind: elements of a fixed size in a row without free entries (an entry's stride is its size) as one
        /// block, one capacity check with the length; a polymorphic base's values through its generated loop; strings
        /// and pairs holding them through the string run kernels; others one by one
        /// (<see cref="WriteLoop{T,TFormatter}"/>). Statements, never a conditional expression (?:), here and in every
        /// path inlined into a top-level write: one choosing between two calls that return the writer, or between two
        /// arguments of one, kept the writer of a top-level write of an array of blocks in memory, though that write
        /// never takes the path (asm.py: KeyValuePairs 5 to 38 stack accesses).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Write<T, TFormatter>(NinoRun run, bool row, bool counted, int length, ref Writer writer)
            where TFormatter : struct, INinoFormatter<T>
        {
            int count = run.Count;
            // Elements of a fixed size (NinoKind.Stride): one capacity check for the block, none per element. Raw
            // elements too, as the unmanaged formatters write them: an interface, Stack or Queue of them, or any
            // collection whose formatter is not specialized for them, would otherwise check the capacity per element.
            // A set's entries: the block kernels pack the items out of each.
            // A run of any stride whose values have no references is a set's or a dictionary's entries, each at its
            // own size (values with references have no fixed size): the block kernels take it whole where no entry is
            // free. Its callers write an empty collection themselves, so it never tests for none (a test of the run's
            // count, and the stride compared with the entry's size, cost the sets' writes 160 bytes and 11 stack
            // accesses, asm.py: HashSet<int>).
            int block = NinoKind.Stride<T, TFormatter>();
            if (block > 0 && (row || run.InUse == NinoRun.AllInUse))
            {
                if (counted)
                {
                    ref byte elements = ref writer.ReserveCounted(length, block);
                    if (!row || count != 0)
                        NinoElements.WriteBlock<T, TFormatter>(ref elements, ref Unsafe.As<byte, T>(ref run.First),
                            count);
                }
                else if (count != 0)
                    NinoElements.WriteBlock<T, TFormatter>(ref writer.ReserveElements(count, block),
                        ref Unsafe.As<byte, T>(ref run.First), count);
                return;
            }

            if (typeof(TFormatter) == typeof(StringFormatter) || typeof(TFormatter) == typeof(Utf8StringFormatter))
            {
                WriteStringRun<TFormatter>(run, counted ? length : NoLength, ref writer);
                return;
            }

            // A polymorphic base: its generated loop over the run, with the dispatch inline, a constrained call on the
            // formatter on every target; a pair of them, its value's loop (KeyValuePairFormatter). The intrinsic
            // itself, not NinoUnsafe's: one inlinee more in this method, inlined into every collection's write, left
            // the writer of block arrays' top-level writes in memory (asm.py: ByteIntPairs32 10 to 38 stack accesses).
            if ((RuntimeHelpers.IsReferenceOrContainsReferences<T>() || block <= 0) && NinoKind<TFormatter>.Runs)
            {
                if (counted)
                    writer.WriteLength(length);
                if (!row || count != 0)
                {
#if NET8_0_OR_GREATER
                    if (row && NinoKind<TFormatter>.DenseWriteRuns)
                        default(TFormatter).WriteDenseRun(ref run.First, count, ref writer);
                    else
#endif
                        default(TFormatter).WriteRun(run, ref writer);
                }
                return;
            }

#if NET8_0_OR_GREATER
            // A flat struct's values in a row, however few: one call of the loop its class runs take.
            if (row && typeof(T).IsValueType && RuntimeHelpers.IsReferenceOrContainsReferences<T>() &&
                NinoKind<TFormatter>.DenseWriteRuns)
            {
                if (counted)
                    writer.WriteLength(length);
                if (count != 0)
                    default(TFormatter).WriteDenseRun(ref run.First, count, ref writer);
                return;
            }

#endif
            // Pairs holding strings and flat structs use the formatter's run hook.
            if (typeof(T).IsValueType && NinoCursor.Own<T, TFormatter>() && !ShortFlatValues<T, TFormatter>(count))
            {
                if (counted)
                    writer.WriteLength(length);
                if (!row || count != 0)
                    WriteCursorRun<T, TFormatter>(run, ref writer);

                return;
            }

            // Flat classes take their block driver when every entry is in use. A sparse flat run cannot
            // reach the dense formatter fallback, even in the generic body where row is not constant.
            if (!typeof(T).IsValueType && NinoKind<TFormatter>.Flat)
            {
                if (row || run.InUse == NinoRun.AllInUse || NinoKind<TFormatter>.StridedFlat)
                {
                    if (counted)
                        writer.WriteLength(length);
                    if (count != 0)
                    {
#if NET8_0_OR_GREATER
                        if (row && NinoKind<TFormatter>.DenseWriteRuns)
                            default(TFormatter).WriteDenseRun(ref run.First, count, ref writer);
                        else
#endif
                            default(TFormatter).WriteFlat(run, ref writer);
                    }
                }
                else
                {
                    WriteEach<T, TFormatter>(run, counted ? length : NoLength, ref writer);
                }
                return;
            }

            if (row && NinoKind<TFormatter>.OutlineRow)
            {
                writer.UnsafeSetPosition(WriteCursorRow<T, TFormatter>(ref run.First, count,
                    counted ? length : NoLength, ref writer));
                return;
            }

            // Outline sparse writes, whose in-use test and stride need more live state.
            // A dense run keeps the caller's writer fields promotable through the common loop.
            if (!row && NinoElements.OutlineWriteEach<T, TFormatter>())
            {
                WriteEach<T, TFormatter>(in run, length, ref writer);
                return;
            }

            // The loop stays in this method: a helper of its own was not inlined where the element's formatter
            // writes a collection of its own type (a tree), which added a call per level (SelfTree serialize 0.86x on
            // EPYC 9V74, runner A/B of the rc.10 review head against main 51a7bd18).
            if (counted)
                writer.WriteLength(length);
            if (row)
                WriteLoop<T, TFormatter>(ref run.First, count, Unsafe.SizeOf<T>(), NinoRun.NoKey, NinoRun.AllInUse,
                    ref writer);
            else
                WriteLoop<T, TFormatter>(ref run.First, count, run.Stride, NinoRun.NoKey, run.InUse, ref writer);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int WriteCursorRow<T, TFormatter>(scoped ref byte first, int count, int length,
            ref Writer target)
            where TFormatter : struct, INinoFormatter<T>
        {
            // Only cursor-native formatters may discard the calling writer's context.
            if ((NinoKind<TFormatter>.Traits & NinoBodyTraits.CursorRow) == 0)
            {
                WriteEach<T, TFormatter>(NinoRun.Unscoped(new NinoRun(ref first, count, Unsafe.SizeOf<T>(),
                    NinoRun.NoKey, NinoRun.AllInUse)), length, ref target);
                return target.Position;
            }
            var writer = new Writer(target.UnsafeBuffer);
            writer.UnsafeSetPosition(target.Position);
            if (length != NoLength)
                writer.WriteLength(length);
            if (count > NinoKind<TFormatter>.PrefetchThreshold)
            {
                int end = WriteScattered<T, TFormatter>(ref first, count, writer.UnsafeBuffer, writer.Position);
                if (end >= 0)
                    return end;
            }

            WriteLoop<T, TFormatter>(ref first, count, Unsafe.SizeOf<T>(), NinoRun.NoKey, NinoRun.AllInUse, ref writer);
            return writer.Position;
        }

        /// <summary>
        /// Writes a long row from <paramref name="position"/> of <paramref name="buffer"/> where its objects lie
        /// scattered, each warmed ahead (<see cref="NinoPrefetch"/>), and returns the position after it; -1, nothing
        /// written, where they do not. Its own writer: one whose address the caller passed here would stay in memory,
        /// and the caller's loop would load and store its cursor for every element (1,000 events: 1.22 of the time).
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static int WriteScattered<T, TFormatter>(scoped ref byte first, int count, NinoArrayBufferWriter buffer,
            int position)
            where TFormatter : struct, INinoFormatter<T>
        {
            var writer = new Writer(buffer);
            writer.UnsafeSetPosition(position);
            return NinoPrefetch.TryWriteRow<T, TFormatter>(ref first, count, Unsafe.SizeOf<T>(), ref writer)
                ? writer.Position
                : -1;
        }

        /// <summary>
        /// Writes the entries of <paramref name="run"/> (any stride, free entries skipped), preceded by
        /// <paramref name="length"/> when the caller has not already written it.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void WriteEach<T, TFormatter>(scoped in NinoRun run, int length, ref Writer writer)
            where TFormatter : struct, INinoFormatter<T>
        {
            if (length != NoLength)
                writer.WriteLength(length);
            if (!typeof(T).IsValueType && run.Count > NinoKind<TFormatter>.PrefetchThreshold &&
                NinoPrefetch.TryWrite<T, TFormatter>(in run, ref writer))
                return;
            WriteLoop<T, TFormatter>(ref run.First, run.Count, run.Stride, NinoRun.NoKey, run.InUse, ref writer);
        }

        /// <summary>Writes nested groups through their counted runs with one local writer for the outer run.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void WriteNested<T, TFormatter>(NinoRun run, ref Writer writer)
            where TFormatter : struct, INinoFormatter<T>
        {
            Writer local = default;
            writer.CopyTo(ref local);
            WriteLoop<T, TFormatter>(ref run.First, run.Count, run.Stride, run.Key, run.InUse, ref local);
            local.CopyTo(ref writer);
        }

        /// <summary>Writes counted groups whose outer storage is only available by enumeration.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void WriteNested<T, TFormatter>(IEnumerable<T> groups, int count, ref Writer writer)
            where TFormatter : struct, INinoFormatter<T>
        {
            writer.WriteLength(count);
            var items = groups.GetEnumerator();
            try
            {
                WriteEnumeratedItems<T, TFormatter, IEnumerator<T>>(ref items, count, ref writer, validateCount: false);
            }
            finally
            {
                items?.Dispose();
            }
        }

        /// <summary>Writes forward from a public enumerator, checking or patching the count.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void WriteEnumerated<T, TFormatter, TEnumerator>(TEnumerator items, int count,
            ref Writer writer)
            where TFormatter : struct, INinoFormatter<T>
            where TEnumerator : IEnumerator<T>
        {
            try
            {
                int patch = WriteLengthOrReserve(count, ref writer);
                int written = WriteCheckedEnumeratedItems<T, TFormatter, TEnumerator>(ref items, count, ref writer);
                if (patch >= 0)
                    writer.PatchInt32(patch, written);
            }
            finally
            {
                items.Dispose();
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int WriteLengthOrReserve(int count, ref Writer writer)
        {
            if (count < 0)
                return writer.ReserveInt32();
            writer.WriteLength(count);
            return -1;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int WriteCheckedEnumeratedItems<T, TFormatter, TEnumerator>(ref TEnumerator items, int count,
            ref Writer writer)
            where TFormatter : struct, INinoFormatter<T>
            where TEnumerator : IEnumerator<T>
        {
            int limit = count < 0 ? int.MaxValue : count;
            int written = WriteEnumeratedItems<T, TFormatter, TEnumerator>(ref items, limit, ref writer,
                validateCount: true);
            if ((count >= 0 && written != count) || (written == limit && items.MoveNext()))
                NinoThrow.ModifiedDuringWrite();
            return written;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int WriteEnumeratedItems<T, TFormatter, TEnumerator>(ref TEnumerator items, int limit,
            ref Writer writer, bool validateCount)
            where TFormatter : struct, INinoFormatter<T>
            where TEnumerator : IEnumerator<T>
        {
            int written = 0;
            while ((!validateCount || written < limit) && items.MoveNext())
            {
                default(TFormatter).Serialize(items.Current, ref writer);
                if (validateCount)
                    written++;
            }
            return written;
        }

        /// <summary>Writes active entries at their stride, emitting a key when the run has one.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void WriteLoop<T, TFormatter>(scoped ref byte value, int count, int stride, int key, int inUse,
            ref Writer writer)
            where TFormatter : struct, INinoFormatter<T>
        {
            // By reference, not by index: a span's length is not known to the JIT to be positive (a list's count, for
            // one), and over a loop with a call in it each element kept a bounds check of its own.
            // Each piece tested here, against the constants the callers pass, before it is called: a call whose
            // test folds inside it is still imported, and takes from the caller's inlining budget (an array of
            // sealed classes holding a raw array, inlined into its top-level write, ran out of budget and called its
            // writer's properties: asm.py, AppData Events 19 to 109 stack accesses).
            for (int left = count; left > 0; left--, value = ref Unsafe.Add(ref value, stride))
            {
                if (inUse != NinoRun.AllInUse && NinoRun.Skips(ref value, inUse))
                    continue;
                if (key != NinoRun.NoKey)
                    NinoRun.WriteKey(ref value, key, ref writer);
                if (RuntimeHelpers.IsReferenceOrContainsReferences<T>())
                    default(TFormatter).Serialize(Unsafe.As<byte, T>(ref value), ref writer);
                else
                    NinoElements.WriteOne<T, TFormatter>(in Unsafe.As<byte, T>(ref value), ref writer);
            }
        }

        /// <summary>
        /// The <see cref="NinoRun.Key"/> (without its offset) that a polymorphic value's generated loop writes the keys
        /// of a pair's run with: a string in the default encoding, or a key whose memory is its wire form (raw without
        /// padding, or a block that is its memory, <see cref="NinoBlockPlan{T,TFormatter}.IsMemory"/>) as its bytes;
        /// else <see cref="NinoRun.NoKey"/>, and the pairs are written value by value. A JIT-time constant for strings
        /// and keys with references.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int KeyOf<TKey, TKeyFormatter>() where TKeyFormatter : struct, INinoFormatter<TKey>
        {
            if (NinoKind<TKeyFormatter>.IsString)
                return NinoRun.KeyAt(0, -1);
            if (RuntimeHelpers.IsReferenceOrContainsReferences<TKey>() || !BitConverter.IsLittleEndian)
                return NinoRun.NoKey;
#if NET8_0_OR_GREATER
            // Fixed-width primitives have neither a platform-dependent layout nor padding.
            if (typeof(TKey).IsPrimitive && typeof(TKey) != typeof(IntPtr) && typeof(TKey) != typeof(UIntPtr) &&
                typeof(INinoRawFormatter).IsAssignableFrom(typeof(TKeyFormatter)))
                return NinoRun.KeyAt(0, Unsafe.SizeOf<TKey>());
#endif
            return Keys<TKey, TKeyFormatter>.Key;
        }

        private static class Keys<TKey, TKeyFormatter> where TKeyFormatter : struct, INinoFormatter<TKey>
        {
            public static readonly int Key = Decide();

            private static int Decide()
            {
                var kind = NinoKind.Of<TKey, TKeyFormatter>();
                int size = NinoKind.Stride<TKey, TKeyFormatter>();
                bool memory = kind == NinoElementKind.Raw && !NinoLayout<TKey>.HasPadding ||
                              kind == NinoElementKind.Block && NinoBlockPlan<TKey, TKeyFormatter>.IsMemory;
                return memory && size is > 0 and < 0xFF ? NinoRun.KeyAt(0, size) : NinoRun.NoKey;
            }
        }

        /// <summary>Reads into the elements of <paramref name="values"/>, reusing the existing values.</summary>
        /// <param name="prechecked">The collection length already proved its entire fixed-stride payload fits.</param>
        /// <param name="fresh">
        /// The elements are new storage that nobody sees before the read returns (a rented chunk, the slots past an
        /// empty ring's count): raw values Nino checks are then checked while they are copied
        /// (<see cref="NinoChecks.CopyValues{T}"/>).
        /// </param>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Read<T, TFormatter>(scoped Span<T> values, ref Reader reader, bool prechecked = false,
            bool fresh = false)
            where TFormatter : struct, INinoFormatter<T> =>
            Read<T, TFormatter>(ref MemoryMarshal.GetReference(values), values.Length, ref reader, prechecked, fresh);

        /// <summary>Reads into unpublished scratch storage, where the keyed run can fill each pair in place.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void ReadFresh<T, TFormatter>(scoped Span<T> values, ref Reader reader)
            where TFormatter : struct, INinoFormatter<T>
        {
            // Written out, as ListFormatter.ReadElements says.
            if (typeof(TFormatter) == typeof(StringFormatter) || typeof(TFormatter) == typeof(Utf8StringFormatter))
            {
                ref byte cursor = ref NinoStringRuns.ReadDense<T, TFormatter>(NinoRun.Of<T>(values), default,
                    ref reader.Peek(), reader.Remaining, out int bytesLeft, fresh: true);
                reader.GiveCursor(ref cursor, bytesLeft);
                return;
            }

            if (typeof(T).IsValueType && (RuntimeHelpers.IsReferenceOrContainsReferences<T>() ||
                NinoKind.Of<T, TFormatter>() == NinoElementKind.PerValue) &&
                NinoKind<TFormatter>.ReadRuns)
            {
                if (!values.IsEmpty)
                    ReadFreshPairs<T, TFormatter>(values, ref reader);
                return;
            }

            Read<T, TFormatter>(values, ref reader, fresh: true);
        }

        // CA1517 (newer SDKs) sees only the ReadOnlySpan conversion: ReadRun fills the values the run points at.
#pragma warning disable CA1517
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ReadFreshPairs<T, TFormatter>(scoped Span<T> values, ref Reader reader)
            where TFormatter : struct, INinoFormatter<T>
        {
            var run = NinoRun.Unscoped(NinoRun.Of((ReadOnlySpan<T>)values));
            ReadFormattedRun<TFormatter>(in run, ref reader, flat: false);
        }
#pragma warning restore CA1517

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void ReadFormattedRun<TFormatter>(in NinoRun run, ref Reader reader, bool flat)
            where TFormatter : struct, INinoFormatter
        {
            if (flat)
                default(TFormatter).ReadFlat(run, ref reader);
            else
                default(TFormatter).ReadRun(in run, ref reader);
        }

        /// <summary>
        /// The one read of values in a row (#355), every entry point's: an array's, a list's backing array, a ring's
        /// from its start, a chunk, reusing the existing values; the caller publishes what it filled (a list's count,
        /// a ring's head and tail). By kind, as <see cref="Write{T,TFormatter}(NinoRun, bool, bool, int, ref Writer)"/>:
        /// raw values, slots and blocks as one block, strings and pairs holding them through the string run kernels,
        /// others one by one (<see cref="ReadLoop{T,TFormatter}"/>, which a set's and a dictionary's entries, a run of
        /// any stride, take from <see cref="NinoEntries{TEntry,TFormatter,TTable}"/>).
        /// </summary>
        /// <param name="prechecked">The collection length already proved its entire fixed-stride payload fits.</param>
        /// <param name="fresh">See <see cref="Read{T,TFormatter}(Span{T}, ref Reader, bool, bool)"/>.</param>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Read<T, TFormatter>(ref T first, int count, ref Reader reader, bool prechecked = false,
            bool fresh = false)
            where TFormatter : struct, INinoFormatter<T>
        {
            // Test each fixed kind's readonly field directly. Through a local kind, the JIT can import
            // the other branches before folding the kind and keep the caller's reader in memory.
            // Raw elements: one bounds check and one block copy (see Write). Values Nino checks (bools, Untrusted
            // mode's fields: NinoLayout<T>.CopiesAsIs false) take the checked copy, out of line
            // (NinoChecks.CopyValues): it never leaves a value the check rejects where anyone sees it, so every
            // collection reading raw values block-checks them (an ArraySegment, a Queue or an ImmutableArray of bools
            // read one by one before).
            if (!RuntimeHelpers.IsReferenceOrContainsReferences<T>() &&
                NinoKind<T, TFormatter>.Kind == NinoElementKind.Raw)
            {
                ref byte destination = ref Unsafe.As<T, byte>(ref first);
                ref byte source = ref TakeElements(ref reader, count, Unsafe.SizeOf<T>(), prechecked);
                if (NinoKind<T, TFormatter>.Check != NinoReadCheck.None)
                {
                    if (count != 0)
                        NinoChecks.CopyValues<T>(ref destination, ref source, count, fresh);
                    return;
                }

                // NinoUnsafe.CopyElements' steps for these lists and rings, written out (#295): called, or with its
                // Arm64 copy of 65 to 128 bytes for any T, it left NinoRuns.Read out of line in IList<int?>'s read
                // (asm.py --inline: "inline exceeds budget", 16 to 24 stack accesses); the JIT prices every IL byte.
                uint bytes = (uint)count * (uint)Unsafe.SizeOf<T>();
#if NET8_0_OR_GREATER
                if (Unsafe.SizeOf<T>() == 1 && NinoUnsafe.IsArm64Short(bytes))
                    NinoUnsafe.CopyArm64ShortMayOverlap(ref destination, ref source, bytes);
                else
#endif
                    NinoUnsafe.CopyToNew(ref destination, ref source, bytes);
                return;
            }

            if (!RuntimeHelpers.IsReferenceOrContainsReferences<T>() &&
                NinoKind<T, TFormatter>.Kind == NinoElementKind.Slot)
            {
                // The kernels check the presence bytes and take the slots in one pass over the block.
                if (count != 0)
                    ReadSlots<T, TFormatter>(ref first, count, ref reader, prechecked);
                return;
            }

            // Blocks as one run, except in Untrusted mode where their fields need checks (ReadSize -1): one by one.
            if (!RuntimeHelpers.IsReferenceOrContainsReferences<T>() &&
                NinoKind<T, TFormatter>.Kind == NinoElementKind.Block)
            {
                int block = NinoBlockCollections.ReadSize<T, TFormatter>();
                if (block > 0)
                {
                    NinoBlockCollections.ReadReachable<T, TFormatter>(
                        ref TakeElements(ref reader, count, block, prechecked), ref first, count, block);
                    return;
                }
            }

            // Empty collections (the leaves of a tree) skip the call and the copies of the reader in and out.
            if (count == 0)
                return;

            // Strings and pairs holding them: the string run kernels, with the data and the bytes left, not the reader,
            // which stays in the caller's registers. Raw values and blocks that reach here are read one by one with
            // their checks, as before.
            if (RuntimeHelpers.IsReferenceOrContainsReferences<T>() && NinoCursor.Own<T, TFormatter>() &&
                !ShortFlatValues<T, TFormatter>(count))
            {
                var run = new NinoRun(ref Unsafe.As<T, byte>(ref first), count, Unsafe.SizeOf<T>(),
                    NinoRun.NoKey, NinoRun.AllInUse);
                ReadCursorRun<T, TFormatter>(run, ref reader);
                return;
            }

            if (typeof(T).IsValueType)
                reader = ReadEachValue<T, TFormatter>(ref first, count, reader);
            else
                ReadClassElements<T, TFormatter>(ref first, count, ref reader);
        }

        /// <summary>
        /// Whether a run of <paramref name="count"/> values is a flat struct's (#355) too short for the flat kernels
        /// (under <see cref="NinoFlatRuns.MinRun"/>): it is read, and written where its formatter has no
        /// <c>WriteDenseRun</c> (whose one loop takes any count), by the loops of values one at a time.
        /// Through the kernels, out of line twice, a run of one flat struct wrote in 2.1 times main's time and one of a
        /// version-tolerant struct 2.8 (their fixed cost; Tier1, local, alternated). The count first: the static
        /// after it only for short runs.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool ShortFlatValues<T, TFormatter>(int count) where TFormatter : struct, INinoFormatter<T> =>
            typeof(T).IsValueType && count < NinoFlatRuns.MinRun && NinoKind<TFormatter>.Flat;

        /// <summary>
        /// Writes a run of flat values or pairs containing strings through its formatter. The count is already written.
        /// Out of line, one call in the loops inlined into every collection: the kernels' dispatch inline there spent
        /// their callers' inlining budgets (asm.py: KeyValuePairs, NullableGridInts and BlockingCollection
        /// serialized with their writers in memory).
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteCursorRun<T, TFormatter>(scoped in NinoRun run, ref Writer writer)
            where TFormatter : struct, INinoFormatter<T>
        {
            if (NinoKind<TFormatter>.Flat)
                default(TFormatter).WriteFlat(NinoRun.Unscoped(run), ref writer);
            else if (NinoKind<TFormatter>.CursorItem)
                NinoStringRuns.Write(run, default(TFormatter), ref writer);
            else
                default(TFormatter).WriteCursorRun(run, ref writer);
        }

        /// <summary>
        /// Keeps the short-string kernel and its growth continuation behind one call in a generated body.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void WriteStringSpan<TFormatter>(ref byte first, int count, ref Writer writer)
            where TFormatter : struct, INinoFormatter
        {
            writer.WriteLength(count);
            WriteStringRun<TFormatter>(ref first, count, IntPtr.Size, NinoRun.AllInUse, NoLength, ref writer);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteStringRun<TFormatter>(scoped in NinoRun run, int length, ref Writer writer)
            where TFormatter : struct, INinoFormatter =>
            WriteStringRun<TFormatter>(ref run.First, run.Count, run.Stride, run.InUse, length, ref writer);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WriteStringRun<TFormatter>(ref byte first, int count, int stride, int inUse, int length,
            ref Writer writer)
            where TFormatter : struct, INinoFormatter
        {
            if (length != NoLength)
                writer.WriteLength(length);
            if (count == 0)
                return;

            if (count <= ShortRunLimit && inUse == NinoRun.AllInUse)
            {
                Writer local = default;
                writer.CopyCursorTo(ref local);
                NinoStringRuns.WriteOne(default(TFormatter), ref first, ref local);
                if (count == ShortRunLimit)
                    NinoStringRuns.WriteOne(default(TFormatter), ref NinoRun.Next(ref first, stride), ref local);
                local.CopyCursorTo(ref writer);
                return;
            }

            NinoStringRuns.Write(ref first, count, stride, inUse, default(TFormatter), ref writer);
        }

        /// <summary>
        /// As <see cref="WriteCursorRun{T,TFormatter}"/>, the read in place. The data and the bytes left go to the call,
        /// not the reader, which stays in the caller's registers.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ReadCursorRun<T, TFormatter>(scoped NinoRun run, ref Reader reader)
            where TFormatter : struct, INinoFormatter<T>
        {
            // A generated struct whose body is flat (#355): its chain of items, in place.
            if (typeof(T).IsValueType && NinoKind<TFormatter>.Flat)
            {
                var flatRun = NinoRun.Unscoped(run);
                reader = ReadFlatValues<T, TFormatter>(in flatRun, reader);
            }
            else
                reader.UnsafeAdvance(ReadCursorRun<T, TFormatter>(run, ref reader.Peek(), reader.Remaining));
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static Reader ReadFlatValues<T, TFormatter>(scoped in NinoRun run, Reader reader)
            where TFormatter : struct, INinoFormatter<T>
        {
            var destination = NinoRun.Unscoped(run);
            ReadFormattedRun<TFormatter>(in destination, ref reader, flat: true);
            return reader;
        }

        /// <summary>The read of <see cref="ReadCursorRun{T,TFormatter}(NinoRun, ref Reader)"/> from the data at
        /// <paramref name="data"/> (<paramref name="end"/> bytes); returns the bytes read.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int ReadCursorRun<T, TFormatter>(scoped in NinoRun run, ref byte data, int end)
            where TFormatter : struct, INinoFormatter<T>
        {
            if (!NinoCursor.FormatterItem<TFormatter>())
                return default(TFormatter).ReadCursorRun(run, ref data, end);

            NinoStringRuns.ReadDense<T, TFormatter>(run, default, ref data, end, out int bytesLeft);
            return end - bytesLeft;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ref byte TakeElements(ref Reader reader, int count, int stride, bool prechecked) =>
            ref (prechecked ? ref reader.UnsafeAdvance(count * stride) : ref reader.ReadElements(count, stride));

        /// <summary>Copies the raw payload after the adapter has bounded its byte count and checked its layout.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void CopyPrecheckedRaw(ref byte destination, ref Reader reader, int bytes, bool mayOverlap,
            bool preferShortCopy = false)
        {
            ref byte source = ref reader.UnsafeAdvance(bytes);
            NinoUnsafe.CopyElements(ref destination, ref source, (uint)bytes, mayOverlap, preferShortCopy);
        }

        // The caller has selected a readable raw or block stride. Only private storage can use
        // a fused copy without first validating the entire payload.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static T[] ReadNewArray<T, TFormatter>(ReadOnlySpan<byte> data, int stride)
            where TFormatter : struct, INinoFormatter<T>
        {
            if (!Reader.TryReadFixedCount(data, stride, out int count))
                return null;
            if (count == 0)
                return Array.Empty<T>();
            bool raw = NinoKind<T, TFormatter>.Kind == NinoElementKind.Raw;
            var value = NinoUnsafe.NewArray<T>(count, raw || NinoBlockPlan<T, TFormatter>.Mapped);
            ref byte source = ref Unsafe.Add(ref MemoryMarshal.GetReference(data), NinoWire.LengthSize);
            ref T first = ref NinoUnsafe.GetArrayDataReference(value);
            if (raw)
                NinoPayload.ReadRaw<T>(ref Unsafe.As<T, byte>(ref first), ref source, count, fresh: true, mayOverlap: false);
            else
                NinoBlockCollections.ReadAll<T, TFormatter>(ref source, ref first, count, stride);
            return value;
        }

        /// <summary>Fills a fixed-width list and publishes it after the selected payload read succeeds.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void ReadFixedList<TList, T, TPayload>(ref TList value, int length, ref Reader reader,
            bool plain) where TList : List<T> where TPayload : struct, IFixedListPayload<T>
        {
            TPayload payload = default;
            var list = value ?? (plain
                ? ListAccess.CreateOverwritten<TList, T>(length, payload.Uninitialized, plain: true)
                : ListAccess.CreateOverwritten<TList, T>(length, payload.Uninitialized));
            var span = ListAccess.Open(list, length, overwritten: true, out var buffer);
            // A derived type can obtain its backing storage from an externally supplied factory.
            payload.Read(span, ref reader, reused: value != null || typeof(TList) != typeof(List<T>));
            ListAccess.Close(list, length, buffer);
            value = list;
        }

        internal interface IFixedListPayload<T>
        {
            bool Uninitialized { get; }
            void Read(Span<T> destination, ref Reader reader, bool reused);
        }

        internal readonly struct RawListPayload<T> : IFixedListPayload<T> where T : unmanaged
        {
            public bool Uninitialized => true;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Read(Span<T> destination, ref Reader reader, bool reused) =>
                reader.ReadUnmanagedRaw(destination, fresh: !reused);
        }

        internal readonly struct SlotListPayload<T> : IFixedListPayload<T?> where T : unmanaged
        {
            public bool Uninitialized => NinoNullables<T>.Raw;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Read(Span<T?> destination, ref Reader reader, bool reused) =>
                NinoNullables<T>.ReadPrechecked(destination, ref reader,
                    reused ? NinoNullables<T>.Storage.Reused : NinoNullables<T>.Storage.Fresh);
        }

        // Preflight an existing list (including storage supplied by a derived-type factory) before
        // changing its count. A new plain list publishes the backing array only after the fused copy.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void ReadCheckedList<TList, T, TFormatter>(ref TList value, int length, ref Reader reader, bool plain)
            where TList : List<T>
            where TFormatter : struct, INinoFormatter<T>
        {
            bool raw = NinoKind<T, TFormatter>.Kind == NinoElementKind.Raw;
            int stride = NinoKind<T, TFormatter>.Stride;
            ref byte source = ref reader.UnsafeAdvance(length * stride);
            bool exact = typeof(TList) == typeof(List<T>);
            bool reused = value != null || !exact;
            if (reused && length != 0)
            {
                if (raw)
                    NinoChecks.Bools(ref source, length);
                else
                    NinoBlockCollections.Validate<T, TFormatter>(ref source, length, stride);
            }

            if (exact && CollectionViews.List)
            {
                if (value == null)
                {
                    bool uninitialized = raw;
#if NET8_0_OR_GREATER
                    uninitialized |= length > (NinoUnsafe.MinUninitializedArrayBytes - 1) / Unsafe.SizeOf<T>();
#endif
                    var created = ListAccess.CreateOverwritten<TList, T>(length, uninitialized, plain: true);
                    ref T first = ref NinoUnsafe.GetArrayDataReference(CollectionFields.Items<T>(created));
                    ReadChecked<T, TFormatter>(ref source, ref first, length, stride, false);
                    value = created;
                }
                else
                {
                    ref T first = ref ListAccess.SetCountOverwritten(value, length);
                    ReadChecked<T, TFormatter>(ref source, ref first, length, stride, true);
                }
                return;
            }

            var list = value ?? ListAccess.CreateOverwritten<TList, T>(length, uninitialized: true, plain);
            var span = ListAccess.Open(list, length, overwritten: true, out var buffer);
            ReadChecked<T, TFormatter>(ref source, ref MemoryMarshal.GetReference(span), length, stride, reused);
            ListAccess.Close(list, length, buffer);
            value = list;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void ReadChecked<T, TFormatter>(ref byte source, ref T first, int count, int stride, bool reused)
            where TFormatter : struct, INinoFormatter<T>
        {
            if (count == 0)
                return;
            if (NinoKind<T, TFormatter>.Kind == NinoElementKind.Raw)
            {
                ref byte destination = ref Unsafe.As<T, byte>(ref first);
                if (reused)
                    MemoryMarshal.CreateReadOnlySpan(ref source, count).CopyTo(MemoryMarshal.CreateSpan(ref destination, count));
                else
                    NinoChecks.CopyBools(ref destination, ref source, count, fresh: true);
            }
            else if (reused)
                NinoBlockCollections.ReadValidated<T, TFormatter>(ref source, ref first, count, stride);
            else
                NinoBlockCollections.ReadPrivate<T, TFormatter>(ref source, ref first, count, stride);
        }

        /// <summary>Reads fixed nullable slots after the length check, preserving the array's publication policy.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void ReadNullableArray<T>(ref T?[] value, int length, ref Reader reader) where T : unmanaged
        {
            if (NinoNullables<T>.Raw)
            {
                var current = value;
                var array = NinoElements.NewOrSame(current, length);
                NinoNullables<T>.ReadPrechecked(array, ref reader,
                    array == current ? NinoNullables<T>.Storage.Reused : NinoNullables<T>.Storage.Fresh);
                NinoElements.Publish(ref value, current, array);
                return;
            }

            NinoNullables<T>.ReadPrechecked(
                NinoElements.EnsureLength<T?, UnmanagedNullableFormatter<T>>(ref value, length, overwritten: true),
                ref reader);
        }

        /// <summary>Reads <paramref name="count"/> slots (not 0), their bytes checked first unless
        /// <paramref name="prechecked"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void ReadSlots<T, TFormatter>(ref T first, int count, ref Reader reader, bool prechecked)
            where TFormatter : struct, INinoFormatter<T>
        {
            if (!prechecked && (ulong)(uint)count * (uint)NinoKind.Stride<T, TFormatter>() > (uint)reader.Remaining)
                NinoThrow.EndOfData();
            default(TFormatter).ReadSlots(MemoryMarshal.CreateSpan(ref first, count), ref reader);
        }

        // The outlined value fallback cannot take the address of a caller's reader on the block fast path.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static Reader ReadEachValue<T, TFormatter>(scoped ref T item, int count, Reader reader)
            where TFormatter : struct, INinoFormatter<T>
        {
            ref byte first = ref Unsafe.As<T, byte>(ref item);
            if (!RuntimeHelpers.IsReferenceOrContainsReferences<T>() &&
                NinoKind.Of<T, TFormatter>() == NinoElementKind.PerValue && NinoKind<TFormatter>.CursorItem)
            {
                var run = new NinoRun(ref first, count, Unsafe.SizeOf<T>(), NinoRun.NoKey, NinoRun.AllInUse);
                reader.UnsafeAdvance(NinoStringRuns.Read(run, default(TFormatter), ref reader.Peek(),
                    reader.Remaining, default(NinoStringRuns.InPlace)));
            }
            else
                ReadLoop<T, TFormatter>(ref first, count, Unsafe.SizeOf<T>(), ref reader);
            return reader;
        }

        /// <summary>
        /// Whether a run takes the flat kernels. One value does where they are inlined into the run (a body of one size);
        /// elsewhere their set-up, or a forwarded run's virtual call, costs more than the formatter's own read. Short
        /// typed runs use the ordinary loop, which already reads their type ids.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool UseFlatClassRead<TFormatter>(int count) where TFormatter : struct, INinoFormatter =>
            NinoKind<TFormatter>.Flat &&
#if NET8_0_OR_GREATER
            (count > 1 || typeof(INinoFixedBody).IsAssignableFrom(typeof(TFormatter))) &&
#else
            (count > 1 || FixedBody<TFormatter>.Is) &&
#endif
            (count >= NinoFlatRuns.MinTypedReadRun || (NinoKind<TFormatter>.Traits & NinoBodyTraits.Dispatches) == 0);

#if !NET8_0_OR_GREATER
        // Asked once: Mono and IL2CPP do not fold the type test, so every run of one value would ask reflection.
        private static class FixedBody<TFormatter>
        {
            internal static readonly bool Is = typeof(INinoFixedBody).IsAssignableFrom(typeof(TFormatter));
        }
#endif

        /// <summary>
        /// Reads a nonempty run of references for an array or list that opened its slots itself. A short run of a
        /// base's values is one call, the hierarchy's own loop; every other run takes
        /// <see cref="ReadClassElements{T,TFormatter}"/>.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void ReadReferences<T, TFormatter>(scoped ref T first, int count, ref Reader reader)
            where TFormatter : struct, INinoFormatter<T>
        {
            if (NinoKind<TFormatter>.ReadRuns && (NinoKind<TFormatter>.Traits & NinoBodyTraits.Dispatches) != 0 &&
                count <= NinoKind<TFormatter>.PrefetchThreshold && !UseFlatClassRead<TFormatter>(count))
            {
                var run = NinoRun.Unscoped(new NinoRun(ref Unsafe.As<T, byte>(ref first), count, Unsafe.SizeOf<T>(),
                    NinoRun.NoKey, NinoRun.AllInUse));
                default(TFormatter).ReadRun(in run, ref reader);
                return;
            }

            ReadClassElements<T, TFormatter>(ref first, count, ref reader);
        }

        /// <summary>
        /// Reads a nonempty class run, using the same loop or generated run hook for each collection. The loops are
        /// written out: .NET 8 inlines no helper that is generic over the class, so a run paid for a lookup and a call.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void ReadClassElements<T, TFormatter>(scoped ref T item, int count, ref Reader reader)
            where TFormatter : struct, INinoFormatter<T>
        {
            if (count > NinoKind<TFormatter>.PrefetchThreshold &&
                NinoPrefetch.TryReadRow<T, TFormatter>(ref Unsafe.As<T, byte>(ref item), count, Unsafe.SizeOf<T>(), ref reader))
                return;
            ref byte first = ref Unsafe.As<T, byte>(ref item);
            bool flat = UseFlatClassRead<TFormatter>(count);
            if (flat || NinoKind<TFormatter>.ReadRuns)
            {
                var run = NinoRun.Unscoped(new NinoRun(ref first, count, Unsafe.SizeOf<T>(), NinoRun.NoKey,
                    NinoRun.AllInUse));
                ReadFormattedRun<TFormatter>(in run, ref reader, flat);
                return;
            }

#if NET8_0_OR_GREATER
            // Bodies that read only the data and the position share a local reader of those two: through the caller's,
            // every member loads and stores both. The rest of the reader stays behind, as x64 has no registers for it.
            // Written out here: AOT compiles a helper generic over the class once more for each type.
            if (typeof(INinoCursorBody).IsAssignableFrom(typeof(TFormatter)) && reader.Depth < NinoDepth.Inline)
            {
                Reader local = default;
                reader.CopyCursorTo(ref local);
                for (; count > 0; count--, item = ref Unsafe.Add(ref item, 1))
                    default(TFormatter).Deserialize(ref local, ref item);
                local.CopyPositionTo(ref reader);
                return;
            }
#endif
            for (; count > 0; count--, item = ref Unsafe.Add(ref item, 1))
                default(TFormatter).Deserialize(ref reader, ref item);
        }

        /// <summary>
        /// The one loop that reads a run's values one by one (the other kinds are kernels): <paramref name="count"/>
        /// entries <paramref name="stride"/> bytes apart from <paramref name="value"/>, each read in place as a run of
        /// its kind reads it (a slot as a slot). Inlined into each entry point, a run in a row stepping by a constant.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void ReadLoop<T, TFormatter>(scoped ref byte value, int count, int stride, ref Reader reader)
            where TFormatter : struct, INinoFormatter<T>
        {
            for (int left = count; left > 0; left--, value = ref Unsafe.Add(ref value, stride))
            {
                if (RuntimeHelpers.IsReferenceOrContainsReferences<T>())
                    default(TFormatter).Deserialize(ref reader, ref Unsafe.As<byte, T>(ref value));
                else
                    NinoElements.ReadOne<T, TFormatter>(ref reader, ref Unsafe.As<byte, T>(ref value));
            }
        }

        /// <summary>
        /// Whether a run of <typeparamref name="T"/>'s values is read as one block: raw values and blocks read as one
        /// (<see cref="NinoBlockCollections.ReadSize{T,TFormatter}"/>; not in Untrusted mode where their fields need
        /// checks). Their bytes are <see cref="NinoKind.Stride{T,TFormatter}"/>. A JIT-time constant.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool ScattersItems<T, TFormatter>() where TFormatter : struct, INinoFormatter<T> =>
            NinoKind.Of<T, TFormatter>() == NinoElementKind.Raw ||
            NinoKind.Of<T, TFormatter>() == NinoElementKind.Block && NinoBlockCollections.ReadSize<T, TFormatter>() > 0;
    }

    /// <summary>
    /// Copies an already bounded raw payload (#295). The checked copy never publishes a rejected value.
    /// <see cref="NinoRuns"/> spells these steps out: the additional inline level exhausted the JIT's budget
    /// for the queue read (508 to 600 bytes).
    /// </summary>
    internal static class NinoPayload
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void ReadRaw<T>(scoped ref byte destination, scoped ref byte source, int count, bool fresh,
            bool mayOverlap)
        {
            if (NinoLayout<T>.Check == NinoReadCheck.Fused)
            {
                if (count != 0)
                    NinoChecks.CopyBools(ref destination, ref source, count, fresh);
            }
            else if (NinoLayout<T>.CopiesAsIs)
                NinoUnsafe.CopyElements(ref destination, ref source, (uint)count * (uint)Unsafe.SizeOf<T>(), mayOverlap);
            else if (count != 0)
                NinoChecks.CopyValues<T>(ref destination, ref source, count, fresh);
        }
    }
}
