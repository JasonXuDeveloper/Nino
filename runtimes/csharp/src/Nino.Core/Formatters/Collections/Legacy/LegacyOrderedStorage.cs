using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using Nino.Core.CompilerServices;
using Nino.Core.Internal;
using ObjectEntry = System.Collections.Generic.KeyValuePair<object, object>;

namespace Nino.Core
{
    // Public ListDictionary.Add scans the entire list; public SortedList.Add shifts an array for unsorted keys.
    // Validate the decoded run first, then install a linked list or deliver the sorted run in order.
    internal static class LegacyOrderedStorage
    {
        private static readonly FieldInfo SortedComparer = LegacyHashGuard.Field(typeof(SortedList), "comparer", "_comparer");
        private static readonly FieldInfo ListComparer = LegacyHashGuard.Field(typeof(ListDictionary), "comparer", "_comparer");
        private static readonly FieldInfo Head = LegacyHashGuard.Field(typeof(ListDictionary), "head", "_head");
        private static readonly FieldInfo Count = LegacyHashGuard.Field(typeof(ListDictionary), "count", "_count");
        private static readonly NodeFields Node = NodeFields.Find(Head?.FieldType);
        internal static readonly bool ListUsable = ObjectTypes.Passes(CheckList);
        internal static readonly bool SortedUsable = ObjectTypes.Passes(CheckSorted);

