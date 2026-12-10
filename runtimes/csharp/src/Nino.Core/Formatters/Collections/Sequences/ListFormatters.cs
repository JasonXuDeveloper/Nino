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
            if (writer.TryWriteNullLength(value))
                return;

            var values = ListAccess.AsSpan<T>(value);
#if NET10_0_OR_GREATER
            int count = values.Length;
            // The AVX-512 short string path is small enough to inline in the list's caller.
            if (System.Runtime.Intrinsics.X86.Avx512BW.VL.IsSupported && !typeof(T).IsValueType &&
                (typeof(TFormatter) == typeof(StringFormatter) || typeof(TFormatter) == typeof(Utf8StringFormatter) ||
                 NinoKind<TFormatter>.Flat && (default(TFormatter).BodyTraits & NinoBodyTraits.Nests) == 0) &&
                count <= NinoRuns.ShortRunLimit)
            {
                writer.WriteLength(count);
                for (ref T item = ref MemoryMarshal.GetReference(values); count > 0;
                     count--, item = ref Unsafe.Add(ref item, 1))
                    default(TFormatter).Serialize(item, ref writer);
                return;
            }
#endif

            NinoCollections.WriteSpan<T, TFormatter>(values, ref writer);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Deserialize(ref Reader reader, ref TList value)
        {
            if (!reader.TryReadLengthOrDiscard(ref value, NinoElements.MinWireSize<T, TFormatter>(), out int length))
                return;

            // Elements far larger in memory than on the wire: out of line, grown as they are read where the data
            // could not fill as many (see ArrayFormatter). A constant false for the others, and nothing compiled.
            if (Unsafe.SizeOf<T>() > NinoElements.Amplification && NinoKind<T, TFormatter>.Heavy)
            {
                NinoCollections.ReadGrowing<TList, T, TFormatter>(ref value, length, ref reader);
                return;
            }

            // Strings: the whole read out of line. Inlined into a
            // generated body, the list's steps took that body's locals: a version-tolerant class with two lists of
            // strings left its keyed loop's member reads as calls (ProfileCache read in 1.34 times main's time). The
            // formatters tested here, not through NinoCursor.Own: the importer folds only a test it sees, and with the
            // test in a call it imported the inline read as well, which spent the same locals.
            if (typeof(TFormatter) == typeof(StringFormatter) || typeof(TFormatter) == typeof(Utf8StringFormatter))
            {
                ReadStrings(ref value, length, ref reader);
                return;
            }

            Fill(ref value, length, ref reader);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ReadStrings(scoped ref TList value, int length, ref Reader reader)
        {
            Fill(ref value, length, ref reader);
        }

        /// <summary>Fills <paramref name="value"/> (created if null) with <paramref name="length"/> elements.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Fill(ref TList value, int length, ref Reader reader)
        {
            var list = value;
            // Values each read in full: neither a new list's backing array nor an existing one's new slots need be
            // cleared first.
            bool overwritten = NinoElements.ReadOverwrites<T, TFormatter>();
            if (list == null)
            {
                value = list = overwritten
                    ? ListAccess.CreateOverwritten<TList, T>(length, NinoElements.CopiedWhole<T, TFormatter>())
                    : ListAccess.Create<TList, T>(length);
            }
            // The dropped tail (a factory may hand out a pooled list that is not empty: treated the same way).
            else if (list.Count > length)
                NinoRecycler.DiscardAll<T, TFormatter>(ListAccess.AsSpan<T>(list).Slice(length));

            var span = ListAccess.Open(list, length, overwritten, out var buffer);
            NinoRuns.Read<T, TFormatter>(span, ref reader, prechecked: true);
            ListAccess.Close(list, length, buffer);
        }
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

            // The length was checked against the remaining bytes above: one block copy, no second bounds check.
            ref byte source = ref reader.UnsafeAdvance(length * Unsafe.SizeOf<T>());
            NinoPayload.ReadRaw<T>(ref Unsafe.As<T, byte>(ref first), ref source, length, fresh: false,
                mayOverlap: Unsafe.SizeOf<T>() == 1);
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
