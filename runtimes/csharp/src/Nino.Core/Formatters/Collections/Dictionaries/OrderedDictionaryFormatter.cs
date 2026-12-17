#if NET10_0_OR_GREATER
using System.Collections.Generic;
using Nino.Core.CompilerServices;
using Nino.Core.Internal;

namespace Nino.Core
{
    /// <summary>Count and pairs in insertion order, using the ordinary dictionary pair framing.</summary>
    public struct OrderedDictionaryFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>
        : INinoFormatter<OrderedDictionary<TKey, TValue>>
        where TKeyFormatter : struct, INinoFormatter<TKey>
        where TValueFormatter : struct, INinoFormatter<TValue>
    {
        public void Serialize(OrderedDictionary<TKey, TValue> value, ref Writer writer)
        {
            if (!writer.TryWriteNullLength(value))
                NinoGather.Write<KeyValuePair<TKey, TValue>, KeyValuePairFormatter<TKey, TValue, TKeyFormatter,
                    TValueFormatter>, NinoGathered.Enumerated<KeyValuePair<TKey, TValue>,
                    OrderedDictionary<TKey, TValue>.Enumerator>>(new(value.GetEnumerator()), value.Count, ref writer);
        }

        public void Deserialize(ref Reader reader, ref OrderedDictionary<TKey, TValue> value)
        {
            if (reader.TryReadLengthOrDiscard(ref value, 1, out int length))
                NinoMapDestination.Read(ref value, length, ref reader, default(Destination));
        }

        private readonly struct Destination : NinoMapDestination.IReader<OrderedDictionary<TKey, TValue>>
        {
            public bool PublishBeforeFill => true;

            public OrderedDictionary<TKey, TValue> Create(int length, ref Reader reader, out bool filled)
            {
                filled = false;
                return NinoActivator<OrderedDictionary<TKey, TValue>>.Create();
            }

            public void Fill(OrderedDictionary<TKey, TValue> map, int length, ref Reader reader, bool created)
            {
                if (map.Count != 0)
                {
                    NinoRecycler.DiscardAll<KeyValuePair<TKey, TValue>, KeyValuePairFormatter<TKey, TValue,
                        TKeyFormatter, TValueFormatter>>(map);
                    map.Clear();
                }

                // A comparer can reject or observe one insertion before the following pair is read.
                var target = new NinoMapAdds<TKey, TValue, OrderedDictionary<TKey, TValue>>(map);
                NinoGather.ReadEach<KeyValuePair<TKey, TValue>, NinoGather.PairItems<TKey, TValue, TKeyFormatter,
                    TValueFormatter>, NinoMapAdds<TKey, TValue, OrderedDictionary<TKey, TValue>>>(
                    ref target, length, ref reader);
            }
        }
    }
}
#endif
