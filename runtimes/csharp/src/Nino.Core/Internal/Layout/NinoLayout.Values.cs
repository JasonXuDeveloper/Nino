using System;
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core.CompilerServices;

namespace Nino.Core.Internal
{
    // Values between memory and the wire: a block copied with its padding cleared, one value, and the conversion where
    // this runtime lays the type out differently.
    internal static partial class NinoLayout<T>
    {
        /// <summary>
        /// Copies <paramref name="count"/> canonical values to the wire, padding cleared in the same pass (masking
        /// after a block copy would reload freshly stored bytes and stall on store forwarding). The destination is
        /// reserved by the caller, so the size fits an int: not checked again.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void CopyToWire(ref byte destination, ref byte source, int count)
        {
            // Values that hold references are never copied, but their collections' writers inline this: an intrinsic
            // drops the copy while the JIT reads the method, before it takes inlining budget.
            if (RuntimeHelpers.IsReferenceOrContainsReferences<T>())
                return;
            if (HasPadding)
                Mask.Copy(ref destination, ref source, count);
            else
                NinoUnsafe.Copy(ref destination, ref source, (uint)count * (uint)Unsafe.SizeOf<T>());
        }

        /// <summary>Writes <paramref name="count"/> as an <c>int32</c>, then <see cref="CopyToWire"/>s the values.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteLengthPrefixed(ref byte destination, ref byte source, int count)
        {
            NinoUnsafe.Write(ref destination, count);
            if (count != 0)
                CopyToWire(ref Unsafe.Add(ref destination, NinoWire.LengthSize), ref source, count);
        }

        /// <summary>Writes a checked canonical block into a caller-provided buffer.</summary>
        internal static void WriteRawExternal(IBufferWriter<byte> buffer, ReadOnlySpan<byte> source, int count, int size)
        {
            var destination = buffer.GetSpan(size);
            // An external destination can overlap the source. Publish the header after the payload copy.
            CopyRawExternal(source, destination.Slice(NinoWire.LengthSize, source.Length), count);
            NinoUnsafe.Write(ref MemoryMarshal.GetReference(destination), count);
            buffer.Advance(size);
        }

        /// <summary>
        /// Copies a canonical block into a caller's buffer, which may share bytes with the source: <see cref="CopyToWire"/>,
        /// but for padded values that do, and for one padded value, a span move and then their padding cleared, since
        /// the masked copy needs the two apart.
        /// </summary>
        // The span move is Memmove at every size: glibc runs it as rep movsb on AMD, 2 to 30 times as slow as Nino's
        // vector loop up to 16 KB (NinoUnsafe.CopyOver64). Only buffer writers other than NinoArrayBufferWriter come
        // here (that one is written through the Writer).
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void CopyRawExternal(ReadOnlySpan<byte> source, Span<byte> body, int count)
        {
            if (source.IsEmpty)
                return;
            if (HasPadding && (count == 1 || source.Overlaps(body)))
            {
                source.CopyTo(body);
                ClearPadding(ref MemoryMarshal.GetReference(body), count);
            }
            else
                CopyToWire(ref MemoryMarshal.GetReference(body), ref MemoryMarshal.GetReference(source), count);
        }

        /// <summary>Writes <paramref name="value"/> in its wire layout (<see cref="Size"/> bytes).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write(ref byte destination, in T value)
        {
            if (IsCanonical)
            {
                NinoUnsafe.WriteIn(ref destination, in value);
                ClearPadding(ref destination);
            }
            else
            {
                WriteConverted(ref destination, value);
            }
        }

#if !NET8_0_OR_GREATER
        // A noncanonical NinoNullable<T> is still a raw struct. Its layout map can feed the existing byte
        // permutation kernel in both directions when every field keeps its width and there are no nested slots
        // to clean. Readers with value checks keep the checked conversion path.
        internal static bool CanPermuteNullable =>
            NullablePermutation.Applies && NinoKernelHook.HasPermute;

