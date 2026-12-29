using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using Nino.Core.CompilerServices;
using Nino.Core.Internal;

namespace Nino.Immutable
{
    /// <summary>
    /// <c>ImmutableStack&lt;T&gt;</c> and <c>ImmutableQueue&lt;T&gt;</c> written from their nodes and read into them, through
    /// the fields of <see cref="NinoChainNode{T}"/> and <see cref="QueueView{T}"/>: their enumerators call the stack's
    /// <c>Pop</c> and <c>Peek</c> for every element, neither inlined, each checking the stack is not empty, and their
    /// <c>Create</c> takes an array of the elements. A stack is a node, its element and the rest; a chain ends at the one
    /// empty stack.
    /// </summary>
    internal static class StackNodes
    {
        /// <summary>
        /// Whether the layouts are the ones of this runtime's System.Collections.Immutable: checked against collections
        /// with known contents.
        /// </summary>
        public static readonly bool Usable = ObjectTypes.Usable && ObjectTypes.Passes(Check);

        private static bool Check()
        {
            // Int fields first (a reference may sit where another layout has an int, never read as one).
            var ints = Unsafe.As<NinoChainNode<int>>(ImmutableStack<int>.Empty.Push(7).Push(9));
            if (ints.Value != 9 || ints.Next.Value != 7 || (object)ints.Next.Next != ImmutableStack<int>.Empty)
                return false;

            // A queue grown at its back (its backwards stack not reversed yet), then enumerated (which reverses it
            // once), then dequeued past its front: each walked in its enumerator's order where it can be.
            var queue = ImmutableQueue<string>.Empty;
            for (int i = 0; i < 6; i++)
                queue = queue.Enqueue("q" + i.ToString(CultureInfo.InvariantCulture));
            var view = Unsafe.As<QueueView<string>>(queue);
            if (view._backwardsReversed != null ||
                !ReferenceEquals(Unsafe.As<NinoChainNode<string>>(view._forwards).Value, queue.Peek()) ||
                QueueView<string>.Chains(queue, out _, out _))
                return false;
            foreach (var _ in queue)
            {
            }

            if (!Walks(queue) || !Walks(queue.Dequeue().Dequeue()) || !Walks(ImmutableQueue<string>.Empty))
                return false;

            var stack = ImmutableStack<string>.Empty;
            for (int i = 0; i < 6; i++)
                stack = stack.Push("s" + i.ToString(CultureInfo.InvariantCulture));
            var end = ImmutableStack<string>.Empty;
            return NinoGathered.GivesChain(stack, end, end, stack, 6) && Builds(9, 7) && Builds("s9", "s7");
        }

        // A stack and a queue made of mirror nodes are the runtime's own, and give the two items.
        private static bool Builds<T>(T top, T under)
        {
            object end = ImmutableStack<T>.Empty;
            var last = new NinoChainNode<T> { Value = under, Next = Unsafe.As<NinoChainNode<T>>(end) };
            var first = new NinoChainNode<T> { Value = top, Next = last };
            ObjectTypes.Retype(last, ObjectTypes.TypeOf(end));
            ObjectTypes.Retype(first, ObjectTypes.TypeOf(end));
            return Gives<T>(first, QueueView<T>.Of(first), new[] { top, under });
        }

        // Out of line: inlined, the JIT takes the types it allocated for the ones they have now.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool Gives<T>(object stack, object queue, T[] items) =>
            stack is ImmutableStack<T> made && queue is ImmutableQueue<T> chained &&
            ObjectTypes.MatchesOrder(made, items) && ObjectTypes.MatchesOrder(chained, items);

        // A queue walked through the mirror is its enumerator's order (a queue whose back is not reversed yet is left
        // to the enumerator, and passes).
        private static bool Walks(ImmutableQueue<string> queue)
        {
            int count = 0;
            foreach (var _ in queue)
                count++;
            return !QueueView<string>.Chains(queue, out object front, out object back) ||
                   NinoGathered.GivesChain(front, back, ImmutableStack<string>.Empty, queue, count);
        }
    }

    /// <summary><c>ImmutableQueue&lt;T&gt;</c>: two stacks, and the back one reversed once it has been.</summary>
    [SuppressMessage("ReSharper", "InconsistentNaming")]
    internal sealed class QueueView<T>
    {
#pragma warning disable CS0649 // the last is laid out only
        public object _backwards, _forwards, _backwardsReversed;
#pragma warning restore CS0649

        /// <summary>
        /// The chains that hold <paramref name="queue"/> front to back: its front stack, then its back one reversed, which
        /// the queue keeps once its enumerator or a dequeue has made it; false until then, or where the layout is
        /// another.
        /// </summary>
        public static bool TryChains(ImmutableQueue<T> queue, out object front, out object back)
        {
            front = back = null;
            return StackNodes.Usable && Chains(queue, out front, out back);
        }

        /// <summary><see cref="TryChains"/> without the layout check, for the check itself.</summary>
        internal static bool Chains(ImmutableQueue<T> queue, out object front, out object back)
        {
            var view = Unsafe.As<QueueView<T>>(queue);
            front = view._forwards;
            back = view._backwards == ImmutableStack<T>.Empty ? view._backwards : view._backwardsReversed;
            return back != null;
        }

        /// <summary>A queue of the nodes from <paramref name="front"/> on, null for null.</summary>
        public static ImmutableQueue<T> Of(object front)
        {
            object empty = ImmutableStack<T>.Empty;
            if (front == null || front == empty)
                return front == null ? null : ImmutableQueue<T>.Empty;
            var view = new QueueView<T> { _backwards = empty, _forwards = front };
            ObjectTypes.Retype(view, ObjectTypes.TypeOf(ImmutableQueue<T>.Empty));
            return Unsafe.As<ImmutableQueue<T>>(view);
        }
    }
}
