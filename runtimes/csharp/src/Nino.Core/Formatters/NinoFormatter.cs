using System;
using System.Buffers;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Threading;
using Nino.Core.CompilerServices;
using Nino.Core.Internal;

namespace Nino.Core
{
    /// <summary>
    /// The capabilities of every <see cref="INinoFormatter{T}"/> that do not depend on <c>T</c>: the run loop of
    /// generated formatters of polymorphic bases, the prefetch of long collections of classes, and the queries
    /// of the top-level writes of Nino.Core's own collection formatters. Never implemented alone. Their queries are read
    /// once per formatter type, into fields of a class generic over the formatter alone, which fold even where the code
    /// asking them is shared generic code over a class <c>T</c> (a field of a class generic over <c>T</c> too would be a
    /// lookup per collection there).
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public interface INinoFormatter : INinoItem
    {
        /// <summary>
        /// Whether this formatter implements the cursor item directly. Its operations must use the same bytes as
        /// Serialize and Deserialize and complete without the reader's or writer's context.
        /// </summary>
        bool HasCursorItem => false;

        /// <summary>
        /// Whether the formatter supplies a positional sealed item that opens one inline body.
        /// A fresh read replaces the destination without reading or reusing its previous value.
        /// </summary>
        bool HasSealedRunItem => false;

        int INinoReadItem.FixedBytes => throw new NotSupportedException();
        NinoLeaves INinoItemLeaves.Leaves => NinoLeaves.None;
        bool INinoReadItem.UnsafeRead(ref NinoReadCursor cursor, ref byte item, bool fresh) =>
            throw new NotSupportedException();
        int INinoWriteItem.WriteSpace => throw new NotSupportedException();
        int INinoWriteItem.UnsafeWrite(ref byte item, ref NinoWriteCursor cursor, int at, int space, int open,
            ref Writer writer) => throw new NotSupportedException();

        /// <summary>
        /// What a value's body does, as <see cref="NinoBodyTraits"/> flags (a constant):
        /// <see cref="NinoBodyTraits.Nests"/> (the default: a formatter that says nothing may open class bodies),
        /// <see cref="NinoBodyTraits.Deferrable"/> and <see cref="NinoBodyTraits.Dispatches"/>. Every
        /// <see cref="CompilerServices.INinoBodyFormatter{T}"/> implements it, and is asked it per value; of other
        /// formatters it is asked once per type (a sealed class whose body opens no class body is written through a
        /// local writer in collection loops). On the non-generic interface, so it is read into a field keyed on the
        /// formatter alone.
        /// </summary>
        int BodyTraits => NinoBodyTraits.Nests;

        /// <summary>
        /// Whether the values of a run of a collection's storage are written in one loop: <see cref="WriteRun"/> and
        /// <see cref="WriteRow"/>, and the formatter then implements both. Generated formatters of flat classes and
        /// structs (<see cref="HasFlat"/>, the default), of polymorphic bases and of raw bodies, composites of items (a
        /// pair, a tuple). Called once.
        /// </summary>
        bool HasRunLoop => HasFlat;

        /// <summary>
        /// Whether <see cref="WriteRun"/> writes a key in front of each value (<see cref="NinoRun.Key"/>), also where a
        /// run without keys takes the ordinary loop (<see cref="HasRunLoop"/> false). Called once.
        /// </summary>
        bool HasKeyedRunLoop => false;

        /// <summary>
        /// Writes each value of <paramref name="run"/> (an array's, a list's, a ring half's, a set's or a dictionary's
        /// values, each after its key where <see cref="NinoRun.Key"/> says one is there) as
        /// <see cref="INinoFormatter{T}.Serialize"/> writes one, skipping free entries. Called only where
        /// <see cref="HasRunLoop"/> is true or, for a run with keys, <see cref="HasKeyedRunLoop"/>, with the run not
        /// empty and the count already written. The run by <c>in</c>: one passed by value is copied with loads wider
        /// than the stores that just built it, which the CPU cannot forward. Not generic: one member serves every
        /// collection and every key Nino.Core writes as its bytes or a string, through a constrained call even from
        /// code shared over a class (IL2CPP 2022.3 cannot build a generic default member, #405).
        /// </summary>
        void WriteRun(in NinoRun run, ref Writer writer) => NinoThrow.MissingCapability(null, nameof(WriteRun));

        /// <summary>
        /// As <see cref="WriteRun"/>, <paramref name="count"/> values in a row (at least one), without keys or free
        /// entries: what most runs are. In registers: a descriptor read right after it was stored made runs of three
        /// values take twice as long. After that count where <paramref name="counted"/> (a constant at each call): the
        /// loop writes it at its own cursor. A formatter without a loop of its own for a row hands it to
        /// <see cref="WriteRun"/> (<see cref="NinoRun.WriteRow{TFormatter}"/>). Called only where
        /// <see cref="HasRunLoop"/> is true.
        /// </summary>
        void WriteRow(ref byte first, int count, bool counted, ref Writer writer) =>
            NinoThrow.MissingCapability(null, nameof(WriteRow));

        /// <summary>Whether this generated dispatch can consume a walk of value slots.</summary>
        bool HasNodeWrite => false;

        /// <summary>Writes a walk with its count header already written or reserved.</summary>
        int WriteNodes<TWalk>(TWalk walk, int count, int key, ref Writer writer)
            where TWalk : struct, INinoNodeWalk =>
            throw new NotSupportedException();

        /// <summary>
        /// Whether <see cref="ReadRun"/> reads the values of a run in one loop: generated formatters of flat classes and
        /// structs (<see cref="HasFlat"/>, the default), of non-generic polymorphic roots (the switch inline in the
        /// loop), and of generic polymorphic bases over a closed instance whose code is shared (a
        /// type argument holding a class), whose loop lies in that instance's own dispatch, as a <c>Tuple</c> over a
        /// class reads its run in its own code. Built-in groups also use it to bring the inner read into the outer
        /// loop. Called once.
        /// </summary>
        bool HasReadRun => HasFlat;

        /// <summary>
        /// Reads each value of <paramref name="run"/> (every one in use, not empty; the count is the caller's) in place
        /// as <see cref="INinoFormatter{T}.Deserialize"/> reads one. Called only where <see cref="HasReadRun"/> is
        /// true. Not generic, as <see cref="WriteRun"/>: from code shared over a class the call is the one indirect
        /// call per collection, never one per value.
        /// </summary>
        void ReadRun(in NinoRun run, ref Reader reader) => NinoThrow.MissingCapability(null, nameof(ReadRun));

        /// <summary>
        /// Whether the run loops are those of a chain of items (false, the default), and the formatter then has all
        /// three (but <see cref="ReadRun"/> where its body reads as fast: <see cref="HasReadRun"/>): generated formatters of classes and structs whose body is flat (raw members, bools, raw T?s and
        /// strings: <see cref="NinoFlat{TLayout,TBody}"/>, <see cref="NinoFlatValues{TBody}"/>, #355), a constant.
        /// Called once.
        /// </summary>
        bool HasFlat => false;

        /// <summary>
        /// The bytes an element of a long array or list brings into the cache (a constant: its object, and a line of
        /// each object its reference members point to), or 0 (the default): generated formatters of non-generic
        /// classes whose collections prefetch. The run estimates its footprint once from this count and
        /// samples allocation order only past the cache threshold. A zero estimate disables prefetching.
        /// </summary>
        int PrefetchBytes => 0;

        /// <summary>
        /// Whether <see cref="PrefetchMembers"/> prefetches the objects an element's members point to (false, the
        /// default: only the elements' own objects are prefetched). Called once.
        /// </summary>
        bool HasMemberPrefetch => false;

        /// <summary>
        /// Prefetches the objects the reference members of <paramref name="value"/> (an element, never null) point to,
        /// through <see cref="NinoPrefetched.At"/>, and returns the sum of what that returned. Called once the
        /// element's own object was prefetched, by Nino.Core's loop over a run of elements, only where
        /// <see cref="HasMemberPrefetch"/> is true.
        /// </summary>
        int PrefetchMembers(object value)
        {
            NinoThrow.MissingCapability(null, nameof(PrefetchMembers));
            return 0;
        }

        /// <summary>
        /// Whether a value's bytes may be known before it is written (false, the default), so that a top-level call
        /// writes it into an array of exactly that size (<see cref="NinoSized"/>): a value of fixed size
        /// (<see cref="INinoFormatter{T}.FixedSize"/>), or one that answers <see cref="INinoFormatter{T}.Size"/> and
        /// has <see cref="INinoFormatter{T}.WriteSized"/> (a collection whose elements are written as one block, a
        /// <c>Tuple</c> of fixed items). Nino.Core's alone. Called once.
        /// </summary>
        internal bool HasSizedWrite => false;

        /// <summary>
        /// Whether a value may go straight into a foreign buffer writer by its elements
        /// (<see cref="INinoFormatter{T}.TryWriteExternal"/>; false, the default). A value of a fixed size, or one that
        /// tells its size (<see cref="HasSizedWrite"/>), goes there without it (<see cref="NinoExternal"/>). Nino.Core's
        /// alone. Called once.
        /// </summary>
        internal bool HasExternalWrite => false;

        /// <summary>
        /// What the formatter behind this one says of its values, or null: <see cref="CachedFormatter{T}"/> alone has
        /// one behind it. Asked once, by <see cref="NinoKind{TFormatter}"/>.
        /// </summary>
        internal NinoFormatterFacts Facts => null;

        /// <summary>
        /// Whether the formatter's values are pairs of items the item loops move (false, the default):
        /// <see cref="ReadCursorRun"/> (<see cref="NinoItemRuns"/>, #355), which takes the data and the bytes left
        /// rather than the reader, so its loop keeps the data, position and end in registers. Strings themselves are
        /// told by their formatters' types, raw and block values by their kind. Nino.Core's alone
        /// (<see cref="KeyValuePairFormatter{TKey,TValue,TKeyFormatter,TValueFormatter}"/>). Called once.
        /// </summary>
        internal bool HasCursorRun => false;

        /// <summary>
        /// Reads the values of <paramref name="run"/> (not empty, every one in use) in place from the data at
        /// <paramref name="data"/> (<paramref name="end"/> bytes) through the item loops; returns the bytes
        /// read. Called only where <see cref="HasCursorRun"/> is true.
        /// </summary>
        internal int ReadCursorRun(scoped NinoRun run, ref byte data, int end)
        {
            NinoThrow.MissingCapability(null, nameof(ReadCursorRun));
            return 0;
        }

        /// <summary>
        /// Whether a dropped value's items are recycled as the items' types (false, the default): a composite of
        /// items (a pair, a value tuple), whose <see cref="INinoFormatter{T}.ItemsMayRecycle"/> and
        /// <see cref="INinoFormatter{T}.RecycleItems"/> <see cref="NinoRecycler"/> calls for the elements a collection
        /// drops. Nino.Core's alone (<c>KeyValuePair</c>, the tuples). Called once.
        /// </summary>
        internal bool RecyclesItems => false;
    }

