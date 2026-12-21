using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
#if NET8_0_OR_GREATER
using System.Reflection;
using System.Reflection.Emit;
#endif

namespace Nino.Core.Internal
{
    /// <summary>
    /// The fields of an object at byte offsets: what the runtime's own collections hold, where they hold it on this
    /// runtime (<see cref="CollectionViews"/>).
    /// </summary>
    internal static class ObjectFields
    {
        /// <summary>A class whose one field is the first byte after the object header of this runtime.</summary>
        private sealed class RawObject
        {
#pragma warning disable CS0649 // read through Unsafe.As
            public byte Data;
#pragma warning restore CS0649
        }

        /// <summary>The field of type <typeparamref name="TField"/> at <paramref name="offset"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ref TField At<TField>(object instance, int offset) => ref At<TField>(instance, (nint)offset);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ref TField At<TField>(object instance, nint offset) =>
            ref Unsafe.As<byte, TField>(ref Unsafe.AddByteOffset(ref Unsafe.As<RawObject>(instance).Data, offset));

        /// <summary>The offset of <paramref name="field"/>, a field of <paramref name="instance"/>.</summary>
        public static int OffsetOf<TField>(object instance, ref TField field) =>
            (int)Unsafe.ByteOffset(ref Unsafe.As<RawObject>(instance).Data, ref Unsafe.As<TField, byte>(ref field));

#if NET8_0_OR_GREATER
        private delegate int FieldOffset<TField>(object instance, ref TField field);

        // Used only by layout probes. Taking the real field's address also works for reference-containing structs.
        // An object byref may stand for a class field here because the helper only measures its address.
        public static int OffsetOfField<TField>(object instance, FieldInfo field)
        {
            if (!RuntimeFeature.IsDynamicCodeSupported || field == null ||
                (field.FieldType != typeof(TField) && !(typeof(TField) == typeof(object) && field.FieldType.IsClass)))
                throw new InvalidOperationException("The runtime field's layout is unavailable.");

            var read = new DynamicMethod(nameof(OffsetOfField), typeof(int), new[] { typeof(object) },
                typeof(ObjectFields).Module, skipVisibility: true);
            var il = read.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Dup);
            il.Emit(field.DeclaringType.IsValueType ? OpCodes.Unbox : OpCodes.Castclass, field.DeclaringType);
            il.Emit(OpCodes.Ldflda, field);
            il.Emit(OpCodes.Call, ((FieldOffset<TField>)OffsetOf<TField>).Method);
            il.Emit(OpCodes.Ret);
            return ((Func<object, int>)read.CreateDelegate(typeof(Func<object, int>)))(instance);
        }
#endif

        /// <summary>Checks scalar witnesses before the probe interprets any fields as references.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool MatchInts(object instance, (int Offset, int Value) first, (int Offset, int Value) second) =>
            At<int>(instance, first.Offset) == first.Value && At<int>(instance, second.Offset) == second.Value;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool MatchInts(object instance, (int Offset, int Value) first, (int Offset, int Value) second,
            (int Offset, int Value) third, (int Offset, int Value) fourth) =>
            MatchInts(instance, first, second) && MatchInts(instance, third, fourth);

        /// <summary>
        /// Whether the field at <paramref name="offset"/> holds <paramref name="target"/>. Compared as addresses, so
        /// a field that holds no reference is never read as one; retried in case a GC moved the target between the
        /// two reads.
        /// </summary>
        public static bool Holds(object instance, int offset, object target)
        {
            for (int attempt = 0; attempt < 3; attempt++)
                if (At<IntPtr>(instance, offset) == Unsafe.As<object, IntPtr>(ref target))
                    return true;
            return false;
        }
    }
}
