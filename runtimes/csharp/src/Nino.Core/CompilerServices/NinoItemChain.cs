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
    // members, the last one without a next, and every run of such composites (or of strings alone) is moved by the same
    // loops (NinoItemRuns). One base for every item: `ref byte item`, the composite's memory (a struct in place) or a
    // reference to it (a class). The generator emits only facts: a member accessor per member (INinoMember, typed field
    // access, a constant offset on every backend) and the chain as nested type arguments. Nothing is read per element
    // from a static readonly field (#436).

    /// <summary>What of an item may leave an element of a run to the element's formatter
    /// (<see cref="INinoReadItem.Leaves"/>).</summary>
    [Flags]
    [EditorBrowsable(EditorBrowsableState.Never)]
    public enum NinoLeaves
    {
        /// <summary>Neither: the item takes every value.</summary>
        None = 0,

        /// <summary>A read: a subtype, another key, a null over a held object.</summary>
        Read = 1,

        /// <summary>A write: a subtype's value.</summary>
        Write = 2,
    }

    /// <summary>What an item may leave to a formatter, for reads and for writes.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public interface INinoItemLeaves
    {
        /// <summary>
        /// Whether a read or a write may leave the element to its formatter (a subtype, another key, a region the items
        /// do not fill): a constant, so a node tests for it only after an item that may (a test after each cost a flat
        /// struct's runs 1.08 times their read time), and only on the side that may: a sealed class leaves no write,
        /// and its runs keep no start of an element to go back to.
        /// </summary>
        NinoLeaves Leaves { get; }
    }

    /// <summary>
    /// How an element of a run, or a part of one, is read: at a cursor, which it moves (generated code and Nino.Core).
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public interface INinoReadItem : INinoItemLeaves
    {
        /// <summary>
        /// The bytes of its raw parts (a constant; zero for a part that checks its own: a string, a slot, a nested body).
        /// Whoever reads a chain checks them at once and sets them aside (<see cref="NinoReadCursor.Hold"/>), so a raw
        /// part only takes its bytes, and the others see the bytes left without them.
        /// </summary>
        int FixedBytes { get; }

        /// <summary>
        /// Reads the item from <paramref name="cursor"/>, moved past the bytes read, into <paramref name="item"/>.
        /// Unsafe: it does not check <see cref="FixedBytes"/>, which must be set aside before. Each item checks its
        /// other bytes before it reads or allocates for them: too few, or a length out of range, is invalid data
        /// (<see cref="NinoDataException"/>). A string equal to the one held is kept unless <paramref name="fresh"/> (a
        /// constant where it can be: a new object, or one slot every element is read into). False for an element its
        /// run leaves, with the cursor anywhere in it; an item that never leaves returns true. No size: a sum of the
        /// parts' sizes would be one value more to keep across the calls of an element, for a test of its sign.
        /// </summary>
        bool UnsafeRead(ref NinoReadCursor cursor, ref byte item, bool fresh);
    }

    /// <summary>
    /// How an element of a run, or a part of one, is written: at a cursor (generated code and Nino.Core).
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public interface INinoWriteItem : INinoItemLeaves
    {
        /// <summary>
        /// The most bytes the item writes without asking for room (a constant): a raw one's own, a string's in its
        /// longest short form, a chain's the sum, a base's cases' the most of any. Whoever writes a chain finds them
        /// for all its parts at once, so an element is checked once and only a longer string asks again, which is a
        /// call anyway. Equal to <see cref="INinoReadItem.FixedBytes"/> where every value takes the same bytes.
        /// </summary>
        int WriteSpace { get; }

        /// <summary>
        /// Writes the item <paramref name="at"/> bytes from <paramref name="cursor"/> and returns where the next one
        /// begins, as a distance from the cursor (a constant): a raw item lies at a displacement and leaves the cursor
        /// where it is; one whose size varies moves the cursor behind itself (0). Unsafe: the caller found
        /// <paramref name="space"/> bytes free where the element begins, the <see cref="WriteSpace"/> of all its parts. A
        /// string longer than its short form takes its own bytes and leaves <paramref name="space"/> free behind them,
        /// more than the parts after it can need: with the sum of those the JIT inlined the size of every later part at
        /// each part, a third of the locals it allows a method. Without that room it grows the buffer of
        /// <paramref name="writer"/>, whose cursor <paramref name="cursor"/> is: a part whose value only a formatter
        /// writes (a subtype) gives it back around that call and leaves <paramref name="space"/> free behind it, so
        /// every element is written where it lies, by one loop. <paramref name="open"/> (a constant) is what lies open
        /// around the item within its element, one for a class body and <see cref="Writer.Region"/> for a region: the
        /// writer counts them (<see cref="Writer.Open"/>) only around such a call. Counted for each element, its depth
        /// went through memory twice an element, each time waiting for the last.
        /// </summary>
        int UnsafeWrite(ref byte item, ref NinoWriteCursor cursor, int at, int space, int open, ref Writer writer);
    }

    /// <summary>
    /// An element of a run or a part of one, at the memory it is given, written and read at a cursor: one interface for
    /// a string, a value, a chain of items at a composite's members (<see cref="NinoGroup{T1,T2}"/>) and a run's
    /// element.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public interface INinoItem : INinoReadItem, INinoWriteItem
    {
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

        /// <summary>
        /// The memory of <paramref name="field"/>, a readonly one's too (a run is written from it; it is read by the
        /// constructor). <c>in</c>, which every version of C# takes: from .NET 8 on <c>Unsafe.AsRef</c> has a
        /// <c>ref readonly</c> parameter, and a project on C# 11 cannot pass <c>in</c> to one.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ref byte Bytes<TField>(in TField field) => ref Unsafe.As<TField, byte>(ref Unsafe.AsRef(in field));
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
        // a pair's chain (two offsets and the empty end) stays 12 bytes, passed to the item loops in registers, where
        // two nints and the end's padding made 24 bytes passed through the stack (asm.py: a Dictionary<string, string>'s
        // WriteEntries 38 to 45 stack accesses, ReadStrings 14 to 23).
        private readonly int _at;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NinoOffset(int at) => _at = at;

        public int Size => 0;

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
        public int Size => 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ref byte Ref(ref byte item) => ref item;
    }

    /// <summary>
    /// <typeparamref name="TItem"/> at <typeparamref name="TMember"/>'s memory in the composite: a part of a group
    /// (<see cref="NinoGroup{T1,T2}"/>), or the last item of a pair's chain. A chain ends at its last item rather than
    /// at an empty end node, whose byte (and padding) made a pair's chain 12 bytes built in memory, where two offsets
    /// are 8 bytes in one register (asm.py: a Dictionary&lt;string, string&gt;'s WriteEntries 38 to 44 stack accesses).
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public readonly struct NinoItemAt<TMember, TItem> : INinoItem
        where TMember : struct, INinoMember
        where TItem : struct, INinoItem
    {
        private readonly TMember _member;

        /// <summary>The item at <paramref name="member"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NinoItemAt(TMember member) => _member = member;

        /// <inheritdoc/>
        public int FixedBytes
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(TItem).FixedBytes;
        }

        /// <inheritdoc/>
        public NinoLeaves Leaves
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(TItem).Leaves;
        }

        /// <inheritdoc/>
        public int WriteSpace
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(TItem).WriteSpace;
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int UnsafeWrite(ref byte item, ref NinoWriteCursor cursor, int at, int space, int open,
            ref Writer writer) =>
            default(TItem).UnsafeWrite(ref _member.Ref(ref item), ref cursor, at, space, open, ref writer);

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool UnsafeRead(ref NinoReadCursor cursor, ref byte item, bool fresh)
        {
            // A string allocates while it is read: its item takes the member, not an address to keep meanwhile.
            if (typeof(TItem) == typeof(NinoUtf16Item) || typeof(TItem) == typeof(StringFormatter))
            {
                NinoUtf16Item.ReadMember(ref cursor, _member, ref item, fresh, inlineReuse: false);
                return true;
            }

            if (typeof(TItem) == typeof(NinoUtf8Item) || typeof(TItem) == typeof(Utf8StringFormatter))
            {
                NinoUtf8Item.ReadMember(ref cursor, _member, ref item, fresh);
                return true;
            }

            return default(TItem).UnsafeRead(ref cursor, ref _member.Ref(ref item), fresh);
        }
    }

    /// <summary>
    /// <typeparamref name="TItem"/> at <typeparamref name="TMember"/>'s memory, then the items
    /// <typeparamref name="TNext"/>: a pair's or a tuple's chain, whose offsets are data (<see cref="NinoOffset"/>).
    /// </summary>
    internal readonly struct NinoItemAt<TMember, TItem, TNext> : INinoItem
        where TMember : struct, INinoMember
        where TItem : struct, INinoItem
        where TNext : struct, INinoItem
    {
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
        public int FixedBytes
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(TItem).FixedBytes + _next.FixedBytes;
        }

        /// <inheritdoc/>
        public NinoLeaves Leaves
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(TItem).Leaves | default(TNext).Leaves;
        }

        /// <inheritdoc/>
        public int WriteSpace
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(TItem).WriteSpace + _next.WriteSpace;
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int UnsafeWrite(ref byte item, ref NinoWriteCursor cursor, int at, int space, int open,
            ref Writer writer)
        {
            at = new NinoItemAt<TMember, TItem>(_member).UnsafeWrite(ref item, ref cursor, at, space, open, ref writer);
            return _next.UnsafeWrite(ref item, ref cursor, at, space, open, ref writer);
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool UnsafeRead(ref NinoReadCursor cursor, ref byte item, bool fresh)
        {
            if (!new NinoItemAt<TMember, TItem>(_member).UnsafeRead(ref cursor, ref item, fresh) &&
                (default(TItem).Leaves & NinoLeaves.Read) != 0)
                return false;
            return _next.UnsafeRead(ref cursor, ref item, fresh);
        }
    }

    /// <summary>
    /// A chain's first item at the element's start, then <typeparamref name="TNext"/>: the chain of a composite whose
    /// run was rebased to its first item (<see cref="NinoRun.Items"/>; a pair's write,
    /// <see cref="Internal.NinoItems"/>), so the kernels hold one offset fewer in a register. Its only field is the
    /// next node's: an empty member as a field made the chain a byte and an int built in memory and loaded whole, which
    /// the CPU cannot forward (a store-forwarding stall per call: the write of SimpleClass's Dictionary&lt;int,
    /// string&gt;).
    /// </summary>
    internal readonly struct NinoItemFirst<TItem, TNext> : INinoItem
        where TItem : struct, INinoItem
        where TNext : struct, INinoItem
    {
        private readonly TNext _next;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NinoItemFirst(TNext next) => _next = next;

        /// <inheritdoc/>
        public int FixedBytes
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(TItem).FixedBytes + _next.FixedBytes;
        }

        /// <inheritdoc/>
        public NinoLeaves Leaves
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(TItem).Leaves | default(TNext).Leaves;
        }

        /// <inheritdoc/>
        public int WriteSpace
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(TItem).WriteSpace + _next.WriteSpace;
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int UnsafeWrite(ref byte item, ref NinoWriteCursor cursor, int at, int space, int open,
            ref Writer writer)
        {
            at = default(TItem).UnsafeWrite(ref item, ref cursor, at, space, open, ref writer);
            return _next.UnsafeWrite(ref item, ref cursor, at, space, open, ref writer);
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool UnsafeRead(ref NinoReadCursor cursor, ref byte item, bool fresh)
        {
            if (!default(TItem).UnsafeRead(ref cursor, ref item, fresh) &&
                (default(TItem).Leaves & NinoLeaves.Read) != 0)
                return false;
            return _next.UnsafeRead(ref cursor, ref item, fresh);
        }
    }

    /// <summary>
    /// <typeparamref name="TPart"/> (consecutive members of a long body, or one nested body) read and written in a
    /// method of its own. The JIT inlines into a method until it has 512 locals, those of every inlined one included,
    /// and leaves the rest as calls. A run's loop passes its cursor by reference, so from the first such call on the
    /// position lay in memory for every member of every element: a class of twelve strings was read in 1.2 times the
    /// time of a call per member, a keyed one with three in 2.8 times. The generator puts what is past that budget here
    /// (FlatRules.MaxLocals), and the position goes in and out by value. <typeparamref name="TOwner"/>: what holds the
    /// members, the struct in place, or <see cref="NinoReference"/> for a class, whose reference goes by value too.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public readonly struct NinoPartCall<TOwner, TPart> : INinoItem
        where TOwner : struct
        where TPart : struct, INinoItem
    {
        /// <summary>Zero: the called part checks its own raw bytes.</summary>
        public int FixedBytes => 0;

        /// <inheritdoc/>
        public NinoLeaves Leaves
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(TPart).Leaves;
        }

        /// <inheritdoc/>
        public int WriteSpace
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(TPart).WriteSpace;
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int UnsafeWrite(ref byte item, ref NinoWriteCursor cursor, int at, int space, int open,
            ref Writer writer)
        {
            cursor.Advance(at);
            var free = typeof(TOwner) == typeof(NinoReference)
                ? WriteMembers(Unsafe.As<byte, object>(ref item), space, open, cursor.Free, cursor.Owner, ref writer)
                : WriteMembers(ref item, space, open, cursor.Free, cursor.Owner, ref writer);
            cursor.Free = free;
            return 0;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static Span<byte> WriteMembers(object owner, int space, int open, Span<byte> free,
            NinoArrayBufferWriter buffer, scoped ref Writer writer)
        {
            var cursor = new NinoWriteCursor(free, buffer);
            cursor.Advance(default(TPart).UnsafeWrite(ref Unsafe.As<object, byte>(ref owner), ref cursor, 0, space,
                open, ref writer));
            return cursor.Free;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static Span<byte> WriteMembers(scoped ref byte item, int space, int open, Span<byte> free,
            NinoArrayBufferWriter buffer, scoped ref Writer writer)
        {
            var cursor = new NinoWriteCursor(free, buffer);
            cursor.Advance(default(TPart).UnsafeWrite(ref item, ref cursor, 0, space, open, ref writer));
            return cursor.Free;
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool UnsafeRead(ref NinoReadCursor cursor, ref byte item, bool fresh)
        {
            ref byte source = ref cursor.Peek(out int available);
            int size = typeof(TOwner) == typeof(NinoReference)
                ? fresh ? ReadNewMembers(ref source, available, Unsafe.As<byte, object>(ref item))
                    : ReadHeldMembers(ref source, available, Unsafe.As<byte, object>(ref item))
                : fresh ? ReadNewMembers(ref source, available, ref item) : ReadHeldMembers(ref source, available, ref item);
            if ((default(TPart).Leaves & NinoLeaves.Read) != 0 && size < 0)
                return false;
            cursor.Advance(size);
            return true;
        }

        // A method each for a new and a held instance: `fresh` as an argument was tested for every member.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int ReadNewMembers(ref byte source, int available, object owner) =>
            NinoReadCursor.ReadAt<TPart>(ref source, available, ref Unsafe.As<object, byte>(ref owner), fresh: true);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int ReadHeldMembers(ref byte source, int available, object owner) =>
            NinoReadCursor.ReadAt<TPart>(ref source, available, ref Unsafe.As<object, byte>(ref owner), fresh: false);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int ReadNewMembers(ref byte source, int available, scoped ref byte item) =>
            NinoReadCursor.ReadAt<TPart>(ref source, available, ref item, fresh: true);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int ReadHeldMembers(ref byte source, int available, scoped ref byte item) =>
            NinoReadCursor.ReadAt<TPart>(ref source, available, ref item, fresh: false);
    }
}
