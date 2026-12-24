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
    }
}
