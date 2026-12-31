using System.Runtime.CompilerServices;
using Nino.Core.CompilerServices;

namespace Nino.Core.Internal
{
    /// <summary>
    /// The rest of a composite's plan (<see cref="NinoItems"/>): the items before <c>tail</c> in wire order, each wrapping
    /// the chain after it, the composite's chain handed to the item loops at the plan's end. Implemented explicitly:
    /// for a public method with an <c>in</c> parameter the compiler puts a method of its own, which the JIT is not told
    /// to inline, between each node and the next.
    /// </summary>
    internal interface INinoItemPlan
    {
        /// <summary>Writes the run, each element this plan's items then <paramref name="tail"/>.</summary>
        void Write<TTail>(scoped in NinoRun run, TTail tail, ref Writer writer) where TTail : struct, INinoItem;

        /// <summary>Reads the run in place, each element this plan's items then <paramref name="tail"/>; returns the
        /// bytes read. Not generic over a store: a second type parameter of a node's method cost an instantiating stub
        /// per node over a class item (asm.py, List&lt;(string, int, string)&gt;).</summary>
        int Read<TTail>(scoped in NinoRun run, TTail tail, ref byte data, int end) where TTail : struct, INinoItem;
    }

    /// <summary>
    /// The end of a plan: the chain composed, the run moved by the item loops. Not generic, so code shared over a class
    /// calls it directly and inlines it.
    /// </summary>
    internal readonly struct NinoItemPlanEnd : INinoItemPlan
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        void INinoItemPlan.Write<TTail>(scoped in NinoRun run, TTail tail, ref Writer writer) =>
            NinoItemRuns.Write(run, tail, ref writer);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        int INinoItemPlan.Read<TTail>(scoped in NinoRun run, TTail tail, ref byte data, int end) =>
            NinoItemRuns.Read(run, tail, ref data, end, default(NinoItemRuns.InPlace));
    }

    /// <summary>
    /// The end of a plan over a run with a key in front of each element (<see cref="NinoRun.Key"/>): the key one more
    /// item of the chain. A dictionary's or a pair's values that are composites of items are moved by it.
    /// </summary>
    internal readonly struct NinoKeyedPlanEnd : INinoItemPlan
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        void INinoItemPlan.Write<TTail>(scoped in NinoRun run, TTail tail, ref Writer writer) =>
            Write(run, tail, ref writer);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        int INinoItemPlan.Read<TTail>(scoped in NinoRun run, TTail tail, ref byte data, int end) =>
            Read(run, tail, ref data, end);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write<TTail>(scoped in NinoRun run, TTail tail, ref Writer writer)
            where TTail : struct, INinoItem
        {
            // The key's kind is asked once per run: as data in the loop it took 16 instructions and 4 stack accesses an
            // entry, and its string encoder beside the items' own used up the JIT's inlining.
            int key = NinoRun.KeySize(run.Key);
            if (key == sizeof(int))
                WriteKeyed<NinoStructItem<int>, TTail>(run, tail, ref writer);
            else if (key == NinoItems.StringKey)
                WriteKeyed<NinoUtf16Item, TTail>(run, tail, ref writer);
            else
                WriteMemoryKeyed(run, tail, ref writer);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteKeyed<TKey, TItem>(NinoRun run, TItem item, ref Writer writer)
            where TKey : struct, INinoItem where TItem : struct, INinoItem =>
            NinoItemRuns.Write(run, new NinoItemAt<NinoOffset, TKey, TItem>(new(run.Key >> 8), item), ref writer);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteMemoryKeyed<TItem>(NinoRun run, TItem item, ref Writer writer)
            where TItem : struct, INinoItem =>
            NinoItemRuns.Write(run, new NinoKeyedItem<TItem>(run.Key, item), ref writer);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int Read<TTail>(scoped in NinoRun run, TTail tail, ref byte data, int end)
            where TTail : struct, INinoItem
        {
            int key = NinoRun.KeySize(run.Key);
            var at = new NinoOffset(run.Key >> 8);
            if (key == sizeof(int))
                return NinoItemRuns.Read(run, new NinoItemAt<NinoOffset, NinoStructItem<int>, TTail>(at, tail),
                    ref data, end, default(NinoItemRuns.InPlace));
            if (key == NinoItems.StringKey)
                return NinoItemRuns.Read(run, new NinoItemAt<NinoOffset, NinoUtf16Item, TTail>(at, tail),
                    ref data, end, default(NinoItemRuns.InPlace));
            return NinoItemRuns.Read(run, new NinoKeyedItem<TTail>(run.Key, tail), ref data, end,
                default(NinoItemRuns.InPlace));
        }
    }

    /// <summary>
    /// The end of the plan of a class whose items lie at known places in its objects (a <c>Tuple</c>,
    /// <see cref="TupleFields{T1,T2}"/>): each element the run's key (<see cref="NinoRun.Key"/>) and the object with its
    /// items, so that a dictionary of tuples is one chain of items moved by the item loops as every other pair is.
    /// </summary>
    internal readonly struct NinoObjectPlanEnd : INinoItemPlan
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        void INinoItemPlan.Write<TTail>(scoped in NinoRun run, TTail tail, ref Writer writer) =>
            NinoKeyedPlanEnd.Write(run, new NinoObjectItem<TTail>(tail), ref writer);

        int INinoItemPlan.Read<TTail>(scoped in NinoRun run, TTail tail, ref byte data, int end)
        {
            // The objects have no setters: their formatter makes them.
            NinoThrow.MissingCapability(null, nameof(INinoItemPlan.Read));
            return 0;
        }

        /// <summary>
        /// Whether <paramref name="sample"/> keeps each of its items (<c>int</c>, <c>long</c>, <c>byte</c> or a
        /// reference) at its place in <paramref name="offsets"/>: the proof of a class that mirrors its fields.
        /// </summary>
        internal static bool Holds(ITuple sample, params int[] offsets)
        {
            bool holds = sample.Length == offsets.Length;
            for (int i = 0; holds && i < offsets.Length; i++)
                holds = sample[i] switch
                {
                    int value => ObjectFields.At<int>(sample, offsets[i]) == value,
                    long value => ObjectFields.At<long>(sample, offsets[i]) == value,
                    byte value => ObjectFields.At<byte>(sample, offsets[i]) == value,
                    var target => ObjectFields.Holds(sample, offsets[i], target),
                };
            return holds;
        }
    }

    /// <summary>The key <see cref="NinoRun.Key"/> describes, its memory, then <typeparamref name="TItem"/> at the
    /// element: what <see cref="NinoRun.WriteKey"/> and a value's formatter write, as one item.</summary>
    internal readonly struct NinoKeyedItem<TItem> : INinoItem where TItem : struct, INinoItem
    {
        private readonly int _key;
        private readonly TItem _item;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NinoKeyedItem(int key, TItem item)
        {
            _key = key;
            _item = item;
        }

        public int FixedBytes
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => NinoRun.KeySize(_key) + _item.FixedBytes;
        }

        public NinoLeaves Leaves => NinoLeaves.None;

        public int WriteSpace
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => NinoRun.KeySize(_key) + _item.WriteSpace;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int UnsafeWrite(ref byte item, ref NinoWriteCursor cursor, int at, int space, int open,
            ref Writer writer)
        {
            int size = NinoRun.KeySize(_key);
            ref byte destination = ref Unsafe.Add(ref cursor.Peek(out _), at);
            ref byte key = ref NinoRun.KeyAddress(ref item, _key);
            if (size == sizeof(long))
                Unsafe.WriteUnaligned(ref destination, Unsafe.ReadUnaligned<long>(ref key));
            else
                NinoUnsafe.Copy(ref destination, ref key, (uint)size);
            return _item.UnsafeWrite(ref item, ref cursor, at + size, space, open, ref writer);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool UnsafeRead(ref NinoReadCursor cursor, ref byte item, bool fresh)
        {
            int size = NinoRun.KeySize(_key);
            ref byte source = ref cursor.Take(size);
            ref byte key = ref NinoRun.KeyAddress(ref item, _key);
            if (size == sizeof(long))
                Unsafe.WriteUnaligned(ref key, Unsafe.ReadUnaligned<long>(ref source));
            else
                NinoUnsafe.Copy(ref key, ref source, (uint)size);
            return _item.UnsafeRead(ref cursor, ref item, fresh);
        }
    }

    /// <summary>
    /// The object an element refers to: null, or its presence byte and <typeparamref name="TItems"/> at their places in
    /// it. The object's type is no type argument: code generic over it would be shared over the class, each item an
    /// indirect call per element. Written only.
    /// </summary>
    internal readonly struct NinoObjectItem<TItems> : INinoItem where TItems : struct, INinoItem
    {
        private readonly TItems _items;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NinoObjectItem(TItems items) => _items = items;

        public int FixedBytes => 0;

        public NinoLeaves Leaves => NinoLeaves.None;

        public int WriteSpace
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => 1 + _items.WriteSpace;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int UnsafeWrite(ref byte item, ref NinoWriteCursor cursor, int at, int space, int open,
            ref Writer writer)
        {
            object value = Unsafe.As<byte, object>(ref item);
            ref byte flag = ref Unsafe.Add(ref cursor.Peek(out _), at);
            if (value == null)
            {
                flag = NinoWire.Null;
                cursor.Advance(at + 1);
                return 0;
            }

            flag = NinoWire.NotNull;
            int end = _items.UnsafeWrite(ref ObjectFields.At<byte>(value, 0), ref cursor, at + 1, space, open,
                ref writer);
            if (end != 0)
                cursor.Advance(end);
            return 0;
        }

        public bool UnsafeRead(ref NinoReadCursor cursor, ref byte item, bool fresh)
        {
            NinoThrow.MissingCapability(null, nameof(UnsafeRead));
            return true;
        }
    }

    /// <summary>
    /// An item of a plan (<see cref="NinoItems"/>), declared from the composite's last item to its first (that one
    /// starts the chain, <see cref="WriteLast"/>): <typeparamref name="T"/> through <typeparamref name="TFormatter"/>
    /// at its offset, its bottom item picked in its own methods and put in front of the chain it is given, then
    /// <typeparamref name="TNext"/>, the items before it.
    /// </summary>
    internal readonly struct NinoItemPlan<T, TFormatter, TNext> : INinoItemPlan
        where TFormatter : struct, INinoFormatter<T>
        where TNext : struct, INinoItemPlan
    {
        private readonly int _at;
        private readonly TNext _next;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NinoItemPlan(int at, TNext next)
        {
            _at = at;
            _next = next;
        }

        // The pick written out here, as Write's of a pair: in a node over a class item (code shared over it) a call to a
        // static generic method instantiated over that item takes a lookup and is never inlined, which cost a second
        // call per node and run (asm.py: List<(string, int, string)>'s first node 225 to 371 bytes, an instantiating
        // stub).
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        void INinoItemPlan.Write<TTail>(scoped in NinoRun run, TTail tail, ref Writer writer)
        {
            var at = new NinoOffset(_at);
            if (NinoCursor.FormatterItem<TFormatter>())
                _next.Write(run, new NinoItemAt<NinoOffset, TFormatter, TTail>(at, tail), ref writer);
            else
                _next.Write(run, new NinoItemAt<NinoOffset, NinoScalarCursor<T, TFormatter>, TTail>(at, tail),
                    ref writer);
        }

        /// <summary>The composite's last item (the plan's first node): the chain's last item, which has no next.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void WriteLast(scoped in NinoRun run, ref Writer writer)
        {
            var at = new NinoOffset(_at);
            if (NinoCursor.FormatterItem<TFormatter>())
                _next.Write(run, new NinoItemAt<NinoOffset, TFormatter>(at), ref writer);
            else
                _next.Write(run, new NinoItemAt<NinoOffset, NinoScalarCursor<T, TFormatter>>(at), ref writer);
        }

        /// <summary>As <see cref="WriteLast"/>, the read in place.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int ReadLast(scoped in NinoRun run, ref byte data, int end)
        {
            var at = new NinoOffset(_at);
            return NinoCursor.FormatterItem<TFormatter>()
                ? _next.Read(run, new NinoItemAt<NinoOffset, TFormatter>(at), ref data, end)
                : _next.Read(run, new NinoItemAt<NinoOffset, NinoScalarCursor<T, TFormatter>>(at), ref data, end);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        int INinoItemPlan.Read<TTail>(scoped in NinoRun run, TTail tail, ref byte data, int end)
        {
            var at = new NinoOffset(_at);
            return NinoCursor.FormatterItem<TFormatter>()
                ? _next.Read(run, new NinoItemAt<NinoOffset, TFormatter, TTail>(at, tail), ref data, end)
                : _next.Read(run, new NinoItemAt<NinoOffset, NinoScalarCursor<T, TFormatter>, TTail>(at, tail),
                    ref data, end);
        }
    }
}
