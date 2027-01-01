using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Nino.Core.Internal;

namespace Nino.Core.CompilerServices
{
    /// <summary>
    /// Header handling for generated class formatters. A generated formatter implements
    /// <see cref="INinoBodyFormatter{T}"/> and forwards <c>Serialize</c>/<c>Deserialize</c> to one of these.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static class NinoObject
    {
        /// <summary>The first pointer-sized word of a non-null object on IL2CPP or CoreCLR.</summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe nint Header(object instance) => *(nint*)Unsafe.As<object, nint>(ref instance);

        private sealed class ObjectData
        {
#pragma warning disable CS0649 // Used as an anchor for offsets measured on the actual object.
            public byte Anchor;
#pragma warning restore CS0649
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static ref byte DataAnchor(object instance) => ref Unsafe.As<ObjectData>(instance).Anchor;

        /// <summary>
        /// Generated subtype dispatch: whether a body opened now is too deep to write in place
        /// (<see cref="NinoDepth.Inline"/> bodies are open, or the stack has no room for another). The dispatch checks
        /// it once, then writes its subtypes with <see cref="WriteExactShallow{TSub,TFormatter}"/>, and leaves the deep
        /// case to the registry (<see cref="NinoSubtypes{TBase}.SerializeDeep(TBase, ref Writer)"/>).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool IsDeep(ref Writer writer) => writer.Depth >= NinoDepth.Checked && writer.IsDeep();

        /// <summary>
        /// As <see cref="IsDeep(ref Writer)"/> for a run of values that open up to <paramref name="depth"/> bodies in
        /// each other (a generated literal): compared once for all of them, and a shallow run compares once.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool IsDeep(ref Writer writer, int depth) =>
            writer.Depth >= FirstCompared(depth) && (writer.Depth > NinoDepth.Inline - depth || writer.IsDeep());

        /// <summary>As <see cref="IsDeep(ref Writer, int)"/>, for a run read.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool IsDeep(ref Reader reader, int depth) =>
            reader.Depth >= FirstCompared(depth) && (reader.Depth > NinoDepth.Inline - depth || reader.IsDeep());

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int FirstCompared(int depth) => Math.Min(NinoDepth.Checked, NinoDepth.Inline - depth + 1);

        /// <summary>
        /// Generated subtype dispatch: writes the type id and the body of a value whose runtime type the caller
        /// checked to be exactly <typeparamref name="TSub"/>.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteExact<TSub, TFormatter>(object value, ref Writer writer)
            where TSub : class
            where TFormatter : struct, INinoBodyFormatter<TSub>
        {
            writer.UnsafeWrite(default(TFormatter).TypeId);
            WriteBody<TSub, TFormatter>(Unsafe.As<TSub>(value), ref writer);
        }

        /// <summary>
        /// <see cref="WriteExact{TSub,TFormatter}"/> where the caller checked that the body is not too deep
        /// (<see cref="IsDeep"/> is false): the type id and the body, without the deep path, which a dispatch of many
        /// subtypes would otherwise hold once per subtype.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteExactShallow<TSub, TFormatter>(object value, ref Writer writer)
            where TSub : class
            where TFormatter : struct, INinoBodyFormatter<TSub>
        {
            writer.UnsafeWrite(default(TFormatter).TypeId);
            WriteShallowBody<TSub, TFormatter>(value, ref writer);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void WriteShallowBody<TSub, TFormatter>(object value, ref Writer writer)
            where TSub : class
            where TFormatter : struct, INinoBodyFormatter<TSub>
        {
            // WriteBody spelled out: where this is not inlined it is shared code, and an inlined WriteBody (a
            // generic method) would look up its generic context on every call, though only its deep path needs it.
            var sub = Unsafe.As<TSub>(value);
            if ((default(TFormatter).BodyTraits & NinoBodyTraits.Nests) == 0)
            {
                default(TFormatter).WriteBody(sub, ref writer);
                return;
            }

            int depth = writer.Depth;
            writer.Depth = depth + 1;
            default(TFormatter).WriteBody(sub, ref writer);
            writer.ExitBody(depth);
        }

        /// <summary>
        /// The type id and the raw body of <paramref name="value"/> (exactly <typeparamref name="T"/>): in one
        /// reservation, or deferred when <see cref="NinoDepth.Inline"/> bodies are open.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WriteOwnRaw<T, TFormatter>(T value, ref Writer writer)
            where T : class
            where TFormatter : struct, INinoRawBodyFormatter<T>
        {
            if (TryOpen<T, TFormatter>(value, ref writer, writer.Depth, sizeof(int)))
                WriteRawWithId<T, TFormatter>(value, ref writer);
        }

        /// <summary>The type id and the raw body of <paramref name="value"/>, in one reservation (no depth check).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WriteRawWithId<T, TFormatter>(T value, ref Writer writer)
            where T : class
            where TFormatter : struct, INinoRawBodyFormatter<T>
        {
            ref byte block = ref writer.Reserve(sizeof(int) + default(TFormatter).BodySize);
            NinoUnsafe.Write(ref block, default(TFormatter).TypeId);
            default(TFormatter).WriteRawBody(value, ref block, sizeof(int));
        }

        /// <summary>The presence byte and the raw body of <paramref name="value"/>, in one reservation (no depth check).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WriteRawWithFlag<T, TFormatter>(T value, ref Writer writer)
            where T : class
            where TFormatter : struct, INinoRawBodyFormatter<T>
        {
            ref byte block = ref writer.Reserve(1 + default(TFormatter).BodySize);
            block = NinoWire.NotNull;
            default(TFormatter).WriteRawBody(value, ref block, 1);
        }

        /// <summary>
        /// Generated subtype dispatch, one case of its switch on the type id, where the caller checked that a body opened
        /// now is not too deep (<see cref="IsDeep(ref Reader)"/>): reads the body of <typeparamref name="TSub"/> (its
        /// type id consumed) into a slot declared as <typeparamref name="TBase"/> that holds null or exactly a
        /// <typeparamref name="TSub"/>; a slot holding another type goes to the registry
        /// (<see cref="NinoSubtypes{TBase}.DeserializeOther"/>, which recycles that instance and reads a new one), as
        /// the switch leaves it the deep and unknown cases. The body's read is all a case holds inline: no deferral, no
        /// allocation of its own.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ReadExactShallow<TBase, TSub, TFormatter>(ref Reader reader, ref TBase value)
            where TBase : class
            where TSub : class, TBase
            where TFormatter : struct, INinoBodyFormatter<TSub>
        {
            if (ReadOtherIfDifferent<TBase, TSub>(default(TFormatter).TypeId, ref reader, ref value))
                return;

            // The slot itself, seen as a TSub slot (it holds null or a TSub): a local copy would reach the body by
            // address, an untracked GC slot zeroed in the prolog (and stored back through a second write barrier).
            ReadCountedBody<TSub, TFormatter>(ref reader, ref Unsafe.As<TBase, TSub>(ref value));
        }

        /// <summary>A body whose caller checked the depth: counted where it can open others.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ReadCountedBody<T, TFormatter>(ref Reader reader, ref T slot)
            where T : class
            where TFormatter : struct, INinoBodyFormatter<T>
        {
            if ((default(TFormatter).BodyTraits & NinoBodyTraits.Nests) == 0)
            {
                default(TFormatter).ReadBody(ref reader, ref slot);
                return;
            }

            int depth = reader.Depth;
            reader.Depth = depth + 1;
            default(TFormatter).ReadBody(ref reader, ref slot);
            reader.ExitBody(depth);
        }

        /// <summary>
        /// A case of a generated base's run (<see cref="INinoReadCases"/>) whose body takes the reader: moves it behind the
        /// type id of <paramref name="item"/>, <paramref name="available"/> bytes before the end, reads the body into
        /// <paramref name="slot"/>, which holds null or exactly a <typeparamref name="T"/>, and returns the next item.
        /// <paramref name="bounded"/>: the run compared the most bodies this one opens with the inline depth
        /// (<see cref="NinoDispatch.ReadRun{TBase, TCases}"/>), and <typeparamref name="TFormatter"/> is the twin that
        /// counts none.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ref byte ReadRunItem<T, TFormatter>(ref byte item, int available, ref object slot,
            ref Reader reader, bool bounded)
            where T : class
            where TFormatter : struct, INinoBodyFormatter<T>
        {
            reader.GiveCursor(ref Unsafe.Add(ref item, sizeof(int)), available - sizeof(int));
            if (bounded)
                default(TFormatter).ReadBody(ref reader, ref Unsafe.As<object, T>(ref slot));
            else
                ReadCountedBody<T, TFormatter>(ref reader, ref Unsafe.As<object, T>(ref slot));
            return ref reader.Peek();
        }

        /// <summary><see cref="ReadRunItem{T, TFormatter}"/> for an item its flat chain left.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static ref byte ReadLeftItem<T, TFormatter>(ref byte item, int available, ref object slot,
            ref Reader reader)
            where T : class
            where TFormatter : struct, INinoBodyFormatter<T> =>
            ref ReadRunItem<T, TFormatter>(ref item, available, ref slot, ref reader, bounded: false);

        /// <summary>Reads a known exact subtype with a generator-proven bound on its nested bodies.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ReadExactShallow<TBase, TSub, TFormatter, TShallow>(
            ref Reader reader, ref TBase value, int bound)
            where TBase : class
            where TSub : class, TBase
            where TFormatter : struct, INinoBodyFormatter<TSub>
            where TShallow : struct, INinoBodyFormatter<TSub>
        {
            if (reader.Depth >= NinoDepth.Inline - bound)
            {
                ReadExactShallow<TBase, TSub, TFormatter>(ref reader, ref value);
                return;
            }

            if (!ReadOtherIfDifferent<TBase, TSub>(default(TFormatter).TypeId, ref reader, ref value))
                default(TShallow).ReadBody(ref reader, ref SameTypeSlot<TBase, TSub>(ref value));
        }

