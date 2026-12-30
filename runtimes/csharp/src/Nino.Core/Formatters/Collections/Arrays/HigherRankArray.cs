using System;
using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core.CompilerServices;
using Nino.Core.Internal;

namespace Nino.Core
{
    /// <summary>Arrays of rank 5–32, with one length per dimension and row-major elements (<see cref="MultiDim"/>).</summary>
    /// <remarks>
    /// Lower bounds are not stored. Newly allocated arrays are zero-based.
    /// Unity 2022.3 IL2CPP can fail to compile user code that names an array of rank 19 or higher.
    /// </remarks>
    public struct HigherRankArrayFormatter<TArray, T, TFormatter> : INinoFormatter<TArray>
        where TArray : class
        where TFormatter : struct, INinoFormatter<T>
    {
        private static readonly int ArrayRank =
            typeof(TArray).IsArray && typeof(TArray).GetElementType() == typeof(T) ? typeof(TArray).GetArrayRank() : 0;

        private static int Rank => ArrayRank >= 5 ? ArrayRank : throw new InvalidOperationException(
            "Nino: a higher-rank array formatter requires an array of its element type with rank 5 or higher.");

#if NET8_0_OR_GREATER
        bool INinoFormatter.HasExternalWrite => true;

        bool INinoFormatter<TArray>.TryWriteExternal(TArray value, IBufferWriter<byte> buffer) =>
            MultiDim.TryWriteRawExternal<T, TFormatter>(Rank, Unsafe.As<Array>(value), buffer);

#endif
        public void Serialize(TArray value, ref Writer writer)
        {
            if (!writer.TryWriteNullLength(value))
                MultiDim.Write<T, TFormatter>(Rank, Unsafe.As<Array>(value), ref writer);
        }

        public void Deserialize(ref Reader reader, ref TArray value) =>
            MultiDim.Read<TArray, T, TFormatter, HigherRank>(new HigherRank(Rank), ref value, ref reader);
    }

    /// <summary>A rank known only at run time. Not generic over the array: code over those is shared, and would look
    /// this type up for every call to it.</summary>
    internal readonly struct HigherRank : MultiDim.IRank
    {
        public HigherRank(int rank) => Rank = rank;

        public int Rank { get; }

        public bool HasLengths<T>(object array, in ArrayShape shape, ref byte lengths) =>
            MultiDim.HasLengths(Rank, Unsafe.As<Array>(array), in shape, ref lengths);

#if NET8_0_OR_GREATER && !NET10_0_OR_GREATER
        [UnconditionalSuppressMessage("AOT", "IL3050",
            Justification = "Generated callers name TArray explicitly, so the array type already exists.")]
#endif
        public Array New<TArray, T>(in ArrayShape shape, ref byte lengths)
        {
            var copy = new int[Rank];
            for (int i = 0; i < copy.Length; i++)
                copy[i] = MultiDim.Length(ref lengths, i);
#if NET10_0_OR_GREATER
            return Array.CreateInstanceFromArrayType(typeof(TArray), copy);
#else
            return Array.CreateInstance(typeof(T), copy);
#endif
        }
    }

#if !NET8_0_OR_GREATER
    /// <summary>The elements of an array of rank 5 or more where no public API gives a reference to the first: through
    /// <see cref="Array"/>'s members, a chunk at a time, the codec still that of the run loops.</summary>
    internal static class HigherRankElements<T, TFormatter> where TFormatter : struct, INinoFormatter<T>
    {
        public static void Write(Array array, ref Writer writer)
        {
            var source = new LegacyItems.Enumerated<T, LegacyItems.ArrayItem<T>, LegacyItems.ArrayUntilEnd>(
                array.GetEnumerator());
            NinoGather.WriteItems<T, TFormatter, LegacyItems.Enumerated<T, LegacyItems.ArrayItem<T>,
                LegacyItems.ArrayUntilEnd>>(ref source, array.Length, ref writer);
        }

        public static void Put(Array array, ReadOnlySpan<T> items) => new ArrayTarget(array).Add(items);

        public static void Read(Array array, bool fresh, ref Reader reader)
        {
            var target = new ArrayTarget(array);
            if (fresh || NinoElements.ReadOverwrites<T, TFormatter>())
                target.Read(array.Length, ref reader);
            else
                ReadOver(array, ref target, ref reader);
        }

        // Into the objects the array holds: they are taken out, read into and put back, a chunk at a time.
        private static void ReadOver(Array array, ref ArrayTarget target, ref Reader reader)
        {
            var old = new LegacyItems.Enumerated<T, LegacyItems.ArrayItem<T>, LegacyItems.ArrayExact>(array.GetEnumerator());
            var chunk = NinoGather<T>.Take();
            var span = chunk.Span;
            for (int left = array.Length; left > 0;)
            {
                int count = Math.Min(left, span.Length);
                var part = span.Slice(0, count);
                old.Fill(part);
                NinoRuns.Read<T, TFormatter>(part, ref reader);
                target.Add(part);
                left -= count;
            }
            NinoGather<T>.Return(chunk, array.Length);
        }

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
    }
#endif
}
