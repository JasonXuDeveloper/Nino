using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core.Internal;

namespace Nino.Core.CompilerServices
{
    /// <summary>
    /// A primitive or enum <typeparamref name="T"/> (every bit pattern a value), stored and loaded as the generated
    /// bodies do.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public readonly struct NinoRawItem<T> : INinoItem
    {
        /// <summary>A raw sequence captured once for both the bound and the subsequent copy.</summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public readonly ref struct Sequence
        {
            private readonly ReadOnlySpan<T> _values;
            private readonly int _count;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public Sequence(T[] value)
            {
                _values = value;
                _count = value == null ? NinoWire.NullLength : _values.Length;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public Sequence(List<T> value)
            {
                // Use the span's length, even if the list changes after capturing its backing storage.
                _values = value == null ? default : ListAccess.AsSpan(value);
                _count = value == null ? NinoWire.NullLength : _values.Length;
            }

            /// <summary>The bytes <see cref="WriteAt"/> writes: more than any buffer has where the values must be
            /// converted, which their formatter does.</summary>
            public long MaxSize
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get
                {
                    // The sum is also that of an empty sequence: no test for one.
                    if (NinoLayout<T>.IsCanonical || _values.IsEmpty)
                        return NinoWire.LengthSize + (long)_values.Length * Unsafe.SizeOf<T>();
                    return (long)int.MaxValue + 1;
                }
            }

            /// <summary>Writes into the space proved by the bounded run.</summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public int WriteAt(scoped ref byte destination)
            {
                NinoUnsafe.Write(ref destination, _count);
                if (_count > 0)
                    NinoLayout<T>.CopyToWire(ref Unsafe.Add(ref destination, NinoWire.LengthSize),
                        ref Unsafe.As<T, byte>(ref MemoryMarshal.GetReference(_values)), _count);
                return NinoWire.LengthSize + _values.Length * Unsafe.SizeOf<T>();
            }
        }

        public bool SupportsCursorWrite
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => true;
        }

        public int MaxCursorSize
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => RequiredWriteSpace;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void WriteCursor(scoped ref byte item, scoped ref NinoWriteCursor cursor, ref Writer writer)
        {
            int size = RequiredWriteSpace;
            ref byte destination = ref cursor.Room(size, ref writer);
            cursor.Advance(WriteAt(ref destination, size, ref item));
        }

