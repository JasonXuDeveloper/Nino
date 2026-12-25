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
                    // Stack(ICollection) enumerates and pushes too. Avoid its extra enumerator.
                    var stack = (value as Stack) ?? new Stack(count);
                    LegacyItems.Publish(items.AsSpan(0, count), new LegacyItems.Push(stack));
                    NinoRecycler.Replace(ref value, (T)(object)stack);
                }
                else if (typeof(T) == typeof(Queue))
                {
                    var queue = value as Queue;
                    if (queue == null && count >= LegacyItems.BulkCount)
                        queue = new Queue(LegacyItems.Run(items, count));
                    else
                    {
                        queue ??= new Queue(count);
                        LegacyItems.Publish(items.AsSpan(0, count), new LegacyItems.Enqueue(queue));
                    }
                    NinoRecycler.Replace(ref value, (T)(object)queue);
                }
                else
                {
                    var list = value as IList;
                    if (list == null || list.IsReadOnly || (list.IsFixedSize && list.Count != count))
                    {
                        var replacement = new ArrayList(count);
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
                if (count >= LegacyItems.BulkCount)
                    list.AddRange(items.Length == count ? items : items.AsSpan(0, count).ToArray());
                else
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
        // For short runs the range adapters and ArrayList.InsertRange's temporary copy cost more than Add.
        public const int BulkCount = 16;

        public static void Write<T, TFormatter, TProjection>(IEnumerable value, ref Writer writer)
            where TFormatter : struct, INinoFormatter<T>
            where TProjection : struct, IProjection<T> =>
            NinoGather.Write<T, TFormatter, Enumerated<T, TProjection, ProjectUntilEnd>>(new(value.GetEnumerator()),
                value is ICollection counted ? counted.Count : -1, ref writer);

        internal interface ITarget<T> : NinoGather.INativeTarget<T>
        {
            void Clear();
        }

        // A collection hook, a duplicate under the destination's comparer or a resized bucket can reject the last item.
        internal static void Publish<T, TTarget>(ReadOnlySpan<T> items, TTarget target, LegacyHashGuard guard = null)
            where TTarget : struct, ITarget<T>
        {
            target.Clear();
            bool filled = false;
            try
            {
                NinoGather.Deliver<T, TTarget>(ref target, items);
                guard?.UpdateBuckets();
                filled = true;
            }
            finally
            {
                if (!filled)
                    target.Clear();
            }
        }

        public static void FillList(IList list, object[] items, int count)
        {
            // A subclass can override Add independently of AddRange.
            if (count >= BulkCount && list.GetType() == typeof(ArrayList))
            {
                var array = (ArrayList)list;
                var run = Run(items, count);
                if (array.Count == count)
                    array.SetRange(0, run);
                else
                {
                    array.Clear();
                    array.AddRange(run);
                }
            }
            else if (list.IsFixedSize)
            {
                // A fixed-size list cannot be cleared. Keep the replaced prefix in the consumed slots.
                var target = new AssignListItems(list, items);
                bool filled = false;
                try
                {
                    NinoGather.Deliver<object, AssignListItems>(ref target, items.AsSpan(0, count));
                    filled = true;
                }
                finally
                {
                    if (!filled)
                        target.Restore();
                }
            }
            else
                Publish(items.AsSpan(0, count), new Append(list));
        }

        // The non-generic constructors take ICollection, not ICollection<T>. Never include the rented tail.
        public static ICollection Run(object[] items, int count) =>
            count == items.Length ? items : new Prefix(items, count);

        private sealed class Prefix : ICollection
        {
            private readonly object[] _items;

            public Prefix(object[] items, int count) => (_items, Count) = (items, count);

            public int Count { get; }
            public bool IsSynchronized => false;
            public object SyncRoot => this;
            public void CopyTo(Array array, int index) => Array.Copy(_items, 0, array, index, Count);
            public IEnumerator GetEnumerator() => new RentedItems<object>(_items, Count);
        }

        private struct AssignListItems : NinoGather.INativeTarget<object>
        {
            private readonly IList _list;
            private readonly object[] _items;
            private int _index;

            public AssignListItems(IList list, object[] items)
            {
                _list = list;
                _items = items;
                _index = 0;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Add(object item)
            {
                _items[_index] = _list[_index];
                _list[_index++] = item;
            }

            public void Restore()
            {
                while (_index > 0)
                    _list[--_index] = _items[_index];
            }
        }

        public readonly struct Push : ITarget<object>
        {
            private readonly Stack _stack;
            public Push(Stack stack) => _stack = stack;
            public void Clear() => _stack.Clear();

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Add(object item) => _stack.Push(item);
        }

        public readonly struct Enqueue : ITarget<object>
        {
            private readonly Queue _queue;
            public Enqueue(Queue queue) => _queue = queue;
            public void Clear() => _queue.Clear();

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Add(object item) => _queue.Enqueue(item);
        }

        public readonly struct StringCollectionAdder : INinoAdder<StringCollection, string>
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Add(StringCollection collection, string item) => collection.Add(item);
        }

        private readonly struct Append : ITarget<object>
        {
            private readonly IList _list;
            public Append(IList list) => _list = list;
            public void Clear() => _list.Clear();

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Add(object item) => _list.Add(item);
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
