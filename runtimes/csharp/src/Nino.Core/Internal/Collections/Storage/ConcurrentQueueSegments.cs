#if NET10_0_OR_GREATER
#pragma warning disable CS8500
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
    /// <summary>
    /// The slots of the segments CoreLib's own snapshot of a queue preserved, in order. The walk itself knows only the row
    /// of slots it is in; the snapshot, a local of the caller, says where the next one lies.
    /// </summary>
    internal unsafe struct QueueSlotWalk : INinoNodeWalk
    {
        // Slots are read twice, for their sequence numbers and for their items: a few pages at a time.
        private const int RowSlots = 256;

        /// <summary>Byte offsets: in a segment its slots, the next segment and the end of its queue; in the slots the
        /// first item and its sequence number.</summary>
        internal readonly record struct Layout(int Slots, int Next, int Tail, int Item, int Sequence, int Size);

        internal struct Snapshot
        {
            /// <summary>What CoreLib captures: the first segment and the index of its first item, the last one and the
            /// index after its last item.</summary>
            public object Segment, Tail;
            public int Start, End;
            public Layout Fields;
            /// <summary>The slots in a row <see cref="NextRow"/> found: the first and how many.</summary>
            public int First, Row;
            private int _left;

            /// <summary>The number of items, before the walk.</summary>
            public int Count()
            {
                object segment = Segment;
                int count = _left = Length(segment, Start);
                while (segment != Tail)
                {
                    segment = ObjectFields.At<object>(segment, Fields.Next);
                    count = checked(count + Length(segment, 0));
                }

                return count;
            }

            private readonly int Length(object segment, int first)
            {
                int slots = ObjectFields.At<Array>(segment, Fields.Slots).Length;
                int last = segment == Tail ? End : Volatile.Read(ref ObjectFields.At<int>(segment, Fields.Tail));
                // Freezing a segment moved its end by twice its slots.
                int length = unchecked(last - 2 * slots - first);
                if ((uint)length > (uint)slots)
                    NinoThrow.ModifiedDuringWrite();
                return length;
            }

            /// <summary>Goes to the next slots in a row, every item stored: the array they lie in, or null at the end.</summary>
            [MethodImpl(MethodImplOptions.NoInlining)]
            public object NextRow()
            {
                while (_left == 0)
                {
                    if (Segment == Tail)
                        return null;
                    Segment = ObjectFields.At<object>(Segment, Fields.Next);
                    Start = 0;
                    _left = Length(Segment, 0);
                }

                var slots = ObjectFields.At<Array>(Segment, Fields.Slots);
                int mask = slots.Length - 1, first = Start & mask;
                int count = Math.Min(Math.Min(_left, slots.Length - first), RowSlots);
                (First, Row) = (first, count);
                Start = first + count;
                _left -= count;
                nint size = Fields.Size, at = first * size + Fields.Sequence;
                int stored = first + 1, differs = 0;
                // Two at a time: a round costs a cycle at least.
                for (; count > 1; count -= 2, stored += 2, at += 2 * size)
                    differs |= (ObjectFields.At<int>(slots, at) - stored) | (ObjectFields.At<int>(slots, at + size) - stored - 1);
                if (count != 0)
                    differs |= ObjectFields.At<int>(slots, at) - stored;
                // The items are read after their sequence numbers.
                Volatile.ReadBarrier();
                if ((differs & mask) != 0)
                    Wait(slots, mask);
                return slots;
            }

            // An enqueue may have claimed a slot before the snapshot froze its segment.
            [MethodImpl(MethodImplOptions.NoInlining)]
            private readonly void Wait(Array slots, int mask)
            {
                SpinWait spinner = default;
                for (int index = First; index != Start; index++)
                    while (((Volatile.Read(ref ObjectFields.At<int>(slots, index * (nint)Fields.Size + Fields.Sequence)) -
                             index - 1) & mask) != 0)
                        spinner.SpinOnce();
            }
        }

        private readonly Snapshot* _snapshot;
        private readonly nint _size;
        private object _slots;
        private nint _at, _end;

        public QueueSlotWalk(Snapshot* snapshot)
        {
            _snapshot = snapshot;
            _end = _size = snapshot->Fields.Size;
            _slots = null;
            _at = 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryTake(out object node)
        {
            nint at = _at + _size;
            if (at == _end)
            {
                node = _snapshot->NextRow();
                if (node == null)
                    return false;
                _slots = node;
                at = _snapshot->First * _size + _snapshot->Fields.Item;
                _end = at + _snapshot->Row * _size;
            }

            _at = at;
            node = _slots;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly ref byte Value(object node) => ref ObjectFields.At<byte>(node, _at);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly ref byte Key(object node, nint offset) => ref ObjectFields.At<byte>(node, _at + offset);
    }

    /// <summary>A queue's segments: written from CoreLib's own snapshot of them, and read into.</summary>
    internal static unsafe class ConcurrentQueueSegments<T>
    {
        [StructLayout(LayoutKind.Auto)]
        private struct Slot : INinoEntry<Slot, T>
        {
#pragma warning disable CS0649
            public T Item;
            public int Sequence;
#pragma warning restore CS0649

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            readonly ref T INinoEntry<Slot, T>.Value(ref Slot slot) => ref slot.Item;
        }

        private delegate void Snap(ConcurrentQueue<T> queue, ref object head, ref int start, ref object tail, ref int end);

        private static Snap _snap;
        private static Func<int, object> _create;
        private static QueueSlotWalk.Layout _layout;
        private static int _queueHead, _queueTail;
        internal static readonly bool Usable = ObjectTypes.Passes(Check);

        /// <summary>
        /// A new queue of the elements that follow, read into the slots of its one segment, or null where the layout is
        /// another or the slots would take far more memory than the data. The segment is empty until the last is read.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static ConcurrentQueue<T> TryRead<TFormatter>(int length, ref Reader reader)
            where TFormatter : struct, INinoFormatter<T>
        {
            if (!Usable || _create == null || length > 1 << 30 ||
                !NinoElements.FitsRented(length, Unsafe.SizeOf<Slot>(), reader.Remaining))
                return null;
            var queue = new ConcurrentQueue<T>();
            object segment = ObjectFields.At<object>(queue, _queueHead);
            var slots = ObjectFields.At<Slot[]>(segment, _layout.Slots);
            if (length > slots.Length)
            {
                segment = _create((int)BitOperations.RoundUpToPowerOf2((uint)length));
                slots = ObjectFields.At<Slot[]>(segment, _layout.Slots);
                ObjectFields.At<object>(queue, _queueHead) = ObjectFields.At<object>(queue, _queueTail) = segment;
            }

            var items = new NinoReads<T, TFormatter>(length, ref reader);
            for (int i = 0; i < length;)
            {
                ref Slot slot = ref Unsafe.Add(ref NinoUnsafe.GetArrayDataReference(slots), i);
                items.Next(i, ref slot.Item);
                slot.Sequence = ++i;
            }
            items.Close(ref reader);
            ObjectFields.At<int>(segment, _layout.Tail) = length;
            return queue;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static bool TryWrite<TFormatter>(ConcurrentQueue<T> queue, ref Writer writer)
            where TFormatter : struct, INinoFormatter<T>
        {
            if (!Usable)
                return false;
            Capture(queue, out var snapshot);
            int count = snapshot.Count();
            if (NinoGather.InPlace<T, TFormatter>())
                WriteBlocks<TFormatter, NinoMemoryItem<T>>(ref snapshot, count, ref writer);
            else if (!RuntimeHelpers.IsReferenceOrContainsReferences<T>() && NinoGather.FixedSize<T, TFormatter>() > 0)
                WriteBlocks<TFormatter, TFormatter>(ref snapshot, count, ref writer);
            else
                NinoNodes.Write<T, TFormatter, QueueSlotWalk>(new QueueSlotWalk(&snapshot), count, ref writer);
            return true;
        }

        /// <summary>The count and the items of a fixed size, a row of slots at a time by the kernels of a set's entries;
        /// <typeparamref name="TItem"/> moves one.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WriteBlocks<TFormatter, TItem>(ref QueueSlotWalk.Snapshot snapshot, int count, ref Writer writer)
            where TFormatter : struct, INinoFormatter<T>
            where TItem : struct, INinoFormatter<T>
        {
            int size = NinoKind.Stride<T, TFormatter>(), lead = NinoGather.Lead<T, TFormatter>(count), left = count;
            ref byte elements = ref NinoGather.Reserve(count, size, lead, ref writer);
            ref byte at = ref Unsafe.Add(ref elements, lead);
            while (left != 0)
            {
                var slots = Unsafe.As<Slot[]>(snapshot.NextRow());
                int row = snapshot.Row;
                if (slots == null || row > left)
                    NinoThrow.ModifiedDuringWrite();
                NinoBlockCollections.WriteAll<Slot, NinoEntryFormatter<Slot, T, TItem>>(ref at,
                    ref Unsafe.Add(ref NinoUnsafe.GetArrayDataReference(slots), snapshot.First), row, size);
                at = ref Unsafe.Add(ref at, row * size);
                left -= row;
            }

            NinoGather.Settle<T, TFormatter>(ref elements, lead, count);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Capture(ConcurrentQueue<T> queue, out QueueSlotWalk.Snapshot snapshot)
        {
            snapshot = default;
            _snap(queue, ref snapshot.Segment, ref snapshot.Start, ref snapshot.Tail, ref snapshot.End);
            snapshot.Fields = _layout;
        }

        private const BindingFlags Fields = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

        [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "An unavailable layout uses public enumeration.")]
        [UnconditionalSuppressMessage("Aot", "IL3050", Justification = "The optional probe requires dynamic code.")]
        private static bool Check()
        {
            if (!ObjectTypes.CanProbeCoreClr(10))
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

            // The segments' type is private: a reference to an object field stands for one to a segment.
            var arguments = typeof(Snap).GetMethod("Invoke")!.GetParameters();
            var call = new DynamicMethod("SnapQueue", typeof(void), Array.ConvertAll(arguments, argument => argument.ParameterType),
                typeof(Slot), true);
            var il = call.GetILGenerator();
            for (int i = 0; i < arguments.Length; i++)
                il.Emit(OpCodes.Ldarg, (short)i);
            il.Emit(OpCodes.Call, snap);
            il.Emit(OpCodes.Ret);
            _snap = call.CreateDelegate<Snap>();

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
                _queueHead = ObjectFields.OffsetOfField<object>(queue, headField);
                _queueTail = ObjectFields.OffsetOfField<object>(queue, tailField);
            }

            for (int i = 0; i < 137; i++)
                queue.Enqueue(default);
            for (int i = 0; i < 11; i++)
                queue.TryDequeue(out _);
            Capture(queue, out var snapshot);
            object head = snapshot.Segment;
            int slotsAt = ObjectFields.OffsetOfField<object>(head, slots);
            var sample = ObjectFields.At<Slot[]>(head, slotsAt);
            ref Slot mirror = ref NinoUnsafe.GetArrayDataReference(sample);
            _layout = new QueueSlotWalk.Layout(slotsAt, ObjectFields.OffsetOfField<object>(head, next),
                OffsetOf(head, 0, indices, tail), ObjectFields.OffsetOf(sample, ref mirror.Item),
                ObjectFields.OffsetOf(sample, ref mirror.Sequence), Unsafe.SizeOf<Slot>());
            Capture(queue, out snapshot);
            return OffsetOf(sample, 0, item) == _layout.Item && OffsetOf(sample, 0, sequence) == _layout.Sequence &&
                   OffsetOf(sample, 1, item) == _layout.Item + _layout.Size &&
                   snapshot.Segment != snapshot.Tail && queue.Count == 126 && snapshot.Count() == 126;
        }

        private delegate int Measure(object instance, ref byte field);

        /// <summary>The offset of a field, by the fields that hold it, in an object or in an array's item.</summary>
        [UnconditionalSuppressMessage("Aot", "IL3050", Justification = "Only the optional dynamic layout probe calls this.")]
        private static int OffsetOf(object instance, int index, params FieldInfo[] path)
        {
            var type = instance.GetType();
            var method = new DynamicMethod("QueueOffset", typeof(int), new[] { typeof(object) }, typeof(Slot), true);
            var il = method.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, type);
            if (type.IsArray)
            {
                il.Emit(OpCodes.Ldc_I4, index);
                il.Emit(OpCodes.Ldelema, type.GetElementType()!);
            }
            foreach (var field in path)
                il.Emit(OpCodes.Ldflda, field);
            il.Emit(OpCodes.Call, ((Measure)ObjectFields.OffsetOf).Method);
            il.Emit(OpCodes.Ret);
            return method.CreateDelegate<Func<object, int>>()(instance);
        }
    }
}
#endif
