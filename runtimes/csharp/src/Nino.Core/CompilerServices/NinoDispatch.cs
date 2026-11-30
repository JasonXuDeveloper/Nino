using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace Nino.Core.CompilerServices
{
    /// <summary>The exact types and type ids a generated run dispatch handles without the registry.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public interface INinoSubtypeCases<TBase> where TBase : class
    {
        /// <summary>Writes a known exact type at the cursor, or returns false without writing.</summary>
        bool TryWrite(TBase value, ref NinoWriteCursor cursor, ref Writer writer);

        /// <summary>Reads a known type id's body into its slot, or returns false without reading.</summary>
        /// <param name="fresh">Whether the slot is known to hold null.</param>
        bool TryRead(int id, ref Reader reader, ref TBase value, bool fresh, bool prefixChecked);
    }

    /// <summary>Run dispatch over a generated base's exact subtype cases.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static class NinoDispatch
    {
        /// <summary>Writes a shallow run, testing keys and free entries when <paramref name="entries"/> is true.</summary>
        // The generated call supplies a constant, keeping the key and in-use test out of the dense loop.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteRun<TBase, TCases>(NinoRun run, ref Writer writer, bool entries)
            where TBase : class
            where TCases : struct, INinoSubtypeCases<TBase>
        {
            ref byte entry = ref run.First;
            int stride = run.Stride;
            var cursor = new NinoWriteCursor(ref writer);
            for (int left = run.Count; left > 0; left--, entry = ref NinoRun.Next(ref entry, stride))
            {
                if (entries)
                {
                    if (NinoRun.Skips(ref entry, run.InUse))
                        continue;
                    NinoWriteCursor.Key(ref entry, run.Key, ref cursor, ref writer);
                }

                var value = NinoRun.Value<TBase>(ref entry);
                if (value == null)
                    NinoWriteCursor.Null(ref cursor, ref writer);
                else if (!default(TCases).TryWrite(value, ref cursor, ref writer))
                    NinoWriteCursor.Other(value, ref cursor, ref writer);
            }

            cursor.Back(ref writer);
        }

        /// <summary>Specializes a read run for slots known to hold null.</summary>
        public readonly struct FreshStorage { }

        /// <summary>Specializes a read run for slots that may contain existing values.</summary>
        public readonly struct ReusedStorage { }

        /// <summary>Reads a dense run of polymorphic values, reusing each slot in place where possible.</summary>
        /// <typeparam name="TStorage">The run's storage marker, selected once before entering the loop.</typeparam>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ReadRun<TBase, TCases, TStorage>(in NinoRun run, ref Reader reader, int prefixSize)
            where TBase : class
            where TCases : struct, INinoSubtypeCases<TBase>
            where TStorage : struct
        {
            bool fresh = typeof(TStorage) == typeof(FreshStorage);
            ref byte entry = ref run.First;
            int stride = run.Stride;
            for (int left = run.Count; left > 0; left--)
            {
                ref TBase value = ref NinoRun.Slot<TBase>(ref entry);
                // Import the advance before the cases can exhaust the JIT's locals budget.
                entry = ref NinoRun.Next(ref entry, stride);
                if (HasDispatchPrefix(ref reader, prefixSize))
                    ReadCase<TBase, TCases>(ReadTypeIdUnchecked(ref reader), ref reader, ref value, fresh, prefixChecked: true);
                else
                    ReadShort<TBase, TCases, TStorage>(ref reader, ref value);
            }
        }

        /// <summary>Reads the id and reports whether the generated switch's largest fixed prefix is also in bounds.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int ReadTypeId(ref Reader reader, int prefixSize, out bool prefixChecked)
        {
            prefixChecked = prefixSize != 0 && HasDispatchPrefix(ref reader, prefixSize);
            return prefixChecked ? ReadTypeIdUnchecked(ref reader) : reader.UnsafeRead<int>();
        }

        // The actual id may name a shorter body or null. Near the end, use the ordinary checks and keep
        // their validation order, including for an unknown id, a deep body, or a slot of another subtype.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ReadShort<TBase, TCases, TStorage>(ref Reader reader, ref TBase value)
            where TBase : class
            where TCases : struct, INinoSubtypeCases<TBase>
            where TStorage : struct =>
            ReadCase<TBase, TCases>(reader.UnsafeRead<int>(), ref reader, ref value,
                typeof(TStorage) == typeof(FreshStorage), prefixChecked: false);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ReadCase<TBase, TCases>(int id, ref Reader reader, ref TBase value, bool fresh, bool prefixChecked)
            where TBase : class
            where TCases : struct, INinoSubtypeCases<TBase>
        {
            if (!NinoObject.IsDeep(ref reader) && default(TCases).TryRead(id, ref reader, ref value, fresh, prefixChecked))
                return;
            NinoSubtypes<TBase>.DeserializeOther(id, ref reader, ref value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool HasDispatchPrefix(ref Reader reader, int prefixSize) =>
            (uint)reader.Remaining >= (ulong)(uint)prefixSize + sizeof(int);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int ReadTypeIdUnchecked(ref Reader reader) =>
            NinoUnsafe.Read<int>(ref reader.UnsafeAdvance(sizeof(int)));
    }
}
