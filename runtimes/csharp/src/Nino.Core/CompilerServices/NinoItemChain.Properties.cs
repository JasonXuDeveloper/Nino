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
    /// A property of a composite (generated code): its value read and assigned through its accessors, where no field can
    /// be reached by reference (an auto-property's backing field has no name C# can write).
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public interface INinoProperty<TValue> : INinoSize
    {
        /// <summary>The property's value in <paramref name="item"/> (as <see cref="INinoMember.Ref"/>'s item).</summary>
        TValue Load(ref byte item);

        /// <summary>Assigns <paramref name="value"/> to the property in <paramref name="item"/>.</summary>
        void Store(ref byte item, TValue value);

        /// <summary>
        /// Whether its accessors only load and store (<c>{ get; set; }</c>): the reference it holds is then not assigned
        /// again, which took a write barrier for each string equal to the one held.
        /// </summary>
        bool Automatic { get; }
    }

    /// <summary>
    /// The value of a property whose type is a class (a string, a nested flat class) as
    /// <see cref="INinoProperty{TValue}"/>'s value: the reference alone, as the bottom item sees it at
    /// <c>ref byte item</c>. A type argument that is a class makes every type and method it reaches code shared over
    /// classes (<c>__Canon</c>): the whole chain, and the run kernels over it, with each item a call through a runtime
    /// lookup (a version-tolerant class with one string property wrote its runs in 4.2 times the generated body's time);
    /// this struct is no class.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public struct NinoReference
    {
        // The only field: the bottom item reads and writes it at the struct's start.
        private object _value;

        /// <summary>A copy of <paramref name="value"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NinoReference(object value) => _value = value;

        /// <summary>The value as the <typeparamref name="T"/> it is (the bottom item read one), without a cast.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly T As<T>() where T : class => Unsafe.As<T>(_value);
    }

    /// <summary>
    /// <typeparamref name="TItem"/> over the value of the property <typeparamref name="TProperty"/>: a part of a generated
    /// chain (<see cref="NinoGroup{T1,T2}"/>) for a member reached through its accessors, the bottom item over a local
    /// copy (a read assigns it back; a string equal to the one held is kept). A write calls the getter once: the value
    /// sized is the one written.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public readonly struct NinoPropertyAt<TProperty, TValue, TItem> : INinoItem
        where TProperty : struct, INinoProperty<TValue>
        where TItem : struct, INinoItem
    {
        /// <inheritdoc/>
        public int FixedBytes
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(TItem).FixedBytes;
        }

        /// <inheritdoc/>
        public NinoLeaves Leaves
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(TItem).Leaves;
        }

        /// <inheritdoc/>
        public int WriteSpace
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(TItem).WriteSpace;
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int UnsafeWrite(ref byte item, ref NinoWriteCursor cursor, int at, int space, int open,
            ref Writer writer)
        {
            TValue value = default(TProperty).Load(ref item);
            return default(TItem).UnsafeWrite(ref Unsafe.As<TValue, byte>(ref value), ref cursor, at, space, open,
                ref writer);
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool UnsafeRead(ref NinoReadCursor cursor, ref byte item, bool fresh)
        {
            // The value held, so a string equal to it is kept (fresh: none; a raw value needs none); assigned after the
            // read, so a rejected one assigns nothing, nor one that left the element.
            TValue value = fresh || default(TItem).FixedBytes != 0 ? default : default(TProperty).Load(ref item);
            if (!default(TItem).UnsafeRead(ref cursor, ref Unsafe.As<TValue, byte>(ref value), fresh) &&
                (default(TItem).Leaves & NinoLeaves.Read) != 0)
                return false;
            if (fresh || !default(TProperty).Automatic || !Holds(ref item, ref Unsafe.As<TValue, byte>(ref value)))
                default(TProperty).Store(ref item, value);
            return true;
        }

        // Whether the property holds the reference at `value`.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool Holds(scoped ref byte item, scoped ref byte value)
        {
            if (typeof(TValue) != typeof(NinoReference))
                return false;
            TValue held = default(TProperty).Load(ref item);
            return ReferenceEquals(Unsafe.As<TValue, object>(ref held), Unsafe.As<byte, object>(ref value));
        }
    }
}
