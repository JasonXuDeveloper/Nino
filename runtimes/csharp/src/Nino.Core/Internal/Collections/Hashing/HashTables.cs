using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Nino.Core.CompilerServices;
using HashOffsets = Nino.Core.Internal.CollectionViews.HashOffsets;
#if NET8_0_OR_GREATER
using System.Runtime.Intrinsics.Arm;
#else
using System.Runtime.InteropServices;
#endif

namespace Nino.Core.Internal
{
    /// <summary>
    /// Fills a new <see cref="HashSet{T}"/> or <see cref="Dictionary{TKey,TValue}"/> by writing its entries and buckets
    /// directly, as its Add would, without the checks Add repeats per element (the comparer, the free list, the
    /// capacity, the version): a read fills the entries through their run (<see cref="NinoEntries{TEntry,TFormatter,TTable}"/>,
    /// a set's values or a dictionary's pairs: raw values and blocks scattered by the block kernels, others value by
    /// value), then <see cref="Link{T}(HashSet{T}, int)"/> hashes them and links the buckets in one pass (#320, #355).
    /// The collection is created and sized through its public API first (its constructor or EnsureCapacity allocate the
    /// buckets and entries and set the fast-mod multiplier); only the entries, the buckets and the count are written
    /// here, at the offsets <see cref="CollectionViews"/> found. The hashing differs between implementations, and not
    /// along the lines of their fields (Mono's dictionary has .NET Core's fields and buckets but masks hash codes to 31
    /// bits): the bucket is .NET's fast modulo where the table keeps a multiplier (64-bit .NET
    /// 5+), else the remainder; whether hash codes are masked and what a bucket holds for its first entry (its index +
    /// 1, empty 0; or its index, empty -1) are found at startup, as the first of the four that a collection filled here
    /// passes the public API's checks with. None: the formatters add element by element.
    /// <para>
    /// One layer for both (#355): a set and a dictionary are the same table, their entries told apart by where the key
    /// is (the set's value, the dictionary's key) and by the null policy (a set holds null, hashed as 0; a dictionary's
    /// null key is invalid data). The members generic over the collection are thin forwards to it.
    /// </para>
    /// <para>
    /// Hash flooding: every key linked or added here walks its bucket, as Add would, and more than
    /// <see cref="NinoSettings.MaxHashCollisions"/> keys in it is invalid data (keys built to collide would make
    /// reading quadratic). Where the runtime adds them (a collection that is not new, or not sized for the data, a
    /// runtime whose layout or hashing was not found), the bucket of each key it added is walked afterwards
    /// (<see cref="Added{TKey,TValue}"/>), except for string keys of the runtimes that protect those tables themselves
    /// (randomized comparer after 100 collisions).
    /// </para>
    /// </summary>
    internal static partial class HashTables
    {
        /// <summary>The fields of a set's table where <see cref="CollectionViews"/> found them (0, and no multiplier or
        /// comparer, where it did not).</summary>
        internal static readonly HashOffsets SetFields = WithMultiplier(CollectionViews.HashSetOffsets, new HashSet<int>(3));

        /// <summary>As <see cref="SetFields"/>, for a dictionary.</summary>
        internal static readonly HashOffsets MapFields =
            WithMultiplier(CollectionViews.DictionaryOffsets, new Dictionary<int, int>(3));

        /// <summary>
        /// The layout <paramref name="found"/>, with <see cref="HashOffsets.FastMod"/> only where the runtime uses it: 0
        /// in <paramref name="table"/>, which has buckets, means that it takes the remainder. Mono's dictionary has
        /// another field there, and an ordered dictionary on 32 bits leaves its own 0.
        /// </summary>
        internal static HashOffsets WithMultiplier(HashOffsets? found, object table)
        {
            if (found is not { } at)
                return new HashOffsets(0, 0, 0, 0, -1, 0);
            return at.FastMod < 0 || ObjectFields.At<ulong>(table, at.FastMod) != 0
                ? at
                : new HashOffsets(at.Entries, at.Bound, at.Version, at.Buckets, -1, at.Count, at.Comparer);
        }

