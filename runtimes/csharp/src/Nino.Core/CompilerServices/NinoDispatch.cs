using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core.Internal;

namespace Nino.Core.CompilerServices
{
    /// <summary>The exact types and type ids a generated run dispatch handles without the registry.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public interface INinoSubtypeCases<TBase> where TBase : class
    {
        /// <summary>Writes a known exact type at the cursor, or returns false without writing.</summary>
        bool TryWrite(TBase value, ref NinoWriteCursor cursor, ref Writer writer);

#if NET8_0_OR_GREATER
        bool HasRawPair => false;

        /// <summary>Writes a raw subtype together with its already bound raw key.</summary>
        bool TryWriteRawPair<TKey>(TBase value, ref byte key, ref NinoWriteCursor cursor, ref Writer writer)
            where TKey : struct => false;
#endif

        /// <summary>Writes the known body ordinal when its raw copy plan is unavailable.</summary>
        bool TryWriteMappedBody(int body, TBase value, ref NinoWriteCursor cursor, ref Writer writer) => false;

        /// <summary>Writes a known exact type through the writer alone, for dense runs of non-raw bodies.</summary>
        bool TryWriteBody(TBase value, ref Writer writer) => false;

        /// <summary>Reads a known type id's body into its slot, or returns false without reading.</summary>
        bool TryRead(int id, ref Reader reader, ref TBase value, bool prefixChecked);

        /// <summary>Reads a fixed body whose layout was checked before the run, or returns -1 to leave the item.</summary>
        int TryReadRaw(int id, ref byte source, int available, ref TBase value) => -1;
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

#if NET8_0_OR_GREATER && !ENABLE_IL2CPP
            /// <summary>Whether the validated CoreCLR header can stand in for a runtime type handle.</summary>
            public static readonly bool UsesObjectHeader = ObjectTypes.CanProbeCoreClr(8) &&
                CheckedHeader(new object()) == typeof(object).TypeHandle.Value;
#else
            /// <summary>Whether the validated CoreCLR header can stand in for a runtime type handle.</summary>
            public static readonly bool UsesObjectHeader;
#endif

            /// <summary>The immutable lookup state, which a run can take once before its loop.</summary>
            public Table Lookup { get; }

            /// <summary>Builds the map on the first write that needs it.</summary>
            public WriteMap((Type Type, int Body, int Id)[] cases) : this(cases, preferOrdinals: false) { }

            /// <summary>Builds a map with a dense ordinal lookup for runs that mix generated bodies.</summary>
            public WriteMap((Type Type, int Body, int Id)[] cases, bool preferOrdinals)
            {
                preferOrdinals = preferOrdinals && UsesObjectHeader;
                int capacity = 4;
                int shift = 62;
                while (capacity / 2 < cases.Length)
                {
                    capacity = checked(capacity * 2);
                    shift--;
                }

                // The table owns only handles of types already named by the generated owner.
                // In particular, no miss can publish a handle for a plugin.
                var entries = new (nint Handle, int Body, int Id)[capacity];
                var known = new (nint Handle, int Body, int Id)[cases.Length];
                int uniformPlan = cases.Length != 0 && cases[0].Body < 0 ? cases[0].Body : 0;
                bool overlap = false, otherWidth = false, hasBodies = false;
                for (int i = 0; i < cases.Length; i++)
                {
                    known[i] = (cases[i].Type.TypeHandle.Value, cases[i].Body, cases[i].Id);
                    int width = BodyLength(cases[i].Body);
                    hasBodies |= cases[i].Body >= 0;
                    if (cases[i].Body != uniformPlan)
                        uniformPlan = 0;
                    if (cases[i].Body < 0 && width is >= 8 and <= 16)
                        overlap = true;
                    else if (cases[i].Body < 0)
                        otherWidth = true;
                }

                // Small tables can usually use one probe for every hit. Bound startup work
                // and keep the same storage and exact identity checks if no multiplier fits.
                if (capacity <= 1024)
                {
                    ulong multiplier = FirstMultiplier;
                    for (int size = 0; size < 2; size++)
                    {
                        for (int attempt = 0; attempt < PerfectHashAttempts; attempt++)
                        {
                            if (TryPlace(entries, known, multiplier, shift))
                            {
                                Lookup = new Table(entries, multiplier, shift, probes: false, uniformPlan, overlap && !otherWidth,
                                    overlap || otherWidth, hasBodies, preferOrdinals ? BuildOrdinals(entries, known, multiplier, shift) : null);
                                return;
                            }
                            Array.Clear(entries, 0, entries.Length);
                            multiplier = unchecked(multiplier + 0xD1B54A32D192ED02UL);
                        }
                        if (size == 0)
                        {
                            capacity *= 2;
                            shift--;
                            entries = new (nint Handle, int Body, int Id)[capacity];
                        }
                    }
                }

                int mask = capacity - 1;
                foreach (var entry in known)
                {
                    int slot = Hash(entry.Handle, FirstMultiplier, shift) & mask;
                    while (entries[slot].Handle != 0)
                        slot = (slot + 1) & mask;
                    entries[slot] = entry;
                }
                Lookup = new Table(entries, FirstMultiplier, shift, probes: true, uniformPlan: 0, overlap && !otherWidth,
                    overlap || otherWidth, hasBodies, preferOrdinals ? BuildOrdinals(entries, known, FirstMultiplier, shift) : null);
            }

            // The same slots with the ordinal of the generated body in place of the plan, so a run that takes one jump
            // an element reads one entry for the check and the jump.
            private static (nint Handle, int Body, int Id)[] BuildOrdinals((nint Handle, int Body, int Id)[] entries,
                (nint Handle, int Body, int Id)[] known, ulong multiplier, int shift)
            {
                var ordinals = ((nint Handle, int Body, int Id)[])entries.Clone();
                int mask = entries.Length - 1;
                for (int i = 0; i < known.Length; i++)
                {
                    nint handle = known[i].Handle;
                    int slot = Hash(handle, multiplier, shift) & mask;
                    while (entries[slot].Handle != handle)
                        slot = (slot + 1) & mask;
                    ordinals[slot].Body = i + 1;
                }
                return ordinals;
            }

            private static bool TryPlace((nint Handle, int Body, int Id)[] entries,
                (nint Handle, int Body, int Id)[] known, ulong multiplier, int shift)
            {
                foreach (var entry in known)
                {
                    int slot = Hash(entry.Handle, multiplier, shift) & (entries.Length - 1);
                    if (entries[slot].Handle != 0)
                        return false;
                    entries[slot] = entry;
                }
                return true;
            }

            /// <summary>Returns the body ordinal and wire id, or body zero for an unknown exact type.</summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public (int Body, int Id) Find(object value) => Lookup.Find(value);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static int Hash(nint handle, ulong multiplier, int shift) =>
                (int)(unchecked((ulong)(nuint)handle * multiplier) >> shift);

            /// <summary>A read-only view of the exact-type write table.</summary>
            [EditorBrowsable(EditorBrowsableState.Never)]
            public readonly struct Table
            {
                private readonly (nint Handle, int Body, int Id)[] _entries;
                private readonly ulong _multiplier;
                private readonly int _shift;
                private readonly int _mask;
                private readonly bool _probes;
                internal readonly int UniformPlan;
                internal readonly bool OverlappingWords;
                internal readonly bool HasCopyPlans;
                internal readonly bool HasBodies;
                internal readonly (nint Handle, int Body, int Id)[] Ordinals;

                internal Table((nint Handle, int Body, int Id)[] entries, ulong multiplier, int shift, bool probes,
                    int uniformPlan, bool overlappingWords, bool hasCopyPlans, bool hasBodies,
                    (nint Handle, int Body, int Id)[] ordinals)
                {
                    _entries = entries;
                    _multiplier = multiplier;
                    _shift = shift;
                    _mask = entries.Length - 1;
                    _probes = probes;
                    UniformPlan = uniformPlan;
                    OverlappingWords = overlappingWords;
                    HasCopyPlans = hasCopyPlans;
                    HasBodies = hasBodies;
                    Ordinals = ordinals;
                }

                /// <summary>Returns the body and id of a non-null value, or zeroes on an exact-type miss.</summary>
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                public (int Body, int Id) Find(object value) => Find(value, UsesObjectHeader);

                /// <summary>Looks up a non-null value. Only pass true after checking <see cref="UsesObjectHeader"/>.</summary>
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                public (int Body, int Id) Find(object value, bool useObjectHeader)
                {
#if NET8_0_OR_GREATER && !ENABLE_IL2CPP
                    nint handle = useObjectHeader ? CheckedHeader(value) : value.GetType().TypeHandle.Value;
#else
                    nint handle = value.GetType().TypeHandle.Value;
#endif
                    return Find(ref First(), handle);
                }

                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                internal (int Body, int Id) Find(ref (nint Handle, int Body, int Id) first, nint handle)
                {
                    int slot = Index(handle, _multiplier, _shift, _mask);
                    ref var entry = ref Unsafe.Add(ref first, (nint)(uint)slot);
                    if (entry.Handle == handle)
                        return (entry.Body, entry.Id);
                    if (_probes && entry.Handle != 0)
                        return FindProbed(ref first, handle, slot, _mask);
                    return default;
                }

                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                internal static int Index(nint handle, ulong multiplier, int shift, int mask) =>
                    Hash(handle, multiplier, shift) & mask;

                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                internal void GetHash(out ulong multiplier, out int shift, out int mask, out bool probes)
                {
                    multiplier = _multiplier;
                    shift = _shift;
                    mask = _mask;
                    probes = _probes;
                }

                // Only the cursor's outer loop handles growth and misses. The two ids stay in registers.
                internal int WriteWordBlock(ref byte item, nint stride, int count, ref byte destination, int offset)
                {
                    ref var first = ref First();
                    ulong multiplier = _multiplier;
                    int shift = _shift;
                    int mask = _mask;
                    int i = 0;
                    for (; i + 1 < count; i += 2)
                    {
                        object left = NinoRun.Value<object>(ref item);
                        object right = NinoRun.Value<object>(ref Unsafe.Add(ref item, stride));
                        if (left == null || right == null)
                            break;
                        nint a = CheckedHeader(left), b = CheckedHeader(right);
                        ref var x = ref Unsafe.Add(ref first, (nint)(uint)(Hash(a, multiplier, shift) & mask));
                        ref var y = ref Unsafe.Add(ref first, (nint)(uint)(Hash(b, multiplier, shift) & mask));
                        if (((x.Handle ^ a) | (y.Handle ^ b)) != 0)
                            break;
                        NinoUnsafe.Write(ref destination, PackFourBytes(left, x.Id, offset));
                        NinoUnsafe.Write(ref destination, sizeof(ulong), PackFourBytes(right, y.Id, offset));
                        destination = ref Unsafe.Add(ref destination, 2 * sizeof(ulong));
                        item = ref Unsafe.Add(ref item, stride * 2);
                    }
                    return i;
                }

                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                internal ref (nint Handle, int Body, int Id) First()
                {
#if NET8_0_OR_GREATER
                    return ref MemoryMarshal.GetArrayDataReference(_entries);
#else
                    return ref MemoryMarshal.GetReference(_entries.AsSpan());
#endif
                }

                [MethodImpl(MethodImplOptions.NoInlining)]
                private static (int Body, int Id) FindProbed(ref (nint Handle, int Body, int Id) first,
                    nint handle, int slot, int mask)
                {
                    int match = ProbeIndex(ref first, handle, slot, mask);
                    if (match < 0)
                        return default;
                    ref var entry = ref Unsafe.Add(ref first, match);
                    return (entry.Body, entry.Id);
                }

                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                internal static int ProbeIndex(ref (nint Handle, int Body, int Id) first,
                    nint handle, int slot, int mask)
                {
                    while (true)
                    {
                        slot = (slot + 1) & mask;
                        ref var entry = ref Unsafe.Add(ref first, (nint)(uint)slot);
                        if (entry.Handle == handle)
                            return slot;
                        if (entry.Handle == 0)
                            return -1;
                    }
                }
            }
        }
    }
}
