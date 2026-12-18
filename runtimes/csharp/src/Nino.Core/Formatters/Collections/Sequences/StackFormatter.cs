using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core.CompilerServices;
using Nino.Core.Internal;

namespace Nino.Core
{
    /// <summary><c>Stack&lt;T&gt;</c>: count (-1 = null), then the elements from bottom to top.</summary>
    [NinoFormatterTraits(FormatterTraits.PreservesReadContext,
        argumentCount: 2, last: FormatterTraits.Raw | FormatterTraits.PreservesReadContext)]
    public struct StackFormatter<T, TFormatter> : INinoFormatter<Stack<T>>
        where TFormatter : struct, INinoFormatter<T>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Serialize(Stack<T> value, ref Writer writer) =>
            default(StackFormatter<Stack<T>, T, TFormatter>).Serialize(value, ref writer);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Deserialize(ref Reader reader, ref Stack<T> value) =>
            default(StackFormatter<Stack<T>, T, TFormatter>).Deserialize(ref reader, ref value);
    }

    /// <summary>
    /// A type derived from <c>Stack&lt;T&gt;</c> (and <c>Stack&lt;T&gt;</c> itself): count (-1 = null), then the
    /// elements from bottom to top, so reading is a sequence of pushes. An existing stack is cleared and refilled.
    /// </summary>
    [NinoFormatterTraits(FormatterTraits.PreservesReadContext,
        argumentCount: 3, last: FormatterTraits.Raw | FormatterTraits.PreservesReadContext)]
    public struct StackFormatter<[NinoCreated] TStack, T, TFormatter> : INinoFormatter<TStack>
        where TStack : Stack<T>
        where TFormatter : struct, INinoFormatter<T>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Serialize(TStack value, ref Writer writer)
        {
            if (writer.TryWriteNullLength(value))
                return;

            int count = value.Count;
            if (CollectionViews.Stack)
            {
                // The backing array is bottom to top already (a block for raw elements).
                NinoCollections.WriteSpan<T, TFormatter>(new ReadOnlySpan<T>(CollectionFields.Array<T>(value), 0, count),
                    ref writer);
                return;
            }

            if (count == 0)
                writer.WriteLength(0);
            else
                WriteReversed(value, count, ref writer);
        }

        /// <summary>
        /// The public stack API exposes top-to-bottom order. Copy a short stack once, or gather it into capped
        /// chunks, then write the runs from bottom to top.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void WriteReversed(TStack value, int count, ref Writer writer)
        {
            if (count > NinoGather<T>.Length)
            {
                var source = new NinoGathered.Enumerated<T, Stack<T>.Enumerator>(value.GetEnumerator());
                int stride = NinoKind.Stride<T, TFormatter>();
                if (stride > 0)
                    NinoGather.WriteReversedFixed<T, TFormatter, NinoGathered.Enumerated<T, Stack<T>.Enumerator>>(
                        source, count, stride, ref writer);
                else
                    NinoGather.WriteReversed<T, TFormatter, NinoGathered.Enumerated<T, Stack<T>.Enumerator>>(
                        source, ref writer);
                return;
            }

            var buffer = ArrayPool<T>.Shared.Rent(count);
            try
            {
                value.CopyTo(buffer, 0);
                var items = new Span<T>(buffer, 0, count);
                items.Reverse();
                NinoCollections.WriteSpan<T, TFormatter>(items, ref writer);
            }
            finally
            {
                NinoCollections.ReturnRented(buffer);
            }

        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Deserialize(ref Reader reader, ref TStack value) =>
            Read(ref reader, ref value, CollectionViews.Stack);

        internal static void Read(ref Reader reader, ref TStack value, bool useBackingArray)
        {
            // Each element takes at least its fewest bytes (NinoElements.MinWireSize), which bounds what the
            // collection allocates ahead of them (NinoElements.Heavy).
            if (!reader.TryReadLengthOrDiscard(ref value, NinoElements.MinWireSize<T, TFormatter>(), out int length))
                return;

            var stack = value ??= typeof(TStack) == typeof(Stack<T>)
                ? (TStack)new Stack<T>(Unsafe.SizeOf<T>() > NinoElements.Amplification &&
                    NinoKind<T, TFormatter>.Heavy
                    ? NinoElements.Capacity(length, Unsafe.SizeOf<T>(), reader.Remaining)
                    : length)
                : NinoActivator<TStack>.Create();
            if (NinoRecycler.DiscardAll<T, TFormatter>(stack, stack.Count))
                stack.Clear();

            if (useBackingArray)
            {
                // Bottom to top is the backing array's order: read in place, then set the count.
                NinoCollectionViews.ReadInto<T, TFormatter>(ref CollectionFields.Array<T>(stack), length, ref reader);
                CollectionFields.Size<T>(stack) = length;
                CollectionFields.Version<T>(stack)++;
                return;
            }

            NinoCollections.AddInWireOrder<TStack, T, TFormatter, Adder>(stack, length, ref reader);
        }

        private struct Adder : INinoAdder<TStack, T>
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Add(TStack target, T item) => target.Push(item);
        }
    }
}