    /// <summary>
    /// Serializes and deserializes values of <typeparamref name="T"/>.
    /// <para>
    /// Implement this on a <c>struct</c> to get a zero-cost formatter: generic code constrained with
    /// <c>where TFormatter : struct, INinoFormatter&lt;T&gt;</c> calls it as <c>default(TFormatter).Serialize(...)</c>,
    /// which the JIT/AOT compiler specializes and inlines.
    /// </para>
    /// <para>
    /// <see cref="Serialize"/> and <see cref="Deserialize"/> are all a formatter has to implement. The other members
    /// are capabilities with defaults that report none: values of a fixed size (<see cref="FixedSize"/>,
    /// <see cref="WriteFixed"/>), blocks a collection moves as one run (<see cref="BlockMap"/>,
    /// <see cref="ReadBlock"/>), what a class body does (<see cref="INinoFormatter.BodyTraits"/>), the run loop of
    /// polymorphic bases (<see cref="INinoFormatter.HasRunLoop"/>) and the
    /// prefetch of long collections of classes (<see cref="INinoFormatter.PrefetchBytes"/>), implemented by generated
    /// formatters and Nino.Core's own where they apply; Nino.Core's formatters also have internal ones (slots, sized
    /// and external top-level writes, the item loops of pairs).
    /// </para>
    /// <para>
    /// The rule that keeps the defaults free: a call to a default a struct does not override boxes the struct
    /// (CoreCLR, Mono, IL2CPP). The defaults that report a missing member never use the formatter itself (its
    /// <c>GetType()</c>): the box of an unused <c>this</c> is dropped where the JIT inlines them, so a branch the
    /// queries below rule out boxes nothing even where it is compiled (FullOpts code compiled before those fields
    /// are set). So only the queries (<see cref="FixedSize"/>, <see cref="BlockMap"/>,
    /// <see cref="INinoFormatter.BodyTraits"/>, <see cref="INinoFormatter.HasRunLoop"/>,
    /// <see cref="INinoFormatter.PrefetchBytes"/>, <see cref="INinoFormatter.HasMemberPrefetch"/> and the internal
    /// ones) are ever called on a formatter that may lack a capability, once per type into a
    /// <c>static readonly</c> field the JIT folds; the hot members are called only where that field says the
    /// formatter has them, and a formatter that has them implements them, so each is a direct, constrained call.
    /// </para>
    /// </summary>
    public interface INinoFormatter<T> : INinoFormatter
    {
        /// <summary>Writes <paramref name="value"/>.</summary>
        void Serialize(T value, ref Writer writer);

