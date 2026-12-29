using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Nino.Core.Internal;

namespace Nino.Core.CompilerServices
{
    /// <summary>
    /// Generated formatters of classes whose body is too large to inline into its callers and needs nothing of the
    /// writer but its cursor: the methods that hold the body (<see cref="NinoOutlined"/>) write it with a writer of
    /// their own, which stays in registers.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public interface INinoOutlinedBody
    {
        /// <summary>
        /// Writes the members of <paramref name="instance"/> (not null, of the formatter's type), inlined into the
        /// caller. An object and not the type: a method named with a class is shared code, which a loop over such
        /// values, shared itself, would look up for every element.
        /// </summary>
        void WriteOutlined(object instance, ref Writer writer);
    }

    /// <summary>
    /// The three methods that hold an outlined body: a value behind its presence byte, the body alone (behind a type id)
    /// and a whole payload.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static class NinoOutlined
    {
        /// <summary>
        /// <see cref="NinoObject.SerializeSealed{T,TFormatter}"/>, the presence byte written at the body's own cursor:
        /// at the caller's, which is in memory for the call, it took 17 of a value's instructions (x64).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Serialize<T, TFormatter>(T value, ref Writer writer)
            where T : class
            where TFormatter : struct, INinoBodyFormatter<T>, INinoOutlinedBody
        {
            if (writer.Depth < NinoDepth.Inline)
                writer.UnsafeSetFree(Write<TFormatter>(value, writer.UnsafeFree, writer.UnsafeBuffer));
            else
                SerializeDeep<T, TFormatter>(value, ref writer);
        }

        // Takes and returns the free bytes, not the caller's writer: the value, the buffer, the position, the room and
        // the start of an open region are the five registers x64 keeps across the body's calls. With the writer's
        // address a sixth, the room was stored and loaded around each of them.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static Span<byte> Write<TFormatter>(object value, ReadOnlySpan<byte> free, NinoArrayBufferWriter owner)
            where TFormatter : struct, INinoOutlinedBody
        {
            var writer = Writer.At(free, owner);
            if (writer.WritePresence(value))
                default(TFormatter).WriteOutlined(value, ref writer);
            return writer.UnsafeFree;
        }

        // As many bodies open as are written inline: this one is deferred.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SerializeDeep<T, TFormatter>(T value, ref Writer writer)
            where T : class
            where TFormatter : struct, INinoBodyFormatter<T> =>
            NinoObject.SerializeSealed<T, TFormatter>(value, ref writer);

        /// <summary>The body of <paramref name="value"/> (not null).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteBody<TFormatter>(object value, ref Writer writer)
            where TFormatter : struct, INinoOutlinedBody =>
            writer.UnsafeSetFree(WriteBody<TFormatter>(value, writer.UnsafeFree, writer.UnsafeBuffer));

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static Span<byte> WriteBody<TFormatter>(object value, ReadOnlySpan<byte> free, NinoArrayBufferWriter owner)
            where TFormatter : struct, INinoOutlinedBody
        {
            var writer = Writer.At(free, owner);
            default(TFormatter).WriteOutlined(value, ref writer);
            return writer.UnsafeFree;
        }

        /// <summary>
        /// Writes <paramref name="value"/>, of a sealed class, as a whole payload into <paramref name="buffer"/>
        /// (<see cref="INinoTopFormatter{T}.Write"/>): null as its presence byte alone, a body out of line.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteTop<TFormatter>(object value, NinoArrayBufferWriter buffer)
            where TFormatter : struct, INinoOutlinedBody
        {
            if (value == null)
                NinoDirect.WriteNull(buffer);
            else
                WriteTopBody<TFormatter>(value, buffer);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteTopBody<TFormatter>(object value, NinoArrayBufferWriter buffer)
            where TFormatter : struct, INinoOutlinedBody
        {
            var writer = new Writer(buffer);
            writer.UnsafeWrite(NinoWire.NotNull);
            default(TFormatter).WriteOutlined(value, ref writer);
            writer.Flush();
            writer.ReleaseReferences();
        }
    }
}
