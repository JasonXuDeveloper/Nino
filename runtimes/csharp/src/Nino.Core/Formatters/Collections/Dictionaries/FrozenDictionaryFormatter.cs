#if NET8_0_OR_GREATER
using System.Collections.Frozen;
using System.Collections.Generic;

namespace Nino.Core
{
    /// <summary>A frozen dictionary snapshot using the ordinary dictionary pair framing.</summary>
    public struct FrozenDictionaryFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>
        : INinoFormatter<FrozenDictionary<TKey, TValue>>
        where TKeyFormatter : struct, INinoFormatter<TKey>
        where TValueFormatter : struct, INinoFormatter<TValue>
    {
        public void Serialize(FrozenDictionary<TKey, TValue> value, ref Writer writer) =>
            default(InterfaceDictionaryFormatter<FrozenDictionary<TKey, TValue>, TKey, TValue, TKeyFormatter,
                TValueFormatter>).Serialize(value, ref writer);

        public void Deserialize(ref Reader reader, ref FrozenDictionary<TKey, TValue> value)
        {
            var items = value == null ? null : new Dictionary<TKey, TValue>(value.Comparer);
            default(DictionaryFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>).Deserialize(ref reader, ref items);
            NinoRecycler.Replace(ref value, items?.ToFrozenDictionary(items.Comparer));
        }
    }
}
#endif
