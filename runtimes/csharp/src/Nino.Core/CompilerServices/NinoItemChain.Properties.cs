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
    /// copy (a read assigns it back; a string equal to the one held is kept). A write forwards its bound with the
    /// getter result, so a different value from the sizing pass is subject to the same checks as a mutable field.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public readonly struct NinoPropertyAt<TProperty, TValue, TItem> : INinoItem
        where TProperty : struct, INinoProperty<TValue>
        where TItem : struct, INinoItem
    {
        /// <inheritdoc/>
        public bool Leaves
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(TItem).Leaves;
        }

        private readonly TProperty _property;

        /// <summary>The item at <paramref name="property"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NinoPropertyAt(TProperty property) => _property = property;

        /// <inheritdoc/>
        public int RequiredWriteSpace
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => default(TItem).RequiredWriteSpace;
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public long MaxSize(ref byte item)
        {
            TValue value = _property.Load(ref item);
            return default(TItem).MaxSize(ref Unsafe.As<TValue, byte>(ref value));
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int WriteAt(ref byte destination, int available, ref byte item)
        {
            // A getter may return another value than the one MaxSize sized (#481): the value loaded here is checked
            // against the bytes left for it. A field or an element is the memory MaxSize read, so its items check
            // nothing (a check per string took string runs 0.84-0.96 as long, a long UTF-8 string's second count 0.70).
            TValue value = _property.Load(ref item);
            ref byte loaded = ref Unsafe.As<TValue, byte>(ref value);
            if (default(TItem).MaxSize(ref loaded) > available)
                NinoThrow.ModifiedDuringWrite();
            return default(TItem).WriteAt(ref destination, available, ref loaded);
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int ReadAt(ref byte source, int available, ref byte item, bool fresh)
        {
            // The value held, so a string equal to it is kept (fresh: none); assigned after the read, so a rejected one
            // assigns nothing.
            TValue value = fresh ? default : _property.Load(ref item);
            int size = default(TItem).ReadAt(ref source, available, ref Unsafe.As<TValue, byte>(ref value), fresh);
            // Nothing stored for an item that read nothing (a version-tolerant region ended before it,
            // NinoTolerantItem) or left the element: the property keeps its value, as the member-by-member read does.
            if (size > 0)
                _property.Store(ref item, value);
            return size;
        }
    }
}
