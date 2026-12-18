using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Nino.Core.Internal;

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
                if (SortedComparer?.FieldType != typeof(IComparer))
                {
                    if (withinBudget)
                        return false;
                    NinoThrow.LegacyStorageUnavailable(destination.GetType());
                }
                var comparer = new PairComparer((IComparer)SortedComparer.GetValue(destination));
                try
                {
                    Array.Sort(items, 0, count, comparer);
                }
                catch (InvalidOperationException error) when (error.InnerException is ArgumentException)
                {
                    NinoThrow.InvalidLegacyKey(destination.GetType());
                }
                CheckSorted(items, count, comparer, destination.GetType());
                destination.Clear();
                for (int i = 0; i < count; i++)
                    destination.Add(items[i].Key, items[i].Value);
                return true;
            }

            return false;
        }

        private static void CheckUnique(KeyValuePair<object, object>[] items, int count, IComparer comparer, Type owner)
        {
            // Comparing keys in a scratch set preserves the linked list's insertion order.
            var keys = new SortedSet<object>(new KeyComparer(comparer));
            for (int i = 0; i < count; i++)
                if (!keys.Add(items[i].Key))
                    NinoThrow.DuplicateKey(owner);
        }

        private static void CheckUniqueByHash(KeyValuePair<object, object>[] items, int count, IDictionary owner)
        {
            // Salt the scratch set's hash and count equal hashes before asking its comparer about equality.
            var guard = LegacyHashGuard.ForList(owner);
            var keys = new HashSet<object>(new SaltedKeys());
            for (int i = 0; i < count; i++)
            {
                var key = items[i].Key;
                guard.Add(key);
                if (!keys.Add(key))
                    NinoThrow.DuplicateKey(owner.GetType());
            }
        }

        private static void CheckSorted(KeyValuePair<object, object>[] items, int count, PairComparer comparer, Type owner)
        {
            for (int i = 1; i < count; i++)
                if (comparer.Compare(items[i - 1], items[i]) == 0)
                    NinoThrow.DuplicateKey(owner);
        }

        private static void Publish(ListDictionary list, KeyValuePair<object, object>[] items, int count)
        {
            object head = null;
            for (int i = count - 1; i >= 0; i--)
            {
                var node = Node.Create.Invoke(null);
                Node.Key.SetValue(node, items[i].Key);
                Node.Value.SetValue(node, items[i].Value);
                Node.Next.SetValue(node, head);
                head = node;
            }

            // Public Clear invalidates both dictionary and key/value enumerators, including when the old list is empty.
            list.Clear();
            Head.SetValue(list, head);
            Count.SetValue(list, count);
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

        private readonly struct PairComparer : IComparer<KeyValuePair<object, object>>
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
