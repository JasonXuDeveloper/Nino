using System;
using System.Buffers;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core.Internal;
using System.Threading;
using System.Threading.Tasks;

namespace Nino.Core.CompilerServices
{
    /// <summary>
    /// For generated code: the top-level <see cref="NinoSerializer"/> and <see cref="NinoDeserializer"/> calls with
    /// the formatter the generator resolved for <typeparamref name="T"/> (<typeparamref name="TFormatter"/>), which
    /// it intercepts them with on compilers that support interceptors. The formatter is then called directly
    /// instead of through <see cref="NinoFormatterCache{T}"/> (a virtual call). The bytes are the same.
    /// Raw values and arrays of raw elements are never intercepted: the regular calls copy them directly.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static class NinoDirect
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static byte[] Serialize<T, TFormatter>(in T value) where TFormatter : struct, INinoFormatter<T> =>
            NinoSized.Applies<T, TFormatter>() && NinoSized.Serialize<T, TFormatter>(value) is { } sized
                ? sized
                : NinoScratch.ToArray(value, default(DirectWriter<T, TFormatter>));

        /// <summary>
        /// <see cref="NinoSerializer.Serialize{T}(in T)"/> of a value whose size is fixed: the result is allocated at
        /// that size and the value written straight into it, with no scratch buffer, writer or copy. The bytes are
        /// the same.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static byte[] SerializeFixed<T, TFormatter>(in T value)
            where TFormatter : struct, INinoFormatter<T> =>
            WriteFixed<T, TFormatter>(value);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static byte[] WriteFixed<T, TFormatter>(in T value) where TFormatter : struct, INinoFormatter<T>
        {
            // Bytes are written little-endian, as Writer does (which rejects other hosts); a JIT-time constant.
            if (!BitConverter.IsLittleEndian)
                NinoThrow.BigEndianHost();
            // A null sealed class: its presence byte (0), which a new array holds.
            if (value == null)
                return new byte[1];
            var bytes = new byte[default(TFormatter).FixedSize];
            default(TFormatter).WriteFixed(value, ref NinoUnsafe.GetArrayDataReference(bytes));
            return bytes;
        }

        /// <summary>
        /// Writes <paramref name="value"/>, whose size is fixed and which is not null, as a whole payload into
        /// <paramref name="buffer"/>: one test of the room and the value from where it is, without a writer.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void WriteFixed<T, TFormatter>(in T value, NinoArrayBufferWriter buffer)
            where TFormatter : struct, INinoFormatter<T>
        {
            if (!BitConverter.IsLittleEndian)
                NinoThrow.BigEndianHost();
            // The array and the index are read again behind the test: kept over the growth, each takes a register that
            // every write saves for its sake.
            int size = default(TFormatter).FixedSize;
            if ((uint)size > (uint)(buffer.Buffer.Length - buffer.Index))
                buffer.Grow(size);
            default(TFormatter).WriteFixed(in value,
                ref Unsafe.Add(ref NinoUnsafe.GetArrayDataReference(buffer.Buffer), buffer.Index));
            // Last, as a writer's flush: a member that throws leaves the buffer where it was.
            buffer.Index += size;
        }

        /// <summary>Writes with <typeparamref name="TFormatter"/> (<see cref="NinoScratch"/>).</summary>
        private readonly struct DirectWriter<T, TFormatter> : INinoScratchWriter<T>
            where TFormatter : struct, INinoFormatter<T>
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Write(T value, NinoArrayBufferWriter buffer) =>
                Write<T, TFormatter>(in value, buffer, RuntimeHelpers.IsReferenceOrContainsReferences<T>());
        }

        /// <summary>Writes with <typeparamref name="TFormatter"/>, which creates the writer (<see cref="NinoScratch"/>).</summary>
        private readonly struct TopWriter<T, TFormatter> : INinoScratchWriter<T>
            where TFormatter : struct, INinoTopFormatter<T>
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Write(T value, NinoArrayBufferWriter buffer) => default(TFormatter).Write(value, buffer);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Serialize<T, TFormatter>(in T value, IBufferWriter<byte> bufferWriter)
            where TFormatter : struct, INinoFormatter<T>
        {
            if (bufferWriter is NinoArrayBufferWriter nino)
                Write<T, TFormatter>(in value, nino, RuntimeHelpers.IsReferenceOrContainsReferences<T>());
            else
                SerializeOther(value, bufferWriter);
        }

