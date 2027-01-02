using System;
using System.Runtime.CompilerServices;
using Nino.Core.CompilerServices;

namespace Nino.Core.Internal
{
    /// <summary>
    /// Throw helpers. Kept out of line so callers stay small enough to inline.
    /// </summary>
    internal static class NinoThrow
    {
#if NET8_0_OR_GREATER
        // Not NoInlining on CoreCLR: the JIT then looks at the body, sees that it only throws, does not inline it
        // and knows the call does not return. A NoInlining call is assumed to return: its caller keeps every live
        // value across it (spilling some on the hot path) and jumps back after it.
        private const MethodImplOptions Cold = 0;
#else
        private const MethodImplOptions Cold = MethodImplOptions.NoInlining;
#endif

        [MethodImpl(Cold)]
        public static void BigEndianHost() =>
            throw new PlatformNotSupportedException(
                "Nino: big-endian hosts are not supported. Nino writes little-endian data, and every platform .NET and Unity run on today (x86, x64, ARM, WebAssembly) is little-endian.");

        [MethodImpl(Cold)]
        public static void NullBoxedValue(Type type, string paramName) =>
            throw new ArgumentNullException(paramName, $"Nino: {type.FullName} is a value type and cannot be null.");

        [MethodImpl(Cold)]
        public static void EndOfData() =>
            throw new NinoDataException(EndOfDataMessage);

        private const string EndOfDataMessage = "Nino: unexpected end of data.";

        /// <summary>A payload larger than an array can hold (what a checked size computation throws).</summary>
        [MethodImpl(Cold)]
        internal static void TooLarge() => throw new OverflowException();

        [MethodImpl(Cold)]
        public static void InvalidLength(int length) =>
            throw new NinoDataException($"Nino: invalid length {length}.");

        [MethodImpl(Cold)]
        public static void InvalidData(string message) =>
            throw new NinoDataException("Nino: " + message);

        /// <summary><paramref name="type"/> is or holds <c>Vector&lt;T&gt;</c> (<see cref="NinoReflection.HostSizedVectorIn"/>).</summary>
        [MethodImpl(Cold)]
        public static void HostSizedVector(Type type, Type vector) =>
            throw new NotSupportedException(
                $"Nino: {type} cannot be serialized: it is or holds {vector}, which is 16, 32 or 64 bytes by the CPU, " +
                "so no host could read every other host's bytes (docs/spec/wire-format.md §3). Store a fixed number of lanes (an array or fixed buffer, Vector128<T> or " +
                "Vector256<T>) and expose the Vector<T> through a [NinoIgnore] property over them (diagnostic NINO029).");

        /// <summary>
        /// <paramref name="type"/> is or holds <paramref name="unknown"/>, whose layout is not known
        /// (<see cref="NinoLayout.Info.Unknown"/>).
        /// </summary>
        [MethodImpl(Cold)]
        public static void UnknownLayout(Type type, Type unknown) =>
            throw new NotSupportedException(NinoReflection.IsIl2Cpp && NinoReflection.IsSplitGeneric(unknown)
                ? Il2CppSplitMessage(type, unknown)
                : $"Nino: {type} cannot be serialized: it is or holds {unknown}, which takes more memory on this runtime " +
                  "than the fields Nino finds in it (or is a fixed-size buffer over 1 MiB), so part of its value would be " +
                  "lost. Store the values in an array, or declare a formatter for the type ([assembly: NinoFormatter], " +
                  "[NinoMemberFormatter]).");

        [MethodImpl(Cold)]
        public static void Il2CppSplitLayout(Type type, Type generic) =>
            throw new NotSupportedException(Il2CppSplitMessage(type, generic));

        private static string Il2CppSplitMessage(Type type, Type generic) =>
            $"Nino: {type} cannot be serialized on IL2CPP without a formatter generated for it: it is or holds " +
            $"{generic}, a generic struct whose fields IL2CPP places in one way for reflection and shared " +
            "generic code and in another for the code compiled for the type, because of a [StructLayout(Pack)] " +
            "in it. The generator registers such a type where code names it (a member of a [NinoType], a " +
            "NinoSerializer or NinoDeserializer call with the type written out) and its fields are public or " +
            "internal; this one was reached only through generic code or has fields it cannot name. Name it so, " +
            "remove that Pack, or use NinoNullable<T> instead of T? (docs/pitfalls.md).";

        [MethodImpl(Cold)]
        public static void NullElements(Type type) =>
            throw new NinoDataException($"Nino: the elements of {type.FullName} are null (it is a collection itself).");

        [MethodImpl(Cold)]
        public static void InvalidBool(int value) =>
            throw new NinoDataException($"Nino: invalid bool byte {value} (only 0 and 1 are bools).");

        [MethodImpl(Cold)]
        public static void TrailingBytes(int count) =>
            throw new NinoDataException(
                $"Nino: {count} bytes after the value (NinoSettings.Untrusted rejects bytes the value does not take).");

