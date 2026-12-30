using System;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Nino.Core;
using Nino.Core.CompilerServices;

namespace Nino.Immutable
{
    /// <summary><c>ImmutableList&lt;T&gt;</c>: count (-1 = null), then the elements.</summary>
    public struct ImmutableListFormatter<T, TFormatter> : INinoFormatter<ImmutableList<T>>
        where TFormatter : struct, INinoFormatter<T>
    {
        public void Serialize(ImmutableList<T> value, ref Writer writer)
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
        private static void Write(ImmutableList<T> value, ref Writer writer)
        {
            // From its nodes in order (SortedTrees): its enumerator rents a stack and checks it per element. Else that
            // enumerator.
            if (SortedTrees.Usable)
                ListTree<T>.Write<TFormatter>(ListTree<T>.ViewOf(value)._root, value.Count, ref writer);
            else
                NinoGathered.Enumerated<T, ImmutableList<T>.Enumerator>.Write<TFormatter>(
                    value.GetEnumerator(), value.Count, ref writer);
        }

        public void Deserialize(ref Reader reader, ref ImmutableList<T> value) => value = Read(ref reader);

        // As Write.
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static ImmutableList<T> Read(ref Reader reader) =>
            ImmutableCollections.ReadTree<T, TFormatter, ImmutableList<T>, Builder>(ref reader,
                ImmutableCollections.RawSize<T, TFormatter>());

        private readonly struct Builder : IImmutableBuilder<T, ImmutableList<T>>
        {
            public ImmutableList<T> Empty => ImmutableList<T>.Empty;

            public ImmutableList<T> Build(NinoTreeInput<T> items) =>
                SortedTrees.Usable ? ListTree<T>.Create(items) : ImmutableList.CreateRange(items.ToArray());
        }
    }
}
