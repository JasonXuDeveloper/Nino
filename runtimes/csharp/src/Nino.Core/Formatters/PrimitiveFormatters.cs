using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Nino.Core.CompilerServices;
using Nino.Core.Internal;

namespace Nino.Core
{
    /// <summary>Writes an unmanaged value (primitive, enum, or plain struct) as its raw bytes.</summary>
    [NinoFormatterTraits(FormatterTraits.Raw)]
    public struct UnmanagedFormatter<[NinoRaw] T> : INinoFormatter<T>, INinoRawFormatter where T : unmanaged
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Serialize(T value, ref Writer writer) => writer.WriteValue(value);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Deserialize(ref Reader reader, ref T value) => value = reader.ReadValue<T>();
    }

    /// <summary>
    /// <see cref="UnmanagedFormatter{T}"/> without the <c>unmanaged</c> constraint (the same bytes), for code that only
    /// knows <typeparamref name="T"/> is unmanaged at run time and cannot close a generic type then (NativeAOT).
    /// </summary>
    internal struct RawValueFormatter<T> : INinoFormatter<T>, INinoRawFormatter
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Serialize(T value, ref Writer writer) => writer.WriteValue(value);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Deserialize(ref Reader reader, ref T value) => value = reader.ReadValue<T>();
    }

    /// <summary><c>IntPtr</c>/<c>nint</c>: always 8 bytes, so 32-bit and 64-bit processes share data.</summary>
    public struct IntPtrFormatter : INinoFormatter<IntPtr>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Serialize(IntPtr value, ref Writer writer) => writer.UnsafeWrite(value.ToInt64());

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Deserialize(ref Reader reader, ref IntPtr value) => value = new IntPtr(reader.UnsafeRead<long>());
    }

    /// <summary><c>UIntPtr</c>/<c>nuint</c>: always 8 bytes, so 32-bit and 64-bit processes share data.</summary>
    public struct UIntPtrFormatter : INinoFormatter<UIntPtr>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Serialize(UIntPtr value, ref Writer writer) => writer.UnsafeWrite(value.ToUInt64());

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Deserialize(ref Reader reader, ref UIntPtr value) => value = new UIntPtr(reader.UnsafeRead<ulong>());
    }

    /// <summary>
    /// <c>DateTimeOffset</c>: UTC ticks (int64) and offset minutes (int16). Its raw memory has padding and a
    /// different size on x86, so it is never copied raw. Its two fields are read and written directly where their
    /// positions are known (<see cref="ValueViews.DateTimeOffsetTicks"/>): the public API converts the offset to and
    /// from a <c>TimeSpan</c>, and the constructor validates through several calls. A block of 10 bytes, so collections
    /// of it, and value tuples, pairs and generated structs holding it, move it as one
    /// (<see cref="INinoFormatter{T}.BlockMap"/>). The write map copies the two fields. Reads validate both
    /// fields and widen the minutes.
    /// </summary>
    [NinoFormatterTraits(FormatterTraits.Flat | FormatterTraits.PreservesReadContext)]
    public struct DateTimeOffsetFormatter : INinoFormatter<DateTimeOffset>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Serialize(DateTimeOffset value, ref Writer writer) =>
            Write(ref writer.Reserve(NinoWire.DateTimeOffsetSize), ref value);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Deserialize(ref Reader reader, ref DateTimeOffset value) =>
            Read(ref reader.ReadBlock(NinoWire.DateTimeOffsetSize), ref value);

        int INinoFormatter<DateTimeOffset>.FixedSize => NinoWire.DateTimeOffsetSize;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        void INinoFormatter<DateTimeOffset>.WriteFixed(in DateTimeOffset value, ref byte destination) =>
            Write(ref destination, ref Unsafe.AsRef(in value));

        NinoBlockMap INinoFormatter<DateTimeOffset>.BlockMap()
        {
            var map = new NinoBlockMap { HasSignedFields = true };
#if NET8_0_OR_GREATER
            int ticks = ValueViews.DateTimeOffsetTicks;
            if (BitConverter.IsLittleEndian && ticks >= 0)
            {
                map.Bytes(ticks, 0, sizeof(long)).Bytes(8 - ticks, NinoWire.DateTimeOffsetMinutesPosition, sizeof(short));
                map.AddSignedField(new NinoSignedField(ticks, 8 - ticks, MaxOffsetTicks,
                    MaxTicks - 2 * MaxOffsetTicks, MaxOffsetMinutes));
                map.SignedLanes = new NinoSignedLanePlan(ticks, 0, NinoWire.DateTimeOffsetMinutesPosition,
                    NinoWire.DateTimeOffsetSize, MaxOffsetTicks, MaxTicks - 2 * MaxOffsetTicks, MaxOffsetMinutes);
            }
#endif
            return map;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        void INinoFormatter<DateTimeOffset>.ReadBlock(ref DateTimeOffset value, ref byte source) =>
            Read(ref source, ref value);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Write(ref byte dst, ref DateTimeOffset value)
        {
            int ticksAt = ValueViews.DateTimeOffsetTicks;
            if (ticksAt >= 0)
            {
                ref byte fields = ref Unsafe.As<DateTimeOffset, byte>(ref value);
                NinoUnsafe.Write(ref dst, NinoUnsafe.Read<long>(ref fields, ticksAt));
                NinoUnsafe.Write(ref dst, NinoWire.DateTimeOffsetMinutesPosition,
                    NinoUnsafe.Read<short>(ref fields, 8 - ticksAt));
                return;
            }

            NinoUnsafe.Write(ref dst, value.UtcTicks);
            NinoUnsafe.Write(ref dst, NinoWire.DateTimeOffsetMinutesPosition,
                (short)(value.Offset.Ticks / TimeSpan.TicksPerMinute));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Read(ref byte src, ref DateTimeOffset value)
        {
            long utc = NinoUnsafe.Read<long>(ref src);
            short minutes = NinoUnsafe.Read<short>(ref src, NinoWire.DateTimeOffsetMinutesPosition);
            // The constructor's checks, as two unsigned compares: the UTC time is a valid date at least 14 hours
            // from either end (so the local time is one too), the offset is at most 14 hours. The ends of the range
            // and anything invalid take the constructor, out of line, after the same checks made exactly (what it
            // rejects is invalid data, NinoDataException rather than its ArgumentOutOfRangeException).
            int ticksAt = ValueViews.DateTimeOffsetTicks;
            if (ticksAt >= 0 && (ulong)(utc - MaxOffsetTicks) <= MaxTicks - 2 * MaxOffsetTicks &&
                (uint)(minutes + MaxOffsetMinutes) <= 2 * MaxOffsetMinutes)
            {
                ref byte fields = ref Unsafe.As<DateTimeOffset, byte>(ref value);
                NinoUnsafe.Write(ref fields, ticksAt, utc);
                // The minutes as an int (the whole field where it is one, the padding after it where it is a
                // short); as 8 bytes, which also clear the padding, where the value is 16.
                if (Unsafe.SizeOf<DateTimeOffset>() == 16)
                    NinoUnsafe.Write(ref fields, 8 - ticksAt, (long)(uint)minutes);
                else
                    NinoUnsafe.Write(ref fields, 8 - ticksAt, (int)minutes);
                return;
            }

            value = Construct(utc, minutes);
        }

        /// <summary>The ends of the range, through the constructor; anything it rejects is invalid data.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static DateTimeOffset Construct(long utc, short minutes)
        {
            long offset = minutes * TimeSpan.TicksPerMinute;
            if ((uint)(minutes + MaxOffsetMinutes) > 2 * MaxOffsetMinutes || (ulong)utc > MaxTicks ||
                (ulong)(utc + offset) > MaxTicks)
                NinoThrow.InvalidData("invalid DateTimeOffset.");
            return new DateTimeOffset(utc + offset, new TimeSpan(offset));
        }

        private const ulong MaxTicks = 3_155_378_975_999_999_999; // DateTime.MaxValue.Ticks
        private const int MaxOffsetMinutes = 14 * 60;
        private const long MaxOffsetTicks = MaxOffsetMinutes * TimeSpan.TicksPerMinute;
    }

    /// <summary>Writes a string: one byte per char for Latin-1 text, UTF-16 otherwise (the default).</summary>
    [NinoFormatterTraits(FormatterTraits.String | FormatterTraits.Flat | FormatterTraits.PreservesReadContext)]
    public struct StringFormatter : INinoFormatter<string>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Serialize(string value, ref Writer writer) => writer.Write(value);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Deserialize(ref Reader reader, ref string value) => value = reader.ReadString(value);

        bool INinoFormatter.HasCursorItem => true;

        bool INinoItem.Leaves
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => false;
        }

        int INinoItem.RequiredWriteSpace
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(NinoUtf16Item).RequiredWriteSpace;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        long INinoItem.MaxSize(ref byte item) => default(NinoUtf16Item).MaxSize(ref item);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        int INinoItem.WriteAt(ref byte destination, int available, ref byte item) =>
            default(NinoUtf16Item).WriteAt(ref destination, available, ref item);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        int INinoItem.ReadAt(ref byte source, int available, ref byte item, bool fresh) =>
            default(NinoUtf16Item).ReadAt(ref source, available, ref item, fresh);
    }

    /// <summary>
    /// For generated code: writes a string as UTF-8. Mark a member <c>[NinoUtf8]</c> instead; a
    /// <c>[NinoMemberFormatter]</c> of this formatter is read as <c>[NinoUtf8]</c> (NINO031 suggests the attribute).
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    [NinoFormatterTraits(FormatterTraits.Utf8String | FormatterTraits.Flat | FormatterTraits.PreservesReadContext)]
    public struct Utf8StringFormatter : INinoFormatter<string>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Serialize(string value, ref Writer writer) => writer.WriteUtf8(value);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Deserialize(ref Reader reader, ref string value) => value = reader.ReadUtf8(value);

        bool INinoFormatter.HasCursorItem => true;

        bool INinoItem.Leaves
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => false;
        }

        int INinoItem.RequiredWriteSpace
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(NinoUtf8Item).RequiredWriteSpace;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        long INinoItem.MaxSize(ref byte item) => default(NinoUtf8Item).MaxSize(ref item);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        int INinoItem.WriteAt(ref byte destination, int available, ref byte item) =>
            default(NinoUtf8Item).WriteAt(ref destination, available, ref item);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        int INinoItem.ReadAt(ref byte source, int available, ref byte item, bool fresh) =>
            default(NinoUtf8Item).ReadAt(ref source, available, ref item, fresh);
    }

    /// <summary>Writes a nullable value: a presence byte, then the value.</summary>
    [NinoFormatterTraits(FormatterTraits.Flat | FormatterTraits.PreservesReadContext,
        argumentCount: 2, last: FormatterTraits.Raw)]
    [NinoFormatterTraits(FormatterTraits.PreservesReadContext, argumentCount: 2, last: FormatterTraits.PreservesReadContext)]
    public struct NullableFormatter<T, TFormatter> : INinoFormatter<T?>
        where T : struct
        where TFormatter : struct, INinoFormatter<T>
    {
        bool INinoFormatter.HasCursorItem =>
            RuntimeHelpers.IsReferenceOrContainsReferences<T>() && NinoKind<TFormatter>.CursorItem;

        int INinoItem.RequiredWriteSpace => 1;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        long INinoItem.MaxSize(ref byte item)
        {
            ref T? slot = ref Unsafe.As<byte, T?>(ref item);
            if (!slot.HasValue)
                return 1;

            T body = slot.GetValueOrDefault();
            return 1 + default(TFormatter).MaxSize(ref Unsafe.As<T, byte>(ref body));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        int INinoItem.WriteAt(ref byte destination, int available, ref byte item)
        {
            ref T? slot = ref Unsafe.As<byte, T?>(ref item);
            if (!slot.HasValue)
            {
                destination = NinoWire.Null;
                return 1;
            }

            T body = slot.GetValueOrDefault();
            if (available - 1 < default(TFormatter).RequiredWriteSpace)
                NinoThrow.ModifiedDuringWrite();
            destination = NinoWire.NotNull;
            return 1 + default(TFormatter).WriteAt(ref Unsafe.Add(ref destination, 1), available - 1,
                ref Unsafe.As<T, byte>(ref body));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        int INinoItem.ReadAt(ref byte source, int available, ref byte item, bool fresh)
        {
            if (available <= 0)
                NinoThrow.EndOfData();

            ref T? slot = ref Unsafe.As<byte, T?>(ref item);
            byte flag = source;
            if (flag != NinoWire.NotNull)
            {
                if (flag != NinoWire.Null)
                    NinoThrow.InvalidPresence(flag);
                if (fresh)
                    slot = null;
                else
                    NinoRecycler.Discard(ref slot);
                return 1;
            }

            T body = fresh ? default : slot.GetValueOrDefault();
            int read = default(TFormatter).ReadAt(ref Unsafe.Add(ref source, 1), available - 1,
                ref Unsafe.As<T, byte>(ref body), fresh);
            slot = body;
            return 1 + read;
        }

        /// <summary>
        /// Whether <typeparamref name="TFormatter"/> writes T as its bytes, which the reader and writer take with the
        /// presence byte at once (converting a layout that is not canonical, as TFormatter would). On .NET 8+ a struct
        /// tested against an interface, which the JIT folds while it imports the call: through
        /// <see cref="RawFormatter.Is{T,TFormatter}"/> (a field read in an inlined call) the other path was imported
        /// too, and its reads and writes of the nullable's fields made the JIT split <c>T?</c> locals into their fields
        /// and join them again through the stack (NullableTest.NinoDeserializeNullableStruct: a store-forwarding stall
        /// per read). The netstandard2.1 build reads the field, which Mono and IL2CPP do without boxing.
        /// </summary>
        private static bool IsRaw
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
#if NET8_0_OR_GREATER
            get => default(TFormatter) is INinoRawFormatter;
#else
            get => RawFormatter.Is<T, TFormatter>();
#endif
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Serialize(T? value, ref Writer writer)
        {
            if (IsRaw)
            {
                // Flag and value in one reservation.
                writer.WriteNullableRaw(value);
                return;
            }

            if (!value.HasValue)
            {
                writer.UnsafeWrite(NinoWire.Null);
                return;
            }

            writer.UnsafeWrite(NinoWire.NotNull);
            default(TFormatter).Serialize(value.GetValueOrDefault(), ref writer);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Deserialize(ref Reader reader, ref T? value)
        {
            if (IsRaw)
            {
                // Flag and value under one bounds check; a value replaced by null is discarded, as TryReadPresent does.
                reader.ReadNullableRaw(ref value);
                return;
            }

            if (!reader.TryReadPresent(ref value))
                return;

            T item = value.GetValueOrDefault();
            default(TFormatter).Deserialize(ref reader, ref item);
            value = item;
        }
    }

    /// <summary>
    /// <c>T?</c> of a raw <typeparamref name="T"/>. A single value (a member, a tuple's item, a dictionary's key or
    /// value) is the bytes of <see cref="NullableFormatter{T,TFormatter}"/>: a presence byte, then the value when
    /// present. As the element of a collection it is a slot of a fixed size (the presence byte, zeros up to T's
    /// alignment, then T, zero when absent: <see cref="NinoNullables{T}"/>), so every collection of them is one
    /// block, as <c>T?[]</c> and <c>List&lt;T?&gt;</c> are (<see cref="NullableArrayFormatter{T}"/>).
    /// </summary>
    [NinoFormatterTraits(FormatterTraits.Flat | FormatterTraits.PreservesReadContext)]
    public struct UnmanagedNullableFormatter<[NinoRaw] T> : INinoFormatter<T?> where T : unmanaged
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Serialize(T? value, ref Writer writer) => writer.WriteNullableRaw(value);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Deserialize(ref Reader reader, ref T? value) => reader.ReadNullableRaw(ref value);

        int INinoFormatter<T?>.SlotStride => NinoNullables<T>.Stride;

        void INinoFormatter<T?>.WriteSlots(ref byte destination, ReadOnlySpan<T?> values) =>
            NinoNullables<T>.WriteSlots(ref destination, values);

        void INinoFormatter<T?>.ReadSlots(Span<T?> values, ref Reader reader) =>
            NinoNullables<T>.ReadPrechecked(values, ref reader);

        bool INinoFormatter<T?>.SlotsAreMemory => NinoNullables<T>.Raw;

        bool INinoFormatter<T?>.SlotsWriteInPlace => NinoNullables<T>.InPlace;

        void INinoFormatter<T?>.CheckSlots(ref byte slots, int count)
        {
            if (NinoLimits.Untrusted)
                NinoNullables<T>.CheckUntrustedSlots(ref slots, count);
            else
                NinoChecks.Flags(ref slots, count, NinoNullables<T>.Stride);
        }

        // The single value's bytes (Writer.WriteNullableRaw, Reader.ReadNullableRaw) at a reference: the cursor form
        // of an item of a composite (NinoSlotItem).
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        int INinoFormatter<T?>.WriteAt(ref byte destination, in T? value)
        {
            if (!value.HasValue)
            {
                destination = NinoWire.Null;
                return 1;
            }

            destination = NinoWire.NotNull;
            NinoLayout<T>.Write(ref Unsafe.Add(ref destination, 1), value.GetValueOrDefault());
            return 1 + NinoLayout<T>.Size;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        int INinoFormatter<T?>.ReadAt(ref byte source, int available, ref T? value)
        {
            int size = NinoLayout<T>.Size;
            if ((uint)size < (uint)available && source == NinoWire.NotNull)
            {
                value = NinoLayout<T>.Read(ref Unsafe.Add(ref source, 1));
                return 1 + size;
            }

            // Only null is left: no byte, a value without its bytes and a byte other than 0 or 1 throw.
            if (available <= 0 || source != NinoWire.Null)
                NinoThrow.NotNull(available <= 0 ? -1 : source);
            NinoRecycler.DiscardNullable(ref value);
            return 1;
        }
    }

    /// <summary>
    /// Writes an <see cref="object"/> whose values are <c>[NinoType]</c>s as type id plus body, dispatching through
    /// <see cref="NinoSubtypes{TBase}"/>. Not generic: a formatter generic over a reference type runs as shared
    /// code, which reaches the registry through the generic dictionary on every value (about 1.5x slower).
    /// </summary>
    /// <remarks>
    /// Values that are not <c>[NinoType]</c>s are rejected. Dispatch goes through the global registry of every
    /// <c>[NinoType]</c>, which is slower than the generated dispatch of a common <c>[NinoType]</c> base class or
    /// interface: prefer that base as the member or argument type.
    /// </remarks>
    [NinoFormatterTraits(FormatterTraits.Object)]
    public struct ObjectFormatter : INinoFormatter<object>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Serialize(object value, ref Writer writer)
        {
            if (value == null)
            {
                writer.UnsafeWrite(NinoWire.NullTypeId);
                return;
            }

            NinoSubtypes<object>.Serialize(value, ref writer);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Deserialize(ref Reader reader, ref object value)
        {
            NinoSubtypes<object>.Deserialize(reader.UnsafeRead<int>(), ref reader, ref value);
        }
    }
}
