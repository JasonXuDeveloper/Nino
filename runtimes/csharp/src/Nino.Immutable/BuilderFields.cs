using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core.Internal;

namespace Nino.Immutable
{
    /// <summary>
    /// The immutable collections' builders read through mirror classes that declare their fields in order: an array
    /// builder's array, and the root and the version of the others, whose nodes are the immutable collections' own
    /// (<see cref="HashTrees"/>, <see cref="SortedTrees"/>), so a write walks them as it walks theirs. Never through
    /// <c>ToImmutable()</c>: it freezes the builder's nodes, and every later change of the builder copies them.
    /// </summary>
    internal static class BuilderFields
    {
        /// <summary>
        /// Whether the roots and the versions below are those of this runtime's System.Collections.Immutable: each
        /// builder's root its collection's, then walked in its enumerator's order after changes that move the version.
        /// </summary>
        public static readonly bool Usable = HashTrees.Usable && SortedTrees.Usable && ObjectTypes.Passes(Check);

        /// <summary>Whether an array builder's array and count are its first two fields.</summary>
        public static readonly bool ArrayUsable = ObjectTypes.Passes(CheckArray);

        private static bool Check()
        {
            var names = ObjectTypes.ProbeNames("b", 10, 20, invariant: true);
            var pairs = ObjectTypes.ProbeEntries("b", 10, 20, invariant: true);
            var list = ImmutableList.CreateRange(names);
            var set = ImmutableHashSet.CreateRange(names);
            var sortedSet = ImmutableSortedSet.CreateRange(names);
            var map = ImmutableDictionary<string, int>.Empty.AddRange(pairs);
            var sortedMap = ImmutableSortedDictionary<string, int>.Empty.AddRange(pairs);
            return Follows(list.ToBuilder(), ListTree<string>.ViewOf(list)._root, VersionOf,
                       (builder, name) => builder.Insert(3, name),
                       builder => ObjectTypes.MatchesWalk(
                           ListNode<string>.Items(RootOf(builder), ListTree<string>.End), builder, 22, byReference: true)) &&
                   Follows(set.ToBuilder(), SetTree<string>.ViewOf(set)._root, VersionOf,
                       (builder, name) => builder.Add(name),
                       builder => ObjectTypes.MatchesWalk(SetTree<string>.ItemsOf(RootOf(builder)), builder, 22,
                           byReference: true)) &&
                   Follows(sortedSet.ToBuilder(), SortedSetTree<string>.ViewOf(sortedSet)._root, VersionOf,
                       (builder, name) => builder.Add(name),
                       builder => ObjectTypes.MatchesWalk(
                           ListNode<string>.Items(RootOf(builder), SortedSetTree<string>.End), builder, 22,
                           byReference: true)) &&
                   Follows(map.ToBuilder(), DictionaryTree<string, int>.ViewOf(map)._root, VersionOf,
                       (builder, name) => builder.Add(name, 7),
                       builder => ObjectTypes.MatchesWalk(DictionaryTree<string, int>.PairsOf(RootOf(builder)), builder,
                           22)) &&
                   Follows(sortedMap.ToBuilder(), SortedDictionaryTree<string, int>.ViewOf(sortedMap)._root, VersionOf,
                       (builder, name) => builder.Add(name, 7),
                       builder => ObjectTypes.MatchesWalk(
                           new SortedDictionaryTree<string, int>.Pairs(RootOf(builder)), builder, 22));
        }

        private static bool Follows<TBuilder>(TBuilder builder, object root, Func<TBuilder, int> version,
            Action<TBuilder, string> add, Func<TBuilder, bool> walks) where TBuilder : class
        {
            // The integers first, then the root's address: no field is read as a reference before it is known to be one.
            if (version(builder) != 0 || !HoldsRoot(builder, root))
                return false;
            foreach (string name in new[] { "x", "a" })
            {
                int before = version(builder);
                add(builder, name);
                if (version(builder) == before)
                    return false;
            }

            return walks(builder);
        }

        private static bool HoldsRoot(object builder, object root)
        {
            // Again in case a GC moved the root between the two reads.
            for (int attempt = 0; attempt < 3; attempt++)
                if (Unsafe.As<object, IntPtr>(ref Unsafe.As<RootView>(builder)._root) == Unsafe.As<object, IntPtr>(ref root))
                    return true;
            return false;
        }

