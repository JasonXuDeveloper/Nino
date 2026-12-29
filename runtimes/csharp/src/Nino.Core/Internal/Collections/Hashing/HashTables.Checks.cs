using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Nino.Core.CompilerServices;
using HashOffsets = Nino.Core.Internal.CollectionViews.HashOffsets;

namespace Nino.Core.Internal
{
    // The startup checks behind HashTables' flags (static fields in HashTables.cs).
    internal static partial class HashTables
    {
        // Hash codes that fill several buckets twice, negative ones (masked on the old implementations) and longs whose
        // halves cancel out.
        private static long[] CheckValues()
        {
            var values = new long[64];
            for (int i = 0; i < 60; i++)
                values[i] = i * 37L - 900;
            values[60] = long.MinValue;
            values[61] = long.MaxValue;
            values[62] = 1L << 33;
            values[63] = (1L << 32) + 1;
            return values;
        }

        // A table's shape with one of the hashings to try, and no limit to the checks' own keys that share a bucket: a
        // low MaxHashCollisions failed the checks, and every table was then filled one key at a time.
        private readonly struct Trial<TShape> : IHashTableShape where TShape : struct, IHashTableShape
        {
            private readonly int _hashing;

            public Trial(int hashing) => _hashing = hashing;
            public ref readonly HashOffsets At => ref default(TShape).At;
            public bool IsSet => default(TShape).IsSet;
            public bool LinkFirst => default(TShape).LinkFirst;
            public int Mask => HashTables.Mask(_hashing);
            public int Bias => HashTables.Bias(_hashing);
            public int MaxCollisions => int.MaxValue;
        }

        private static bool CheckSet(int hashing)
        {
            var values = CheckValues();
            var set = new HashSet<long>();
            set.EnsureCapacity(values.Length);
            // Filled as a read fills it (its entries, then Link), with this hashing.
            if (ObjectFields.At<object>(set, SetFields.Buckets) is not int[] || !Empty(set, values.Length))
                return false;
            var entries = Entries(set);
            for (int i = 0; i < values.Length; i++)
                entries[i].Value = values[i];
            Link<long, long, Trial<SetShape>>(set, new Trial<SetShape>(hashing), values.Length);
            if (set.Count != values.Length)
                return false;
            if (!ObjectTypes.MatchesOrder<long>(set, values))
                return false;
            foreach (long value in values)
                if (!set.Contains(value))
                    return false;
            if (set.Contains(5) || !set.SetEquals(new HashSet<long>(values)) || !set.Add(5) || set.Add(values[3]) ||
                !set.Remove(values[0]) || set.Contains(values[0]) || !set.Contains(5) ||
                set.Count != values.Length)
                return false;
            return true;
        }

        private static bool CheckMap(int hashing)
        {
            var keys = CheckValues();
            var dictionary = new Dictionary<long, int>(keys.Length);
            // As CheckSet.
            if (ObjectFields.At<object>(dictionary, MapFields.Buckets) is not int[] || !Empty(dictionary, keys.Length))
                return false;
            var entries = Entries(dictionary);
            for (int i = 0; i < keys.Length; i++)
            {
                entries[i].Key = keys[i];
                entries[i].Value = i;
            }

            Link<long, int, Trial<MapShape>>(dictionary, new Trial<MapShape>(hashing), keys.Length);
            if (dictionary.Count != keys.Length)
                return false;
            int index = 0;
            foreach (var pair in dictionary)
            {
                if (pair.Key != keys[index] || pair.Value != index)
                    return false;
                index++;
            }

            for (int i = 0; i < keys.Length; i++)
                if (!dictionary.TryGetValue(keys[i], out int value) || value != i)
                    return false;
            if (dictionary.ContainsKey(5) || !dictionary.Remove(keys[0]) || dictionary.ContainsKey(keys[0]))
                return false;
            dictionary.Add(5, 50);
            dictionary[keys[3]] = 30;
            return dictionary.Count == keys.Length && dictionary[5] == 50 && dictionary[keys[3]] == 30;
        }

        // Keys of both kinds of hashing (boxed: hashed by their value): strings, longs that fill buckets twice, and
        // longs that all hash to 0 (their halves cancel out), sharing one chain.
        private static object[] ReferenceKeys()
        {
            var keys = new object[40];
            for (int i = 0; i < keys.Length; i++)
                keys[i] = (i % 3) switch
                {
                    0 => "k" + i,
                    1 => i * 37L - 700,
                    _ => (long)i << 32 | (uint)i,
                };
            return keys;
        }

        private static bool CheckMapReferences() => CheckMapOf(ReferenceKeys(), "x", "y");

        private static bool CheckMapStrings() => CheckMapOf(StringKeys(), "x", "y");

        private static IEqualityComparer<string> FindGuardedMapComparer()
        {
            IEqualityComparer<string> comparer = null;
            return GuardsStrings && MapReferences && MapFields.Comparer >= 0 &&
                   ObjectTypes.Passes(() => CheckGuardedMapStrings(out comparer)) ? comparer : null;
        }

