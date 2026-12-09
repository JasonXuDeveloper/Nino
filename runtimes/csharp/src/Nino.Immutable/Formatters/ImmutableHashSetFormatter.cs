using System.Collections.Generic;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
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

        // Out of line, using a local writer, as Nino.Core's own trees (BclCollections.WriteSorted): inlined,
        // the walk's setup (its source built and passed by value) took registers and stack from every caller (asm.py,
        // a top-level ImmutableSortedSet<int> write: 43 stack accesses, 33 out of line, the writer's copy in and out).
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Write(ImmutableHashSet<T> value, ref Writer targetWriter)
        {
            Writer writer = default;
            targetWriter.CopyTo(ref writer);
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

            writer.CopyTo(ref targetWriter);
        }

        public void Deserialize(ref Reader reader, ref ImmutableHashSet<T> value)
        {
            var array = ImmutableCollections.Read<T, TFormatter>(ref reader);
            if (array == null)
            {
                value = null;
                return;
            }

            value = Build(array);
        }

        // Built as its tree where it can be (HashTrees), else added one by one to a builder (CreateRange enumerates
        // through IEnumerable<T>); out of line.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ImmutableHashSet<T> Build(T[] items)
        {
            // Empty: the shared instance, which a builder would return too, without allocating one.
            if (items.Length == 0)
                return ImmutableHashSet<T>.Empty;
            if (HashTrees.Usable && SetTree<T>.Create(items) is { } set)
                return set;

            // Added one by one: a hash shared by many items is checked first (hash flooding).
            HashTrees.CheckCollisions(items, typeof(ImmutableHashSet<T>));
            var builder = ImmutableHashSet.CreateBuilder<T>();
            foreach (var item in items)
            {
                if (!builder.Add(item))
                    ImmutableCollections.DuplicateKey(typeof(ImmutableHashSet<T>));
            }

            return builder.ToImmutable();
        }
    }
}
