using System;
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core.CompilerServices;
using Nino.Core.Internal;

namespace Nino.Core
{
    /// <summary>Unmanaged <c>T[]</c>: length (-1 = null), then one block copy.</summary>
    [NinoFormatterTraits(FormatterTraits.Flat | FormatterTraits.PreservesReadContext)]
    public struct UnmanagedArrayFormatter<[NinoRaw] T> : INinoFormatter<T[]>, INinoRawArrayFormatter where T : unmanaged
    {
        // Elements with a non-canonical layout take the formatter path, which converts them.
        int INinoRawArrayFormatter.ElementSize => NinoLayout<T>.IsCanonical ? Unsafe.SizeOf<T>() : 0;

        // The top-level calls reach these through a static readonly field of their exact type, so they are inlined
        // there with Unsafe.SizeOf<T>() a constant: no multiplication by a loaded size, no overflow branches.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        void INinoRawArrayFormatter.Write(NinoArrayBufferWriter buffer, Array array)
        {
            var values = Unsafe.As<T[]>(array);
            int length = values.Length;
            NinoLayout<T>.WriteLengthPrefixed(ref buffer.Reserve(WireSize(length)),
                ref Unsafe.As<T, byte>(ref NinoUnsafe.GetArrayDataReference(values)), length);
        }

        void INinoRawArrayFormatter.WriteTo(IBufferWriter<byte> buffer, Array array)
        {
            var values = Unsafe.As<T[]>(array);
            int length = values.Length;
            WriteRawTo(buffer, values, length, WireSize(length));
        }

