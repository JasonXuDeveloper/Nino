using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core.CompilerServices;
using Nino.Core.Internal;

namespace Nino.Core
{
    /// <summary>
    /// Where reuse deserialization sends an instance it drops: the handler registered for the declared type
    /// <typeparamref name="T"/> (<see cref="NinoSettings.SetRecycler{T}"/>), else <c>ReturnToPool()</c> for an
    /// <see cref="INinoPooled"/> instance (a <see cref="NinoPooledAttribute"/> type, or a pooled collection implementing
    /// the interface itself), else nowhere (the garbage collector takes it).
    /// <para>
    /// Formatters do not call <see cref="Recycle"/> to decide ownership themselves: they go through the primitives
    /// of <see cref="NinoRecycler"/>, which state the ownership rule once.
    /// </para>
    /// <para>
    /// The handler lives in this generic class rather than in <see cref="NinoSettings"/> because it is read on every
    /// recycle: a static field of a generic class is one load per closed type, with no dictionary lookup. Only
    /// register a handler for objects that are exclusively owned by the deserialized object graph.
    /// </para>
    /// </summary>
    /// <typeparam name="T">The declared type of the discarded value</typeparam>
    public static class NinoRecycler<T>
    {
        /// <summary>Set through <see cref="NinoSettings.SetRecycler{T}"/>.</summary>
        internal static Action<T> Handler;

        // Whether every T is pooled (a [NinoPooled] type, a user collection implementing INinoPooled).
        private static readonly bool IsPooled = !typeof(T).IsValueType && typeof(INinoPooled).IsAssignableFrom(typeof(T));

        // Whether a T can be a pooled instance: sealed types (string...) that are not pooled never are.
        private static readonly bool MayBePooled = IsPooled || (!typeof(T).IsValueType && !typeof(T).IsSealed);

        /// <summary>
        /// Whether <see cref="Recycle"/> may do anything for <typeparamref name="T"/>: a handler is registered,
        /// <typeparamref name="T"/> implements <see cref="INinoPooled"/>, or the value may be a pooled instance and
        /// pooled instances exist. Collections skip walking dropped elements otherwise.
        /// </summary>
        public static bool MayRecycle
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => Handler != null || IsPooled || (MayBePooled && NinoRecycler.PoolsInUse);
        }

        /// <summary>
        /// Sends a dropped <paramref name="value"/> to the registered handler, or back to its pool. Null values are
        /// ignored. Call it once per dropped instance, and only for an instance nothing else took over (see
        /// <see cref="NinoRecycler"/>).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Recycle(T value)
        {
            if (!NinoUnsafe.IsNull(value))
                RecycleCore(value);
        }

