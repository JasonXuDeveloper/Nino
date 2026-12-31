using System;
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core.CompilerServices;
using Nino.Core.Internal;

namespace Nino.Core
{
    /// <summary>The first four lengths of an array (1 past its rank) and how many elements it has.</summary>
    internal struct ArrayShape
    {
        public int A, B, C, D, Total;
    }

    /// <summary>
    /// The one codec of arrays of every rank from 2 on: the lengths, which array a read fills, the way into a foreign
    /// buffer. Their elements lie in a row and go through the loops of a <c>T[]</c> (<see cref="NinoRuns"/>). A formatter
    /// is a shell around it, one for each of the ranks 2 to 4 and one for the rest: the type of the array is a class, over
    /// which code is shared, so one formatter for all would look up the rank and make every array by reflection.
    /// </summary>
    internal static class MultiDim
    {
        /// <summary>A rank as a type, so that it is a JIT-time constant where the type of the array is known; passed along,
        /// so that one that is not is looked up once.</summary>
        internal interface IRank
        {
            int Rank { get; }

            /// <summary>A new <typeparamref name="TArray"/> of <paramref name="shape"/>; <paramref name="lengths"/> are its
            /// lengths in the data, for a rank past four.</summary>
            Array New<TArray, T>(ArrayShape shape, ref byte lengths);

            /// <summary><see cref="MultiDim.HasLengths"/> of an array of this rank. The array is named as one of bytes
            /// whatever it holds: the lengths lie where its rank says, and the element type would be looked up in shared
            /// code.</summary>
            bool HasLengths(object array, ArrayShape shape, ref byte lengths);
        }

        internal readonly struct Rank2 : IRank
        {
            public int Rank => 2;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public Array New<TArray, T>(ArrayShape shape, ref byte lengths) => new T[shape.A, shape.B];

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public bool HasLengths(object array, ArrayShape shape, ref byte lengths) =>
                MultiDim.HasLengths(2, Unsafe.As<byte[,]>(array), shape, ref lengths);
        }

        internal readonly struct Rank3 : IRank
        {
            public int Rank => 3;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public Array New<TArray, T>(ArrayShape shape, ref byte lengths) => new T[shape.A, shape.B, shape.C];

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public bool HasLengths(object array, ArrayShape shape, ref byte lengths) =>
                MultiDim.HasLengths(3, Unsafe.As<byte[,,]>(array), shape, ref lengths);
        }

        internal readonly struct Rank4 : IRank
        {
            public int Rank => 4;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public Array New<TArray, T>(ArrayShape shape, ref byte lengths) => new T[shape.A, shape.B, shape.C, shape.D];

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public bool HasLengths(object array, ArrayShape shape, ref byte lengths) =>
                MultiDim.HasLengths(4, Unsafe.As<byte[,,,]>(array), shape, ref lengths);
        }

        /// <summary>The length of dimension <paramref name="i"/> in the data.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int Length(ref byte lengths, int i) => NinoUnsafe.Read<int>(ref lengths, i * NinoWire.LengthSize);

        /// <summary>The first element of an array that is not empty, whatever its lower bounds: the others follow it in
        /// row-major order.</summary>
#if NET8_0_OR_GREATER
        /// <remarks>The runtime's check that an array of references holds <typeparamref name="T"/> itself is not made:
        /// see <c>Read</c>.</remarks>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ref T First<T>(Array array) =>
            ref Unsafe.As<byte, T>(ref MemoryMarshal.GetArrayDataReference(array));
#else
        /// <remarks>Of rank 2 to 4: where the elements begin differs by runtime, and only an index tells.</remarks>
        public static ref T First<T>(Array array)
        {
            if (array is T[,] two)
                return ref two[two.GetLowerBound(0), two.GetLowerBound(1)];
            if (array is T[,,] three)
                return ref three[three.GetLowerBound(0), three.GetLowerBound(1), three.GetLowerBound(2)];
            var four = (T[,,,])array;
            return ref four[four.GetLowerBound(0), four.GetLowerBound(1), four.GetLowerBound(2), four.GetLowerBound(3)];
        }
#endif

#if !NET8_0_OR_GREATER
        // Ranks past four have no reference to their first element here.
        private static bool HasFirst(int rank) => rank <= 4;
#endif

