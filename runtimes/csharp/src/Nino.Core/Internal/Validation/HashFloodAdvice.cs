using System;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Nino.Core.Internal
{
    /// <summary>
    /// What the exceptions for more than <see cref="NinoSettings.MaxHashCollisions"/> keys in one bucket say about the
    /// key's type: such data is often the program's own, its keys structs with the hash code of
    /// <see cref="ValueType"/>. Compiled into Nino.Core and Nino.Immutable each, as internal code of both.
    /// </summary>
    internal static class HashFloodAdvice
    {
        /// <summary>
        /// The sentence after the exception's, for a <paramref name="collection"/> whose keys inherit that hash code;
        /// else empty.
        /// </summary>
        public static string For(Type collection)
        {
#if NET8_0_OR_GREATER
            // NativeAOT may keep an override without its metadata: the lookup would find ValueType's and blame the key.
            if (!RuntimeFeature.IsDynamicCodeSupported)
                return "";
#endif
            // A class derived from a table: the table's own class says what the key is.
            while (collection.BaseType is { } table && table != typeof(object))
                collection = table;
            if (!collection.IsGenericType)
                return "";
            Type key = collection.GetGenericArguments()[0];
            key = Nullable.GetUnderlyingType(key) ?? key;
            return InheritsHashCode(key)
                ? $" {key.FullName} inherits ValueType.GetHashCode, which may hash only its first field (NINO048): " +
                  "override GetHashCode and Equals in it, or use a record struct."
                : "";
        }

#if NET8_0_OR_GREATER
        [UnconditionalSuppressMessage("Trimming", "IL2070",
            Justification = "A trimmed program keeps the overrides of the virtual methods it keeps.")]
#endif
        private static bool InheritsHashCode(Type key) =>
            key.GetMethod(nameof(GetHashCode), Type.EmptyTypes)?.DeclaringType == typeof(ValueType);
    }
}