        // The hashing (mask and bias) each passed its check with, -1 for none.
        private static readonly int SetHashing = CollectionViews.HashSet ? FindHashing(CheckSet) : -1;
        private static readonly int SetMask = Mask(SetHashing), SetBias = Bias(SetHashing);
        private static readonly int MapHashing = CollectionViews.Dictionary ? FindHashing(CheckMap) : -1;
        private static readonly int MapMask = Mask(MapHashing), MapBias = Bias(MapHashing);

        /// <summary>Whether a new <see cref="HashSet{T}"/> is filled and linked here on this runtime (its hashing
        /// found).</summary>
        public static readonly bool Set = SetHashing >= 0;

        /// <summary>As <see cref="Set"/>, for a dictionary.</summary>
        public static readonly bool Map = MapHashing >= 0;

        // Whether the chain of an entry the runtime added can be walked: the layout is known, and for entries with
        // references (laid out by the same rules as the mirrors, as each instantiation is), read back right from a
        // collection the runtime filled, comparing references only: nothing is written through a layout not seen.
        private static readonly bool MapReferenceChains =
            CollectionViews.Dictionary && ObjectTypes.Passes(CheckMapChains);
        private static readonly bool SetReferenceChains =
            CollectionViews.HashSet && ObjectTypes.Passes(CheckSetChains);

        // Entries with references, then string keys (hashed by EqualityComparer<string>.Default, which .NET's tables
        // do not use for them), filled here one key at a time: each checked as the hashing is, through the public API.
        private static readonly bool MapReferences =
            Map && MapReferenceChains && ObjectTypes.Passes(CheckMapReferences);
        private static readonly bool MapStrings = MapReferences && ObjectTypes.Passes(CheckMapStrings);
        private static readonly bool SetReferences =
            Set && SetReferenceChains && ObjectTypes.Passes(CheckSetReferences);
        private static readonly bool SetStrings = SetReferences && ObjectTypes.Passes(CheckSetStrings);

        /// <summary>Whether the runtime protects tables of string keys itself: .NET's dictionaries and sets switch to a
        /// randomized comparer after 100 collisions. Mono and IL2CPP are not counted on.</summary>
#if NET8_0_OR_GREATER
        internal const bool GuardsStrings = true;
#else
        internal static readonly bool GuardsStrings =
            RuntimeInformation.FrameworkDescription.StartsWith(".NET", StringComparison.Ordinal);
#endif

        internal static readonly IEqualityComparer<string> GuardedSetComparer = FindGuardedSetComparer();
        // A fresh string dictionary normally casts its internal comparer on every construction.
        // Reuse the verified instance, including the public default comparer it exposes.
        internal static readonly IEqualityComparer<string> GuardedMapComparer = FindGuardedMapComparer();

        // Hashing 0 to 3: hash codes as they are or masked to 31 bits; a bucket holds its first entry's index + 1 or
        // its index.
        private static int Mask(int hashing) => (hashing & 1) == 0 ? -1 : int.MaxValue;
        private static int Bias(int hashing) => hashing < 2 ? 1 : 0;

        private static int FindHashing(Func<int, bool> check)
        {
            for (int hashing = 0; hashing < 4; hashing++)
                if (ObjectTypes.Passes(() => check(hashing)))
                    return hashing;
            return -1;
        }

        internal readonly struct SetShape : IHashTableShape
        {
            public ref readonly HashOffsets At => ref SetFields;
            public bool IsSet => true;
            public bool LinkFirst => false;
            public int Mask => SetMask;
            public int Bias => SetBias;
            public int MaxCollisions => NinoLimits.MaxHashCollisions;
        }

        internal readonly struct MapShape : IHashTableShape
        {
            public ref readonly HashOffsets At => ref MapFields;
            public bool IsSet => false;
            public bool LinkFirst => false;
            public int Mask => MapMask;
            public int Bias => MapBias;
            public int MaxCollisions => NinoLimits.MaxHashCollisions;
        }

