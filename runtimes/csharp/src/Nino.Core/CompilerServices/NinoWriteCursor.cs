using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Nino.Core.CompilerServices
{
    /// <summary>
    /// The pieces of a generated subtype dispatch's write (#460): the writer's next byte and its free bytes, taken from
    /// the writer once (<see cref="NinoWriteCursor(ref Writer)"/>) and held in a local the JIT keeps in two registers,
    /// and the writes the run loops (<see cref="NinoDispatch"/>) and the generated cases compose from them: a null
    /// (<see cref="Null"/>), a run entry's key (<see cref="Key"/>), a subtype whose body has a fixed size
    /// (<see cref="Raw{TSub,TFormatter}(object, ref NinoWriteCursor, ref Writer)"/>) and any other subtype's body
    /// (<see cref="Body{TSub,TFormatter}(object, ref NinoWriteCursor, ref Writer)"/>). Each piece writes at the cursor
    /// or gives it back to the writer around a write through it, so no grow or hand-off is written in generated code.
    /// The forms that take the cursor's window (<see cref="Peek"/>) return what they wrote for one <see cref="Pass"/>
    /// behind all cases, and the forms that take only the writer are the single-value dispatch's
    /// (<c>__WriteSubtype</c>).
    /// </summary>
    /// <remarks>
    /// Every member is inlined, and the cursor's address never reaches a call that is not: a writer copied into a
    /// loop's local stays in memory once its address reaches a call (the registry's fallback), and every element then
    /// stored the cursor and the free bytes and loaded them back (#305's lead step). The grow is out of line
    /// (<see cref="Writer.UnsafeGrowAt"/>), with the cursor's values, not its address.
    /// </remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public ref struct NinoWriteCursor
    {
        // The next byte, as Writer keeps it per target: a reference field on .NET 8+, an empty span over it on
        // netstandard2.1 (no reference fields before .NET 7).
#if NET8_0_OR_GREATER
        private ref byte _cur;
#else
        private Span<byte> _cur;
#endif
        private int _avail;

        /// <summary>The cursor of <paramref name="writer"/>, which the caller gives back with <see cref="Back"/>
        /// before anything else writes to it.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NinoWriteCursor(scoped ref Writer writer)
        {
#if NET8_0_OR_GREATER
            _cur = ref writer.UnsafeCursor(out _avail);
#else
            _cur = MemoryMarshal.CreateSpan(ref writer.UnsafeCursor(out _avail), 0);
#endif
        }

        private ref byte Cur
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
#if NET8_0_OR_GREATER
            get => ref _cur;
#else
            get => ref MemoryMarshal.GetReference(_cur);
#endif
        }

        /// <summary>The current window for a generated bounded write.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ref byte Peek(out int available)
        {
            available = _avail;
            return ref Cur;
        }

        /// <summary>
        /// Moves past what a call wrote into the window (<see cref="Peek"/>): <paramref name="written"/> bytes, or
        /// negative where it gave the window to <paramref name="writer"/> and wrote through it.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Pass(int written, ref Writer writer)
        {
            if (written < 0)
                Take(ref writer);
            else
                Advance(written);
        }

        /// <summary>Gives the cursor back to <paramref name="writer"/>, the writer it was taken from.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Back(ref Writer writer) => writer.UnsafeSetCursor(ref Cur, _avail);

        /// <summary>Takes the cursor again from <paramref name="writer"/>, after a write through it.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void Take(ref Writer writer)
        {
#if NET8_0_OR_GREATER
            _cur = ref writer.UnsafeCursor(out _avail);
#else
            _cur = MemoryMarshal.CreateSpan(ref writer.UnsafeCursor(out _avail), 0);
#endif
        }

        /// <summary>Room for <paramref name="size"/> bytes at the cursor, the buffer grown out of line where they do
        /// not fit; returns the cursor.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal ref byte Room(int size, ref Writer writer)
        {
            if ((uint)size > (uint)_avail)
            {
                writer.UnsafeGrowAt(ref Cur, _avail, size);
                Take(ref writer);
            }

            return ref Cur;
        }

        /// <summary>Reserves one fixed-width write at the run cursor.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static ref byte Reserve(int size, ref NinoWriteCursor cursor, ref Writer writer)
        {
            ref byte block = ref cursor.Room(size, ref writer);
            cursor.Advance(size);
            return ref block;
        }

        /// <summary>Moves the cursor past <paramref name="size"/> bytes written at it (<see cref="Room"/>).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void Advance(int size)
        {
#if NET8_0_OR_GREATER
            _cur = ref Unsafe.Add(ref _cur, (nuint)(uint)size);
#else
            _cur = MemoryMarshal.CreateSpan(ref Unsafe.Add(ref Cur, (nuint)(uint)size), 0);
#endif
            _avail -= size;
        }

        /// <summary>Writes a null value: the type id 0.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void Null(ref NinoWriteCursor cursor, ref Writer writer)
        {
            NinoUnsafe.Write(ref cursor.Room(sizeof(int), ref writer), 0);
            cursor.Advance(sizeof(int));
        }

        /// <summary>
        /// Writes <paramref name="value"/>, exactly a <typeparamref name="TSub"/> (the caller compared its type) whose
        /// body has a fixed size: its type id and its body at the cursor, after one check of the free bytes.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Raw<TSub, TFormatter>(object value, ref NinoWriteCursor cursor, ref Writer writer)
            where TSub : class
            where TFormatter : struct, INinoRawBodyFormatter<TSub>
        {
            int size = sizeof(int) + default(TFormatter).BodySize;
            ref byte block = ref cursor.Room(size, ref writer);
            NinoUnsafe.Write(ref block, default(TFormatter).TypeId);
            default(TFormatter).WriteRawBody(Unsafe.As<TSub>(value), ref block, sizeof(int));
            cursor.Advance(size);
        }

        /// <summary>
        /// <see cref="Raw{TSub,TFormatter}(object, ref NinoWriteCursor, ref Writer)"/> into the cursor's window
        /// (<see cref="Peek"/>), after <paramref name="id"/>, the formatter's type id; returns what <see cref="Pass"/>
        /// takes.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int Raw<TSub, TFormatter>(object value, int id, ref byte destination, int available,
            ref Writer writer)
            where TSub : class
            where TFormatter : struct, INinoRawBodyFormatter<TSub>
        {
            int size = sizeof(int) + default(TFormatter).BodySize;
            if ((uint)size > (uint)available)
                return Grown<TSub, TFormatter>(value, id, ref destination, available, ref writer);
            NinoUnsafe.Write(ref destination, id);
            default(TFormatter).WriteRawBody(Unsafe.As<TSub>(value), ref destination, sizeof(int));
            return size;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int Grown<TSub, TFormatter>(object value, int id, ref byte destination, int available,
            ref Writer writer)
            where TSub : class
            where TFormatter : struct, INinoBodyFormatter<TSub> =>
            Body<TSub, TFormatter>(value, id, ref destination, available, ref writer);

        /// <summary>
        /// Writes <paramref name="value"/>, exactly a <typeparamref name="TSub"/> (the caller compared its type), with
        /// a body of no fixed size: its type id at the cursor, then its body through
        /// <paramref name="writer"/>, given the cursor back around it.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Body<TSub, TFormatter>(object value, ref NinoWriteCursor cursor, ref Writer writer)
            where TSub : class
            where TFormatter : struct, INinoBodyFormatter<TSub>
        {
            NinoUnsafe.Write(ref cursor.Room(sizeof(int), ref writer), default(TFormatter).TypeId);
            cursor.Advance(sizeof(int));
            cursor.Back(ref writer);
            NinoObject.WriteShallowBody<TSub, TFormatter>(value, ref writer);
            cursor.Take(ref writer);
        }

        /// <summary>
        /// <see cref="Body{TSub,TFormatter}(object, ref NinoWriteCursor, ref Writer)"/> for the window forms, after
        /// <paramref name="id"/>, the formatter's type id: gives the window (<see cref="Peek"/>) to
        /// <paramref name="writer"/> and returns a negative number for <see cref="Pass"/>.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int Body<TSub, TFormatter>(object value, int id, ref byte destination, int available,
            ref Writer writer)
            where TSub : class
            where TFormatter : struct, INinoBodyFormatter<TSub>
        {
            writer.UnsafeSetCursor(ref destination, available);
            writer.UnsafeWrite(id);
            NinoObject.WriteShallowBody<TSub, TFormatter>(value, ref writer);
            return -1;
        }

        /// <summary><see cref="Body{TSub,TFormatter}(object, ref NinoWriteCursor, ref Writer)"/> through
        /// <paramref name="writer"/> alone (the single-value dispatch).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Body<TSub, TFormatter>(object value, ref Writer writer)
            where TSub : class
            where TFormatter : struct, INinoBodyFormatter<TSub> =>
            NinoObject.WriteExactShallow<TSub, TFormatter>(value, ref writer);

        /// <summary>Writes <paramref name="value"/>, of a subtype the single-value dispatch does not know, through the
        /// registry (<see cref="NinoSubtypes{TBase}.Serialize"/>).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Other<TBase>(TBase value, ref Writer writer) where TBase : class =>
            NinoSubtypes<TBase>.Serialize(value, ref writer);

        /// <summary>
        /// Writes the key of the run entry at <paramref name="entry"/>. Word-sized raw keys that fit stay on the cursor.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void Key(ref byte entry, int key, ref NinoWriteCursor cursor, ref Writer writer)
        {
            if (key == NinoRun.NoKey)
                return;

            int size = NinoRun.KeySize(key);
            if (size is sizeof(int) or sizeof(long) && size <= cursor._avail)
            {
                ref byte source = ref NinoRun.KeyAddress(ref entry, key);
                if (size == sizeof(int))
                    Unsafe.WriteUnaligned(ref cursor.Cur, Unsafe.ReadUnaligned<int>(ref source));
                else
                    Unsafe.WriteUnaligned(ref cursor.Cur, Unsafe.ReadUnaligned<long>(ref source));
                cursor.Advance(size);
                return;
            }

            // A buffer grow and the other key shapes share one call so the dispatch keeps fewer values live.
            cursor.Back(ref writer);
            WriteOtherKey(ref entry, key, ref writer);
            cursor.Take(ref writer);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteOtherKey(ref byte entry, int key, ref Writer writer) =>
            NinoRun.WriteKey(ref entry, key, ref writer);
    }
}
