using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core;
using Nino.Core.CompilerServices;

namespace Nino.Immutable
{
    /// <summary>
    /// <c>ImmutableHashSet&lt;T&gt;</c>: count (-1 = null), then the elements, as a <c>HashSet&lt;T&gt;</c> writes them.
    /// Read with the default comparer.
    /// </summary>
    public struct ImmutableHashSetFormatter<T, TFormatter> : INinoFormatter<ImmutableHashSet<T>>
        where TFormatter : struct, INinoFormatter<T>
    {
        public void Serialize(ImmutableHashSet<T> value, ref Writer writer)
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
        private static void Write(ImmutableHashSet<T> value, ref Writer writer)
        {
            if (HashTrees.Usable)
                SetTree<T>.Write<TFormatter>(SetTree<T>.ViewOf(value)._root, value.Count, ref writer);
            else
                NinoGathered.Enumerated<T, ImmutableHashSet<T>.Enumerator>.Write<TFormatter>(
                    value.GetEnumerator(), value.Count, ref writer);
        }

        public void Deserialize(ref Reader reader, ref ImmutableHashSet<T> value) => value = Read(ref reader);

        // As Write.
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static ImmutableHashSet<T> Read(ref Reader reader) =>
            ImmutableCollections.ReadTree<T, TFormatter, ImmutableHashSet<T>, Builder>(ref reader,
                ImmutableCollections.RawSize<T, TFormatter>());

        private readonly struct Builder : IImmutableBuilder<T, ImmutableHashSet<T>>
        {
            public ImmutableHashSet<T> Empty => ImmutableHashSet<T>.Empty;

            public ImmutableHashSet<T> Build(NinoTreeInput<T> items)
            {
                if (HashTrees.Usable)
                    return SetTree<T>.Create(items);
                HashTrees.CheckCollisions<T, T, NoValue>(items);
                return ImmutableCollections.Distinct(ImmutableHashSet.CreateRange(items.ToArray()), items.Count);
            }
        }
    }
}
