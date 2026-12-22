using System;
using System.Buffers;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Nino.Core.CompilerServices;
using Nino.Core.Internal;

namespace Nino.Core
{
    /// <summary>
    /// <c>IGrouping&lt;TKey, TElement&gt;</c>: element count (-1 = null), the key, then the elements. Read into a
    /// grouping over an array.
    /// </summary>
    public struct GroupingFormatter<TKey, TElement, TKeyFormatter, TElementFormatter>
        : INinoFormatter<IGrouping<TKey, TElement>>
        where TKeyFormatter : struct, INinoFormatter<TKey>
        where TElementFormatter : struct, INinoFormatter<TElement>
    {
        bool INinoFormatter.HasRunLoop => true;

        void INinoFormatter.WriteRun(NinoRun run, ref Writer writer) =>
            NinoRuns.WriteNested<IGrouping<TKey, TElement>,
                GroupingFormatter<TKey, TElement, TKeyFormatter, TElementFormatter>>(run, ref writer);

        public void Serialize(IGrouping<TKey, TElement> value, ref Writer writer)
        {
            if (writer.TryWriteNullLength(value))
                return;

            // Write a grouping from its underlying array when available: enumeration took two interface calls per
            // element. Gather other groupings as NinoCollections.WriteEnumerable does.
            if (value is NinoGrouping<TKey, TElement> stored)
                WriteElements(stored.Key, stored.Elements, ref writer);
#if NET8_0_OR_GREATER
            else if (NinoGathered.WritesNodes<TElementFormatter>())
                WritePolymorphic(value, ref writer);
#endif
            else
                WriteGathered(value, ref writer);
        }

#if NET8_0_OR_GREATER
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WritePolymorphic(IGrouping<TKey, TElement> value, ref Writer writer)
        {
            int count = value is ICollection<TElement> known ? known.Count : -1;
            if (count >= 0 && GroupStorage.TryOpen(value, out var elements))
            {
                if ((uint)count > (uint)elements.Length)
                    NinoThrow.ModifiedDuringWrite();
                WriteElements(value.Key, elements.AsSpan(0, count), ref writer);
                return;
            }

            int patch = NinoRuns.WriteLengthOrReserve(count, ref writer);
            default(TKeyFormatter).Serialize(value.Key, ref writer);
            var items = value.GetEnumerator();
            try
            {
                int written = NinoRuns.WriteCheckedEnumeratedItems<TElement, TElementFormatter, IEnumerator<TElement>>(
                    ref items, count, ref writer);
                if (patch >= 0)
                    writer.PatchInt32(patch, written);
            }
            finally
            {
                items.Dispose();
            }
        }

        private static class GroupStorage
        {
            private static int _elements;
            private static Type _type;
            private static readonly bool Usable = ObjectTypes.Passes(Check);

            [UnconditionalSuppressMessage("Trimming", "IL2075",
                Justification = "The optional layout probe declines the fast path if the runtime field is unavailable.")]
            private static bool Check()
            {
                var group = Enumerable.Repeat(default(TElement), 3).ToLookup(_ => default(TKey)).First();
                var type = group.GetType();
                var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                var field = type.GetField("_elements", flags);
                if (field?.FieldType != typeof(TElement[]) || field.GetValue(group) is not TElement[] array ||
                    group is not ICollection<TElement> items || items.Count != 3 || array.Length < items.Count)
                    return false;

                int offset = ObjectFields.OffsetOfField<TElement[]>(group, field);
                if (!ObjectFields.Holds(group, offset, array))
                    return false;
                _elements = offset;
                _type = type;
                return true;
            }

            internal static bool TryOpen(IGrouping<TKey, TElement> group, out TElement[] elements)
            {
                elements = Usable && group.GetType() == _type ? ObjectFields.At<TElement[]>(group, _elements) : null;
                return elements != null;
            }
        }
#endif

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteElements(TKey key, ReadOnlySpan<TElement> elements, ref Writer writer)
        {
            writer.WriteLength(elements.Length);
            default(TKeyFormatter).Serialize(key, ref writer);
            NinoRuns.Write<TElement, TElementFormatter>(elements, ref writer);
        }

        // Copy known groups when one chunk holds them. For a streaming group, patch the count after the elements.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteGathered(IGrouping<TKey, TElement> value, ref Writer writer)
        {
            int count = value is ICollection<TElement> known ? known.Count : -1;
            if (count >= 0 && count <= NinoGather<TElement>.Length &&
                (NinoKind.Stride<TElement, TElementFormatter>() > 0 || count >= NinoCollections.CopiedFrom))
            {
                var chunk = NinoGather<TElement>.Take();
                ((ICollection<TElement>)value).CopyTo(chunk.Array, chunk.Start);
                WriteElements(value.Key, chunk.Span.Slice(0, count), ref writer);
                NinoGather<TElement>.Return(chunk, count);
                return;
            }

            int patch = NinoRuns.WriteLengthOrReserve(count, ref writer);
            default(TKeyFormatter).Serialize(value.Key, ref writer);
            var source = new NinoGathered.Enumerated<TElement, IEnumerator<TElement>>(value.GetEnumerator());
            int total = NinoGather.WriteItems<TElement, TElementFormatter,
                NinoGathered.Enumerated<TElement, IEnumerator<TElement>>>(ref source, count, ref writer);
            if (patch >= 0)
                writer.PatchInt32(patch, total);
        }

        public void Deserialize(ref Reader reader, ref IGrouping<TKey, TElement> value)
        {
            int count = reader.ReadLength(NinoElements.MinWireSize<TElement, TElementFormatter>());
            if (count < 0)
            {
                value = null;
                return;
            }

            value = Read(count, ref reader);
        }

        /// <summary>Reads a grouping of <paramref name="count"/> elements: the key, then the elements.</summary>
        internal static NinoGrouping<TKey, TElement> Read(int count, ref Reader reader)
        {
            TKey key = default;
            default(TKeyFormatter).Deserialize(ref reader, ref key);
            if ((ulong)(uint)count * (uint)NinoElements.MinWireSize<TElement, TElementFormatter>() >
                (uint)reader.Remaining)
                NinoThrow.InvalidLength(count);
            TElement[] elements;
            if (Unsafe.SizeOf<TElement>() <= NinoElements.Amplification ||
                !NinoKind<TElement, TElementFormatter>.Heavy)
            {
                elements = NinoUnsafe.NewArray<TElement>(count,
                    NinoElements.CopiedWhole<TElement, TElementFormatter>());
                NinoRuns.Read<TElement, TElementFormatter>(elements, ref reader, prechecked: true);
            }
            else
            {
                // Out of line, grown as they are read where the data could not fill as many (see ArrayFormatter).
                elements = null;
                NinoElements.ReadGrowing<TElement, TElementFormatter>(ref elements, count, ref reader);
            }

            return new NinoGrouping<TKey, TElement>(key, elements);
        }
    }

