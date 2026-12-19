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

        /// <summary>The length, then each segment's elements: out of line.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteSegments(ReadOnlySequence<T> value, ref Writer writer)
        {
            int length = checked((int)value.Length);
            int stride = NinoKind.Stride<T, TFormatter>();
            if (stride > 0 && (long)length * stride <= int.MaxValue - NinoWire.LengthSize)
                WriteSegments<FixedWidth>(value, length, stride, ref writer);
            else
                WriteSegments<VariableWidth>(value, length, 0, ref writer);
        }

        private struct FixedWidth { }
        private struct VariableWidth { }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteSegments<TWidth>(ReadOnlySequence<T> value, int length, int stride, ref Writer writer)
            where TWidth : struct
        {
            bool fixedWidth = typeof(TWidth) == typeof(FixedWidth);
            ref byte destination = ref Unsafe.NullRef<byte>();
            if (fixedWidth)
                destination = ref writer.ReserveCounted(length, stride);
            else
                writer.WriteLength(length);

            int remaining = length;
            foreach (var segment in value)
            {
                int count = segment.Length;
                // A custom segment's RunningIndex can disagree with the lengths walked by the enumerator.
                if (count > remaining)
                    NinoThrow.ModifiedDuringWrite();
                if (count == 0)
                    continue;
                var items = segment.Span;
                if (fixedWidth)
                    destination = ref NinoElements.WriteBlockRange<T, TFormatter>(ref destination,
                        ref MemoryMarshal.GetReference(items), count, stride, mayOverlap: true);
                else
                    NinoRuns.Write<T, TFormatter>(items, ref writer);
                remaining -= count;
            }
            if (remaining != 0)
                NinoThrow.ModifiedDuringWrite();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Deserialize(ref Reader reader, ref ReadOnlySequence<T> value)
        {
            var array = NinoCollections.ReadArray<T, TFormatter>(ref reader);
            value = array == null ? default : new ReadOnlySequence<T>(array);
        }
    }
}
