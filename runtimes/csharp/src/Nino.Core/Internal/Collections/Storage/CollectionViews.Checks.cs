using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
#if NET8_0_OR_GREATER
using System.Collections.Specialized;
using System.ComponentModel;
#endif
using System.Reflection;
using System.Runtime.CompilerServices;
using Nino.Core.CompilerServices;

namespace Nino.Core.Internal
{
    // The startup checks of each candidate layout against an instance with known contents.
    internal static partial class CollectionViews
    {
        /// <summary>
        /// An <see cref="ICollection{T}"/> of <c>0, 1, 2...</c> that keeps the array a collection's constructor copies
        /// it into: the collection's own backing array on every known implementation.
        /// </summary>
        private sealed class Source : ICollection<int>
        {
            private readonly int _count;
            public int[] Target;

            public Source(int count) => _count = count;
            public int Count => _count;
            public bool IsReadOnly => true;

            public void CopyTo(int[] array, int arrayIndex)
            {
                Target = array;
                for (int i = 0; i < _count; i++)
                    array[arrayIndex + i] = i;
            }

            public IEnumerator<int> GetEnumerator()
            {
                for (int i = 0; i < _count; i++)
                    yield return i;
            }

            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
            public void Add(int item) => throw new NotSupportedException();
            public void Clear() => throw new NotSupportedException();
            public bool Contains(int item) => item >= 0 && item < _count;
            public bool Remove(int item) => throw new NotSupportedException();
        }

        // Each check reads int fields first (a reference may sit where another layout has an int, never read as
        // one), then compares references as addresses, and only then reads through the layout.

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool ProbeArrayStorage(object instance, ListOffsets at, Source source, int version)
        {
            if (!ObjectFields.MatchInts(instance, (at.Size, source.Count), (at.Version, version)) ||
                source.Target == null || !ObjectFields.Holds(instance, at.Items, source.Target))
                return false;
            ObjectFields.At<int>(instance, at.Size) = 30;
            return true;
        }

        private static bool CheckList(ListOffsets at)
        {
            var source = new Source(37);
            var list = new List<int>(source);
            for (int i = 0; i < 5; i++)
                list[i] = 100 + i; // version 5
            return ProbeArrayStorage(list, at, source, 5) && source.Target[4] == 104 &&
                   source.Target[36] == 36 && list.Count == 30 && list[29] == 29;
        }

        private static bool CheckCollection(CollectionOffsets at)
        {
            var list = new List<int> { 7, 8 };
            var array = new[] { 9 };
            return ObjectFields.Holds(new Collection<int>(list), at.Items, list) &&
                   ObjectFields.Holds(new Collection<int>(array), at.Items, array) &&
                   ObjectFields.Holds(new ReadOnlyCollection<int>(list), at.Items, list) &&
                   ObjectFields.Holds(new ReadOnlyCollection<int>(array), at.Items, array);
        }

        private static bool CheckObservableCollection()
        {
            var collection = new System.Collections.ObjectModel.ObservableCollection<int> { 7 };
            return CheckObservableList(collection);
        }

        private static bool CheckObservableList<T>(System.Collections.ObjectModel.ObservableCollection<T> collection)
        {
            var property = typeof(System.Collections.ObjectModel.Collection<T>).GetProperty(
                "Items", BindingFlags.Instance | BindingFlags.NonPublic);
            return property?.GetValue(collection) is List<T> list && list.Count == collection.Count &&
                   ObjectFields.Holds(collection, CollectionItems, list);
        }

#if NET8_0_OR_GREATER
        // Prove the event fields and the protected methods on a real, closed ObservableCollection<T>.
        internal static class ObservableEvents<T>
        {
            private sealed record EventLayout(int Collection, int Property,
                Action<ObservableCollection<T>> Check, Func<ObservableCollection<T>, IDisposable> Block,
                Action<ObservableCollection<T>, PropertyChangedEventArgs> RaiseProperty,
                Action<ObservableCollection<T>, NotifyCollectionChangedEventArgs> RaiseCollection);

