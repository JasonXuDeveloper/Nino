using System;
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core.CompilerServices;
using Nino.Core.Internal;

namespace Nino.Core
{
    /// <summary>
    /// <c>T?[]</c> of raw <typeparamref name="T"/>: length, then every element at a fixed stride in the canonical
    /// <c>Nullable&lt;T&gt;</c> layout (see <see cref="NinoNullables{T}"/>), written into one reservation and read
    /// without per-element calls. Not the bytes of <see cref="ArrayFormatter{T,TFormatter}"/> with
    /// <see cref="NullableFormatter{T,TFormatter}"/> (a presence byte, then the value only when present), which
    /// sequences declared as interfaces (<c>IList&lt;T?&gt;</c>, <c>IEnumerable&lt;T?&gt;</c>) write.
    /// </summary>
    [NinoFormatterTraits(FormatterTraits.PreservesReadContext)]
    public struct NullableArrayFormatter<[NinoRaw] T> : INinoFormatter<T?[]> where T : unmanaged
    {
        bool INinoFormatter.HasRunLoop => true;
        bool INinoFormatter.HasKeyedRunLoop => true;
        bool INinoFormatter.HasReadRun => true;

        void INinoFormatter.WriteRun(in NinoRun run, ref Writer writer) =>
            NinoRuns.WriteNested<T?[], NullableArrayFormatter<T>>(in run, ref writer);

        void INinoFormatter.WriteRow(ref byte first, int count, bool counted, ref Writer writer) =>
            NinoRuns.WriteNested<T?[], NullableArrayFormatter<T>>(ref first, count, counted, ref writer);

        void INinoFormatter.ReadRun(in NinoRun run, ref Reader reader) =>
            NinoRuns.ReadLoop<T?[], NullableArrayFormatter<T>>(ref run.First, run.Count, run.Stride, ref reader);

        bool INinoFormatter.HasExternalWrite => true;

        bool INinoFormatter<T?[]>.TryWriteExternal(T?[] value, IBufferWriter<byte> buffer) =>
            NinoExternal.TryWriteCounted<T?, UnmanagedNullableFormatter<T>>(value, value == null, buffer);

        public void Serialize(T?[] value, ref Writer writer)
        {
            if (writer.TryWriteNullLength(value))
                return;

            NinoNullables<T>.Write(value, ref writer);
        }

        public void Deserialize(ref Reader reader, ref T?[] value)
        {
            if (!reader.TryReadLengthOrDiscard(ref value, NinoNullables<T>.Stride, out int length))
                return;

            NinoRuns.ReadNullableArray(ref value, length, ref reader);
        }
    }
}
