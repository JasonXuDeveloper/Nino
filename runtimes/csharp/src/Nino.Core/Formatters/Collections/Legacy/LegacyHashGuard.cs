using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Nino.Core.Internal;
using OrderedMap = System.Collections.Specialized.OrderedDictionary;

namespace Nino.Core
{
    // The legacy maps hide their comparer and backing table. Read typed fields by name, with no memory-layout
    // assumptions. If the fields are unavailable, accept only a run that fits within the collision budget.
    internal sealed class LegacyHashGuard
    {
        private static readonly FieldInfo HashtableEquality = Field(typeof(Hashtable), "_keycomparer", "keycomparer");
        private static readonly FieldInfo Buckets = Field(typeof(Hashtable), "_buckets", "buckets");
        private static readonly FieldInfo OrderedEquality = Field(typeof(OrderedMap), "_comparer");
        private static readonly FieldInfo OrderedTable = Field(typeof(OrderedMap), "_objectsTable");
        private static readonly FieldInfo HybridIgnoreCase = Field(typeof(HybridDictionary), "caseInsensitive", "_caseInsensitive");
        private static readonly FieldInfo HybridTable = Field(typeof(HybridDictionary), "hashtable", "_hashtable");
        private static readonly FieldInfo BaseTable = Field(typeof(DictionaryBase), "_hashtable", "hashtable");
        private static readonly FieldInfo NameEquality = Field(typeof(NameObjectCollectionBase), "_keyComparer", "keyComparer");
        private static readonly FieldInfo NameTable = Field(typeof(NameObjectCollectionBase), "_entriesTable", "entriesTable");
        private static readonly FieldInfo StringTable = Field(typeof(StringDictionary), "contents", "_contents");

        private readonly Dictionary<int, int> _counts;
        private readonly List<int> _inserted;
        private readonly IEqualityComparer _comparer;
        private readonly FieldInfo _tableField;
        private readonly object _owner;
        private int _capacity;

        private LegacyHashGuard(object owner, IEqualityComparer comparer, FieldInfo tableField, int count)
        {
            _owner = owner;
            _comparer = comparer;
            _tableField = tableField;
            // The run is fully decoded. Size only the scratch storage: changing the destination's capacity
            // would change which initial buckets the collision check sees.
            _counts = new Dictionary<int, int>(count, default(SaltedHashes));
            if (owner is ListDictionary)
                return;
            _inserted = new List<int>(count);
            if (Buckets == null || !Buckets.FieldType.IsArray ||
                (tableField == null ? !(owner is Hashtable) : tableField.FieldType != typeof(Hashtable)))
                NinoThrow.LegacyStorageUnavailable(owner.GetType());
        }

        internal static FieldInfo Field(
            [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.NonPublicFields)] Type owner,
            string name, string alternate = null)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            return owner.GetField(name, flags) ?? (alternate == null ? null : owner.GetField(alternate, flags));
        }

        internal static IEqualityComparer OrderedComparer(OrderedMap map) =>
            Equality(map, OrderedEquality);

        internal static LegacyHashGuard ForDictionary(IDictionary map, int count)
        {
            if (WithinBudget(count))
                return null;

            if (map is Hashtable table)
                return new LegacyHashGuard(map, TableEquality(table), null, count);
            if (map is OrderedMap ordered)
                return new LegacyHashGuard(map, OrderedComparer(ordered), OrderedTable, count);
            if (map is HybridDictionary hybrid)
            {
                if (HybridIgnoreCase?.FieldType != typeof(bool))
                    NinoThrow.LegacyStorageUnavailable(map.GetType());
                bool ignoreCase = (bool)HybridIgnoreCase.GetValue(hybrid);
                return new LegacyHashGuard(map, ignoreCase ? StringComparer.OrdinalIgnoreCase : null, HybridTable, count);
            }
            if (map is DictionaryBase)
            {
                if (BaseTable?.FieldType != typeof(Hashtable))
                    NinoThrow.LegacyStorageUnavailable(map.GetType());
                var inner = (Hashtable)BaseTable.GetValue(map);
                return new LegacyHashGuard(map, inner == null ? null : TableEquality(inner), BaseTable, count);
            }
            // Large exact SortedList and ListDictionary runs were handled by LegacyOrderedStorage.
            NinoThrow.LegacyStorageUnavailable(map.GetType());
            return null;
        }

        private static IEqualityComparer TableEquality(Hashtable table)
        {
            // A subclass can override GetHash independently of the equality comparer in the base field.
            if (table.GetType() != typeof(Hashtable))
                NinoThrow.LegacyStorageUnavailable(table.GetType());
            return Equality(table, HashtableEquality);
        }

        internal static LegacyHashGuard ForList(IDictionary list, int count) => new LegacyHashGuard(list, null, null, count);

        internal static LegacyHashGuard ForNames(NameValueCollection names, int count) =>
            WithinBudget(count) ? null : new LegacyHashGuard(names, Equality(names, NameEquality), NameTable, count);

        internal static LegacyHashGuard ForStrings(StringDictionary strings, int count) =>
            WithinBudget(count) ? null : new LegacyHashGuard(strings, null, StringTable, count);

        private static bool WithinBudget(int count) => count - 1 <= NinoLimits.MaxHashCollisions;

        private static IEqualityComparer Equality(object value, FieldInfo field)
        {
            if (field?.FieldType != typeof(IEqualityComparer))
                NinoThrow.LegacyStorageUnavailable(value.GetType());
            return (IEqualityComparer)field.GetValue(value);
        }

        // Count equal hashes before modifying a reused destination. The null name occupies a separate slot.
        public void Add(object key)
        {
            if (key != null)
                Count(Hash(key));
        }

        // Also check initial buckets in the actual table. Hashtable grows to a new prime and rehashes; remap only
        // after such a growth (or when a HybridDictionary moves its short list into the first table).
        public void AddBucket(object key)
        {
            if (key == null)
                return;
            UpdateBuckets();
            int hash = Hash(key);
            if (_capacity != 0)
                Count(hash % _capacity);
            _inserted.Add(hash);
        }

        public void UpdateBuckets()
        {
            var table = _tableField == null ? (Hashtable)_owner : (Hashtable)_tableField.GetValue(_owner);
            int capacity = table == null ? 0 : ((Array)Buckets.GetValue(table))?.Length ?? 0;
            if (capacity != _capacity)
            {
                _counts.Clear();
                if (capacity != 0)
                    foreach (int inserted in _inserted)
                        Count(inserted % capacity);
                _capacity = capacity;
            }
        }

        private int Hash(object key) => (_comparer != null ? _comparer.GetHashCode(key) : key.GetHashCode()) & int.MaxValue;

        private void Count(int bucket)
        {
            _counts.TryGetValue(bucket, out int others);
            if (others > NinoLimits.MaxHashCollisions)
                NinoThrow.HashFlood(_owner.GetType());
            _counts[bucket] = others + 1;
        }

        private readonly struct SaltedHashes : IEqualityComparer<int>
        {
            public bool Equals(int left, int right) => left == right;
            public int GetHashCode(int hash) => HashCode.Combine(hash);
        }
    }
}
