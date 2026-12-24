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
        bool INinoFormatter.HasRunLoop => true;
        bool INinoFormatter.HasReadRun => true;

        void INinoFormatter.WriteRun(NinoRun run, ref Writer writer) =>
            NinoRuns.WriteNested<T[], ArrayFormatter<T, TFormatter>>(run, ref writer);

        void INinoFormatter.ReadRun(in NinoRun run, ref Reader reader) =>
            NinoRuns.ReadLoop<T[], ArrayFormatter<T, TFormatter>>(ref run.First, run.Count, Unsafe.SizeOf<T[]>(), ref reader);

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
            if (!reader.TryReadLengthOrDiscard(ref value, NinoElements.MinWireSize<T, TFormatter>(), out int length))
                return;

#if NET8_0_OR_GREATER
            if (!RuntimeHelpers.IsReferenceOrContainsReferences<T>() && NinoBlockPlan<T, TFormatter>.SignedLanes != null)
            {
                var current = value;
                var array = NinoElements.NewOrSame(current, length);
                if (array == current)
                {
                    NinoBlockCollections.Validate<T, TFormatter>(ref reader.Peek(), length, NinoBlockPlan<T, TFormatter>.Size);
                    NinoRuns.Read<T, TFormatter>(array, ref reader, prechecked: true);
                }
                else
                    NinoBlockCollections.ReadPrivate<T, TFormatter>(ref reader,
                        ref NinoUnsafe.GetArrayDataReference(array), length);
                NinoElements.Publish(ref value, current, array);
                return;
            }
#endif

            if (!typeof(T).IsValueType && !NinoCursor.FormatterItem<TFormatter>())
            {
                NinoRuns.ReadClassArray<T, TFormatter>(ref value, length, ref reader);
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

    }
}
