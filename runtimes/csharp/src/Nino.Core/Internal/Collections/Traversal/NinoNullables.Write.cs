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
        /// <summary>Writes the count and the elements.</summary>
        public static void Write(ReadOnlySpan<T?> values, ref Writer writer)
        {
            ref byte dst = ref writer.ReserveCounted(values.Length, Stride);
            if (values.IsEmpty)
                return;
            WriteSlots(ref dst, values);
        }

        /// <summary>
        /// Writes the elements (at least one) into the <see cref="Stride"/> bytes each at <paramref name="dst"/>,
        /// which the caller reserved: what any collection of them writes (NinoElements.WriteBlock).
        /// </summary>
        internal static void WriteSlots(ref byte dst, ReadOnlySpan<T?> values)
        {
            ref T? item = ref MemoryMarshal.GetReference(values);
            if (Raw)
            {
                ref byte src = ref Unsafe.As<T?, byte>(ref item);
                int count = values.Length;
#if NET8_0_OR_GREATER
                if ((count == 1 || !Vector128.IsHardwareAccelerated) && BitConverter.IsLittleEndian &&
                    !HoldsNullables && Stride is 8 or 16 or 24)
                {
                    CopyWords(ref dst, ref src, (nuint)(count * Stride));
                    return;
                }

                if (Lanes && count * Stride >= LaneStep)
                {
                    CopyLanes(ref dst, ref src, count * Stride);
                    return;
                }

                if (Pieces)
                {
                    CopyPieces(ref dst, ref src, count);
                    return;
                }

                if (Spreads && count * Stride >= 16)
                {
                    // The elements that fill whole vectors; the last one or few take the masked copy.
                    int done = CopySpreads(ref dst, ref src, count * Stride);
                    count -= done / Stride;
                    if (count == 0)
                        return;
                    src = ref Unsafe.Add(ref src, done);
                    dst = ref Unsafe.Add(ref dst, done);
                }
#else
                if (count >= NinoKernelHook.MinNullableSlots && NativeSlots && !HoldsNullables &&
                    NinoKernelHook.TryNullableSlots(ref src, ref dst, NativeKeep.Mask, Stride, 0, count) == 1)
                    return;
#endif
                // With a vector that clears across elements, every stride the kernels above left (64 bytes or
                // more of them); else the masked copy, and then the absent values element by element.
                if (HoldsNullables || (ClearedByVector && count * Stride >= 64))
                {
                    Mask.Copy(ref dst, ref src, count);
                    return;
                }

                if (Padding != null)
                    Padding.Copy(ref dst, ref src, count);
                else
                    NinoUnsafe.Copy(ref dst, ref src, (uint)(count * Stride));
                ClearAbsent(ref dst, count);
                return;
            }

            if (typeof(T) == typeof(bool) && values.Length < 4 && BitConverter.IsLittleEndian && Stride == 2 && Offset == 1)
            {
                WriteBoolValues(ref item, ref dst, values.Length);
                return;
            }

#if NET8_0_OR_GREATER
            if (typeof(T) == typeof(bool) && values.Length >= 4 && NativeBoolSlots)
            {
                ref ushort source = ref Unsafe.As<T?, ushort>(ref item);
                ref ushort target = ref Unsafe.As<byte, ushort>(ref dst);
                if (NinoSimd.Prefer512 && values.Length >= Vector512<ushort>.Count)
                    WriteBoolSlots<Vector512<ushort>, BoolSlots512>(ref source, ref target, values.Length);
                else if (Vector256.IsHardwareAccelerated && values.Length >= Vector256<ushort>.Count)
                    WriteBoolSlots<Vector256<ushort>, BoolSlots256>(ref source, ref target, values.Length);
                else if (Vector128.IsHardwareAccelerated && values.Length >= Vector128<ushort>.Count)
                    WriteBoolSlots<Vector128<ushort>, BoolSlots128>(ref source, ref target, values.Length);
                else if (NinoSimd.HasArm64)
                    WriteBoolSlots<Vector64<ushort>, BoolSlots64>(ref source, ref target, values.Length);
                else
                    WriteBoolSlots<ulong, BoolSlotsWord>(ref source, ref target, values.Length);

                return;
            }

#endif

#if !NET8_0_OR_GREATER
            if (typeof(T) == typeof(bool) && values.Length >= NinoKernelHook.MinWriteBoolSlots &&
                TryWriteNativeBoolSlots(ref item, ref dst, values.Length))
                return;
#endif
            Unsafe.InitBlockUnaligned(ref dst, 0, (uint)(values.Length * Stride));
            for (int i = 0; i < values.Length; i++)
            {
                ref T? element = ref Unsafe.Add(ref item, i);
                if (!element.HasValue)
                    continue;
                ref byte slot = ref Unsafe.Add(ref dst, i * Stride);
                slot = NinoWire.NotNull;
                NinoLayout<T>.Write(ref Unsafe.Add(ref slot, Offset), element.GetValueOrDefault());
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WriteBoolValues(ref T? item, ref byte destination, int count)
        {
            for (int i = 0; i < count; i++)
            {
                bool? element = Unsafe.As<T?, bool?>(ref Unsafe.Add(ref item, i));
                bool value = element.GetValueOrDefault();
                ushort slot = element.HasValue ? (ushort)(1 | Unsafe.As<bool, byte>(ref value) << 8) : (ushort)0;
                NinoUnsafe.Write(ref Unsafe.Add(ref destination, i * 2), slot);
            }
        }
    }
}
