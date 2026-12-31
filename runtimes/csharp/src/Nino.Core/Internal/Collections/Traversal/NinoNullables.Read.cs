using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core.CompilerServices;
using Nino.Core.Internal;
#if NET8_0_OR_GREATER
using System.Runtime.Intrinsics;
#endif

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
        /// <see cref="ReadPrechecked(Span{T?}, ref Reader, Storage)"/> of <paramref name="count"/> elements from
        /// <paramref name="item"/>.
        /// </summary>
        internal static void ReadPrechecked(ref T? item, int count, ref Reader reader, Storage storage)
        {
            int bytes = count * Stride;
            ref byte src = ref reader.UnsafeAdvance(bytes);
            if (count == 0)
                return;
            bool fresh = storage == Storage.Fresh;
            if (typeof(T) == typeof(bool))
            {
                ReadBools(ref Unsafe.As<T?, bool?>(ref item), ref src, count, fresh);
                return;
            }

            if (LiesAsWire)
            {
                ref byte destination = ref Unsafe.As<T?, byte>(ref item);
                if (!TryReadSlots(ref destination, ref src, count, bytes, fresh))
                    RejectSlots(ref destination, ref src, count, bytes);
                return;
            }

            CheckSlots(ref src, count);
            for (int i = 0; i < count; i++)
            {
                ref byte slot = ref Unsafe.Add(ref src, i * Stride);
                Unsafe.Add(ref item, i) = slot != NinoWire.Null
                    ? NinoLayout<T>.Read(ref Unsafe.Add(ref slot, Offset))
                    : default(T?);
            }
        }
#if NET8_0_OR_GREATER

        /// <summary>The passes of reads, apart from those of writes: a type that is only written builds none.</summary>
        private static class Reads
        {
            /// <summary>
            /// The pass that copies slots and checks all this mode asks of them; null where a check comes first (no vectors,
            /// a T with fields to check, slots laid out otherwise).
            /// </summary>
            public static readonly NinoVectorPass Slots =
                NativeBoolSlots ? NinoMaskPass.ForBoolSlots<CheckedChange>(NinoVectorPass.Widest)
                : !Raw ? null
                : NinoLimits.Untrusted ? ForStrict<ComparedCopy>()
                : NinoCheckPass.ForFlags<CheckedCopy>(Stride, NinoVectorPass.Widest);

            /// <summary>The fewest bytes <see cref="Slots"/> takes.</summary>
            public static readonly int From = Slots?.Least ?? int.MaxValue;

            /// <summary>Whether the flags are all it checks, and lie alike in every 16 bytes: where these are.</summary>
            public static readonly bool Tile = Raw && !NinoLimits.Untrusted && Slots != null && 16 % Stride == 0;

            public static readonly Vector128<byte> Flags = Tile ? NinoCheckPass.FlagsOf(Stride) : default;

            /// <summary><see cref="Slots"/> of bools without the copy, for storage in use.</summary>
            public static readonly NinoVectorPass Bools =
                NativeBoolSlots ? NinoMaskPass.ForBoolSlots<Checked>(NinoVectorPass.Widest) : null;

            /// <summary>The check Untrusted mode asks for, alone (<see cref="NinoChecks.ValidSlots"/>).</summary>
            public static readonly NinoVectorPass Strict = NinoLimits.Untrusted ? ForStrict<Compared>() : null;

            private static NinoVectorPass ForStrict<TMode>() where TMode : struct, IPassMode =>
                NinoMaskPass.ForSlots<TMode>(new byte[Stride], new[] { 0, Offset, Stride - Offset }, NinoVectorPass.Widest);
        }
