using System.ComponentModel;
using System.Runtime.CompilerServices;
using Nino.Core.Internal;

namespace Nino.Core.CompilerServices
{
    /// <summary>The prefetch the generated <see cref="INinoFormatter.PrefetchMembers"/> calls per member.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static class NinoPrefetched
    {
        /// <summary>
        /// Prefetches the object <paramref name="member"/> refers to (null: nothing) and returns what
        /// <see cref="INinoFormatter.PrefetchMembers"/> sums: 0 on x64, the byte loaded on Arm64 (see
        /// <see cref="NinoPrefetch"/>), including the managed Arm64 load on netstandard2.1.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int At(object member) => NinoPrefetch.At(member);

#if NET8_0_OR_GREATER
        /// <summary>Only generated dispatch entries with eligible cases ask for lookahead.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryWrite<T, TFormatter>(in NinoRun run, ref Writer writer)
            where T : class
            where TFormatter : struct, INinoFormatter<T> =>
            run.Count > NinoKind<TFormatter>.DispatchPrefetchThreshold &&
            NinoPrefetch.TryWrite<T, TFormatter>(in run, ref writer);

        /// <summary>The dense entry keeps its first reference and count separate for short runs.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryWriteRow<T, TFormatter>(scoped ref byte first, int count, ref Writer writer)
            where T : class
            where TFormatter : struct, INinoFormatter<T> =>
            TryWriteRow<T, TFormatter>(ref first, count, System.IntPtr.Size, ref writer);

        /// <summary>Keep the dense run's fields in registers until the long path needs the run.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryWriteRow<T, TFormatter>(scoped ref byte first, int count, int stride, ref Writer writer)
            where T : class
            where TFormatter : struct, INinoFormatter<T> =>
            count > NinoKind<TFormatter>.DispatchPrefetchThreshold &&
            NinoPrefetch.TryWriteRow<T, TFormatter>(ref first, count, stride, ref writer);
#endif
    }
}
