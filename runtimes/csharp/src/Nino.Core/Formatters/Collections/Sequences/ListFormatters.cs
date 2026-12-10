using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core.CompilerServices;
using Nino.Core.Internal;

namespace Nino.Core
{
    /// <summary>
    /// <c>List&lt;T&gt;</c> (or a type derived from it): count (-1 = null), then the elements.
    /// An existing list is reused, and its elements are reused by index.
    /// </summary>
    [NinoFormatterTraits(FormatterTraits.PreservesReadContext,
        argumentCount: 3, last: FormatterTraits.Raw | FormatterTraits.PreservesReadContext)]
    public struct ListFormatter<[NinoCreated] TList, T, TFormatter> : INinoFormatter<TList>
        where TList : List<T>
        where TFormatter : struct, INinoFormatter<T>
    {
        bool INinoFormatter.HasSizedWrite => true;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        int INinoFormatter<TList>.Size(TList value) =>
            NinoElements.SizedBytes<T, TFormatter>(value == null ? -1 : value.Count);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        void INinoFormatter<TList>.WriteSized(TList value, ref byte destination) =>
            NinoElements.WriteSized<T, TFormatter>(ref destination,
                value == null ? default : (ReadOnlySpan<T>)ListAccess.AsSpan<T>(value), value == null);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Serialize(TList value, ref Writer writer)
        {
            if (!writer.TryWriteNullLength(value))
                NinoCollections.WriteSpan<T, TFormatter>(ListAccess.AsSpan<T>(value), ref writer);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Deserialize(ref Reader reader, ref TList value)
        {
            if (!typeof(T).IsValueType)
            {
#if NET10_0_OR_GREATER
                if (NinoRuns.InlineShortRead<TFormatter>() &&
                    reader.TryReadShortReferenceLength(NinoRuns.ShortRunLimit, out int shortLength))
                {
                    var list = Prepare(ref value, shortLength, overwritten: false);
                    var span = ListAccess.Open(list, shortLength, overwritten: false, out var buffer);
                    NinoRuns.ReadShortReferences<T, TFormatter>(span, ref reader);
                    ListAccess.Close(list, shortLength, buffer);
                    return;
                }
#endif
                ReadReferenceList(ref value, ref reader);
                return;
            }

            if (!reader.TryReadLengthOrDiscard(ref value, NinoElements.MinWireSize<T, TFormatter>(), out int length))
                return;

            // Elements far larger in memory than on the wire: out of line, grown as they are read where the data
            // could not fill as many (see ArrayFormatter). A constant false for the others, and nothing compiled.
            if (Unsafe.SizeOf<T>() > NinoElements.Amplification && NinoKind<T, TFormatter>.Heavy)
            {
                NinoCollections.ReadGrowing<TList, T, TFormatter>(ref value, length, ref reader);
                return;
            }

            Fill(ref value, length, ref reader);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ReadReferenceList(ref TList value, ref Reader reader)
        {
            if (!reader.TryReadLengthOrDiscard(ref value, 1, out int length))
                return;

            var list = Prepare(ref value, length, overwritten: false);
            var span = ListAccess.Open(list, length, overwritten: false, out var buffer);
            NinoRuns.ReadReferences<T, TFormatter>(span, ref reader);
            ListAccess.Close(list, length, buffer);
        }

        /// <summary>Fills <paramref name="value"/> (created if null) with <paramref name="length"/> elements.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Fill(ref TList value, int length, ref Reader reader)
        {
            // Values each read in full: neither a new list's backing array nor an existing one's new slots need be
            // cleared first.
            bool overwritten = NinoElements.ReadOverwrites<T, TFormatter>();
            var list = Prepare(ref value, length, overwritten);
            var span = ListAccess.Open(list, length, overwritten, out var buffer);
            NinoRuns.Read<T, TFormatter>(span, ref reader, prechecked: true);
            ListAccess.Close(list, length, buffer);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static TList Prepare(ref TList value, int length, bool overwritten)
        {
            var list = value;
            if (list == null)
            {
                value = list = overwritten
                    ? ListAccess.CreateOverwritten<TList, T>(length, NinoElements.CopiedWhole<T, TFormatter>())
                    : ListAccess.Create<TList, T>(length);
            }
            else if (list.Count > length)
                DiscardTail(list, length);

            return list;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void DiscardTail(TList list, int length) =>
            NinoRecycler.DiscardAll<T, TFormatter>(ListAccess.AsSpan<T>(list).Slice(length));
    }

    /// <summary>Unmanaged <c>List&lt;T&gt;</c>: count (-1 = null), then one block copy.</summary>
    [NinoFormatterTraits(FormatterTraits.Flat | FormatterTraits.PreservesReadContext)]
    public struct UnmanagedListFormatter<[NinoCreated] TList, [NinoRaw] T> : INinoFormatter<TList>
        where TList : List<T>
        where T : unmanaged
    {
        bool INinoFormatter.HasSizedWrite => true;

        bool INinoFormatter.HasExternalWrite => true;

        // The layout of Writer.Write(ReadOnlySpan<T>) where T's memory is its wire layout.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        int INinoFormatter<TList>.Size(TList value) =>
            NinoLayout<T>.IsCanonical ? SizedBytes(value?.Count ?? 0) : -1;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int SizedBytes(int count) =>
            (long)count * Unsafe.SizeOf<T>() + NinoWire.LengthSize is var size && size <= int.MaxValue
                ? (int)size
                : -1;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        bool INinoFormatter<TList>.TryWriteExternal(TList value, IBufferWriter<byte> buffer)
        {
            if (!BitConverter.IsLittleEndian || !NinoLayout<T>.IsCanonical)
                return false;

            // GetSpan calls user code. Keep the span and its count together across that call.
            var values = value == null ? default : ListAccess.AsSpan<T>(value);
            int size = SizedBytes(values.Length);
            if (size < 0)
                return false;

            UnmanagedArrayFormatter<T>.WriteRawTo(buffer, values, value == null ? NinoWire.NullLength : values.Length, size);
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        void INinoFormatter<TList>.WriteSized(TList value, ref byte destination)
        {
            if (value == null)
                NinoUnsafe.Write(ref destination, NinoWire.NullLength);
            else
                NinoLayout<T>.WriteLengthPrefixed(ref destination,
                    ref Unsafe.As<T, byte>(ref MemoryMarshal.GetReference(ListAccess.AsSpan<T>(value))), value.Count);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Serialize(TList value, ref Writer writer)
        {
            if (writer.TryWriteNullLength(value))
                return;

            writer.Write((ReadOnlySpan<T>)ListAccess.AsSpan<T>(value));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Deserialize(ref Reader reader, ref TList value)
        {
            if (!reader.TryReadLengthOrDiscard(ref value, NinoLayout<T>.Size, out int length))
                return;

            // Bools too: ReadUnmanagedRaw checks them (NinoLayout<T>.CopiesAsIs).
            if (!ListAccess.Direct || !NinoLayout<T>.CopiesAsIs)
            {
                // The read checks bools and Untrusted mode's values: a new list over an uninitialized array takes the
                // slot once filled, so its values are checked while they are copied.
                var list = value ?? ListAccess.CreateOverwritten<TList, T>(length, uninitialized: true);
                var span = ListAccess.Open(list, length, overwritten: true, out var buffer);
                reader.ReadUnmanagedRaw(span, fresh: value == null);
                ListAccess.Close(list, length, buffer);
                value = list;
                return;
            }

            ref T first = ref ListAccess.OverwriteAll<TList, T>(ref value, length);

            // The guards above established both the wire bounds and that these values can be copied as is.
            int bytes = length * Unsafe.SizeOf<T>();
            ref byte source = ref reader.UnsafeAdvance(bytes);
            NinoUnsafe.CopyElements(ref Unsafe.As<T, byte>(ref first), ref source, (uint)bytes,
                mayOverlap: Unsafe.SizeOf<T>() == 1, preferShortCopy: true);
        }
    }

    /// <summary>
    /// <c>List&lt;T?&gt;</c> of raw <typeparamref name="T"/>: the bytes of <see cref="NullableArrayFormatter{T}"/>
    /// (fixed stride), not the per-element encoding of <c>IList&lt;T?&gt;</c>.
    /// </summary>
    [NinoFormatterTraits(FormatterTraits.PreservesReadContext)]
    public struct NullableListFormatter<[NinoCreated] TList, [NinoRaw] T> : INinoFormatter<TList>
        where TList : List<T?>
        where T : unmanaged
    {
        public void Serialize(TList value, ref Writer writer)
        {
            if (writer.TryWriteNullLength(value))
                return;

            NinoNullables<T>.Write(ListAccess.AsSpan<T?>(value), ref writer);
        }

        public void Deserialize(ref Reader reader, ref TList value)
        {
            if (!reader.TryReadLengthOrDiscard(ref value, NinoNullables<T>.Stride, out int length))
                return;

            // Uninitialized only for a block copy, after which the presence bytes are checked: a new list takes the
            // slot once filled (see NinoElements.CopiedWhole).
            var list = value ?? ListAccess.CreateOverwritten<TList, T?>(length, NinoNullables<T>.Raw);
            var span = ListAccess.Open(list, length, overwritten: true, out var buffer);
            NinoNullables<T>.ReadPrechecked(span, ref reader, value != null);
            ListAccess.Close(list, length, buffer);
            value = list;
        }
    }
}
