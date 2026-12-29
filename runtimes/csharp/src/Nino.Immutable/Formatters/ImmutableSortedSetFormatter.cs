using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System;
using Nino.Core;
using Nino.Core.CompilerServices;

namespace Nino.Immutable
{
    /// <summary>
    /// <c>ImmutableSortedSet&lt;T&gt;</c>: count (-1 = null), then the elements in order, as a <c>SortedSet&lt;T&gt;</c>
    /// writes them. Read with the default comparer.
    /// </summary>
    public struct ImmutableSortedSetFormatter<T, TFormatter> : INinoFormatter<ImmutableSortedSet<T>>
        where TFormatter : struct, INinoFormatter<T>
    {
        public void Serialize(ImmutableSortedSet<T> value, ref Writer writer)
        {
            if (value == null)
            {
                writer.WriteNullLength();
                return;
            }

            Write(value, ref writer);
        }

        // Keep the walk's setup off the caller's frame.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Write(ImmutableSortedSet<T> value, ref Writer writer)
        {
            // From its nodes in order (SortedTrees), as ImmutableList<T>, else through its enumerator.
            if (SortedTrees.Usable)
                SortedSetTree<T>.Write<TFormatter>(SortedSetTree<T>.ViewOf(value)._root, value.Count, ref writer);
            else
                NinoGathered.Enumerated<T, ImmutableSortedSet<T>.Enumerator>.Write<TFormatter>(
                    value.GetEnumerator(), value.Count, ref writer);
        }

        public void Deserialize(ref Reader reader, ref ImmutableSortedSet<T> value) => value = Read(ref reader);

        // As Write.
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static ImmutableSortedSet<T> Read(ref Reader reader) =>
            ImmutableCollections.ReadTree<T, TFormatter, ImmutableSortedSet<T>, Builder>(ref reader,
                ImmutableCollections.RawSize<T, TFormatter>());

        private readonly struct Builder : IImmutableBuilder<T, ImmutableSortedSet<T>>
        {
            public ImmutableSortedSet<T> Empty => ImmutableSortedSet<T>.Empty;

            public ImmutableSortedSet<T> Build(NinoTreeInput<T> items) =>
                SortedTrees.Usable
                    ? SortedSetTree<T>.Create(items)
                    : ImmutableCollections.Distinct(ImmutableSortedSet.CreateRange(items.ToArray()), items.Count);
        }
    }
}
