using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core.CompilerServices;
using Nino.Core.Internal;

namespace Nino.Core
{
    internal static class NinoCollectionViews
    {
        /// <summary>
        /// Reads <paramref name="length"/> elements into the start of the backing array of an empty Stack or Queue
        /// (<see cref="CollectionFields"/>), replacing it with a new one when it is too small, and returns the array.
        /// Each element is read as a new value: the slots of a collection that was not just made
        /// (<paramref name="created"/>) may hold values that were removed and the objects of a read that was rejected
        /// half way, and are cleared first, unless the read overwrites them
        /// (<see cref="NinoElements.ReadOverwrites{T,TFormatter}"/>).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static T[] ReadInto<T, TFormatter>(ref T[] array, int length, ref Reader reader, bool created)
            where TFormatter : struct, INinoFormatter<T>
        {
            var items = array;
            bool clear = !created && !NinoElements.ReadOverwrites<T, TFormatter>();
            if (items.Length < length)
            {
                // Elements far larger in memory than on the wire: out of line, the array grown as they are read
                // where the data could not fill as many, from the one the collection has (created with a clamped
                // capacity), cleared as above.
                if (Unsafe.SizeOf<T>() > NinoElements.Amplification && NinoKind<T, TFormatter>.Heavy)
                {
                    if (clear)
                        Array.Clear(items, 0, items.Length);
                    NinoElements.ReadGrowing<T, TFormatter>(ref items, length, ref reader);
                    return array = items;
                }

                array = items = new T[length];
            }
            else if (clear)
                Array.Clear(items, 0, length);

            // Fresh: slots past the count of an empty collection, published by the caller once read.
            NinoRuns.Read<T, TFormatter>(MemoryMarshal.CreateSpan(ref NinoUnsafe.GetArrayDataReference(items), length),
                ref reader, prechecked: true, fresh: true);
            return items;
        }
    }
}
