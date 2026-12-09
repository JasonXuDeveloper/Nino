using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core.CompilerServices;
using Nino.Core.Internal;

namespace Nino.Core
{
    /// <summary>
    /// <c>Dictionary&lt;TKey, TValue&gt;</c>: count (-1 = null), then key/value pairs. An existing dictionary is
    /// refilled in place (merged by key), keeping its comparer.
    /// </summary>
    [NinoFormatterTraits(FormatterTraits.Flat | FormatterTraits.PreservesReadContext, argumentCount: 4,
        last: FormatterTraits.Raw | FormatterTraits.String | FormatterTraits.Utf8String, previous: FormatterTraits.Raw)]
    public struct DictionaryFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>
        : INinoFormatter<Dictionary<TKey, TValue>>
        where TKeyFormatter : struct, INinoFormatter<TKey>
        where TValueFormatter : struct, INinoFormatter<TValue>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Serialize(Dictionary<TKey, TValue> value, ref Writer writer) =>
            default(DictionaryFormatter<Dictionary<TKey, TValue>, TKey, TValue, TKeyFormatter, TValueFormatter>)
                .Serialize(value, ref writer);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Deserialize(ref Reader reader, ref Dictionary<TKey, TValue> value) =>
            default(DictionaryFormatter<Dictionary<TKey, TValue>, TKey, TValue, TKeyFormatter, TValueFormatter>)
                .Deserialize(ref reader, ref value);
    }

    /// <summary>
    /// A type derived from <c>Dictionary&lt;TKey, TValue&gt;</c> (and <c>Dictionary&lt;TKey, TValue&gt;</c> itself):
    /// count (-1 = null), then key/value pairs. An existing dictionary is refilled in place (merged by key), keeping
    /// its comparer.
    /// </summary>
    [NinoFormatterTraits(FormatterTraits.Flat | FormatterTraits.PreservesReadContext, argumentCount: 5,
        last: FormatterTraits.Raw | FormatterTraits.String | FormatterTraits.Utf8String, previous: FormatterTraits.Raw)]
    public struct DictionaryFormatter<[NinoCreated] TDictionary, TKey, TValue, TKeyFormatter, TValueFormatter>
        : INinoFormatter<TDictionary>
        where TDictionary : Dictionary<TKey, TValue>
        where TKeyFormatter : struct, INinoFormatter<TKey>
        where TValueFormatter : struct, INinoFormatter<TValue>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Serialize(TDictionary value, ref Writer writer)
        {
            if (!writer.TryWriteNullLength(value))
                NinoDictionary<TKey, TValue, TKeyFormatter, TValueFormatter>.Write(value, ref writer);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Deserialize(ref Reader reader, ref TDictionary value)
        {
            if (!reader.TryReadLengthOrDiscard(ref value,
                    NinoDictionary<TKey, TValue, TKeyFormatter, TValueFormatter>.MinPairSize, out int length))
                return;

            bool stringKey = typeof(TKeyFormatter) == typeof(StringFormatter) ||
                             typeof(TKeyFormatter) == typeof(Utf8StringFormatter);
            bool stringValue = typeof(TValueFormatter) == typeof(StringFormatter) ||
                               typeof(TValueFormatter) == typeof(Utf8StringFormatter);
            if (stringKey || stringValue)
            {
                // The common fresh raw-key case has no dictionary slot or reader to pass by reference.
                if (typeof(TValueFormatter) == typeof(StringFormatter) && RawFormatter.Is<TKey, TKeyFormatter>() &&
                    typeof(TDictionary) == typeof(Dictionary<TKey, TValue>) && value == null)
                {
                    var created = CreateDictionary(length, reader.Remaining);
                    value = Unsafe.As<TDictionary>(created);
                    if (length != 0)
                        reader.UnsafeAdvance(NinoDictionary<TKey, TValue, TKeyFormatter, TValueFormatter>.ReadStrings(
                            created, length, ref reader.Peek(), reader.Remaining));
                    return;
                }

                // Keep the fill outlined for bodies with several string collections. When both sides preserve
                // context, only the current position and available bytes need to cross that boundary.
                if ((stringKey || RawFormatter.Is<TKey, TKeyFormatter>()) &&
                    (stringValue || RawFormatter.Is<TValue, TValueFormatter>()))
                    reader.UnsafeAdvance(ReadStringPayload(ref value, length, ref reader.Peek(), reader.Remaining));
                else
                    ReadStrings(ref value, length, ref reader);
                return;
            }

            Fill(ref value, length, ref reader);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int ReadStringPayload(scoped ref TDictionary value, int length, ref byte source, int available)
        {
            var reader = new Reader(MemoryMarshal.CreateReadOnlySpan(ref source, available));
            Fill(ref value, length, ref reader);
            return available - reader.Remaining;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ReadStrings(scoped ref TDictionary value, int length, ref Reader targetReader)
        {
            Reader reader = default;
            targetReader.CopyTo(ref reader);
            Fill(ref value, length, ref reader);
            reader.CopyTo(ref targetReader);
        }

        /// <summary>Fills <paramref name="value"/> (created if null) with <paramref name="length"/> pairs.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Fill(ref TDictionary value, int length, ref Reader reader)
        {
            if (value == null && typeof(TDictionary) == typeof(Dictionary<TKey, TValue>))
            {
                // A new plain dictionary, sized for the pairs: filled without the merge of Refill.
                var created = CreateDictionary(length, reader.Remaining);
                value = Unsafe.As<TDictionary>(created);
                NinoDictionary<TKey, TValue, TKeyFormatter, TValueFormatter>.Read(created, length, ref reader,
                    minPairSizeChecked: true);
                return;
            }

            value ??= NinoActivator<TDictionary>.Create();
            Refill(value, length, ref reader);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Dictionary<TKey, TValue> CreateDictionary(int length, int remaining)
        {
            int capacity = NinoDictionary<TKey, TValue, TKeyFormatter, TValueFormatter>.Capacity(length, remaining);
            return NinoLimits.Untrusted
                ? NinoSeededHash.NewDictionary<TKey, TValue>(capacity)
                : new Dictionary<TKey, TValue>(capacity);
        }

        // A refill can inline the reset and recycle paths into its caller. Keep that work behind a by-value
        // boundary, so neither those paths nor a declined inline can expose the original reader's address.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Refill(TDictionary value, int length, ref Reader targetReader)
        {
            Reader reader = default;
            targetReader.CopyTo(ref reader);
            NinoDictionary<TKey, TValue, TKeyFormatter, TValueFormatter>.Refill(value, length, ref reader,
                minPairSizeChecked: true);
            reader.CopyTo(ref targetReader);
        }
    }
}
