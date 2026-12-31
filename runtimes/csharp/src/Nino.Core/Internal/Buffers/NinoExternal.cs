using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core.CompilerServices;

namespace Nino.Core.Internal
{
    /// <summary>
    /// The way into a buffer writer that is not Nino's own for a value whose size is known before it is written (#267):
    /// one span of that size, the value written into it, then <c>Advance</c>. Every method returns false, with nothing
    /// written, where it cannot, and <see cref="NinoScratch"/> writes the value and copies it out.
    /// </summary>
    /// <remarks>
    /// The span is the caller's memory: longer than asked for (the rest is left alone), shorter (scratch hands the
    /// bytes over in chunks), or over the elements themselves, which are therefore read before the lengths in front of
    /// them are written. <c>GetSpan</c> is the caller's code: the elements and their count are taken before it runs,
    /// and <c>Advance</c> comes last, so that a call that throws leaves the buffer writer where it was.
    /// Through the element kernels, which take an address, and not a <see cref="Writer"/>: that one measures its
    /// position, its patches and its growth from the array of a <see cref="NinoArrayBufferWriter"/>, and over a
    /// borrowed span would cost every write to that array a test.
    /// </remarks>
    internal static class NinoExternal
    {
        /// <summary>Writes <paramref name="value"/> as its formatter knows its size: a collection by its elements
        /// (<see cref="INinoFormatter{T}.TryWriteExternal"/>), a value of a fixed size, or one that tells its
        /// size.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryWrite<T, TFormatter>(T value, IBufferWriter<byte> buffer)
            where TFormatter : struct, INinoFormatter<T>
        {
            if (NinoKind<TFormatter>.ExternalWrite)
                return default(TFormatter).TryWriteExternal(value, buffer);
            // A block's (a constant -1 for a class, without a lookup in shared code): a class of a fixed size has a
            // wrapper of its own, which calls TryWriteFixed.
            int size = NinoBlockCollections.FixedSize<T, TFormatter>();
            return size >= 0
                ? TryWriteFixed<T, TFormatter>(value, size, buffer)
                : NinoKind<TFormatter>.SizedWrite &&
                  TryWriteSized<T, TFormatter>(value, default(TFormatter).Size(value), buffer);
        }

        /// <summary>Writes a value of <paramref name="size"/> bytes, its formatter's
        /// <see cref="INinoFormatter{T}.FixedSize"/> (-1: false); a null one is its presence byte alone.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryWriteFixed<T, TFormatter>(T value, int size, IBufferWriter<byte> buffer)
            where TFormatter : struct, INinoFormatter<T>
        {
            if (size < 0)
                return false;
            bool absent = NinoUnsafe.IsNull(value);
            if (!TryGetSpan(buffer, absent ? 1 : size, out var destination))
                return false;
            if (absent)
                MemoryMarshal.GetReference(destination) = NinoWire.Null;
            else
                default(TFormatter).WriteFixed(in value, ref MemoryMarshal.GetReference(destination));
            buffer.Advance(destination.Length);
            return true;
        }

        /// <summary>Writes a value of <paramref name="size"/> bytes, its formatter's
        /// <see cref="INinoFormatter{T}.Size"/> for it (-1: false).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryWriteSized<T, TFormatter>(T value, int size, IBufferWriter<byte> buffer)
            where TFormatter : struct, INinoFormatter<T>
        {
            if (size < 0 || !TryGetSpan(buffer, size, out var destination))
                return false;
            default(TFormatter).WriteSized(value, ref MemoryMarshal.GetReference(destination));
            buffer.Advance(destination.Length);
            return true;
        }

        /// <summary>Writes a collection's count (the null length when <paramref name="isNull"/>) and its elements,
        /// where they are written as one block.</summary>
        public static bool TryWriteCounted<T, TFormatter>(scoped ReadOnlySpan<T> elements, bool isNull,
            IBufferWriter<byte> buffer) where TFormatter : struct, INinoFormatter<T>
        {
            // One value for the length and for null: scratch may still have to write the collection after GetSpan, so
            // whatever this holds across that call takes a register from it.
            int count = isNull ? NinoWire.NullLength : elements.Length;
            if (!TryWriteElements<T, TFormatter>(ref MemoryMarshal.GetReference(elements), count, NinoWire.LengthSize,
                    buffer, out var destination))
                return false;
            NinoUnsafe.Write(ref MemoryMarshal.GetReference(destination), count);
            buffer.Advance(destination.Length);
            return true;
        }

