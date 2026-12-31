using System;
using System.Runtime.CompilerServices;
using Nino.Core.CompilerServices;

namespace Nino.Core.Internal
{
    /// <summary>
    /// What the walks of nodes (<see cref="NinoNodes"/>, <see cref="NinoTreeWalk"/>) write at its place in one
    /// reservation: an element, or a key and its value, whose wire bytes are always as many. Asked about only for values
    /// without references: over a class such a struct is shared code, whose calls the JIT does not inline.
    /// </summary>
    internal interface INinoFixedItem
    {
        /// <summary>The wire bytes of one, or 0 where they are not always as many.</summary>
        int Size { get; }

        /// <summary><see cref="NinoGather.Lead{T,TFormatter}"/>: how far past its place <see cref="Write"/> is to put
        /// each of <paramref name="count"/>, for <see cref="Settle"/>.</summary>
        int Lead(int count);

        /// <summary>Writes the one of <paramref name="node"/>, where <paramref name="walk"/> says it lies,
        /// <paramref name="at"/> bytes into a reservation. The walk itself, not two references: an address handed on is
        /// formed by an instruction of its own, one that is loaded from where it is named is part of the load (a pair
        /// of a <c>ConcurrentDictionary</c>: 2 of 20 instructions), and <paramref name="at"/> is part of the store.
        /// </summary>
        void Write<TWalk>(scoped ref TWalk walk, object node, nint keyOffset, ref byte destination, int at = 0)
            where TWalk : struct, INinoNodeWalk;

        /// <summary>The same for the fields at these offsets of <paramref name="node"/> (<see cref="NinoFixedItem.Write"/>).
        /// </summary>
        void Write(object node, nint key, nint value, ref byte destination, int at = 0);

        /// <summary><see cref="NinoGather.Settle{T,TFormatter}"/>, after the last.</summary>
        void Settle(ref byte at, int lead, int count);
    }

    internal static class NinoFixedItem
    {
        /// <summary>Writes the field at <paramref name="offset"/> of <paramref name="node"/>, <paramref name="at"/> bytes
        /// into a reservation. One that a register holds goes by value: a reference to it is formed first, by an
        /// instruction of its own. Eight bytes as one integer: the JIT takes a struct of two fields apart, a load and a
        /// store for each (1,000 <c>int</c> pairs of a <c>SortedDictionary</c>: up to 1.14 of the time on x64).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write<T, TFormatter>(object node, nint offset, ref byte destination, int at = 0)
            where TFormatter : struct, INinoFormatter<T>
        {
            if (Unsafe.SizeOf<T>() == sizeof(long) && NinoGather.InPlace<T, TFormatter>())
                NinoUnsafe.Write(ref destination, at, Unsafe.ReadUnaligned<long>(ref ObjectFields.At<byte>(node, offset)));
            else if (Unsafe.SizeOf<T>() < sizeof(long) && NinoGather.InPlace<T, TFormatter>())
                NinoUnsafe.Write(ref destination, at, ObjectFields.At<T>(node, offset));
            else
                NinoGather.WriteFixedItem<T, TFormatter>(in ObjectFields.At<T>(node, offset), ref destination, at);
        }
    }

    /// <summary>An element of one piece: a value, or a pair that lies whole in its node.</summary>
    internal readonly struct NinoFixedItem<T, TFormatter> : INinoFixedItem where TFormatter : struct, INinoFormatter<T>
    {
        public int Size
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => NinoGather.FixedSize<T, TFormatter>();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Lead(int count) => NinoGather.Lead<T, TFormatter>(count);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Write<TWalk>(scoped ref TWalk walk, object node, nint keyOffset, ref byte destination, int at = 0)
            where TWalk : struct, INinoNodeWalk
        {
            if (Unsafe.SizeOf<T>() == sizeof(long) && NinoGather.InPlace<T, TFormatter>())
                NinoUnsafe.Write(ref destination, at, Unsafe.ReadUnaligned<long>(ref walk.Value(node)));
            else if (Unsafe.SizeOf<T>() < sizeof(long) && NinoGather.InPlace<T, TFormatter>())
                NinoUnsafe.Write(ref destination, at, Unsafe.As<byte, T>(ref walk.Value(node)));
            else
                NinoGather.WriteFixedItem<T, TFormatter>(in Unsafe.As<byte, T>(ref walk.Value(node)), ref destination, at);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Write(object node, nint key, nint value, ref byte destination, int at = 0) =>
            NinoFixedItem.Write<T, TFormatter>(node, value, ref destination, at);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Settle(ref byte at, int lead, int count) => NinoGather.Settle<T, TFormatter>(ref at, lead, count);
    }

    /// <summary>A key and a value that lie apart in their node, written one after the other, as their pair is. Of a fixed
    /// size only where both are raw or blocks (<see cref="NinoBlocks.ItemSize{TItem,TFormatter}"/>), never slots, so that
    /// nothing is left to <see cref="Settle"/>.</summary>
    internal readonly struct NinoFixedPair<TKey, TValue, TKeyFormatter, TValueFormatter> : INinoFixedItem
        where TKeyFormatter : struct, INinoFormatter<TKey>
        where TValueFormatter : struct, INinoFormatter<TValue>
    {
        private static readonly int KeySize = NinoBlocks.ItemSize<TKey, TKeyFormatter>();

        private static readonly int PairSize =
            Math.Max(NinoBlocks.NextOffset(KeySize, NinoBlocks.ItemSize<TValue, TValueFormatter>()), 0);

        public int Size
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => PairSize;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Lead(int count) => 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Write<TWalk>(scoped ref TWalk walk, object node, nint keyOffset, ref byte destination, int at = 0)
            where TWalk : struct, INinoNodeWalk
        {
            // Both loaded before either is stored: Arm64 then takes neighbors in one load and one store.
            if (Unsafe.SizeOf<TKey>() <= sizeof(long) && NinoGather.InPlace<TKey, TKeyFormatter>() &&
                Unsafe.SizeOf<TValue>() <= sizeof(long) && NinoGather.InPlace<TValue, TValueFormatter>())
            {
                var key = Unsafe.As<byte, TKey>(ref walk.Key(node, keyOffset));
                var value = Unsafe.As<byte, TValue>(ref walk.Value(node));
                NinoUnsafe.Write(ref destination, at, key);
                NinoUnsafe.Write(ref destination, at + KeySize, value);
                return;
            }

            NinoGather.WriteFixedItem<TKey, TKeyFormatter>(in Unsafe.As<byte, TKey>(ref walk.Key(node, keyOffset)),
                ref destination, at);
            NinoGather.WriteFixedItem<TValue, TValueFormatter>(in Unsafe.As<byte, TValue>(ref walk.Value(node)),
                ref destination, at + KeySize);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Write(object node, nint key, nint value, ref byte destination, int at = 0)
        {
            NinoFixedItem.Write<TKey, TKeyFormatter>(node, key, ref destination, at);
            NinoFixedItem.Write<TValue, TValueFormatter>(node, value, ref destination, at + KeySize);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Settle(ref byte at, int lead, int count) { }

        /// <summary>Reads one from its <see cref="Size"/> bytes at <paramref name="source"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Read(ref byte source, ref TKey key, ref TValue value)
        {
            NinoBlocks.ReadItem<TKey, TKeyFormatter>(ref key, ref source);
            NinoBlocks.ReadItem<TValue, TValueFormatter>(ref value, ref Unsafe.Add(ref source, KeySize));
        }
    }
}