        /// <summary>
        /// What <see cref="CanInsert{TKey,TValue}"/> and <see cref="Added{TKey,TValue}"/> decide from the key and value
        /// types alone, once per pair of types. A reading loop copies them into locals: in the code shared by
        /// reference types, each call to the generic methods costs a runtime lookup, and the calls kept the loop's
        /// state on the stack (a <c>Dictionary&lt;string, string&gt;</c> read: 146 to 173 stack accesses).
        /// </summary>
        public static class Plan<TKey, TValue>
        {
            /// <summary>Whether the map can fill and link its entries directly.</summary>
            public static readonly bool Inserts = Decides(false, typeof(TKey) == typeof(string),
                RuntimeHelpers.IsReferenceOrContainsReferences<TKey>() ||
                RuntimeHelpers.IsReferenceOrContainsReferences<TValue>(), walks: false);

            /// <summary>Whether a key the dictionary added has its bucket walked (<see cref="Walk{TKey,TValue}"/>).</summary>
            public static readonly bool Walks = Decides(false, typeof(TKey) == typeof(string),
                RuntimeHelpers.IsReferenceOrContainsReferences<TKey>() ||
                RuntimeHelpers.IsReferenceOrContainsReferences<TValue>(), walks: true);
        }

        /// <summary>As <see cref="Plan{TKey,TValue}"/>, for a set.</summary>
        public static class Plan<T>
        {
            /// <summary>Whether the set can fill and link its entries directly.</summary>
            public static readonly bool Inserts = Decides(true, typeof(T) == typeof(string),
                RuntimeHelpers.IsReferenceOrContainsReferences<T>(), walks: false);

            /// <summary>Whether an element the set added has its bucket walked (<see cref="Walk{T}"/>).</summary>
            public static readonly bool Walks = Decides(true, typeof(T) == typeof(string),
                RuntimeHelpers.IsReferenceOrContainsReferences<T>(), walks: true);
        }

        // The plan of a set's or a dictionary's entries: string keys of a table that protects itself (GuardsStrings) are
        // left to it (it hashes them faster, non-randomized until it sees collisions, than the default comparer here
        // would, and walks no bucket); others inserted where the hashing (and for references the reference checks)
        // passed, and walked where the chains can be read.
        private static bool Decides(bool set, bool strings, bool references, bool walks)
        {
            bool guards = strings && GuardsStrings;
            if (walks)
                return !guards && (references
                    ? set ? SetReferenceChains : MapReferenceChains
                    : set ? CollectionViews.HashSet : CollectionViews.Dictionary);
            if (strings)
                return (set ? SetStrings : MapStrings) && !guards;
            return (set ? Set : Map) && ((set ? SetReferences : MapReferences) || !references);
        }

        /// <summary>
        /// Whether <paramref name="dictionary"/> can fill and link entries directly: an
        /// empty dictionary with the default comparer, sized for <paramref name="count"/> pairs, on a runtime whose
        /// layout and hashing (for these key and value types) were found. Otherwise the caller adds through the
        /// dictionary and then calls <see cref="Added{TKey,TValue}"/>.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool CanInsert<TKey, TValue>(Dictionary<TKey, TValue> dictionary, int count) =>
            Plan<TKey, TValue>.Inserts && Empty(dictionary, count);

        /// <summary>Whether the set can fill and link its entries directly.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool CanInsert<T>(HashSet<T> set, int count) => Plan<T>.Inserts && Empty(set, count);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool CanFillStringSet(HashSet<string> set, int count) =>
            GuardedSetComparer != null && !NinoLimits.Untrusted && count > 0 && Empty(set, count);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool CanFillNewStringMap(int count, int capacity) =>
            GuardedMapComparer != null && !NinoLimits.Untrusted && count > 0 && capacity == count;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool CanFillStringMap<TValue>(Dictionary<string, TValue> map, int count) =>
            GuardedMapComparer != null && !NinoLimits.Untrusted && count > 0 &&
            ReferenceEquals(ObjectFields.At<IEqualityComparer<string>>(map, MapFields.Comparer), GuardedMapComparer) &&
            Empty(map, count, MapFields);

