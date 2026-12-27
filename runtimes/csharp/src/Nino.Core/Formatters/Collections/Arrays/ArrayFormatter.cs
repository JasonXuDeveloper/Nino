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
            NinoRuns.ReadLoop<T[], ArrayFormatter<T, TFormatter>>(ref run.First, run.Count, run.Stride, ref reader);

        bool INinoFormatter.HasSizedWrite => true;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        int INinoFormatter<T[]>.Size(T[] value) => typeof(T).IsValueType
            ? NinoElements.SizedBytes<T, TFormatter>(value == null ? -1 : value.Length)
            : NinoFlatRuns.SizedBytes<T, TFormatter>(value);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        void INinoFormatter<T[]>.WriteSized(T[] value, ref byte destination)
        {
            if (typeof(T).IsValueType)
                NinoElements.WriteSized<T, TFormatter>(ref destination, value, value == null);
            else
                NinoFlatRuns.WriteSized<T, TFormatter>(value, ref destination);
        }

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

            if (!RuntimeHelpers.IsReferenceOrContainsReferences<T>() && NinoKind<T, TFormatter>.Check == NinoReadCheck.Fused &&
                NinoKind<T, TFormatter>.Kind == NinoElementKind.Block)
            {
                var current = value;
                var array = NinoElements.NewOrSame(current, length);
                ref T first = ref NinoUnsafe.GetArrayDataReference(array);
                int size = NinoBlockPlan<T, TFormatter>.Size;
                ref byte source = ref reader.UnsafeAdvance(length * size);
                if (array == current)
                    NinoBlockCollections.Validate<T, TFormatter>(ref source, length, size);
                NinoRuns.ReadChecked<T, TFormatter>(ref source, ref first, length, size, array == current);
                NinoElements.Publish(ref value, current, array);
                return;
            }

            if (!typeof(T).IsValueType && !NinoCursor.FormatterItem<TFormatter>())
            {
                // As ListFormatter.Fill: a new array is made here, where the JIT knows T, one of the right length is
                // kept here, and only the run is a call.
                T[] array = value;
                if (array == null)
                    value = array = new T[length];
                else if (array.Length != length)
                    array = NinoElements.Reopen<T, TFormatter>(ref value, length);
                if (length != 0)
                    NinoRuns.ReadReferences<T, TFormatter>(ref NinoUnsafe.GetArrayDataReference(array), length, ref reader);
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
