using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Nino.Core.Internal;

namespace Nino.Core.CompilerServices
{
    /// <summary>
    /// Marker for generated formatters of sealed classes whose bodies all take the same number of bytes: a run of one
    /// value is read in the run loop too, and a row is written with one check of the room. A type and not a trait, as
    /// <see cref="INinoCursorBody"/> is: the test is a constant in code shared over every class and for NativeAOT.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public interface INinoFixedBody
    {
    }

    // The generator seam of #355: a class whose generated body is flat (raw members, bools, strings and the flat bodies
    // of other generated types) is a chain of items at its members (NinoItemChain.cs, the one chain every composite
    // is), moved by the run loops (NinoItemRuns). The generator emits a member accessor per member and a class deriving
    // NinoFlat<TLayout, TBody> whose static members it calls; the layout is the formatter itself (INinoFlatLayout:
    // construction, the exact type test, the type id). The one fact only the process knows (whether consecutive raw
    // members lie in the object as on the wire) is read by the generated hooks once per call (#436). A body nested in
    // another chain is one item there, named through a non-generic struct the generator emits in the formatter that
    // nests it, never through the chain's own type: a node whose type arguments hold a whole chain passes the JIT's
    // generic-context limit and is refused as a "recursive" inline (#451).

    /// <summary>What the chain of a flat class asks its generated formatter: its construction and its header's facts.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public interface INinoFlatLayout
    {
        /// <summary>A new instance (<c>new T()</c>). A raw class without a chain, whose block is only written, is not
        /// asked: its constructor may take the values read.</summary>
        object Create() => throw new NotSupportedException();

        /// <summary>The type id (a constant), written in front of each body of a class that is not sealed.</summary>
        int TypeId { get; }

        /// <summary>Whether <paramref name="value"/> (not null) is exactly the type. A sealed class is not asked.</summary>
        bool IsExact(object value) => throw new NotSupportedException();

        /// <summary>Writes <paramref name="value"/>, a subtype (<see cref="IsExact"/> is false): its type id and its
        /// body. A sealed class is not asked.</summary>
        void WriteOther(object value, ref Writer writer) => throw new NotSupportedException();
    }

    /// <summary>
    /// What a generated formatter of a flat class calls, over its layout and its chain of items (a generated class
    /// derives this one to name both once): the runs of a collection (<see cref="INinoFormatter.WriteRun"/>,
    /// <see cref="INinoFormatter.ReadRun"/>) and one body's write (the formatter's <c>WriteBody</c>, a base's
    /// <c>WriteMembers</c>). One body is read by the formatter's own code, member by member, except in a base's run
    /// (<see cref="ReadDispatchBody{T,TFormatter}"/>).
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public abstract class NinoFlat<TLayout, TBody>
        where TLayout : struct, INinoFlatLayout
        where TBody : struct, INinoItem
    {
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
            if (run.Count <= NinoKind<TFormatter>.PrefetchThreshold ||
                !NinoPrefetch.TryWrite<T, TFormatter>(in run, ref writer))
                NinoItemRuns.WriteRun<T, TFormatter, Sealed>(in run, ref writer, depth);
        }

