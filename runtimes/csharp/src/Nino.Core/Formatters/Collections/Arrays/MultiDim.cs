using System;
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core.CompilerServices;
using Nino.Core.Internal;

namespace Nino.Core
{
    /// <summary>The lengths of a multidimensional array (1 past its rank) and its element count.</summary>
    internal struct ArrayShape
    {
        public int A, B, C, D, Total;
    }

    /// <summary>The lengths of the multidimensional array formatters.</summary>
    internal static class MultiDim
    {
        /// <summary>Writes the length of each dimension of <paramref name="value"/> (not null).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteLengths(Array value, int rank, ref Writer writer)
        {
            ref byte p = ref writer.Reserve(rank * NinoWire.LengthSize);
            WriteLengths(value, rank, ref p);
        }

        /// <summary>Writes a nonempty array. Fixed nullable slots share one reservation with the shape.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write<T, TFormatter>(Array value, int rank, ref T first, ref Writer writer)
            where TFormatter : struct, INinoFormatter<T>
        {
            int count = value.Length;
            if (NinoKind.Of<T, TFormatter>() == NinoElementKind.Slot)
            {
                int header = rank * NinoWire.LengthSize;
                int stride = NinoKind.Stride<T, TFormatter>();
                ref byte destination = ref writer.ReserveLarge((uint)header + (ulong)(uint)count * (uint)stride);
                WriteLengths(value, rank, ref destination);
                NinoElements.WriteBlock<T, TFormatter>(ref Unsafe.Add(ref destination, header), ref first, count);
                return;
            }

            WriteLengths(value, rank, ref writer);
            NinoRuns.Write<T, TFormatter>(ref first, count, ref writer);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WriteLengths(Array value, int rank, ref byte p)
        {
            NinoUnsafe.Write(ref p, 0, value.GetLength(0));
            NinoUnsafe.Write(ref p, NinoWire.LengthSize, value.GetLength(1));
            if (rank > 2)
                NinoUnsafe.Write(ref p, 2 * NinoWire.LengthSize, value.GetLength(2));
            if (rank > 3)
                NinoUnsafe.Write(ref p, 3 * NinoWire.LengthSize, value.GetLength(3));
        }

#if NET8_0_OR_GREATER
        internal static bool TryWriteRawExternal<T, TFormatter>(Array value, int rank, IBufferWriter<byte> buffer)
            where TFormatter : struct, INinoFormatter<T>
        {
            if (!BitConverter.IsLittleEndian || NinoKind.Of<T, TFormatter>() != NinoElementKind.Raw || value == null)
                return false;

            int count = value.Length;
            int header = rank * NinoWire.LengthSize;
            long size = (long)count * Unsafe.SizeOf<T>() + header;
            if (size > int.MaxValue)
                return false;

            int payload = (int)size - header;
            var source = MemoryMarshal.CreateReadOnlySpan(ref MemoryMarshal.GetArrayDataReference(value), payload);
            var destination = buffer.GetSpan((int)size);
            // An external destination can overlap the source. Write the shape after copying the elements.
            NinoLayout<T>.CopyRawExternal(source, destination.Slice(header, payload), count);
            WriteLengths(value, rank, ref MemoryMarshal.GetReference(destination));
            buffer.Advance((int)size);
            return true;
        }
#endif

        /// <summary>
        /// Reads the <paramref name="rank"/> lengths (false when the first is -1, for null) and checks them: rejects
        /// negative lengths, lengths no array can have and more elements than bytes left (every element takes at
        /// least <paramref name="minElementSize"/> bytes, <see cref="NinoElements.MinWireSize{T,TFormatter}"/>). The
        /// first length alone is not checked against the remaining bytes: another dimension may be 0, so a single
        /// length says nothing about the payload.
        /// </summary>
        public static bool TryReadShape(ref Reader reader, int rank, int minElementSize, out ArrayShape shape)
        {
            int a;
            int headerSize = rank * NinoWire.LengthSize;
            ref byte tail = ref reader.Peek();
            if (!NinoLimits.LengthCapped && reader.Remaining >= headerSize &&
                (a = NinoUnsafe.Read<int>(ref tail)) >= 0)
            {
                reader.UnsafeAdvance(headerSize);
                tail = ref Unsafe.Add(ref tail, NinoWire.LengthSize);
            }
            else
            {
                // A null header ends at the first length. Preserve its checks before reading the tail.
                if (!reader.TryReadLength(0, out a))
                {
                    shape = default;
                    return false;
                }
                tail = ref reader.ReadBlock(headerSize - NinoWire.LengthSize);
            }

            int b = NinoUnsafe.Read<int>(ref tail);
            int c = rank > 2 ? NinoUnsafe.Read<int>(ref tail, NinoWire.LengthSize) : 1;
            int d = rank > 3 ? NinoUnsafe.Read<int>(ref tail, 2 * NinoWire.LengthSize) : 1;
            // Any sign bit or bit 30 requires an exact dimension check.
            if (((a | b | c | d) & unchecked((int)0xC0000000)) != 0)
                CheckDimensions(a, b, c, d);
            long total = (long)a * b;
            if (rank > 2)
            {
                // Check each prefix before multiplying to keep the next product in range.
                // CoreCLR also rejects a trailing-zero shape whose leading dimensions exceed this limit.
                if (total > uint.MaxValue)
                    NinoThrow.InvalidLength(int.MaxValue);
                total *= c;
                if (rank > 3)
                {
                    if (total > uint.MaxValue)
                        NinoThrow.InvalidLength(int.MaxValue);
                    total *= d;
                }
            }

            // Once the final product fits in a uint, multiplying by the minimum wire size fits in a long.
            if (total > uint.MaxValue || total * minElementSize > reader.Remaining ||
                NinoLimits.LengthCapped && total > NinoLimits.MaxCollectionLength)
                NinoThrow.InvalidLength((int)Math.Min(total, int.MaxValue));
            shape.A = a;
            shape.B = b;
            shape.C = c;
            shape.D = d;
            shape.Total = (int)total;
            return true;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void CheckDimensions(int a, int b, int c, int d)
        {
            if (b < 0 || c < 0 || d < 0)
                NinoThrow.InvalidLength(Math.Min(b, Math.Min(c, d)));
            // Large dimensions may still fit the runtime limit.
            int longest = Math.Max(Math.Max(a, b), Math.Max(c, d));
            if (longest > NinoUnsafe.MaxArrayLength)
                NinoThrow.InvalidLength(longest);
        }

        /// <summary>The first element of an array that is not empty, whatever its lower bounds: the others follow it in
        /// row-major order.</summary>
#if NET8_0_OR_GREATER
        /// <remarks>The runtime's check that an array of references holds <typeparamref name="T"/> itself is not made:
        /// see <see cref="Reusable{TArray,T}"/>.</remarks>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ref T First<T>(Array array) =>
            ref Unsafe.As<byte, T>(ref MemoryMarshal.GetArrayDataReference(array));
#else
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ref T First<T>(T[,] array) => ref array[array.GetLowerBound(0), array.GetLowerBound(1)];

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ref T First<T>(T[,,] array) =>
            ref array[array.GetLowerBound(0), array.GetLowerBound(1), array.GetLowerBound(2)];

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ref T First<T>(T[,,,] array) =>
            ref array[array.GetLowerBound(0), array.GetLowerBound(1), array.GetLowerBound(2), array.GetLowerBound(3)];
#endif

        /// <summary>
        /// The first half of a heavy read (elements far larger in memory than on the wire): where the data could not
        /// fill <paramref name="total"/> elements, they are read into a flat array grown as they are read, before the
        /// ranked array is created, so short data never allocates it whole. Null where the data can fill them: the
        /// caller creates the array and <see cref="ReadNew{T,TFormatter}"/> reads them in place.
        /// </summary>
        public static T[] ReadStaged<T, TFormatter>(int total, ref Reader reader)
            where TFormatter : struct, INinoFormatter<T>
        {
            T[] items = null;
            if (!NinoElements.Fits(total, Unsafe.SizeOf<T>(), reader.Remaining))
                NinoElements.ReadGrowing<T, TFormatter>(ref items, total, ref reader);
            return items;
        }

        /// <summary>
        /// The second half: the elements of the new array at <paramref name="first"/>, copied from
        /// <paramref name="staged"/>, or read in place where <see cref="ReadStaged{T,TFormatter}"/> staged none.
        /// </summary>
        public static void ReadNew<T, TFormatter>(T[] staged, ref T first, int total, ref Reader reader)
            where TFormatter : struct, INinoFormatter<T>
        {
            if (staged == null)
            {
                NinoRuns.Read<T, TFormatter>(ref first, total, ref reader, prechecked: true);
                return;
            }

            if (RuntimeHelpers.IsReferenceOrContainsReferences<T>())
            {
                staged.AsSpan().CopyTo(MemoryMarshal.CreateSpan(ref first, staged.Length));
                return;
            }

            for (int i = 0; i < staged.Length; i++)
                Unsafe.Add(ref first, i) = staged[i];
        }

        /// <summary>Whether a value of <paramref name="shape"/> is read into <paramref name="array"/>: it has these
        /// lengths, and is no array of a subtype, which the compiler takes for one of <typeparamref name="T"/> but which
        /// cannot hold every value of it.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool Reusable<TArray, T>(TArray array, int rank, in ArrayShape shape) where TArray : class
        {
            if (array == null || !typeof(T).IsValueType && array.GetType() != typeof(TArray))
                return false;
            var lengths = Unsafe.As<Array>(array);
            return lengths.GetLength(0) == shape.A && lengths.GetLength(1) == shape.B &&
                   (rank < 3 || lengths.GetLength(2) == shape.C) && (rank < 4 || lengths.GetLength(3) == shape.D);
        }
    }
}