        /// <summary>Handles a reused slot containing a different subtype through the registry.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool ReadOtherIfDifferent<TBase, TSub>(int id, ref Reader reader, ref TBase value)
            where TBase : class
            where TSub : class, TBase
        {
            if (value == null || value.GetType() == typeof(TSub))
                return false;
            NinoSubtypes<TBase>.DeserializeOther(id, ref reader, ref value);
            return true;
        }

        /// <summary>
        /// Generated subtype dispatch: whether a body opened now is too deep to read in place
        /// (<see cref="NinoDepth.Inline"/> bodies are open, or the stack has no room for another); the dispatch then
        /// leaves it to the registry.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool IsDeep(ref Reader reader) => reader.Depth >= NinoDepth.Checked && reader.IsDeep();

        /// <summary>
        /// Generated subtype dispatch: a slot of a derived type seen as a slot of its base, whose dispatch reads it.
        /// Only for null and a type id that names a <typeparamref name="TSub"/>
        /// (<see cref="NinoSubtypes{TBase}.Find(int)"/>): a read stores the object before its members, so nothing
        /// behind it can keep another type out of the slot.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ref TBase AsBaseSlot<TSub, TBase>(ref TSub slot)
            where TSub : class, TBase
            where TBase : class =>
            ref Unsafe.As<TSub, TBase>(ref slot);

