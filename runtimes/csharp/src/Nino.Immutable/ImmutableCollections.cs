using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core.CompilerServices;
using Nino.Core;

namespace Nino.Immutable
{
    /// <summary>One immutable collection, for <see cref="ImmutableCollections.ReadTree"/>.</summary>
    internal interface IImmutableBuilder<T, TCollection>
    {
        TCollection Empty { get; }

        /// <summary>The collection of <paramref name="items"/>, one at least.</summary>
        TCollection Build(NinoTreeInput<T> items);
    }

    internal static class ImmutableCollections
    {
        /// <summary>
        /// Reads a collection that is built in one go from its items, decoded into a rented array or as they lie in the
        /// data. Items of <paramref name="size"/> bytes that need no check (else 0) give a repeated payload the
        /// instance built before (<see cref="ImmutableReadCache{TCollection}"/>). Inlined into each formatter's own
        /// Read: code shared over every collection would look the cache up.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static TCollection ReadTree<T, TFormatter, TCollection, TBuilder>(ref Reader reader, int size)
            where TFormatter : struct, INinoFormatter<T>
            where TCollection : class
            where TBuilder : struct, IImmutableBuilder<T, TCollection>
        {
            if (size == 0)
                return ReadItems<T, TFormatter, TCollection, TBuilder>(ref reader);

            // Only looked at: a repeated payload is passed in one step with its count.
            int count = (uint)reader.Remaining < sizeof(int) ? 0 : NinoUnsafe.Read<int>(ref reader.TakeCursor());
            if (count > 0)
                return ImmutableReadCache<TCollection>.TryRead(count, ref reader, out var value)
                    ? value
                    : ReadNew<T, TFormatter, TCollection, TBuilder>(ref reader, size);
            return reader.ReadLength(size) == 0 ? default(TBuilder).Empty : null;
        }

        // A payload that is not the one before. Out of line: its spans and its second reader would be cleared in the
        // frame of every repeated one.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static TCollection ReadNew<T, TFormatter, TCollection, TBuilder>(ref Reader reader, int size)
            where TFormatter : struct, INinoFormatter<T>
            where TCollection : class
            where TBuilder : struct, IImmutableBuilder<T, TCollection>
        {
            var start = reader;
            int count = reader.ReadLength(size);
            var payload = reader.ReadRaw(count * size);
            return ImmutableReadCache<TCollection>.Remember(count, payload,
                NinoTreeInput<T>.ReadsRaw<TFormatter>()
                    ? default(TBuilder).Build(NinoTreeInput<T>.FromWire<TFormatter>(payload))
                    : ReadItems<T, TFormatter, TCollection, TBuilder>(ref start));
        }

        private static TCollection ReadItems<T, TFormatter, TCollection, TBuilder>(ref Reader reader)
            where TFormatter : struct, INinoFormatter<T>
            where TCollection : class
            where TBuilder : struct, IImmutableBuilder<T, TCollection>
        {
            var items = NinoTreeInput<T>.ReadRented<TFormatter>(ref reader, out int count);
            if (count <= 0)
                return items == null ? null : default(TBuilder).Empty;
            try
            {
                return default(TBuilder).Build(new NinoTreeInput<T>(items.AsSpan(0, count)));
            }
            finally
            {
                NinoTreeInput<T>.ReturnRented(items);
            }
        }

        /// <summary>The wire bytes of an item that is read as it lies there, without a check, else 0.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int RawSize<T, TFormatter>() where TFormatter : struct, INinoFormatter<T> =>
            NinoTreeInput<T>.ReadsRaw<TFormatter>() ? Unsafe.SizeOf<T>() : 0;

        /// <summary><see cref="RawSize{T, TFormatter}"/> of a pair, which its memory may pad.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int RawSize<TKey, TValue, TKeyFormatter, TValueFormatter>()
            where TKeyFormatter : struct, INinoFormatter<TKey>
            where TValueFormatter : struct, INinoFormatter<TValue>
        {
            int key = RawSize<TKey, TKeyFormatter>(), value = RawSize<TValue, TValueFormatter>();
            return key != 0 && value != 0 ? key + value : 0;
        }

        // Sorting needs the whole run in an array of its own.
        internal static T[] RentAligned<T>(NinoTreeInput<T> input)
        {
            var items = ArrayPool<T>.Shared.Rent(input.Count);
            input.CopyTo(items);
            return items;
        }

