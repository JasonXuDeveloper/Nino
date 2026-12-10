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
            if (!typeof(T).IsValueType)
            {
#if NET10_0_OR_GREATER
                if (NinoRuns.InlineShortRead<TFormatter>() &&
                    reader.TryReadShortReferenceLength(NinoRuns.ShortRunLimit, out int shortLength))
                {
                    var array = NinoElements.EnsureLength<T, TFormatter>(ref value, shortLength);
                    NinoRuns.ReadShortReferences<T, TFormatter>(array, ref reader);
                    return;
                }
#endif
                ReadReferenceArray(ref value, ref reader);
                return;
            }

            if (!reader.TryReadLengthOrDiscard(ref value, NinoElements.MinWireSize<T, TFormatter>(), out int length))
                return;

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

        // Read the length in the outlined entry too, so the caller does not repeat the call after its length checks.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ReadReferenceArray(ref T[] value, ref Reader reader)
        {
            if (reader.TryReadLengthOrDiscard(ref value, 1, out int length))
                NinoRuns.ReadReferences<T, TFormatter>(NinoElements.EnsureLength<T, TFormatter>(ref value, length),
                    ref reader);
        }
    }
}
