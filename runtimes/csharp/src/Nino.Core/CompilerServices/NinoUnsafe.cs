using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core.Internal;
#if NET8_0_OR_GREATER
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
#endif

namespace Nino.Core.CompilerServices
{
    /// <summary>
    /// Low-level unaligned memory access used by <see cref="Writer"/>, <see cref="Reader"/> and generated code.
    /// All values are stored little-endian, exactly as laid out in memory.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static partial class NinoUnsafe
    {
        /// <summary>The most elements an array (of bytes, or a dimension of any array) can have.</summary>
        internal const int MaxArrayLength = 0x7FFFFFC7;

        /// <summary>
        /// Smallest array (in bytes) allocated uninitialized, on .NET 8 and later. GC.AllocateUninitializedArray zeroes
        /// below 2 KB anyway, and from there takes a slower allocation path than new T[], which only zeroing a larger
        /// array pays for. Measured on GitHub's runners (.NET 10, quick BenchmarkDotNet runs), a new int[] filled by one
        /// copy, against new int[]: 1.42x (x64) and 2.18x (Arm64) the time at 2 KB, 1.09x and 1.11x at 4 KB, 0.66x and
        /// 0.73x at 64 KB, the same at 256 KB (the large object heap). At 8,000 bytes uninitialized already wins:
        /// zeroed, arrays of 1,000 KeyValuePair&lt;int, int&gt; and of 1,000 8-byte structs deserialized 14 to 28% more
        /// slowly. Between that and 4 KB, 6 KB.
        /// </summary>
        internal const int MinUninitializedArrayBytes = 6 * 1024;

        /// <summary>
        /// Whether the process is 64-bit. Constant-folded by the JIT.
        /// </summary>
        // Unsafe.SizeOf, an intrinsic the JIT replaces while it imports the getter, not IntPtr.Size, a property: one
        // inlining level fewer for every Read, with the same IL size. Deep in a top-level write the JIT gave up
        // IntPtr.get_Size ("too deep") and left a call before each 4-byte store (FullOpts interceptors
        // Serialize1/Serialize2, Tier1 NinoSerializeUnionArray; #434); Write has the test in place (see there).
        public static bool Is64Bit
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => Unsafe.SizeOf<IntPtr>() == 8;
        }

        /// <summary>
        /// In a 32-bit process, whether a value of 8 bytes or more is loaded and stored at any address in one access
        /// (<c>Unsafe.ReadUnaligned</c> / <c>WriteUnaligned</c>), as every 64-bit process does in
        /// <see cref="Read{T}(ref byte)"/>, <see cref="Write{T}(ref byte, T)"/> and the sizes up to 64 of
        /// <see cref="Copy"/>: x86 (<see cref="IsX86"/>, a constant) and the processes <see cref="WideAccess"/> names.
        /// Elsewhere such values are copied byte by byte, and <see cref="Copy"/> calls Memmove. Each test is written
        /// <c>Is64Bit || IsX86 || ... || UnalignedWide32</c> (in Write with <see cref="Is64Bit"/>'s expression): a
        /// 64-bit process folds the first and an x86 one the second before the rest runs, so their code stays as it was
        /// (a property holding the whole test, with a branch, was inlined through a temporary and changed how x64
        /// copied structs); the probe folds once its class is initialized (Tier1).
        /// </summary>
        private static bool UnalignedWide32
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => WideAccess.Unaligned;
        }

        /// <summary>
        /// Tested after <see cref="Is64Bit"/>: whether a 32-bit process runs on x86 (the .NET 8 and later builds; a
        /// constant to the JIT, without a branch, so that it folds where it is inlined).
        /// </summary>
        private static bool IsX86
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
#if NET8_0_OR_GREATER
            get => X86Base.IsSupported;
#else
            get => false;
