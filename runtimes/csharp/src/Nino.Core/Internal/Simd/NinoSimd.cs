#if NET8_0_OR_GREATER
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Runtime.Intrinsics.Arm;

namespace Nino.Core.Internal
{
    /// <summary>Hardware capabilities and CPU policy shared by managed SIMD kernels.</summary>
    internal static partial class NinoSimd
    {
        // ReadyToRun can fold the x64 baseline even when it leaves the foreign ISA check as a call.
        internal static bool HasArm64
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => !Sse2.IsSupported && AdvSimd.Arm64.IsSupported;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static Vector512<ulong> Broadcast128To512(Vector128<ulong> value)
        {
            if (Avx512F.IsSupported)
            {
                var low = value.ToVector256Unsafe().ToVector512Unsafe();
                // The shuffle reads only the initialized low lane.
                return Avx512F.Shuffle4x128(low, low, 0);
            }

            var half = Vector256.Create(value, value);
            return Vector512.Create(half, half);
        }

        // Width and instruction availability are the only hardware inputs to these choices.
        internal static bool Prefer512
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => Vector512.IsHardwareAccelerated && X86Base.IsSupported;
        }

        internal static readonly bool PairPermutes = Avx512Vbmi.IsSupported;
    }
}
#endif