        private static bool CheckGuardedMapStrings(out IEqualityComparer<string> actual)
        {
            actual = null;
            var comparer = StringComparer.InvariantCulture;
            var marker = new Dictionary<string, string>(comparer);
            if (!ObjectFields.Holds(marker, MapFields.Comparer, comparer))
                return false;

            // Use the runtime's own entries as the oracle, independent of the configured collision limit.
            var keys = StringKeys();
            var dictionary = new Dictionary<string, string>(keys.Length);
            foreach (string key in keys)
                dictionary.Add(key, key);
            actual = ObjectFields.At<IEqualityComparer<string>>(dictionary, MapFields.Comparer);
            if (actual == null)
                return false;
            var fresh = new Dictionary<string, string>(keys.Length, actual);
            if (!ReferenceEquals(fresh.Comparer, EqualityComparer<string>.Default) ||
                !ObjectFields.Holds(fresh, MapFields.Comparer, actual) || !Empty(fresh, keys.Length))
                return false;
            var entries = Entries(dictionary);
            var buckets = ObjectFields.At<int[]>(dictionary, MapFields.Buckets);
            var expected = new int[buckets.Length];
            ulong multiplier = MapFields.FastMod >= 0 ? ObjectFields.At<ulong>(dictionary, MapFields.FastMod) : 0;
            for (int i = 0; i < keys.Length; i++)
            {
                int hash = actual.GetHashCode(keys[i]) & MapMask;
                uint bucket = Bucket((uint)hash, (uint)buckets.Length, multiplier);
                if (!ReferenceEquals(entries[i].Key, keys[i]) || !ReferenceEquals(entries[i].Value, keys[i]) ||
                    entries[i].HashCode != hash || entries[i].Next != expected[bucket] - MapBias)
                    return false;
                expected[bucket] = i + MapBias;
            }
            return expected.AsSpan().SequenceEqual(buckets);
        }

        private static bool CheckMapOf<TKey>(TKey[] keys, TKey absent, TKey added)
        {
            var dictionary = new Dictionary<TKey, string>(keys.Length);
            if (!Empty(dictionary, keys.Length))
                return false;
            var entries = Entries(dictionary);
            for (int i = 0; i < keys.Length; i++)
            {
                entries[i].Key = keys[i];
                entries[i].Value = "v" + i;
            }
            Link<TKey, string, Trial<MapShape>>(dictionary, new Trial<MapShape>(MapHashing), keys.Length);
            return CheckMapFilled(dictionary, keys, i => "v" + i, absent, added);
        }

        private static string[] StringKeys()
        {
            return ObjectTypes.ProbeNames("s", 0, 40);
        }

        // Every key found with its value, in order, through the public API, which then removes and adds as usual.
        private static bool CheckMapFilled<TKey>(Dictionary<TKey, string> dictionary, TKey[] keys,
            Func<int, string> value, TKey absent, TKey added)
        {
            if (dictionary.Count != keys.Length)
                return false;
            int index = 0;
            foreach (var pair in dictionary)
            {
                if (!Equals(pair.Key, keys[index]) || pair.Value != value(index))
                    return false;
                index++;
            }

            for (int i = 0; i < keys.Length; i++)
                if (!dictionary.TryGetValue(keys[i], out string found) || found != value(i))
                    return false;
            if (dictionary.ContainsKey(absent) || !dictionary.Remove(keys[0]) || dictionary.ContainsKey(keys[0]))
                return false;
            dictionary.Add(added, "a");
            dictionary[keys[3]] = "b";
            return dictionary.Count == keys.Length && dictionary[added] == "a" && dictionary[keys[3]] == "b";
        }

        private static bool CheckSetReferences() => CheckSetOf(ReferenceKeys(), "x", "y");

        private static bool CheckSetStrings() => CheckSetOf(StringKeys(), "x", "y");

        private static IEqualityComparer<string> FindGuardedSetComparer()
        {
            IEqualityComparer<string> comparer = null;
            return GuardsStrings && SetReferences && SetFields.Comparer >= 0 &&
                   ObjectTypes.Passes(() => CheckGuardedSetStrings(out comparer)) ? comparer : null;
        }

