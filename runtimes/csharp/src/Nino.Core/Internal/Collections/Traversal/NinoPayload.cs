using System.Runtime.CompilerServices;
using Nino.Core.CompilerServices;

namespace Nino.Core.Internal
{
    /// <summary>
    /// The one read of a raw payload (#295): <paramref name="count"/> values of a canonical layout, already bounded and
    /// consumed by the caller, from <paramref name="source"/> into <paramref name="destination"/>. Values copied as
    /// they are (<see cref="NinoLayout{T}.CopiesAsIs"/>) take the one copy kernel (<see cref="NinoUnsafe.CopyElements"/>);
    /// values Nino checks (bools, Untrusted mode's fields) take the checked copy, out of line
    /// (<see cref="NinoChecks.CopyValues{T}"/>): it never leaves a value the check rejects where anyone sees it. Null,
    /// the count and its bounds check, fresh or reused storage and publishing stay with each formatter. NinoRuns.Read
    /// writes these steps out rather than calling this: inlined into every collection's top-level read, one more level
    /// of inlining used up its budget (asm.py --inline: Queue&lt;int&gt;'s read 508 to 600 bytes, NinoRun.Unscoped,
    /// ObjectFields.At, Reader.UnsafeAdvance and ReleaseReferences "inline exceeds budget").
    /// </summary>
    internal static class NinoPayload
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void ReadRaw<T>(scoped ref byte destination, scoped ref byte source, int count, bool fresh,
            bool mayOverlap)
        {
            if (NinoLayout<T>.CopiesAsIs)
                NinoUnsafe.CopyElements(ref destination, ref source, (uint)count * (uint)Unsafe.SizeOf<T>(), mayOverlap);
            else if (count != 0)
                NinoChecks.CopyValues<T>(ref destination, ref source, count, fresh);
        }
    }
}