        /// <summary>
        /// Generated dispatch of a generic base: <paramref name="value"/> as <typeparamref name="T"/>, which the caller
        /// checked is the type it is declared as (<c>typeof(Base&lt;TArg&gt;) == typeof(T)</c>).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static T SameType<T>(object value) where T : class => Unsafe.As<T>(value);

        /// <summary>
        /// Generated dispatch of a generic base: a slot as a slot of <typeparamref name="TTo"/>, which the caller checked
        /// is <typeparamref name="TFrom"/>.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ref TTo SameTypeSlot<TFrom, TTo>(ref TFrom slot) => ref Unsafe.As<TFrom, TTo>(ref slot);

        /// <summary>
        /// Compatibility entry for formatters generated by 4.0.0-rc.10 and earlier, which read a slot declared as
        /// <typeparamref name="T"/> through a base's dispatch whatever type the data named: rejects an object that is
        /// not a <typeparamref name="T"/>. Data that ends inside the object's body never gets here (see
        /// <see cref="AsBaseSlot{TSub,TBase}"/>), so formatters generated now test the id before the read.
        /// </summary>
        /// <remarks>
        /// Never inlined: the base's dispatch stored the object through a retyped reference (<see cref="AsBaseSlot{TSub,TBase}"/>),
        /// so where the JIT sees the slot's declaration it takes the object for a <typeparamref name="T"/> and drops the
        /// check, in Tier1 and without tiering, also for a value loaded from the slot as an object.
        /// </remarks>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void EnsureSubtype<T>(ref T slot) where T : class
        {
            object value = Unsafe.As<T, object>(ref slot);
            if (value == null || value is T)
                return;
            // The caller's slot must not keep an object its declared type does not allow.
            slot = null;
            NinoThrow.NotASubtype(typeof(T), value.GetType());
        }

