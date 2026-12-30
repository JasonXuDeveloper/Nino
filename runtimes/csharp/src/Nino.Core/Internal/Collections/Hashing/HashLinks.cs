using System;
using System.Collections;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Nino.Core.CompilerServices;
using HashOffsets = Nino.Core.Internal.CollectionViews.HashOffsets;

namespace Nino.Core.Internal
{
    /// <summary>
    /// What a hash table filled by a read looks like: a type, its members JIT-time constants once the startup checks
    /// ran, so that the one link of them all tests nothing of it for each entry.
    /// </summary>
    internal interface IHashTableShape
    {
        /// <summary>Where the table's fields are.</summary>
        ref readonly HashOffsets At { get; }

        /// <summary>Whether an entry is a <see cref="CollectionFields.SetEntry{T}"/>, its value the key and null one,
        /// hashed as 0; else a <see cref="CollectionFields.MapEntry{TKey,TValue}"/>, whose null key is invalid
        /// data.</summary>
        bool IsSet { get; }

        /// <summary>Whether a map entry's two integers lie the other way round, the link before the hash
        /// code.</summary>
        bool LinkFirst { get; }

        /// <summary>The bits of a hash code the table keeps.</summary>
        int Mask { get; }

        /// <summary>What a bucket holds beyond the index of its first entry; an empty one holds one less.</summary>
        int Bias { get; }

        /// <summary>How many other keys an entry may find in its bucket.</summary>
        int MaxCollisions { get; }
    }

    // Apart from HashTables.Plan: the startup checks link too, and would have fixed the plan of their own keys while
    // the flags it reads were still false. Fields, as .NET 8's JIT calls for IsPrimitive, and constants only for a key
    // without references, so their users ask RuntimeHelpers.IsReferenceOrContainsReferences first, each where it
    // branches: what a property answers is known once it is inlined, and by then the arm not taken was inlined too.
    internal static class KeyKind<TKey>
    {
        /// <summary>Whether the key is an integer: its hash and its Equals are never calls (a float's are, in a loop
        /// the JIT compiled while it had only seen sets of one value), and comparing it costs what comparing its hash
        /// code does.</summary>
        public static readonly bool Integer = IsInteger(typeof(TKey));

        /// <summary>Whether the key is an integer or a nullable one (a <see cref="NinoNullable{T}"/> too): its hash is
        /// never a call.</summary>
        public static readonly bool Plain = IsInteger(typeof(TKey)) || typeof(TKey).IsGenericType &&
            typeof(TKey).GetGenericTypeDefinition() is var definition &&
            (definition == typeof(Nullable<>) || definition == typeof(NinoNullable<>)) &&
            IsInteger(typeof(TKey).GetGenericArguments()[0]);

        private static bool IsInteger(Type type) =>
            (type.IsPrimitive || type.IsEnum) && type != typeof(float) && type != typeof(double);
    }

    /// <summary>
    /// The one link of every hash table a read fills (<see cref="HashTables"/>, #355): hashes the keys of its entries,
    /// each read from its block just before where that is the cheaper way, and puts every entry into its bucket, as the
    /// table's Add would. A set and a dictionary are the same table (a set's value is its key again), told apart by
    /// <typeparamref name="TShape"/>. Their entries are reached through Unsafe.As on the mirror: fields at offsets the
    /// JIT knows in code shared over a class, where members of a struct telling the entries apart were not inlined
    /// (asm.py: the link of a Dictionary&lt;int, string&gt; 253 to 999 bytes, 1 to 51 stack accesses).
    /// </summary>
    internal static class HashLinks<TKey, TValue, TShape> where TShape : struct, IHashTableShape
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ref int HashCode(ref byte entry) => ref default(TShape).IsSet
            ? ref Unsafe.As<byte, CollectionFields.SetEntry<TKey>>(ref entry).HashCode
            : ref default(TShape).LinkFirst
                ? ref Unsafe.As<byte, CollectionFields.MapEntry<TKey, TValue>>(ref entry).Next
                : ref Unsafe.As<byte, CollectionFields.MapEntry<TKey, TValue>>(ref entry).HashCode;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ref int Next(ref byte entry) => ref default(TShape).IsSet
            ? ref Unsafe.As<byte, CollectionFields.SetEntry<TKey>>(ref entry).Next
            : ref default(TShape).LinkFirst
                ? ref Unsafe.As<byte, CollectionFields.MapEntry<TKey, TValue>>(ref entry).HashCode
                : ref Unsafe.As<byte, CollectionFields.MapEntry<TKey, TValue>>(ref entry).Next;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ref TKey Key(ref byte entry) => ref default(TShape).IsSet
            ? ref Unsafe.As<byte, CollectionFields.SetEntry<TKey>>(ref entry).Value
            : ref Unsafe.As<byte, CollectionFields.MapEntry<TKey, TValue>>(ref entry).Key;

