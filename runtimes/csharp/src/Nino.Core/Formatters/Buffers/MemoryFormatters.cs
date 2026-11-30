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
    /// <c>Memory&lt;T&gt;</c>: the bytes of a <c>T[]</c> of its elements (length, then the elements; raw ones as one
    /// block). Read into the current memory when its length matches, as an array is, else into a new array; an
    /// array's null reads as empty memory.
    /// </summary>
    [NinoFormatterTraits(FormatterTraits.PreservesReadContext,
        argumentCount: 2, last: FormatterTraits.Raw | FormatterTraits.PreservesReadContext)]
    public struct MemoryFormatter<T, TFormatter> : INinoFormatter<Memory<T>>
        where TFormatter : struct, INinoFormatter<T>
    {
        bool INinoFormatter.HasExternalWrite => true;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        bool INinoFormatter<Memory<T>>.TryWriteExternal(Memory<T> value, IBufferWriter<byte> buffer) =>
            NinoCollections.TryWriteRawExternal<T, TFormatter>((ReadOnlyMemory<T>)value, buffer);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Serialize(Memory<T> value, ref Writer writer) =>
            NinoCollections.WriteSpan<T, TFormatter>(value.Span, ref writer);

        public void Deserialize(ref Reader reader, ref Memory<T> value)
        {
            if (!reader.TryReadLength(NinoElements.MinWireSize<T, TFormatter>(), out int length))
            {
                value = default;
                return;
            }

            // A new array is left uninitialized only when the read copies it in whole.
            if (value.Length != length)
            {
                // Out of line where the elements take far more memory than the data (see ArrayFormatter).
                if (Unsafe.SizeOf<T>() > NinoElements.Amplification && NinoKind<T, TFormatter>.Heavy)
                {
                    T[] grown = null;
                    reader = NinoElements.ReadGrowing<T, TFormatter>(ref grown, length, reader);
                    value = grown;
                    return;
                }

                value = NinoUnsafe.NewArray<T>(length, NinoElements.CopiedWhole<T, TFormatter>());
            }
            NinoRuns.Read<T, TFormatter>(value.Span, ref reader, prechecked: true);
        }
    }

    /// <summary>
    /// <c>ReadOnlyMemory&lt;T&gt;</c>: as <see cref="MemoryFormatter{T,TFormatter}"/>, always read into a new array
    /// (its memory is not the reader's to overwrite).
    /// </summary>
    [NinoFormatterTraits(FormatterTraits.PreservesReadContext,
        argumentCount: 2, last: FormatterTraits.Raw | FormatterTraits.PreservesReadContext)]
    public struct ReadOnlyMemoryFormatter<T, TFormatter> : INinoFormatter<ReadOnlyMemory<T>>
        where TFormatter : struct, INinoFormatter<T>
    {
        bool INinoFormatter.HasExternalWrite => true;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        bool INinoFormatter<ReadOnlyMemory<T>>.TryWriteExternal(ReadOnlyMemory<T> value, IBufferWriter<byte> buffer) =>
            NinoCollections.TryWriteRawExternal<T, TFormatter>(value, buffer);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Serialize(ReadOnlyMemory<T> value, ref Writer writer) =>
            NinoCollections.WriteSpan<T, TFormatter>(value.Span, ref writer);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Deserialize(ref Reader reader, ref ReadOnlyMemory<T> value) =>
            value = NinoCollections.ReadArray<T, TFormatter>(ref reader);
    }
}
