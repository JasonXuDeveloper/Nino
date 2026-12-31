using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core.Internal;

namespace Nino.Core.CompilerServices
{
    /// <summary>
    /// The subtypes a generated base writes: a value's type tested against each, then its type id and its body at the
    /// cursor. A run of the base is an item of the loop of every other run
    /// (<see cref="NinoDispatch.WriteRun{TCases}(TCases, in NinoRun, ref Writer)"/>).
    /// The values are <see cref="object"/>s, whatever the base: a loop generic over the cases alone has code of its own
    /// for them, which one that is also generic over a class does not (it keeps its type arguments in a register and
    /// looks the class up for every value).
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public interface INinoWriteCases
    {
        /// <summary>The bytes free at the cursor that a case needs to begin with.</summary>
        int WriteSpace { get; }

        /// <summary>
        /// Whether the cases are few and copy raw bodies alone (a literal): the loop over values in a row is then part of
        /// the collection's write. A list of one to five of them paid for a call to it (#587).
        /// </summary>
        bool IsSmall { get; }

        /// <summary>
        /// Writes <paramref name="value"/>, not null, <paramref name="at"/> bytes after the cursor, and returns what
        /// <see cref="INinoWriteItem.UnsafeWrite"/> does. A value is the last part of its element: a case promises no
        /// room behind it.
        /// </summary>
        int Write(object value, ref NinoWriteCursor cursor, int at, ref Writer writer);

        /// <summary><see cref="NinoDispatch.WriteOther{TBase}"/> for the base of these types: a value of a subtype the
        /// cases do not know.</summary>
        int WriteOther(object value, ref NinoWriteCursor cursor, int at, ref Writer writer);
    }

    /// <summary>The cases of a base that finds its value's type in a table
    /// (<see cref="NinoDispatch.Mapped{TCases}"/>).</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public interface INinoMappedCases
    {
        /// <inheritdoc cref="INinoWriteCases.WriteSpace"/>
        int WriteSpace { get; }

        /// <summary>
        /// As <see cref="INinoWriteCases.Write"/>, for a value whose type has the case <paramref name="body"/> in the
        /// table (0: none, a subtype the cases do not know).
        /// </summary>
        int WriteBody(int body, object value, ref NinoWriteCursor cursor, int at, ref Writer writer);
    }

    /// <summary>
    /// The subtypes a generated base's run reads at its cursor (<see cref="NinoDispatch.ReadRun{TBase, TCases}"/>), into
    /// slots that are <see cref="object"/>s for the reason of <see cref="INinoWriteCases"/>.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public interface INinoReadCases
    {
        /// <summary>The least bytes an item of these types takes, its type id included.</summary>
        int SmallestItem { get; }

        /// <summary>
        /// Reads the item at the cursor into its slot, filling the slot's object or a new one, and returns the next
        /// item. One that fits no case goes to <see cref="ReadOther"/>.
        /// </summary>
        /// <param name="item">The item, from its type id on.</param>
        /// <param name="available">The bytes left from <paramref name="item"/> on, <see cref="SmallestItem"/> or more.</param>
        /// <param name="slot">The item's slot.</param>
        /// <param name="reader">The run's reader, which is at the cursor or behind it. A case that uses it moves it.</param>
        ref byte ReadItem(ref byte item, int available, ref object slot, ref Reader reader);

        /// <summary><see cref="NinoDispatch.ReadOther{TBase}"/> for the base of these types.</summary>
        ref byte ReadOther(int available, ref object slot, ref Reader reader);
    }

