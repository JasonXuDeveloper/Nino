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
            if (writer.Depth >= NinoDepth.Inline)
            {
                writer.UnsafeWrite(default(TFormatter).TypeId);
                WriteDeep<T, TFormatter>(value, ref writer);
                return;
            }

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
        /// Generated subtype dispatch: a slot of a derived type seen as a slot of its base, whose dispatch reads it
        /// (followed by <see cref="EnsureSubtype{T}"/>).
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
        /// Generated subtype dispatch: after a base's dispatch read a slot declared as <typeparamref name="T"/>,
        /// rejects data that named a type of the base that is not a <typeparamref name="T"/>.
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
            if ((default(TFormatter).BodyTraits & NinoBodyTraits.Nests) == 0)
            {
                // Nothing nests in this body: the depth it would count is seen by no other body, and the stack that
                // had room for what holds it has room for it.
                if (depth < NinoDepth.Inline)
                {
                    default(TFormatter).WriteBody(value, ref writer);
                    return;
                }
            }
            else if (!writer.IsDeep(depth))
            {
                writer.Depth = depth + 1;
                default(TFormatter).WriteBody(value, ref writer);
                writer.ExitBody(depth);
                return;
            }

            WriteDeep<T, TFormatter>(value, ref writer);
        }

        /// <summary>A body nested too deep: deferred, or (if it cannot be) written in place.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WriteDeep<T, TFormatter>(T value, ref Writer writer)
            where T : class
            where TFormatter : struct, INinoBodyFormatter<T>
        {
            if ((default(TFormatter).BodyTraits & NinoBodyTraits.Deferrable) != 0)
            {
                writer.DeferBody<T, TFormatter>(value);
                return;
            }

            // Through a copy: passing the writer's address to a call that is not inlined would keep the JIT from
            // holding its fields in registers. Only for types that cannot be deferred: the copy is zeroed in the
            // caller's prolog.
            var deep = writer;
            WriteTooDeep<T, TFormatter>(value, ref deep);
            writer = deep;
        }

        /// <summary>A body that cannot be deferred, written in place up to <see cref="NinoSettings.MaxDepth"/>.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteTooDeep<T, TFormatter>(T value, ref Writer writer)
            where T : class
            where TFormatter : struct, INinoBodyFormatter<T>
        {
            int depth = writer.Depth;
            // Struct bodies that can hold themselves count too (Writer.EnterStruct), as the reader counts them: a graph
            // the reader would reject is not written.
            if (depth + writer.OpenStructs >= NinoLimits.MaxDepth || !NinoDepth.StackLeft())
                NinoThrow.WriteTooDeep(typeof(T));
            writer.Depth = depth + 1;
            default(TFormatter).WriteBody(value, ref writer);
            writer.ExitBody(depth);
        }

        /// <summary>
        /// Reads the body of a class (into <paramref name="value"/>, null or exactly <typeparamref name="T"/>), or,
        /// as deep as <see cref="WriteBody{T,TFormatter}"/> deferred it, creates the instance and reads the body
        /// later. Fails where the stack has no room for it before that.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ReadBody<T, TFormatter>(ref Reader reader, ref T value)
            where T : class
            where TFormatter : struct, INinoBodyFormatter<T>
        {
            int depth = reader.Depth;
            if ((default(TFormatter).BodyTraits & NinoBodyTraits.Nests) == 0)
            {
                // As in WriteBody: nothing nests in this body.
                if (depth < NinoDepth.Inline)
                {
                    default(TFormatter).ReadBody(ref reader, ref value);
                    return;
                }
            }
            else if (!reader.IsDeep(depth))
            {
                reader.Depth = depth + 1;
                default(TFormatter).ReadBody(ref reader, ref value);
                reader.ExitBody(depth);
                return;
            }

            if ((default(TFormatter).BodyTraits & NinoBodyTraits.Deferrable) != 0)
            {
                // The instance is created here and passed by value: a local whose address reaches a call is an
                // untracked GC slot, zeroed in the prolog and again after every inlined copy of this path (once per
                // element in a collection loop).
                var instance = value;
                if (instance == null)
                    value = instance = default(TFormatter).Create();
                reader.DeferBody<T, TFormatter>(instance);
            }
            else
                ReadTooDeep<T, TFormatter>(ref reader, ref value);
        }

        /// <summary>A body that cannot be deferred, read in place up to <see cref="NinoSettings.MaxDepth"/>.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ReadTooDeep<T, TFormatter>(ref Reader reader, ref T value)
            where T : class
            where TFormatter : struct, INinoBodyFormatter<T>
        {
            int depth = reader.Depth;
            // Struct bodies that can hold themselves count too (Reader.EnterStruct), and the stack is checked: this
            // many bodies of a large type take more than a small stack has.
            if (depth + reader.OpenStructs >= NinoLimits.MaxDepth || !NinoDepth.StackLeft())
                NinoThrow.TooDeep(typeof(T));
            // Keep the copies in this outlined path. A rejected deep read does not publish either copy.
            Reader deep = reader;
            var instance = value;
            deep.Depth = depth + 1;
            default(TFormatter).ReadBody(ref deep, ref instance);
            deep.ExitBody(depth);
            reader = deep;
            value = instance;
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

            if (writer.Depth >= NinoDepth.Inline)
            {
                writer.UnsafeWrite(NinoWire.NotNull);
                WriteDeep<T, TFormatter>(value, ref writer);
                return;
            }

            WriteRawWithFlag<T, TFormatter>(value, ref writer);
        }

        /// <summary>
        /// <see cref="SerializeTop{T,TFormatter}"/> of a class whose body is one raw block (generated <c>__Top</c> and
        /// <c>__Shallow</c> formatters): the presence byte and the body in one reservation.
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
        /// Generated <c>__Top</c> formatters: <see cref="SerializeSealed{T,TFormatter}"/> with a writer that the
        /// top-level call just created (no body open, so none is deferred), for a body that opens no class body
        /// (no <see cref="NinoBodyTraits.Nests"/>): the depth stays 0. Little IL: inlined into the caller
        /// with the body, it leaves the JIT's inlining budget to the body's own helpers.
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
        /// Generated <c>__Top</c> formatters: <see cref="DeserializeSealed{T,TFormatter}"/> with a reader that the
        /// top-level call just created (see <see cref="SerializeTop{T,TFormatter}"/>).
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
