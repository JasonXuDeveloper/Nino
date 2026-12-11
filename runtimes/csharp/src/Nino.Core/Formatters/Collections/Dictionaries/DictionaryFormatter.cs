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
            DictionaryFormatter<Dictionary<TKey, TValue>, TKey, TValue, TKeyFormatter, TValueFormatter>
                .Read(ref reader, ref value, plain: true);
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
        private static readonly bool IsPlainDictionary = typeof(TDictionary) == typeof(Dictionary<TKey, TValue>);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Serialize(TDictionary value, ref Writer writer)
        {
            if (!writer.TryWriteNullLength(value))
            {
                // Supply the facts separately. The shared dictionary writer need not query the layout of MapEntry.
                bool raw = RawFormatter.Is<TKey, TKeyFormatter>() && RawFormatter.Is<TValue, TValueFormatter>();
                bool useCursor = !RuntimeHelpers.IsReferenceOrContainsReferences<TKey>() &&
                                 !RuntimeHelpers.IsReferenceOrContainsReferences<TValue>() ||
                                 NinoItems.Pair<TKey, TValue, TKeyFormatter, TValueFormatter>();
                NinoDictionary<TKey, TValue, TKeyFormatter, TValueFormatter>.Write(value, ref writer, raw, useCursor);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Deserialize(ref Reader reader, ref TDictionary value) => Read(ref reader, ref value, plain: false);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void Read(ref Reader reader, ref TDictionary value, bool plain)
        {
            if (!reader.TryReadLengthOrDiscard(ref value,
                    NinoDictionary<TKey, TValue, TKeyFormatter, TValueFormatter>.MinPairSize, out int length))
                return;

            if (!plain && value == null)
                ReadNewUnknown(ref value, length, ref reader);
            else
                ReadPairs(ref value, length, ref reader, plain);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ReadNewUnknown(ref TDictionary value, int length, ref Reader reader) =>
            ReadPairs(ref value, length, ref reader, IsPlainDictionary);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ReadPairs(ref TDictionary value, int length, ref Reader reader, bool plain)
        {
            // The cursor kernel needs only the data and its remaining length when it fills a new dictionary.
            if (NinoKind<TKeyFormatter>.Strings || NinoKind<TValueFormatter>.Strings)
            {
                if (value == null && plain &&
                    NinoDictionary<TKey, TValue, TKeyFormatter, TValueFormatter>.CursorPairs)
                    reader.UnsafeAdvance(NinoDictionary<TKey, TValue, TKeyFormatter, TValueFormatter>.ReadNewStrings(
                        ref Unsafe.As<TDictionary, Dictionary<TKey, TValue>>(ref value), length, ref reader.Peek(),
                        reader.Remaining));
                else
                    ReadStrings(ref value, length, ref reader, plain);
                return;
            }

            Fill(ref value, length, ref reader, plain);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ReadStrings(scoped ref TDictionary value, int length, ref Reader reader, bool plain)
        {
            Reader copy = reader;
            Fill(ref value, length, ref copy, plain);
            reader = copy;
        }

        /// <summary>Fills <paramref name="value"/> (created if null) with <paramref name="length"/> pairs.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Fill(ref TDictionary value, int length, ref Reader reader, bool plain)
        {
            var dictionary = value;
            if (dictionary == null && plain)
            {
                // A new plain dictionary, sized for the pairs: filled without the merge of Refill.
                var created = NinoDictionary<TKey, TValue, TKeyFormatter, TValueFormatter>.Create(length, reader.Remaining);
                NinoDictionary<TKey, TValue, TKeyFormatter, TValueFormatter>.Read(created, length, ref reader,
                    unpublished: true);
                value = Unsafe.As<TDictionary>(created);
                return;
            }

            // Derived dictionaries may have their own comparer or initial contents. Keep their refill path,
            // and publish an instance created here only after it succeeds.
            bool createdHere = dictionary == null;
            dictionary ??= NinoActivator<TDictionary>.Create();
            // Through a copy: the reader's own address must not reach a call that is not inlined (see
            // NinoObject.ReadBody), or none of its fields stay in registers in the caller.
            Reader copy = reader;
            NinoDictionary<TKey, TValue, TKeyFormatter, TValueFormatter>.Refill(dictionary, length, ref copy);
            reader = copy;
            if (createdHere)
                value = dictionary;
        }
    }
}
