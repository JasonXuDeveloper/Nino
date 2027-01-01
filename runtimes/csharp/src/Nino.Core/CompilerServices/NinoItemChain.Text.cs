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
        /// <inheritdoc/>
        public int FixedBytes => 0;

        /// <inheritdoc/>
        public NinoLeaves Leaves => NinoLeaves.None;

        /// <summary>The room of a text written inline (<see cref="NinoStrings.ShortLength"/>).</summary>
        public int WriteSpace
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => NinoStrings.MaxSize(NinoStrings.ShortLength);
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int UnsafeWrite(ref byte item, ref NinoWriteCursor cursor, int at, int space, int open,
            ref Writer writer)
        {
            WriteText(At(ref item), ref cursor, at, space, ref writer);
            return 0;
        }

        /// <summary><see cref="UnsafeWrite"/> of <paramref name="text"/>, a value in a register.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void WriteText(string text, scoped ref NinoWriteCursor cursor, int at, int space,
            ref Writer writer)
        {
            ref byte destination = ref cursor.At(at);
            nuint size;
            if (text == null)
            {
                destination = NinoStrings.NullHeader;
                size = 1;
            }
            else
            {
                ref char chars = ref NinoStrings.Chars(text);
                nuint length = (uint)text.Length;
                if (length > (uint)NinoStrings.ShortLength || !NinoStrings.NarrowShort(ref chars,
                        ref Unsafe.Add(ref destination, 1), length, NinoStrings.NotLatin1))
                {
                    cursor.Advance(at);
                    cursor.WriteText(ref chars, length, space, ref writer);
                    return;
                }

                size = length + 1;
                destination = (byte)(size + length);
            }

            cursor.Advance((nuint)(uint)at + size);
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool UnsafeRead(ref NinoReadCursor cursor, ref byte item, bool fresh)
        {
            ReadMember(ref cursor, default(NinoWhole), ref item, fresh, inlineReuse: false);
            return true;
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
                    return NinoUtf16Item.WriteAt(ref destination, ref NinoStrings.Chars(_value), length);
                destination = NinoStrings.NullHeader;
                return 1;
            }
        }

        /// <summary>Returns the space required for a string in a generated bounded run.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int MaxSize(string value) => NinoStrings.MaxSize(value);

        /// <summary>Writes a captured string into a run with room for its maximum size.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int WriteAt(ref byte destination, string value) => new Snapshot(value).WriteAt(ref destination);

        /// <summary>Writes the <paramref name="length"/> chars at <paramref name="chars"/> like a string of them, where
        /// there is room for <see cref="NinoStrings.MaxSize(int)"/> bytes. Returns the bytes written.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int WriteAt(ref byte destination, ref char chars, int length)
        {
            if ((uint)length > (uint)NinoStrings.ShortLength || !NinoStrings.NarrowShort(ref chars,
                    ref Unsafe.Add(ref destination, 1), (uint)length, NinoStrings.NotLatin1))
            {
                // Never more than there is: the caller has made the room.
                const int room = int.MaxValue;
                return room - Writer.WriteText(ref destination, room, ref chars, (uint)length, 0, null).Length;
            }

            destination = (byte)(length * 2 + 1);
            return 1 + length;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ref string At(ref byte item) => ref Unsafe.As<byte, string>(ref item);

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
    /// <see cref="NinoUtf16Item"/>: the counts of a short one inline, the texts out of line.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public readonly struct NinoUtf8Item : INinoItem
    {
        /// <inheritdoc/>
        public int FixedBytes => 0;

        /// <inheritdoc/>
        public NinoLeaves Leaves => NinoLeaves.None;

        /// <summary>One byte, null's: the write asks for its room itself. Not 0, with which an element that has a text
        /// would seem to be fixed (<see cref="FixedBytes"/>).</summary>
        public int WriteSpace => 1;

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int UnsafeWrite(ref byte item, ref NinoWriteCursor cursor, int at, int space, int open,
            ref Writer writer)
        {
            cursor.Advance(at);
            cursor.WriteUtf8(At(ref item), space, ref writer);
            return 0;
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool UnsafeRead(ref NinoReadCursor cursor, ref byte item, bool fresh)
        {
            ReadMember(ref cursor, default(NinoWhole), ref item, fresh);
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ref string At(ref byte item) => ref Unsafe.As<byte, string>(ref item);

        /// <summary>As <see cref="NinoUtf16Item.ReadMember{TMember}"/>, with its tests and its order.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void ReadMember<TMember>(scoped ref NinoReadCursor cursor, TMember member,
            scoped ref byte owner, bool fresh)
            where TMember : struct, INinoMember
        {
            ref byte source = ref cursor.Peek(out int available);
            string current;
            if (fresh || (current = At(ref member.Ref(ref owner))) == null)
            {
                string value;
                if (Reader.IsShortUtf8(ref source, available, out int size, out int length))
                {
                    cursor.Advance(Reader.ShortUtf8Counts + size);
                    value = Reader.DecodeUtf8(ref Unsafe.Add(ref source, Reader.ShortUtf8Counts), size, length);
                }
                else
                {
                    SizedString freshRead = Reader.ReadUtf8At(ref source, available);
                    cursor.Advance(freshRead.Size);
                    value = freshRead.Value;
                }

                At(ref member.Ref(ref owner)) = value;
                return;
            }

            SizedString read = Reader.ReadUtf8Over(ref source, available, current);
            cursor.Advance(read.Size);
            if (!ReferenceEquals(read.Value, At(ref member.Ref(ref owner))))
                At(ref member.Ref(ref owner)) = read.Value;
        }
    }
}
