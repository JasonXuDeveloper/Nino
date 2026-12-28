#if NET8_0_OR_GREATER
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.Wasm;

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

        // Width and instruction availability are the only hardware inputs to these choices.
        internal static bool Prefer512
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => Vector512.IsHardwareAccelerated && X86Base.IsSupported;
        }

        /// <summary>
        /// Whether to have code for 32-byte vectors at all: native AOT leaves out the widths its target lacks, and the
        /// tests run each on every host.
        /// </summary>
        internal static bool Compiles256
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => Vector256.IsHardwareAccelerated || RuntimeFeature.IsDynamicCodeCompiled;
        }

        internal static bool Compiles512
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => Vector512.IsHardwareAccelerated || RuntimeFeature.IsDynamicCodeCompiled;
        }

        /// <summary>Whether bytes are shuffled by a table in one instruction (pshufb, tbl, i8x16.swizzle).</summary>
        internal static bool Shuffles
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => Ssse3.IsSupported || AdvSimd.Arm64.IsSupported || PackedSimd.IsSupported;
        }
    }
}
#endif