#endif
        }

        /// <summary>
        /// The 32-bit processes where an unaligned access of 8 bytes or more cannot fault: .NET Framework and .NET on
        /// x86 and .NET on WebAssembly, which never fault on alignment, and .NET (CoreCLR) on 32-bit Arm, whose JIT
        /// compiles an unaligned load or store of 8 bytes or more to ldr/str of 4 bytes each (and vmov for a double),
        /// which take any address. Mono (Unity's, and .NET's on Android) and IL2CPP on 32-bit Arm may emit
        /// ldrd/strd/vldr/vstr, which fault on an address that is not a multiple of 4: they keep the byte-wise copies,
        /// as does every runtime not named here (Unity, Mono and IL2CPP on any 32-bit CPU included). Its own class, so
        /// that NinoUnsafe gets no static constructor.
        /// </summary>
        private static class WideAccess
        {
            internal static readonly bool Unaligned = !Is64Bit && Probe();

            private static bool Probe()
            {
                var architecture = RuntimeInformation.ProcessArchitecture;
#if NET8_0_OR_GREATER
                if (architecture == Architecture.Wasm)
                    return true;
#endif
                if (architecture != Architecture.X86 && architecture != Architecture.Arm)
                    return false;
                // .NET Framework, .NET Core and .NET 5+ start with ".NET"; Mono's and IL2CPP's class libraries say
                // "Mono ...". .NET's Mono (Android, .NET 6 and later) says ".NET" too, and is told by its types.
                string framework = RuntimeInformation.FrameworkDescription;
                if (!framework.StartsWith(".NET", StringComparison.Ordinal) ||
                    Type.GetType("Mono.RuntimeStructs") != null || Type.GetType("Mono.Runtime") != null)
                    return false;
                return architecture == Architecture.X86 ||
                       !framework.StartsWith(".NET Framework", StringComparison.Ordinal);
            }
        }

        /// <summary>
        /// Whether <c>Vector.Narrow</c> and <c>Vector.Widen</c> (with <c>Vector.EqualsAll</c>, the text kernels) are
        /// worth using: the JIT accelerates <c>Vector&lt;T&gt;</c> and, in the netstandard2.1 build, the runtime is .NET
        /// (Core), whose description start with ".NET". Never on Mono or Unity: classic Mono's JIT
        /// (mono/mono 6.x, and Unity's fork) accelerates only <c>Vector&lt;T&gt;</c>'s own operators, constructors,
        /// <c>Equals</c> and <c>CopyTo</c> (<c>vector_t_intrinsics</c> in mono/mini/simd-intrinsics.c), and runs
        /// <c>Vector.Narrow</c> and <c>Widen</c> in the package's software form (element by element through a stack
        /// buffer): with plain loads (see <see cref="VectorMasks"/>), Mono 6.8 on x64 narrowed 1,024 chars in 5,400
        /// ns against 550 for the 8-byte loop and widened them in 6,700 against 400 (local), while the check before
        /// Narrow (<c>|</c>, <c>&amp;</c>, <c>EqualsAll</c>) took 120. Unity's runtimes say "Mono ..." too and take
        /// their Burst kernels (<see cref="NinoKernels"/>). Constant-folded by the JIT (the probe once its class is
        /// initialized).
        /// </summary>
        internal static bool NumericVectors
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
#if NET8_0_OR_GREATER
            get => System.Numerics.Vector.IsHardwareAccelerated;
#else
            get => NumericVectorProbe.Fast;
#endif
        }

        /// <summary>
        /// Whether loads, stores and <c>&amp;</c> of <c>Vector&lt;byte&gt;</c> (<see cref="NinoMask"/>) are worth
        /// using: where <see cref="NumericVectors"/> is, and on classic Mono with the System.Numerics.Vectors package
        /// Nino.Core brings, the one <c>Vector&lt;T&gt;</c> its JIT compiles to SSE registers (class-init.c marks
        /// <c>Vector`1</c> a SIMD type only in an assembly of that name) as <c>movups</c> and <c>pand</c>. Mono 6.8 on
        /// x64 serialized an array of 1,000 padded structs of 16 bytes in 8.4 to 9.2 µs against 11.8 to 13.4 with
        /// ulongs, of 12 bytes in 6.6 to 7.7 against 8.2 to 8.7, 16 of them in 90 to 110 ns against 140 (local); with
        /// <c>Unsafe.ReadUnaligned</c> loads, which Mono compiles to calls to memcpy, 36 to 40 µs (see
        /// <see cref="NinoMask"/>). Not where <c>Vector&lt;T&gt;</c> is Mono's own (in mscorlib): no Mono JIT
        /// accelerates it, and Unity 2022.3.47f1 and 6000.0.20f1 reported it accelerated all the same (UUM-77339;
        /// Unity-Technologies/mono made <c>IsHardwareAccelerated</c> true for mscorlib's type in July 2024 and reverted
        /// it in February 2025).
        /// </summary>
        internal static bool VectorMasks
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
#if NET8_0_OR_GREATER
            get => System.Numerics.Vector.IsHardwareAccelerated;
