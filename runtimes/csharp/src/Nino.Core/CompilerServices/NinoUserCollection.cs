using System;
using System.Buffers;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Nino.Core.Internal;

namespace Nino.Core.CompilerServices
{
    /// <summary>The generated access to a closed user collection.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public interface INinoCollectionAccess<TCollection>
    {
        void Write(TCollection value, ref Writer writer);
        void Read(ref TCollection value, int length, ref Reader reader);
    }

    /// <summary>How a collection takes a single element.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public interface INinoAdder<TCollection, T>
    {
        void Add(ref TCollection collection, T item);
    }

    /// <summary>The generated access to writable collection storage.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public interface INinoCollectionStorage<TCollection, T>
    {
        Span<T> GetSpan(ref TCollection collection, int sizeHint);
        void Advance(ref TCollection collection, int count);
        void Complete(ref TCollection collection);
        void Clear(ref TCollection collection);
    }

    /// <summary>Constructs a collection from the entire sequence after a successful read.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public interface INinoCollectionBuilder<TCollection, T>
    {
        TCollection Build(ReadOnlySpan<T> items);
    }

    /// <summary>The sequence wire format with generated access to a user collection.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public struct UserCollectionFormatter<TCollection, T, TFormatter, TAccess> : INinoFormatter<TCollection>
        where TFormatter : struct, INinoFormatter<T>
        where TAccess : struct, INinoCollectionAccess<TCollection>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Serialize(TCollection value, ref Writer writer)
        {
            if (!typeof(TCollection).IsValueType && NinoUnsafe.IsNull(value))
                writer.WriteLength(NinoWire.NullLength);
            else
                default(TAccess).Write(value, ref writer);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Deserialize(ref Reader reader, ref TCollection value)
        {
            if (!reader.TryReadLength(NinoElements.MinWireSize<T, TFormatter>(), out int length))
            {
                if (typeof(TCollection).IsValueType)
                    NinoThrow.InvalidLength(length);
                NinoRecycler.Discard(ref value);
                return;
            }

            default(TAccess).Read(ref value, length, ref reader);
        }
    }

    /// <summary>Shared storage operations used by generated collection accessors.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static class NinoCollectionOperations<T, TFormatter> where TFormatter : struct, INinoFormatter<T>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteSpan(ReadOnlySpan<T> items, ref Writer writer) =>
            NinoCollections.WriteSpan<T, TFormatter>(items, ref writer);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteList<TCollection>(TCollection items, ref Writer writer) where TCollection : List<T> =>
            NinoCollections.WriteSpan<T, TFormatter>(ListAccess.AsSpan<T>(items), ref writer);

        public static void WriteEnumerated<TEnumerator>(TEnumerator enumerator, int count, ref Writer writer)
            where TEnumerator : IEnumerator<T> =>
            WriteEnumerated<TEnumerator, NinoGathered.InterfaceEnumerator<T, TEnumerator>>(enumerator, count, ref writer);

        public static void WriteEnumerated<TEnumerator, TAccess>(TEnumerator enumerator, int count, ref Writer writer)
            where TAccess : struct, INinoEnumerator<T, TEnumerator>
        {
            var source = new NinoGathered.Enumerated<T, TEnumerator, TAccess>(enumerator);
            try
            {
                writer = NinoGather.Write<T, TFormatter, NinoGathered.Enumerated<T, TEnumerator, TAccess>>(
                    ref source, count, writer, bounded: true);
            }
            finally
            {
                source.Dispose();
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Dispose<TEnumerator>(ref TEnumerator enumerator) where TEnumerator : IDisposable =>
            enumerator.Dispose();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Span<T> GetSpan<TCollection>(ref TCollection collection, int sizeHint)
            where TCollection : IBufferWriter<T> => collection.GetSpan(sizeHint);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Advance<TCollection>(ref TCollection collection, int count)
            where TCollection : IBufferWriter<T> => collection.Advance(count);

        // Explicit interface implementations are reached through a constrained call, including on a struct.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static IEnumerator<T> GetEnumerator<TCollection>(ref TCollection collection)
            where TCollection : IEnumerable<T> => collection.GetEnumerator();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int Count<TCollection>(ref TCollection collection) where TCollection : ICollection<T> =>
            collection.Count;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryWriteCopied<TCollection>(ref TCollection collection, int count, ref Writer writer)
            where TCollection : ICollection<T>
        {
            if (count == 0)
                writer.WriteLength(0);
            else if (NinoCollections.ShouldCopy<T, TFormatter>(count))
                NinoGather.WriteCopied<T, TFormatter, TCollection>(ref collection, count, ref writer);
            else
                return false;

            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Add<TCollection>(ref TCollection collection, T item) where TCollection : ICollection<T> =>
            collection.Add(item);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Clear<TCollection>(ref TCollection collection) where TCollection : ICollection<T>
        {
            if (collection.IsReadOnly)
                NinoThrow.ReadOnlyCollection(typeof(TCollection));
            if (collection.Count == 0)
                return;

            if (NinoRecycler.MayRecycle<T, TFormatter>())
            {
                using var items = collection.GetEnumerator();
                while (items.MoveNext())
                    NinoRecycler.Recycle<T, TFormatter>(items.Current);
            }

            collection.Clear();
        }

        public static void ReadAdded<TCollection, TAdder>(ref TCollection collection, int length, ref Reader reader)
            where TAdder : struct, INinoAdder<TCollection, T>
        {
            var target = new NinoGather.Adds<TCollection, T, TAdder>(collection);
            reader = NinoGather.ReadAll<T, TFormatter, NinoGather.Adds<TCollection, T, TAdder>>(
                ref target, length, reader);
            collection = target.Collection;
        }

        public static void ReadInPlace<TCollection, TStorage>(ref TCollection collection, int length, ref Reader reader)
            where TStorage : struct, INinoCollectionStorage<TCollection, T>
        {
            var storage = default(TStorage);
            scoped Span<T> pending = default;
            bool complete = false;
            try
            {
                while (length > 0)
                {
                    int count = Math.Min(length, NinoGather<T>.Length);
                    pending = storage.GetSpan(ref collection, count).Slice(0, count);
                    if (!NinoElements.ReadOverwrites<T, TFormatter>())
                        pending.Clear();
                    NinoRuns.Read<T, TFormatter>(pending, ref reader, fresh: true);
                    storage.Advance(ref collection, count);
                    pending = default;
                    length -= count;
                }

                storage.Complete(ref collection);
                complete = true;
            }
            finally
            {
                if (!complete)
                {
                    pending.Clear();
                    storage.Clear(ref collection);
                }
            }
        }

        public static void ReadBuilt<TCollection, TBuilder>(ref TCollection collection, int length, ref Reader reader)
            where TBuilder : struct, INinoCollectionBuilder<TCollection, T>
        {
            if (length == 0)
            {
                Replace(ref collection, default(TBuilder).Build(ReadOnlySpan<T>.Empty));
                return;
            }

            var items = NinoCollections.ReadRented<T, TFormatter>(length, ref reader, chunked: true);
            try
            {
                Replace(ref collection, default(TBuilder).Build(items.AsSpan(0, length)));
            }
            finally
            {
                NinoCollections.ReturnRented(items);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Replace<TCollection>(ref TCollection collection, TCollection replacement)
        {
            // A builder can return the original instance (for example a cached empty collection).
            if (!typeof(TCollection).IsValueType && !ReferenceEquals(collection, replacement))
                NinoRecycler.Discard(ref collection);
            collection = replacement;
        }
    }
}