        private static class NullablePermutation
        {
            internal static readonly bool Applies = !IsCanonical && !HoldsHostSizedVector && !HoldsIl2CppSplit &&
                typeof(T).IsGenericType && typeof(T).GetGenericTypeDefinition() == typeof(NinoNullable<>) &&
                Info.Map != null && Info.Absent == null && Info.Resized == null &&
                WireSize is > 0 and <= 64 && Unsafe.SizeOf<T>() <= 64;

            internal static class Tables
            {
                internal static readonly IntPtr ToWire =
                    NinoKernelHook.Table(Info.Map, WireSize, Unsafe.SizeOf<T>(), toWire: true);
                internal static readonly IntPtr ToMemory =
                    NinoKernelHook.Table(Info.Map, WireSize, Unsafe.SizeOf<T>(), toWire: false);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static bool TryPermuteNullable(ref byte source, ref byte destination, int count, bool toWire)
        {
            int memorySize = Unsafe.SizeOf<T>();
            int sourceStride = toWire ? memorySize : WireSize;
            int destinationStride = toWire ? WireSize : memorySize;
            if (NinoUnsafe.Overlap(ref source, (nuint)(uint)count * (uint)sourceStride,
                    ref destination, (nuint)(uint)count * (uint)destinationStride))
                return false;

            return NinoKernelHook.TryPermute(ref source, sourceStride, ref destination, destinationStride,
                toWire ? NullablePermutation.Tables.ToWire : NullablePermutation.Tables.ToMemory, count);
        }
#endif

        // Its own method: taking the parameter's address in Write, even on a branch the JIT folds away, makes every
        // inlined caller pass the value through a stack temporary.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WriteConverted(ref byte destination, in T value)
        {
            if (HoldsHostSizedVector)
                NinoReflection.RefuseHostSizedVector(typeof(T));
            if (HoldsIl2CppSplit)
                NinoThrow.Il2CppSplitLayout(typeof(T), Info.Il2CppSplit);
            NinoLayout.Convert(Info, ref Unsafe.As<T, byte>(ref Unsafe.AsRef(in value)), ref destination, true);
        }

        /// <summary>Reads a value stored in its wire layout (a <c>bool</c> other than 0 or 1 is invalid data).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static T Read(ref byte source) =>
            CopiesAsIs ? NinoUnsafe.Read<T>(ref source)
            : typeof(T) == typeof(bool) ? ReadBool(ref source)
            : ReadConverted(ref source);

        // A bool's byte is checked (0 or 1), which the other types never pay for. Inlined, only the throw is a call: a
        // call per value kept registers, and the vectors of the run around it, across it.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static T ReadBool(ref byte source)
        {
            if (source > 1)
                NinoThrow.InvalidBool(source);
            return NinoUnsafe.Read<T>(ref source);
        }

        // Its own method, as WriteConverted: where CopiesAsIs does not fold (Tier0, Mono, IL2CPP), a local whose
        // address is taken here would be one in every inlined caller.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static T ReadConverted(ref byte source)
        {
            if (HoldsHostSizedVector)
                NinoReflection.RefuseHostSizedVector(typeof(T));
            if (HoldsIl2CppSplit)
                NinoThrow.Il2CppSplitLayout(typeof(T), Info.Il2CppSplit);
            T value = default;
            if (Info.Canonical)
                value = NinoUnsafe.Read<T>(ref source);
            else
            {
                if (WireSlotChecks != null)
                    NinoLayout.Check(WireSlotChecks, ref source, 1, 0, typeof(T));
                NinoLayout.Convert(Info, ref Unsafe.As<T, byte>(ref value), ref source, false);
            }
            if (Checks != null)
                NinoLayout.Check(Checks, ref Unsafe.As<T, byte>(ref value), 1, 0, typeof(T));
            return value;
        }
    }
}
