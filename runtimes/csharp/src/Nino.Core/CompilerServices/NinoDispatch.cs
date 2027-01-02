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
        /// <summary>The bytes free at the cursor that a case needs to begin with. One the table copies
        /// (<see cref="NinoDispatch.EncodeCopyPlan{TField}"/>) needs all of its bytes, the type id included.</summary>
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

                /// <summary>The body and, above it, the id.</summary>
                internal ulong Known
                {
                    // One load, not aligned on 32-bit platforms.
                    [MethodImpl(MethodImplOptions.AggressiveInlining)]
                    get => BitConverter.IsLittleEndian
                        ? Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<int, byte>(ref Body))
                        : (uint)Body | ((ulong)(uint)Id << 32);
                }
            }

            /// <summary>The hash of a table's entries, kept where one more entry would be in front of them: a loop then
            /// needs one address for a whole lookup.</summary>
            [StructLayout(LayoutKind.Sequential, Size = Entry.Size)]
            private struct Hash
            {
                internal ulong Multiplier;
                internal nint Mask;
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
                var entries = new Entry[1 + capacity];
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
                        entries = new Entry[1 + capacity];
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
                        while (entries[1 + slot / Entry.Size].Handle != 0)
                            slot = (slot + Entry.Size) & mask;
                        entries[1 + slot / Entry.Size] = entry;
                    }
                }

                HashOf(ref First(entries)) = new Hash { Multiplier = multiplier, Mask = Mask(entries) };
                _entries = entries;
                _cases = preferOrdinals ? BuildOrdinals(entries, known, multiplier) : entries;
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
                    while (entries[1 + slot / Entry.Size].Handle != handle)
                        slot = (slot + Entry.Size) & mask;
                    ordinals[1 + slot / Entry.Size].Body = i + 1;
                }
                return ordinals;
            }

            private static bool TryPlace(Entry[] entries, Entry[] known, ulong multiplier)
            {
                nint mask = Mask(entries);
                foreach (var entry in known)
                {
                    nint slot = 1 + Slot(entry.Handle, multiplier, mask) / Entry.Size;
                    if (entries[slot].Handle != 0)
                        return false;
                    entries[slot] = entry;
                }
                return true;
            }

            // The offsets of the entries are the multiples of their size up to this one.
            private static nint Mask(Entry[] entries) => (nint)(entries.Length - 2) * Entry.Size;

            // The offset of the entry a handle hashes to. The mask is one of offsets and the shift a constant: with a
            // shift by the table's size each lookup took a register, a masked shift count and a scaling more.
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal static nint Slot(nint handle, ulong multiplier, nint mask) =>
                (nint)(unchecked((ulong)(nuint)handle * multiplier) >> 32) & mask;

            /// <summary>Returns the body and id of a value, or zeroes for null and on an exact-type miss.</summary>
            public (int Body, int Id) Find(object value)
            {
                ulong known = Known(value);
                return ((int)known, (int)(known >> 32));
            }

            /// <summary>What the map knows of a value's type (<see cref="Entry.Known"/>), zero for null and on a miss. In
            /// one register: as a pair it went through the stack, and the jump to the body waited for it.</summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal ulong Known(object value) => Known(ref Cases(), value);

            /// <summary>As <see cref="Known(object)"/>, a copy's plan where the type has one.</summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal ulong KnownPlan(object value) => Known(ref Plans(), value);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static ulong Known(ref Entry first, object value) =>
                value != null && TryFindSlot(ref first, HandleOf(value), out nint slot)
                    ? Unsafe.AddByteOffset(ref first, slot).Known
                    : 0;

            /// <summary>The entry of <see cref="Cases"/> the type of a value hashes to, for
            /// <see cref="Known(ref Entry, object, ref Entry)"/>: that of another type for one the map does not have, any
            /// for null.</summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal static ref Entry Guess(ref Entry first, object value)
            {
                // Only where a handle is one load: elsewhere it is looked up with calls, and once a value is enough.
                if (!UsesObjectHeader || value == null)
                    return ref first;
                ref Hash hash = ref HashOf(ref first);
                return ref Unsafe.AddByteOffset(ref first, Slot(CheckedHeader(value), hash.Multiplier, hash.Mask));
            }

            /// <summary>As <see cref="Known(object)"/> for a value, not null, whose entry in <see cref="Cases"/> may be
            /// <paramref name="guess"/>.</summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal static ulong Known(ref Entry first, object value, ref Entry guess)
            {
                if (UsesObjectHeader)
                {
                    nint handle = guess.Handle;
                    ulong known = guess.Known;
                    if (handle == CheckedHeader(value))
                        return known;
                }
                return Known(ref first, value);
            }

            /// <summary>
            /// Writes the ids and the words of up to <paramref name="count"/> values and returns how many it left:
            /// the caller's cursor handles growth, nulls and misses.
            /// </summary>
            // Not inlined: a profile puts the loop into the generated run, where its values have no registers left.
            [MethodImpl(MethodImplOptions.NoInlining)]
            internal int WriteWordBlock(ref byte item, nint stride, int count, ref byte destination, nint offset)
            {
                ref var first = ref Plans();
                ulong multiplier = HashOf(ref first).Multiplier;
                nint mask = HashOf(ref first).Mask;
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
                ref var first = ref Plans();
                ulong multiplier = HashOf(ref first).Multiplier;
                nint mask = HashOf(ref first).Mask;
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

                    if (!TryFindSlot(ref first, HandleOf(value), multiplier, mask, out nint slot))
                        break;
                    ref var entry = ref Unsafe.AddByteOffset(ref first, slot);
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

            /// <summary>The entries of the types, for a loop that keeps their address in a register.</summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal ref Entry Cases() => ref First(_cases);

            /// <summary>As <see cref="Cases"/>, with the plan of each type that has one.</summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal ref Entry Plans() => ref First(_entries);

            /// <summary>Finds the slot of an exact type in <see cref="Cases"/> or <see cref="Plans"/>.</summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal static bool TryFindSlot(ref Entry first, nint handle, out nint slot) =>
                TryFindSlot(ref first, handle, HashOf(ref first).Multiplier, HashOf(ref first).Mask, out slot);

            // Every lookup but that of a word's loop. It probes in place: a loop with a call in it, even one never taken,
            // keeps its values in the registers a call leaves, and the rest on the stack.
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static bool TryFindSlot(ref Entry first, nint handle, ulong multiplier, nint mask, out nint slot)
            {
                slot = Slot(handle, multiplier, mask);
                if (Unsafe.AddByteOffset(ref first, slot).Handle == handle)
                    return true;
                slot = Probe(ref first, handle, slot, mask);
                return slot >= 0;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static ref Entry First(Entry[] entries) =>
                ref Unsafe.Add(ref NinoUnsafe.GetArrayDataReference(entries), 1);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static ref Hash HashOf(ref Entry first) =>
                ref Unsafe.As<Entry, Hash>(ref Unsafe.Subtract(ref first, 1));

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static nint Probe(ref Entry first, nint handle, nint slot, nint mask)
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
