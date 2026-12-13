using System;
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core.CompilerServices;
using Nino.Core.Internal;

namespace Nino.Core
{
    /// <summary><c>T[]</c>: length (-1 = null), then the elements. Reuses an existing array of the same length.</summary>
    [NinoFormatterTraits(FormatterTraits.PreservesReadContext,
        argumentCount: 2, last: FormatterTraits.Raw | FormatterTraits.PreservesReadContext)]
    public struct ArrayFormatter<T, TFormatter> : INinoFormatter<T[]>
        where TFormatter : struct, INinoFormatter<T>
    {
        bool INinoFormatter.HasSizedWrite => true;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        int INinoFormatter<T[]>.Size(T[] value) =>
            NinoElements.SizedBytes<T, TFormatter>(value == null ? -1 : value.Length);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        void INinoFormatter<T[]>.WriteSized(T[] value, ref byte destination) =>
            NinoElements.WriteSized<T, TFormatter>(ref destination, value, value == null);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Serialize(T[] value, ref Writer writer)
        {
            if (!writer.TryWriteNullLength(value))
                NinoCollections.WriteSpan<T, TFormatter>(value, ref writer);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Deserialize(ref Reader reader, ref T[] value)
        {
            if (value == null && !RuntimeHelpers.IsReferenceOrContainsReferences<T>() &&
                NinoKind<T, TFormatter>.Kind == NinoElementKind.Raw && NinoLayout<T>.CopiesAsIs)
            {
                NinoRawArray.Read<T, TFormatter>(ref reader, ref value);
                return;
            }

            if (!reader.TryReadLengthOrDiscard(ref value, NinoElements.MinWireSize<T, TFormatter>(), out int length))
                return;

            if (!typeof(T).IsValueType && !NinoCursor.FormatterItem<TFormatter>())
            {
                ReadClassArray(ref value, length, ref reader);
                return;
            }

            // Elements far larger in memory than on the wire: out of line, grown as they are read where the data
            // could not fill as many. A constant false for the others, and nothing compiled.
            if (Unsafe.SizeOf<T>() > NinoElements.Amplification && NinoKind<T, TFormatter>.Heavy)
            {
                NinoElements.ReadGrowing<T, TFormatter>(ref value, length, ref reader);
                return;
            }

            NinoRuns.Read<T, TFormatter>(
                NinoElements.EnsureLength<T, TFormatter>(ref value, length, NinoElements.CopiedWhole<T, TFormatter>(),
                    NinoElements.ReadOverwrites<T, TFormatter>()), ref reader, prechecked: true);
        }

        // Keep allocation and reuse in the same outlined entry as the read. Inlining array preparation into the
        // caller duplicates the run call across the null, same-length and resize paths.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ReadClassArray(ref T[] value, int length, ref Reader reader)
        {
            var array = NinoElements.EnsureLength<T, TFormatter>(ref value, length);
            if (length != 0)
                NinoRuns.ReadClassElements<T, TFormatter>(ref NinoUnsafe.GetArrayDataReference(array), length,
                    ref reader);
        }
    }
}
