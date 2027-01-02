using System;
using System.CodeDom.Compiler;
using System.Reflection;
using System.Runtime.CompilerServices;
using Nino.Core.CompilerServices;

namespace Nino.Core.Internal
{
    // A fused read checks as it copies into private storage. Reuse needs a separate preflight
    // before publishing any changes. Other checked layouts keep their existing validation path.
    internal enum NinoReadCheck { None, Separate, Fused }

    /// <summary>
    /// How a collection moves the elements of a value type without references: one path per kind, the same in every
    /// collection, decided once by <see cref="NinoKind{T,TFormatter}"/> in the order the members are listed (#355).
    /// Elements with references are always <see cref="PerValue"/>; what else they do is the formatter's
    /// (<see cref="NinoKind{TFormatter}"/>: strings, polymorphic loops, prefetch).
    /// </summary>
    internal enum NinoElementKind : byte
    {
        /// <summary>One value at a time through the formatter's <c>Serialize</c> and <c>Deserialize</c>, a constrained
        /// call per element.</summary>
        PerValue,

        /// <summary>
        /// Values written as their memory: one block, copied by the SIMD kernels. Only where this runtime's layout of
        /// the type is its wire layout, by Nino's one layout check (<see cref="RawFormatter{T,TFormatter}"/>: an
        /// <see cref="INinoRawFormatter"/> whose <c>NinoLayout</c> is canonical here); being unmanaged is not enough,
        /// and a type laid out otherwise on this runtime is a block (its BlockMap) or per value.
        /// <see cref="NinoNullable{T}"/> is one.
        /// </summary>
        Raw,

        /// <summary>Slots of a fixed size (<see cref="INinoFormatter{T}.SlotStride"/>: a raw <c>T?</c>): one
        /// block, written and read by the slot kernels.</summary>
        Slot,

        /// <summary>
        /// Block formatters (<see cref="INinoFormatter{T}.BlockMap"/>: <see cref="DateTimeOffset"/>, value tuples,
        /// pairs and generated structs whose items are raw or blocks, composed by
        /// <see cref="NinoBlockMap.Item{TItem,TFormatter}"/>): one block, each value moved by the block kernels (one
        /// copy where the block is the value's memory here, <see cref="NinoBlockPlan{T,TFormatter}.IsMemory"/>).
        /// </summary>
        Block,
    }

    /// <summary>The element kind of <see cref="NinoKind{T,TFormatter}"/>, read where code may be shared.</summary>
    internal static class NinoKind
    {
        /// <summary>
        /// The kind of <typeparamref name="T"/>'s elements under <typeparamref name="TFormatter"/>: a JIT-time
        /// constant, <see cref="NinoElementKind.PerValue"/> without a lookup for values with references (whose code
        /// may be shared over a class).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static NinoElementKind Of<T, TFormatter>() where TFormatter : struct, INinoFormatter<T> =>
            RuntimeHelpers.IsReferenceOrContainsReferences<T>()
                ? NinoElementKind.PerValue
                : NinoKind<T, TFormatter>.Kind;

        /// <summary>
        /// The wire bytes of each element whose kind moves them as one block (raw, slot, block), else -1. A JIT-time
        /// constant; -1 without a lookup for values with references.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int Stride<T, TFormatter>() where TFormatter : struct, INinoFormatter<T> =>
            RuntimeHelpers.IsReferenceOrContainsReferences<T>() ? -1 : NinoKind<T, TFormatter>.Stride;
    }

    /// <summary>
    /// What <typeparamref name="TFormatter"/> says of every value, read once: its body traits, whether it writes
    /// strings, its cursor form, its run loop, its prefetch and its top-level writes. A formatter without a capability
    /// answers its query through the interface's default, boxed, so the queries are asked here once and the hot paths
    /// read these fields and call a member only where the formatter has it (a constrained call). Generic over the
    /// formatter alone, so a field folds where the code reading it is shared over a class element (whose formatter is
    /// still its exact struct), where a field of a class generic over the element would be a lookup per collection.
    /// Code asks it before any path that returns earlier, so the class is initialized when Tier1 compiles it.
    /// </summary>
    internal static class NinoKind<TFormatter> where TFormatter : struct, INinoFormatter
    {
        // Of the formatter behind a CachedFormatter<T>, null for every other one: its answers stand in for the queries
        // of a run's loops below, which CachedFormatter<T> does not have itself (#638).
        private static readonly NinoFormatterFacts Facts = default(TFormatter).Facts;