        /// <summary>Reads a new <c>T[]</c> (null for a null length).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static T[] Read<T, TFormatter>(ref Reader reader) where TFormatter : struct, INinoFormatter<T>
        {
            T[] array = null;
            default(ArrayFormatter<T, TFormatter>).Deserialize(ref reader, ref array);
            return array;
        }

        /// <summary>
        /// Returns <paramref name="collection"/>, or throws if it has fewer elements than were read: the data held an
        /// element or key twice, which a <c>HashSet&lt;T&gt;</c> or <c>Dictionary</c> member would not accept either.
        /// </summary>
        public static TCollection Distinct<TCollection>(TCollection collection, int length)
            where TCollection : System.Collections.ICollection
        {
            if (collection.Count != length)
                DuplicateKey(typeof(TCollection));
            return collection;
        }

        /// <summary>
        /// Adds <paramref name="pairs"/> to <paramref name="builder"/>, empty, or throws if the data holds a key twice: a
        /// key already there throws (another value) or leaves the count as it was (the same value).
        /// </summary>
        public static void AddAll<TKey, TValue>(IDictionary<TKey, TValue> builder, ReadOnlySpan<KeyValuePair<TKey, TValue>> pairs,
            Type type)
        {
            try
            {
                ref var first = ref MemoryMarshal.GetReference(pairs);
                for (int i = 0; i < pairs.Length; i++)
                {
                    var pair = Unsafe.Add(ref first, i);
                    int count = builder.Count;
                    builder.Add(pair.Key, pair.Value);
                    if (builder.Count == count)
                        DuplicateKey(type);
                }
            }
            catch (ArgumentNullException)
            {
                throw NullKey(type);
            }
            catch (ArgumentException)
            {
                DuplicateKey(type);
            }
        }

        public static Exception NullKey(Type type) =>
            new NinoDataException($"Nino: the data holds a null key for {type.FullName}, which takes none.");

        public static void DuplicateKey(Type type) =>
            throw new NinoDataException(
                $"Nino: the data holds the same key (or set element) twice for {type.FullName}, under its comparer.");
    }

    /// <summary>One bounded snapshot of a successfully decoded raw payload per closed collection and thread.</summary>
    internal static class ImmutableReadCache<TCollection> where TCollection : class
    {
        private const int MaxBytes = 64 * 1024;
        private const int ProbeBytes = 4 * 1024;

        [ThreadStatic]
        private static Entry _last;

        private sealed class Entry
        {
            public byte[] Bytes = Array.Empty<byte>();
            public int Length;

            // The items of Value, whose Length bytes Bytes then holds; 0 without one.
            public int Count;
            public ulong Probe;
            public TCollection Value;
        }

        /// <summary>
        /// The value read before, where the same bytes follow: <paramref name="count"/>, more than 0, lies at the
        /// reader's position, and the reader moves past it and the items. A length accepted once needs no check but
        /// that its bytes are there: the settings are frozen, and only items read raw come here.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryRead(int count, ref Reader reader, out TCollection value)
        {
            var entry = _last;
            if (entry != null && entry.Count == count && reader.Remaining - sizeof(int) >= entry.Length &&
                MemoryMarshal.CreateReadOnlySpan(ref Unsafe.Add(ref reader.TakeCursor(), sizeof(int)), entry.Length)
                    .SequenceEqual(MemoryMarshal.CreateReadOnlySpan(
                        ref NinoUnsafe.GetArrayDataReference(entry.Bytes), entry.Length)))
            {
                reader.Advance(sizeof(int) + entry.Length);
                value = entry.Value;
                return true;
            }
            value = null;
            return false;
        }

        public static TCollection Remember(int count, ReadOnlySpan<byte> payload, TCollection value)
        {
            if (payload.Length > MaxBytes)
            {
                _last = null;
                return value;
            }

            var entry = _last ??= new Entry();
            if (payload.Length > ProbeBytes)
            {
                // Admit a large payload after a repeat. The probe only controls admission; hits still compare all bytes.
                ulong probe = MemoryMarshal.Read<ulong>(payload);
                bool repeated = entry.Length == payload.Length && entry.Probe == probe;
                entry.Probe = probe;
                if (!repeated)
                {
                    entry.Length = payload.Length;
                    entry.Count = 0;
                    entry.Value = null;
                    return value;
                }
            }
            if (entry.Bytes.Length < payload.Length)
                entry.Bytes = new byte[Math.Min(MaxBytes, Math.Max(payload.Length, entry.Bytes.Length * 2))];
            payload.CopyTo(entry.Bytes);
            entry.Length = payload.Length;
            entry.Count = count;
            entry.Value = value;
            return value;
        }
    }

}
