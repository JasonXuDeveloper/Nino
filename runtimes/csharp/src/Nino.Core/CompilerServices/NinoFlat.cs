using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Nino.Core.Internal;

namespace Nino.Core.CompilerServices
{
    // Identifies a flat body that is one fixed-size block from its type alone.
    internal interface INinoFixedFlatBlock
    {
    }

    // The generator seam of #355: a class whose generated body is flat (raw members, bools, strings and the flat bodies
    // of other generated types) is a chain of items at its members (NinoItemChain.cs, the one chain every composite is), moved by the run
    // kernels. The generator emits a member accessor per member, a layout struct (INinoFlatLayout: construction, the
    // exact type test, the type id) and a class deriving NinoFlat<TLayout, TBody> whose static members it calls. The one
    // fact only the process knows (whether consecutive raw members lie in the object as on the wire) is read by the
    // generated hooks once per call (#436). A body nested in another chain is one item there, named through a
    // non-generic struct the generator emits beside each chain class (Nested), never through the chain's own type: a
    // node whose type arguments hold a whole chain passes the JIT's generic-context limit and is refused as a
    // "recursive" inline (#451).

    /// <summary>The layout of a type whose body is flat (generated code): its construction and its header's facts.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public interface INinoFlatLayout
    {
        /// <summary>A new instance (<c>new T()</c>).</summary>
        object Create();

        /// <summary>Whether <paramref name="value"/> (not null) is exactly the type: always for a sealed class.</summary>
        bool IsExact(object value);

        /// <summary>The type id (a constant), written in front of each body of a class that is not sealed.</summary>
        int TypeId { get; }

        /// <summary>Whether the closed layout's flat chain writes a fixed number of bytes per body.</summary>
        bool HasFixedRunBody => false;

        /// <summary>Whether this layout supplies a bounded write of a short record.</summary>
        bool HasShortRecord => false;

        /// <summary>Writes a non-null short record and its presence byte, or returns zero without writing.</summary>
        int TryWriteShortRecord(object value, ref byte destination, int available) => 0;
    }

