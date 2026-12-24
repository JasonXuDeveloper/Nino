using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Nino.Core.CompilerServices;

namespace Nino.Core.Internal
{
    /// <summary>How a collection takes one element read for it (<see cref="NinoCollections.AddAll"/>).</summary>
    internal interface INinoAdder<TTarget, T>
    {
        void Add(TTarget target, T item);
    }

    /// <summary>Shared helpers for collection formatters.</summary>
    internal static class NinoCollections
    {

        /// <summary>
        /// Reads <paramref name="length"/> elements into a list, as <see cref="ListFormatter{TList,T,TFormatter}"/>
        /// does, for <see cref="NinoKind{T,TFormatter}.Heavy"/> elements: where they do not
        /// <see cref="NinoElements.Fits"/>, the list's count starts at what fits the bound (or the elements it has)
        /// and doubles as they are read, as
        /// <see cref="NinoElements.ReadGrowing{T,TFormatter}"/> does for an array. Elements it has are reused.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void ReadGrowing<TList, T, TFormatter>(scoped ref TList value, int length, ref Reader reader, bool plain)
            where TList : List<T>
            where TFormatter : struct, INinoFormatter<T>
        {
            List<T> list = value ??= plain ? ListAccess.Create<TList, T>(0, plain: true) : ListAccess.Create<TList, T>(0);
            if (list.Count > length)
                NinoRecycler.DiscardAll<T, TFormatter>(ListAccess.AsSpan<T>(list).Slice(length));
            int count = NinoElements.Fits(length, Unsafe.SizeOf<T>(), reader.Remaining)
                ? length
                : Math.Min(length, Math.Max(NinoElements.Clamped(Unsafe.SizeOf<T>(), reader.Remaining), list.Count));
            NinoElements.ReadGrowing<List<T>, ListGrowth<T, TFormatter>>(ref list, count, length, ref reader);
        }

        private readonly struct ListGrowth<T, TFormatter> : NinoElements.IGrowth<List<T>>
            where TFormatter : struct, INinoFormatter<T>
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Read(ref List<T> list, int start, int end, ref Reader reader)
            {
                var span = ListAccess.Open(list, end, overwritten: false, out var buffer);
                NinoRuns.Read<T, TFormatter>(span.Slice(start), ref reader);
                ListAccess.Close(list, end, buffer);
            }
        }

        /// <summary>
        /// The fewest elements of a collection of elements written one by one that are copied out of it before they
        /// are written (<see cref="NinoGather.WriteCopied{T,TFormatter}"/>) rather than enumerated: strings through a ReadOnlyCollection,
        /// locally against the enumerator, 20% slower at 4 elements, 25% faster at 16, 40% at 1,000.
        /// </summary>
        internal const int CopiedFrom = 16;

        /// <summary>Writes the count of <paramref name="values"/> (patched afterwards if unknown), then the
        /// elements.</summary>
        public static void WriteEnumerable<T, TFormatter>(IEnumerable<T> values, ref Writer writer)
            where TFormatter : struct, INinoFormatter<T>
        {
            int count;
            if (values is ICollection<T> c)
                count = c.Count;
            else if (values is IReadOnlyCollection<T> rc)
                count = rc.Count;
            else
                count = -1;

            // As HashSetFormatter's: an empty collection skips the call, and elements with references go through the
            // writer parameter.
            if (count == 0)
            {
                writer.WriteLength(0);
                return;
            }

            // Gathered and written through the run loops (#355): a collection that fits one chunk copied into it by
            // its CopyTo, one call where an enumerator makes two interface calls per element (ReadOnlyCollection<T>,
            // Collection<T>, ...), for elements of a fixed size (NinoKind.Stride, a constant: one block) and from
            // CopiedFrom elements on, where the copy costs more than it saves below; else, or larger, through its
            // enumerator a chunk at a time.
            if (values is ICollection<T> collection && count <= NinoGather<T>.Length &&
                (NinoKind.Stride<T, TFormatter>() > 0 || count >= CopiedFrom))
                NinoGather.WriteCopied<T, TFormatter>(collection, count, ref writer);
            else
                WriteEnumerated<T, TFormatter>(values, count, ref writer);
        }

