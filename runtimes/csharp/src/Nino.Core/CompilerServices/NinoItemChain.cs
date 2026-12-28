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
        /// The space that holds any value of the item, or zero where no constant bounds it (strings): what the one room
        /// check of a run's element counts for it (<see cref="INinoPart.WriteSpace"/>).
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
    /// An item that is a part of a generated chain, or a chain (generated code): <see cref="INinoItem"/>, with a read
    /// and a write that move the position of the run it is in.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public interface INinoPart : INinoItem
    {
        /// <summary>
        /// The bytes of its raw parts (a constant; zero for a part that checks its own: a string, a slot, a nested body).
        /// Whoever reads a chain checks them at once and sets them aside (<see cref="NinoReadCursor.Read"/>), so a raw
        /// part only takes its bytes, and the others see the bytes left without them.
        /// </summary>
        int FixedBytes { get; }

        /// <summary>
        /// <see cref="INinoItem.ReadAt"/> at <paramref name="cursor"/>, moved past the bytes read. Unsafe: it does not
        /// check <see cref="FixedBytes"/>, which must be set aside before; only a group, whose own count holds its
        /// parts', calls it, everyone else <see cref="NinoReadCursor.Read"/>. False for an element its run leaves, with
        /// the cursor anywhere in it (the run's element goes back, <see cref="NinoReadCursor.ReadBody"/>); a part that
        /// never leaves (<see cref="INinoItem.Leaves"/>) returns true. No size: a sum of the parts' sizes would be one
        /// value more to keep across the calls of an element, for a test of its sign.
        /// </summary>
        bool UnsafeRead(scoped ref NinoReadCursor cursor, scoped ref byte item, bool fresh);

        /// <summary>Whether the part has the two members below; a nested body and UTF-8 text do not.</summary>
        bool SupportsUnsafeWrite => false;

        /// <summary>
        /// The most bytes the part writes without asking for room (a constant): a raw part's own, a string's in its
        /// longest short form (<see cref="NinoUtf16Item.ShortSpace"/>), a group's the sum. Whoever writes a chain finds
        /// them for all its parts at once, so an element is checked once and only a longer string asks again, which is
        /// a call anyway.
        /// </summary>
        int WriteSpace => throw new NotSupportedException();

        /// <summary>
        /// Writes the part <paramref name="at"/> bytes from <paramref name="cursor"/> and returns where the next one
        /// begins, as a distance from the cursor (a constant): a raw part lies at a displacement and leaves the cursor
        /// where it is; one whose size varies moves the cursor behind itself (0). Unsafe: the caller found
        /// <paramref name="space"/> bytes free where the element begins, the <see cref="WriteSpace"/> of all its parts. A
        /// string longer than its short form takes its own bytes and leaves <paramref name="space"/> free behind them,
        /// more than the parts after it can need: with the sum of those the JIT inlined the size of every later part at
        /// each part, a third of the locals it allows a method. Without that room it grows <paramref name="buffer"/> and
        /// opens the cursor again in it.
        /// </summary>
        int UnsafeWrite(scoped ref byte item, scoped ref NinoWriteCursor cursor, int at, int space,
            NinoArrayBufferWriter buffer) => throw new NotSupportedException();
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
    /// The item itself as its member. An offset of zero (<see cref="NinoOffset"/>) is no constant where the JIT decides
    /// which locals have their address taken: the string read into a property's local copy then went through the stack,
    /// with a write barrier of its own before the property's.
    /// </summary>
    internal readonly struct NinoWhole : INinoMember
    {
        public int Size
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ref byte Ref(ref byte item) => ref item;
    }

    /// <summary>
    /// <typeparamref name="TItem"/> at <typeparamref name="TMember"/>'s memory in the composite: the last item of a chain.
    /// A chain ends at its last item rather than at an empty end node, whose byte (and padding) made a pair's chain
    /// 12 bytes built in memory, where two offsets are 8 bytes in one register (asm.py: a Dictionary&lt;string,
    /// string&gt;'s WriteEntries 38 to 44 stack accesses).
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public readonly struct NinoItemAt<TMember, TItem> : INinoPart
        where TMember : struct, INinoMember
        where TItem : struct, INinoItem
    {
        /// <inheritdoc/>
        public bool SupportsCursorWrite => false;

        /// <inheritdoc/>
        public bool SupportsUnsafeWrite => NinoFlatRuns.WriteSpace<TItem>() != 0;

        /// <inheritdoc/>
        public int WriteSpace
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => NinoFlatRuns.WriteSpace<TItem>();
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int UnsafeWrite(scoped ref byte item, scoped ref NinoWriteCursor cursor, int at, int space,
            NinoArrayBufferWriter buffer) =>
            NinoFlatRuns.WriteItem<TItem>(ref _member.Ref(ref item), FixedBytes, ref cursor, at, space, buffer);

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
            // A pair's item: its size as it is, not as the distance a cursor moved.
            if (typeof(TItem) == typeof(NinoUtf16Item) || typeof(TItem) == typeof(NinoUtf16Item.Bounded) ||
                typeof(TItem) == typeof(NinoUtf8Item))
                return NinoReadCursor.ReadAt(this, ref source, available, ref item, fresh);
            return default(TItem).ReadAt(ref source, available, ref _member.Ref(ref item), fresh);
        }

        /// <inheritdoc/>
        public int FixedBytes
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => typeof(TItem) == typeof(NinoBoolItem) ? 1 : 0;
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool UnsafeRead(scoped ref NinoReadCursor cursor, scoped ref byte item, bool fresh)
        {
            // A string allocates while it is read: its item takes the member, not an address to keep meanwhile.
            if (typeof(TItem) == typeof(NinoUtf16Item) || typeof(TItem) == typeof(NinoUtf16Item.Bounded))
            {
                NinoUtf16Item.ReadMember(ref cursor, _member, ref item, fresh, inlineReuse: false);
                return true;
            }

            if (typeof(TItem) == typeof(NinoUtf8Item))
            {
                NinoUtf8Item.ReadMember(ref cursor, _member, ref item, fresh);
                return true;
            }

            if (typeof(TItem) == typeof(NinoBoolItem))
            {
                default(NinoBoolItem).ReadAt(ref cursor.Take(1), 1, ref _member.Ref(ref item), fresh);
                return true;
            }

            ref byte source = ref cursor.Peek(out int available);
            int size = default(TItem).ReadAt(ref source, available, ref _member.Ref(ref item), fresh);
            if (size < 0 && default(TItem).Leaves)
                return false;
            cursor.Advance(size);
            return true;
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
    /// <typeparamref name="TPart"/> (consecutive members of a long body, or one nested body) read and written in a method
    /// of its own. The JIT inlines into a method until it has 512 locals, those of every inlined one included, and leaves
    /// the rest as calls. A run's loop passes its cursor by reference, so from the first such call on the position lay in
    /// memory for every member of every element: a class of twelve strings was read in 1.2 times the time of a call
    /// per member, a keyed one with three in 2.8 times. The generator puts what is past that budget here
    /// (FlatRules.MaxLocals), and the position goes in and out by value. <typeparamref name="TOwner"/>: what holds the
    /// members, the struct in place, or <see cref="NinoReference"/> for a class, whose reference goes by value too.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public readonly struct NinoPartCall<TOwner, TPart> : INinoPart
        where TOwner : struct
        where TPart : struct, INinoPart
    {
        /// <inheritdoc/>
        public bool Leaves
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(TPart).Leaves;
        }

        /// <inheritdoc/>
        public int RequiredWriteSpace
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(TPart).RequiredWriteSpace;
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public long MaxSize(ref byte item) => default(TPart).MaxSize(ref item);

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int WriteAt(ref byte destination, int available, ref byte item) =>
            typeof(TOwner) == typeof(NinoReference)
                ? WriteMembers(ref destination, available, Unsafe.As<byte, object>(ref item))
                : WriteMembers(ref destination, available, ref item);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int WriteMembers(ref byte destination, int available, object owner) =>
            default(TPart).WriteAt(ref destination, available, ref Unsafe.As<object, byte>(ref owner));

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int WriteMembers(ref byte destination, int available, ref byte item) =>
            default(TPart).WriteAt(ref destination, available, ref item);

        /// <inheritdoc/>
        public bool SupportsUnsafeWrite => default(TPart).SupportsUnsafeWrite;

        /// <inheritdoc/>
        public int WriteSpace
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(TPart).WriteSpace;
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int UnsafeWrite(scoped ref byte item, scoped ref NinoWriteCursor cursor, int at, int space,
            NinoArrayBufferWriter buffer)
        {
            cursor.Peek(out int available);
            int position = buffer.Buffer.Length - available + at;
            // The buffer may be another one after it.
            cursor = NinoFlatRuns.CursorAt(buffer, typeof(TOwner) == typeof(NinoReference)
                ? WriteMembers(buffer, position, space, Unsafe.As<byte, object>(ref item))
                : WriteMembers(buffer, position, space, ref item));
            return 0;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int WriteMembers(NinoArrayBufferWriter buffer, int position, int space, object owner) =>
            NinoFlatRuns.WritePart<TPart>(ref Unsafe.As<object, byte>(ref owner), buffer, position, space);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int WriteMembers(NinoArrayBufferWriter buffer, int position, int space, scoped ref byte item) =>
            NinoFlatRuns.WritePart<TPart>(ref item, buffer, position, space);

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int ReadAt(ref byte source, int available, ref byte item, bool fresh) =>
            typeof(TOwner) == typeof(NinoReference)
                ? ReadMembers(ref source, available, Unsafe.As<byte, object>(ref item), fresh)
                : ReadMembers(ref source, available, ref item, fresh);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int ReadMembers(ref byte source, int available, object owner, bool fresh) =>
            NinoReadCursor.ReadAt(default(TPart), ref source, available, ref Unsafe.As<object, byte>(ref owner), fresh);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int ReadMembers(ref byte source, int available, ref byte item, bool fresh) =>
            NinoReadCursor.ReadAt(default(TPart), ref source, available, ref item, fresh);

        /// <summary>Zero: the called part checks its own raw bytes.</summary>
        public int FixedBytes
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => 0;
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool UnsafeRead(scoped ref NinoReadCursor cursor, scoped ref byte item, bool fresh)
        {
            ref byte source = ref cursor.Peek(out int available);
            int size = ReadAt(ref source, available, ref item, fresh);
            if (size < 0 && default(TPart).Leaves)
                return false;
            cursor.Advance(size);
            return true;
        }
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
