using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Nino.UnitTests;

/// <summary>
/// Values whose padding is zero, to compare byte for byte with what Nino read. A value built in optimized code carries
/// whatever its stack slot held between the fields, also when it is stored in a zeroed array.
/// </summary>
internal static class Padding
{
    public static T[] Zeroed<T>(T[] values) where T : unmanaged =>
        values.Select(value => (T)Zeroed((object)value)).ToArray();

    private static object Zeroed(object value)
    {
        var type = value.GetType();
        if (type.IsPrimitive || type.IsEnum)
            return value;
        object copy = RuntimeHelpers.GetUninitializedObject(type);
        foreach (var field in type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            field.SetValue(copy, Zeroed(field.GetValue(value)));
        return copy;
    }
}
