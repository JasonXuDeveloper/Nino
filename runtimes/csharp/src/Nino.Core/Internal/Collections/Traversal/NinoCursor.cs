using System.Runtime.CompilerServices;
using Nino.Core.CompilerServices;

namespace Nino.Core.Internal
{
    /// <summary>
    /// Selects the cursor representation of a value (#347). A formatter can supply the item directly. Raw,
    /// fixed-size block and nullable slot formatters use the checked scalar item. A run moves either representation
    /// with a constrained call and keeps the reader or writer in its driver.
    /// </summary>
    internal static class NinoCursor
    {
        /// <summary>
        /// Whether <typeparamref name="TFormatter"/>'s values are moved by the item loops: strings, or a
        /// composite whose items are (<see cref="INinoFormatter.HasCursorRun"/>, <see cref="NinoKind{TFormatter}.Cursor"/>:
        /// a pair, <see cref="KeyValuePairFormatter{TKey,TValue,TKeyFormatter,TValueFormatter}"/>). A JIT-time
        /// constant everywhere. The member is internal, so of the formatters of classes only Nino.Core's two string
        /// formatters have it, and those are told by their types:
        /// in code shared over a class, a field of <see cref="NinoKind{TFormatter}"/> is read at run time, even of a
        /// formatter that is not shared, and every collection of strings then compiled the cursor loop, the per-value
        /// loop and its local writer's loop side by side (asm.py: <c>ArrayFormatter</c> of strings 914 to 1,439 bytes,
        /// a generic class's 849 to 1,470). Value types (pairs) read the field only where their kind is per value: a
        /// raw, slot or block collection returns before any read of it, so the field was not initialized when Tier1
        /// compiled the method and stayed a helper call there, with the cursor loop compiled in (asm.py:
        /// <c>HashSet&lt;NinoNullable&lt;int&gt;&gt;</c> 811 to 1,174 bytes). A value without references holds no
        /// string, so it reads nothing: a set's or a dictionary's entries ask this of the entry.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool Own<T, TFormatter>() where TFormatter : struct, INinoFormatter<T> =>
            FormatterItem<TFormatter>() ||
            typeof(T).IsValueType &&
            RuntimeHelpers.IsReferenceOrContainsReferences<T>() &&
            NinoKind.Of<T, TFormatter>() == NinoElementKind.PerValue &&
            (NinoKind<TFormatter>.Cursor || NinoKind<TFormatter>.Flat);

        /// <summary>
        /// Reads into <paramref name="value"/> (a string, or a value read as one) the value at
        /// <paramref name="source"/> (<paramref name="available"/> bytes) through its run item, the one cursor read of
        /// an item (<see cref="INinoReadItem.UnsafeRead"/>: <see cref="NinoValueItem{T,TFormatter}"/>,
        /// <see cref="NinoSlotItem{T,TFormatter,TSize}"/>, <see cref="NinoUtf8Item"/>, <see cref="NinoUtf16Item"/>),
        /// with its checks: too few bytes and values no write makes are invalid data; an unchanged string is kept.
        /// Returns the bytes read. An item of a pair merged into an existing dictionary (NinoDictionary.Refill), read
        /// apart.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int ReadAt<T, TFormatter>(ref byte source, int available, ref T value)
            where TFormatter : struct, INinoFormatter<T>
        {
            // What NinoScalarCursor reads for a raw value, without the address of its bytes: the caller's local stays
            // in a register.
            if (!RuntimeHelpers.IsReferenceOrContainsReferences<T>() && typeof(T) != typeof(bool) &&
                NinoKind<T, TFormatter>.Kind == NinoElementKind.Raw)
            {
                if ((uint)available < (uint)Unsafe.SizeOf<T>())
                    NinoThrow.EndOfData();
                value = NinoUnsafe.ReadChecked<T>(ref source, 0);
                return Unsafe.SizeOf<T>();
            }

            ref byte item = ref Unsafe.As<T, byte>(ref value);
            if (typeof(TFormatter) == typeof(StringFormatter))
                return NinoUtf16Item.ReadAt(ref source, available, ref item, fresh: false, inlineReuse: true);
            if (!typeof(T).IsValueType || FormatterItem<TFormatter>())
                return NinoReadCursor.ReadAt<TFormatter>(ref source, available, ref item, fresh: false);
            return NinoReadCursor.ReadAt<NinoScalarCursor<T, TFormatter>>(ref source, available, ref item,
                fresh: false);
        }

