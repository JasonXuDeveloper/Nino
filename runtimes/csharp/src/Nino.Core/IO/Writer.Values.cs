using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core.CompilerServices;
using Nino.Core.Internal;

namespace Nino.Core
{
    // Unmanaged values, lengths, presence, raw bytes and element reservations; the cursor is in Writer.cs.
    public ref partial struct Writer
    {
        /// <summary>Writes an unmanaged value. <typeparamref name="T"/> must not contain references.</summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void UnsafeWrite<T>(T value)
        {
            NinoUnsafe.Write(ref Reserve(Unsafe.SizeOf<T>()), value);
        }

        /// <summary>
        /// Writes an unmanaged value in its canonical layout (padding cleared, converted on runtimes that lay the
        /// type out differently). <typeparamref name="T"/> must not contain references.
        /// </summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void WriteValue<T>(in T value) => NinoLayout<T>.Write(ref Reserve(NinoLayout<T>.Size), in value);

        /// <summary>Writes an unmanaged value.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Write<T>(in T value) where T : unmanaged => WriteValue(in value);

        /// <summary>Writes a nullable unmanaged value: a presence byte, then the value if present.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Write<T>(T? value) where T : unmanaged => WriteNullableRaw(value);

        /// <summary>
        /// <see cref="Write{T}(T?)"/> of a value whose memory is its wire layout (unmanaged values, raw structs): the
        /// presence byte and the value in one reservation.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void WriteNullableRaw<T>(T? value) where T : struct
        {
            EnsureLayout<T>();
            if (!value.HasValue)
            {
                UnsafeWrite(NinoWire.Null);
                return;
            }

            ref byte dst = ref Reserve(1 + NinoLayout<T>.Size);
#if NET8_0_OR_GREATER
            if (NullableWords<T>.Writes)
            {
                NullableWords<T>.Write(ref dst, in value);
                return;
            }
#endif
            dst = NinoWire.NotNull;
#if NET8_0_OR_GREATER
            // Pass the nullable's value directly to the layout writer, which takes it by readonly reference.
            NinoLayout<T>.Write(ref Unsafe.Add(ref dst, 1), in Nullable.GetValueRefOrDefaultRef(in value));
#else
            NinoLayout<T>.Write(ref Unsafe.Add(ref dst, 1), value.GetValueOrDefault());
#endif
        }

        /// <summary>
        /// Writes a raw nullable member <paramref name="at"/> bytes after a detached cursor, where its presence byte
        /// and its value have room; returns whether it has one. The caller's constant offsets count the presence byte,
        /// and only a value moves its cursor: a null leaves nothing to add.
        /// </summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool WriteCursorNullableRaw<T>(ref byte cursor, int at, in T? value) where T : struct
        {
            EnsureLayout<T>();
            bool present = value.HasValue;
            Unsafe.Add(ref cursor, at) = present ? NinoWire.NotNull : NinoWire.Null;
            if (present)
                NinoLayout<T>.Write(ref Unsafe.Add(ref cursor, at + 1), value.GetValueOrDefault());
            return present;
        }

        /// <summary>
        /// Has <typeparamref name="T"/>'s layout known before the first value. Code compiled while every value was null
        /// had no layout to fold, and computed the whole of it at each later value: five times the time of a write.
        /// Only .NET compiles so.
        /// </summary>
        [Conditional("NET8_0_OR_GREATER")]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void EnsureLayout<T>() => _ = NinoLayout<T>.IsCanonical;

        /// <summary>Writes a collection length; use -1 for null.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void WriteLength(int length) => UnsafeWrite(length);

        /// <summary>Writes the null collection marker (-1).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void WriteNullLength() => UnsafeWrite(NinoWire.NullLength);

        /// <summary>
        /// Writes the null collection marker when <paramref name="value"/> is null, and returns whether it did: the
        /// prologue of the formatters of collections, whose length follows otherwise.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TryWriteNullLength(object value)
        {
            if (value != null)
                return false;
            UnsafeWrite(NinoWire.NullLength);
            return true;
        }

        /// <summary>
        /// Writes the presence byte of a sealed class (or tuple), and returns whether <paramref name="value"/> is
        /// present: its body follows then.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool WritePresence(object value)
        {
            if (value == null)
            {
                UnsafeWrite(NinoWire.Null);
                return false;
            }

            UnsafeWrite(NinoWire.NotNull);
            return true;
        }

        /// <summary>Writes raw bytes without a length prefix.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void WriteRaw(ReadOnlySpan<byte> bytes)
        {
            if (bytes.IsEmpty)
                return;
            NinoUnsafe.Copy(ref Reserve(bytes.Length), ref MemoryMarshal.GetReference(bytes), (uint)bytes.Length);
        }

        /// <summary>Writes the elements of an unmanaged span as one block, without a length prefix.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void WriteUnmanagedRaw<T>(ReadOnlySpan<T> values) where T : unmanaged
        {
            if (!NinoLayout<T>.IsCanonical)
            {
#if !NET8_0_OR_GREATER
                if (values.Length >= NinoKernelHook.MinBlocks && NinoLayout<T>.CanPermuteNullable)
                {
                    WriteConvertedNullableRun(values);
                    return;
                }
#endif
                // Not foreach or values[i]: Mono 6.8's ReadOnlySpan indexer lacks the modreq netstandard2.1 compiles
                // its calls with (MissingMethodException; the platforms skill, Mono).
                ref T item = ref MemoryMarshal.GetReference(values);
                for (int i = 0; i < values.Length; i++)
                    WriteValue(Unsafe.Add(ref item, i));
                return;
            }

            if (values.IsEmpty)
                return;
            NinoLayout<T>.CopyToWire(ref ReserveElements(values.Length, Unsafe.SizeOf<T>()),
                ref Unsafe.As<T, byte>(ref MemoryMarshal.GetReference(values)), values.Length);
        }

#if !NET8_0_OR_GREATER
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void WriteConvertedNullableRun<T>(ReadOnlySpan<T> values) where T : unmanaged
        {
            int stride = NinoLayout<T>.WireSize;
            ref byte destination = ref ReserveElements(values.Length, stride);
            ref T first = ref MemoryMarshal.GetReference(values);
            if (NinoLayout<T>.TryPermuteNullable(ref Unsafe.As<T, byte>(ref first), ref destination,
                    values.Length, toWire: true))
                return;

            for (int i = 0; i < values.Length; i++)
                NinoLayout<T>.Write(ref Unsafe.Add(ref destination, i * stride), in Unsafe.Add(ref first, i));
        }
#endif

        /// <summary>Writes a length-prefixed block of unmanaged values.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Write<T>(ReadOnlySpan<T> values) where T : unmanaged
        {
            if (!NinoLayout<T>.IsCanonical)
            {
                WriteLength(values.Length);
                WriteUnmanagedRaw(values);
                return;
            }

            // AsBytes would check the multiplication with imul/jo (see ReserveCounted). The step comes from the count
            // again, and the block from the moved cursor, as in ReserveText: x64 has no register left for its size over
            // the growth nor for its start over the copy, and a top-level write's cursor went through the stack.
            int count = values.Length;
            NinoUnsafe.Write(ref EnsureLarge(NinoWire.LengthSize + (ulong)(uint)count * (uint)Unsafe.SizeOf<T>()),
                count);
            Skip(NinoWire.LengthSize + count * Unsafe.SizeOf<T>());
            if (count != 0)
                NinoLayout<T>.CopyToWire(ref Unsafe.Subtract(ref Cur, (nuint)((uint)count * (uint)Unsafe.SizeOf<T>())),
                    ref Unsafe.As<T, byte>(ref MemoryMarshal.GetReference(values)), count);
        }

        /// <summary>
        /// Writes the length <paramref name="count"/> and reserves the <paramref name="elementSize"/>-byte elements
        /// after it, in one reservation; returns a reference to the first element. The caller writes every element.
        /// </summary>
        // The size in 64 bits: it cannot overflow, and the capacity check rejects a size too large for an int on the
        // cold path, where a checked int size would test the multiplication and the addition on every call.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal ref byte ReserveCounted(int count, int elementSize)
        {
            ref byte dst = ref ReserveLarge(NinoWire.LengthSize + (ulong)(uint)count * (uint)elementSize);
            NinoUnsafe.Write(ref dst, count);
            return ref Unsafe.Add(ref dst, NinoWire.LengthSize);
        }

        /// <summary>
        /// Reserves <paramref name="count"/> (not negative) elements of <paramref name="elementSize"/> bytes each and
        /// returns a reference to the first one; the size in 64 bits, as in <see cref="ReserveCounted"/>.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal ref byte ReserveElements(int count, int elementSize) =>
            ref ReserveLarge((ulong)(uint)count * (uint)elementSize);

        /// <summary><see cref="Reserve"/> for a size that may not fit in an int (rejected when it does not).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal ref byte ReserveLarge(ulong size)
        {
            ref byte block = ref EnsureLarge(size);
            Skip((int)size);
            return ref block;
        }

        /// <summary><see cref="Ensure"/> for a size that may not fit in an int (rejected when it does not).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private ref byte EnsureLarge(ulong size)
        {
            if (size > (uint)Avail)
            {
                GrowLarge(_owner, Avail, size);
                SetBuffer(_owner.Buffer, _owner.Index);
            }

            return ref Cur;
        }

        /// <summary>
        /// Writes the string header <paramref name="header"/> (see <see cref="NinoStrings.ReadHeader"/>), reserves
        /// the <paramref name="header"/> bytes after it (up to 4 GB, rejected past 2 GB) and returns a reference to
        /// them. A header of one or three bytes (up to 32,767 chars) is written inline, the three as one store of four
        /// bytes (its last the body's first, which the caller overwrites); a longer one out of line. The body is found
        /// from the cursor, so only the header stays live past the reserve.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal ref byte ReserveText(uint header)
        {
            int start = header < 0x80 ? 1 : header <= ushort.MaxValue ? 3 : NinoStrings.MaxHeaderSize;
            ref byte block = ref ReserveLarge((ulong)start + header);
            if (header < 0x80)
                block = (byte)header;
            else if (header <= ushort.MaxValue)
                NinoUnsafe.Write(ref block, (header << 8) | NinoStrings.Header16);
            else
                NinoStrings.WriteLongHeader(ref block, header);
            return ref Unsafe.Subtract(ref Cur, (nuint)header);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void GrowLarge(NinoArrayBufferWriter owner, int available, ulong size)
        {
            if (size > int.MaxValue)
                NinoThrow.TooLarge();
            GrowAt(owner, available, 0, (int)size);
        }

        /// <summary>Writes a length-prefixed unmanaged array (-1 for null).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Write<T>(T[] values) where T : unmanaged
        {
            if (!TryWriteNullLength(values))
                Write((ReadOnlySpan<T>)values);
        }
    }
}
