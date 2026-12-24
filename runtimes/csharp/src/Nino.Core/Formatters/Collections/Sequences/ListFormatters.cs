using System;
using System.Buffers;
using System.Collections.Generic;
using System.ComponentModel;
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
        bool INinoFormatter.HasRunLoop => true;
        bool INinoFormatter.HasReadRun => true;

        void INinoFormatter.WriteRun(NinoRun run, ref Writer writer) =>
            NinoRuns.WriteNested<TList, ListFormatter<TList, T, TFormatter>>(run, ref writer);

        void INinoFormatter.ReadRun(in NinoRun run, ref Reader reader) =>
            NinoRuns.ReadLoop<TList, ListFormatter<TList, T, TFormatter>>(ref run.First, run.Count, Unsafe.SizeOf<TList>(), ref reader);

        bool INinoFormatter.HasSizedWrite => true;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        int INinoFormatter<TList>.Size(TList value) =>
            NinoElements.SizedBytes<T, TFormatter>(value == null ? -1 : value.Count);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        void INinoFormatter<TList>.WriteSized(TList value, ref byte destination) => WriteSized(value, ref destination);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void WriteSized(TList value, ref byte destination) =>
            NinoElements.WriteSized<T, TFormatter>(ref destination,
                value == null ? default : (ReadOnlySpan<T>)ListAccess.AsSpan<T>(value), value == null);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Serialize(TList value, ref Writer writer)
        {
            if (!writer.TryWriteNullLength(value))
                NinoCollections.WriteSpan<T, TFormatter>(ListAccess.AsSpan<T>(value), ref writer);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Deserialize(ref Reader reader, ref TList value) => Read(ref reader, ref value, plain: false);

        /// <summary>Reads a derived list whose generated element formatter is its recursive nesting adapter.</summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void DeserializeNested(ref Reader reader, ref TList value) =>
            Read(ref reader, ref value, plain: false, recursive: true);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void Read(ref Reader reader, ref TList value, bool plain, bool recursive = false)
        {
            if (!reader.TryReadLengthOrDiscard(ref value, NinoElements.MinWireSize<T, TFormatter>(), out int length))
                return;

            ReadElements(ref reader, ref value, length, plain, recursive);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void ReadElements(ref Reader reader, ref TList value, int length, bool plain, bool recursive = false)
        {
            // Elements far larger in memory than on the wire: out of line, grown as they are read where the data
            // could not fill as many (see ArrayFormatter). A constant false for the others, and nothing compiled.
            if (Unsafe.SizeOf<T>() > NinoElements.Amplification && NinoKind<T, TFormatter>.Heavy)
            {
                NinoCollections.ReadGrowing<TList, T, TFormatter>(ref value, length, ref reader, plain);
                return;
            }

            // Keep dense leaf reads straight into the list. Flat bodies keep their run driver.
            if (!recursive && (NinoKind<TFormatter>.Strings || NinoKind<TFormatter>.CursorItem && !NinoKind<TFormatter>.Flat))
            {
                ReadCursor(ref value, length, ref reader, plain);
                return;
            }

            Fill(ref value, length, ref reader, plain, recursive);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ReadCursor(ref TList value, int length, ref Reader reader, bool plain)
        {
            bool fresh = plain && value == null;
            var list = Prepare(ref value, length, overwritten: false, plain);
            var span = ListAccess.Open(list, length, overwritten: false, out var buffer);
            ref byte cursor = ref NinoStringRuns.ReadDense<T, TFormatter>(NinoRun.Of<T>(span), default,
                ref reader.Peek(), reader.Remaining, out int bytesLeft, fresh);
            ListAccess.Close(list, length, buffer);
            reader.GiveCursor(ref cursor, bytesLeft);
        }

        /// <summary>Reads elements whose block is checked as it is copied.</summary>
        // A method of its own: unoptimized code reserves the locals of every branch, and Fill is on the stack once a
        // level of nested lists (DeepNestingTests.DeepPolymorphicTree ran out of 512 KB on Windows).
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void FillChecked(ref TList value, int length, ref Reader reader, bool plain)
        {
            if (value == null && typeof(TList) == typeof(List<T>) && CollectionViews.List)
            {
#if NET8_0_OR_GREATER
                bool uninitialized = length > (NinoUnsafe.MinUninitializedArrayBytes - 1) / Unsafe.SizeOf<T>();
#else
                const bool uninitialized = false;
#endif
                var created = ListAccess.CreateOverwritten<TList, T>(length, uninitialized, plain: true);
                ref T first = ref NinoUnsafe.GetArrayDataReference(CollectionFields.Items<T>(created));
                NinoBlockCollections.ReadPrivate<T, TFormatter>(ref reader, ref first, length);
                value = created;
                return;
            }

            if (value != null || typeof(TList) != typeof(List<T>))
                NinoBlockCollections.Validate<T, TFormatter>(ref reader.Peek(), length, NinoBlockPlan<T, TFormatter>.Size);
            NinoRuns.ReadFixedList<TList, T, NinoRuns.CheckedBlockListPayload<T, TFormatter>>(
                ref value, length, ref reader, plain);
        }

        /// <summary>Fills <paramref name="value"/> (created if null) with <paramref name="length"/> elements.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Fill(ref TList value, int length, ref Reader reader, bool plain, bool recursive)
        {
            if (!RuntimeHelpers.IsReferenceOrContainsReferences<T>() && NinoBlockPlan<T, TFormatter>.HasSignedFields)
            {
                FillChecked(ref value, length, ref reader, plain);
                return;
            }

#if NET8_0_OR_GREATER
            if (!typeof(T).IsValueType && length != 0)
            {
                FillReferences(ref value, length, plain, recursive, ref reader);
                return;
            }
#endif
            // Values each read in full: neither a new list's backing array nor an existing one's new slots need be
            // cleared first.
            bool overwritten = NinoElements.ReadOverwrites<T, TFormatter>();
            var list = Prepare(ref value, length, overwritten, plain, recursive);
#if NET8_0_OR_GREATER
            if (length == 0)
            {
                // Match SetCount's version bump and reference clearing without opening an empty run.
                list.Clear();
                return;
            }
#endif
            var span = ListAccess.Open(list, length, overwritten, out var buffer);
            NinoRuns.Read<T, TFormatter>(span, ref reader, prechecked: true);
            ListAccess.Close(list, length, buffer);
        }

#if NET8_0_OR_GREATER
        // Open a fresh plain list's backing array while building it. Existing lists still keep their live slots
        // for reuse and clear the dropped tail through SetCount.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void FillReferences(ref TList value, int length, bool plain, bool recursive, ref Reader reader)
        {
            ref T first = ref Unsafe.NullRef<T>();
            if (value == null)
            {
                bool exact = !recursive && (plain || typeof(TList) == typeof(List<T>));
                if (exact && CollectionViews.List)
                {
                    value = ListAccess.CreateOverwritten<TList, T>(length, uninitialized: false, plain: true);
                    first = ref NinoUnsafe.GetArrayDataReference(CollectionFields.Items<T>(value));
                }
                else if (!exact)
                    first = ref ListAccess.OpenCreatedReferences<TList, T>(ref value, length);
                else
                    first = ref OpenReferenceFallback(ref value, length, plain: true);
            }
            else
                first = ref OpenReferenceFallback(ref value, length, plain);
            NinoRuns.Read<T, TFormatter>(ref first, length, ref reader, prechecked: true, ownsReader: true);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ref T OpenReferenceFallback(scoped ref TList value, int length, bool plain) =>
            ref ListAccess.SetCountOverwritten(Prepare(ref value, length, overwritten: false, plain), length);
#endif

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static TList Prepare(ref TList value, int length, bool overwritten, bool plain, bool recursive = false)
        {
            var list = value;
            if (list == null)
            {
                if (overwritten)
                {
                    bool uninitialized = NinoElements.CopiedWhole<T, TFormatter>();
                    value = list = plain ? ListAccess.CreateOverwritten<TList, T>(length, uninitialized, plain: true)
                        : ListAccess.CreateOverwritten<TList, T>(length, uninitialized);
                }
                else if (recursive)
                    value = list = NinoActivator<TList>.Create();
                else
                    value = list = plain ? ListAccess.Create<TList, T>(length, plain: true)
                        : ListAccess.Create<TList, T>(length);
            }
            // The dropped tail (a factory may hand out a pooled list that is not empty: treated the same way).
            else if (list.Count > length)
                NinoRecycler.DiscardAll<T, TFormatter>(ListAccess.AsSpan<T>(list).Slice(length));

            return list;
        }
    }

    /// <summary>Unmanaged <c>List&lt;T&gt;</c>: count (-1 = null), then one block copy.</summary>
    [NinoFormatterTraits(FormatterTraits.Flat | FormatterTraits.PreservesReadContext)]
    public struct UnmanagedListFormatter<[NinoCreated] TList, [NinoRaw] T> : INinoFormatter<TList>
        where TList : List<T>
        where T : unmanaged
    {
        bool INinoFormatter.HasKeyedRunLoop => true;
        bool INinoFormatter.HasReadRun => true;

        void INinoFormatter.WriteRun(NinoRun run, ref Writer writer) =>
            NinoRuns.WriteNested<TList, UnmanagedListFormatter<TList, T>>(run, ref writer);

        void INinoFormatter.ReadRun(in NinoRun run, ref Reader reader) =>
            NinoRuns.ReadLoop<TList, UnmanagedListFormatter<TList, T>>(ref run.First, run.Count, Unsafe.SizeOf<TList>(), ref reader);

        bool INinoFormatter.HasSizedWrite => true;

        bool INinoFormatter.HasExternalWrite => true;

        // The layout of Writer.Write(ReadOnlySpan<T>) where T's memory is its wire layout.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        int INinoFormatter<TList>.Size(TList value) => Size(value);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int Size(TList value) =>
            NinoLayout<T>.IsCanonical ? SizedBytes(value?.Count ?? 0) : -1;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int SizedBytes(int count) =>
            (long)count * Unsafe.SizeOf<T>() + NinoWire.LengthSize is var size && size <= int.MaxValue
                ? (int)size
                : -1;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        bool INinoFormatter<TList>.TryWriteExternal(TList value, IBufferWriter<byte> buffer) =>
            TryWriteExternal(value, buffer);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool TryWriteExternal(TList value, IBufferWriter<byte> buffer)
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
        void INinoFormatter<TList>.WriteSized(TList value, ref byte destination) => WriteSized(value, ref destination);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void WriteSized(TList value, ref byte destination)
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
        public void Deserialize(ref Reader reader, ref TList value) => Read(ref reader, ref value, plain: false);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void Read(ref Reader reader, ref TList value, bool plain)
        {
            if (!reader.TryReadLengthOrDiscard(ref value, NinoLayout<T>.Size, out int length))
                return;

            if (NinoLayout<T>.HasCheckedBooleanBytes &&
                typeof(TList) == typeof(List<T>) && CollectionViews.List)
            {
                ref byte source = ref reader.UnsafeAdvance(length);
                if (value != null)
                {
                    // Validate before changing either the count or the contents of a published list.
                    if (length != 0)
                        NinoChecks.Bools(ref source, length);
                    ref T reusedFirst = ref ListAccess.SetCountOverwritten(value, length);
                    MemoryMarshal.CreateReadOnlySpan(ref source, length)
                        .CopyTo(MemoryMarshal.CreateSpan(ref Unsafe.As<T, byte>(ref reusedFirst), length));
                    return;
                }

                var list = ListAccess.CreateOverwritten<TList, T>(length, uninitialized: true, plain: true);
                ref byte destination = ref Unsafe.As<T, byte>(
                    ref NinoUnsafe.GetArrayDataReference(CollectionFields.Items<T>(list)));
                if (length != 0)
                    NinoChecks.CopyBools(ref destination, ref source, length, fresh: true);
                value = list;
                return;
            }

            // Bools too: ReadUnmanagedRaw checks them (NinoLayout<T>.CopiesAsIs).
            if (!ListAccess.Direct || !NinoLayout<T>.CopiesAsIs)
            {
                NinoRuns.ReadFixedList<TList, T, NinoRuns.RawListPayload<T>>(ref value, length, ref reader, plain);
                return;
            }

            ref T first = ref ListAccess.OverwriteAll<TList, T>(ref value, length, plain);

            // The guards above established both the wire bounds and that these values can be copied as is.
            int bytes = length * Unsafe.SizeOf<T>();
            NinoRuns.CopyPrecheckedRaw(ref Unsafe.As<T, byte>(ref first), ref reader, bytes,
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
        bool INinoFormatter.HasRunLoop => true;
        bool INinoFormatter.HasReadRun => true;

        void INinoFormatter.WriteRun(NinoRun run, ref Writer writer) =>
            NinoRuns.WriteNested<TList, NullableListFormatter<TList, T>>(run, ref writer);

        void INinoFormatter.ReadRun(in NinoRun run, ref Reader reader) =>
            NinoRuns.ReadLoop<TList, NullableListFormatter<TList, T>>(ref run.First, run.Count, Unsafe.SizeOf<TList>(), ref reader);

        public void Serialize(TList value, ref Writer writer)
        {
            if (writer.TryWriteNullLength(value))
                return;

            NinoNullables<T>.Write(ListAccess.AsSpan<T?>(value), ref writer);
        }

        public void Deserialize(ref Reader reader, ref TList value) => Read(ref reader, ref value, plain: false);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void Read(ref Reader reader, ref TList value, bool plain)
        {
            if (!reader.TryReadLengthOrDiscard(ref value, NinoNullables<T>.Stride, out int length))
                return;

            NinoRuns.ReadFixedList<TList, T?, NinoRuns.SlotListPayload<T>>(ref value, length, ref reader, plain);
        }
    }

#if NET8_0_OR_GREATER
    /// <summary>A plain list, whose allocation does not need a derived-type factory.</summary>
    [NinoFormatterTraits(FormatterTraits.PreservesReadContext,
        argumentCount: 2, last: FormatterTraits.Raw | FormatterTraits.PreservesReadContext)]
    public struct ListFormatter<T, TFormatter> : INinoFormatter<List<T>>
        where TFormatter : struct, INinoFormatter<T>
    {
        bool INinoFormatter.HasRunLoop => true;
        bool INinoFormatter.HasReadRun => true;

        void INinoFormatter.WriteRun(NinoRun run, ref Writer writer) =>
            NinoRuns.WriteNested<List<T>, ListFormatter<T, TFormatter>>(run, ref writer);

        void INinoFormatter.ReadRun(in NinoRun run, ref Reader reader) =>
            NinoRuns.ReadLoop<List<T>, ListFormatter<T, TFormatter>>(ref run.First, run.Count, Unsafe.SizeOf<List<T>>(), ref reader);

        bool INinoFormatter.HasSizedWrite => true;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        int INinoFormatter<List<T>>.Size(List<T> value) =>
            NinoElements.SizedBytes<T, TFormatter>(value == null ? -1 : value.Count);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        void INinoFormatter<List<T>>.WriteSized(List<T> value, ref byte destination) =>
            ListFormatter<List<T>, T, TFormatter>.WriteSized(value, ref destination);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Serialize(List<T> value, ref Writer writer) =>
            default(ListFormatter<List<T>, T, TFormatter>).Serialize(value, ref writer);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Deserialize(ref Reader reader, ref List<T> value) =>
            ListFormatter<List<T>, T, TFormatter>.Read(ref reader, ref value, plain: true);
    }

    /// <summary>A plain list of raw values.</summary>
    [NinoFormatterTraits(FormatterTraits.Flat | FormatterTraits.PreservesReadContext)]
    public struct UnmanagedListFormatter<[NinoRaw] T> : INinoFormatter<List<T>> where T : unmanaged
    {
        bool INinoFormatter.HasKeyedRunLoop => true;
        bool INinoFormatter.HasReadRun => true;

        void INinoFormatter.WriteRun(NinoRun run, ref Writer writer) =>
            NinoRuns.WriteNested<List<T>, UnmanagedListFormatter<T>>(run, ref writer);

        void INinoFormatter.ReadRun(in NinoRun run, ref Reader reader) =>
            NinoRuns.ReadLoop<List<T>, UnmanagedListFormatter<T>>(ref run.First, run.Count, Unsafe.SizeOf<List<T>>(), ref reader);

        bool INinoFormatter.HasSizedWrite => true;
        bool INinoFormatter.HasExternalWrite => true;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        int INinoFormatter<List<T>>.Size(List<T> value) => UnmanagedListFormatter<List<T>, T>.Size(value);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        bool INinoFormatter<List<T>>.TryWriteExternal(List<T> value, IBufferWriter<byte> buffer) =>
            UnmanagedListFormatter<List<T>, T>.TryWriteExternal(value, buffer);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        void INinoFormatter<List<T>>.WriteSized(List<T> value, ref byte destination) =>
            UnmanagedListFormatter<List<T>, T>.WriteSized(value, ref destination);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Serialize(List<T> value, ref Writer writer) =>
            default(UnmanagedListFormatter<List<T>, T>).Serialize(value, ref writer);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Deserialize(ref Reader reader, ref List<T> value) =>
            UnmanagedListFormatter<List<T>, T>.Read(ref reader, ref value, plain: true);
    }

    /// <summary>A plain list of nullable raw values.</summary>
    [NinoFormatterTraits(FormatterTraits.PreservesReadContext)]
    public struct NullableListFormatter<[NinoRaw] T> : INinoFormatter<List<T?>> where T : unmanaged
    {
        bool INinoFormatter.HasRunLoop => true;
        bool INinoFormatter.HasReadRun => true;

        void INinoFormatter.WriteRun(NinoRun run, ref Writer writer) =>
            NinoRuns.WriteNested<List<T?>, NullableListFormatter<T>>(run, ref writer);

        void INinoFormatter.ReadRun(in NinoRun run, ref Reader reader) =>
            NinoRuns.ReadLoop<List<T?>, NullableListFormatter<T>>(ref run.First, run.Count, Unsafe.SizeOf<List<T?>>(), ref reader);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Serialize(List<T?> value, ref Writer writer) =>
            default(NullableListFormatter<List<T?>, T>).Serialize(value, ref writer);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Deserialize(ref Reader reader, ref List<T?> value) =>
            NullableListFormatter<List<T?>, T>.Read(ref reader, ref value, plain: true);
    }
#endif
}