#else
            get => NumericVectorProbe.Masks;
#endif
        }

#if !NET8_0_OR_GREATER
        /// <summary>
        /// <see cref="NumericVectors"/> and <see cref="VectorMasks"/> in the netstandard2.1 build (a class of its own,
        /// see <see cref="WideAccess"/>).
        /// </summary>
        private static class NumericVectorProbe
        {
            internal static readonly bool Fast = System.Numerics.Vector.IsHardwareAccelerated &&
                                                 RuntimeInformation.FrameworkDescription.StartsWith(".NET",
                                                     StringComparison.Ordinal);

            internal static readonly bool Masks = Fast || System.Numerics.Vector.IsHardwareAccelerated &&
                typeof(System.Numerics.Vector<byte>).Assembly.GetName().Name == "System.Numerics.Vectors";
        }
#endif

        /// <summary>Size of <typeparamref name="T"/> in bytes. Constant-folded by the JIT.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int SizeOf<T>() => Unsafe.SizeOf<T>();

        /// <summary>
        /// Stores <paramref name="value"/> at <paramref name="destination"/> without alignment requirements.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write<T>(ref byte destination, T value)
        {
            // 32-bit ARM faults on unaligned 8-byte (LDRD/STRD/VSTR) accesses, which some runtimes emit for
            // unaligned stores of 8+ byte values (UnalignedWide32). A byte-wise block copy is always safe there. It
            // takes the value's address, so it is in another method: an address taken here, even on a branch the JIT
            // folds away, would make every inlined caller pass the value through a stack temporary.
            // Is64Bit is written out: the JIT folds this test while it imports the method, so that a 64-bit process
            // never considers the other branch. Behind the property it inlined WriteBytes and WriteIn at every write of
            // 8 bytes or more, and dropped them afterwards: 74 bytes of IL off the caller's inlining budget each time.
            if (Unsafe.SizeOf<IntPtr>() == 8 || IsX86 || Unsafe.SizeOf<T>() <= 4 || UnalignedWide32)
                Unsafe.WriteUnaligned(ref destination, value);
            else
                WriteBytes(ref destination, value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WriteBytes<T>(ref byte destination, T value) => WriteBytesIn(ref destination, in value);

        /// <summary>
        /// Stores <paramref name="value"/> at <paramref name="destination"/> + <paramref name="offset"/>.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write<T>(ref byte destination, int offset, T value)
        {
            // The offset is added here, in each access, rather than by passing Unsafe.Add(...) on to Write(ref, T):
            // a computed reference handed to another inlined method becomes a temporary when the offset is not an
            // IL constant (offset + NinoUnsafe.SizeOf<S>()), and the store then no longer folds the offset into its
            // address (an extra lea/add per member). Same in WriteIn, WriteValue(In) and Read below.
            if (Unsafe.SizeOf<IntPtr>() == 8 || IsX86 || Unsafe.SizeOf<T>() <= 4 || UnalignedWide32)
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref destination, offset), value);
            else
                WriteBytes(ref Unsafe.Add(ref destination, offset), value);
        }

        /// <summary>
        /// Stores <paramref name="value"/> at <paramref name="destination"/> + <paramref name="offset"/> with its
        /// padding bytes cleared (see <see cref="NinoLayout{T}"/>).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteValue<T>(ref byte destination, int offset, T value)
        {
            Write(ref destination, offset, value);
            NinoLayout<T>.ClearPadding(ref Unsafe.Add(ref destination, offset));
        }

        /// <summary>
        /// <see cref="Write{T}(ref byte, T)"/> from a reference: for values wider than a register that live in the
        /// heap (fields of the object being written), which by value would be copied to the stack and loaded
        /// again (a Guid: a 16-byte store and reload). Values of at most 8 bytes are better passed by value, where
        /// the load folds the field offset.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteIn<T>(ref byte destination, in T value)
        {
            if (Unsafe.SizeOf<IntPtr>() == 8 || IsX86 || Unsafe.SizeOf<T>() <= 4 || UnalignedWide32)
                Unsafe.WriteUnaligned(ref destination, value);
            else
                WriteBytesIn(ref destination, in value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WriteBytesIn<T>(ref byte destination, in T value) =>
            Unsafe.CopyBlockUnaligned(ref destination, ref Unsafe.As<T, byte>(ref Unsafe.AsRef(in value)),
                (uint)Unsafe.SizeOf<T>());

        /// <summary><see cref="WriteIn{T}(ref byte, in T)"/> at <paramref name="destination"/> +
        /// <paramref name="offset"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteIn<T>(ref byte destination, int offset, in T value)
        {
#if NET8_0_OR_GREATER
            // The Arm64 JIT splits a struct's copy where the offset, not the address, is a multiple of 16: 32 bytes at an
            // offset of 59 became stores of 8, 16 and 16 bytes, 27 cycles for an object with two such members instead of 19.
            if (AdvSimd.IsSupported && Unsafe.SizeOf<T>() is > 16 and <= 32)
            {
                CopyTwo<Vector128<byte>>(ref Unsafe.Add(ref destination, offset),
                    ref Unsafe.As<T, byte>(ref Unsafe.AsRef(in value)), (uint)Unsafe.SizeOf<T>());
                return;
            }
#endif
            if (Unsafe.SizeOf<IntPtr>() == 8 || IsX86 || Unsafe.SizeOf<T>() <= 4 || UnalignedWide32)
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref destination, offset), value);
            else
                WriteBytesIn(ref Unsafe.Add(ref destination, offset), in value);
        }

        /// <summary><see cref="WriteValue{T}"/> from a reference (see
        /// <see cref="WriteIn{T}(ref byte, in T)"/>).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteValueIn<T>(ref byte destination, int offset, in T value)
        {
            WriteIn(ref destination, offset, in value);
            NinoLayout<T>.ClearPadding(ref Unsafe.Add(ref destination, offset));
        }

        /// <summary>
        /// Loads a <typeparamref name="T"/> from <paramref name="source"/> without alignment requirements. Unchecked:
        /// a <c>bool</c> of the data is read with <see cref="ReadBool"/> or checked by its caller (see
        /// <see cref="NinoChecks"/>).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static T Read<T>(ref byte source) =>
            Is64Bit || IsX86 || Unsafe.SizeOf<T>() <= 4 || UnalignedWide32
                ? Unsafe.ReadUnaligned<T>(ref source)
                : ReadBytes<T>(ref source);

        // Not AggressiveInlining, unlike WriteBytes: the 32-bit branch of Read is imported before it folds away, and
        // this body inlined there takes inlining budget from large methods (with it, on x64, a generated __WriteBody
        // made 9 stack accesses instead of 3, and a generated __ReadTop 83 instead of 69). Only the 32-bit runtimes
        // UnalignedWide32 leaves out call it. The JIT still weighs this call as a candidate at every Read it inlines on
        // x64 ("unprofitable inline", about 4,000 times over the benchmark suite at Tier1), but charges nothing for it.
        // Writing Is64Bit's test out in Read (Unsafe.SizeOf<IntPtr>() == 8), which the JIT folds while it imports
        // Read, removed the candidates and cost a byte of IL per Read, which the budget counts: five collection reads
        // at Tier1 ran out of budget (NinoDeserializeNullableMemoryInts 11 to 29 stack accesses; #434).
        private static T ReadBytes<T>(ref byte source)
        {
            T value = default;
            Unsafe.CopyBlockUnaligned(ref Unsafe.As<T, byte>(ref value), ref source, (uint)Unsafe.SizeOf<T>());
            return value;
        }

        /// <summary>
        /// Loads a <typeparamref name="T"/> from <paramref name="source"/> + <paramref name="offset"/>.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static T Read<T>(ref byte source, int offset) =>
            Is64Bit || IsX86 || Unsafe.SizeOf<T>() <= 4 || UnalignedWide32
                ? Unsafe.ReadUnaligned<T>(ref Unsafe.Add(ref source, offset))
                : ReadBytes<T>(ref Unsafe.Add(ref source, offset));

        /// <summary>
        /// Generated code: loads a bool member from <paramref name="source"/> + <paramref name="offset"/> (a block of
        /// raw members), a byte of 0 or 1; any other is invalid data (<see cref="NinoDataException"/>).
        /// </summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool ReadBool(ref byte source, int offset) => CheckedBool(Unsafe.Add(ref source, offset));

        /// <summary>
        /// Generated code: <see cref="ReadBool"/> of every bool of a <c>fixed</c> buffer, a member of type
        /// <typeparamref name="TBuffer"/> (<see cref="AsBuffer"/>).
        /// </summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static TBuffer ReadBools<TBuffer>(ref byte source, int offset) where TBuffer : unmanaged
        {
            NinoChecks.Bools(ref Unsafe.Add(ref source, offset), Unsafe.SizeOf<TBuffer>());
            return Read<TBuffer>(ref source, offset);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool CheckedBool(byte value)
        {
            if (value > 1)
                NinoThrow.InvalidBool(value);
            return Unsafe.As<byte, bool>(ref value);
        }

        /// <summary>
        /// Generated code: <see cref="Read{T}(ref byte, int)"/> of a raw member whose type may hold values no
        /// constructor makes (a struct, <see cref="DateTime"/>, <c>decimal</c>...): checked in
        /// <see cref="NinoSettings.Untrusted"/> mode (<see cref="NinoLayout{T}.Checks"/>), out of line; otherwise the
        /// same load.
        /// </summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static T ReadChecked<T>(ref byte source, int offset)
        {
            T value = Read<T>(ref source, offset);
            return NinoLayout<T>.Checks == null ? value : NinoChecks.Checked(value);
        }

        /// <summary><paramref name="source"/> + <paramref name="offset"/> bytes.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ref byte Add(ref byte source, int offset) => ref Unsafe.Add(ref source, offset);

        /// <summary>
        /// Generated code: the whole <c>fixed</c> buffer whose first element is <paramref name="first"/>, as
        /// <typeparamref name="TBuffer"/>, a struct holding a buffer of the same type and length: the buffer's own type has no
        /// name in C#.
        /// </summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ref TBuffer AsBuffer<TElement, TBuffer>(in TElement first)
            where TElement : unmanaged where TBuffer : unmanaged =>
            ref Unsafe.As<TElement, TBuffer>(ref Unsafe.AsRef(in first));

        /// <summary>
        /// Returns a reference to the first element of <paramref name="array"/> without a bounds check.
        /// The array must not be null.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ref T GetArrayDataReference<T>(T[] array)
        {
#if NET8_0_OR_GREATER
            return ref MemoryMarshal.GetArrayDataReference(array);
#else
            return ref MemoryMarshal.GetReference(array.AsSpan());
#endif
        }

        /// <summary>
        /// Allocates an array whose contents are not zeroed when the runtime supports it and it is large enough for
        /// that to be cheaper (<see cref="NewArray{T}"/>). Only use when every element is overwritten before being
        /// read.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static T[] AllocateUninitializedArray<T>(int length) => NewArray<T>(length, uninitialized: true);

        /// <summary>
        /// A new array of <paramref name="length"/> (not negative) elements, the shared empty array for 0, and
        /// allocated uninitialized from 6 KB (MinUninitializedArrayBytes) on .NET 5 and later when
        /// <paramref name="uninitialized"/> (the caller overwrites every element). One unsigned compare picks the
        /// common case, a zeroed array of 1 element or more. The others are inline too: a call in between would cost
        /// a frame on the large arrays (where an uninitialized one is called for).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static T[] NewArray<T>(int length, bool uninitialized)
        {
#if !NET8_0_OR_GREATER
            // IL2CPP (which runs this build only) lays some packed structs out apart from their compiled code: their
            // arrays get spare elements (NinoElementLayouts). The reference test and IsDynamicCodeSupported first.
            if (!RuntimeHelpers.IsReferenceOrContainsReferences<T>() && !RuntimeFeature.IsDynamicCodeSupported &&
                NinoReflection.IsIl2Cpp && NinoElementLayouts<T>.Oversized && length > 0)
                return NinoElementLayouts<T>.New(length);
#endif
            if ((uint)(length - 1) < (uint)MaxZeroedLength<T>(uninitialized))
                return new T[length];
            if (length == 0)
                return Array.Empty<T>();
#if NET8_0_OR_GREATER
            // At least MinUninitializedArrayBytes (MaxZeroedLength): no size test of its own.
            if (uninitialized)
                return GC.AllocateUninitializedArray<T>(length);
#endif
            return new T[length];
        }

        /// <summary>
        /// The longest array of <typeparamref name="T"/> that <see cref="NewArray{T}"/> allocates zeroed (when
        /// <paramref name="uninitialized"/>; otherwise any length), as <c>new T[length]</c> does. A JIT-time constant.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int MaxZeroedLength<T>(bool uninitialized)
        {
#if NET8_0_OR_GREATER
            // length * size < MinUninitializedArrayBytes.
            if (uninitialized)
                return (MinUninitializedArrayBytes - 1) / Unsafe.SizeOf<T>();
#endif
            return int.MaxValue;
        }

        /// <summary>
        /// Whether <typeparamref name="T"/> is a reference type or contains references (i.e. is not unmanaged).
        /// Constant-folded by the JIT.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool IsReferenceOrContainsReferences<T>()
        {
            return RuntimeHelpers.IsReferenceOrContainsReferences<T>();
        }

        /// <summary>
        /// Whether <paramref name="value"/> is null (a null reference, or a <c>T?</c> without a value), without boxing
        /// it. <c>value == null</c> on a type parameter is a box the JIT removes only where it can tell the boxed
        /// value has no side effects: on a <c>T?</c> read through a reference in an inlined call .NET 11 allocated the
        /// box whenever the value was present (#449: a <c>HashSet&lt;int?&gt;</c> read, one per element; the reuse read
        /// of a <c>T?</c> of a struct with a reference). A value type is null only as a <c>T?</c> (<c>default(T) ==
        /// null</c>, which optimized code folds for every value type) whose presence byte is 0, at the offset
        /// <see cref="NinoPresence{T}"/> found: a <c>static readonly</c> the JIT reads as a constant once the class is
        /// initialized, so a fresh read of a <c>T?</c> folds the test away; a static found on first use instead kept
        /// the load, a call and the recycling of a value known to be default in every top-level read of a
        /// <c>ManagedStruct?</c> (657 -> 932 bytes). <c>Nullable&lt;T&gt;.Equals(object)</c> boxed nothing either but
        /// stayed a call. A class is compared as a reference. A Debug build of Nino runs without JIT optimization,
        /// where <c>default(T) != null</c> allocates the box for every other value type (24 bytes per key of a
        /// <c>Dictionary&lt;int, int?&gt;</c> read, which CI's Debug tests caught), so there the offset (-1) says
        /// whether <typeparamref name="T"/> is a <c>T?</c> too.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool IsNull<T>(scoped in T value)
        {
            if (!typeof(T).IsValueType)
                return value == null;
#if !DEBUG
            if (default(T) != null)
                return false;
#endif
            return NinoPresence<T>.Offset >= 0 && Unsafe.AddByteOffset(
                ref Unsafe.As<T, byte>(ref Unsafe.AsRef(in value)), (nint)NinoPresence<T>.Offset) == 0;
        }

        /// <summary>Whether <paramref name="type"/> is an unmanaged type (no references anywhere in its
        /// layout).</summary>
        // Reached from the runtime resolver (dynamic code only) and reflection over layouts.
        [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2070",
            Justification = NinoLayout.FieldsJustification)]
        public static bool IsUnmanaged(Type type)
        {
            if (type.IsPrimitive || type.IsEnum || type.IsPointer)
                return true;
            if (!type.IsValueType || type.IsGenericTypeDefinition)
                return false;

            foreach (var field in type.GetFields(System.Reflection.BindingFlags.Instance |
                                                 System.Reflection.BindingFlags.Public |
                                                 System.Reflection.BindingFlags.NonPublic))
            {
                // A function pointer (delegate*) as the UIntPtr it is laid out as.
                if (!IsUnmanaged(NinoReflection.LayoutFieldType(field)))
                    return false;
            }

            return true;
        }
    }

    /// <summary>
    /// Where a <typeparamref name="T"/> that is a <c>T?</c> keeps its presence (HasValue), or -1 for any other type:
    /// found once by comparing a present value (an unboxed zeroed value of the underlying type) with
    /// <c>default</c>, so <see cref="NinoUnsafe.IsNull{T}"/> reads one byte on every runtime, whatever its layout of
    /// <c>Nullable&lt;T&gt;</c> (CoreCLR's presence first unless the value holds references, Mono's after the value).
    /// </summary>
    internal static class NinoPresence<T>
    {
        public static readonly int Offset = Find();

        [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2087",
            Justification = "A value type: its zeroed instance runs no constructor, and the type is kept as T's argument.")]
        private static int Find()
        {
            if (!typeof(T).IsValueType || Nullable.GetUnderlyingType(typeof(T)) is not { } underlying)
                return -1;
            T present = (T)RuntimeHelpers.GetUninitializedObject(underlying);
            T absent = default;
            ref byte a = ref Unsafe.As<T, byte>(ref absent);
            ref byte p = ref Unsafe.As<T, byte>(ref present);
            int i = 0;
            while (Unsafe.Add(ref a, i) == Unsafe.Add(ref p, i))
                i++;
            return i;
        }
    }
}
