using System;
using System.Runtime.CompilerServices;
using Nino.Core.CompilerServices;
using Nino.Core.Internal;

namespace Nino.Core
{
    /// <summary>
    /// Objects already written in one serialization call, for types marked
    /// <c>[NinoType(trackReferences: true)]</c>. Rented on the first tracked object (one cached table per
    /// thread), so calls without tracked objects touch nothing.
    /// <para>
    /// Open addressing on the object identity hash, kept at most half full; avoids the interface calls of a
    /// <c>Dictionary</c> with a custom comparer. Each entry holds the object and its index side by side, so a hit
    /// reads one cache line; the slots in use are listed in insertion order, so returning the table clears those
    /// slots only, however large the table grew in an earlier call.
    /// </para>
    /// </summary>
    internal sealed class NinoReferenceWriteTable
    {
        [ThreadStatic] private static NinoReferenceWriteTable t_cached;

        private struct Entry
        {
            public object Key;
            public int Value;
        }

        private Entry[] _entries = new Entry[16];

        // The slot of object i + 1 (at most half the slots are used, plus the one that triggers growth).
        private int[] _slots = new int[16 / 2 + 1];
        private int _count;

        public static NinoReferenceWriteTable Rent() =>
            NinoThreadCache.Take(ref t_cached) ?? new NinoReferenceWriteTable();

        public static void Return(NinoReferenceWriteTable table)
        {
            if (table._entries.Length > NinoThreadCache.MaxRetainedTableCapacity)
                return;
            // Each of the first _count slots holds an entry's index (GetOrAdd): no bounds checks.
            ref var entries = ref NinoUnsafe.GetArrayDataReference(table._entries);
            ref int slot = ref NinoUnsafe.GetArrayDataReference(table._slots);
            for (int k = table._count; k > 0; k--, slot = ref Unsafe.Add(ref slot, 1))
                Unsafe.Add(ref entries, slot).Key = null;
            table._count = 0;
            t_cached = table;
        }

        /// <summary>Returns the 1-based index of an object already written, or 0 after adding a new one.</summary>
        public int GetOrAdd(object value)
        {
            // The slots by reference, without bounds checks: a slot is the hash masked by the length less one (a
            // power of two), and _count stays below _slots.Length (Grow), which the JIT cannot tell.
            var entries = _entries;
            ref var first = ref NinoUnsafe.GetArrayDataReference(entries);
            int mask = entries.Length - 1;
            int i = RuntimeHelpers.GetHashCode(value) & mask;
            ref var entry = ref Unsafe.Add(ref first, i);
            while (true)
            {
                var key = entry.Key;
                if (key == null)
                    break;
                if (ReferenceEquals(key, value))
                    return entry.Value;
                i = (i + 1) & mask;
                entry = ref Unsafe.Add(ref first, i);
            }

            int count = _count + 1;
            entry.Key = value;
            entry.Value = count;
            Unsafe.Add(ref NinoUnsafe.GetArrayDataReference(_slots), count - 1) = i;
            _count = count;
            if (count * 2 > entries.Length)
                Grow();
            return 0;
        }

        private void Grow()
        {
            var old = _entries;
            var entries = new Entry[old.Length * 2];
            var slots = new int[entries.Length / 2 + 1];
            int mask = entries.Length - 1;
            // In insertion order: object k + 1 is at _slots[k].
            for (int k = 0; k < _count; k++)
            {
                ref var entry = ref old[_slots[k]];
                int i = RuntimeHelpers.GetHashCode(entry.Key) & mask;
                while (entries[i].Key != null)
                    i = (i + 1) & mask;
                entries[i] = entry;
                slots[k] = i;
            }

            _entries = entries;
            _slots = slots;
        }
    }

    /// <summary>
    /// Objects read so far in one deserialization call, each at the index the data gives it, counted from 1. Part of
    /// the call's <see cref="NinoReadContext"/>, not an object of its own: every tracked object and back reference
    /// read would load it and test it for null first. It holds nothing until the first tracked object.
    /// </summary>
    internal struct NinoReferenceReadTable
    {
        // An object in a struct: storing into an object[] is a covariant array store, a call that checks the
        // element type before the write barrier.
        private struct Slot
        {
            public object Value;
        }

        // Every slot without an object is null: the first, and those past the objects read (growth zeroes the tail and
        // Clear empties the slots used).
        private Slot[] _objects;
        private int _count;

        // Index of the object whose instance has not been recorded yet (0 = none).
        private int _pending;

        public static NinoReferenceReadTable Empty => new() { _objects = Array.Empty<Slot>() };

        /// <summary>The objects whose header was read.</summary>
        public readonly int Count => _count;

        /// <summary>Forgets the objects of the call that ends; the next one on the thread gets the table.</summary>
        public void Clear()
        {
            if (_count == 0)
                return;
            if (_objects.Length > NinoThreadCache.MaxRetainedTableCapacity)
                _objects = Array.Empty<Slot>();
            else
                Array.Clear(_objects, 1, _count);
            _count = 0;
            _pending = 0;
        }

        /// <summary>
        /// Opens the slot of a new object, recorded later (<see cref="SetPending"/>): returns its index. Inline, as it
        /// runs for every new tracked object read; growing the table out of line.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Begin()
        {
            int index = _count + 1;
            if (index >= _objects.Length)
                index = Grow();
            _count = index;
            _pending = index;
            return index;
        }

        /// <summary>Makes room and returns the index again: the caller keeps no value over this rare call.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private int Grow()
        {
            // No minimum over the doubled length: past 2^30 it wraps to a negative one, which Resize refuses, and a
            // minimum would make that a shorter table under SetPending's unchecked store.
            Array.Resize(ref _objects, _objects.Length == 0 ? 8 : _objects.Length * 2);
            return _count + 1;
        }

        /// <summary>
        /// Records <paramref name="value"/> as the object whose instance the table is waiting for, if any: back
        /// references to it may come before its body.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void SetPending(object value)
        {
            int index = _pending;
            if (index == 0)
                return;
            _pending = 0;
            // Without a bounds check: the index comes from Begin.
            Unsafe.Add(ref NinoUnsafe.GetArrayDataReference(_objects), index).Value = value;
        }

        /// <summary>
        /// Records the object at <paramref name="index"/> once it is read, in place of the instance recorded before its
        /// body: nearly always the same one, which skips the write barrier.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Set(int index, object value)
        {
            ref var slot = ref _objects[index].Value;
            if (!ReferenceEquals(slot, value))
                slot = value;
            if (_pending == index)
                _pending = 0;
        }

        /// <summary>
        /// The object at <paramref name="index"/>, or null where there is none: no object has that index, or its
        /// instance has not been recorded (<see cref="NinoThrow.BadReference"/> tells them apart). The array's length
        /// is the one bound to check, as the slots without an object are null.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly object Find(int index)
        {
            var objects = _objects;
            return (uint)index < (uint)objects.Length ? objects[index].Value : null;
        }
    }
}