            private static readonly PropertyChangedEventArgs CountChanged = new("Count");
            private static readonly PropertyChangedEventArgs IndexerChanged = new("Item[]");
            private static readonly NotifyCollectionChangedEventArgs Reset = new(NotifyCollectionChangedAction.Reset);
            private static readonly EventLayout Layout = Find();
            internal static readonly bool Usable = Layout != null;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal static bool IsUnsubscribed(object instance) =>
                ObjectFields.At<NotifyCollectionChangedEventHandler>(instance, Layout.Collection) == null &&
                ObjectFields.At<PropertyChangedEventHandler>(instance, Layout.Property) == null;

            internal static void CheckReentrancy(ObservableCollection<T> instance) => Layout.Check(instance);

            internal static IDisposable BlockReentrancy(ObservableCollection<T> instance) => Layout.Block(instance);

            internal static void Notify(ObservableCollection<T> instance) => Notify(Layout, instance);

            private static void Notify(EventLayout layout, ObservableCollection<T> instance)
            {
                using var blocked = layout.Block(instance);
                layout.RaiseProperty(instance, CountChanged);
                layout.RaiseProperty(instance, IndexerChanged);
                layout.RaiseCollection(instance, Reset);
            }

            private static EventLayout Find()
            {
                EventLayout result = null;
                return ObservableCollection && ObjectTypes.Passes(() =>
                {
                    var probe = new ObservableCollection<T> { default };
                    var changed = (INotifyPropertyChanged)probe;
                    const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
                    var type = typeof(ObservableCollection<T>);
                    int collection = ObjectFields.OffsetOfField<NotifyCollectionChangedEventHandler>(
                        probe, type.GetField(nameof(INotifyCollectionChanged.CollectionChanged), flags));
                    int property = ObjectFields.OffsetOfField<PropertyChangedEventHandler>(
                        probe, type.GetField(nameof(INotifyPropertyChanged.PropertyChanged), flags));
                    if (collection == property || !CheckObservableList(probe))
                        return false;

                    var layout = new EventLayout(collection, property,
                        type.GetMethod("CheckReentrancy", flags, null, Type.EmptyTypes, null)
                            .CreateDelegate<Action<ObservableCollection<T>>>(),
                        type.GetMethod("BlockReentrancy", flags, null, Type.EmptyTypes, null)
                            .CreateDelegate<Func<ObservableCollection<T>, IDisposable>>(),
                        type.GetMethod("OnPropertyChanged", flags, null, new[] { typeof(PropertyChangedEventArgs) }, null)
                            .CreateDelegate<Action<ObservableCollection<T>, PropertyChangedEventArgs>>(),
                        type.GetMethod("OnCollectionChanged", flags, null, new[] { typeof(NotifyCollectionChangedEventArgs) }, null)
                            .CreateDelegate<Action<ObservableCollection<T>, NotifyCollectionChangedEventArgs>>());

                    var expected = new EventArgs[] { CountChanged, IndexerChanged, Reset };
                    int seen = 0;
                    bool valid = true;
                    void Observe(object sender, EventArgs args)
                    {
                        valid &= ReferenceEquals(sender, probe) && seen < expected.Length &&
                                 ReferenceEquals(args, expected[seen]);
                        seen++;
                        try
                        {
                            layout.Check(probe);
                            valid = false;
                        }
                        catch (InvalidOperationException)
                        {
                            // Two subscribers make a reentrant edit illegal during each notification.
                        }
                    }

                    NotifyCollectionChangedEventHandler onCollection = Observe;
                    PropertyChangedEventHandler onProperty = Observe;
                    NotifyCollectionChangedEventHandler second = (_, _) => { };
                    probe.CollectionChanged += onCollection;
                    changed.PropertyChanged += onProperty;
                    if (!ObjectFields.Holds(probe, collection, onCollection) ||
                        !ObjectFields.Holds(probe, property, onProperty))
                        return false;
                    probe.CollectionChanged += second;
                    layout.Check(probe);
                    Notify(layout, probe);
                    layout.Check(probe);
                    probe.CollectionChanged -= second;
                    probe.CollectionChanged -= onCollection;
                    changed.PropertyChanged -= onProperty;
                    result = layout;
                    return valid && seen == expected.Length &&
                           ObjectFields.Holds(probe, collection, null) && ObjectFields.Holds(probe, property, null);
                }) ? result : null;
            }
        }
#endif