        /// <summary>
        /// Generated read of a <c>[NinoType]</c> collection (a class deriving from <c>List&lt;T&gt;</c>...): its elements
        /// are the object itself, so data whose element count says null (-1) is rejected before its members are read
        /// into it.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void EnsureElements<T>(T value) where T : class
        {
            if (value == null)
                NinoThrow.NullElements(typeof(T));
        }

        /// <summary>
        /// Writes the body of a class, or defers it when <see cref="NinoDepth.Inline"/> bodies are open; fails where
        /// the stack has no room for it before that (see <see cref="NinoDepth"/>).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteBody<T, TFormatter>(T value, ref Writer writer)
            where T : class
            where TFormatter : struct, INinoBodyFormatter<T>
        {
            int depth = writer.Depth;
            if (!TryOpen<T, TFormatter>(value, ref writer, depth, header: 0))
                return;
            default(TFormatter).WriteBody(value, ref writer);
            Close<T, TFormatter>(ref writer, depth);
        }

        /// <summary>
        /// Opens the body of <paramref name="value"/> below <paramref name="depth"/> open ones, for
        /// <see cref="Close{T,TFormatter}"/> to close; one nested too deep is deferred (false), behind the
        /// <paramref name="header"/> its reservation would have held (the type id's 4 bytes, the presence byte or none),
        /// or, where it cannot be deferred, written in place up to <see cref="NinoSettings.MaxDepth"/>.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryOpen<T, TFormatter>(T value, ref Writer writer, int depth, int header)
            where T : class
            where TFormatter : struct, INinoBodyFormatter<T>
        {
            bool deep;
            // Nothing nests in this body: the depth it would count is seen by no other body, and the stack that had
            // room for what holds it has room for it.
            if ((default(TFormatter).BodyTraits & NinoBodyTraits.Nests) == 0)
                deep = depth >= NinoDepth.Inline;
            else
                deep = writer.IsDeep(depth);
            if (deep)
            {
                if ((default(TFormatter).BodyTraits & NinoBodyTraits.Deferrable) != 0)
                {
                    if (header == sizeof(int))
                        writer.UnsafeWrite(default(TFormatter).TypeId);
                    else if (header != 0)
                        writer.UnsafeWrite(NinoWire.NotNull);
                    writer.DeferBody<T, TFormatter>(value);
                    return false;
                }

                writer.EnsureInPlace(typeof(T), depth);
            }

            if ((default(TFormatter).BodyTraits & NinoBodyTraits.Nests) != 0)
                writer.Depth = depth + 1;
            return true;
        }

        /// <summary>Closes the body <see cref="TryOpen{T,TFormatter}"/> opened at <paramref name="depth"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Close<T, TFormatter>(ref Writer writer, int depth)
            where T : class
            where TFormatter : struct, INinoBodyFormatter<T>
        {
            if ((default(TFormatter).BodyTraits & NinoBodyTraits.Nests) != 0)
                writer.ExitBody(depth);
        }

