using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Nino.Core.CompilerServices;

namespace Nino.Core.Internal
{
    // The fields of a raw type Untrusted mode checks.
    internal static partial class NinoLayout
    {
        /// <summary>
        /// The fields of <paramref name="type"/> (an unmanaged struct, or one of the types below itself) that can
        /// hold bytes no constructor makes, as pairs of their offset in memory on this runtime and kind: <c>bool</c>,
        /// <see cref="DateTime"/>, <c>decimal</c>, <c>DateOnly</c>, <c>TimeOnly</c>, a <see cref="NinoNullable{T}"/>'s
        /// presence, at any depth of nested structs.
        /// Values are checked once read (in memory): where the wire layout is the memory layout, also before. Null for
        /// none, or when the fields cannot be read (then nothing is checked, as nothing is converted: see
        /// <see cref="Create"/>).
        /// </summary>
        internal static NinoValueChecks ValueChecks(Type type, int size, int[] absent = null)
        {
            try
            {
                var checks = new List<int>();
                if (KeepsDeclarationOrder && !HoldsTabled(type) && AddChecks(type, 0, checks))
                    return WithSlots(checks, size, absent);
                // Offsets read from an instance, as Compute reads them where the model does not describe the type
                // (.NET Framework, auto-layout structs inside).
                checks.Clear();
                var values = MeasureMemory(type, size);
                if (values == null)
                    return WithSlots(checks, size, absent);
                for (int i = 0; i < values.Count; i++)
                {
                    var value = values[i];
                    if (IsNinoNullable(value.Key))
                    {
                        // Its presence follows (a T at its own offset, with T's values), then its value, the next T:
                        // the presence is checked as one, and never as a T.
                        var of = value.Key.GetGenericArguments()[0];
                        int next = i + 2;
                        while (values[next].Key != of || values[next].Value == value.Value)
                            next++;
                        checks.Add(value.Value);
                        checks.Add(NinoValueChecks.Presence | values[next].Value - value.Value << NinoValueChecks.KindBits);
                        i = next - 1;
                        continue;
                    }

                    int kind = CheckOf(value.Key);
                    if (kind == 0)
                        continue;
                    checks.Add(value.Value);
                    checks.Add(kind);
                }

                return WithSlots(checks, size, absent);
            }
            catch
            {
                return WithSlots(new List<int>(), size, absent);
            }
        }

        internal static NinoValueChecks WithSlots(List<int> checks, int size, int[] absent)
        {
            if (absent != null)
            {
                // Where each bool is checked, by its offset (the first of two that overlap).
                var bools = new Dictionary<int, int>();
                for (int at = checks.Count - 2; at >= 0; at -= 2)
                    if (checks[at + 1] == NinoValueChecks.Bool)
                        bools[checks[at]] = at;
                for (int i = 0; i < absent.Length; i += 3)
                {
                    int flag = absent[i];
                    int kind = NinoValueChecks.Slot | i << NinoValueChecks.KindBits;
                    // A slot check includes its bool. Reuse the field's position in the check list where possible.
                    if (bools.Remove(flag, out int at))
                        checks[at + 1] = kind;
                    else
                    {
                        checks.Add(flag);
                        checks.Add(kind);
                    }
                }
            }

            return checks.Count != 0 ? new NinoValueChecks(checks.ToArray(), size, absent) : null;
        }

        private static bool AddChecks(Type type, int offset, List<int> checks)
        {
            int kind = CheckOf(type);
            if (kind != 0)
            {
                checks.Add(offset);
                checks.Add(kind);
                return true;
            }

            if (type.IsEnum || type.IsPrimitive || type.IsPointer || !type.IsValueType || type == typeof(Guid) ||
                type == typeof(TimeSpan) || VectorIndex(type) >= 0)
                return true;
            // Measure returns the runtime's declared field types with their resolved offsets.
            var fields = new List<KeyValuePair<Type, int>>();
            if (!NinoLayoutCore.Measure<Type, RuntimeView>(default, type, Runtime, 0, new List<NinoLayoutCore.Leaf>(),
                    out _, out _, placedFields: fields))
                return false;
            // A NinoNullable<T>: its presence (a T, checked as a presence and never as a T), then its value.
            int first = 0;
            if (IsNinoNullable(type))
            {
                checks.Add(offset);
                checks.Add(NinoValueChecks.Presence | fields[1].Value << NinoValueChecks.KindBits);
                first = 1;
            }

            for (int i = first, last = 0; i < fields.Count; i++)
            {
                int start = checks.Count;
                if (i > first && fields[i].Key == fields[i - 1].Key)
                    AddMoved(checks, last, 2, fields[i].Value - fields[i - 1].Value);
                else if (!AddChecks(fields[i].Key, offset + fields[i].Value, checks))
                    return false;
                last = start;
            }

            return true;
        }

        private static bool IsNinoNullable(Type type) =>
            type.IsGenericType && type.GetGenericTypeDefinition() == typeof(NinoNullable<>);

        private static int CheckOf(Type type)
        {
            if (type == typeof(bool))
                return NinoValueChecks.Bool;
            if (type == typeof(DateTime))
                return NinoValueChecks.DateTime;
            if (type == typeof(decimal))
                return NinoValueChecks.Decimal;
            if (type == typeof(DateTimeOffset) && ValueViews.DateTimeOffsetUtc >= 0)
                return NinoValueChecks.DateTimeOffset;
            // By name: netstandard has neither.
            if (type.FullName == "System.DateOnly" && type.Assembly == typeof(object).Assembly)
                return NinoValueChecks.DateOnly;
            if (type.FullName == "System.TimeOnly" && type.Assembly == typeof(object).Assembly)
                return NinoValueChecks.TimeOnly;
            return 0;
        }

        /// <summary>
        /// Checks the fields <paramref name="checks"/> lists (<see cref="ValueChecks"/>) of <paramref name="count"/>
        /// values of <paramref name="type"/> in memory (or in the data, where it lays them out the same),
        /// <paramref name="stride"/> bytes apart, at <paramref name="first"/>: invalid data throws
        /// <see cref="NinoDataException"/>.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void Check(NinoValueChecks checks, ref byte first, int count, int stride, Type type) =>
            checks.Check(ref first, count, stride, type);
    }
}