    /// <summary>
    /// What a generated formatter of a flat class calls, over its layout and its chain of items (a generated class
    /// derives this one to name both once): the runs of a collection (<see cref="INinoFormatter.WriteFlat"/>,
    /// <see cref="INinoFormatter.ReadFlat"/>) and one body's write (the formatter's <c>WriteBody</c>, a base's
    /// <c>WriteMembers</c>). Framed single reads use the same member items within a checked reader region.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public abstract class NinoFlat<TLayout, TBody>
        where TLayout : struct, INinoFlatLayout
        where TBody : struct, INinoItem
    {
        /// <summary>The keyed dispatcher found no member for the entry's key.</summary>
        public const int UnknownKey = -1;

        private static readonly bool FixedRunBody =
#if !NET8_0_OR_GREATER
            typeof(TBody).IsGenericType && typeof(TBody).GetGenericTypeDefinition() == typeof(NinoBlockAt<,>) ||
#endif
            default(TLayout).HasFixedRunBody;

        // Read once: calling an interface's default member on a struct boxes it, and the JIT does not inline the call
        // (an element of IdleSave took 20 ns more).
        private static readonly bool ShortRecord = default(TLayout).HasShortRecord;

        /// <summary>
        /// Writes the values of <paramref name="run"/> (not empty, every one in use; the count is the caller's) of a
        /// sealed class: each its presence byte, then its body; an element the items do not take goes through
        /// <typeparamref name="TFormatter"/>. <paramref name="depth"/>: the class bodies an element opens, its own and
        /// those of its members nested in its chain (a generator literal); a run deeper than that leaves nothing
        /// inline goes element by element, its bodies deferred.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void WriteSealed<T, TFormatter>(in NinoRun run, ref Writer writer, int depth)
            where T : class
            where TFormatter : struct, INinoFormatter<T>
        {
            if (run.Count > NinoKind<TFormatter>.PrefetchThreshold &&
                NinoPrefetch.TryWrite<T, TFormatter>(in run, ref writer, flat: true))
                return;

            // The JIT knows the block type even when its layout class has not been initialized.
            bool fixedRunBody =
#if NET8_0_OR_GREATER
                typeof(INinoFixedFlatBlock).IsAssignableFrom(typeof(TBody)) ||
#endif
                FixedRunBody;
            if (fixedRunBody && run.Stride == IntPtr.Size && run.Key == NinoRun.NoKey && run.InUse == NinoRun.AllInUse &&
                writer.Depth + depth <= NinoDepth.Inline)
            {
                NinoFlatRuns.WriteSealedBlock<TBody>(in run, ref writer);
                return;
            }

            NinoFlatRuns.WriteRun<T, TFormatter, Sealed>(in run, ref writer, depth);
        }

        /// <summary>As <see cref="WriteSealed{T,TFormatter}"/>, a class that is not sealed: each its type id, then its
        /// body; a subtype through <typeparamref name="TFormatter"/>.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void WriteTyped<T, TFormatter>(in NinoRun run, ref Writer writer, int depth)
            where T : class
            where TFormatter : struct, INinoFormatter<T>
        {
            if (run.Count > NinoKind<TFormatter>.PrefetchThreshold &&
                NinoPrefetch.TryWrite<T, TFormatter>(in run, ref writer, flat: true))
                return;

            // Nested class chains already have an outlined payload loop. Keep that chain out of this short path
            // so the JIT can inline the cursor operations for small exact bodies.
            if ((default(TFormatter).BodyTraits & NinoBodyTraits.Nests) != 0)
            {
                WriteNestedRun<T, TFormatter>(in run, ref writer, depth);
                return;
            }

            int count = run.Count;
            if ((uint)(count - 1) < NinoRuns.ShortRunLimit &&
                run.InUse == NinoRun.AllInUse && run.Key == NinoRun.NoKey &&
                writer.Depth + depth <= NinoDepth.Inline)
            {
                var cursor = new NinoWriteCursor(ref writer);
                ref byte slot = ref run.First;
                int stride = run.Stride;
                for (; count > 0; count--, slot = ref NinoRun.Next(ref slot, stride))
                {
                    T value = NinoRun.Value<T>(ref slot);
                    if (value == null)
                        NinoWriteCursor.Null(ref cursor, ref writer);
                    else if (default(TLayout).IsExact(value))
                        WriteDispatchBody(value, default(TLayout).TypeId, ref cursor, ref writer);
                    else
                    {
                        cursor.Back(ref writer);
                        default(TFormatter).Serialize(value, ref writer);
                        cursor.Take(ref writer);
                    }
                }

                cursor.Back(ref writer);
                return;
            }

            NinoFlatRuns.WriteRun<T, TFormatter, Typed>(in run, ref writer, depth);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteNestedRun<T, TFormatter>(in NinoRun run, ref Writer writer, int depth)
            where T : class
            where TFormatter : struct, INinoFormatter<T> =>
            NinoFlatRuns.WriteRun<T, TFormatter, Typed>(in run, ref writer, depth);

        /// <summary>
        /// Reads the values of <paramref name="run"/> (not empty, values in a row) of a sealed class in place: empty
        /// slots get their objects in <see cref="Made"/>'s loop, held objects are read into in <see cref="Held"/>'s. Null
        /// data over a held object goes through <typeparamref name="TFormatter"/>.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void ReadSealed<T, TFormatter>(in NinoRun run, ref Reader reader, int depth)
            where T : class
            where TFormatter : struct, INinoFormatter<T> =>
            NinoFlatRuns.ReadRun<T, TFormatter, Held, Made>(in run, ref reader, depth);

        /// <summary>Reads a run of sealed values through their formatter's generated body.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ReadSealedFormatted<T, TFormatter>(in NinoRun run, ref Reader reader)
            where T : class
            where TFormatter : struct, INinoFormatter<T> =>
            NinoFlatRuns.ReadEach<T, TFormatter>(ref run.First, run.Count, run.Stride, ref reader);

        /// <summary>As <see cref="ReadSealed{T,TFormatter}"/>, a class that is not sealed: another type id through
        /// <typeparamref name="TFormatter"/>.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void ReadTyped<T, TFormatter>(in NinoRun run, ref Reader reader, int depth)
            where T : class
            where TFormatter : struct, INinoFormatter<T> =>
            NinoFlatRuns.ReadRun<T, TFormatter, Typed, Typed>(in run, ref reader, depth);

        /// <summary>
        /// Writes the body of <paramref name="value"/> (not null), out of line on a local copy of the writer's cursor
        /// (its fields in registers, not in the caller's memory): a body too large to inline into its callers.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void WriteBody(object value, ref Writer writer)
        {
            Writer local = default;
            writer.CopyCursorTo(ref local);
            // A value an item rejects (NinoThrow.ModifiedDuringWrite, #481) leaves the caller's writer as it was, as any
            // write on a local copy does (__WriteTop): no try/finally, which kept the cursor in memory (9 to 37 stack
            // accesses in a flat class's body, asm.py).
            WriteInline(value, ref local);
            local.CopyCursorTo(ref writer);
        }

        /// <summary>
        /// A sealed class whose body is flat, at a reference to it: its presence byte, then <typeparamref name="TBody"/>.
        /// The element of a run (<see cref="WriteSealed{T,TFormatter}"/>), and, behind the generated <c>__Flat.Nested</c>,
        /// a member of another flat type (#355). Reads go into the object held, or make one
        /// (<see cref="INinoFlatLayout.Create"/>). Before writing a non-null value, check its body's required space
        /// once so a reference that became non-null cannot overrun the reservation through fixed items.
        /// </summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public readonly struct Sealed : INinoItem
        {
            public bool SupportsCursorWrite
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => default(TBody).SupportsCursorWrite;
            }

            public int MaxCursorSize
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => default(TBody).MaxCursorSize is var size && size == 0 ? 0 : size + 1;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void WriteCursor(scoped ref byte item, scoped ref NinoWriteCursor cursor, ref Writer writer)
            {
                int size = MaxCursorSize;
                if (size != 0)
                {
                    ref byte destination = ref cursor.Room(size, ref writer);
                    cursor.Advance(WriteAt(ref destination, size, ref item));
                    return;
                }

                object value = Unsafe.As<byte, object>(ref item);
                if (ShortRecord && value != null)
                {
                    ref byte destination = ref cursor.Peek(out int available);
                    int written = default(TLayout).TryWriteShortRecord(value, ref destination, available);
                    if (written != 0)
                    {
                        cursor.Advance(written);
                        return;
                    }
                }
                cursor.Room(1, ref writer) = value == null ? NinoWire.Null : NinoWire.NotNull;
                cursor.Advance(1);
                if (value != null)
                    default(TBody).WriteCursor(ref Unsafe.As<object, byte>(ref value), ref cursor, ref writer);
            }

            /// <inheritdoc/>
            public bool Leaves
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => true;
            }

            /// <inheritdoc/>
            public int RequiredWriteSpace
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => 1;
            }

