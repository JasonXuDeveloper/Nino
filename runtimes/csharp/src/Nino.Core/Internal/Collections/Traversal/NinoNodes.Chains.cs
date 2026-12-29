using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core.CompilerServices;

#pragma warning disable CS8500 // The address of a struct that holds references: of a local on the stack only.

namespace Nino.Core.Internal
{
    // Chains of nodes that each hold an element and the next node (NinoChainNode): a stack's, a queue's two.
    internal static unsafe partial class NinoNodes
    {
        private const int FrameNodes = 2 * Row<object>.Length;

        // Frames of about 350 bytes: some 1.5 KB of stack for the longest chain they take. Gathering the rest is as fast
        // from there on (strings of a ConcurrentStack, 1,000 and 4,000 of them: 1.07 and 1.05 of a gather with 512 nodes
        // on the stack, 1.00 and 0.99 with 128).
        private const int StackNodes = 4 * FrameNodes;

        // The elements in rows, whose frames take some 150 bytes more each.
        private const int RowsStack = 4096;

        /// <summary>Where a node keeps its two fields. A constant where it can be, since each node waits for the load of
        /// the one before it (100 <c>int</c> of an <c>ImmutableQueue</c>: 473 cycles with the offset in a register, 286
        /// so); never a type argument that is a class, whose code is shared: a lookup and a call per node.</summary>
        internal interface ILink
        {
            object Next(object node);
            ref byte Value(object node);
        }

        /// <summary>The same for a chain that is walked back.</summary>
        private interface IKeptLink : ILink
        {
            /// <summary>What a walk back keeps of a node: its element where that is a reference, so that the node is not
            /// read again (4,000 strings of a <c>ConcurrentStack</c>: 1.36 of the time with the nodes kept), else the
            /// node.</summary>
            object Kept(object node);

            /// <summary>The value of the node <paramref name="kept"/> is of.</summary>
            ref byte ValueOf(ref object kept);
        }

        /// <summary>The same for a node that holds a key beside the value.</summary>
        internal interface IPairLink : ILink
        {
            /// <summary>The key, <paramref name="offset"/> bytes from the <paramref name="value"/>.</summary>
            ref byte Key(ref byte value, nint offset);
        }

        private readonly struct ValueLink<T> : ILink
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public object Next(object node) => Unsafe.As<NinoChainNode<T>>(node).Next;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public ref byte Value(object node) => ref Unsafe.As<T, byte>(ref Unsafe.As<NinoChainNode<T>>(node).Value);
        }