        /// <summary>
        /// Writes <paramref name="count"/> values in a row (at least one) of a sealed class, after that count where
        /// <paramref name="counted"/>. <paramref name="depth"/> as in <see cref="WriteSealed{T,TFormatter}"/>.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteSealedRow<T, TFormatter>(ref byte first, int count, bool counted, ref Writer writer,
            int depth)
            where T : class
            where TFormatter : struct, INinoFormatter<T>
        {
            if (WriteOutside<T, TFormatter>(ref first, count, counted, ref writer, depth))
                return;
            // A test of one type: the chain's own sums (FixedBytes, WriteSpace) leave locals for every part until they
            // fold.
#if NET8_0_OR_GREATER
            if (typeof(INinoFixedBody).IsAssignableFrom(typeof(TLayout)))
#else
            if (NinoRuns.FixedBody<TLayout>.Is)
#endif
            {
                ref byte free = ref writer.FreeSpace(out int available);
                writer.UnsafeSetFree(NinoItemRuns.WriteFixedRow<Sealed>(ref first, count, counted, ref free, available,
                    writer.UnsafeBuffer));
            }
            else
            {
                NinoItemRuns.WriteRow<T, Sealed>(ref first, count, counted, ref writer);
            }
        }

        /// <summary>As <see cref="WriteSealedRow{T,TFormatter}"/>, a class that is not sealed.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteTypedRow<T, TFormatter>(ref byte first, int count, bool counted, ref Writer writer,
            int depth)
            where T : class
            where TFormatter : struct, INinoFormatter<T>
        {
            if (!WriteOutside<T, TFormatter>(ref first, count, counted, ref writer, depth))
                NinoItemRuns.WriteRow<T, Typed>(ref first, count, counted, ref writer);
        }

        // The rows the items do not take in the caller's loop, written here: one too deep for inline bodies, and a long
        // one whose objects lie scattered, each warmed ahead (NinoPrefetch).
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool WriteOutside<T, TFormatter>(ref byte first, int count, bool counted, ref Writer writer,
            int depth)
            where T : class
            where TFormatter : struct, INinoFormatter<T>
        {
            if (writer.Depth + depth > NinoDepth.Inline)
            {
                NinoRun.WriteDeepRow<T, TFormatter>(ref first, count, counted, ref writer);
                return true;
            }

            if (count <= NinoKind<TFormatter>.PrefetchThreshold)
                return false;
            int end = NinoRuns.WriteScattered<T, TFormatter>(ref first, count, counted, writer.UnsafeBuffer,
                writer.Position);
            if (end < 0)
                return false;
            writer.UnsafeSetPosition(end);
            return true;
        }

        // The fewest values a base's run takes its items with, and how many of them are looked at first.
        private const int MinMixedRun = 16;
        private const int MixedProbe = 8;

        /// <summary>
        /// Whether a base's run goes through its own items (<see cref="WriteTyped{T,TFormatter}"/>) rather than through
        /// its dispatch: 16 values or more, without keys or free entries, unless more than one of the first eight is a
        /// subtype (each leaves the items for the dispatch and enters them again, #440). Against the dispatch (local
        /// x64, alternated): a run of the base's own objects wrote in 0.63, 0.56 and 0.80 of its time at 16, 32 and
        /// 1,000 values, one in 13 a subtype in 0.85, 0.75 and 0.77, every other one on par. From four values a run of
        /// four took 1.5 (the probe), and without the probe a run alternating with subtypes 1.6 to 2.3.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TakesRun(in NinoRun run) =>
            (run.Key | (run.InUse ^ NinoRun.AllInUse)) == 0 && run.Count >= MinMixedRun && IsMostlyExact(in run);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool IsMostlyExact(in NinoRun run)
        {
            ref byte entry = ref run.First;
            int subtypes = 0;
            for (int i = MixedProbe; i > 0; i--, entry = ref NinoRun.Next(ref entry, run.Stride))
            {
                object value = Slot(ref entry);
                if (value != null && !default(TLayout).IsExact(value) && ++subtypes > 1)
                    return false;
            }

            return true;
        }

        /// <summary>As <see cref="WriteSealed{T,TFormatter}"/>, a class that is not sealed: each its type id, then its
        /// body; a subtype through <typeparamref name="TFormatter"/>.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void WriteTyped<T, TFormatter>(in NinoRun run, ref Writer writer, int depth)
            where T : class
            where TFormatter : struct, INinoFormatter<T>
        {
            if (run.Count <= NinoKind<TFormatter>.PrefetchThreshold ||
                !NinoPrefetch.TryWrite<T, TFormatter>(in run, ref writer))
                NinoItemRuns.WriteRun<T, TFormatter, Typed>(in run, ref writer, depth);
        }

        /// <summary>
        /// Reads the values of <paramref name="run"/> (not empty) of a sealed class in place: empty slots get their
        /// objects in <see cref="Made"/>'s loop, held objects are read into in <see cref="Held"/>'s. Null data over a
        /// held object goes through <typeparamref name="TFormatter"/>.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void ReadSealed<T, TFormatter>(in NinoRun run, ref Reader reader, int depth)
            where T : class
            where TFormatter : struct, INinoFormatter<T> =>
            NinoItemRuns.ReadRun<T, TFormatter, Held, Made>(in run, ref reader, depth);

        /// <summary>As <see cref="ReadSealed{T,TFormatter}"/>, a class that is not sealed: another type id through
        /// <typeparamref name="TFormatter"/>.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void ReadTyped<T, TFormatter>(in NinoRun run, ref Reader reader, int depth)
            where T : class
            where TFormatter : struct, INinoFormatter<T> =>
            NinoItemRuns.ReadRun<T, TFormatter, Typed, Typed>(in run, ref reader, depth);

        /// <summary>
        /// Writes the body of <paramref name="value"/> (not null), out of line at a cursor of its own (in registers,
        /// not in the caller's memory): a body too large to inline into its callers. A value an item rejects leaves the
        /// caller's writer as it was.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void WriteBody(object value, ref Writer writer) => WriteInline(value, ref writer);

        /// <summary>As <see cref="WriteBody"/>, inlined into the caller: a small body.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteInline(object value, ref Writer writer)
        {
            int space = default(TBody).WriteSpace;
            writer.Ensure(space);
            // The items' base is a reference to the object (INinoMember): the parameter's address, which the JIT turns
            // back into the parameter once the items are inlined.
            NinoWriteCursor.Write<TBody>(ref Unsafe.As<object, byte>(ref value), space, 0, ref writer);
        }

        /// <inheritdoc cref="NinoOutlined.WriteTop{TFormatter}"/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteTop(object value, NinoArrayBufferWriter buffer) =>
            NinoOutlined.WriteTop<Outlined>(value, buffer);

        private readonly struct Outlined : INinoOutlinedBody
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void WriteOutlined(object instance, ref Writer writer) => WriteInline(instance, ref writer);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ref object Slot(ref byte item) => ref Unsafe.As<byte, object>(ref item);

        // The body of `value` behind its header at `at`, as INinoWriteItem.UnsafeWrite. Bodies a formatter called in it
        // deferred are written behind it where it is the outermost, as Writer.ExitBody. The body is in one place: the
        // JIT folds a test of the chain's properties only once it inlined them, after both arms.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int WriteObject(object value, ref NinoWriteCursor cursor, int at, int space, int open,
            ref Writer writer)
        {
            at = default(TBody).UnsafeWrite(ref Unsafe.As<object, byte>(ref value), ref cursor, at, space, open + 1,
                ref writer);
            if (open != 0 || (default(TBody).Leaves & NinoLeaves.Write) == 0 || !writer.HasContext || writer.Depth != 0)
                return at;

            writer.UnsafeExitTopAt(ref cursor.Peek(out int available), available, at, space);
            cursor.Take(ref writer);
            return 0;
        }

        // A subtype at `at` behind the cursor, through its formatter; `space` bytes are free behind it.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteOther(object value, ref byte cursor, int available, int at, int space, int open,
            ref Writer writer)
        {
            writer.UnsafeSetCursor(ref Unsafe.Add(ref cursor, at), available - at);
            writer.Open(open);
            default(TLayout).WriteOther(value, ref writer);
            writer.Open(-open);
            writer.Ensure(space);
        }

        /// <summary>
        /// A sealed class whose body is flat, at a reference to it: its presence byte, then <typeparamref name="TBody"/>.
        /// The element of a run (<see cref="WriteSealed{T,TFormatter}"/>), and, behind a generated struct (#451), a
        /// member of another flat type (#355). Reads go into the object held (its strings kept where unchanged), or
        /// make one (<see cref="INinoFlatLayout.Create"/>). Null data over a held object leaves the element: the
        /// formatter drops it and hands it to the recycler (<see cref="NinoRecycler"/>).
        /// </summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public readonly struct Sealed : INinoItem
        {
            /// <inheritdoc/>
            public int FixedBytes => 0;

            /// <inheritdoc/>
            public NinoLeaves Leaves
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => NinoLeaves.Read | default(TBody).Leaves;
            }

            /// <inheritdoc/>
            public int WriteSpace
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => 1 + default(TBody).WriteSpace;
            }

            /// <inheritdoc/>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public int UnsafeWrite(ref byte item, ref NinoWriteCursor cursor, int at, int space, int open,
                ref Writer writer)
            {
                object value = Slot(ref item);
                ref byte flag = ref Unsafe.Add(ref cursor.Peek(out _), at);
                if (value == null)
                {
                    flag = NinoWire.Null;
                    cursor.Advance(at + 1);
                    return 0;
                }

                flag = NinoWire.NotNull;
                cursor.Advance(WriteObject(value, ref cursor, at + 1, space, open, ref writer));
                return 0;
            }

            /// <inheritdoc/>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public bool UnsafeRead(ref NinoReadCursor cursor, ref byte item, bool fresh) =>
                ReadObject(ref cursor, ref item, fresh, Slots.All);
        }

        /// <summary>The slots a run's read loop takes; it leaves the others for the other loop.</summary>
        private enum Slots
        {
            All,
            Held,
            Empty,
        }

        // `fresh` and `slots` are constants, tested before what is loaded: the JIT then never imports the other arm,
        // whose parts took a new dictionary's loop past what one method may inline (its hash steps stayed calls).
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool ReadObject(ref NinoReadCursor cursor, ref byte item, bool fresh, Slots slots)
        {
            ref byte source = ref cursor.Peek(out int available);
            // One check of the presence byte and the body's raw parts; null alone is shorter.
            if (available < 1 + default(TBody).FixedBytes && (available < 1 || source == NinoWire.NotNull))
                NinoThrow.EndOfData();
            byte flag = source;
            if (flag != NinoWire.NotNull)
            {
                if (flag != NinoWire.Null)
                    NinoThrow.InvalidPresence(flag);
                if (fresh)
                    Slot(ref item) = null; // scratch storage may hold a previous group's
                else if (Slot(ref item) != null)
                    return false;
                cursor.Advance(1);
                return true;
            }

            object value;
            if (fresh || (value = Slot(ref item)) == null)
            {
                if (slots == Slots.Held)
                    return false;
                if (slots == Slots.All && default(TBody).FixedBytes != default(TBody).WriteSpace)
                {
                    int size = ReadNew(ref source, available, ref item);
                    if ((default(TBody).Leaves & NinoLeaves.Read) != 0 && size < 0)
                        return false;
                    cursor.Advance(size);
                    return true;
                }

                return ReadNew(ref cursor, ref item);
            }

            if (slots == Slots.Empty)
                return false;
            cursor.Skip(1, aside: default(TBody).FixedBytes);
            bool read = default(TBody).UnsafeRead(ref cursor, ref Unsafe.As<object, byte>(ref value), fresh: false);
            cursor.Settle();
            return read;
        }

        // The object behind the presence byte at the cursor, its raw parts checked. Stored after the read: a rejected
        // or left one leaves no new object (the result tested only for a body that may leave: a test after every body
        // read a flat class's runs in 1.05 times their time).
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool ReadNew(ref NinoReadCursor cursor, ref byte item)
        {
            cursor.Skip(1, aside: default(TBody).FixedBytes);
            object value = default(TLayout).Create();
            if (!default(TBody).UnsafeRead(ref cursor, ref Unsafe.As<object, byte>(ref value), fresh: true) &&
                (default(TBody).Leaves & NinoLeaves.Read) != 0)
                return false;
            cursor.Settle();
            Slot(ref item) = value;
            return true;
        }

        // As above, out of line; returns the bytes read.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int ReadNew(ref byte source, int available, scoped ref byte item)
        {
            var cursor = new NinoReadCursor(ref source, available);
            return ReadNew(ref cursor, ref item) ? available - cursor.Available : NinoReadCursor.Left;
        }

        /// <summary>
        /// An element of <see cref="ReadSealed{T,TFormatter}"/> that holds an object, read into it as
        /// <see cref="Sealed"/> does. An empty slot leaves the loop for <see cref="Made"/>'s.
        /// </summary>
        private readonly struct Held : INinoReadItem
        {
            public int FixedBytes => 0;

            public NinoLeaves Leaves => NinoLeaves.Read;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public bool UnsafeRead(ref NinoReadCursor cursor, ref byte item, bool fresh) =>
                ReadObject(ref cursor, ref item, fresh: false, Slots.Held);
        }

        /// <summary>
        /// An element of <see cref="ReadSealed{T,TFormatter}"/> whose slot is empty: its object is made in the loop. With
        /// a call per element (<see cref="Sealed"/>) the call's frame took a new list of orders some 35 instructions and
        /// 20 stack accesses an order on x64. A slot that holds an object leaves the loop for <see cref="Held"/>'s: one
        /// loop with both bodies kept its state on the stack.
        /// </summary>
        private readonly struct Made : INinoReadItem
        {
            public int FixedBytes => 0;

            public NinoLeaves Leaves => NinoLeaves.Read;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public bool UnsafeRead(ref NinoReadCursor cursor, ref byte item, bool fresh) =>
                ReadObject(ref cursor, ref item, fresh: false, Slots.Empty);
        }

        /// <summary>
        /// As <see cref="Sealed"/>, a class that is not sealed: its type id (0 for null), its exact type checked per
        /// element; a subtype, or on a read another type id, an element holding a subtype, or null data over a held
        /// object, leaves the run (or the element of an outer run, a member).
        /// </summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public readonly struct Typed : INinoItem
        {
            /// <inheritdoc/>
            public int FixedBytes => 0;

            /// <inheritdoc/>
            public NinoLeaves Leaves => NinoLeaves.Read | NinoLeaves.Write;

            /// <inheritdoc/>
            public int WriteSpace
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => sizeof(int) + default(TBody).WriteSpace;
            }

            /// <inheritdoc/>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public int UnsafeWrite(ref byte item, ref NinoWriteCursor cursor, int at, int space, int open,
                ref Writer writer)
            {
                object value = Slot(ref item);
                ref byte id = ref Unsafe.Add(ref cursor.Peek(out _), at);
                if (value == null)
                {
                    NinoUnsafe.Write(ref id, NinoWire.NullTypeId);
                    cursor.Advance(at + sizeof(int));
                    return 0;
                }

                if (!default(TLayout).IsExact(value))
                {
                    WriteOther(value, ref cursor.Peek(out int available), available, at, space, open, ref writer);
                    cursor.Take(ref writer);
                    return 0;
                }

                NinoUnsafe.Write(ref id, default(TLayout).TypeId);
                cursor.Advance(WriteObject(value, ref cursor, at + sizeof(int), space, open, ref writer));
                return 0;
            }

            /// <inheritdoc/>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public bool UnsafeRead(ref NinoReadCursor cursor, ref byte item, bool fresh)
            {
                ref byte source = ref cursor.Peek(out int available);
                // One check of the id and the body's raw parts, as in ReadObject.
                if (available < sizeof(int) + default(TBody).FixedBytes &&
                    (available < sizeof(int) || NinoUnsafe.Read<int>(ref source) == default(TLayout).TypeId))
                    NinoThrow.EndOfData();
                int id = NinoUnsafe.Read<int>(ref source);
                object value = Slot(ref item);
                if (id != default(TLayout).TypeId)
                {
                    if (id != NinoWire.NullTypeId || value != null)
                        return false;
                    cursor.Advance(sizeof(int));
                    return true;
                }

                bool made = value == null;
                if (made)
                    value = default(TLayout).Create();
                else if (!default(TLayout).IsExact(value))
                    return false;
                cursor.Skip(sizeof(int), aside: default(TBody).FixedBytes);
                if (!default(TBody).UnsafeRead(ref cursor, ref Unsafe.As<object, byte>(ref value), made) &&
                    (default(TBody).Leaves & NinoLeaves.Read) != 0)
                    return false;
                cursor.Settle();
                if (made)
                    Slot(ref item) = value;
                return true;
            }
        }

        /// <summary>The room of <see cref="WriteCase"/>.</summary>
        public static int CaseSpace
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => sizeof(int) + default(TBody).WriteSpace;
        }

        /// <summary>
        /// Writes <paramref name="value"/>, exactly this class, as a case of a base's run
        /// (<see cref="INinoWriteCases"/>): its type id, then its body. The run compared the bodies the chain opens
        /// with the inline depth.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int WriteCase(object value, int id, ref NinoWriteCursor cursor, int at, ref Writer writer)
        {
            NinoUnsafe.Write(ref cursor.At(at), id);
            return WriteObject(value, ref cursor, at + sizeof(int), default(TBody).WriteSpace, 0, ref writer);
        }

        /// <summary>As <see cref="WriteCase"/>, a call: for a loop that holds the code of too many cases. The caller
        /// hands the result to <see cref="NinoWriteCursor.Pass"/>.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static int CallCase(object value, int id, ref byte destination, int available, ref Writer writer)
        {
            var cursor = new NinoWriteCursor(ref destination, available);
            return cursor.End(WriteCase(value, id, ref cursor, 0, ref writer), ref destination, available, ref writer);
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
            // The next item is where the cursor stopped: from a difference of the bytes left its address waited for
            // three stores and loads of them an item (class-tuple reads 1.05 of the time on x64).
            var cursor = new NinoReadCursor(ref Unsafe.Add(ref item, sizeof(int)), available - sizeof(int));
            object value = slot;
            if (value == null)
            {
                value = default(TLayout).Create();
                if (!cursor.Read(default(TBody), ref Unsafe.As<object, byte>(ref value), fresh: true))
                    goto Left;
                slot = value;   // After the read: a rejected or left item leaves no new object.
            }
            else if (!cursor.Read(default(TBody), ref Unsafe.As<object, byte>(ref value), fresh: false))
                goto Left;
            return ref cursor.Peek(out _);

        Left:
            return ref NinoObject.ReadLeftItem<T, TFormatter>(ref item, available, ref slot, ref reader);
        }
    }

    /// <summary>
    /// What a generated formatter of a struct whose body is flat calls over its chain of items (a generated class derives
    /// this one to name it once): the runs of a collection, each element read and written in place
    /// (<see cref="INinoFormatter.WriteRun"/>, <see cref="INinoFormatter.ReadRun"/>) by the item loops, an element
    /// the items leave (a keyed entry out of order, a nested class's subtype) through <typeparamref name="TFormatter"/>.
    /// One value is written and read member by member.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public abstract class NinoFlatValues<TBody> where TBody : struct, INinoItem
    {
        /// <summary>The body itself, for the generated formatter's own item and the item another flat type nests: one
        /// level of inlining less than through a struct around it.</summary>
        public static TBody Body
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default;
        }

        /// <summary>Writes <paramref name="count"/> values in a row (at least one), as
        /// <see cref="NinoFlat{TLayout,TBody}.WriteSealedRow{T,TFormatter}"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteRow<T, TFormatter>(ref byte first, int count, bool counted, ref Writer writer, int depth)
            where T : struct
            where TFormatter : struct, INinoFormatter<T>
        {
            if (writer.Depth + depth > NinoDepth.Inline)
                NinoRun.WriteDeepRow<T, TFormatter>(ref first, count, counted, ref writer);
            else
                NinoItemRuns.WriteRow<T, TBody>(ref first, count, counted, ref writer);
        }

        /// <summary>Writes the values of <paramref name="run"/> (not empty; free entries skipped);
        /// <paramref name="depth"/> as <see cref="NinoFlat{TLayout,TBody}.WriteSealed{T,TFormatter}"/>'s.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void Write<T, TFormatter>(in NinoRun run, ref Writer writer, int depth)
            where T : struct
            where TFormatter : struct, INinoFormatter<T> =>
            NinoItemRuns.WriteRun<T, TFormatter, TBody>(in run, ref writer, depth);

        /// <summary>Reads the values of <paramref name="run"/> (not empty, every one in use) in place.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void Read<T, TFormatter>(in NinoRun run, ref Reader reader, int depth)
            where T : struct
            where TFormatter : struct, INinoFormatter<T> =>
            NinoItemRuns.ReadRun<T, TFormatter, TBody, TBody>(in run, ref reader, depth);
    }
}
