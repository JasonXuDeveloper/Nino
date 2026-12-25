using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Nino.Core;
using Nino.Core.CompilerServices;

namespace Nino.Immutable
{
    /// <summary>
    /// Array, list and set builders, written as their immutable collections are, from the array or the tree they hold
    /// (<see cref="BuilderFields"/>), and read as those are built, whole, before one replaces the old builder. A set's
    /// builder keeps the comparer of the one it replaces.
    /// </summary>
    public struct ImmutableSequenceBuilderFormatter<TBuilder, T, TFormatter> : INinoFormatter<TBuilder>
        where TBuilder : class, ICollection<T>
        where TFormatter : struct, INinoFormatter<T>
    {
        public void Serialize(TBuilder value, ref Writer writer)
        {
            if (value == null)
                writer.WriteNullLength();
            else if (value is ImmutableArray<T>.Builder array)
                Write(array, ref writer);
            else if (value is ImmutableList<T>.Builder list)
                Write(list, ref writer);
            else if (value is ImmutableHashSet<T>.Builder set)
                Write(set, ref writer);
            else if (value is ImmutableSortedSet<T>.Builder sorted)
                Write(sorted, ref writer);
            else
                WriteEnumerated(value.GetEnumerator(), value.Count, ref writer);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Write(ImmutableArray<T>.Builder array, ref Writer writer)
        {
            int count = array.Count;
            if (!BuilderFields.ArrayUsable)
            {
                WriteEnumerated(array.GetEnumerator(), count, ref writer);
                return;
            }

            var elements = BuilderFields.ArrayView<T>.Of(array)._elements;
            default(ReadOnlyMemoryFormatter<T, TFormatter>).Serialize(elements.AsMemory(0, count), ref writer);
            BuilderFields.Unchanged(array.Count == count &&
                                    ReferenceEquals(BuilderFields.ArrayView<T>.Of(array)._elements, elements));
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Write(ImmutableList<T>.Builder list, ref Writer writer)
        {
            if (!BuilderFields.Usable)
            {
                WriteEnumerated(list.GetEnumerator(), list.Count, ref writer);
                return;
            }

            int version = BuilderFields.VersionOf(list);
            ListTree<T>.Write<TFormatter>(BuilderFields.RootOf(list), list.Count, ref writer);
            BuilderFields.Unchanged(BuilderFields.VersionOf(list) == version);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Write(ImmutableHashSet<T>.Builder set, ref Writer writer)
        {
            if (!BuilderFields.Usable)
            {
                WriteEnumerated(set.GetEnumerator(), set.Count, ref writer);
                return;
            }

            int version = BuilderFields.VersionOf(set);
            SetTree<T>.Write<TFormatter>(BuilderFields.RootOf(set), set.Count, ref writer);
            BuilderFields.Unchanged(BuilderFields.VersionOf(set) == version);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Write(ImmutableSortedSet<T>.Builder set, ref Writer writer)
        {
            if (!BuilderFields.Usable)
            {
                WriteEnumerated(set.GetEnumerator(), set.Count, ref writer);
                return;
            }

            int version = BuilderFields.VersionOf(set);
            SortedSetTree<T>.Write<TFormatter>(BuilderFields.RootOf(set), set.Count, ref writer);
            BuilderFields.Unchanged(BuilderFields.VersionOf(set) == version);
        }

        private static void WriteEnumerated<TEnumerator>(TEnumerator items, int count, ref Writer writer)
            where TEnumerator : IEnumerator<T> =>
            NinoGathered.Enumerated<T, TEnumerator>.Write<TFormatter>(items, count, ref writer);

        public void Deserialize(ref Reader reader, ref TBuilder value)
        {
            object builder;
            if (typeof(TBuilder) == typeof(ImmutableArray<T>.Builder))
                builder = ReadArray(ref reader);
            else if (typeof(TBuilder) == typeof(ImmutableList<T>.Builder))
            {
                ImmutableList<T> list = null;
                default(ImmutableListFormatter<T, TFormatter>).Deserialize(ref reader, ref list);
                builder = list?.ToBuilder();
            }
            else if (typeof(TBuilder) == typeof(ImmutableHashSet<T>.Builder))
            {
                var comparer = (value as ImmutableHashSet<T>.Builder)?.KeyComparer;
                if (comparer == null || ReferenceEquals(comparer, ImmutableHashSet<T>.Empty.KeyComparer))
                {
                    ImmutableHashSet<T> set = null;
                    default(ImmutableHashSetFormatter<T, TFormatter>).Deserialize(ref reader, ref set);
                    builder = set?.ToBuilder();
                }
                else
                    builder = AddAll(ImmutableHashSet.CreateBuilder(comparer), ref reader);
            }
            else
            {
                var comparer = (value as ImmutableSortedSet<T>.Builder)?.KeyComparer;
                if (comparer == null || ReferenceEquals(comparer, ImmutableSortedSet<T>.Empty.KeyComparer))
                {
                    ImmutableSortedSet<T> set = null;
                    default(ImmutableSortedSetFormatter<T, TFormatter>).Deserialize(ref reader, ref set);
                    builder = set?.ToBuilder();
                }
                else
                    builder = AddAll(ImmutableSortedSet.CreateBuilder(comparer), ref reader);
            }

            Store(ref value, (TBuilder)builder);
        }

        private static ImmutableArray<T>.Builder ReadArray(ref Reader reader)
        {
            var items = ImmutableCollections.Read<T, TFormatter>(ref reader);
            if (items == null)
                return null;
            if (BuilderFields.ArrayUsable)
                return BuilderFields.ArrayView<T>.Adopt(items);
            var builder = ImmutableArray.CreateBuilder<T>(items.Length);
            builder.AddRange(items);
            return builder;
        }

        // Under a comparer of its own: one by one, in no tree the default comparer's order or hashes could build.
        private static ICollection<T> AddAll(ICollection<T> set, ref Reader reader)
        {
            var items = ImmutableCollections.Read<T, TFormatter>(ref reader);
            if (items == null)
                return null;
            foreach (var item in items)
                set.Add(item);
            if (set.Count != items.Length)
                ImmutableCollections.DuplicateKey(typeof(TBuilder));
            return set;
        }

        private static void Store(ref TBuilder value, TBuilder builder)
        {
            if (builder == null)
                NinoRecycler.Discard(ref value);
            else
                NinoRecycler.Replace(ref value, builder);
        }
    }

    /// <summary>
    /// Dictionary builders, written from the tree they hold (<see cref="BuilderFields"/>) and read as their immutable
    /// dictionaries are built, whole, before one replaces the old builder and keeps its comparers.
    /// </summary>
    public struct ImmutableMapBuilderFormatter<TBuilder, TKey, TValue, TKeyFormatter, TValueFormatter>
        : INinoFormatter<TBuilder>
        where TBuilder : class, IDictionary<TKey, TValue>
        where TKeyFormatter : struct, INinoFormatter<TKey>
        where TValueFormatter : struct, INinoFormatter<TValue>
    {
        public void Serialize(TBuilder value, ref Writer writer)
        {
            if (value == null)
                writer.WriteNullLength();
            else if (value is ImmutableDictionary<TKey, TValue>.Builder map)
                Write(map, ref writer);
            else if (value is ImmutableSortedDictionary<TKey, TValue>.Builder sorted)
                Write(sorted, ref writer);
            else
                WriteEnumerated(value.GetEnumerator(), value.Count, ref writer);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Write(ImmutableDictionary<TKey, TValue>.Builder map, ref Writer writer)
        {
            if (BuilderFields.Usable)
            {
                int version = BuilderFields.VersionOf(map);
                if (ImmutableDictionaryFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>.TryWriteTree(
                        BuilderFields.RootOf(map), map.Count, ref writer))
                {
                    BuilderFields.Unchanged(BuilderFields.VersionOf(map) == version);
                    return;
                }
            }

            WriteEnumerated(map.GetEnumerator(), map.Count, ref writer);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Write(ImmutableSortedDictionary<TKey, TValue>.Builder map, ref Writer writer)
        {
            if (BuilderFields.Usable)
            {
                int version = BuilderFields.VersionOf(map);
                if (ImmutableSortedDictionaryFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>.TryWriteTree(
                        BuilderFields.RootOf(map), map.Count, ref writer))
                {
                    BuilderFields.Unchanged(BuilderFields.VersionOf(map) == version);
                    return;
                }
            }

            WriteEnumerated(map.GetEnumerator(), map.Count, ref writer);
        }

        private static void WriteEnumerated<TEnumerator>(TEnumerator pairs, int count, ref Writer writer)
            where TEnumerator : IEnumerator<KeyValuePair<TKey, TValue>> =>
            NinoGathered.Enumerated<KeyValuePair<TKey, TValue>, TEnumerator>
                .Write<KeyValuePairFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>>(pairs, count, ref writer,
                    NinoGathered.WritesNodes<TKeyFormatter, TValueFormatter>());

        public void Deserialize(ref Reader reader, ref TBuilder value)
        {
            object builder;
            if (typeof(TBuilder) == typeof(ImmutableSortedDictionary<TKey, TValue>.Builder))
            {
                var empty = ImmutableSortedDictionary<TKey, TValue>.Empty;
                var old = value as ImmutableSortedDictionary<TKey, TValue>.Builder;
                if (old == null || ReferenceEquals(old.KeyComparer, empty.KeyComparer) &&
                    ReferenceEquals(old.ValueComparer, empty.ValueComparer))
                {
                    ImmutableSortedDictionary<TKey, TValue> map = null;
                    default(ImmutableSortedDictionaryFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>)
                        .Deserialize(ref reader, ref map);
                    builder = map?.ToBuilder();
                }
                else
                    builder = AddAll(empty.WithComparers(old.KeyComparer, old.ValueComparer).ToBuilder(), ref reader);
            }
            else
            {
                var empty = ImmutableDictionary<TKey, TValue>.Empty;
                var old = value as ImmutableDictionary<TKey, TValue>.Builder;
                if (old == null || ReferenceEquals(old.KeyComparer, empty.KeyComparer) &&
                    ReferenceEquals(old.ValueComparer, empty.ValueComparer))
                {
                    ImmutableDictionary<TKey, TValue> map = null;
                    default(ImmutableDictionaryFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>)
                        .Deserialize(ref reader, ref map);
                    builder = map?.ToBuilder();
                }
                else
                    builder = AddAll(empty.WithComparers(old.KeyComparer, old.ValueComparer).ToBuilder(), ref reader);
            }

            if (builder == null)
                NinoRecycler.Discard(ref value);
            else
                NinoRecycler.Replace(ref value, (TBuilder)builder);
        }

        // Under comparers of its own: one by one, in no tree the default ones could build.
        private static IDictionary<TKey, TValue> AddAll(IDictionary<TKey, TValue> map, ref Reader reader)
        {
            var items = ImmutableCollections.Read<KeyValuePair<TKey, TValue>,
                KeyValuePairFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>>(ref reader);
            if (items == null)
                return null;
            ImmutableCollections.AddAll(map, items, typeof(TBuilder));
            return map;
        }
    }
}
