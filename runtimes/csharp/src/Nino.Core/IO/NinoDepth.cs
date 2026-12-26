using System;
using System.Runtime.CompilerServices;

namespace Nino.Core
{
    /// <summary>
    /// Bounds on how deep class bodies nest on the stack. A body that would open below <see cref="Inline"/> open
    /// bodies is deferred: its slot gets the instance now and its members are written (and read) later, from a
    /// shallow point, so a long linked list or a deep tree costs a bounded stack however deep it is.
    /// <para>
    /// A small stack can end before that: 128 levels of a class with a few collections in one another take more than
    /// 1 MB in unoptimized code. So bodies ask whether the stack has room for them, class bodies through
    /// <see cref="Reader.IsDeep(int)"/> and <see cref="Writer.IsDeep(int)"/>, structs and collections that can hold
    /// themselves through <see cref="Reader.EnterStruct"/> and <see cref="Writer.EnterStruct"/>: data cannot exhaust
    /// the stack. The format defers no body before <see cref="Inline"/>: one without room there throws.
    /// </para>
    /// <para>
    /// Where a deferred body goes depends on what encloses it. Outside any length-prefixed region, deferred bodies
    /// follow the top-level object they belong to, once the bodies open around it have all closed. Inside a region
    /// (a version-tolerant body, a keyed body or member), they go into a section at the end of the outermost
    /// region, keyed by where the deferral happened (relative to the region's start): a reader that skips part of
    /// the region (members it does not know) skips the sections' entries for it too. A region holding a section
    /// has <see cref="SectionFlag"/> set in its length; the section is followed by its offset in the region.
    /// </para>
    /// </summary>
    internal static class NinoDepth
    {
        /// <summary>Open class bodies after which the next one is deferred.</summary>
        public const int Inline = NinoWire.InlineDepth;

        // Open class bodies after which reading or writing fails, for types that cannot be deferred (built by their
        // constructor, or compared by value): NinoSettings.MaxDepth (NinoLimits.MaxDepth), 512 by default.

        /// <summary>Set in the length of a region followed by a section of deferred bodies.</summary>
        public const int SectionFlag = int.MinValue;

        /// <summary>
        /// The depth a body deferred inside a region is written and read at, from its section, when the region ended
        /// at <paramref name="depth"/>: one body deeper, but never as deep as <see cref="Inline"/> (a deferred body
        /// is written in place).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int Deferred(int depth) => Math.Min(depth, Inline - 1) + 1;

        /// <summary>
        /// Open bodies from which on each further one that can hold others checks the stack. Fewer are not checked, so
        /// that data as shallow as most pays nothing: this many levels of the widest shape measured (22 KB each: a
        /// dictionary with keys of 1 KB read into an existing one, unoptimized) fit a stack of 256 KB.
        /// </summary>
        public const int Checked = 8;

        /// <summary>
        /// How much of the stack that the runtime keeps back a class body above <see cref="Inline"/> may use, on 64-bit
        /// 32 KB of its 128 KB (32-bit: half of each): such a body has no other place to go, and a graph that nearly
        /// fits is not refused for the margin. The rest is for the exception that ends the call and for the caller's
        /// <c>catch</c>: from .NET 9 on its block runs on top of the frames that threw, and there a log line's
        /// <c>Exception.ToString()</c> took about 40 KB (macOS Arm64), more on Windows, where leaving 40 KB ended the
        /// process. Without a JIT it may use none of it (<see cref="NinoCallContext"/>).
        /// </summary>
        public static nuint BelowLine
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => (nuint)(4 * 1024 * IntPtr.Size);
        }

        /// <summary>
        /// Whether the stack has room for more nesting (the runtime's own check, which keeps about 64 KB, 128 KB on
        /// 64-bit .NET, for what follows). Bodies past <see cref="Inline"/> that cannot be deferred ask it each time:
        /// up to <see cref="NinoSettings.MaxDepth"/> of a large type take more than a small stack (256 KB IIS or
        /// mobile threads) has. The others ask <see cref="NinoCallContext"/>, which remembers the answer where there is
        /// a JIT.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static bool StackLeft()
        {
            return RuntimeHelpers.TryEnsureSufficientExecutionStack();
        }
    }
}
