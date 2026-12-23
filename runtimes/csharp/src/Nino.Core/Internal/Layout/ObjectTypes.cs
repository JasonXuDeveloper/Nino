using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using Nino.Core.CompilerServices;
using System.Runtime.CompilerServices;

namespace Nino.Core.Internal
{
    /// <summary>
    /// Objects of a runtime's own classes made from instances of mirror classes, classes that declare the same fields in
    /// the same order (the nodes of <c>SortedSet&lt;T&gt;</c>, the immutable trees of Nino.Immutable): allocated with
    /// <c>new</c>, then given the real type. Compiled into Nino.Core and Nino.Immutable each, as internal code of
    /// both, so neither depends on the other's internals.
    /// </summary>
    internal static class ObjectTypes
    {
        // Before Usable: static fields are initialized in order. No static constructor, which would add a check before
        // every use.
        private static readonly int Header = FindHeader();

        /// <summary>Whether <see cref="Retype"/> works on this runtime: its object header was found.</summary>
        public static readonly bool Usable = Header != 0;

        // What type an object is: the word before its first field and any other header word, which CoreCLR (the method
        // table, one word) and Mono and IL2CPP (the vtable or class, then the monitor: two words) keep at the address a
        // reference holds. Found from two classes of one byte field: the word that differs between them and not
        // between two instances of one.
        private sealed class Probe
        {
#pragma warning disable CS0649 // read through Unsafe.As
            public byte Data;
#pragma warning restore CS0649
        }

        private sealed class OtherProbe
        {
#pragma warning disable CS0649, CS0169 // laid out only
            public byte Data;
#pragma warning restore CS0649, CS0169
        }

        private static int FindHeader()
        {
            foreach (int header in new[] { IntPtr.Size, 2 * IntPtr.Size })
            {
                IntPtr type = TypeWord(new Probe(), header), other = TypeWord(new OtherProbe(), header);
                if (type == IntPtr.Zero || type != TypeWord(new Probe(), header) || type == other)
                    continue;
                object instance = new OtherProbe();
                TypeWord(instance, header) = type;
                if (TypeOfInstance(instance) == typeof(Probe))
                    return header;
            }

            return 0;
        }

        // Out of line: inlined, the JIT knows the type it allocated and takes that for GetType's (Arm32).
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static Type TypeOfInstance(object instance) => instance.GetType();

        private static ref IntPtr TypeWord(object instance, int header) =>
            ref Unsafe.As<byte, IntPtr>(ref Unsafe.Subtract(ref Unsafe.As<Probe>(instance).Data, header));

        /// <summary>The word that says what type <paramref name="instance"/> is.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static IntPtr TypeOf(object instance) => TypeWord(instance, Header);

        /// <summary>
        /// Makes <paramref name="instance"/>, a new instance of a class laid out as the type <paramref name="type"/>
        /// says (the same fields in the same order: the same size and the same references where the GC looks for
        /// them), an instance of that type: a plain allocation instead of an uninitialized object made by type
        /// (RuntimeHelpers.GetUninitializedObject: 13 ns on .NET 10 but 77 on .NET 8, and FormatterServices on Mono:
        /// 59), and nothing a runtime without them (IL2CPP) could lack.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Retype(object instance, IntPtr type) => TypeWord(instance, Header) = type;

#if NET8_0_OR_GREATER
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool CanProbeCoreClr(int firstVersion) =>
            RuntimeFeature.IsDynamicCodeSupported && Environment.Version.Major >= firstVersion &&
            Type.GetType("Mono.RuntimeStructs") == null;
#endif

