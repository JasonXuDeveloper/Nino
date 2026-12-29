using System.Runtime.CompilerServices;
using Nino.Core.CompilerServices;

namespace Nino.Core.Internal
{
    /// <summary>
    /// The rest of a composite's plan (<see cref="NinoItems"/>): the items before <c>tail</c> in wire order, each wrapping
    /// the chain after it, the composite's chain handed to the run kernels at the plan's end.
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
    /// The end of a plan: the chain composed, the run moved by the run kernels. Not generic, so code shared over a class
    /// calls it directly and inlines it.
    /// </summary>
    internal readonly struct NinoItemPlanEnd : INinoItemPlan
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Write<TTail>(scoped in NinoRun run, TTail tail, ref Writer writer) where TTail : struct, INinoItem =>
            NinoStringRuns.Write(run, tail, ref writer);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Read<TTail>(scoped in NinoRun run, TTail tail, ref byte data, int end)
            where TTail : struct, INinoItem =>
            NinoStringRuns.Read(run, tail, ref data, end, default(NinoStringRuns.InPlace));
    }

    /// <summary>
    /// The end of a plan over a run with a key in front of each element (<see cref="NinoRun.Key"/>): the key one more
    /// item of the chain. A dictionary's or a pair's values that are composites of items are moved by it.
    /// </summary>
    internal readonly struct NinoKeyedPlanEnd : INinoItemPlan
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Write<TTail>(scoped in NinoRun run, TTail tail, ref Writer writer) where TTail : struct, INinoItem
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
            NinoStringRuns.Write(run, new NinoItemAt<NinoOffset, TKey, TItem>(new(run.Key >> 8), item), ref writer);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteMemoryKeyed<TItem>(NinoRun run, TItem item, ref Writer writer)
            where TItem : struct, INinoItem =>
            NinoStringRuns.Write(run, new NinoKeyedItem<TItem>(run.Key, item), ref writer);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Read<TTail>(scoped in NinoRun run, TTail tail, ref byte data, int end)
            where TTail : struct, INinoItem
        {
            int key = NinoRun.KeySize(run.Key);
            var at = new NinoOffset(run.Key >> 8);
            if (key == sizeof(int))
                return NinoStringRuns.Read(run, new NinoItemAt<NinoOffset, NinoStructItem<int>, TTail>(at, tail),
                    ref data, end, default(NinoStringRuns.InPlace));
            if (key == NinoItems.StringKey)
                return NinoStringRuns.Read(run, new NinoItemAt<NinoOffset, NinoUtf16Item, TTail>(at, tail),
                    ref data, end, default(NinoStringRuns.InPlace));
            return NinoStringRuns.Read(run, new NinoKeyedItem<TTail>(run.Key, tail), ref data, end,
                default(NinoStringRuns.InPlace));
        }
    }

    /// <summary>
    /// The end of the plan of a class whose items lie at known places in its objects (a <c>Tuple</c>,
    /// <see cref="TupleFields{T1,T2}"/>): each element the run's key (<see cref="NinoRun.Key"/>) and the object with its
    /// items, so that a dictionary of tuples is one chain of items moved by the run kernels as every other pair is.
    /// </summary>
    internal readonly struct NinoObjectPlanEnd : INinoItemPlan
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Write<TTail>(scoped in NinoRun run, TTail tail, ref Writer writer) where TTail : struct, INinoItem =>
            default(NinoKeyedPlanEnd).Write(run, new NinoObjectItem<TTail>(tail), ref writer);

        public int Read<TTail>(scoped in NinoRun run, TTail tail, ref byte data, int end)
            where TTail : struct, INinoItem
        {
            NinoThrow.MissingCapability(null, nameof(Read)); // the objects have no setters: their formatter makes them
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

        public bool SupportsCursorWrite
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => false;
        }

        public bool Leaves
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => false;
        }

        public int RequiredWriteSpace
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => NinoRun.KeySize(_key) + _item.RequiredWriteSpace;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public long MaxSize(ref byte item) => NinoRun.KeySize(_key) + _item.MaxSize(ref item);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int WriteAt(ref byte destination, int available, ref byte item)
        {
            ref byte key = ref NinoRun.KeyAddress(ref item, _key);
            int size = NinoRun.KeySize(_key);
            if (size == sizeof(long))
                Unsafe.WriteUnaligned(ref destination, Unsafe.ReadUnaligned<long>(ref key));
            else
                NinoUnsafe.Copy(ref destination, ref key, (uint)size);
            return size + _item.WriteAt(ref Unsafe.Add(ref destination, (nint)(uint)size), available - size, ref item);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int ReadAt(ref byte source, int available, ref byte item, bool fresh)
        {
            int size = NinoRun.KeySize(_key);
            if (available < size)
                NinoThrow.EndOfData();
            ref byte key = ref NinoRun.KeyAddress(ref item, _key);
            if (size == sizeof(long))
                Unsafe.WriteUnaligned(ref key, Unsafe.ReadUnaligned<long>(ref source));
            else
                NinoUnsafe.Copy(ref key, ref source, (uint)size);
            return size + _item.ReadAt(ref Unsafe.Add(ref source, (nint)(uint)size), available - size, ref item, fresh);
        }
    }

    /// <summary>
    /// The object an element refers to: null, or its presence byte and <typeparamref name="TItems"/> at their places in
    /// it. The object's type is no type argument: code generic over it would be shared over the class, each item an
    /// indirect call per element. The slot is read twice, to size and to write, and may change in between: an object
    /// written where null was sized is checked for its items' fixed bytes, and each string checks its own. Written only.
    /// </summary>
    internal readonly struct NinoObjectItem<TItems> : INinoItem where TItems : struct, INinoItem
    {
        private readonly TItems _items;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NinoObjectItem(TItems items) => _items = items;

        public bool SupportsCursorWrite
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => false;
        }

        public bool Leaves
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => false;
        }

        public int RequiredWriteSpace
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => 1;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public long MaxSize(ref byte item)
        {
            object value = Unsafe.As<byte, object>(ref item);
            return value == null ? 1 : 1 + _items.MaxSize(ref ObjectFields.At<byte>(value, 0));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int WriteAt(ref byte destination, int available, ref byte item)
        {
            object value = Unsafe.As<byte, object>(ref item);
            if (value == null)
            {
                destination = NinoWire.Null;
                return 1;
            }

            if (available - 1 < _items.RequiredWriteSpace)
                NinoThrow.ModifiedDuringWrite();
            destination = NinoWire.NotNull;
            return 1 + _items.WriteAt(ref Unsafe.Add(ref destination, 1), available - 1,
                ref ObjectFields.At<byte>(value, 0));
        }

        public int ReadAt(ref byte source, int available, ref byte item, bool fresh)
        {
            NinoThrow.MissingCapability(null, nameof(ReadAt));
            return 0;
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
        public void Write<TTail>(scoped in NinoRun run, TTail tail, ref Writer writer) where TTail : struct, INinoItem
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
        public int Read<TTail>(scoped in NinoRun run, TTail tail, ref byte data, int end)
            where TTail : struct, INinoItem
        {
            var at = new NinoOffset(_at);
            return NinoCursor.FormatterItem<TFormatter>()
                ? _next.Read(run, new NinoItemAt<NinoOffset, TFormatter, TTail>(at, tail), ref data, end)
                : _next.Read(run, new NinoItemAt<NinoOffset, NinoScalarCursor<T, TFormatter>, TTail>(at, tail),
                    ref data, end);
        }
    }
}