        private static bool CheckArray()
        {
            var builder = ImmutableArray.CreateBuilder<int>(4);
            builder.Add(7);
            if (ArrayView<int>.Of(builder)._count != 1 || ArrayView<int>.Of(builder)._elements.Length != 4 ||
                ArrayView<int>.Of(builder)._elements[0] != 7)
                return false;
            var items = new[] { 7, 9 };
            var adopted = ArrayView<int>.Adopt(items);
            return adopted.Count == 2 && adopted.Capacity == 2 && adopted[1] == 9 &&
                   ReferenceEquals(items, ImmutableCollectionsMarshal.AsArray(adopted.MoveToImmutable()));
        }

#pragma warning disable CS0649, CS0169 // laid out only
        /// <summary>The field every tree's builder declares first.</summary>
        private sealed class RootView
        {
            public object _root;
        }

        private sealed class ListView
        {
            public object _root, _immutable;
            public int _version;
            public object _syncRoot;
        }

        private sealed class HashSetView
        {
            public object _root, _equalityComparer, _hashBucketEqualityComparer;
            public int _count;
            public object _immutable;
            public int _version;
        }

        private sealed class SortedSetView
        {
            public object _root, _comparer, _immutable;
            public int _version;
            public object _syncRoot;
        }

        private sealed class DictionaryView
        {
            public object _root, _comparers;
            public int _count;
            public object _immutable;
            public int _version;
            public object _syncRoot;
        }

        private sealed class SortedDictionaryView
        {
            public object _root, _keyComparer, _valueComparer;
            public int _count;
            public object _immutable;
            public int _version;
            public object _syncRoot;
        }

        internal sealed class ArrayView<T>
        {
            public T[] _elements;
            public int _count;

            public static ArrayView<T> Of(ImmutableArray<T>.Builder builder) => Unsafe.As<ArrayView<T>>(builder);

            /// <summary>A builder of <paramref name="items"/>, not copied: the caller gives the array up.</summary>
            public static ImmutableArray<T>.Builder Adopt(T[] items)
            {
                var builder = ImmutableArray.CreateBuilder<T>(0);
                Of(builder)._elements = items;
                Of(builder)._count = items.Length;
                return builder;
            }
        }
#pragma warning restore CS0649, CS0169

        public static ListNode<T> RootOf<T>(ImmutableList<T>.Builder builder) =>
            Unsafe.As<ListNode<T>>(Unsafe.As<RootView>(builder)._root);

        public static HashTree<T>.Node RootOf<T>(ImmutableHashSet<T>.Builder builder) =>
            Unsafe.As<HashTree<T>.Node>(Unsafe.As<RootView>(builder)._root);

        public static ListNode<T> RootOf<T>(ImmutableSortedSet<T>.Builder builder) =>
            Unsafe.As<ListNode<T>>(Unsafe.As<RootView>(builder)._root);

        public static HashTree<KeyValuePair<TKey, TValue>>.Node RootOf<TKey, TValue>(
            ImmutableDictionary<TKey, TValue>.Builder builder) =>
            Unsafe.As<HashTree<KeyValuePair<TKey, TValue>>.Node>(Unsafe.As<RootView>(builder)._root);

        public static SortedDictionaryTree<TKey, TValue>.Node RootOf<TKey, TValue>(
            ImmutableSortedDictionary<TKey, TValue>.Builder builder) =>
            Unsafe.As<SortedDictionaryTree<TKey, TValue>.Node>(Unsafe.As<RootView>(builder)._root);

        public static int VersionOf<T>(ImmutableList<T>.Builder builder) => Unsafe.As<ListView>(builder)._version;

        public static int VersionOf<T>(ImmutableHashSet<T>.Builder builder) => Unsafe.As<HashSetView>(builder)._version;

        public static int VersionOf<T>(ImmutableSortedSet<T>.Builder builder) =>
            Unsafe.As<SortedSetView>(builder)._version;

        public static int VersionOf<TKey, TValue>(ImmutableDictionary<TKey, TValue>.Builder builder) =>
            Unsafe.As<DictionaryView>(builder)._version;

        public static int VersionOf<TKey, TValue>(ImmutableSortedDictionary<TKey, TValue>.Builder builder) =>
            Unsafe.As<SortedDictionaryView>(builder)._version;

        /// <summary>After a write: an element's formatter can change the builder, which its enumerators reject too.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Unchanged(bool unchanged)
        {
            if (!unchanged)
                Modified();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Modified() =>
            throw new InvalidOperationException("Nino: an immutable collection's builder changed during serialization");
    }
}
