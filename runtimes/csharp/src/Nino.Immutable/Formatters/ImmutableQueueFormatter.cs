using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Nino.Core;
using Nino.Core.CompilerServices;

namespace Nino.Immutable
{
    /// <summary><c>ImmutableQueue&lt;T&gt;</c>: count (-1 = null), then the elements front to back, as a <c>Queue&lt;T&gt;</c>.</summary>
    public struct ImmutableQueueFormatter<T, TFormatter> : INinoFormatter<ImmutableQueue<T>>
        where TFormatter : struct, INinoFormatter<T>
    {
        public void Serialize(ImmutableQueue<T> value, ref Writer writer)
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
        private static void Write(ImmutableQueue<T> value, ref Writer writer)
        {
            // It keeps no count: its nodes walked a chunk at a time (StackNodes: its front stack, then its back one as
            // the queue keeps it reversed), the count patched after the elements (values whose memory is their wire
            // form walked straight into the writer's buffer). Its enumerator calls Pop and Peek per element, neither
            // inlined (1,000 ints written in 1.55 times the time); it stays for a back not reversed yet, which it
            // reverses and the queue keeps, and where the mirror does not match. Through IEnumerable<T> each step was
            // two interface calls (1.6 times the time), and walked into a rented array first, 1.2 times (local quick
            // runs).
            if (!StackNode<T>.TryItems(value, out var nodes))
            {
                NinoGathered.Enumerated<T, Enumerator>.Write<TFormatter>(new(value.GetEnumerator()), -1, ref writer);
                return;
            }
#if NET8_0_OR_GREATER
            if (!typeof(T).IsValueType && NinoGathered.WritesNodes<TFormatter>())
            {
                NinoGathered.WriteNodes<TFormatter, StackNodeWalk>(nodes.ReferenceNodes(), -1, NinoRun.NoKey,
                    ref writer);
                return;
            }
#endif
            NinoGathered.Write<T, TFormatter, StackItems<T>>(nodes, -1, ref writer);
        }

        private struct Enumerator : IEnumerator<T>
        {
            private ImmutableQueue<T>.Enumerator _items;

            public Enumerator(ImmutableQueue<T>.Enumerator items) => _items = items;
            public T Current => _items.Current;
            object IEnumerator.Current => Current;
            public bool MoveNext() => _items.MoveNext();
            void IEnumerator.Reset() => throw new NotSupportedException();
            public void Dispose() { }
        }

        public void Deserialize(ref Reader reader, ref ImmutableQueue<T> value)
        {
            var array = ImmutableCollections.Read<T, TFormatter>(ref reader);
            value = array == null ? null : ImmutableQueue.CreateRange(array);
        }
    }
}
