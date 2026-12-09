using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Nino.Core;
using Nino.Core.CompilerServices;

namespace Nino.Immutable
{
    /// <summary>
    /// <c>ImmutableStack&lt;T&gt;</c>: count (-1 = null), then the elements bottom to top, as a <c>Stack&lt;T&gt;</c>, so
    /// pushing them in order rebuilds it.
    /// </summary>
    public struct ImmutableStackFormatter<T, TFormatter> : INinoFormatter<ImmutableStack<T>>
        where TFormatter : struct, INinoFormatter<T>
    {
        public void Serialize(ImmutableStack<T> value, ref Writer writer)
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
        private static void Write(ImmutableStack<T> value, ref Writer targetWriter)
        {
            Writer writer = default;
            targetWriter.CopyTo(ref writer);
            // One walk of the nodes, top to bottom, into the gather's chunks, written in reverse: counting them first
            // walked the linked nodes twice, and the walk, not the copy, is what costs (#305: ImmutableStack<int> of
            // 1,000 written at 0.48x LuminPack's speed on EPYC 7763, 0.81x on Neoverse-N2). The nodes through the mirror
            // (StackNodes), where its enumerator calls Pop and Peek per element; that enumerator where it does not match.
            if (StackNodes.Usable)
                NinoGathered.WriteReversed<T, TFormatter, StackItems<T>>(new(StackNode<T>.Of(value), null), ref writer);
            else
                WriteEnumerated(value, ref writer);

            writer.CopyTo(ref targetWriter);
        }

        // The fallback where the node mirror is not usable, out of line: inlined, its generic call took a runtime
        // handle lookup in Write's code shared over a class (asm.py: CORINFO_HELP_RUNTIMEHANDLE_METHOD).
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void WriteEnumerated(ImmutableStack<T> value, ref Writer writer) =>
            NinoGathered.WriteReversed<T, TFormatter, NinoGathered.Enumerated<T, Enumerator>>(
                new(new Enumerator(value.GetEnumerator())), ref writer);

        private struct Enumerator : IEnumerator<T>
        {
            private ImmutableStack<T>.Enumerator _items;

            public Enumerator(ImmutableStack<T>.Enumerator items) => _items = items;
            public T Current => _items.Current;
            object IEnumerator.Current => Current;
            public bool MoveNext() => _items.MoveNext();
            void IEnumerator.Reset() => throw new NotSupportedException();
            public void Dispose() { }
        }

        public void Deserialize(ref Reader reader, ref ImmutableStack<T> value)
        {
            var array = ImmutableCollections.Read<T, TFormatter>(ref reader);
            value = array == null ? null : ImmutableStack.CreateRange(array);
        }
    }
}
