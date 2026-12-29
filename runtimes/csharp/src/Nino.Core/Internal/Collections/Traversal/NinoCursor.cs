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
        /// Whether <typeparamref name="TFormatter"/>'s values are moved by the string run kernels: strings, or a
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
        /// an item (<see cref="INinoItem.ReadAt"/>: <see cref="NinoValueItem{T,TFormatter}"/>,
        /// <see cref="NinoSlotItem{T,TFormatter,TSize}"/>, <see cref="NinoUtf8Item"/>, <see cref="NinoUtf16Item"/>), with its checks: too few bytes and values no write
        /// makes are invalid data; an unchanged string is kept. Returns the bytes read. An item of a pair merged into an
        /// existing dictionary (NinoDictionary.Refill), read apart.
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
                return default(TFormatter).ReadAt(ref source, available, ref item, fresh: false);
            return default(NinoScalarCursor<T, TFormatter>).ReadAt(ref source, available, ref item, fresh: false);
        }

        /// <summary>
        /// The most bytes <paramref name="value"/> takes at a cursor: an item held as a value (an object's, read through
        /// its property) rather than in a slot. A constant but for strings and what holds them.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static long MaxSize<T, TFormatter>(T value) where TFormatter : struct, INinoFormatter<T>
        {
            // The formatter's type, which the JIT folds as it imports the call, before it inlines the other branches;
            // a cast, not a view of the parameter's slot, which would keep the string on the stack.
            if (typeof(TFormatter) == typeof(StringFormatter))
                return NinoStrings.MaxSize(Unsafe.As<string>((object)value));
            if (FormatterItem<TFormatter>())
                return default(TFormatter).MaxSize(ref Unsafe.As<T, byte>(ref value));
            return default(NinoScalarCursor<T, TFormatter>).RequiredWriteSpace;
        }

        /// <summary>
        /// Writes <paramref name="value"/>, no string (its caller writes one with
        /// <see cref="NinoStrings.WriteNonNull"/>, a call less deep), at <paramref name="destination"/>, as
        /// <see cref="ReadAt{T,TFormatter}"/> reads one: <paramref name="available"/> bytes, at least
        /// <see cref="MaxSize{T,TFormatter}"/>. Returns the bytes written.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int WriteAt<T, TFormatter>(ref byte destination, int available, T value)
            where TFormatter : struct, INinoFormatter<T>
        {
            // What NinoScalarCursor writes for a raw value, with two calls less to inline.
            if (!RuntimeHelpers.IsReferenceOrContainsReferences<T>() && typeof(T) != typeof(bool) &&
                NinoKind<T, TFormatter>.Kind == NinoElementKind.Raw)
            {
                NinoUnsafe.WriteValue(ref destination, 0, value);
                return Unsafe.SizeOf<T>();
            }

            ref byte item = ref Unsafe.As<T, byte>(ref value);
            if (FormatterItem<TFormatter>())
                return default(TFormatter).WriteAt(ref destination, available, ref item);
            return default(NinoScalarCursor<T, TFormatter>).WriteAt(ref destination, available, ref item);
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
            if (typeof(TFormatter) == typeof(StringFormatter))
            {
                default(NinoUtf16Item).WriteCursor(ref item, ref cursor, ref writer);
            }
            else if (typeof(TFormatter) == typeof(Utf8StringFormatter))
            {
                // Taken once: it is measured and then encoded, and a concurrent dictionary may replace it in between.
                string text = Unsafe.As<byte, string>(ref item);
                int size = Writer.Utf8MaxSize(text);
                cursor.Advance(Writer.WriteUtf8At(ref cursor.Room(size, ref writer), size, text));
            }
            else
            {
                int size = default(NinoScalarCursor<T, TFormatter>).RequiredWriteSpace;
                cursor.Advance(default(NinoScalarCursor<T, TFormatter>).WriteAt(ref cursor.Room(size, ref writer), size,
                    ref item));
            }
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
        /// Whether a value is an item the string run kernels move beside a string without a string of its own: a value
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
        public bool Leaves
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => false;
        }

        public int RequiredWriteSpace
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => NinoKind.Of<T, TFormatter>() == NinoElementKind.Block
                ? default(NinoValueItem<T, TFormatter>).RequiredWriteSpace
                : Unsafe.SizeOf<T>();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public long MaxSize(ref byte item) => RequiredWriteSpace;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int WriteAt(ref byte destination, int available, ref byte item)
        {
            switch (NinoKind.Of<T, TFormatter>())
            {
                case NinoElementKind.Block:
                    return default(NinoValueItem<T, TFormatter>).WriteAt(ref destination, available, ref item);
                case NinoElementKind.Slot:
                    return default(NinoSlotItem<T, TFormatter, NinoMemorySize<T>>).WriteAt(ref destination, available, ref item);
                default:
                    return typeof(T) == typeof(bool)
                        ? default(NinoBoolItem).WriteAt(ref destination, available, ref item)
                        : default(NinoStructItem<T>).WriteAt(ref destination, available, ref item);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int ReadAt(ref byte source, int available, ref byte item, bool fresh)
        {
            switch (NinoKind.Of<T, TFormatter>())
            {
                case NinoElementKind.Block:
                    return default(NinoValueItem<T, TFormatter>).ReadAt(ref source, available, ref item, fresh);
                case NinoElementKind.Slot:
                    return default(NinoSlotItem<T, TFormatter, NinoMemorySize<T>>).ReadAt(ref source, available, ref item, fresh);
                default:
                    return typeof(T) == typeof(bool)
                        ? default(NinoBoolItem).ReadAt(ref source, available, ref item, fresh)
                        : default(NinoStructItem<T>).ReadAt(ref source, available, ref item, fresh);
            }
        }
    }
}
