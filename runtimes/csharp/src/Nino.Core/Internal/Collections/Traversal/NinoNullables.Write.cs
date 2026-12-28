using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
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
        // A slot's shape folds all but one or two of the branches; the JIT's own estimate left it a call or not by what
        // the folded ones hold.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void WriteSlots(ref byte dst, ReadOnlySpan<T?> values)
        {
            ref T? item = ref MemoryMarshal.GetReference(values);
            if (WritesRaw)
            {
                // Each way out a call in tail position, so nothing is kept across one.
                ref byte src = ref Unsafe.As<T?, byte>(ref item);
                int count = values.Length, total = count * Stride;
#if NET8_0_OR_GREATER
                if (HoldsNullables || ClearsByVector && total >= 64)
                {
                    Mask.Copy(ref dst, ref src, count);
                    return;
                }

                if (Flagged != null && total >= FlaggedFrom)
                {
                    Flagged.Copy(ref dst, ref src, (nuint)total);
                    return;
                }

                if (Words)
                {
                    CopyWords(ref dst, ref src, (nuint)total);
                    return;
                }

                if (Pieces)
                {
                    CopyPieces(ref dst, ref src, count);
                    return;
                }
#else
                if (HoldsNullables)
                {
                    Mask.Copy(ref dst, ref src, count);
                    return;
                }

                if (typeof(T) == typeof(bool) && NativeBoolSlots)
                {
                    int copied = count < NinoKernelHook.MinWriteBoolSlots ? 0
                        : CopyKernelBools(ref dst, ref src, count) * Stride;
                    CopySlotWords(ref Unsafe.Add(ref dst, copied), ref Unsafe.Add(ref src, copied), (uint)(total - copied));
                    return;
                }

                if (count >= NinoKernelHook.MinNullableSlots && NativeSlots &&
                    NinoKernelHook.TryNullableSlots(ref src, ref dst, Mask.Bytes, Stride, 0, count) == 1)
                    return;
#endif
                CopyThenClear(ref dst, ref src, count);
                return;
            }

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

        /// <summary>The slots no kernel takes: copied without their padding, then the absent values cleared.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void CopyThenClear(ref byte destination, ref byte source, int count)
        {
            if (Padding != null)
                Padding.Copy(ref destination, ref source, count);
            else
                NinoUnsafe.Copy(ref destination, ref source, (uint)(count * Stride));
            ClearAbsent(ref destination, count);
        }
#if NET8_0_OR_GREATER

        /// <summary>
        /// Slots without vectors, the padding cleared in the same pass: a flag is 0 or 1, so subtracting it from the bit
        /// behind its slot masks the slot.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void CopyWords(ref byte destination, ref byte source, nuint total)
        {
            if (Stride < 8)
            {
                CopySlotWords(ref destination, ref source, total);
                return;
            }

            // Cursors bumped by the stride, so each element's words are at constant offsets, read before any is written
            // (ldp, stp); a ternary on the flag compiled to a branch per element.
            for (nuint left = total; left != 0; left -= (uint)Stride)
            {
                ulong w0 = Unsafe.ReadUnaligned<ulong>(ref source);
                ulong w1 = Stride >= 16 ? Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref source, 8)) : 0;
                ulong w2 = Stride == 24 ? Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref source, 16)) : 0;
                ulong flag = w0 & 0xFF;
                ulong present = 0UL - flag;
                Unsafe.WriteUnaligned(ref destination, FlagWordOnly ? flag : w0 & KeepWord0 & present);
                if (Stride >= 16)
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref destination, 8), w1 & KeepWord1 & present);
                if (Stride == 24)
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref destination, 16), w2 & KeepWord2 & present);
                source = ref Unsafe.Add(ref source, Stride);
                destination = ref Unsafe.Add(ref destination, Stride);
            }
        }
#endif

        /// <summary>
        /// Copies slots of 2 or 4 bytes as the wire holds them, several to a word: the last word over the one before it, a run
        /// below a word in halves.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void CopySlotWords(ref byte destination, ref byte source, nuint total)
        {
            if (total >= sizeof(ulong))
            {
                nuint last = total - sizeof(ulong);
                for (nuint at = 0; at < last; at += sizeof(ulong))
                    NinoUnsafe.Write(ref Unsafe.Add(ref destination, at),
                        Kept(NinoUnsafe.Read<ulong>(ref Unsafe.Add(ref source, at))));
                NinoUnsafe.Write(ref Unsafe.Add(ref destination, last),
                    Kept(NinoUnsafe.Read<ulong>(ref Unsafe.Add(ref source, last))));
                return;
            }

            if (Stride == 4 || total >= sizeof(uint))
                NinoUnsafe.Write(ref destination, (uint)Kept(NinoUnsafe.Read<uint>(ref source)));
            if (Stride == 2 && (total & 2) != 0)
                NinoUnsafe.Write(ref Unsafe.Add(ref destination, total - 2),
                    (ushort)Kept(NinoUnsafe.Read<ushort>(ref Unsafe.Add(ref source, total - 2))));
        }

        /// <summary>The slots of 2 or 4 bytes in <paramref name="word"/> as the wire holds them.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ulong Kept(ulong word)
        {
            ulong flags = word & (Stride == 2 ? FlagsOf2 : FlagsOf4);
            return word & KeepWord0 & ((flags << 8 * Stride) - flags);
        }
#if !NET8_0_OR_GREATER

        /// <summary>
        /// Copies the <c>bool?</c> slots the registered kernel takes and returns their number, from the first one: it stops at
        /// an invalid value, and takes none of a run over itself.
        /// </summary>
        private static int CopyKernelBools(ref byte destination, ref byte source, int count) =>
            NinoUnsafe.Overlap(ref source, ref destination, (uint)(count * Stride))
                ? 0
                : NinoKernelHook.TryNormalizeBoolSlots(ref source, ref destination, count);
#endif
    }
}
