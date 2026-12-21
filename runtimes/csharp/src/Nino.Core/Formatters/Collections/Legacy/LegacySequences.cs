using System;
using System.Collections;
using System.Collections.Specialized;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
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
                    NinoGather.WriteReversed<object, ObjectFormatter, LegacyItems.Enumerated<object, LegacyItems.AsObject, LegacyItems.ProjectUntilEnd>>(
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
            NinoGather.Write<T, TFormatter, Enumerated<T, TProjection, ProjectUntilEnd>>(new(value.GetEnumerator()),
                value is ICollection counted ? counted.Count : -1, ref writer);

        public static void FillList(IList list, object[] items, int count)
        {
            if (list.IsFixedSize)
            {
                var target = new AssignListItems(list);
                NinoGather.Deliver<object, AssignListItems>(ref target, items.AsSpan(0, count));
            }
            else
            {
                list.Clear();
                new NinoGather.Adds<IList, object, IListAdder>(list).Add(items.AsSpan(0, count));
            }
        }

        private struct AssignListItems : NinoGather.INativeTarget<object>
        {
            private readonly IList _list;
            private int _index;

            public AssignListItems(IList list)
            {
                _list = list;
                _index = 0;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Add(object item) => _list[_index++] = item;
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

        public readonly struct ArrayUntilEnd { }
        public readonly struct ArrayExact { }
        public readonly struct ProjectUntilEnd { }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int Fill<T, TProjection, TMode>(IEnumerator items, Span<T> chunk)
            where TProjection : struct, IProjection<T>
            where TMode : struct
        {
            TProjection projection = default;
            return Fill<T, TProjection, TMode>(items, chunk, ref projection);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int Fill<T, TProjection, TMode>(IEnumerator items, Span<T> chunk, ref TProjection projection)
            where TProjection : struct, IProjection<T>
            where TMode : struct
        {
            ref T destination = ref MemoryMarshal.GetReference(chunk);
            int left = chunk.Length;
            for (; left > 0 && (items.MoveNext() || typeof(TMode) == typeof(ArrayExact)); left--)
            {
                // Two statements, not a conditional expression: IL2CPP merges the two arms of `?:` into one C++ temporary,
                // and with T a shared KeyValuePair the arms' types differ there (Unity 2022.3 and 6000: no viable '=').
                if (typeof(TMode) == typeof(ProjectUntilEnd))
                    destination = projection.Get(items);
                else
                    destination = ArrayItem<T>.Read(items);
                destination = ref Unsafe.Add(ref destination, 1);
            }
            return chunk.Length - left;
        }

        public struct Enumerated<T, TProjection, TMode> : INinoGatherSource<T>
            where TProjection : struct, IProjection<T>
            where TMode : struct
        {
            private readonly IEnumerator _items;

            public Enumerated(IEnumerator items) => _items = items;

            [MethodImpl(MethodImplOptions.NoInlining)]
            public int Fill(Span<T> chunk) => LegacyItems.Fill<T, TProjection, TMode>(_items, chunk);

            public void Finish()
            {
                if (typeof(TMode) != typeof(ProjectUntilEnd))
                {
                    if (_items.MoveNext())
                        NinoThrow.ModifiedDuringWrite();
                    return;
                }

                FinishProjected(_items);
            }
        }

        internal static void FinishProjected(IEnumerator items)
        {
            bool more;
            try
            {
                more = items.MoveNext();
            }
            finally
            {
                (items as IDisposable)?.Dispose();
            }

            if (more)
                NinoThrow.ModifiedDuringWrite();
        }

        public readonly struct ArrayItem<T> : IProjection<T>
        {
            public T Get(IEnumerator items) => Read(items);

            // The ranked formatter checks the array's element type. A covariant array
            // can only supply a subtype of T, so reference values already have the right type.
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static T Read(IEnumerator items)
            {
                object item = items.Current;
                if (typeof(T).IsValueType)
                    return (T)item;
                return Unsafe.As<object, T>(ref item);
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