        [MethodImpl(Cold)]
        public static void InvalidValue(Type type, int offset) =>
            throw new NinoDataException(
                $"Nino: invalid value of {type} (the field at byte {offset} holds bytes no constructor makes).");

        [MethodImpl(Cold)]
        public static void InvalidPresence(int value) =>
            throw new NinoDataException(PresenceMessage(value));

        private static string PresenceMessage(int value) =>
            $"Nino: invalid presence byte {value} (only 0, null, and 1, a value).";

        [MethodImpl(Cold)]
        public static void InvalidSlot() =>
            throw new NinoDataException("Nino: invalid nullable slot padding or absent value.");

        /// <summary>
        /// A presence byte that is not null where only null fits: the end of the data (no byte, or a value's flag
        /// with fewer bytes after it than the value takes, <paramref name="presence"/> -1 or 1), else an invalid byte.
        /// It throws by itself: calling the two helpers would make it a method that returns to the JIT (see
        /// <see cref="Cold"/>).
        /// </summary>
        [MethodImpl(Cold)]
        public static void NotNull(int presence) =>
            throw new NinoDataException(presence is -1 or 1 ? EndOfDataMessage : PresenceMessage(presence));

        /// <summary>A table that copies more bytes than the cases it is used for ask room for.</summary>
        [MethodImpl(Cold)]
        public static void CopyBeyondRoom() =>
            throw new InvalidOperationException(
                "Nino: a generated base copies more bytes of a subtype than it asks room for (WriteSpace). Build the " +
                "assembly that declares the base again, with this version of Nino.");

        /// <summary>A collection or member changed while it was being written.</summary>
        [MethodImpl(Cold)]
        public static void ModifiedDuringWrite() =>
            throw new InvalidOperationException("Nino: a collection or member changed during serialization");

        /// <summary>A value the data holds that its type's own constructor or parser rejected (<paramref name="inner"/>).</summary>
        [MethodImpl(Cold)]
        public static void InvalidValue(Type type, Exception inner) =>
            throw new NinoDataException($"Nino: the data holds an invalid {type.FullName}: {inner.Message}", inner);

        [MethodImpl(Cold)]
        public static void NullKey(object collection) =>
            throw new NinoDataException(
                $"Nino: the data holds a null key for {collection.GetType().FullName}, which takes none.");

        [MethodImpl(Cold)]
        public static void NullKey(Type type) =>
            throw new NinoDataException($"Nino: the data holds a null key for {type.FullName}, which takes none.");

        /// <summary>
        /// A type id that names no subtype of <paramref name="declaredType"/>: the message names the type where the
        /// program knows it (a subtype of a base of the declared type, say), which an id alone does not tell.
        /// </summary>
        [MethodImpl(Cold)]
        public static void UnknownTypeId(Type declaredType, int id)
        {
            var named = NinoSubtypes<object>.FindRegistered(id);
            if (named != null)
                NotASubtype(declaredType, named.Type);
            throw new NinoDataException(
                $"Nino: type id {id} is not a registered subtype of {declaredType.FullName}.");
        }

        [MethodImpl(Cold)]
        public static void UnregisteredType(Type declaredType, Type runtimeType) =>
            throw new InvalidOperationException(
                $"Nino: {runtimeType?.FullName} is not a registered subtype of {declaredType.FullName}. " +
                "Mark it with [NinoType].");

        [MethodImpl(Cold)]
        public static void NoFormatter(Type type)
        {
            // A rank-one array with explicit bounds is a different CLR type from the supported vector.
            if (type.IsArray && type.GetArrayRank() == 1 &&
#if NET8_0_OR_GREATER
                !type.IsSZArray)
#else
                type != type.GetElementType().MakeArrayType())
#endif
                throw new NotSupportedException("Nino: rank-one arrays with explicit bounds are not supported.");
            RefuseManagedInlineArray(type);

            throw new InvalidOperationException(
                $"Nino: no formatter for {type.FullName}. Mark it with [NinoType], or declare a struct formatter with " +
                "[assembly: NinoFormatter] (or [NinoMemberFormatter] on the member).");
        }

        [MethodImpl(Cold)]
        public static void MissingCapability(Type valueType, string member) =>
            throw new InvalidOperationException(
                $"Nino: a formatter{(valueType == null ? "" : " of " + valueType.FullName)} does not implement " +
                $"{member}, which its other members said it has (FixedSize, BlockMap, HasRunLoop, HasMemberPrefetch): " +
                "implement it, or report none.");

        /// <summary>
        /// Elements are written as the memory they are, and a managed one is not: marking the type, as the messages of a
        /// type without a formatter advise, would write the first element alone.
        /// </summary>
        private static void RefuseManagedInlineArray(Type type)
        {
            if (type.IsValueType && !NinoUnsafe.IsUnmanaged(type) && NinoLayoutCore.InlineArrayLength(type) != 0)
                throw new NotSupportedException(
                    $"Nino: {type.FullName} is an inline array, and Nino writes only those of unmanaged values. Use an " +
                    "array, or declare a formatter for it ([assembly: NinoFormatter], or [NinoMemberFormatter] on the " +
                    "member).");
        }