        // A cleared destination must keep its own comparer and identity. Below the collision limit
        // no bucket can need a randomized replay, even if every key lands in the same bucket.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool CanRefillStringMap<TValue>(Dictionary<string, TValue> map, int count) =>
            count <= 16 && count <= NinoLimits.MaxHashCollisions && CanFillStringMap(map, count);

        /// <summary>
        /// Links the first <paramref name="count"/> entries of a string map with the runtime's own comparer, or, once so
        /// many keys share a bucket that the runtime would randomize its hashing, adds them so that it does.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void LinkStringMap<TValue>(Dictionary<string, TValue> map, int count)
        {
            if (LinkStrings<TValue, MapShape>(map, count, GuardedMapComparer, retryOnFlood: true) != count)
                NinoEntries.Replay(new MapTable<string, TValue>(map), Entries(map), count);
        }

        // Empty, never filled, with the default comparer and sized for count (the flags are checked by the caller:
        // the startup checks use this before the flags are set).
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool Empty<TKey, TValue>(Dictionary<TKey, TValue> dictionary, int count) =>
            ReferenceEquals(dictionary.Comparer, EqualityComparer<TKey>.Default) && Empty(dictionary, count, MapFields);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool Empty<T>(HashSet<T> set, int count) =>
            ReferenceEquals(set.Comparer, EqualityComparer<T>.Default) && Empty(set, count, SetFields);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool Empty(object table, int count, in HashOffsets at)
        {
            var buckets = ObjectFields.At<int[]>(table, at.Buckets);
            // An array of entries, which finding the offset proved: a type check here is a call for each collection.
            var entries = Unsafe.As<byte[]>(ObjectFields.At<object>(table, at.Entries));
            return buckets != null && buckets.Length != 0 && entries != null && entries.Length >= count &&
                   ObjectFields.At<int>(table, at.Bound) == 0;
        }

        /// <summary>
        /// The entries of a dictionary <see cref="CanInsert{TKey,TValue}"/> accepted, for a read that stores its
        /// <c>count</c> pairs into them in order and then calls <see cref="Link{TKey,TValue}"/>: the pairs read into
        /// their places, with no call per pair, and the buckets built in one pass afterwards.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static CollectionFields.MapEntry<TKey, TValue>[] Entries<TKey, TValue>(Dictionary<TKey, TValue> dictionary) =>
            Unsafe.As<CollectionFields.MapEntry<TKey, TValue>[]>(ObjectFields.At<object>(dictionary, MapFields.Entries));

        /// <summary>As <see cref="Entries{TKey,TValue}"/>, for a set <see cref="CanInsert{T}"/> accepted.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static CollectionFields.SetEntry<T>[] Entries<T>(HashSet<T> set) =>
            Unsafe.As<CollectionFields.SetEntry<T>[]>(ObjectFields.At<object>(set, SetFields.Entries));

        /// <summary>
        /// Builds the buckets of a dictionary whose first <paramref name="count"/> entries a read filled
        /// (<see cref="Entries{TKey,TValue}"/>), as its Add would have one key at a time: a null key, a key twice, or
        /// more than <see cref="NinoSettings.MaxHashCollisions"/> keys in a bucket are invalid data (the caller then
        /// empties the dictionary: <see cref="NinoFill{TTable}"/>). Returns the entries linked, fewer only at a key
        /// twice without <paramref name="failOnDuplicate"/>.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int Link<TKey, TValue>(Dictionary<TKey, TValue> dictionary, int count,
            bool failOnDuplicate = true) =>
            Link<TKey, TValue, MapShape>(dictionary, default, count, failOnDuplicate);

