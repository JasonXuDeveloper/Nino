using System;
using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core.CompilerServices;
using Nino.Core.Internal;

namespace Nino.Core
{
    /// <summary>Arrays of rank 5–32, with one length per dimension and row-major elements.</summary>
    /// <remarks>
    /// Lower bounds are not stored. Newly allocated arrays are zero-based.
    /// Unity 2022.3 IL2CPP can fail to compile user code that names an array of rank 19 or higher.
    /// </remarks>
    public struct HigherRankArrayFormatter<TArray, T, TFormatter> : INinoFormatter<TArray>
        where TArray : class
        where TFormatter : struct, INinoFormatter<T>
    {
        private static readonly int Rank =
            typeof(TArray).IsArray && typeof(TArray).GetElementType() == typeof(T) ? typeof(TArray).GetArrayRank() : 0;

        private static int CheckedRank() =>
            Rank >= 5 ? Rank : throw new InvalidOperationException(
                "Nino: a higher-rank array formatter requires an array of its element type with rank 5 or higher.");

        public void Serialize(TArray value, ref Writer writer)
        {
            int rank = CheckedRank();
            if (writer.TryWriteNullLength(value))
                return;

            var array = (Array)(object)value;
            int count = array.Length;
            int header = rank * NinoWire.LengthSize;
#if NET8_0_OR_GREATER
            if (count != 0 && NinoKind.Of<T, TFormatter>() == NinoElementKind.Slot)
            {
                int stride = NinoKind.Stride<T, TFormatter>();
                ref byte destination = ref writer.ReserveLarge((uint)header + (ulong)(uint)count * (uint)stride);
                WriteShape(array, rank, ref destination);
                NinoElements.WriteBlock<T, TFormatter>(ref Unsafe.Add(ref destination, header), ref First(array), count);
                return;
            }
#endif
            WriteShape(array, rank, ref writer.Reserve(header));
            if (count == 0)
                return;
#if NET8_0_OR_GREATER
            NinoRuns.Write<T, TFormatter>(ref First(array), count, ref writer);
#else
            var source = new LegacyItems.Enumerated<T, LegacyItems.ArrayItem<T>, LegacyItems.ArrayUntilEnd>(
                array.GetEnumerator());
            NinoGather.WriteItems<T, TFormatter, LegacyItems.Enumerated<T, LegacyItems.ArrayItem<T>,
                LegacyItems.ArrayUntilEnd>>(ref source, count, ref writer);
#endif
        }

        public void Deserialize(ref Reader reader, ref TArray value)
        {
            Span<int> lengths = stackalloc int[CheckedRank()];
            if (!TryReadShape(ref reader, lengths, out int total))
            {
                NinoRecycler.Discard(ref value);
                return;
            }

            if (value != null && value.GetType() == typeof(TArray) && SameShape((Array)(object)value, lengths))
            {
                if (total != 0)
#if NET8_0_OR_GREATER
                    NinoRuns.Read<T, TFormatter>(ref First((Array)(object)value), total, ref reader, prechecked: true);
#else
                    Fill((Array)(object)value, total, ref reader);
#endif
                return;
            }

            T[] staged = null;
            if (total != 0 && Unsafe.SizeOf<T>() > NinoElements.Amplification && NinoKind<T, TFormatter>.Heavy)
                staged = MultiDim.ReadStaged<T, TFormatter>(total, ref reader);

            var created = Create(lengths.ToArray());
            if (total != 0)
            {
#if NET8_0_OR_GREATER
                MultiDim.ReadNew<T, TFormatter>(staged, ref First(created), total, ref reader);
#else
                var target = new ArrayTarget(created);
                if (staged != null)
                    target.Add(staged.AsSpan(0, total));
                else
                    target.Read(total, ref reader);
#endif
            }

            NinoRecycler.Replace(ref value, (TArray)(object)created);
        }

#if NET8_0_OR_GREATER
        private static ref T First(Array array) =>
            ref Unsafe.As<byte, T>(ref MemoryMarshal.GetArrayDataReference(array));
#endif

#if NET8_0_OR_GREATER && !NET10_0_OR_GREATER
        [UnconditionalSuppressMessage("AOT", "IL3050",
            Justification = "Generated callers name TArray explicitly, so the array type already exists.")]
#endif
        private static Array Create(int[] lengths) =>
#if NET10_0_OR_GREATER
            Array.CreateInstanceFromArrayType(typeof(TArray), lengths);
#else
            Array.CreateInstance(typeof(T), lengths);
#endif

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
            ref int first = ref MemoryMarshal.GetReference(lengths);
            for (int i = 0; i < lengths.Length; i++)
                if (array.GetLength(i) != Unsafe.Add(ref first, i))
                    return false;
            return true;
        }

#if !NET8_0_OR_GREATER
        // Older runtimes expose no public ref to the first element of an arbitrary rectangular array.
        // Go through Array's public API and keep the codec on the shared run loops.
        private readonly struct ArrayTarget
        {
            private readonly Array _array;
            private readonly int[] _indices, _lower, _upper;

            public ArrayTarget(Array array)
            {
                _array = array;
                _indices = new int[array.Rank];
                _lower = new int[array.Rank];
                _upper = new int[array.Rank];
                for (int i = 0; i < _indices.Length; i++)
                {
                    _indices[i] = _lower[i] = array.GetLowerBound(i);
                    _upper[i] = array.GetUpperBound(i);
                }
            }

            public void Read(int length, ref Reader reader)
            {
                var items = new NinoReads<T, TFormatter>(length, ref reader);
                for (int i = 0; i < length; i++)
                    Add(items.Next(i));
                items.Close(ref reader);
            }

            public void Add(ReadOnlySpan<T> items)
            {
                ref T first = ref MemoryMarshal.GetReference(items);
                for (int i = 0; i < items.Length; i++)
                    Add(Unsafe.Add(ref first, i));
            }

            private void Add(T item)
            {
                _array.SetValue(item, _indices);
                for (int i = _indices.Length - 1; i >= 0; i--)
                {
                    if (_indices[i] < _upper[i])
                    {
                        _indices[i]++;
                        break;
                    }
                    _indices[i] = _lower[i];
                }
            }
        }

        private static void Fill(Array array, int length, ref Reader reader)
        {
            var target = new ArrayTarget(array);
            if (NinoElements.ReadOverwrites<T, TFormatter>())
            {
                target.Read(length, ref reader);
                return;
            }

            var old = new LegacyItems.Enumerated<T, LegacyItems.ArrayItem<T>, LegacyItems.ArrayExact>(array.GetEnumerator());
            var chunk = NinoGather<T>.Take();
            var span = chunk.Span;
            for (int left = length; left > 0;)
            {
                int count = Math.Min(left, span.Length);
                var part = span.Slice(0, count);
                old.Fill(part);
                NinoRuns.Read<T, TFormatter>(part, ref reader);
                target.Add(part);
                left -= count;
            }
            NinoGather<T>.Return(chunk, length);
        }

#endif
    }
}
