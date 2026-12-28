using System;
using System.Runtime.CompilerServices;
using Nino.Core.Internal;

namespace Nino.Core
{
    /// <summary>
    /// What the read and the write context of a call share: its deferred bodies, and how deep the thread's stack is
    /// known to be usable.
    /// </summary>
    internal abstract class NinoCallContext
    {
        public NinoDeferrals Deferrals;

        /// <summary>Open bodies of structs and collections that can hold themselves (<see cref="Reader.EnterStruct"/>,
        /// <see cref="Writer.EnterStruct"/>), which the depth of class bodies adds to.</summary>
        public int Structs;

        // The lowest address the runtime called sufficient, or all ones: before the first, and always without a JIT
        // (Asks). It stays true for the life of the thread, and contexts are cached per thread: only a body deeper
        // than any before asks the runtime again.
        private nuint _proven = ~(nuint)0;

        /// <summary>
        /// Whether the runtime calls the stack sufficient here. Only for methods that are never inlined.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool StackLeft()
        {
            nuint at = Here();
            return Proven(at) || Asks(at, 0);
        }

        /// <summary>Whether the runtime has called a stack this deep sufficient.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        protected bool Proven(nuint at) => at >= _proven;

        /// <summary>
        /// Asks the runtime about the stack, now at <paramref name="at"/>. Where it says no, up to
        /// <paramref name="below"/> bytes below the last address it accepted still pass.
        /// </summary>
        /// <remarks>
        /// Without a JIT code may run interpreted, with its frames on a stack of the interpreter's own (Mono's grows
        /// up): an address then says nothing about the levels below it. So nothing is remembered there: every level
        /// asks, and none goes below the runtime's own line.
        /// </remarks>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        protected bool Asks(nuint at, nuint below) =>
            RuntimeFeature.IsDynamicCodeCompiled ? Prove(at, below) : NinoDepth.StackLeft();

        [MethodImpl(MethodImplOptions.NoInlining)]
        private bool Prove(nuint at, nuint below)
        {
            // A context rented for this question may know the answer, and a proven address never moves up again.
            if (Proven(at))
                return true;
            if (NinoDepth.StackLeft())
            {
                _proven = at;
                return true;
            }

            return _proven != ~(nuint)0 && _proven - at <= below;
        }

        /// <summary>
        /// Where the stack is: the address of a local of the caller, which must never be inlined itself (a method with
        /// a local whose address is taken makes no tail calls, so each level would keep a frame more).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        protected static unsafe nuint Here()
        {
            byte here;
            return (nuint)(&here);
        }

        /// <summary>
        /// Whether a class body that cannot be deferred may open below <paramref name="depth"/> open ones where one that
        /// can would be: up to <see cref="NinoSettings.MaxDepth"/>, <see cref="Structs"/> counted, and where the stack
        /// has room (this many bodies of a large type take more than a small one has). By value, so that the reader's or
        /// writer's address reaches no call.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static bool Allows(NinoCallContext context, int depth) =>
            depth + (context?.Structs ?? 0) < NinoLimits.MaxDepth && NinoDepth.StackLeft();

        /// <summary>Hands <see cref="Deferrals"/> back to their cache.</summary>
        protected void ReturnDeferrals()
        {
            if (Deferrals == null)
                return;
            NinoDeferrals.Return(Deferrals);
            Deferrals = null;
        }
    }

    /// <summary>
    /// What a <see cref="Reader"/> and the readers made from it share beyond their position: the back references
    /// and the deferred bodies of one deserialization call. Rented on first use (one cached instance per thread),
    /// so calls that track nothing and open fewer than <see cref="NinoDepth.Checked"/> bodies touch nothing.
    /// </summary>
    internal sealed class NinoReadContext : NinoCallContext
    {
        [ThreadStatic] private static NinoReadContext t_cached;

        public NinoReferenceReadTable Refs;

        public static NinoReadContext Rent() => NinoThreadCache.Take(ref t_cached) ?? new NinoReadContext();

        /// <summary>
        /// Whether a class body may open on the stack as it is now, below <paramref name="depth"/> open ones
        /// (<see cref="Reader.IsDeep(int)"/>): the context to go on with, <paramref name="context"/> or one rented to
        /// keep the answer, or null if the body is too deep. By value, so that the reader's address reaches no call.
        /// </summary>
        /// <remarks>Answers from what is proven, without a register to save; the rest is <see cref="Ask"/>'s.</remarks>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static NinoReadContext InPlace(NinoReadContext context, int depth)
        {
            nuint at = Here();
            return context != null && context.Proven(at) && depth < NinoDepth.Inline
                ? context
                : Ask(context, depth, at);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static NinoReadContext Ask(NinoReadContext context, int depth, nuint at)
        {
            if (depth >= NinoDepth.Inline)
                return null;
            context ??= Rent();
            return context.Asks(at, NinoDepth.BelowLine) ? context : null;
        }

        public static void Return(NinoReadContext context)
        {
            context.ReturnDeferrals();
            context.Structs = 0;

            if (context.Refs != null)
            {
                NinoReferenceReadTable.Return(context.Refs);
                context.Refs = null;
            }

            t_cached = context;
        }
    }

    /// <summary>
    /// What a <see cref="Writer"/> keeps beyond its buffer and position: the back references and the deferred
    /// bodies of one serialization call. Rented on first use (one cached instance per thread), so calls that track
    /// nothing and open fewer than <see cref="NinoDepth.Checked"/> bodies touch nothing.
    /// </summary>
    internal sealed class NinoWriteContext : NinoCallContext
    {
        [ThreadStatic] private static NinoWriteContext t_cached;

        public NinoReferenceWriteTable Refs;

        public static NinoWriteContext Rent() => NinoThreadCache.Take(ref t_cached) ?? new NinoWriteContext();

        /// <summary>As <see cref="NinoReadContext.InPlace"/>, for <see cref="Writer.IsDeep(int)"/>.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static NinoWriteContext InPlace(NinoWriteContext context, int depth)
        {
            nuint at = Here();
            return context != null && context.Proven(at) && depth < NinoDepth.Inline
                ? context
                : Ask(context, depth, at);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static NinoWriteContext Ask(NinoWriteContext context, int depth, nuint at)
        {
            if (depth >= NinoDepth.Inline)
                return null;
            context ??= Rent();
            return context.Asks(at, NinoDepth.BelowLine) ? context : null;
        }

        public static void Return(NinoWriteContext context)
        {
            context.ReturnDeferrals();
            context.Structs = 0;

            if (context.Refs != null)
            {
                NinoReferenceWriteTable.Return(context.Refs);
                context.Refs = null;
            }

            t_cached = context;
        }
    }
}
