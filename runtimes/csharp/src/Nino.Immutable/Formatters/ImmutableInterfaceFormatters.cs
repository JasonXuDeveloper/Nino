using System.Collections.Generic;
using System.Collections.Immutable;
using Nino.Core;
using Nino.Core.CompilerServices;

namespace Nino.Immutable
{
    /// <summary>Immutable sequence interfaces materialize as an immutable list, hash set, queue or stack.</summary>
    public struct ImmutableSequenceInterfaceFormatter<TInterface, T, TFormatter> : INinoFormatter<TInterface>
        where TInterface : class, IEnumerable<T>
        where TFormatter : struct, INinoFormatter<T>
    {
        public void Serialize(TInterface value, ref Writer writer)
        {
            if (value == null)
            {
                writer.WriteNullLength();
                return;
            }
            if (typeof(TInterface) == typeof(IImmutableStack<T>))
                NinoGathered.WriteReversed<T, TFormatter, NinoGathered.Enumerated<T, IEnumerator<T>>>(
                    new(value.GetEnumerator()), ref writer);
            else
                NinoGathered.Write<T, TFormatter, NinoGathered.Enumerated<T, IEnumerator<T>>>(
                    new(value.GetEnumerator()), -1, ref writer);
        }

        public void Deserialize(ref Reader reader, ref TInterface value)
        {
            if (typeof(TInterface) == typeof(IImmutableSet<T>))
            {
                ImmutableHashSet<T> set = null;
                default(ImmutableHashSetFormatter<T, TFormatter>).Deserialize(ref reader, ref set);
                NinoRecycler.Replace(ref value, (TInterface)(object)set);
                return;
            }

            object result;
            if (typeof(TInterface) == typeof(IImmutableStack<T>))
                result = ImmutableStackFormatter<T, TFormatter>.Read(ref reader);
            else if (typeof(TInterface) == typeof(IImmutableQueue<T>))
                result = ImmutableQueueFormatter<T, TFormatter>.Read(ref reader);
            else
            {
                var items = ImmutableCollections.Read<T, TFormatter>(ref reader);
                result = items == null ? null : ImmutableList.CreateRange(items);
            }
            NinoRecycler.Replace(ref value, (TInterface)result);
        }
    }

    /// <summary>Immutable dictionary interface, reconstructed as an immutable hash dictionary.</summary>
    public struct ImmutableDictionaryInterfaceFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>
        : INinoFormatter<IImmutableDictionary<TKey, TValue>>
        where TKeyFormatter : struct, INinoFormatter<TKey>
        where TValueFormatter : struct, INinoFormatter<TValue>
    {
        public void Serialize(IImmutableDictionary<TKey, TValue> value, ref Writer writer)
        {
            if (value == null)
            {
                writer.WriteNullLength();
                return;
            }

            NinoGathered.Write<KeyValuePair<TKey, TValue>, KeyValuePairFormatter<TKey, TValue, TKeyFormatter,
                TValueFormatter>, NinoGathered.Enumerated<KeyValuePair<TKey, TValue>,
                IEnumerator<KeyValuePair<TKey, TValue>>>>(new(value.GetEnumerator()), value.Count, ref writer);
        }

        public void Deserialize(ref Reader reader, ref IImmutableDictionary<TKey, TValue> value)
        {
            ImmutableDictionary<TKey, TValue> result = null;
            default(ImmutableDictionaryFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>)
                .Deserialize(ref reader, ref result);
            NinoRecycler.Replace(ref value, result);
        }
    }
}
