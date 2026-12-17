using System.Collections.Generic;
using System.Collections.Immutable;
using Nino.Core;
using Nino.Core.CompilerServices;

namespace Nino.Immutable
{
    /// <summary>Array, list and set builders use the sequence framing and stage reads before replacement.</summary>
    public struct ImmutableSequenceBuilderFormatter<TBuilder, T, TFormatter> : INinoFormatter<TBuilder>
        where TBuilder : class, ICollection<T>
        where TFormatter : struct, INinoFormatter<T>
    {
        public void Serialize(TBuilder value, ref Writer writer)
        {
            if (value == null)
            {
                writer.WriteNullLength();
                return;
            }

            NinoGathered.Write<T, TFormatter, NinoGathered.Enumerated<T, IEnumerator<T>>>(
                new(value.GetEnumerator()), value.Count, ref writer);
        }

        public void Deserialize(ref Reader reader, ref TBuilder value)
        {
            var items = ImmutableCollections.Read<T, TFormatter>(ref reader);
            if (items == null)
            {
                NinoRecycler.Discard(ref value);
                return;
            }

            ICollection<T> builder = typeof(TBuilder) == typeof(ImmutableArray<T>.Builder)
                ? ImmutableArray.CreateBuilder<T>(items.Length)
                : typeof(TBuilder) == typeof(ImmutableList<T>.Builder)
                    ? ImmutableList.CreateBuilder<T>()
                    : typeof(TBuilder) == typeof(ImmutableSortedSet<T>.Builder)
                        ? ImmutableSortedSet.CreateBuilder((value as ImmutableSortedSet<T>.Builder)?.KeyComparer)
                        : ImmutableHashSet.CreateBuilder((value as ImmutableHashSet<T>.Builder)?.KeyComparer);
            foreach (var item in items)
                builder.Add(item);
            if (builder.Count != items.Length)
                ImmutableCollections.DuplicateKey(typeof(TBuilder));
            NinoRecycler.Replace(ref value, (TBuilder)builder);
        }
    }

    /// <summary>Immutable map builders consume ordinary pairs and retain the destination comparers on replacement.</summary>
    public struct ImmutableMapBuilderFormatter<TBuilder, TKey, TValue, TKeyFormatter, TValueFormatter>
        : INinoFormatter<TBuilder>
        where TBuilder : class, IDictionary<TKey, TValue>
        where TKeyFormatter : struct, INinoFormatter<TKey>
        where TValueFormatter : struct, INinoFormatter<TValue>
    {
        public void Serialize(TBuilder value, ref Writer writer)
        {
            if (value == null)
            {
                writer.WriteNullLength();
                return;
            }

            NinoGathered.Write<KeyValuePair<TKey, TValue>, KeyValuePairFormatter<TKey, TValue, TKeyFormatter,
                TValueFormatter>, NinoGathered.Enumerated<KeyValuePair<TKey, TValue>,
                IEnumerator<KeyValuePair<TKey, TValue>>>>(new(value.GetEnumerator()), value.Count, ref writer);
        }

        public void Deserialize(ref Reader reader, ref TBuilder value)
        {
            var items = ImmutableCollections.Read<KeyValuePair<TKey, TValue>,
                KeyValuePairFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>>(ref reader);
            if (items == null)
            {
                NinoRecycler.Discard(ref value);
                return;
            }

            IDictionary<TKey, TValue> builder;
            if (typeof(TBuilder) == typeof(ImmutableSortedDictionary<TKey, TValue>.Builder))
            {
                var old = value as ImmutableSortedDictionary<TKey, TValue>.Builder;
                builder = ImmutableSortedDictionary<TKey, TValue>.Empty
                    .WithComparers(old?.KeyComparer, old?.ValueComparer).ToBuilder();
            }
            else
            {
                var old = value as ImmutableDictionary<TKey, TValue>.Builder;
                builder = ImmutableDictionary<TKey, TValue>.Empty
                    .WithComparers(old?.KeyComparer, old?.ValueComparer).ToBuilder();
            }

            ImmutableCollections.AddAll(builder, items, typeof(TBuilder));
            NinoRecycler.Replace(ref value, (TBuilder)builder);
        }
    }
}