        // Takes the enumerator out of line: one call in the caller.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteEnumerated<T, TFormatter>(IEnumerable<T> values, int count, ref Writer writer)
            where TFormatter : struct, INinoFormatter<T>
        {
#if NET8_0_OR_GREATER
            if (count > NinoGather<T>.Length && NinoGather.InPlace<T, TFormatter>() &&
                values.GetType() == typeof(ReadOnlyCollection<T>) && ReadOnlyBacking<T>.Usable)
            {
                var backing = ReadOnlyBacking<T>.Items((ReadOnlyCollection<T>)values);
                if (backing.GetType() == typeof(List<T>))
                {
                    var list = (List<T>)backing;
                    var version = list.GetEnumerator();
                    var items = ListAccess.AsSpan(list);
                    if (items.Length != count)
                        NinoThrow.ModifiedDuringWrite();
                    WriteSpan<T, TFormatter>(items, ref writer);
                    _ = version.MoveNext();
                    return;
                }

                if (backing.GetType() == typeof(T[]))
                {
                    WriteSpan<T, TFormatter>((T[])backing, ref writer);
                    return;
                }
            }
#endif
            NinoGather.Write<T, TFormatter, NinoGathered.Enumerated<T, IEnumerator<T>>>(new(values.GetEnumerator()),
                count, ref writer);
        }

#if NET8_0_OR_GREATER
        private static class ReadOnlyBacking<T>
        {
            internal static readonly bool Usable = ObjectTypes.Passes(Check);

            [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_Items")]
            internal static extern IList<T> Items(ReadOnlyCollection<T> collection);

            private static bool Check()
            {
                var items = new List<T> { default };
                var view = items.AsReadOnly();
                return ReferenceEquals(Items(view), items) && view.Count == 1;
            }
        }
#endif

        /// <summary>
        /// Writes a collection declared as an interface: count (-1 = null), then the elements. Lists and arrays
        /// take their own (block-copying) paths.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteInterface<T, TFormatter>(IEnumerable<T> value, ref Writer writer)
            where TFormatter : struct, INinoFormatter<T>
        {
            if (writer.TryWriteNullLength(value))
                return;

            if (value is List<T> list)
            {
                default(ListFormatter<List<T>, T, TFormatter>).Serialize(list, ref writer);
                return;
            }

            if (value is T[] array)
            {
                default(ArrayFormatter<T, TFormatter>).Serialize(array, ref writer);
                return;
            }

            WriteEnumerable<T, TFormatter>(value, ref writer);
        }

        /// <summary>Adds a pair; a key the data repeats (under the dictionary's comparer) is invalid data.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void AddUnique<TKey, TValue>(Dictionary<TKey, TValue> dictionary, TKey key, TValue value)
        {
            if (!dictionary.TryAdd(key, value))
                NinoThrow.DuplicateKey(dictionary.GetType());
        }

        /// <summary>
        /// Adds a pair to a dictionary that held <paramref name="count"/> pairs, through its indexer (which throws
        /// for a null key); a key the data repeats is invalid data.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void AddUnique<TKey, TValue>(IDictionary<TKey, TValue> dictionary, TKey key, TValue value,
            int count)
        {
            if (NinoUnsafe.IsNull(key))
                AddNullKey(dictionary, value);
            else
                dictionary[key] = value;
            if (dictionary.Count != count + 1)
                NinoThrow.DuplicateKey(dictionary.GetType());
        }

        /// <summary>
        /// A null key, which a dictionary of its own may take; the runtime's throw ArgumentNullException, reported as
        /// invalid data.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void AddNullKey<TKey, TValue>(IDictionary<TKey, TValue> dictionary, TValue value)
        {
            try
            {
                dictionary[default] = value;
            }
            catch (ArgumentNullException)
            {
                NinoThrow.NullKey(dictionary.GetType());
            }
        }