        private static bool CheckGuardedSetStrings(out IEqualityComparer<string> bclComparer)
        {
            bclComparer = null;
            var comparer = StringComparer.InvariantCulture;
            var marker = new HashSet<string>(comparer);
            if (!ObjectFields.Holds(marker, SetFields.Comparer, comparer))
                return false;

            var keys = StringKeys();
            keys[5] = null;
            var set = new HashSet<string>(keys);
            bclComparer = ObjectFields.At<IEqualityComparer<string>>(set, SetFields.Comparer);
            if (bclComparer == null)
                return false;
            var fresh = new HashSet<string>(keys.Length, bclComparer);
            if (!ReferenceEquals(fresh.Comparer, EqualityComparer<string>.Default) ||
                !ObjectFields.Holds(fresh, SetFields.Comparer, bclComparer) || !Empty(fresh, keys.Length))
                return false;
            var entries = Entries(set);
            var buckets = ObjectFields.At<int[]>(set, SetFields.Buckets);
            var expected = new int[buckets.Length];
            ulong multiplier = SetFields.FastMod >= 0 ? ObjectFields.At<ulong>(set, SetFields.FastMod) : 0;
            for (int i = 0; i < keys.Length; i++)
            {
                string key = keys[i];
                int hash = (key == null ? 0 : bclComparer.GetHashCode(key)) & SetMask;
                uint bucket = Bucket((uint)hash, (uint)buckets.Length, multiplier);
                if (!ReferenceEquals(key, entries[i].Value) || entries[i].HashCode != hash ||
                    entries[i].Next != expected[bucket] - SetBias)
                    return false;
                expected[bucket] = i + SetBias;
            }

            return expected.AsSpan().SequenceEqual(buckets);
        }

        private static bool CheckSetOf<T>(T[] items, T absent, T added)
        {
            // A null item too: a set holds one (a dictionary holds no null key).
            items[5] = default;
            var set = new HashSet<T>();
            set.EnsureCapacity(items.Length);
            if (!Empty(set, items.Length))
                return false;
            var entries = Entries(set);
            for (int i = 0; i < items.Length; i++)
                entries[i].Value = items[i];
            Link<T, T, Trial<SetShape>>(set, new Trial<SetShape>(SetHashing), items.Length);
            return CheckSetFilled(set, items, absent, added);
        }

        private static bool CheckSetFilled<T>(HashSet<T> set, T[] items, T absent, T added)
        {
            if (set.Count != items.Length)
                return false;
            if (!ObjectTypes.MatchesOrder<T>(set, items))
                return false;
            foreach (var item in items)
                if (!set.Contains(item))
                    return false;
            return !set.Contains(absent) && set.SetEquals(new HashSet<T>(items)) && set.Add(added) &&
                   !set.Add(items[3]) && set.Remove(items[0]) && !set.Contains(items[0]) && set.Contains(added) &&
                   set.Count == items.Length;
        }

        // Filled by the runtime: each entry's chain read back as the runtime would walk it, which reaches every
        // entry in exactly one bucket.
        private static bool CheckMapChains()
        {
            var keys = ReferenceKeys();
            var values = new string[keys.Length];
            var dictionary = new Dictionary<object, string>();
            for (int i = 0; i < keys.Length; i++)
                dictionary.Add(keys[i], values[i] = "v" + i);
            if (ObjectFields.At<int>(dictionary, MapFields.Bound) != keys.Length ||
                !(ObjectFields.At<object>(dictionary, MapFields.Entries) is Array { Length: var length }) || length < keys.Length)
                return false;
            var entries = Unsafe.As<CollectionFields.MapEntry<object, string>[]>(
                ObjectFields.At<object>(dictionary, MapFields.Entries));
            var next = new int[keys.Length];
            for (int i = 0; i < keys.Length; i++)
            {
                if (!ReferenceEquals(entries[i].Key, keys[i]) || !ReferenceEquals(entries[i].Value, values[i]))
                    return false;
                next[i] = entries[i].Next;
            }

            return Chains(next, i => dictionary.Comparer.GetHashCode(keys[i]));
        }

        private static bool CheckSetChains()
        {
            var items = ReferenceKeys();
            var set = new HashSet<object>();
            foreach (var item in items)
                set.Add(item);
            if (ObjectFields.At<int>(set, SetFields.Bound) != items.Length ||
                !(ObjectFields.At<object>(set, SetFields.Entries) is Array { Length: var length }) || length < items.Length)
                return false;
            var entries = Unsafe.As<CollectionFields.SetEntry<object>[]>(ObjectFields.At<object>(set, SetFields.Entries));
            var next = new int[items.Length];
            for (int i = 0; i < items.Length; i++)
            {
                if (!ReferenceEquals(entries[i].Value, items[i]))
                    return false;
                next[i] = entries[i].Next;
            }

            return Chains(next, i => set.Comparer.GetHashCode(items[i]));
        }

        // Each entry's next is an earlier entry (each was added to the front of its bucket) or -1, and the next of
        // no other entry: so every chain ends, and is walked as the table walks it. Keys of the same hash code share
        // a chain: the later one reaches the earlier.
        private static bool Chains(int[] next, Func<int, int> hash)
        {
            var taken = new bool[next.Length];
            for (int i = 0; i < next.Length; i++)
            {
                int at = next[i];
                if (at == -1)
                    continue;
                if (at < 0 || at >= i || taken[at])
                    return false;
                taken[at] = true;
            }

            for (int i = 0; i < next.Length; i++)
            for (int j = 0; j < i; j++)
            {
                if (hash(i) != hash(j))
                    continue;
                int at = next[i];
                while (at > j)
                    at = next[at];
                if (at != j)
                    return false;
            }

            return true;
        }
    }
}
