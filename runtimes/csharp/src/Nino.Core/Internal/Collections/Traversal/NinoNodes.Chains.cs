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
        // The nodes of a chain whose elements, which hold references, are put in rows on the stack; the rest is
        // gathered, which takes the same time from there on (33 to 100 strings of a ConcurrentStack: .58 to .69 of a
        // gather's time through rows, .69 to .76 with one row and the rest gathered; from 200 on no difference).
        private const int StackNodes = 4 * Rows<object>.Length;

        // The bytes of those rows.
        private const int RowsStack = 4096;

        // The widest element with references that goes through rows, and the widest of which a row holds 32, not 16: a
        // row is zeroed before it is filled (one struct of 80 bytes: 1.9 of a gather's time through a row of 32, 1.2
        // through one of 16; one of 128 bytes: 1.6 through that). For pairs of 16 bytes the longer row pays (17 to 129
        // of them: .42 to .76 of a gather's time, .64 to .90 through rows of 16).
        private const int WidestChainItem = 96;
        private const int NarrowItem = 32;

        // The longest chain of narrow values that is counted before it is written. Where lengths change, the end of a
        // count is mispredicted, so all of the walk that fills comes after it (stacks of 32 to 96 int in turn: .67 of
        // the time of two walks with 32 counted, .81 with 64).
        private const int MostCounted = 32;

        // The widest value that goes through a row on the stack. The second copy of a wider one takes longer than a
        // second walk, so a chain of those is counted however long it is (33 values of 24 bytes took 1.4 times as long
        // through the row on Arm64, 1.8 on x64).
        private const int WidestValue = 16;

        /// <summary>Where a node keeps its two fields. A constant where it can be, since each node waits for the load
        /// of the one before it (100 <c>int</c> of an <c>ImmutableQueue</c>: 473 cycles with the offset in a register,
        /// 286 so); never a type argument that is a class, whose code is shared: a lookup and a call a node.</summary>
        internal interface ILink
        {
            object Next(object node);
            ref byte Value(object node);
        }

        /// <summary>The same for a node that holds a key beside the value.</summary>
        internal interface IPairLink : ILink
        {
            /// <summary>The key, <paramref name="offset"/> bytes from the value.</summary>
            ref byte Key(object node, nint offset);
        }

        private readonly struct ValueLink<T> : ILink
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public object Next(object node) => Unsafe.As<NinoChainNode<T>>(node).Next;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public ref byte Value(object node) => ref Unsafe.As<T, byte>(ref Unsafe.As<NinoChainNode<T>>(node).Value);
        }

        private readonly struct ReferenceLink : ILink
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public object Next(object node) => Unsafe.As<NinoChainNode<object>>(node).Next;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public ref byte Value(object node) =>
                ref Unsafe.As<object, byte>(ref Unsafe.As<NinoChainNode<object>>(node).Value);
        }

        /// <summary>For structs and pairs with references, over which code is shared too.</summary>
        internal readonly struct OffsetLink : IPairLink
        {
            private readonly nint _next, _value;

            public OffsetLink(int next, int value) => (_next, _value) = (next, value);

            public static OffsetLink Of<T>() => new(Offsets<T>.Next, Offsets<T>.Value);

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
            public ref byte Key(object node, nint offset) => ref ObjectFields.At<byte>(node, _value + offset);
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
            public bool TryTake(out object node)
            {
                node = _node;
                if (node == _end)
                {
                    node = _then;
                    if (node == _end)
                        return false;
                    _then = _end;
                }

                _node = _link.Next(node);
                return true;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public ref byte Value(object node) => ref _link.Value(node);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public ref byte Key(object node, nint offset) => ref Unsafe.AddByteOffset(ref _link.Value(node), offset);
        }

        /// <summary>The values of a chain, each chunk filled from its end.</summary>
        private struct ChainValues<T> : INinoGatherSource<T>
        {
            private object _node;
            private readonly object _end;

            public ChainValues(object node, object end) => (_node, _end) = (node, end);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public int Fill(Span<T> chunk)
            {
                Debug.Assert(chunk.Length == NinoGather<T>.Length);
                ref T first = ref MemoryMarshal.GetReference(chunk);
                object node = _node, end = _end;
                nint left = NinoGather<T>.Length;
                if (RuntimeHelpers.IsReferenceOrContainsReferences<T>() && Unsafe.SizeOf<T>() <= NarrowItem)
                {
                    // A reference stored in an array takes a write barrier, in a row on the stack none, and a copy of
                    // the row one for all (1,000 strings in .83 of the time on Arm64, .71 on x64).
                    LongRow<T> values;
                    while (left >= LongRow<T>.Length && node != end)
                    {
                        var row = FillRow((Row<T>.Slot*)&values, LongRow<T>.Length, ref node, end, out int filled);
                        left -= filled;
                        MemoryMarshal.CreateReadOnlySpan(ref row->Value, filled)
                            .CopyTo(MemoryMarshal.CreateSpan(ref Unsafe.Add(ref first, left), filled));
                    }
                }

                // The store of a reference is a call, and x64 keeps five values over one: this, the chunk, the node
                // (not the next as well), the end and one index, not a place too. The chunk's length is a constant for
                // the same reason. With all of them live an element took five accesses of the stack.
                while (left != 0 && node != end)
                {
                    var from = Unsafe.As<NinoChainNode<T>>(node);
                    Unsafe.Add(ref first, --left) = from.Value;
                    node = from.Next;
                }

                _node = node;
                return NinoGather<T>.Length - (int)left;
            }

            public void Finish() { }
        }

        /// <summary>
        /// A new chain of the <paramref name="count"/> elements that follow, each read into its node: in their order,
        /// or, <paramref name="reversed"/>, each before the one read before it (a stack, which the data holds bottom to
        /// top). <paramref name="type"/> is the nodes' (<see cref="ObjectTypes.Retype"/>), <paramref name="end"/> what
        /// the chain ends with. Nothing else sees the nodes before the last is read.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static object ReadChain<T, TFormatter>(int count, object end, IntPtr type, bool reversed,
            ref Reader reader)
            where TFormatter : struct, INinoFormatter<T>
        {
            NinoChainNode<T> head = Unsafe.As<NinoChainNode<T>>(end), last = null;
            var items = new NinoReads<T, TFormatter>(count, ref reader);
            // Down to 0, so that where the elements may come in any order one register says how many are left and which
            // is next: a chain in their order is then made from its last element, each node in front of the others.
            for (int left = count - 1; left >= 0; left--)
            {
                var node = new NinoChainNode<T>();
                if (reversed || NinoReads<T, TFormatter>.AnyOrder)
                    node.Next = head;
                ObjectTypes.Retype(node, type);
                items.Next(!reversed && NinoReads<T, TFormatter>.AnyOrder ? left : count - 1 - left, ref node.Value);
                if (reversed || NinoReads<T, TFormatter>.AnyOrder || last == null)
                    head = node;
                else
                    last.Next = node;
                last = node;
            }

            items.Close(ref reader);
            if (!reversed && !NinoReads<T, TFormatter>.AnyOrder && last != null)
                last.Next = Unsafe.As<NinoChainNode<T>>(end);
            return head;
        }

        /// <summary>Whether a chain gives <paramref name="items"/>, <paramref name="count"/> of them.</summary>
        public static bool GivesChain<T>(object node, object then, object end, IEnumerable<T> items, int count)
            where T : class =>
            Gives(new Chain<ReferenceLink>(node, then, end, default), items, count, byReference: true);

        /// <summary>Writes the count and the elements of a chain: <see
        /// cref="NinoGathered.WriteChain{T,TFormatter}"/>.</summary>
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
        /// pushing the elements in order rebuilds it): elements with references through rows on the stack, the widest
        /// gathered; values of a fixed size counted and filled in where they are few or wide, others through one row.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteChainReversed<T, TFormatter>(object node, object end, ref Writer writer)
            where TFormatter : struct, INinoFormatter<T>
        {
            if (!RuntimeHelpers.IsReferenceOrContainsReferences<T>())
            {
                if (NinoGather.FixedSize<T, TFormatter>() > 0)
                    WriteFixedReversed<T, TFormatter>(node, end, ref writer);
                else if (Unsafe.SizeOf<T>() <= WidestValue)
                    WriteValuesReversed<T, TFormatter>(node, end, ref writer);
                else
                    GatherReversed<T, TFormatter>(node, end, 0, ref writer);
            }
            else if (Unsafe.SizeOf<T>() <= WidestChainItem)
                WriteRowReversed<T, TFormatter>(node, end, 0, ref writer);
            else
                GatherReversed<T, TFormatter>(node, end, 0, ref writer);
        }

        /// <summary>
        /// Counts the elements of a chain that is short or whose values are wide, then fills them into their
        /// reservation from its end. Four nodes a round, since each node waits for the load of the one before it: the
        /// fewer instructions that do not wait, the more of the second pass is under way while the first one waits. Not
        /// once through a row on the stack: the block that copies it loads several of the narrow stores that filled it
        /// at once, which waits until they have left for the cache (24 <c>int</c>: about 15 cycles of 60). A longer
        /// chain of narrow values is followed once (<see cref="WriteValuesReversed"/>), from its first node again: the
        /// nodes counted are in the cache by then.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteFixedReversed<T, TFormatter>(object node, object end, ref Writer writer)
            where TFormatter : struct, INinoFormatter<T>
        {
            ValueLink<T> link = default;
            int count = 0;
            object next = node;
            for (; next != end && (count != MostCounted || Unsafe.SizeOf<T>() > WidestValue); count += 4)
            {
                next = link.Next(next);
                if (next == end)
                {
                    count += 1;
                    break;
                }

                next = link.Next(next);
                if (next == end)
                {
                    count += 2;
                    break;
                }

                next = link.Next(next);
                if (next == end)
                {
                    count += 3;
                    break;
                }

                next = link.Next(next);
            }

            if (Unsafe.SizeOf<T>() <= WidestValue && next != end)
            {
                WriteValuesReversed<T, TFormatter>(node, end, ref writer);
                return;
            }

            NinoFixedItem<T, TFormatter> item = default;
            var walk = new Chain<ValueLink<T>>(node, end, end, link);
            int size = item.Size, lead = item.Lead(count);
            ref byte first = ref NinoGather.Reserve(count, size, lead, ref writer);
            ref byte at = ref Unsafe.Add(ref first, (nint)lead + (nint)count * size);
            int left = count;
            for (; left >= 4; left -= 4)
            {
                at = ref Unsafe.Subtract(ref at, 4 * size);
                item.Write(ref walk, node, 0, ref at, 3 * size);
                node = link.Next(node);
                item.Write(ref walk, node, 0, ref at, 2 * size);
                node = link.Next(node);
                item.Write(ref walk, node, 0, ref at, size);
                node = link.Next(node);
                item.Write(ref walk, node, 0, ref at);
                node = link.Next(node);
            }

            for (; left != 0; left--)
            {
                at = ref Unsafe.Subtract(ref at, size);
                item.Write(ref walk, node, 0, ref at);
                node = link.Next(node);
            }

            item.Settle(ref first, lead, count);
        }

        /// <summary>Narrow values through one long row: nothing zeroes it, and a second one would take a frame and a
        /// call of the kernel.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteValuesReversed<T, TFormatter>(object node, object end, ref Writer writer)
            where TFormatter : struct, INinoFormatter<T>
        {
            ValueRow row;
            WriteRow<T, TFormatter>((Row<T>.Slot*)&row, (sizeof(ValueRow) / Unsafe.SizeOf<T>()) & ~3, node, end, 0,
                ref writer);
        }

        /// <summary>Elements with references through a row of 32, wide ones of 16; <paramref name="after"/> as in
        /// <see cref="WriteRow{T,TFormatter}"/>.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteRowReversed<T, TFormatter>(object node, object end, int after, ref Writer writer)
            where TFormatter : struct, INinoFormatter<T>
        {
            if (Unsafe.SizeOf<T>() <= NarrowItem)
            {
                Rows<T> row;
                WriteRow<T, TFormatter>((Row<T>.Slot*)&row, Rows<T>.Length, node, end, after, ref writer);
            }
            else
            {
                Row<T> row;
                WriteRow<T, TFormatter>((Row<T>.Slot*)&row, Row<T>.Length, node, end, after, ref writer);
            }
        }

        /// <summary>
        /// Puts the elements of a chain in <paramref name="row"/>, a row on the stack of <paramref name="length"/>,
        /// from its end and hands them to the run's own write. Each node waits for the load of the one before it, so
        /// the chain is followed once, neither counted first nor saved node by node. <paramref name="after"/> elements
        /// were read before these, and follow them.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WriteRow<T, TFormatter>(Row<T>.Slot* row, int length, object node, object end, int after,
            ref Writer writer)
            where TFormatter : struct, INinoFormatter<T>
        {
            row = FillRow(row, length, ref node, end, out int filled);
            if (node == end && after == 0)
                NinoCollections.WriteSpan<T, TFormatter>(MemoryMarshal.CreateReadOnlySpan(ref row->Value, filled),
                    ref writer);
            else
                WriteLonger<T, TFormatter>(node, end, after, ref row->Value, filled, ref writer);
        }

        /// <summary>The same for a chain that did not end in its first row: the nodes behind this row, in rows while
        /// they are few, then the row. Out of line: what lives over those calls takes saved registers from every short
        /// chain.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteLonger<T, TFormatter>(object node, object end, int after, ref T row, int filled,
            ref Writer writer)
            where TFormatter : struct, INinoFormatter<T>
        {
            after += filled;
            if (node == end)
                writer.WriteLength(after);
            else if (RuntimeHelpers.IsReferenceOrContainsReferences<T>() && after < StackNodes &&
                     after * Unsafe.SizeOf<T>() < RowsStack)
                WriteRowReversed<T, TFormatter>(node, end, after, ref writer);
            else
                GatherReversed<T, TFormatter>(node, end, after, ref writer);
            NinoRuns.Write<T, TFormatter>(ref row, filled, ref writer);
        }

        /// <summary>Puts the elements of the next nodes in a row of <paramref name="length"/>, a multiple of four, from
        /// its end to its start, and returns the first one's place. Four nodes a round, for the reason
        /// <see cref="WriteFixedReversed"/> has.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Row<T>.Slot* FillRow<T>(Row<T>.Slot* row, int length, ref object node, object end,
            out int filled)
        {
            // A place of its own that is stepped: the JIT folds no index into the address of a local.
            var at = row + length;
            filled = 0;
            while (filled != length && node != end)
            {
                var from = Unsafe.As<NinoChainNode<T>>(node);
                at[-1].Value = from.Value;
                node = from.Next;
                if (node == end)
                {
                    filled += 1;
                    return at - 1;
                }

                from = Unsafe.As<NinoChainNode<T>>(node);
                at[-2].Value = from.Value;
                node = from.Next;
                if (node == end)
                {
                    filled += 2;
                    return at - 2;
                }

                from = Unsafe.As<NinoChainNode<T>>(node);
                at[-3].Value = from.Value;
                node = from.Next;
                if (node == end)
                {
                    filled += 3;
                    return at - 3;
                }

                from = Unsafe.As<NinoChainNode<T>>(node);
                at[-4].Value = from.Value;
                node = from.Next;
                at -= 4;
                filled += 4;
            }

            return at;
        }

        /// <summary>Writes the elements of a chain through the gather's chunks. Out of line: the source, passed on the
        /// stack, would enlarge the frame of every short chain.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void GatherReversed<T, TFormatter>(object node, object end, int after, ref Writer writer)
            where TFormatter : struct, INinoFormatter<T> =>
            NinoGather.WriteReversed<T, TFormatter, ChainValues<T>>(new(node, end), ref writer, fillsBackwards: true,
                after: after);

        // A row of values: 512 int, 128 Guid. The field gives it the alignment of the widest.
        [StructLayout(LayoutKind.Sequential, Size = 2048)]
        private struct ValueRow
        {
#pragma warning disable CS0169
            private long _aligned;
#pragma warning restore CS0169
        }

        private ref struct Rows<T>
        {
            public const int Length = 2 * Row<T>.Length;
#pragma warning disable CS0169 // Reached by the first one's address.
            private Row<T> _0, _1;
#pragma warning restore CS0169
        }

        private ref struct LongRow<T>
        {
            public const int Length = 2 * Rows<T>.Length;
#pragma warning disable CS0169 // Reached by the first one's address.
            private Rows<T> _0, _1;
#pragma warning restore CS0169
        }
    }
}
