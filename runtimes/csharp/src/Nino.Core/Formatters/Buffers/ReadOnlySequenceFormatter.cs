using System;
using System.Buffers;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Nino.Core.CompilerServices;
using Nino.Core.Internal;

namespace Nino.Core
{
    /// <summary>
    /// <c>ReadOnlySequence&lt;T&gt;</c>: as <see cref="MemoryFormatter{T,TFormatter}"/>, its segments written one
    /// after another. Read back as one segment.
    /// </summary>
    [NinoFormatterTraits(FormatterTraits.PreservesReadContext,
        argumentCount: 2, last: FormatterTraits.Raw | FormatterTraits.PreservesReadContext)]
    public struct ReadOnlySequenceFormatter<T, TFormatter> : INinoFormatter<ReadOnlySequence<T>>
        where TFormatter : struct, INinoFormatter<T>
    {
        bool INinoFormatter.HasExternalWrite => true;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        bool INinoFormatter<ReadOnlySequence<T>>.TryWriteExternal(ReadOnlySequence<T> value, IBufferWriter<byte> buffer) =>
            value.IsSingleSegment && NinoCollections.TryWriteRawExternal<T, TFormatter>(value.First, buffer);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Serialize(ReadOnlySequence<T> value, ref Writer writer)
        {
            if (value.IsSingleSegment)
            {
                NinoCollections.WriteSpan<T, TFormatter>(value.First.Span, ref writer);
                return;
            }

            WriteSegments(value, ref writer);
        }

        /// <summary>The length, then each segment's elements: out of line, using a local writer.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteSegments(ReadOnlySequence<T> value, ref Writer targetWriter)
        {
            Writer writer = default;
            targetWriter.CopyTo(ref writer);
            int length = checked((int)value.Length);
            // Bytes written as their memory: the segments copied straight into one reservation.
            if (typeof(T) == typeof(byte) && NinoKind.Of<T, TFormatter>() == NinoElementKind.Raw)
            {
                var destination = MemoryMarshal.CreateSpan(ref writer.ReserveCounted(length, 1), length);
                NinoSequences.CopySegments(in Unsafe.As<ReadOnlySequence<T>, ReadOnlySequence<byte>>(ref value), destination);
                writer.CopyTo(ref targetWriter);
                return;
            }
            writer.WriteLength(length);
            foreach (var segment in value)
                NinoRuns.Write<T, TFormatter>(segment.Span, ref writer);
            writer.CopyTo(ref targetWriter);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Deserialize(ref Reader reader, ref ReadOnlySequence<T> value)
        {
            var array = NinoCollections.ReadArray<T, TFormatter>(ref reader);
            value = array == null ? default : new ReadOnlySequence<T>(array);
        }
    }
}
