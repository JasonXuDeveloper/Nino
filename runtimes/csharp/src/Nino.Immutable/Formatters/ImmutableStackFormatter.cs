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

        // Out of line, like Nino.Core's BclCollections.WriteSorted. Inlined,
        // the walk's setup (its source built and passed by value) took registers and stack from every caller (asm.py,
        // a top-level ImmutableSortedSet<int> write: 43 stack accesses, 33 out of line).
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Write(ImmutableStack<T> value, ref Writer writer)
        {
            // Its nodes where their layout was checked (StackNodes), else its enumerator, which calls Pop and Peek per
            // element.
            if (StackNodes.Usable)
                NinoGathered.WriteChainReversed<T, TFormatter>(value, end: ImmutableStack<T>.Empty, ref writer);
            else
                WriteEnumerated(value, ref writer);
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

        public void Deserialize(ref Reader reader, ref ImmutableStack<T> value) => value = Read(ref reader);

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static ImmutableStack<T> Read(ref Reader reader)
        {
            if (StackNodes.Usable)
                return Unsafe.As<ImmutableStack<T>>(
                    NinoGathered.ReadChainReversed<T, TFormatter>(end: ImmutableStack<T>.Empty, ref reader));
            var items = ImmutableCollections.Read<T, TFormatter>(ref reader);
            return items == null ? null : ImmutableStack.Create(items);
        }
    }
}
