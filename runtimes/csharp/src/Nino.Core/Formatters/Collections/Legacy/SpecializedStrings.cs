using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Runtime.CompilerServices;
using Nino.Core.CompilerServices;
using Nino.Core.Internal;
using StringEntry = System.Collections.Generic.KeyValuePair<string, string>;
using NameEntry = System.Collections.Generic.KeyValuePair<string, string[]>;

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

            [MethodImpl(MethodImplOptions.NoInlining)]
            public StringDictionary Commit(KeyValuePair<string, string>[] items, int count)
            {
                var map = _current ?? new StringDictionary();
                var guard = LegacyHashGuard.ForStrings(map, count);
                var keys = new HashSet<string>(StringComparer.Ordinal);
                var entries = items.AsSpan(0, count);
                new NinoGather.Adds<(LegacyHashGuard, HashSet<string>), StringEntry, CheckStringEntry>((guard, keys))
                    .Add(entries);

                map.Clear();
                new NinoGather.Adds<(StringDictionary, LegacyHashGuard), StringEntry, InsertStringEntry>((map, guard))
                    .Add(entries);
                guard?.UpdateBuckets();
                return map;
            }
        }

        private readonly struct CheckStringEntry : INinoAdder<(LegacyHashGuard Guard, HashSet<string> Keys), StringEntry>
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Add((LegacyHashGuard Guard, HashSet<string> Keys) target, StringEntry item)
            {
                if (item.Key == null)
                    NinoThrow.NullKey(typeof(StringDictionary));
                string key = item.Key.ToLowerInvariant();
                target.Guard?.Add(key);
                if (!target.Keys.Add(key))
                    NinoThrow.DuplicateKey(typeof(StringDictionary));
            }
        }

        private readonly struct InsertStringEntry : INinoAdder<(StringDictionary Map, LegacyHashGuard Guard), StringEntry>
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Add((StringDictionary Map, LegacyHashGuard Guard) target, StringEntry item)
            {
                target.Guard?.AddBucket(item.Key.ToLowerInvariant());
                target.Map.Add(item.Key, item.Value);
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
                WriteNames(value, ref writer);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteNames(NameValueCollection value, ref Writer writer) =>
            NinoGather.Write<NameEntry,
                KeyValuePairFormatter<string, string[], StringFormatter, ArrayFormatter<string, StringFormatter>>,
                Names>(new(value), value.Count, ref writer);

        public void Deserialize(ref Reader reader, ref NameValueCollection value)
        {
            if (reader.TryReadLengthOrDiscard(ref value, 1 + NinoWire.LengthSize, out int count))
                value = NinoGather.ReadStaged<KeyValuePair<string, string[]>,
                    KeyValuePairFormatter<string, string[], StringFormatter, ArrayFormatter<string, StringFormatter>>,
                    Destination, NameValueCollection>(new(value), count, ref reader);
        }

        private struct Names : INinoGatherSource<NameEntry>, LegacyItems.IProjection<NameEntry>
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

            public int Fill(Span<NameEntry> chunk) =>
                LegacyItems.Fill<NameEntry, Names, LegacyItems.ProjectUntilEnd>(_keys, chunk, ref this);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public NameEntry Get(IEnumerator keys) => new((string)keys.Current, _names.GetValues(_index++));

            public void Finish() => LegacyItems.FinishProjected(_keys);
        }

        private readonly struct Destination : INinoStagedTarget<KeyValuePair<string, string[]>, NameValueCollection>
        {
            private readonly NameValueCollection _current;

            public Destination(NameValueCollection current) => _current = current;

            [MethodImpl(MethodImplOptions.NoInlining)]
            public NameValueCollection Commit(KeyValuePair<string, string[]>[] items, int count)
            {
                var names = _current ?? new NameValueCollection();
                var guard = LegacyHashGuard.ForNames(names, count);
                var entries = items.AsSpan(0, count);
                new NinoGather.Adds<LegacyHashGuard, NameEntry, CheckNameEntry>(guard).Add(entries);

                names.Clear();
                var target = new InsertNames(names, guard);
                NinoGather.Deliver<NameEntry, InsertNames>(ref target, entries);
                guard?.UpdateBuckets();
                return names;
            }
        }

        private readonly struct CheckNameEntry : INinoAdder<LegacyHashGuard, NameEntry>
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Add(LegacyHashGuard guard, NameEntry entry)
            {
                guard?.Add(entry.Key);
                var values = entry.Value;
                if (values != null && (values.Length == 0 || Array.IndexOf(values, null, 1) >= 0))
                    NinoThrow.InvalidNameValues();
            }
        }

        private struct InsertNames : NinoGather.INativeTarget<NameEntry>
        {
            private readonly NameValueCollection _names;
            private readonly LegacyHashGuard _guard;
            private int _count;

            public InsertNames(NameValueCollection names, LegacyHashGuard guard)
            {
                _names = names;
                _guard = guard;
                _count = 0;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Add(NameEntry entry)
            {
                var values = entry.Value;
                _guard?.AddBucket(entry.Key);
                if (values == null)
                    _names.Add(entry.Key, null);
                else if (values[0] == null)
                    _names.Set(entry.Key, null);
                else
                    _names.Add(entry.Key, values[0]);
                if (_names.Count != ++_count)
                    NinoThrow.DuplicateKey(typeof(NameValueCollection));
                if (values != null)
                    new NinoGather.Adds<(NameValueCollection, string), string, AppendValue>((_names, entry.Key))
                        .Add(values.AsSpan(1));
            }
        }

        private readonly struct AppendValue : INinoAdder<(NameValueCollection Names, string Key), string>
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Add((NameValueCollection Names, string Key) target, string value) =>
                target.Names.Add(target.Key, value);
        }
    }
}