            /// <inheritdoc/>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public long MaxSize(ref byte item)
            {
                object value = Unsafe.As<byte, object>(ref item);
                if (value == null)
                    return 1;
                return default(TBody).MaxSize(ref Unsafe.As<object, byte>(ref value)) + 1;
            }

            /// <inheritdoc/>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public int WriteAt(ref byte destination, int available, ref byte item)
            {
                object value = Unsafe.As<byte, object>(ref item);
                if (value == null)
                {
                    destination = NinoWire.Null;
                    return 1;
                }

                if (available - 1 < default(TBody).RequiredWriteSpace)
                    NinoThrow.ModifiedDuringWrite();
                destination = NinoWire.NotNull;
                return 1 + default(TBody).WriteAt(ref Unsafe.Add(ref destination, 1), available - 1,
                    ref Unsafe.As<object, byte>(ref value));
            }

            /// <summary>
            /// Reads the element into the object it holds (its strings kept where unchanged), or into a new one. Null data
            /// over a held object leaves the element (<see cref="NinoFlatRuns.Left"/>): the formatter drops it and hands it
            /// to the recycler (<see cref="NinoRecycler"/>).
            /// </summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public int ReadAt(ref byte source, int available, ref byte item, bool fresh) =>
                ReadFreshAt(ref source, available, ref item, fresh: false);

