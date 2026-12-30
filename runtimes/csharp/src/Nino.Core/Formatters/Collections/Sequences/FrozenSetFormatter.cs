#if NET8_0_OR_GREATER
using System.Collections.Frozen;
using System.Collections.Generic;
using Nino.Core.Internal;

namespace Nino.Core
{
    /// <summary>A frozen set snapshot using the ordinary set wire framing.</summary>
    public struct FrozenSetFormatter<T, TFormatter> : INinoFormatter<FrozenSet<T>>
        where TFormatter : struct, INinoFormatter<T>
    {
        public void Serialize(FrozenSet<T> value, ref Writer writer)
        {
            if (!writer.TryWriteNullLength(value))
                NinoCollections.WriteEnumerable<T, TFormatter>(value, ref writer);
        }

        public void Deserialize(ref Reader reader, ref FrozenSet<T> value)
        {
            var items = value == null ? null : new HashSet<T>(value.Comparer);
            default(HashSetFormatter<HashSet<T>, T, TFormatter>).Deserialize(ref reader, ref items);
            NinoRecycler.Replace(ref value, items?.ToFrozenSet(items.Comparer));
        }
    }
}
#endif
