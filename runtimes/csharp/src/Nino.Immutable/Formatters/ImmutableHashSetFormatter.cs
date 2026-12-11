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

        // Out of line, like Nino.Core's BclCollections.WriteSorted. Inlined,
        // the walk's setup (its source built and passed by value) took registers and stack from every caller (asm.py,
        // a top-level ImmutableSortedSet<int> write: 43 stack accesses, 33 out of line).
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Write(ImmutableHashSet<T> value, ref Writer writer)
        {
            // Its tree walked (HashTrees) in the order its enumerator yields them, a chunk at a time, each chunk written
            // by Nino.Core's run loops (raw elements as one block): the enumerator keeps a pooled stack of nodes and
            // checks it per element. Else that (struct) enumerator: through IEnumerable<T>, each step is two interface
            // calls.
            if (HashTrees.Usable)
                NinoGathered.Write<T, TFormatter, HashTree<T>.Items>(SetTree<T>.ItemsOf(value), value.Count,
                    ref writer);
            else
                NinoGathered.Write<T, TFormatter, NinoGathered.Enumerated<T, ImmutableHashSet<T>.Enumerator>>(
                    new(value.GetEnumerator()), value.Count, ref writer);
        }

        public void Deserialize(ref Reader reader, ref ImmutableHashSet<T> value)
        {
            if (NinoTreeInput<T>.ReadsRaw<TFormatter>())
            {
                value = ReadRaw(ref reader);
                return;
            }

            var items = NinoTreeInput<T>.ReadRented<TFormatter>(ref reader, out int count);
            if (items == null)
            {
                value = null;
                return;
            }

            try
            {
                value = Build(items.AsSpan(0, count));
            }
            finally
            {
                NinoTreeInput<T>.ReturnRented(items);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ImmutableHashSet<T> ReadRaw(ref Reader reader)
        {
            var payload = ImmutableCollections.ReadWire(ref reader, Unsafe.SizeOf<T>(), out int count);
            if (count <= 0)
                return count == 0 ? ImmutableHashSet<T>.Empty : null;
            if (ImmutableReadCache<ImmutableHashSet<T>>.Find(payload) is { } cached)
                return cached;

            var input = NinoTreeInput<T>.FromWire<TFormatter>(payload);
            var built = HashTrees.Usable ? SetTree<T>.Create(input) : Build(input.ToArray());
            return ImmutableReadCache<ImmutableHashSet<T>>.Remember(payload, built);
        }

        // Built as its tree where it can be (HashTrees), else added one by one to a builder (CreateRange enumerates
        // through IEnumerable<T>); out of line.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ImmutableHashSet<T> Build(ReadOnlySpan<T> items)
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