#endif

        /// <summary>
        /// Reads slots that are their elements' memory. False for an invalid one, after some may have been stored
        /// (<see cref="RejectSlots"/>).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryReadSlots(ref byte destination, ref byte src, int count, int bytes, bool fresh)
        {
#if NET8_0_OR_GREATER
            if (Reads.Tile && (uint)(bytes - 16) <= 16)
                return NinoChecks.CopyWindow<Vector128<byte>, NinoVectors128>(ref destination, ref src, bytes, Reads.Flags);
            if (bytes >= Reads.From && (fresh || !NinoUnsafe.Overlap(ref src, ref destination, (uint)bytes)))
                return Reads.Slots.TryCopy(ref destination, ref src, (uint)bytes);
#else
            if (Raw && NativeSlots && count >= NinoKernelHook.MinNullableSlots)
            {
                int copied = NinoKernelHook.TryNullableSlots(ref src, ref destination, null, Stride,
                    NinoLimits.Untrusted ? Offset : 0, count);
                if (copied >= 0)
                    return copied != 0;
            }
#endif
            if (!ValidSlots(ref src, count))
                return false;
            if (NinoLayout<T>.Checks is { } checks)
                NinoLayout.Check(checks, ref Unsafe.Add(ref src, Offset), count, Stride, typeof(T));
            NinoUnsafe.CopyToNew(ref destination, ref src, (uint)bytes);
            return true;
        }

        /// <summary>
        /// Whether each slot's flag is 0 or 1 and, in Untrusted mode, all bytes up to its value 0, and the value's too where
        /// it has none.
        /// </summary>
        private static bool ValidSlots(ref byte src, int count)
        {
            if (!NinoLimits.Untrusted)
                return NinoChecks.ValidFlags(ref src, count, Stride);
#if NET8_0_OR_GREATER
            nuint bytes = (uint)(count * Stride);
            if (Reads.Strict is { } pass && bytes >= (uint)pass.Least)
                return pass.Valid(ref src, bytes);
#endif
            return NinoChecks.ValidSlots(ref src, count, Stride, Offset, Stride - Offset);
        }

        /// <summary>Throws where <see cref="ValidSlots"/> is false.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void CheckSlots(ref byte src, int count)
        {
            if (!ValidSlots(ref src, count))
                InvalidSlots(ref src, count);
        }

        internal static void CheckUntrustedSlots(ref byte slots, int count) => CheckSlots(ref slots, count);

        // A reused array cannot retain invalid slots, and an uninitialized array cannot expose old bytes.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void RejectSlots(ref byte destination, ref byte src, int count, int bytes)
        {
            Unsafe.InitBlockUnaligned(ref destination, 0, (uint)bytes);
            InvalidSlots(ref src, count);
        }

        private static void InvalidSlots(ref byte src, int count)
        {
            NinoChecks.Flags(ref src, count, Stride);
            // Every flag is valid (or no longer what was checked, in memory its owner changes).
            if (NinoLimits.Untrusted)
                NinoThrow.InvalidSlot();
            NinoThrow.InvalidPresence(2);
        }

        /// <summary>
        /// Reads <c>bool?</c> slots, every flag checked before a value is stored and every value before those after it: a
        /// rejected read leaves storage in use with the slots in front of the first invalid value.
        /// </summary>
        private static void ReadBools(ref bool? item, ref byte src, int count, bool fresh)
        {
            // TryReadBools checks the flags as well, but not the bytes of an absent value.
            bool flagsFirst = NinoLimits.Untrusted;
            int read = 0;
#if !NET8_0_OR_GREATER
            flagsFirst |= count >= NinoKernelHook.MinBoolSlots; // a kernel checks the values alone
#endif
            if (flagsFirst)
                CheckSlots(ref src, count);
#if !NET8_0_OR_GREATER
            if (NativeBoolSlots && count >= NinoKernelHook.MinBoolSlots)
            {
                read = CopyKernelBools(ref Unsafe.As<bool?, byte>(ref item), ref src, count);
                if (read == count)
                    return;
            }
#endif
            item = ref Unsafe.Add(ref item, read);
            ref byte rest = ref Unsafe.Add(ref src, read * Stride);
            if (TryReadBools(ref Unsafe.As<bool?, byte>(ref item), ref rest, (uint)((count - read) * Stride), fresh))
                return;
            if (!flagsFirst)
                CheckSlots(ref src, count);
            ReadBoolValues(ref item, ref rest, count - read);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ReadBoolValues(ref bool? item, ref byte src, int count)
        {
            for (int i = 0; i < count; i++)
            {
                ref byte slot = ref Unsafe.Add(ref src, i * Stride);
                Unsafe.Add(ref item, i) = slot != NinoWire.Null
                    ? NinoUnsafe.CheckedBool(Unsafe.Add(ref slot, Offset))
                    : default(bool?);
            }
        }

        /// <summary>
        /// Reads <c>bool?</c> slots where all are valid. False for the others, storage in use as it was.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryReadBools(ref byte destination, ref byte src, nuint bytes, bool fresh)
        {
            if (!NativeBoolSlots)
                return false;
            if (bytes < sizeof(ulong))
            {
                // Read before anything is stored, so the storage may lie over the slots.
                ulong slots = bytes < sizeof(uint)
                    ? NinoUnsafe.Read<ushort>(ref src)
                    : NinoUnsafe.Read<uint>(ref src) |
                        (ulong)NinoUnsafe.Read<uint>(ref Unsafe.Add(ref src, bytes - sizeof(uint))) << 32;
                if (InvalidBools(slots) != 0)
                    return false;
                slots = Kept(slots);
                if (bytes < sizeof(uint))
                {
                    NinoUnsafe.Write(ref destination, (ushort)slots);
                    return true;
                }

                NinoUnsafe.Write(ref destination, (uint)slots);
                NinoUnsafe.Write(ref Unsafe.Add(ref destination, bytes - sizeof(uint)), (uint)(slots >> 32));
                return true;
            }

            if (!fresh && NinoUnsafe.Overlap(ref src, ref destination, bytes))
                return false;
#if NET8_0_OR_GREATER
            if (bytes >= (uint)Reads.From)
            {
                if (fresh)
                    return Reads.Slots.TryCopy(ref destination, ref src, bytes);
                if (!Reads.Bools.Valid(ref src, bytes))
                    return false;
                Flagged.Copy(ref destination, ref src, bytes);
                return true;
            }
#endif
            nuint last = bytes - sizeof(ulong);
            ulong invalid = InvalidBools(NinoUnsafe.Read<ulong>(ref Unsafe.Add(ref src, last)));
            for (nuint at = 0; at < last; at += sizeof(ulong))
                invalid |= InvalidBools(NinoUnsafe.Read<ulong>(ref Unsafe.Add(ref src, at)));
            if (invalid != 0)
                return false;
            CopySlotWords(ref destination, ref src, bytes);
            return true;
        }

        /// <summary>The bits of four <c>bool?</c> slots that are 0 in valid ones: a value without a flag is anything.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ulong InvalidBools(ulong word) =>
            word & 0x00FE_00FE_00FE_00FE | Kept(word) & 0xFE00_FE00_FE00_FE00;
    }
}