        /// <summary>
        /// Reads <paramref name="length"/> elements as an array is read, into a rented array (give it back with
        /// <see cref="ReturnRented{T}"/>). Out of line, as it was with the catch it had (a method with a catch is
        /// never inlined; one with a finally may be, which made every caller larger).
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static T[] ReadRented<T, TFormatter>(int length, ref Reader reader)
            where TFormatter : struct, INinoFormatter<T>
        {
            // On CoreLib, rent directly for heavy elements if the pool's buffer fits the allocation budget.
            if (Unsafe.SizeOf<T>() > NinoElements.Amplification && NinoKind<T, TFormatter>.Heavy
#if NET8_0_OR_GREATER
                && !NinoElements.FitsRented(length, Unsafe.SizeOf<T>(), reader.Remaining)
#endif
            )
            {
                ReadRentedHeavy<T, TFormatter>(out var rented, length, ref reader);
                return rented;
            }

            var array = ArrayPool<T>.Shared.Rent(length);
            var span = new Span<T>(array, 0, length);
            // The fresh string cursor overwrites every slot, including nulls.
            if (!NinoKind<TFormatter>.Strings && !NinoElements.ReadOverwrites<T, TFormatter>())
                span.Clear();
            // A finally, not a catch that rethrows: a rethrow is a new throw from the catch, on top of the stack of
            // the first, so a failure deep in data that nests through here (a collection holding itself) would
            // need stack at every level on its way out.
            bool read = false;
            try
            {
                NinoRuns.ReadFresh<T, TFormatter>(span, ref reader);
                read = true;
            }
            finally
            {
                if (!read)
                    ReturnRented(array);
            }

            return array;
        }

        /// <summary>
        /// <see cref="ReadRented{T,TFormatter}"/> of elements far larger in memory than on the wire: where the data
        /// could not fill as many (<see cref="NinoElements.Fits"/>), read into an array grown as they are
        /// (<see cref="NinoElements.ReadGrowing{T,TFormatter}"/>), then copied into the rented one.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ReadRentedHeavy<T, TFormatter>(out T[] rented, int length, ref Reader reader)
            where TFormatter : struct, INinoFormatter<T>
        {
            T[] grown = null;
            NinoElements.ReadGrowing<T, TFormatter>(ref grown, length, ref reader);
            rented = ArrayPool<T>.Shared.Rent(length);
            Array.Copy(grown, rented, length);
        }

        /// <summary>
        /// Reads <paramref name="length"/> elements and gives each to <typeparamref name="TAdder"/>: what a collection
        /// that takes its elements one at a time reads through. Raw values, slots, blocks and strings are read a chunk
        /// at a time by the run's read loop (<see cref="NinoGather.ReadAll{T,TFormatter,TTarget}"/>), others one at a
        /// time. A slot read alone went through the run's kernel once an element (1,000 <c>int?</c> into a
        /// <c>Collection</c>: 10,486 ns, against 4,552 read as one run; a <c>HashSet</c> 12,174 against 4,842, local).
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void AddAll<TTarget, T, TFormatter, TAdder>(TTarget target, int length, ref Reader reader)
            where TFormatter : struct, INinoFormatter<T>
            where TAdder : struct, INinoAdder<TTarget, T>
        {
            var adds = new NinoGather.Adds<TTarget, T, TAdder>(target);
            NinoGather.ReadAll<T, TFormatter, NinoGather.Adds<TTarget, T, TAdder>>(ref adds, length, ref reader);
        }