        /// <summary>
        /// Reads the body of a class (into <paramref name="value"/>, null or exactly <typeparamref name="T"/>), or,
        /// as deep as <see cref="WriteBody{T,TFormatter}"/> deferred it, creates the instance and reads the body
        /// later. Fails where the stack has no room for it before that. One that cannot be deferred is read in place up
        /// to <see cref="NinoSettings.MaxDepth"/>.
        /// </summary>
        /// <remarks>
        /// One call of the body, behind checks that take the reader by value: another with its address, however rarely
        /// made, would keep a loop's reader in memory (records of an int and a string read in 1.06 of the cycles, Apple M4).
        /// </remarks>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ReadBody<T, TFormatter>(ref Reader reader, ref T value)
            where T : class
            where TFormatter : struct, INinoBodyFormatter<T>
        {
            int depth = reader.Depth;
            // As in TryOpen: nothing nests in this body. Each form branches on its own test: a flag both set was built and
            // tested again for every body (StateSnapshot read in 1.05 of the cycles, Apple M4, .NET 11).
            if ((default(TFormatter).BodyTraits & NinoBodyTraits.Nests) == 0)
            {
                if (depth >= NinoDepth.Inline && !TryReadDeep<T, TFormatter>(ref reader, ref value, depth))
                    return;
                default(TFormatter).ReadBody(ref reader, ref value);
                return;
            }

            if (reader.IsDeep(depth) && !TryReadDeep<T, TFormatter>(ref reader, ref value, depth))
                return;
            reader.Depth = depth + 1;
            default(TFormatter).ReadBody(ref reader, ref value);
            reader.ExitBody(depth);
        }

        /// <summary>
        /// A body nested too deep: deferred behind its instance, created here (false), or, where it cannot be, to be
        /// read in place (true) up to <see cref="NinoSettings.MaxDepth"/>.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryReadDeep<T, TFormatter>(ref Reader reader, ref T value, int depth)
            where T : class
            where TFormatter : struct, INinoBodyFormatter<T>
        {
            if ((default(TFormatter).BodyTraits & NinoBodyTraits.Deferrable) != 0)
            {
                // The instance is passed by value: a local whose address reaches a call is an untracked GC slot, zeroed
                // in the prolog and again after every inlined copy of this path (once per element in a collection loop).
                var instance = value;
                if (instance == null)
                    value = instance = default(TFormatter).Create();
                reader.DeferBody<T, TFormatter>(instance);
                return false;
            }

            reader.EnsureInPlace(typeof(T), depth);
            return true;
        }

        /// <summary>
        /// Non-sealed class with generated subtype dispatch: writes null (type id 0) or a value of exactly
        /// <typeparamref name="T"/>; false for a subtype, which the caller dispatches.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryWriteOwn<T, TFormatter>(T value, ref Writer writer)
            where T : class
            where TFormatter : struct, INinoBodyFormatter<T>
        {
            if (value == null)
            {
                writer.UnsafeWrite(NinoWire.NullTypeId);
                return true;
            }

            if (value.GetType() != typeof(T))
                return false;
            writer.UnsafeWrite(default(TFormatter).TypeId);
            WriteBody<T, TFormatter>(value, ref writer);
            return true;
        }

        /// <summary><see cref="TryWriteOwn{T,TFormatter}"/> of a class whose body is one raw block.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryWriteOwnRaw<T, TFormatter>(T value, ref Writer writer)
            where T : class
            where TFormatter : struct, INinoRawBodyFormatter<T>
        {
            if (value == null)
            {
                writer.UnsafeWrite(NinoWire.NullTypeId);
                return true;
            }

            if (value.GetType() != typeof(T))
                return false;
            WriteOwnRaw<T, TFormatter>(value, ref writer);
            return true;
        }

        /// <summary>
        /// Non-sealed class with generated subtype dispatch: reads the body if <paramref name="id"/> is
        /// <typeparamref name="T"/>'s own; false otherwise, for the caller to dispatch.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryReadOwn<T, TFormatter>(int id, ref Reader reader, ref T value)
            where T : class
            where TFormatter : struct, INinoBodyFormatter<T>
        {
            if (id != default(TFormatter).TypeId)
                return false;
            // ReadBody takes null or exactly T: an instance of a subtype is recycled here.
            if (value != null)
                NinoRecycler.ReuseExact(ref value, typeof(T));
            ReadBody<T, TFormatter>(ref reader, ref value);
            return true;
        }