        // CoreCLR MethodTable's first two DWORDs are flags and base size. Reject any
        // object whose GC, finalization or variable-size representation could differ
        // from a scalar mirror. Reject collectible types independently before reading it.
#if NET8_0_OR_GREATER && !ENABLE_IL2CPP
        private const uint IncompatibleFlags = 0x81100000; // component size, GC pointers, finalizer
        private static class RetypeLayout
        {
            internal static readonly bool Usable = Passes(CheckRetypeLayout);
        }

#pragma warning disable CS0649 // Scalar storage for exact-size allocations.
        private sealed class Bytes24 { public long A; }
        private sealed class Bytes32 { public long A, B; }
        private sealed class Bytes40 { public long A, B, C; }
        private sealed class Bytes48 { public long A, B, C, D; }
        private sealed class Bytes56 { public long A, B, C, D, E; }
        private sealed class Bytes64 { public long A, B, C, D, E, F; }
        private sealed class WithReference { public object Value; }
#pragma warning restore CS0649
        private sealed class WithFinalizer { ~WithFinalizer() => GC.KeepAlive(this); }

        private static unsafe uint TypeFlags(nint handle) => *(uint*)handle;
        private static unsafe uint TypeSize(nint handle) => ((uint*)handle)[1];

        private static bool CheckRetypeLayout()
        {
            if (!CanProbeCoreClr(8) || !Environment.Is64BitProcess || !BitConverter.IsLittleEndian ||
                Header != IntPtr.Size || TypeOf(new object()) != typeof(object).TypeHandle.Value ||
                (TypeFlags(typeof(WithReference).TypeHandle.Value) & 0x01000000) == 0 ||
                (TypeFlags(typeof(WithFinalizer).TypeHandle.Value) & 0x00100000) == 0 ||
                (TypeFlags(typeof(byte[]).TypeHandle.Value) & 0x80000000) == 0)
                return false;

            return CheckMirror(new Bytes24(), 24) && CheckMirror(new Bytes32(), 32) &&
                   CheckMirror(new Bytes40(), 40) && CheckMirror(new Bytes48(), 48) &&
                   CheckMirror(new Bytes56(), 56) && CheckMirror(new Bytes64(), 64);
        }

        private static bool CheckMirror(object instance, uint size)
        {
            nint handle = TypeOf(instance);
            return handle == instance.GetType().TypeHandle.Value && TypeSize(handle) == size &&
                   (TypeFlags(handle) & IncompatibleFlags) == 0;
        }

        // Independently check emitted constructors, including members another source generator may have added.
        // Only nop, ldarg.0, call the immediate base's parameterless constructor, ret are admitted.
        [UnconditionalSuppressMessage("Trimming", "IL2070", Justification = "Missing constructor metadata declines this optimization.")]
        [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "Missing base metadata declines this optimization.")]
        [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "The optimization requires an exact resolved constructor and verified IL, or falls back to new.")]
        private static bool TrivialConstructors(Type type)
        {
            for (Type current = type; current != typeof(object); current = current.BaseType)
            {
                if (current.TypeInitializer != null)
                    return false;
                var constructor = current.GetConstructor(BindingFlags.Instance | BindingFlags.Public |
                    BindingFlags.NonPublic, null, Type.EmptyTypes, null);
                var parent = current.BaseType?.GetConstructor(BindingFlags.Instance | BindingFlags.Public |
                    BindingFlags.NonPublic, null, Type.EmptyTypes, null);
                byte[] il = constructor?.GetMethodBody()?.GetILAsByteArray();
                if (il == null || parent == null)
                    return false;
                int i = 0;
                while (i < il.Length && il[i] == 0)
                    i++;
                if (i + 7 > il.Length || il[i++] != 0x02 || il[i++] != 0x28)
                    return false;
                int token = BitConverter.ToInt32(il, i);
                i += sizeof(int);
                if (constructor.Module.ResolveMethod(token) != parent)
                    return false;
                while (i < il.Length && il[i] == 0)
                    i++;
                if (i + 1 != il.Length || il[i] != 0x2A)
                    return false;
            }
            return true;
        }
