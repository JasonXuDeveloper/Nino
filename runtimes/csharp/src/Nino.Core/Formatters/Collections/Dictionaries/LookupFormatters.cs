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
        bool INinoFormatter.HasKeyedRunLoop => true;

        void INinoFormatter.WriteRun(in NinoRun run, ref Writer writer) =>
            NinoRuns.WriteNested<IGrouping<TKey, TElement>,
                GroupingFormatter<TKey, TElement, TKeyFormatter, TElementFormatter>>(in run, ref writer);

        void INinoFormatter.WriteRow(ref byte first, int count, bool counted, ref Writer writer) =>
            NinoRuns.WriteNested<IGrouping<TKey, TElement>,
                GroupingFormatter<TKey, TElement, TKeyFormatter, TElementFormatter>>(ref first, count, counted, ref writer);

        public void Serialize(IGrouping<TKey, TElement> value, ref Writer writer)
        {
            if (writer.TryWriteNullLength(value))
                return;

            // Write a grouping from its underlying array when available: enumeration took two interface calls per
            // element. Gather other groupings as NinoCollections.WriteEnumerable does.
            if (value is NinoGrouping<TKey, TElement> stored)
                WriteElements(stored.Key, stored.Elements, ref writer);
#if NET8_0_OR_GREATER
            else if (value is ICollection<TElement> known && GroupStorage.TryOpen(value, out var elements))
            {
                int count = known.Count;
                if ((uint)count > (uint)elements.Length)
                    NinoThrow.ModifiedDuringWrite();
                WriteElements(value.Key, elements.AsSpan(0, count), ref writer);
            }
#endif
            else
                WriteGathered(value, ref writer);
        }

#if NET8_0_OR_GREATER
        private static class GroupStorage
        {
            private static int _elements;
            private static Type _type;
            internal static readonly bool Usable = ObjectTypes.Passes(Check);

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
            var known = value as ICollection<TElement>;
            int count = known?.Count ?? -1;
            if (NinoGather.TryCopyOut(known, ref count, out var chunk))
            {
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

            var groupings = new NinoGrouping<TKey, TElement>[count];
            for (int i = 0; i < groupings.Length; i++)
            {
                int length = reader.ReadLength(NinoElements.MinWireSize<TElement, TElementFormatter>());
                if (length < 0)
                    NinoThrow.InvalidLength(length);
                groupings[i] = GroupingFormatter<TKey, TElement, TKeyFormatter, TElementFormatter>.Read(length, ref reader);
            }
            value = new NinoLookup<TKey, TElement>(groupings);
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
        private readonly NinoGrouping<TKey, TElement> _nullKey; // a Dictionary takes no null key; a lookup does

        public NinoLookup(NinoGrouping<TKey, TElement>[] groupings)
        {
            int count = groupings.Length, keyed = 0;
            _groupings = groupings;
            _byKey = NinoLimits.Untrusted
                ? NinoSeededHash.NewDictionary<TKey, NinoGrouping<TKey, TElement>>(count)
                : new Dictionary<TKey, NinoGrouping<TKey, TElement>>(count);
            // Into the dictionary's entries, linked in one pass; else added by the dictionary one by one.
            var entries = HashTables.CanInsert(_byKey, count) ? HashTables.Entries(_byKey) : null;
            bool unique = true;
            foreach (var grouping in groupings)
            {
                if (grouping.Key == null)
                {
                    unique &= _nullKey == null;
                    _nullKey = grouping;
                }
                else if (entries != null)
                {
                    entries[keyed].Key = grouping.Key;
                    entries[keyed++].Value = grouping;
                }
                else
                {
                    unique &= _byKey.TryAdd(grouping.Key, grouping);
                    HashTables.Added(_byKey, grouping.Key);
                }
            }

            if (keyed != 0)
                unique &= Link(_byKey, keyed) == keyed;
            if (!unique)
                NinoThrow.DuplicateKey(typeof(ILookup<TKey, TElement>));
        }

        // A method of its own: inlined with this constructor into a large read, the pass over the entries was more than
        // the JIT still inlines there, and ran in a body shared by every table.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int Link(Dictionary<TKey, NinoGrouping<TKey, TElement>> byKey, int count) =>
            HashTables.Link(byKey, count, failOnDuplicate: false);

        public int Count => _groupings.Length;

        public IEnumerable<TElement> this[TKey key] =>
            Find(key) ?? (IEnumerable<TElement>)Array.Empty<TElement>();

        public bool Contains(TKey key) => Find(key) != null;

        private NinoGrouping<TKey, TElement> Find(TKey key) =>
            key == null ? _nullKey : _byKey.TryGetValue(key, out var grouping) ? grouping : null;

        public IEnumerator<IGrouping<TKey, TElement>> GetEnumerator()
        {
            foreach (var grouping in _groupings)
                yield return grouping;
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