        /// <summary>Non-sealed class: <c>int32</c> type id (0 = null), then the body.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Serialize<T, TFormatter>(T value, ref Writer writer)
            where T : class
            where TFormatter : struct, INinoBodyFormatter<T>
        {
            if (!TryWriteOwn<T, TFormatter>(value, ref writer))
                NinoSubtypes<T>.Serialize(value, ref writer);
        }

        /// <summary><see cref="Serialize{T,TFormatter}"/> of a class whose body is one raw block.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void SerializeRaw<T, TFormatter>(T value, ref Writer writer)
            where T : class
            where TFormatter : struct, INinoRawBodyFormatter<T>
        {
            if (!TryWriteOwnRaw<T, TFormatter>(value, ref writer))
                NinoSubtypes<T>.Serialize(value, ref writer);
        }

        /// <summary>Non-sealed class: reads what <see cref="Serialize{T,TFormatter}"/> wrote.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Deserialize<T, TFormatter>(ref Reader reader, ref T value)
            where T : class
            where TFormatter : struct, INinoBodyFormatter<T>
        {
            int id = reader.UnsafeRead<int>();
            if (!TryReadOwn<T, TFormatter>(id, ref reader, ref value))
                NinoSubtypes<T>.Deserialize(id, ref reader, ref value);
        }

        /// <summary>
        /// Non-sealed class marked <c>trackReferences</c>, after its reference header said a new object follows:
        /// <c>int32</c> type id, then the body. Subtypes skip the reference header they write through a declared type
        /// that is not tracked.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void SerializeReferenced<T, TFormatter>(T value, ref Writer writer)
            where T : class
            where TFormatter : struct, INinoBodyFormatter<T>
        {
            if (value.GetType() != typeof(T))
            {
                NinoSubtypes<T>.SerializeReferenced(value, ref writer);
                return;
            }

            writer.UnsafeWrite(default(TFormatter).TypeId);
            WriteBody<T, TFormatter>(value, ref writer);
        }

        /// <summary>Reads what <see cref="SerializeReferenced{T,TFormatter}"/> wrote.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void DeserializeReferenced<T, TFormatter>(ref Reader reader, ref T value)
            where T : class
            where TFormatter : struct, INinoBodyFormatter<T>
        {
            int id = reader.UnsafeRead<int>();
            if (!TryReadOwn<T, TFormatter>(id, ref reader, ref value))
                NinoSubtypes<T>.DeserializeReferenced(id, ref reader, ref value);
        }

        /// <summary>Sealed class: a presence byte, then the body.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void SerializeSealed<T, TFormatter>(T value, ref Writer writer)
            where T : class
            where TFormatter : struct, INinoBodyFormatter<T>
        {
            if (!writer.WritePresence(value))
                return;
            WriteBody<T, TFormatter>(value, ref writer);
        }

        /// <summary>
        /// <see cref="SerializeSealed{T,TFormatter}"/>, the presence byte in the first reservation of the body: a write
        /// of its own took 3.5 instructions of a value in an array of events, and on x64 its call for room kept the
        /// loop's element on the stack.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void SerializeHeaded<T, TFormatter>(T value, ref Writer writer)
            where T : class
            where TFormatter : struct, INinoHeadedBody<T>
        {
            if (value == null)
            {
                writer.UnsafeWrite(NinoWire.Null);
                return;
            }

            int depth = writer.Depth;
            if (!TryOpen<T, TFormatter>(value, ref writer, depth, header: 1))
                return;
            default(TFormatter).WriteHeaded(value, 1, ref writer);
            Close<T, TFormatter>(ref writer, depth);
        }

        /// <summary>
        /// The <paramref name="header"/> of <see cref="INinoHeadedBody{T}.WriteHeaded"/> at the start of the body's first
        /// reservation; returns where its members start.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ref byte WriteHeader(ref byte start, int header)
        {
            if (header != 0)
                start = NinoWire.NotNull;
            return ref Unsafe.Add(ref start, header);
        }

        /// <summary><see cref="SerializeSealed{T,TFormatter}"/> of a class whose body is one raw block.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void SerializeSealedRaw<T, TFormatter>(T value, ref Writer writer)
            where T : class
            where TFormatter : struct, INinoRawBodyFormatter<T>
        {
            if (value == null)
            {
                writer.UnsafeWrite(NinoWire.Null);
                return;
            }

            if (TryOpen<T, TFormatter>(value, ref writer, writer.Depth, header: 1))
                WriteRawWithFlag<T, TFormatter>(value, ref writer);
        }

