using System;
using System.Runtime.CompilerServices;
using Nino.Core.CompilerServices;
using Nino.Core.Internal;

namespace Nino.Core
{
    // The generated adapter provides typed array allocation and element access, including in NativeAOT.
    internal interface IRankedArray<T, TArray> where TArray : class
    {
        int Rank { get; }
        TArray Create(ReadOnlySpan<int> lengths);
        ref T First(TArray array);
    }

    internal static class HigherRankArray<T, TArray, TFormatter, TRank>
        where TArray : class
        where TFormatter : struct, INinoFormatter<T>
        where TRank : struct, IRankedArray<T, TArray>
    {
        public static void Write(TArray value, ref Writer writer)
        {
            if (writer.TryWriteNullLength(value))
                return;

            var array = (Array)(object)value;
            int rank = default(TRank).Rank;

            int count = array.Length;
            int header = rank * NinoWire.LengthSize;
            if (count != 0 && NinoKind.Of<T, TFormatter>() == NinoElementKind.Slot)
            {
                int stride = NinoKind.Stride<T, TFormatter>();
                ref byte destination = ref writer.ReserveLarge((uint)header + (ulong)(uint)count * (uint)stride);
                WriteShape(array, rank, ref destination);
                NinoElements.WriteBlock<T, TFormatter>(ref Unsafe.Add(ref destination, header),
                    ref default(TRank).First(value), count);
                return;
            }

            WriteShape(array, rank, ref writer.Reserve(header));
            if (count != 0)
                NinoRuns.Write<T, TFormatter>(ref default(TRank).First(value), count, ref writer);
        }

        public static void Read(ref Reader reader, ref TArray value)
        {
            Span<int> lengths = stackalloc int[default(TRank).Rank];
            if (!TryReadShape(ref reader, lengths, out int total))
            {
                NinoRecycler.Discard(ref value);
                return;
            }

            if (value != null && value.GetType() == typeof(TArray) && SameShape((Array)(object)value, lengths))
            {
                if (total != 0)
                    NinoRuns.Read<T, TFormatter>(ref default(TRank).First(value), total, ref reader, prechecked: true);
                return;
            }

            T[] staged = null;
            if (total != 0 && Unsafe.SizeOf<T>() > NinoElements.Amplification && NinoKind<T, TFormatter>.Heavy)
                staged = MultiDim.ReadStaged<T, TFormatter>(total, ref reader);

            var created = default(TRank).Create(lengths);
            if (total != 0)
                MultiDim.ReadNew<T, TFormatter>(staged, ref default(TRank).First(created), total, ref reader);
            NinoRecycler.Replace(ref value, created);
        }

        private static void WriteShape(Array array, int rank, ref byte destination)
        {
            for (int dimension = 0; dimension < rank; dimension++)
                NinoUnsafe.Write(ref destination, dimension * NinoWire.LengthSize, array.GetLength(dimension));
        }

        private static bool TryReadShape(ref Reader reader, scoped Span<int> lengths, out int total)
        {
            total = 0;
            if (!reader.TryReadLength(0, out int first))
                return false;

            ref byte tail = ref reader.ReadBlock((lengths.Length - 1) * NinoWire.LengthSize);
            long product = 1;
            for (int i = 0; i < lengths.Length; i++)
            {
                int length = i == 0 ? first : NinoUnsafe.Read<int>(ref tail, (i - 1) * NinoWire.LengthSize);
                if ((uint)length > NinoUnsafe.MaxArrayLength)
                    NinoThrow.InvalidLength(length);
                lengths[i] = length;
                product *= length;
                // Validate each prefix before multiplying, including before a zero dimension.
                if (product > NinoUnsafe.MaxArrayLength)
                    NinoThrow.InvalidLength(int.MaxValue);
            }

            if (product * NinoElements.MinWireSize<T, TFormatter>() > reader.Remaining ||
                NinoLimits.LengthCapped && product > NinoLimits.MaxCollectionLength)
                NinoThrow.InvalidLength((int)product);
            total = (int)product;
            return true;
        }

        private static bool SameShape(Array array, ReadOnlySpan<int> lengths)
        {
            for (int i = 0; i < lengths.Length; i++)
                if (array.GetLength(i) != lengths[i])
                    return false;
            return true;
        }
    }
}
