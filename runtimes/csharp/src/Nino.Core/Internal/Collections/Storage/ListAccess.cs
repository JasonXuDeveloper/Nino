using System;
using System.Buffers;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;
using Nino.Core.CompilerServices;
#if NET8_0_OR_GREATER
using System.Runtime.InteropServices;
#endif

namespace Nino.Core.Internal
{
    /// <summary>
    /// The elements of a <see cref="List{T}"/> as a span: <see cref="CollectionsMarshal"/> on .NET 8 and later, its
    /// fields where <see cref="CollectionViews.List"/> found them, otherwise copies through the public API.
    /// </summary>
    internal static class ListAccess
    {
        private static class ListType<TList, T> where TList : List<T>
        {
            internal static readonly bool IsPlainList = typeof(TList) == typeof(List<T>);
        }

        /// <summary>
        /// Whether spans of a list are its own backing array: then <see cref="Open{T}"/> hands out no buffer to
        /// <see cref="Close{T}"/>. A constant on .NET 8 and later.
        /// </summary>
        public static bool Direct
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
#if NET8_0_OR_GREATER
            get => true;
#else
            get => CollectionViews.List;
#endif
        }

        /// <summary>
        /// A new, empty <typeparamref name="TList"/> (through <see cref="NinoActivator{T}"/>); a plain
        /// <see cref="List{T}"/> gets <paramref name="capacity"/>.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static TList Create<TList, T>(int capacity) where TList : List<T> =>
            Create<TList, T>(capacity, ListType<TList, T>.IsPlainList);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static TList Create<TList, T>(int capacity, bool plain) where TList : List<T>
        {
#if !NET8_0_OR_GREATER
            // IL2CPP runs this build only (NinoElementLayouts).
            if (plain && !RuntimeHelpers.IsReferenceOrContainsReferences<T>() &&
                !RuntimeFeature.IsDynamicCodeSupported && NinoReflection.IsIl2Cpp && NinoElementLayouts<T>.Oversized &&
                CollectionViews.List && capacity > 0)
            {
                // A List<T>'s own array would be too small for compiled code on IL2CPP (NinoElementLayouts).
                var list = new List<T>();
                CollectionFields.Items(list) = NinoUnsafe.NewArray<T>(capacity, false);
                return (TList)list;
            }
#endif

            return plain ? Unsafe.As<TList>(new List<T>(capacity)) : NinoActivator<TList>.Create();
        }

        /// <summary>
        /// A new <typeparamref name="TList"/> that the caller fills with <paramref name="count"/> elements (not
        /// negative), overwriting each one; it has them already when <see cref="Direct"/>, otherwise the caller adds
        /// them through <see cref="Open{T}"/>. A plain <see cref="List{T}"/> whose fields are known gets a backing
        /// array of exactly that length, allocated uninitialized when it is large and <paramref name="uninitialized"/>
        /// (<see cref="NinoUnsafe.NewArray{T}"/>, <see cref="NinoElements.CopiedWhole{T, TFormatter}"/>).
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static TList CreateOverwritten<TList, T>(int count, bool uninitialized) where TList : List<T> =>
            CreateOverwritten<TList, T>(count, uninitialized, ListType<TList, T>.IsPlainList);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static TList CreateOverwritten<TList, T>(int count, bool uninitialized, bool plain) where TList : List<T>
        {
            if (plain && CollectionViews.List)
            {
                if (count == 0)
                    return Unsafe.As<TList>(new List<T>());
#if NET8_0_OR_GREATER
                var created = uninitialized ? new List<T>() : new List<T>(count);
                if (uninitialized)
                    CollectionFields.Items(created) = NinoUnsafe.NewArray<T>(count, true);
#else
                var created = new List<T>();
                CollectionFields.Items(created) = NinoUnsafe.NewArray<T>(count, uninitialized);
#endif
                CollectionFields.Size(created) = count;
                return Unsafe.As<TList>(created);
            }

            var list = Create<TList, T>(count, plain);
            if (Direct)
                Open(list, count, overwritten: true, out _);
            return list;
        }

        /// <summary>
        /// The elements of the list or the array <paramref name="items"/> is, or that the runtime's own wrappers lie
        /// around, and the list (null: an array). Each by its exact type: one derived from it may enumerate anything.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryUnwrap<T>(object items, out ReadOnlySpan<T> span, out List<T> list)
        {
            while (CollectionViews.Collection && CollectionViews.List && items != null)
            {
                if (items.GetType() == typeof(List<T>))
                {
                    list = Unsafe.As<List<T>>(items);
                    span = AsSpan(list);
                    return true;
                }

                if (items.GetType() == typeof(T[]))
                {
                    list = null;
                    span = Unsafe.As<T[]>(items);
                    return true;
                }

                if (items.GetType() != typeof(ReadOnlyCollection<T>) && items.GetType() != typeof(Collection<T>) &&
                    items.GetType() != typeof(ObservableCollection<T>) &&
                    items.GetType() != typeof(ReadOnlyObservableCollection<T>))
                    break;
                items = CollectionFields.Wrapped(items);
            }

            list = null;
            span = default;
            return false;
        }

