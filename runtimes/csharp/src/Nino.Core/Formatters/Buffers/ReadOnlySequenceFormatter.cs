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
            {
                ref byte destination = ref writer.ReserveCounted(length, stride);
                bool raw = RawFormatter.Is<T, TFormatter>() && !NinoLayout<T>.HasPadding;
                int remaining = length;
                foreach (var segment in value)
                {
                    int count = segment.Length;
                    // A custom segment's RunningIndex can disagree with the lengths walked by the enumerator.
                    if (count > remaining)
                        NinoThrow.ModifiedDuringWrite();
                    if (count == 0)
                        continue;
                    int bytes = count * stride;
                    if (raw)
                    {
                        // The supplied segments may overlap the output.
                        var source = MemoryMarshal.CreateReadOnlySpan(
                            ref Unsafe.As<T, byte>(ref MemoryMarshal.GetReference(segment.Span)), bytes);
                        source.CopyTo(MemoryMarshal.CreateSpan(ref destination, bytes));
                    }
                    else
                        NinoElements.WriteBlock<T, TFormatter>(ref destination, segment.Span);
                    destination = ref Unsafe.Add(ref destination, bytes);
                    remaining -= count;
                }
                if (remaining != 0)
                    NinoThrow.ModifiedDuringWrite();
                return;
            }
            writer.WriteLength(length);
            foreach (var segment in value)
                NinoRuns.Write<T, TFormatter>(segment.Span, ref writer);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Deserialize(ref Reader reader, ref ReadOnlySequence<T> value)
        {
            var array = NinoCollections.ReadArray<T, TFormatter>(ref reader);
            value = array == null ? default : new ReadOnlySequence<T>(array);
        }
    }
}