#if NET8_0_OR_GREATER
        /// <summary>Writes a stable-count array directly when its elements have a fixed stride.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void SerializeArray<T, TFormatter>(in T[] value, IBufferWriter<byte> bufferWriter)
            where TFormatter : struct, INinoFormatter<T>
        {
            if (NinoKind.Stride<T, TFormatter>() <= 0)
            {
                Serialize<T[], ArrayFormatter<T, TFormatter>>(value, bufferWriter);
                return;
            }

            if (bufferWriter is NinoArrayBufferWriter buffer &&
                NinoSized.TryWriteArray<T, TFormatter>(value, buffer))
                return;

            WriteArrayFallback<T, TFormatter>(value, bufferWriter);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteArrayFallback<T, TFormatter>(T[] value, IBufferWriter<byte> bufferWriter)
            where TFormatter : struct, INinoFormatter<T> =>
            Serialize<T[], ArrayFormatter<T, TFormatter>>(value, bufferWriter);

        /// <summary>Reads a new fixed-block array without preparing a reusable reader or array slot.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static T[] DeserializeArray<T, TFormatter>(ReadOnlySpan<byte> data)
            where TFormatter : struct, INinoFormatter<T>
        {
            if (NinoLimits.Untrusted || RuntimeHelpers.IsReferenceOrContainsReferences<T>() ||
                (Unsafe.SizeOf<T>() > NinoElements.Amplification && NinoKind<T, TFormatter>.Heavy))
                return Deserialize<T[], ArrayFormatter<T, TFormatter>>(data);
            int size = NinoKind<T, TFormatter>.ArrayReadStride;
            if (size <= 0)
                return Deserialize<T[], ArrayFormatter<T, TFormatter>>(data);
            if (!BitConverter.IsLittleEndian)
                NinoThrow.BigEndianHost();
            return NinoRuns.ReadNewArray<T, TFormatter>(data, size);
        }

#endif

        // Another buffer writer: the regular call, out of line so the inlined fast path stays small.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SerializeOther<T>(in T value, IBufferWriter<byte> bufferWriter) =>
            NinoSerializer.Serialize(value, bufferWriter);

        /// <summary>
        /// <see cref="Serialize{T,TFormatter}(in T)"/> with a formatter that creates the writer
        /// (<see cref="INinoTopFormatter{T}"/>). The bytes are the same.
        /// </summary>
        // Inlined: the caller calls the out-of-line scratch write directly.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static byte[] SerializeTop<T, TFormatter>(in T value) where TFormatter : struct, INinoTopFormatter<T> =>
            NinoScratch.ToArray(value, default(TopWriter<T, TFormatter>));

        /// <summary>
        /// <see cref="Serialize{T,TFormatter}(in T, IBufferWriter{byte})"/> with a formatter that creates the writer
        /// (<see cref="INinoTopFormatter{T}"/>). The bytes are the same.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void SerializeTop<T, TFormatter>(in T value, IBufferWriter<byte> bufferWriter)
            where TFormatter : struct, INinoTopFormatter<T>
        {
            if (bufferWriter is NinoArrayBufferWriter nino)
                default(TFormatter).Write(value, nino);
            else
                SerializeOther(value, bufferWriter);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Serialize<T, TFormatter>(in T value, ref Writer writer)
            where TFormatter : struct, INinoFormatter<T> =>
            default(TFormatter).Serialize(value, ref writer);

        /// <summary>
        /// Writes a null class with a presence byte as a whole payload into <paramref name="buffer"/>: the byte alone,
        /// where a formatter's <see cref="INinoTopFormatter{T}.Write"/> finds the value null, without a writer (one
        /// created and flushed out of line took longer than v3's inlined null, 3.5 ns against 2.6 in
        /// v4.0.0-rc.10's NullableTest.NinoSerializeNullableObject).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteNull(NinoArrayBufferWriter buffer)
        {
            // Inlined, a null is a few instructions where its call alone took as many. The growth writes the byte as
            // well: an array and an index kept over it, or the reference a reservation returns, take registers that
            // the write of every value beside this null saves for its sake.
            var bytes = buffer.Buffer;
            int index = buffer.Index;
            if ((uint)index < (uint)bytes.Length)
            {
                bytes[index] = NinoWire.Null;
                buffer.Index = index + 1;
            }
            else
                GrowAndWriteNull(buffer);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void GrowAndWriteNull(NinoArrayBufferWriter buffer)
        {
            buffer.Grow(1);
            WriteNull(buffer);
        }

        /// <summary>
        /// Whether the payload <paramref name="data"/> is a null value (its presence byte 0), where a formatter's
        /// <see cref="INinoTopFormatter{T}.Read"/> returns null inline. A method, not the span's indexer in generated
        /// code: a .NET Framework build of the C# compiler reports the indexer's <c>ref readonly</c> as unsupported
        /// (CS0570).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool ReadsNull(ReadOnlySpan<byte> data) =>
            !data.IsEmpty && MemoryMarshal.GetReference(data) == NinoWire.Null;

        /// <summary>
        /// Writes <paramref name="value"/> as a whole payload into <paramref name="buffer"/>: a block without a writer,
        /// any other value with one.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write<T, TFormatter>(in T value, NinoArrayBufferWriter buffer)
            where TFormatter : struct, INinoFormatter<T> =>
            Write<T, TFormatter>(in value, buffer, RuntimeHelpers.IsReferenceOrContainsReferences<T>());

        /// <summary>
        /// <see cref="Write{T,TFormatter}(in T, NinoArrayBufferWriter)"/>, told by the caller whether a value holds
        /// references. As an argument a constant folds while .NET 8's JIT imports this, as the result of a call it does
        /// not, and the arm of the blocks took the inlining budget of a value with references. In code shared over
        /// classes nothing about <typeparamref name="T"/> is asked for then, which .NET 8 would not inline. Nino's own
        /// writes call this overload themselves: the public one in between is a level more of the 20 the JIT inlines
        /// at most, and a list of lists of strings reaches them.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void Write<T, TFormatter>(in T value, NinoArrayBufferWriter buffer, bool holdsReferences)
            where TFormatter : struct, INinoFormatter<T>
        {
            // Serialize takes a block by value, and that copy lives across the writer's growth, on the stack or in
            // registers every write saves. The kind is a field, which folds as the argument does: the size, a call,
            // left the other arm in, and the writer in memory on .NET 8. The type before it: ahead of time that test
            // drops the arm for a class, and the statics it names.
            if (!holdsReferences && typeof(T).IsValueType && NinoKind<T, TFormatter>.Kind == NinoElementKind.Block)
            {
                WriteFixed<T, TFormatter>(in value, buffer);
                return;
            }

            // Inlined, it lives in the caller's frame, where the JIT keeps it in registers if no call takes its
            // address.
            var writer = new Writer(buffer);
            default(TFormatter).Serialize(value, ref writer);
            writer.Flush();
            writer.ReleaseReferences();
        }

        /// <summary>
        /// <see cref="Write{T,TFormatter}(in T, NinoArrayBufferWriter)"/> of a sealed class whose body opens no class
        /// body, without a depth test: the writer is new, so no body is open around it
        /// (<see cref="INinoTopFormatter{T}.Write"/>).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteTop<T, TFormatter>(T value, NinoArrayBufferWriter buffer)
            where T : class
            where TFormatter : struct, INinoBodyFormatter<T>
        {
            var writer = new Writer(buffer);
            NinoObject.SerializeTop<T, TFormatter>(value, ref writer);
            writer.Flush();
            writer.ReleaseReferences();
        }

        /// <summary><see cref="WriteTop{T,TFormatter}"/> of a class whose bodies take the same bytes each.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteTopRaw<T, TFormatter>(T value, NinoArrayBufferWriter buffer)
            where T : class
            where TFormatter : struct, INinoRawBodyFormatter<T>
        {
            var writer = new Writer(buffer);
            NinoObject.SerializeTopRaw<T, TFormatter>(value, ref writer);
            writer.Flush();
        }

        // Compatibility entry points for older generated interceptors. The ordinary run selects prefetch.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static byte[] SerializePrefetched<T, TFormatter>(in T[] value)
            where TFormatter : struct, INinoFormatter<T> =>
            Serialize<T[], ArrayFormatter<T, TFormatter>>(value);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void SerializePrefetched<T, TFormatter>(in T[] value, IBufferWriter<byte> bufferWriter)
            where TFormatter : struct, INinoFormatter<T> =>
            Serialize<T[], ArrayFormatter<T, TFormatter>>(value, bufferWriter);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void DeserializePrefetched<T, TFormatter>(ReadOnlySpan<byte> data, ref T[] value)
            where TFormatter : struct, INinoFormatter<T> =>
            Deserialize<T[], ArrayFormatter<T, TFormatter>>(data, ref value);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static byte[] SerializePrefetched<T, TFormatter>(in List<T> value)
            where TFormatter : struct, INinoFormatter<T> =>
            Serialize<List<T>, ListFormatter<List<T>, T, TFormatter>>(value);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void SerializePrefetched<T, TFormatter>(in List<T> value, IBufferWriter<byte> bufferWriter)
            where TFormatter : struct, INinoFormatter<T> =>
            Serialize<List<T>, ListFormatter<List<T>, T, TFormatter>>(value, bufferWriter);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void DeserializePrefetched<T, TFormatter>(ReadOnlySpan<byte> data, ref List<T> value)
            where TFormatter : struct, INinoFormatter<T> =>
            Deserialize<List<T>, ListFormatter<List<T>, T, TFormatter>>(data, ref value);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static T Deserialize<T, TFormatter>(ReadOnlySpan<byte> data) where TFormatter : struct, INinoFormatter<T>
        {
            // NinoSettings.Untrusted: a constant once compiled, and its own path (NinoUntrusted).
            if (NinoLimits.Untrusted)
                return NinoUntrusted.Read<T, TFormatter>(data);
            var reader = new Reader(data);
            T value = default;
            default(TFormatter).Deserialize(ref reader, ref value);
            reader.ReleaseReferences();
            return value;
        }

#if NET8_0_OR_GREATER
        /// <summary>Reads a new nullable value that wraps a generated non-raw struct formatter.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static T? DeserializeNullable<T, TFormatter>(ReadOnlySpan<byte> data)
            where T : struct
            where TFormatter : struct, INinoFormatter<T>
        {
            if (NinoLimits.Untrusted)
                return NinoUntrusted.Read<T?, NullableFormatter<T, TFormatter>>(data);

            var reader = new Reader(data);
            if (!reader.ReadPresent())
                return null;

            T value = Deserialize<T, TFormatter>(ref reader);
            reader.ReleaseReferences();
            return value;
        }
#endif

        /// <summary>
        /// <see cref="Deserialize{T,TFormatter}(ReadOnlySpan{byte})"/> with a formatter that creates the reader
        /// (<see cref="INinoTopFormatter{T}.Read"/>).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static T DeserializeTop<T, TFormatter>(ReadOnlySpan<byte> data)
            where TFormatter : struct, INinoTopFormatter<T> =>
            NinoLimits.Untrusted ? NinoUntrusted.Read<T, TFormatter>(data) : default(TFormatter).Read(data);

        /// <summary>
        /// <see cref="Deserialize{T,TFormatter}(ReadOnlySpan{byte}, ref T)"/> of a sealed class whose body opens no
        /// class body, without a depth test: the reader is new, so no body is open around it.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void DeserializeTop<T, TFormatter>(ReadOnlySpan<byte> data, ref T value)
            where T : class
            where TFormatter : struct, INinoBodyFormatter<T>
        {
            if (NinoLimits.Untrusted)
                NinoUntrusted.Read<T, TFormatter>(data, ref value);
            else
                ReadTop<T, TFormatter>(data, ref value);
        }

        /// <summary>
        /// Reads a whole payload into a new value, as <see cref="DeserializeTop{T,TFormatter}(ReadOnlySpan{byte},ref T)"/>
        /// (<see cref="INinoTopFormatter{T}.Read"/>, whose callers tested <see cref="NinoSettings.Untrusted"/>).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static T ReadTop<T, TFormatter>(ReadOnlySpan<byte> data)
            where T : class
            where TFormatter : struct, INinoBodyFormatter<T>
        {
            T value = null;
            ReadTop<T, TFormatter>(data, ref value);
            return value;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ReadTop<T, TFormatter>(ReadOnlySpan<byte> data, ref T value)
            where T : class
            where TFormatter : struct, INinoBodyFormatter<T>
        {
            var reader = new Reader(data);
            NinoObject.DeserializeTop<T, TFormatter>(ref reader, ref value);
            reader.ReleaseReferences();
        }

        /// <summary>
        /// <see cref="NinoDeserializer.Deserialize{T}(ReadOnlySpan{byte})"/> of a value the generator found is copied
        /// as its raw bytes: a length check and a load. When that path is unavailable, small values use a stack
        /// local. Large values in untrusted mode return directly from the validated read.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static T DeserializeRaw<T>(ReadOnlySpan<byte> data)
        {
            // Keep the stack local in a separate method: Tier0 would reserve it for large T even on a dead branch.
            if (Unsafe.SizeOf<T>() <= MaxStackRawCopy)
                return DeserializeSmallRaw<T>(data);

            // Fold the mode check before the layout check. Combining them gives the trusted read a large
            // temporary return buffer even after the fallback is folded out.
            if (NinoLimits.Untrusted)
                return NinoUntrusted.Read<T>(data);

            ref byte source = ref MemoryMarshal.GetReference(data);
            if (!NinoRaw.IsRead<T>())
                source = ref DeserializeLargeRaw<T>(data);
            else if (data.Length < Unsafe.SizeOf<T>())
                NinoThrow.EndOfData();
            return NinoUnsafe.Read<T>(ref source);
        }

        private const int MaxStackRawCopy = 256;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static T DeserializeSmallRaw<T>(ReadOnlySpan<byte> data)
        {
            scoped ref byte source = ref MemoryMarshal.GetReference(data);
            T copy;
            if (!NinoRaw.IsRead<T>() || NinoLimits.Untrusted)
            {
                DeserializeOther(data, out copy);
                source = ref Unsafe.As<T, byte>(ref copy);
            }
            else if (data.Length < Unsafe.SizeOf<T>())
                NinoThrow.EndOfData();
            return NinoUnsafe.Read<T>(ref source);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void DeserializeOther<T>(ReadOnlySpan<byte> data, out T value) =>
            value = NinoDeserializer.Deserialize<T>(data);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ref byte DeserializeLargeRaw<T>(ReadOnlySpan<byte> data)
        {
            var copy = new T[1];
            copy[0] = NinoDeserializer.Deserialize<T>(data);
            return ref Unsafe.As<T, byte>(ref copy[0]);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Deserialize<T, TFormatter>(ReadOnlySpan<byte> data, ref T value)
            where TFormatter : struct, INinoFormatter<T>
        {
            if (NinoLimits.Untrusted)
            {
                NinoUntrusted.Read<T, TFormatter>(data, ref value);
                return;
            }

            var reader = new Reader(data);
            default(TFormatter).Deserialize(ref reader, ref value);
            reader.ReleaseReferences();
        }

        // The ReadOnlySequence<byte> forms of the reads above: one segment is read in place, several are copied once
        // into a pooled array out of line (NinoSequences), so the inlined part is the span call and one branch.

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static T Deserialize<T, TFormatter>(in ReadOnlySequence<byte> data)
            where TFormatter : struct, INinoFormatter<T> =>
            data.IsSingleSegment ? Deserialize<T, TFormatter>(data.First.Span) : DeserializeSegments<T, TFormatter>(data);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static T DeserializeTop<T, TFormatter>(in ReadOnlySequence<byte> data)
            where TFormatter : struct, INinoTopFormatter<T> =>
            data.IsSingleSegment ? DeserializeTop<T, TFormatter>(data.First.Span) : DeserializeSegments<T, TFormatter>(data);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Deserialize<T, TFormatter>(in ReadOnlySequence<byte> data, ref T value)
            where TFormatter : struct, INinoFormatter<T>
        {
            if (data.IsSingleSegment)
                Deserialize<T, TFormatter>(data.First.Span, ref value);
            else
                DeserializeSegments<T, TFormatter>(data, ref value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void DeserializePrefetched<T, TFormatter>(in ReadOnlySequence<byte> data, ref T[] value)
            where TFormatter : struct, INinoFormatter<T>
        {
            if (data.IsSingleSegment)
                DeserializePrefetched<T, TFormatter>(data.First.Span, ref value);
            else
                DeserializeSegments<T[], ArrayFormatter<T, TFormatter>>(data, ref value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void DeserializePrefetched<T, TFormatter>(in ReadOnlySequence<byte> data, ref List<T> value)
            where TFormatter : struct, INinoFormatter<T>
        {
            if (data.IsSingleSegment)
                DeserializePrefetched<T, TFormatter>(data.First.Span, ref value);
            else
#if NET8_0_OR_GREATER
                DeserializeSegments<List<T>, ListFormatter<T, TFormatter>>(data, ref value);
#else
                DeserializeSegments<List<T>, ListFormatter<List<T>, T, TFormatter>>(data, ref value);
#endif
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static T DeserializeSegments<T, TFormatter>(in ReadOnlySequence<byte> data)
            where TFormatter : struct, INinoFormatter<T>
        {
            T value = default;
            DeserializeSegments<T, TFormatter>(data, ref value);
            return value;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void DeserializeSegments<T, TFormatter>(in ReadOnlySequence<byte> data, ref T value)
            where TFormatter : struct, INinoFormatter<T>
        {
            long length = data.Length;
            if (length <= NinoSequences.StackBytes)
            {
                Span<byte> stack = stackalloc byte[NinoSequences.StackBytes];
                stack = stack.Slice(0, (int)length);
                NinoSequences.CopySegments(data, stack);
                Deserialize<T, TFormatter>(stack, ref value);
                return;
            }

            byte[] rented = NinoSequences.Rent(data, length);
            try
            {
                Deserialize<T, TFormatter>(new ReadOnlySpan<byte>(rented, 0, (int)length), ref value);
            }
            finally
            {
                NinoSequences.Return(rented);
            }
        }

        // The Stream forms of the writes and reads above: the I/O is NinoStreams' (shared with the regular calls), out
        // of line; what the interceptor inlines is the call, with the writer or reader struct that names the formatter.
        // The asynchronous forms keep their state machines there too.

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Serialize<T, TFormatter>(in T value, Stream stream)
            where TFormatter : struct, INinoFormatter<T> =>
            NinoStreams.Write(value, default(DirectWriter<T, TFormatter>), stream);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void SerializeTop<T, TFormatter>(in T value, Stream stream)
            where TFormatter : struct, INinoTopFormatter<T> =>
            NinoStreams.Write(value, default(TopWriter<T, TFormatter>), stream);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void SerializePrefetched<T, TFormatter>(in T[] value, Stream stream)
            where TFormatter : struct, INinoFormatter<T> =>
            Serialize<T[], ArrayFormatter<T, TFormatter>>(value, stream);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void SerializePrefetched<T, TFormatter>(in List<T> value, Stream stream)
            where TFormatter : struct, INinoFormatter<T> =>
            Serialize<List<T>, ListFormatter<List<T>, T, TFormatter>>(value, stream);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static T Deserialize<T, TFormatter>(Stream stream) where TFormatter : struct, INinoFormatter<T>
        {
            T value = default;
            NinoStreams.Read(stream, ref value, default(DirectReader<T, TFormatter>));
            return value;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static T DeserializeTop<T, TFormatter>(Stream stream) where TFormatter : struct, INinoTopFormatter<T>
        {
            T value = default;
            NinoStreams.Read(stream, ref value, default(TopReader<T, TFormatter>));
            return value;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Deserialize<T, TFormatter>(Stream stream, ref T value)
            where TFormatter : struct, INinoFormatter<T> =>
            NinoStreams.Read(stream, ref value, default(DirectReader<T, TFormatter>));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void DeserializePrefetched<T, TFormatter>(Stream stream, ref T[] value)
            where TFormatter : struct, INinoFormatter<T> =>
            Deserialize<T[], ArrayFormatter<T, TFormatter>>(stream, ref value);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void DeserializePrefetched<T, TFormatter>(Stream stream, ref List<T> value)
            where TFormatter : struct, INinoFormatter<T> =>
            Deserialize<List<T>, ListFormatter<List<T>, T, TFormatter>>(stream, ref value);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ValueTask SerializeAsync<T, TFormatter>(T value, Stream stream,
            CancellationToken cancellationToken = default)
            where TFormatter : struct, INinoFormatter<T> =>
            NinoStreams.WriteAsync(value, default(DirectWriter<T, TFormatter>), stream, cancellationToken);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ValueTask<T> DeserializeAsync<T, TFormatter>(Stream stream,
            CancellationToken cancellationToken = default)
            where TFormatter : struct, INinoFormatter<T> =>
            NinoStreams.ReadAsync<T, DirectReader<T, TFormatter>>(stream, default, cancellationToken);

        /// <summary>Reads with <typeparamref name="TFormatter"/> (<see cref="NinoStreams"/>).</summary>
        private readonly struct DirectReader<T, TFormatter> : INinoStreamReader<T>
            where TFormatter : struct, INinoFormatter<T>
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Read(ReadOnlySpan<byte> data, ref T value) => Deserialize<T, TFormatter>(data, ref value);
        }

        /// <summary>Reads a new value with <typeparamref name="TFormatter"/>, which creates the reader (<see cref="NinoStreams"/>).</summary>
        private readonly struct TopReader<T, TFormatter> : INinoStreamReader<T>
            where TFormatter : struct, INinoTopFormatter<T>
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Read(ReadOnlySpan<byte> data, ref T value) => value = DeserializeTop<T, TFormatter>(data);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Deserialize<T, TFormatter>(ref Reader reader, ref T value)
            where TFormatter : struct, INinoFormatter<T> =>
            default(TFormatter).Deserialize(ref reader, ref value);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static T Deserialize<T, TFormatter>(ref Reader reader) where TFormatter : struct, INinoFormatter<T>
        {
            T value = default;
            Deserialize<T, TFormatter>(ref reader, ref value);
            return value;
        }
    }
}
