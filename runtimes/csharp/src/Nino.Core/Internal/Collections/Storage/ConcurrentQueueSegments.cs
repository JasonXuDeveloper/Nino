#if NET10_0_OR_GREATER
using System;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Nino.Core.CompilerServices;

namespace Nino.Core.Internal
{
    /// <summary>Writes the segments preserved by CoreLib's own queue snapshot operation.</summary>
    internal static class ConcurrentQueueSegments<T>
    {
        private readonly record struct Snapshot(object Head, int Start, object Tail, int End);
        private readonly record struct Segment(Array Slots, object Next, int Tail);
        [StructLayout(LayoutKind.Auto)]
        private struct Slot
        {
#pragma warning disable CS0649
            public T Item;
            public int Sequence;
#pragma warning restore CS0649
        }

        private static Func<ConcurrentQueue<T>, Snapshot> _capture;
        private static Func<object, Segment> _segment;
        private static Func<int, object> _create;
        private static Action<object, int> _publishTail;
        private static int _queueHead, _queueTail;
        internal static readonly bool Usable = ObjectTypes.Passes(Check);

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static ConcurrentQueue<T> TryReadNative(int length, ref Reader reader)
        {
            if (!Usable || _create == null || length > 1 << 30)
                return null;
            ref byte source = ref reader.ReadElements(length, Unsafe.SizeOf<T>());
            var queue = new ConcurrentQueue<T>();
            object segment = ObjectFields.At<object>(queue, _queueHead);
            var slots = Unsafe.As<Slot[]>(_segment(segment).Slots);
            if (length > slots.Length)
            {
                segment = _create((int)BitOperations.RoundUpToPowerOf2((uint)length));
                slots = Unsafe.As<Slot[]>(_segment(segment).Slots);
                ObjectFields.At<object>(queue, _queueHead) = ObjectFields.At<object>(queue, _queueTail) = segment;
            }

            var target = new NativeSlots(slots);
            NinoGather.ReadNative<T, NativeSlots>(ref target, length, ref source);
            _publishTail(segment, length);
            return queue;
        }

        private struct NativeSlots : NinoGather.INativeTarget<T>
        {
            private readonly Slot[] _slots;
            private int _at;

            internal NativeSlots(Slot[] slots) => _slots = slots;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Add(T item)
            {
                ref Slot slot = ref Unsafe.Add(ref NinoUnsafe.GetArrayDataReference(_slots), _at);
                slot.Item = item;
                slot.Sequence = ++_at;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static bool TryWrite<TFormatter>(ConcurrentQueue<T> queue, ref Writer writer)
            where TFormatter : struct, INinoFormatter<T>
        {
            int size = NinoGather.FixedSize<T, TFormatter>();
            if (size == 0 || !Usable)
                return false;

            var snapshot = _capture(queue);
            int count = Count(snapshot);
            ref byte destination = ref writer.ReserveCounted(count, size);
            object current = snapshot.Head;
            int start = snapshot.Start;
            while (true)
            {
                var segment = _segment(current);
                int length = Length(segment, start, current == snapshot.Tail ? snapshot.End : segment.Tail);
                var slots = Unsafe.As<Slot[]>(segment.Slots);
                int mask = slots.Length - 1;
                ref Slot first = ref NinoUnsafe.GetArrayDataReference(slots);
                for (int i = 0; i < length; i++)
                {
                    int index = (start + i) & mask;
                    ref Slot slot = ref Unsafe.Add(ref first, index);
                    // An enqueue may have claimed this slot before the snapshot froze its segment.
                    if ((Volatile.Read(ref slot.Sequence) & mask) != ((index + 1) & mask))
                        Wait(ref slot.Sequence, mask, (index + 1) & mask);
                    destination = ref NinoGather.WriteFixedNext<T, TFormatter>(in slot.Item, ref destination, size);
                }
                if (current == snapshot.Tail)
                    return true;
                current = segment.Next;
                start = 0;
            }
        }

        private static int Count(Snapshot snapshot)
        {
            int count = 0;
            object current = snapshot.Head;
            int start = snapshot.Start;
            while (true)
            {
                var segment = _segment(current);
                count = checked(count + Length(segment, start, current == snapshot.Tail ? snapshot.End : segment.Tail));
                if (current == snapshot.Tail)
                    return count;
                current = segment.Next;
                start = 0;
            }
        }

        private static int Length(Segment segment, int start, int frozenTail)
        {
            int length = unchecked(frozenTail - 2 * segment.Slots.Length - start);
            if ((uint)length > (uint)segment.Slots.Length)
                NinoThrow.ModifiedDuringWrite();
            return length;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Wait(ref int sequence, int mask, int expected)
        {
            SpinWait spinner = default;
            while ((Volatile.Read(ref sequence) & mask) != expected)
                spinner.SpinOnce();
        }

        private const BindingFlags Fields = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

        [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "An unavailable layout uses public enumeration.")]
        [UnconditionalSuppressMessage("Aot", "IL3050", Justification = "The optional probe requires dynamic code.")]
        private static bool Check()
        {
            if (!RuntimeFeature.IsDynamicCodeSupported || Environment.Version.Major < 10 ||
                Type.GetType("Mono.RuntimeStructs") != null)
                return false;
            var type = typeof(ConcurrentQueue<T>);
            var snap = type.GetMethod("SnapForObservation", Fields);
            var parameters = snap?.GetParameters();
            if (parameters is not { Length: 4 } || snap.ReturnType != typeof(void) ||
                parameters[1].ParameterType != typeof(int).MakeByRefType() ||
                parameters[3].ParameterType != typeof(int).MakeByRefType())
                return false;
            var segmentType = parameters[0].ParameterType.GetElementType();
            if (segmentType == null || !segmentType.IsClass || parameters[0].ParameterType != segmentType.MakeByRefType() ||
                parameters[2].ParameterType != parameters[0].ParameterType)
                return false;
            var slots = segmentType.GetField("_slots", Fields);
            var next = segmentType.GetField("_nextSegment", Fields);
            var indices = segmentType.GetField("_headAndTail", Fields);
            var tail = indices?.FieldType.GetField("Tail", Fields);
            var slotType = slots?.FieldType.GetElementType();
            var item = slotType?.GetField("Item", Fields);
            var sequence = slotType?.GetField("SequenceNumber", Fields);
            if (next?.FieldType != segmentType || tail?.FieldType != typeof(int) || slots == null ||
                !slots.FieldType.IsSZArray || item?.FieldType != typeof(T) || sequence?.FieldType != typeof(int))
                return false;

            var readSnapshot = new DynamicMethod("CaptureQueue", typeof(Snapshot), new[] { type }, typeof(Slot), true);
            var il = readSnapshot.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            foreach (var parameter in parameters)
                il.Emit(OpCodes.Ldloca, il.DeclareLocal(parameter.ParameterType.GetElementType()!));
            il.Emit(OpCodes.Call, snap);
            for (int i = 0; i < parameters.Length; i++)
                il.Emit(OpCodes.Ldloc, (short)i);
            il.Emit(OpCodes.Newobj, typeof(Snapshot).GetConstructors()[0]);
            il.Emit(OpCodes.Ret);
            _capture = readSnapshot.CreateDelegate<Func<ConcurrentQueue<T>, Snapshot>>();

            var readSegment = new DynamicMethod("ReadQueueSegment", typeof(Segment), new[] { typeof(object) },
                typeof(Slot), true);
            il = readSegment.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, segmentType);
            il.Emit(OpCodes.Ldfld, slots);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, segmentType);
            il.Emit(OpCodes.Ldfld, next);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, segmentType);
            il.Emit(OpCodes.Ldflda, indices!);
            il.Emit(OpCodes.Volatile);
            il.Emit(OpCodes.Ldfld, tail!);
            il.Emit(OpCodes.Newobj, typeof(Segment).GetConstructors()[0]);
            il.Emit(OpCodes.Ret);
            _segment = readSegment.CreateDelegate<Func<object, Segment>>();