        /// <summary><see cref="TryWriteCounted{T,TFormatter}"/> of a list, or null.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryWriteList<T, TFormatter>(List<T> value, IBufferWriter<byte> buffer)
            where TFormatter : struct, INinoFormatter<T> =>
            NinoKind.Stride<T, TFormatter>() > 0 &&
            TryWriteCounted<T, TFormatter>(value == null ? default : ListAccess.AsSpan<T>(value), value == null,
                buffer);

        /// <summary><see cref="TryWriteCounted{T,TFormatter}"/> of memory over an array: a <c>MemoryManager</c> could
        /// release the elements while the buffer writer's code runs.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryWriteMemory<T, TFormatter>(ReadOnlyMemory<T> value, IBufferWriter<byte> buffer)
            where TFormatter : struct, INinoFormatter<T> =>
            NinoKind.Stride<T, TFormatter>() > 0 &&
            !MemoryMarshal.TryGetMemoryManager<T, MemoryManager<T>>(value, out _) &&
            MemoryMarshal.TryGetArray(value, out var segment) &&
            TryWriteCounted<T, TFormatter>(segment.AsSpan(), isNull: false, buffer);

        /// <summary>
        /// Writes the <paramref name="count"/> elements from <paramref name="first"/> on (none, and nothing is read,
        /// for 0 and the null length) behind the <paramref name="header"/> bytes of their lengths, where they are
        /// written as one block (<see cref="NinoKind.Stride{T,TFormatter}"/>). The caller writes the lengths into
        /// <paramref name="destination"/>, then advances by its length.
        /// </summary>
        public static bool TryWriteElements<T, TFormatter>(scoped ref T first, int count, int header,
            IBufferWriter<byte> buffer, out Span<byte> destination) where TFormatter : struct, INinoFormatter<T>
        {
            // This test and the one of the raw kind below are written out, so that the JIT folds them while it imports
            // this method: behind NinoKind.Stride and in WriteBlock (inlined calls) the arms of the other kinds took
            // the caller's inlining budget, and the count and the Advance after a short raw array stayed calls.
            if (RuntimeHelpers.IsReferenceOrContainsReferences<T>() || NinoKind<T, TFormatter>.Stride <= 0)
            {
                destination = default;
                return false;
            }

            int stride = NinoKind<T, TFormatter>.Stride;
            if (!TryGetSpan(buffer, header + (long)Math.Max(count, 0) * stride, out destination))
                return false;
            if (count <= 0)
                return true;
            ref byte block = ref Unsafe.Add(ref MemoryMarshal.GetReference(destination), header);
            // Written in place, an element could be read after its bytes were overwritten.
            nint distance = Unsafe.ByteOffset(ref Unsafe.As<T, byte>(ref first), ref block);
            if (distance > -(nint)count * stride && distance < (nint)count * Unsafe.SizeOf<T>())
                return false;
            if (NinoKind<T, TFormatter>.Kind == NinoElementKind.Raw)
                NinoLayout<T>.CopyToWire(ref block, ref Unsafe.As<T, byte>(ref first), count);
            else
                NinoElements.WriteBlock<T, TFormatter>(ref block, ref first, count);
            return true;
        }

        /// <summary>A span of exactly <paramref name="size"/> bytes; false where the buffer writer hands out less,
        /// where no array holds as many, and on a big-endian host, which the scratch write rejects.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryGetSpan(IBufferWriter<byte> buffer, long size, out Span<byte> destination)
        {
            destination = default;
            if (!BitConverter.IsLittleEndian || size > int.MaxValue)
                return false;
            var span = buffer.GetSpan((int)size);
            if (span.Length < (int)size)
                return false;
            destination = MemoryMarshal.CreateSpan(ref MemoryMarshal.GetReference(span), (int)size);
            return true;
        }
    }
}
