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
                Write<TFormatter>(value, ref writer);
            else
                SerializeDeep<T, TFormatter>(value, ref writer);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Write<TFormatter>(object value, ref Writer writer)
            where TFormatter : struct, INinoOutlinedBody
        {
            Writer local = default;
            writer.CopyCursorTo(ref local);
            if (local.WritePresence(value))
                default(TFormatter).WriteOutlined(value, ref local);
            local.CopyCursorTo(ref writer);
        }

        // As many bodies open as are written inline: this one is deferred.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SerializeDeep<T, TFormatter>(T value, ref Writer writer)
            where T : class
            where TFormatter : struct, INinoBodyFormatter<T> =>
            NinoObject.SerializeSealed<T, TFormatter>(value, ref writer);

        /// <summary>The body of <paramref name="value"/> (not null).</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void WriteBody<TFormatter>(object value, ref Writer writer)
            where TFormatter : struct, INinoOutlinedBody
        {
            Writer local = default;
            writer.CopyCursorTo(ref local);
            default(TFormatter).WriteOutlined(value, ref local);
            local.CopyCursorTo(ref writer);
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
