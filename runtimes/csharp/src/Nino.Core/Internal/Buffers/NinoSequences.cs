using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core.CompilerServices;

namespace Nino.Core.Internal
{
    /// <summary>
    /// The contiguous copy of a <see cref="ReadOnlySequence{T}"/> of several segments, which the sequence overloads of
    /// <see cref="NinoDeserializer"/> and <c>NinoDirect</c> read from (one segment is read in place, with no copy).
    /// </summary>
    internal static class NinoSequences
    {
        /// <summary>
        /// Data up to this many bytes is copied to the stack instead (the module skips zeroing locals), saving the
        /// pool's rent and return on the small messages pipes most often split.
        /// </summary>
        public const int StackBytes = 1024;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool HasTwoSegments(in ReadOnlySequence<byte> data) =>
            data.Start.GetObject() is ReadOnlySequenceSegment<byte> first &&
            ReferenceEquals(first.Next, data.End.GetObject());

        /// <summary>Reads a complete raw array whose header and payload fit in two segments.</summary>
        public static bool TryReadRawArray(in ReadOnlySequence<byte> data, long length, INinoRawArrayFormatter formatter,
            ref Array value)
        {
            var position = data.Start;
            if (!data.TryGet(ref position, out var first))
                return false;
            if (first.Length < NinoWire.LengthSize)
                return TryReadSplitArray(data, position, first, length, formatter, ref value);
            if (!data.TryGet(ref position, out var second) || position.GetObject() != null ||
                (long)first.Length + second.Length != length)
                return false;
            var prefix = first.Span;
            int count = NinoUnsafe.Read<int>(ref MemoryMarshal.GetReference(prefix));
            if (!FitsRawArray(count, formatter.ElementSize, length))
                return false;

            return formatter.TryReadSegments(prefix.Slice(NinoWire.LengthSize), second.Span, count, ref value);
        }

        private static bool FitsRawArray(int count, int size, long length) =>
            count > 0 && length <= int.MaxValue && (long)count * size + NinoWire.LengthSize == length &&
            !NinoLimits.TooLong(count);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool TryReadSplitArray(in ReadOnlySequence<byte> data, SequencePosition position,
            ReadOnlyMemory<byte> first, long length, INinoRawArrayFormatter formatter, ref Array value)
        {
            if (length < NinoWire.LengthSize || !data.TryGet(ref position, out var second) ||
                position.GetObject() != null || (long)first.Length + second.Length != length)
                return false;

            var right = second.Span;
            int rest = NinoWire.LengthSize - first.Length;
            var left = first.Span;
            // The two spans were checked to contain the full header. Bytes through references, not left[i]: Mono 6.8's
            // ReadOnlySpan indexer lacks the modreq netstandard2.1 compiles its calls with.
            ref byte l = ref MemoryMarshal.GetReference(left);
            ref byte r = ref MemoryMarshal.GetReference(right);
            int count = first.Length switch
            {
                0 => BinaryPrimitives.ReadInt32LittleEndian(right),
                1 => l | BinaryPrimitives.ReadUInt16LittleEndian(right) << 8 | Unsafe.Add(ref r, 2) << 24,
                2 => BinaryPrimitives.ReadUInt16LittleEndian(left) | BinaryPrimitives.ReadUInt16LittleEndian(right) << 16,
                _ => BinaryPrimitives.ReadUInt16LittleEndian(left) | Unsafe.Add(ref l, 2) << 16 | r << 24,
            };
            if (!BitConverter.IsLittleEndian)
                count = BinaryPrimitives.ReverseEndianness(count);
            if (!FitsRawArray(count, formatter.ElementSize, length))
                return false;

            return formatter.TryReadSegments(default, right.Slice(rest), count, ref value);
        }

        /// <summary>
        /// Copies <paramref name="data"/> into an array rented from the shared pool, <paramref name="length"/> bytes
        /// long; give it back with <see cref="Return"/> once read. Nothing a read creates keeps a reference to its
        /// input, so the array can go back as soon as the read returns.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static byte[] Rent(in ReadOnlySequence<byte> data, long length)
        {
            // A span holds at most int.MaxValue bytes; the data is already in memory, so the copy is in proportion.
            if (length > int.MaxValue)
                throw new ArgumentException("Nino: data longer than int.MaxValue bytes.", nameof(data));
            byte[] rented = ArrayPool<byte>.Shared.Rent((int)length);
            try
            {
                CopySegments(data, rented.AsSpan(0, (int)length));
                return rented;
            }
            catch
            {
                Return(rented);
                throw;
            }
        }

        /// <summary>Copies a segmented sequence into a destination sized for its reported length.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void CopySegments(in ReadOnlySequence<byte> data, Span<byte> destination)
        {
            var position = data.Start;
            while (data.TryGet(ref position, out var segment))
            {
                var span = segment.Span;
                if (!span.IsEmpty)
                {
                    // A custom segment's links can supply more bytes than its RunningIndex reports, too.
                    if (span.Length > destination.Length)
                        InvalidLength();
                    if (span.Overlaps(destination))
                        span.CopyTo(destination);
                    else
                        NinoUnsafe.Copy(ref MemoryMarshal.GetReference(destination), ref MemoryMarshal.GetReference(span),
                            (uint)span.Length);
                    destination = destination.Slice(span.Length);
                }
            }

            // A custom segment's RunningIndex can report more bytes than its links supply.
            if (!destination.IsEmpty)
                InvalidLength();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void InvalidLength() => throw new ArgumentException("Nino: inconsistent sequence length.", "data");

        public static void Return(byte[] rented) => ArrayPool<byte>.Shared.Return(rented);
    }
}