    /// <summary>Run dispatch over a generated base's exact subtype cases.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static partial class NinoDispatch
    {
        /// <summary>Immutable exact-type lookup for the write cases known to a generated dispatcher.</summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public sealed class WriteMap
        {
            private const ulong FirstMultiplier = 0x9E3779B97F4A7C15UL;
            private const int PerfectHashAttempts = 64;

            /// <summary>An exact type: its handle, the plan or the ordinal of its body, and its id.</summary>
            [StructLayout(LayoutKind.Sequential, Size = Size)]
            internal struct Entry
            {
                // A power of two on 32-bit platforms too, so that a mask cuts an entry's offset out of the hash.
                internal const int Size = 16;

                internal nint Handle;
                internal int Body;
                internal int Id;
            }

#if NET8_0_OR_GREATER && !ENABLE_IL2CPP
            /// <summary>Whether the validated CoreCLR header can stand in for a runtime type handle.</summary>
            public static readonly bool UsesObjectHeader = ObjectTypes.CanProbeCoreClr(8) &&
                CheckedHeader(new object()) == typeof(object).TypeHandle.Value;
#else
            /// <summary>Whether the validated CoreCLR header can stand in for a runtime type handle.</summary>
            public static readonly bool UsesObjectHeader;
#endif

            private readonly Entry[] _entries;
            private readonly Entry[] _cases;
            private readonly ulong _multiplier;
            private readonly nint _mask;
            private readonly bool _probes;
            internal readonly int UniformPlan;
            internal readonly bool OverlappingWords;
            internal readonly bool HasCopyPlans;
            internal readonly bool HasBodies;

            /// <summary>The most bytes one of the plans copies, its type id included.</summary>
            internal readonly int LongestCopy;

            /// <summary>Whether the entries of <see cref="Find"/> hold the ordinals of the bodies, without a
            /// plan.</summary>
            internal bool HasOrdinals => _cases != _entries;

            /// <summary>Builds the map on the first write that needs it.</summary>
            public WriteMap((Type Type, int Body, int Id)[] cases) : this(cases, preferOrdinals: false) { }

            /// <summary>Builds a map with a dense ordinal lookup for runs that mix generated bodies.</summary>
            public WriteMap((Type Type, int Body, int Id)[] cases, bool preferOrdinals)
            {
                preferOrdinals = preferOrdinals && UsesObjectHeader;
                int capacity = 4;
                while (capacity / 2 < cases.Length)
                    capacity = checked(capacity * 2);

                // The table owns only handles of types already named by the generated owner.
                // In particular, no miss can publish a handle for a plugin.
                var entries = new Entry[capacity];
                var known = new Entry[cases.Length];
                int uniformPlan = cases.Length != 0 && cases[0].Body < 0 ? cases[0].Body : 0;
                bool overlap = false, otherWidth = false;
                for (int i = 0; i < cases.Length; i++)
                {
                    known[i] = new Entry { Handle = cases[i].Type.TypeHandle.Value, Body = cases[i].Body, Id = cases[i].Id };
                    int width = BodyLength(cases[i].Body);
                    HasBodies |= cases[i].Body >= 0;
                    if (cases[i].Body != uniformPlan)
                        uniformPlan = 0;
                    if (cases[i].Body >= 0)
                        continue;
                    LongestCopy = Math.Max(LongestCopy, sizeof(int) + width);
                    if (width is >= 8 and <= 16)
                        overlap = true;
                    else
                        otherWidth = true;
                }

                // Small tables can usually use one probe for every hit. Bound startup work
                // and keep the same storage and exact identity checks if no multiplier fits.
                ulong multiplier = FirstMultiplier;
                bool placed = false;
                for (int size = 0; size < 2 && !placed && capacity <= 1024; size++)
                {
                    if (size != 0)
                    {
                        capacity *= 2;
                        entries = new Entry[capacity];
                        multiplier = FirstMultiplier;
                    }
                    for (int attempt = 0; attempt < PerfectHashAttempts; attempt++)
                    {
                        placed = TryPlace(entries, known, multiplier);
                        if (placed)
                            break;
                        Array.Clear(entries, 0, entries.Length);
                        multiplier = unchecked(multiplier + 0xD1B54A32D192ED02UL);
                    }
                }

                if (!placed)
                {
                    multiplier = FirstMultiplier;
                    uniformPlan = 0;
                    nint mask = Mask(entries);
                    foreach (var entry in known)
                    {
                        nint slot = Slot(entry.Handle, multiplier, mask);
                        while (entries[slot / Entry.Size].Handle != 0)
                            slot = (slot + Entry.Size) & mask;
                        entries[slot / Entry.Size] = entry;
                    }
                }

                _entries = entries;
                _cases = preferOrdinals ? BuildOrdinals(entries, known, multiplier) : entries;
                _multiplier = multiplier;
                _mask = Mask(entries);
                _probes = !placed;
                UniformPlan = uniformPlan;
                OverlappingWords = overlap && !otherWidth;
                HasCopyPlans = overlap || otherWidth;
            }

            // The same slots with the ordinal of the generated body in place of the plan, so a run that takes one jump
            // an element reads one entry for the check and the jump.
            private static Entry[] BuildOrdinals(Entry[] entries, Entry[] known, ulong multiplier)
            {
                var ordinals = (Entry[])entries.Clone();
                nint mask = Mask(entries);
                for (int i = 0; i < known.Length; i++)
                {
                    nint handle = known[i].Handle;
                    nint slot = Slot(handle, multiplier, mask);
                    while (entries[slot / Entry.Size].Handle != handle)
                        slot = (slot + Entry.Size) & mask;
                    ordinals[slot / Entry.Size].Body = i + 1;
                }
                return ordinals;
            }

            private static bool TryPlace(Entry[] entries, Entry[] known, ulong multiplier)
            {
                nint mask = Mask(entries);
                foreach (var entry in known)
                {
                    nint slot = Slot(entry.Handle, multiplier, mask) / Entry.Size;
                    if (entries[slot].Handle != 0)
                        return false;
                    entries[slot] = entry;
                }
                return true;
            }

            // The offsets of the entries are the multiples of their size up to this one.
            private static nint Mask(Entry[] entries) => (nint)(entries.Length - 1) * Entry.Size;

            // The offset of the entry a handle hashes to. The mask is one of offsets and the shift a constant: with a
            // shift by the table's size each lookup took a register, a masked shift count and a scaling more.
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal static nint Slot(nint handle, ulong multiplier, nint mask) =>
                (nint)(unchecked((ulong)(nuint)handle * multiplier) >> 32) & mask;

            /// <summary>Returns the body and id of a non-null value, or zeroes on an exact-type miss.</summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public (int Body, int Id) Find(object value) => Find(ref First(_cases), HandleOf(value));

            /// <summary>As <see cref="Find(object)"/>, a copy's plan where the type has one.</summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal (int Body, int Id) FindPlan(object value) => Find(ref First(_entries), HandleOf(value));

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal (int Body, int Id) Find(ref Entry first, nint handle)
            {
                nint slot = Slot(handle, _multiplier, _mask);
                ref var entry = ref Unsafe.AddByteOffset(ref first, slot);
                if (entry.Handle == handle)
                    return (entry.Body, entry.Id);
                if (_probes && entry.Handle != 0)
                    return FindProbed(ref first, handle, slot, _mask);
                return default;
            }

            /// <summary>The slots of the entries of <paramref name="count"/> values, for
            /// <see cref="BodyAt"/>.</summary>
            [MethodImpl(MethodImplOptions.NoInlining)]
            internal void FindSlots(ref byte item, nint stride, int count, ref int slots)
            {
                ulong multiplier = _multiplier;
                nint mask = _mask;
                for (int i = 0; i < count; i++, item = ref Unsafe.Add(ref item, stride))
                {
                    object value = NinoRun.Value<object>(ref item);
                    Unsafe.Add(ref slots, i) = (int)Slot(value == null ? 0 : CheckedHeader(value), multiplier, mask);
                }
            }

            /// <summary>The ordinal of the body of <paramref name="value"/>, whose entry is at <paramref name="slot"/>
            /// unless it probed or a callback or another thread has replaced the value since.</summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal int BodyAt(int slot, object value)
            {
                ref var entry = ref Unsafe.AddByteOffset(ref First(_cases), (nint)(uint)slot);
                return entry.Handle == CheckedHeader(value) ? entry.Body : FindBody(value);
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            private int FindBody(object value) => Find(value).Body;

            /// <summary>
            /// Writes the ids and the words of up to <paramref name="count"/> values and returns how many it left:
            /// the caller's cursor handles growth, nulls and misses.
            /// </summary>
            // Not inlined: a profile puts the loop into the generated run, where its values have no registers left.
            [MethodImpl(MethodImplOptions.NoInlining)]
            internal int WriteWordBlock(ref byte item, nint stride, int count, ref byte destination, nint offset)
            {
                ref var first = ref First(_entries);
                ulong multiplier = _multiplier;
                nint mask = _mask;
                for (; count >= 2; count -= 2)
                {
                    if (!TryWriteWord(ref item, ref first, multiplier, mask, ref destination, offset))
                        return count;
                    if (!TryWriteWord(ref Unsafe.Add(ref item, stride), ref first, multiplier, mask,
                            ref Unsafe.Add(ref destination, sizeof(ulong)), offset))
                        return count - 1;
                    destination = ref Unsafe.Add(ref destination, 2 * sizeof(ulong));
                    item = ref Unsafe.Add(ref item, stride * 2);
                }
                return count != 0 && TryWriteWord(ref item, ref first, multiplier, mask, ref destination, offset)
                    ? 0
                    : count;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static bool TryWriteWord(ref byte item, ref Entry first, ulong multiplier, nint mask,
                ref byte destination, nint offset)
            {
                object value = NinoRun.Value<object>(ref item);
                if (value == null)
                    return false;
                nint handle = HandleOf(value);
                ref var entry = ref Unsafe.AddByteOffset(ref first, Slot(handle, multiplier, mask));
                if (entry.Handle != handle)
                    return false;
                NinoUnsafe.Write(ref destination, PackFourBytes(value, entry.Id, offset));
                return true;
            }

            /// <summary>
            /// Writes up to <paramref name="count"/> values of a run, nulls and those whose bodies are copies, and
            /// returns how many it left: the caller writes one of another kind and one the writer has no room for.
            /// </summary>
            // Not inlined, and without a call in its loop: x64 keeps five registers across one, so a loop with one
            // stored most of its dozen values for every element.
            [MethodImpl(MethodImplOptions.NoInlining)]
            internal int WriteCopyBlock<TWidth>(ref byte item, nint stride, int count, ref Writer writer)
                where TWidth : struct
            {
                ref var first = ref First(_entries);
                ulong multiplier = _multiplier;
                nint mask = _mask;
                var cursor = new NinoWriteCursor(ref writer);
                ref byte destination = ref cursor.Peek(out int available);
                int room = available;
                for (; count > 0; count--, item = ref Unsafe.Add(ref item, stride))
                {
                    object value = NinoRun.Value<object>(ref item);
                    if (value == null)
                    {
                        if (room < sizeof(int))
                            break;
                        NinoUnsafe.Write(ref destination, 0);
                        destination = ref Unsafe.Add(ref destination, sizeof(int));
                        room -= sizeof(int);
                        continue;
                    }

                    nint handle = HandleOf(value);
                    nint slot = Slot(handle, multiplier, mask);
                    ref var entry = ref Unsafe.AddByteOffset(ref first, slot);
                    if (entry.Handle != handle)
                    {
                        slot = Probe(ref first, handle, slot, mask);
                        if (slot < 0)
                            break;
                        entry = ref Unsafe.AddByteOffset(ref first, slot);
                    }
                    int plan = entry.Body;
                    int width = CopyWidth(plan);
                    if (plan >= 0 || room < width)
                        break;
                    if (typeof(TWidth) == typeof(OverlappingWidth))
                        WriteOverlappingWords(value, entry.Id, plan, BodyLength(plan), ref destination);
                    else
                        WriteCopy(value, entry.Id, plan, BodyLength(plan), ref destination);
                    destination = ref Unsafe.Add(ref destination, width);
                    room -= width;
                }
                cursor.Advance(available - room);
                cursor.Back(ref writer);
                return count;
            }

            /// <summary>The entries with the plans of the copies, for a loop that keeps them in a register.</summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal ref Entry Plans() => ref First(_entries);

            /// <summary>Finds the slot of an exact type among <see cref="Plans"/>. It probes in place, where
            /// <see cref="Find(ref Entry, nint)"/> calls, for a loop that is to have no call.</summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal bool TryFindSlot(ref Entry first, nint handle, out nint slot)
            {
                slot = Slot(handle, _multiplier, _mask);
                if (Unsafe.AddByteOffset(ref first, slot).Handle == handle)
                    return true;
                slot = Probe(ref first, handle, slot, _mask);
                return slot >= 0;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static ref Entry First(Entry[] entries) => ref NinoUnsafe.GetArrayDataReference(entries);

            [MethodImpl(MethodImplOptions.NoInlining)]
            private static (int Body, int Id) FindProbed(ref Entry first, nint handle, nint slot, nint mask)
            {
                slot = Probe(ref first, handle, slot, mask);
                if (slot < 0)
                    return default;
                ref var entry = ref Unsafe.AddByteOffset(ref first, slot);
                return (entry.Body, entry.Id);
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal static nint Probe(ref Entry first, nint handle, nint slot, nint mask)
            {
                while (true)
                {
                    slot = (slot + Entry.Size) & mask;
                    ref var entry = ref Unsafe.AddByteOffset(ref first, slot);
                    if (entry.Handle == handle)
                        return slot;
                    if (entry.Handle == 0)
                        return -1;
                }
            }
        }
    }
}