            var queue = new ConcurrentQueue<T>();
            var constructor = segmentType.GetConstructor(Fields, binder: null, new[] { typeof(int) }, modifiers: null);
            var headField = type.GetField("_head", Fields);
            var tailField = type.GetField("_tail", Fields);
            if (constructor != null && headField?.FieldType == segmentType && tailField?.FieldType == segmentType)
            {
                var make = new DynamicMethod("CreateQueueSegment", typeof(object), new[] { typeof(int) }, typeof(Slot), true);
                il = make.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Newobj, constructor);
                il.Emit(OpCodes.Ret);
                _create = make.CreateDelegate<Func<int, object>>();
                var publish = new DynamicMethod("SetQueueTail", null, new[] { typeof(object), typeof(int) }, typeof(Slot), true);
                il = publish.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Castclass, segmentType);
                il.Emit(OpCodes.Ldflda, indices!);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Stfld, tail!);
                il.Emit(OpCodes.Ret);
                _publishTail = publish.CreateDelegate<Action<object, int>>();
                _queueHead = ObjectFields.OffsetOfField<object>(queue, headField);
                _queueTail = ObjectFields.OffsetOfField<object>(queue, tailField);
            }

            for (int i = 0; i < 137; i++)
                queue.Enqueue(default);
            for (int i = 0; i < 11; i++)
                queue.TryDequeue(out _);
            var snapshot = _capture(queue);
            var sample = _segment(snapshot.Head).Slots;
            Slot mirror = default;
            ref byte first = ref Unsafe.As<Slot, byte>(ref mirror);
            return snapshot.Head != snapshot.Tail && Count(snapshot) == queue.Count && Count(snapshot) == 126 &&
                   Offset(sample, slotType!, item, 0) == Unsafe.ByteOffset(ref first, ref Unsafe.As<T, byte>(ref mirror.Item)) &&
                   Offset(sample, slotType!, sequence, 0) == Unsafe.ByteOffset(ref first, ref Unsafe.As<int, byte>(ref mirror.Sequence)) &&
                   Offset(sample, slotType!, null, 1) == Unsafe.SizeOf<Slot>();
        }

        [UnconditionalSuppressMessage("Aot", "IL3050", Justification = "Only the optional dynamic layout probe calls this.")]
        private static nint Offset(Array array, Type slot, FieldInfo field, int index)
        {
            var method = new DynamicMethod("QueueSlotOffset", typeof(nint), new[] { typeof(Array) }, typeof(Slot), true);
            var il = method.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, typeof(MemoryMarshal).GetMethod(nameof(MemoryMarshal.GetArrayDataReference),
                new[] { typeof(Array) })!);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, array.GetType());
            il.Emit(OpCodes.Ldc_I4, index);
            il.Emit(OpCodes.Ldelema, slot);
            if (field != null)
                il.Emit(OpCodes.Ldflda, field);
            il.Emit(OpCodes.Call, typeof(ConcurrentQueueSegments<T>).GetMethod(nameof(Distance),
                BindingFlags.NonPublic | BindingFlags.Static)!);
            il.Emit(OpCodes.Ret);
            return method.CreateDelegate<Func<Array, nint>>()(array);
        }

        private static nint Distance(ref byte first, ref byte field) => Unsafe.ByteOffset(ref first, ref field);
    }
}
#endif
