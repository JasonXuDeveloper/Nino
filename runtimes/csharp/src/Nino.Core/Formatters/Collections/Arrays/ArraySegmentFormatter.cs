using System;
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core.CompilerServices;
using Nino.Core.Internal;

namespace Nino.Core
{
    /// <summary><c>ArraySegment&lt;T&gt;</c>: written like an array and refilled in its own range when the length matches.</summary>
    [NinoFormatterTraits(FormatterTraits.PreservesReadContext,
        argumentCount: 2, last: FormatterTraits.Raw | FormatterTraits.PreservesReadContext)]
    public struct ArraySegmentFormatter<T, TFormatter> : INinoFormatter<ArraySegment<T>>
        where TFormatter : struct, INinoFormatter<T>
    {
        bool INinoFormatter.HasExternalWrite => true;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        bool INinoFormatter<ArraySegment<T>>.TryWriteExternal(ArraySegment<T> value, IBufferWriter<byte> buffer) =>
            NinoKind.Stride<T, TFormatter>() > 0 &&
            NinoExternal.TryWriteCounted<T, TFormatter>(value.AsSpan(), value.Array == null, buffer);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Serialize(ArraySegment<T> value, ref Writer writer)
        {
            var array = value.Array;
            if (writer.TryWriteNullLength(array))
                return;

#if NET8_0_OR_GREATER
            // ArraySegment already validated the range. Reference types retain AsSpan's array type check.
            if (typeof(T).IsValueType)
            {
                ref T start = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(array), value.Offset);
                NinoCollections.WriteSpan<T, TFormatter>(MemoryMarshal.CreateReadOnlySpan(ref start, value.Count),
                    ref writer);
                return;
            }
#endif
            NinoCollections.WriteSpan<T, TFormatter>(value.AsSpan(), ref writer);
        }

        public void Deserialize(ref Reader reader, ref ArraySegment<T> value)
        {
            var array = value.Array;
            // A present empty segment needs an array. Default memory is reserved for a null payload.
            // Covariant arrays cannot supply a writable Memory<T>.
            var memory = array != null && (typeof(T).IsValueType || array.GetType() == typeof(T[]))
                ? new Memory<T>(array, value.Offset, value.Count)
                : new Memory<T>(Array.Empty<T>());
            default(MemoryFormatter<T, TFormatter>).Deserialize(ref reader, ref memory);
            if (memory.Equals(default(Memory<T>)))
                value = default;
            else
                MemoryMarshal.TryGetArray<T>(memory, out value);
        }
    }
}