        // Out of line: dropped instances are rare, and the code inlined at every slot that may drop one would use
        // up the JIT's inlining budget of the method it is inlined into.
        // Discard calls it directly: it has tested the value for null once already.
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void RecycleCore(T value)
        {
            var handler = Handler;
            if (handler != null)
            {
                handler(value);
                return;
            }

            if (MayBePooled && value is INinoPooled pooled)
                pooled.ReturnToPool();
        }
    }

    /// <summary>
    /// The ownership rules of reuse deserialization, in one place. A formatter's <c>Deserialize(ref T value, ...)</c>
    /// owns the instance in <c>value</c> and must end in exactly one of these states for it:
    /// <list type="number">
    /// <item><b>Reused</b>: populated in place and left in the slot. Nothing to recycle.</item>
    /// <item><b>Handed on</b> (<see cref="Reuse{TDeclared,TConcrete}"/>): an interface or base-typed slot is read by
    /// the formatter of a concrete type. If the instance is of that type it is passed on and that formatter owns it
    /// (it reuses or drops it, by these same rules); otherwise it is recycled here, once, before reading.</item>
    /// <item><b>Replaced</b> (<see cref="Replace{T}"/>): a new instance takes the slot (re-created types, tuples,
    /// reallocated arrays); the old one is recycled once, after the new one exists.</item>
    /// <item><b>Discarded</b> (<see cref="Discard{T}"/>): the data holds null; the slot is cleared and the old
    /// instance recycled once.</item>
    /// </list>
    /// Elements a collection drops (it shrinks, it is cleared and refilled, a dictionary key disappears) are each
    /// recycled once as the element type, by the collection formatter, through the <c>DiscardAll</c> and
    /// <c>DrainAndDiscard</c> helpers; an element composed of items (a dictionary's or a list's pairs, a priority
    /// queue's element and priority, a value tuple) recycles each item once instead, composed by its formatter.
    /// An instance read as a back reference (<see cref="Reader.ReadReference{T}"/>) replaces the slot without
    /// recycling: it may still be referenced elsewhere in the graph. Recycling means
    /// <see cref="NinoRecycler{T}.Recycle"/> with the declared type of the slot (or element).
    /// </summary>
    public static class NinoRecycler
    {
        /// <summary>
        /// Set once any <see cref="NinoPool{T}"/> exists, or <see cref="NinoActivator{T}"/> creates a type implementing
        /// <see cref="INinoPooled"/> (a pooled user collection): from then on a dropped object of a non-sealed declared
        /// type may be a pooled instance, so collections walk the elements they drop. Not a setting: it only lets
        /// processes that pool nothing skip that walk.
        /// </summary>
        internal static bool PoolsInUse;

        // A value type has no pooled instance. Skip its recycler statics until a value handler has been registered.
        internal static volatile bool ValueHandlersInUse;

        /// <summary>
        /// Discard: the data holds null. Clears <paramref name="value"/> and recycles the instance it held (if any).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Discard<T>(ref T value)
        {
            // Leave a fresh reference slot visible to the JIT as a known null, without passing it by address.
            if (typeof(T).IsValueType ? NinoUnsafe.IsNull(value) : value == null)
                return;

            var old = value;
            value = default;
            NinoRecycler<T>.RecycleCore(old);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void DiscardReference<T>(ref T value) where T : class
        {
            var old = value;
            if (old == null)
                return;
            value = null;
            NinoRecycler<T>.RecycleCore(old);
        }

        /// <summary>
        /// <see cref="Discard{T}"/> of a nullable value, for the raw nullable reads (Reader.ReadNullableRaw): set to
        /// null as a whole, the value held passed to a recycler of <c>T?</c> (a value type's only one) when one is set,
        /// copied only then, and its <c>HasValue</c> read out of line. Why: a <c>HasValue</c> read where the value is a
        /// local made the JIT split the <c>T?</c> into its fields and join them through the stack to return it (a
        /// store-forwarding stall per read of <c>SimpleStruct?</c>), and a copy taken before the test loaded every
        /// null member's old value.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void DiscardNullable<T>(ref T? value) where T : struct
        {
            if (NinoRecycler<T?>.Handler != null)
            {
                // Cleared before the call: a slot needed after it is stored to the stack by every value a loop reads.
                T? old = value;
                value = null;
                RecycleNullable(old);
                return;
            }

            value = null;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void RecycleNullable<T>(T? old) where T : struct
        {
            if (old.HasValue)
                NinoRecycler<T?>.Recycle(old);
        }

        /// <summary>
        /// Replace: stores <paramref name="replacement"/> in <paramref name="value"/> and recycles the instance it
        /// held, unless it is the same one.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Replace<T>(ref T value, T replacement) where T : class
        {
            var old = value;
            value = replacement;
            if (old != null)
                Replaced(old, replacement);
        }

        // Out of line: a slot is mostly empty when a new instance takes it, and with the recycle inline the JIT did not
        // inline Replace into a large read (a Lazy<string> read called it, and kept the slot in memory).
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Replaced<T>(T old, T replacement) where T : class
        {
            if (!ReferenceEquals(old, replacement))
                NinoRecycler<T>.Recycle(old);
        }

        /// <summary>
        /// Reuse or recycle: takes the instance out of a <typeparamref name="TDeclared"/> slot for a formatter that
        /// reads a <typeparamref name="TConcrete"/>. Returns it when it is a <typeparamref name="TConcrete"/> (pass it
        /// to that formatter, which now owns it); otherwise recycles it as <typeparamref name="TDeclared"/>, clears
        /// the slot and returns null. Either way the caller must not recycle the old instance again.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static TConcrete Reuse<TDeclared, TConcrete>(ref TDeclared value)
            where TDeclared : class
            where TConcrete : class
        {
            var old = value;
            if (old == null)
                return null;
            if (old is TConcrete concrete)
                return concrete;
            value = null;
            NinoRecycler<TDeclared>.Recycle(old);
            return null;
        }

        /// <summary>
        /// Reuse or recycle by exact runtime type, for polymorphic slots: keeps the instance when its type is
        /// <paramref name="type"/> (the body formatter that reads it then owns it), otherwise recycles it and clears
        /// the slot.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void ReuseExact<T>(ref T value, Type type) where T : class
        {
            var old = value;
            if (old == null || old.GetType() == type)
                return;
            value = null;
            NinoRecycler<T>.Recycle(old);
        }

        /// <summary>
        /// Whether a dropped <typeparamref name="T"/> may recycle anything (<see cref="NinoRecycler{T}.MayRecycle"/>),
        /// its items included where <typeparamref name="TFormatter"/> composes it of items (a pair, a value tuple,
        /// <see cref="INinoFormatter.RecyclesItems"/>): what a collection asks before it walks the elements it drops.
        /// A composite object (a <c>Tuple</c>) is asked only as itself, which is not sealed and so may recycle once a
        /// pool exists or a handler for it is set: its items' tests stay out of every collection of classes, whose code
        /// is shared (asked out of line, a call compiled into every list of classes' read, asm.py).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool MayRecycle<T, TFormatter>() where TFormatter : struct, INinoFormatter<T> =>
            NinoRecycler<T>.MayRecycle ||
            typeof(T).IsValueType && NinoKind<TFormatter>.RecyclesItems && ItemsMayRecycle<T, TFormatter>();

        // Out of line: inlined, a composite's items' tests and the walk took the budget of the read around them (asm.py:
        // a List<(int, long)>'s read 1,196 to 1,678 bytes, 4 to 10 stack accesses).
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool ItemsMayRecycle<T, TFormatter>() where TFormatter : struct, INinoFormatter<T> =>
            default(TFormatter).ItemsMayRecycle;

        /// <summary>
        /// Recycles a dropped <paramref name="value"/> once: as <typeparamref name="T"/>
        /// (<see cref="NinoRecycler{T}.Recycle"/>), or, for a value composed of items without a handler of its own,
        /// each item as its own type (a <c>KeyValuePair</c>'s key and value, a value tuple's items, a <c>Tuple</c>'s
        /// items: a tuple object no pool takes is left to the collector, its items recycled).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void Recycle<T, TFormatter>(T value) where TFormatter : struct, INinoFormatter<T>
        {
            if (NinoKind<TFormatter>.RecyclesItems && NinoRecycler<T>.Handler == null)
            {
                if (typeof(T).IsValueType)
                    default(TFormatter).RecycleItems(in value);
                else
                    RecycleObject<T, TFormatter>(value);
            }
            else
                NinoRecycler<T>.Recycle(value);
        }

        // Out of line, as the recycler's own: a composite object (a Tuple) taken back by its pool owns its items there;
        // otherwise its items are recycled, each once.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void RecycleObject<T, TFormatter>(T value) where TFormatter : struct, INinoFormatter<T>
        {
            if (value == null)
                return;
            if (value is INinoPooled pooled)
                pooled.ReturnToPool();
            else
                default(TFormatter).RecycleItems(in value);
        }

        /// <summary>
        /// <see cref="Replace{T}"/> of a value composed of items (a <c>Tuple</c>): the old one recycled as
        /// <see cref="Recycle{T,TFormatter}"/> recycles it, its items with it.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void Replace<T, TFormatter>(ref T value, T replacement)
            where T : class
            where TFormatter : struct, INinoFormatter<T>
        {
            var old = value;
            value = replacement;
            if (old != null)
                Replaced<T, TFormatter>(old, replacement);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Replaced<T, TFormatter>(T old, T replacement)
            where T : class
            where TFormatter : struct, INinoFormatter<T>
        {
            if (!ReferenceEquals(old, replacement))
                Recycle<T, TFormatter>(old);
        }

        /// <summary><see cref="Discard{T}"/> of a value composed of items (a <c>Tuple</c>), as
        /// <see cref="Replace{T,TFormatter}"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void Discard<T, TFormatter>(ref T value)
            where T : class
            where TFormatter : struct, INinoFormatter<T>
        {
            var old = value;
            if (old == null)
                return;
            value = null;
            Replaced<T, TFormatter>(old, null);
        }

        /// <summary>Discards elements a collection drops (the tail it shrinks by): each is recycled once.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void DiscardAll<T, TFormatter>(ReadOnlySpan<T> values) where TFormatter : struct, INinoFormatter<T>
        {
            if (MayRecycle<T, TFormatter>())
                DiscardEach<T, TFormatter>(values);
        }

        // The walk out of line, as ItemsMayRecycle: rare, and a composite's recycle inlined per item.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void DiscardEach<T, TFormatter>(ReadOnlySpan<T> values) where TFormatter : struct, INinoFormatter<T>
        {
            // By reference, as in NinoElements.WriteOnLocal.
            ref T item = ref MemoryMarshal.GetReference(values);
            for (int left = values.Length; left > 0; left--, item = ref Unsafe.Add(ref item, 1))
                Recycle<T, TFormatter>(item);
        }

        /// <summary>
        /// Discards the elements of a collection that is about to be cleared and refilled: each is recycled once (a
        /// dictionary's pairs, a priority queue's element and priority pairs, each item once). The caller clears the
        /// collection.
        /// </summary>
        internal static void DiscardAll<T, TFormatter>(IEnumerable<T> items) where TFormatter : struct, INinoFormatter<T>
        {
            if (!MayRecycle<T, TFormatter>())
                return;

            foreach (var item in items)
                Recycle<T, TFormatter>(item);
        }

        /// <summary>
        /// Discards the existing elements (<paramref name="count"/>) of a collection about to be refilled, also of a
        /// created instance (a factory may hand out a pooled one that is not empty); true when there were any, for
        /// the caller to clear it.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool DiscardAll<T, TFormatter>(IEnumerable<T> items, int count)
            where TFormatter : struct, INinoFormatter<T>
        {
            if (count == 0)
                return false;
            DiscardAll<T, TFormatter>(items);
            return true;
        }

        /// <summary>Empties a producer/consumer collection, recycling each element once.</summary>
        internal static void DrainAndDiscard<T, TFormatter>(IProducerConsumerCollection<T> items)
            where TFormatter : struct, INinoFormatter<T>
        {
            bool recycle = MayRecycle<T, TFormatter>();
            while (items.TryTake(out var item))
            {
                if (recycle)
                    Recycle<T, TFormatter>(item);
            }
        }
    }
}
