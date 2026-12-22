using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
#if NET8_0_OR_GREATER
using System.Runtime.Intrinsics;
#endif
using Nino.Core.CompilerServices;
using Nino.Core.Internal;
using System.ComponentModel;

namespace Nino.Core.CompilerServices
{
    /// <summary>A tree's decoded items, or a validated run whose wire layout is its native layout.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public readonly ref struct NinoTreeInput<T>
    {
        private readonly ReadOnlySpan<T> _items;
        private readonly ReadOnlySpan<byte> _wire;

        /// <summary>Creates a run of decoded items.</summary>
        public NinoTreeInput(ReadOnlySpan<T> items)
        {
            _items = items;
            _wire = default;
        }

        private NinoTreeInput(ReadOnlySpan<byte> wire)
        {
            _wire = wire;
            _items = default;
        }

        /// <summary>Whether the formatter can read a native wire run without per-value checks.</summary>
        public static bool ReadsRaw<TFormatter>() where TFormatter : struct, INinoFormatter<T> =>
            NinoKind.Of<T, TFormatter>() == NinoElementKind.Raw && NinoLayout<T>.CopiesAsIs;

        /// <summary>Reads a counted run into a rented array, with null for a null wire length.</summary>
        public static T[] ReadRented<TFormatter>(ref Reader reader, out int count)
            where TFormatter : struct, INinoFormatter<T>
        {
            if (!reader.TryReadLength(NinoElements.MinWireSize<T, TFormatter>(), out count))
                return null;
            return count == 0 ? Array.Empty<T>() : NinoCollections.ReadRented<T, TFormatter>(count, ref reader);
        }

        /// <summary>Returns a nonempty rented run after the tree has copied its elements.</summary>
        public static void ReturnRented(T[] items)
        {
            if (items.Length != 0)
                NinoCollections.ReturnRented(items);
        }

        /// <summary>Creates a run of complete, native-layout items without interpreting the input's alignment.</summary>
        public static NinoTreeInput<T> FromWire<TFormatter>(ReadOnlySpan<byte> wire)
            where TFormatter : struct, INinoFormatter<T>
        {
            if (!ReadsRaw<TFormatter>() || wire.Length % Unsafe.SizeOf<T>() != 0)
                throw new ArgumentException("Expected a native-layout wire run.", nameof(wire));
            return new NinoTreeInput<T>(wire);
        }

        /// <summary>The number of items in the run.</summary>
        public int Count => _wire.IsEmpty ? _items.Length : _wire.Length / Unsafe.SizeOf<T>();

        /// <summary>Returns the validated wire bytes or the decoded span supplied to this view.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ReadOnlySpan<byte> GetStorage(out ReadOnlySpan<T> decoded)
        {
            decoded = _items;
            return _wire;
        }

        /// <summary>Reads one item, including when the wire buffer starts at an odd offset.</summary>
        public T this[int index]
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
                if (!_wire.IsEmpty)
                    return NinoUnsafe.Read<T>(ref MemoryMarshal.GetReference(
                        _wire.Slice(checked(index * Unsafe.SizeOf<T>()), Unsafe.SizeOf<T>())));

                // Slice checks the index: the span's own indexer is missing on Mono's netstandard facade.
                return MemoryMarshal.GetReference(_items.Slice(index, 1));
            }
        }

        /// <summary>Copies the items into aligned storage.</summary>
        public void CopyTo(Span<T> destination)
        {
            destination = destination.Slice(0, Count);
            if (_wire.IsEmpty)
                CopyChunks(_items, destination, NinoGather<T>.Length);
            else
                CopyChunks(_wire, MemoryMarshal.CreateSpan(
                        ref Unsafe.As<T, byte>(ref MemoryMarshal.GetReference(destination)), _wire.Length),
                    NinoGather<T>.Length * Unsafe.SizeOf<T>());
        }

        private static void CopyChunks<TItem>(ReadOnlySpan<TItem> source, Span<TItem> destination, int cap)
        {
            // An overlapping destination needs one move so a chunk cannot overwrite the next source chunk.
            if (source.Length <= cap || source.Overlaps(destination))
            {
                source.CopyTo(destination);
                return;
            }

            while (!source.IsEmpty)
            {
                int count = Math.Min(source.Length, cap);
                source.Slice(0, count).CopyTo(destination);
                source = source.Slice(count);
                destination = destination.Slice(count);
            }
        }

        /// <summary>Returns an aligned copy of the run for a builder that needs an array.</summary>
        public T[] ToArray()
        {
            var items = new T[Count];
            CopyTo(items);
            return items;
        }

        /// <summary>Whether the run is strictly increasing under the collection's comparer.</summary>
        public bool Increasing(IComparer<T> comparer)
        {
            if (ReferenceEquals(comparer, Comparer<T>.Default))
                return Increasing();

            return OrderTail<Ascending>(comparer, 1, Count, useDefault: false);
        }

        /// <summary>Whether the run is strictly increasing under the default comparer.</summary>
        public bool Increasing() => Ordered<Ascending>();

        /// <summary>Whether the run is strictly decreasing under the default comparer.</summary>
        public bool Decreasing() => Ordered<Descending>();

        private readonly struct Ascending { }
        private readonly struct Descending { }

        private bool Ordered<TDirection>() where TDirection : struct
        {
            int count = Count;
            int at = 1;
#if NET8_0_OR_GREATER
            if (Vector128.IsHardwareAccelerated && IntegerOrder.IsInteger &&
                count > 16 / Unsafe.SizeOf<T>() && count <= int.MaxValue / Unsafe.SizeOf<T>())
            {
                var bytes = _wire.IsEmpty
                    ? MemoryMarshal.CreateReadOnlySpan(ref Unsafe.As<T, byte>(ref MemoryMarshal.GetReference(_items)),
                        count * Unsafe.SizeOf<T>())
                    : _wire;
                at = IntegerOrder.Code switch
                {
                    TypeCode.SByte => CheckVectors<sbyte, TDirection>(bytes),
                    TypeCode.Byte => CheckVectors<byte, TDirection>(bytes),
                    TypeCode.Int16 => CheckVectors<short, TDirection>(bytes),
                    TypeCode.UInt16 or TypeCode.Char => CheckVectors<ushort, TDirection>(bytes),
                    TypeCode.Int32 => CheckVectors<int, TDirection>(bytes),
                    TypeCode.UInt32 => CheckVectors<uint, TDirection>(bytes),
                    TypeCode.Int64 => CheckVectors<long, TDirection>(bytes),
                    TypeCode.UInt64 => CheckVectors<ulong, TDirection>(bytes),
                    _ => 1
                };
                if (at == 0)
                    return false;
            }
#endif
            return OrderTail<TDirection>(null, at, count, useDefault: true);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool OrderTail<TDirection>(IComparer<T> comparer, int at, int count, bool useDefault)
            where TDirection : struct
        {
            for (; at < count; at++)
            {
                var left = this[at - 1];
                var right = this[at];
                int order = useDefault ? Comparer<T>.Default.Compare(left, right) : comparer.Compare(left, right);
                if (typeof(TDirection) == typeof(Descending) ? order <= 0 : order >= 0)
                    return false;
            }
            return true;
        }

#if NET8_0_OR_GREATER
        private static class IntegerOrder
        {
            // TypeCode also describes the underlying signedness and width of each enum.
            internal static readonly TypeCode Code = Type.GetTypeCode(typeof(T));
            internal static readonly bool IsInteger = Code == TypeCode.Char || Code >= TypeCode.SByte && Code <= TypeCode.UInt64;
        }

        private static int CheckVectors<TLane, TDirection>(ReadOnlySpan<byte> bytes)
            where TLane : unmanaged where TDirection : struct
        {
            int size = Unsafe.SizeOf<TLane>();
            ref byte first = ref MemoryMarshal.GetReference(bytes);
            int offset = 0;
            for (; offset <= bytes.Length - 16 - size; offset += 16)
            {
                var left = NinoUnsafe.Read<Vector128<TLane>>(ref first, offset);
                var right = NinoUnsafe.Read<Vector128<TLane>>(ref first, offset + size);
                if (!(typeof(TDirection) == typeof(Descending)
                    ? Vector128.GreaterThanAll(left, right)
                    : Vector128.LessThanAll(left, right)))
                    return 0;
            }
            return offset / size + 1;
        }
#endif
    }
}
