using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Nino.Core.Internal;

namespace Nino.Core.CompilerServices
{
    /// <summary>
    /// The items of composites (value tuples, pairs, generated structs) whose values are blocks
    /// (<see cref="INinoFormatter{T}.BlockMap"/>) when their items are: each item's size, write and read, raw or a
    /// block, the block's members reached through a constrained call (no boxing on any runtime, explicit
    /// implementations included), and the offsets a <see cref="NinoBlockMap"/> is built from.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static class NinoBlocks
    {
        /// <summary>
        /// The wire bytes of an item of a composite (a value tuple's, a pair's, a generated struct's member typed by a
        /// type parameter): its layout's for a raw item (<see cref="RawFormatter.Is{T, TFormatter}"/>), its block's for
        /// a block (<see cref="INinoFormatter{T}.BlockMap"/>), else -1 (slots, values that vary in size, values with
        /// references), which leaves the composite with no fixed size. A JIT-time constant; read once into a
        /// <c>static readonly</c> field by the composites.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int ItemSize<TItem, TFormatter>() where TFormatter : struct, INinoFormatter<TItem> =>
            RawFormatter.Is<TItem, TFormatter>()
                ? NinoLayout<TItem>.WireSize
                : NinoBlockCollections.FixedSize<TItem, TFormatter>();

        /// <summary>
        /// Writes an item of a composite (<see cref="ItemSize{TItem, TFormatter}"/> not -1) into its bytes at
        /// <paramref name="destination"/>: a raw one through its layout (converted where this runtime lays it out
        /// otherwise), a block through <see cref="INinoFormatter{T}.WriteFixed"/>.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteItem<TItem, TFormatter>(in TItem value, ref byte destination)
            where TFormatter : struct, INinoFormatter<TItem>
        {
            if (RawFormatter.Is<TItem, TFormatter>())
                NinoLayout<TItem>.Write(ref destination, in value);
            else
                default(TFormatter).WriteFixed(in value, ref destination);
        }

        /// <summary>
        /// Reads an item of a composite (<see cref="ItemSize{TItem, TFormatter}"/> not -1) from its bytes at
        /// <paramref name="source"/>, with the checks a read of it makes otherwise: a raw one through its layout, a
        /// block through <see cref="INinoFormatter{T}.ReadBlock"/>.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ReadItem<TItem, TFormatter>(ref TItem value, ref byte source)
            where TFormatter : struct, INinoFormatter<TItem>
        {
            if (RawFormatter.Is<TItem, TFormatter>())
                value = NinoLayout<TItem>.Read(ref source);
            else
                default(TFormatter).ReadBlock(ref value, ref source);
        }

        /// <summary>The next wire offset in a fixed composite, or -1 when any preceding item is variable.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int NextOffset(int offset, int size) =>
            offset < 0 || size < 0 || size > int.MaxValue - offset ? -1 : offset + size;

        /// <summary>
        /// <see cref="NinoBodyTraits.Dispatches"/> where <typeparamref name="TFormatter"/> (an item's) dispatches its
        /// values' subtypes, else 0: a composite with such an item carries the bit in its own
        /// <see cref="INinoFormatter.BodyTraits"/> (an OR over its items). Read once per formatter type.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int Dispatches<TFormatter>() where TFormatter : struct, INinoFormatter =>
            NinoKind<TFormatter>.Traits & NinoBodyTraits.Dispatches;

        /// <summary>The byte offset of <paramref name="field"/> inside <paramref name="value"/>.</summary>
        public static int Offset<T, TField>(ref T value, ref TField field) =>
            (int)Unsafe.ByteOffset(ref Unsafe.As<T, byte>(ref value), ref Unsafe.As<TField, byte>(ref field));

        /// <summary>
        /// Where an item of <paramref name="size"/> bytes that <paramref name="fill"/> stores into a default value lies
        /// in its memory, or -1: <paramref name="fill"/> stores a marked one (<see cref="Marked{TItem}"/>), whose bytes
        /// tell their place in it. Optimized code leaves an item's padding out of a copy, so without all its bytes it
        /// lies where some of them are, if that is one place only. For values whose fields generated code cannot name
        /// (<c>KeyValuePair</c>'s, an auto-property's).
        /// </summary>
        public static int Find<T>(int size, Func<T> fill) where T : struct
        {
            T value = default; // Cleared: the call may leave its padding as it was.
            value = fill();
            ref byte bytes = ref Unsafe.As<T, byte>(ref value);
            int found = -1, places = 0;
            for (int start = 0; start + size <= Unsafe.SizeOf<T>(); start++)
            {
                int marks = 0;
                for (int i = 0; i < size; i++)
                    if (Unsafe.Add(ref bytes, start + i) == Mark(i))
                        marks++;
                if (marks == size)
                    return start;
                if (marks == 0)
                    continue;
                found = start;
                places++;
            }

            return places == 1 ? found : -1;
        }

        /// <summary>An item without references marked for <see cref="Find{T}"/>.</summary>
        public static TItem Marked<TItem>()
        {
            TItem item = default!;
            for (int i = 0; i < Unsafe.SizeOf<TItem>(); i++)
                Unsafe.Add(ref Unsafe.As<TItem, byte>(ref item), i) = Mark(i);
            return item;
        }

        // The mark of an item's byte i: never 0, as the bytes around the item are.
        private static byte Mark(int i) => (byte)(1 + i % byte.MaxValue);
    }
}
