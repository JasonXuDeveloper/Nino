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

        /// <inheritdoc/>
        public int FixedBytes => Unsafe.SizeOf<T>();

        /// <inheritdoc/>
        public NinoLeaves Leaves => NinoLeaves.None;

        /// <inheritdoc/>
        public int WriteSpace => Unsafe.SizeOf<T>();

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int UnsafeWrite(ref byte item, ref NinoWriteCursor cursor, int at, int space, int open,
            ref Writer writer)
        {
            Unsafe.CopyBlockUnaligned(ref Unsafe.Add(ref cursor.Peek(out _), at), ref item, (uint)Unsafe.SizeOf<T>());
            return at + Unsafe.SizeOf<T>();
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool UnsafeRead(ref NinoReadCursor cursor, ref byte item, bool fresh)
        {
            Unsafe.CopyBlockUnaligned(ref item, ref cursor.Take(Unsafe.SizeOf<T>()), (uint)Unsafe.SizeOf<T>());
            return true;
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
        public int FixedBytes => Unsafe.SizeOf<T>();

        /// <inheritdoc/>
        public NinoLeaves Leaves => NinoLeaves.None;

        /// <inheritdoc/>
        public int WriteSpace => Unsafe.SizeOf<T>();

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int UnsafeWrite(ref byte item, ref NinoWriteCursor cursor, int at, int space, int open,
            ref Writer writer)
        {
            NinoUnsafe.WriteValueIn(ref cursor.Peek(out _), at, in Unsafe.As<byte, T>(ref item));
            return at + Unsafe.SizeOf<T>();
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool UnsafeRead(ref NinoReadCursor cursor, ref byte item, bool fresh)
        {
            Unsafe.As<byte, T>(ref item) = NinoUnsafe.ReadChecked<T>(ref cursor.Take(Unsafe.SizeOf<T>()), 0);
            return true;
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
        public int FixedBytes => Unsafe.SizeOf<T>();

        /// <inheritdoc/>
        public NinoLeaves Leaves => NinoLeaves.None;

        /// <inheritdoc/>
        public int WriteSpace => Unsafe.SizeOf<T>();

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int UnsafeWrite(ref byte item, ref NinoWriteCursor cursor, int at, int space, int open,
            ref Writer writer)
        {
            NinoUnsafe.WriteValueIn(ref cursor.Peek(out _), at, in Unsafe.As<byte, T>(ref item));
            return at + Unsafe.SizeOf<T>();
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool UnsafeRead(ref NinoReadCursor cursor, ref byte item, bool fresh)
        {
            if (typeof(T) == typeof(bool))
                return default(NinoBoolItem).UnsafeRead(ref cursor, ref item, fresh);
            Unsafe.As<byte, T>(ref item) = NinoUnsafe.ReadChecked<T>(ref cursor.Take(Unsafe.SizeOf<T>()), 0);
            return true;
        }
    }

    /// <summary>A native integer, widened to its eight-byte wire representation on 32-bit runtimes.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public readonly struct NinoNativeWordItem<T> : INinoItem
    {
        private const int Size = sizeof(long);

        /// <inheritdoc/>
        public int FixedBytes => Size;

        /// <inheritdoc/>
        public NinoLeaves Leaves => NinoLeaves.None;

        /// <inheritdoc/>
        public int WriteSpace => Size;

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int UnsafeWrite(ref byte item, ref NinoWriteCursor cursor, int at, int space, int open,
            ref Writer writer)
        {
            ref byte destination = ref Unsafe.Add(ref cursor.Peek(out _), at);
            if (typeof(T) == typeof(IntPtr))
                NinoUnsafe.Write(ref destination, Unsafe.As<byte, IntPtr>(ref item).ToInt64());
            else
                NinoUnsafe.Write(ref destination, Unsafe.As<byte, UIntPtr>(ref item).ToUInt64());
            return at + Size;
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool UnsafeRead(ref NinoReadCursor cursor, ref byte item, bool fresh)
        {
            ref byte source = ref cursor.Take(Size);
            if (typeof(T) == typeof(IntPtr))
                Unsafe.As<byte, IntPtr>(ref item) = new IntPtr(NinoUnsafe.Read<long>(ref source));
            else
                Unsafe.As<byte, UIntPtr>(ref item) = new UIntPtr(NinoUnsafe.Read<ulong>(ref source));
            return true;
        }
    }

    /// <summary>A bool: one byte, checked on every read (0 or 1), as the generated bodies check it.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public readonly struct NinoBoolItem : INinoItem
    {
        /// <inheritdoc/>
        public int FixedBytes => 1;

        /// <inheritdoc/>
        public NinoLeaves Leaves => NinoLeaves.None;

        /// <inheritdoc/>
        public int WriteSpace => 1;

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int UnsafeWrite(ref byte item, ref NinoWriteCursor cursor, int at, int space, int open,
            ref Writer writer)
        {
            Unsafe.Add(ref cursor.Peek(out _), at) = item;
            return at + 1;
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool UnsafeRead(ref NinoReadCursor cursor, ref byte item, bool fresh)
        {
            byte flag = cursor.Take(1);
            if (flag > 1)
                NinoThrow.InvalidBool(flag);
            item = flag;
            return true;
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
        public int FixedBytes
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(TFormatter).FixedSize;
        }

        /// <inheritdoc/>
        public NinoLeaves Leaves => NinoLeaves.None;

        /// <inheritdoc/>
        public int WriteSpace
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(TFormatter).FixedSize;
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int UnsafeWrite(ref byte item, ref NinoWriteCursor cursor, int at, int space, int open,
            ref Writer writer)
        {
            default(TFormatter).WriteFixed(in Unsafe.As<byte, T>(ref item), ref Unsafe.Add(ref cursor.Peek(out _), at));
            return at + default(TFormatter).FixedSize;
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool UnsafeRead(ref NinoReadCursor cursor, ref byte item, bool fresh)
        {
            default(TFormatter).ReadBlock(ref Unsafe.As<byte, T>(ref item),
                ref cursor.Take(default(TFormatter).FixedSize));
            return true;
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
        public int FixedBytes => 0;

        /// <inheritdoc/>
        public NinoLeaves Leaves => NinoLeaves.None;

        /// <inheritdoc/>
        public int WriteSpace
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(TSize).Size;
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int UnsafeWrite(ref byte item, ref NinoWriteCursor cursor, int at, int space, int open,
            ref Writer writer)
        {
            if (default(TFormatter).WriteAt(ref cursor.Peek(out _), at, in Unsafe.As<byte, T>(ref item), out int size))
                cursor.Advance(size);
            return at + 1;
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool UnsafeRead(ref NinoReadCursor cursor, ref byte item, bool fresh)
        {
            ref byte source = ref cursor.Peek(out int available);
            cursor.Advance(default(TFormatter).ReadAt(ref source, available, ref Unsafe.As<byte, T>(ref item)));
            return true;
        }
    }

    /// <summary>
    /// The bytes of a <typeparamref name="T"/> in memory (<c>Unsafe.SizeOf</c>, a JIT-time constant on every runtime):
    /// the size of a slot's value (<see cref="NinoSlotItem{T,TFormatter,TSize}"/>) where it bounds it.
    /// </summary>
    internal readonly struct NinoMemorySize<T> : INinoSize
    {
        public int Size => Unsafe.SizeOf<T>();
    }
}
