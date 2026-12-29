using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core.CompilerServices;
using Nino.Core.Internal;

namespace Nino.Immutable
{
    /// <summary>In place of a value's type: an item is its own key, a list's or a set's, not a pair of the two.</summary>
    internal struct NoValue { }

    /// <summary>What the nodes of one tree have in common.</summary>
    internal readonly ref struct TreeParts<TValue>
    {
        /// <summary>The collection's empty node: a leaf's two sides, and the type of every node.</summary>
        public readonly object Empty;

        /// <summary>The items that the entries of a hash tree (<see cref="HashEntry"/>) stand for.</summary>
        public readonly ReadOnlySpan<TValue> Items;

        /// <summary>The further items of a bucket that holds one.</summary>
        public readonly object NoMore;

        public TreeParts(object empty, ReadOnlySpan<TValue> items = default, object noMore = null)
        {
            Empty = empty;
            Items = items;
            NoMore = noMore;
        }
    }

    /// <summary>
    /// The balanced tree of a run in order, in one pass over it: the AVL trees of all immutable collections. The run
    /// holds items for the nodes of a list or a set (<see cref="ListNode{T}"/>, with <see cref="NoValue"/>), pairs for
    /// those of a sorted dictionary (<see cref="PairNode{TKey,TValue}"/>), or a <see cref="HashEntry"/> for each bucket
    /// of a hash tree, whose value is an item. A node's right side holds as many nodes as its left one or one more, so
    /// it is never the lower one, and by one level at most the higher. A generic type that makes the nodes itself: code
    /// shared over class items calls a policy's method through a lookup, twice a node (1.2 times as long).
    /// </summary>
    internal static class TreeBuilder<TEntry, TKey, TValue>
    {
        /// <summary>The root of <paramref name="count"/> nodes, one at least.</summary>
        public static object Build(ref TEntry first, int count, in TreeParts<TValue> parts) =>
            Child(ref first, count, in parts);

        // Up to three nodes in their parent's body: a call per seven nodes, not per three (0.92 of the time, Arm64).
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static object Child(ref TEntry first, int count, in TreeParts<TValue> parts)
        {
            if (count > 3)
                return Over(ref first, count, in parts);

            ref TEntry middle = ref Unsafe.Add(ref first, (count - 1) >> 1);
            object empty = parts.Empty, left = empty, right = empty;
            if (count == 3)
                left = Node(ref first, empty, empty, 1, in parts);
            if (count > 1)
                right = Node(ref Unsafe.Add(ref middle, 1), empty, empty, 1, in parts);
            return Node(ref middle, left, right, count, in parts);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static object Over(ref TEntry first, int count, in TreeParts<TValue> parts)
        {
            int half = (count - 1) >> 1;
            ref TEntry middle = ref Unsafe.Add(ref first, half);
            var left = Child(ref first, half, in parts);
            var right = Child(ref Unsafe.Add(ref middle, 1), count - half - 1, in parts);
            return Node(ref middle, left, right, count, in parts);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static object Node(ref TEntry entry, object left, object right, int count, in TreeParts<TValue> parts)
        {
            object made;
            if (typeof(TEntry) == typeof(HashEntry))
            {
                var at = Unsafe.As<TEntry, HashEntry>(ref entry);
                var higher = Unsafe.As<PairNode<int, HashBucket<TValue>>>(right);
                made = new PairNode<int, HashBucket<TValue>>
                {
                    _key = at.Hash,
                    _value = new HashBucket<TValue>
                    {
                        _firstValue = TreeItems.Load(ref Unsafe.Add(ref MemoryMarshal.GetReference(parts.Items), at.Index)),
                        _additionalElements = parts.NoMore
                    },
                    _frozen = true,
                    _height = (byte)(1 + higher._height),
                    _left = Unsafe.As<PairNode<int, HashBucket<TValue>>>(left),
                    _right = higher
                };
            }
            else if (typeof(TValue) == typeof(NoValue))
            {
                var higher = Unsafe.As<ListNode<TKey>>(right);
                made = new ListNode<TKey>
                {
                    _key = TreeItems.Load(ref Unsafe.As<TEntry, TKey>(ref entry)),
                    _frozen = true,
                    _height = (byte)(1 + higher._height),
                    _count = count,
                    _left = Unsafe.As<ListNode<TKey>>(left),
                    _right = higher
                };
            }
            else
            {
                var pair = TreeItems.Load(ref Unsafe.As<TEntry, KeyValuePair<TKey, TValue>>(ref entry));
                var higher = Unsafe.As<PairNode<TKey, TValue>>(right);
                made = new PairNode<TKey, TValue>
                {
                    _key = pair.Key,
                    _value = pair.Value,
                    _frozen = true,
                    _height = (byte)(1 + higher._height),
                    _left = Unsafe.As<PairNode<TKey, TValue>>(left),
                    _right = higher
                };
            }

            ObjectTypes.Retype(made, ObjectTypes.TypeOf(parts.Empty));
            return made;
        }
    }

    /// <summary>A tree's items where they lie: decoded, or in the data at any address.</summary>
    internal static class TreeItems
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ref T First<T>(NinoTreeInput<T> items)
        {
            var wire = items.GetStorage(out var decoded);
            return ref wire.IsEmpty
                ? ref MemoryMarshal.GetReference(decoded)
                : ref Unsafe.As<byte, T>(ref MemoryMarshal.GetReference(wire));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static T Load<T>(ref T item) => RuntimeHelpers.IsReferenceOrContainsReferences<T>()
            ? item
            : NinoUnsafe.Read<T>(ref Unsafe.As<T, byte>(ref item));

        /// <summary>What an item is found by: the item (<see cref="NoValue"/>), or a pair's key.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static TKey KeyOf<TItem, TKey, TValue>(ref TItem item)
        {
            if (typeof(TValue) == typeof(NoValue))
                return Load(ref Unsafe.As<TItem, TKey>(ref item));
            return Load(ref Unsafe.As<TItem, KeyValuePair<TKey, TValue>>(ref item)).Key;
        }

        /// <summary>Sorts items that do not increase: turned around where they decrease.</summary>
        public static void Sort<T>(T[] items, int count)
        {
            var run = items.AsSpan(0, count);
            if (new NinoTreeInput<T>(run).Decreasing())
                run.Reverse();
            else
                Array.Sort(items, 0, count);
        }
    }
}