        /// <summary>The room a value's write at a cursor needs (<see cref="INinoWriteItem.WriteSpace"/>, a
        /// constant).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int WriteSpace<T, TFormatter>() where TFormatter : struct, INinoFormatter<T> =>
            FormatterItem<TFormatter>()
                ? default(TFormatter).WriteSpace
                : default(NinoScalarCursor<T, TFormatter>).WriteSpace;

        /// <summary>
        /// Writes <paramref name="value"/>, held as a value (an object's, read through its property) rather than in a
        /// slot, as <see cref="INinoWriteItem.UnsafeWrite"/> writes an item. No UTF-16 string: its caller writes one
        /// with <see cref="NinoUtf16Item.WriteText"/>, a call less deep.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int Write<T, TFormatter>(T value, scoped ref NinoWriteCursor cursor, int at, int space,
            ref Writer writer)
            where TFormatter : struct, INinoFormatter<T>
        {
            // What NinoScalarCursor writes for a raw value, with two calls less to inline.
            if (!RuntimeHelpers.IsReferenceOrContainsReferences<T>() && typeof(T) != typeof(bool) &&
                NinoKind<T, TFormatter>.Kind == NinoElementKind.Raw)
            {
                NinoUnsafe.WriteValue(ref cursor.Peek(out _), at, value);
                return at + Unsafe.SizeOf<T>();
            }

            ref byte item = ref Unsafe.As<T, byte>(ref value);
            return FormatterItem<TFormatter>()
                ? default(TFormatter).UnsafeWrite(ref item, ref cursor, at, space, 0, ref writer)
                : default(NinoScalarCursor<T, TFormatter>).UnsafeWrite(ref item, ref cursor, at, space, 0, ref writer);
        }

        /// <summary>Whether <see cref="Write{T,TFormatter}"/> takes it: a string, or a raw value, a block or a slot. A
        /// JIT-time constant.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool Writes<T, TFormatter>() where TFormatter : struct, INinoFormatter<T> =>
            Item<T, TFormatter>() && (!typeof(T).IsValueType || !RuntimeHelpers.IsReferenceOrContainsReferences<T>());

        /// <summary>Writes the item that lies at <paramref name="item"/> at the cursor of a loop, after one check of the
        /// room for it.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write<T, TFormatter>(ref byte item, scoped ref NinoWriteCursor cursor, ref Writer writer)
            where TFormatter : struct, INinoFormatter<T>
        {
            int space = WriteSpace<T, TFormatter>();
            cursor.Room(space, ref writer);
            cursor.Advance(FormatterItem<TFormatter>()
                ? default(TFormatter).UnsafeWrite(ref item, ref cursor, 0, space, 0, ref writer)
                : default(NinoScalarCursor<T, TFormatter>).UnsafeWrite(ref item, ref cursor, 0, space, 0, ref writer));
        }

        // The known formatter shapes fold even in a loop instantiated over a class. The optional capability
        // is queried once per formatter type outside the loop.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool FormatterItem<TFormatter>() where TFormatter : struct, INinoFormatter =>
            NinoKind<TFormatter>.Strings || NinoKind<TFormatter>.CursorItem;