        internal static void WriteRawTo(IBufferWriter<byte> buffer, ReadOnlySpan<T> values, int length, int size)
        {
            var source = MemoryMarshal.CreateReadOnlySpan(
                ref Unsafe.As<T, byte>(ref MemoryMarshal.GetReference(values)), size - NinoWire.LengthSize);
            NinoLayout<T>.WriteRawExternal(buffer, source, length, size);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        byte[] INinoRawArrayFormatter.Serialize(Array array)
        {
            var values = Unsafe.As<T[]>(array);
            int length = values.Length;
            // Every byte is written below.
            var bytes = NinoUnsafe.AllocateUninitializedArray<byte>(WireSize(length));
            ref byte destination = ref NinoUnsafe.GetArrayDataReference(bytes);
            ref byte source = ref Unsafe.As<T, byte>(ref NinoUnsafe.GetArrayDataReference(values));
#if NET8_0_OR_GREATER
            if (Unsafe.SizeOf<T>() == 1 && !NinoLayout<T>.HasPadding && NinoUnsafe.IsArm64Short((uint)length))
            {
                NinoUnsafe.Write(ref destination, length);
                NinoUnsafe.CopyArm64Short(ref Unsafe.Add(ref destination, NinoWire.LengthSize), ref source,
                    (uint)length);
            }
            else
#endif
                NinoLayout<T>.WriteLengthPrefixed(ref destination, ref source, length);
            return bytes;
        }

        /// <summary>
        /// Whether a length read as it is (-1 for null included) is past <see cref="NinoSettings.MaxCollectionLength"/>:
        /// -1 is then too, and takes the cold path that tells null from invalid.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TooLong(int length) =>
            NinoLimits.LengthCapped && (uint)length > (uint)NinoLimits.MaxCollectionLength;

        /// <summary>The length prefix and <paramref name="length"/> elements, in bytes.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int WireSize(int length)
        {
            // In 64 bits: cannot overflow; one compare rejects what does not fit an array.
            ulong size = NinoWire.LengthSize + (ulong)(uint)length * (uint)Unsafe.SizeOf<T>();
            if (size > int.MaxValue)
                NinoThrow.TooLarge();
            return (int)size;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        Array INinoRawArrayFormatter.Read(ReadOnlySpan<byte> data, Array existing)
        {
            // A new array (NinoDeserializer.Deserialize<T[]>(data) passes null, a constant once inlined): no slot
            // to reuse, so no local whose address reaches the recycler and stays in memory. Values Nino checks take
            // the reader's checked copy (Deserialize), into a new array checked while copied.
            if (existing == null && NinoLayout<T>.CopiesAsIs)
                return ReadNew(data);
            var reader = new Reader(data);
            var value = Unsafe.As<T[]>(existing);
            Deserialize(ref reader, ref value);
            return value;
        }

        bool INinoRawArrayFormatter.TryReadSegments(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right, int count,
            ref Array existing)
        {
            if (!NinoLayout<T>.CopiesAsIs)
                return false;

            var array = Unsafe.As<T[]>(existing);
            if (array == null || array.Length != count)
            {
                // Recycling can mutate the original input. The regular path snapshots it first.
                if (array != null && (NinoRecycler<T>.MayRecycle || NinoRecycler<T[]>.MayRecycle))
                    return false;
                array = NinoUnsafe.NewArray<T>(count, uninitialized: true);
            }

            ref byte destination = ref Unsafe.As<T, byte>(ref NinoUnsafe.GetArrayDataReference(array));
            if (ReferenceEquals(array, existing))
            {
                var bytes = MemoryMarshal.CreateSpan(ref destination, left.Length + right.Length);
                if (left.Overlaps(bytes) || right.Overlaps(bytes))
                    return false;
            }

            NinoUnsafe.CopyToNew(ref destination, ref MemoryMarshal.GetReference(left), (uint)left.Length);
            NinoUnsafe.CopyToNew(ref Unsafe.Add(ref destination, left.Length), ref MemoryMarshal.GetReference(right),
                (uint)right.Length);
            existing = array;
            return true;
        }

        /// <summary>The bytes of <see cref="Deserialize"/>, into a new array (null for null).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static T[] ReadNew(ReadOnlySpan<byte> data)
        {
            if (data.Length < NinoWire.LengthSize)
                NinoThrow.EndOfData();
            ref byte start = ref MemoryMarshal.GetReference(data);
            int length = NinoUnsafe.Read<int>(ref start);
            ulong bytes = (ulong)(uint)length * (uint)Unsafe.SizeOf<T>();
            if (bytes > (uint)(data.Length - NinoWire.LengthSize) || TooLong(length))
            {
                if (length != NinoWire.NullLength)
                    NinoThrow.InvalidLength(length);
                return null;
            }

            var array = NinoUnsafe.NewArray<T>(length, uninitialized: true);
            ref byte target = ref Unsafe.As<T, byte>(ref NinoUnsafe.GetArrayDataReference(array));
            NinoPayload.ReadRaw<T>(ref target, ref Unsafe.Add(ref start, NinoWire.LengthSize), length, fresh: true,
                mayOverlap: false);
            return array;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Serialize(T[] value, ref Writer writer) => writer.Write(value);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Deserialize(ref Reader reader, ref T[] value)
        {
            // Also bools, checked there (NinoLayout<T>.CopiesAsIs).
            if (!NinoLayout<T>.CopiesAsIs)
            {
                if (reader.TryReadLengthOrDiscard(ref value, NinoLayout<T>.Size, out int count))
                {
                    var current = value;
                    var filled = DeserializeConverted(current, count, ref reader);
                    NinoElements.Publish(ref value, current, filled);
                }
                return;
            }

            NinoRawArray.Read<T, UnmanagedFormatter<T>>(ref reader, ref value);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static T[] DeserializeConverted(T[] current, int length, ref Reader reader)
        {
            // Bools and Untrusted mode's values are checked by the read: a new array takes the slot once filled, so
            // its values are checked while they are copied.
            var array = NinoElements.NewOrSame(current, length);
            reader.ReadUnmanagedRaw(array.AsSpan(), fresh: array != current);
            return array;
        }
    }

    /// <summary>Reads a canonical raw array that needs no data checks beyond its length.</summary>
    internal static class NinoRawArray
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void Read<T, TFormatter>(ref Reader reader, ref T[] value)
            where TFormatter : struct, INinoFormatter<T>
        {
            // One bounds check for the count and the elements: a negative count (null, or invalid) is a huge
            // unsigned size and takes the cold path.
            int length = reader.UnsafeRead<int>();
            ulong bytes = (ulong)(uint)length * (uint)Unsafe.SizeOf<T>();
            if (bytes > (uint)reader.Remaining ||
                (NinoLimits.LengthCapped && (uint)length > (uint)NinoLimits.MaxCollectionLength))
            {
                if (length != NinoWire.NullLength)
                    NinoThrow.InvalidLength(length);
                NinoRecycler.Discard(ref value);
                return;
            }

            var array = NinoElements.EnsureLength<T, TFormatter>(ref value, length, uninitialized: true);
            ref byte destination = ref Unsafe.As<T, byte>(ref NinoUnsafe.GetArrayDataReference(array));
            ref byte source = ref reader.UnsafeAdvance((int)bytes);
            NinoUnsafe.CopyElements(ref destination, ref source, (uint)bytes, mayOverlap: false);
        }

    }
}