        private static bool CheckReadOnlyCollectionBuilder(ListOffsets at)
        {
            var source = new Source(37);
            var builder = new ReadOnlyCollectionBuilder<int>(source);
            for (int i = 0; i < 5; i++)
                builder[i] = 100 + i;
            return ProbeArrayStorage(builder, at, source, 5) &&
                   builder.Count == 30 && builder[4] == 104 && builder[29] == 29;
        }

        private static bool CheckStack(ListOffsets at)
        {
            var source = new Source(37);
            var stack = new Stack<int>(source);
            stack.Pop();
            stack.Push(99); // version 2 on .NET, 2 on .NET Framework and Mono
            return ProbeArrayStorage(stack, at, source, 2) && source.Target[36] == 99 &&
                   source.Target[0] == 0 && stack.Count == 30 && stack.Peek() == 29;
        }

        private static bool CheckQueue(QueueOffsets at)
        {
            // Head 3, tail 6, size 3, version 9 (each Enqueue and Dequeue bumps it), in an array of 8.
            var queue = new Queue<int>(8);
            for (int i = 0; i < 6; i++)
                queue.Enqueue(10 + i);
            for (int i = 0; i < 3; i++)
                queue.Dequeue();
            if (!ObjectFields.MatchInts(queue,
                    (at.Head, 3), (at.Tail, 6), (at.Size, 3), (at.Version, 9)))
                return false;
            var array = ObjectFields.At<int[]>(queue, at.Array);
            if (array is not { Length: 8 } || array[3] != 13 || array[5] != 15)
                return false;
            ObjectFields.At<int>(queue, at.Size) = 2;
            return queue.Count == 2 && queue.Peek() == 13;
        }

        private static bool CheckSortedList(SortedListOffsets at)
        {
            var comparer = Comparer<int>.Create((a, b) => a.CompareTo(b));
            var list = new SortedList<int, int>(4, comparer) { { 9, 90 }, { 7, 70 } }; // version 2
            if (!ObjectFields.MatchInts(list, (at.Size, 2), (at.Version, 2)) ||
                !ObjectFields.Holds(list, at.Comparer, comparer))
                return false;
            var keys = ObjectFields.At<int[]>(list, at.Keys);
            var values = ObjectFields.At<int[]>(list, at.Values);
            if (keys is not { Length: 4 } || keys[0] != 7 || keys[1] != 9 || values is not { Length: 4 } ||
                values[0] != 70 || values[1] != 90)
                return false;
            ObjectFields.At<int>(list, at.Size) = 1;
            return list.Count == 1 && list.Keys[0] == 7 && list.Values[0] == 70;
        }

        private static bool CheckSortedSet(SortedSetOffsets at)
        {
            var comparer = Comparer<int>.Create((a, b) => a.CompareTo(b));
            var source = new SortedSet<int>(comparer) { 5, 1, 3 }; // version 3
            if (ObjectFields.At<int>(source, at.Count) != 3 || ObjectFields.At<int>(source, at.Version) != 3 ||
                !ObjectFields.Holds(source, at.Comparer, comparer))
                return false;
            // A tree moved into an empty set is that set's: its nodes do not point back to the set.
            var target = new SortedSet<int>(comparer);
            ObjectFields.At<object>(target, at.Root) = ObjectFields.At<object>(source, at.Root);
            ObjectFields.At<int>(target, at.Count) = 3;
            ObjectFields.At<int>(target, at.Version)++;
            using var e = target.GetEnumerator();
            return e.MoveNext() && e.Current == 1 && e.MoveNext() && e.Current == 3 && e.MoveNext() &&
                   e.Current == 5 && !e.MoveNext() && target.Contains(3) && !target.Contains(2) && target.Max == 5 &&
                   target.Count == 3;
        }

