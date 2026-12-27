using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core.Internal;

namespace Nino.Core.CompilerServices
{
    /// <summary>A default-encoded string, bounded using the one reference the writer observes.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public readonly struct NinoUtf16Item : INinoItem
    {
        public bool SupportsCursorWrite
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void WriteCursor(scoped ref byte item, scoped ref NinoWriteCursor cursor, ref Writer writer)
        {
            string text = At(ref item);
            ref byte destination = ref cursor.Room(NinoStrings.MaxSize(text), ref writer);
            cursor.Advance(NinoStrings.Write(ref destination, text));
        }

        // The longest text whose room an element's one check covers: what the encoder writes without a call.
        private const int ShortLength = 16;

        /// <summary>The space of any text up to <see cref="ShortLength"/> chars.</summary>
        internal static int ShortSpace
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => NinoStrings.MaxSize(ShortLength);
        }

        /// <summary>
        /// Writes <paramref name="text"/> <paramref name="at"/> bytes after the cursor, which it moves past the text.
        /// The caller found the bytes of a short one there; a longer text checks its own room, and
        /// <paramref name="space"/> behind it, and grows <paramref name="buffer"/> where it has none.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void WriteText(string text, scoped ref NinoWriteCursor cursor, int at, int space,
            NinoArrayBufferWriter buffer)
        {
            ref byte destination = ref Unsafe.Add(ref cursor.Peek(out int available), at);
            int size;
            if (text == null)
            {
                destination = NinoStrings.NullHeader;
                size = 1;
            }
            else
            {
                int length = text.Length;
                if ((uint)length <= ShortLength)
                    size = NinoStrings.WriteNonNull(ref destination, text, length, shortText: true);
                else
                {
                    if (NinoStrings.MaxSize(length) > available - at - space)
                    {
                        cursor = NinoFlatRuns.CursorAt(buffer, NinoFlatRuns.GrowAt(buffer,
                            buffer.Buffer.Length - available, at, NinoStrings.MaxSize(length) + space));
                        destination = ref Unsafe.Add(ref cursor.Peek(out _), at);
                    }

                    size = NinoStrings.WriteNonNull(ref destination, text, length);
                }
            }

            cursor.Advance(at + size);
        }

        /// <summary>Captures the same immutable string and character count for sizing and writing a bounded run.</summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public readonly struct Snapshot
        {
            private readonly string _value;
            private readonly int _lengthPlusOne;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public Snapshot(string value)
            {
                _value = value;
                _lengthPlusOne = value == null ? 0 : value.Length + 1;
            }

            public int MaxSize
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => _lengthPlusOne == 0 ? 1 : NinoStrings.MaxSize(_lengthPlusOne - 1);
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public int WriteAt(ref byte destination)
            {
                int length = _lengthPlusOne - 1;
                if (length >= 0)
                    return NinoStrings.WriteNonNull(ref destination, _value, length);
                destination = NinoStrings.NullHeader;
                return 1;
            }
        }

        /// <summary>Returns the space required for a string in a generated bounded run.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int MaxSize(string value) => NinoStrings.MaxSize(value);

        /// <summary>Writes a captured string into a run with room for its maximum size.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int WriteAt(ref byte destination, string value) => NinoStrings.Write(ref destination, value);

        /// <inheritdoc/>
        public bool Leaves
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ref string At(ref byte item) => ref Unsafe.As<byte, string>(ref item);

        /// <inheritdoc/>
        public int RequiredWriteSpace
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => 1;
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public long MaxSize(ref byte item) => NinoStrings.MaxSize(At(ref item));

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int WriteAt(ref byte destination, int available, ref byte item) =>
            NinoStrings.Write(ref destination, At(ref item));

        /// <summary>A field that revalidates its current string against the earlier reservation.</summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public readonly struct Bounded : INinoItem
        {
            public bool Leaves => false;
            public bool SupportsCursorWrite => true;
            public int RequiredWriteSpace => 1;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public long MaxSize(ref byte item) => default(NinoUtf16Item).MaxSize(ref item);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void WriteCursor(scoped ref byte item, scoped ref NinoWriteCursor cursor, ref Writer writer) =>
                default(NinoUtf16Item).WriteCursor(ref item, ref cursor, ref writer);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public int WriteAt(ref byte destination, int available, ref byte item)
            {
                var text = new Snapshot(At(ref item));
                if (text.MaxSize > available)
                    NinoThrow.ModifiedDuringWrite();
                return text.WriteAt(ref destination);
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public int ReadAt(ref byte source, int available, ref byte item, bool fresh) =>
                default(NinoUtf16Item).ReadAt(ref source, available, ref item, fresh);
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int ReadAt(ref byte source, int available, ref byte item, bool fresh) =>
            ReadAt(ref source, available, ref item, fresh, inlineReuse: false);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int ReadAt(ref byte source, int available, ref byte item, bool fresh, bool inlineReuse)
        {
            var cursor = new NinoReadCursor(ref source, available);
            return ReadMember(ref cursor, default(NinoWhole), ref item, fresh, inlineReuse);
        }

        /// <summary>
        /// Reads the string at <paramref name="member"/> of <paramref name="owner"/>. The member's address is taken
        /// again after the decoder: taken once before it, it is a value live across the string's allocation, which a
        /// run of a class with two strings kept on the stack (x64: a store and a load per string).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int ReadMember<TMember>(scoped ref NinoReadCursor cursor, TMember member,
            scoped ref byte owner, bool fresh, bool inlineReuse)
            where TMember : struct, INinoMember
        {
            ref byte source = ref cursor.Peek(out int available);
            // An empty slot (every one of a new array or list) decodes here too: through ReadStringOver each string of
            // a new collection took a call more, and string reads took 1.1 to 1.2 times main's time (run 50966972337).
            // `fresh` itself first: a constant folds while the JIT imports, a local set from one does not, and every
            // string of a new object then carried the compare below, in locals and code nothing runs.
            string current;
            if (fresh || (current = At(ref member.Ref(ref owner))) == null)
            {
                SizedString freshRead = NinoStrings.Read(ref source, available, null);
                cursor.Advance(freshRead.Size);
                At(ref member.Ref(ref owner)) = freshRead.Value;
                return freshRead.Size;
            }

#if NET8_0_OR_GREATER
            if (!inlineReuse && NinoSimd.TryReuseLatin1Block(ref source, available, current, out int size))
            {
                cursor.Advance(size);
                return size;
            }
#endif
            SizedString read = inlineReuse
                ? NinoStrings.Read(ref source, available, current)
                : Reader.ReadStringOver(ref source, available, current);
            cursor.Advance(read.Size);
            // Read the slot on the reuse arm so its old value is not live across the decoder.
            if (!ReferenceEquals(read.Value, At(ref member.Ref(ref owner))))
                At(ref member.Ref(ref owner)) = read.Value;
            return read.Size;
        }
    }

    /// <summary>A UTF-8 string (<see cref="Utf8StringFormatter"/>, <c>[NinoUtf8]</c>), as
    /// <see cref="NinoUtf16Item"/>. The size check and encoder use the same string reference.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public readonly struct NinoUtf8Item : INinoItem
    {
        /// <inheritdoc/>
        public bool Leaves
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ref string At(ref byte item) => ref Unsafe.As<byte, string>(ref item);

        /// <inheritdoc/>
        public int RequiredWriteSpace
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => 1;
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public long MaxSize(ref byte item) => Writer.Utf8MaxSize(At(ref item));

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int WriteAt(ref byte destination, int available, ref byte item)
        {
            return Writer.WriteUtf8At(ref destination, available, At(ref item));
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int ReadAt(ref byte source, int available, ref byte item, bool fresh)
        {
            var cursor = new NinoReadCursor(ref source, available);
            return ReadMember(ref cursor, default(NinoWhole), ref item, fresh);
        }

        /// <summary>As <see cref="NinoUtf16Item.ReadMember{TMember}"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int ReadMember<TMember>(scoped ref NinoReadCursor cursor, TMember member,
            scoped ref byte owner, bool fresh)
            where TMember : struct, INinoMember
        {
            ref byte source = ref cursor.Peek(out int available);
            string current = fresh ? null : At(ref member.Ref(ref owner));
            SizedString read = Reader.ReadUtf8At(ref source, available, current);
            cursor.Advance(read.Size);
            if (fresh || !ReferenceEquals(read.Value, current))
                At(ref member.Ref(ref owner)) = read.Value;
            return read.Size;
        }
    }
}