        /// <summary>
        /// <see cref="SerializeTop{T,TFormatter}"/> of a class whose body is one raw block: the presence byte and the
        /// body in one reservation.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void SerializeTopRaw<T, TFormatter>(T value, ref Writer writer)
            where T : class
            where TFormatter : struct, INinoRawBodyFormatter<T>
        {
            if (value == null)
            {
                writer.UnsafeWrite(NinoWire.Null);
                return;
            }

            WriteRawWithFlag<T, TFormatter>(value, ref writer);
        }

        /// <summary>
        /// Sealed class whose body checks the depth at most <paramref name="bound"/> levels below its own check (a
        /// generator constant: the longest chain of class bodies through its members' types; recursive and
        /// polymorphic types have none). When the depth leaves room for all of them below
        /// <see cref="NinoDepth.Inline"/>, no body in it is deferred and nothing sees the count: the body is
        /// <typeparamref name="TShallow"/>'s, which counts and checks no depth (nor do its members). Otherwise as
        /// <see cref="SerializeSealed{T,TFormatter}"/>. The same bytes either way.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void SerializeSealed<T, TFormatter, TShallow>(T value, ref Writer writer, int bound)
            where T : class
            where TFormatter : struct, INinoBodyFormatter<T>
            where TShallow : struct, INinoBodyFormatter<T>
        {
            if (!writer.WritePresence(value))
                return;
            if (writer.Depth < NinoDepth.Inline - bound)
            {
                default(TShallow).WriteBody(value, ref writer);
                return;
            }

            WriteBody<T, TFormatter>(value, ref writer);
        }

        /// <summary>Reads what <see cref="SerializeSealed{T,TFormatter,TShallow}"/> wrote, choosing the same way.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void DeserializeSealed<T, TFormatter, TShallow>(ref Reader reader, ref T value, int bound)
            where T : class
            where TFormatter : struct, INinoBodyFormatter<T>
            where TShallow : struct, INinoBodyFormatter<T>
        {
            if (!reader.TryReadPresent(ref value))
                return;

            if (reader.Depth < NinoDepth.Inline - bound)
            {
                default(TShallow).ReadBody(ref reader, ref value);
                return;
            }

            ReadBody<T, TFormatter>(ref reader, ref value);
        }

        /// <summary>
        /// <see cref="SerializeSealed{T,TFormatter}"/> without a depth test, where no body can be deferred: with a
        /// writer that a top-level call just created, for a body that opens no class body (no
        /// <see cref="NinoBodyTraits.Nests"/>: the depth stays 0), and in generated <c>__Shallow</c> formatters. Little
        /// IL: inlined into the caller with the body, it leaves the JIT's inlining budget to the body's own helpers.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void SerializeTop<T, TFormatter>(T value, ref Writer writer)
            where T : class
            where TFormatter : struct, INinoBodyFormatter<T>
        {
            if (!writer.WritePresence(value))
                return;
            default(TFormatter).WriteBody(value, ref writer);
        }

        /// <summary>
        /// <see cref="DeserializeSealed{T,TFormatter}"/> without a depth test (see
        /// <see cref="SerializeTop{T,TFormatter}"/>).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void DeserializeTop<T, TFormatter>(ref Reader reader, ref T value)
            where T : class
            where TFormatter : struct, INinoBodyFormatter<T>
        {
            if (!reader.TryReadPresent(ref value))
                return;

            default(TFormatter).ReadBody(ref reader, ref value);
        }

        /// <summary>Sealed class: reads what <see cref="SerializeSealed{T,TFormatter}"/> wrote.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void DeserializeSealed<T, TFormatter>(ref Reader reader, ref T value)
            where T : class
            where TFormatter : struct, INinoBodyFormatter<T>
        {
            if (!reader.TryReadPresent(ref value))
                return;

            ReadBody<T, TFormatter>(ref reader, ref value);
        }
    }
}