        private readonly struct ReferenceLink : IKeptLink
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public object Next(object node) => Unsafe.As<NinoChainNode<object>>(node).Next;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public ref byte Value(object node) =>
                ref Unsafe.As<object, byte>(ref Unsafe.As<NinoChainNode<object>>(node).Value);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public object Kept(object node) => Unsafe.As<NinoChainNode<object>>(node).Value;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public ref byte ValueOf(ref object kept) => ref Unsafe.As<object, byte>(ref kept);
        }

        /// <summary>For structs and pairs with references, over which code is shared too.</summary>
        internal readonly struct OffsetLink : IPairLink, IKeptLink
        {
            private readonly nint _next, _value;

            public OffsetLink(int next, int value) => (_next, _value) = (next, value);

            public static OffsetLink Of<T>() => new(Offsets<T>.Next, Offsets<T>.Value);

            /// <summary>Where a node keeps its value: a JIT-time constant for values without references.</summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static int ValueAt<T>() => Offsets<T>.Value;

            private static class Offsets<T>
            {
                private static readonly NinoChainNode<T> Node = new();
                public static readonly int Next = ObjectFields.OffsetOf(Node, ref Node.Next);
                public static readonly int Value = ObjectFields.OffsetOf(Node, ref Node.Value);
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public object Next(object node) => ObjectFields.At<object>(node, _next);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public ref byte Value(object node) => ref ObjectFields.At<byte>(node, _value);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public object Kept(object node) => node;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public ref byte ValueOf(ref object kept) => ref Value(kept);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public ref byte Key(ref byte value, nint offset) => ref Unsafe.AddByteOffset(ref value, offset);
        }

        /// <summary>The nodes from one on, then those from another on, each chain up to its end.</summary>
        private struct Chain<TLink> : INinoNodeWalk where TLink : struct, ILink
        {
            private object _node, _then;
            private readonly object _end;
            private readonly TLink _link;

            public Chain(object node, object then, object end, TLink link) =>
                (_node, _then, _end, _link) = (node, then, end, link);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public ref byte TakeValue()
            {
                object node = _node;
                if (node == _end)
                {
                    node = _then;
                    if (node == _end)
                        return ref Unsafe.NullRef<byte>();
                    _then = _end;
                }

                _node = _link.Next(node);
                return ref _link.Value(node);
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public ref byte Key(ref byte value, nint offset) => ref Unsafe.AddByteOffset(ref value, offset);
        }

        /// <summary>The values of a chain, each chunk filled from its end.</summary>
        private struct ChainValues<T, TLink> : INinoGatherSource<T> where TLink : struct, ILink
        {
            private object _node;
            private readonly object _end;
            private readonly TLink _link;

            public ChainValues(object node, object end, TLink link) => (_node, _end, _link) = (node, end, link);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public int Fill(Span<T> chunk)
            {
                // The store of a reference is a call, and x64 keeps five values over one: this, the chunk, the node (not the
                // next as well), the end and one index, not a place too. The chunk's length is a constant for the same
                // reason. With all of them live an element took five accesses of the stack.
                Debug.Assert(chunk.Length == NinoGather<T>.Length);
                ref T first = ref MemoryMarshal.GetReference(chunk);
                object node = _node, end = _end;
                nint left = NinoGather<T>.Length;
                while (left != 0 && node != end)
                {
                    Unsafe.Add(ref first, --left) = Unsafe.As<byte, T>(ref _link.Value(node));
                    node = _link.Next(node);
                }

                _node = node;
                return NinoGather<T>.Length - (int)left;
            }

            public void Finish() { }
        }

        /// <summary>
        /// A new chain of the <paramref name="count"/> elements that follow, each read into its node: in their order, or,
        /// <paramref name="reversed"/>, each before the one read before it (a stack, which the data holds bottom to top).
        /// <paramref name="type"/> is the nodes' (<see cref="ObjectTypes.Retype"/>), <paramref name="end"/> what the chain
        /// ends with. Nothing else sees the nodes before the last is read.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static object ReadChain<T, TFormatter>(int count, object end, IntPtr type, bool reversed, ref Reader reader)
            where TFormatter : struct, INinoFormatter<T>
        {
            NinoChainNode<T> head = Unsafe.As<NinoChainNode<T>>(end), last = null;
            var items = new NinoReads<T, TFormatter>(count, ref reader);
            for (int i = 0; i < count; i++)
            {
                var node = new NinoChainNode<T>();
                if (reversed)
                    node.Next = head;
                ObjectTypes.Retype(node, type);
                items.Next(i, ref node.Value);
                if (reversed || last == null)
                    head = node;
                else
                    last.Next = node;
                last = node;
            }

            items.Close(ref reader);
            if (!reversed && last != null)
                last.Next = Unsafe.As<NinoChainNode<T>>(end);
            return head;
        }

        /// <summary>What is kept (<see cref="ILink.Kept"/>) of nodes, in the order of their chain, and of those before them.
        /// </summary>
        private struct SavedRun
        {
            public Row<object>.Slot* Nodes;
            public int Count;
            public SavedRun* Before;
        }

        /// <summary>The elements of saved nodes, the last one's first.</summary>
        private struct SavedNodes<TLink> : INinoNodeWalk where TLink : struct, IKeptLink
        {
            private Row<object>.Slot* _nodes;
            private int _left;
            private SavedRun* _before;
            private readonly TLink _link;

            public SavedNodes(SavedRun* last, TLink link)
            {
                _nodes = last->Nodes;
                _left = last->Count;
                _before = last->Before;
                _link = link;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public ref byte TakeValue()
            {
                if (_left == 0)
                {
                    if (_before == null)
                        return ref Unsafe.NullRef<byte>();
                    _nodes = _before->Nodes;
                    _left = _before->Count;
                    _before = _before->Before;
                }

                return ref _link.ValueOf(ref _nodes[--_left].Value);
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public ref byte Key(ref byte value, nint offset) => ref Unsafe.AddByteOffset(ref value, offset);
        }

        /// <summary>Whether a chain gives <paramref name="items"/>, <paramref name="count"/> of them.</summary>
        public static bool GivesChain<T>(object node, object then, object end, IEnumerable<T> items, int count)
            where T : class =>
            Gives(new Chain<ReferenceLink>(node, then, end, default), items, count, byReference: true);

        /// <summary>Writes the count and the elements of a chain: <see cref="NinoGathered.WriteChain{T,TFormatter}"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteChain<T, TFormatter>(object node, object then, object end, ref Writer writer)
            where TFormatter : struct, INinoFormatter<T>
        {
            if (!typeof(T).IsValueType)
                Write<T, TFormatter, Chain<ReferenceLink>>(new(node, then, end, default), -1, ref writer);
            else if (RuntimeHelpers.IsReferenceOrContainsReferences<T>())
                Write<T, TFormatter, Chain<OffsetLink>>(new(node, then, end, OffsetLink.Of<T>()), -1, ref writer);
            else
                Write<T, TFormatter, Chain<ValueLink<T>>>(new(node, then, end, default), -1, ref writer);
        }

        /// <summary>
        /// Writes the count and the elements of a chain from its last to its first (a stack, bottom to top, so that
        /// pushing the elements in order rebuilds it). Values are filled in from their last place on, once their number
        /// is known, or gathered from the end of their chunk on. Of elements with references, which a chunk takes at a
        /// write barrier each, the nodes are saved in the frames of a recursion, then walked back: the deepest frame
        /// writes, so that one loop writes them all. Those past the stack's share are gathered.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteChainReversed<T, TFormatter>(object node, object end, ref Writer writer)
            where TFormatter : struct, INinoFormatter<T>
        {
            if (!typeof(T).IsValueType)
                WriteSaved<T, TFormatter, ReferenceLink>(node, end, default, null, 0, ref writer);
            else if (TakesRows<T, TFormatter>(-1))
                WriteRowsReversed<T, TFormatter>(node, end, OffsetLink.Of<T>(), 0, ref writer);
            else if (RuntimeHelpers.IsReferenceOrContainsReferences<T>())
                WriteSaved<T, TFormatter, OffsetLink>(node, end, OffsetLink.Of<T>(), null, 0, ref writer);
            else if (NinoGather.FixedSize<T, TFormatter>() <= 0 ||
                     !TryWriteShort<T, NinoFixedItem<T, TFormatter>>(node, end, ref writer))
                NinoGather.WriteReversed<T, TFormatter, ChainValues<T, ValueLink<T>>>(new(node, end, default), ref writer,
                    fillsBackwards: true);
        }

        /// <summary><see cref="WriteRows"/> of a chain's elements from its last to its first: each frame of a recursion
        /// fills its row from the end and writes it once those after it are written; past the stack's share they are
        /// gathered.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteRowsReversed<T, TFormatter>(object node, object end, OffsetLink link, int count,
            ref Writer writer)
            where TFormatter : struct, INinoFormatter<T>
        {
            Row<T> row;
            var slots = (Row<T>.Slot*)&row;
            int free = Row<T>.Length;
            while (free != 0 && node != end)
            {
                object taken = node;
                node = link.Next(taken);
                slots[--free].Value = Unsafe.As<byte, T>(ref link.Value(taken));
            }

            int filled = Row<T>.Length - free;
            count += filled;
            if (free != 0)
                writer.WriteLength(count);
            else if (count * Unsafe.SizeOf<T>() < RowsStack)
                WriteRowsReversed<T, TFormatter>(node, end, link, count, ref writer);
            else
                NinoGather.WriteReversed<T, TFormatter, ChainValues<T, OffsetLink>>(new(node, end, link), ref writer,
                    fillsBackwards: true, after: count);
            if (filled != 0)
                NinoRuns.Write<T, TFormatter>(ref slots[free].Value, filled, ref writer);
        }

        /// <summary>Counts a chain, unless it is longer than a frame's nodes, and fills in its elements from the last
        /// place on. Only of a short one: there the second walk overlaps the first, while a longer one waits for every
        /// node twice (4 <c>int</c>: 18 cycles, 50 through a chunk).</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool TryWriteShort<T, TItem>(object node, object end, ref Writer writer)
            where TItem : struct, INinoFixedItem
        {
            int left = FrameNodes;
            for (object next = node; next != end; next = default(ValueLink<T>).Next(next))
            {
                if (--left < 0)
                    return false;
            }

            int count = FrameNodes - left;
            int size = default(TItem).Size, lead = default(TItem).Lead(count);
            ref byte first = ref NinoGather.Reserve(count, size, lead, ref writer);
            ref byte stop = ref Unsafe.Add(ref first, lead);
            ref byte at = ref Unsafe.Add(ref stop, count * size);
            while (!Unsafe.AreSame(ref at, ref stop))
            {
                at = ref Unsafe.Subtract(ref at, size);
                default(TItem).Write(node, OffsetLink.ValueAt<T>(), OffsetLink.ValueAt<T>(), ref at);
                node = default(ValueLink<T>).Next(node);
            }

            default(TItem).Settle(ref first, lead, count);
            return true;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteSaved<T, TFormatter, TLink>(object node, object end, TLink link, SavedRun* before,
            int count, ref Writer writer)
            where TFormatter : struct, INinoFormatter<T>
            where TLink : struct, IKeptLink
        {
            Frame frame = default;
            SavedRun run;
            run.Nodes = (Row<object>.Slot*)&frame;
            run.Count = Save(ref node, end, link, run.Nodes);
            run.Before = before;
            count += run.Count;
            if (run.Count < FrameNodes)
                Write<T, TFormatter, SavedNodes<TLink>>(new(&run, link), count, ref writer);
            else if (count < StackNodes)
                WriteSaved<T, TFormatter, TLink>(node, end, link, &run, count, ref writer);
            else
            {
                NinoGather.WriteReversed<T, TFormatter, ChainValues<T, TLink>>(new(node, end, link), ref writer,
                    fillsBackwards: true, after: count);
                Write<T, TFormatter, SavedNodes<TLink>>(new(&run, link), CountWritten(count), ref writer);
            }
        }

        /// <summary>Puts what is kept of the nodes from <paramref name="node"/> on into a frame's slots, as many as it has; returns how
        /// many, and the next node.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int Save<TLink>(ref object node, object end, TLink link, Row<object>.Slot* slots)
            where TLink : struct, IKeptLink
        {
            object next = node;
            int saved = 0;
            for (; saved < FrameNodes && next != end; next = link.Next(next))
                slots[saved++].Value = link.Kept(next);
            node = next;
            return saved;
        }

        private ref struct Frame
        {
#pragma warning disable CS0169 // Reached by the first one's address.
            private Row<object> _0, _1;
#pragma warning restore CS0169
        }
    }
}