#endif

        internal static int RetypeSize(Type type)
        {
#if NET8_0_OR_GREATER && !ENABLE_IL2CPP
            if (RetypeLayout.Usable && !System.Reflection.Metadata.MetadataUpdater.IsSupported &&
                type.IsSealed && type.IsClass && !type.IsArray && !type.IsGenericType &&
                type != typeof(string) && !type.Assembly.IsCollectible)
            {
                nint handle = type.TypeHandle.Value;
                uint size = TypeSize(handle);
                if ((TypeFlags(handle) & IncompatibleFlags) == 0 && size is >= 24 and <= 64 && (size & 7) == 0 &&
                    Passes(() => TrivialConstructors(type)))
                    return (int)size;
            }
#endif
            return 0;
        }

#if NET8_0_OR_GREATER
        [UnconditionalSuppressMessage("Trimming", "IL2070", Justification = "Missing finalizer metadata declines the probe.")]
#endif
        internal static bool HasFinalizer(Type type)
        {
#if NET8_0_OR_GREATER && !ENABLE_IL2CPP
            if (RetypeLayout.Usable)
                return (TypeFlags(type.TypeHandle.Value) & 0x00100000) != 0;
#endif
            return type.GetMethod("Finalize", BindingFlags.Instance | BindingFlags.NonPublic,
                null, Type.EmptyTypes, null)?.DeclaringType != typeof(object);
        }

        // The caller sees only an object return, never the JIT's exact allocator class.
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static object CreateRetyped(nint handle, int size)
        {
#if NET8_0_OR_GREATER && !ENABLE_IL2CPP
            object instance = size switch
            {
                24 => new Bytes24(),
                32 => new Bytes32(),
                40 => new Bytes40(),
                48 => new Bytes48(),
                56 => new Bytes56(),
                64 => new Bytes64(),
                _ => throw new ArgumentOutOfRangeException(nameof(size))
            };
            Retype(instance, handle);
            return instance;
#else
            throw new PlatformNotSupportedException();
#endif
        }

        public static string[] ProbeNames(string prefix, int first, int count, bool invariant = false)
        {
            var names = new string[count];
            IFormatProvider format = invariant ? CultureInfo.InvariantCulture : null;
            for (int i = 0; i < names.Length; i++)
                names[i] = prefix + (i + first).ToString(format);
            return names;
        }

        public static KeyValuePair<string, int>[] ProbeEntries(string prefix, int first, int count,
            bool invariant = false)
        {
            var entries = new KeyValuePair<string, int>[count];
            IFormatProvider format = invariant ? CultureInfo.InvariantCulture : null;
            for (int i = 0; i < entries.Length; i++)
                entries[i] = new KeyValuePair<string, int>(prefix + (i + first).ToString(format), i);
            return entries;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool MatchesOrder<T>(IEnumerable<T> publicItems, ReadOnlySpan<T> mirrorItems,
            bool byReference = false)
        {
            ref T first = ref MemoryMarshal.GetReference(mirrorItems);
            int i = 0;
            foreach (T item in publicItems)
            {
                if (i == mirrorItems.Length)
                    return false;
                T expected = Unsafe.Add(ref first, i++);
                if (!(byReference ? ReferenceEquals(expected, item) : EqualityComparer<T>.Default.Equals(expected, item)))
                    return false;
            }

            return i == mirrorItems.Length;
        }

        public static bool MatchesWalk<T, TSource>(TSource source, IEnumerable<T> publicItems, int count,
            bool byReference = false) where TSource : struct, INinoGatherSource<T>
        {
            var walked = new T[count + 1];
            int filled = source.Fill(walked);
            source.Finish();
            return filled == count && MatchesOrder(publicItems, walked.AsSpan(0, count), byReference);
        }

        /// <summary>
        /// Whether <paramref name="check"/>, a startup check of a runtime's internals (a mirror class's layout, a
        /// hashing, a builder), passes: one that throws, as one that reads a field this runtime keeps elsewhere may,
        /// fails. Every such check in Nino.Core and Nino.Immutable runs through it, and its path is then not taken.
        /// </summary>
        public static bool Passes(Func<bool> check)
        {
            try
            {
                return check();
            }
            catch
            {
                return false;
            }
        }
    }
}