        private static bool CheckLinkedList(LinkedListOffsets at)
        {
            var list = new LinkedList<int>();
            for (int i = 0; i < 4; i++)
                list.AddLast(i); // version 4
            if (ObjectFields.At<int>(list, at.Count) != 4 || ObjectFields.At<int>(list, at.Version) != 4 ||
                !ObjectFields.Holds(list, at.Head, list.First) || !CheckLinkedNode(list.First, list, 0) ||
                !CheckLinkedNode(list.Last, list, 3))
                return false;
            var strings = new LinkedList<string>();
            strings.AddLast("a");
            strings.AddLast("b");
            if (!CheckLinkedNode(strings.First, strings, "a"))
                return false;

            // Built as Nino builds it: the list works through its public API.
            var built = new LinkedList<string>();
            LinkedListNode<string> first = new("n0"), last = first;
            CollectionFields.List(first) = built;
            for (int i = 1; i < 40; i++)
            {
                var node = new LinkedListNode<string>("n" + i);
                CollectionFields.List(node) = built;
                CollectionFields.Link(last, node);
                last = node;
            }
            ObjectFields.At<LinkedListNode<string>>(built, at.Head) = first;
            ObjectFields.At<int>(built, at.Count) = 40;
            ObjectFields.At<int>(built, at.Version)++;
            CollectionFields.Link(last, first);
            int seen = 0;
            foreach (var item in built)
                if (item != "n" + seen++)
                    return false;
            built.Remove("n5");
            built.AddLast("n40");
            built.AddFirst("n41");
            return seen == 40 && built.Count == 41 && built.First.Value == "n41" && built.Last.Value == "n40" &&
                   built.Last.Previous.Value == "n39" && built.Find("n6").Previous.Value == "n4" &&
                   built.Find("n0").List == built && built.First.Previous == null && built.Last.Next == null;
        }

        /// <summary>Whether <paramref name="node"/>, read as a <see cref="CollectionFields.LinkedNode{T}"/>, holds what it holds.</summary>
        private static bool CheckLinkedNode<T>(LinkedListNode<T> node, LinkedList<T> list, T item)
        {
            var m = new CollectionFields.LinkedNode<T>();
            // References compared as addresses first: an item that is not one is never read as one.
            if (!ObjectFields.Holds(node, ObjectFields.OffsetOf(m, ref m.list), list) ||
                !ObjectFields.Holds(node, ObjectFields.OffsetOf(m, ref m.next), node.Next ?? list.First) ||
                !ObjectFields.Holds(node, ObjectFields.OffsetOf(m, ref m.prev), node.Previous ?? list.Last))
                return false;
            return EqualityComparer<T>.Default.Equals(ObjectFields.At<T>(node, ObjectFields.OffsetOf(m, ref m.item)),
                item);
        }

        private static bool CheckHashSet(HashOffsets at)
        {
            // Four entries in use, one of them free: bound 4, count 3, version 4 or 5 (Remove bumps it on some).
            var set = new HashSet<long> { 10, 11, 12, 13 };
            set.Remove(11);
            int version = ObjectFields.At<int>(set, at.Version);
            if (ObjectFields.At<int>(set, at.Bound) != 4 || version != 4 && version != 5)
                return false;
            if (ObjectFields.At<object>(set, at.Entries) is not Array { Length: >= 4 } array ||
                array.GetType().GetElementType() is not { IsValueType: true, IsGenericType: true } ||
                Unsafe.As<CollectionFields.SetEntry<long>[]>(array) is not { } entries ||
                entries[0].Value != 10 || entries[2].Value != 12 || entries[3].Value != 13)
                return false;
            set.Add(14); // into the free entry: bound 4, count 4
            return ObjectFields.At<int>(set, at.Bound) == 4 && entries[1].Value == 14 && set.Count == 4;
        }

