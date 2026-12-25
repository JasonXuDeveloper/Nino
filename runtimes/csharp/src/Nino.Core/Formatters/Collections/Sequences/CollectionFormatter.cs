using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
#if NET8_0_OR_GREATER
using System.Collections.Specialized;
#endif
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
                if (CollectionViews.ObservableEvents<T>.Usable && TryRefillObservable(ref reader, ref value))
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
            if (value != null)
            {
                var type = value.GetType();
#if NET8_0_OR_GREATER
                if (type == typeof(ObservableCollection<T>))
                    return CollectionViews.ObservableEvents<T>.Usable && TryRefillObservable(ref reader, ref value);
#endif
                if (!CollectionViews.Collection || type != typeof(Collection<T>) ||
                    (list = CollectionFields.List(Unsafe.As<Collection<T>>(value))) == null)
                    return false;
            }

            default(ListFormatter<List<T>, T, TFormatter>).Deserialize(ref reader, ref list);
            if (list == null)
                value = null;
            else if (value == null)
                value = Unsafe.As<TCollection>(new Collection<T>(list));
            return true;
        }

#if NET8_0_OR_GREATER
        // These built-in readers have no user callbacks of their own. A registered recycler still can.
        private static readonly bool CallbackFreeObservableReader =
            typeof(TFormatter) == typeof(StringFormatter) || typeof(TFormatter) == typeof(Utf8StringFormatter) ||
            typeof(TFormatter).IsGenericType && typeof(TFormatter).GetGenericTypeDefinition() is { } raw &&
            (raw == typeof(UnmanagedFormatter<>) || raw == typeof(RawValueFormatter<>));

        private static readonly NotifyCollectionChangedEventHandler ObservableReadGuards = CreateObservableReadGuards();

        private static NotifyCollectionChangedEventHandler CreateObservableReadGuards()
        {
            NotifyCollectionChangedEventHandler guard = (_, _) => { };
            return guard + guard;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool TryRefillObservable(ref Reader reader, ref TCollection value)
        {
            if (value.GetType() != typeof(ObservableCollection<T>))
                return false;

            var observable = Unsafe.As<ObservableCollection<T>>(value);
            var list = CollectionFields.List(observable);
            if (list == null)
                return false;

            CollectionViews.ObservableEvents<T>.CheckReentrancy(observable);
            if (!reader.TryReadLengthOrDiscard(ref value, NinoElements.MinWireSize<T, TFormatter>(), out int length))
                return true;

            // A finally, not a catch that rethrows (see NinoCollections.ReadRented): on .NET 10 every rethrow keeps
            // about 6 KB of stack until the last one is caught, so a failure inside collections nested 200 deep
            // needed more than 1 MB on its way out.
            Exception failure = null;
            bool read = false;
            try
            {
                if (CallbackFreeObservableReader && !NinoRecycler.MayRecycle<T, TFormatter>())
                    ListFormatter<List<T>, T, TFormatter>.ReadElements(ref reader, ref list, length, plain: true);
                else
                    RefillObservableWithCallbacks(ref reader, observable, ref list, length);
                read = true;
            }
            catch (Exception e) when (Remember(e, out failure))
            {
                // Never entered.
            }
            finally
            {
                if (!read)
                    NotifyRejectedRefill(observable, failure);
            }

            NotifyObservableRefill(observable);
            return true;
        }

        // A filter that lets every exception pass.
        private static bool Remember(Exception exception, out Exception failure)
        {
            failure = exception;
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void NotifyRejectedRefill(ObservableCollection<T> observable, Exception failure)
        {
            // A list refill can have changed its contents before an element read fails.
            try
            {
                NotifyObservableRefill(observable);
            }
            catch (Exception notificationFailure)
            {
                failure.Data[nameof(CollectionViews.ObservableEvents<T>.Notify)] = notificationFailure;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void RefillObservableWithCallbacks(ref Reader reader, ObservableCollection<T> observable,
            ref List<T> list, int length)
        {
            // List refill can hold a span across callbacks. Two private handlers make the collection's
            // own reentrancy check reject a mutation even if user code changes the real subscriptions.
            observable.CollectionChanged += ObservableReadGuards;
            try
            {
                using var blocked = CollectionViews.ObservableEvents<T>.BlockReentrancy(observable);
                ListFormatter<List<T>, T, TFormatter>.ReadElements(ref reader, ref list, length, plain: true);
            }
            finally
            {
                observable.CollectionChanged -= ObservableReadGuards;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void NotifyObservableRefill(ObservableCollection<T> observable)
        {
            if (!CollectionViews.ObservableEvents<T>.IsUnsubscribed(observable))
                CollectionViews.ObservableEvents<T>.Notify(observable);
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
