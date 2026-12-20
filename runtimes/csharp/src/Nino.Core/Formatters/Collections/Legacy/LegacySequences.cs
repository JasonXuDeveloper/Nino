using System;
using System.Collections;
using System.Collections.Specialized;
using System.Runtime.CompilerServices;
using Nino.Core.CompilerServices;
using Nino.Core.Internal;

namespace Nino.Core
{
    /// <summary>Object sequences, including the non-generic collection interfaces.</summary>
    public struct LegacySequenceFormatter<T> : INinoFormatter<T> where T : class, IEnumerable
    {
        public void Serialize(T value, ref Writer writer)
        {
            if (!writer.TryWriteNullLength(value))
            {
                if (typeof(T) == typeof(Stack))
                    NinoGather.WriteReversed<object, ObjectFormatter, LegacyItems.Enumerated<object, LegacyItems.AsObject>>(
                        new(value.GetEnumerator()), ref writer);
                else
                    LegacyItems.Write<object, ObjectFormatter, LegacyItems.AsObject>(value, ref writer);
            }
        }

        public void Deserialize(ref Reader reader, ref T value)
        {
            if (!reader.TryReadLengthOrDiscard(ref value, sizeof(int), out int count))
                return;

            var items = NinoCollections.ReadRented<object, ObjectFormatter>(count, ref reader);
            try
            {
                if (typeof(T) == typeof(Stack))
                {
                    var stack = (value as Stack) ?? new Stack();
                    stack.Clear();
                    new NinoGather.Adds<Stack, object, LegacyItems.StackAdder>(stack).Add(items.AsSpan(0, count));
                    NinoRecycler.Replace(ref value, (T)(object)stack);
                }
                else if (typeof(T) == typeof(Queue))
                {
                    var queue = (value as Queue) ?? new Queue();
                    queue.Clear();
                    new NinoGather.Adds<Queue, object, LegacyItems.QueueAdder>(queue).Add(items.AsSpan(0, count));
                    NinoRecycler.Replace(ref value, (T)(object)queue);
                }
                else
                {
                    var list = value as IList;
                    if (list == null || list.IsReadOnly || (list.IsFixedSize && list.Count != count))
                    {
                        var replacement = new ArrayList();
                        LegacyItems.FillList(replacement, items, count);
                        list = list?.IsReadOnly == true ? ArrayList.ReadOnly(replacement)
                            : list?.IsFixedSize == true ? ArrayList.FixedSize(replacement) : replacement;
                    }
                    else
                        LegacyItems.FillList(list, items, count);
                    NinoRecycler.Replace(ref value, (T)list);
                }
            }
            finally
            {
                NinoCollections.ReturnRented(items);
            }
        }
    }

    /// <summary>A concrete CollectionBase using its public list hooks to commit a decoded sequence.</summary>
    public struct LegacyCollectionBaseFormatter<[NinoCreated] T> : INinoFormatter<T> where T : CollectionBase
    {
        public void Serialize(T value, ref Writer writer)
        {
            if (!writer.TryWriteNullLength(value))
                LegacyItems.Write<object, ObjectFormatter, LegacyItems.AsObject>(value, ref writer);
        }

        public void Deserialize(ref Reader reader, ref T value)
        {
            if (!reader.TryReadLengthOrDiscard(ref value, sizeof(int), out int count))
                return;

            var items = NinoCollections.ReadRented<object, ObjectFormatter>(count, ref reader);
            try
            {
                var destination = value ?? NinoActivator<T>.Create();
                LegacyItems.FillList(destination, items, count);
                NinoRecycler.Replace(ref value, destination);
            }
            finally
            {
                NinoCollections.ReturnRented(items);
            }
        }
    }

    /// <summary>The ordinary string sequence framing for the non-generic string list.</summary>
    public struct StringCollectionFormatter : INinoFormatter<StringCollection>
    {
        public void Serialize(StringCollection value, ref Writer writer)
        {
            if (!writer.TryWriteNullLength(value))
                LegacyItems.Write<string, StringFormatter, LegacyItems.AsString>(value, ref writer);
        }

        public void Deserialize(ref Reader reader, ref StringCollection value)
        {
            if (!reader.TryReadLengthOrDiscard(ref value, 1, out int count))
                return;

            var items = NinoCollections.ReadRented<string, StringFormatter>(count, ref reader);
            try
            {
                var list = value ?? new StringCollection();
                list.Clear();
                new NinoGather.Adds<StringCollection, string, LegacyItems.StringCollectionAdder>(list).Add(items.AsSpan(0, count));
                NinoRecycler.Replace(ref value, list);
            }
            finally
            {
                NinoCollections.ReturnRented(items);
            }
        }
    }

    internal static class LegacyItems
    {
        public static void Write<T, TFormatter, TProjection>(IEnumerable value, ref Writer writer)
            where TFormatter : struct, INinoFormatter<T>
            where TProjection : struct, IProjection<T> =>
            NinoGather.Write<T, TFormatter, Enumerated<T, TProjection>>(new(value.GetEnumerator()),
                value is ICollection counted ? counted.Count : -1, ref writer);

        public static void FillList(IList list, object[] items, int count)
        {
            if (list.IsFixedSize)
            {
                for (int i = 0; i < count; i++)
                    list[i] = items[i];
            }
            else
            {
                list.Clear();
                new NinoGather.Adds<IList, object, IListAdder>(list).Add(items.AsSpan(0, count));
            }
        }

        public readonly struct StackAdder : INinoAdder<Stack, object>
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Add(Stack collection, object item) => collection.Push(item);
        }

        public readonly struct QueueAdder : INinoAdder<Queue, object>
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Add(Queue collection, object item) => collection.Enqueue(item);
        }

        public readonly struct StringCollectionAdder : INinoAdder<StringCollection, string>
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Add(StringCollection collection, string item) => collection.Add(item);
        }

        public readonly struct IListAdder : INinoAdder<IList, object>
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Add(IList collection, object item) => collection.Add(item);
        }

        public interface IProjection<T>
        {
            T Get(IEnumerator items);
        }

        public struct Enumerated<T, TProjection> : INinoGatherSource<T> where TProjection : struct, IProjection<T>
        {
            private readonly IEnumerator _items;

            public Enumerated(IEnumerator items) => _items = items;

            public int Fill(Span<T> chunk)
            {
                int count = 0;
                while (count < chunk.Length && _items.MoveNext())
                    chunk[count++] = default(TProjection).Get(_items);
                return count;
            }

            public void Finish()
            {
                bool more;
                try
                {
                    more = _items.MoveNext();
                }
                finally
                {
                    (_items as IDisposable)?.Dispose();
                }

                if (more)
                    NinoThrow.ModifiedDuringWrite();
            }
        }

        public readonly struct AsObject : IProjection<object>
        {
            public object Get(IEnumerator items) => items.Current;
        }

        public readonly struct AsString : IProjection<string>
        {
            public string Get(IEnumerator items) => (string)items.Current;
        }
    }
}