            /// <summary>Reads a sealed run item, optionally replacing scratch storage from a previous group.</summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public int ReadFreshAt(ref byte source, int available, ref byte item, bool fresh)
            {
                if (available < 1)
                    NinoThrow.EndOfData();
                byte flag = source;
                if (flag != NinoWire.NotNull)
                {
                    if (flag != NinoWire.Null)
                        NinoThrow.InvalidPresence(flag);
                    if (!fresh && Unsafe.As<byte, object>(ref item) != null)
                        return NinoFlatRuns.Left;
                    if (fresh)
                        Unsafe.As<byte, object>(ref item) = null;
                    return 1;
                }

                object value = fresh ? null : Unsafe.As<byte, object>(ref item);
                if (value == null)
                {
                    // A few raw values are fewer instructions than the call that reads them.
                    int size = default(TBody).MaxCursorSize;
                    return size > 0 && size <= MaxInlineNew
                        ? MakeNew(ref source, available, ref item)
                        : ReadNew(ref source, available, ref item);
                }
                return 1 + default(TBody).ReadAt(ref Unsafe.Add(ref source, 1), available - 1,
                    ref Unsafe.As<object, byte>(ref value), fresh: false);
            }

            private const int MaxInlineNew = 32;

            [MethodImpl(MethodImplOptions.NoInlining)]
            private static int ReadNew(ref byte source, int available, ref byte item) =>
                MakeNew(ref source, available, ref item);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static int MakeNew(ref byte source, int available, ref byte item)
            {
                object value = default(TLayout).Create();
                int size = default(TBody).ReadAt(ref Unsafe.Add(ref source, 1), available - 1,
                    ref Unsafe.As<object, byte>(ref value), fresh: true);
                if (size >= 0 || !default(TBody).Leaves)
                    Unsafe.As<byte, object>(ref item) = value;
                return size + 1;
            }
        }

        /// <summary>
        /// An element of <see cref="ReadSealed{T,TFormatter}"/> that holds an object, read into it as
        /// <see cref="Sealed"/> does. An empty slot leaves the loop for <see cref="Made"/>'s.
        /// </summary>
        private readonly struct Held : INinoItem
        {
            public bool Leaves
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => true;
            }

            public int RequiredWriteSpace => default(Sealed).RequiredWriteSpace;
            public long MaxSize(ref byte item) => default(Sealed).MaxSize(ref item);

            public int WriteAt(ref byte destination, int available, ref byte item) =>
                default(Sealed).WriteAt(ref destination, available, ref item);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public int ReadAt(ref byte source, int available, ref byte item, bool fresh)
            {
                if (available < 1)
                    NinoThrow.EndOfData();
                object value = Unsafe.As<byte, object>(ref item);
                byte flag = source;
                if (flag != NinoWire.NotNull)
                {
                    if (flag != NinoWire.Null)
                        NinoThrow.InvalidPresence(flag);
                    return value == null ? 1 : NinoFlatRuns.Left;
                }

                if (value == null)
                    return NinoFlatRuns.Left;
                return 1 + default(TBody).ReadAt(ref Unsafe.Add(ref source, 1), available - 1,
                    ref Unsafe.As<object, byte>(ref value), fresh: false);
            }
        }

        /// <summary>
        /// An element of <see cref="ReadSealed{T,TFormatter}"/> whose slot is empty: its object is made in the loop. With
        /// a call per element (<see cref="Sealed"/>) the call's frame took a new list of orders some 35 instructions and
        /// 20 stack accesses an order on x64. A slot that holds an object leaves the loop for <see cref="Held"/>'s: one
        /// loop with both bodies kept its state on the stack.
        /// </summary>
        private readonly struct Made : INinoItem
        {
            public bool Leaves
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => true;
            }

            public int RequiredWriteSpace => default(Sealed).RequiredWriteSpace;
            public long MaxSize(ref byte item) => default(Sealed).MaxSize(ref item);

            public int WriteAt(ref byte destination, int available, ref byte item) =>
                default(Sealed).WriteAt(ref destination, available, ref item);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public int ReadAt(ref byte source, int available, ref byte item, bool fresh)
            {
                if (available < 1)
                    NinoThrow.EndOfData();
                if (Unsafe.As<byte, object>(ref item) != null)
                    return NinoFlatRuns.Left;
                byte flag = source;
                if (flag != NinoWire.NotNull)
                {
                    if (flag != NinoWire.Null)
                        NinoThrow.InvalidPresence(flag);
                    return 1;
                }

                object value = default(TLayout).Create();
                int size = default(TBody).ReadAt(ref Unsafe.Add(ref source, 1), available - 1,
                    ref Unsafe.As<object, byte>(ref value), fresh: true);
                // After the read: a rejected or left one leaves no new object.
                if (size >= 0 || !default(TBody).Leaves)
                    Unsafe.As<byte, object>(ref item) = value;
                return size + 1;
            }
        }

        /// <summary>
        /// As <see cref="Sealed"/>, a class that is not sealed: its type id (0 for null), its exact type checked per
        /// element; a subtype, or another type id on a read, leaves the run (or the element of an outer run, a member).
        /// On write, recheck the loaded reference before using the layout so a replacement subtype is rejected.
        /// </summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public readonly struct Typed : INinoItem
        {
            /// <inheritdoc/>
            public bool Leaves
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => true;
            }

            /// <inheritdoc/>
            public int RequiredWriteSpace
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => 4;
            }

            /// <inheritdoc/>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public long MaxSize(ref byte item)
            {
                object value = Unsafe.As<byte, object>(ref item);
                if (value == null)
                    return 4;
                if (!default(TLayout).IsExact(value))
                    return NinoFlatRuns.Leave;
                return default(TBody).MaxSize(ref Unsafe.As<object, byte>(ref value)) + 4;
            }

            /// <inheritdoc/>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public int WriteAt(ref byte destination, int available, ref byte item)
            {
                object value = Unsafe.As<byte, object>(ref item);
                if (value == null)
                {
                    Unsafe.WriteUnaligned(ref destination, NinoWire.NullTypeId);
                    return 4;
                }

                if (!default(TLayout).IsExact(value) || available - 4 < default(TBody).RequiredWriteSpace)
                    NinoThrow.ModifiedDuringWrite();
                Unsafe.WriteUnaligned(ref destination, default(TLayout).TypeId);
                return 4 + default(TBody).WriteAt(ref Unsafe.Add(ref destination, 4), available - 4,
                    ref Unsafe.As<object, byte>(ref value));
            }

            /// <summary>
            /// Reads the element into the object it holds where that is of exactly the type, or into a new one where it
            /// holds none; returns <see cref="NinoFlatRuns.Left"/> (nothing read) for another type id, or an element
            /// holding a subtype or null data, which the formatter reads.
            /// </summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public int ReadAt(ref byte source, int available, ref byte item, bool fresh)
            {
                if (available < 4)
                    NinoThrow.EndOfData();
                int id = Unsafe.ReadUnaligned<int>(ref source);
                object value = Unsafe.As<byte, object>(ref item);
                if (id != default(TLayout).TypeId)
                    return id == NinoWire.NullTypeId && value == null ? 4 : NinoFlatRuns.Left;
                bool made = value == null;
                if (made)
                    value = default(TLayout).Create();
                else if (!default(TLayout).IsExact(value))
                    return NinoFlatRuns.Left;
                int size = default(TBody).ReadAt(ref Unsafe.Add(ref source, 4), available - 4,
                    ref Unsafe.As<object, byte>(ref value), made);
                // After the read: a rejected or left one leaves no new object (the size tested only for a body that may
                // leave: a test after every body read a flat class's runs in 1.05 times their time).
                if (made && (!default(TBody).Leaves || size >= 0))
                    Unsafe.As<byte, object>(ref item) = value;
                return size + 4;
            }
        }

        /// <summary>As <see cref="WriteBody"/>, inlined into the caller: a small body.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteInline(object value, ref Writer writer)
        {
            // The items' base is a reference to the object (INinoMember): the parameter's address, which the JIT turns
            // back into the parameter once the items are inlined.
            ref byte item = ref Unsafe.As<object, byte>(ref value);
            long max = default(TBody).MaxSize(ref item);
            int available = max < 0 || max > int.MaxValue ? -1 : (int)max;
            writer.Commit(default(TBody).WriteAt(ref writer.Ensure(available), available, ref item));
        }

        /// <summary>Writes a flat subtype's type id and body in the same cursor reservation.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteDispatchBody(object value, int id, ref NinoWriteCursor cursor, ref Writer writer) =>
            cursor.Pass(WriteDispatchBody(value, id, ref cursor.Peek(out int available), available, ref writer),
                ref writer);

        /// <summary>
        /// Writes a flat subtype's type id and body into the window at a run's cursor and returns the bytes written, or
        /// negative after writing them through <paramref name="writer"/>, which then has the cursor: a body too long for
        /// the window (<see cref="NinoWriteCursor.Pass"/>).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int WriteDispatchBody(object value, int id, ref byte destination, int available,
            ref Writer writer)
        {
            long max = default(TBody).MaxSize(ref Unsafe.As<object, byte>(ref value));
            return Fits(max, available)
                ? WriteWithId(value, id, ref destination, (int)max)
                : WritePastWindow(value, id, ref destination, available, ref writer);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int WritePastWindow(object value, int id, ref byte destination, int available,
            ref Writer writer)
        {
            writer.UnsafeSetCursor(ref destination, available);
            writer.UnsafeWrite(id);
            WriteBody(value, ref writer);
            return -1;
        }

        /// <summary>
        /// <see cref="WriteDispatchBody(object, int, ref byte, int, ref Writer)"/> for a body that nests class bodies:
        /// <paramref name="depth"/> bodies open, its own and those nested in its chain (a generator literal), compared
        /// with the inline depth once instead of counted per body. A value past it, or one the chain leaves (a nested
        /// class's subtype), goes through <typeparamref name="TFormatter"/>.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int WriteNestedDispatchBody<T, TFormatter>(object value, int id, int depth,
            ref byte destination, int available, ref Writer writer)
            where T : class
            where TFormatter : struct, INinoBodyFormatter<T>
        {
            long max = writer.Depth + depth > NinoDepth.Inline
                ? NinoFlatRuns.Leave
                : default(TBody).MaxSize(ref Unsafe.As<object, byte>(ref value));
            return Fits(max, available)
                ? WriteWithId(value, id, ref destination, (int)max)
                : WritePastWindow<T, TFormatter>(value, ref destination, available, ref writer);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int WritePastWindow<T, TFormatter>(object value, ref byte destination, int available,
            ref Writer writer)
            where T : class
            where TFormatter : struct, INinoBodyFormatter<T>
        {
            writer.UnsafeSetCursor(ref destination, available);
            NinoObject.WriteExactShallow<T, TFormatter>(value, ref writer);
            return -1;
        }

        // The type id and a body's size, any negative one (not only NinoFlatRuns.Leave) a body the chain leaves: with the
        // id added first, one of -1 would fit.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool Fits(long max, int available) => max >= 0 && max + sizeof(int) <= (uint)available;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int WriteWithId(object value, int id, ref byte destination, int available)
        {
            NinoUnsafe.Write(ref destination, id);
            return sizeof(int) + default(TBody).WriteAt(ref Unsafe.Add(ref destination, sizeof(int)), available,
                ref Unsafe.As<object, byte>(ref value));
        }

        /// <summary>
        /// Reads a flat subtype's body at a run's cursor, behind its type id, into <paramref name="slot"/>, which holds
        /// null or exactly a <typeparamref name="T"/>, and returns the next item. The run compared the bodies the chain
        /// opens with the inline depth. A body the chain leaves (a nested class's subtype, null over a nested object) is
        /// read again by <typeparamref name="TFormatter"/>.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ref byte ReadDispatchBody<T, TFormatter>(ref byte item, int available, ref object slot,
            ref Reader reader)
            where T : class
            where TFormatter : struct, INinoBodyFormatter<T>
        {
            object value = slot;
            int size;
            if (value == null)
            {
                value = default(TLayout).Create();
                size = default(TBody).ReadAt(ref Unsafe.Add(ref item, sizeof(int)), available - sizeof(int),
                    ref Unsafe.As<object, byte>(ref value), fresh: true);
                if (default(TBody).Leaves && size < 0)
                    goto Left;
                slot = value;   // After the read: a rejected or left item leaves no new object.
            }
            else
            {
                size = default(TBody).ReadAt(ref Unsafe.Add(ref item, sizeof(int)), available - sizeof(int),
                    ref Unsafe.As<object, byte>(ref value), fresh: false);
                if (default(TBody).Leaves && size < 0)
                    goto Left;
            }
            return ref Unsafe.Add(ref item, size + sizeof(int));

        Left:
            return ref NinoObject.ReadLeftItem<T, TFormatter>(ref item, available, ref slot, ref reader);
        }

        /// <summary>Reads a keyed body through its member items, including former keys and entries in any order.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void ReadKeyedInline<T, TKeys>(ref Reader reader, ref T value)
            where T : class
            where TKeys : struct, INinoKeyedRead
        {
            var instance = value ??= (T)default(TLayout).Create();
            var region = reader.ReadRegion();
            ref byte item = ref Unsafe.As<T, byte>(ref instance);
            ref byte source = ref region.Peek();
            int available = region.Remaining;
            const int header = NinoWire.KeySize + NinoWire.LengthSize;
            while (available != 0)
            {
                if (available < header)
                    NinoThrow.EndOfData();
                int key = NinoUnsafe.Read<int>(ref source);
                int length = NinoUnsafe.Read<int>(ref source, NinoWire.KeySize);
                // Entries are nested regions, so none can contain a deferred section (a negative length).
                if ((uint)length > (uint)(available - header))
                    NinoThrow.InvalidLength(length);
                ref byte payload = ref Unsafe.Add(ref source, header);
                int size = default(TKeys).ReadKey(key, ref payload, length, ref item);
                if (size != UnknownKey)
                {
                    if (size < 0)
                        NinoThrow.InvalidData("invalid keyed member.");
                    if (size != length)
                        NinoThrow.InvalidData("bytes left over at the end of a keyed member.");
                }
                source = ref Unsafe.Add(ref payload, length);
                available -= header + length;
            }

            // EndRegion needs the region's end and context, both unchanged by the cursor-only reads.
            reader.EndRegion(in region);
        }
    }

    /// <summary>The generated dispatch from current and former keys to the member items of a flat keyed body.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public interface INinoKeyedRead
    {
        /// <summary>Reads the member's payload, returning bytes consumed, -1 for an unknown key, or the item's
        /// negative result for a known member whose payload the item did not read.</summary>
        int ReadKey(int key, ref byte source, int available, ref byte item);
    }

    /// <summary>A flat class whose version-tolerant members can be read without changing the reader's context.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public abstract class NinoFlatRegion<TLayout, TMembers> : NinoFlat<TLayout, NinoRegionItem<TMembers>>
        where TLayout : struct, INinoFlatLayout
        where TMembers : struct, INinoItem
    {
        /// <summary>Reads one body, validating its region and preserving members absent from older data.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void ReadInline<T>(ref Reader reader, ref T value) where T : class
        {
            var instance = value ??= (T)default(TLayout).Create();
            var region = reader.ReadRegion();
            ReadMembersInline(ref region, instance);
            reader.EndRegion(in region);
        }

        /// <summary>Reads the unframed members, including when a derived formatter owns the region.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ReadMembersInline(ref Reader reader, object value)
        {
            ref byte item = ref Unsafe.As<object, byte>(ref value);
            int size = default(TMembers).ReadAt(ref reader.Peek(), reader.Remaining, ref item, fresh: false);
            if (size < 0)
                NinoThrow.InvalidData("invalid version-tolerant member.");
            reader.Advance(size);
        }
    }

    /// <summary>
    /// What a generated formatter of a struct whose body is flat calls over its chain of items (a generated class derives
    /// this one to name it once): the runs of a collection, each element read and written in place
    /// (<see cref="INinoFormatter.WriteFlat"/>, <see cref="INinoFormatter.ReadFlat"/>) by the flat kernels, an element
    /// the items leave (a keyed entry out of order, a nested class's subtype) through <typeparamref name="TFormatter"/>.
    /// One value is written and read member by member.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public abstract class NinoFlatValues<TBody> where TBody : struct, INinoItem
    {
        /// <summary>The body as a member of another flat type (#355: a generated chain nests it, the member in place):
        /// <typeparamref name="TBody"/>.</summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public readonly struct Item : INinoItem
        {
            /// <inheritdoc/>
            public bool Leaves
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => default(TBody).Leaves;
            }

            /// <inheritdoc/>
            public int RequiredWriteSpace
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => default(TBody).RequiredWriteSpace;
            }

            /// <inheritdoc/>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public long MaxSize(ref byte item) => default(TBody).MaxSize(ref item);

            /// <inheritdoc/>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public int WriteAt(ref byte destination, int available, ref byte item) =>
                default(TBody).WriteAt(ref destination, available, ref item);

            /// <inheritdoc/>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public int ReadAt(ref byte source, int available, ref byte item, bool fresh) =>
                default(TBody).ReadAt(ref source, available, ref item, fresh);
        }

        /// <summary>Writes the values of <paramref name="run"/> (not empty; free entries skipped);
        /// <paramref name="depth"/> as <see cref="NinoFlat{TLayout,TBody}.WriteSealed{T,TFormatter}"/>'s.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void Write<T, TFormatter>(in NinoRun run, ref Writer writer, int depth)
            where T : struct
            where TFormatter : struct, INinoFormatter<T>
        {
            // A chain no element leaves (a positional struct's, no class nested): the string kernels' write, which has
            // no stop (through the flat kernels' loop ManagedStruct's runs wrote in 1.1 times step B's time). Here,
            // not in NinoFlatRuns: its IL there kept the class runs' driver from inlining into their hooks (asm.py,
            // TC=0: "too many il bytes", a call more per run).
            if (default(TBody).Leaves || depth != 0)
                NinoFlatRuns.WriteRun<T, TFormatter, TBody>(in run, ref writer, depth);
            else
                NinoStringRuns.Write(run, default(TBody), ref writer);
        }

        /// <summary>Reads the values of <paramref name="run"/> (not empty, every one in use) in place.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void Read<T, TFormatter>(in NinoRun run, ref Reader reader, int depth)
            where T : struct
            where TFormatter : struct, INinoFormatter<T>
        {
            // As Write: the string kernels' read loop, no stop (through the flat loop, with its index for a stop, a
            // flat struct's runs read in 1.04 times step B's time; through this one 0.96).
            if (default(TBody).Leaves || depth != 0)
                ReadLeaving<T, TFormatter>(in run, ref reader, depth);
            else if (run.Stride == Unsafe.SizeOf<T>())
            {
                int bytesLeft = NinoStringRuns.ReadDenseRemaining<T, TBody>(run, ref reader.Peek(), reader.Remaining);
                reader.UnsafeAdvance(reader.Remaining - bytesLeft);
            }
            else
                reader.UnsafeAdvance(NinoStringRuns.Read(run, default(TBody), ref reader.Peek(), reader.Remaining,
                    default(NinoStringRuns.InPlace)));
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ReadLeaving<T, TFormatter>(in NinoRun run, ref Reader reader, int depth)
            where T : struct
            where TFormatter : struct, INinoFormatter<T> =>
            NinoFlatRuns.ReadRun<T, TFormatter, TBody, TBody>(in run, ref reader, depth);
    }
}