        /// <summary>
        /// Reads a value into <paramref name="value"/>. When <paramref name="value"/> already holds an instance,
        /// formatters reuse it where possible; what they drop follows the ownership rules of <see cref="NinoRecycler"/>
        /// (each dropped instance is recycled exactly once).
        /// </summary>
        void Deserialize(ref Reader reader, ref T value);

        /// <summary>
        /// The bytes <see cref="Serialize"/> writes for any value (any non-null one: a null sealed class is its
        /// presence byte), or -1 when values vary in size (the default). Generated formatters of structs and sealed
        /// classes whose members are all unmanaged values or such structs: there
        /// <see cref="NinoSerializer.Serialize{T}(in T)"/> allocates the result at that size and writes the value
        /// straight into it (<see cref="WriteFixed"/>). A JIT-time constant.
        /// </summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        int FixedSize => -1;

        /// <summary>
        /// Writes <paramref name="value"/> (not null) into the <see cref="FixedSize"/> bytes at
        /// <paramref name="destination"/>: the same bytes as <see cref="Serialize"/>. Called only where
        /// <see cref="FixedSize"/> is not -1, and of a raw formatter (<see cref="INinoRawFormatter"/>, whose
        /// <see cref="FixedSize"/> is -1: its runs are moved as memory) for an item of a composite, into the bytes of
        /// its layout (<see cref="NinoBlocks.ItemSize{TItem,TFormatter}"/>). Implement it explicitly and mark it
        /// <see cref="MethodImplOptions.AggressiveInlining"/>: in front of a public method with an <c>in</c> parameter
        /// the C# compiler puts another, which the JIT is not told to inline. The default is for a raw formatter
        /// generated by 4.0.0-rc.10, which has the marker alone: an assembly with such structs still loads here, and a
        /// composite bound at run time names their formatters.
        /// </summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        void WriteFixed(in T value, ref byte destination)
        {
            if (this is not INinoRawFormatter)
                NinoThrow.MissingCapability(typeof(T), nameof(WriteFixed));
            NinoBlocks.WriteRaw(in value, ref destination);
        }

        /// <summary>
        /// Values a collection moves as blocks of <see cref="FixedSize"/> bytes, or null (the default):
        /// <see cref="DateTimeOffset"/>, tuples and pairs of raw or block items, and generated fixed-size structs. A collection
        /// of them reserves or bounds-checks its whole block once and writes (<see cref="WriteFixed"/>) or reads
        /// (<see cref="ReadBlock"/>) each value at its position with no check of its own; where the map says where each
        /// byte of a block lies in a value's memory, several values at a time by vector shuffles and permutes. A map
        /// that does not (empty, or failed: padding inside an item) moves values one at a time. Called once.
        /// </summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        NinoBlockMap BlockMap() => null;

        /// <summary>
        /// Reads into <paramref name="value"/> the value in the <see cref="FixedSize"/> bytes at
        /// <paramref name="source"/>, with the checks a read of it does otherwise (a <c>bool</c> other than 0 or 1 is
        /// invalid data). Called only where <see cref="BlockMap"/> is not null, and of a raw formatter, which has none,
        /// for an item of a composite, as <see cref="WriteFixed"/>.
        /// </summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        void ReadBlock(ref T value, ref byte source)
        {
            if (this is not INinoRawFormatter)
                NinoThrow.MissingCapability(typeof(T), nameof(ReadBlock));
            NinoBlocks.ReadRaw(ref value, ref source);
        }

        /// <summary>
        /// The bytes of a slot, or -1 (the default): values whose element in a collection is a slot of a fixed size,
        /// where a single value (a member, a tuple's item, a dictionary's key or value) is written another way (a raw
        /// <c>T?</c>: <see cref="UnmanagedNullableFormatter{T}"/>). Every sequence moves them as one block
        /// (<see cref="NinoElementKind.Slot"/>), and writes or reads one that it holds apart through
        /// <see cref="NinoElements.WriteOne{T,TFormatter}"/> and <see cref="NinoElements.ReadOne{T,TFormatter}"/>,
        /// never through <see cref="Serialize"/>. Nino.Core's alone.
        /// </summary>
        internal int SlotStride => -1;

        /// <summary>Writes <paramref name="values"/> (not empty) into the slots at <paramref name="destination"/>.</summary>
        internal void WriteSlots(ref byte destination, ReadOnlySpan<T> values) =>
            NinoThrow.MissingCapability(typeof(T), nameof(WriteSlots));

        /// <summary>
        /// Reads <paramref name="values"/> from their slots, which the caller checked are there, and moves the reader
        /// past them. Overwrites every value; rejects a presence byte other than 0 or 1.
        /// </summary>
        internal void ReadSlots(Span<T> values, ref Reader reader) =>
            NinoThrow.MissingCapability(typeof(T), nameof(ReadSlots));

        /// <summary>
        /// Whether a slot is its value as it lies in memory on this runtime (then also <see cref="SlotStride"/> is the
        /// value's size): a collection that keeps its elements in storage of its own (a set's entries) then moves
        /// them as raw elements are moved, checked by <see cref="CheckSlots"/> on the way in.
        /// </summary>
        internal bool SlotsAreMemory => false;

        /// <summary>
        /// Whether <see cref="WriteSlots"/> may write a run over itself (values moved to the wire as they lie, then
        /// made the wire's bytes in place): <see cref="SlotsAreMemory"/>, and every step of its kernels reads only
        /// the bytes it writes.
        /// </summary>
        internal bool SlotsWriteInPlace => false;