        /// <summary>As <see cref="FormatterItem{TFormatter}"/>, a JIT-time constant for a class in code shared over it:
        /// of the classes only strings are items.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool FormatterItem<T, TFormatter>() where TFormatter : struct, INinoFormatter<T> =>
            typeof(TFormatter) == typeof(StringFormatter) || typeof(TFormatter) == typeof(Utf8StringFormatter) ||
            typeof(T).IsValueType && NinoKind<TFormatter>.CursorItem;

        /// <summary>
        /// Whether a value is an item the item loops move beside a string without a string of its own: a value
        /// read as one (<see cref="NinoRuns.ScattersItems{T,TFormatter}"/>: <see cref="NinoValueItem{T,TFormatter}"/>)
        /// or a slot's value (a raw <c>T?</c>, <see cref="NinoSlotItem{T,TFormatter,TSize}"/>), so a dictionary of
        /// <c>int?</c> values beside string keys is a run of the kernels too. A JIT-time constant, in code shared over
        /// a class too: of the classes only strings are items (<see cref="Own{T,TFormatter}"/>), told by their
        /// formatters' types.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool Item<T, TFormatter>() where TFormatter : struct, INinoFormatter<T> =>
            typeof(TFormatter) == typeof(StringFormatter) || typeof(TFormatter) == typeof(Utf8StringFormatter) ||
            typeof(T).IsValueType &&
            (NinoKind<TFormatter>.CursorItem || NinoRuns.ScattersItems<T, TFormatter>() ||
             NinoKind.Of<T, TFormatter>() == NinoElementKind.Slot && Unsafe.SizeOf<T>() >= NinoKind.Stride<T, TFormatter>());
    }

    /// <summary>A raw value, block or slot uses its existing checked item implementation.</summary>
    internal readonly struct NinoScalarCursor<T, TFormatter> : INinoItem
        where TFormatter : struct, INinoFormatter<T>
    {
        public int FixedBytes
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => NinoKind.Of<T, TFormatter>() == NinoElementKind.Slot ? 0 : WriteSpace;
        }

        public NinoLeaves Leaves => NinoLeaves.None;

        public int WriteSpace
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => NinoKind.Of<T, TFormatter>() == NinoElementKind.Block
                ? default(NinoValueItem<T, TFormatter>).WriteSpace
                : Unsafe.SizeOf<T>();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int UnsafeWrite(ref byte item, ref NinoWriteCursor cursor, int at, int space, int open,
            ref Writer writer)
        {
            switch (NinoKind.Of<T, TFormatter>())
            {
                case NinoElementKind.Block:
                    return default(NinoValueItem<T, TFormatter>).UnsafeWrite(ref item, ref cursor, at, space, open,
                        ref writer);
                case NinoElementKind.Slot:
                    return default(NinoSlotItem<T, TFormatter, NinoMemorySize<T>>).UnsafeWrite(ref item, ref cursor, at,
                        space, open, ref writer);
                default:
                    return typeof(T) == typeof(bool)
                        ? default(NinoBoolItem).UnsafeWrite(ref item, ref cursor, at, space, open, ref writer)
                        : default(NinoStructItem<T>).UnsafeWrite(ref item, ref cursor, at, space, open, ref writer);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool UnsafeRead(ref NinoReadCursor cursor, ref byte item, bool fresh)
        {
            switch (NinoKind.Of<T, TFormatter>())
            {
                case NinoElementKind.Block:
                    return default(NinoValueItem<T, TFormatter>).UnsafeRead(ref cursor, ref item, fresh);
                case NinoElementKind.Slot:
                    return default(NinoSlotItem<T, TFormatter, NinoMemorySize<T>>).UnsafeRead(ref cursor, ref item,
                        fresh);
                default:
                    return typeof(T) == typeof(bool)
                        ? default(NinoBoolItem).UnsafeRead(ref cursor, ref item, fresh)
                        : default(NinoStructItem<T>).UnsafeRead(ref cursor, ref item, fresh);
            }
        }
    }
}
