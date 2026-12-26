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
            {
                // The caller's reader keeps its address: it can be a body's local one (FormatterTraits.Flat).
                Reader copy = default;
                reader.CopyTo(ref copy);
                ReadNewUnknown(ref value, length, ref copy);
                copy.CopyTo(ref reader);
            }
            else
                ReadPairs(ref value, length, ref reader, plain);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ReadNewUnknown(ref TDictionary value, int length, ref Reader reader) =>
            ReadPairs(ref value, length, ref reader, IsPlainDictionary);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ReadPairs(ref TDictionary value, int length, ref Reader reader, bool plain)
        {
            // Pairs holding strings need only the data and its remaining length.
            if (NinoDictionary<TKey, TValue, TKeyFormatter, TValueFormatter>.CursorPairs)
            {
                if (value == null && plain)
                    reader.UnsafeAdvance(NinoDictionary<TKey, TValue, TKeyFormatter, TValueFormatter>.ReadNewCursor(
                        ref Unsafe.As<TDictionary, Dictionary<TKey, TValue>>(ref value), length, ref reader.Peek(),
                        reader.Remaining));
                else
                    reader.UnsafeAdvance(ReadCursor(ref value, length, ref reader.Peek(), reader.Remaining, plain));
                return;
            }

            Fill(ref value, length, ref reader, plain);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int ReadCursor(scoped ref TDictionary value, int length, ref byte data, int available,
            bool plain)
        {
            var reader = new Reader(MemoryMarshal.CreateReadOnlySpan(ref data, available));
            Fill(ref value, length, ref reader, plain);
            return available - reader.Remaining;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Fill(ref TDictionary value, int length, ref Reader reader, bool plain) =>
            NinoMapDestination.Read(ref value, length, ref reader,
                new NinoDictionary<TKey, TValue, TKeyFormatter, TValueFormatter>.MergeDestination<TDictionary>(plain));
    }
}