    /// <summary>
    /// <c>ILookup&lt;TKey, TElement&gt;</c>: grouping count (-1 = null), then each grouping as
    /// <see cref="GroupingFormatter{TKey,TElement,TKeyFormatter,TElementFormatter}"/> writes it. Read into a lookup
    /// that keeps the groupings in order and finds them with the default comparer, as <c>ToLookup</c> does.
    /// </summary>
    public struct LookupFormatter<TKey, TElement, TKeyFormatter, TElementFormatter>
        : INinoFormatter<ILookup<TKey, TElement>>
        where TKeyFormatter : struct, INinoFormatter<TKey>
        where TElementFormatter : struct, INinoFormatter<TElement>
    {
        private static readonly bool RawRead = IsBuiltInRaw<TKeyFormatter>() && IsBuiltInRaw<TElementFormatter>();

        private static bool IsBuiltInRaw<TFormatter>() =>
            typeof(TFormatter).IsGenericType && typeof(TFormatter).GetGenericTypeDefinition() is { } raw &&
            (raw == typeof(UnmanagedFormatter<>) || raw == typeof(RawValueFormatter<>));

        public void Serialize(ILookup<TKey, TElement> value, ref Writer writer)
        {
            if (writer.TryWriteNullLength(value))
                return;

            NinoRuns.WriteNested<IGrouping<TKey, TElement>,
                GroupingFormatter<TKey, TElement, TKeyFormatter, TElementFormatter>>(value, value.Count, ref writer);
        }

        public void Deserialize(ref Reader reader, ref ILookup<TKey, TElement> value)
        {
            // Each grouping starts with its element count.
            int count = reader.ReadLength(NinoWire.LengthSize);
            if (count < 0)
            {
                value = null;
                return;
            }

            // The groupings by key in a dictionary sized for them, unless its entries would take far more memory
            // than the data (a large key): then it grows as they are added.
            var lookup = new NinoLookup<TKey, TElement>(count,
                Unsafe.SizeOf<KeyValuePair<TKey, object>>() + NinoElements.HashSlot >
                NinoElements.Amplification * NinoWire.LengthSize
                    ? NinoElements.Capacity(count, Unsafe.SizeOf<KeyValuePair<TKey, object>>() + NinoElements.HashSlot,
                        reader.Remaining)
                    : count);
            var target = new NinoGather.Adds<NinoLookup<TKey, TElement>, NinoGrouping<TKey, TElement>, GroupAdder>(lookup);

            // Isolate the raw loop's cursor from the outer reader's reference and deferral state.
            if (RawRead)
            {
                Reader cursor = default;
                reader.CopyCursorTo(ref cursor);
                ReadGroups(ref target, count, ref cursor);
                cursor.CopyCursorTo(ref reader);
            }
            else
                ReadGroups(ref target, count, ref reader);

            value = lookup;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ReadGroups(ref NinoGather.Adds<NinoLookup<TKey, TElement>, NinoGrouping<TKey, TElement>,
            GroupAdder> target, int count, ref Reader reader) =>
            NinoGather.ReadEachNative<NinoGrouping<TKey, TElement>, GroupReader,
                NinoGather.Adds<NinoLookup<TKey, TElement>, NinoGrouping<TKey, TElement>, GroupAdder>>(
                ref target, count, ref reader);

        private readonly struct GroupReader : NinoGather.IElementReader<NinoGrouping<TKey, TElement>>
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Read(ref Reader reader, ref NinoGrouping<TKey, TElement> item)
            {
                int length = reader.ReadLength(NinoElements.MinWireSize<TElement, TElementFormatter>());
                if (length < 0)
                    NinoThrow.InvalidLength(length);
                item = GroupingFormatter<TKey, TElement, TKeyFormatter, TElementFormatter>.Read(length, ref reader);
            }
        }

        private readonly struct GroupAdder : INinoAdder<NinoLookup<TKey, TElement>, NinoGrouping<TKey, TElement>>
        {
            public void Add(NinoLookup<TKey, TElement> lookup, NinoGrouping<TKey, TElement> grouping) =>
                lookup.Add(grouping);
        }
    }

