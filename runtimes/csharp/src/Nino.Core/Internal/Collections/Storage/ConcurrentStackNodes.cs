#if NET8_0_OR_GREATER
using System;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using Nino.Core.CompilerServices;

namespace Nino.Core.Internal
{
    /// <summary>Snapshots and private construction of an exact CoreLib concurrent stack's chain.</summary>
    internal static class ConcurrentStackNodes<T>
    {
#pragma warning disable CS0649 // Mirrors, never instantiated with assigned fields.
        private sealed class StackView
        {
            public NinoChainNode<T> Head;
        }
#pragma warning restore CS0649

        // The nodes' type.
        private static IntPtr _node;
        public static readonly bool Usable = ObjectTypes.Passes(Check);

        /// <summary>A new stack of the elements that follow, or null where its nodes are others.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static ConcurrentStack<T> TryRead<TFormatter>(int count, ref Reader reader)
            where TFormatter : struct, INinoFormatter<T>
        {
            if (!Usable)
                return null;

            object head = NinoNodes.ReadChain<T, TFormatter>(count, end: null, _node, reversed: true, ref reader);
            var stack = new ConcurrentStack<T>();
            Volatile.Write(ref Unsafe.As<StackView>(stack).Head, Unsafe.As<NinoChainNode<T>>(head));
            return stack;
        }

        /// <summary>Writes elements from bottom to top, or returns false when this layout is unavailable.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryWrite<TFormatter>(ConcurrentStack<T> stack, ref Writer writer)
            where TFormatter : struct, INinoFormatter<T>
        {
            if (!Usable)
                return false;

            // Push publishes new nodes, and pop and clear only replace the head.
            NinoNodes.WriteChainReversed<T, TFormatter>(Volatile.Read(ref Unsafe.As<StackView>(stack).Head), end: null,
                ref writer);
            return true;
        }

        [UnconditionalSuppressMessage("Trimming", "IL2075",
            Justification = "Private metadata is optional. Missing or changed fields leave the public snapshot path enabled.")]
        private static bool Check()
        {
            // The version gate is not redundant with the field checks below: they prove the layout, not that popping
            // and clearing only replace the head and leave a published chain intact, which was read in the .NET 8
            // sources; ConcurrentStack.cs is the same file, byte for byte, in release/8.0 to release/11.0. Later
            // versions are trusted to keep that (the owner's call): CI runs the tests that prove it
            // (ConcurrentStackKeepsTheCapturedChainAcrossPopsAndCompaction) on each new runtime it adds.
            if (!ObjectTypes.CanProbeCoreClr(8))
                return false;

            const BindingFlags fields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic |
                                        BindingFlags.DeclaredOnly;
            var stackFields = typeof(ConcurrentStack<T>).GetFields(fields);
            if (stackFields.Length != 1 || stackFields[0].Name != "_head" ||
                Array.IndexOf(stackFields[0].GetRequiredCustomModifiers(), typeof(IsVolatile)) < 0)
                return false;
            var nodeType = stackFields[0].FieldType;
            if (!nodeType.IsSealed || !nodeType.IsAutoLayout || nodeType.BaseType != typeof(object))
                return false;
            var nodeFields = nodeType.GetFields(fields);
            if (nodeFields.Length != 2 || nodeFields[0].Name != "_value" || nodeFields[0].FieldType != typeof(T) ||
                !nodeFields[0].IsInitOnly || nodeFields[1].Name != "_next" || nodeFields[1].FieldType != nodeType)
                return false;

            var probe = new ConcurrentStack<T>();
            var values = new T[3];
            probe.Push(values[0]);
            probe.PushRange(values, 1, 2);
            object head = stackFields[0].GetValue(probe);
            var view = new StackView();
            if (!ObjectFields.Holds(probe, ObjectFields.OffsetOf(view, ref view.Head), head))
                return false;

            var chain = new object[values.Length];
            for (int i = 0; i < chain.Length; i++)
            {
                if (head == null || head.GetType() != nodeType)
                    return false;
                chain[i] = head;
                head = nodeFields[1].GetValue(head);
            }

            var node = new NinoChainNode<T>();
            int next = ObjectFields.OffsetOf(node, ref node.Next);
            if (head != null ||
                ObjectFields.OffsetOfField<T>(chain[0], nodeFields[0]) != ObjectFields.OffsetOf(node, ref node.Value))
                return false;

            // Pop, range pop and clear must leave the captured nodes intact.
            if (!probe.TryPop(out _) || probe.TryPopRange(values, 0, 1) != 1)
                return false;
            probe.Clear();
            for (int i = 0; i < chain.Length; i++)
                if (!ObjectFields.Holds(chain[i], next, i + 1 < chain.Length ? chain[i + 1] : null))
                    return false;

            // A node made here is one of the stack's own.
            _node = ObjectTypes.TypeOf(chain[0]);
            node.Next = new NinoChainNode<T>();
            ObjectTypes.Retype(node.Next, _node);
            ObjectTypes.Retype(node, _node);
            Unsafe.As<StackView>(probe).Head = node;
            return ObjectTypes.Usable && stackFields[0].GetValue(probe).GetType() == nodeType && probe.Count == 2 &&
                   probe.TryPop(out _) && probe.TryPop(out _) && probe.IsEmpty;
        }
    }
}
#endif