        private static int Stride
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(TShape).IsSet
                ? Unsafe.SizeOf<CollectionFields.SetEntry<TKey>>()
                : Unsafe.SizeOf<CollectionFields.MapEntry<TKey, TValue>>();
        }

        // How keys hash, null as 0, and compare. The key's type tells: values by their default comparer; strings by the
        // one of their table, which hashes as no public one does; any other class, linked as object, by the default
        // comparer of its type, whose hash is GetHashCode's. No type parameter for it: in code shared over a class in a
        // key, as (string, int), the members of one stayed calls behind two lookups each.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int Hash(object comparer, scoped ref TKey key)
        {
            // A struct's own GetHashCode, which its comparer calls too, with a copy of the key.
            if (typeof(TKey).IsValueType)
                return !RuntimeHelpers.IsReferenceOrContainsReferences<TKey>() && KeyKind<TKey>.Integer
                    ? EqualityComparer<TKey>.Default.GetHashCode(key!)
                    : key!.GetHashCode();
            object value = key;
            if (value == null)
                return 0;
            return typeof(TKey) == typeof(string)
                ? Unsafe.As<IEqualityComparer<string>>(comparer).GetHashCode(Unsafe.As<string>(value))
                : value.GetHashCode();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool Same(object comparer, TKey x, TKey y)
        {
            if (typeof(TKey).IsValueType)
                return EqualityComparer<TKey>.Default.Equals(x, y);
            return typeof(TKey) == typeof(string)
                ? Unsafe.As<IEqualityComparer<string>>(comparer).Equals(Unsafe.As<string>(x), Unsafe.As<string>(y))
                : Unsafe.As<IEqualityComparer>(comparer).Equals(x, y);
        }

        // The first entry of the table: every array's elements start at the same offset.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ref byte First(object table) => ref NinoUnsafe.GetArrayDataReference(
            Unsafe.As<byte[]>(ObjectFields.At<object>(table, default(TShape).At.Entries)));

        /// <summary>
        /// Links the first <paramref name="count"/> entries, filled before. Returns how many, fewer only where
        /// <see cref="LinkEntry"/> returned false. Keys that are classes need the comparer they are linked by.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int Link(object table, TShape shape, int count, object comparer = null,
            bool failOnDuplicate = true, bool retryOnFlood = false) =>
            Link<byte, UnmanagedFormatter<byte>>(table, shape, count, comparer, ref Unsafe.NullRef<byte>(),
                decode: false, failOnDuplicate, retryOnFlood);

        /// <summary>
        /// As <see cref="Link"/>, for entries without references, each read from the block at <paramref name="source"/>
        /// as it is linked.
        /// </summary>
        // A method of its own, not inlined into the fill around it: in one with more than 256 locals the JIT leaves
        // calls that nothing tells it to inline, as the hash of three longs (a set of 67: 1,078 cycles, 2,154 there).
        // The size of a block is not an argument: the type arguments tell it, and x64 has no register for it.
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void LinkBlock<TEntry, TFormatter>(object table, int count, scoped ref byte source)
            where TFormatter : struct, INinoFormatter<TEntry> =>
            Link<TEntry, TFormatter>(table, default, count, null, ref source, decode: true, failOnDuplicate: true,
                retryOnFlood: false);

        // The one pass: with decode the entries are read in it, a pass of their own costing more than the reads. The
        // entries linked are counted in the table if they are all.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int Link<TEntry, TFormatter>(object table, TShape shape, int count, object comparer,
            scoped ref byte source, bool decode, bool failOnDuplicate, bool retryOnFlood)
            where TFormatter : struct, INinoFormatter<TEntry>
        {
            ref readonly HashOffsets at = ref shape.At;
            var buckets = ObjectFields.At<int[]>(table, at.Buckets);
            // A table with the field has its multiplier once it has buckets (HashTables.WithMultiplier), and where the
            // field lies is a JIT-time constant, while the multiplier itself was tested for every entry.
            bool fast = at.FastMod >= 0;
            ulong multiplier = fast ? ObjectFields.At<ulong>(table, at.FastMod) : 0;
            nuint length = (uint)buckets.Length;
            int stride = Stride, mask = shape.Mask, bias = shape.Bias;
            int size = decode ? NinoKind.Stride<TEntry, TFormatter>() : 0;
            ref int first = ref buckets[0];
            ref byte entry = ref First(table);
            int i = 0;
            // Two entries a round, both buckets found before either is linked: the second bucket's head is read after
            // the first entry is in. Not for classes, whose hash is a call that a second entry's state would have to
            // live across, and decoding only where a round stays small enough to be inlined whole: not keys hashed by
            // a call, nor entries whose bytes are checked.
            if (typeof(TKey).IsValueType &&
                (!decode || KeyKind<TKey>.Plain && !NinoBlockPlan<TEntry, TFormatter>.Rejects))
            {
                for (int last = count - 1; i < last; i += 2)
                {
                    ref byte next = ref Unsafe.Add(ref entry, stride);
                    int hash = HashNext<TEntry, TFormatter>(table, comparer, ref entry, ref source, decode);
                    nint bucket = BucketOf(hash & mask, ref entry, length, multiplier, fast);
                    hash = HashNext<TEntry, TFormatter>(table, comparer, ref next, ref Unsafe.Add(ref source, size),
                        decode);
                    nint nextBucket = BucketOf(hash & mask, ref next, length, multiplier, fast);
                    source = ref Unsafe.Add(ref source, 2 * size);
                    if (!LinkEntry(table, comparer, ref first, bucket, ref entry, i, ref entry, i, bias,
                            failOnDuplicate, retryOnFlood))
                        return i;
                    // Walked from entry, so that next is not kept across the comparer's calls too.
                    if (!LinkEntry(table, comparer, ref first, nextBucket, ref next, i + 1, ref entry, i, bias,
                            failOnDuplicate, retryOnFlood))
                        return i + 1;
                    entry = ref Unsafe.Add(ref entry, 2 * stride);
                }
            }

            for (; i < count; i++)
            {
                int hash = HashNext<TEntry, TFormatter>(table, comparer, ref entry, ref source, decode);
                source = ref Unsafe.Add(ref source, size);
                nint bucket = BucketOf(hash & mask, ref entry, length, multiplier, fast);
                if (!LinkEntry(table, comparer, ref first, bucket, ref entry, i, ref entry, i, bias, failOnDuplicate,
                        retryOnFlood))
                    return i;
                entry = ref Unsafe.Add(ref entry, stride);
            }

            HashTables.PublishCount(table, count, in at);
            return count;
        }

        /// <summary>
        /// The hash code of the key of the entry a pass links next, the entry read into its place first with
        /// <paramref name="decode"/>. A struct is hashed as a local, which the JIT inlines more of than of one behind a
        /// reference, and taken from its bytes in the block where they lead it: loaded from the entry, it waited for
        /// its own store (0.7 of 2.4 cycles an entry on Arm64).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int HashNext<TEntry, TFormatter>(object table, object comparer, scoped ref byte entry,
            scoped ref byte source, bool decode)
            where TFormatter : struct, INinoFormatter<TEntry>
        {
            if (decode)
                default(TFormatter).ReadBlock(ref Unsafe.As<byte, TEntry>(ref entry), ref source);
            if (RuntimeHelpers.IsReferenceOrContainsReferences<TKey>())
                return HashRead(table, comparer, ref Key(ref entry));
            TKey key = decode && KeyBytes<TEntry, TFormatter>.Lead ? NinoUnsafe.Read<TKey>(ref source) : Key(ref entry);
            return HashRead(table, comparer, ref key);
        }

        // The hash code of a key read from the data: null is a set's value, and invalid as a map's key.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int HashRead(object table, object comparer, scoped ref TKey key)
        {
            if (!default(TShape).IsSet && NinoUnsafe.IsNull(key))
                NinoThrow.NullKey(table);
            return Hash(comparer, ref key);
        }

        private static class KeyBytes<TEntry, TFormatter> where TFormatter : struct, INinoFormatter<TEntry>
        {
            /// <summary>Whether an entry's block starts with its key as the key lies in the entry (it does not with
            /// padding, or in a format of the key's own): a JIT-time constant.</summary>
            public static readonly bool Lead = Leads();

            private static bool Leads()
            {
                int size = Unsafe.SizeOf<TKey>(), key = default(TShape).IsSet
                    ? CollectionFields.SetEntry<TKey>.ValueOffset
                    : CollectionFields.MapEntry<TKey, TValue>.KeyOffset;
                int block = NinoBlockPlan<TEntry, TFormatter>.Size;
                var runs = NinoBlockPlan<TEntry, TFormatter>.Description?.Runs(block, Unsafe.SizeOf<TEntry>());
                for (int i = 0; i < runs?.Length; i += 3)
                    if (runs[i + 1] < size && runs[i] - runs[i + 1] != key)
                        return false;
                return runs != null && block >= size;
            }
        }

        /// <summary>
        /// The bucket of an entry, its key's hash code stored and no link: both at once (one instruction on Arm64), and
        /// before the multiplications, which may then destroy the register that held the hash code.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static nint BucketOf(int hash, scoped ref byte entry, nuint length, ulong multiplier, bool fast)
        {
            Next(ref entry) = -1;
            HashCode(ref entry) = hash;
            return fast
                ? (nint)HashTables.FastBucket((uint)hash, length, multiplier)
                : (nint)((uint)hash % (uint)length);
        }

        /// <summary>
        /// Links the entry at <paramref name="index"/> into its bucket (<see cref="BucketOf"/>), the step of every
        /// table filled here: puts it first in the chain <paramref name="bucket"/> starts, once it walked the entries
        /// there. Its key a second time, or more than <see cref="IHashTableShape.MaxCollisions"/> other keys, are
        /// invalid data; false, with the bucket as it was, for a second key without
        /// <paramref name="failOnDuplicate"/>, and, with <paramref name="retryOnFlood"/>, for as many others as make
        /// the runtime randomize its strings' hashing. An empty bucket (the index before the first entry's), the
        /// common case, leaves the entry without a link and skips the walk, which therefore takes the key and the hash
        /// code from the entry: neither holds a register of the loop. The walk finds an entry from
        /// <paramref name="origin"/>, the one at <paramref name="originIndex"/>: an address the caller's loop keeps
        /// anyway.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool LinkEntry(object table, object comparer, ref int first, nint bucket,
            scoped ref byte entry, int index, scoped ref byte origin, int originIndex, int bias, bool failOnDuplicate,
            bool retryOnFlood)
        {
            // The bucket by its index among those from first: one register, scaled in the load and in the store.
            int head = Unsafe.Add(ref first, bucket);
            if (head != bias - 1)
            {
                int left = default(TShape).MaxCollisions;
                // Add must be able to switch comparers even with a higher configured limit.
                if (retryOnFlood)
                    left = Math.Min(left, 100);
                int stride = Stride, other = head - bias;
                Next(ref entry) = other;
                bool integer = !RuntimeHelpers.IsReferenceOrContainsReferences<TKey>() && KeyKind<TKey>.Integer;
                TKey key = Key(ref entry);
                int hash = integer ? 0 : HashCode(ref entry);
                do
                {
                    if (--left < 0)
                    {
                        if (retryOnFlood)
                            return false;
                        NinoThrow.HashFlood(table.GetType());
                    }
                    ref byte linked = ref Unsafe.AddByteOffset(ref origin, (nint)(other - originIndex) * stride);
                    // The hash code first: a struct's Equals may be a call.
                    if ((integer || HashCode(ref linked) == hash) && Same(comparer, Key(ref linked), key))
                    {
                        if (failOnDuplicate)
                            NinoThrow.DuplicateKey(table.GetType());
                        return false;
                    }
                    other = Next(ref linked);
                } while (other >= 0);
            }

            Unsafe.Add(ref first, bucket) = index + bias;
            return true;
        }

        /// <summary>
        /// Walks the bucket of <paramref name="key"/>, which the table added, <paramref name="count"/> of its entries
        /// in use: throws when more than <see cref="NinoSettings.MaxHashCollisions"/> other keys share it. Without the
        /// table's hashing (<paramref name="hashed"/>) the key is the last entry, if none is free.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void Walk(object table, TKey key, IEqualityComparer<TKey> comparer, int count, bool hashed)
        {
            TShape shape = default;
            ref readonly HashOffsets at = ref shape.At;
            ref byte first = ref First(table);
            int stride = Stride;
            int bound = ObjectFields.At<int>(table, at.Bound);
            int other, left = NinoLimits.MaxHashCollisions;
            if (hashed)
            {
                // The whole chain, the key's own entry included.
                var buckets = ObjectFields.At<int[]>(table, at.Buckets);
                ulong multiplier = at.FastMod >= 0 ? ObjectFields.At<ulong>(table, at.FastMod) : 0;
                int hash = (NinoUnsafe.IsNull(key) ? 0 : comparer.GetHashCode(key)) & shape.Mask;
                other = buckets[(int)HashTables.Bucket((uint)hash, (uint)buckets.Length, multiplier)] - shape.Bias;
                left++;
            }
            else if (count == bound)
                other = Next(ref Unsafe.Add(ref first, (nint)(bound - 1) * stride));
            else
                return;

            for (; other >= 0; other = Next(ref Unsafe.Add(ref first, (nint)other * stride)))
                if (--left < 0)
                    NinoThrow.HashFlood(table.GetType());
        }
    }
}