        /// <summary>
        /// The outlined stack and queue fallback. The adapter has bounded the full raw payload before a copy.
        /// Checked or projected elements keep one-at-a-time publication. Slots keep their chunked wire format.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void AddInWireOrder<TTarget, T, TFormatter, TAdder>(TTarget target, int length, ref Reader reader)
            where TFormatter : struct, INinoFormatter<T>
            where TAdder : struct, INinoAdder<TTarget, T>
        {
            if (length == 0)
                return;

            var adds = new NinoGather.Adds<TTarget, T, TAdder>(target);
            var kind = NinoKind.Of<T, TFormatter>();
            bool chunks = kind == NinoElementKind.Slot || kind == NinoElementKind.Raw && NinoLayout<T>.CopiesAsIs;
            NinoGather.ReadDelivery<T, TFormatter, NinoGather.Adds<TTarget, T, TAdder>>(ref adds, length, ref reader,
                chunks);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ReturnRented<T>(T[] array) =>
            ArrayPool<T>.Shared.Return(array, RuntimeHelpers.IsReferenceOrContainsReferences<T>());

        /// <summary>Writes a span as a <c>T[]</c> of its elements is written: length, then the elements.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteSpan<T, TFormatter>(ReadOnlySpan<T> values, ref Writer writer)
            where TFormatter : struct, INinoFormatter<T>
        {
            // Elements of a fixed size (NinoKind.Stride, a constant): the length and the block in one reservation, one
            // capacity check where the length and the block would each take one.
            int block = NinoKind.Stride<T, TFormatter>();
            if (block > 0)
            {
                ref byte elements = ref writer.ReserveCounted(values.Length, block);
                NinoElements.WriteBlockRange<T, TFormatter>(ref elements, ref MemoryMarshal.GetReference(values),
                    values.Length, block);
                return;
            }

#if NET8_0_OR_GREATER
#if NET10_0_OR_GREATER
            if (!System.Runtime.Intrinsics.X86.Avx512BW.VL.IsSupported &&
                (typeof(TFormatter) == typeof(StringFormatter) || typeof(TFormatter) == typeof(Utf8StringFormatter)))
#else
            if (typeof(TFormatter) == typeof(StringFormatter) || typeof(TFormatter) == typeof(Utf8StringFormatter))
#endif
            {
                // Put the length's grow path inside the existing run helper, where it cannot duplicate its call.
                NinoRuns.WriteStringSpan<TFormatter>(ref Unsafe.As<T, byte>(ref MemoryMarshal.GetReference(values)),
                    values.Length, ref writer);
                return;
            }
#endif

            writer.WriteLength(values.Length);
#if NET10_0_OR_GREATER
            int count = values.Length;
            // AVX-512BW+VL keeps the scalar string path small. On Arm64, inlining the same short spans
            // grew the collection bodies and slowed the MediaContent Quick run (26.90 to 28.82 ns).
            if (System.Runtime.Intrinsics.X86.Avx512BW.VL.IsSupported &&
                count <= NinoRuns.ShortRunLimit && !typeof(T).IsValueType &&
                (typeof(TFormatter) == typeof(StringFormatter) || typeof(TFormatter) == typeof(Utf8StringFormatter) ||
                 NinoKind<TFormatter>.Flat && (default(TFormatter).BodyTraits & NinoBodyTraits.Nests) == 0))
            {
                NinoRuns.WriteLoop<T, TFormatter>(
                    ref Unsafe.As<T, byte>(ref MemoryMarshal.GetReference(values)), count, Unsafe.SizeOf<T>(),
                    NinoRun.NoKey, NinoRun.AllInUse, ref writer);
                return;
            }
#endif

            NinoRuns.Write<T, TFormatter>(values, ref writer);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool TryWriteRawExternal<T, TFormatter>(ReadOnlyMemory<T> value, IBufferWriter<byte> buffer)
            where TFormatter : struct, INinoFormatter<T> =>
            NinoKind.Of<T, TFormatter>() == NinoElementKind.Raw &&
            !MemoryMarshal.TryGetMemoryManager<T, MemoryManager<T>>(value, out _) &&
            MemoryMarshal.TryGetArray(value, out var segment) &&
            TryWriteCanonicalExternal(segment, buffer, nullSegment: false);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool TryWriteRawExternal<T, TFormatter>(ArraySegment<T> value, IBufferWriter<byte> buffer)
            where TFormatter : struct, INinoFormatter<T> =>
            NinoKind.Of<T, TFormatter>() == NinoElementKind.Raw &&
            TryWriteCanonicalExternal(value, buffer, nullSegment: true);

        private static bool TryWriteCanonicalExternal<T>(ArraySegment<T> value, IBufferWriter<byte> buffer, bool nullSegment)
        {
            long size = (long)value.Count * Unsafe.SizeOf<T>() + NinoWire.LengthSize;
            if (!BitConverter.IsLittleEndian || size > int.MaxValue)
                return false;

            // The destination can call user code. Borrow the array, without a MemoryManager that can release it.
            var values = value.AsSpan();
            var source = MemoryMarshal.CreateReadOnlySpan(
                ref Unsafe.As<T, byte>(ref MemoryMarshal.GetReference(values)), (int)size - NinoWire.LengthSize);
            int count = nullSegment && value.Array == null ? NinoWire.NullLength : value.Count;
            NinoLayout<T>.WriteRawExternal(buffer, source, count, (int)size);
            return true;
        }

        /// <summary>Reads a new <c>T[]</c> (null for a null length).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static T[] ReadArray<T, TFormatter>(ref Reader reader) where TFormatter : struct, INinoFormatter<T>
        {
            // A fresh array over a native run needs just the checked count and one copy.
            if (NinoKind.Of<T, TFormatter>() == NinoElementKind.Raw && NinoLayout<T>.CopiesAsIs)
            {
                if (!reader.TryReadLength(Unsafe.SizeOf<T>(), out int count))
                    return null;
                if (count == 0)
                    return Array.Empty<T>();
                var items = NinoUnsafe.NewArray<T>(count, uninitialized: true);
                ref byte destination = ref Unsafe.As<T, byte>(ref NinoUnsafe.GetArrayDataReference(items));
                NinoRuns.CopyPrecheckedRaw(ref destination, ref reader, count * Unsafe.SizeOf<T>(), mayOverlap: false);
                return items;
            }

            T[] array = null;
            default(ArrayFormatter<T, TFormatter>).Deserialize(ref reader, ref array);
            return array;
        }
    }

    /// <summary>
    /// The first <c>count</c> items of a rented array, for a constructor or method that takes an
    /// <see cref="IEnumerable{T}"/> (ConcurrentQueue, ConcurrentBag, SortedSet, ConcurrentDictionary, List.AddRange): one
    /// object that is its own enumerator, read once, and an <see cref="ICollection{T}"/> whose <c>CopyTo</c> the
    /// runtime's copy takes. An <see cref="ArraySegment{T}"/> in its place is a box, and boxes its struct enumerator too,
    /// checking its range per item (89738283: 7% slower on x64 runners).
    /// </summary>
    internal sealed class RentedItems<T> : ICollection<T>, IEnumerator<T>
    {
        private readonly T[] _items;
        private readonly int _count;
        private int _index = -1;

        public RentedItems(T[] items, int count)
        {
            _items = items;
            _count = count;
        }

        public int Count => _count;
        public bool IsReadOnly => true;
        public T Current => _items[_index];
        object System.Collections.IEnumerator.Current => Current;

        public bool MoveNext() => ++_index < _count;
        public IEnumerator<T> GetEnumerator() => this;
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => this;
        public void CopyTo(T[] array, int arrayIndex) => Array.Copy(_items, 0, array, arrayIndex, _count);
        public void Reset() => _index = -1;
        public void Dispose() { }
        public void Add(T item) => throw new NotSupportedException();
        public void Clear() => throw new NotSupportedException();
        public bool Contains(T item) => throw new NotSupportedException();
        public bool Remove(T item) => throw new NotSupportedException();
    }
}
