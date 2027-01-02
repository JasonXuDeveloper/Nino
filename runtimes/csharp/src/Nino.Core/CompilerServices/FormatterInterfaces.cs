using System;
using System.ComponentModel;

namespace Nino.Core.CompilerServices
{
    /// <summary>
    /// Formatter for the body of a <c>[NinoType]</c>: the members, without the null/type header.
    /// Implemented by generated formatters and used for polymorphic dispatch. Each implements
    /// <see cref="INinoFormatter.BodyTraits"/> too, which the dispatch asks per value.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public interface INinoBodyFormatter<T> : INinoFormatter<T>
    {
        /// <summary>The type id written in front of the body when the declared type is not sealed.</summary>
        int TypeId { get; }

        /// <summary>Writes the members of a non-null <paramref name="value"/>.</summary>
        void WriteBody(T value, ref Writer writer);

        /// <summary>
        /// Reads the members into <paramref name="value"/>, which is either <c>null</c> or an instance of exactly
        /// <typeparamref name="T"/>. Creates the instance when needed.
        /// </summary>
        void ReadBody(ref Reader reader, ref T value);

        /// <summary>Creates the empty instance a deferred body is read into later.</summary>
        T Create();
    }

    /// <summary>The flags of <see cref="INinoFormatter.BodyTraits"/>.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static class NinoBodyTraits
    {
        /// <summary>
        /// The body may hold class bodies (through its members' formatters). A body that cannot skips the depth count:
        /// nothing nested in it would see the count, so the bytes are the same either way.
        /// </summary>
        public const int Nests = 1;

        /// <summary>
        /// A body nested too deep to read in place can be read later, into an instance created up front (see
        /// <see cref="INinoBodyFormatter{T}.Create"/>): not for structs, nor for classes built by their constructor or
        /// compared by value.
        /// </summary>
        public const int Deferrable = 2;

        /// <summary>
        /// The formatter dispatches its values' subtypes (a polymorphic base's generated formatter): a collection of
        /// them takes the dispatch per value inline in its loop.
        /// </summary>
        public const int Dispatches = 4;
    }

    /// <summary>
    /// Marker for generated formatters of sealed classes whose body is inlined and uses only the reader's or writer's
    /// data and position: nothing nests in it, tracks a reference or takes its address. A loop over such values keeps
    /// both in registers, in a reader or writer of its own (<see cref="Reader.CopyCursorTo"/>,
    /// <see cref="Writer.CopyCursorTo"/>). A type and not one of <see cref="NinoBodyTraits"/>: the test chooses between
    /// two copies of the loop, and it is a constant for NativeAOT too, where a trait read from a field would leave both
    /// in every collection of classes.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public interface INinoCursorBody
    {
    }

    /// <summary>
    /// Generated formatters of classes whose body always takes <see cref="BodySize"/> bytes, a JIT-time constant: one
    /// block of raw members, or members of fixed sizes one after the other. The type id or presence byte in front of
    /// it is written into the same reservation (one capacity check rather than two: see <see cref="NinoObject"/>'s
    /// <c>...Raw</c> methods).
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public interface INinoRawBodyFormatter<T> : INinoBodyFormatter<T>
    {
        /// <summary>The bytes of every body.</summary>
        int BodySize { get; }

        /// <summary>
        /// Writes the body of <paramref name="value"/> (not null) into the <see cref="BodySize"/> bytes at
        /// <paramref name="offset"/> from <paramref name="destination"/>: the bytes of
        /// <see cref="INinoBodyFormatter{T}.WriteBody"/>. The offset (a constant) is added to each member's, so the
        /// stores address the block directly rather than through a second reference the JIT computes and keeps.
        /// </summary>
        void WriteRawBody(T value, ref byte destination, int offset);
    }

    /// <summary>
    /// Generated formatters of sealed classes whose body starts with a reservation of its own (raw members, or a window
    /// of members with bounded sizes): the presence byte goes into it, one capacity check rather than two
    /// (<see cref="NinoObject.SerializeHeaded{T,TFormatter}"/>).
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public interface INinoHeadedBody<T> : INinoBodyFormatter<T>
    {
        /// <summary>
        /// Writes the members of <paramref name="value"/> (not null) behind <paramref name="header"/> bytes: 1, the
        /// presence byte, or none, as <see cref="INinoBodyFormatter{T}.WriteBody"/>.
        /// </summary>
        void WriteHeaded(T value, int header, ref Writer writer);
    }

    /// <summary>
    /// Generated formatters of sealed classes whose body opens no class body: the top-level calls that create their own
    /// writer hand it the buffer instead, so the writer is created in the method that writes the value. Passed by
    /// address to a method that is not inlined (an out-of-line body), a writer lives in memory: zeroed and stored by the
    /// caller, loaded and stored back by the callee, and each write a load and a store of its cursor. Created in that
    /// method, the JIT keeps it in registers, and knows its depth, regions and context start empty: no body is open
    /// around the value, so none is deferred and no depth is tested.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public interface INinoTopFormatter<T> : INinoFormatter<T>
    {
        /// <summary>
        /// Writes <paramref name="value"/> as a whole payload at the end of <paramref name="buffer"/> with a writer of
        /// its own, then commits it (the writer's <see cref="Writer.Flush"/> and
        /// <see cref="Writer.ReleaseReferences"/>). The same bytes as <see cref="INinoFormatter{T}.Serialize"/> with a
        /// new writer.
        /// </summary>
        void Write(T value, NinoArrayBufferWriter buffer);

        /// <summary>
        /// Reads a whole payload from <paramref name="data"/> into a new value with a reader of its own, then ends
        /// the call's reference tracking (the reader's <see cref="Reader.ReleaseReferences"/>): what
        /// <see cref="INinoFormatter{T}.Deserialize"/> into a null slot with a new reader reads. Its callers have
        /// tested <see cref="NinoSettings.Untrusted"/>, whose reads take a path of their own.
        /// </summary>
        T Read(ReadOnlySpan<byte> data);
    }

    /// <summary>
    /// Marker for struct formatters whose output is exactly the in-memory bytes of the value
    /// (<c>Unsafe.SizeOf&lt;T&gt;()</c> bytes). The top-level APIs copy such values directly, and collections their runs.
    /// A marker with no members, so nothing is ever called through it: it is tested as a type (<c>RawFormatter</c>, the
    /// resolver), only where values are then moved another way than one at a time. A single value, an item of a
    /// composite, is written and read by the formatter itself: implement <see cref="INinoFormatter{T}.WriteFixed"/> and
    /// <see cref="INinoFormatter{T}.ReadBlock"/>, as generated ones do.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public interface INinoRawFormatter
    {
    }
}
