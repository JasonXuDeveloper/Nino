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

        /// <summary>Captures the same immutable string and character count for sizing and writing a bounded run.</summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public readonly struct Snapshot
        {
            private const int ShortLength = 16;

            /// <summary>The space for any short snapshot, including the encoder's overlapping store.</summary>
            public static int ShortMaxSize
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => NinoStrings.MaxSize(ShortLength);
            }

            private readonly string _value;
            private readonly int _lengthPlusOne;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public Snapshot(string value)
            {
                _value = value;
                _lengthPlusOne = value == null ? 0 : value.Length + 1;
            }

            /// <summary>Whether this text can be sized ahead of another member without delaying a long copy.</summary>
            public bool IsShort
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => _lengthPlusOne <= ShortLength + 1;
            }

            public int MaxSize
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => _lengthPlusOne == 0 ? 1 : NinoStrings.MaxSize(_lengthPlusOne - 1);
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public int WriteAt(ref byte destination) => Write(ref destination, shortText: false);

            /// <summary>Writes a snapshot accepted by <see cref="IsShort"/>.</summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public int WriteShortAt(ref byte destination) => Write(ref destination, shortText: true);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private int Write(ref byte destination, bool shortText)
            {
                int length = _lengthPlusOne - 1;
                if (length >= 0)
                    return NinoStrings.WriteNonNull(ref destination, _value, length, shortText);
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
        internal static int ReadAt(ref byte source, int available, ref byte item, bool fresh, bool inlineReuse) =>
            ReadMember(ref source, available, default(NinoOffset), ref item, fresh, inlineReuse);

        /// <summary>
        /// Reads the string at <paramref name="member"/> of <paramref name="owner"/>. The member's address is taken
        /// again after the decoder: taken once before it, it is a value live across the string's allocation, which a
        /// run of a class with two strings kept on the stack (x64: a store and a load per string).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int ReadMember<TMember>(ref byte source, int available, TMember member, ref byte owner,
            bool fresh, bool inlineReuse)
            where TMember : struct, INinoMember
        {
            // An empty slot (every one of a new array or list) decodes here too: through ReadStringOver each string of
            // a new collection took a call more, and string reads took 1.1 to 1.2 times main's time (run 50966972337).
            string current = fresh ? null : At(ref member.Ref(ref owner));
            if (current == null)
            {
                SizedString freshRead = NinoStrings.Read(ref source, available, null);
                At(ref member.Ref(ref owner)) = freshRead.Value;
                return freshRead.Size;
            }

#if NET8_0_OR_GREATER
            if (!inlineReuse && NinoSimd.TryReuseLatin1Block(ref source, available, current, out int size))
                return size;
#endif
            SizedString read = inlineReuse
                ? NinoStrings.Read(ref source, available, current)
                : Reader.ReadStringOver(ref source, available, current);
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
        public int ReadAt(ref byte source, int available, ref byte item, bool fresh) =>
            ReadMember(ref source, available, default(NinoOffset), ref item, fresh);

        /// <summary>As <see cref="NinoUtf16Item.ReadMember{TMember}"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int ReadMember<TMember>(ref byte source, int available, TMember member, ref byte owner,
            bool fresh)
            where TMember : struct, INinoMember
        {
            string current = fresh ? null : At(ref member.Ref(ref owner));
            SizedString read = Reader.ReadUtf8At(ref source, available, current);
            if (fresh || !ReferenceEquals(read.Value, current))
                At(ref member.Ref(ref owner)) = read.Value;
            return read.Size;
        }
    }
}