        private static bool CheckDictionary(HashOffsets at)
        {
            // As CheckHashSet's.
            var dictionary = new Dictionary<long, short> { { 10, 1 }, { 11, 2 }, { 12, 3 }, { 13, 4 } };
            dictionary.Remove(11);
            int version = ObjectFields.At<int>(dictionary, at.Version);
            if (ObjectFields.At<int>(dictionary, at.Bound) != 4 || version != 4 && version != 5)
                return false;
            if (ObjectFields.At<object>(dictionary, at.Entries) is not Array { Length: >= 4 } array ||
                array.GetType().GetElementType() is not { IsValueType: true, IsGenericType: true } ||
                Unsafe.As<CollectionFields.MapEntry<long, short>[]>(array) is not { } entries ||
                entries[0].Key != 10 || entries[2].Value != 3 || entries[3].Key != 13 || entries[3].Value != 4)
                return false;
            dictionary.Add(14, 5); // into the free entry: bound 4, count 4
            if (ObjectFields.At<int>(dictionary, at.Bound) != 4 || entries[1].Key != 14 || entries[1].Value != 5 ||
                dictionary.Count != 4)
                return false;
            // Entries holding references (laid out by the runtime, as the mirror's are): the runs of their pairs read them too.
            var named = new Dictionary<string, long> { { "a", 1 }, { "b", 2 } };
            return ObjectFields.At<object>(named, at.Entries) is Array { Length: >= 2 } namedArray &&
                   Unsafe.As<CollectionFields.MapEntry<string, long>[]>(namedArray) is { } namedEntries &&
                   namedEntries[0].Key == "a" && namedEntries[0].Value == 1 && namedEntries[1].Key == "b" &&
                   namedEntries[1].Value == 2;
        }

        // A set of four entries whose second is free: the rule must tell it, and only it.
        private static bool CheckSetFree(FreeEntries free)
        {
            var set = new HashSet<long> { 10, 11, 12, 13 };
            set.Remove(11);
            var entries = Unsafe.As<CollectionFields.SetEntry<long>[]>(ObjectFields.At<object>(set, HashSetEntries));
            for (int i = 0; i < 4; i++)
            {
                if (IsFree(free, entries[i].HashCode, entries[i].Next) != (i == 1))
                    return false;
            }

            return true;
        }

        // As CheckSetFree.
        private static bool CheckMapFree(FreeEntries free)
        {
            var dictionary = new Dictionary<long, short> { { 10, 1 }, { 11, 2 }, { 12, 3 }, { 13, 4 } };
            dictionary.Remove(11);
            var entries = Unsafe.As<CollectionFields.MapEntry<long, short>[]>(
                ObjectFields.At<object>(dictionary, DictionaryEntries));
            for (int i = 0; i < 4; i++)
            {
                if (IsFree(free, entries[i].HashCode, entries[i].Next) != (i == 1))
                    return false;
            }

            return true;
        }

        // The test NinoRun.Skips makes, by the rule.
        private static bool IsFree(FreeEntries free, int hashCode, int next) =>
            free == FreeEntries.Next ? next < -1 : hashCode < 0;

        private static bool CheckSortedDictionary(SortedDictionaryOffsets at)
        {
            var dictionary = new SortedDictionary<int, int> { { 9, 90 }, { 7, 70 } };
            // Every field a reference: a wrong guess reads null (keys and values are created on first use) or
            // another of its objects.
            return ObjectFields.At<object>(dictionary, at.Keys) == null &&
                   ObjectFields.At<object>(dictionary, at.Values) == null &&
                   ObjectFields.At<object>(dictionary, at.Set) is SortedSet<KeyValuePair<int, int>> { Count: 2 } set &&
                   set.Min.Key == 7 && set.Max.Value == 90;
        }
    }
}