        /// <summary>Writes an array that is not null. Slots share one reservation with the lengths.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write<T, TFormatter>(int rank, Array value, ref Writer writer)
            where TFormatter : struct, INinoFormatter<T>
        {
            // One reservation and one write of the lengths in the text: everything here is inlined into the caller of the
            // serializer, and a second copy took what the budget had left for keeping the writer in registers.
            int count = value.Length, header = rank * NinoWire.LengthSize;
#if !NET8_0_OR_GREATER
            if (!HasFirst(rank))
            {
                WriteLengths(rank, value, ref writer.Reserve(header));
                if (count != 0)
                    HigherRankElements<T, TFormatter>.Write(value, ref writer);
                return;
            }
#endif
            bool slots = NinoKind.Of<T, TFormatter>() == NinoElementKind.Slot;
            ref byte destination = ref slots
                ? ref writer.ReserveLarge((uint)header + (ulong)(uint)count * (uint)NinoKind.Stride<T, TFormatter>())
                : ref writer.Reserve(header);
            WriteLengths(rank, value, ref destination);
            if (count == 0)
                return;
            if (slots)
                NinoElements.WriteBlock<T, TFormatter>(ref Unsafe.Add(ref destination, header), ref First<T>(value), count);
            else
                NinoRuns.Write<T, TFormatter>(ref First<T>(value), count, ref writer);
        }

        // The lengths up to four one by one, here and in the reads: the JIT does not unroll a loop over them.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WriteLengths(int rank, Array value, ref byte destination)
        {
            NinoUnsafe.Write(ref destination, 0, value.GetLength(0));
            NinoUnsafe.Write(ref destination, NinoWire.LengthSize, value.GetLength(1));
            if (rank > 2)
                NinoUnsafe.Write(ref destination, 2 * NinoWire.LengthSize, value.GetLength(2));
            if (rank > 3)
                NinoUnsafe.Write(ref destination, 3 * NinoWire.LengthSize, value.GetLength(3));
            for (int i = 4; i < rank; i++)
                NinoUnsafe.Write(ref destination, i * NinoWire.LengthSize, value.GetLength(i));
        }

        /// <summary>Writes an array straight into a foreign buffer writer (<see cref="NinoExternal"/>).</summary>
        // Forced inline, with the callers that name their rank, for the reason at NinoFormatterBase.WriteExternal: on
        // .NET 8 the budget ended before the lengths of an int[2, 2], and each took two calls.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryWriteExternal<T, TFormatter>(int rank, Array value, IBufferWriter<byte> buffer)
            where TFormatter : struct, INinoFormatter<T>
        {
            if (NinoKind.Stride<T, TFormatter>() <= 0 || value == null)
                return false;
            int count = value.Length;
            if (!NinoExternal.TryWriteElements<T, TFormatter>(
                    ref count == 0 ? ref Unsafe.NullRef<T>() : ref First<T>(value), count, rank * NinoWire.LengthSize,
                    buffer, out var destination))
                return false;
            WriteLengths(rank, value, ref MemoryMarshal.GetReference(destination));
            buffer.Advance(destination.Length);
            return true;
        }