        [MethodImpl(Cold)]
        public static void NoGeneratedFormatter(Type type)
        {
            RefuseManagedInlineArray(type);
            throw new InvalidOperationException(
                $"Nino: no formatter for {type.FullName}. This runtime cannot build formatters at run time (no " +
                "dynamic code, as under NativeAOT), so only the formatters the generator registered exist: it " +
                "registers every closed type it sees used (a [NinoType] member, a NinoSerializer/NinoDeserializer " +
                "call). Name this exact type in one of them, or mark it with [NinoType].");
        }

        [MethodImpl(Cold)]
        public static void FactoryReturnedNull(Type type) =>
            throw new InvalidOperationException($"Nino: the factory of {type.FullName} returned null.");

        [MethodImpl(Cold)]
        public static void CannotCreate(Type type, string reason) =>
            throw new InvalidOperationException($"Nino: cannot create an instance of {type.FullName}: {reason}.");

        [MethodImpl(Cold)]
        public static void LegacyStorageUnavailable(Type type) =>
            throw new NinoDataException($"Nino: this runtime does not expose the storage needed for a large {type.FullName} read.");

        [MethodImpl(Cold)]
        public static void InvalidLegacyKey(Type type) =>
            throw new NinoDataException($"Nino: the key in the data is incompatible with the comparer for {type.FullName}.");

        [MethodImpl(Cold)]
        public static void InvalidNameValues() =>
            throw new NinoDataException("Nino: invalid NameValueCollection entry. An empty entry is null, and only the first value can be null.");

        [MethodImpl(Cold)]
        public static void ReadOnlyCollection(Type type) =>
            throw new InvalidOperationException(
                $"Nino: {type.FullName} is read-only (IsReadOnly is true), so it cannot be deserialized into.");

        [MethodImpl(Cold)]
        public static void DuplicateKey(Type type) =>
            throw new NinoDataException(
                $"Nino: the data holds the same key (or set element) twice for {type.FullName}, under its comparer.");

        [MethodImpl(Cold)]
        public static void HashFlood(Type type) =>
            throw new NinoDataException(
                $"Nino: more than {NinoLimits.MaxHashCollisions} keys of the data share a hash bucket of {type.FullName} " +
                "(NinoSettings.MaxHashCollisions): keys built to collide, or keys whose hash code is poor." +
                HashFloodAdvice.For(type));

        /// <summary>
        /// A back reference with no <paramref name="expected"/> behind it: none of the objects
        /// <paramref name="context"/> has read is number <paramref name="index"/>, or that one is not created yet, or
        /// it is of another type.
        /// </summary>
        [MethodImpl(Cold)]
        public static void BadReference(NinoReadContext context, int index, Type expected) =>
            throw new NinoDataException(BadReferenceMessage(context, index, expected));

        // Apart from the throw: the JIT looks for a return only in a method of at most 100 bytes of IL.
        private static string BadReferenceMessage(NinoReadContext context, int index, Type expected)
        {
            if (context == null || index <= 0 || index > context.Refs.Count)
                return $"Nino: invalid object reference {index}.";
            return context.Refs.Find(index) is { } found
                ? $"Nino: object reference to a {found.GetType().FullName} where a {expected.FullName} is expected."
                : $"Nino: object reference {index} points at an object that is still being created. Cycles must " +
                  "go through types marked [NinoType(trackReferences: true)].";
        }

        [MethodImpl(Cold)]
        public static void NotASubtype(Type declaredType, Type actualType) =>
            throw new NinoDataException(
                $"Nino: the data holds a {actualType.FullName} where a {declaredType.FullName} is expected.");

        [MethodImpl(Cold)]
        public static void Cycle(Type type) =>
            throw new InvalidOperationException(
                $"Nino: the object graph has a cycle through a {type.FullName}, which would be written forever. " +
                "Mark the types on the cycle [NinoType(trackReferences: true)] to write each object once.");

        [MethodImpl(Cold)]
        public static void TooDeep(Type type) =>
            throw new NinoDataException(DeepMessage(type));

        /// <summary><see cref="TooDeep"/> while writing: the caller's object graph, not invalid data.</summary>
        [MethodImpl(Cold)]
        public static void WriteTooDeep(Type type) =>
            throw new InvalidOperationException(DeepMessage(type));

        private static string DeepMessage(Type type) =>
            $"Nino: {type.FullName} is nested more than {NinoLimits.MaxDepth} objects deep, or deeper than the stack has " +
            $"room for. Objects deeper than " +
            $"{NinoDepth.Inline} are written later, from a shallow point, except those built by their constructor " +
            "or compared by value (records, types overriding GetHashCode or implementing IComparable), and " +
            "collections that hold themselves, which must be complete when their slot gets them. If the graph has a " +
            "cycle, mark its types [NinoType(trackReferences: true)].";
    }
}
