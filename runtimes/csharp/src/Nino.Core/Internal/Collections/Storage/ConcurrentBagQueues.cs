#if NET10_0_OR_GREATER
using System;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using Nino.Core.CompilerServices;

namespace Nino.Core.Internal
{
    /// <summary>Writes CoreLib's frozen work-stealing rings in the reverse of snapshot order.</summary>
    internal static class ConcurrentBagQueues<T>
    {
        private static int _queues, _next, _array, _head, _added, _stolen;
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
                    Copy<TFormatter>(ref output, ref Unsafe.Add(ref source, (nint)start * Unsafe.SizeOf<T>()), first, size, inPlace, raw);
                    if (first != length)
                        Copy<TFormatter>(ref Unsafe.Add(ref output, first * size), ref source, length - first, size, inPlace, raw);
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

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Copy<TFormatter>(ref byte destination, ref byte source, int count, int size, bool inPlace,
            bool raw) where TFormatter : struct, INinoFormatter<T>
        {
            if (inPlace)
                NinoUnsafe.Copy(ref destination, ref source, (uint)(count * size));
            else if (raw)
                NinoLayout<T>.CopyToWire(ref destination, ref source, count);
            else
                NinoBlockCollections.WriteMapped<T, TFormatter>(ref destination, ref Unsafe.As<byte, T>(ref source), count);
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
