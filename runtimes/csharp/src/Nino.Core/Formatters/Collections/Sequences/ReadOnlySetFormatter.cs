#if NET10_0_OR_GREATER
using System.Collections.Generic;
using System.Collections.ObjectModel;
using Nino.Core.Internal;

namespace Nino.Core
{
    /// <summary>A set snapshot in enumeration order, reconstructed as a read-only wrapper.</summary>
    public struct ReadOnlySetFormatter<T, TFormatter> : INinoFormatter<ReadOnlySet<T>>
        where TFormatter : struct, INinoFormatter<T>
    {
        public void Serialize(ReadOnlySet<T> value, ref Writer writer)
        {
            if (!writer.TryWriteNullLength(value))
                NinoCollections.WriteEnumerable<T, TFormatter>(value, ref writer);
        }

        public void Deserialize(ref Reader reader, ref ReadOnlySet<T> value)
        {
            HashSet<T> set = null;
            default(HashSetFormatter<HashSet<T>, T, TFormatter>).Deserialize(ref reader, ref set);
            var snapshot = set == null ? null : new ReadOnlySet<T>(set);
            NinoRecycler.Replace(ref value, snapshot);
        }
    }
}
#endif
