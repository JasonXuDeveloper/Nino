using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core.CompilerServices;
using Nino.Core;

namespace Nino.Immutable
{
    internal interface IImmutableBuilder<T, TCollection>
    {
        TCollection Empty { get; }
        TCollection Build(T[] items, int count);
    }

    internal static class ImmutableCollections
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void ReadMap<TKey, TValue, TKeyFormatter, TValueFormatter, TCollection, TBuilder>(
            ref Reader reader, ref TCollection value)
            where TKeyFormatter : struct, INinoFormatter<TKey>
            where TValueFormatter : struct, INinoFormatter<TValue>
            where TCollection : class
            where TBuilder : struct, IImmutableBuilder<KeyValuePair<TKey, TValue>, TCollection>
        {
            if (NinoTreeInput<TKey>.ReadsRaw<TKeyFormatter>() && NinoTreeInput<TValue>.ReadsRaw<TValueFormatter>())
            {
                var original = reader;
                if (TryReadCached<KeyValuePair<TKey, TValue>, TCollection, TBuilder>(ref reader,
                        Unsafe.SizeOf<TKey>() + Unsafe.SizeOf<TValue>(), out var payload, out var cached))
                    value = cached;
                else
                {
                    // Decode compact wire pairs through their formatter, including pairs with CLR padding.
                    var built = ReadItems<KeyValuePair<TKey, TValue>,
                        KeyValuePairFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>, TCollection, TBuilder>(ref original);
                    value = ImmutableReadCache<TCollection>.Remember(payload, built);
                }
                return;
            }

            value = ReadItems<KeyValuePair<TKey, TValue>,
                KeyValuePairFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>, TCollection, TBuilder>(ref reader);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool TryReadCached<T, TCollection, TBuilder>(
            ref Reader reader, int stride, out ReadOnlySpan<byte> payload, out TCollection value)
            where TCollection : class
            where TBuilder : struct, IImmutableBuilder<T, TCollection>
        {
            int count = reader.ReadLength(stride);
            if (count <= 0)
            {
                payload = default;
                value = count == 0 ? default(TBuilder).Empty : null;
                return true;
            }

            payload = reader.ReadRaw(count * stride);
            value = ImmutableReadCache<TCollection>.Find(payload);
            return value != null;
        }

        internal static TCollection ReadItems<T, TFormatter, TCollection, TBuilder>(ref Reader reader)
            where TFormatter : struct, INinoFormatter<T>
            where TCollection : class
            where TBuilder : struct, IImmutableBuilder<T, TCollection>
        {
            var items = NinoTreeInput<T>.ReadRented<TFormatter>(ref reader, out int count);
            if (items == null)
                return null;

            try
            {
                return default(TBuilder).Build(items, count);
            }
            finally
            {
                NinoTreeInput<T>.ReturnRented(items);
            }
        }

        // Sorting and some public builders need random access to the whole run.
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

        // The span overloads of ImmutableStack.Create and ImmutableQueue.Create are absent on older Mono.
#if NET8_0_OR_GREATER
        internal static bool TryReadSequence<T, TFormatter>(ref Reader reader, out ReadOnlySpan<T> items)
#else
        internal static bool TryReadSequence<T, TFormatter>(ref Reader reader, out T[] items)
#endif
            where TFormatter : struct, INinoFormatter<T>
        {
#if NET8_0_OR_GREATER
            // The input may start at an odd offset. Keep an aligned array on 32-bit targets.
            if (IntPtr.Size == 8 && NinoTreeInput<T>.ReadsRaw<TFormatter>())
            {
                int count = reader.ReadLength(Unsafe.SizeOf<T>());
                if (count <= 0)
                {
                    items = default;
                    return count == 0;
                }

                var bytes = reader.ReadRaw(count * Unsafe.SizeOf<T>());
                items = MemoryMarshal.CreateReadOnlySpan(ref Unsafe.As<byte, T>(ref MemoryMarshal.GetReference(bytes)), count);
                return true;
            }
#endif
            var array = Read<T, TFormatter>(ref reader);
            items = array;
            return array != null;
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
                throw new Nino.Core.NinoDataException(
                    $"Nino: the data holds a null key for {type.FullName}, which takes none.");
            }
            catch (ArgumentException)
            {
                DuplicateKey(type);
            }
        }

        public static void DuplicateKey(Type type) =>
            throw new Nino.Core.NinoDataException(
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
            public ulong Probe;
            public TCollection Value;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static TCollection Find(ReadOnlySpan<byte> payload)
        {
            var entry = _last;
            return entry?.Value != null && entry.Length == payload.Length &&
                   payload.SequenceEqual(entry.Bytes.AsSpan(0, entry.Length))
                ? entry.Value
                : null;
        }

        public static TCollection Remember(ReadOnlySpan<byte> payload, TCollection value)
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
                    entry.Value = null;
                    return value;
                }
            }
            if (entry.Bytes.Length < payload.Length)
                entry.Bytes = new byte[Math.Min(MaxBytes, Math.Max(payload.Length, entry.Bytes.Length * 2))];
            payload.CopyTo(entry.Bytes);
            entry.Length = payload.Length;
            entry.Value = value;
            return value;
        }
    }

}
