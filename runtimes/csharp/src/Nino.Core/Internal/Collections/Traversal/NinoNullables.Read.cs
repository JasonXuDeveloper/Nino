using System;
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
#if NET8_0_OR_GREATER
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
#endif
using Nino.Core.CompilerServices;
using Nino.Core.Internal;

namespace Nino.Core
{
    internal static partial class NinoNullables<T> where T : unmanaged
    {
        // Only the array and list adapters know whether they are filling unpublished storage.
        internal enum Storage : byte { Unknown, Fresh, Reused }

        /// <summary>Reads the elements after the count check has bounded the full fixed-stride payload.</summary>
        public static void ReadPrechecked(Span<T?> destination, ref Reader reader, Storage storage = Storage.Unknown) =>
            ReadPrechecked(ref MemoryMarshal.GetReference(destination), destination.Length, ref reader, storage);

        /// <summary>
        /// <see cref="ReadPrechecked(Span{T?}, ref Reader)"/> of <paramref name="count"/> elements from
        /// <paramref name="item"/>.
        /// </summary>
        internal static void ReadPrechecked(ref T? item, int count, ref Reader reader, Storage storage)
        {
            int bytes = count * Stride;
            ref byte src = ref reader.UnsafeAdvance(bytes);
            if (count == 0)
                return;
            if (NinoLimits.Untrusted)
            {
                ReadUntrusted(ref item, ref src, count, bytes, fresh: storage == Storage.Fresh);
                return;
            }
            if (typeof(T) == typeof(bool) && count == 1)
            {
                ReadSingleBool(ref src, ref Unsafe.As<T?, bool?>(ref item));
                return;
            }

            if (Raw)
            {
                ref byte destination = ref Unsafe.As<T?, byte>(ref item);
                if (!TryReadRawSlots(ref destination, ref src, count, bytes, storage))
                    RejectRawSlots(ref destination, ref src, count, bytes);
                return;
            }

            NinoChecks.Flags(ref src, count, Stride);

            if (typeof(T) == typeof(bool))
            {
                                ref bool? booleans = ref Unsafe.As<T?, bool?>(ref item);
#if NET8_0_OR_GREATER
                if (count < Vector128<ushort>.Count)
                {
                    if (count >= Vector64<ushort>.Count && TryReadShortBoolSlots(ref src, ref booleans, count, bytes))
                        return;
                    ReadBoolValues(ref src, ref booleans, count);
                    return;
                }

                if (NativeBoolSlots)
                {
                    ref byte target = ref Unsafe.As<bool?, byte>(ref booleans);
                    nint distance = Unsafe.ByteOffset(ref src, ref target);
                    if (distance <= -bytes || distance >= bytes)
                    {
                        ref ushort source = ref Unsafe.As<byte, ushort>(ref src);
                        ref ushort destinationSlots = ref Unsafe.As<byte, ushort>(ref target);
                        if (NinoSimd.Prefer512 && count >= Vector512<ushort>.Count)
                            ReadBoolSlots<Vector512<ushort>, BoolSlots512>(ref source, ref destinationSlots, count);
                        else if (Vector256.IsHardwareAccelerated && count >= Vector256<ushort>.Count)
                            ReadBoolSlots<Vector256<ushort>, BoolSlots256>(ref source, ref destinationSlots, count);
                        else if (Vector128.IsHardwareAccelerated)
                            ReadBoolSlots<Vector128<ushort>, BoolSlots128>(ref source, ref destinationSlots, count);
                        else
                            ReadBoolSlots<ulong, BoolSlotsWord>(ref source, ref destinationSlots, count);
                        return;
                    }
                }
#else
                if (count >= NinoKernelHook.MinBoolSlots &&
                    TryReadNativeBoolSlots(ref src, ref booleans, count, bytes))
                    return;
#endif
                // Keep the original conversion loop for long reads outside the vector path.
                if (count <= 1024)
                {
                    ReadBoolValues(ref src, ref booleans, count);
                    return;
                }
            }

            for (int i = 0; i < count; i++)
            {
                ref byte slot = ref Unsafe.Add(ref src, i * Stride);
                Unsafe.Add(ref item, i) = slot != NinoWire.Null
                    ? NinoLayout<T>.Read(ref Unsafe.Add(ref slot, Offset))
                    : default(T?);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void CheckUntrustedSlots(ref byte slots, int count) =>
            NinoChecks.Slots(ref slots, count, Stride, Offset);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryReadRawSlots(ref byte destination, ref byte src, int count, int bytes, Storage storage)
        {
#if NET8_0_OR_GREATER
            if (Vector128.IsHardwareAccelerated && (uint)(bytes - 16) <= 48 &&
                NinoChecks.TryFlagMask(Stride, out var shortMask) &&
                (bytes <= 32 || Vector256.IsHardwareAccelerated))
                return bytes > 32
                    ? NinoChecks.CopyFlagWindow<Vector256<byte>, NinoVectors256>(ref destination, ref src, bytes, shortMask)
                    : NinoChecks.CopyFlagWindow<Vector128<byte>, NinoVectors128>(ref destination, ref src, bytes, shortMask);

            if (storage == Storage.Fresh && count <= 4 && VectorPayload)
                return NinoChecks.CopyVectorSlots(ref src, ref destination, count, Offset, strict: false);

            // Reused storage can take the lined copy. For fresh x64 storage the bulk copy
            // can write full cache lines without reading them first.
            if (Vector128.IsHardwareAccelerated && (AdvSimd.Arm64.IsSupported || storage == Storage.Reused) &&
                count >= 128 &&
                NinoChecks.TryFlagMask(Stride, out var mask))
                return storage == Storage.Reused && !AdvSimd.Arm64.IsSupported
                    ? NinoChecks.CopyFlagsLinedBest(ref destination, ref src, bytes, mask)
                    : NinoChecks.CopyFlagsBest(ref destination, ref src, bytes, mask);

            // Aliased calls and failed checks fall through to the shared flag check and diagnostic.
            if (Stride == 24 && storage == Storage.Reused && count >= 128 && BitConverter.IsLittleEndian &&
                Vector128.IsHardwareAccelerated &&
                NinoChecks.CopyFlagsLined24Best(ref destination, ref src, bytes))
                return true;
#else
            if (count >= NinoKernelHook.MinNullableSlots && NativeSlots &&
                TryReadNativeSlots(ref src, ref destination, count, bytes, strict: false))
                return true;
#endif
            if (!NinoChecks.ValidFlags(ref src, count, Stride))
                return false;

            NinoUnsafe.CopyToNew(ref destination, ref src, (uint)bytes);
            return true;
        }

        // A reused array cannot retain invalid slots, and an uninitialized array cannot expose old bytes.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void RejectRawSlots(ref byte destination, ref byte src, int count, int bytes)
        {
            Unsafe.InitBlockUnaligned(ref destination, 0, (uint)bytes);
            NinoChecks.Flags(ref src, count, Stride);
            NinoThrow.InvalidPresence(2);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ReadUntrusted(ref T? item, ref byte src, int count, int bytes, bool fresh)
        {
            if (typeof(T) != typeof(bool) && NinoLayout<T>.IsCanonical &&
                NullableLayout<T>.HasValueOffset == 0 && NullableLayout<T>.ValueOffset == Offset &&
                Unsafe.SizeOf<T?>() == Stride)
            {
                ref byte destination = ref Unsafe.As<T?, byte>(ref item);
#if NET8_0_OR_GREATER
                if (fresh && count <= 4 && VectorPayload && NinoLayout<T>.Checks == null)
                {
                    if (NinoChecks.CopyVectorSlots(ref src, ref destination, count, Offset, strict: true))
                        return;
                    Unsafe.InitBlockUnaligned(ref destination, 0, (uint)bytes);
                    NinoChecks.InvalidSlot(ref src, count, Stride);
                }

                if (Raw && Stride == 16 && Offset is 1 or 2 or 4 or 8 && BitConverter.IsLittleEndian &&
                    (AdvSimd.Arm64.IsSupported || Sse2.IsSupported))
                {
                    nint distance = Unsafe.ByteOffset(ref src, ref destination);
                    if (distance <= -bytes || distance >= bytes)
                    {
                        if (NinoChecks.CopySlots16(ref src, ref destination, count, Offset))
                            return;
                        Unsafe.InitBlockUnaligned(ref destination, 0, (uint)bytes);
                        NinoChecks.InvalidSlot(ref src, count, Stride);
                    }
                }
#else
                if (count >= NinoKernelHook.MinNullableSlots && NativeSlots && Raw &&
                    TryReadNativeSlots(ref src, ref destination, count, bytes, strict: true))
                    return;
#endif
                if (!NinoChecks.ValidSlots(ref src, count, Stride, Offset, Stride - Offset))
                {
                    Unsafe.InitBlockUnaligned(ref destination, 0, (uint)bytes);
                    NinoChecks.InvalidSlot(ref src, count, Stride);
                }
                if (NinoLayout<T>.Checks is { } checks)
                    NinoLayout.Check(checks, ref Unsafe.Add(ref src, Offset), count, Stride, typeof(T));
                NinoUnsafe.CopyToNew(ref destination, ref src, (uint)bytes);
                return;
            }

            NinoChecks.Slots(ref src, count, Stride, Offset);
            for (int i = 0; i < count; i++)
            {
                ref byte slot = ref Unsafe.Add(ref src, i * Stride);
                Unsafe.Add(ref item, i) = slot != NinoWire.Null
                    ? NinoLayout<T>.Read(ref Unsafe.Add(ref slot, Offset))
                    : default(T?);
            }
        }

#if NET8_0_OR_GREATER
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryReadShortBoolSlots(ref byte source, ref bool? destination, int count, int bytes)
        {
            if (!NativeBoolSlots)
                return false;

            ref byte target = ref Unsafe.As<bool?, byte>(ref destination);
            nint distance = Unsafe.ByteOffset(ref source, ref target);
            if (distance > -bytes && distance < bytes)
                return false;

            ref ushort from = ref Unsafe.As<byte, ushort>(ref source);
            ref ushort to = ref Unsafe.As<byte, ushort>(ref target);
            if (NinoSimd.HasArm64)
                ReadShortBoolSlots<Vector64<ushort>, BoolSlots64>(ref from, ref to, count);
            else
                ReadShortBoolSlots<ulong, BoolSlotsWord>(ref from, ref to, count);
            return true;
        }

        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
        private static void ReadShortBoolSlots<TVector, TSlots>(ref ushort source, ref ushort target, int count)
            where TVector : struct
            where TSlots : struct, IBoolSlots<TVector>
        {
            // Four slots, then the last four (overlapping): 4 to 7 slots.
            ReadBoolGroup<TVector, TSlots>(ref source, ref target, 0);
            if (count > 4)
                ReadBoolGroup<TVector, TSlots>(ref source, ref target, (uint)(count - 4));
        }

        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
        internal static void ReadBoolSlots<TVector, TSlots>(ref ushort source, ref ushort target, int count)
            where TVector : struct
            where TSlots : struct, IBoolSlots<TVector>
        {
            nuint lanes = (uint)(Unsafe.SizeOf<TVector>() / sizeof(ushort));
            nuint last = (uint)count - lanes;
            for (nuint i = 0; i < last; i += lanes)
                ReadBoolGroup<TVector, TSlots>(ref source, ref target, i);
            ReadBoolGroup<TVector, TSlots>(ref source, ref target, last);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ReadBoolGroup<TVector, TSlots>(ref ushort source, ref ushort target, nuint offset)
            where TVector : struct
            where TSlots : struct, IBoolSlots<TVector>
        {
            var pairs = TSlots.Normalize(Unsafe.ReadUnaligned<TVector>(
                ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref source, offset))));
            if (TSlots.HasInvalidValues(pairs))
            {
                // Use the scalar order for the first invalid value and any preceding stores.
                ReadBoolValues(ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref source, offset)),
                    ref Unsafe.As<ushort, bool?>(ref Unsafe.Add(ref target, offset)), Unsafe.SizeOf<TVector>() / sizeof(ushort));
                return;
            }

            Unsafe.WriteUnaligned(ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref target, offset)), pairs);
        }
#endif

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ReadSingleBool(ref byte source, ref bool? destination)
        {
            byte flag = source;
            if (flag > 1)
                NinoThrow.InvalidPresence(flag);

            destination = flag != NinoWire.Null
                ? NinoUnsafe.CheckedBool(Unsafe.Add(ref source, Offset))
                : default(bool?);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ReadBoolValues(ref byte source, ref bool? item, int count)
        {
            for (int i = 0; i < count; i++)
            {
                ref byte slot = ref Unsafe.Add(ref source, i * Stride);
                Unsafe.Add(ref item, i) = slot != NinoWire.Null
                    ? NinoUnsafe.CheckedBool(Unsafe.Add(ref slot, Offset))
                    : default(bool?);
            }
        }
    }
}