        /// <inheritdoc/>
        public bool Leaves
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => false;
        }

        /// <inheritdoc/>
        public int RequiredWriteSpace
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => Unsafe.SizeOf<T>();
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public long MaxSize(ref byte item) => Unsafe.SizeOf<T>();

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int WriteAt(ref byte destination, int available, ref byte item)
        {
            Unsafe.CopyBlockUnaligned(ref destination, ref item, (uint)Unsafe.SizeOf<T>());
            return Unsafe.SizeOf<T>();
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int ReadAt(ref byte source, int available, ref byte item, bool fresh)
        {
            if ((uint)available < (uint)Unsafe.SizeOf<T>())
                NinoThrow.EndOfData();
            Unsafe.CopyBlockUnaligned(ref item, ref source, (uint)Unsafe.SizeOf<T>());
            return Unsafe.SizeOf<T>();
        }
    }

    /// <summary>
    /// A raw struct <typeparamref name="T"/> (a <c>DateTime</c>, a <c>decimal</c>, a raw user struct): written with its
    /// padding cleared and read with Untrusted mode's checks, as the generated bodies do.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public readonly struct NinoStructItem<T> : INinoItem
    {
        /// <inheritdoc/>
        public int MaxCursorSize
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => Unsafe.SizeOf<T>();
        }

        /// <inheritdoc/>
        public bool Leaves
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => false;
        }

        /// <inheritdoc/>
        public int RequiredWriteSpace
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => Unsafe.SizeOf<T>();
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public long MaxSize(ref byte item) => Unsafe.SizeOf<T>();

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int WriteAt(ref byte destination, int available, ref byte item)
        {
            NinoUnsafe.WriteValueIn(ref destination, 0, in Unsafe.As<byte, T>(ref item));
            return Unsafe.SizeOf<T>();
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int ReadAt(ref byte source, int available, ref byte item, bool fresh)
        {
            if ((uint)available < (uint)Unsafe.SizeOf<T>())
                NinoThrow.EndOfData();
            Unsafe.As<byte, T>(ref item) = NinoUnsafe.ReadChecked<T>(ref source, 0);
            return Unsafe.SizeOf<T>();
        }
    }

    /// <summary>
    /// A generic member written by its raw formatter. The run checks eligibility once through
    /// <see cref="CanUse{TFormatter}"/> before using the host size and the formatter's raw layout operations.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public readonly struct NinoRawFormatterItem<T> : INinoItem
    {
        /// <summary>Whether the formatter writes the canonical raw layout on this runtime.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool CanUse<TFormatter>() where TFormatter : struct, INinoFormatter<T> =>
            RawFormatter.Is<T, TFormatter>();

        /// <inheritdoc/>
        public int MaxCursorSize
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => Unsafe.SizeOf<T>();
        }

        /// <inheritdoc/>
        public bool Leaves
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => false;
        }

        /// <inheritdoc/>
        public int RequiredWriteSpace
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => Unsafe.SizeOf<T>();
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public long MaxSize(ref byte item) => Unsafe.SizeOf<T>();

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int WriteAt(ref byte destination, int available, ref byte item) =>
            default(NinoStructItem<T>).WriteAt(ref destination, available, ref item);

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int ReadAt(ref byte source, int available, ref byte item, bool fresh) =>
            typeof(T) == typeof(bool)
                ? default(NinoBoolItem).ReadAt(ref source, available, ref item, fresh)
                : default(NinoStructItem<T>).ReadAt(ref source, available, ref item, fresh);
    }

    /// <summary>A native integer, widened to its eight-byte wire representation on 32-bit runtimes.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public readonly struct NinoNativeWordItem<T> : INinoItem
    {
        private const int Size = sizeof(long);

        public bool Leaves => false;
        public bool SupportsCursorWrite => true;
        public int MaxCursorSize => Size;
        public int RequiredWriteSpace => Size;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public long MaxSize(ref byte item) => Size;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void WriteCursor(scoped ref byte item, scoped ref NinoWriteCursor cursor, ref Writer writer)
        {
            ref byte destination = ref cursor.Room(Size, ref writer);
            cursor.Advance(WriteAt(ref destination, Size, ref item));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int WriteAt(ref byte destination, int available, ref byte item)
        {
            if (typeof(T) == typeof(IntPtr))
                NinoUnsafe.Write(ref destination, Unsafe.As<byte, IntPtr>(ref item).ToInt64());
            else
                NinoUnsafe.Write(ref destination, Unsafe.As<byte, UIntPtr>(ref item).ToUInt64());
            return Size;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int ReadAt(ref byte source, int available, ref byte item, bool fresh)
        {
            if (available < Size)
                NinoThrow.EndOfData();
            if (typeof(T) == typeof(IntPtr))
                Unsafe.As<byte, IntPtr>(ref item) = new IntPtr(NinoUnsafe.Read<long>(ref source));
            else
                Unsafe.As<byte, UIntPtr>(ref item) = new UIntPtr(NinoUnsafe.Read<ulong>(ref source));
            return Size;
        }
    }

    /// <summary>A bool: one byte, checked on every read (0 or 1), as the generated bodies check it.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public readonly struct NinoBoolItem : INinoItem
    {
        public bool SupportsCursorWrite
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => true;
        }

        public int MaxCursorSize
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => RequiredWriteSpace;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void WriteCursor(scoped ref byte item, scoped ref NinoWriteCursor cursor, ref Writer writer)
        {
            int size = RequiredWriteSpace;
            ref byte destination = ref cursor.Room(size, ref writer);
            cursor.Advance(WriteAt(ref destination, size, ref item));
        }

        /// <inheritdoc/>
        public bool Leaves
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => false;
        }

        /// <inheritdoc/>
        public int RequiredWriteSpace
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => 1;
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public long MaxSize(ref byte item) => 1;

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int WriteAt(ref byte destination, int available, ref byte item)
        {
            destination = item;
            return 1;
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int ReadAt(ref byte source, int available, ref byte item, bool fresh)
        {
            if (available < 1)
                NinoThrow.EndOfData();
            byte flag = source;
            if (flag > 1)
                NinoThrow.InvalidBool(flag);
            item = flag;
            return 1;
        }
    }

    /// <summary>
    /// A block of a fixed size (<see cref="INinoFormatter{T}.BlockMap"/>: a <c>DateTimeOffset</c>, a generated block
    /// struct, a tuple or pair of raw items) moved as its formatter moves it, read as one
    /// (<see cref="NinoRuns.ScattersItems{T,TFormatter}"/>). Its bytes are the formatter's
    /// <see cref="INinoFormatter{T}.FixedSize"/>: a literal of a generated formatter, its items' sizes in a generic one,
    /// never a field of Nino's read per element (#436). A raw value is a <see cref="NinoStructItem{T}"/> (its bytes
    /// <c>Unsafe.SizeOf</c>, a constant) or a <see cref="NinoBoolItem"/>, picked outside the loop
    /// (<see cref="NinoCursor"/>). Only for values without references.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public readonly struct NinoValueItem<T, TFormatter> : INinoItem where TFormatter : struct, INinoFormatter<T>
    {
        /// <inheritdoc/>
        public bool Leaves
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => false;
        }

        /// <inheritdoc/>
        public int RequiredWriteSpace
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(TFormatter).FixedSize;
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public long MaxSize(ref byte item) => default(TFormatter).FixedSize;

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int WriteAt(ref byte destination, int available, ref byte item)
        {
            default(TFormatter).WriteFixed(in Unsafe.As<byte, T>(ref item), ref destination);
            return default(TFormatter).FixedSize;
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int ReadAt(ref byte source, int available, ref byte item, bool fresh)
        {
            int size = default(TFormatter).FixedSize;
            if ((uint)available < (uint)size)
                NinoThrow.EndOfData();
            default(TFormatter).ReadBlock(ref Unsafe.As<byte, T>(ref item), ref source);
            return size;
        }
    }

    /// <summary>
    /// A slot's value (<see cref="NinoCursor.Item{T,TFormatter}"/>: a raw <c>T?</c>,
    /// <see cref="UnmanagedNullableFormatter{T}"/>) in a single value's bytes: a presence byte, then the value when
    /// present (<see cref="INinoFormatter{T}.WriteAt"/>, <see cref="INinoFormatter{T}.ReadAt"/>), at most
    /// <typeparamref name="TSize"/>'s bytes: a generated accessor's literal (one presence byte and the value's
    /// canonical bytes), or <c>Unsafe.SizeOf&lt;T&gt;()</c> where that bounds it (<see cref="NinoCursor.Item{T,TFormatter}"/>).
    /// A value without references.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public readonly struct NinoSlotItem<T, TFormatter, TSize> : INinoItem
        where TFormatter : struct, INinoFormatter<T>
        where TSize : struct, INinoSize
    {
        /// <inheritdoc/>
        bool INinoItem.SupportsCursorWrite
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => true;
        }

        /// <inheritdoc/>
        int INinoItem.MaxCursorSize
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => RequiredWriteSpace;
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        void INinoItem.WriteCursor(scoped ref byte item, scoped ref NinoWriteCursor cursor, ref Writer writer)
        {
            int size = RequiredWriteSpace;
            ref byte destination = ref cursor.Room(size, ref writer);
            cursor.Advance(WriteAt(ref destination, size, ref item));
        }

        /// <inheritdoc/>
        public bool Leaves
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => false;
        }

        /// <inheritdoc/>
        public int RequiredWriteSpace
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(TSize).Size;
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public long MaxSize(ref byte item) => default(TSize).Size;

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int WriteAt(ref byte destination, int available, ref byte item) =>
            default(TFormatter).WriteAt(ref destination, in Unsafe.As<byte, T>(ref item));

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int ReadAt(ref byte source, int available, ref byte item, bool fresh) =>
            default(TFormatter).ReadAt(ref source, available, ref Unsafe.As<byte, T>(ref item));
    }

    /// <summary>
    /// The bytes of a <typeparamref name="T"/> in memory (<c>Unsafe.SizeOf</c>, a JIT-time constant on every runtime):
    /// the size of a slot's value (<see cref="NinoSlotItem{T,TFormatter,TSize}"/>) where it bounds it.
    /// </summary>
    internal readonly struct NinoMemorySize<T> : INinoSize
    {
        public int Size
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => Unsafe.SizeOf<T>();
        }
    }
}
