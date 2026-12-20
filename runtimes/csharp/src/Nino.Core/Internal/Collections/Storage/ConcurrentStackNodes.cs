#if NET8_0_OR_GREATER
using System;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Reflection.Emit;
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
            public Node Head;
        }

        private sealed class Node
        {
            public T Value;
            public Node Next;
        }
#pragma warning restore CS0649

        private delegate object BuildNative(ref byte source, int count);
        private static BuildNative _build;
        public static readonly bool Usable = ObjectTypes.Passes(Check);

        /// <summary>Fills and publishes a private chain from a checked native-layout wire run.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static ConcurrentStack<T> TryReadNative(int count, ref Reader reader)
        {
            if (!Usable || _build == null)
                return null;

            ref byte source = ref reader.ReadElements(count, Unsafe.SizeOf<T>());
            var stack = new ConcurrentStack<T>();
            Volatile.Write(ref Unsafe.As<StackView>(stack).Head, Unsafe.As<Node>(_build(ref source, count)));
            return stack;
        }

        [UnconditionalSuppressMessage("Aot", "IL3050", Justification = "The verified builder requires dynamic code.")]
        private static BuildNative CompileBuilder(Type node, ConstructorInfo constructor, FieldInfo next)
        {
            var method = new DynamicMethod("NinoBuildStack", typeof(object),
                new[] { typeof(byte).MakeByRefType(), typeof(int) }, typeof(ConcurrentStackNodes<T>), true);
            ILGenerator il = method.GetILGenerator();
            var head = il.DeclareLocal(node);
            var item = il.DeclareLocal(node);
            var test = il.DefineLabel();
            var loop = il.DefineLabel();
            il.Emit(OpCodes.Br_S, test);
            il.MarkLabel(loop);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Unaligned, (byte)1);
            il.Emit(OpCodes.Ldobj, typeof(T));
            il.Emit(OpCodes.Newobj, constructor);
            il.Emit(OpCodes.Stloc, item);
            il.Emit(OpCodes.Ldloc, item);
            il.Emit(OpCodes.Ldloc, head);
            il.Emit(OpCodes.Stfld, next);
            il.Emit(OpCodes.Ldloc, item);
            il.Emit(OpCodes.Stloc, head);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldc_I4, Unsafe.SizeOf<T>());
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Starg_S, (byte)0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Sub);
            il.Emit(OpCodes.Starg_S, (byte)1);
            il.MarkLabel(test);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Brtrue_S, loop);
            il.Emit(OpCodes.Ldloc, head);
            il.Emit(OpCodes.Ret);
            return (BuildNative)method.CreateDelegate(typeof(BuildNative));
        }

        /// <summary>Writes elements from bottom to top, or returns false when this layout is unavailable.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static bool TryWrite<TFormatter>(ConcurrentStack<T> stack, ref Writer writer)
            where TFormatter : struct, INinoFormatter<T>
        {
            if (!Usable)
                return false;

            // Push publishes new nodes, and pop and clear only replace the head.
            var head = Volatile.Read(ref Unsafe.As<StackView>(stack).Head);
            if (!NinoGather.InPlace<T, TFormatter>())
            {
                NinoGather.WriteReversed<T, TFormatter, Items<Partial>>(new Items<Partial>(head), ref writer,
                    fillsBackwards: true);
                return true;
            }

            // A wire-layout run can go backwards straight into the reservation.
            long length = 0;
            for (var node = head; node != null; node = node.Next)
                length++;
            if (length > int.MaxValue)
                NinoThrow.TooLarge();
            int count = (int)length;
            ref byte payload = ref writer.ReserveCounted(count, Unsafe.SizeOf<T>());
            // The reservation and the fill cover the same immutable chain, so there is no chunk to finish.
            new Items<Counted>(head).Fill(ref Unsafe.As<byte, T>(ref payload), count);
            return true;
        }

        private struct Counted { }
        private struct Partial { }

        private struct Items<TLength> : INinoGatherSource<T> where TLength : struct
        {
            private Node _node;

            internal Items(Node head) => _node = head;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public int Fill(Span<T> chunk) =>
                Fill(ref System.Runtime.InteropServices.MemoryMarshal.GetReference(chunk), chunk.Length);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal int Fill(ref T first, int count)
            {
                var node = _node;
                int remaining = count;
                ref T at = ref Unsafe.Add(ref first, remaining);
                // The counted source walks the same immutable chain it just sized.
                while (node != null && (typeof(TLength) == typeof(Counted) || remaining != 0))
                {
                    // In a partial chunk the index stays live across the GC barrier, while the slot dies at the store.
                    if (typeof(TLength) == typeof(Counted))
                        at = ref Unsafe.Subtract(ref at, 1);
                    else
                        at = ref Unsafe.Add(ref first, --remaining);
                    at = node.Value;
                    node = node.Next;
                }

                _node = node;
                return typeof(TLength) == typeof(Counted) ? count : count - remaining;
            }

            public void Finish()
            {
                if (_node != null)
                    NinoThrow.ModifiedDuringWrite();
            }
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
            if (!RuntimeFeature.IsDynamicCodeSupported || Environment.Version.Major < 8 ||
                Type.GetType("Mono.RuntimeStructs") != null)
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

            var mirror = new Node();
            int next = ObjectFields.OffsetOf(mirror, ref mirror.Next);
            int item = ObjectFields.OffsetOf(mirror, ref mirror.Value);
            if (head != null || ObjectFields.OffsetOfField<T>(chain[0], nodeFields[0]) != item)
                return false;

            // Pop, range pop and clear must leave the captured nodes intact.
            if (!probe.TryPop(out _) || probe.TryPopRange(values, 0, 1) != 1)
                return false;
            probe.Clear();
            for (int i = 0; i < chain.Length; i++)
                if (!ObjectFields.Holds(chain[i], next, i + 1 < chain.Length ? chain[i + 1] : null))
                    return false;

            if (!RuntimeHelpers.IsReferenceOrContainsReferences<T>() &&
                nodeType.GetConstructor(fields, binder: null, new[] { typeof(T) }, modifiers: null) is { } constructor)
            {
                var build = CompileBuilder(nodeType, constructor, nodeFields[1]);
                Unsafe.As<StackView>(probe).Head =
                    Unsafe.As<Node>(build(ref Unsafe.As<T, byte>(ref values[0]), 2));
                if (probe.Count == 2 && probe.TryPop(out _) && probe.TryPop(out _) && probe.IsEmpty)
                    _build = build;
            }

            return true;
        }
    }
}
#endif