    /// <summary>The grouping <see cref="GroupingFormatter{TKey,TElement,TKeyFormatter,TElementFormatter}"/> reads.</summary>
    internal sealed class NinoGrouping<TKey, TElement> : IGrouping<TKey, TElement>, IReadOnlyList<TElement>
    {
        private readonly TElement[] _elements;

        public NinoGrouping(TKey key, TElement[] elements)
        {
            Key = key;
            _elements = elements;
        }

        public TKey Key { get; }

        /// <summary>The elements, as read.</summary>
        internal TElement[] Elements => _elements;

        public int Count => _elements.Length;

        public TElement this[int index] => _elements[index];

        public IEnumerator<TElement> GetEnumerator() => ((IEnumerable<TElement>)_elements).GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => _elements.GetEnumerator();
    }

    /// <summary>The lookup <see cref="LookupFormatter{TKey,TElement,TKeyFormatter,TElementFormatter}"/> reads.</summary>
    internal sealed class NinoLookup<TKey, TElement> : ILookup<TKey, TElement>
    {
        private readonly NinoGrouping<TKey, TElement>[] _groupings;
        private readonly Dictionary<TKey, NinoGrouping<TKey, TElement>> _byKey;
        private NinoGrouping<TKey, TElement> _nullKey; // a Dictionary takes no null key; a lookup does
        private int _count;
        // Keys added by HashTables.Insert, which counts the collisions as it walks the bucket; else by the dictionary,
        // and the bucket walked after (HashTables.Added).
        private readonly bool _insert;

        public NinoLookup(int count, int capacity)
        {
            _groupings = new NinoGrouping<TKey, TElement>[count];
            _byKey = NinoLimits.Untrusted
                ? Internal.NinoSeededHash.NewDictionary<TKey, NinoGrouping<TKey, TElement>>(capacity)
                : new Dictionary<TKey, NinoGrouping<TKey, TElement>>(capacity);
            _insert = Internal.HashTables.CanInsert(_byKey, count);
        }

        public void Add(NinoGrouping<TKey, TElement> grouping)
        {
            bool added;
            if (grouping.Key == null)
            {
                added = _nullKey == null;
                _nullKey = grouping;
            }
            else if (_insert)
            {
                Internal.HashTables.Insert(_byKey, grouping.Key, grouping, typeof(ILookup<TKey, TElement>));
                added = true;
            }
            else
            {
                added = _byKey.TryAdd(grouping.Key, grouping);
                if (added)
                    Internal.HashTables.Added(_byKey, grouping.Key);
            }

            if (!added)
                NinoThrow.DuplicateKey(typeof(ILookup<TKey, TElement>));
            _groupings[_count++] = grouping;
        }

        public int Count => _count;

        public IEnumerable<TElement> this[TKey key] =>
            Find(key) ?? (IEnumerable<TElement>)Array.Empty<TElement>();

        public bool Contains(TKey key) => Find(key) != null;

        private NinoGrouping<TKey, TElement> Find(TKey key) =>
            key == null ? _nullKey : _byKey.TryGetValue(key, out var grouping) ? grouping : null;

        public IEnumerator<IGrouping<TKey, TElement>> GetEnumerator()
        {
            for (int i = 0; i < _count; i++)
                yield return _groupings[i];
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
