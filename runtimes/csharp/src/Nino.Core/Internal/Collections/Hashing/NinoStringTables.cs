using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Nino.Core.CompilerServices;

namespace Nino.Core.Internal
{
    /// <summary>
    /// Sets of strings, and dictionaries whose keys are, read by the run loops (<see cref="NinoItemRuns"/>): straight
    /// into the table's entries, linked afterwards, or one element at a time through the table's own add, where its
    /// buckets must be walked for a duplicate as they fill (<see cref="HashTables"/>).
    /// </summary>
    internal static class NinoStringTables
    {
        /// <summary>
        /// Reads <paramref name="length"/> strings (not 0) into <paramref name="set"/>, new or emptied, from the data
        /// at <paramref name="data"/> (<paramref name="end"/> bytes), as UTF-8 where <paramref name="utf8"/>. Returns
        /// the bytes read. Not generic: a set of strings is code shared over its element, and this is its one call.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static int ReadSet(HashSet<string> set, int length, ref byte data, int end, bool utf8)
        {
            bool guarded = HashTables.CanFillStringSet(set, length);
            if (guarded || HashTables.CanInsert(set, length))
                return FillStringSet(set, length, ref data, end, utf8, guarded);

            return utf8
                ? AddStrings<Utf8StringFormatter>(set, length, ref data, end)
                : AddStrings<StringFormatter>(set, length, ref data, end);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int FillStringSet(HashSet<string> set, int count, ref byte data, int end, bool utf8,
            bool guarded)
        {
            var entries = CollectionFields.Run(HashTables.Entries(set), count)
                .Items(CollectionFields.SetEntry<string>.ValueOffset);
            using var fill = new NinoFill<SetTable<string>>(new SetTable<string>(set));
            StringFormatter text = default;
            Utf8StringFormatter utf8Text = default;
            NinoItemRuns.FreshEntries fresh = default;
            int read = utf8
                ? NinoItemRuns.ReadInPlace(in entries, ref utf8Text, ref data, end, fresh)
                : NinoItemRuns.ReadInPlace(in entries, ref text, ref data, end, fresh);
            bool unique = true;
            if (guarded)
                unique = HashTables.LinkStringSet(set, count);
            else
                HashTables.Link(set, count);
            fill.Keep();
            // The strings before the first duplicate stay, as Add would have left them.
            if (!unique)
                NinoThrow.DuplicateKey(set.GetType());
            return read;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int AddStrings<TFormatter>(HashSet<string> set, int length, ref byte data, int end)
            where TFormatter : struct, INinoFormatter =>
            HashTables.Plan<string>.Walks
                ? NinoItemRuns.ReadEach(default(TFormatter), length, ref data, end, new SetAdds(set), default(string))
                : NinoItemRuns.ReadEach(default(TFormatter), length, ref data, end, new GuardedSetAdds(set),
                    default(string));

        private readonly struct GuardedSetAdds : INinoRunStore
        {
            private readonly HashSet<string> _set;

            public GuardedSetAdds(HashSet<string> set) => _set = set;
            public bool Fresh => true;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Stored(ref byte element) =>
                SetTable<string>.Add(_set, Unsafe.As<byte, string>(ref element), walk: false);
        }

        /// <summary>
        /// The strings of a <see cref="HashSet{T}"/> of strings added one at a time as each is read into the one
        /// element (<see cref="SetTable{T}.Add"/>: added and its bucket walked).
        /// </summary>
        internal readonly struct SetAdds : INinoRunStore
        {
            private readonly HashSet<string> _set;
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public SetAdds(HashSet<string> set) => _set = set;

            public bool Fresh
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => true;
            }

            // A call, as the set's Add was from the loop it replaces, on the store's home: inlined into the read loop
            // (the set's hashing and resize), or its fields passed from registers, the loop's state went to the
            // stack (local quick runs: 1,000 strings read 1.3 to 1.5 times as long).
            [MethodImpl(MethodImplOptions.NoInlining)]
            public void Stored(ref byte element) =>
                SetTable<string>.Add(_set, Unsafe.As<byte, string>(ref element), walk: true);
        }

        /// <summary>
        /// A typed scratch pair for a guarded string key and its value. Its members are addressed
        /// directly, so the cursor can promote the fields without writing into a published table.
        /// </summary>
        internal struct StringPair<TValue>
        {
            public string Key;
            public TValue Value;

            internal readonly struct KeyMember : INinoMember
            {
                public int Size => Unsafe.SizeOf<string>();

                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                public ref byte Ref(ref byte item) =>
                    ref Unsafe.As<string, byte>(ref Unsafe.As<byte, StringPair<TValue>>(ref item).Key);
            }

            internal readonly struct ValueMember : INinoMember
            {
                public int Size => Unsafe.SizeOf<TValue>();

                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                public ref byte Ref(ref byte item) =>
                    ref Unsafe.As<TValue, byte>(ref Unsafe.As<byte, StringPair<TValue>>(ref item).Value);
            }
        }

        /// <summary>Adds a pair to a dictionary that guards its own string buckets.</summary>
        internal readonly struct GuardedPairAdds<TValue> : INinoRunStore
        {
            private readonly Dictionary<string, TValue> _dictionary;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public GuardedPairAdds(Dictionary<string, TValue> dictionary) => _dictionary = dictionary;

            public bool Fresh
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => true;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Stored(ref byte element)
            {
                ref var entry = ref Unsafe.As<byte, StringPair<TValue>>(ref element);
                Add(_dictionary, entry.Key, entry.Value);
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            private static void Add(Dictionary<string, TValue> dictionary, string key, TValue value) =>
                MapTable<string, TValue>.AddChecked(dictionary, key, value, walk: false);
        }
    }
}