        /// <summary>
        /// Reads an array into <paramref name="value"/>: the one it holds where that has the lengths of the data and is of
        /// this type, else a new one, which takes its place first, so that the elements read may be the recycled ones of
        /// the old. Elements far larger in memory than on the wire take its place last, once all are read, and where the
        /// data could not fill them are read into a flat array first, grown as they are read, so that short data neither
        /// allocates the array whole nor loses the old one.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Read<TArray, T, TFormatter, TRank>(TRank rank, ref TArray value, ref Reader reader)
            where TArray : class
            where TFormatter : struct, INinoFormatter<T>
            where TRank : struct, IRank
        {
            ref byte lengths = ref reader.Peek();
            if (!TryReadShape(rank.Rank, ref reader, NinoElements.MinWireSize<T, TFormatter>(), out var shape))
            {
                NinoRecycler.Discard(ref value);
                return;
            }

            // Of exactly this type: the compiler takes an array of a subtype for one too, but it cannot hold every element
            // (a value type has none).
            // As an object: of a TArray, shared code made calls of the comparison.
            var current = Unsafe.As<TArray, object>(ref value);
            bool fresh = current == null || !typeof(T).IsValueType && current.GetType() != typeof(TArray) ||
                !rank.HasLengths(current, shape, ref lengths);
            if (fresh)
            {
                if (Unsafe.SizeOf<T>() > NinoElements.Amplification && NinoKind<T, TFormatter>.Heavy)
                {
                    NinoRecycler.Replace(ref value,
                        Unsafe.As<TArray>(ReadHeavy<TArray, T, TFormatter, TRank>(rank, shape, ref lengths, ref reader)));
                    return;
                }

                current = New<TArray, T, TRank>(rank, shape, ref lengths);
                NinoRecycler.Replace(ref value, Unsafe.As<TArray>(current));
            }

            // Once for both: where the second did not fit into the inlining budget, the reader left its registers.
            Fill<T, TFormatter>(rank.Rank, Unsafe.As<Array>(current), shape.Total, fresh, ref reader);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static Array ReadHeavy<TArray, T, TFormatter, TRank>(TRank rank, ArrayShape shape, ref byte lengths,
            ref Reader reader)
            where TFormatter : struct, INinoFormatter<T>
            where TRank : struct, IRank
        {
            T[] staged = null;
            int total = shape.Total;
            if (!NinoElements.Fits(total, Unsafe.SizeOf<T>(), reader.Remaining))
                NinoElements.ReadGrowing<T, TFormatter>(ref staged, total, ref reader);
            var array = New<TArray, T, TRank>(rank, shape, ref lengths);
            if (staged == null)
                Fill<T, TFormatter>(rank.Rank, array, shape.Total, fresh: true, ref reader);
#if !NET8_0_OR_GREATER
            else if (!HasFirst(rank.Rank))
                HigherRankElements<T, TFormatter>.Put(array, staged.AsSpan(0, total));
#endif
            else if (total != 0)
                staged.AsSpan(0, total).CopyTo(MemoryMarshal.CreateSpan(ref First<T>(array), total));
            return array;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Array New<TArray, T, TRank>(TRank rank, ArrayShape shape, ref byte lengths) where TRank : struct, IRank
        {
            var array = rank.New<TArray, T>(shape, ref lengths);
            // Those past four are read from the data again: whoever changes it meanwhile gets no array of other lengths.
            if (rank.Rank > 4 && array.Length != shape.Total)
                NinoThrow.InvalidLength(array.Length);
            return array;
        }

        // The count is the shape's: an Array's Length is read again, and checked against overflow.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Fill<T, TFormatter>(int rank, Array array, int count, bool fresh, ref Reader reader)
            where TFormatter : struct, INinoFormatter<T>
        {
            if (count == 0)
                return;
#if !NET8_0_OR_GREATER
            if (!HasFirst(rank))
            {
                HigherRankElements<T, TFormatter>.Read(array, fresh, ref reader);
                return;
            }
#endif
            NinoRuns.Read<T, TFormatter>(ref First<T>(array), count, ref reader, prechecked: true);
        }

        // Given the array as one of its rank, which tells the JIT where the lengths are: of an Array each is a call.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool HasLengths(int rank, Array array, ArrayShape shape, ref byte lengths)
        {
            if (array.GetLength(0) != shape.A || array.GetLength(1) != shape.B ||
                rank > 2 && array.GetLength(2) != shape.C || rank > 3 && array.GetLength(3) != shape.D)
                return false;
            for (int i = 4; i < rank; i++)
            {
                if (array.GetLength(i) != Length(ref lengths, i))
                    return false;
            }

            return true;
        }

        /// <summary>
        /// Reads the <paramref name="rank"/> lengths (false when the first is -1, for null) and checks them: rejects
        /// negative lengths, lengths no array can have and more elements than bytes left (every element takes at least
        /// <paramref name="minElementSize"/> bytes, <see cref="NinoElements.MinWireSize{T,TFormatter}"/>). The first length
        /// alone is not checked against the remaining bytes: another dimension may be 0, so a single length says nothing
        /// about the payload.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryReadShape(int rank, ref Reader reader, int minElementSize, out ArrayShape shape)
        {
            int header = rank * NinoWire.LengthSize;
            ref byte lengths = ref reader.Peek();
            int a;
            if (!NinoLimits.LengthCapped && reader.Remaining >= header && (a = NinoUnsafe.Read<int>(ref lengths)) >= 0)
            {
                reader.UnsafeAdvance(header);
            }
            else
            {
                // A null header ends at the first length. Preserve its checks before reading the others.
                if (!reader.TryReadLength(0, out a))
                {
                    shape = default;
                    return false;
                }

                reader.ReadBlock(header - NinoWire.LengthSize);
            }

            int b = Length(ref lengths, 1), c = rank > 2 ? Length(ref lengths, 2) : 1, d = rank > 3 ? Length(ref lengths, 3) : 1;
            int all = a | b | c | d;
            // CoreCLR also rejects a shape that ends with a zero whose leading dimensions exceed this limit: each prefix is
            // checked. A negative length makes the product meaningless and is rejected below.
            long total = (long)a * b;
            if (rank > 2)
                total = Checked(total) * c;
            if (rank > 3)
                total = Checked(total) * d;
            for (int i = 4; i < rank; i++)
            {
                int length = Length(ref lengths, i);
                all |= length;
                total = Checked(total) * length;
            }

            // Any sign bit or bit 30 requires an exact check of each.
            if ((all & unchecked((int)0xC0000000)) != 0)
                CheckLengths(ref lengths, rank);
            // Once the product fits in a uint, multiplying by the minimum wire size fits in a long.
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

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static long Checked(long product)
        {
            if (product > uint.MaxValue)
                NinoThrow.InvalidLength(int.MaxValue);
            return product;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void CheckLengths(ref byte lengths, int rank)
        {
            for (int i = 0; i < rank; i++)
            {
                if ((uint)Length(ref lengths, i) > NinoUnsafe.MaxArrayLength)
                    NinoThrow.InvalidLength(Length(ref lengths, i));
            }
        }
    }

    /// <summary><c>T[,]</c>: both lengths (first is -1 for null), then the elements in row-major order.</summary>
    /// <remarks>Lower bounds are not stored. Newly allocated arrays are zero-based.</remarks>
    public struct Array2DFormatter<T, TFormatter> : INinoFormatter<T[,]>
        where TFormatter : struct, INinoFormatter<T>
    {
        bool INinoFormatter.HasExternalWrite => true;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        bool INinoFormatter<T[,]>.TryWriteExternal(T[,] value, IBufferWriter<byte> buffer) =>
            MultiDim.TryWriteExternal<T, TFormatter>(2, value, buffer);

        public void Serialize(T[,] value, ref Writer writer)
        {
            if (!writer.TryWriteNullLength(value))
                MultiDim.Write<T, TFormatter>(2, value, ref writer);
        }

        public void Deserialize(ref Reader reader, ref T[,] value) =>
            MultiDim.Read<T[,], T, TFormatter, MultiDim.Rank2>(default, ref value, ref reader);
    }

    /// <summary><c>T[,,]</c>: the three lengths (first is -1 for null), then the elements in row-major order.</summary>
    /// <remarks>Lower bounds are not stored. Newly allocated arrays are zero-based.</remarks>
    public struct Array3DFormatter<T, TFormatter> : INinoFormatter<T[,,]>
        where TFormatter : struct, INinoFormatter<T>
    {
        bool INinoFormatter.HasExternalWrite => true;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        bool INinoFormatter<T[,,]>.TryWriteExternal(T[,,] value, IBufferWriter<byte> buffer) =>
            MultiDim.TryWriteExternal<T, TFormatter>(3, value, buffer);

        public void Serialize(T[,,] value, ref Writer writer)
        {
            if (!writer.TryWriteNullLength(value))
                MultiDim.Write<T, TFormatter>(3, value, ref writer);
        }

        public void Deserialize(ref Reader reader, ref T[,,] value) =>
            MultiDim.Read<T[,,], T, TFormatter, MultiDim.Rank3>(default, ref value, ref reader);
    }

    /// <summary><c>T[,,,]</c>: the four lengths (first is -1 for null), then the elements in row-major order.</summary>
    /// <remarks>Lower bounds are not stored. Newly allocated arrays are zero-based.</remarks>
    public struct Array4DFormatter<T, TFormatter> : INinoFormatter<T[,,,]>
        where TFormatter : struct, INinoFormatter<T>
    {
        bool INinoFormatter.HasExternalWrite => true;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        bool INinoFormatter<T[,,,]>.TryWriteExternal(T[,,,] value, IBufferWriter<byte> buffer) =>
            MultiDim.TryWriteExternal<T, TFormatter>(4, value, buffer);

        public void Serialize(T[,,,] value, ref Writer writer)
        {
            if (!writer.TryWriteNullLength(value))
                MultiDim.Write<T, TFormatter>(4, value, ref writer);
        }

        public void Deserialize(ref Reader reader, ref T[,,,] value) =>
            MultiDim.Read<T[,,,], T, TFormatter, MultiDim.Rank4>(default, ref value, ref reader);
    }
}