        internal static bool TryFill(IDictionary destination, KeyValuePair<object, object>[] items, int count)
        {
            bool withinBudget = count - 1 <= NinoLimits.MaxHashCollisions;
            if (!withinBudget && destination.GetType() == typeof(ListDictionary))
            {
                if (!ListUsable)
                    NinoThrow.LegacyStorageUnavailable(destination.GetType());
                var comparer = (IComparer)ListComparer.GetValue(destination);
                if (comparer != null)
                    CheckUnique(items, count, comparer, destination.GetType());
                else
                    CheckUniqueByHash(items, count, destination);
                Publish((ListDictionary)destination, items, count);
                return true;
            }

            if (destination.GetType() == typeof(SortedList))
            {
                if (!SortedUsable)
                {
                    if (withinBudget)
                        return false;
                    NinoThrow.LegacyStorageUnavailable(destination.GetType());
                }
                var list = (SortedList)destination;
                var comparer = new PairComparer((IComparer)SortedComparer.GetValue(list));
                var entries = items.AsSpan(0, count);
                var run = new NinoTreeInput<ObjectEntry>(entries);
                // A run written with the same comparer is already in order.
                if (!run.Increasing(comparer))
                {
                    Array.Sort(items, 0, count, comparer);
                    if (!run.Increasing(comparer))
                        NinoThrow.DuplicateKey(list.GetType());
                }
                if (list.Capacity < count)
                    list.Capacity = count;
                LegacyItems.Publish(entries, new AddEntry(list));
                return true;
            }

            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void CheckUnique(KeyValuePair<object, object>[] items, int count, IComparer comparer, Type owner)
        {
            // Comparing keys in a scratch set preserves the linked list's insertion order.
            var keys = new SortedSet<object>(new KeyComparer(comparer));
            new NinoGather.Adds<(SortedSet<object>, Type), ObjectEntry, CheckUniqueEntry>((keys, owner))
                .Add(items.AsSpan(0, count));
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void CheckUniqueByHash(ObjectEntry[] items, int count, IDictionary owner)
        {
            // Salt the scratch set's hash and count equal hashes before asking its comparer about equality.
            var guard = LegacyHashGuard.ForList(owner, count);
            var keys = new HashSet<object>(count, new SaltedKeys());
            new NinoGather.Adds<(HashSet<object>, LegacyHashGuard, Type), ObjectEntry, CheckHashedEntry>(
                (keys, guard, owner.GetType())).Add(items.AsSpan(0, count));
        }

        private readonly struct AddEntry : LegacyItems.ITarget<ObjectEntry>
        {
            private readonly SortedList _list;

            public AddEntry(SortedList list) => _list = list;
            public void Clear() => _list.Clear();

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Add(ObjectEntry item) => _list.Add(item.Key, item.Value);
        }

        private readonly struct CheckUniqueEntry : INinoAdder<(SortedSet<object> Keys, Type Owner), ObjectEntry>
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Add((SortedSet<object> Keys, Type Owner) target, ObjectEntry item)
            {
                if (!target.Keys.Add(item.Key))
                    NinoThrow.DuplicateKey(target.Owner);
            }
        }

        private readonly struct CheckHashedEntry : INinoAdder<(HashSet<object> Keys, LegacyHashGuard Guard, Type Owner), ObjectEntry>
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Add((HashSet<object> Keys, LegacyHashGuard Guard, Type Owner) target, ObjectEntry item)
            {
                target.Guard.Add(item.Key);
                if (!target.Keys.Add(item.Key))
                    NinoThrow.DuplicateKey(target.Owner);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Publish(ListDictionary list, KeyValuePair<object, object>[] items, int count)
        {
            Chain chain = default;
            NinoGather.Deliver<ObjectEntry, Chain>(ref chain, items.AsSpan(0, count), reverse: true);

            // Public Clear invalidates both dictionary and key/value enumerators, including when the old list is empty.
            list.Clear();
            Head.SetValue(list, chain.First);
            Count.SetValue(list, count);
        }

        private struct Chain : NinoGather.INativeTarget<ObjectEntry>
        {
            public object First;

            public void Add(ObjectEntry item)
            {
                var node = Node.Create.Invoke(null);
                Node.Key.SetValue(node, item.Key);
                Node.Value.SetValue(node, item.Value);
                Node.Next.SetValue(node, First);
                First = node;
            }
        }

        private static bool CheckSorted()
        {
            var comparer = StringComparer.OrdinalIgnoreCase;
            var list = new SortedList(comparer) { { "b", 1 }, { "A", 2 } };
            return SortedComparer?.FieldType == typeof(IComparer) &&
                   SortedComparer.GetValue(new SortedList()) is IComparer &&
                   ReferenceEquals(SortedComparer.GetValue(list), comparer) && list.IndexOfKey("a") == 0;
        }

        private static bool CheckList()
        {
            if (ListComparer?.FieldType != typeof(IComparer) ||
                Node == null || Count?.FieldType != typeof(int))
                return false;

            var comparer = StringComparer.OrdinalIgnoreCase;
            var list = new ListDictionary(comparer) { { "old", 0 } };
            var enumerator = list.GetEnumerator();
            if (!enumerator.MoveNext() || !ReferenceEquals(ListComparer.GetValue(list), comparer))
                return false;

            Publish(list, new[] { new KeyValuePair<object, object>("B", 2), new KeyValuePair<object, object>("a", 1) }, 2);
            if (list.Count != 2 || !Equals(list["b"], 2))
                return false;
            var fresh = list.GetEnumerator();
            if (!fresh.MoveNext() || !Equals(fresh.Key, "B") || !fresh.MoveNext() || !Equals(fresh.Key, "a") ||
                fresh.MoveNext())
                return false;

            try
            {
                enumerator.MoveNext();
                return false;
            }
            catch (InvalidOperationException)
            {
                return true;
            }
        }

        private sealed class NodeFields
        {
            public ConstructorInfo Create;
            public FieldInfo Key, Value, Next;

#if NET8_0_OR_GREATER
            // String-based dependencies use documentation signatures for nested types.
            [DynamicDependency(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicFields,
                "System.Collections.Specialized.ListDictionary.DictionaryNode", "System.Collections.Specialized")]
#endif
            [UnconditionalSuppressMessage("Trimming", "IL2070",
                Justification = "The node constructor and fields are kept explicitly on trimmed .NET.")]
            public static NodeFields Find(Type type)
            {
                if (type == null)
                    return null;
                var create = type.GetConstructor(Type.EmptyTypes);
                var key = type.GetField("key");
                var value = type.GetField("value");
                var next = type.GetField("next");
                return create == null || key?.FieldType != typeof(object) || value?.FieldType != typeof(object) ||
                       next?.FieldType != type
                    ? null
                    : new NodeFields { Create = create, Key = key, Value = value, Next = next };
            }
        }

        private sealed class PairComparer : IComparer<KeyValuePair<object, object>>
        {
            private readonly IComparer _comparer;
            public PairComparer(IComparer comparer) => _comparer = comparer;
            public int Compare(KeyValuePair<object, object> left, KeyValuePair<object, object> right) =>
                _comparer.Compare(left.Key, right.Key);
        }

        private readonly struct KeyComparer : IComparer<object>
        {
            private readonly IComparer _comparer;
            public KeyComparer(IComparer comparer) => _comparer = comparer;
            public int Compare(object left, object right) => _comparer.Compare(left, right);
        }

        private readonly struct SaltedKeys : IEqualityComparer<object>
        {
            bool IEqualityComparer<object>.Equals(object left, object right) => Equals(left, right);
            public int GetHashCode(object key) => HashCode.Combine(key.GetHashCode());
        }
    }
}
