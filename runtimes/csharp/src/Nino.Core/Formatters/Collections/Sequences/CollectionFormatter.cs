using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core.CompilerServices;
using Nino.Core.Internal;

namespace Nino.Core
{
    /// <summary>
    /// Any <c>ICollection&lt;T&gt;</c> Nino can create (<c>SortedSet&lt;T&gt;</c>,
    /// <c>LinkedList&lt;T&gt;</c>, <c>ObservableCollection&lt;T&gt;</c>, user collections...): count (-1 = null),
    /// then the elements in enumeration order. An existing collection is cleared and refilled.
    /// </summary>
    public struct CollectionFormatter<[NinoCreated] TCollection, T, TFormatter> : INinoFormatter<TCollection>
        where TCollection : class, ICollection<T>
        where TFormatter : struct, INinoFormatter<T>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Serialize(TCollection value, ref Writer writer)
        {
            if (writer.TryWriteNullLength(value))
                return;

            if (BclCollections<T, TFormatter>.TryWrite(value, ref writer))
                return;

            NinoCollections.WriteEnumerable<T, TFormatter>(value, ref writer);
        }

        public void Deserialize(ref Reader reader, ref TCollection value)
        {
            if (typeof(TCollection) == typeof(Collection<T>) && TryReadThroughList(ref reader, ref value))
                return;

            if (typeof(TCollection) == typeof(ObservableCollection<T>))
            {
                if (value == null)
                {
                    ReadObservable(ref reader, ref value);
                    return;
                }
#if NET8_0_OR_GREATER
                // An element formatter or recycler that calls user code can subscribe during the read.
                if ((NinoKind.Of<T, TFormatter>() == NinoElementKind.Raw || NinoKind<TFormatter>.Strings) &&
                    !NinoRecycler.MayRecycle<T, TFormatter>() && CollectionViews.ObservableEvents<T>.Usable &&
                    TryRefillObservable(ref reader, ref value))
                    return;
#endif
            }

            // Each element takes at least its fewest bytes (NinoElements.MinWireSize), which bounds what the
            // collection allocates ahead of them (NinoElements.Heavy).
            if (!reader.TryReadLengthOrDiscard(ref value, NinoElements.MinWireSize<T, TFormatter>(), out int length))
                return;

            var collection = value ??= NinoActivator<TCollection>.Create();

            if (collection.IsReadOnly)
                NinoThrow.ReadOnlyCollection(collection.GetType());
            if (NinoRecycler.DiscardAll<T, TFormatter>(collection, collection.Count))
                collection.Clear();

            if (BclCollections<T, TFormatter>.TryRead(collection, length, ref reader))
                return;

            // A chunk at a time where the run's read loop moves several, then added.
            NinoCollections.AddAll<TCollection, T, TFormatter, Adder>(collection, length, ref reader);
        }

        /// <summary>
        /// A <c>Collection&lt;T&gt;</c> (the type itself, which adds nothing to its list on the way in) read through
        /// the <c>List&lt;T&gt;</c> it wraps, as a list is: the same bytes, the elements as one block where they have
        /// one, where <c>Add</c> inserts each through a virtual call (1,000 <c>int</c> into a new one: 468 ns
        /// against 3,934, local). A new one is made around the list read; an existing one keeps its list, refilled.
        /// Null where the data holds none. A subclass (a user's) is filled through its own <c>Add</c>, which it may
        /// override; a new <c>ObservableCollection</c> is <see cref="ReadObservable"/>.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool TryReadThroughList(ref Reader reader, ref TCollection value)
        {
            List<T> list = null;
            if (value != null &&
                (!CollectionViews.Collection || value.GetType() != typeof(Collection<T>) ||
                 (list = CollectionFields.List(Unsafe.As<Collection<T>>(value))) == null))
                return false;

            default(ListFormatter<List<T>, T, TFormatter>).Deserialize(ref reader, ref list);
            if (list == null)
                value = null;
            else if (value == null)
                value = Unsafe.As<TCollection>(new Collection<T>(list));
            return true;
        }

#if NET8_0_OR_GREATER
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool TryRefillObservable(ref Reader reader, ref TCollection value)
        {
            if (value.GetType() != typeof(ObservableCollection<T>) ||
                !CollectionViews.ObservableEvents<T>.IsUnsubscribed(value))
                return false;

            var list = CollectionFields.List(Unsafe.As<ObservableCollection<T>>(value));
            if (list == null)
                return false;

            if (reader.TryReadLengthOrDiscard(ref value, NinoElements.MinWireSize<T, TFormatter>(), out int length))
                ListFormatter<List<T>, T, TFormatter>.ReadElements(ref reader, ref list, length, plain: true);
            return true;
        }
#endif

        /// <summary>
        /// A new <c>ObservableCollection&lt;T&gt;</c>: the elements read as a <c>List&lt;T&gt;</c> (one block where they
        /// have one), into the list it wraps (<see cref="CollectionViews"/>), else into one it is made from (which
        /// copies it). Filled through
        /// <c>Add</c>, each element raised a change event, through a virtual call: 1,000 ints in 50,665 ns against
        /// LuminPack's 488 (LuminPack's matrix, local, #305).
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ReadObservable(ref Reader reader, ref TCollection value)
        {
            if (CollectionViews.ObservableCollection)
            {
                // Its own list read into in place (no one listens to a new one yet): no copy.
                var observable = new ObservableCollection<T>();
                var inner = CollectionFields.List(observable);
                if (inner != null)
                {
                    default(ListFormatter<List<T>, T, TFormatter>).Deserialize(ref reader, ref inner);
                    if (inner != null)
                        value = Unsafe.As<TCollection>(observable);
                    return;
                }
            }

            List<T> list = null;
            default(ListFormatter<List<T>, T, TFormatter>).Deserialize(ref reader, ref list);
            if (list != null)
                value = Unsafe.As<TCollection>(new ObservableCollection<T>(list));
        }

        private struct Adder : INinoAdder<TCollection, T>
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Add(TCollection target, T item) => target.Add(item);
        }
    }
}