        /// <summary>Rejects a presence byte other than 0 or 1 in <paramref name="count"/> slots (not zero).</summary>
        internal void CheckSlots(ref byte slots, int count) => NinoThrow.MissingCapability(typeof(T), nameof(CheckSlots));

        /// <summary>
        /// Writes <paramref name="value"/> as a single value (<see cref="Serialize"/>'s bytes)
        /// <paramref name="at"/> bytes after <paramref name="cursor"/>, where <see cref="SlotStride"/> bytes are free;
        /// returns whether it has a value, which then takes <paramref name="size"/> bytes behind the presence byte: a
        /// slot's value as an item of a composite in the item loops' cursor form (<c>NinoSlotItem</c>: a dictionary's
        /// <c>int?</c> values beside its string keys). Called only where <see cref="SlotStride"/> is not -1. It takes
        /// the bytes, not the <see cref="NinoWriteCursor"/>: .NET 8 drops the call from items without a slot only after
        /// it chose the locals kept in memory, and a run of a value beside a string kept its cursor there (1.2 times
        /// as long).
        /// </summary>
        internal bool WriteAt(ref byte cursor, int at, in T value, out int size)
        {
            NinoThrow.MissingCapability(typeof(T), nameof(WriteAt));
            size = 0;
            return false;
        }

        /// <summary>
        /// As <see cref="WriteAt"/>, the read (<see cref="Deserialize"/>'s checks): a single value from the
        /// <paramref name="available"/> bytes at <paramref name="source"/> into <paramref name="value"/>; returns the
        /// bytes read. Too few bytes and a presence byte other than 0 or 1 are invalid data.
        /// </summary>
        internal int ReadAt(ref byte source, int available, ref T value)
        {
            NinoThrow.MissingCapability(typeof(T), nameof(ReadAt));
            return 0;
        }

        /// <summary>
        /// Whether a dropped value has an item that may be recycled now (<see cref="INinoFormatter.RecyclesItems"/>),
        /// asked as <see cref="NinoRecycler{T}.MayRecycle"/> is, each time a collection drops elements. Called only
        /// where <see cref="INinoFormatter.RecyclesItems"/> is true.
        /// </summary>
        internal bool ItemsMayRecycle => false;

        /// <summary>
        /// Recycles the items of a dropped <paramref name="value"/>, each once as its own type. Called only where
        /// <see cref="INinoFormatter.RecyclesItems"/> is true.
        /// </summary>
        internal void RecycleItems(in T value)
        {
        }

        /// <summary>
        /// The bytes <paramref name="value"/> is written as, or -1 when they are not known up front (for a given element
        /// type, a JIT-time constant decides which): collections whose elements are written as one block (a count
        /// times a fixed size), and a <c>Tuple</c> of fixed items (its flag alone where it is null). The top-level calls
        /// then allocate the result at that size and write the value straight into it, without the scratch buffer and
        /// the copy out of it (<see cref="NinoSized"/>). Called only where <see cref="INinoFormatter.HasSizedWrite"/> is
        /// true and <see cref="FixedSize"/> does not answer already.
        /// </summary>
        internal int Size(T value)
        {
            NinoThrow.MissingCapability(typeof(T), nameof(Size));
            return -1;
        }

        /// <summary>Writes <paramref name="value"/> into the <see cref="Size"/> bytes at <paramref name="destination"/>.</summary>
        internal void WriteSized(T value, ref byte destination) =>
            NinoThrow.MissingCapability(typeof(T), nameof(WriteSized));

        /// <summary>
        /// Writes <paramref name="value"/> as a whole payload straight into <paramref name="buffer"/>, which is not
        /// Nino's own, and returns true, or returns false (nothing written) where it cannot, and the caller writes it
        /// through a scratch copy: hands its elements to <see cref="NinoExternal"/>. Called only where
        /// <see cref="INinoFormatter.HasExternalWrite"/> is true.
        /// </summary>
        internal bool TryWriteExternal(T value, IBufferWriter<byte> buffer)
        {
            NinoThrow.MissingCapability(typeof(T), nameof(TryWriteExternal));
            return false;
        }
    }

    /// <summary>
    /// Top-level serialization of a value whose size its formatter knows (<see cref="INinoFormatter{T}.FixedSize"/>,
    /// <see cref="INinoFormatter{T}.Size"/>).
    /// </summary>
    internal static class NinoSized
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void WriteArray<T, TFormatter>(T[] value, ref byte destination)
            where TFormatter : struct, INinoFormatter<T>
        {
            if (NinoKind<T, TFormatter>.Kind == NinoElementKind.Raw && value != null)
                NinoLayout<T>.WriteLengthPrefixed(ref destination,
                    ref Unsafe.As<T, byte>(ref NinoUnsafe.GetArrayDataReference(value)), value.Length);
            else
                NinoElements.WriteSized<T, TFormatter>(ref destination, value, value == null);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool TryWriteArray<T, TFormatter>(T[] value, NinoArrayBufferWriter buffer)
            where TFormatter : struct, INinoFormatter<T>
        {
            int size = NinoElements.SizedBytes<T, TFormatter>(value == null ? -1 : value.Length);
            if (size < 0 || (value is byte[] bytes && ReferenceEquals(bytes, buffer.Buffer)))
                return false;
            if (!BitConverter.IsLittleEndian)
                NinoThrow.BigEndianHost();

            int index = buffer.Index;
            var storage = buffer.Buffer;
            if ((uint)size > (uint)(storage.Length - index))
            {
                if (size > int.MaxValue - index)
                    return false;
                storage = buffer.Grow(size);
            }
            WriteArray<T, TFormatter>(value, ref Unsafe.Add(ref NinoUnsafe.GetArrayDataReference(storage), index));
            buffer.Index = index + size;
            return true;
        }

        /// <summary>
        /// Whether <see cref="Serialize{T,TFormatter}"/> may apply: the formatter says so
        /// (<see cref="NinoKind{TFormatter}.SizedWrite"/>), or the value is a block (a DateTimeOffset, a closed generic
        /// struct: their formatters are not asked HasSizedWrite, and <see cref="NinoSerializer.GetFixedSize{T}"/> stays
        /// -1 for them).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool Applies<T, TFormatter>() where TFormatter : struct, INinoFormatter<T> =>
            NinoKind<TFormatter>.SizedWrite || NinoBlockCollections.FixedSize<T, TFormatter>() >= 0;

        /// <summary>
        /// <paramref name="value"/> as a new array of exactly its bytes, written straight into it; null when its size is
        /// not known up front. The same bytes as a writer writes. Only where <see cref="Applies{T,TFormatter}"/>.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static byte[] Serialize<T, TFormatter>(T value) where TFormatter : struct, INinoFormatter<T>
        {
            // A block (a tuple, a pair, a DateTimeOffset, a closed generic struct): a constant. The type first: it folds
            // before the JIT inlines the branch, whose address of the parameter would keep a list's on the stack and
            // whose calls would take the budget of the caller's scratch write where this method returns null.
            if (typeof(T).IsValueType && !RuntimeHelpers.IsReferenceOrContainsReferences<T>() &&
                NinoBlockCollections.FixedSize<T, TFormatter>() >= 0)
                return NinoDirect.WriteFixed<T, TFormatter>(value);

            int size = default(TFormatter).Size(value);
            if (size < 0)
                return null;
            // Bytes are written little-endian, as Writer does (which rejects other hosts).
            if (!BitConverter.IsLittleEndian)
                NinoThrow.BigEndianHost();
            // Zeroed, not uninitialized: the clearing brings the lines into the cache (as a fast string store), where
            // vector stores into fresh lines first read each one; 1,000 (int, long) took 1.3 times as long.
            var bytes = new byte[size];
            default(TFormatter).WriteSized(value, ref NinoUnsafe.GetArrayDataReference(bytes));
            return bytes;
        }
    }

