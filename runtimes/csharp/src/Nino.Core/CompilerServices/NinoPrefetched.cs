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
        /// <summary>
        /// Writes a long run whose objects are scattered with lookahead; false where the caller's own loop writes it.
        /// Only a base with eligible cases asks. By value, and a call only behind the count's test: a run whose address
        /// is taken stays in memory in its caller.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryWrite<T, TFormatter>(in NinoRun run, ref Writer writer)
            where T : class
            where TFormatter : struct, INinoFormatter<T> =>
            run.Count > NinoKind<TFormatter>.DispatchPrefetchThreshold && TryWriteLong<T, TFormatter>(run, ref writer);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool TryWriteLong<T, TFormatter>(in NinoRun run, ref Writer writer)
            where T : class
            where TFormatter : struct, INinoFormatter<T> =>
            NinoPrefetch.TryWrite<T, TFormatter>(in run, ref writer);

        /// <summary>As <see cref="TryWrite"/> for values in a row, whose run is made only past the count's
        /// test.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryWriteRow<T, TFormatter>(scoped ref byte first, int count, bool counted, ref Writer writer)
            where T : class
            where TFormatter : struct, INinoFormatter<T> =>
            count > NinoKind<TFormatter>.DispatchPrefetchThreshold &&
            NinoPrefetch.TryWriteRow<T, TFormatter>(ref first, count, System.IntPtr.Size, counted, ref writer);
#endif
    }
}
