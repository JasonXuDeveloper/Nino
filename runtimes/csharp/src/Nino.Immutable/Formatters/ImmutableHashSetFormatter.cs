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

        public void Deserialize(ref Reader reader, ref ImmutableHashSet<T> value) =>
            value = NinoTreeInput<T>.ReadsRaw<TFormatter>()
                ? ReadRaw(ref reader)
                : ImmutableCollections.ReadItems<T, TFormatter, ImmutableHashSet<T>, Builder>(ref reader);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ImmutableHashSet<T> ReadRaw(ref Reader reader)
        {
            if (ImmutableCollections.TryReadCached<T, ImmutableHashSet<T>, Builder>(ref reader, Unsafe.SizeOf<T>(),
                    out var payload, out var value))
                return value;

            var input = NinoTreeInput<T>.FromWire<TFormatter>(payload);
            var built = HashTrees.Usable ? SetTree<T>.Create(input) : BuildAligned(input);
            return ImmutableReadCache<ImmutableHashSet<T>>.Remember(payload, built);
        }

        private readonly struct Builder : IImmutableBuilder<T, ImmutableHashSet<T>>
        {
            public ImmutableHashSet<T> Empty => ImmutableHashSet<T>.Empty;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public ImmutableHashSet<T> Build(T[] items, int count) =>
                BuildTree(items.AsSpan(0, count));
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ImmutableHashSet<T> BuildAligned(NinoTreeInput<T> input)
        {
            var items = ImmutableCollections.RentAligned(input);
            try
            {
                return BuildTree(items.AsSpan(0, input.Count));
            }
            finally
            {
                NinoTreeInput<T>.ReturnRented(items);
            }
        }

        // Built as its tree where it can be (HashTrees), else added one by one to a builder (CreateRange enumerates
        // through IEnumerable<T>); out of line.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ImmutableHashSet<T> BuildTree(ReadOnlySpan<T> items)
        {
            // Empty: the shared instance, which a builder would return too, without allocating one.
            if (items.Length == 0)
                return ImmutableHashSet<T>.Empty;
            if (HashTrees.Usable)
                return SetTree<T>.Create(new NinoTreeInput<T>(items));

            // Added one by one: a hash shared by many items is checked first (hash flooding).
            HashTrees.CheckCollisions(items, typeof(ImmutableHashSet<T>));
            var builder = ImmutableHashSet.CreateBuilder<T>();
            ref T first = ref MemoryMarshal.GetReference(items);
            for (int i = 0; i < items.Length; i++)
            {
                if (!builder.Add(Unsafe.Add(ref first, i)))
                    ImmutableCollections.DuplicateKey(typeof(ImmutableHashSet<T>));
            }

            return builder.ToImmutable();
        }
    }
}
