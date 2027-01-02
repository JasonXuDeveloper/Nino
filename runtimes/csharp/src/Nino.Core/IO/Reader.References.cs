using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text;
using Nino.Core.CompilerServices;
using Nino.Core.Internal;

namespace Nino.Core
{
    // Back references and the depth of struct bodies; the fields and the cursor are in Reader.cs.
    public ref partial struct Reader
    {
        /// <summary>
        /// Ends reference tracking for this reader. Called by the <see cref="NinoDeserializer"/> APIs that create
        /// the reader; the table is reused by the next call. Slices of this reader must not be used afterwards.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void ReleaseReferences()
        {
            var context = _context;
            if (context == null)
                return;
            _context = null;
            NinoReadContext.Return(context);
        }

        /// <summary>
        /// Reads what <see cref="Writer.WriteReference"/> wrote. Returns true when a new object follows: the
        /// caller reads it, and calls <see cref="SetReference"/> as soon as the instance exists (so cycles resolve)
        /// or <see cref="EndReference"/> when done, for an instance known only then. Otherwise
        /// <paramref name="value"/> is now null or the object read earlier.
        /// </summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool ReadReference<T>(ref T value, out int index) where T : class
        {
            int head = UnsafeRead<int>();
            index = 0;
            if (head == NinoWire.NewReference)
            {
                index = (_context ??= NinoReadContext.Rent()).Refs.Begin();
                return true;
            }

            if (head == NinoWire.NullReference)
                NinoRecycler.DiscardReference(ref value);
            else
                value = GetReference<T>(_context, head);
            return false;
        }

        private static T GetReference<T>(NinoReadContext context, int index) where T : class
        {
            if (context?.Refs.Find(index) is T value)
                return value;
            NinoThrow.BadReference(context, index, typeof(T));
            return null;
        }

        /// <summary>Records the instance of the object whose header was just read.</summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void SetReference(object value) => _context?.Refs.SetPending(value);

        /// <summary>Records the object read after <see cref="ReadReference{T}"/> returned true.</summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void EndReference(int index, object value) => _context.Refs.Set(index, value);

        /// <summary>
        /// Generated code: opens the body of a struct that can hold itself (through a collection, a nullable, a
        /// <c>Lazy</c> or an interface). No class body counts such nesting (<see cref="NinoDepth"/>), so it is counted
        /// here, with the open class bodies, up to <see cref="NinoSettings.MaxDepth"/>, and each level checks the stack
        /// (from <see cref="NinoDepth.Checked"/> on): deeply nested data throws instead of overflowing the stack. Call
        /// <see cref="ExitStruct"/> after the body. A body that throws leaves the count raised, in a context the failed
        /// call drops. Collections that hold themselves count their levels here too
        /// (<see cref="NestingFormatter{T,TFormatter}"/>).
        /// </summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void EnterStruct(Type type)
        {
            // Inline, the levels that are only counted (MaxDepth is never as low as Checked): most data has no others,
            // and a collection that holds itself opens one for each, the empty ones included.
            var context = _context;
            if (context != null && context.Structs + Depth < NinoDepth.Checked - 1)
                context.Structs++;
            else
                EnterChecked(type);
        }

        // Never inlined: the stack is measured from this frame (NinoCallContext.StackLeft).
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void EnterChecked(Type type)
        {
            var context = _context ??= NinoReadContext.Rent();
            int levels = ++context.Structs + Depth;
            if (levels > NinoLimits.MaxDepth ||
                (levels >= NinoDepth.Checked && !context.StackLeft()))
                NinoThrow.TooDeep(type);
        }

        /// <summary>Generated code: closes a body opened by <see cref="EnterStruct"/>.</summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void ExitStruct() => _context.Structs--;
    }
}
