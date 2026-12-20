using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using Nino.Core.CompilerServices;
using Nino.Core.Internal;

namespace Nino.Core
{
    /// <summary>StringDictionary uses ordinary string pairs and its invariant lowercase key normalization.</summary>
    public struct StringDictionaryFormatter : INinoFormatter<StringDictionary>
    {
        public void Serialize(StringDictionary value, ref Writer writer)
        {
            if (!writer.TryWriteNullLength(value))
                NinoGather.Write<KeyValuePair<string, string>,
                    KeyValuePairFormatter<string, string, StringFormatter, StringFormatter>,
                    LegacyItems.Enumerated<KeyValuePair<string, string>, StringPair, LegacyItems.ProjectUntilEnd>>(new(value.GetEnumerator()),
                    value.Count, ref writer);
        }

        public void Deserialize(ref Reader reader, ref StringDictionary value)
        {
            if (reader.TryReadLengthOrDiscard(ref value, 2, out int count))
                value = NinoGather.ReadStaged<KeyValuePair<string, string>,
                    KeyValuePairFormatter<string, string, StringFormatter, StringFormatter>, Destination, StringDictionary>(
                    new(value), count, ref reader);
        }

        private readonly struct Destination : INinoStagedTarget<KeyValuePair<string, string>, StringDictionary>
        {
            private readonly StringDictionary _current;

            public Destination(StringDictionary current) => _current = current;

            public StringDictionary Commit(KeyValuePair<string, string>[] items, int count)
            {
                var map = _current ?? new StringDictionary();
                var guard = LegacyHashGuard.ForStrings(map, count);
                var keys = new HashSet<string>(StringComparer.Ordinal);
                for (int i = 0; i < count; i++)
                {
                    var item = items[i];
                    if (item.Key == null)
                        NinoThrow.NullKey(typeof(StringDictionary));
                    string key = item.Key.ToLowerInvariant();
                    guard?.Add(key);
                    if (!keys.Add(key))
                        NinoThrow.DuplicateKey(typeof(StringDictionary));
                }

                map.Clear();
                for (int i = 0; i < count; i++)
                {
                    var item = items[i];
                    guard?.AddBucket(item.Key.ToLowerInvariant());
                    map.Add(item.Key, item.Value);
                }
                guard?.UpdateBuckets();
                return map;
            }
        }

        private readonly struct StringPair : LegacyItems.IProjection<KeyValuePair<string, string>>
        {
            public KeyValuePair<string, string> Get(IEnumerator items)
            {
                if (items is IDictionaryEnumerator entries)
                    return new KeyValuePair<string, string>((string)entries.Key, (string)entries.Value);

                var pair = (DictionaryEntry)items.Current;
                return new KeyValuePair<string, string>((string)pair.Key, (string)pair.Value);
            }
        }
    }

    /// <summary>An ordered sequence of pairs of a name and that name's string sequence.</summary>
    public struct NameValueCollectionFormatter : INinoFormatter<NameValueCollection>
    {
        public void Serialize(NameValueCollection value, ref Writer writer)
        {
            if (!writer.TryWriteNullLength(value))
                NinoGather.Write<KeyValuePair<string, string[]>,
                    KeyValuePairFormatter<string, string[], StringFormatter, ArrayFormatter<string, StringFormatter>>,
                    Names>(new(value), value.Count, ref writer);
        }

        public void Deserialize(ref Reader reader, ref NameValueCollection value)
        {
            if (reader.TryReadLengthOrDiscard(ref value, 1 + NinoWire.LengthSize, out int count))
                value = NinoGather.ReadStaged<KeyValuePair<string, string[]>,
                    KeyValuePairFormatter<string, string[], StringFormatter, ArrayFormatter<string, StringFormatter>>,
                    Destination, NameValueCollection>(new(value), count, ref reader);
        }

        private struct Names : INinoGatherSource<KeyValuePair<string, string[]>>
        {
            private readonly NameValueCollection _names;
            private readonly IEnumerator _keys;
            private int _index;

            public Names(NameValueCollection names)
            {
                _names = names;
                _keys = names.GetEnumerator();
                _index = 0;
            }

            public int Fill(Span<KeyValuePair<string, string[]>> chunk)
            {
                int i = 0;
                while (i < chunk.Length && _keys.MoveNext())
                    chunk[i++] = new KeyValuePair<string, string[]>((string)_keys.Current, _names.GetValues(_index++));
                return i;
            }

            public void Finish()
            {
                bool more;
                try
                {
                    more = _keys.MoveNext();
                }
                finally
                {
                    (_keys as IDisposable)?.Dispose();
                }
                if (more)
                    NinoThrow.ModifiedDuringWrite();
            }
        }

        private readonly struct Destination : INinoStagedTarget<KeyValuePair<string, string[]>, NameValueCollection>
        {
            private readonly NameValueCollection _current;

            public Destination(NameValueCollection current) => _current = current;

            public NameValueCollection Commit(KeyValuePair<string, string[]>[] items, int count)
            {
                var names = _current ?? new NameValueCollection();
                var guard = LegacyHashGuard.ForNames(names, count);
                for (int i = 0; i < count; i++)
                {
                    var entry = items[i];
                    guard?.Add(entry.Key);
                    if (entry.Value == null)
                        continue;
                    if (entry.Value.Length == 0)
                        NinoThrow.InvalidNameValues();
                    for (int j = 1; j < entry.Value.Length; j++)
                        if (entry.Value[j] == null)
                            NinoThrow.InvalidNameValues();
                }

                names.Clear();
                for (int i = 0; i < count; i++)
                {
                    var entry = items[i];
                    var values = entry.Value;
                    guard?.AddBucket(entry.Key);
                    if (values == null)
                        names.Add(entry.Key, null);
                    else if (values[0] == null)
                        names.Set(entry.Key, null);
                    else
                        names.Add(entry.Key, values[0]);
                    if (names.Count != i + 1)
                        NinoThrow.DuplicateKey(typeof(NameValueCollection));
                    if (values != null)
                        for (int j = 1; j < values.Length; j++)
                            names.Add(entry.Key, values[j]);
                }
                guard?.UpdateBuckets();
                return names;
            }
        }
    }
}
