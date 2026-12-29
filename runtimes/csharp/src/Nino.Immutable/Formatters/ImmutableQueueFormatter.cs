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

        // Keep the walk's setup off the caller's frame.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Write(ImmutableQueue<T> value, ref Writer writer)
        {
            // It keeps no count: its nodes (its front stack, then its back one as the queue keeps it reversed) written
            // as they are walked, the count patched after them. Its enumerator calls Pop and Peek per element, neither
            // inlined (1,000 ints written in 1.55 times the time); it stays for a back not reversed yet, which it
            // reverses and the queue keeps, and where the layout is another.
            if (QueueView<T>.TryChains(value, out object front, out object back))
                NinoGathered.WriteChain<T, TFormatter>(front, back, end: ImmutableStack<T>.Empty, ref writer);
            else
                NinoGathered.Enumerated<T, Enumerator>.Write<TFormatter>(new(value.GetEnumerator()), -1, ref writer);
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

        public void Deserialize(ref Reader reader, ref ImmutableQueue<T> value) => value = Read(ref reader);

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static ImmutableQueue<T> Read(ref Reader reader)
        {
            if (StackNodes.Usable)
                return QueueView<T>.Of(NinoGathered.ReadChain<T, TFormatter>(end: ImmutableStack<T>.Empty, ref reader));
            var items = ImmutableCollections.Read<T, TFormatter>(ref reader);
            return items == null ? null : ImmutableQueue.Create(items);
        }
    }
}
