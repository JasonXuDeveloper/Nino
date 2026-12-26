using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core.Internal;

namespace Nino.Core.CompilerServices
{
    /// <summary>The fixed size of a composite item. Fixed item operations use <see cref="NinoBlocks"/>
    /// directly so nested blocks and generated bodies do not import a forwarding call per item.</summary>
    internal static class NinoItemPlan<T, TFormatter> where TFormatter : struct, INinoFormatter<T>
    {
        /// <summary>The fixed wire width, or -1 for a variable item.</summary>
        public static int FixedSize
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => NinoBlocks.ItemSize<T, TFormatter>();
        }
    }

    // The one item chain of #355: every composite whose members are strings, raw values, bools, slots (a raw T?) and
    // values read as one (a pair, a value tuple, a dictionary's entry, a generated flat type) is a chain of items at its
    // members, the last one without a next, and every run of such composites (or of strings alone) is moved by the same run
    // kernels (NinoStringRuns, NinoFlatRuns) over INinoItem. One base for every item: `ref byte item`, the composite's
    // memory (a struct in place) or a reference to it (a class). The generator emits only facts: a member accessor per
    // member (INinoMember, typed field access, a constant offset on every backend) and the chain as nested type
    // arguments. Nothing is read per element from a static readonly field (#436).

    /// <summary>
    /// An item of a run's element or of a composite, at the memory it is given (generated code and Nino.Core): its bytes
    /// at most, written at a reference and read from the data. One interface for a string, a value, a chain of items at
    /// a composite's members (<see cref="NinoItemAt{TMember,TItem,TNext}"/>) and a run's element.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public interface INinoItem
    {
        /// <summary>Whether the whole item can write incrementally, with no fallback after its first byte.</summary>
        bool SupportsCursorWrite => false;

        /// <summary>
        /// The space that holds any value of the item, or zero where no constant bounds it (strings). A chain of
        /// bounded items reserves once for all of them, and the cursor advances by what they wrote.
        /// </summary>
        int MaxCursorSize => 0;

        /// <summary>Writes a supported item, growing the cursor where a member needs space.</summary>
        void WriteCursor(scoped ref byte item, scoped ref NinoWriteCursor cursor, ref Writer writer) =>
            throw new NotSupportedException();

        /// <summary>
        /// The reservation for the value observed in <paramref name="item"/>, as a long: the items of a chain add
        /// theirs without a check each (the constants fold into one), and the caller checks the total once (more than
        /// <see cref="int.MaxValue"/>: too large; negative: an element its run leaves).
        /// </summary>
        long MaxSize(ref byte item);

        /// <summary>
        /// Space the chain always sets aside for this item. Fixed items and slots reserve their full size.
        /// Strings and nullable classes reserve only their shortest header.
        /// </summary>
        int RequiredWriteSpace { get; }

        /// <summary>
        /// Writes <paramref name="item"/> into <paramref name="available"/> reserved bytes at
        /// <paramref name="destination"/> and returns the bytes written. The caller guarantees at least
        /// <see cref="RequiredWriteSpace"/> bytes. Composites set aside the following items' required space before
        /// writing each child, so fixed items need no additional capacity check. A variable item throws
        /// <see cref="InvalidOperationException"/> if its current value cannot fit its share.
        /// </summary>
        int WriteAt(ref byte destination, int available, ref byte item);

        /// <summary>
        /// Reads the bytes at <paramref name="source"/> (<paramref name="available"/> bytes) into
        /// <paramref name="item"/>; returns the bytes read (negative: an element its run leaves, nothing read). Each
        /// item checks its bytes before it reads or allocates for them: too few, or a length out of range, is invalid
        /// data (<see cref="NinoDataException"/>). A string equal to the one held is kept unless
        /// <paramref name="fresh"/> (a constant where it can be: a new object, or one slot every element is read into).
        /// </summary>
        int ReadAt(ref byte source, int available, ref byte item, bool fresh);

        /// <summary>
        /// Whether <see cref="ReadAt"/> may leave the element (a negative size: a subtype, another key, a region the
        /// items do not fill): a constant, so a node tests the size before reading on only after an item that may
        /// (a string's size is no constant the JIT can prove positive: a test after each cost a flat struct's runs
        /// 1.08 times their read time).
        /// </summary>
        bool Leaves { get; }
    }

    /// <summary>
    /// A size an item takes as a type argument (generated code and Nino.Core): a constant, never a field read per
    /// element (#436). A generated accessor's is a literal of the generator: a block's bytes, a raw <c>T?</c>'s longest
    /// single value; Nino.Core's are JIT-time constants (<c>Unsafe.SizeOf</c>).
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public interface INinoSize
    {
        /// <summary>The bytes (a constant): of a block that starts at a member, or the most a slot's value
        /// (<see cref="NinoSlotItem{T,TFormatter,TSize}"/>) writes; unused by other items.</summary>
        int Size { get; }
    }

    /// <summary>
    /// Where a member of a composite lies (generated code and Nino.Core): its memory in the composite's, and its
    /// <see cref="INinoSize.Size"/> (a block's, a slot's).
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public interface INinoMember : INinoSize
    {
        /// <summary>The member's memory in <paramref name="item"/>: the composite in place for a struct, a reference to
        /// the object (never null) for a class.</summary>
        ref byte Ref(ref byte item);
    }

    /// <summary>What a generated <see cref="INinoMember"/> reaches its field through.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static class NinoMemberAccess
    {
        /// <summary>
        /// <paramref name="item"/> as a <typeparamref name="T"/>, unchecked: the struct in place, or the reference to
        /// the object for a class, so <c>As&lt;T&gt;(ref item).Field</c> is the field either way.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ref T As<T>(ref byte item) => ref Unsafe.As<byte, T>(ref item);

        /// <summary>The memory of <paramref name="field"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ref byte Bytes<TField>(ref TField field) => ref Unsafe.As<TField, byte>(ref field);
    }

    /// <summary>
    /// A member at an offset known only to the process (a <c>KeyValuePair</c>'s, a value tuple's, a dictionary entry's),
    /// carried as data: an accessor generic over a composite that holds a class would be code shared over it, and in
    /// shared code a struct's method instantiated over a class is an indirect call per element. The offset is a
    /// JIT-time constant where the composite's formatter computes it, held in a register through a run.
    /// </summary>
    internal readonly struct NinoOffset : INinoMember
    {
        // An int, widened with its sign where it is added (Mono widens an int offset added to a reference as unsigned):
        // a pair's chain (two offsets and the empty end) stays 12 bytes, passed to the run kernels in registers, where
        // two nints and the end's padding made 24 bytes passed through the stack (asm.py: a Dictionary<string, string>'s
        // WriteEntries 38 to 45 stack accesses, ReadStrings 14 to 23).
        private readonly int _at;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NinoOffset(int at) => _at = at;

        public int Size
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ref byte Ref(ref byte item) => ref Unsafe.AddByteOffset(ref item, (nint)_at);
    }

    /// <summary>
    /// <typeparamref name="TItem"/> at <typeparamref name="TMember"/>'s memory in the composite: the last item of a chain.
    /// A chain ends at its last item rather than at an empty end node, whose byte (and padding) made a pair's chain
    /// 12 bytes built in memory, where two offsets are 8 bytes in one register (asm.py: a Dictionary&lt;string,
    /// string&gt;'s WriteEntries 38 to 44 stack accesses).
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public readonly struct NinoItemAt<TMember, TItem> : INinoItem
        where TMember : struct, INinoMember
        where TItem : struct, INinoItem
    {
        public bool SupportsCursorWrite
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(TItem).SupportsCursorWrite;
        }

        public int MaxCursorSize
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(TItem).MaxCursorSize;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void WriteCursor(scoped ref byte item, scoped ref NinoWriteCursor cursor, ref Writer writer)
        {
            int size = MaxCursorSize;
            if (size != 0)
            {
                ref byte destination = ref cursor.Room(size, ref writer);
                cursor.Advance(default(TItem).WriteAt(ref destination, size, ref _member.Ref(ref item)));
            }
            else
                default(TItem).WriteCursor(ref _member.Ref(ref item), ref cursor, ref writer);
        }

        /// <inheritdoc/>
        public bool Leaves
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(TItem).Leaves;
        }

        private readonly TMember _member;

        /// <summary>The item at <paramref name="member"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NinoItemAt(TMember member) => _member = member;

        /// <inheritdoc/>
        public int RequiredWriteSpace
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(TItem).RequiredWriteSpace;
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public long MaxSize(ref byte item) => default(TItem).MaxSize(ref _member.Ref(ref item));

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int WriteAt(ref byte destination, int available, ref byte item) =>
            default(TItem).WriteAt(ref destination, available, ref _member.Ref(ref item));

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int ReadAt(ref byte source, int available, ref byte item, bool fresh)
        {
            // A string allocates while it is read: its item takes the member, not an address to keep meanwhile.
            if (typeof(TItem) == typeof(NinoUtf16Item) || typeof(TItem) == typeof(NinoUtf16Item.Bounded))
                return NinoUtf16Item.ReadMember(ref source, available, _member, ref item, fresh, inlineReuse: false);
            if (typeof(TItem) == typeof(NinoUtf8Item))
                return NinoUtf8Item.ReadMember(ref source, available, _member, ref item, fresh);
            return default(TItem).ReadAt(ref source, available, ref _member.Ref(ref item), fresh);
        }
    }

    /// <summary>
    /// <typeparamref name="TItem"/> at <typeparamref name="TMember"/>'s memory in the composite, then the items
    /// <typeparamref name="TNext"/>: the one composition node (the last item is <see cref="NinoItemAt{TMember,TItem}"/>). A generated accessor is an empty struct (nothing of it is
    /// read); <see cref="NinoOffset"/> holds its offset.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public readonly struct NinoItemAt<TMember, TItem, TNext> : INinoItem
        where TMember : struct, INinoMember
        where TItem : struct, INinoItem
        where TNext : struct, INinoItem
    {
        /// <inheritdoc/>
        public bool Leaves
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(TItem).Leaves || default(TNext).Leaves;
        }

        private readonly TMember _member;
        private readonly TNext _next;

        /// <summary>The node at <paramref name="member"/>, then <paramref name="next"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NinoItemAt(TMember member, TNext next)
        {
            _member = member;
            _next = next;
        }

        /// <inheritdoc/>
        public int RequiredWriteSpace
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(TItem).RequiredWriteSpace + _next.RequiredWriteSpace;
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public long MaxSize(ref byte item) =>
            default(TItem).MaxSize(ref _member.Ref(ref item)) + _next.MaxSize(ref item);

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int WriteAt(ref byte destination, int available, ref byte item)
        {
            int size = default(TItem).WriteAt(ref destination, available - _next.RequiredWriteSpace,
                ref _member.Ref(ref item));
            return size + _next.WriteAt(ref Unsafe.Add(ref destination, (nint)(uint)size), available - size, ref item);
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int ReadAt(ref byte source, int available, ref byte item, bool fresh)
        {
            int size = default(TItem).ReadAt(ref source, available, ref _member.Ref(ref item), fresh);
            // An item that left the element (NinoFlatRuns.Left: a subtype, another key) ends the read here: the next
            // items would read at its negative size. Only after an item that may (Leaves, a constant).
            if (size < 0 && default(TItem).Leaves)
                return size;
            return size + _next.ReadAt(ref Unsafe.Add(ref source, (nint)(uint)size), available - size, ref item,
                fresh);
        }
    }

    /// <summary>
    /// <typeparamref name="TItem"/> (a nested flat body, the generated <c>Nested</c>) read and written out of line.
    /// Sizing stays inline so the run can reserve space before writing. Where the generator gives a
    /// nested body this item (FlatRules' locals budget, #456): a chain read whole in one method ran out of the JIT's
    /// locals (the run's root, NinoFlatRuns.Read, past its limit) and left the rest of each element as calls (Comment,
    /// two ShallowUsers each nesting BadgeCount: 12 "too many locals" failures at Tier1).
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public readonly struct NinoReadCall<TItem> : INinoItem
        where TItem : struct, INinoItem
    {
        /// <inheritdoc/>
        public bool Leaves
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(TItem).Leaves;
        }

        /// <inheritdoc/>
        public int RequiredWriteSpace
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(TItem).RequiredWriteSpace;
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public long MaxSize(ref byte item) => default(TItem).MaxSize(ref item);

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int WriteAt(ref byte destination, int available, ref byte item) =>
            WriteNested(ref destination, available, ref item);

        // The outlined body needs the payload only. An instance call also takes the address of a dummy item.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int WriteNested(ref byte destination, int available, ref byte item) =>
            default(TItem).WriteAt(ref destination, available, ref item);

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public int ReadAt(ref byte source, int available, ref byte item, bool fresh) =>
            default(TItem).ReadAt(ref source, available, ref item, fresh);
    }

    /// <summary>
    /// A chain's first item at the element's start, then <typeparamref name="TNext"/>: the chain of a composite whose
    /// run was rebased to its first item (<see cref="NinoRun.Items"/>; a pair's write, <see cref="Internal.NinoItems"/>),
    /// so the kernels hold one offset fewer in a register. Its only field is the next node's: an empty member as a
    /// field made the chain a byte and an int built in memory and loaded whole, which the CPU cannot forward (a
    /// store-forwarding stall per call: the write of SimpleClass's Dictionary&lt;int, string&gt;).
    /// </summary>
    internal readonly struct NinoItemFirst<TItem, TNext> : INinoItem
        where TItem : struct, INinoItem
        where TNext : struct, INinoItem
    {
        public bool Leaves
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(TItem).Leaves || default(TNext).Leaves;
        }

        private readonly TNext _next;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NinoItemFirst(TNext next) => _next = next;

        /// <inheritdoc/>
        public int RequiredWriteSpace
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(TItem).RequiredWriteSpace + _next.RequiredWriteSpace;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public long MaxSize(ref byte item) => default(TItem).MaxSize(ref item) + _next.MaxSize(ref item);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int WriteAt(ref byte destination, int available, ref byte item)
        {
            int size = default(TItem).WriteAt(ref destination, available - _next.RequiredWriteSpace, ref item);
            return size + _next.WriteAt(ref Unsafe.Add(ref destination, (nint)(uint)size), available - size, ref item);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int ReadAt(ref byte source, int available, ref byte item, bool fresh)
        {
            int size = default(TItem).ReadAt(ref source, available, ref item, fresh);
            if (size < 0 && default(TItem).Leaves)
                return size;
            return size + _next.ReadAt(ref Unsafe.Add(ref source, (nint)(uint)size), available - size, ref item,
                fresh);
        }
    }

}