        /// <summary><see cref="INinoFormatter.BodyTraits"/> (<see cref="NinoBodyTraits"/> flags).</summary>
        public static readonly int Traits = default(TFormatter).BodyTraits;

        /// <summary>
        /// Whether the formatter writes strings in the default encoding (<see cref="StringFormatter"/>): the keys a
        /// polymorphic value's generated loop writes itself (<see cref="NinoRun.WriteKey"/>). A <c>typeof</c>, a
        /// constant on every runtime (NativeAOT and IL2CPP too). Collections move strings through the string run
        /// kernels (<see cref="Strings"/>).
        /// </summary>
        public static bool IsString
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => typeof(TFormatter) == typeof(StringFormatter);
        }

        /// <summary>
        /// Whether the formatter writes strings, in the default encoding or UTF-8
        /// (<see cref="Utf8StringFormatter"/>): a run of them is moved by the item loops
        /// (<see cref="NinoItemRuns"/>), one call not generic over the element. A <c>typeof</c>, as
        /// <see cref="IsString"/>: a constant in code shared over a class too, where a field of this class is not.
        /// The private <c>NinoRuns.Write</c> and <see cref="NinoCollections.WriteSpan{T,TFormatter}"/>, inlined into
        /// every collection's write, write the two tests out: the JIT folds those while it imports the method, and a
        /// property only once it has inlined it, which left the run on the stack of writes without a string (asm.py,
        /// Arm64: an array of classes 6 to 13 stack accesses, an <c>int[][]</c> 64 to 145).
        /// Where a JIT compiles it asks <see cref="Traits"/> too, whose flags are never negative: that initializes this
        /// class in a process that moves only strings, so the flags tested beside this one (<c>Strings || CursorItem
        /// &amp;&amp; ...</c>) are constants there and not loads behind a check. NativeAOT and IL2CPP have no such
        /// constants: the <c>typeof</c> stays alone.
        /// </summary>
        public static bool Strings
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => (typeof(TFormatter) == typeof(StringFormatter) || typeof(TFormatter) == typeof(Utf8StringFormatter))
#if NET8_0_OR_GREATER
                && (!RuntimeFeature.IsDynamicCodeCompiled || Traits >= 0)
#endif
                ;
        }

#if NET8_0_OR_GREATER
        /// <summary>
        /// Whether the formatter writes raw values (<see cref="INinoRawFormatter"/>, whatever this runtime's layout) or
        /// strings in either encoding, by its type alone. One <c>return</c> without <c>||</c>: from .NET 10 on the JIT
        /// puts its constant into the caller's branch as it inlines the property, before it looks for calls that take
        /// the address of a local; the several returns of a <c>||</c> leave a temporary, whose test folds only after
        /// that (<see cref="Strings"/>), as this one does on .NET 8.
        /// </summary>
        public static bool RawOrStrings
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => typeof(INinoRawFormatter).IsAssignableFrom(typeof(TFormatter)) |
                typeof(TFormatter) == typeof(StringFormatter) | typeof(TFormatter) == typeof(Utf8StringFormatter);
        }
