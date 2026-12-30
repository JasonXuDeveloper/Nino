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
    internal static partial class NinoRuns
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

        /// <summary>Writes the count of <paramref name="values"/>, then its elements.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteCounted<T, TFormatter>(ReadOnlySpan<T> values, ref Writer writer)
            where TFormatter : struct, INinoFormatter<T> =>
            Write<T, TFormatter>(NinoRun.Of(values), true, true, values.Length, ref writer);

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
        /// entries, each the element (a storage element, <see cref="NinoEntryFormatter{TEntry,T,TFormatter}"/>: its
        /// items at their offsets, the rest of its stride skipped), or the values of a set's entries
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
        /// block, one capacity check with the length; strings through the item loop (<see cref="NinoItemRuns"/>);
        /// values whose formatter has a loop for them (<see cref="INinoFormatter.HasRunLoop"/>) through it; others one
        /// by one (<see cref="WriteLoop{T,TFormatter}"/>). Statements, never a conditional expression (?:), here and in
        /// every path inlined into a top-level write: one choosing between two calls that return the writer, or between
        /// two arguments of one, kept the writer of a top-level write of an array of blocks in memory, though that
        /// write never takes the path (asm.py: KeyValuePairs 5 to 38 stack accesses).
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
            // The type first, which the JIT folds while it imports the test: of a class's elements, never blocks, it
            // inlined the arm all the same, 60 methods for each level of nested collections, and then ran out of depth
            // and budget where the inner collection is written (a List<List<string>>: ten calls for each inner list).
            if (typeof(T).IsValueType && block > 0 && (row || run.InUse == NinoRun.AllInUse))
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
                if (row && count != 0)
                {
                    NinoItemRuns.Write(default(NinoItemRuns.Packed<nint>), default(TFormatter), ref run.First, count,
                        counted, ref writer);
                    return;
                }

                if (counted)
                    writer.WriteLength(length);
                if (!row)
                    NinoItemRuns.Write(in run, default(TFormatter), ref writer);
                return;
            }

            // Values whose formatter has a loop for them (a base's, a flat type's, a group's, a pair's): a constrained
            // call on the formatter on every target. The intrinsic itself, not NinoUnsafe's: one inlinee more in this
            // method, inlined into every collection's write, left the writer of block arrays' top-level writes in
            // memory (asm.py: ByteIntPairs32 10 to 38 stack accesses).
            if ((RuntimeHelpers.IsReferenceOrContainsReferences<T>() || block <= 0) && NinoKind<TFormatter>.Runs)
            {
                if (row && count != 0)
                {
                    default(TFormatter).WriteRow(ref run.First, count, counted, ref writer);
                    return;
                }

                if (counted)
                    writer.WriteLength(length);
                if (!row)
                    default(TFormatter).WriteRun(in run, ref writer);
                return;
            }

            // Only classes, their slots by the size of a reference: a shape over T would be looked up at run time.
            if (row && !typeof(T).IsValueType && NinoKind<TFormatter>.OutlineRow)
            {
                WriteEach<T, TFormatter, NinoItemRuns.Packed<nint>>(default, ref run.First, count,
                    counted ? length : NoLength, ref writer);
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

        /// <summary>
        /// Writes a long row (after its count where <paramref name="counted"/>) from <paramref name="position"/> of
        /// <paramref name="buffer"/> where its objects lie scattered, each warmed ahead (<see cref="NinoPrefetch"/>),
        /// and returns the position after it; -1, nothing written, where they do not. Its own writer: one whose address
        /// the caller passed here would stay in memory, and the caller's loop would load and store its cursor for every
        /// element (1,000 events: 1.22 of the time).
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static int WriteScattered<T, TFormatter>(scoped ref byte first, int count, bool counted,
            NinoArrayBufferWriter buffer, int position)
            where TFormatter : struct, INinoFormatter<T>
        {
            var writer = new Writer(buffer, position);
            return NinoPrefetch.TryWriteRow<T, TFormatter>(ref first, count, Unsafe.SizeOf<T>(), counted, ref writer)
                ? writer.Position
                : -1;
        }

        /// <summary>
        /// Writes <paramref name="count"/> elements of <paramref name="shape"/> (free entries skipped), preceded by
        /// <paramref name="length"/> when the caller has not already written it. Bodies that write at the cursor and
        /// nothing else (<see cref="INinoCursorBody"/>) in a loop with a position of its own (<see cref="WriteBodies"/>).
        /// Where bodies are deferred the caller's writer counts the depth, out of line
        /// (<see cref="NinoRun.WriteEach{T,TFormatter}"/>).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WriteEach<T, TFormatter, TShape>(TShape shape, scoped ref byte first, int count, int length,
            ref Writer writer)
            where TFormatter : struct, INinoFormatter<T>
            where TShape : struct, INinoRunShape
        {
            if (typeof(INinoCursorBody).IsAssignableFrom(typeof(TFormatter)) && writer.Depth < NinoDepth.Inline &&
                (typeof(T).IsValueType || count <= NinoKind<TFormatter>.PrefetchThreshold))
            {
                var free = writer.UnsafeFree;
                if (length != NoLength)
                    free = NinoItemRuns.WriteLength(length, free, writer.UnsafeBuffer);
                writer.UnsafeSetFree(WriteBodies<T, TFormatter, TShape>(shape, ref first, count, free, writer.UnsafeBuffer));
            }
            else
            {
                WriteEachApart<T, TFormatter, TShape>(shape, ref first, count, length, ref writer);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteEachApart<T, TFormatter, TShape>(TShape shape, scoped ref byte first, int count,
            int length, ref Writer writer)
            where TFormatter : struct, INinoFormatter<T>
            where TShape : struct, INinoRunShape
        {
            if (length != NoLength)
                writer.WriteLength(length);
            if (!typeof(T).IsValueType && count > NinoKind<TFormatter>.PrefetchThreshold &&
                NinoPrefetch.TryWrite<T, TFormatter>(NinoRun.Unscoped(new NinoRun(ref first, count, (int)shape.Stride,
                    NinoRun.NoKey, shape.InUse)), ref writer))
                return;
            if (!typeof(INinoCursorBody).IsAssignableFrom(typeof(TFormatter)))
                WriteLoop<T, TFormatter>(ref first, count, (int)shape.Stride, NinoRun.NoKey, shape.InUse, ref writer);
            else if (writer.Depth < NinoDepth.Inline)
                writer.UnsafeSetFree(WriteBodies<T, TFormatter, TShape>(shape, ref first, count, writer.UnsafeFree,
                    writer.UnsafeBuffer));
            else
                NinoRun.WriteEach<T, TFormatter>(NinoRun.Unscoped(new NinoRun(ref first, count, (int)shape.Stride,
                    NinoRun.NoKey, shape.InUse)), ref writer);
        }

        /// <summary>
        /// Writes <paramref name="count"/> bodies into <paramref name="free"/>, all that is free in the buffer of
        /// <paramref name="owner"/>, and returns what is left, as <see cref="NinoItemRuns"/>' loop does. Through a
        /// writer of this method's own, whose position stays in registers: through the caller's, each member waited for
        /// the store of the one before it (records of an int and a string in 1.6 times the cycles, Apple M4). Nor does
        /// it know the caller's: x64 keeps five registers across a call, and the owner, the element, the count, the
        /// position and the room take them. With a sixth value the last two were stored and loaded for every element
        /// (<c>Events</c>, 1.03 to 1.15 times as long on two EPYCs).
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static Span<byte> WriteBodies<T, TFormatter, TShape>(TShape shape, scoped ref byte first, int count,
            ReadOnlySpan<byte> free, NinoArrayBufferWriter owner)
            where TFormatter : struct, INinoFormatter<T>
            where TShape : struct, INinoRunShape
        {
            var writer = Writer.At(free, owner);
            WriteLoop<T, TFormatter>(ref first, count, (int)shape.Stride, NinoRun.NoKey, shape.InUse, ref writer);
            return writer.UnsafeFree;
        }

        /// <summary>Writes the entries of <paramref name="run"/>, of any stride, through that loop.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void WriteEach<T, TFormatter>(scoped in NinoRun run, int length, ref Writer writer)
            where TFormatter : struct, INinoFormatter<T> =>
            WriteEach<T, TFormatter, NinoItemRuns.Entries>(new NinoItemRuns.Entries(run.Stride, run.InUse),
                ref run.First, run.Count, length, ref writer);

        /// <summary>Writes nested groups through their counted runs with one local writer for the outer run.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void WriteNested<T, TFormatter>(scoped in NinoRun run, ref Writer writer)
            where TFormatter : struct, INinoFormatter<T>
        {
            Writer local = default;
            writer.CopyTo(ref local);
            WriteLoop<T, TFormatter>(ref run.First, run.Count, run.Stride, run.Key, run.InUse, ref local);
            local.CopyTo(ref writer);
        }

        /// <summary>As <see cref="WriteNested{T,TFormatter}(in NinoRun,ref Writer)"/>, groups in a row, after their
        /// count where <paramref name="counted"/>.</summary>
        // Not through a run built here: the JIT compiled the write of a key, a whole string's, into the loop of every
        // row, and ran out of inlining depth in the inner collection.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void WriteNested<T, TFormatter>(scoped ref byte first, int count, bool counted,
            ref Writer writer)
            where TFormatter : struct, INinoFormatter<T>
        {
            Writer local = default;
            writer.CopyTo(ref local);
            if (counted)
                local.WriteLength(count);
            WriteLoop<T, TFormatter>(ref first, count, IntPtr.Size, NinoRun.NoKey, NinoRun.AllInUse, ref local);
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
            // An nint: a run written from its end has a negative stride, and Mono drops the sign of an int.
            for (int left = count; left > 0; left--, value = ref Unsafe.AddByteOffset(ref value, (nint)stride))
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
    }
}