        /// <summary>
        /// As <see cref="Link{TKey,TValue}(Dictionary{TKey,TValue}, int, bool)"/>, for a set whose first
        /// <paramref name="count"/> entries a read filled (<see cref="Entries{T}"/>): a value twice, or more than
        /// <see cref="NinoSettings.MaxHashCollisions"/> values in a bucket, are invalid data (the caller then empties
        /// the set: <see cref="NinoFill{TTable}"/>); null is a value.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void Link<T>(HashSet<T> set, int count) => Link<T, T, SetShape>(set, default, count);

        // Link for any table (a set's value is its key again). A class is linked as object, which lies in an entry as
        // it does: nothing that looks a type up is inlined in code shared over it, and the loop then tested its
        // constants for every entry.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int Link<TKey, TValue, TShape>(object table, TShape shape, int count,
            bool failOnDuplicate = true)
            where TShape : struct, IHashTableShape
        {
            if (typeof(TKey).IsValueType)
                return typeof(TValue).IsValueType
                    ? HashLinks<TKey, TValue, TShape>.Link(table, shape, count, null, failOnDuplicate)
                    : HashLinks<TKey, object, TShape>.Link(table, shape, count, null, failOnDuplicate);
            var comparer = EqualityComparer<TKey>.Default;
            return typeof(TValue).IsValueType
                ? HashLinks<object, TValue, TShape>.Link(table, shape, count, comparer, failOnDuplicate)
                : HashLinks<object, object, TShape>.Link(table, shape, count, comparer, failOnDuplicate);
        }

        // As Link, for strings their table hashes with the comparer.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int LinkStrings<TValue, TShape>(object table, int count, IEqualityComparer<string> comparer,
            bool failOnDuplicate = true, bool retryOnFlood = false)
            where TShape : struct, IHashTableShape =>
            typeof(TValue).IsValueType
                ? HashLinks<string, TValue, TShape>.Link(table, default, count, comparer, failOnDuplicate, retryOnFlood)
                : HashLinks<string, object, TShape>.Link(table, default, count, comparer, failOnDuplicate,
                    retryOnFlood);

        // CoreCLR's public comparer unwraps its internal string comparer. Existing buckets must use the stored hash.
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static bool LinkStringSet(HashSet<string> set, int count)
        {
            int linked = LinkStrings<string, SetShape>(set, count,
                ObjectFields.At<IEqualityComparer<string>>(set, SetFields.Comparer), failOnDuplicate: false);
            if (linked != count)
            {
                // The links before a duplicate are already the prefix public Add would have published.
                Array.Clear(Entries(set), linked, count - linked);
                PublishCount(set, linked, in SetFields);
            }
            ObjectFields.At<int>(set, SetFields.Version) += linked;
            return linked == count;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void PublishCount(object table, int count, in HashOffsets at)
        {
            ObjectFields.At<int>(table, at.Bound) = count;
            ObjectFields.At<int>(table, at.Count) = count;
        }

        /// <summary>
        /// Whether a dictionary of <paramref name="count"/> pairs is known to keep to
        /// <see cref="NinoSettings.MaxHashCollisions"/> without a walk of its buckets: together they hold as many keys
        /// beyond their first as there are more pairs than buckets in use, so none holds more than that alone. False
        /// proves nothing: random keys collide more often from some 270 pairs on, keys that count up hardly ever.
        /// </summary>
        internal static bool FewCollisions<TKey, TValue>(Dictionary<TKey, TValue> dictionary, int count)
        {
            int collisions = count - 1;
#if NET8_0_OR_GREATER
            if (collisions > NinoLimits.MaxHashCollisions && Map)
            {
                ReadOnlySpan<int> buckets = ObjectFields.At<int[]>(dictionary, MapFields.Buckets);
                // An empty bucket holds the index before the first entry's.
                collisions = count - (buckets.Length - buckets.Count(MapBias - 1));
            }
#endif
            return collisions <= NinoLimits.MaxHashCollisions;
        }

        /// <summary>
        /// Leaves a table whose entries a read filled (<see cref="Entries{TKey,TValue}"/>) empty, as it was before: its
        /// entries and buckets cleared, so no reference the read stored stays reachable from it, and its count, which a
        /// nested read or a replay may have raised.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void Unlink(object table, in HashOffsets at)
        {
            var buckets = ObjectFields.At<int[]>(table, at.Buckets);
            var entries = Unsafe.As<Array>(ObjectFields.At<object>(table, at.Entries));
            Array.Clear(buckets, 0, buckets.Length);
            Array.Clear(entries, 0, entries.Length);
            PublishCount(table, 0, in at);
        }

        /// <summary>
        /// After the dictionary itself added <paramref name="key"/>, read from the data: throws when more than
        /// <see cref="NinoSettings.MaxHashCollisions"/> other keys share its bucket. The bucket is found by the
        /// dictionary's comparer where the hashing is known (<see cref="Map"/>), else the key is taken to be the last
        /// entry, which it is when no entry is free (none removed since the dictionary was filled from empty). Nothing
        /// where the chain cannot be walked, and for string keys of a runtime that protects the table itself.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Added<TKey, TValue>(Dictionary<TKey, TValue> dictionary, TKey key)
        {
            if (Plan<TKey, TValue>.Walks)
                Walk(dictionary, key);
        }

        /// <summary>Walks the bucket of <paramref name="key"/>, which the dictionary added (<see cref="Plan{TKey,TValue}.Walks"/>).</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void Walk<TKey, TValue>(Dictionary<TKey, TValue> dictionary, TKey key) =>
            HashLinks<TKey, TValue, MapShape>.Walk(dictionary, key, dictionary.Comparer, dictionary.Count, Map);

        /// <summary>Walks the bucket of <paramref name="value"/>, which the set added (<see cref="Plan{T}.Walks"/>).</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void Walk<T>(HashSet<T> set, T value) =>
            HashLinks<T, T, SetShape>.Walk(set, value, set.Comparer, set.Count, Set);

        /// <summary>
        /// The bucket of a hash code: .NET's fast modulo where the table keeps a multiplier (64-bit .NET 5+), or one
        /// from <see cref="FastModMultiplier"/>, else the remainder. Exact for every hash and a length up to
        /// int.MaxValue.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static uint Bucket(uint hash, uint length, ulong multiplier) =>
            multiplier != 0 ? (uint)FastBucket(hash, length, multiplier) : hash % length;

        /// <summary>
        /// The remainder of the hash by two multiplications: the multiplier is 2^64 / length, rounded up, so the low
        /// half of its product with the hash is the remainder's share of length, and the high half of that times
        /// length the remainder (exact for all 32-bit operands). Arm64 computes that half in one instruction. x64 does
        /// in a fixed register (mulx reads rdx), for which the link loop kept a hash on the stack, so it takes .NET's
        /// form as the others do: the upper 32 bits of the share, rounded up by the addition.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static ulong FastBucket(uint hash, nuint length, ulong multiplier)
        {
#if NET8_0_OR_GREATER
            if (ArmBase.Arm64.IsSupported)
                return ArmBase.Arm64.MultiplyHigh(multiplier * hash, length);
#endif
            // The shifts already zero-extend. Express the last operation as a multiply-add for Arm64.
            return ((((multiplier * hash) >> 32) * length) + length) >> 32;
        }

        /// <summary>
        /// The multiplier of <see cref="Bucket"/> for <paramref name="length"/> (.NET's HashHelpers.GetFastModMultiplier)
        /// in a 64-bit process, where the 64-bit multiplications are cheaper than a division; 0 (the remainder) in a
        /// 32-bit one.
        /// </summary>
        internal static ulong FastModMultiplier(uint length) => NinoUnsafe.Is64Bit ? ulong.MaxValue / length + 1 : 0;
    }
}
