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
        bool INinoFormatter.HasKeyedRunLoop => true;
        bool INinoFormatter.HasReadRun => true;

        void INinoFormatter.WriteRun(in NinoRun run, ref Writer writer) =>
            NinoRuns.WriteNested<T[], ArrayFormatter<T, TFormatter>>(in run, ref writer);

        void INinoFormatter.WriteRow(ref byte first, int count, bool counted, ref Writer writer) =>
            NinoRuns.WriteNested<T[], ArrayFormatter<T, TFormatter>>(ref first, count, counted, ref writer);

        void INinoFormatter.ReadRun(in NinoRun run, ref Reader reader) =>
            NinoRuns.ReadLoop<T[], ArrayFormatter<T, TFormatter>>(ref run.First, run.Count, run.Stride, ref reader);

        bool INinoFormatter.HasSizedWrite => true;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        int INinoFormatter<T[]>.Size(T[] value) => typeof(T).IsValueType
            ? NinoElements.SizedBytes<T, TFormatter>(value == null ? -1 : value.Length)
            : ObjectBytes(value);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        void INinoFormatter<T[]>.WriteSized(T[] value, ref byte destination)
        {
            if (typeof(T).IsValueType)
                NinoElements.WriteSized<T, TFormatter>(ref destination, value, value == null);
            else
                WriteObjects(value, ref destination);
        }

        bool INinoFormatter.HasExternalWrite => true;

        bool INinoFormatter<T[]>.TryWriteExternal(T[] value, IBufferWriter<byte> buffer) => typeof(T).IsValueType
            ? NinoExternal.TryWriteCounted<T, TFormatter>(value, value == null, buffer)
            : NinoExternal.TryWriteSized<T[], ArrayFormatter<T, TFormatter>>(value, ObjectBytes(value), buffer);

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
                // kept here, and only the run is a call. Not an array of a subtype, which cannot hold every T.
                T[] array = value;
                if (array == null || array.GetType() != typeof(T[]))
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

        // Read once: calling an interface's default member on a struct boxes it.
        private static class Fixed
        {
            /// <summary>The bytes every value of a sealed class but null takes, or -1 where they vary.</summary>
            public static readonly int Size = default(TFormatter).FixedSize;
        }

        /// <summary>
        /// The bytes of an array of a sealed class whose values all take the same number of bytes, or -1 where they do
        /// not, one is null (a byte alone), a run that warms scattered objects ahead writes it, or it is too large: a
        /// writer then finds the size.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int ObjectBytes(T[] values) =>
            Fixed.Size > 0 && !(values != null && values.Length > NinoKind<TFormatter>.PrefetchThreshold &&
                NinoPrefetch.Takes<T, TFormatter>(values))
                ? ObjectBytes(Unsafe.As<nint[]>(values), Fixed.Size)
                : -1;

        // The references as numbers, of which only null is 0: the search compares several at once, and netstandard2.1's
        // span refuses a T[] as an object[].
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int ObjectBytes(nint[] references, int size)
        {
            if (references == null)
                return NinoWire.LengthSize;
            if (references.AsSpan().IndexOf((nint)0) >= 0)
                return -1;
            long bytes = NinoWire.LengthSize + (long)references.Length * size;
            return bytes <= int.MaxValue ? (int)bytes : -1;
        }

        /// <summary>
        /// Writes <paramref name="values"/> into the <see cref="ObjectBytes(T[])"/> at <paramref name="destination"/>.
        /// An array keeps its length and no value takes more than its share, so one changed meanwhile cannot be written
        /// past them.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteObjects(T[] values, ref byte destination)
        {
            NinoUnsafe.Write(ref destination, values == null ? NinoWire.NullLength : values.Length);
            if (values == null)
                return;
            destination = ref Unsafe.Add(ref destination, NinoWire.LengthSize);
            ref T first = ref NinoUnsafe.GetArrayDataReference(values);
            // One virtual call for them all, to the formatter it stands for.
            if (typeof(TFormatter) == typeof(CachedFormatter<T>))
                NinoTopFormatter<T>.Formatter.WriteBlocks(ref first, values.Length, ref destination);
            else
                NinoBlockCollections.WriteObjects<T, TFormatter>(ref destination, ref first, values.Length,
                    default(TFormatter).FixedSize);
        }
    }
}
