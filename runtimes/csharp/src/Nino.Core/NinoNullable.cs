using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core.CompilerServices;

namespace Nino.Core
{
    /// <summary>
    /// A packed nullable value: one byte of presence (0 or 1), followed by the value.
    /// Nino uses this encoding for single values, members, collection elements and raw struct fields.
    /// Values without a value contain zeros. When the runtime and wire layouts agree and
    /// <typeparamref name="T"/> has no padding, Nino can copy a run of these values as one block.
    /// </summary>
    /// <remarks>
    /// A value is clean when it is made by this type's constructors, conversions or <c>default</c>. Memory it was never
    /// assigned in (<see cref="GC.AllocateUninitializedArray{T}"/>, a struct built through <c>Unsafe</c>) is written as
    /// it is. <typeparamref name="T"/> is written as its bytes (a primitive, an enum or a raw struct). Data read in
    /// <see cref="NinoSettings.Untrusted"/> mode is checked: a presence of 0 or 1, an absent value of zeros.
    /// </remarks>
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public readonly struct NinoNullable<T> : IEquatable<NinoNullable<T>> where T : unmanaged
    {
        private readonly byte _hasValue;
        private readonly T _value;

        /// <summary>A value that has <paramref name="value"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NinoNullable(T value)
        {
            this = default;
            _hasValue = 1;
            NinoUnsafe.WriteIn(ref Unsafe.As<T, byte>(ref Unsafe.AsRef(in _value)), in value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private T ReadValue() => NinoUnsafe.Read<T>(ref Unsafe.As<T, byte>(ref Unsafe.AsRef(in _value)));

        // IL2CPP can give the value its natural alignment in compiled code.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void GetFieldOffsets(out int presence, out int value)
        {
            var sample = default(NinoNullable<T>);
            ref byte start = ref Unsafe.As<NinoNullable<T>, byte>(ref sample);
            presence = (int)Unsafe.ByteOffset(ref start, ref Unsafe.AsRef(in sample._hasValue));
            value = (int)Unsafe.ByteOffset(ref start, ref Unsafe.As<T, byte>(ref Unsafe.AsRef(in sample._value)));
        }

        /// <summary>Whether it has a value.</summary>
        public bool HasValue
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => _hasValue != 0;
        }

        /// <summary>The value; throws <see cref="InvalidOperationException"/> when there is none.</summary>
        public T Value
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
                if (!HasValue)
                    ThrowNoValue();
                return ReadValue();
            }
        }

        /// <summary>The value, or the default of <typeparamref name="T"/> when there is none.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public T GetValueOrDefault() => ReadValue();

        /// <summary>The value, or <paramref name="defaultValue"/> when there is none.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public T GetValueOrDefault(T defaultValue) => HasValue ? ReadValue() : defaultValue;

        /// <summary>The same value as a <c>T?</c>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public T? ToNullable() => HasValue ? ReadValue() : null;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static implicit operator NinoNullable<T>(T value) => new(value);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static implicit operator NinoNullable<T>(T? value) =>
            value.HasValue ? new NinoNullable<T>(value.GetValueOrDefault()) : default;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static implicit operator T?(NinoNullable<T> value) => value.ToNullable();

        /// <summary>The value; throws <see cref="InvalidOperationException"/> when there is none.</summary>
        public static explicit operator T(NinoNullable<T> value) => value.Value;

        public bool Equals(NinoNullable<T> other) => HasValue
            ? other.HasValue && EqualityComparer<T>.Default.Equals(ReadValue(), other.ReadValue())
            : !other.HasValue;

        public override bool Equals(object obj) => obj switch
        {
            NinoNullable<T> other => Equals(other),
            T value => HasValue && EqualityComparer<T>.Default.Equals(ReadValue(), value),
            null => !HasValue,
            _ => false,
        };

        // The comparer Equals uses: a T that does not override GetHashCode is boxed by a constrained call to
        // ValueType.GetHashCode, which EqualityComparer<T>.Default avoids for an IEquatable<T>.
        public override int GetHashCode() => HasValue ? EqualityComparer<T>.Default.GetHashCode(ReadValue()) : 0;

        public override string ToString() => HasValue ? ReadValue().ToString() : "";

        public static bool operator ==(NinoNullable<T> left, NinoNullable<T> right) => left.Equals(right);

        public static bool operator !=(NinoNullable<T> left, NinoNullable<T> right) => !left.Equals(right);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ThrowNoValue() =>
            throw new InvalidOperationException("Nino: the NinoNullable has no value.");
    }
}