        /// <summary>The list's elements as a span (a copy unless <see cref="Direct"/>), to read.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ReadOnlySpan<T> AsSpan<T>(List<T> list)
        {
#if NET8_0_OR_GREATER
            return CollectionsMarshal.AsSpan(list);
#else
            if (!CollectionViews.List)
                return list.ToArray();
            return new ReadOnlySpan<T>(CollectionFields.Items(list), 0, CollectionFields.Size(list));
#endif
        }

        /// <summary>
        /// The first <paramref name="count"/> elements of a list (a copy unless <see cref="Direct"/>), to write, for
        /// <see cref="Close{T}"/> to make them its contents. Elements it already has are kept in place for the caller
        /// to reuse; new slots are default, unless <paramref name="overwritten"/>: the caller writes every element.
        /// <para>
        /// Slots past the count of a list of references are already default: every <see cref="List{T}"/> (CoreCLR,
        /// .NET Framework, Mono, IL2CPP) clears them when it removes elements, so the garbage collector does not keep
        /// what they referenced, and a grown backing array is new. Only unmanaged slots can hold stale values.
        /// </para>
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Span<T> Open<T>(List<T> list, int count, bool overwritten, out T[] buffer)
        {
            buffer = null;
#if NET8_0_OR_GREATER
            int old = list.Count;
            CollectionsMarshal.SetCount(list, count);
            var span = CollectionsMarshal.AsSpan(list);
            if (count > old && !overwritten && !RuntimeHelpers.IsReferenceOrContainsReferences<T>())
                span.Slice(old).Clear();
            return span;
#else
            if (!CollectionViews.List)
                return OpenCopy(list, count, out buffer);
            if (list.Capacity < count)
                list.Capacity = count;
            var items = CollectionFields.Items(list);
            ref int size = ref CollectionFields.Size(list);
            if (count < size && RuntimeHelpers.IsReferenceOrContainsReferences<T>())
                Array.Clear(items, count, size - count);
            else if (count > size && !overwritten && !RuntimeHelpers.IsReferenceOrContainsReferences<T>())
                Array.Clear(items, size, count - size);
            size = count;
            return new Span<T>(items, 0, count);
#endif
        }

        /// <summary>
        /// Makes the span <see cref="Open{T}"/> returned the list's contents, when it was a copy (a no-op when
        /// <see cref="Direct"/>).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Close<T>(List<T> list, int count, T[] buffer)
        {
            if (buffer != null)
                CloseCopy(list, count, buffer);
        }

        /// <summary>
        /// Sets the count of a list of unmanaged <typeparamref name="T"/> that the caller then overwrites entirely, and
        /// returns a reference to its first element; only when <see cref="Direct"/>. No span: its bounds check (the
        /// count against the backing array, which SetCount just sized) keeps the count live in a second register
        /// through the list's allocation.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ref T SetCountOverwritten<T>(List<T> list, int count)
        {
#if NET8_0_OR_GREATER
            CollectionsMarshal.SetCount(list, count);
            return ref CollectionViews.List
                ? ref NinoUnsafe.GetArrayDataReference(CollectionFields.Items(list))
                : ref MemoryMarshal.GetReference(CollectionsMarshal.AsSpan(list));
#else
            if (list.Capacity < count)
                list.Capacity = count;
            CollectionFields.Size(list) = count;
            return ref NinoUnsafe.GetArrayDataReference(CollectionFields.Items(list));
#endif
        }

#if NET8_0_OR_GREATER
        // A derived list can be factory-created with storage already in use.
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static ref T OpenCreatedReferences<TList, T>(scoped ref TList value, int count) where TList : List<T>
        {
            TList list = value = NinoActivator<TList>.Create();
            CollectionsMarshal.SetCount(list, count);
            return ref MemoryMarshal.GetReference(CollectionsMarshal.AsSpan(list));
        }
#endif

        /// <summary>
        /// The first element of <paramref name="list"/> (a new one when null) holding <paramref name="count"/>
        /// unmanaged elements that the caller then overwrites entirely; only when <see cref="Direct"/>. A new list's
        /// backing array comes straight from its field (no count to set again).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ref T OverwriteAll<TList, T>(ref TList list, int count, bool plain) where TList : List<T> =>
            ref list == null && CollectionViews.List
                ? ref NinoUnsafe.GetArrayDataReference(
                    CollectionFields.Items<T>(list = plain
                        ? CreateOverwritten<TList, T>(count, uninitialized: true, plain: true)
                        : CreateOverwritten<TList, T>(count, uninitialized: true)))
                : ref SetCountOverwritten(list ??= plain ? Create<TList, T>(count, plain: true) : Create<TList, T>(count),
                    count);

        private static Span<T> OpenCopy<T>(List<T> list, int count, out T[] buffer)
        {
            buffer = ArrayPool<T>.Shared.Rent(count);
            int kept = Math.Min(count, list.Count);
            list.CopyTo(0, buffer, 0, kept);
            Array.Clear(buffer, kept, count - kept);
            return new Span<T>(buffer, 0, count);
        }

        private static void CloseCopy<T>(List<T> list, int count, T[] buffer)
        {
            list.Clear();
#if NET8_0_OR_GREATER
            CollectionExtensions.AddRange(list, new ReadOnlySpan<T>(buffer, 0, count));
#else
            list.AddRange(new RentedItems<T>(buffer, count));
#endif
            NinoCollections.ReturnRented(buffer);
        }
    }
}