    /// <summary>The formatter of a type, for code that only has a <see cref="Type"/>.</summary>
    internal abstract class NinoFormatterBase
    {
        /// <summary>
        /// The boxed entry point of the formatter's type, created where the type is a generic argument rather than
        /// by closing <see cref="BoxedFormatter{T}"/> at run time (which NativeAOT cannot do).
        /// </summary>
        internal abstract BoxedFormatter CreateBoxed();

        /// <summary>
        /// The struct formatter this one calls, or null: the resolver uses it as an element or member formatter
        /// directly (inlined, and raw where it is), rather than through <see cref="CachedFormatter{T}"/>.
        /// </summary>
        internal virtual Type StructType => null;
    }

    /// <summary>
    /// The formatter of <typeparamref name="T"/> held by <see cref="NinoFormatterCache{T}"/>, for code that only finds
    /// it at runtime (top-level calls, <see cref="CachedFormatter{T}"/>): a <see cref="StructFormatter{T,TFormatter}"/>
    /// around a struct formatter, called virtually. Every formatter users write is a struct
    /// <see cref="INinoFormatter{T}"/>; this class is only the dispatch carrier and is not part of the API.
    /// </summary>
    internal abstract class NinoFormatterBase<T> : NinoFormatterBase, INinoFormatter<T>
    {
        internal sealed override BoxedFormatter CreateBoxed() => new BoxedFormatter<T>();

        public abstract void Serialize(T value, ref Writer writer);

        public abstract void Deserialize(ref Reader reader, ref T value);

        /// <summary>
        /// Writes <paramref name="value"/> as a whole payload into <paramref name="buffer"/> (the top-level calls): the
        /// writer is created by the formatter's class, specialized for the struct formatter, so the JIT keeps it in
        /// registers there rather than in the memory of a caller that passes its address (see
        /// <see cref="INinoTopFormatter{T}"/>).
        /// </summary>
        internal abstract void Write(T value, NinoArrayBufferWriter buffer);

        /// <summary>Writes a whole payload into a buffer writer that is not Nino's own: through the scratch buffer here,
        /// straight into its span where the size is known before (<see cref="NinoExternal"/>).</summary>
        // The overrides are forced inline, and so are the steps below them for a single value, for an array of two to
        // four dimensions and through the scratch buffer: SerializeOther inlines the override its calls go to, and pays
        // from its own budget for what is below a step that is not.
        internal virtual void WriteExternal(T value, IBufferWriter<byte> buffer) =>
            NinoScratch.CopyTo(value, new NinoSerializer.FormatterWriter<T>(this), buffer);

        /// <summary>
        /// Reads a whole payload into a new value (the top-level calls): the reader is created by the formatter's
        /// class, for the reasons of <see cref="Write"/>.
        /// </summary>
        internal abstract T Read(ReadOnlySpan<byte> data);

        /// <summary>Whether the formatter writes exactly the in-memory bytes of <typeparamref name="T"/>.</summary>
        internal virtual bool IsRaw => false;

        /// <summary>Set when <typeparamref name="T"/> is an array written as its length and one raw block.</summary>
        internal virtual INinoRawArrayFormatter RawArray => null;

        /// <summary>
        /// The size of every (non-null) value when it is fixed (<see cref="INinoFormatter{T}.FixedSize"/>), else -1.
        /// Read through <see cref="NinoTopFormatter{T}.Formatter"/>, whose exact class Tier1 code knows, so a constant.
        /// </summary>
        internal virtual int FixedSize => -1;

        /// <summary>A new array of exactly the value's bytes; only when <see cref="FixedSize"/> is not -1.</summary>
        internal virtual byte[] SerializeFixed(T value) => null;

        /// <summary>
        /// Whether <see cref="SerializeSized"/> may apply (<see cref="INinoFormatter.HasSizedWrite"/>, or a value that is
        /// a block). Read through <see cref="NinoTopFormatter{T}.Formatter"/>, as <see cref="FixedSize"/>, so a constant.
        /// </summary>
        internal virtual bool Sized => false;

        /// <summary>A new array of exactly the value's bytes when its size is known up front (<see cref="Sized"/>), else null.</summary>
        internal virtual byte[] SerializeSized(T value) => null;

        /// <summary>
        /// This formatter, counting each read toward the depth limit, for a type that can hold itself through
        /// collections (<see cref="NinoNesting"/>); the formatter itself where it cannot be wrapped.
        /// </summary>
        internal virtual NinoFormatterBase<T> Counted() => this;

        /// <summary>
        /// What the struct formatter this one wraps says of its values, which <see cref="CachedFormatter{T}"/> reports
        /// as its own; the moves below are made only where they say so, a whole run in one virtual call (#440, #638).
        /// Raw values are told by <see cref="IsRaw"/>. None for any other formatter: a missing one, and a nesting one,
        /// which counts each value toward the depth limit.
        /// </summary>
        internal virtual NinoFormatterFacts Facts => NinoFormatterFacts.None;

