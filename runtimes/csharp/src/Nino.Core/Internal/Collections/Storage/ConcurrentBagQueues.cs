#if NET10_0_OR_GREATER
using System;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Reflection.Emit;
using System.Numerics;
using System.Runtime.CompilerServices;
using Nino.Core.CompilerServices;

namespace Nino.Core.Internal
{
    /// <summary>Writes CoreLib's frozen work-stealing rings in the reverse of snapshot order.</summary>
    internal static class ConcurrentBagQueues<T>
    {
        private static int _queues, _next, _array, _head, _added, _stolen;
        private static Func<ConcurrentBag<T>, bool, object> _local;
        private static int _tail, _mask;
        internal static readonly bool Usable = ObjectTypes.Passes(Check);

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "FreezeBag")]
        private static extern void Freeze(ConcurrentBag<T> bag, ref bool taken);

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "UnfreezeBag")]
        private static extern void Unfreeze(ConcurrentBag<T> bag, bool taken);

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_DangerousCount")]
        private static extern int Count(ConcurrentBag<T> bag);

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static bool TryWrite<TFormatter>(ConcurrentBag<T> bag, ref Writer writer)
            where TFormatter : struct, INinoFormatter<T>
        {
            // The frozen walk uses the raw layout or the validated block map. No formatter callback runs here.
            bool inPlace = NinoGather.InPlace<T, TFormatter>();
            bool raw = RawFormatter.Is<T, TFormatter>();
            if ((!inPlace && !raw && !NinoBlockPlan<T, TFormatter>.Mapped) || !Usable)
                return false;

            bool taken = false;
            try
            {
                Freeze(bag, ref taken);
                int size = NinoGather.FixedSize<T, TFormatter>();
                int remaining = Count(bag);
                // Growing the buffer can invoke a user-supplied ArrayPool while the bag is frozen.
                writer.FreeSpace(out int available);
                if ((long)remaining * size + NinoWire.LengthSize > available)
                    return false;
                ref byte destination = ref writer.ReserveCounted(remaining, size);
                for (object queue = ObjectFields.At<object>(bag, _queues); queue != null;
                     queue = ObjectFields.At<object>(queue, _next))
                {
                    int length = QueueCount(queue);
                    var items = ObjectFields.At<T[]>(queue, _array);
                    if ((uint)length > (uint)remaining || length > items.Length)
                        NinoThrow.ModifiedDuringWrite();
                    remaining -= length;
                    if (length == 0)
                        continue;

                    int start = ObjectFields.At<int>(queue, _head) & (items.Length - 1);
                    int first = Math.Min(length, items.Length - start);
                    ref byte output = ref Unsafe.Add(ref destination, (nint)remaining * size);
                    ref byte source = ref Unsafe.As<T, byte>(ref NinoUnsafe.GetArrayDataReference(items));
                    NinoGather.WriteFixedSegment<T, TFormatter>(ref output,
                        ref Unsafe.Add(ref source, (nint)start * Unsafe.SizeOf<T>()), first, size, inPlace, raw);
                    if (first != length)
                        NinoGather.WriteFixedSegment<T, TFormatter>(ref Unsafe.Add(ref output, first * size),
                            ref source, length - first, size, inPlace, raw);
                }
                if (remaining != 0)
                    NinoThrow.ModifiedDuringWrite();
                return true;
            }
            finally
            {
                Unfreeze(bag, taken);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static ConcurrentBag<T> TryReadNative(int length, ref Reader reader)
        {
            if (!Usable || _local == null || length >= 1 << 30)
                return null;
            ref byte source = ref reader.ReadElements(length, Unsafe.SizeOf<T>());
            var bag = new ConcurrentBag<T>();
            if (length == 0)
                return bag;

            object queue = _local(bag, true);
            var items = ObjectFields.At<T[]>(queue, _array);
            if (items.Length <= length)
            {
                items = GC.AllocateUninitializedArray<T>((int)BitOperations.RoundUpToPowerOf2((uint)length + 1));
                ObjectFields.At<T[]>(queue, _array) = items;
                ObjectFields.At<int>(queue, _mask) = items.Length - 1;
            }

            NinoUnsafe.Copy(ref Unsafe.As<T, byte>(ref NinoUnsafe.GetArrayDataReference(items)), ref source,
                (uint)length * (uint)Unsafe.SizeOf<T>());
            ObjectFields.At<int>(queue, _tail) = length;
            ObjectFields.At<int>(queue, _added) = length;
            return bag;
        }

        private static int QueueCount(object queue) =>
            ObjectFields.At<int>(queue, _added) - ObjectFields.At<int>(queue, _stolen);

        [UnconditionalSuppressMessage("Trimming", "IL2075",
            Justification = "Optional private metadata. An unavailable layout uses the public snapshot.")]
        [UnconditionalSuppressMessage("Aot", "IL3050",
            Justification = "The optional layout probe is gated by RuntimeFeature.IsDynamicCodeSupported.")]
        private static bool Check()
        {
            if (!RuntimeFeature.IsDynamicCodeSupported || Environment.Version.Major < 10 ||
                Type.GetType("Mono.RuntimeStructs") != null)
                return false;

            const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            var bag = new ConcurrentBag<T>();
            for (int i = 0; i < 37; i++)
                bag.Add(default);
            var root = typeof(ConcurrentBag<T>).GetField("_workStealingQueues", fields);
            if (root == null || root.GetValue(bag) is not { } queue)
                return false;
            var type = root.FieldType;
            var next = type.GetField("_nextQueue", fields);
            var array = type.GetField("_array", fields);
            if (next?.FieldType != type || array?.FieldType != typeof(T[]))
                return false;
            _queues = ObjectFields.OffsetOfField<object>(bag, root);
            _next = ObjectFields.OffsetOfField<object>(queue, next);
            _array = ObjectFields.OffsetOfField<T[]>(queue, array);
            _head = ObjectFields.OffsetOfField<int>(queue, type.GetField("_headIndex", fields));
            _added = ObjectFields.OffsetOfField<int>(queue, type.GetField("_addTakeCount", fields));
            _stolen = ObjectFields.OffsetOfField<int>(queue, type.GetField("_stealCount", fields));
            var local = typeof(ConcurrentBag<T>).GetMethod("GetCurrentThreadWorkStealingQueue",
                fields, binder: null, new[] { typeof(bool) }, modifiers: null);
            var tail = type.GetField("_tailIndex", fields);
            var mask = type.GetField("_mask", fields);
            if (local?.ReturnType == type && tail?.FieldType == typeof(int) && mask?.FieldType == typeof(int) &&
                !RuntimeHelpers.IsReferenceOrContainsReferences<T>())
            {
                _tail = ObjectFields.OffsetOfField<int>(queue, tail);
                _mask = ObjectFields.OffsetOfField<int>(queue, mask);
                var method = new DynamicMethod("GetBagLocalQueue", typeof(object),
                    new[] { typeof(ConcurrentBag<T>), typeof(bool) }, typeof(ConcurrentBagQueues<T>), true);
                var il = method.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Call, local);
                il.Emit(OpCodes.Ret);
                var get = method.CreateDelegate<Func<ConcurrentBag<T>, bool, object>>();
                var empty = new ConcurrentBag<T>();
                var own = get(empty, true);
                if (own != null && ReferenceEquals(own, ObjectFields.At<object>(empty, _queues)) &&
                    ObjectFields.At<int>(own, _head) == 0 && ObjectFields.At<int>(own, _tail) == 0 &&
                    ObjectFields.At<int>(own, _added) == 0 && ObjectFields.At<int>(own, _stolen) == 0 &&
                    ObjectFields.At<int>(own, _mask) == ObjectFields.At<T[]>(own, _array).Length - 1)
                    _local = get;
            }

            bool taken = false;
            try
            {
                Freeze(bag, ref taken);
                var items = ObjectFields.At<T[]>(queue, _array);
                return taken && QueueCount(queue) == 37 && Count(bag) == 37 &&
                       ObjectFields.At<object>(queue, _next) == null &&
                       items.Length >= 37 && (items.Length & (items.Length - 1)) == 0;
            }
            finally
            {
                Unfreeze(bag, taken);
            }
        }
    }
}
#endif