#endif

        /// <summary>
        /// Whether a run of this formatter's values goes through the one loop of item rows
        /// (<see cref="NinoItemRuns.ReadValues{T,TFormatter}"/>): strings, and slots of values that are items. Flat
        /// structs are items with loops of their own. One <c>return</c> without <c>||</c>, and the two types not
        /// through <see cref="Strings"/>: from .NET 10 on the JIT then puts the constant into the caller's branch as
        /// it inlines the property. With a <c>||</c> here or behind <see cref="Strings"/> it folds too late, and every
        /// read of a list or an array of strings held its reader on the stack (asm.py, Arm64, .NET 10: the read of a
        /// <c>string[]</c> into a held one 25 stack accesses and 14 calls instead of 8 and 9).
        /// </summary>
        public static bool ItemRows
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => typeof(TFormatter) == typeof(StringFormatter) | typeof(TFormatter) == typeof(Utf8StringFormatter) |
                (CursorItem & !Flat);
        }

        /// <summary>
        /// <see cref="INinoFormatter.HasCursorRun"/>: pairs whose runs the item loops move
        /// (<see cref="NinoCursor.Own{T,TFormatter}"/>).
        /// </summary>
        public static readonly bool Cursor = default(TFormatter).HasCursorRun;

        public static readonly bool CursorItem = default(TFormatter).HasCursorItem;

        public static readonly bool SealedRunItem = default(TFormatter).HasSealedRunItem;

        /// <summary>Whether the formatter may write raw memory: where the value's layout allows it, or where the
        /// formatter behind a <c>CachedFormatter</c> does (<see cref="RawFormatter.Is{T,TFormatter}"/> says it), asked
        /// without the value's type, for .NET 8 (<see
        /// cref="NinoItems.TryWriteRun{TA,TB,TFormatterA,TFormatterB,TStorage}"/>).</summary>
        public static readonly bool Raw = Facts != null || typeof(INinoRawFormatter).IsAssignableFrom(typeof(TFormatter));

        /// <summary><see cref="INinoFormatter.HasRunLoop"/>: the values of a run (<see cref="NinoRun"/>) in one
        /// generated loop.</summary>
        public static readonly bool Runs = Facts?.Runs ?? default(TFormatter).HasRunLoop;

        /// <summary><see cref="INinoFormatter.HasKeyedRunLoop"/>: that loop writes a key in front of each
        /// value.</summary>
        public static readonly bool KeyedRuns = Facts?.KeyedRuns ?? default(TFormatter).HasKeyedRunLoop;

        /// <summary><see cref="INinoKeyedRuns"/>, where it has such a loop: a key costs its run one more item, not a
        /// write of its own.</summary>
        public static readonly bool KeyItemRuns = Facts?.KeyItemRuns ??
            (KeyedRuns && typeof(INinoKeyedRuns).IsAssignableFrom(typeof(TFormatter)));

        /// <summary>Whether the loop that writes a key (<see cref="KeyedRuns"/>) is a polymorphic base's, where one of
        /// four or eight bytes costs one more item and any other a call
        /// (<see cref="NinoDispatch.WriteEntries{TCases}"/>). Not every loop of values that dispatch writes one: a flat
        /// class that is not sealed, with no subtype known here, writes its run by its items, which see no key.
        /// </summary>
        public static readonly bool WordKeyRuns = Facts?.WordKeyRuns ??
            (KeyedRuns && (Traits & NinoBodyTraits.Dispatches) != 0);

        public static readonly bool NodeWrite = default(TFormatter).HasNodeWrite;

        /// <summary><see cref="INinoFormatter.HasReadRun"/>: the values of a run in a row read in one generated
        /// loop.</summary>
        public static readonly bool ReadRuns = Facts?.ReadRuns ?? default(TFormatter).HasReadRun;

        /// <summary><see cref="INinoKeyedRuns"/>: that loop takes in front of each value any key its write loop writes
        /// there.</summary>
        public static readonly bool KeyedReadRuns = Facts?.KeyedReadRuns ??
            (ReadRuns && typeof(INinoKeyedRuns).IsAssignableFrom(typeof(TFormatter)));

        /// <summary>Whether that loop is a generated polymorphic formatter's, which takes keys of one <c>int</c>,
        /// decoded together with the type id.</summary>
        public static readonly bool IntKeyedReadRuns = Facts?.IntKeyedReadRuns ??
            (ReadRuns && (Traits & NinoBodyTraits.Dispatches) != 0 &&
             typeof(TFormatter).GetCustomAttribute<GeneratedCodeAttribute>(inherit: false) is
                 { Tool: "Nino.Generator.KeyedReadRun", Version: "1" });

        /// <summary>Whether a loop of the values reads keys of some kind between them: false drops that loop before
        /// it is inlined, where <see cref="NinoItems.ReadLoop{TA,TFormatterA,TFormatterB}"/>, a call, says it too
        /// late for .NET 8, whose budget a dead arm spends as well.</summary>
        public static readonly bool KeyReads = Cursor || KeyedReadRuns || IntKeyedReadRuns;

        /// <summary><see cref="INinoFormatter.HasFlat"/>: a class whose runs the item loops move.</summary>
        public static readonly bool Flat = Facts?.Flat ?? default(TFormatter).HasFlat;

        /// <summary><see cref="INinoFormatter.RecyclesItems"/>: a dropped value's items recycled
        /// (<see cref="NinoRecycler"/>).</summary>
        public static readonly bool RecyclesItems = default(TFormatter).RecyclesItems;

        /// <summary><see cref="INinoFormatter.HasSizedWrite"/>.</summary>
        public static readonly bool SizedWrite = default(TFormatter).HasSizedWrite;

        /// <summary><see cref="INinoFormatter.HasExternalWrite"/>.</summary>
        public static readonly bool ExternalWrite = default(TFormatter).HasExternalWrite;

        private static readonly int PrefetchBytes = default(TFormatter).PrefetchBytes;

        /// <summary><see cref="INinoFormatter.HasMemberPrefetch"/> of a formatter that prefetches: only then does
        /// <see cref="NinoPrefetch.Ahead{TFormatter}"/> call <see cref="INinoFormatter.PrefetchMembers"/>.</summary>
        public static readonly bool PrefetchMembers = PrefetchBytes > 0 && default(TFormatter).HasMemberPrefetch;

        /// <summary><see cref="NinoPrefetch.Threshold"/> of the formatter's
        /// <see cref="INinoFormatter.PrefetchBytes"/>.</summary>
        public static readonly int PrefetchThreshold = NinoPrefetch.Threshold(PrefetchBytes, PrefetchMembers);

        // Both minimum counts in one field: a dispatch entry needs only one comparison.
        public static readonly int DispatchPrefetchThreshold = Math.Max(NinoPrefetch.LongRun - 1, PrefetchThreshold);

        // A nested serializer can call the same loop again. Keep those calls inline.
        public static readonly bool OutlineRow = typeof(INinoCursorBody).IsAssignableFrom(typeof(TFormatter)) ||
            PrefetchThreshold != int.MaxValue &&
            (Traits & (NinoBodyTraits.Nests | NinoBodyTraits.Deferrable)) !=
            (NinoBodyTraits.Nests | NinoBodyTraits.Deferrable) && (Traits & NinoBodyTraits.Dispatches) == 0;

        /// <summary><see cref="NinoPrefetch.ReverseReadIsLocal"/> of the formatter's objects.</summary>
        public static readonly bool ReverseReadIsLocal =
            NinoPrefetch.ReverseReadIsLocal(PrefetchBytes, PrefetchMembers);
    }

    /// <summary>
    /// The kind of <typeparamref name="T"/>'s elements under <typeparamref name="TFormatter"/> and the traits that
    /// follow from it, read once. Generic over the element too, because the element decides them: raw by
    /// <typeparamref name="T"/>'s layout on this runtime (<see cref="RawFormatter{T,TFormatter}"/>), blocks by its
    /// memory (<see cref="NinoBlockPlan{T,TFormatter}"/>), slots and blocks through members of
    /// <see cref="INinoFormatter{T}"/>. Those kinds exist only for values without references, whose code is never
    /// shared, so these fields are constants where they are read: read them behind
    /// <c>IsReferenceOrContainsReferences</c> (<see cref="NinoKind.Of{T,TFormatter}"/>, the <c>NinoElements</c>
    /// accessors) or a size test that excludes references. The allocation gates also use <see cref="HeavyHashed"/>
    /// and <see cref="Heavy"/>.
    /// </summary>
    internal static class NinoKind<T, TFormatter> where TFormatter : struct, INinoFormatter<T>
    {
        /// <summary>The kind, in the order of <see cref="NinoElementKind"/>.</summary>
        public static readonly NinoElementKind Kind = Decide();

        // The direct array entry only accepts strides it can bound and read in one pass.
        internal static readonly int ArrayReadStride = Kind switch
        {
            NinoElementKind.Raw => Unsafe.SizeOf<T>(),
            NinoElementKind.Block => NinoBlockPlan<T, TFormatter>.ReadSize,
            _ => -1
        };

        internal static readonly NinoReadCheck Check = Kind switch
        {
            NinoElementKind.Raw => NinoLayout<T>.Check,
            NinoElementKind.Block => NinoBlockPlan<T, TFormatter>.Check,
            _ => NinoReadCheck.Separate
        };

        /// <summary><see cref="NinoKind.Stride{T,TFormatter}"/>.</summary>
        public static readonly int Stride = Kind switch
        {
            NinoElementKind.Raw => Unsafe.SizeOf<T>(),
            NinoElementKind.Slot => default(TFormatter).SlotStride,
            NinoElementKind.Block => NinoBlockPlan<T, TFormatter>.Size,
            _ => -1,
        };

        /// <summary><see cref="NinoCursor.Item{T,TFormatter}"/>, which reads the fields above: a field, which the JIT
        /// folds while it imports a test of it.</summary>
        public static readonly bool Item = NinoCursor.Item<T, TFormatter>();

        /// <summary><see cref="NinoElements.MinWireSize{T,TFormatter}"/>: the fewest bytes an element takes.</summary>
        public static readonly int MinWire = Math.Max(Stride, 1);

        /// <summary>
        /// <see cref="NinoElements.CopiedWhole{T,TFormatter}"/>. Block reads write every byte of a value, padding as 0
        /// (NinoBlockCollections.ReadEach); values read a field at a time (ReadSize -1, Untrusted mode) leave their
        /// padding as it was, and blocks without a map (DateTimeOffset, a tuple holding one) are read value by value,
        /// which takes a zeroed array (see <see cref="NinoElements.CopiedWhole{T,TFormatter}"/>). Slots that are memory
        /// copy every byte and clear the run when they reject it (NinoNullables.ReadPrechecked); other slots are read
        /// one by one after the presence bytes are checked, so data they reject would leave the new array as it was
        /// allocated.
        /// </summary>
        public static readonly bool CopiedWhole = Kind switch
        {
            NinoElementKind.Raw => NinoLayout<T>.CopiesAsIs,
            NinoElementKind.Slot => default(TFormatter).SlotsAreMemory,
            NinoElementKind.Block => NinoBlockPlan<T, TFormatter>.ReadSize > 0 && NinoBlockPlan<T, TFormatter>.Mapped,
            _ => false,
        };

        /// <summary><see cref="NinoElements.ReadOverwrites{T,TFormatter}"/>: every kind read as one block.</summary>
        public static readonly bool ReadOverwrites = Stride > 0;

        /// <summary>
        /// <see cref="NinoElements.Heavy(int, int)"/> for the elements of an array or a list (<see cref="MinWire"/>):
        /// the formatters test <c>Unsafe.SizeOf&lt;T&gt;() &gt; Amplification &amp;&amp; NinoKind&lt;T,
        /// TFormatter&gt;.Heavy</c>, an intrinsic and a field the JIT folds while it imports the method (no load of the
        /// field in shared code for references, whose slots are 8 bytes), so the branch is not compiled where it is
        /// false. A method returning the same (an inlined call) left it compiled: the array slot it passes by reference
        /// was kept in memory, and what else the read inlines changed.
        /// </summary>
        public static readonly bool Heavy = NinoElements.Heavy(Unsafe.SizeOf<T>(), MinWire);

        /// <summary>
        /// <see cref="NinoElements.Heavy(int, int)"/> for a hash set's entries (<see cref="NinoElements.HashSlot"/>
        /// bytes beyond the element, <see cref="NinoElements.MinHashedSize{T,TFormatter}"/>), as <see cref="Heavy"/>.
        /// </summary>
        public static readonly bool HeavyHashed = NinoElements.Heavy(Unsafe.SizeOf<T>() + NinoElements.HashSlot,
            Kind is NinoElementKind.Raw or NinoElementKind.Slot ? Stride : 1);

        // Each test only where the ones before it failed: a raw type never builds a block plan. The raw test is the
        // layout check RawFormatter holds (the raw marker and NinoLayout.Canonical), read as it is.
        private static NinoElementKind Decide()
        {
            if (RuntimeHelpers.IsReferenceOrContainsReferences<T>())
                return NinoElementKind.PerValue;
            if (RawFormatter.Is<T, TFormatter>())
                return NinoElementKind.Raw;
            if (default(TFormatter).SlotStride > 0)
                return NinoElementKind.Slot;
            return NinoBlockPlan<T, TFormatter>.Size > 0 ? NinoElementKind.Block : NinoElementKind.PerValue;
        }
    }
}