        /// <summary><see cref="INinoFormatter.WriteRun"/> of the wrapped struct formatter.</summary>
        internal virtual void WriteRun(in NinoRun run, ref Writer writer) =>
            NinoThrow.MissingCapability(typeof(T), nameof(WriteRun));

        /// <summary><see cref="INinoFormatter.WriteRow"/> of the wrapped struct formatter.</summary>
        internal virtual void WriteRow(ref byte first, int count, bool counted, ref Writer writer) =>
            NinoThrow.MissingCapability(typeof(T), nameof(WriteRow));

        /// <summary><see cref="INinoFormatter.ReadRun"/> of the wrapped struct formatter.</summary>
        internal virtual void ReadRun(in NinoRun run, ref Reader reader) =>
            NinoThrow.MissingCapability(typeof(T), nameof(ReadRun));

        /// <summary><see cref="INinoFormatter{T}.WriteFixed"/> of the wrapped struct formatter: one value, as a
        /// composite holding it writes it.</summary>
        internal virtual void WriteFixed(in T value, ref byte destination) =>
            NinoThrow.MissingCapability(typeof(T), nameof(WriteFixed));

        /// <summary><see cref="INinoFormatter{T}.ReadBlock"/>, as <see cref="WriteFixed"/>.</summary>
        internal virtual void ReadBlock(ref T value, ref byte source) =>
            NinoThrow.MissingCapability(typeof(T), nameof(ReadBlock));

        /// <summary><see cref="NinoBlockCollections.WriteOneByOne{T, TFormatter}"/> over the wrapped struct formatter,
        /// or <see cref="NinoBlockCollections.WriteObjects{T, TFormatter}"/>: the values of a run no kernel takes.
        /// </summary>
        internal virtual void WriteBlocks(ref T first, int count, ref byte destination) =>
            NinoThrow.MissingCapability(typeof(T), nameof(WriteBlocks));

        /// <summary><see cref="NinoBlockCollections.ReadOneByOne{T, TFormatter}"/>, as <see cref="WriteBlocks"/>.
        /// </summary>
        internal virtual void ReadBlocks(ref T first, int count, ref byte source, int step, bool clear) =>
            NinoThrow.MissingCapability(typeof(T), nameof(ReadBlocks));
    }

    /// <summary>Formatters of arrays whose elements are written as one raw block.</summary>
    internal interface INinoRawArrayFormatter
    {
        /// <summary>Wire size of one element; 0 when elements are not written as one block on this runtime.</summary>
        int ElementSize { get; }

        /// <summary>
        /// Writes the length and the elements of <paramref name="array"/> (a <c>T[]</c>, not null) into
        /// <paramref name="buffer"/>: one capacity check, the length and one block copy.
        /// </summary>
        void Write(NinoArrayBufferWriter buffer, System.Array array);

        /// <summary><paramref name="array"/> (not null) as a new byte array of exactly its size.</summary>
        byte[] Serialize(System.Array array);

        /// <summary>
        /// Reads a whole payload holding one array, into <paramref name="existing"/> (null or a <c>T[]</c>) where
        /// possible. Code specialized for the element type, with its own reader.
        /// </summary>
        System.Array Read(System.ReadOnlySpan<byte> data, System.Array existing);

        /// <summary>Reads a checked raw payload split across two spans, reusing the array when safe.</summary>
        bool TryReadSegments(System.ReadOnlySpan<byte> left, System.ReadOnlySpan<byte> right, int count,
            ref System.Array existing);
    }

    /// <summary>
    /// Whether a formatter writes its values as their raw memory, asked where a run of them, or a presence byte with
    /// one, is then moved another way. One value asks nobody: a raw formatter writes and reads it like any other of a
    /// fixed size (<see cref="INinoFormatter{T}.WriteFixed"/>, <see cref="INinoFormatter{T}.ReadBlock"/>).
    /// </summary>
    internal static class RawFormatter
    {
        /// <summary>
        /// Whether <typeparamref name="TFormatter"/> writes values of <typeparamref name="T"/> as their raw memory,
        /// which is their wire layout on this runtime. Folds to a constant once inlined: raw values are unmanaged, so
        /// for a reference type (whose code is shared, where a static field of a class generic over it would be a
        /// runtime lookup) it is false without a lookup.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool Is<T, TFormatter>() where TFormatter : INinoFormatter<T> =>
            !RuntimeHelpers.IsReferenceOrContainsReferences<T>() && Raw<T, TFormatter>.Is;

        /// <summary>
        /// Whether <typeparamref name="TFormatter"/> has the marker, whatever this runtime's layout of
        /// <typeparamref name="T"/>: for a caller that converts as the formatter does, or whose type is laid out alike
        /// everywhere. A test of types, which the JIT folds while it imports the caller and ILC at all. The field of
        /// <see cref="Is{T,TFormatter}"/>, read in an inlined call, had the JIT import the other way too, whose reads
        /// and writes of a nullable's fields made it split <c>T?</c> locals into their fields and join them again
        /// through the stack (NullableTest.NinoDeserializeNullableStruct: a store-forwarding stall per read). The
        /// netstandard builds read the field: Mono and IL2CPP fold neither.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool IsMarked<T, TFormatter>() where TFormatter : INinoFormatter<T> =>
#if NET8_0_OR_GREATER
            typeof(INinoRawFormatter).IsAssignableFrom(typeof(TFormatter));
#else
            Is<T, TFormatter>();
#endif

        private static class Raw<T, TFormatter> where TFormatter : INinoFormatter<T>
        {
            public static readonly bool Is = Compute();

            // Raw only where the value's memory is its wire layout (see NinoLayout). T is the formatter's own type, so
            // no reflection over its interfaces is needed (which trimming and NativeAOT may not keep).
            // CachedFormatter<T> is raw where the formatter it stands for is: its values are moved as memory, without a
            // call (#638).
            private static bool Compute() =>
                typeof(TFormatter) == typeof(CachedFormatter<T>)
                    ? NinoRaw.Is<T>()
                    : typeof(INinoRawFormatter).IsAssignableFrom(typeof(TFormatter)) &&
                      NinoLayout.Get(typeof(T), Unsafe.SizeOf<T>()).Canonical;
        }
    }

    /// <summary>
    /// The members every wrapper of a struct formatter shares: calls through to <typeparamref name="TFormatter"/>
    /// (inlined), and the top-level calls with a writer or reader of their own (<see cref="NinoDirect"/>). Not sealed,
    /// but its leaves are: <see cref="NinoTopFormatter{T}.Formatter"/> holds one of them, whose exact class Tier1 code
    /// knows, so these calls are devirtualized there as they were when each leaf declared them.
    /// </summary>
    internal abstract class StructFormatterBase<T, TFormatter> : NinoFormatterBase<T>
        where TFormatter : struct, INinoFormatter<T>
    {
        internal sealed override Type StructType => typeof(TFormatter);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public sealed override void Serialize(T value, ref Writer writer) =>
            default(TFormatter).Serialize(value, ref writer);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public sealed override void Deserialize(ref Reader reader, ref T value) =>
            default(TFormatter).Deserialize(ref reader, ref value);

        internal override void Write(T value, NinoArrayBufferWriter buffer) =>
            NinoDirect.Write<T, TFormatter>(in value, buffer, RuntimeHelpers.IsReferenceOrContainsReferences<T>());

        internal override T Read(ReadOnlySpan<byte> data) => NinoDirect.Deserialize<T, TFormatter>(data);

        // Asked for on first use: most types are never an element of another assembly's collection. Published with a
        // barrier: two collections of one type may start on two threads, and IL2CPP adds none to a plain store.
        private NinoFormatterFacts _facts;

        internal sealed override NinoFormatterFacts Facts => Volatile.Read(ref _facts) ??
            Interlocked.CompareExchange(ref _facts, NinoFormatterFacts.Of<T, TFormatter>(), null) ?? _facts;

        // The formatter's own code, and no kernel or shared loop over it: an override is compiled ahead of time for
        // every registered type, whatever holds it, and with those named here a small NativeAOT program had up to 1.8
        // times the code. The collection brings the kernels, by what Facts and IsRaw tell. The values of a formatter
        // without a loop of its own or a fixed size go one by one, a virtual call each.
        internal sealed override void WriteRun(in NinoRun run, ref Writer writer) =>
            default(TFormatter).WriteRun(in run, ref writer);

        internal sealed override void WriteRow(ref byte first, int count, bool counted, ref Writer writer) =>
            default(TFormatter).WriteRow(ref first, count, counted, ref writer);

        internal sealed override void ReadRun(in NinoRun run, ref Reader reader) =>
            default(TFormatter).ReadRun(in run, ref reader);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal sealed override void WriteFixed(in T value, ref byte destination) =>
            default(TFormatter).WriteFixed(in value, ref destination);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal sealed override void ReadBlock(ref T value, ref byte source) =>
            default(TFormatter).ReadBlock(ref value, ref source);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal sealed override void WriteBlocks(ref T first, int count, ref byte destination)
        {
            if (typeof(T).IsValueType)
                NinoBlockCollections.WriteOneByOne<T, TFormatter>(ref destination, ref first, count,
                    default(TFormatter).FixedSize);
            else
                NinoBlockCollections.WriteObjects<T, TFormatter>(ref destination, ref first, count,
                    default(TFormatter).FixedSize);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal sealed override void ReadBlocks(ref T first, int count, ref byte source, int step, bool clear) =>
            NinoBlockCollections.ReadOneByOne<T, TFormatter>(ref source, ref first, count,
                default(TFormatter).FixedSize, step, clear);
    }

    /// <summary>Wraps a struct formatter as a <see cref="NinoFormatterBase{T}"/>.</summary>
    internal sealed class StructFormatter<T, TFormatter> : StructFormatterBase<T, TFormatter>
        where TFormatter : struct, INinoFormatter<T>
    {
        internal override NinoFormatterBase<T> Counted() => new NestingFormatter<T, TFormatter>();

        internal override bool IsRaw => RawFormatter.Is<T, TFormatter>();

        internal override INinoRawArrayFormatter RawArray =>
            default(TFormatter) is INinoRawArrayFormatter raw && raw.ElementSize != 0 ? raw : null;

        // Asked once: in code shared over a class .NET 8 does not inline a property that calls a generic method, a call
        // for every tuple with a string.
        private static readonly bool IsSized = NinoSized.Applies<T, TFormatter>();

        internal override bool Sized => IsSized;

        internal override byte[] SerializeSized(T value) => NinoSized.Serialize<T, TFormatter>(value);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal override void WriteExternal(T value, IBufferWriter<byte> buffer)
        {
            // The base's line, not a call of it: the JIT inlines at most 20 levels deep, marked or not, and from
            // SerializeOther down to the strings of an array of pairs there are as many. A level more here left the
            // run's own accessors as calls, twice per string.
            if (!NinoExternal.TryWrite<T, TFormatter>(value, buffer))
                NinoScratch.CopyTo(value, new NinoSerializer.FormatterWriter<T>(this), buffer);
        }
    }

    /// <summary>
    /// The formatter of a type that can hold itself through collections (<see cref="NinoNesting"/>): each read
    /// counts toward <see cref="NinoSettings.MaxDepth"/>, as a class body does, so data nested deeper throws instead of
    /// overflowing the stack. The resolver reads a type reached again inside its own formatter through
    /// <see cref="CachedFormatter{T}"/>, so each level of such data passes through here, and <see cref="StructType"/>
    /// is null, so it does not inline the formatter as an element's. Generated code counts each level in a struct of
    /// its own instead (the generator's nesting formatter: <c>EnterStruct</c>, then this formatter's
    /// <typeparamref name="TFormatter"/>, which names that struct for its elements), a direct call. Writes count
    /// too (<see cref="Writer.EnterStruct"/>): an object graph nested too deep, or a collection that holds itself,
    /// throws <see cref="InvalidOperationException"/> instead of overflowing the stack.
    /// </summary>
    internal sealed class NestingFormatter<T, TFormatter> : NinoFormatterBase<T>
        where TFormatter : struct, INinoFormatter<T>
    {
        public override void Serialize(T value, ref Writer writer)
        {
            writer.EnterStruct(typeof(T));
            default(TFormatter).Serialize(value, ref writer);
            writer.ExitStruct();
        }

        public override void Deserialize(ref Reader reader, ref T value)
        {
            reader.EnterStruct(typeof(T));
            default(TFormatter).Deserialize(ref reader, ref value);
            reader.ExitStruct();
        }

        internal override void Write(T value, NinoArrayBufferWriter buffer) =>
            NinoDirect.Write<T, TFormatter>(in value, buffer, holdsReferences: true);

        internal override T Read(ReadOnlySpan<byte> data) => NinoDirect.Deserialize<T, TFormatter>(data);
    }

    /// <summary>
    /// <see cref="StructFormatter{T,TFormatter}"/> of a formatter of fixed size, registered by generated code
    /// (<see cref="NinoTypes.RegisterFixed{T,TFormatter}"/>): the regular byte array call writes into an
    /// array of exactly that size too, and the one into a buffer without a writer.
    /// </summary>
    internal sealed class FixedStructFormatter<T, TFormatter> : StructFormatterBase<T, TFormatter>
        where TFormatter : struct, INinoFormatter<T>
    {
        internal override int FixedSize => default(TFormatter).FixedSize;

        internal override byte[] SerializeFixed(T value) => NinoDirect.WriteFixed<T, TFormatter>(value);

        // Marked, unlike the writes of the other formatters: this one is small for every type, theirs would bring a
        // whole body into the caller, whose inlining budget then ends inside it. Only a sealed class can be null (a T?
        // has no fixed size), and NinoUnsafe.IsNull would be a call in code shared over classes (NinoDirect.Write).
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal override void Write(T value, NinoArrayBufferWriter buffer)
        {
            if (value == null)
                NinoDirect.WriteNull(buffer);
            else
                NinoDirect.WriteFixed<T, TFormatter>(value, buffer);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal override void WriteExternal(T value, IBufferWriter<byte> buffer)
        {
            // The generated getter's literal, for a class too (TryWrite knows a fixed size only of a block).
            if (!NinoExternal.TryWriteFixed<T, TFormatter>(value, default(TFormatter).FixedSize, buffer))
                base.WriteExternal(value, buffer);
        }
    }

    /// <summary>
    /// <see cref="StructFormatter{T,TFormatter}"/> of a generated formatter, registered by generated code
    /// (<see cref="NinoTypes.RegisterTop{T,TFormatter,TTop}"/>), whose regular top-level calls go through
    /// <typeparamref name="TTop"/>, which creates their writer and reader (see <see cref="INinoTopFormatter{T}"/>).
    /// </summary>
    internal sealed class TopStructFormatter<T, TFormatter, TTop> : StructFormatterBase<T, TFormatter>
        where TFormatter : struct, INinoFormatter<T>
        where TTop : struct, INinoTopFormatter<T>
    {
        internal override void Write(T value, NinoArrayBufferWriter buffer) => default(TTop).Write(value, buffer);

        internal override T Read(ReadOnlySpan<byte> data) => default(TTop).Read(data);
    }

    /// <summary>
    /// The formatter Nino uses for <typeparamref name="T"/> (registered by generated code, declared with
    /// <c>[assembly: NinoFormatter]</c>, or built on first use), as a struct: it writes what
    /// <c>NinoSerializer.Serialize(value, ref writer)</c> writes. Pass it as the element formatter of a built-in
    /// formatter for an element type whose formatter you cannot name (a <c>[NinoType]</c>); generated code uses it
    /// for type parameters and types whose formatter is only known at run time. Tier1 code calls (and inlines) the
    /// formatter directly where <typeparamref name="T"/> is exact (<see cref="NinoTopFormatter{T}"/>); shared generic
    /// code and AOT runtimes make one virtual call. A collection moves its raw values and blocks itself, as those of a
    /// formatter it can name, and hands a run of others to the formatter that has a loop for them, one virtual call for
    /// all: values of a fixed size, a polymorphic base's, a flat type's item by item (#440, #638).
    /// </summary>
    [NinoFormatterTraits(FormatterTraits.Cached)]
    public struct CachedFormatter<T> : INinoFormatter<T>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Serialize(T value, ref Writer writer) => NinoTopFormatter<T>.Formatter.Serialize(value, ref writer);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Deserialize(ref Reader reader, ref T value) =>
            NinoTopFormatter<T>.Formatter.Deserialize(ref reader, ref value);

        // What the registered formatter has is asked once and answered whole (#440, #638), and whether its values are
        // raw where that is decided (RawFormatter); each call below moves a run, or one value a composite holds. Not
        // forwarded: slots, runs of pairs and the sized writes are of Nino.Core's own formatters, which generated code
        // and the resolver name directly; an item at the caller's cursor would be a call each, as Serialize is; and a
        // polymorphic base's loop over a chain of nodes is generic over the walk, a member that is looked up at each
        // call through the base class and compiled ahead of time for every type and every walk.
        NinoFormatterFacts INinoFormatter.Facts => NinoTopFormatter<T>.Formatter.Facts;

        // From a field, a constant as every other formatter's: the item loops ask for it per element (NinoValueItem).
        int INinoFormatter<T>.FixedSize => Registered.FixedSize;

        NinoBlockMap INinoFormatter<T>.BlockMap() => NinoTopFormatter<T>.Formatter.Facts.BlockMap;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        void INinoFormatter<T>.WriteFixed(in T value, ref byte destination)
        {
            if (NinoRaw.Is<T>())
                NinoLayout<T>.Write(ref destination, in value);
            else
                NinoTopFormatter<T>.Formatter.WriteFixed(in value, ref destination);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        void INinoFormatter<T>.ReadBlock(ref T value, ref byte source)
        {
            if (NinoRaw.Is<T>())
                value = NinoLayout<T>.Read(ref source);
            else
                NinoTopFormatter<T>.Formatter.ReadBlock(ref value, ref source);
        }

        void INinoFormatter.WriteRun(in NinoRun run, ref Writer writer) =>
            NinoTopFormatter<T>.Formatter.WriteRun(in run, ref writer);

        // A single value as one: a loop's entry on top of the forward wrote one flat class in up to 1.19 times the time
        // of its virtual call (local, alternated). A read of one is told apart before the run is built
        // (NinoRuns.UseReadRun).
        void INinoFormatter.WriteRow(ref byte first, int count, bool counted, ref Writer writer)
        {
            if (count != 1)
            {
                NinoTopFormatter<T>.Formatter.WriteRow(ref first, count, counted, ref writer);
                return;
            }

            if (counted)
                writer.WriteLength(count);
            NinoTopFormatter<T>.Formatter.Serialize(Unsafe.As<byte, T>(ref first), ref writer);
        }

        void INinoFormatter.ReadRun(in NinoRun run, ref Reader reader) =>
            NinoTopFormatter<T>.Formatter.ReadRun(in run, ref reader);

        private static class Registered
        {
            public static readonly int FixedSize = NinoTopFormatter<T>.Formatter.Facts.FixedSize;
        }
    }
}
